using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.Versioning;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using SystemCleaner.Core.Utilities;

namespace SystemCleaner.Core.Uninstall;

[SupportedOSPlatform("windows")]
public sealed class UninstallerService : IUninstallerService
{
    private readonly IReadOnlyList<ISoftwareInventoryProvider> _inventoryProviders;
    private readonly IBrowserExtensionProvider _extensionProvider;
    private readonly IReadOnlyList<IResidualScanner> _residualScanners;
    private readonly IReadOnlyList<IResidualCleanupHandler> _cleanupHandlers;

    public UninstallerService()
    {
        _inventoryProviders = new ISoftwareInventoryProvider[]
        {
            new RegistrySoftwareInventoryProvider()
        };

        _extensionProvider = new BrowserExtensionProvider();

        _residualScanners = new IResidualScanner[]
        {
            new FileResidualScanner(),
            new RegistryResidualScanner(),
            new ServiceResidualScanner(),
            new ScheduledTaskResidualScanner()
        };

        _cleanupHandlers = new IResidualCleanupHandler[]
        {
            new DirectoryCleanupHandler(),
            new FileCleanupHandler(),
            new RegistryCleanupHandler(),
            new ServiceCleanupHandler(),
            new ScheduledTaskCleanupHandler()
        };
    }

    public Task<InstalledSoftwareSnapshot> GetInstalledSoftwareAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var applications = new List<InstalledApplication>();
            var extensions = new List<BrowserExtensionInfo>();
            var insights = new List<SoftwareHealthInsight>();
            var issues = new List<string>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var provider in _inventoryProviders)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    foreach (var app in provider.Scan(cancellationToken, issues))
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (string.IsNullOrWhiteSpace(app.Name))
                        {
                            continue;
                        }

                        var identity = ResolveIdentity(app);
                        if (!seenKeys.Add(identity))
                        {
                            continue;
                        }

                        applications.Add(app);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    issues.Add($"{provider.Name} scan failed: {ex.Message}");
                }
            }

            try
            {
                foreach (var extension in _extensionProvider.Scan(cancellationToken, issues))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    extensions.Add(extension);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                issues.Add($"Browser extension scan failed: {ex.Message}");
            }

            applications.Sort(InstalledApplicationComparer.Instance);
            extensions.Sort(BrowserExtensionComparer.Instance);
            insights.AddRange(SoftwareHealthAnalyzer.Analyze(applications, extensions));

            return new InstalledSoftwareSnapshot(applications, extensions, insights, issues);
        }, cancellationToken);
    }

    public async Task<UninstallOperationResult> UninstallAsync(IEnumerable<InstalledApplication> targets, UninstallOptions options, CancellationToken cancellationToken = default)
    {
        if (targets is null)
        {
            throw new ArgumentNullException(nameof(targets));
        }

        var targetList = targets.Where(app => app is not null).DistinctBy(app => ResolveIdentity(app)).ToList();
        var messages = new List<string>();
        var failures = new List<string>();
        var successes = 0;
        var removedApps = new List<InstalledApplication>();

        if (options.CreateRestorePoint)
        {
            var restoreMessage = TryCreateRestorePoint();
            if (!string.IsNullOrWhiteSpace(restoreMessage))
            {
                messages.Add(restoreMessage);
            }
        }

        foreach (var app in targetList)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var command = ResolveCommand(app, options.Force);
                if (!string.IsNullOrWhiteSpace(command))
                {
                    var exitCode = await ExecuteUninstallCommandAsync(app, command, options.Force, cancellationToken).ConfigureAwait(false);
                    if (await WaitUntilRemovedAsync(app, exitCode, cancellationToken).ConfigureAwait(false))
                    {
                        messages.Add($"{app.Name}: Uninstalled.");
                        removedApps.Add(app);
                        successes++;
                    }
                    else
                    {
                        failures.Add($"{app.Name}: Still installed (uninstaller exit code {exitCode}). If its window is open, finish there and refresh. No leftovers were removed.");
                    }
                }
                else if (!options.Force)
                {
                    failures.Add($"{app.Name}: No uninstall command available.");
                    continue;
                }
                else
                {
                    messages.Add($"{app.Name}: No native uninstaller found. Relying on powerful cleanup.");
                    removedApps.Add(app);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failures.Add($"{app.Name}: {ex.Message}");
            }
        }

        if (options.ResidualCleanupMode != ResidualCleanupMode.None)
        {
            var residuals = await FindResidualItemsAsync(removedApps, cancellationToken).ConfigureAwait(false);
            if (residuals.Count > 0)
            {
                messages.Add($"Powerful scan detected {residuals.Count} residual item(s).");

                if (options.ResidualCleanupMode == ResidualCleanupMode.Cleanup)
                {
                    var cleanupResult = await CleanupResidualItemsAsync(residuals, options.CreateCleanupOptions(), cancellationToken).ConfigureAwait(false);
                    messages.AddRange(cleanupResult.Messages);
                    if (cleanupResult.Failed > 0)
                    {
                        failures.Add($"Residual cleanup encountered {cleanupResult.Failed} failure(s).");
                    }
                }
            }
        }

        return new UninstallOperationResult(successes, failures.Count, messages.Concat(failures).ToArray());
    }

    public Task<IReadOnlyList<ResidualItem>> FindResidualItemsAsync(IEnumerable<InstalledApplication> applications, CancellationToken cancellationToken = default)
    {
        if (applications is null)
        {
            throw new ArgumentNullException(nameof(applications));
        }

        return Task.Run(() =>
        {
            var results = new List<ResidualItem>();
            var issues = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var apps = applications.Where(app => app is not null).ToArray();
            var targets = apps.Select(ResolveIdentity).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var otherApps = _inventoryProviders
                .SelectMany(provider => provider.Scan(cancellationToken, issues))
                .Where(app => !targets.Contains(ResolveIdentity(app)))
                .ToArray();
            var otherLocations = otherApps.Select(app => FileSystemHelper.NormalizePath(app.InstallLocation)).OfType<string>().ToArray();

            foreach (var app in apps)
            {
                cancellationToken.ThrowIfCancellationRequested();

                foreach (var scanner in _residualScanners)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    try
                    {
                        foreach (var residual in scanner.Scan(app, ResidualNames.For(app, otherApps), cancellationToken, issues))
                        {
                            // A folder another installed app lives in is not a leftover.
                            if (residual.Kind == ResidualItemKind.Directory
                                && otherLocations.Any(location => FileSystemHelper.IsSameOrInside(location, residual.Path)))
                            {
                                continue;
                            }

                            var key = $"{residual.Kind}:{residual.Path}";
                            if (seen.Add(key))
                            {
                                results.Add(residual);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        issues.Add($"{scanner.Name} failed for {app.Name}: {ex.Message}");
                    }
                }
            }

            var ordered = results
                .OrderBy(item => item.ApplicationName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.Kind)
                .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            return (IReadOnlyList<ResidualItem>)ordered;
        }, cancellationToken);
    }

    public Task<ResidualCleanupResult> CleanupResidualItemsAsync(IEnumerable<ResidualItem> residualItems, CancellationToken cancellationToken = default)
    {
        return CleanupResidualItemsAsync(residualItems, ResidualCleanupOptions.Default, cancellationToken);
    }

    public Task<ResidualCleanupResult> CleanupResidualItemsAsync(IEnumerable<ResidualItem> residualItems, ResidualCleanupOptions options, CancellationToken cancellationToken = default)
    {
        if (residualItems is null)
        {
            throw new ArgumentNullException(nameof(residualItems));
        }

        return Task.Run(() =>
        {
            var removed = 0;
            var failed = 0;
            var messages = new List<string>();

            foreach (var item in residualItems)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item is null)
                {
                    continue;
                }

                var handler = _cleanupHandlers.FirstOrDefault(h => h.CanHandle(item.Kind));
                if (handler is null)
                {
                    failed++;
                    messages.Add($"{item.ApplicationName}: No cleanup handler for {item.Kind}.");
                    continue;
                }

                try
                {
                    var outcome = handler.Cleanup(item, options);
                    if (outcome)
                    {
                        removed++;
                        messages.Add($"{item.ApplicationName}: Removed {item.Kind} → {item.Path}.");
                    }
                    else
                    {
                        messages.Add($"{item.ApplicationName}: {item.Path} already removed.");
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    messages.Add($"{item.ApplicationName}: Failed to remove {item.Path} - {ex.Message}");
                }
            }

            return new ResidualCleanupResult(removed, failed, messages);
        }, cancellationToken);
    }

    public Task<bool> RemoveBrowserExtensionAsync(BrowserExtensionInfo extension, CancellationToken cancellationToken = default)
    {
        if (extension is null)
        {
            throw new ArgumentNullException(nameof(extension));
        }

        return Task.Run(() =>
        {
            if (!extension.CanRemove)
            {
                return false;
            }

            try
            {
                // Chrome and Edge extensions are not deleted here: that can corrupt the browser profile.
                if (File.Exists(extension.Location) &&
                    extension.Location.EndsWith(".xpi", StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(extension.Location);
                    return true;
                }

                return false;
            }
            catch
            {
                return false;
            }
        }, cancellationToken);
    }

    private static string ResolveIdentity(InstalledApplication app)
    {
        if (!string.IsNullOrWhiteSpace(app.RegistryKeyPath))
        {
            return app.RegistryKeyPath;
        }

        var builder = new StringBuilder();
        builder.Append(app.Name);
        builder.Append('|');
        builder.Append(app.Publisher);
        builder.Append('|');
        builder.Append(app.Version);
        return builder.ToString();
    }

    private static string? ResolveCommand(InstalledApplication app, bool force)
    {
        if (!string.IsNullOrWhiteSpace(app.QuietUninstallCommand))
        {
            return Environment.ExpandEnvironmentVariables(app.QuietUninstallCommand);
        }

        if (!string.IsNullOrWhiteSpace(app.UninstallCommand))
        {
            return Environment.ExpandEnvironmentVariables(app.UninstallCommand);
        }

        if (force && !string.IsNullOrWhiteSpace(app.ProductCode))
        {
            return $"msiexec.exe /X{app.ProductCode} /qn";
        }

        return null;
    }

    private static async Task<int> ExecuteUninstallCommandAsync(InstalledApplication app, string command, bool force, CancellationToken cancellationToken)
    {
        var (fileName, arguments) = UninstallCommand.Split(command);

        // The shell shows the administrator prompt when the uninstaller needs one.
        using var process = Process.Start(new ProcessStartInfo(fileName, arguments) { UseShellExecute = true })
            ?? throw new InvalidOperationException("Unable to start the uninstaller.");

        var timeout = TimeSpan.FromMinutes(force ? 5 : 12);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // It is left running: stopping an uninstaller halfway can break the app for good.
            throw new System.TimeoutException($"The uninstaller is still running after {timeout.TotalMinutes:F0} minutes. Finish it, then refresh.");
        }

        return process.ExitCode;
    }

    /// <summary>
    /// An app counts as removed when its uninstall entry is gone. The exit code alone is not proof:
    /// many uninstallers hand over to a second process and exit at once, or exit normally after a cancel.
    /// </summary>
    private static async Task<bool> WaitUntilRemovedAsync(InstalledApplication app, int exitCode, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(exitCode == 0 ? 30 : 0);
        while (RegistryKeyExists(app.RegistryKeyPath))
        {
            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }

            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private static bool RegistryKeyExists(string path)
    {
        if (!RegistryTarget.TryParse(path, out var hive, out var keyPath, out _))
        {
            return false;
        }

        using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = baseKey.OpenSubKey(keyPath);
        return key is not null;
    }

    private static string TryCreateRestorePoint()
    {
        try
        {
            using var restoreClass = new ManagementClass("SystemRestore");
            var inParams = restoreClass.GetMethodParameters("CreateRestorePoint");
            inParams["Description"] = "System Cleaner Uninstall";
            inParams["RestorePointType"] = 12; // Modify Settings
            inParams["EventType"] = 100;
            restoreClass.InvokeMethod("CreateRestorePoint", inParams, null);
            return "System restore point created.";
        }
        catch (Exception ex)
        {
            return $"Restore point creation failed: {ex.Message}";
        }
    }

    private interface ISoftwareInventoryProvider
    {
        string Name { get; }

        IEnumerable<InstalledApplication> Scan(CancellationToken cancellationToken, IList<string> issues);
    }

    private sealed class RegistrySoftwareInventoryProvider : ISoftwareInventoryProvider
    {
        // All paths are read in the 64-bit view, so a path means the same key when it is deleted later.
        private static readonly (RegistryHive Hive, string Path)[] RegistryLocations =
        {
            (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")
        };

        public string Name => "Registry";

        public IEnumerable<InstalledApplication> Scan(CancellationToken cancellationToken, IList<string> issues)
        {
            foreach (var location in RegistryLocations)
            {
                cancellationToken.ThrowIfCancellationRequested();

                List<InstalledApplication> entries;
                try
                {
                    entries = EnumerateLocation(location, cancellationToken);
                }
                catch (Exception ex)
                {
                    issues.Add($"Registry scan failed for {location.Hive}\\{location.Path}: {ex.Message}");
                    continue;
                }

                foreach (var entry in entries)
                {
                    yield return entry;
                }
            }
        }

        private static List<InstalledApplication> EnumerateLocation((RegistryHive Hive, string Path) location, CancellationToken token)
        {
            var results = new List<InstalledApplication>();

            using var baseKey = RegistryKey.OpenBaseKey(location.Hive, RegistryView.Registry64);
            using var uninstallKey = baseKey.OpenSubKey(location.Path);
            if (uninstallKey is null)
            {
                return results;
            }

            foreach (var subKeyName in uninstallKey.GetSubKeyNames())
            {
                token.ThrowIfCancellationRequested();

                using var appKey = uninstallKey.OpenSubKey(subKeyName);
                if (appKey is null)
                {
                    continue;
                }

                var displayName = Convert.ToString(appKey.GetValue("DisplayName"));
                if (string.IsNullOrWhiteSpace(displayName))
                {
                    continue;
                }

                var systemComponent = appKey.GetValue("SystemComponent") is 1;
                if (systemComponent)
                {
                    continue;
                }

                var publisher = Convert.ToString(appKey.GetValue("Publisher")) ?? string.Empty;
                var version = Convert.ToString(appKey.GetValue("DisplayVersion")) ?? string.Empty;
                var installLocation = Convert.ToString(appKey.GetValue("InstallLocation"));
                var uninstallString = Convert.ToString(appKey.GetValue("UninstallString"));
                var quietUninstallString = Convert.ToString(appKey.GetValue("QuietUninstallString"));
                var productCode = Guid.TryParse(subKeyName, out _) ? subKeyName : null;
                var estimatedSize = TryReadEstimatedSize(appKey);
                var installDate = TryParseInstallDate(Convert.ToString(appKey.GetValue("InstallDate")));
                var registryPath = $"{RegistryTarget.HiveName(location.Hive)}\\{location.Path}\\{subKeyName}";

                results.Add(new InstalledApplication(
                    displayName,
                    publisher,
                    version,
                    installLocation,
                    uninstallString,
                    quietUninstallString,
                    productCode,
                    registryPath,
                    systemComponent,
                    installDate,
                    estimatedSize,
                    LooksLikeWindowsApp(installLocation, uninstallString, quietUninstallString)));
            }

            return results;
        }

        private static long? TryReadEstimatedSize(RegistryKey key)
        {
            try
            {
                var value = key.GetValue("EstimatedSize");
                if (value is int intValue)
                {
                    return (long)intValue * 1024L;
                }

                if (value is long longValue)
                {
                    return longValue * 1024L;
                }
            }
            catch
            {
            }

            return null;
        }

        private static DateTime? TryParseInstallDate(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            if (DateTime.TryParseExact(raw, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                return parsed;
            }

            if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
            {
                return parsed;
            }

            return null;
        }

        private static bool LooksLikeWindowsApp(string? installLocation, string? uninstallString, string? quietUninstallString)
        {
            if (!string.IsNullOrWhiteSpace(installLocation) && installLocation.IndexOf("WindowsApps", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(uninstallString) && uninstallString.IndexOf("AppXDeploymentClient", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(quietUninstallString) && quietUninstallString.IndexOf("AppXDeploymentClient", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            return false;
        }
    }

    private interface IBrowserExtensionProvider
    {
        IEnumerable<BrowserExtensionInfo> Scan(CancellationToken cancellationToken, IList<string> issues);
    }

    private sealed class BrowserExtensionProvider : IBrowserExtensionProvider
    {
        public IEnumerable<BrowserExtensionInfo> Scan(CancellationToken cancellationToken, IList<string> issues)
        {
            foreach (var scope in new[]
            {
                Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolder.ApplicationData
            })
            {
                string root;
                try
                {
                    root = Environment.GetFolderPath(scope);
                }
                catch (Exception ex)
                {
                    issues.Add($"Unable to resolve {scope}: {ex.Message}");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                {
                    continue;
                }

                foreach (var item in EnumerateChrome(root, cancellationToken, issues))
                {
                    yield return item;
                }

                foreach (var item in EnumerateEdge(root, cancellationToken, issues))
                {
                    yield return item;
                }

                foreach (var item in EnumerateFirefox(root, cancellationToken, issues))
                {
                    yield return item;
                }
            }
        }

        private static IEnumerable<BrowserExtensionInfo> EnumerateChrome(string root, CancellationToken token, IList<string> issues)
        {
            var extensionsPath = Path.Combine(root, "Google", "Chrome", "User Data");
            if (!Directory.Exists(extensionsPath))
            {
                yield break;
            }

            foreach (var profileDir in Directory.EnumerateDirectories(extensionsPath, "*", SearchOption.TopDirectoryOnly))
            {
                token.ThrowIfCancellationRequested();

                var extensionDir = Path.Combine(profileDir, "Extensions");
                if (!Directory.Exists(extensionDir))
                {
                    continue;
                }

                foreach (var extension in Directory.EnumerateDirectories(extensionDir))
                {
                    token.ThrowIfCancellationRequested();
                    var name = TryReadManifestName(extension, issues) ?? Path.GetFileName(extension);
                    yield return new BrowserExtensionInfo("Chrome", name ?? "Unknown", extension, canRemove: true, flagged: false);
                }
            }
        }

        private static IEnumerable<BrowserExtensionInfo> EnumerateEdge(string root, CancellationToken token, IList<string> issues)
        {
            var extensionsPath = Path.Combine(root, "Microsoft", "Edge", "User Data");
            if (!Directory.Exists(extensionsPath))
            {
                yield break;
            }

            foreach (var profileDir in Directory.EnumerateDirectories(extensionsPath, "*", SearchOption.TopDirectoryOnly))
            {
                token.ThrowIfCancellationRequested();
                var extensionDir = Path.Combine(profileDir, "Extensions");
                if (!Directory.Exists(extensionDir))
                {
                    continue;
                }

                foreach (var extension in Directory.EnumerateDirectories(extensionDir))
                {
                    token.ThrowIfCancellationRequested();
                    var name = TryReadManifestName(extension, issues) ?? Path.GetFileName(extension);
                    yield return new BrowserExtensionInfo("Edge", name ?? "Unknown", extension, canRemove: true, flagged: false);
                }
            }
        }

        private static IEnumerable<BrowserExtensionInfo> EnumerateFirefox(string root, CancellationToken token, IList<string> issues)
        {
            var extensionsPath = Path.Combine(root, "Mozilla", "Firefox", "Profiles");
            if (!Directory.Exists(extensionsPath))
            {
                yield break;
            }

            foreach (var profileDir in Directory.EnumerateDirectories(extensionsPath, "*.default*", SearchOption.TopDirectoryOnly))
            {
                token.ThrowIfCancellationRequested();
                var extensionDir = Path.Combine(profileDir, "extensions");
                if (!Directory.Exists(extensionDir))
                {
                    continue;
                }

                foreach (var extensionFile in Directory.EnumerateFiles(extensionDir, "*.xpi"))
                {
                    token.ThrowIfCancellationRequested();
                    var name = Path.GetFileNameWithoutExtension(extensionFile) ?? "Unknown";
                    yield return new BrowserExtensionInfo("Firefox", name, extensionFile, canRemove: true, flagged: false);
                }
            }
        }

        private static string? TryReadManifestName(string extensionPath, IList<string> issues)
        {
            var manifestPath = Path.Combine(extensionPath, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                foreach (var dir in Directory.GetDirectories(extensionPath))
                {
                    manifestPath = Path.Combine(dir, "manifest.json");
                    if (File.Exists(manifestPath))
                    {
                        break;
                    }
                }

                if (!File.Exists(manifestPath))
                {
                    return null;
                }
            }

            try
            {
                using var stream = File.OpenRead(manifestPath);
                using var document = JsonDocument.Parse(stream);
                if (document.RootElement.TryGetProperty("name", out var nameProperty))
                {
                    var value = nameProperty.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        return value.StartsWith("__MSG_", StringComparison.Ordinal)
                            ? TryReadLocalizedName(manifestPath, document.RootElement, value)
                            : value;
                    }
                }
            }
            catch (Exception ex)
            {
                issues.Add($"Manifest read failed for {manifestPath}: {ex.Message}");
            }

            return null;
        }
    }

    /// <summary>
    /// Store extensions keep their name in a language file and only put "__MSG_key__" in the manifest.
    /// </summary>
    private static string? TryReadLocalizedName(string manifestPath, JsonElement manifest, string placeholder)
    {
        var key = placeholder["__MSG_".Length..].TrimEnd('_');
        if (!manifest.TryGetProperty("default_locale", out var locale) || Path.GetDirectoryName(manifestPath) is not { } folder)
        {
            return null;
        }

        using var stream = File.OpenRead(Path.Combine(folder, "_locales", locale.GetString() ?? "en", "messages.json"));
        using var messages = JsonDocument.Parse(stream);
        return messages.RootElement.EnumerateObject()
            .Where(entry => entry.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Value.GetProperty("message").GetString())
            .FirstOrDefault();
    }

    private interface IResidualScanner
    {
        string Name { get; }

        IEnumerable<ResidualItem> Scan(InstalledApplication app, string[] names, CancellationToken cancellationToken, ICollection<string> issues);
    }

    private sealed class FileResidualScanner : IResidualScanner
    {
        private static readonly (Func<string?> PathFactory, string Source)[] BaseDirectories =
        {
            (() => GetFolderPathSafe(Environment.SpecialFolder.LocalApplicationData), "AppData (Local)"),
            (() => GetFolderPathSafe(Environment.SpecialFolder.ApplicationData), "AppData (Roaming)"),
            (() => GetFolderPathSafe(Environment.SpecialFolder.CommonApplicationData), "ProgramData"),
            (() => GetFolderPathSafe(Environment.SpecialFolder.ProgramFiles), "Program Files"),
            (() => GetFolderPathSafe(Environment.SpecialFolder.ProgramFilesX86), "Program Files (x86)")
        };

        public string Name => "File System";

        public IEnumerable<ResidualItem> Scan(InstalledApplication app, string[] names, CancellationToken cancellationToken, ICollection<string> issues)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(app.InstallLocation))
            {
                var normalized = FileSystemHelper.NormalizePath(app.InstallLocation);
                if (!string.IsNullOrWhiteSpace(normalized) && Directory.Exists(normalized) && !FileSystemHelper.IsSharedFolder(normalized) && seen.Add(normalized))
                {
                    yield return ResidualItem.Directory(app.Name, normalized, "Install Location", ResidualSize.OfDirectory(normalized));
                }
            }

            foreach (var (pathFactory, source) in BaseDirectories)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var root = pathFactory();
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                {
                    continue;
                }

                IEnumerable<string> candidates;
                try
                {
                    candidates = Directory.EnumerateDirectories(root);
                }
                catch (Exception ex)
                {
                    issues.Add($"File scan failed for {root}: {ex.Message}");
                    continue;
                }

                foreach (var directory in candidates)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var name = Path.GetFileName(directory) ?? string.Empty;
                    if (!names.Contains(ResidualNames.Normalize(name)))
                    {
                        continue;
                    }

                    var normalizedPath = FileSystemHelper.NormalizePath(directory);
                    if (string.IsNullOrWhiteSpace(normalizedPath) || FileSystemHelper.IsSharedFolder(normalizedPath) || !seen.Add(normalizedPath))
                    {
                        continue;
                    }

                    yield return ResidualItem.Directory(app.Name, normalizedPath, source, ResidualSize.OfDirectory(normalizedPath));
                }

                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly);
                }
                catch
                {
                    continue;
                }

                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!names.Contains(ResidualNames.Normalize(Path.GetFileNameWithoutExtension(file))))
                    {
                        continue;
                    }

                    var normalizedPath = FileSystemHelper.NormalizePath(file);
                    if (string.IsNullOrWhiteSpace(normalizedPath) || !seen.Add(normalizedPath))
                    {
                        continue;
                    }

                    yield return ResidualItem.File(app.Name, normalizedPath, source, ResidualSize.OfFile(normalizedPath));
                }
            }
        }

        private static string? GetFolderPathSafe(Environment.SpecialFolder folder)
        {
            try
            {
                return Environment.GetFolderPath(folder);
            }
            catch
            {
                return null;
            }
        }
    }

    private sealed class RegistryResidualScanner : IResidualScanner
    {
        // Keys of Windows itself, or of every app at once.
        private static readonly string[] SkippedVendors = { "Microsoft", "Classes", "Policies", "WOW6432Node" };

        public string Name => "Registry";

        public IEnumerable<ResidualItem> Scan(InstalledApplication app, string[] names, CancellationToken cancellationToken, ICollection<string> issues)
        {
            if (RegistryKeyExists(app.RegistryKeyPath))
            {
                yield return ResidualItem.RegistryKey(app.Name, app.RegistryKeyPath, "Uninstall entry");
            }

            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);

                foreach (var root in new[] { @"SOFTWARE", @"SOFTWARE\WOW6432Node" })
                {
                    // Apps keep their settings in SOFTWARE\App or SOFTWARE\Vendor\App.
                    foreach (var vendor in SubKeyNames(baseKey, root).Except(SkippedVendors, StringComparer.OrdinalIgnoreCase))
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        var vendorPath = $"{root}\\{vendor}";
                        if (names.Contains(ResidualNames.Normalize(vendor)))
                        {
                            yield return ResidualItem.RegistryKey(app.Name, $"{RegistryTarget.HiveName(hive)}\\{vendorPath}", "Registry");
                            continue;
                        }

                        foreach (var product in SubKeyNames(baseKey, vendorPath).Where(product => names.Contains(ResidualNames.Normalize(product))))
                        {
                            yield return ResidualItem.RegistryKey(app.Name, $"{RegistryTarget.HiveName(hive)}\\{vendorPath}\\{product}", "Registry");
                        }
                    }

                    var runPath = $@"{root}\Microsoft\Windows\CurrentVersion\Run";
                    foreach (var valueName in ValuesInside(baseKey, runPath, app.InstallLocation))
                    {
                        yield return ResidualItem.RegistryValue(app.Name, $"{RegistryTarget.HiveName(hive)}\\{runPath}::{valueName}", "Startup entry");
                    }
                }
            }
        }

        private static string[] SubKeyNames(RegistryKey baseKey, string path)
        {
            try
            {
                using var key = baseKey.OpenSubKey(path);
                return key?.GetSubKeyNames() ?? Array.Empty<string>();
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                return Array.Empty<string>();
            }
        }

        private static string[] ValuesInside(RegistryKey baseKey, string path, string? installLocation)
        {
            var folder = FileSystemHelper.NormalizePath(installLocation);
            if (folder is null || FileSystemHelper.IsSharedFolder(folder))
            {
                return Array.Empty<string>();
            }

            using var key = baseKey.OpenSubKey(path);
            return key?.GetValueNames()
                .Where(name => key.GetValue(name) is string command && command.TrimStart('"').StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase))
                .ToArray() ?? Array.Empty<string>();
        }
    }

    private sealed class ServiceResidualScanner : IResidualScanner
    {
        public string Name => "Windows Services";

        public IEnumerable<ResidualItem> Scan(InstalledApplication app, string[] names, CancellationToken cancellationToken, ICollection<string> issues)
        {
            ServiceController[] services;
            try
            {
                services = ServiceController.GetServices();
            }
            catch (Exception ex)
            {
                issues.Add($"Service enumeration failed: {ex.Message}");
                yield break;
            }

            foreach (var service in services)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (names.Contains(ResidualNames.Normalize(service.ServiceName)) || names.Contains(ResidualNames.Normalize(service.DisplayName)))
                {
                    yield return ResidualItem.Service(app.Name, service.ServiceName, "Service Controller");
                }
            }
        }
    }

    private sealed class ScheduledTaskResidualScanner : IResidualScanner
    {
        public string Name => "Scheduled Tasks";

        public IEnumerable<ResidualItem> Scan(InstalledApplication app, string[] names, CancellationToken cancellationToken, ICollection<string> issues)
        {
            var systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.System);
            if (string.IsNullOrWhiteSpace(systemRoot))
            {
                yield break;
            }

            var tasksRoot = Path.Combine(systemRoot, "Tasks");
            if (!Directory.Exists(tasksRoot))
            {
                tasksRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "Tasks");
                if (!Directory.Exists(tasksRoot))
                {
                    yield break;
                }
            }

            foreach (var taskFile in FileSystemHelper.EnumerateFiles(tasksRoot).Select(file => file.FullName))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!names.Contains(ResidualNames.Normalize(Path.GetFileName(taskFile))))
                {
                    continue;
                }

                yield return ResidualItem.ScheduledTask(app.Name, taskFile, "Scheduled Task");
            }
        }
    }

    private interface IResidualCleanupHandler
    {
        bool CanHandle(ResidualItemKind kind);

        bool Cleanup(ResidualItem item, ResidualCleanupOptions options);
    }

    private sealed class DirectoryCleanupHandler : IResidualCleanupHandler
    {
        public bool CanHandle(ResidualItemKind kind) => kind == ResidualItemKind.Directory;

        public bool Cleanup(ResidualItem item, ResidualCleanupOptions options)
        {
            if (FileSystemHelper.IsSharedFolder(item.Path))
            {
                throw new InvalidOperationException("this folder is shared with other apps or Windows.");
            }

            if (Directory.Exists(item.Path))
            {
                Directory.Delete(item.Path, recursive: true);
                return true;
            }

            return false;
        }
    }

    private sealed class FileCleanupHandler : IResidualCleanupHandler
    {
        public bool CanHandle(ResidualItemKind kind) => kind == ResidualItemKind.File;

        public bool Cleanup(ResidualItem item, ResidualCleanupOptions options)
        {
            if (File.Exists(item.Path))
            {
                if (options.ShredFiles)
                {
                    ShredFile(item.Path);
                }
                else
                {
                    File.Delete(item.Path);
                }

                return true;
            }

            return false;
        }

        private static void ShredFile(string path)
        {
            var fileInfo = new FileInfo(path);
            if (!fileInfo.Exists)
            {
                return;
            }

            var length = fileInfo.Length;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
            var random = new Random();
            Span<byte> buffer = stackalloc byte[8192];

            for (var pass = 0; pass < 3; pass++)
            {
                stream.Position = 0;
                var remaining = length;
                while (remaining > 0)
                {
                    random.NextBytes(buffer);
                    var toWrite = (int)Math.Min(buffer.Length, remaining);
                    stream.Write(buffer[..toWrite]);
                    remaining -= toWrite;
                }
                stream.Flush(true);
            }

            stream.Close();
            File.Delete(path);
        }
    }

    private sealed class RegistryCleanupHandler : IResidualCleanupHandler
    {
        public bool CanHandle(ResidualItemKind kind) => kind == ResidualItemKind.RegistryKey || kind == ResidualItemKind.RegistryValue;

        public bool Cleanup(ResidualItem item, ResidualCleanupOptions options)
        {
            if (!RegistryTarget.TryParse(item.Path, out var hive, out var keyPath, out var valueName))
            {
                throw new InvalidOperationException("the registry path is not valid.");
            }

            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(keyPath, writable: valueName is not null);
            if (key is null || (valueName is not null && key.GetValue(valueName) is null))
            {
                return false;
            }

            if (valueName is not null)
            {
                key.DeleteValue(valueName);
            }
            else
            {
                baseKey.DeleteSubKeyTree(keyPath);
            }

            return true;
        }
    }

    private static void RunTool(string fileName, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(fileName, arguments) { UseShellExecute = false, CreateNoWindow = true })
            ?? throw new InvalidOperationException($"{fileName} did not start.");

        if (!process.WaitForExit(30000))
        {
            throw new System.TimeoutException($"{fileName} did not finish.");
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{fileName} failed with code {process.ExitCode}. Administrator rights may be needed.");
        }
    }

    private sealed class ServiceCleanupHandler : IResidualCleanupHandler
    {
        public bool CanHandle(ResidualItemKind kind) => kind == ResidualItemKind.Service;

        public bool Cleanup(ResidualItem item, ResidualCleanupOptions options)
        {
            try
            {
                RunTool("sc.exe", "stop", item.Path);
            }
            catch (InvalidOperationException)
            {
                // Not running: it can still be deleted.
            }

            RunTool("sc.exe", "delete", item.Path);
            return true;
        }
    }

    private sealed class ScheduledTaskCleanupHandler : IResidualCleanupHandler
    {
        public bool CanHandle(ResidualItemKind kind) => kind == ResidualItemKind.ScheduledTask;

        public bool Cleanup(ResidualItem item, ResidualCleanupOptions options)
        {
            // The file path below System32\Tasks is the task's own name, folders included.
            var tasksRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "Tasks");
            RunTool("schtasks.exe", "/Delete", "/TN", "\\" + Path.GetRelativePath(tasksRoot, item.Path), "/F");
            return true;
        }
    }

    private static class RegistryTarget
    {
        public static string HiveName(RegistryHive hive) =>
            hive == RegistryHive.CurrentUser ? "HKEY_CURRENT_USER" : "HKEY_LOCAL_MACHINE";

        /// <summary>
        /// Reads "HKEY_...\key" or "HKEY_...\key::value". An unknown hive is refused, never guessed.
        /// </summary>
        public static bool TryParse(string raw, out RegistryHive hive, out string keyPath, out string? valueName)
        {
            var parts = raw.Split("::", 2);
            valueName = parts.Length == 2 ? parts[1] : null;

            var separator = parts[0].IndexOf('\\');
            var hiveName = separator < 0 ? string.Empty : parts[0][..separator];
            keyPath = parts[0][(separator + 1)..];
            hive = hiveName == HiveName(RegistryHive.CurrentUser) ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;

            return hiveName == HiveName(hive) && keyPath.Length > 0;
        }
    }

    private static class ResidualSize
    {
        public static long? OfDirectory(string path)
        {
            try
            {
                return FileSystemHelper.EnumerateFiles(path).Sum(file => file.Length);
            }
            catch (IOException)
            {
                return null;
            }
        }

        public static long? OfFile(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : null;
        }
    }

    private static class InstalledApplicationComparer
    {
        public static IComparer<InstalledApplication> Instance { get; } = new NameComparer();

        private sealed class NameComparer : IComparer<InstalledApplication>
        {
            public int Compare(InstalledApplication? x, InstalledApplication? y)
            {
                return string.Compare(x?.Name, y?.Name, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private static class BrowserExtensionComparer
    {
        public static IComparer<BrowserExtensionInfo> Instance { get; } = new ExtensionComparer();

        private sealed class ExtensionComparer : IComparer<BrowserExtensionInfo>
        {
            public int Compare(BrowserExtensionInfo? x, BrowserExtensionInfo? y)
            {
                var browserCompare = string.Compare(x?.Browser, y?.Browser, StringComparison.OrdinalIgnoreCase);
                if (browserCompare != 0)
                {
                    return browserCompare;
                }

                return string.Compare(x?.Name, y?.Name, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private static class SoftwareHealthAnalyzer
    {
        public static IEnumerable<SoftwareHealthInsight> Analyze(IReadOnlyCollection<InstalledApplication> applications, IReadOnlyCollection<BrowserExtensionInfo> extensions)
        {
            var insights = new List<SoftwareHealthInsight>();

            if (extensions.Count > 0)
            {
                insights.Add(new SoftwareHealthInsight(
                    "Browser extensions detected",
                    $"{extensions.Count} extension(s) installed across Chrome, Edge, or Firefox.",
                    SoftwareHealthSeverity.Info));
            }

            var incompleteUninstallers = applications.Count(app => string.IsNullOrWhiteSpace(app.UninstallCommand) && string.IsNullOrWhiteSpace(app.QuietUninstallCommand));
            if (incompleteUninstallers > 0)
            {
                insights.Add(new SoftwareHealthInsight(
                    "Incomplete uninstallers",
                    $"{incompleteUninstallers} application(s) do not expose an uninstall command.",
                    SoftwareHealthSeverity.Warning));
            }

            var legacyApps = applications.Count(app => app.InstallDate.HasValue && app.InstallDate.Value < DateTime.Now.AddYears(-3));
            if (legacyApps > 0)
            {
                insights.Add(new SoftwareHealthInsight(
                    "Legacy software",
                    $"{legacyApps} application(s) were installed over three years ago.",
                    SoftwareHealthSeverity.Info));
            }

            var largeApps = applications.Where(app => app.EstimatedSizeBytes.HasValue && app.EstimatedSizeBytes.Value > 2L * 1024 * 1024 * 1024).ToList();
            if (largeApps.Count > 0)
            {
                var names = string.Join(", ", largeApps.Take(5).Select(app => app.Name));
                insights.Add(new SoftwareHealthInsight(
                    "Large disk usage",
                    $"Large applications detected: {names}.",
                    SoftwareHealthSeverity.Info));
            }

            return insights;
        }
    }
}
