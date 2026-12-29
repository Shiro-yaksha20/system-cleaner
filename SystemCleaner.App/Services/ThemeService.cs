using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using AppThemeMode = SystemCleaner.App.Theming.ThemeMode;

namespace SystemCleaner.App.Services;

/// <summary>Switches the built-in Windows 11 theme between light and dark, and paints its accent lavender.</summary>
public sealed class ThemeService : IThemeService
{
    private ResourceDictionary? _accent;

    public void ApplyTheme(AppThemeMode mode)
    {
        var application = Application.Current;
        if (application is null)
        {
            return;
        }

        var dark = mode == AppThemeMode.Dark || (mode == AppThemeMode.System && IsSystemInDarkMode());
#pragma warning disable WPF0001 // ThemeMode is still marked as experimental
        application.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001

        var dictionaries = application.Resources.MergedDictionaries;
        dictionaries.Remove(_accent);
        _accent = null;

        // High contrast colours are the user's own choice: leave them alone.
        if (!SystemParameters.HighContrast)
        {
            _accent = CreateAccent(dictionaries[0], dark);
            dictionaries.Add(_accent);
        }
    }

    /// <summary>The theme copies the Windows accent colour into about sixty brushes. Replace each of those.</summary>
    private static ResourceDictionary CreateAccent(ResourceDictionary theme, bool dark)
    {
        var fill = dark ? Color.FromRgb(0xC4, 0xAC, 0xF2) : Color.FromRgb(0x6B, 0x46, 0xA0);
        var text = dark ? Color.FromRgb(0xD8, 0xC7, 0xF9) : Color.FromRgb(0x54, 0x32, 0x82);
        var selection = dark ? Color.FromRgb(0x45, 0x30, 0x65) : Color.FromRgb(0xEC, 0xE2, 0xFF);

        var replacements = new Dictionary<Color, Color>
        {
            [SystemColors.AccentColorLight3] = text,
            [SystemColors.AccentColorDark2] = text,
            [SystemColors.AccentColorDark3] = text,
            [SystemColors.AccentColor] = fill,
            [SystemColors.AccentColorLight1] = fill,
            [SystemColors.AccentColorLight2] = fill,
            [SystemColors.AccentColorDark1] = fill,
        };

        var accent = new ResourceDictionary();
        foreach (var key in theme.Keys.OfType<string>())
        {
            // The red, amber and green of warnings must stay, even if the Windows accent is the same red.
            if (!key.StartsWith("SystemFillColor", StringComparison.Ordinal) &&
                !key.StartsWith("InfoBar", StringComparison.Ordinal) &&
                theme[key] is SolidColorBrush brush &&
                replacements.TryGetValue(brush.Color, out var color))
            {
                accent[key] = Frozen(color, brush.Opacity);
            }
        }

        if (!dark)
        {
            // The theme's own grey is too faint on white to read in small sizes.
            accent["TextFillColorSecondaryBrush"] = Frozen(Color.FromRgb(0x5D, 0x56, 0x69));
        }

        // A selected row is tinted, not filled, so what it says stays easy to read.
        accent["DataGridRowSelectedBackgroundThemeBrush"] = Frozen(selection);
        accent["DataGridRowSelectedForegroundThemeBrush"] = theme["TextFillColorPrimaryBrush"];
        foreach (var state in new[] { "", "PointerOver", "Pressed" })
        {
            accent[$"ListBoxItemSelectedBackground{state}ThemeBrush"] = Frozen(selection);
        }

        return accent;
    }

    private static SolidColorBrush Frozen(Color color, double opacity = 1)
    {
        var brush = new SolidColorBrush(color) { Opacity = opacity };
        brush.Freeze();
        return brush;
    }

    private static bool IsSystemInDarkMode()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize");
            return key?.GetValue("AppsUseLightTheme") is 0;
        }
        catch
        {
            return false;
        }
    }
}
