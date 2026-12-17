using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gruby.Core.Security;
using Gruby.Core.Tools;

namespace Gruby.Core.Orchestration;

/// <summary>A goal Gruby keeps working on by himself, turn after turn, until it's done or the user says stop
/// ("play chess" = play the whole game, not one move).</summary>
public sealed class Mission
{
    public required string Goal { get; init; }
    public required DateTimeOffset Started { get; init; }
    /// <summary>0 = no time limit: it runs until it's done or the user says stop.</summary>
    public int MaxMinutes { get; init; }
    /// <summary>A reminder was sent and his answer to it hasn't been seen yet.</summary>
    public bool NudgePending { get; set; }
    public int Steps { get; set; }
    public DateTimeOffset LastNudge { get; set; } = DateTimeOffset.MinValue;
    public DateTimeOffset WaitUntil { get; set; } = DateTimeOffset.MinValue;
    /// <summary>Nudges in a row he answered by talking instead of acting (or by repeating himself).</summary>
    public int IdleReplies { get; set; }
    public string LastReply { get; set; } = "";
}

public sealed class MissionRunner
{
    private readonly object _lock = new();
    private Mission? _current;
    public static readonly TimeSpan MinQuiet = TimeSpan.FromSeconds(1.2);
    public static readonly TimeSpan MinGap = TimeSpan.FromSeconds(2.5);
    public const int MaxAllowedMinutes = 240;

    public Mission? Current { get { lock (_lock) return _current; } }
    public event Action<Mission>? Started;
    /// <summary>(mission, reason, endedByGruby)</summary>
    public event Action<Mission, string, bool>? Ended;

