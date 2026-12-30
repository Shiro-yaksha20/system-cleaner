using System.Diagnostics;
using Microsoft.Win32;
using SystemCleaner.Core.Models;
using SystemCleaner.Core.Modules;
using SystemCleaner.Core.Uninstall;
using SystemCleaner.Core.Utilities;

namespace SystemCleaner.Tests;

public sealed class SafetyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("SystemCleanerTests_").FullName;

    [Theory]
    [InlineData("\"C:\\Program Files\\App\\un.exe\" /S", "C:\\Program Files\\App\\un.exe", "/S")]
    [InlineData("C:\\Program Files\\App\\un.exe /S /x=1", "C:\\Program Files\\App\\un.exe", "/S /x=1")]
    [InlineData("C:\\Program Files\\App\\un.exe", "C:\\Program Files\\App\\un.exe", "")]
    [InlineData("MsiExec.exe /I{11111111-2222-3333-4444-555555555555}", "MsiExec.exe", "/X{11111111-2222-3333-4444-555555555555}")]
    [InlineData("rundll32 setup.dll,Remove", "rundll32", "setup.dll,Remove")]
    public void UninstallCommand_IsSplitIntoProgramAndArguments(string command, string fileName, string arguments)
    {
        Assert.Equal((fileName, arguments), UninstallCommand.Split(command));
    }

    [Fact]
    public void ResidualNames_IgnoreVersionAndNamesSharedWithOtherApps()
    {
        var python312 = App("Python 3.12.1 (64-bit)");

        Assert.Contains("7zip", ResidualNames.For(App("7-Zip 23.01 (x64)"), []));
        Assert.Contains("python", ResidualNames.For(App("Python 3.11.4 (64-bit)"), []));
        Assert.DoesNotContain("python", ResidualNames.For(App("Python 3.11.4 (64-bit)"), [python312]));
    }

    [Fact]
    public async Task Duplicates_DoNotCountOneFileSeenThroughALink()
    {
        var real = Directory.CreateDirectory(Path.Combine(_root, "real")).FullName;
        File.WriteAllBytes(Path.Combine(real, "only-copy.bin"), new byte[2048]);
        if (!TryLink(Path.Combine(_root, "link"), real))
        {
            return;
        }

        var items = (await Duplicates().ScanAsync()).Items;
        Directory.Delete(Path.Combine(_root, "link")); // Windows cannot delete a folder tree with a junction in one go

        Assert.Empty(items);
    }

    [Fact]
    public async Task Duplicates_KeepTheOldestCopy()
    {
        var copy = Path.Combine(_root, "a-copy.bin");
        var original = Path.Combine(_root, "b-original.bin");
        File.WriteAllBytes(original, new byte[2048]);
        File.WriteAllBytes(copy, new byte[2048]);
        File.SetCreationTimeUtc(original, DateTime.UtcNow.AddDays(-9));
        File.SetLastWriteTimeUtc(original, DateTime.UtcNow.AddDays(-9));

        Assert.Equal(copy, Assert.Single((await Duplicates().ScanAsync()).Items).Path);
    }

    [Fact]
    public async Task Clean_CountsFreedSpaceWhenOneFileIsInUse()
    {
        // Only Windows refuses to delete an open file.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        File.WriteAllBytes(Path.Combine(_root, "free.tmp"), new byte[1000]);
        using var locked = new FileStream(Path.Combine(_root, "locked.tmp"), FileMode.Create, FileAccess.Write, FileShare.None);
        var module = new DirectoryCleanupModule(Info(), [new DirectoryCleanupRule("Temp", () => _root), new DirectoryCleanupRule("Same", () => _root)]);

        var item = Assert.Single((await module.ScanAsync()).Items);
        var result = await module.CleanAsync([item]);

        Assert.Equal(1000, result.BytesFreed);
        Assert.False(result.ItemResults[0].Succeeded);
    }

    [Fact]
    public void SharedFolders_AreNeverDeletedWhole()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (var path in new[]
        {
            "", @"C:\", @"C:\Users", @"C:\Windows", @"C:\Windows\System32\drivers", programFiles, programFiles + @"\",
            Path.Combine(programFiles, "App", ".."), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        })
        {
            Assert.True(FileSystemHelper.IsSharedFolder(path), path);
        }

        Assert.False(FileSystemHelper.IsSharedFolder(Path.Combine(programFiles, "Some App")));
    }

    [Fact]
    public async Task Leftovers_AreRemovedFromTheUsersRegistryOnly()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const string name = "SystemCleanerLeftoverTest";
        using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        user.CreateSubKey($@"SOFTWARE\{name}").Dispose();
        user.CreateSubKey($@"SOFTWARE\{name}Script").Dispose();
        var folder = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), name)).FullName;
        try
        {
            var service = new UninstallerService();
            var found = await service.FindResidualItemsAsync([App(name)]);
            Assert.Equal([folder, $@"HKEY_CURRENT_USER\SOFTWARE\{name}"], found.Select(item => item.Path).Order());

            var result = await service.CleanupResidualItemsAsync(found);

            Assert.Equal((2, 0), (result.Removed, result.Failed));
            Assert.Null(user.OpenSubKey($@"SOFTWARE\{name}"));
            Assert.NotNull(user.OpenSubKey($@"SOFTWARE\{name}Script"));
            Assert.False(Directory.Exists(folder));

            var backup = Assert.Single(Directory.GetFiles(UninstallerService.RegistryBackupFolder, $"*{name}.reg"));
            Assert.Contains($@"[HKEY_CURRENT_USER\SOFTWARE\{name}]", File.ReadAllText(backup));
            File.Delete(backup);
        }
        finally
        {
            user.DeleteSubKeyTree($@"SOFTWARE\{name}", throwOnMissingSubKey: false);
            user.DeleteSubKeyTree($@"SOFTWARE\{name}Script", throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public async Task ForceUninstall_KeepsTheFilesWhenTheUninstallerFails()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const string keyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\SystemCleanerForceTest";
        File.WriteAllText(Path.Combine(_root, "app.txt"), "still needed");
        using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using (var key = user.CreateSubKey(keyPath))
        {
            key.SetValue("DisplayName", "SystemCleaner Force Test");
        }

        try
        {
            var app = App("SystemCleaner Force Test", _root, "cmd.exe /c exit 1602", $@"HKEY_CURRENT_USER\{keyPath}");
            var options = new UninstallOptions(true, ResidualCleanupMode: ResidualCleanupMode.Cleanup);
            var service = new UninstallerService();

            var failed = await service.UninstallAsync([app], options);
            Assert.Equal((0, 1), (failed.Successful, failed.Failed));
            Assert.True(File.Exists(Path.Combine(_root, "app.txt")));

            user.DeleteSubKeyTree(keyPath);
            var removed = await service.UninstallAsync([app], options);
            Assert.Equal((1, 0), (removed.Successful, removed.Failed));
            Assert.False(Directory.Exists(_root));
        }
        finally
        {
            user.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private DuplicateCleanupModule Duplicates() => new(Info(), [new DuplicateScanRule("Test", () => _root, 1024)]);

    private static CleanupModuleInfo Info() => new("test", "Test", "Test");

    private static InstalledApplication App(string name, string? location = null, string? uninstall = null, string key = "") =>
        new(name, "", "", location, uninstall, null, null, key, false, null, null, false);

    // A junction needs no administrator rights on Windows, a symbolic link does.
    private static bool TryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }

        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]))!;
        process.WaitForExit();
        return process.ExitCode == 0;
    }
}
