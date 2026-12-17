using System.Runtime.InteropServices;
using Gruby.Core.Platform;
using static Gruby.Windows.Native.Win32;

namespace Gruby.Windows.Input;

/// <summary>
/// Posts mouse/keyboard messages straight into a window's message queue. The user's real pointer and keyboard focus
/// are never touched, so they can keep working while Gruby clicks, scrolls and types elsewhere (even in a window
/// behind theirs). Classic Win32/WinForms/WPF apps and most browsers accept this; some (games, some UWP) ignore it,
/// which the caller detects and handles.
/// </summary>
public sealed class BackgroundInput : IBackgroundInput
{
    private const uint WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_LBUTTONDBLCLK = 0x0203,
        WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205, WM_MBUTTONDOWN = 0x0207, WM_MBUTTONUP = 0x0208,
        WM_MOUSEWHEEL = 0x020A, WM_MOUSEHWHEEL = 0x020E, WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_CHAR = 0x0102;
    private const int MK_LBUTTON = 0x1, MK_RBUTTON = 0x2, MK_MBUTTON = 0x10;
    private const uint CWP_SKIPINVISIBLE = 0x1, CWP_SKIPDISABLED = 0x2, CWP_SKIPTRANSPARENT = 0x4;

    public bool Click(long window, int x, int y, MouseButton button, int count)
    {
        var (target, cx, cy) = ChildAt(new IntPtr(window), x, y);
        if (target == IntPtr.Zero) return false;
        var lp = MakeLParam(cx, cy);
        var (down, up, dbl, mk) = button switch
        {
            MouseButton.Right => (WM_RBUTTONDOWN, WM_RBUTTONUP, 0x0206u, MK_RBUTTON),
            MouseButton.Middle => (WM_MBUTTONDOWN, WM_MBUTTONUP, 0x0209u, MK_MBUTTON),
            _ => (WM_LBUTTONDOWN, WM_LBUTTONUP, WM_LBUTTONDBLCLK, MK_LBUTTON),
        };
        bool ok = PostMessage(target, WM_MOUSEMOVE, IntPtr.Zero, lp);
        ok &= PostMessage(target, down, new IntPtr(mk), lp);
        ok &= PostMessage(target, up, IntPtr.Zero, lp);
        if (count >= 2)
        {
            ok &= PostMessage(target, dbl, new IntPtr(mk), lp);
            ok &= PostMessage(target, up, IntPtr.Zero, lp);
        }
        return ok;
    }

    public bool Drag(long window, int fromX, int fromY, int toX, int toY, int durationMs)
    {
        var (target, cx, cy) = ChildAt(new IntPtr(window), fromX, fromY);
        if (target == IntPtr.Zero) return false;
        var end = new POINT { X = toX, Y = toY };
        ScreenToClient(target, ref end);
        bool ok = PostMessage(target, WM_MOUSEMOVE, IntPtr.Zero, MakeLParam(cx, cy));
        ok &= PostMessage(target, WM_LBUTTONDOWN, new IntPtr(MK_LBUTTON), MakeLParam(cx, cy));
        Thread.Sleep(60);
        int steps = Math.Clamp(durationMs / 20, 8, 50);
        for (int i = 1; i <= steps && ok; i++)
        {
            double t = (double)i / steps, e = t < 0.5 ? 2 * t * t : 1 - Math.Pow(-2 * t + 2, 2) / 2;
            ok &= PostMessage(target, WM_MOUSEMOVE, new IntPtr(MK_LBUTTON), MakeLParam(cx + (int)((end.X - cx) * e), cy + (int)((end.Y - cy) * e)));
            Thread.Sleep(Math.Max(5, durationMs / steps));
        }
        Thread.Sleep(60);
        ok &= PostMessage(target, WM_LBUTTONUP, IntPtr.Zero, MakeLParam(end.X, end.Y));
        return ok;
    }

