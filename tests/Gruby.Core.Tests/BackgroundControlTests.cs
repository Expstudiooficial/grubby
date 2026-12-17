using System.Diagnostics;
using System.Text.Json.Nodes;
using Gruby.Core.Config;
using Gruby.Core.Desktop;
using Gruby.Core.Platform;
using Gruby.Core.Security;
using Gruby.Core.Tools;
using Gruby.Core.Tools.BuiltIn;
using Gruby.Core.Gemini.Live;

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
        public (int fx, int fy, int tx, int ty) LastDrag;
        public void Drag(int fromX, int fromY, int toX, int toY, MouseButton button, int durationMs) { Calls.Add("drag"); LastDrag = (fromX, fromY, toX, toY); }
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

    private static (DesktopContext d, ToolDefinition keyboard, FakeInput input, FakeBackground bg, FakeWindows win) Setup(bool backgroundControl = true, IUiAutomation? uia = null)
    {
        var input = new FakeInput();
        var bg = new FakeBackground();
        var win = new FakeWindows();
        var settings = new GrubySettings { BackgroundControl = backgroundControl, AllowDesktopControl = true };
        var d = new DesktopContext { Input = input, Background = bg, Windows = win, Lease = new DesktopLease(), Settings = () => settings, Uia = uia };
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

    [Fact]
    public async Task Chess_move_by_square_drags_from_e2_up_to_e4()
    {
        var (d, _, input, bg, _) = Setup();
        bg.Idle = TimeSpan.FromSeconds(5);
        LookedAt(d, Notepad);
        var tools = DesktopTools.Create(d).ToList();
        var board = tools.Single(t => t.Name == "board");
        var mouse = tools.Single(t => t.Name == "mouse");
        var set = await board.Handler(new JsonObject { ["action"] = "set", ["x1"] = 0, ["y1"] = 0, ["x2"] = 1000, ["y2"] = 1000 }, Ctx());
        Assert.True(set.Ok, set.Error);

        var r = await mouse.Handler(new JsonObject { ["action"] = "drag", ["cell"] = "e2", ["to_cell"] = "e4" }, Ctx());
        Assert.True(r.Ok, r.Error);
        Assert.Contains("drag", input.Calls);
        var (fx, fy, tx, ty) = input.LastDrag;
        Assert.Equal(fx, tx);           // same file
        Assert.True(ty < fy);           // e4 is above e2 for white
        Assert.InRange(fx, 100, 700);   // inside the board

        var bad = await mouse.Handler(new JsonObject { ["action"] = "drag", ["cell"] = "e2", ["to_cell"] = "z9" }, Ctx());
        Assert.False(bad.Ok);
    }

    [Fact]
    public async Task Pick_place_clicks_the_piece_then_the_square()
    {
        var (d, _, _, bg, _) = Setup();
        LookedAt(d, Notepad);
        var tools = DesktopTools.Create(d).ToList();
        await tools.Single(t => t.Name == "board").Handler(new JsonObject { ["action"] = "set", ["x1"] = 0, ["y1"] = 0, ["x2"] = 1000, ["y2"] = 1000 }, Ctx());
        var r = await tools.Single(t => t.Name == "mouse").Handler(new JsonObject { ["action"] = "pick_place", ["cell"] = "g1", ["to_cell"] = "f3" }, Ctx());
        Assert.True(r.Ok, r.Error);
        Assert.Equal(new[] { "click:42", "click:42" }, bg.Calls); // both clicks went to the game window in the background
    }

    [Fact]
    public async Task Clicking_x_y_without_a_look_is_refused()
    {
        var (d, _, input, bg, _) = Setup();
        var mouse = DesktopTools.Create(d).Single(t => t.Name == "mouse");
        var r = await mouse.Handler(new JsonObject { ["x"] = 500, ["y"] = 500 }, Ctx());
        Assert.False(r.Ok);
        Assert.Empty(input.Calls);
        Assert.Empty(bg.Calls);
    }

    private sealed class FakeUia(bool? present) : IUiAutomation
    {
        public string? Asked;
        public IReadOnlyList<UiElementInfo> Inspect(long windowHandle, int maxDepth, int maxElements) => Array.Empty<UiElementInfo>();
        public (bool ok, string message) Invoke(int elementId) => (false, "");
        public (bool ok, string message) SetValue(int elementId, string value) => (false, "");
        public bool? TextPresent(long window, string typed) { Asked = typed; return present; }
    }

    [Fact]
    public async Task Typing_that_didnt_land_is_reported_so_Gruby_cant_claim_it_did()
    {
        var uia = new FakeUia(false);
        var (d, keyboard, _, _, _) = Setup(uia: uia);
        LookedAt(d, Notepad);
        var r = await keyboard.Handler(new JsonObject { ["text"] = "hello" }, Ctx());
        Assert.Equal("hello", uia.Asked);
        Assert.StartsWith("NO", r.Data["verified"]!.GetValue<string>());

        var ok = Setup(uia: new FakeUia(true));
        LookedAt(ok.d, Notepad);
        var r2 = await ok.keyboard.Handler(new JsonObject { ["text"] = "hello" }, Ctx());
        Assert.StartsWith("yes", r2.Data["verified"]!.GetValue<string>());
    }

    [Fact]
    public async Task Typing_with_enter_isnt_checked_because_the_field_clears()
    {
        var uia = new FakeUia(false);
        var (d, keyboard, _, _, _) = Setup(uia: uia);
        LookedAt(d, Notepad);
        var r = await keyboard.Handler(new JsonObject { ["text"] = "hello", ["enter"] = true }, Ctx());
        Assert.Null(uia.Asked);
        Assert.False(r.Data.ContainsKey("verified"));
    }
}

