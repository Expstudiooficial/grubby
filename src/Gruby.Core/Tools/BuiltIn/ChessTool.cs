using System.Text.Json.Nodes;
using Gruby.Core.Games;
using Gruby.Core.Security;

namespace Gruby.Core.Tools.BuiltIn;

/// <summary>
/// Gruby plays a whole chess game as himself: he tracks the real position, reads the opponent's move off the board,
/// asks an engine (Stockfish if the user installed it, else his own) for the good candidates, picks one in his own
/// style and level, drags it, and checks it landed.
/// </summary>
public static partial class DesktopTools
{
    private static ToolDefinition ChessTool(DesktopContext d, Func<bool> on) => new()
    {
        Name = "chess",
        Description =
            "Play a whole chess game as yourself, on a board you set with board(set). start (side=white|black, level, style; fen " +
            "only if the game is already under way) → then play, once per turn: it waits for the opponent's move and reads it off " +
            "the board, picks YOUR move in your style, drags it and checks it landed; then react in your own words. opponent " +
            "(move=e7e5) when it couldn't read their move. status. stop.",
        Parameters = Schema.Object()
            .Str("action", "start|play|opponent|status|stop", required: true, enumValues: new[] { "start", "play", "opponent", "status", "stop" })
            .Str("side", "start: the colour YOU play.", enumValues: new[] { "white", "black" })
            .Str("fen", "start: the position, only if the game is already under way.")
            .Str("level", "start: how strong you play (default club).", enumValues: GrubyStyle.Levels)
            .Str("style", "start: your mood (default balanced).", enumValues: GrubyStyle.Styles)
            .Str("move", "opponent: their move, like e7e5 (e7e8q for a promotion).")
            .Int("wait", "play: seconds to wait for the opponent's move (default 40).", min: 0, max: 120).Build(),
        BaseRisk = RiskLevel.Low,
        Timeout = TimeSpan.FromMinutes(3),
        NonBlockingOnLive = true,
        IsEnabled = on,
        Handler = (a, ctx) => ChessAsync(d, a, ctx),
    };

    private static async Task<ToolResult> ChessAsync(DesktopContext d, JsonObject a, ToolContext ctx)
    {
        var id = ctx.Caller.Id;
        var action = a.Str("action");
        if (action == "start") return await ChessStartAsync(d, a, ctx);
        if (!d.ChessGames.TryGetValue(id, out var game)) return ToolResult.Fail("No game yet: board(set), then chess(action=start, side=…).");
        switch (action)
        {
            case "stop":
                if (d.ChessGames.TryRemove(id, out var g)) g.Dispose();
                return ToolResult.Success("Stopped tracking the game.");
            case "status":
                return ToolResult.Success(new JsonObject
                {
                    ["fen"] = game.Position.ToFen(), ["moves"] = string.Join(' ', game.Moves), ["turn"] = game.GrubysTurn ? "yours" : "the opponent's",
                    ["level"] = game.Level, ["style"] = game.Style, ["state"] = game.OutcomeText(), ["reads_board"] = game.Vision,
                });
            case "opponent":
            {
                if (game.GrubysTurn) return ToolResult.Fail("It's your move, not the opponent's: call chess(action=play).");
                var (m, err) = game.Parse(a.Str("move"));
                if (m is null) return ToolResult.Fail(err!);
                var before = game.Position;
                game.Apply(m.Value); game.LastOpponentMove = m;
                RefreshBaseline(d, id, game);
                return ToolResult.Success(new JsonObject { ["opponent_played"] = ChessGame.Describe(before, m.Value), ["state"] = game.OutcomeText(),
                    ["next"] = "Call chess(action=play) for your move." });
            }
            default:
                return await ChessPlayAsync(d, a, ctx, game);
        }
    }

