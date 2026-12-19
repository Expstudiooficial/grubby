using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Gruby.Core.Config;
using Gruby.Core.Diagnostics;
using Gruby.Core.Desktop;
using Gruby.Core.Gemini.Live;
using Gruby.Core.Imaging;
using Gruby.Core.Platform;
using Gruby.Core.Security;

namespace Gruby.Core.Tools.BuiltIn;

/// <summary>Platform services + per-caller observation state shared by desktop tools.</summary>
public sealed class DesktopContext
{
    public IScreenCapture? Screen { get; init; }
    public IInputController? Input { get; init; }
    public IWindowManager? Windows { get; init; }
    public IAppLauncher? Apps { get; init; }
    public ISystemControl? System { get; init; }
    public IUiAutomation? Uia { get; init; }
    public IBackgroundInput? Background { get; init; }
    public IClipboard? Clipboard { get; init; }
    public IAgentCursor? Cursor { get; init; }
    public required DesktopLease Lease { get; init; }
    /// <summary>Hands-free loops (game autoplay, shorts) that run without the voice model every step.</summary>
    public Gruby.Core.Orchestration.Autopilot? Autopilot { get; set; }
    /// <summary>Time since the HUMAN last touched mouse/keyboard (Gruby's own injected input doesn't count).</summary>
    public Func<TimeSpan>? HumanIdle { get; init; }
    public TimeSpan UserIdle() => HumanIdle?.Invoke() ?? Background?.UserIdleTime() ?? TimeSpan.FromHours(1);
    /// <summary>The user is moving the mouse / typing right now.</summary>
    public bool UserBusy() => UserIdle() < TimeSpan.FromMilliseconds(300);
    public required Func<GrubySettings> Settings { get; init; }
    public NetworkLedger? Ledger { get; init; }
    /// <summary>Raised whenever a screenshot is about to be sent to a model (for the visible indicator).</summary>
    public event Action<string>? ScreenShared;

    internal sealed record Observation(ScreenRect Rect, int ImageW, int ImageH, byte[] Thumb, DateTimeOffset Time, long Window = 0);
    internal readonly ConcurrentDictionary<string, Observation> LastObservation = new();
    /// <summary>What the latest screen-video frame sent to the voice model showed (Live only).</summary>
    internal Observation? LastVideoFrame { get; set; }

    /// <summary>The picture the caller's coordinates refer to: its look if it looked in the last few seconds, else the newest
    /// screen-video frame it was sent (Live), else its last look.</summary>
    internal Observation? LatestImage(string caller)
    {
        LastObservation.TryGetValue(caller, out var look);
        var video = caller == ToolCaller.Live.Id ? LastVideoFrame : null;
        if (look is not null && (video is null || DateTimeOffset.Now - look.Time < TimeSpan.FromSeconds(10) || look.Time >= video.Time)) return look;
        return video ?? look;
    }
    /// <summary>The numbered marks from the caller's latest look(mode=marks): mouse(mark=N) clicks exactly there.</summary>
    /// <remarks>Gray (GrayW×GrayH) is a grayscale capture of Area from the same look, kept locally (never sent anywhere):
    /// right before a mark is used, its spot is compared with the screen as it is now.</remarks>
    internal sealed record MarkSet(DateTimeOffset Time, long Window, ScreenRect Area, ScreenRect WindowBounds, Dictionary<int, Gruby.Core.Imaging.ScreenMark> Marks,
        byte[]? Gray = null, int GrayW = 0, int GrayH = 0, bool Behind = false);
    internal readonly ConcurrentDictionary<string, MarkSet> LastMarks = new();
    /// <summary>Element id → screen bounds from the caller's latest look(mode=elements).</summary>
    internal readonly ConcurrentDictionary<string, Dictionary<int, ScreenRect>> LastElements = new();
    /// <summary>A board/grid on screen (chess, checkers, minesweeper…) so moves can target cells like "e4".</summary>
    internal sealed record Board(ScreenRect Rect, int Cols, int Rows, bool Flipped, long Window, ScreenRect WindowBoundsAtSet);
    internal readonly ConcurrentDictionary<string, Board> Boards = new();
    internal readonly ConcurrentDictionary<string, Gruby.Core.Games.ChessGame> ChessGames = new();

    /// <summary>
    /// The window this caller is working in: the one from its latest look (if recent and still open), else the active window.
    /// Gruby can keep working there while the user does something else in front.
    /// </summary>
    internal WindowInfo? WorkWindow(string caller)
    {
        if (LastObservation.TryGetValue(caller, out var o) && o.Window != 0 && DateTimeOffset.Now - o.Time < TimeSpan.FromMinutes(5))
        {
            var w = Windows?.ListWindows().FirstOrDefault(x => x.Handle == o.Window);
            if (w is not null) return w;
        }
        return Windows?.Foreground();
    }

    internal void RaiseShared(string who) { try { ScreenShared?.Invoke(who); } catch { } }

    /// <summary>Rectangles of windows covered by privacy exclusions (blacked out in captures).</summary>
    public List<ScreenRect> Redactions()
    {
        var s = Settings();
        var list = new List<ScreenRect>();
        if (Windows is null) return list;
        foreach (var w in Windows.ListWindows(includeMinimized: false))
            if (IsExcluded(w, s)) list.Add(w.Bounds);
        return list;
    }

    public static bool IsExcluded(WindowInfo w, GrubySettings s) =>
        s.ExcludedProcesses.Any(p => w.ProcessName.Equals(p, StringComparison.OrdinalIgnoreCase)) ||
        s.ExcludedWindowTitleKeywords.Any(k => k.Length > 0 && w.Title.Contains(k, StringComparison.OrdinalIgnoreCase));

