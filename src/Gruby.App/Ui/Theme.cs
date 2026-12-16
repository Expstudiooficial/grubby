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
            Set("Bg", "#16131F"); Set("Panel", "#211D2E"); Set("PanelAlt", "#2A2539"); Set("Fg", "#F1EEF8");
            Set("Muted", "#A49DB8"); Set("Accent", "#8B7CFF"); Set("Line", "#3A3450");
        }
        else
        {
            Set("Bg", "#F6F4FB"); Set("Panel", "#FFFFFF"); Set("PanelAlt", "#EEEAF7"); Set("Fg", "#1D1830");
            Set("Muted", "#625A78"); Set("Accent", "#6B5BEF"); Set("Line", "#D9D3E8");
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