public class LiveResumeTests
{
    /// <summary>Fake Live server: accepts fresh sessions, rejects resuming a conversation it has forgotten.</summary>
    private sealed class FakeServer
    {
        public readonly List<string> Setups = new();
        public string RejectReason = "Requested entity was not found. (session expired)";
        public ILiveTransport Create() => new Conn(this);

        private sealed class Conn(FakeServer s) : Gruby.Core.Gemini.Live.ILiveTransport
        {
            private string? _setup; private bool _sent;
            public int? CloseCode { get; private set; }
            public string? CloseReason { get; private set; }
            public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct) => Task.CompletedTask;
            public Task SendAsync(string json, CancellationToken ct) { if (_setup is null) { _setup = json; s.Setups.Add(json); } return Task.CompletedTask; }
            public async Task<string?> ReceiveAsync(CancellationToken ct)
            {
                if (_setup is not null && _setup.Contains("old-handle")) { CloseCode = 1008; CloseReason = s.RejectReason; return null; }
                if (!_sent) { _sent = true; return "{\"setupComplete\":{},\"sessionResumptionUpdate\":{\"newHandle\":\"old-handle\",\"resumable\":true}}"; }
                try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
                return null;
            }
            public Task CloseAsync(CancellationToken ct) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData("Requested entity was not found.")]
    [InlineData("Session resumption handle expired")]
    [InlineData("BidiGenerateContent session expired")]
    public async Task Expired_resume_handle_falls_back_to_a_fresh_session(string reason)
    {
        var server = new FakeServer { RejectReason = reason };
        await using var live = new Gruby.Core.Gemini.Live.LiveSession("test-model", () => "test-key",
            h => new JsonObject { ["setup"] = new JsonObject { ["handle"] = h } }, server.Create)
        { Delay = (_, _) => Task.CompletedTask };

        await live.StartAsync(CancellationToken.None);   // first conversation; server hands out "old-handle"
        Assert.Equal("old-handle", live.ResumeHandle);
        await live.StopAsync();

        await live.StartAsync(CancellationToken.None);   // later: server has forgotten it → must not error out
        Assert.True(live.IsConnected);
        Assert.Equal(3, server.Setups.Count);
        Assert.Contains("old-handle", server.Setups[1]);
        Assert.DoesNotContain("old-handle", server.Setups[2]); // retried fresh, right away
    }

    [Fact]
    public async Task Expired_api_key_says_so_plainly()
    {
        var server = new FakeServer();
        await using var live = new Gruby.Core.Gemini.Live.LiveSession("m", () => "k", _ => new JsonObject(), () => new KeyExpired()) { Delay = (_, _) => Task.CompletedTask };
        var ex = await Assert.ThrowsAsync<Gruby.Core.Gemini.Live.LiveFatalException>(() => live.StartAsync(CancellationToken.None));
        Assert.Equal(Gruby.Core.Gemini.Live.LiveCloseKind.AuthError, ex.Kind);
        Assert.Contains("expired", ex.Message);
    }

    private sealed class KeyExpired : Gruby.Core.Gemini.Live.ILiveTransport
    {
        public int? CloseCode => 1008;
        public string? CloseReason => "API key expired. Please renew the API key.";
        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct) => Task.CompletedTask;
        public Task SendAsync(string json, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> ReceiveAsync(CancellationToken ct) => Task.FromResult<string?>(null);
        public Task CloseAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

public class FriendlyErrorTests
{
    [Theory]
    [InlineData("Socket closed during setup (1011): Internal error encountered.", "having a moment")]
    [InlineData("No such host is known.", "internet")]
    [InlineData("Socket closed during setup (1006): weird", "Say “Hey Gruby” to try again")]
    public void Errors_read_like_a_human_wrote_them(string raw, string expected) =>
        Assert.Contains(expected, Gruby.Core.Orchestration.GrubyBrain.FriendlyError(new IOException(raw)));

    [Fact]
    public void Wake_sound_is_short_and_quiet()
    {
        var pcm = Gruby.Core.Audio.Earcons.Wake();
        Assert.InRange(pcm.Length / 2 / 24000.0, 0.1, 0.4); // seconds
        short peak = 0;
        for (int i = 0; i < pcm.Length; i += 2) peak = Math.Max(peak, Math.Abs((short)(pcm[i] | pcm[i + 1] << 8)));
        Assert.InRange(peak, 1000, 9000);
    }
}
