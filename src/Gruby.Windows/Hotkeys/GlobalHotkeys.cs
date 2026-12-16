using System.Runtime.InteropServices;
using Gruby.Core.Diagnostics;
using Gruby.Windows.Input;
using Microsoft.Win32;
using static Gruby.Windows.Native.Win32;

namespace Gruby.Windows.Hotkeys;

/// <summary>System-wide hotkeys (RegisterHotKey) on a dedicated message-only window thread.</summary>
public sealed class GlobalHotkeys : IDisposable
{
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hwnd;
    private readonly Dictionary<int, Action> _handlers = new();
    private int _nextId = 1;

    public static (uint mods, uint vk) Parse(string hotkey)
    {
        var parts = hotkey.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        uint mods = MOD_NOREPEAT;
        uint vk = 0;
        foreach (var p in parts)
        {
            switch (p.ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= MOD_CONTROL; break;
                case "alt": mods |= MOD_ALT; break;
                case "shift": mods |= MOD_SHIFT; break;
                case "win": case "windows": mods |= MOD_WIN; break;
                default:
                    if (!SendInputController.Keys.TryGetValue(p, out var k)) throw new ArgumentException($"Unknown key '{p}' in hotkey '{hotkey}'");
                    vk = k; break;
            }
        }
        if (vk == 0) throw new ArgumentException($"Hotkey '{hotkey}' has no main key");
        if ((mods & ~MOD_NOREPEAT) == 0) throw new ArgumentException($"Hotkey '{hotkey}' needs at least one modifier");
        return (mods, vk);
    }

    /// <summary>Register a hotkey; returns false (and logs) if another app already owns it.</summary>
    public bool Register(string hotkey, Action handler)
    {
        var (mods, vk) = Parse(hotkey);
        EnsureThread();
        var id = _nextId++;
        lock (_handlers) _handlers[id] = handler;
        var done = new TaskCompletionSource<bool>();
        _registerQueue.Enqueue((id, mods, vk, hotkey, done));
        PostThreadMessage(_threadId, WM_USER + 1, IntPtr.Zero, IntPtr.Zero);
        var ok = done.Task.Wait(2000) && done.Task.Result;
        if (!ok) Log.Warn("hotkeys", $"Could not register {hotkey} (already in use by another app?)");
        return ok;
    }

    public void UnregisterAll()
    {
        if (_thread is null) return;
        _registerQueue.Enqueue((-1, 0, 0, "", new TaskCompletionSource<bool>()));
        PostThreadMessage(_threadId, WM_USER + 1, IntPtr.Zero, IntPtr.Zero);
        lock (_handlers) _handlers.Clear();
    }

    private readonly System.Collections.Concurrent.ConcurrentQueue<(int id, uint mods, uint vk, string text, TaskCompletionSource<bool> done)> _registerQueue = new();

    private void EnsureThread()
    {
        if (_thread is not null) return;
        var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            _hwnd = CreateWindowEx(0, "STATIC", "GrubyHotkeys", 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            ready.Set();
            var registered = new List<int>();
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WM_USER + 1)
                {
                    while (_registerQueue.TryDequeue(out var r))
                    {
                        if (r.id == -1)
                        {
                            foreach (var id in registered) UnregisterHotKey(_hwnd, id);
                            registered.Clear();
                            continue;
                        }
                        var ok = RegisterHotKey(_hwnd, r.id, r.mods, r.vk);
                        if (ok) registered.Add(r.id);
                        r.done.TrySetResult(ok);
                    }
                    continue;
                }
                if (msg.message == WM_HOTKEY)
                {
                    Action? h;
                    lock (_handlers) _handlers.TryGetValue(msg.wParam.ToInt32(), out h);
                    if (h is not null) ThreadPool.QueueUserWorkItem(_ => { try { h(); } catch (Exception ex) { Log.Error("hotkeys", "Handler failed", ex); } });
                    continue;
                }
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            foreach (var id in registered) UnregisterHotKey(_hwnd, id);
            DestroyWindow(_hwnd);
        }) { IsBackground = true, Name = "Gruby hotkeys" };
        _thread.Start();
        ready.Wait(2000);
    }

    public void Dispose()
    {
        if (_thread is null) return;
        PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(1000);
        _thread = null;
    }
}

/// <summary>Optional "start with Windows" via the per-user Run key (no admin rights needed).</summary>
public static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Gruby";

    public static bool IsEnabled()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(ValueName) is string;
    }

    public static void Set(bool enabled, string exePath)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) k.SetValue(ValueName, $"\"{exePath}\" --background");
        else if (k.GetValue(ValueName) is not null) k.DeleteValue(ValueName);
    }
}
