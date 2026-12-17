using System.Text.Json.Nodes;
using Gruby.Core.Games;
using Gruby.Core.Imaging;
using Gruby.Core.Platform;
using Gruby.Core.Security;

namespace Gruby.Core.Tools.BuiltIn;

/// <summary>
/// Playing games and other hands-free loops. Live games need fast hands, so these run locally many times a second:
/// the voice model starts/steers them instead of doing every keypress itself.
/// </summary>
public static partial class DesktopTools
{
    public static IEnumerable<ToolDefinition> CreateGames(DesktopContext d)
    {
        Func<bool> on = () => d.Input is not null && d.Screen is not null && d.Settings().AllowDesktopControl;

        yield return new ToolDefinition
        {
            Name = "game",
            Description =
                "Play games with real keyboard/mouse (the game window is brought to the front). " +
                "autoplay = play a live top-down arena game (diep.io, arras.io and similar) by itself until the user says stop: it sees the " +
                "screen many times a second, aims at the nearest target, shoots, dodges and keeps distance, upgrades, respawns. " +
                "Use it whenever the user asks you to play a fast game like that; you can't react fast enough by hand. " +
                "hold = hold keys (e.g. \"w\", \"w+d\", \"space\") for `seconds`, optionally aiming (box or x,y) and holding fire " +
                "(for platformers/driving/any game: several hold calls in a row make real moves). aim = move the mouse to box/x,y " +
                "and click (`clicks`) or hold fire for `seconds`. stop = stop autoplay. For turn-based games (chess, cards) use " +
                "look + board + mouse instead (best: delegate the whole game to a subagent); chess_move gives a strong chess move.",
            Parameters = Schema.Object()
                .Str("action", "autoplay|hold|aim|stop|status", required: true, enumValues: new[] { "autoplay", "hold", "aim", "stop", "status" })
                .Str("keys", "For hold: keys held together, e.g. w | w+d | space | left").Num("seconds", "How long (0.1-10).", min: 0.1, max: 10)
                .Str("box", "Aim target [ymin, xmin, ymax, xmax] 0-1000 in your latest look.").Num("x", XY, min: 0, max: 1000).Num("y", XY, min: 0, max: 1000)
                .Bool("fire", "Hold the left mouse button (shoot) meanwhile.").Int("clicks", "For aim: clicks (default 1).", min: 0, max: 50)
                .Num("minutes", "For autoplay: optional time limit. Leave it out = play until the user says stop.", min: 0.2, max: 1440)
                .Str("game", "Game name if known (e.g. diep.io): enables its extras like stat upgrades.").Build(),
            BaseRisk = RiskLevel.Low,
            Timeout = TimeSpan.FromSeconds(30),
            IsEnabled = on,
            Handler = async (a, ctx) =>
            {
                var input = d.Input!;
                var action = a.Str("action");
                if (action == "stop") return ToolResult.Success(d.Autopilot?.Stop("you asked me to stop") == true ? "Stopped." : "Nothing was running.");
                if (action == "status")
                    return ToolResult.Success(new JsonObject { ["running"] = d.Autopilot?.Current, ["status"] = d.Autopilot?.Status });
                string gameName = a.Str("game", "");
                var win = PickWindow(d, ctx.Caller.Id, gameName.Length > 0
                    ? System.Text.RegularExpressions.Regex.Escape(gameName.Replace(".io", "")) : @"\.io\b|chess|lichess|game|hra");
                if (win is null) return ToolResult.Fail("No game window found: open the game first.");
                if (!win.IsForeground) { d.Windows?.Focus(win.Handle); await Task.Delay(250, ctx.CancellationToken); }

                (int x, int y)? aim = null;
                if ((a.ContainsKey("box") || a.ContainsKey("x")) && LookGate(d.LatestImage(ctx.Caller.Id)?.Time, DateTimeOffset.Now) is { } blind)
                    return ToolResult.Fail(blind);
                if (a.StrOrNull("box") is { Length: > 0 } bt)
                {
                    if (ParseBox(bt) is not { } b) return ToolResult.Fail("box must be [ymin, xmin, ymax, xmax] in 0-1000.");
                    aim = Map(ObservationRect(d, ctx.Caller.Id), (b.xmin + b.xmax) / 2, (b.ymin + b.ymax) / 2);
                }
                else if (a.ContainsKey("x") && a.ContainsKey("y")) aim = Map(ObservationRect(d, ctx.Caller.Id), a.Num("x"), a.Num("y"));

                switch (action)
                {
                    case "autoplay":
                    {
                        if (d.Autopilot is null) return ToolResult.Fail("Autoplay isn't available here.");
                        double minutes = a.ContainsKey("minutes") ? Math.Clamp(a.Num("minutes"), 0.2, 1440) : 0; // 0 = no limit
                        string game = a.Str("game", "").ToLowerInvariant();
                        var handle = win.Handle;
                        d.Autopilot.Start("playing " + (game.Length > 0 ? game : "the game"), (ct, status) => ArenaLoopAsync(d, handle, game, minutes, status, ct));
                        return ToolResult.Success(new JsonObject
                        {
                            ["status"] = minutes > 0 ? $"playing now, for up to {minutes:0.#} min" : "playing now, until the user says stop",
                            ["note"] = "It runs by itself. Say one short line at most, then stay quiet; you'll hear when it ends. " +
                                       "The user can say stop, or just grab the mouse to take over.",
                        });
                    }
                    case "hold":
                    {
                        var keys = a.Str("keys", "").Trim().ToLowerInvariant();
                        double secs = Math.Clamp(a.Num("seconds", 1), 0.1, 10);
                        bool fire = a.Bool("fire");
                        if (keys.Length == 0 && !fire && aim is null) return ToolResult.Fail("hold needs keys, fire or an aim.");
                        var parts = keys.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        try
                        {
                            if (aim is { } p0) input.MoveMouse(p0.x, p0.y);
                            foreach (var k in parts) input.KeyDown(k);
                            if (fire) input.MouseDown(MouseButton.Left);
                            await Task.Delay(TimeSpan.FromSeconds(secs), ctx.CancellationToken);
                        }
                        finally
                        {
                            if (fire) input.MouseUp(MouseButton.Left);
                            foreach (var k in parts.Reverse()) input.KeyUp(k);
                        }
                        return ToolResult.Success(new JsonObject { ["done"] = true, ["held"] = keys, ["seconds"] = secs, ["fired"] = fire });
                    }
                    default: // aim
                    {
                        if (aim is not { } p) return ToolResult.Fail("aim needs box or x,y from your latest look.");
                        input.MoveMouse(p.x, p.y);
                        if (a.Bool("fire"))
                        {
                            input.MouseDown(MouseButton.Left);
                            try { await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(a.Num("seconds", 1), 0.1, 10)), ctx.CancellationToken); }
                            finally { input.MouseUp(MouseButton.Left); }
                        }
                        else
                            for (int i = 0; i < (int)a.Int("clicks", 1); i++) { input.Click(p.x, p.y, MouseButton.Left, 1); await Task.Delay(60, ctx.CancellationToken); }
                        return ToolResult.Success(new JsonObject { ["done"] = true });
                    }
                }
            },
        };

        yield return new ToolDefinition
        {
            Name = "autoscroll",
            Description =
                "Hands-free shorts/reels/TikTok: watches the video and goes to the next one when it ends (it notices the video " +
                "starting over), like the user would. Works on the window in front (or the one you looked at last). start | stop. " +
                "Use when the user asks to scroll shorts/reels for them. Runs by itself until the user says stop.",
            Parameters = Schema.Object()
                .Str("action", "start|stop", required: true, enumValues: new[] { "start", "stop" })
                .Int("count", "Optional: stop after this many videos. Leave it out = until the user says stop.", min: 1, max: 100000)
                .Int("max_seconds", "Skip a video after this long anyway (default 75).", min: 5, max: 600)
                .Int("min_seconds", "Watch at least this long (default 4).", min: 1, max: 120).Build(),
            BaseRisk = RiskLevel.Low,
            Audience = ToolAudience.Live,
            IsEnabled = on,
            Handler = async (a, ctx) =>
            {
                if (a.Str("action") == "stop") return ToolResult.Success(d.Autopilot?.Stop("you asked me to stop") == true ? "Stopped." : "Nothing was running.");
                if (d.Autopilot is null) return ToolResult.Fail("Not available here.");
                var win = PickWindow(d, ctx.Caller.Id, @"shorts|reels|tiktok|youtube|instagram");
                if (win is null) return ToolResult.Fail("Open the shorts first (YouTube Shorts, Reels or TikTok in the browser).");
                if (!win.IsForeground) { d.Windows?.Focus(win.Handle); await Task.Delay(250, ctx.CancellationToken); }
                int count = (int)a.Int("count", 0), maxS = (int)a.Int("max_seconds", 75), minS = (int)a.Int("min_seconds", 4);
                var handle = win.Handle;
                d.Autopilot.Start("scrolling shorts", (ct, status) => ScrollLoopAsync(d, handle, count, minS, maxS, status, ct));
                return ToolResult.Success(new JsonObject
                {
                    ["status"] = "watching; I'll move to the next video when each one ends",
                    ["note"] = "It runs by itself. One short line at most, then stay quiet.",
                });
            },
        };

        yield return new ToolDefinition
        {
            Name = "chess_move",
            Description =
                "A strong chess move for a position. Read the board from your look and give it as FEN (pieces from rank 8 to 1, " +
                "side to move). Returns the move as from/to squares: then drag it with mouse(action=drag, cell=from, to_cell=to) " +
                "after board(set). Much stronger than guessing moves yourself.",
            Parameters = Schema.Object().Str("fen", "The position in FEN.", required: true)
                .Str("level", "easy|normal|hard (default normal)", enumValues: new[] { "easy", "normal", "hard" }).Build(),
            BaseRisk = RiskLevel.Safe,
            Handler = (a, ctx) =>
            {
                ChessPosition pos;
                try { pos = ChessPosition.FromFen(a.Str("fen")); }
                catch (FormatException ex) { return Task.FromResult(ToolResult.Fail("Bad FEN: " + ex.Message + " Look at the board again and re-read it.")); }
                var (depth, ms) = a.Str("level", "normal") switch { "easy" => (2, 300), "hard" => (5, 3000), _ => (4, 1200) };
                var move = ChessEngine.BestMove(pos, depth, ms);
                if (move is not { } m)
                    return Task.FromResult(ToolResult.Success(new JsonObject { ["game_over"] = pos.InCheck(pos.WhiteToMove) ? "checkmate" : "stalemate" }));
                var after = pos.Clone(); after.Make(m);
                var res = new JsonObject
                {
                    ["move"] = m.ToString(), ["from"] = ChessPosition.Name(m.From), ["to"] = ChessPosition.Name(m.To),
                    ["then"] = after.Outcome() switch { ChessPosition.Result.Ongoing => after.InCheck(after.WhiteToMove) ? "check" : "", var r => r.ToString() },
                };
                if (m.Promo != 0) res["promotion"] = "queen: after dragging, click the queen if the game asks";
                return Task.FromResult(ToolResult.Success(res));
            },
        };
    }

    // ------------------------------------------------------------------ which window

    private static bool IsOwnWindow(DesktopContext d, WindowInfo w) =>
        w.ProcessId == Environment.ProcessId || d.Windows?.IsOwn(w.Handle) == true;

    /// <summary>
    /// The window to play/scroll in: one whose title matches what the user wants (YouTube Shorts, diep.io, chess.com…), else the
    /// window Gruby last looked at, else the top app window. Never Gruby's own overlay/dashboard (that was "the window closed").
    /// </summary>
    internal static WindowInfo? PickWindow(DesktopContext d, string caller, string titleHint)
    {
        var all = d.Windows?.ListWindows(includeMinimized: false).Where(w => !IsOwnWindow(d, w)).ToList() ?? new();
        if (titleHint.Length > 0)
        {
            var rx = new System.Text.RegularExpressions.Regex(titleHint, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (all.FirstOrDefault(w => rx.IsMatch(w.Title)) is { } hit) return hit;
        }
        var work = d.WorkWindow(caller);
        if (work is not null && !IsOwnWindow(d, work) && !work.IsMinimized) return work;
        return all.FirstOrDefault();
    }

    /// <summary>The window by handle, riding out short hiccups (a page reload, a title change, a busy moment): null only when
    /// it has been gone for a few seconds.</summary>
    private static async Task<WindowInfo?> FindAsync(DesktopContext d, long handle, CancellationToken ct)
    {
        for (int i = 0; i < 12; i++)
        {
            if (d.Windows?.Get(handle) is { } w) return w;
            await Task.Delay(250, ct);
        }
        return null;
    }

    // ------------------------------------------------------------------ arena autoplay

    private static async Task<string> ArenaLoopAsync(DesktopContext d, long window, string game, double minutes, Action<string> status, CancellationToken ct)
    {
        var input = d.Input!;
        var held = new HashSet<string>();
        bool firing = false;
        var end = minutes > 0 ? DateTimeOffset.Now + TimeSpan.FromMinutes(minutes) : DateTimeOffset.MaxValue;
        var rnd = new Random();
        bool diep = game.Contains("diep") || game.Contains("arras");
        string[] upgrades = { "7", "6", "5", "4", "8", "7", "6", "5", "2", "3" };
        int upgradeIdx = 0, kills = 0, frames = 0;
        var lastUpgrade = DateTimeOffset.Now;
        var strafeFlip = DateTimeOffset.Now;
        int strafe = 1;
        (int x, int y)? lastSet = null;
        (int r, int g, int b)? own = null;
        var noSelfSince = DateTimeOffset.MinValue;
        var lastRespawn = DateTimeOffset.MinValue;

        void SetKeys(IEnumerable<string> want)
        {
            var w = want.ToHashSet();
            foreach (var k in held.Except(w).ToList()) { input.KeyUp(k); held.Remove(k); }
            foreach (var k in w.Except(held).ToList()) { input.KeyDown(k); held.Add(k); }
        }

        try
        {
            if (diep) { input.PressKeys("e"); } // diep: E = auto-fire
            while (!ct.IsCancellationRequested && DateTimeOffset.Now < end)
            {
                var win = d.Windows?.Get(window) ?? await FindAsync(d, window, ct);
                if (win is null) return "the game window was closed";
                if (!win.IsForeground || win.IsMinimized)
                {
                    // the game isn't in front (you switched, a popup…): let go of everything and wait for it, never quit
                    SetKeys(Array.Empty<string>());
                    if (firing) { input.MouseUp(MouseButton.Left); firing = false; }
                    status("paused: the game isn't in front");
                    await Task.Delay(1500, ct);
                    continue;
                }
                // you moved the mouse yourself: pause for a moment and let you play, then carry on
                var cur = input.CursorPosition();
                if (lastSet is { } ls && Math.Abs(cur.x - ls.x) + Math.Abs(cur.y - ls.y) > 80)
                {
                    SetKeys(Array.Empty<string>());
                    if (firing) { input.MouseUp(MouseButton.Left); firing = false; }
                    status("paused: you're using the mouse");
                    lastSet = null;
                    var still = input.CursorPosition();
                    for (int i = 0; i < 60; i++) // resume after ~3 s without you moving it
                    {
                        await Task.Delay(100, ct);
                        var p = input.CursorPosition();
                        if (Math.Abs(p.x - still.x) + Math.Abs(p.y - still.y) > 3) { still = p; i = 0; }
                    }
                    continue;
                }

                var r = win.Bounds;
                int w = 160, h = Math.Max(60, (int)(160.0 * r.Height / Math.Max(1, r.Width)));
                byte[] rgb;
                try { rgb = d.Screen!.ColorThumbnail(r, w, h); }
                catch { await Task.Delay(300, ct); continue; } // a capture hiccup is never a reason to stop
                frames++;
                var self = ArenaVision.OwnColor(rgb, w, h);
                if (self is not null) { own ??= self; noSelfSince = DateTimeOffset.MinValue; }
                else if (noSelfSince == DateTimeOffset.MinValue) noSelfSince = DateTimeOffset.Now;
                else if (DateTimeOffset.Now - noSelfSince > TimeSpan.FromSeconds(3) && DateTimeOffset.Now - lastRespawn > TimeSpan.FromSeconds(4))
                {
                    // probably died: respawn (Enter on the name screen in most .io games)
                    SetKeys(Array.Empty<string>());
                    if (firing) { input.MouseUp(MouseButton.Left); firing = false; }
                    input.PressKeys("enter");
                    lastRespawn = DateTimeOffset.Now;
                    status("respawning");
                }

                var blobs = ArenaVision.Find(rgb, w, h, own);
                var target = ArenaVision.PickTarget(blobs, w);
                double cx = w / 2.0, cy = h / 2.0;
                if (target is not null)
                {
                    int sx = r.X + (int)(target.X / w * r.Width), sy = r.Y + (int)(target.Y / h * r.Height);
                    input.MoveMouse(sx, sy);
                    lastSet = input.CursorPosition(); // where it really landed (DPI scaling can shift it a bit)
                    if (!firing) { input.MouseDown(MouseButton.Left); firing = true; }
                    // keep a comfortable distance, strafe around the target
                    double dx = target.X - cx, dy = target.Y - cy, dist = Math.Max(1, target.Distance);
                    double near = w * 0.16, far = w * 0.3;
                    double mx = 0, my = 0;
                    if (dist < near) { mx -= dx / dist; my -= dy / dist; }
                    else if (dist > far) { mx += dx / dist; my += dy / dist; }
                    if (DateTimeOffset.Now > strafeFlip) { strafe = -strafe; strafeFlip = DateTimeOffset.Now.AddSeconds(1.5 + rnd.NextDouble() * 2); }
                    mx += -dy / dist * 0.7 * strafe; my += dx / dist * 0.7 * strafe;
                    // something big and close (another player?): back off
                    if (blobs.Any(b => b.Size > 120 && b.Distance < w * 0.14)) { mx -= dx / dist * 1.5; my -= dy / dist * 1.5; }
                    var keys = new List<string>();
                    if (my < -0.35) keys.Add("w"); if (my > 0.35) keys.Add("s");
                    if (mx < -0.35) keys.Add("a"); if (mx > 0.35) keys.Add("d");
                    SetKeys(keys);
                    status($"fighting ({blobs.Count} things in view)");
                }
                else
                {
                    // nothing in view: wander to find something
                    if (firing) { input.MouseUp(MouseButton.Left); firing = false; }
                    if (DateTimeOffset.Now > strafeFlip) { strafe = rnd.Next(4); strafeFlip = DateTimeOffset.Now.AddSeconds(2 + rnd.NextDouble() * 2); }
                    SetKeys(new[] { new[] { "w", "d" }, new[] { "d", "s" }, new[] { "s", "a" }, new[] { "a", "w" } }[Math.Abs(strafe) % 4]);
                    status("looking for targets");
                }
                if (diep && DateTimeOffset.Now - lastUpgrade > TimeSpan.FromSeconds(2.5))
                {
                    input.PressKeys(upgrades[upgradeIdx++ % upgrades.Length]);
                    lastUpgrade = DateTimeOffset.Now;
                }
                await Task.Delay(70, ct);
            }
            return ct.IsCancellationRequested ? "stopped" : $"played for {minutes:0.#} min (the limit you set)";
        }
        finally
        {
            foreach (var k in held) try { input.KeyUp(k); } catch { }
            if (firing) try { input.MouseUp(MouseButton.Left); } catch { }
            _ = kills; _ = frames;
        }
    }

    // ------------------------------------------------------------------ shorts

    /// <summary>The video started over (looped): it's back at the frame it began with, after having moved in between.</summary>
    internal static bool Looped(double diffToStart, double maxDiffSeen, double elapsedSeconds, double minSeconds) =>
        elapsedSeconds >= minSeconds && maxDiffSeen > 10 && diffToStart < 3.5;

    /// <summary>
    /// Notices a short/reel starting over. Remembers the first few seconds (many frames, not one: a single frame is easy to miss
    /// between two samples), learns how much the picture normally moves, then waits for the video to wander off and come back to
    /// any of those opening frames twice in a row.
    /// </summary>
    internal sealed class LoopWatch
    {
        private readonly List<byte[]> _early = new();
        private readonly List<double> _motion = new();
        private byte[]? _prev;
        private double _far;
        private int _hits;
        private readonly double _earlySeconds;

        public LoopWatch(double earlySeconds = 3.5) => _earlySeconds = earlySeconds;

        /// <summary>Every frame so far was flat (black/blank): the capture can't see the video.</summary>
        public bool Blind { get; private set; } = true;
        public double Threshold { get; private set; } = 3.5;

        /// <summary>Feed a frame taken <paramref name="secs"/> after the video settled; true when it has started over.</summary>
        public bool Add(byte[] frame, double secs)
        {
            if (Spread(frame) > 3) Blind = false;
            if (_prev is not null) { if (secs < _earlySeconds) _motion.Add(FrameDiff.MeanAbsDiff(_prev, frame)); }
            _prev = frame;
            if (secs < _earlySeconds || _early.Count == 0)
            {
                if (_early.Count < 24) _early.Add(frame);
                if (_motion.Count > 0)
                {
                    var m = _motion.OrderBy(x => x).ElementAt(_motion.Count / 2);
                    Threshold = Math.Clamp(0.6 * m + 2.0, 3.0, 18.0); // two samples of the same moment differ by about half a step
                }
                return false;
            }
            double dist = double.MaxValue;
            foreach (var e in _early) dist = Math.Min(dist, FrameDiff.MeanAbsDiff(e, frame));
            _far = Math.Max(_far, dist);
            bool wentAway = _far >= Math.Max(2 * Threshold, 6);
            _hits = wentAway && dist < Threshold ? _hits + 1 : 0;
            return _hits >= 2;
        }

        private static double Spread(byte[] f)
        {
            if (f.Length == 0) return 0;
            double mean = 0; foreach (var v in f) mean += v; mean /= f.Length;
            double var = 0; foreach (var v in f) var += (v - mean) * (v - mean);
            return Math.Sqrt(var / f.Length);
        }
    }

    private static async Task<string> ScrollLoopAsync(DesktopContext d, long window, int count, int minS, int maxS, Action<string> status, CancellationToken ct)
    {
        var input = d.Input!;
        byte[]? Thumb()
        {
            var w = d.Windows?.Get(window);
            if (w is null) return null;
            // only the middle of the window: that's where the video is (no comments, sidebars, progress bars)
            var r = w.Bounds;
            var mid = new ScreenRect(r.X + r.Width * 3 / 10, r.Y + r.Height / 6, r.Width * 4 / 10, r.Height * 2 / 3);
            try
            {
                // in front: the screen; behind other windows: the window's own pixels (so your other windows don't confuse it)
                return w.IsForeground ? d.Screen!.Thumbnail(mid, FrameDiff.ThumbW, FrameDiff.ThumbH)
                                      : d.Screen!.WindowThumbnail(window, r, FrameDiff.ThumbW, FrameDiff.ThumbH);
            }
            catch { return null; }
        }
        int misses = 0, watched = 0;
        for (int n = 1; count <= 0 || n <= count; n++)
        {
            status(count > 0 ? $"watching video {n} of {count}" : $"watching video {n}");
            await Task.Delay(1200, ct); // let the swipe animation and loading finish
            var started = DateTimeOffset.Now;
            var watch = new LoopWatch();
            bool blindNoted = false;
            while (true)
            {
                var now = Thumb();
                if (now is null)
                {
                    if (await FindAsync(d, window, ct) is null) return $"the video window was closed (watched {watched})";
                    await Task.Delay(300, ct);
                    continue; // a hiccup (capture failed for a moment): keep watching
                }
                double secs = (DateTimeOffset.Now - started).TotalSeconds;
                bool looped = watch.Add(now, secs);
                if (secs >= minS && looped) break;
                if (secs > maxS) { status($"video {n}: no end seen after {maxS}s, next one"); break; }
                if (!blindNoted && secs > 5 && watch.Blind)
                {
                    blindNoted = true; // e.g. the browser hides its picture while it's behind other windows
                    status($"video {n}: can't see it (bring the browser to the front); skipping every {maxS}s");
                }
                await Task.Delay(330, ct);
            }
            watched++;
            // next video. In front: Down arrow (YouTube Shorts, Reels, TikTok), else the mouse wheel. Behind other windows:
            // the same keys/wheel sent straight to that window, so you can keep doing something else. Never quits on a miss.
            var before = Thumb();
            if (d.Windows!.Get(window) is not { } ww) { if (await FindAsync(d, window, ct) is null) return "the video window was closed"; continue; }
            var b = ww.Bounds;
            bool moved = false;
            for (int attempt = 0; attempt < 4 && !moved; attempt++)
            {
                bool front = d.Windows.Foreground()?.Handle == window;
                switch (attempt)
                {
                    case 0 when front: input.PressKeys("down"); break;
                    case 0: d.Background?.PressKey(window, "down"); break;
                    case 1 when front: input.Scroll(b.X + b.Width / 2, b.Y + b.Height / 2, -1, false); break;
                    case 1: d.Background?.Scroll(window, b.X + b.Width / 2, b.Y + b.Height / 2, -1, false); break;
                    case 2: d.Windows.Focus(window); await Task.Delay(300, ct); input.PressKeys("down"); break;
                    default: input.Scroll(b.X + b.Width / 2, b.Y + b.Height / 2, -1, false); break;
                }
                await Task.Delay(1100, ct);
                var after = Thumb();
                // can't see (blank capture): trust the key press rather than pressing again and skipping two videos
                moved = before is null || after is null || FrameDiff.MeanAbsDiff(before, after) >= 6 || (Flat(before) && Flat(after));
            }
            if (moved) { misses = 0; status($"next video ({watched} watched)"); }
            else
            {
                misses++;
                status($"couldn't get the next video ({misses}x): is the shorts page in front?");
                await Task.Delay(Math.Min(15000, 2000 * misses), ct); // keep trying, slower
                n--;
            }
        }
        return $"watched {count} videos (the number you asked for)";
    }

    private static bool Flat(byte[] f) => f.Length == 0 || f.Max() - f.Min() < 8;
}
