using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SystemCleaner.Core.Models;

namespace SystemCleaner.Core.Utilities;

internal static class FileSystemHelper
{
    private static readonly string[] RestrictedRoots = BuildRestrictedRoots();
    private static readonly string[] CleanableSystemFolders = BuildCleanableSystemFolders();
    private static readonly string[] SharedFolders = BuildSharedFolders();

    /// <summary>
    /// Lists files below a folder. Links are not followed, so one file is never listed twice under two paths,
    /// and cloud-only files are left out, because reading them would download them.
    /// </summary>
    public static IEnumerable<FileInfo> EnumerateFiles(string root)
    {
        const FileAttributes recallOnDataAccess = (FileAttributes)0x400000;

        return new DirectoryInfo(root).EnumerateFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Offline | recallOnDataAccess
        });
    }

    /// <summary>
    /// True for a drive root, anything inside Windows, and folders that hold more than one app's files.
    /// These must never be deleted as a whole.
    /// </summary>
    public static bool IsSharedFolder(string path)
    {
        var full = NormalizePath(path);
        if (string.IsNullOrEmpty(full) || string.Equals(Path.GetPathRoot(full), full, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var windows = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        return (windows is not null && IsSameOrInside(full, windows))
            || SharedFolders.Any(shared => IsSameOrInside(shared, full));
    }

    public static bool IsSameOrInside(string path, string folder) =>
        path.Equals(folder, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static long CalculateDirectorySize(string path, CancellationToken cancellationToken, DateTime? onlyBeforeUtc = null)
    {
        var normalizedPath = NormalizePath(path);
        if (normalizedPath is null || IsRestrictedPath(normalizedPath) || !Directory.Exists(normalizedPath))
        {
            return 0;
        }

        long totalSize = 0;
        foreach (var file in EnumerateFiles(normalizedPath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!MustStay(file, onlyBeforeUtc))
            {
                totalSize += file.Length;
            }
        }

        return totalSize;
    }

    public static CleanupItemResult CleanDirectoryItem(CleanupItem item, CancellationToken cancellationToken)
    {
        var issues = new List<string>();
        long freedBytes = 0;

        var normalizedPath = NormalizePath(item.Path);
        if (IsRestrictedPath(normalizedPath))
        {
            issues.Add($"Skipping '{normalizedPath}' because it is a protected system location.");
            return new CleanupItemResult(item, succeeded: false, bytesFreed: 0, issues);
        }

        if (normalizedPath is null || !Directory.Exists(normalizedPath))
        {
            return new CleanupItemResult(item, succeeded: true, bytesFreed: 0, issues);
        }

        try
        {
            freedBytes = CleanDirectoryContents(new DirectoryInfo(normalizedPath), deleteRootDirectory: false, item.OnlyBeforeUtc, cancellationToken, issues);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            issues.Add($"Failed to clean '{item.Path}': {ex.Message}");
        }

        return new CleanupItemResult(item, issues.Count == 0, freedBytes, issues);
    }

    /// <summary>For the user's own files: moves the file to the Recycle Bin.</summary>
    public static CleanupItemResult RecycleFileItem(CleanupItem item)
    {
        var issues = new List<string>();

        var normalizedPath = NormalizePath(item.Path);
        if (IsRestrictedPath(normalizedPath))
        {
            issues.Add($"Skipping '{normalizedPath}' because it is a protected system file.");
            return new CleanupItemResult(item, succeeded: false, bytesFreed: 0, issues);
        }

        if (normalizedPath is null || !File.Exists(normalizedPath))
        {
            return new CleanupItemResult(item, succeeded: true, bytesFreed: 0, issues);
        }

        try
        {
            var length = new FileInfo(normalizedPath).Length;
            RecycleBin.Move(normalizedPath);
            return new CleanupItemResult(item, succeeded: true, bytesFreed: 0, issues, bytesRecycled: length);
        }
        catch (Exception ex)
        {
            issues.Add($"Unable to move '{item.Path}' to the Recycle Bin: {ex.Message}");
            return new CleanupItemResult(item, succeeded: false, bytesFreed: 0, issues);
        }
    }

    /// <summary>
    /// With an age limit, keeps what is newer, by creation time too because unpacked files carry old write times.
    /// Also keeps ".net", where running single-file .NET apps, this one included, unpack their libraries.
    /// </summary>
    private static bool MustStay(FileSystemInfo entry, DateTime? onlyBeforeUtc) =>
        onlyBeforeUtc is { } limit
        && (entry.CreationTimeUtc > limit
            || entry.LastWriteTimeUtc > limit
            || $"{entry.FullName}{Path.DirectorySeparatorChar}".Contains($"{Path.DirectorySeparatorChar}.net{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase));

    private static long CleanDirectoryContents(DirectoryInfo directory, bool deleteRootDirectory, DateTime? onlyBeforeUtc, CancellationToken cancellationToken, List<string> issues)
    {
        long freedBytes = 0;

        FileInfo[] files;
        try
        {
            files = directory.GetFiles();
        }
        catch (Exception ex)
        {
            issues.Add($"Unable to enumerate files in '{directory.FullName}': {ex.Message}");
            files = Array.Empty<FileInfo>();
        }

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!MustStay(file, onlyBeforeUtc))
            {
                freedBytes += DeleteFileSafe(file, issues);
            }
        }

        DirectoryInfo[] subDirectories;
        try
        {
            subDirectories = directory.GetDirectories();
        }
        catch (Exception ex)
        {
            issues.Add($"Unable to enumerate directories in '{directory.FullName}': {ex.Message}");
            subDirectories = Array.Empty<DirectoryInfo>();
        }

        foreach (var subDirectory in subDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsRestrictedPath(subDirectory.FullName))
            {
                issues.Add($"Skipping restricted path '{subDirectory.FullName}'.");
                continue;
            }

            if (IsReparsePoint(subDirectory))
            {
                issues.Add($"Skipping reparse point '{subDirectory.FullName}' to avoid deleting linked content.");
                continue;
            }

            // Ask first: emptying a folder changes its write time.
            var folderStays = MustStay(subDirectory, onlyBeforeUtc);
            freedBytes += CleanDirectoryContents(subDirectory, deleteRootDirectory: !folderStays, onlyBeforeUtc, cancellationToken, issues);
        }

        if (deleteRootDirectory)
        {
            TryDeleteDirectory(directory, issues);
        }

        return freedBytes;
    }

    private static long DeleteFileSafe(FileInfo file, List<string> issues)
    {
        try
        {
            var length = file.Length;
            if ((file.Attributes & FileAttributes.ReadOnly) != 0)
            {
                file.Attributes = FileAttributes.Normal;
            }

            file.Delete();
            return length;
        }
        catch (Exception ex)
        {
            issues.Add($"Unable to delete file '{file.FullName}': {ex.Message}");
            return 0;
        }
    }

    private static void TryDeleteDirectory(DirectoryInfo directory, List<string> issues)
    {
        if (IsRestrictedPath(directory.FullName))
        {
            issues.Add($"Skipping restricted directory '{directory.FullName}'.");
            return;
        }

        if (IsReparsePoint(directory))
        {
            issues.Add($"Skipping reparse point '{directory.FullName}'.");
            return;
        }

        try
        {
            if ((directory.Attributes & FileAttributes.ReadOnly) != 0)
            {
                directory.Attributes = FileAttributes.Normal;
            }

            // A file that could not be deleted is already reported, so its folder just stays.
            if (!directory.EnumerateFileSystemInfos().Any())
            {
                directory.Delete();
            }
        }
        catch (Exception ex)
        {
            issues.Add($"Unable to delete directory '{directory.FullName}': {ex.Message}");
        }
    }

    private static bool IsRestrictedPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return RestrictedRoots.Any(root => IsSameOrInside(path, root))
            && !CleanableSystemFolders.Any(folder => IsSameOrInside(path, folder));
    }

    public static string? NormalizePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(rawPath)).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return rawPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static string[] BuildRestrictedRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return;
            }

            var normalized = NormalizePath(candidate);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                roots.Add(normalized);
            }
        }

        Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.System));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86));
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows) ?? string.Empty, "WinSxS"));
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows) ?? string.Empty, "Installer"));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) ?? string.Empty, "WindowsApps"));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) ?? string.Empty, "WindowsApps"));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86));

        return roots.Where(root => !string.IsNullOrWhiteSpace(root)).ToArray();
    }

    private static string[] BuildCleanableSystemFolders()
    {
        var windows = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        return windows is null
            ? Array.Empty<string>()
            : new[] { Path.Combine(windows, "Temp"), Path.Combine(windows, "Minidump") };
    }

    private static string[] BuildSharedFolders()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        return new[]
            {
                Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86,
                Environment.SpecialFolder.CommonProgramFiles,
                Environment.SpecialFolder.CommonProgramFilesX86,
                Environment.SpecialFolder.CommonApplicationData,
                Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolder.DesktopDirectory,
                Environment.SpecialFolder.MyDocuments,
                Environment.SpecialFolder.MyPictures,
                Environment.SpecialFolder.MyMusic,
                Environment.SpecialFolder.MyVideos
            }
            .Select(Environment.GetFolderPath)
            .Append(profile)
            .Append(Path.Combine(profile, "Downloads"))
            .Append(Path.Combine(localAppData, "Programs"))
            .Select(NormalizePath)
            .OfType<string>()
            .ToArray();
    }

    private static bool IsReparsePoint(DirectoryInfo directory)
    {
        return (directory.Attributes & FileAttributes.ReparsePoint) != 0;
    }
}
