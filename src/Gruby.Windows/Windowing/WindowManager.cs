using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Gruby.Core.Platform;
using Gruby.Windows.Screen;
using static Gruby.Windows.Native.Win32;

namespace Gruby.Windows.Windowing;

public sealed class WindowManager : IWindowManager
{
    private readonly GdiScreenCapture _screen;
    private readonly ConcurrentDictionary<uint, (string name, DateTime when)> _procNames = new();
    private readonly HashSet<IntPtr> _ownWindows = new();

    public WindowManager(GdiScreenCapture screen) => _screen = screen;

    /// <summary>Gruby's own windows are hidden from listings so the model doesn't operate on them.</summary>
    public void RegisterOwnWindow(IntPtr hwnd) { lock (_ownWindows) _ownWindows.Add(hwnd); }

    private string ProcessName(uint pid)
    {
        if (_procNames.TryGetValue(pid, out var c) && DateTime.Now - c.when < TimeSpan.FromMinutes(2)) return c.name;
        string name;
        try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName; }
        catch { name = "unknown"; }
        _procNames[pid] = (name, DateTime.Now);
        return name;
    }

    public IReadOnlyList<WindowInfo> ListWindows(bool includeMinimized = true)
    {
        var fg = GetForegroundWindow();
        var monitors = _screen.Monitors();
        var result = new List<WindowInfo>();
        EnumWindows((h, _) =>
        {
            try
            {
                if (!IsWindowVisible(h) || IsCloaked(h)) return true;
                lock (_ownWindows) if (_ownWindows.Contains(h)) return true;
                var ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
                if ((ex & WS_EX_TOOLWINDOW) != 0 && (ex & WS_EX_APPWINDOW) == 0) return true;
                if (GetWindow(h, 4 /*GW_OWNER*/) != IntPtr.Zero && (ex & WS_EX_APPWINDOW) == 0) return true;
                var title = WindowText(h);
                if (string.IsNullOrWhiteSpace(title)) return true;
                bool min = IsIconic(h);
                if (min && !includeMinimized) return true;
                var cls = ClassName(h);
                if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd") return true;
                GetWindowThreadProcessId(h, out var pid);
                var r = FrameBounds(h);
                var bounds = new ScreenRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                var cx = bounds.X + bounds.Width / 2; var cy = bounds.Y + bounds.Height / 2;
                var mon = monitors.FirstOrDefault(m => m.Bounds.Contains(cx, cy))?.Index ?? 0;
                result.Add(new WindowInfo(h.ToInt64(), title, ProcessName(pid), (int)pid, cls, bounds, h == fg, min, IsZoomed(h), mon));
            }
            catch { }
            return true;
        }, IntPtr.Zero);
        return result;
    }

    public WindowInfo? Get(long handle)
    {
        var h = new IntPtr(handle);
        if (handle == 0 || !IsWindow(h)) return null;
        GetWindowThreadProcessId(h, out var pid);
        var r = FrameBounds(h);
        var bounds = new ScreenRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        return new WindowInfo(handle, WindowText(h), ProcessName(pid), (int)pid, ClassName(h), bounds, h == GetForegroundWindow(), IsIconic(h), IsZoomed(h), 0);
    }

    public bool IsOwn(long handle) { lock (_ownWindows) return _ownWindows.Contains(new IntPtr(handle)); }

    public WindowInfo? Foreground()
    {
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero) return null;
        GetWindowThreadProcessId(h, out var pid);
        var r = FrameBounds(h);
        var bounds = new ScreenRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        return new WindowInfo(h.ToInt64(), WindowText(h), ProcessName(pid), (int)pid, ClassName(h), bounds, true, IsIconic(h), IsZoomed(h), 0);
    }

    public bool Focus(long handle)
    {
        var h = new IntPtr(handle);
        if (!IsWindow(h)) return false;
        if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
        var fg = GetForegroundWindow();
        var fgThread = GetWindowThreadProcessId(fg, out _);
        var myThread = GetCurrentThreadId();
        var targetThread = GetWindowThreadProcessId(h, out _);
        bool attached1 = false, attached2 = false;
        try
        {
            // Windows restricts SetForegroundWindow; attaching input queues is the documented-compatible workaround.
            if (fgThread != myThread) attached1 = AttachThreadInput(myThread, fgThread, true);
            if (targetThread != myThread && targetThread != fgThread) attached2 = AttachThreadInput(myThread, targetThread, true);
            BringWindowToTop(h);
            ShowWindow(h, IsZoomed(h) ? SW_MAXIMIZE : SW_SHOW);
            var ok = SetForegroundWindow(h);
            if (!ok)
            {
                // A synthetic ALT tap grants foreground rights to the calling process.
                var input = new SendInputPair();
                input.TapAlt();
                ok = SetForegroundWindow(h);
            }
            return ok || GetForegroundWindow() == h;
        }
        finally
        {
            if (attached1) AttachThreadInput(myThread, fgThread, false);
            if (attached2) AttachThreadInput(myThread, targetThread, false);
        }
    }

    public bool SetState(long handle, string state)
    {
        var h = new IntPtr(handle);
        if (!IsWindow(h)) return false;
        return state switch
        {
            "minimize" => ShowWindow(h, SW_MINIMIZE) || IsIconic(h),
            "maximize" => ShowWindow(h, SW_MAXIMIZE) || IsZoomed(h),
            "restore" => ShowWindow(h, SW_RESTORE) || true,
            _ => false,
        };
    }

    public bool MoveResize(long handle, int? x, int? y, int? width, int? height)
    {
        var h = new IntPtr(handle);
        if (!IsWindow(h)) return false;
        if (IsZoomed(h) || IsIconic(h)) ShowWindow(h, SW_RESTORE);
        GetWindowRect(h, out var r);
        int nx = x ?? r.Left, ny = y ?? r.Top, nw = width ?? (r.Right - r.Left), nh = height ?? (r.Bottom - r.Top);
        return SetWindowPos(h, IntPtr.Zero, nx, ny, nw, nh, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    public bool RequestClose(long handle)
    {
        var h = new IntPtr(handle);
        return IsWindow(h) && PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }

    private sealed class SendInputPair
    {
        public void TapAlt()
        {
            var inputs = new[]
            {
                new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = 0x12 } } },
                new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = 0x12, dwFlags = KEYEVENTF_KEYUP } } },
            };
            SendInput(2, inputs, Marshal.SizeOf<INPUT>());
        }
    }
}
