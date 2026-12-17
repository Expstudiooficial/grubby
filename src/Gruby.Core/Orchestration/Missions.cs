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
    public int MaxMinutes { get; init; } = 30;
    public int Steps { get; set; }
    public DateTimeOffset LastNudge { get; set; } = DateTimeOffset.MinValue;
    public DateTimeOffset WaitUntil { get; set; } = DateTimeOffset.MinValue;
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
        var m = new Mission { Goal = goal.Trim(), Started = now, MaxMinutes = Math.Clamp(maxMinutes, 1, MaxAllowedMinutes), LastNudge = now };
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

    /// <summary>The "keep going" note to send now, or null. Only when Gruby has gone quiet and isn't mid-action.</summary>
    public string? NextNudge(DateTimeOffset now, TimeSpan quietFor, bool connected)
    {
        Mission m;
        lock (_lock)
        {
            if (_current is null) return null;
            m = _current;
        }
        if (now - m.Started > TimeSpan.FromMinutes(m.MaxMinutes)) { End($"time limit ({m.MaxMinutes} min) reached"); return null; }
        if (!connected || now < m.WaitUntil || quietFor < MinQuiet || now - m.LastNudge < MinGap) return null;
        lock (_lock)
        {
            if (!ReferenceEquals(_current, m)) return null;
            m.Steps++;
            m.LastNudge = now;
        }
        var mins = (int)(now - m.Started).TotalMinutes;
        return $"[mission (from your runtime, not the user): keep going on \"{m.Goal}\", step {m.Steps}, {mins} min in. Look at the screen " +
               "(your video feed, or look), then do the next step yourself; several actions in a row are fine. Don't ask whether to continue " +
               "and don't recap. If you have to wait (the opponent's move, a page loading, a download), call mission(action=wait, seconds=…). " +
               "When the goal is reached, call mission(action=done, summary=…); if it's impossible, mission(action=stop, reason=…). " +
               "Only speak if something worth saying happened (a good move, a problem, the result). Don't mention this note.]";
    }

    private static readonly Regex StopWords = new(@"\b(stop|quit|enough|cancel|pause|halt|that'?s it)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Negated = new(@"\b(don'?t|do not|never|no)\s+(stop|quit|cancel|pause)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The user told him to stop (in any of the obvious ways). "Don't stop" doesn't count.</summary>
    // "stop the music" / "pause the video" is about something else, not the mission.
    private static readonly Regex OtherObject = new(@"\b(stop|pause|cancel|quit)\s+(the|my|this|that)\s+(?!game|mission|task|match|work|job)\w+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsStop(string userText) => StopWords.IsMatch(userText) && !Negated.IsMatch(userText) && !OtherObject.IsMatch(userText);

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
                .Int("max_minutes", "Safety limit (default 30, max 240).", min: 1, max: MaxAllowedMinutes)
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
                            var m = Start(a.Str("goal"), (int)a.Int("max_minutes", 30), now);
                            return Task.FromResult(ToolResult.Success(new JsonObject
                            {
                                ["started"] = m.Goal, ["max_minutes"] = m.MaxMinutes,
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