    private static async Task<ToolResult> ChessStartAsync(DesktopContext d, JsonObject a, ToolContext ctx)
    {
        var id = ctx.Caller.Id;
        var side = a.StrOrNull("side");
        if (side is not ("white" or "black")) return ToolResult.Fail("Say which colour you play: side=white or side=black (look at the board).");
        ChessPosition pos;
        try { pos = a.StrOrNull("fen") is { Length: > 0 } fen ? ChessPosition.FromFen(fen) : ChessPosition.FromFen(ChessPosition.StartFen); }
        catch (FormatException ex) { return ToolResult.Fail("Bad FEN: " + ex.Message); }
        var level = GrubyStyle.Levels.Contains(a.Str("level")) ? a.Str("level") : "club";
        var style = GrubyStyle.Styles.Contains(a.Str("style")) ? a.Str("style") : "balanced";
        var game = new ChessGame(pos, side == "white", level) { Style = style };

        string vision;
        var (gray, flipped, err) = BoardGray(d, id);
        if (gray is null) vision = "can't capture the board (" + err + ")";
        else
        {
            var snap = BoardSnapshot.FromGray(gray, flipped);
            var (t, errors) = BoardVision.Calibrate(snap, BoardVision.Occupancy(pos));
            if (errors <= 2) { game.Vision = true; game.Baseline = snap; game.Threshold = t; vision = "reads the board by itself"; }
            else vision = $"can't tell pieces from empty squares reliably ({errors} squares don't match the position): check the board(set) corners";
        }
        if (game.Vision is false && gray is null && !d.Boards.ContainsKey(id))
            return ToolResult.Fail("Set the board first: look, then board(action=set, x1,y1,x2,y2, flipped=" + (side == "black" ? "true" : "false") + ").");
        if (d.Boards.TryGetValue(id, out var b) && b.Flipped != (side == "black"))
            vision += $". Warning: you play {side} but the board is set {(b.Flipped ? "flipped" : "not flipped")}: if your pieces are at the bottom, set board(flipped={(side == "black" ? "true" : "false")}) and start again";

        var path = UciEngine.Find(d.Settings().ChessEnginePath, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gruby"));
        if (path is not null) game.Engine = await UciEngine.StartAsync(path, ctx.CancellationToken);
        if (d.ChessGames.TryRemove(id, out var old)) old.Dispose();
        d.ChessGames[id] = game;
        return ToolResult.Success(new JsonObject
        {
            ["started"] = $"you play {side}, level {level}, style {style}",
            ["board"] = vision,
            ["helper"] = game.Engine is null ? "your own engine" : "an installed engine suggests candidates; you pick",
            ["next"] = game.GrubysTurn ? "Your move: call chess(action=play) now." : "Call chess(action=play): it waits for the opponent's first move.",
        });
    }

    private static async Task<ToolResult> ChessPlayAsync(DesktopContext d, JsonObject a, ToolContext ctx, ChessGame game)
    {
        var id = ctx.Caller.Id;
        var ct = ctx.CancellationToken;
        if (game.Outcome() != ChessPosition.Result.Ongoing) return ToolResult.Success(new JsonObject { ["game_over"] = game.OutcomeText() });
        var res = new JsonObject();

        // ---- the opponent's move
        if (!game.GrubysTurn)
        {
            if (!game.Vision)
                return ToolResult.Fail("I can't read this board by myself: look, then tell me their move with chess(action=opponent, move=e7e5).");
            var reading = await WaitForOpponentAsync(d, id, game, (int)a.Int("wait", 40), ct);
            if (reading.Waiting)
                return ToolResult.Success(new JsonObject { ["waiting"] = "The opponent hasn't moved yet. mission(action=wait), then chess(action=play) again." });
            if (reading.Move is not { } om)
                return ToolResult.Fail("Couldn't read the opponent's move: " + reading.Note + " Look at the board and give it with chess(action=opponent, move=…)" +
                    (reading.Candidates.Count > 0 ? ". Likely one of: " + string.Join(", ", reading.Candidates) : "."));
            var before = game.Position;
            game.Apply(om); game.LastOpponentMove = om;
            res["opponent_played"] = ChessGame.Describe(before, om);
            if (game.Outcome() != ChessPosition.Result.Ongoing) { res["game_over"] = game.OutcomeText(); return ToolResult.Success(res); }
        }

        // ---- look before touching the board: it must still show the position we're tracking
        if (game.Vision && Snap(d, id) is { } pre && Mismatch(BoardVision.Occupancy(pre, game.Threshold), BoardVision.Occupancy(game.Position)) > 1)
            return ToolResult.Fail("The board doesn't look like the position I'm tracking (something changed or covers it). Look at the screen; " +
                                   "if a move happened, give it with chess(action=opponent, move=…).", res);

        // ---- Gruby's move: candidates from the engine, the pick is his
        var (pick, bestNow) = await ChooseAsync(game, ct);
        if (game.ExpectedEval is int expected && game.LastOpponentMove is not null)
            res["their_move_was"] = GrubyStyle.OpponentQuality(expected, bestNow);
        var from = ChessPosition.Name(pick.Move.From); var to = ChessPosition.Name(pick.Move.To);
        var moved = await Mouse(d, new JsonObject { ["action"] = "drag", ["cell"] = from, ["to_cell"] = to }, ctx);
        if (!moved.Ok)
        {
            await Mouse(d, new JsonObject { ["action"] = "click", ["cell"] = from }, ctx);
            await Task.Delay(250, ct);
            moved = await Mouse(d, new JsonObject { ["action"] = "click", ["cell"] = to }, ctx);
        }
        var after = game.Position.Clone(); after.Make(pick.Move);
        if (game.Vision)
        {
            bool landed = await WaitForBoardAsync(d, id, game, after, TimeSpan.FromSeconds(3), ct);
            if (!landed && pick.Move.Promo != 0)
            {
                await Mouse(d, new JsonObject { ["action"] = "click", ["cell"] = to }, ctx); // promotion menus put the queen on that square
                landed = await WaitForBoardAsync(d, id, game, after, TimeSpan.FromSeconds(2), ct);
            }
            if (!landed)
                return ToolResult.Fail($"I tried {from}-{to} but the board doesn't show it: it didn't land. Look at the screen (a popup? not your turn " +
                                       "there? board corners off?).", res);
        }
        else if (!moved.Ok) return ToolResult.Fail($"Couldn't make the move {from}-{to}: {moved.Error}", res);

        var beforeMine = game.Position;
        game.Apply(pick.Move);
        game.ExpectedEval = pick.Deep;
        RefreshBaseline(d, id, game);
        res["you_played"] = ChessGame.Describe(beforeMine, pick.Move);
        res["idea"] = pick.Idea;
        res["how_its_going"] = GrubyStyle.Mood(pick.Deep);
        if (!game.Vision) res["verified"] = "not checked (the board can't be read automatically): look to confirm it landed";
        var state = game.OutcomeText();
        if (state.Length > 0) res["state"] = state;
        res["say"] = "React in ONE short line in your own words and personality (their move, then your idea). No numbers, no engine talk.";
        res["next"] = game.Outcome() != ChessPosition.Result.Ongoing ? "The game is over: tell the user how it ended." : "Call chess(action=play) again: it waits for their reply.";
        return ToolResult.Success(res);
    }

    /// <summary>Candidates with deep and at-a-glance scores, then Gruby's pick. Also returns the best score (his view).</summary>
    private static async Task<(GrubyStyle.Pick pick, int bestNow)> ChooseAsync(ChessGame game, CancellationToken ct)
    {
        var spec = GrubyStyle.Spec(game.Level);
        var pos = game.Position;
        var cands = new List<GrubyStyle.Candidate>();
        GrubyStyle.Candidate Make(ChessPosition.Move m, int deep)
        {
            var c = pos.Clone(); c.Make(m);
            return new GrubyStyle.Candidate(m, deep, -ChessEngine.AtAGlance(c));
        }
        if (game.Engine is not null)
        {
            var lines = await game.Engine.AnalyzeAsync(pos.ToFen(), spec.ThinkMs, game.Level == "max" ? 1 : 6, ct);
            foreach (var l in lines)
                if (game.Parse(l.Uci).move is { } m && cands.All(c => c.Move != m)) cands.Add(Make(m, UciEngine.Centipawns(l)));
        }
        if (cands.Count == 0)
        {
            var r = await Task.Run(() => game.Level == "max"
                ? ChessEngine.Think(pos, spec.ThinkMs, history: game.Seen)
                : ChessEngine.Analyze(pos, spec.ThinkMs, game.Seen), ct);
            if (r.RootScores is { Count: > 0 } scores) cands.AddRange(scores.Take(8).Select(x => Make(x.Move, x.Score)));
            else if (r.Best is { } bm) cands.Add(Make(bm, r.Score));
        }
        var pick = GrubyStyle.Choose(pos, cands, game.Level, game.Style, game.LastOpponentMove, Random.Shared);
        return (pick, cands.Max(c => c.Deep));
    }

    private static BoardSnapshot? Snap(DesktopContext d, string id)
    {
        var (gray, flipped, _) = BoardGray(d, id);
        return gray is null ? null : BoardSnapshot.FromGray(gray, flipped);
    }

    private static int Mismatch(bool[] a, bool[] b) => Enumerable.Range(0, 64).Count(i => a[i] != b[i]);

    /// <summary>Polls the board until the opponent's move shows and has settled (two identical readings), or time runs out.</summary>
    private static async Task<BoardVision.Reading> WaitForOpponentAsync(DesktopContext d, string id, ChessGame game, int waitSeconds, CancellationToken ct)
    {
        var deadline = DateTimeOffset.Now.AddSeconds(Math.Clamp(waitSeconds, 0, 120));
        BoardSnapshot? prev = null;
        while (true)
        {
            var snap = Snap(d, id);
            if (snap is null) return new BoardVision.Reading(null, false, "The board can't be captured right now.", Array.Empty<ChessPosition.Move>());
            var r = BoardVision.DetectMove(game.Position, game.Baseline!, snap, game.Threshold);
            if (r.Waiting)
            {
                prev = null;
                if (DateTimeOffset.Now > deadline) return r;
                await Task.Delay(500, ct);
                continue;
            }
            if (prev is not null && Mismatch(BoardVision.Occupancy(prev, game.Threshold), BoardVision.Occupancy(snap, game.Threshold)) == 0) return r;
            if (DateTimeOffset.Now > deadline.AddSeconds(5)) return r;
            prev = snap;
            await Task.Delay(350, ct); // let the move animation finish
        }
    }

    private static async Task<bool> WaitForBoardAsync(DesktopContext d, string id, ChessGame game, ChessPosition expected, TimeSpan within, CancellationToken ct)
    {
        var until = DateTimeOffset.Now + within;
        var want = BoardVision.Occupancy(expected);
        do
        {
            await Task.Delay(250, ct);
            if (Snap(d, id) is { } s && Mismatch(BoardVision.Occupancy(s, game.Threshold), want) == 0) return true;
        } while (DateTimeOffset.Now < until);
        return false;
    }

    /// <summary>After a known move: the board as it is now becomes the reference, and the threshold is re-learned when it fits.</summary>
    private static void RefreshBaseline(DesktopContext d, string id, ChessGame game)
    {
        if (!game.Vision || Snap(d, id) is not { } snap) return;
        var (t, errors) = BoardVision.Calibrate(snap, BoardVision.Occupancy(game.Position));
        game.Baseline = snap;
        if (errors == 0) game.Threshold = t;
    }
}
