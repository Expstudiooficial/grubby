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
            Set("Bg", "#0F1012"); Set("Panel", "#141518"); Set("PanelAlt", "#1C1D21"); Set("Card", "#17181B"); Set("Fg", "#ECECEE");
            Set("Muted", "#8B8F97"); Set("Accent", "#7C9EEB"); Set("Accent2", "#7C9EEB"); Set("AccentFg", "#0F1012");
            Set("AccentSoft", "#1D2330"); Set("Line", "#25272B"); Set("LineStrong", "#383B41");
            Set("Primary", "#ECECEE"); Set("PrimaryFg", "#111214");
            Set("Danger", "#E5534B"); Set("Ok", "#4CAF6E"); Set("Warn", "#D9A441");
        }
        else
        {
            Set("Bg", "#F6F6F7"); Set("Panel", "#FBFBFC"); Set("PanelAlt", "#EEEEF0"); Set("Card", "#FFFFFF"); Set("Fg", "#18191B");
            Set("Muted", "#6B6F76"); Set("Accent", "#3D6FD9"); Set("Accent2", "#3D6FD9"); Set("AccentFg", "#FFFFFF");
            Set("AccentSoft", "#E6EDFB"); Set("Line", "#E2E3E6"); Set("LineStrong", "#C9CBD0");
            Set("Primary", "#18191B"); Set("PrimaryFg", "#FFFFFF");
            Set("Danger", "#CF3B33"); Set("Ok", "#2F8F52"); Set("Warn", "#B7811E");
        }
        r["AccentGradient"] = r["Accent"];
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