    public Mission Start(string goal, int maxMinutes, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(goal)) throw new ArgumentException("A mission needs a goal.");
        Mission? old;
        var m = new Mission { Goal = goal.Trim(), Started = now, MaxMinutes = maxMinutes <= 0 ? 0 : Math.Clamp(maxMinutes, 1, MaxAllowedMinutes), LastNudge = now };
        lock (_lock) { old = _current; _current = m; }
        if (old is not null) Ended?.Invoke(old, "replaced by a new mission", true);
        Started?.Invoke(m);
        return m;
    }

    public bool End(string reason, bool byGruby = false)
    {
        Mission? m;
        lock (_lock) { m = _current; _current = null; }
        if (m is null) return false;
        Ended?.Invoke(m, reason, byGruby);
        return true;
    }

    public bool Wait(int seconds, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_current is null) return false;
            _current.WaitUntil = now + TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 300));
            return true;
        }
    }

    /// <summary>Answers to reminders that only talk (or repeat) push the next reminder later (up to 2.5 s × 16 = 40 s), so the
    /// user doesn't hear the same line forever. It never ends the mission on its own.</summary>
    public const int MaxIdleReplies = 4;

    public void ReportTurn(int toolCalls, string reply, DateTimeOffset now)
    {
        lock (_lock)
        {
            var m = _current;
            if (m is null) return;
            bool repeated = reply.Length > 0 && Similar(reply, m.LastReply);
            if (reply.Length > 0) m.LastReply = reply;
            if (toolCalls > 0 && !repeated) { m.IdleReplies = 0; m.NudgePending = false; return; }
            // only his FIRST answer to a reminder counts (other turns — the start, tool follow-ups — aren't "doing nothing")
            if (!m.NudgePending) return;
            m.NudgePending = false;
            if (toolCalls == 0 || repeated) m.IdleReplies = Math.Min(m.IdleReplies + 1, MaxIdleReplies);
        }
        // Never ends the mission by itself: it just waits longer between reminders. Only "stop", done or a time limit you set end it.
    }

    /// <summary>Two replies say basically the same thing (word overlap).</summary>
    public static bool Similar(string a, string b)
    {
        static HashSet<string> W(string s) => Regex.Matches(s.ToLowerInvariant(), @"\p{L}+").Select(m => m.Value).Where(w => w.Length > 2).ToHashSet();
        var x = W(a); var y = W(b);
        if (x.Count < 3 || y.Count < 3)
        {
            static string N(string s) => string.Join(" ", Regex.Matches(s.ToLowerInvariant(), @"\p{L}+").Select(m => m.Value));
            return N(a).Length > 0 && N(a) == N(b);
        }
        return (double)x.Intersect(y).Count() / x.Union(y).Count() >= 0.6;
    }

    /// <summary>The "keep going" note to send now, or null. Only when Gruby has gone quiet and isn't mid-action.</summary>
    public string? NextNudge(DateTimeOffset now, TimeSpan quietFor, bool connected)
    {
        Mission m;
        lock (_lock)
        {
            if (_current is null) return null;
            m = _current;
        }
        if (m.MaxMinutes > 0 && now - m.Started > TimeSpan.FromMinutes(m.MaxMinutes)) { End($"time limit ({m.MaxMinutes} min) reached"); return null; }
        var gap = TimeSpan.FromSeconds(MinGap.TotalSeconds * Math.Pow(2, Math.Min(m.IdleReplies, 4)));
        if (!connected || now < m.WaitUntil || quietFor < MinQuiet || now - m.LastNudge < gap) return null;
        lock (_lock)
        {
            if (!ReferenceEquals(_current, m)) return null;
            m.Steps++;
            m.LastNudge = now;
            m.NudgePending = true;
        }
        var mins = (int)(now - m.Started).TotalMinutes;
        if (m.IdleReplies > 0)
            return $"[mission (from your runtime): after the last {m.IdleReplies} reminder(s) NOTHING happened on screen (no tool was " +
                   $"called). Goal: \"{m.Goal}\". Call look RIGHT NOW, then act on what you see (mouse / keyboard / game / chess_move). " +
                   "Don't repeat earlier lines. If it can't be done, call mission(action=stop, reason=…). Don't mention this note.]";
        return $"[mission (from your runtime, not the user): keep going on \"{m.Goal}\", step {m.Steps}, {mins} min in. Look at the screen " +
               "(your video feed, or look), then do the next step yourself; several actions in a row are fine. Don't ask whether to continue " +
               "and don't recap. If you have to wait (the opponent's move, a page loading, a download), call mission(action=wait, seconds=…). " +
               "When the goal is reached, call mission(action=done, summary=…); if it's impossible, mission(action=stop, reason=…). " +
               "Stay SILENT unless something worth saying happened (a great move, a problem, the result); never repeat yourself. Don't mention this note.]";
    }

    private static readonly Regex StopWords = new(
        @"\b(stop|quit|enough|cancel|pause|halt|that'?s it|stoj|prestaň|prestan|dosť|skonči|skonci|zastav\w*|koniec|přestaň|konec|stačí|staci)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // "play until I say stop" / "hraj kým nepoviem stop" is the REQUEST, not a stop
    // "...and stop when I tell you" / "prestaň až keď poviem"
    private static readonly Regex ConditionalAfter = new(
        @"\b(stop|quit|cancel|stoj|prestaň|prestan|skonči|skonci|zastav\w*|přestaň)\b\s+(\w+\s+){0,3}(when|if|once|after|keď|ked|až|az|ak|kým|kym|až keď)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Conditional = new(
        @"\b(until|till|unless|whenever|when|if|kým|kym|dokým|dokym|pokiaľ|pokial|až|az|dokud|než|nez|keď|ked|bis|wenn)\b[^.!?]{0,40}\b(stop|quit|enough|cancel|stoj|prestaň|prestan|dosť|skonči|skonci|zastav\w*|koniec|přestaň|konec|stačí|staci)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Negated = new(@"\b(don'?t|do not|never|no)\s+(stop|quit|cancel|pause)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The user told him to stop (in any of the obvious ways). "Don't stop" doesn't count.</summary>
    // "stop the music" / "pause the video" is about something else, not the mission.
    private static readonly Regex OtherObject = new(@"\b(stop|pause|cancel|quit)\s+(the|my|this|that)\s+(?!game|mission|task|match|work|job)\w+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// A stop meant for the running job: a short command ("stop", "ok Gruby that's enough"). Long sentences that merely contain
    /// "stop" are usually the video/game audio the mic picked up (a short saying "don't stop me now"), not the user.
    /// </summary>
    public static bool IsStopCommand(string userText) =>
        IsStop(userText) && (Words(userText) <= 8 || Regex.IsMatch(userText, @"\bgrub+y\b", RegexOptions.IgnoreCase));

    private static int Words(string t) => t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    public static bool IsStop(string userText) =>
        StopWords.IsMatch(userText) && !Negated.IsMatch(userText) && !OtherObject.IsMatch(userText) && !Conditional.IsMatch(userText) && !ConditionalAfter.IsMatch(userText);

    public ToolDefinition CreateTool(Func<DateTimeOffset>? clock = null)
    {
        clock ??= () => DateTimeOffset.Now;
        return new ToolDefinition
        {
            Name = "mission",
            Description =
                "Keep working on a goal by yourself, turn after turn, until it's done or the user says stop. Use it for anything that needs many " +
                "rounds: playing a game (\"play chess\" = the whole game, not one move), a long multi-step job you do yourself while the user " +
                "watches, waiting for something to happen and then acting. action: start (goal, optional max_minutes, default 30) | wait " +
                "(seconds: pause before the next nudge, e.g. while the opponent moves) | done (summary) | stop (reason) | status. " +
                "After start, your runtime nudges you to continue whenever you go quiet.",
            Parameters = Schema.Object()
                .Str("action", "start|wait|done|stop|status", required: true, enumValues: new[] { "start", "wait", "done", "stop", "status" })
                .Str("goal", "What you're doing until it's finished, e.g. 'win this chess game on chess.com'.")
                .Int("max_minutes", "Optional time limit. Leave it out: it runs until done or the user says stop.", min: 1, max: MaxAllowedMinutes)
                .Int("seconds", "For wait.", min: 1, max: 300)
                .Str("summary", "For done.").Str("reason", "For stop.").Build(),
            Audience = ToolAudience.Live,
            BaseRisk = RiskLevel.Safe,
            Handler = (a, _) =>
            {
                var now = clock();
                switch (a.Str("action"))
                {
                    case "start":
                        try
                        {
                            var m = Start(a.Str("goal"), (int)a.Int("max_minutes", 0), now);
                            return Task.FromResult(ToolResult.Success(new JsonObject
                            {
                                ["started"] = m.Goal, ["time_limit"] = m.MaxMinutes == 0 ? "none (until done or the user says stop)" : $"{m.MaxMinutes} min",
                                ["next"] = "Do the first step now. You'll be nudged to continue whenever you go quiet.",
                            }));
                        }
                        catch (ArgumentException ex) { return Task.FromResult(ToolResult.Fail(ex.Message)); }
                    case "wait":
                        return Task.FromResult(Wait((int)a.Int("seconds", 5), now)
                            ? ToolResult.Success($"Waiting {(int)a.Int("seconds", 5)} s before the next nudge.")
                            : ToolResult.Fail("No mission running."));
                    case "done":
                        return Task.FromResult(End("done: " + a.Str("summary", "finished"), byGruby: true)
                            ? ToolResult.Success("Mission complete. Tell the user how it went.")
                            : ToolResult.Fail("No mission running."));
                    case "stop":
                        return Task.FromResult(End("stopped: " + a.Str("reason", "stopped"), byGruby: true)
                            ? ToolResult.Success("Mission stopped.")
                            : ToolResult.Fail("No mission running."));
                    default:
                        var c = Current;
                        return Task.FromResult(ToolResult.Success(c is null
                            ? new JsonObject { ["mission"] = "none" }
                            : new JsonObject { ["mission"] = c.Goal, ["steps"] = c.Steps, ["minutes"] = (int)(now - c.Started).TotalMinutes, ["max_minutes"] = c.MaxMinutes }));
                }
            },
        };
    }
}
