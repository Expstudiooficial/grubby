using System.Windows;
using System.Windows.Media;
using Gruby.Core.Config;
using ThemeMode = Gruby.Core.Config.ThemeMode;
using Microsoft.Win32;

namespace Gruby.App.Ui;

/// <summary>Swaps the application's brush resources between dark and light palettes.</summary>
public static class Theme
{
    public static bool IsDark { get; private set; } = true;

    public static void Apply(ThemeMode mode)
    {
        bool dark = mode switch
        {
            ThemeMode.Dark => true,
            ThemeMode.Light => false,
            _ => SystemPrefersDark(),
        };
        IsDark = dark;
        var r = System.Windows.Application.Current.Resources;
        void Set(string key, string hex) => r[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        if (dark)
        {
            Set("Bg", "#0E0B16"); Set("Panel", "#17121F"); Set("PanelAlt", "#221B2E"); Set("Card", "#1B1526"); Set("Fg", "#F4F0FF");
            Set("Muted", "#9C93B5"); Set("Accent", "#8B6CFF"); Set("AccentSoft", "#2E2350"); Set("Line", "#2C2440");
        }
        else
        {
            Set("Bg", "#F5F2FC"); Set("Panel", "#FFFFFF"); Set("PanelAlt", "#EEE9F8"); Set("Card", "#FFFFFF"); Set("Fg", "#1B1530");
            Set("Muted", "#655C7E"); Set("Accent", "#6E54F0"); Set("AccentSoft", "#E6DEFF"); Set("Line", "#DDD5EE");
        }
    }

    public static bool SystemPrefersDark()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v ? v == 0 : true;
        }
        catch { return true; }
    }

    /// <summary>Windows "Show animations" accessibility setting (false = user asked for reduced motion).</summary>
    public static bool SystemAnimationsEnabled() => SystemParameters.ClientAreaAnimation;
}
