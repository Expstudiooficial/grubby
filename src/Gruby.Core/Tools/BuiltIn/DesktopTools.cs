using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Gruby.Core.Config;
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
    public IClipboard? Clipboard { get; init; }
    public IAgentCursor? Cursor { get; init; }
    public required DesktopLease Lease { get; init; }
    public required Func<GrubySettings> Settings { get; init; }
    public NetworkLedger? Ledger { get; init; }
    /// <summary>Raised whenever a screenshot is about to be sent to a model (for the visible indicator).</summary>
    public event Action<string>? ScreenShared;

    internal sealed record Observation(ScreenRect Rect, int ImageW, int ImageH, byte[] Thumb, DateTimeOffset Time);
    internal readonly ConcurrentDictionary<string, Observation> LastObservation = new();
    /// <summary>Element id → screen bounds from the caller's latest look(mode=elements).</summary>
    internal readonly ConcurrentDictionary<string, Dictionary<int, ScreenRect>> LastElements = new();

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
public static class DesktopTools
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
                "See the PC. mode: image (screenshot; zoom with x1,y1,x2,y2), elements (clickable UI list with ids, cheap), " +
                "text (OCR of the window, cheap), windows, monitors. Prefer elements/text; use image when layout/visuals matter.",
            Parameters = Schema.Object()
                .Str("mode", "image|elements|text|windows|monitors", enumValues: new[] { "image", "elements", "text", "windows", "monitors" })
                .Str("target", "window (default)|screen|all_screens", enumValues: new[] { "window", "screen", "all_screens" })
                .Int("monitor", "Monitor index for target=screen.", min: 0, max: 16)
                .Num("x1", "Zoom box", min: 0, max: 1000).Num("y1", "Zoom box", min: 0, max: 1000)
                .Num("x2", "Zoom box", min: 0, max: 1000).Num("y2", "Zoom box", min: 0, max: 1000)
                .Bool("force", "Send an image even if unchanged.").Build(),
            Timeout = TimeSpan.FromSeconds(20),
            IsEnabled = screenOn,
            Handler = (a, ctx) => a.Str("mode", "image") switch
            {
                "elements" => LookElements(d, ctx),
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
                "Mouse. action: click (default)|double_click|right_click|middle_click|move|drag|scroll|down|up. Target with element_id " +
                "or x,y (" + XY + "). Without a target: click = where the pointer is, scroll = the window you're working in. " +
                "scroll amount = wheel notches (+down, -up; 3 ≈ a bit, 10 ≈ a page).",
            Parameters = Schema.Object()
                .Str("action", "click|double_click|right_click|middle_click|move|drag|scroll|down|up",
                    enumValues: new[] { "click", "double_click", "right_click", "middle_click", "move", "drag", "scroll", "down", "up" })
                .Int("element_id", "From look(mode=elements).")
                .Num("x", "0-1000", min: 0, max: 1000).Num("y", "0-1000", min: 0, max: 1000)
                .Num("to_x", "Drag end", min: 0, max: 1000).Num("to_y", "Drag end", min: 0, max: 1000)
                .Int("amount", "Scroll notches.", min: -100, max: 100).Bool("horizontal", "Scroll sideways.")
                .Str("hold", "Keys held during the action, e.g. ctrl or shift.").Build(),
            BaseRisk = RiskLevel.Low,
            Timeout = TimeSpan.FromSeconds(30),
            IsEnabled = desktopOn,
            Handler = (a, ctx) => Mouse(d, a, ctx),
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
                await d.Lease.AcquireAsync(ctx.Caller.Id, LeaseTimeout(ctx), ctx.CancellationToken);
                var id = (int)a.Int("id");
                if (d.Cursor is not null && d.Settings().GhostCursor && d.LastElements.TryGetValue(ctx.Caller.Id, out var els) && els.TryGetValue(id, out var r))
                {
                    await d.Cursor.MoveToAsync(r.X + r.Width / 2, r.Y + r.Height / 2, ctx.CancellationToken);
                    d.Cursor.Pulse("click");
                }
                var (ok, msg) = a.Str("action", "invoke") == "set_value" ? d.Uia!.SetValue(id, a.Str("value")) : d.Uia!.Invoke(id);
                await Task.Delay(250, ctx.CancellationToken);
                return ok ? ToolResult.Success(new JsonObject { ["result"] = msg, ["window"] = d.Windows?.Foreground()?.Title }) : ToolResult.Fail(msg);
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
            Description = "Apps/files/websites. action: launch (installed app by name, optional args) | open (file, folder or URL with its default app) | find (search installed apps).",
            Parameters = Schema.Object()
                .Str("action", "launch|open|find", required: true, enumValues: new[] { "launch", "open", "find" })
                .Str("name", "App name, path, URL or search text.", required: true).Str("args", "Command-line arguments.").Build(),
            BaseRisk = RiskLevel.Low,
            Timeout = TimeSpan.FromSeconds(30),
            IsEnabled = () => d.Apps is not null,
            Handler = (a, ctx) => App(d, a, ctx),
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

    private static async Task<ToolResult> LookImage(DesktopContext d, JsonObject a, ToolContext ctx)
    {
        var s = d.Settings();
        if (!s.ScreenObservationEnabled) return ToolResult.Fail("The user turned off screen viewing in Gruby's settings.");
        var fg = d.Windows?.Foreground();
        var target = a.Str("target", "window") switch { "screen" => CaptureTarget.Monitor, "all_screens" => CaptureTarget.AllMonitors, _ => CaptureTarget.ActiveWindow };
        if (target == CaptureTarget.ActiveWindow && fg is not null && DesktopContext.IsExcluded(fg, s))
            return ToolResult.Fail($"The active window ({fg.ProcessName}) is privacy-excluded by the user.");
        ScreenRect? region = null;
        if (a.ContainsKey("x1") && a.ContainsKey("x2") && a.ContainsKey("y1") && a.ContainsKey("y2"))
        {
            var basis = ObservationRect(d, ctx.Caller.Id);
            var (ax, ay) = Map(basis, Math.Min(a.Num("x1"), a.Num("x2")), Math.Min(a.Num("y1"), a.Num("y2")));
            var (bx, by) = Map(basis, Math.Max(a.Num("x1"), a.Num("x2")), Math.Max(a.Num("y1"), a.Num("y2")));
            region = new ScreenRect(ax, ay, Math.Max(16, bx - ax), Math.Max(16, by - ay));
        }
        return await Task.Run(() =>
        {
            var img = d.Screen!.Capture(target, (int)a.Int("monitor", 0), region, s.ScreenshotMaxWidth, s.JpegQuality, d.Redactions());
            var thumb = d.Screen.Thumbnail(img.SourceRect, FrameDiff.ThumbW, FrameDiff.ThumbH);
            var info = new JsonObject { ["shows"] = img.Description, ["size"] = $"{img.Width}x{img.Height}" };
            if (fg is not null) info["window"] = $"{fg.Title} ({fg.ProcessName})";
            var cursor = d.Input?.CursorPosition();
            if (cursor is { } c && img.SourceRect.Contains(c.x, c.y))
                info["pointer"] = $"{(int)((c.x - img.SourceRect.X) * 1000.0 / img.SourceRect.Width)},{(int)((c.y - img.SourceRect.Y) * 1000.0 / img.SourceRect.Height)}";
            if (!a.Bool("force") && region is null && d.LastObservation.TryGetValue(ctx.Caller.Id, out var prev) &&
                prev.Rect == img.SourceRect && DateTimeOffset.Now - prev.Time < TimeSpan.FromSeconds(45) && !FrameDiff.Changed(prev.Thumb, thumb))
            {
                info["unchanged"] = "Same as your previous look; reuse it.";
                return ToolResult.Success(info);
            }
            d.LastObservation[ctx.Caller.Id] = new DesktopContext.Observation(img.SourceRect, img.Width, img.Height, thumb, DateTimeOffset.Now);
            d.Ledger?.Record("screenshot", img.Jpeg.Length);
            d.RaiseShared(ctx.Caller.Id);
            return ToolResult.Success(info, new ImageData("image/jpeg", img.Jpeg));
        }, ctx.CancellationToken);
    }

    private static Task<ToolResult> LookElements(DesktopContext d, ToolContext ctx) => Task.Run(() =>
    {
        if (d.Uia is null) return ToolResult.Fail("UI Automation isn't available; use mode=image.");
        var w = d.Windows?.Foreground();
        if (w is null) return ToolResult.Fail("No active window.");
        if (DesktopContext.IsExcluded(w, d.Settings())) return ToolResult.Fail("That window is privacy-excluded.");
        var els = d.Uia.Inspect(w.Handle, 8, 140);
        var r = w.Bounds;
        // Coordinates in the same 0-1000 space as an image of this window, so mouse x,y also work.
        d.LastObservation[ctx.Caller.Id] = new DesktopContext.Observation(r, r.Width, r.Height,
            d.Screen?.Thumbnail(r, FrameDiff.ThumbW, FrameDiff.ThumbH) ?? Array.Empty<byte>(), DateTimeOffset.Now);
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
            ["window"] = $"{w.Title} ({w.ProcessName})",
            ["elements"] = UntrustedContent.Wrap("ui-elements", sb.Length == 0 ? "(no accessible elements; use mode=image)" : sb.ToString(), 9_000),
            ["format"] = "id type \"name\" =\"value\" @x,y",
        });
    }, ctx.CancellationToken);

    private static async Task<ToolResult> LookText(DesktopContext d, JsonObject a, ToolContext ctx)
    {
        var s = d.Settings();
        if (!s.ScreenObservationEnabled) return ToolResult.Fail("The user turned off screen viewing in Gruby's settings.");
        var fg = d.Windows?.Foreground();
        ScreenRect rect;
        if (a.Str("target", "window") == "window" && fg is not null)
        {
            if (DesktopContext.IsExcluded(fg, s)) return ToolResult.Fail("That window is privacy-excluded.");
            rect = fg.Bounds;
        }
        else
        {
            var mons = d.Screen!.Monitors();
            var idx = (int)a.Int("monitor", 0);
            rect = (idx < mons.Count ? mons[idx] : mons[0]).Bounds;
        }
        var text = await d.Screen!.RecognizeTextAsync(rect, ctx.CancellationToken);
        if (text is null) return ToolResult.Fail("OCR isn't available here; use mode=image.");
        return ToolResult.Success(new JsonObject { ["window"] = fg?.Title, ["text"] = UntrustedContent.Wrap("screen-ocr", text, 16_000) });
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

    private static async Task<ToolResult> Mouse(DesktopContext d, JsonObject a, ToolContext ctx)
    {
        var input = d.Input!;
        var action = a.Str("action", "click");
        var s = d.Settings();
        var fg = d.Windows?.Foreground();

        // ---- resolve target point (physical px)
        (int x, int y)? target = null;
        string? note = null;
        if (a.ContainsKey("element_id"))
        {
            if (!d.LastElements.TryGetValue(ctx.Caller.Id, out var els) || !els.TryGetValue((int)a.Int("element_id"), out var r))
                return ToolResult.Fail("Unknown element_id: call look(mode=elements) again.");
            target = (r.X + r.Width / 2, r.Y + r.Height / 2);
        }
        else if (a.ContainsKey("x") && a.ContainsKey("y"))
        {
            if (!d.LastObservation.ContainsKey(ctx.Caller.Id)) note = "No look yet: x,y were mapped onto the active window.";
            target = Map(ObservationRect(d, ctx.Caller.Id), a.Num("x"), a.Num("y"));
        }
        else if (action == "scroll")
        {
            var cur = input.CursorPosition();
            target = fg is not null && !fg.Bounds.Contains(cur.x, cur.y) ? (fg.Bounds.X + fg.Bounds.Width / 2, fg.Bounds.Y + fg.Bounds.Height / 2) : cur;
        }
        else if (action is "click" or "double_click" or "right_click" or "middle_click" or "down" or "up") target = input.CursorPosition();
        else return ToolResult.Fail("Give element_id or x,y.");

        (int x, int y)? dragTo = null;
        if (action == "drag")
        {
            if (!a.ContainsKey("to_x") || !a.ContainsKey("to_y")) return ToolResult.Fail("drag needs to_x,to_y.");
            dragTo = Map(ObservationRect(d, ctx.Caller.Id), a.Num("to_x"), a.Num("to_y"));
        }

        var (px, py) = target!.Value;
        bool ghost = s.GhostCursor && d.Cursor is not null;
        if (ghost)
        {
            d.Cursor!.Say(action switch { "scroll" => "Scrolling", "drag" => "Dragging", "move" => null, _ => null });
            await d.Cursor.MoveToAsync(px, py, ctx.CancellationToken);
        }
        var hold = a.StrOrNull("hold");
        int amount = (int)a.Int("amount", 3);

        return await InputActionRaw(d, ctx, () =>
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
                    case "drag": input.Drag(px, py, dragTo!.Value.x, dragTo.Value.y, MouseButton.Left, 450); break;
                    case "scroll": input.Scroll(px, py, amount == 0 ? 3 : amount, a.Bool("horizontal")); break;
                    default: input.Click(px, py, MouseButton.Left, 1); break;
                }
            }
            finally { if (hold is not null) input.KeyUp(hold); }
            // Ghost mode: hand the real pointer straight back to the user (hover/press actions keep it there).
            if (ghost && action is not ("move" or "down") && userPos != (px, py)) input.MoveMouse(userPos.x, userPos.y);
            if (ghost) d.Cursor!.Pulse(action);
        }, note, (px, py));
    }

    // ================================================================== keyboard

    private static async Task<ToolResult> Keyboard(DesktopContext d, JsonObject a, ToolContext ctx)
    {
        var input = d.Input!;
        var action = a.Str("action", a.ContainsKey("text") ? "type" : a.ContainsKey("name") ? "shortcut" : "press");
        int repeat = (int)a.Int("repeat", 1);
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
                return await InputActionRaw(d, ctx, () => input.PressKeys(keys, repeat), null, null, $"{sc.Value.what} ({keys})");
            }
            case "press":
            {
                var keys = a.Str("keys");
                if (keys.Length == 0) return ToolResult.Fail("keys is required.");
                if (IsForbiddenCombo(keys)) return ToolResult.Fail("That key combination is reserved for the user.");
                return await InputActionRaw(d, ctx, () => input.PressKeys(keys, repeat));
            }
            case "hold":
                return await InputActionRaw(d, ctx, () => input.KeyDown(a.Str("keys")));
            case "release":
                return await InputActionRaw(d, ctx, () => input.KeyUp(a.Str("keys")));
            default:
            {
                var text = a.Str("text");
                if (text.Length == 0 && !a.Bool("enter")) return ToolResult.Fail("text is required.");
                d.Cursor?.Say("Typing…");
                return await InputActionRaw(d, ctx, () =>
                {
                    if (text.Length > 200) input.PasteText(text); else if (text.Length > 0) input.TypeText(text);
                    if (a.Bool("enter")) input.PressKeys("enter");
                });
            }
        }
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
        await d.Lease.AcquireAsync(ctx.Caller.Id, LeaseTimeout(ctx), ctx.CancellationToken);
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
        switch (a.Str("action"))
        {
            case "find":
                return ToolResult.Success(new JsonObject { ["apps"] = string.Join("\n", d.Apps!.FindApps(name, 15).Select(x => $"{x.Name} ({x.Source})")) });
            case "open":
            {
                bool isUrl = Uri.TryCreate(name, UriKind.Absolute, out var u) && (u.Scheme is "http" or "https" or "mailto");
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
                return d.Apps!.OpenWithDefault(name) ? ToolResult.Success(new JsonObject { ["opened"] = name }) : ToolResult.Fail("Windows couldn't open it.");
            }
            default:
            {
                if (d.Settings().BlockedApplications.Any(b => name.Contains(b, StringComparison.OrdinalIgnoreCase)))
                    return ToolResult.Fail("That application is blocked in Gruby's settings.");
                var (ok, msg, pid) = await d.Apps!.LaunchAsync(name, a.StrOrNull("args"), ctx.CancellationToken);
                return ok ? ToolResult.Success(new JsonObject { ["launched"] = msg, ["pid"] = pid }) : ToolResult.Fail(msg);
            }
        }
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
        if (d.LastObservation.TryGetValue(caller, out var obs)) return obs.Rect;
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

    /// <summary>Acquire the desktop lease, refuse excluded apps, perform, then verify via cheap change detection.</summary>
    private static async Task<ToolResult> InputActionRaw(DesktopContext d, ToolContext ctx, Action act, string? warning = null, (int, int)? point = null, string? did = null)
    {
        await d.Lease.AcquireAsync(ctx.Caller.Id, LeaseTimeout(ctx), ctx.CancellationToken);
        var s = d.Settings();
        var fg = d.Windows?.Foreground();
        if (fg is not null && DesktopContext.IsBlocked(fg, s))
            return ToolResult.Fail($"The focused app ({fg.ProcessName}) is excluded from automation by the user.");
        var rect = fg?.Bounds ?? (d.LastObservation.TryGetValue(ctx.Caller.Id, out var obs) ? obs.Rect : default);
        byte[]? before = null;
        if (d.Screen is not null && !rect.IsEmpty) before = d.Screen.Thumbnail(rect, FrameDiff.ThumbW, FrameDiff.ThumbH);
        try { await Task.Run(act, ctx.CancellationToken); }
        catch (InvalidOperationException ex) { return ToolResult.Fail(ex.Message); }
        catch (ArgumentException ex) { return ToolResult.Fail(ex.Message); }
        d.Lease.Touch(ctx.Caller.Id);
        await Task.Delay(300, ctx.CancellationToken);
        var result = new JsonObject { ["done"] = did is null ? JsonValue.Create(true) : JsonValue.Create(did) };
        if (before is not null) result["changed"] = FrameDiff.Changed(before, d.Screen!.Thumbnail(rect, FrameDiff.ThumbW, FrameDiff.ThumbH));
        var fgAfter = d.Windows?.Foreground();
        if (fgAfter is not null && fgAfter.Handle != fg?.Handle) result["active_now"] = fgAfter.Title;
        if (warning is not null) result["note"] = warning;
        return ToolResult.Success(result);
    }
}
