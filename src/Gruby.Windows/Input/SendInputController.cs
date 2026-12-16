using System.Runtime.InteropServices;
using Gruby.Core.Platform;
using Gruby.Windows.Native;
using static Gruby.Windows.Native.Win32;

namespace Gruby.Windows.Input;

/// <summary>Mouse and keyboard via SendInput. Coordinates are physical virtual-screen pixels (process is per-monitor DPI aware).</summary>
public sealed class SendInputController : IInputController
{
    /// <summary>Marks Gruby's own injected events (dwExtraInfo) so the activity monitor can tell them apart.</summary>
    public static readonly IntPtr GrubyMarker = new(0x47525542); // "GRUB"
    private readonly HashSet<ushort> _held = new();
    private readonly object _lock = new();

    public static readonly Dictionary<string, ushort> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["shift"] = 0x10, ["alt"] = 0x12, ["menu"] = 0x12, ["win"] = 0x5B, ["windows"] = 0x5B, ["cmd"] = 0x5B,
        ["enter"] = 0x0D, ["return"] = 0x0D, ["tab"] = 0x09, ["esc"] = 0x1B, ["escape"] = 0x1B, ["space"] = 0x20, ["backspace"] = 0x08,
        ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D, ["ins"] = 0x2D, ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pgup"] = 0x21,
        ["pagedown"] = 0x22, ["pgdn"] = 0x22, ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
        ["capslock"] = 0x14, ["printscreen"] = 0x2C, ["prtsc"] = 0x2C, ["pause"] = 0x13, ["apps"] = 0x5D, ["contextmenu"] = 0x5D,
        ["volumeup"] = 0xAF, ["volumedown"] = 0xAE, ["volumemute"] = 0xAD, ["mute"] = 0xAD,
        ["playpause"] = 0xB3, ["nexttrack"] = 0xB0, ["prevtrack"] = 0xB1, ["stop"] = 0xB2,
        ["plus"] = 0xBB, ["minus"] = 0xBD, ["comma"] = 0xBC, ["period"] = 0xBE, ["slash"] = 0xBF, ["backslash"] = 0xDC,
        ["semicolon"] = 0xBA, ["quote"] = 0xDE, ["backtick"] = 0xC0, ["openbracket"] = 0xDB, ["closebracket"] = 0xDD,
        ["equals"] = 0xBB, ["bracketleft"] = 0xDB, ["bracketright"] = 0xDD, ["numlock"] = 0x90, ["scrolllock"] = 0x91,
        ["browserback"] = 0xA6, ["browserforward"] = 0xA7, ["browserrefresh"] = 0xA8, ["browserhome"] = 0xAC,
    };

    private static readonly HashSet<ushort> ExtendedKeys = new() { 0x2D, 0x2E, 0x24, 0x23, 0x21, 0x22, 0x25, 0x26, 0x27, 0x28, 0x5B, 0x5C, 0x5D, 0x2C, 0x6F, 0x90 };

    static SendInputController()
    {
        for (int i = 1; i <= 24; i++) Keys["f" + i] = (ushort)(0x70 + i - 1);
        for (char c = 'a'; c <= 'z'; c++) Keys[c.ToString()] = (ushort)char.ToUpperInvariant(c);
        for (char c = '0'; c <= '9'; c++) Keys[c.ToString()] = c;
    }

    /// <summary>Parses "ctrl+shift+s" into virtual-key codes (modifiers first). Throws on unknown keys.</summary>
    public static List<ushort> ParseCombo(string combo)
    {
        var parts = combo.Trim().ToLowerInvariant().Replace(" ", "").Split('+', StringSplitOptions.RemoveEmptyEntries);
        if (combo.Trim().EndsWith("++")) parts = parts.Append("plus").ToArray();
        var vks = new List<ushort>();
        foreach (var p in parts)
        {
            if (Keys.TryGetValue(p, out var vk)) vks.Add(vk);
            else if (p.Length == 1)
            {
                var scan = VkKeyScan(p[0]);
                if (scan == -1) throw new ArgumentException($"Unknown key '{p}'");
                vks.Add((ushort)(scan & 0xFF));
            }
            else throw new ArgumentException($"Unknown key '{p}'");
        }
        if (vks.Count == 0) throw new ArgumentException("No keys given");
        return vks;
    }

    // ------------------------------------------------------------------ mouse

    private static (int nx, int ny) Normalize(int x, int y)
    {
        var (vx, vy, vw, vh) = VirtualScreen();
        var nx = (int)Math.Round((x - vx) * 65535.0 / Math.Max(1, vw - 1));
        var ny = (int)Math.Round((y - vy) * 65535.0 / Math.Max(1, vh - 1));
        return (Math.Clamp(nx, 0, 65535), Math.Clamp(ny, 0, 65535));
    }

    private static INPUT Mouse(uint flags, int dx = 0, int dy = 0, int data = 0) => new()
    {
        type = INPUT_MOUSE,
        U = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags, dwExtraInfo = GrubyMarker } },
    };

    private static INPUT Key(ushort vk, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = (ushort)MapVirtualKey(vk, 0),
                dwFlags = (up ? KEYEVENTF_KEYUP : 0) | (ExtendedKeys.Contains(vk) ? KEYEVENTF_EXTENDEDKEY : 0),
                dwExtraInfo = GrubyMarker,
            }
        },
    };

    private static void Send(params INPUT[] inputs)
    {
        if (inputs.Length == 0) return;
        var sent = SendInput((uint)inputs.Length, inputs, INPUT.Size);
        if (sent != inputs.Length)
            throw new InvalidOperationException($"SendInput blocked ({sent}/{inputs.Length}); the target may be running as administrator (UIPI).");
    }

    public void MoveMouse(int x, int y)
    {
        var (nx, ny) = Normalize(x, y);
        Send(Mouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, nx, ny));
    }

    private static (uint down, uint up) ButtonFlags(MouseButton b) => b switch
    {
        MouseButton.Right => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
        MouseButton.Middle => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
        _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
    };

    public void Click(int x, int y, MouseButton button, int clicks)
    {
        MoveMouse(x, y);
        Thread.Sleep(40);
        var (down, up) = ButtonFlags(button);
        for (int i = 0; i < Math.Max(1, clicks); i++)
        {
            Send(Mouse(down), Mouse(up));
            if (i < clicks - 1) Thread.Sleep(60);
        }
    }

    public void MouseDown(MouseButton button) => Send(Mouse(ButtonFlags(button).down));
    public void MouseUp(MouseButton button) => Send(Mouse(ButtonFlags(button).up));

    public void Drag(int fromX, int fromY, int toX, int toY, MouseButton button, int durationMs)
    {
        MoveMouse(fromX, fromY);
        Thread.Sleep(60);
        MouseDown(button);
        try
        {
            int steps = Math.Clamp(durationMs / 15, 8, 60);
            for (int i = 1; i <= steps; i++)
            {
                // ease-in-out so drag targets register hover
                double t = (double)i / steps, e = t < 0.5 ? 2 * t * t : 1 - Math.Pow(-2 * t + 2, 2) / 2;
                MoveMouse(fromX + (int)((toX - fromX) * e), fromY + (int)((toY - fromY) * e));
                Thread.Sleep(Math.Max(5, durationMs / steps));
            }
            Thread.Sleep(80);
        }
        finally { MouseUp(button); }
    }

    public void Scroll(int x, int y, int deltaClicks, bool horizontal)
    {
        MoveMouse(x, y);
        Thread.Sleep(30);
        // Wheel: positive = away from user (up). We expose positive = down, so invert for vertical.
        int data = horizontal ? deltaClicks * 120 : -deltaClicks * 120;
        Send(Mouse(horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL, data: data));
    }

    public (int x, int y) CursorPosition() => GetCursorPos(out var p) ? (p.X, p.Y) : (0, 0);

    // ------------------------------------------------------------------ keyboard

    public void TypeText(string text)
    {
        var inputs = new List<INPUT>();
        foreach (var ch in text.Replace("\r\n", "\n"))
        {
            if (ch == '\n') { inputs.Add(Key(0x0D, false)); inputs.Add(Key(0x0D, true)); continue; }
            if (ch == '\t') { inputs.Add(Key(0x09, false)); inputs.Add(Key(0x09, true)); continue; }
            inputs.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE, dwExtraInfo = GrubyMarker } } });
            inputs.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP, dwExtraInfo = GrubyMarker } } });
        }
        // send in small batches so slow apps keep up
        for (int i = 0; i < inputs.Count; i += 40)
        {
            Send(inputs.Skip(i).Take(40).ToArray());
            Thread.Sleep(8);
        }
    }

    public void PressKeys(string combo, int repeat = 1)
    {
        // "ctrl+k z" = a chord sequence: press each space-separated step in order.
        var steps = combo.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (steps.Length > 1 && !combo.Contains("+ ") && !combo.Contains(" +"))
        {
            for (int r = 0; r < Math.Max(1, repeat); r++)
                foreach (var step in steps) { PressKeys(step, 1); Thread.Sleep(60); }
            return;
        }
        var vks = ParseCombo(combo);
        for (int r = 0; r < Math.Max(1, repeat); r++)
        {
            var downs = vks.Select(v => Key(v, false));
            var ups = Enumerable.Reverse(vks).Select(v => Key(v, true));
            lock (_lock) foreach (var v in vks) _held.Add(v);
            try { Send(downs.Concat(ups).ToArray()); }
            finally { lock (_lock) foreach (var v in vks) _held.Remove(v); }
            if (repeat > 1) Thread.Sleep(40);
        }
    }

    public void KeyDown(string combo)
    {
        var vks = ParseCombo(combo);
        lock (_lock) foreach (var v in vks) _held.Add(v);
        Send(vks.Select(v => Key(v, false)).ToArray());
    }

    public void KeyUp(string combo)
    {
        var vks = ParseCombo(combo);
        Send(Enumerable.Reverse(vks).Select(v => Key(v, true)).ToArray());
        lock (_lock) foreach (var v in vks) _held.Remove(v);
    }

    public void PasteText(string text)
    {
        var clip = new StaClipboard();
        var previous = clip.GetText();
        clip.SetText(text);
        Thread.Sleep(50);
        PressKeys("ctrl+v");
        Thread.Sleep(150);
        if (previous is not null) clip.SetText(previous);
    }

    public void ReleaseAll()
    {
        var keys = new ushort[] { 0x10, 0x11, 0x12, 0x5B, 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5 };
        try { Send(keys.Select(k => Key(k, true)).ToArray()); } catch { }
        try { Send(Mouse(MOUSEEVENTF_LEFTUP), Mouse(MOUSEEVENTF_RIGHTUP), Mouse(MOUSEEVENTF_MIDDLEUP)); } catch { }
        lock (_lock) _held.Clear();
    }
}

/// <summary>Clipboard access on a short-lived STA thread (WPF clipboard requires STA).</summary>
public sealed class StaClipboard : Gruby.Core.Platform.IClipboard
{
    private static T RunSta<T>(Func<T> f)
    {
        T result = default!;
        Exception? error = null;
        var t = new Thread(() =>
        {
            for (int i = 0; i < 5; i++)
            {
                try { result = f(); error = null; return; }
                catch (COMException ex) { error = ex; Thread.Sleep(50); } // clipboard busy
                catch (Exception ex) { error = ex; return; }
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(3000);
        if (error is not null) throw error;
        return result;
    }

    public string? GetText() => RunSta(() => System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : null);
    public void SetText(string text) => RunSta(() => { System.Windows.Clipboard.SetDataObject(text, true); return true; });
}
