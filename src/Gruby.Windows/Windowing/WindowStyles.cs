using static Gruby.Windows.Native.Win32;

namespace Gruby.Windows.Windowing;

/// <summary>Public helpers for Gruby's own windows (overlay, dashboard, dialogs).</summary>
public static class WindowStyles
{
    /// <summary>Hide the window from screenshots/screen sharing so Gruby never "sees" its own UI.</summary>
    public static bool ExcludeFromCapture(IntPtr hwnd) => Native.Win32.ExcludeFromCapture(hwnd);

    /// <summary>Let mouse input pass through the window (WS_EX_TRANSPARENT | WS_EX_LAYERED).</summary>
    public static void SetClickThrough(IntPtr hwnd, bool enabled)
    {
        var ex = (long)GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        ex = enabled ? ex | WS_EX_TRANSPARENT | WS_EX_LAYERED : ex & ~WS_EX_TRANSPARENT;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex));
    }

    /// <summary>Tool window: no taskbar button, no Alt+Tab entry; optionally never takes focus.</summary>
    public static void MakeToolWindow(IntPtr hwnd, bool noActivate)
    {
        var ex = (long)GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        ex = (ex | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
        if (noActivate) ex |= WS_EX_NOACTIVATE;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex));
    }

    /// <summary>Virtual desktop bounds in physical pixels.</summary>
    public static (int x, int y, int w, int h) VirtualDesktop() => VirtualScreen();
}