    public bool Scroll(long window, int x, int y, int notches, bool horizontal)
    {
        var (target, _, _) = ChildAt(new IntPtr(window), x, y);
        if (target == IntPtr.Zero) return false;
        // Wheel messages carry SCREEN coordinates. Positive notches = down (negative wheel delta) / right.
        int step = horizontal ? 120 * Math.Sign(notches) : -120 * Math.Sign(notches);
        bool ok = true;
        for (int i = 0; i < Math.Min(Math.Abs(notches), 60); i++)
        {
            ok &= PostMessage(target, horizontal ? WM_MOUSEHWHEEL : WM_MOUSEWHEEL, new IntPtr(step << 16), MakeLParam(x, y));
            if (i % 3 == 2) Thread.Sleep(12);
        }
        return ok;
    }

    public bool TypeText(long window, string text)
    {
        var focus = FocusOf(new IntPtr(window));
        if (focus == IntPtr.Zero) return false;
        bool ok = true;
        foreach (var ch in text.Replace("\r\n", "\n"))
        {
            if (ch == '\n') { ok &= Key(focus, 0x0D, '\r'); continue; }
            ok &= PostMessage(focus, WM_CHAR, new IntPtr(ch), new IntPtr(1));
        }
        return ok;
    }

    public bool PressKey(long window, string key)
    {
        var name = key.Trim().ToLowerInvariant() switch { "return" => "enter", "esc" => "escape", "del" => "delete", "pgup" => "pageup", "pgdn" => "pagedown", var k => k };
        if (!SendInputController.Keys.TryGetValue(name, out var vk)) return false;
        var focus = FocusOf(new IntPtr(window));
        if (focus == IntPtr.Zero) return false;
        char? ch = name switch { "enter" => '\r', "tab" => '\t', "backspace" => '\b', "space" => ' ', "escape" => (char)0x1B, _ => null };
        return Key(focus, vk, ch);
    }

    public TimeSpan UserIdleTime()
    {
        var li = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref li)) return TimeSpan.FromHours(1);
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - li.dwTime));
    }

    // ------------------------------------------------------------------ helpers

    private static bool Key(IntPtr hwnd, ushort vk, char? ch)
    {
        uint scan = MapVirtualKey(vk, 0);
        var downLp = new IntPtr(1 | (int)(scan << 16));
        var upLp = new IntPtr(unchecked((int)(1 | (scan << 16) | 0xC0000000)));
        bool ok = PostMessage(hwnd, WM_KEYDOWN, new IntPtr(vk), downLp);
        if (ch is { } c) ok &= PostMessage(hwnd, WM_CHAR, new IntPtr(c), downLp);
        ok &= PostMessage(hwnd, WM_KEYUP, new IntPtr(vk), upLp);
        return ok;
    }

    /// <summary>The window's own keyboard focus (per thread), even if it's not the foreground window.</summary>
    private static IntPtr FocusOf(IntPtr top)
    {
        uint tid = GetWindowThreadProcessId(top, out _);
        var gti = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (tid != 0 && GetGUIThreadInfo(tid, ref gti) && gti.hwndFocus != IntPtr.Zero) return gti.hwndFocus;
        return top;
    }

    /// <summary>Deepest child window of <paramref name="top"/> under a screen point, plus client coordinates in it.</summary>
    private static (IntPtr hwnd, int cx, int cy) ChildAt(IntPtr top, int x, int y)
    {
        if (top == IntPtr.Zero || !IsWindow(top)) return (IntPtr.Zero, 0, 0);
        var current = top;
        for (int depth = 0; depth < 12; depth++)
        {
            var pt = new POINT { X = x, Y = y };
            ScreenToClient(current, ref pt);
            var child = ChildWindowFromPointEx(current, pt, CWP_SKIPINVISIBLE | CWP_SKIPDISABLED | CWP_SKIPTRANSPARENT);
            if (child == IntPtr.Zero || child == current) break;
            current = child;
        }
        var cp = new POINT { X = x, Y = y };
        ScreenToClient(current, ref cp);
        return (current, cp.X, cp.Y);
    }

    private static IntPtr MakeLParam(int lo, int hi) => new((hi << 16) | (lo & 0xFFFF));

    [StructLayout(LayoutKind.Sequential)] private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize, flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public RECT rcCaret;
    }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll")] private static extern IntPtr ChildWindowFromPointEx(IntPtr hwnd, POINT pt, uint flags);
}
