using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SystemCleaner.Core.Uninstall;

/// <summary>
/// The names that count as belonging to one app: its full name, and the name without version and bitness.
/// A leftover must have exactly one of these names. Looking for the name inside longer ones made "Java" match "JavaScript".
/// </summary>
internal static class ResidualNames
{
    private const int MinimumLength = 4;

    public static string[] For(InstalledApplication app, IEnumerable<InstalledApplication> otherApps) =>
        Names(app).Except(otherApps.SelectMany(Names)).ToArray();

    public static string Normalize(string? value) =>
        string.Concat((value ?? string.Empty).Where(char.IsLetterOrDigit)).ToLowerInvariant();

    private static IEnumerable<string> Names(InstalledApplication app)
    {
        var withoutVersion = Regex.Replace(app.Name, @"\([^)]*\)|\bv?\d+(\.\d+)+\b|\b(x64|x86|(64|32)[- ]?bit)\b", " ", RegexOptions.IgnoreCase);
        return new[] { app.Name, withoutVersion }.Select(Normalize).Where(name => name.Length >= MinimumLength).Distinct();
    }
}
