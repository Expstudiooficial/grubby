using System.Diagnostics;
using System.Text.Json.Nodes;
using Gruby.Core.Config;
using Gruby.Core.Desktop;
using Gruby.Core.Platform;
using Gruby.Core.Security;
using Gruby.Core.Tools;
using Gruby.Core.Tools.BuiltIn;

namespace Gruby.Core.Tests;

/// <summary>Gruby working in a window behind the user's, without touching the user's real mouse/keyboard.</summary>
public class BackgroundControlTests
{
    private static readonly WindowInfo UserWindow = new(7, "User's game", "game", 1, "G", new ScreenRect(0, 0, 800, 600), true, false, false, 0);
    private static readonly WindowInfo Notepad = new(42, "notes.txt - Notepad", "notepad", 2, "Notepad", new ScreenRect(100, 100, 600, 400), false, false, false, 0);

    private sealed class FakeWindows : IWindowManager
    {
        public int Focuses;
        public IReadOnlyList<WindowInfo> ListWindows(bool includeMinimized = true) => new[] { UserWindow, Notepad };
        public WindowInfo? Foreground() => UserWindow;
        public bool Focus(long handle) { Focuses++; return true; }
        public bool SetState(long handle, string state) => true;
        public bool MoveResize(long handle, int? x, int? y, int? width, int? height) => true;
        public bool RequestClose(long handle) => true;
    }

    private sealed class FakeInput : IInputController
    {
        public readonly List<string> Calls = new();
        public void MoveMouse(int x, int y) => Calls.Add("move");
        public void Click(int x, int y, MouseButton button, int clicks) => Calls.Add("click");
        public void MouseDown(MouseButton button) => Calls.Add("down");
        public void MouseUp(MouseButton button) => Calls.Add("up");
        public void Drag(int fromX, int fromY, int toX, int toY, MouseButton button, int durationMs) => Calls.Add("drag");
        public void Scroll(int x, int y, int deltaClicks, bool horizontal) => Calls.Add("scroll");
        public void TypeText(string text) => Calls.Add("type:" + text);
        public void PressKeys(string combo, int repeat = 1) => Calls.Add("keys:" + combo);
        public void PasteText(string text) => Calls.Add("paste");
        public (int x, int y) CursorPosition() => (0, 0);
        public void KeyDown(string combo) { }
        public void KeyUp(string combo) { }
        public void ReleaseAll() { }
    }

    private sealed class FakeBackground : IBackgroundInput
    {
        public readonly List<string> Calls = new();
        public TimeSpan Idle = TimeSpan.Zero; // the user is busy using their PC
        public bool Click(long window, int x, int y, MouseButton button, int count) { Calls.Add($"click:{window}"); return true; }
        public bool Scroll(long window, int x, int y, int notches, bool horizontal) { Calls.Add($"scroll:{window}"); return true; }
        public bool TypeText(long window, string text) { Calls.Add($"type:{window}:{text}"); return true; }
        public bool PressKey(long window, string key) { Calls.Add($"key:{window}:{key}"); return true; }
        public TimeSpan UserIdleTime() => Idle;
    }

    private static (DesktopContext d, ToolDefinition keyboard, FakeInput input, FakeBackground bg, FakeWindows win) Setup(bool backgroundControl = true)
    {
        var input = new FakeInput();
        var bg = new FakeBackground();
        var win = new FakeWindows();
        var settings = new GrubySettings { BackgroundControl = backgroundControl, AllowDesktopControl = true };
        var d = new DesktopContext { Input = input, Background = bg, Windows = win, Lease = new DesktopLease(), Settings = () => settings };
        var keyboard = DesktopTools.Create(d).Single(t => t.Name == "keyboard");
        return (d, keyboard, input, bg, win);
    }

    private static ToolContext Ctx() => new()
    {
        Caller = ToolCaller.Live,
        CancellationToken = CancellationToken.None,
        Permissions = new PermissionEngine(() => new GrubySettings(), new DenyAllConfirmationBroker()),
    };

    private static void LookedAt(DesktopContext d, WindowInfo w) =>
        d.LastObservation[ToolCaller.Live.Id] = new DesktopContext.Observation(w.Bounds, w.Bounds.Width, w.Bounds.Height, Array.Empty<byte>(), DateTimeOffset.Now, w.Handle);

    [Fact]
    public async Task Typing_into_a_window_behind_never_touches_the_users_keyboard_or_focus()
    {
        var (d, keyboard, input, bg, win) = Setup();
        LookedAt(d, Notepad); // Gruby looked at Notepad, the user is playing a game in front

        var sw = Stopwatch.StartNew();
        var r = await keyboard.Handler(new JsonObject { ["text"] = "hello", ["enter"] = true }, Ctx());

        Assert.True(r.Ok, r.Error);
        Assert.Equal("background", r.Data?["how"]?.GetValue<string>());
        Assert.Equal(new[] { "type:42:hello", "key:42:enter" }, bg.Calls);
        Assert.Empty(input.Calls);      // the user's real keyboard was never used
        Assert.Equal(0, win.Focuses);   // the user's window stayed in front
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), "background typing must not wait for the user to stop moving the mouse");
    }

    [Fact]
    public async Task Typing_into_the_front_window_uses_real_input()
    {
        var (d, keyboard, input, bg, _) = Setup();
        bg.Idle = TimeSpan.FromSeconds(5);
        var r = await keyboard.Handler(new JsonObject { ["text"] = "hi" }, Ctx());

        Assert.True(r.Ok, r.Error);
        Assert.Equal("real input", r.Data?["how"]?.GetValue<string>());
        Assert.Equal(new[] { "type:hi" }, input.Calls);
        Assert.Empty(bg.Calls);
    }

    [Fact]
    public async Task With_background_control_off_it_brings_the_window_forward_and_gives_focus_back()
    {
        var (d, keyboard, input, bg, win) = Setup(backgroundControl: false);
        bg.Idle = TimeSpan.FromSeconds(5);
        LookedAt(d, Notepad);
        var r = await keyboard.Handler(new JsonObject { ["text"] = "hi" }, Ctx());

        Assert.True(r.Ok, r.Error);
        Assert.Equal("real input", r.Data?["how"]?.GetValue<string>());
        Assert.Empty(bg.Calls);
        Assert.Equal(2, win.Focuses); // Notepad forward, then the user's window back
    }
}