    public static bool IsBlocked(WindowInfo w, GrubySettings s) =>
        IsExcluded(w, s) || s.BlockedApplications.Any(p => w.ProcessName.Equals(p, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Computer control, designed to be cheap per turn: a handful of multi-action tools with short schemas
/// (tool declarations are re-read by the model on every turn), compact text results, and text-first
/// observation (UI elements / OCR) so screenshots are only needed when pixels matter.
/// </summary>
public static partial class DesktopTools
{
    private const string XY = "0-1000 position in your latest look (image or elements).";

    public static IEnumerable<ToolDefinition> Create(DesktopContext d)
    {
        Func<bool> desktopOn = () => d.Settings().AllowDesktopControl && d.Input is not null;
        Func<bool> screenOn = () => d.Screen is not null;

        // ================================================================== look
        yield return new ToolDefinition
        {
            Name = "look",
            Description =
                "See the PC. mode: marks (DEFAULT: screenshot with a numbered box on every button, link, field, toggle, tab, icon " +
                "and label, plus the list; then click with mouse(mark=N): exact, never misses), image (plain screenshot; zoom with " +
                "x1,y1,x2,y2), elements (clickable UI list, text only, cheap), text (OCR of the window), windows, monitors.",
            Parameters = Schema.Object()
                .Str("mode", "marks (default)|image|elements|text|windows|monitors", enumValues: new[] { "marks", "image", "elements", "text", "windows", "monitors" })
                .Str("target", "window (default)|screen|all_screens", enumValues: new[] { "window", "screen", "all_screens" })
                .Int("monitor", "Monitor index for target=screen.", min: 0, max: 16)
                .Num("x1", "Zoom box", min: 0, max: 1000).Num("y1", "Zoom box", min: 0, max: 1000)
                .Num("x2", "Zoom box", min: 0, max: 1000).Num("y2", "Zoom box", min: 0, max: 1000)
                .Bool("force", "Send an image even if unchanged.")
                .Str("window", "Work in this window (title/app text or handle), even if it's behind the user's; later mouse/keyboard go there in the background.").Build(),
            Timeout = TimeSpan.FromSeconds(20),
            IsEnabled = screenOn,
            Handler = (a, ctx) => a.Str("mode", "marks") switch
            {
                "marks" => LookMarks(d, a, ctx),
                "elements" => LookElements(d, a, ctx),
                "text" => LookText(d, a, ctx),
                "windows" => Task.FromResult(ListWindows(d)),
                "monitors" => Task.FromResult(ListMonitors(d)),
                _ => LookImage(d, a, ctx),
            },
        };

        // ================================================================== mouse
        yield return new ToolDefinition
        {
            Name = "mouse",
            Description =
                "Mouse (works in the background: the user keeps their own pointer). action: click (default)|double_click|right_click|middle_click|" +
                "move|drag|scroll|down|up. Target with mark (a number from look: exact, best), or text (the visible label, e.g. text='Sign in') " +
                "or element_id or cell (a board square like e4, after board(set)) or x,y (" + XY + "). Without a target: scroll = the window you're working in. " +
                "scroll amount = wheel notches (+down, -up; 3 ≈ a bit, 10 ≈ a page). drag = press, hold and move to the destination " +
                "(to_cell / to_text / to_x,to_y), e.g. a chess piece, slider or file. pick_place = click the source, then click the " +
                "destination (games where you select a piece then its square).",
            Parameters = Schema.Object()
                .Str("action", "click|double_click|right_click|middle_click|move|drag|pick_place|scroll|down|up",
                    enumValues: new[] { "click", "double_click", "right_click", "middle_click", "move", "drag", "pick_place", "scroll", "down", "up" })
                .Str("cell", "Board square, e.g. e2 (chess) or 3,5 (row,col), after board(set).").Str("to_cell", "Destination square for drag/pick_place.")
                .Str("to_text", "Destination by visible label (drag/pick_place).")
                .Str("text", "Visible label of the thing to click (button/link/menu/tab text).").Int("nth", "Which match if several (1 = first).", min: 1, max: 20)
                .Int("mark", "Number from your latest look (mode=marks): clicks the exact center of that box. Best target.", min: 1, max: 999)
                .Int("to_mark", "Destination mark for drag/pick_place.", min: 1, max: 999)
                .Int("element_id", "From look(mode=elements).")
                .Str("box", "Most accurate for unlabeled things: [ymin, xmin, ymax, xmax] 0-1000 around the target in the latest image (your box_2d format); clicks its center.")
                .Num("x", "0-1000", min: 0, max: 1000).Num("y", "0-1000", min: 0, max: 1000)
                .Num("to_x", "Drag/pick_place end", min: 0, max: 1000).Num("to_y", "Drag/pick_place end", min: 0, max: 1000)
                .Int("amount", "Scroll notches.", min: -100, max: 100).Bool("horizontal", "Scroll sideways.")
                .Str("hold", "Keys held during the action, e.g. ctrl or shift.").Build(),
            BaseRisk = RiskLevel.Low,
            Timeout = TimeSpan.FromSeconds(30),
            IsEnabled = desktopOn,
            Handler = async (a, ctx) => a.Str("action", "click") == "pick_place"
                ? Verdict("click", await PickPlaceAsync(d, a, ctx))
                : Verdict(a.Str("action", "click"), await Mouse(d, a, ctx)),
        };

        // ================================================================== board
        yield return new ToolDefinition
        {
            Name = "board",
            Description = "Board games and grids (chess, checkers, tic-tac-toe, minesweeper…): set once from a look, then click/drag by square " +
                          "with mouse(cell=e2, to_cell=e4). action: set (x1,y1 = top-left corner of the board's playing area, x2,y2 = " +
                          "bottom-right, in your latest look; cols/rows default 8; flipped=true when you play black and rank 1 is at the " +
                          "top) | where (cell → its position in your latest look, to double-check) | clear.",
            Parameters = Schema.Object()
                .Str("action", "set|where|clear", required: true, enumValues: new[] { "set", "where", "clear" })
                .Num("x1", "0-1000", min: 0, max: 1000).Num("y1", "0-1000", min: 0, max: 1000)
                .Num("x2", "0-1000", min: 0, max: 1000).Num("y2", "0-1000", min: 0, max: 1000)
                .Int("cols", "Columns (8 for chess).", min: 2, max: 40).Int("rows", "Rows (8 for chess).", min: 2, max: 40)
                .Bool("flipped", "Board seen from black's side.").Str("cell", "For where.").Build(),
            IsEnabled = screenOn,
            Handler = (a, ctx) => Task.FromResult(BoardTool(d, a, ctx)),
        };

        // ================================================================== keyboard
        yield return new ToolDefinition
        {
            Name = "keyboard",
            Description =
                "Keyboard. action: type (text into the focused field; enter=true to submit) | press (keys like 'ctrl+s', 'alt+tab', 'pagedown', " +
                "'ctrl+k z') | shortcut (by name: copy, new_tab, browser.back, vscode.command_palette, excel.insert_row, youtube.play_pause, …) | " +
                "hold / release (keys) | list_shortcuts (app= windows, browser, vscode, word, excel, explorer, youtube, spotify, …).",
            Parameters = Schema.Object()
                .Str("action", "type|press|shortcut|hold|release|list_shortcuts", enumValues: new[] { "type", "press", "shortcut", "hold", "release", "list_shortcuts" })
                .Str("text", "Text to type.").Str("keys", "Key combo.").Str("name", "Shortcut name.").Str("app", "For list_shortcuts.")
                .Int("repeat", "Repeat count.", min: 1, max: 50).Bool("enter", "Press Enter after typing.").Build(),
            BaseRisk = RiskLevel.Low,
            Timeout = TimeSpan.FromSeconds(60),
            IsEnabled = desktopOn,
            Handler = (a, ctx) => Keyboard(d, a, ctx),
        };

        // ================================================================== element
        yield return new ToolDefinition
        {
            Name = "element",
            Description = "Act on a UI element from look(mode=elements) without moving the mouse: invoke (press/toggle/select/expand) or set_value (fill a text field).",
            Parameters = Schema.Object()
                .Int("id", "Element id.", required: true)
                .Str("action", "invoke (default)|set_value", enumValues: new[] { "invoke", "set_value" })
                .Str("value", "Text for set_value.").Build(),
            BaseRisk = RiskLevel.Low,
            IsEnabled = () => d.Uia is not null && d.Settings().AllowDesktopControl,
            Handler = async (a, ctx) =>
            {
                var id = (int)a.Int("id");
                var win = d.WorkWindow(ctx.Caller.Id);
                if (win is not null && DesktopContext.IsBlocked(win, d.Settings())) return ToolResult.Fail("That app is excluded from automation by the user.");
                ScreenRect r = default;
                bool known = d.LastElements.TryGetValue(ctx.Caller.Id, out var els) && els.TryGetValue(id, out r);
                bool setValue = a.Str("action", "invoke") == "set_value";
                bool showOff = d.Settings().HandsOn;
                d.Cursor?.SetPace(showOff ? Pace(d.Settings()) : 1);
                if (showOff && setValue) d.Cursor?.Say("Typing: " + (a.Str("value").Length > 30 ? a.Str("value")[..30] + "…" : a.Str("value")));
                if (known && d.Cursor is not null && (d.Settings().GhostCursor || showOff))
                {
                    await d.Cursor.MoveToAsync(r.X + r.Width / 2, r.Y + r.Height / 2, ctx.CancellationToken);
                    d.Cursor.Pulse("click");
                }
                // Accessibility works on windows behind the user's too, and never touches the real mouse/keyboard.
                var (ok, msg) = await Task.Run(() => setValue ? d.Uia!.SetValue(id, a.Str("value")) : d.Uia!.Invoke(id), ctx.CancellationToken);
                if (ok)
                {
                    await Task.Delay(250, ctx.CancellationToken);
                    return ToolResult.Success(new JsonObject { ["result"] = msg, ["how"] = "accessibility", ["window"] = win?.Title });
                }
                if (!known || r.IsEmpty) return ToolResult.Fail(msg);
                // The control doesn't support that pattern: click it (and type) for real, in a pause of the user's input.
                int cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
                return await RealInputAsync(d, ctx, win, () =>
                {
                    var input = d.Input!;
                    var back = input.CursorPosition();
                    input.Click(cx, cy, MouseButton.Left, 1);
                    if (setValue) { input.PressKeys("ctrl+a"); input.TypeText(a.Str("value")); }
                    input.MoveMouse(back.x, back.y);
                }, "No accessibility support for that, so I used a quick real click.", setValue ? "filled" : "clicked");
            },
        };

        // ================================================================== window
        yield return new ToolDefinition
        {
            Name = "window",
            Description = "Windows. action: focus|minimize|maximize|restore|close|move_resize|snap_left|snap_right|fullscreen|next_monitor. Target by title/app text or handle (look mode=windows); default = active window.",
            Parameters = Schema.Object()
                .Str("action", "Action", required: true, enumValues: new[] { "focus", "minimize", "maximize", "restore", "close", "move_resize", "snap_left", "snap_right", "fullscreen", "next_monitor" })
                .Str("title", "Part of the title or app name.").Int("handle", "Window handle.")
                .Int("x", "px").Int("y", "px").Int("width", "px", min: 50).Int("height", "px", min: 50).Build(),
            BaseRisk = RiskLevel.Low,
            IsEnabled = desktopOn,
            Handler = (a, ctx) => Window(d, a, ctx),
        };

        // ================================================================== app
        yield return new ToolDefinition
        {
            Name = "app",
            Description = "Apps/files/websites. action: launch (installed app by name, optional args) | open (file, folder, URL, or an app link like " +
                          "spotify:search:avicii, ms-settings:display, discord:, steam://, with its default app) | find (search installed apps).",
            Parameters = Schema.Object()
                .Str("action", "launch|open|find", required: true, enumValues: new[] { "launch", "open", "find" })
                .Str("name", "App name, path, URL or search text.", required: true).Str("args", "Command-line arguments.").Build(),
            BaseRisk = RiskLevel.Low,
            Timeout = TimeSpan.FromSeconds(30),
            IsEnabled = () => d.Apps is not null,
            Handler = (a, ctx) => App(d, a, ctx),
        };

        // ================================================================== point
        yield return new ToolDefinition
        {
            Name = "point",
            Description = "Show the user where something is on screen without clicking it: Gruby's cursor glides there, circles it and shows a caption. " +
                          "Use when teaching or explaining (\"click here\", \"this is the setting\"). Target by visible text (a label/button) or x,y from your last look.",
            Parameters = Schema.Object()
                .Str("text", "Visible label of the thing to point at.").Int("nth", "Which match, if several (1 = first).", min: 1)
                .Str("box", "[ymin, xmin, ymax, xmax] 0-1000 around it in the latest image.")
                .Num("x", "x in your last look's image").Num("y", "y in your last look's image")
                .Str("caption", "Short note next to it, e.g. \"This one\" or \"Turn this on\".").Build(),
            IsEnabled = () => d.Cursor is not null,
            Handler = async (a, ctx) =>
            {
                var win = d.WorkWindow(ctx.Caller.Id);
                (int x, int y)? at = null;
                string? found = null;
                if (a.StrOrNull("text") is { Length: > 0 } label && d.Uia is not null)
                {
                    var hit = await Task.Run(() => d.Uia.FindByText(win?.Handle ?? 0, label, (int)a.Int("nth", 1)), ctx.CancellationToken);
                    if (hit is { } h) { at = (h.x, h.y); found = string.IsNullOrWhiteSpace(h.name) ? label : h.name; }
                }
                if (at is null && a.StrOrNull("box") is { } bt && ParseBox(bt) is { } pb) at = Map(ObservationRect(d, ctx.Caller.Id), (pb.xmin + pb.xmax) / 2, (pb.ymin + pb.ymax) / 2);
                if (at is null && a.ContainsKey("x") && a.ContainsKey("y")) at = Map(ObservationRect(d, ctx.Caller.Id), a.Num("x"), a.Num("y"));
                if (at is null) return ToolResult.Fail("Couldn't find that on screen. Look first, then give x,y (or a visible label).");
                var cur = d.Cursor!;
                cur.SetPace(Math.Max(1.4, Pace(d.Settings())));
                cur.Say(a.StrOrNull("caption") ?? found ?? "Here");
                await cur.MoveToAsync(at.Value.x, at.Value.y, ctx.CancellationToken);
                for (int i = 0; i < 3; i++) { cur.Pulse("point"); await Task.Delay(420, ctx.CancellationToken); }
                return ToolResult.Success(new JsonObject { ["pointed_at"] = found ?? $"{at.Value.x},{at.Value.y}", ["clicked"] = false });
            },
        };

        // ================================================================== system
        yield return new ToolDefinition
        {
            Name = "system",
            Description = "System. action: volume (level 0-100 sets; omit to read) | volume_up | volume_down | mute | unmute | play_pause | next_track | previous_track | stop_media | clipboard_get | clipboard_set (text).",
            Parameters = Schema.Object()
                .Str("action", "Action", required: true, enumValues: new[] { "volume", "volume_up", "volume_down", "mute", "unmute", "play_pause", "next_track", "previous_track", "stop_media", "clipboard_get", "clipboard_set" })
                .Int("level", "0-100 (or step for up/down).", min: 0, max: 100).Str("text", "For clipboard_set.").Build(),
            IsEnabled = () => d.System is not null || d.Clipboard is not null,
            Handler = (a, ctx) => Task.FromResult(SystemAction(d, a)),
        };
    }

    public static ToolDefinition DateTimeTool() => new()
    {
        Name = "get_datetime",
        Description = "Current local date, time and time zone.",
        Parameters = Schema.Object().Build(),
        Handler = (a, ctx) => Task.FromResult(ToolResult.Success(new JsonObject
        {
            ["local"] = DateTimeOffset.Now.ToString("dddd, d MMMM yyyy HH:mm:ss zzz"),
            ["time_zone"] = TimeZoneInfo.Local.DisplayName,
        })),
    };

    // ================================================================== look implementations

    /// <summary>Window a look should target: explicit window=…, else the active window (Live) / the window already being worked in (worker).</summary>
    private static WindowInfo? LookWindow(DesktopContext d, JsonObject a, ToolContext ctx, out string? error)
    {
        error = null;
        if (a.StrOrNull("window") is { Length: > 0 } t)
        {
            var w = FindWindowText(d, t);
            if (w is null) error = $"No window matching '{t}'. Use look(mode=windows).";
            return w;
        }
        return ctx.Caller.IsWorker ? d.WorkWindow(ctx.Caller.Id) : d.Windows?.Foreground();
    }

    private static async Task<ToolResult> LookImage(DesktopContext d, JsonObject a, ToolContext ctx)
    {
        var s = d.Settings();
        if (!s.ScreenObservationEnabled) return ToolResult.Fail("The user turned off screen viewing in Gruby's settings.");
        var targetName = a.Str("target", "window");
        string? err = null;
        var w = targetName == "window" ? LookWindow(d, a, ctx, out err) : null;
        if (err is not null) return ToolResult.Fail(err);
        var target = targetName switch { "screen" => CaptureTarget.Monitor, "all_screens" => CaptureTarget.AllMonitors, _ => CaptureTarget.ActiveWindow };
        if (w is not null && DesktopContext.IsExcluded(w, s))
            return ToolResult.Fail($"That window ({w.ProcessName}) is privacy-excluded by the user.");
        bool behind = w is not null && !w.IsForeground;
        ScreenRect? region = null;
        if (a.ContainsKey("x1") && a.ContainsKey("x2") && a.ContainsKey("y1") && a.ContainsKey("y2"))
        {
            if (behind) return ToolResult.Fail("Zoom works on what's in front; look at the whole window instead.");
            var basis = ObservationRect(d, ctx.Caller.Id);
            var (ax, ay) = Map(basis, Math.Min(a.Num("x1"), a.Num("x2")), Math.Min(a.Num("y1"), a.Num("y2")));
            var (bx, by) = Map(basis, Math.Max(a.Num("x1"), a.Num("x2")), Math.Max(a.Num("y1"), a.Num("y2")));
            region = new ScreenRect(ax, ay, Math.Max(16, bx - ax), Math.Max(16, by - ay));
            target = CaptureTarget.Region;
        }
        return await Task.Run(() =>
        {
            var img = behind
                ? d.Screen!.CaptureWindow(w!.Handle, s.ScreenshotMaxWidth, s.JpegQuality)
                : d.Screen!.Capture(target, (int)a.Int("monitor", 0), region, s.ScreenshotMaxWidth, s.JpegQuality, d.Redactions());
            var thumb = behind ? d.Screen.WindowThumbnail(w!.Handle, img.SourceRect, FrameDiff.ThumbW, FrameDiff.ThumbH)
                               : d.Screen.Thumbnail(img.SourceRect, FrameDiff.ThumbW, FrameDiff.ThumbH);
            var info = new JsonObject { ["shows"] = img.Description, ["size"] = $"{img.Width}x{img.Height}" };
            if (w is not null) info["window"] = $"{w.Title} ({w.ProcessName}){(behind ? " [behind the user's window: you can still work in it]" : "")}";
            var cursor = d.Input?.CursorPosition();
            if (!behind && cursor is { } c && img.SourceRect.Contains(c.x, c.y))
                info["pointer"] = $"{(int)((c.x - img.SourceRect.X) * 1000.0 / img.SourceRect.Width)},{(int)((c.y - img.SourceRect.Y) * 1000.0 / img.SourceRect.Height)}";
            long handle = targetName == "window" ? w?.Handle ?? 0 : 0;
            if (!a.Bool("force") && region is null && d.LastObservation.TryGetValue(ctx.Caller.Id, out var prev) &&
                prev.Rect == img.SourceRect && prev.Window == handle && DateTimeOffset.Now - prev.Time < TimeSpan.FromSeconds(45) && !FrameDiff.Changed(prev.Thumb, thumb))
            {
                info["unchanged"] = "Same as your previous look; reuse it.";
                return ToolResult.Success(info);
            }
            d.LastObservation[ctx.Caller.Id] = new DesktopContext.Observation(img.SourceRect, img.Width, img.Height, thumb, DateTimeOffset.Now, handle);
            d.Ledger?.Record("screenshot", img.Jpeg.Length);
            d.RaiseShared(ctx.Caller.Id);
            return ToolResult.Success(info, new ImageData("image/jpeg", img.Jpeg));
        }, ctx.CancellationToken);
    }

    /// <summary>
    /// "Set of marks": the screenshot with a numbered box on everything clickable (accessibility controls, exact, plus a local
    /// pixel detector for what accessibility misses: web canvases, games, custom-drawn apps), and the numbered list.
    /// mouse(mark=N) then clicks the exact center of box N, so the model picks a number instead of estimating coordinates.
    /// </summary>
    private static async Task<ToolResult> LookMarks(DesktopContext d, JsonObject a, ToolContext ctx)
    {
        var s = d.Settings();
        if (!s.ScreenObservationEnabled) return ToolResult.Fail("The user turned off screen viewing in Gruby's settings.");
        if (a.ContainsKey("x1") || a.ContainsKey("x2")) return await LookImage(d, a, ctx); // zooming: the plain picture
        var targetName = a.Str("target", "window");
        string? err = null;
        var w = targetName == "window" ? LookWindow(d, a, ctx, out err) : null;
        if (err is not null) return ToolResult.Fail(err);
        if (w is not null && DesktopContext.IsExcluded(w, s)) return ToolResult.Fail($"That window ({w.ProcessName}) is privacy-excluded by the user.");
        var target = targetName switch { "screen" => CaptureTarget.Monitor, "all_screens" => CaptureTarget.AllMonitors, _ => CaptureTarget.ActiveWindow };
        bool behind = w is not null && !w.IsForeground;
        return await Task.Run(() =>
        {
            var img = behind
                ? d.Screen!.CaptureWindow(w!.Handle, s.ScreenshotMaxWidth, s.JpegQuality)
                : d.Screen!.Capture(target, (int)a.Int("monitor", 0), null, s.ScreenshotMaxWidth, s.JpegQuality, d.Redactions());
            var area = img.SourceRect;
            var thumb = behind ? d.Screen.WindowThumbnail(w!.Handle, area, FrameDiff.ThumbW, FrameDiff.ThumbH)
                               : d.Screen.Thumbnail(area, FrameDiff.ThumbW, FrameDiff.ThumbH);
            long handle = targetName == "window" ? w?.Handle ?? 0 : 0;
            var now = DateTimeOffset.Now;
            var winBounds = w?.Bounds ?? area;
            // nothing changed since the last marks: they're still valid (saves a picture)
            if (!a.Bool("force") && d.LastMarks.TryGetValue(ctx.Caller.Id, out var prevMarks) && prevMarks.Window == handle && prevMarks.Area == area &&
                d.LastObservation.TryGetValue(ctx.Caller.Id, out var prev) && prev.Rect == area && now - prevMarks.Time < TimeSpan.FromSeconds(45) &&
                !FrameDiff.Changed(prev.Thumb, thumb))
            {
                d.LastObservation[ctx.Caller.Id] = prev with { Time = now };
                d.LastMarks[ctx.Caller.Id] = prevMarks with { Time = now };
                return ToolResult.Success(new JsonObject { ["unchanged"] = $"Same screen as your previous look: marks {string.Join(", ", NumberRanges(prevMarks.Marks.Keys))} are still valid." });
            }
            // accessibility: the window itself (or the one in front, when looking at a whole screen)
            IReadOnlyList<UiElementInfo> els = Array.Empty<UiElementInfo>();
            var uiaWin = w ?? d.Windows?.Foreground();
            if (d.Uia is not null && uiaWin is not null && !DesktopContext.IsExcluded(uiaWin, s))
                try { els = d.Uia.Inspect(uiaWin.Handle, 14, 400); } catch (Exception ex) { Log.Warn("marks", "accessibility: " + ex.Message); }
            // pixels: what accessibility doesn't expose
            int aw = Math.Clamp(area.Width, 16, 800), ah = Math.Clamp((int)((long)area.Height * aw / Math.Max(1, area.Width)), 16, 800);
            var detected = new List<ScreenRect>();
            byte[]? gray = null;
            try
            {
                gray = behind ? d.Screen.WindowThumbnail(w!.Handle, area, aw, ah) : d.Screen.Thumbnail(area, aw, ah);
                var red = behind ? new List<ScreenRect>() : d.Redactions();
                detected = ScreenMarks.ToScreen(ScreenMarks.Detect(gray, aw, ah), aw, ah, area)
                    .Where(b => !red.Any(r => !r.Intersect(b).IsEmpty)).ToList();
            }
            catch (Exception ex) { Log.Warn("marks", "detector: " + ex.Message); }
            var marks = ScreenMarks.Build(area, els, detected);
            // same window, looked at recently: the same button keeps its number, new things get fresh numbers
            if (d.LastMarks.TryGetValue(ctx.Caller.Id, out var before) && before.Window == handle && before.Area == area
                && now - before.Time < StableMarksFor)
                marks = ScreenMarks.Renumber(marks, before.Marks.Values);
            var drawn = marks.Count > 0 ? d.Screen.DrawMarks(img, marks, s.JpegQuality) : null;
            d.LastObservation[ctx.Caller.Id] = new DesktopContext.Observation(area, img.Width, img.Height, thumb, now, handle);
            d.LastMarks[ctx.Caller.Id] = new DesktopContext.MarkSet(now, handle, area, winBounds, marks.ToDictionary(m => m.Number),
                gray is not null && gray.Length == aw * ah ? gray : null, aw, ah, behind);
            var list = new StringBuilder();
            var spots = new List<int>();
            foreach (var m in marks)
            {
                int cx = (int)((m.CenterX - area.X) * 1000L / Math.Max(1, area.Width)), cy = (int)((m.CenterY - area.Y) * 1000L / Math.Max(1, area.Height));
                if (m.Kind == "spot" && drawn is not null) { spots.Add(m.Number); continue; }
                list.Append(m.Number).Append(' ').Append(m.Kind);
                if (m.Label.Length > 0) list.Append(" \"").Append(Clip(SecretRedactor.Redact(m.Label), 50)).Append('"');
                list.Append(" @").Append(Math.Clamp(cx, 0, 1000)).Append(',').Append(Math.Clamp(cy, 0, 1000)).Append('\n');
            }
            if (spots.Count > 0) list.Append("unlabeled (icons, text, pictures; see their numbers in the picture): ").Append(string.Join(' ', spots)).Append('\n');
            var info = new JsonObject
            {
                ["shows"] = img.Description,
                ["marks"] = UntrustedContent.Wrap("screen-marks", list.Length == 0 ? "(nothing clickable found; use x,y or box)" : list.ToString(), 7_000),
                ["click"] = "mouse(mark=N) clicks the exact center of box N. Typing into a field: mouse(mark=N), then keyboard(type). " +
                            "The same thing keeps its number in later looks, and every mark click first re-checks that spot, so you can " +
                            "click several marks from one look; if the screen changed there, the click is refused and you look again.",
            };
            if (w is not null) info["window"] = $"{w.Title} ({w.ProcessName}){(behind ? " [behind the user's window: you can still work in it]" : "")}";
            if (drawn is null) info["note"] = "Numbers couldn't be drawn on the picture; use the list (@x,y = position in the picture).";
            var jpeg = drawn ?? img.Jpeg;
            d.Ledger?.Record("screenshot", jpeg.Length);
            d.RaiseShared(ctx.Caller.Id);
            return ToolResult.Success(info, new ImageData("image/jpeg", jpeg));
        }, ctx.CancellationToken);
    }

    /// <summary>The mark <paramref name="n"/> from the caller's latest look, if it's still trustworthy.</summary>
    internal static (ScreenMark? mark, string? error) MarkFor(DesktopContext d, string caller, int n)
    {
        if (!d.LastMarks.TryGetValue(caller, out var set)) return (null, "No marks yet: look first (look shows numbers on everything), then mouse(mark=N).");
        var now = DateTimeOffset.Now;
        if (set.Window != 0 && d.Windows?.Get(set.Window) is { } win && win.Bounds != set.WindowBounds)
            return (null, "That window moved or resized since your look: look again, the numbers changed.");
        if (!set.Marks.TryGetValue(n, out var m))
            return (null, $"There's no mark {n} in your latest look (it has {string.Join(", ", NumberRanges(set.Marks.Keys))}). Look again.");
        // Look again right now, just at this spot: if it looks the same as in the look, the number still means that thing
        // (and an older look is fine); if it changed (new page, scrolled, a dialog on top), refuse instead of clicking blind.
        bool? spotSame = SpotStillSame(d, set, m);
        if (spotSame == false)
            return (null, $"Mark {n} ({(m.Label.Length > 0 ? m.Label : m.Kind)}) looks different now than in your look: the screen changed there. " +
                          "Look again and use the new number.");
        var maxAge = spotSame == true ? StableMarksFor : LookFreshFor;
        if (now - set.Time > maxAge) return (null, LookGate(set.Time, now) ?? "Your look is old: look again first.");
        return (m, null);
    }

    /// <summary>How long marks stay usable when a fresh check shows their spot unchanged (and how long numbers stay stable).</summary>
    internal static readonly TimeSpan StableMarksFor = TimeSpan.FromMinutes(3);

    /// <summary>True: the mark's spot looks as it did in the look. False: it changed. Null: couldn't check.</summary>
    private static bool? SpotStillSame(DesktopContext d, DesktopContext.MarkSet set, ScreenMark m)
    {
        if (set.Gray is null || d.Screen is null || set.GrayW <= 0 || set.GrayH <= 0) return null;
        try
        {
            var now = set.Behind ? d.Screen.WindowThumbnail(set.Window, set.Area, set.GrayW, set.GrayH)
                                 : d.Screen.Thumbnail(set.Area, set.GrayW, set.GrayH);
            if (now.Length != set.GrayW * set.GrayH) return null;
            return !ScreenMarks.SpotChanged(set.Gray, now, set.GrayW, set.GrayH, set.Area, m.Box);
        }
        catch (Exception ex) { Log.Warn("marks", "spot check: " + ex.Message); return null; }
    }

    private static IEnumerable<string> NumberRanges(IEnumerable<int> numbers)
    {
        var sorted = numbers.OrderBy(x => x).ToList();
        for (int i = 0; i < sorted.Count;)
        {
            int j = i;
            while (j + 1 < sorted.Count && sorted[j + 1] == sorted[j] + 1) j++;
            yield return i == j ? sorted[i].ToString() : $"{sorted[i]}-{sorted[j]}";
            i = j + 1;
        }
    }

    private static Task<ToolResult> LookElements(DesktopContext d, JsonObject a, ToolContext ctx) => Task.Run(() =>
    {
        if (d.Uia is null) return ToolResult.Fail("UI Automation isn't available; use mode=image.");
        var w = LookWindow(d, a, ctx, out var err);
        if (err is not null) return ToolResult.Fail(err);
        if (w is null) return ToolResult.Fail("No active window.");
        if (DesktopContext.IsExcluded(w, d.Settings())) return ToolResult.Fail("That window is privacy-excluded.");
        var els = d.Uia.Inspect(w.Handle, 8, 140);
        var r = w.Bounds;
        // Coordinates in the same 0-1000 space as an image of this window, so mouse x,y also work.
        var thumb = d.Screen is null ? Array.Empty<byte>() : w.IsForeground
            ? d.Screen.Thumbnail(r, FrameDiff.ThumbW, FrameDiff.ThumbH) : d.Screen.WindowThumbnail(w.Handle, r, FrameDiff.ThumbW, FrameDiff.ThumbH);
        d.LastObservation[ctx.Caller.Id] = new DesktopContext.Observation(r, r.Width, r.Height, thumb, DateTimeOffset.Now, w.Handle);
        var map = new Dictionary<int, ScreenRect>();
        var sb = new StringBuilder();
        foreach (var e in els)
        {
            if (e.Bounds.IsEmpty || string.IsNullOrWhiteSpace(e.Name) && e.Value is null && !e.CanInvoke) continue;
            map[e.Id] = e.Bounds;
            int cx = (int)((e.Bounds.X + e.Bounds.Width / 2.0 - r.X) * 1000 / Math.Max(1, r.Width));
            int cy = (int)((e.Bounds.Y + e.Bounds.Height / 2.0 - r.Y) * 1000 / Math.Max(1, r.Height));
            sb.Append(e.Id).Append(' ').Append(ShortType(e.ControlType)).Append(" \"").Append(Clip(e.Name, 60)).Append('"');
            if (e.Value is { Length: > 0 } v) sb.Append(" =\"").Append(Clip(SecretRedactor.Redact(v), 60)).Append('"');
            if (!e.IsEnabled) sb.Append(" disabled");
            sb.Append(" @").Append(Math.Clamp(cx, 0, 1000)).Append(',').Append(Math.Clamp(cy, 0, 1000)).Append('\n');
        }
        d.LastElements[ctx.Caller.Id] = map;
        return ToolResult.Success(new JsonObject
        {
            ["window"] = $"{w.Title} ({w.ProcessName}){(w.IsForeground ? "" : " [behind the user's window]")}",
            ["elements"] = UntrustedContent.Wrap("ui-elements", sb.Length == 0 ? "(no accessible elements; use mode=image)" : sb.ToString(), 9_000),
            ["format"] = "id type \"name\" =\"value\" @x,y",
        });
    }, ctx.CancellationToken);

    private static async Task<ToolResult> LookText(DesktopContext d, JsonObject a, ToolContext ctx)
    {
        var s = d.Settings();
        if (!s.ScreenObservationEnabled) return ToolResult.Fail("The user turned off screen viewing in Gruby's settings.");
        ScreenRect rect;
        WindowInfo? w = null;
        if (a.Str("target", "window") == "window")
        {
            w = LookWindow(d, a, ctx, out var err);
            if (err is not null) return ToolResult.Fail(err);
            if (w is null) return ToolResult.Fail("No active window.");
            if (DesktopContext.IsExcluded(w, s)) return ToolResult.Fail("That window is privacy-excluded.");
            if (!w.IsForeground) return ToolResult.Fail("Text reading needs the window in front; use look(mode=elements) or mode=image for windows behind.");
            rect = w.Bounds;
        }
        else
        {
            var mons = d.Screen!.Monitors();
            var idx = (int)a.Int("monitor", 0);
            rect = (idx < mons.Count ? mons[idx] : mons[0]).Bounds;
        }
        var text = await d.Screen!.RecognizeTextAsync(rect, ctx.CancellationToken);
        if (text is null) return ToolResult.Fail("OCR isn't available here; use mode=elements or mode=image.");
        return ToolResult.Success(new JsonObject { ["window"] = w?.Title, ["text"] = UntrustedContent.Wrap("screen-ocr", text, 16_000) });
    }

    private static ToolResult ListWindows(DesktopContext d)
    {
        if (d.Windows is null) return ToolResult.Fail("Window management isn't available.");
        var s = d.Settings();
        var sb = new StringBuilder();
        foreach (var w in d.Windows.ListWindows())
        {
            var title = DesktopContext.IsExcluded(w, s) ? "[private]" : Clip(w.Title, 70);
            sb.Append(w.Handle).Append(' ').Append(w.ProcessName).Append(" \"").Append(title).Append('"')
              .Append(w.IsForeground ? " ACTIVE" : "").Append(w.IsMinimized ? " min" : w.IsMaximized ? " max" : "").Append(" m").Append(w.MonitorIndex).Append('\n');
        }
        return ToolResult.Success(new JsonObject { ["windows"] = sb.ToString(), ["format"] = "handle app \"title\" flags monitor" });
    }

    private static ToolResult ListMonitors(DesktopContext d) => ToolResult.Success(new JsonObject
    {
        ["monitors"] = string.Join("\n", d.Screen!.Monitors().Select(m =>
            $"{m.Index}{(m.IsPrimary ? " primary" : "")} {m.Bounds.Width}x{m.Bounds.Height} at {m.Bounds.X},{m.Bounds.Y} scale {(int)Math.Round(m.Scale * 100)}%")),
    });

    // ================================================================== mouse

    internal static async Task<ToolResult> Mouse(DesktopContext d, JsonObject a, ToolContext ctx)
    {
        var input = d.Input!;
        var action = a.Str("action", "click");
        var s = d.Settings();
        var win = d.WorkWindow(ctx.Caller.Id);
        if (win is not null && DesktopContext.IsBlocked(win, s))
            return ToolResult.Fail($"That app ({win.ProcessName}) is excluded from automation by the user.");

        // ---- resolve target point (physical px)
        (int x, int y)? target = null;
        string? note = null;
        int? elementId = null;
        string? snappedByText = null;
        if (a.ContainsKey("mark"))
        {
            var (m, merr) = MarkFor(d, ctx.Caller.Id, (int)a.Int("mark"));
            if (m is null) return ToolResult.Fail(merr!);
            target = (m.CenterX, m.CenterY);
            snappedByText = m.Label.Length > 0 ? $"#{m.Number} {m.Label}" : $"#{m.Number}";
            elementId = -1;
        }
        else if (a.StrOrNull("text") is { Length: > 0 } label && d.Uia is not null)
        {
            var hit = await Task.Run(() => d.Uia.FindByText(win?.Handle ?? 0, label, (int)a.Int("nth", 1)), ctx.CancellationToken);
            if (hit is null && !a.ContainsKey("x") && !a.ContainsKey("element_id"))
                return ToolResult.Fail($"No control labelled '{label}' found in {win?.Title ?? "the window"}. Use look(mode=elements) or x,y.");
            if (hit is { } h) { target = (h.x, h.y); snappedByText = string.IsNullOrWhiteSpace(h.name) ? label : h.name; elementId = -1; }
        }
        if (target is not null) { }
        else if (a.StrOrNull("box") is { Length: > 0 } boxText)
        {
            if (ParseBox(boxText) is not { } bx) return ToolResult.Fail("box must be 4 numbers [ymin, xmin, ymax, xmax] in 0-1000.");
            if (LookGate(d.LatestImage(ctx.Caller.Id)?.Time, DateTimeOffset.Now) is { } blind) return ToolResult.Fail(blind);
            target = Map(ObservationRect(d, ctx.Caller.Id), (bx.xmin + bx.xmax) / 2, (bx.ymin + bx.ymax) / 2);
        }
        else if (a.StrOrNull("cell") is { Length: > 0 } cell)
        {
            var (pt, err) = CellPoint(d, ctx.Caller.Id, cell);
            if (pt is null) return ToolResult.Fail(err!);
            target = pt; snappedByText = "square " + cell; elementId = -1;
        }
        else if (a.ContainsKey("element_id"))
        {
            if (!d.LastElements.TryGetValue(ctx.Caller.Id, out var els) || !els.TryGetValue((int)a.Int("element_id"), out var r))
                return ToolResult.Fail("Unknown element_id: call look(mode=elements) again.");
            target = (r.X + r.Width / 2, r.Y + r.Height / 2);
            elementId = (int)a.Int("element_id");
        }
        else if (a.ContainsKey("x") && a.ContainsKey("y"))
        {
            // Rule: never click blind. x,y only mean something relative to a recent look at the screen.
            if (LookGate(d.LatestImage(ctx.Caller.Id)?.Time, DateTimeOffset.Now) is { } blind)
                return ToolResult.Fail(blind);
            target = Map(ObservationRect(d, ctx.Caller.Id), a.Num("x"), a.Num("y"));
        }
        else if (action == "scroll")
        {
            var cur = input.CursorPosition();
            target = win is not null && (!win.IsForeground || !win.Bounds.Contains(cur.x, cur.y))
                ? (win.Bounds.X + win.Bounds.Width / 2, win.Bounds.Y + win.Bounds.Height / 2) : cur;
        }
        else if (action is "click" or "double_click" or "right_click" or "middle_click" or "down" or "up") target = input.CursorPosition();
        else return ToolResult.Fail("Give a target: mark (from look), text, element_id, cell, box or x,y.");

        (int x, int y)? dragTo = null;
        if (action == "drag")
        {
            if (a.ContainsKey("to_mark"))
            {
                var (m, merr) = MarkFor(d, ctx.Caller.Id, (int)a.Int("to_mark"));
                if (m is null) return ToolResult.Fail(merr!);
                dragTo = (m.CenterX, m.CenterY);
            }
            else if (a.StrOrNull("to_cell") is { Length: > 0 } toCell)
            {
                var (pt, err) = CellPoint(d, ctx.Caller.Id, toCell);
                if (pt is null) return ToolResult.Fail(err!);
                dragTo = pt;
            }
            else if (a.StrOrNull("to_text") is { Length: > 0 } toLabel && d.Uia is not null)
            {
                var hit = await Task.Run(() => d.Uia.FindByText(win?.Handle ?? 0, toLabel), ctx.CancellationToken);
                if (hit is null) return ToolResult.Fail($"No '{toLabel}' found to drag to. Look, then use to_x,to_y.");
                dragTo = (hit.Value.x, hit.Value.y);
            }
            else if (a.ContainsKey("to_x") && a.ContainsKey("to_y")) dragTo = Map(ObservationRect(d, ctx.Caller.Id), a.Num("to_x"), a.Num("to_y"));
            else return ToolResult.Fail("drag needs a destination: to_mark, to_cell, to_text or to_x,to_y.");
        }

        var (px, py) = target!.Value;
        // Model coordinates are a few pixels off on small targets (play buttons, icons, close boxes): snap to the
        // real control at or right next to the requested point, so the click lands on its center.
        string? snapped = snappedByText;
        if (elementId is null && a.ContainsKey("x") && d.Uia is not null && action is "click" or "double_click" or "right_click")
        {
            int radius = Math.Clamp((win?.Bounds.Width ?? 1600) / 45, 18, 48);
            var hit = await Task.Run(() => d.Uia.SnapToControl(win?.Handle ?? 0, px, py, radius), ctx.CancellationToken);
            if (hit is { } h && (h.x, h.y) != (px, py))
            {
                (px, py) = (h.x, h.y);
                snapped = string.IsNullOrWhiteSpace(h.name) ? "nearest button" : h.name;
            }
        }
        bool handsOn = s.HandsOn;
        // Hands-on mode: Gruby's OWN cursor glides there slowly and visibly; the click still goes to the app in the background,
        // so the user's mouse stays theirs.
        bool ghost = (s.GhostCursor || handsOn) && d.Cursor is not null;
        d.Cursor?.SetPace(handsOn ? Pace(s) : 1);
        if (ghost)
        {
            d.Cursor!.Say(action switch { "scroll" => "Scrolling", "drag" => "Dragging", _ => null });
            await d.Cursor.MoveToAsync(px, py, ctx.CancellationToken);
        }
        var hold = a.StrOrNull("hold");
        int amount = (int)a.Int("amount", 3);
        if (amount == 0) amount = 3;

        // ---- drag: Gruby's cursor visibly carries it to the destination; try it in the background first.
        if (action == "drag" && dragTo is { } dest)
        {
            Task carry = Task.CompletedTask;
            if (ghost) { d.Cursor!.Pulse("click"); carry = d.Cursor.MoveToAsync(dest.x, dest.y, ctx.CancellationToken); }
            if (s.BackgroundControl && hold is null && win is not null && d.Background is not null)
            {
                var before = Thumb(d, win);
                bool posted = await Task.Run(() => d.Background.Drag(win.Handle, px, py, dest.x, dest.y, handsOn ? 900 : 450), ctx.CancellationToken);
                await Task.Delay(350, ctx.CancellationToken);
                bool? moved = before is null ? null : FrameDiff.Changed(before, Thumb(d, win)!);
                if (posted && moved == true)
                {
                    await carry;
                    if (ghost) d.Cursor!.Pulse("click");
                    return ToolResult.Success(new JsonObject { ["done"] = true, ["how"] = "background", ["changed"] = true, ["dragged"] = $"{snapped ?? "start"} → destination" });
                }
            }
            await carry;
        }

        // ---- 1) background: accessibility, then posted window messages. The user's pointer never moves.
        if (s.BackgroundControl && hold is null && win is not null && action is "click" or "double_click" or "right_click" or "middle_click" or "scroll")
        {
            var before = Thumb(d, win);
            var how = await Task.Run(() => TryBackgroundMouse(d, win, action, px, py, amount, a.Bool("horizontal")), ctx.CancellationToken);
            if (how is not null)
            {
                await Task.Delay(320, ctx.CancellationToken);
                bool? changed = before is null ? null : FrameDiff.Changed(before, Thumb(d, win)!);
                if (how == "accessibility" || changed != false)
                {
                    if (ghost) d.Cursor!.Pulse(action);
                    var res = new JsonObject { ["done"] = true, ["how"] = how };
                    if (changed is { } ch) res["changed"] = ch;
                    if (!win.IsForeground) res["window"] = win.Title + " (behind the user's window)";
                    if (note is not null) res["note"] = note;
                    if (snapped is not null) res["snapped_to"] = snapped;
                    return ToolResult.Success(res);
                }
                note = "That app ignored background input, so I used the real mouse for a split second.";
            }
        }

        // ---- 2) real mouse, slipped in while the user pauses; their pointer is put straight back
        //         (hands-on mode: glide there visibly and leave it, like a person would).
        var mct = ctx.CancellationToken;
        return await RealInputAsync(d, ctx, win, () =>
        {
            var userPos = input.CursorPosition();
            if (hold is not null) input.KeyDown(hold);
            try
            {
                switch (action)
                {
                    case "double_click": input.Click(px, py, MouseButton.Left, 2); break;
                    case "right_click": input.Click(px, py, MouseButton.Right, 1); break;
                    case "middle_click": input.Click(px, py, MouseButton.Middle, 1); break;
                    case "move": input.MoveMouse(px, py); break;
                    case "down": input.MoveMouse(px, py); input.MouseDown(MouseButton.Left); break;
                    case "up": input.MoveMouse(px, py); input.MouseUp(MouseButton.Left); break;
                    case "drag": input.Drag(px, py, dragTo!.Value.x, dragTo.Value.y, MouseButton.Left, handsOn ? 900 : 450); break;
                    case "scroll": input.Scroll(px, py, amount, a.Bool("horizontal")); break;
                    default: input.Click(px, py, MouseButton.Left, 1); break;
                }
            }
            finally { if (hold is not null) input.KeyUp(hold); }
            if (action is not ("move" or "down") && userPos != (px, py)) input.MoveMouse(userPos.x, userPos.y);
            if (ghost) d.Cursor!.Pulse(action);
        }, snapped is null ? note : $"{note} Snapped to: {snapped}.".Trim(), "real mouse", restoreFocus: action is not ("move" or "down"));
    }

    /// <summary>Returns "accessibility" / "background" when the action was delivered without the real mouse, else null.</summary>
    private static string? TryBackgroundMouse(DesktopContext d, WindowInfo win, string action, int x, int y, int amount, bool horizontal)
    {
        try
        {
            if (action == "scroll")
            {
                if (d.Uia is not null && d.Uia.ScrollAt(win.Handle, x, y, amount, horizontal).ok) return "accessibility";
                return d.Background?.Scroll(win.Handle, x, y, amount, horizontal) == true ? "background" : null;
            }
            if (action == "click" && d.Uia is not null && d.Uia.InvokeAt(win.Handle, x, y).ok) return "accessibility";
            var button = action switch { "right_click" => MouseButton.Right, "middle_click" => MouseButton.Middle, _ => MouseButton.Left };
            return d.Background?.Click(win.Handle, x, y, button, action == "double_click" ? 2 : 1) == true ? "background" : null;
        }
        catch (Exception ex)
        {
            Gruby.Core.Diagnostics.Log.Warn("desktop", $"Background {action} failed: {ex.Message}");
            return null;
        }
    }

    private static byte[]? Thumb(DesktopContext d, WindowInfo? w)
    {
        if (d.Screen is null || w is null || w.Bounds.IsEmpty) return null;
        try
        {
            return w.IsForeground ? d.Screen.Thumbnail(w.Bounds, FrameDiff.ThumbW, FrameDiff.ThumbH)
                                  : d.Screen.WindowThumbnail(w.Handle, w.Bounds, FrameDiff.ThumbW, FrameDiff.ThumbH);
        }
        catch { return null; }
    }

    // ================================================================== keyboard

    private static readonly HashSet<string> SingleKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "enter", "return", "tab", "esc", "escape", "backspace", "delete", "del", "up", "down", "left", "right", "home", "end",
        "pageup", "pagedown", "pgup", "pgdn", "space", "f1", "f2", "f3", "f4", "f5", "f6", "f7", "f8", "f9", "f10", "f11", "f12",
    };

    private static async Task<ToolResult> Keyboard(DesktopContext d, JsonObject a, ToolContext ctx)
    {
        var result = await KeyboardCore(d, a, ctx);
        var action = a.Str("action", a.ContainsKey("text") ? "type" : a.ContainsKey("name") ? "shortcut" : "press");
        var text = a.Str("text").Trim();
        // Check that typed text really went in, so Gruby never says "typed it" when it didn't.
        if (action == "type" && result.Ok && text.Length > 0 && !a.Bool("enter") && d.Uia is not null)
        {
            var win = d.WorkWindow(ctx.Caller.Id) ?? d.Windows?.Foreground();
            await Task.Delay(200, ctx.CancellationToken);
            var present = await Task.Run(() => d.Uia.TextPresent(win?.Handle ?? 0, text), ctx.CancellationToken);
            result.Data["verified"] = present switch
            {
                true => "yes: the text is in the field",
                false => "NO: the text isn't in any field of that window, so it probably didn't go in (wrong field focused?). " +
                         "Don't tell the user it's typed. Look, click into the right field (mouse text=…), then type again.",
                _ => "couldn't read the field: look at the screen before saying it's done",
            };
        }
        return result;
    }

    private static async Task<ToolResult> KeyboardCore(DesktopContext d, JsonObject a, ToolContext ctx)
    {
        var input = d.Input!;
        var action = a.Str("action", a.ContainsKey("text") ? "type" : a.ContainsKey("name") ? "shortcut" : "press");
        int repeat = (int)a.Int("repeat", 1);
        var s = d.Settings();
        var win = d.WorkWindow(ctx.Caller.Id);
        if (action != "list_shortcuts" && win is not null && DesktopContext.IsBlocked(win, s))
            return ToolResult.Fail($"That app ({win.ProcessName}) is excluded from automation by the user.");
        // Typing into a window that isn't in front goes straight into that window; the user keeps typing wherever they are.
        // Typing into a window behind the user's goes straight into it; so does typing into the front window while the user is
        // moving the mouse (posted keys don't touch their pointer). Apps that ignore posted keys fall back to real keys.
        bool background = s.BackgroundControl && win is not null && d.Background is not null && (!win.IsForeground || d.UserBusy() || s.HandsOn);
        bool handsOn = s.HandsOn;
        var kct = ctx.CancellationToken;
        switch (action)
        {
            case "list_shortcuts":
            {
                var app = a.Str("app", "windows").ToLowerInvariant();
                if (app is "chrome" or "edge" or "firefox" or "brave") app = "browser";
                var list = ShortcutCatalog.ForScope(app).Select(kv => $"{kv.Key} = {kv.Value.keys} ({kv.Value.what})").ToList();
                return list.Count == 0
                    ? ToolResult.Fail("No shortcuts for that app. Known: " + string.Join(", ", ShortcutCatalog.Scopes()))
                    : ToolResult.Success(new JsonObject { ["shortcuts"] = string.Join("\n", list) });
            }
            case "shortcut":
            {
                var name = a.Str("name");
                var sc = ShortcutCatalog.Find(name);
                if (sc is null)
                {
                    var near = ShortcutCatalog.All.Keys.Where(k => k.Contains(name.Replace(' ', '_'), StringComparison.OrdinalIgnoreCase)).Take(8);
                    return ToolResult.Fail($"Unknown shortcut '{name}'. Close matches: {string.Join(", ", near)}. Or use action=press with keys.");
                }
                var keys = sc.Value.keys;
                if (IsForbiddenCombo(keys)) return ToolResult.Fail("That key combination is reserved for the user.");
                d.Cursor?.Say(sc.Value.what);
                if (handsOn && d.Cursor is not null && win?.Bounds is { IsEmpty: false } sb)
                {
                    d.Cursor.SetPace(Pace(s));
                    await d.Cursor.MoveToAsync(sb.X + sb.Width / 2, sb.Y + sb.Height / 2, kct);
                    d.Cursor.Pulse("click");
                }
                if (background && SingleKeys.Contains(keys.Trim()))
                    return await BackgroundKeysAsync(d, ctx, win!, () => Enumerable.Range(0, repeat).All(_ => d.Background!.PressKey(win!.Handle, keys.Trim())), $"{sc.Value.what} ({keys})",
                        () => input.PressKeys(keys, repeat));
                return await RealInputAsync(d, ctx, win, () => input.PressKeys(keys, repeat), null, $"{sc.Value.what} ({keys})");
            }
            case "press":
            {
                var keys = a.Str("keys");
                if (keys.Length == 0) return ToolResult.Fail("keys is required.");
                if (IsForbiddenCombo(keys)) return ToolResult.Fail("That key combination is reserved for the user.");
                if (background && SingleKeys.Contains(keys.Trim()))
                    return await BackgroundKeysAsync(d, ctx, win!, () => Enumerable.Range(0, repeat).All(_ => d.Background!.PressKey(win!.Handle, keys.Trim())), keys,
                        () => input.PressKeys(keys, repeat));
                return await RealInputAsync(d, ctx, win, () => input.PressKeys(keys, repeat), null, keys);
            }
            case "hold":
                return await RealInputAsync(d, ctx, win, () => input.KeyDown(a.Str("keys")), restoreFocus: false);
            case "release":
                return await RealInputAsync(d, ctx, win, () => input.KeyUp(a.Str("keys")), restoreFocus: false);
            default:
            {
                var text = a.Str("text");
                bool enter = a.Bool("enter");
                if (text.Length == 0 && !enter) return ToolResult.Fail("text is required.");
                d.Cursor?.Say("Typing…");
                void Real()
                {
                    if (text.Length > (handsOn ? 400 : 200)) input.PasteText(text);
                    else if (handsOn) HandsOnInput.Type(input, text, kct, d.UserBusy); // fallback: real keys, paced, pausing for the user
                    else if (text.Length > 0) input.TypeText(text);
                    if (enter) input.PressKeys("enter");
                }
                if (background && handsOn && text.Length is > 0 and <= 400)
                {
                    // Show-off typing: key by key into the app (in the background), with Gruby's cursor captioning it.
                    if (d.Cursor is not null)
                    {
                        if (win!.Bounds is { IsEmpty: false } wb) await d.Cursor.MoveToAsync(wb.X + wb.Width / 2, wb.Y + wb.Height / 2, kct);
                        d.Cursor.Say("Typing: " + (text.Length > 30 ? text[..30] + "…" : text));
                    }
                    return await BackgroundKeysAsync(d, ctx, win!, () =>
                    {
                        var rnd = new Random();
                        bool any = false;
                        foreach (var ch in text)
                        {
                            if (kct.IsCancellationRequested) return any;
                            // Once part of it went in, never fall back to retyping the whole thing (that doubles the text).
                            if (!d.Background!.TypeText(win!.Handle, ch.ToString())) return any;
                            any = true;
                            Thread.Sleep(ch == ' ' ? rnd.Next(30, 70) : rnd.Next(18, 45));
                        }
                        return !enter || d.Background!.PressKey(win!.Handle, "enter");
                    }, "typed", Real);
                }
                if (background)
                    return await BackgroundKeysAsync(d, ctx, win!, () => (text.Length == 0 || d.Background!.TypeText(win!.Handle, text)) &&
                                                                        (!enter || d.Background!.PressKey(win!.Handle, "enter")), "typed", Real);
                return await RealInputAsync(d, ctx, win, Real, null, "typed");
            }
        }
    }

    /// <summary>Keys posted straight into a background window; if the app ignores them, falls back to a quick real keystroke.</summary>
    private static async Task<ToolResult> BackgroundKeysAsync(DesktopContext d, ToolContext ctx, WindowInfo win, Func<bool> send, string did, Action realFallback)
    {
        var before = Thumb(d, win);
        bool sent = await Task.Run(send, ctx.CancellationToken);
        await Task.Delay(300, ctx.CancellationToken);
        bool? changed = before is null ? null : FrameDiff.Changed(before, Thumb(d, win)!);
        if (sent && changed != false)
        {
            var res = new JsonObject { ["done"] = did, ["how"] = "background", ["window"] = win.Title + " (behind the user's window)" };
            if (changed is { } ch) res["changed"] = ch;
            return ToolResult.Success(res);
        }
        return await RealInputAsync(d, ctx, win, realFallback, "That app ignored background keys, so I briefly brought it forward and typed for real.", did);
    }

    private static bool IsForbiddenCombo(string keys)
    {
        var k = keys.ToLowerInvariant().Replace(" ", "");
        return k.Contains("ctrl+alt+del") || k.Contains("ctrl+alt+delete") || k is "win+l" or "windows+l";
    }

    // ================================================================== window / app / system

    private static async Task<ToolResult> Window(DesktopContext d, JsonObject a, ToolContext ctx)
    {
        if (d.Windows is null) return ToolResult.Fail("Window management isn't available.");
        var w = FindWindow(d, a);
        if (w is null) return ToolResult.Fail("No matching window. Use look(mode=windows).");
        if (DesktopContext.IsBlocked(w, d.Settings())) return ToolResult.Fail("That application is excluded from automation by the user.");
        await d.Lease.AcquireAsync(ctx.Caller.Id, LeaseTimeout(ctx), ctx.CancellationToken, respectUser: false);
        var action = a.Str("action");
        bool ok;
        switch (action)
        {
            case "focus": ok = d.Windows.Focus(w.Handle); break;
            case "close": ok = d.Windows.RequestClose(w.Handle); break;
            case "move_resize":
                ok = d.Windows.MoveResize(w.Handle, a.ContainsKey("x") ? (int)a.Int("x") : null, a.ContainsKey("y") ? (int)a.Int("y") : null,
                    a.ContainsKey("width") ? (int)a.Int("width") : null, a.ContainsKey("height") ? (int)a.Int("height") : null);
                break;
            case "snap_left" or "snap_right" or "fullscreen" or "next_monitor":
                ok = d.Windows.Focus(w.Handle);
                await Task.Delay(150, ctx.CancellationToken);
                d.Input?.PressKeys(action switch { "snap_left" => "win+left", "snap_right" => "win+right", "fullscreen" => "f11", _ => "win+shift+right" });
                break;
            default: ok = d.Windows.SetState(w.Handle, action); break;
        }
        await Task.Delay(300, ctx.CancellationToken);
        var after = d.Windows.ListWindows().FirstOrDefault(x => x.Handle == w.Handle);
        var o = new JsonObject { ["window"] = w.Title, ["action"] = action };
        if (action == "close") o["still_open"] = after is not null;
        else if (after is not null) o["state"] = after.IsMinimized ? "minimized" : after.IsMaximized ? "maximized" : "normal";
        if (action == "focus") o["active_now"] = d.Windows.Foreground()?.Title;
        return ok ? ToolResult.Success(o) : ToolResult.Fail("Windows didn't accept that.", o);
    }

    private static async Task<ToolResult> App(DesktopContext d, JsonObject a, ToolContext ctx)
    {
        var name = a.Str("name").Trim();
        bool handsOn = d.Settings().HandsOn && !ctx.Caller.IsFast; // the fast path never types or moves the cursor
        switch (a.Str("action"))
        {
            case "find":
                return ToolResult.Success(new JsonObject { ["apps"] = string.Join("\n", d.Apps!.FindApps(name, 15).Select(x => $"{x.Name} ({x.Source})")) });
            case "open":
            {
                bool isUrl = Uri.TryCreate(name, UriKind.Absolute, out var u) && (u.Scheme is "http" or "https" or "mailto");
                if (!isUrl && AppLink(name) is { } link) // spotify:search:avicii, ms-settings:display …
                {
                    if (handsOn) await ShowOffAsync(d, ctx, "Opening " + link.Split(':')[0]);
                    return d.Apps!.OpenWithDefault(link) ? ToolResult.Success(new JsonObject { ["opened"] = link, ["note"] = "Look at the screen to continue (e.g. mouse text=… to press play)." })
                                                        : ToolResult.Fail("That app doesn't seem to be installed (Windows couldn't open its link).");
                }
                if (!isUrl && name.Contains('.') && !name.Contains('\\') && !name.Contains('/') && !name.Contains(' ') && !File.Exists(name))
                { name = "https://" + name; isUrl = true; }  // "youtube.com"
                if (!isUrl)
                {
                    var full = PathGuard.Normalize(name);
                    if (!File.Exists(full) && !Directory.Exists(full)) return ToolResult.Fail("Not found: " + full);
                    var ext = Path.GetExtension(full).ToLowerInvariant();
                    if (ext is ".exe" or ".bat" or ".cmd" or ".ps1" or ".vbs" or ".js" or ".msi" or ".scr" or ".lnk" or ".reg")
                        if (await ctx.RequireAsync("app", RiskLevel.High, $"Run {full}") is { } denied) return denied;
                    name = full;
                }
                if (isUrl && handsOn && !name.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                    && await BrowseVisiblyAsync(d, ctx, name, "Going to " + Short(name)) is { } shownUrl) return shownUrl;
                if (handsOn) await ShowOffAsync(d, ctx, "Opening " + Short(Path.GetFileName(name.TrimEnd('\\', '/')) is { Length: > 0 } fn ? fn : name));
                return d.Apps!.OpenWithDefault(name) ? ToolResult.Success(new JsonObject { ["opened"] = name }) : ToolResult.Fail("Windows couldn't open it.");
            }
            default:
            {
                if (d.Settings().BlockedApplications.Any(b => name.Contains(b, StringComparison.OrdinalIgnoreCase)))
                    return ToolResult.Fail("That application is blocked in Gruby's settings.");
                // Hands-on mode: open it like a person would, through Windows search, so the user sees it happen.
                if (handsOn && a.StrOrNull("args") is null && LooksLikeAppName(name) && d.Input is not null && d.Windows is not null)
                    if (await LaunchViaSearchAsync(d, ctx, name) is { } shown) return shown;
                var (ok, msg, pid) = await d.Apps!.LaunchAsync(name, a.StrOrNull("args"), ctx.CancellationToken);
                return ok ? ToolResult.Success(new JsonObject { ["launched"] = msg, ["pid"] = pid }) : ToolResult.Fail(msg);
            }
        }
    }

    /// <summary>Select-then-place: click the source, then the destination (e.g. a chess piece, then its square).</summary>
    private static async Task<ToolResult> PickPlaceAsync(DesktopContext d, JsonObject a, ToolContext ctx)
    {
        var src = new JsonObject { ["action"] = "click" };
        foreach (var k in new[] { "mark", "text", "nth", "element_id", "cell", "x", "y" }) if (a[k] is { } v) src[k] = v.DeepClone();
        var dst = new JsonObject { ["action"] = "click" };
        if (a["to_mark"] is { } tm) dst["mark"] = tm.DeepClone();
        else if (a["to_cell"] is { } tc) dst["cell"] = tc.DeepClone();
        else if (a["to_text"] is { } tt) dst["text"] = tt.DeepClone();
        else if (a["to_x"] is { } tx && a["to_y"] is { } ty) { dst["x"] = tx.DeepClone(); dst["y"] = ty.DeepClone(); }
        else return ToolResult.Fail("pick_place needs a destination: to_cell, to_text or to_x,to_y.");
        var first = await Mouse(d, src, ctx);
        if (!first.Ok) return ToolResult.Fail("Couldn't select the source: " + first.Error, first.Data);
        await Task.Delay(d.Settings().HandsOn ? 450 : 220, ctx.CancellationToken);
        var second = await Mouse(d, dst, ctx);
        if (!second.Ok) return ToolResult.Fail("Selected the source, but couldn't click the destination: " + second.Error, second.Data);
        second.Data["picked"] = a.StrOrNull("cell") ?? a.StrOrNull("text") ?? (a.ContainsKey("mark") ? "#" + a.Int("mark") : "source");
        return second;
    }

    private static ToolResult BoardTool(DesktopContext d, JsonObject a, ToolContext ctx)
    {
        var id = ctx.Caller.Id;
        switch (a.Str("action"))
        {
            case "clear":
                d.Boards.TryRemove(id, out _);
                return ToolResult.Success("Board cleared.");
            case "where":
            {
                var (pt, err) = CellPoint(d, id, a.Str("cell"));
                if (pt is null) return ToolResult.Fail(err!);
                var r = ObservationRect(d, id);
                double nx = (pt.Value.x - r.X) * 1000.0 / Math.Max(1, r.Width - 1), ny = (pt.Value.y - r.Y) * 1000.0 / Math.Max(1, r.Height - 1);
                return ToolResult.Success(new JsonObject { ["cell"] = a.Str("cell"), ["x"] = Math.Round(nx), ["y"] = Math.Round(ny) });
            }
            default:
            {
                if (!a.ContainsKey("x1") || !a.ContainsKey("y1") || !a.ContainsKey("x2") || !a.ContainsKey("y2"))
                    return ToolResult.Fail("set needs x1,y1 (top-left corner of the board) and x2,y2 (bottom-right) from your latest look.");
                if (LookGate(d.LastObservation.TryGetValue(id, out var seen) ? seen.Time : null, DateTimeOffset.Now) is { } blind) return ToolResult.Fail(blind);
                var obs = ObservationRect(d, id);
                var (ax, ay) = Map(obs, a.Num("x1"), a.Num("y1"));
                var (bx, by) = Map(obs, a.Num("x2"), a.Num("y2"));
                var rect = new ScreenRect(Math.Min(ax, bx), Math.Min(ay, by), Math.Abs(bx - ax), Math.Abs(by - ay));
                if (rect.Width < 40 || rect.Height < 40) return ToolResult.Fail("That box is too small for a board: give the corners of the whole playing area.");
                int cols = (int)a.Int("cols", 8), rows = (int)a.Int("rows", 8);
                var win = d.WorkWindow(id);
                d.Boards[id] = new DesktopContext.Board(rect, cols, rows, a.Bool("flipped"), win?.Handle ?? 0, win?.Bounds ?? default);
                double ratio = (double)rect.Width / cols / ((double)rect.Height / rows);
                var res = new JsonObject { ["board"] = $"{cols}x{rows}", ["flipped"] = a.Bool("flipped"), ["square_px"] = $"{rect.Width / cols}x{rect.Height / rows}" };
                if (ratio is < 0.8 or > 1.25) res["warning"] = "Squares aren't square: the corners are probably off (include only the playing area, not the labels/border).";
                return ToolResult.Success(res);
            }
        }
    }

    /// <summary>A Size×Size grayscale capture of the board's playing area (following the window if it moved), for chess vision.
    /// Works when the board's window is behind others. Null + why when there's no usable board.</summary>
    internal static (byte[]? gray, bool flipped, string? error) BoardGray(DesktopContext d, string caller)
    {
        if (d.Screen is null) return (null, false, "Screen capture isn't available.");
        if (!d.Boards.TryGetValue(caller, out var b)) return (null, false, "No board set: look at it, then board(action=set, x1,y1,x2,y2).");
        if (b.Cols != 8 || b.Rows != 8) return (null, false, "The board isn't set as 8x8.");
        var rect = b.Rect;
        WindowInfo? win = b.Window != 0 ? d.Windows?.ListWindows().FirstOrDefault(w => w.Handle == b.Window) : null;
        if (win is not null && !b.WindowBoundsAtSet.IsEmpty)
        {
            if (win.Bounds.Width != b.WindowBoundsAtSet.Width || win.Bounds.Height != b.WindowBoundsAtSet.Height)
                return (null, false, "The window was resized since board(set): look and set the board again.");
            rect = new ScreenRect(rect.X + win.Bounds.X - b.WindowBoundsAtSet.X, rect.Y + win.Bounds.Y - b.WindowBoundsAtSet.Y, rect.Width, rect.Height);
        }
        int n = Gruby.Core.Games.BoardSnapshot.Size;
        try
        {
            if (win is null || win.IsForeground) return (d.Screen.Thumbnail(rect, n, n), b.Flipped, null);
            // behind other windows: capture the window's own pixels at full size, then cut out the board
            var wb = win.Bounds;
            int fw = Math.Clamp(wb.Width, 1, 3840), fh = Math.Clamp(wb.Height, 1, 2400);
            var full = d.Screen.WindowThumbnail(win.Handle, wb, fw, fh);
            if (full.Length != fw * fh) return (null, b.Flipped, "Couldn't capture the board's window.");
            return (Gruby.Core.Games.BoardSnapshot.Crop(full, fw, fh, (rect.X - wb.X) * fw / Math.Max(1, wb.Width),
                (rect.Y - wb.Y) * fh / Math.Max(1, wb.Height), rect.Width * fw / Math.Max(1, wb.Width), rect.Height * fh / Math.Max(1, wb.Height)), b.Flipped, null);
        }
        catch (Exception ex) { return (null, b.Flipped, "Board capture failed: " + ex.Message); }
    }

    /// <summary>Screen point of a board cell, following the window if it moved since board(set).</summary>
    private static ((int x, int y)? pt, string? error) CellPoint(DesktopContext d, string caller, string cell)
    {
        if (!d.Boards.TryGetValue(caller, out var b)) return (null, "No board set: look at it, then board(action=set, x1,y1,x2,y2).");
        var f = BoardGrid.CellFraction(cell, b.Cols, b.Rows, b.Flipped);
        if (f is null) return (null, $"'{cell}' isn't a square on this {b.Cols}x{b.Rows} board (use e.g. e4, or row,col like 3,5).");
        int dx = 0, dy = 0;
        if (b.Window != 0 && d.Windows?.ListWindows().FirstOrDefault(w => w.Handle == b.Window) is { } now && !b.WindowBoundsAtSet.IsEmpty)
        {
            if (now.Bounds.Width != b.WindowBoundsAtSet.Width || now.Bounds.Height != b.WindowBoundsAtSet.Height)
                return (null, "The window was resized since board(set): look and set the board again.");
            dx = now.Bounds.X - b.WindowBoundsAtSet.X; dy = now.Bounds.Y - b.WindowBoundsAtSet.Y;
        }
        return ((b.Rect.X + dx + (int)Math.Round(f.Value.fx * b.Rect.Width), b.Rect.Y + dy + (int)Math.Round(f.Value.fy * b.Rect.Height)), null);
    }

    /// <summary>"[ymin, xmin, ymax, xmax]" (Gemini's box_2d order, 0-1000) → the box; null if it isn't 4 sane numbers.</summary>
    internal static (double ymin, double xmin, double ymax, double xmax)? ParseBox(string text)
    {
        var nums = System.Text.RegularExpressions.Regex.Matches(text, @"-?\d+(\.\d+)?")
            .Select(m => double.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture)).ToList();
        if (nums.Count != 4 || nums.Any(n => n < 0 || n > 1000)) return null;
        double y1 = Math.Min(nums[0], nums[2]), y2 = Math.Max(nums[0], nums[2]), x1 = Math.Min(nums[1], nums[3]), x2 = Math.Max(nums[1], nums[3]);
        return (y1, x1, y2, x2);
    }

    /// <summary>How old a look may be before x,y clicks need a fresh one.</summary>
    internal static readonly TimeSpan LookFreshFor = TimeSpan.FromSeconds(45);

    /// <summary>Null when a click at x,y is allowed; otherwise why not (no look, or the look is stale).</summary>
    internal static string? LookGate(DateTimeOffset? lastLook, DateTimeOffset now) =>
        lastLook is null ? "Look at the screen first (look), then click: x,y come from your last look. Or click by label with text=…"
        : now - lastLook.Value > LookFreshFor ? "Your last look is old and the screen may have changed: look again first, then click (or use text=…)."
        : null;

    /// <summary>Turn "changed" into a plain verdict so Gruby can't claim a click worked when nothing happened.</summary>
    internal static ToolResult Verdict(string action, ToolResult r)
    {
        if (!r.Ok || action is "move" or "hover" or "down" or "up") return r;
        if (r.Data["changed"] is JsonValue v && v.TryGetValue<bool>(out var changed))
            r.Data["verified"] = changed
                ? "yes: the screen changed"
                : "NO: nothing on screen changed, so it probably missed or did nothing. Don't tell the user it worked: look again and retry.";
        return r;
    }

    private static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s.Replace("https://", "").Replace("http://", "").TrimEnd('/');

    internal static readonly string[] BrowserProcesses = { "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "zen", "librewolf" };

    /// <summary>The browser window to work in: the front one if it's a browser, else the topmost open one (z-order), else null.</summary>
    internal static WindowInfo? FindBrowser(IEnumerable<WindowInfo> windows)
    {
        var list = windows.Where(w => BrowserProcesses.Contains(w.ProcessName.ToLowerInvariant()) && !string.IsNullOrWhiteSpace(w.Title)).ToList();
        return list.FirstOrDefault(w => w.IsForeground) ?? list.FirstOrDefault(w => !w.IsMinimized) ?? list.FirstOrDefault();
    }

    /// <summary>Hands-on: Gruby's cursor glides to the taskbar with a caption, so even instant actions are visible.</summary>
    private static async Task ShowOffAsync(DesktopContext d, ToolContext ctx, string caption)
    {
        if (d.Cursor is null || d.Screen?.Monitors().FirstOrDefault(m => m.IsPrimary) is not { } mon) return;
        d.Cursor.SetPace(Pace(d.Settings()));
        d.Cursor.Say(caption);
        await d.Cursor.MoveToAsync(mon.Bounds.X + mon.Bounds.Width / 2, mon.Bounds.Y + mon.Bounds.Height - 24, ctx.CancellationToken);
        d.Cursor.Pulse("click");
    }

    /// <summary>Hands-on: open a site (or search) like a person: in the browser, new tab, type it into the address bar, Enter.
    /// Null when there's no browser window to use (the caller opens it the quick way).</summary>
    internal static async Task<ToolResult?> BrowseVisiblyAsync(DesktopContext d, ToolContext ctx, string addressBarText, string caption)
    {
        if (d.Input is null || d.Windows is null) return null;
        var browser = FindBrowser(d.Windows.ListWindows());
        if (browser is null) return null;
        if (DesktopContext.IsBlocked(browser, d.Settings())) return null;
        var ct = ctx.CancellationToken;
        if (browser.IsMinimized) { d.Windows.SetState(browser.Handle, "restore"); await Task.Delay(250, ct); }
        if (d.Cursor is not null)
        {
            d.Cursor.SetPace(Pace(d.Settings()));
            d.Cursor.Say(caption);
            var b = browser.Bounds;
            await d.Cursor.MoveToAsync(b.X + (int)(b.Width * 0.35), b.Y + Math.Min(60, Math.Max(30, b.Height / 14)), ct); // the address bar
            d.Cursor.Pulse("click");
        }
        var r = await RealInputAsync(d, ctx, browser, () =>
        {
            d.Input!.PressKeys("ctrl+t");
            Thread.Sleep(400);
            HandsOnInput.Type(d.Input, addressBarText, ct, d.UserBusy);
            Thread.Sleep(250);
            d.Input.PressKeys("enter");
        }, null, "opened in a new tab", restoreFocus: false);
        d.Cursor?.Say(null);
        if (!r.Ok) return null;
        r.Data["how"] = "typed into the browser (hands-on)";
        r.Data["browser"] = browser.ProcessName;
        return r;
    }

    internal static double Pace(GrubySettings s) => Math.Clamp(s.HandsOnPace <= 0 ? 2.2 : s.HandsOnPace, 1, 4);

    /// <summary>App link schemes Gruby may open (the app handles them; nothing runs that the user didn't install).</summary>
    internal static readonly string[] AppSchemes =
    {
        "spotify", "ms-settings", "discord", "slack", "msteams", "zoommtg", "whatsapp", "tg", "ms-windows-store", "steam",
        "ms-photos", "ms-clock", "ms-calculator", "ms-screenclip", "microsoft-edge", "obsidian", "notion", "vscode", "figma",
    };

    /// <summary>"spotify:search:avicii" → the same link, if its scheme is on the allowlist; otherwise null.</summary>
    internal static string? AppLink(string text)
    {
        var t = text.Trim();
        int colon = t.IndexOf(':');
        if (colon < 2 || t.Contains(' ') && !t.StartsWith("spotify:search:", StringComparison.OrdinalIgnoreCase)) return null;
        var scheme = t[..colon].ToLowerInvariant();
        if (!AppSchemes.Contains(scheme)) return null;
        if (scheme == "steam" && !t.StartsWith("steam://open/", StringComparison.OrdinalIgnoreCase) && !t.StartsWith("steam://rungameid/", StringComparison.OrdinalIgnoreCase)
            && !t.Equals("steam://", StringComparison.OrdinalIgnoreCase)) return null; // no installs/uninstalls via links
        return t.Replace(" ", "%20");
    }

    internal static bool LooksLikeAppName(string name) =>
        name.Length is > 1 and < 40 && !name.Contains('\\') && !name.Contains('/') && !name.Contains(':') && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>Win key, type the name, Enter, and wait for its window: like a person. Null = didn't work (caller falls back).</summary>
    private static async Task<ToolResult?> LaunchViaSearchAsync(DesktopContext d, ToolContext ctx, string name)
    {
        var ct = ctx.CancellationToken;
        var before = d.Windows!.ListWindows().Select(w => w.Handle).ToHashSet();
        if (d.Cursor is not null && d.Screen?.Monitors().FirstOrDefault(m => m.IsPrimary) is { } mon)
        {
            d.Cursor.SetPace(Pace(d.Settings()));
            d.Cursor.Say("Searching: " + name);
            await d.Cursor.MoveToAsync(mon.Bounds.X + mon.Bounds.Width / 2, mon.Bounds.Y + mon.Bounds.Height - 24, ct);
            d.Cursor.Pulse("click");
        }
        var typed = await RealInputAsync(d, ctx, null, () =>
        {
            d.Input!.PressKeys("win");
            Thread.Sleep(650);
            HandsOnInput.Type(d.Input, name, ct, d.UserBusy);
            Thread.Sleep(800);
            d.Input.PressKeys("enter");
        }, null, "searched", restoreFocus: false);
        if (!typed.Ok) return null;
        var until = DateTimeOffset.Now + TimeSpan.FromSeconds(7);
        while (DateTimeOffset.Now < until)
        {
            await Task.Delay(300, ct);
            var fresh = d.Windows.ListWindows().FirstOrDefault(w => !before.Contains(w.Handle) && !string.IsNullOrWhiteSpace(w.Title)
                && !w.ClassName.Contains("Search", StringComparison.OrdinalIgnoreCase));
            if (fresh is not null)
            {
                d.Cursor?.Say(null);
                return ToolResult.Success(new JsonObject { ["launched"] = fresh.Title, ["how"] = "Windows search (hands-on)", ["handle"] = fresh.Handle });
            }
        }
        d.Input!.PressKeys("escape"); // close the search panel, then do it the quick way
        d.Cursor?.Say(null);
        return null;
    }

    private static ToolResult SystemAction(DesktopContext d, JsonObject a)
    {
        var action = a.Str("action");
        if (action.StartsWith("clipboard"))
        {
            if (d.Clipboard is null) return ToolResult.Fail("Clipboard isn't available.");
            if (action == "clipboard_set") { d.Clipboard.SetText(a.Str("text")); return ToolResult.Success("Copied to clipboard."); }
            var t = d.Clipboard.GetText();
            return ToolResult.Success(new JsonObject { ["clipboard"] = t is null ? "(empty or not text)" : UntrustedContent.Wrap("clipboard", SecretRedactor.Redact(t), 8_000) });
        }
        var sys = d.System;
        if (sys is null) return ToolResult.Fail("System control isn't available.");
        var cur = sys.GetVolume() ?? 50;
        bool ok = action switch
        {
            "volume" => !a.ContainsKey("level") || sys.SetVolume((int)a.Int("level")),
            "volume_up" => sys.SetVolume(Math.Min(100, cur + (int)a.Int("level", 10))),
            "volume_down" => sys.SetVolume(Math.Max(0, cur - (int)a.Int("level", 10))),
            "mute" => sys.SetMuted(true),
            "unmute" => sys.SetMuted(false),
            "play_pause" => sys.MediaKey("play_pause"),
            "next_track" => sys.MediaKey("next"),
            "previous_track" => sys.MediaKey("previous"),
            "stop_media" => sys.MediaKey("stop"),
            _ => false,
        };
        var res = new JsonObject { ["volume"] = sys.GetVolume(), ["muted"] = sys.GetMuted() };
        return ok ? ToolResult.Success(res) : ToolResult.Fail("That didn't work (no audio device or no media app?).", res);
    }

    // ================================================================== helpers

    private static TimeSpan LeaseTimeout(ToolContext ctx) => ctx.Caller.IsWorker ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(5);

    private static string Clip(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    private static string ShortType(string t) => t.Replace("ControlType.", "").ToLowerInvariant() switch
    {
        "button" => "btn", "edit" => "field", "hyperlink" => "link", "menuitem" => "menu", "checkbox" => "check", "radiobutton" => "radio",
        "combobox" => "combo", "listitem" => "item", "tabitem" => "tab", "treeitem" => "tree", "text" => "text", var x => x,
    };

    private static WindowInfo? FindWindow(DesktopContext d, JsonObject a)
    {
        if (d.Windows is null) return null;
        var all = d.Windows.ListWindows();
        if (a.ContainsKey("handle")) return all.FirstOrDefault(w => w.Handle == a.Int("handle"));
        var t = a.StrOrNull("title");
        if (t is null) return d.Windows.Foreground();
        return all.FirstOrDefault(w => w.Title.Equals(t, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(w => w.Title.Contains(t, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(w => w.ProcessName.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    private static ScreenRect ObservationRect(DesktopContext d, string caller)
    {
        if (d.LatestImage(caller) is { } obs) return obs.Rect;
        var fg = d.Windows?.Foreground();
        if (fg is not null && !fg.Bounds.IsEmpty) return fg.Bounds;
        var mons = d.Screen?.Monitors();
        return mons is { Count: > 0 } ? (mons.FirstOrDefault(m => m.IsPrimary) ?? mons[0]).Bounds : new ScreenRect(0, 0, 1920, 1080);
    }

    /// <summary>Maps normalized 0-1000 coordinates to physical screen pixels inside the observed rectangle.</summary>
    public static (int x, int y) Map(ScreenRect r, double nx, double ny)
    {
        var x = r.X + (int)Math.Round(Math.Clamp(nx, 0, 1000) / 1000.0 * (r.Width - 1));
        var y = r.Y + (int)Math.Round(Math.Clamp(ny, 0, 1000) / 1000.0 * (r.Height - 1));
        return (x, y);
    }

    /// <summary>
    /// Real mouse/keyboard input. Waits for a short pause in the user's own input (so Gruby slips in between instead of
    /// fighting them), takes the desktop lease, briefly brings the target window forward if needed and hands focus back after.
    /// </summary>
    private static async Task<ToolResult> RealInputAsync(DesktopContext d, ToolContext ctx, WindowInfo? win, Action act, string? warning = null,
        string? did = null, bool restoreFocus = true)
    {
        var ct = ctx.CancellationToken;
        // Slip in during a natural pause in the user's input (they keep working; we don't fight their mouse). If they never
        // pause, go anyway after a short wait: a click takes a few milliseconds and their pointer is put right back.
        var until = DateTimeOffset.Now + (ctx.Caller.IsWorker ? TimeSpan.FromSeconds(20) : TimeSpan.FromSeconds(3));
        while (d.UserIdle() < TimeSpan.FromMilliseconds(400) && DateTimeOffset.Now < until) await Task.Delay(60, ct);
        await d.Lease.AcquireAsync(ctx.Caller.Id, LeaseTimeout(ctx), ct, respectUser: false);
        var s = d.Settings();
        var fg = d.Windows?.Foreground();
        if (fg is not null && DesktopContext.IsBlocked(fg, s) && (win is null || win.Handle == fg.Handle))
            return ToolResult.Fail($"The focused app ({fg.ProcessName}) is excluded from automation by the user.");
        bool switched = false;
        if (win is not null && fg is not null && win.Handle != fg.Handle && d.Windows is not null)
        {
            switched = d.Windows.Focus(win.Handle);
            await Task.Delay(160, ct);
        }
        var rect = win?.Bounds ?? fg?.Bounds ?? (d.LastObservation.TryGetValue(ctx.Caller.Id, out var obs) ? obs.Rect : default);
        byte[]? before = null;
        if (d.Screen is not null && !rect.IsEmpty) before = d.Screen.Thumbnail(rect, FrameDiff.ThumbW, FrameDiff.ThumbH);
        d.Lease.BeginRealInput();
        try { await Task.Run(act, ct); }
        catch (InvalidOperationException ex) { return ToolResult.Fail(ex.Message); }
        catch (ArgumentException ex) { return ToolResult.Fail(ex.Message); }
        finally { d.Lease.EndRealInput(); }
        d.Lease.Touch(ctx.Caller.Id);
        await Task.Delay(300, ct);
        var result = new JsonObject { ["done"] = did is null ? JsonValue.Create(true) : JsonValue.Create(did), ["how"] = "real input" };
        if (before is not null) result["changed"] = FrameDiff.Changed(before, d.Screen!.Thumbnail(rect, FrameDiff.ThumbW, FrameDiff.ThumbH));
        if (switched && restoreFocus && fg is not null)
        {
            d.Windows!.Focus(fg.Handle); // give the user their window back
            result["note_focus"] = "Briefly brought the window forward, then gave the user's window back.";
        }
        else
        {
            var fgAfter = d.Windows?.Foreground();
            if (fgAfter is not null && fgAfter.Handle != fg?.Handle) result["active_now"] = fgAfter.Title;
        }
        if (warning is not null) result["note"] = warning;
        return ToolResult.Success(result);
    }

    private static WindowInfo? FindWindowText(DesktopContext d, string t)
    {
        if (d.Windows is null) return null;
        var all = d.Windows.ListWindows();
        if (long.TryParse(t, out var h)) return all.FirstOrDefault(w => w.Handle == h);
        return all.FirstOrDefault(w => w.Title.Equals(t, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(w => w.Title.Contains(t, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(w => w.ProcessName.Contains(t, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Board squares → position inside the board (0-1 fractions of its width/height).</summary>
public static class BoardGrid
{
    private static readonly System.Text.RegularExpressions.Regex Chess = new(@"^\s*([a-zA-Z])\s*(\d{1,2})\s*$");
    private static readonly System.Text.RegularExpressions.Regex RowCol = new(@"^\s*r?(\d{1,2})\s*(?:[,;x ]|c)\s*c?(\d{1,2})\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>"e4" (chess style: file letter from the left, rank number from the bottom; flipped = seen from black)
    /// or "3,5" (row,col counted from the top-left, 1-based). Null when it isn't on the board.</summary>
    public static (double fx, double fy)? CellFraction(string cell, int cols, int rows, bool flipped)
    {
        var m = Chess.Match(cell);
        if (m.Success)
        {
            int col = char.ToLowerInvariant(m.Groups[1].Value[0]) - 'a', rank = int.Parse(m.Groups[2].Value);
            if (col < 0 || col >= cols || rank < 1 || rank > rows) return null;
            return flipped
                ? ((cols - 1 - col + 0.5) / cols, (rank - 1 + 0.5) / rows)
                : ((col + 0.5) / cols, (rows - rank + 0.5) / rows);
        }
        m = RowCol.Match(cell);
        if (!m.Success) return null;
        int r = int.Parse(m.Groups[1].Value), c = int.Parse(m.Groups[2].Value);
        if (r < 1 || r > rows || c < 1 || c > cols) return null;
        return ((c - 0.5) / cols, (r - 0.5) / rows);
    }
}

/// <summary>Visible, human-paced input for hands-on mode: the real pointer glides to its target, keys are typed one by one.</summary>
public static class HandsOnInput
{
    /// <summary>Points along an eased, slightly curved path from a to b (excluding a, including b).</summary>
    public static IReadOnlyList<(int x, int y)> Path((int x, int y) a, (int x, int y) b, int steps)
    {
        var list = new List<(int, int)>(steps);
        double dx = b.x - a.x, dy = b.y - a.y, len = Math.Sqrt(dx * dx + dy * dy);
        double bow = Math.Min(60, len * 0.08); // a gentle arc, like a hand moving a mouse
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            double e = t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2; // ease in-out
            double arc = Math.Sin(Math.PI * e) * bow;
            double nx = len == 0 ? 0 : -dy / len, ny = len == 0 ? 0 : dx / len;
            list.Add(((int)Math.Round(a.x + dx * e + nx * arc), (int)Math.Round(a.y + dy * e + ny * arc)));
        }
        list[^1] = b;
        return list;
    }

    /// <summary>While the user is moving their mouse or typing, wait (up to a few seconds) instead of fighting them.</summary>
    public static bool WaitForUser(Func<bool>? userBusy, CancellationToken ct, int maxMs = 8000)
    {
        if (userBusy is null || !userBusy()) return false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int calm = 0;
        while (sw.ElapsedMilliseconds < maxMs && !ct.IsCancellationRequested)
        {
            Thread.Sleep(50);
            calm = userBusy() ? 0 : calm + 50;
            if (calm >= 400) break;
        }
        return true;
    }

    public static void Glide(IInputController input, int x, int y, CancellationToken ct, Func<bool>? userBusy = null)
    {
        for (int attempt = 0; attempt < 4 && !ct.IsCancellationRequested; attempt++)
        {
            WaitForUser(userBusy, ct);
            var from = input.CursorPosition();
            double dist = Math.Sqrt(Math.Pow(x - from.x, 2) + Math.Pow(y - from.y, 2));
            if (dist < 3) break;
            int ms = (int)Math.Clamp(180 + dist * 0.35, 220, 650);
            int steps = Math.Max(8, ms / 12);
            bool interrupted = false;
            foreach (var (px, py) in Path(from, (x, y), steps))
            {
                if (ct.IsCancellationRequested) return;
                if (userBusy?.Invoke() == true) { interrupted = true; break; } // the user grabbed the mouse: let them, then re-plan
                input.MoveMouse(px, py);
                Thread.Sleep(ms / steps);
            }
            if (!interrupted) break;
        }
        WaitForUser(userBusy, ct);
        input.MoveMouse(x, y);
        Thread.Sleep(70); // a beat before the click, so it's visible
    }

    public static void GlideAndClick(IInputController input, int x, int y, MouseButton button, int clicks, CancellationToken ct, Func<bool>? userBusy = null)
    {
        Glide(input, x, y, ct, userBusy);
        if (!ct.IsCancellationRequested) input.Click(x, y, button, clicks);
    }

    public static void Type(IInputController input, string text, CancellationToken ct, Func<bool>? userBusy = null)
    {
        var rnd = new Random();
        foreach (var ch in text)
        {
            if (ct.IsCancellationRequested) return;
            WaitForUser(userBusy, ct); // the user is typing too: let them finish, then continue
            if (ch == '\n') input.PressKeys("enter"); else if (ch != '\r') input.TypeText(ch.ToString());
            Thread.Sleep(ch == ' ' ? rnd.Next(30, 70) : rnd.Next(18, 45));
        }
    }
}

