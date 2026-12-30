using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using SystemCleaner.Core.Abstractions;
using SystemCleaner.Core.Models;
using SystemCleaner.Core.Utilities;

namespace SystemCleaner.Core.Modules;

public sealed class DuplicateCleanupModule : ICleanupModule
{
    private readonly IReadOnlyList<DuplicateScanRule> _rules;

    public DuplicateCleanupModule(CleanupModuleInfo moduleInfo, IEnumerable<DuplicateScanRule> rules)
    {
        ModuleInfo = moduleInfo ?? throw new ArgumentNullException(nameof(moduleInfo));
        _rules = rules?.ToArray() ?? throw new ArgumentNullException(nameof(rules));
    }

    public CleanupModuleInfo ModuleInfo { get; }

    public Task<CleanupScanResult> ScanAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var files = new List<(FileInfo File, DuplicateScanRule Rule)>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rule in _rules)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var root = SafeResolve(rule.RootPathResolver);
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                {
                    continue;
                }

                foreach (var file in FileSystemHelper.EnumerateFiles(root))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (file.Length >= rule.MinimumSizeBytes && seenPaths.Add(file.FullName))
                    {
                        files.Add((file, rule));
                    }
                }
            }

            var ordered = FindDuplicates(files, cancellationToken)
                .OrderByDescending(item => item.SizeBytes)
                .Take(200)
                .ToArray();

            return new CleanupScanResult(ModuleInfo, ordered);
        }, cancellationToken);
    }

    public Task<CleanupExecutionResult> CleanAsync(IEnumerable<CleanupItem> items, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var results = new List<CleanupItemResult>();
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.Equals(item.Module.Id, ModuleInfo.Id, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // The kept copy may have been removed or changed since the scan, for example under Large Files.
                if (TryHash(item.Path) is { } hash && (item.KeptCopyPath is null || hash != TryHash(item.KeptCopyPath)))
                {
                    results.Add(new CleanupItemResult(item, succeeded: false, bytesFreed: 0, [$"Kept '{item.Path}': there is no longer an identical copy. Scan again."]));
                    continue;
                }

                results.Add(FileSystemHelper.RecycleFileItem(item));
            }

            return new CleanupExecutionResult(ModuleInfo, results);
        }, cancellationToken);
    }

    private IEnumerable<CleanupItem> FindDuplicates(IEnumerable<(FileInfo File, DuplicateScanRule Rule)> files, CancellationToken cancellationToken)
    {
        foreach (var sameSize in files.GroupBy(entry => entry.File.Length).Where(group => group.Count() > 1))
        {
            var sameContent = sameSize
                .Select(entry =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return (entry.File, entry.Rule, Hash: TryHash(entry.File.FullName));
                })
                .Where(entry => entry.Hash is not null)
                .GroupBy(entry => entry.Hash);

            foreach (var group in sameContent)
            {
                // Keep a filed copy over a downloaded one, then the oldest: it is most likely the original.
                var copies = group.OrderBy(entry => entry.Rule.RemoveFirst).ThenBy(entry => entry.File.CreationTimeUtc).ToArray();
                var kept = copies[0].File.FullName;
                foreach (var (file, rule, _) in copies.Skip(1))
                {
                    yield return new CleanupItem(
                        ModuleInfo,
                        $"{rule.DisplayName}: {file.Name}, same as {kept}",
                        file.FullName,
                        file.Length,
                        CleanupItemType.File,
                        keptCopyPath: kept);
                }
            }
        }
    }

    private static string? TryHash(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch
        {
            return null;
        }
    }

    private static string? SafeResolve(Func<string?> resolver)
    {
        try
        {
            return resolver.Invoke();
        }
        catch
        {
            return null;
        }
    }
}
