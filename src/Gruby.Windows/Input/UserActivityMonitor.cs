using System.Runtime.InteropServices;
using Gruby.Core.Diagnostics;
using Gruby.Core.Platform;
using static Gruby.Windows.Native.Win32;

namespace Gruby.Windows.Input;

/// <summary>
/// Detects REAL (non-injected) mouse/keyboard input with low-level hooks so automation can yield to the user.
/// Hooks are only installed while automation is active (Enable/Disable) to keep idle overhead at zero.
/// The hook callback does nothing but compare flags and record a timestamp.
/// Also hosts the triple-Escape emergency gesture while enabled.
/// </summary>
public sealed class UserActivityMonitor : IUserActivityMonitor, IDisposable
{
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _mouseHook, _kbHook;
    private LowLevelProc? _mouseProc, _kbProc;
    private long _lastRaiseTicks;
    private readonly List<long> _escTimes = new();

    public event Action? UserInput;
    /// <summary>User pressed Escape three times within 1.5 s while automation was running.</summary>
    public event Action? EmergencyGesture;
    public DateTimeOffset LastUserInput { get; private set; } = DateTimeOffset.MinValue;
    public bool Enabled => _thread is not null;

    public void Enable()
    {
        if (_thread is not null) return;
        var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            _mouseProc = MouseHook;
            _kbProc = KeyboardHook;
            var mod = GetModuleHandle(null);
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, mod, 0);
            _kbHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbProc, mod, 0);
            if (_mouseHook == IntPtr.Zero || _kbHook == IntPtr.Zero)
                Log.Warn("activity", "Could not install input hooks (error " + Marshal.GetLastWin32Error() + ")");
            ready.Set();
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
            if (_kbHook != IntPtr.Zero) UnhookWindowsHookEx(_kbHook);
            _mouseHook = _kbHook = IntPtr.Zero;
        }) { IsBackground = true, Name = "Gruby input hooks", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        ready.Wait(2000);
    }

    public void Disable()
    {
        var t = _thread;
        if (t is null) return;
        PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        t.Join(1000);
        _thread = null;
    }

    private IntPtr MouseHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if ((info.flags & LLMHF_INJECTED) == 0) OnReal();
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if ((info.flags & LLKHF_INJECTED) == 0)
            {
                OnReal();
                const int WM_KEYDOWN = 0x100;
                if (info.vkCode == 0x1B && wParam == (IntPtr)WM_KEYDOWN) OnEscape();
            }
        }
        return CallNextHookEx(_kbHook, nCode, wParam, lParam);
    }

    private void OnEscape()
    {
        var now = Environment.TickCount64;
        _escTimes.Add(now);
        _escTimes.RemoveAll(t => now - t > 1500);
        if (_escTimes.Count >= 3)
        {
            _escTimes.Clear();
            ThreadPool.QueueUserWorkItem(_ => EmergencyGesture?.Invoke());
        }
    }

    private void OnReal()
    {
        LastUserInput = DateTimeOffset.Now;
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastRaiseTicks) < 250) return;
        Interlocked.Exchange(ref _lastRaiseTicks, now);
        // never block the hook thread
        ThreadPool.QueueUserWorkItem(_ => UserInput?.Invoke());
    }

    public void Dispose() => Disable();
}
