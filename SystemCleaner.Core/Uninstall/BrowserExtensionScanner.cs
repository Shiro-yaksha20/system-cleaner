using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace SystemCleaner.Core.Uninstall;

internal static class BrowserExtensionScanner
{
    private static readonly (string Browser, string[] UserData)[] ChromiumBrowsers =
    {
        ("Chrome", new[] { "Google", "Chrome", "User Data" }),
        ("Edge", new[] { "Microsoft", "Edge", "User Data" }),
        ("Brave", new[] { "BraveSoftware", "Brave-Browser", "User Data" })
    };

    public static IReadOnlyList<BrowserExtensionInfo> Scan(string localAppData, string roamingAppData, ICollection<string> issues, CancellationToken cancellationToken = default)
    {
        var found = new List<BrowserExtensionInfo>();

        foreach (var (browser, userData) in ChromiumBrowsers)
        {
            ForEachProfile(Path.Combine([localAppData, .. userData]), "Extensions", (_, extensions) =>
            {
                foreach (var extension in Directory.EnumerateDirectories(extensions))
                {
                    // canRemove lets the page explain where to remove it: deleting the folder can damage the browser profile.
                    found.Add(new BrowserExtensionInfo(browser, ReadManifestName(extension, issues) ?? Path.GetFileName(extension), extension, canRemove: true, flagged: false));
                }
            });
        }

        ForEachProfile(Path.Combine(roamingAppData, "Mozilla", "Firefox", "Profiles"), "extensions", (profile, extensions) =>
        {
            var names = ReadFirefoxNames(Path.Combine(profile, "extensions.json"), issues);
            foreach (var file in Directory.EnumerateFiles(extensions, "*.xpi"))
            {
                var id = Path.GetFileNameWithoutExtension(file);
                found.Add(new BrowserExtensionInfo("Firefox", names.GetValueOrDefault(id, id), file, canRemove: true, flagged: false));
            }
        });

        return found;

        void ForEachProfile(string root, string extensionFolder, Action<string, string> read)
        {
            if (!Directory.Exists(root))
            {
                return;
            }

            foreach (var profile in Directory.GetDirectories(root))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var extensions = Path.Combine(profile, extensionFolder);
                if (!Directory.Exists(extensions))
                {
                    continue;
                }

                try
                {
                    read(profile, extensions);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The other profiles and browsers can still be read.
                    issues.Add($"Extensions in {profile} could not be read: {ex.Message}");
                }
            }
        }
    }

    private static string? ReadManifestName(string extension, ICollection<string> issues)
    {
        // The manifest is in a folder named after the version. During an update there can be two.
        var folder = Directory.GetDirectories(extension).Append(extension).FirstOrDefault(path => File.Exists(Path.Combine(path, "manifest.json")));
        if (folder is null)
        {
            return null;
        }

        try
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "manifest.json")), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var name = manifest.RootElement.GetProperty("name").GetString();
            if (name?.StartsWith("__MSG_", StringComparison.Ordinal) != true)
            {
                return string.IsNullOrWhiteSpace(name) ? null : name;
            }

            // Store extensions keep their name in a language file and only put "__MSG_key__" in the manifest.
            var key = name["__MSG_".Length..].TrimEnd('_');
            var locale = manifest.RootElement.GetProperty("default_locale").GetString() ?? "en";
            using var messages = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "_locales", locale, "messages.json")), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return messages.RootElement.EnumerateObject()
                .Where(entry => entry.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
                .Select(entry => entry.Value.GetProperty("message").GetString())
                .FirstOrDefault();
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            issues.Add($"The name of the extension in {folder} could not be read: {ex.Message}");
            return null;
        }
    }

    /// <summary>Firefox names the files after the extension id and keeps the readable names in one list.</summary>
    private static Dictionary<string, string> ReadFirefoxNames(string path, ICollection<string> issues)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var list = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var addon in list.RootElement.GetProperty("addons").EnumerateArray())
            {
                if (addon.GetProperty("id").GetString() is { } id
                    && addon.TryGetProperty("defaultLocale", out var locale)
                    && locale.TryGetProperty("name", out var name)
                    && name.GetString() is { Length: > 0 } text)
                {
                    names[id] = text;
                }
            }
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            issues.Add($"{path} could not be read: {ex.Message}");
        }

        return names;
    }

    private static bool IsUnreadable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException;
}
