using SystemCleaner.Core.Abstractions;
using SystemCleaner.Core.Models;
using SystemCleaner.Core.Modules;
using SystemCleaner.Core.Services;

namespace SystemCleaner.Tests;

public sealed class CleaningTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("SystemCleanerTests_").FullName;

    [Fact]
    public async Task Duplicates_AreFoundAcrossFoldersAndTheDownloadedCopyIsOffered()
    {
        var downloaded = Write("Downloads/film.bin", 7, daysOld: 9);
        var filed = Write("Videos/film.bin", 7, daysOld: 2);

        var item = Assert.Single((await Duplicates().ScanAsync()).Items);

        Assert.Equal(downloaded, item.Path);
        Assert.Equal(filed, item.KeptCopyPath);
        Assert.Contains(filed, item.DisplayName);
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("changed")]
    public async Task Duplicates_AreLeftAloneOnceTheKeptCopyIsGone(string how)
    {
        var copy = Write("Downloads/film.bin", 7, daysOld: 2);
        var kept = Write("Videos/film.bin", 7, daysOld: 9);
        var module = Duplicates();
        var items = (await module.ScanAsync()).Items;

        if (how == "deleted")
        {
            File.Delete(kept);
        }
        else
        {
            File.WriteAllBytes(kept, new byte[2048]);
        }

        var result = Assert.Single((await module.CleanAsync(items)).ItemResults);

        Assert.False(result.Succeeded);
        Assert.True(File.Exists(copy));
    }

    [Fact]
    public async Task Duplicates_OfAChangedFileAreLeftAlone()
    {
        var copy = Write("Downloads/film.bin", 7, daysOld: 2);
        Write("Videos/film.bin", 7, daysOld: 9);
        var module = Duplicates();
        var items = (await module.ScanAsync()).Items;
        File.WriteAllText(copy, "edited since the scan");

        await module.CleanAsync(items);

        Assert.True(File.Exists(copy));
    }

    [Fact]
    public async Task PersonalFiles_GoToTheRecycleBin()
    {
        var copy = Write("Downloads/film.bin", 7, daysOld: 2);
        Write("Videos/film.bin", 7, daysOld: 9);
        var module = Duplicates();

        var result = await module.CleanAsync((await module.ScanAsync()).Items);

        Assert.True(result.ItemResults[0].Succeeded, string.Join("; ", result.ItemResults[0].Issues));
        Assert.False(File.Exists(copy));
        // Space only comes back once the bin is emptied, so it must not be counted as freed.
        Assert.Equal((0, 2048), (result.BytesFreed, result.BytesRecycled));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(IsInRecycleBin(copy), "The file is not in the Recycle Bin.");
        }
    }

    [Fact]
    public async Task Temp_KeepsFilesARunningInstallerMayNeed()
    {
        var old = Write("Temp/old/left.tmp", 1, daysOld: 3);
        var fresh = Write("Temp/setup/new.tmp", 1, daysOld: 0);
        // Unpacked just now from an archive, so its write time is old and its creation time is not.
        var unpacked = Write("Temp/setup/unpacked.dll", 1, daysOld: 0);
        File.SetLastWriteTimeUtc(unpacked, DateTime.UtcNow.AddYears(-3));
        var module = Temp();

        var items = (await module.ScanAsync()).Items;
        var result = await module.CleanAsync(items);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
        // Linux cannot set a creation time apart from the write time.
        Assert.True(!OperatingSystem.IsWindows() || File.Exists(unpacked));
        Assert.Equal(items[0].SizeBytes, result.BytesFreed);
        Assert.True(result.ItemResults[0].Succeeded);
    }

    [Fact]
    public async Task Temp_KeepsWhatRunningDotNetAppsUnpackedThere()
    {
        var library = Write("Temp/.net/SystemCleaner.App/abc/native.dll", 1, daysOld: 30);
        var module = Temp();

        var items = (await module.ScanAsync()).Items;
        await module.CleanAsync(items);

        Assert.Empty(items);
        Assert.True(File.Exists(library));
    }

    [Fact]
    public async Task Scan_GoesOnWhenOneKindOfFileCannotBeRead()
    {
        Write("Temp/old.tmp", 1, daysOld: 3);
        var messages = new List<string>();
        var service = new CleanupService([new BrokenModule(), Temp()]);

        var results = await service.ScanAsync(new Direct(messages));

        Assert.Equal("temp", Assert.Single(results).Module.Id);
        Assert.Contains(messages, message => message.Contains("Broken") && message.Contains("disk error"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private DuplicateCleanupModule Duplicates() => new(
        new CleanupModuleInfo("copies", "Copies", "Test", IsQuickCleanSafe: false),
        [
            new DuplicateScanRule("Downloads", () => Path.Combine(_root, "Downloads"), 1024, removeFirst: true),
            new DuplicateScanRule("Videos", () => Path.Combine(_root, "Videos"), 1024)
        ]);

    private DirectoryCleanupModule Temp() => new(
        new CleanupModuleInfo("temp", "Temp", "Test"),
        [new DirectoryCleanupRule("Temp", () => Path.Combine(_root, "Temp"), minimumAge: TimeSpan.FromDays(1))]);

    private string Write(string relativePath, byte value, int daysOld)
    {
        var path = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Enumerable.Repeat(value, 2048).ToArray());
        File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-daysOld));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-daysOld));
        return path;
    }

    // Each entry of the bin has an index file ($I...) that holds the original path in UTF-16.
    private static bool IsInRecycleBin(string originalPath)
    {
        var bin = Path.Combine(Path.GetPathRoot(originalPath)!, "$Recycle.Bin");
        return Directory.EnumerateFiles(bin, "$I*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 })
            .Any(index => System.Text.Encoding.Unicode.GetString(File.ReadAllBytes(index)).Contains(Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(originalPath)))!));
    }

    private sealed class Direct(List<string> messages) : IProgress<CleanupProgressUpdate>
    {
        public void Report(CleanupProgressUpdate value) => messages.Add(value.Message);
    }

    private sealed class BrokenModule : ICleanupModule
    {
        public CleanupModuleInfo ModuleInfo { get; } = new("broken", "Broken", "Test");

        public Task<CleanupScanResult> ScanAsync(CancellationToken cancellationToken = default) => throw new IOException("disk error");

        public Task<CleanupExecutionResult> CleanAsync(IEnumerable<CleanupItem> items, CancellationToken cancellationToken = default) => throw new IOException("disk error");
    }
}
