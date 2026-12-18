using System.Globalization;
using System.Text.Json.Nodes;
using Gruby.Core.Automation;

namespace Gruby.Core.Tools.BuiltIn;

public static class AutomationTools
{
    private static readonly string[] Triggers = { "in_minutes", "at", "every", "daily", "windows_startup", "gruby_start", "app_opened", "window_opened", "idle", "return", "file_changed" };
    private static readonly string[] Actions = { "say", "do", "open", "wake" };

    public static ToolDefinition Create(AutomationManager mgr, Func<DateTimeOffset>? now = null)
    {
        now ??= () => DateTimeOffset.Now;
        return new ToolDefinition
        {
            Name = "automation",
            Description =
                "Reminders, timers and automations that run later or on events. action: create | list | delete | enable | disable | run_now.\n" +
                "create: trigger = in_minutes (minutes) | at (\"HH:mm\" or ISO date-time) | every (minutes) | daily (time_of_day HH:mm, days e.g. \"mon,wed\") | " +
                "windows_startup | gruby_start | app_opened | window_opened (match = window title/app) | idle / return (idle_minutes) | file_changed (path, match e.g. *.pdf).\n" +
                "do = say (text: reminder you'll speak or notify) | do (text: a job you carry out yourself when it fires, then report briefly) | " +
                "open (target: app/file/URL) | wake (text: a prompt that wakes you to talk to the user).\n" +
                "Examples: \"remind me in 10 min to stretch\" → trigger=in_minutes, minutes=10, do=say, text=\"Stretch time!\"; " +
                "\"every morning summarize my downloads\" → trigger=daily, time_of_day=09:00, do=do.",
            Parameters = Schema.Object()
                .Str("action", "create|list|delete|enable|disable|run_now", required: true, enumValues: new[] { "create", "list", "delete", "enable", "disable", "run_now" })
                .Str("id", "Automation id (a1, a2…) for delete/enable/disable/run_now.")
                .Str("name", "Short name.")
                .Str("trigger", string.Join("|", Triggers), enumValues: Triggers)
                .Num("minutes", "For in_minutes / every.", min: 1, max: 525600)
                .Str("at", "For trigger=at: \"HH:mm\" (next occurrence) or ISO date-time.")
                .Str("time_of_day", "For daily: HH:mm.")
                .Str("days", "For daily: comma list (mon,tue,…). Empty = every day.")
                .Str("match", "window_opened: title/app text. file_changed: file pattern.")
                .Str("path", "file_changed: folder.")
                .Int("idle_minutes", "idle/return.", min: 1, max: 1440)
                .Str("do", string.Join("|", Actions), enumValues: Actions)
                .Str("text", "What to say, or the job's instructions, or the wake prompt.")
                .Str("target", "For do=open.")
                .Build(),
            Handler = (a, ctx) =>
            {
                var action = a.Str("action");
                try
                {
                    switch (action)
                    {
                        case "list":
                        {
                            var arr = new JsonArray(mgr.List().Select(x => (JsonNode)new JsonObject
                            {
                                ["id"] = x.Id, ["name"] = x.Name, ["when"] = x.TriggerText, ["does"] = x.ActionText,
                                ["enabled"] = x.Enabled, ["runs"] = x.RunCount, ["by"] = x.CreatedBy,
                            }).ToArray());
                            return Task.FromResult(ToolResult.Success(new JsonObject { ["automations"] = arr }));
                        }
                        case "delete": return Task.FromResult(mgr.Remove(a.Str("id")) ? ToolResult.Success("deleted") : ToolResult.Fail("No such automation."));
                        case "enable" or "disable":
                            return Task.FromResult(mgr.SetEnabled(a.Str("id"), action == "enable") ? ToolResult.Success(action + "d") : ToolResult.Fail("No such automation."));
                        case "run_now": return Task.FromResult(mgr.RunNow(a.Str("id")) ? ToolResult.Success("fired") : ToolResult.Fail("No such automation."));
                        default:
                        {
                            var made = mgr.Add(Build(a, now(), ctx.Caller.Id == ToolCaller.Live.Id || ctx.Caller.IsWorker ? "gruby" : "user"));
                            return Task.FromResult(ToolResult.Success(new JsonObject
                            {
                                ["id"] = made.Id, ["name"] = made.Name, ["when"] = made.TriggerText, ["does"] = made.ActionText,
                                ["note"] = "Saved. The user can see and edit it on the Automations page.",
                            }));
                        }
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
                {
                    return Task.FromResult(ToolResult.Fail(ex.Message));
                }
            },
        };
    }

    /// <summary>Builds an automation from tool arguments (also used by the dashboard form).</summary>
    public static Gruby.Core.Automation.Automation Build(JsonObject a, DateTimeOffset now, string createdBy)
    {
        var trig = new AutomationTrigger();
        switch (a.Str("trigger", "in_minutes"))
        {
            case "in_minutes":
                trig.Kind = TriggerKind.At;
                trig.At = now.AddMinutes(Math.Max(1, a.Num("minutes", 0) is var m && m > 0 ? m : throw new ArgumentException("in_minutes needs minutes.")));
                break;
            case "at":
                trig.Kind = TriggerKind.At;
                trig.At = ParseWhen(a.Str("at"), now);
                break;
            case "every": trig.Kind = TriggerKind.Every; trig.EveryMinutes = (int)Math.Round(a.Num("minutes", 0)); break;
            case "daily":
                trig.Kind = TriggerKind.Daily;
                trig.TimeOfDay = a.Str("time_of_day", a.Str("at"));
                trig.Days = ParseDays(a.Str("days"));
                break;
            case "windows_startup": trig.Kind = TriggerKind.WindowsStartup; break;
            case "gruby_start": trig.Kind = TriggerKind.GrubyStart; break;
            case "app_opened": trig.Kind = TriggerKind.AppOpened; break;
            case "window_opened": trig.Kind = TriggerKind.WindowOpened; trig.Match = a.StrOrNull("match"); break;
            case "idle": trig.Kind = TriggerKind.Idle; trig.IdleMinutes = (int)a.Int("idle_minutes", 0); break;
            case "return": trig.Kind = TriggerKind.Return; trig.IdleMinutes = (int)a.Int("idle_minutes", 0); break;
            case "file_changed": trig.Kind = TriggerKind.FileChanged; trig.Path = a.StrOrNull("path"); trig.Match = a.StrOrNull("match"); break;
            default: throw new ArgumentException("Unknown trigger.");
        }
        var act = new AutomationAction
        {
            Kind = a.Str("do", "say") switch
            {
                "do" or "subagent" => AutomationActionKind.Subagent, // "subagent" = old name, kept for saved automations
                "open" => AutomationActionKind.Open,
                "wake" => AutomationActionKind.Wake,
                _ => AutomationActionKind.Say,
            },
            Text = a.StrOrNull("text"),
            Target = a.StrOrNull("target"),
        };
        var auto = new Gruby.Core.Automation.Automation { Name = a.Str("name"), Trigger = trig, Action = act, CreatedBy = createdBy };
        AutomationManager.Validate(auto);
        return auto;
    }

    /// <summary>"18:30" → next 18:30 (today or tomorrow); otherwise an ISO date-time.</summary>
    public static DateTimeOffset ParseWhen(string s, DateTimeOffset now)
    {
        s = s.Trim();
        if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, out var t) && !s.Contains('-'))
        {
            var at = new DateTimeOffset(now.Date + t.ToTimeSpan(), now.Offset);
            return at <= now ? at.AddDays(1) : at;
        }
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt)) return dt;
        throw new ArgumentException("Couldn't read the time. Use HH:mm or an ISO date-time like 2026-12-24T18:00.");
    }

    public static List<DayOfWeek> ParseDays(string s)
    {
        var map = new Dictionary<string, DayOfWeek>(StringComparer.OrdinalIgnoreCase)
        {
            ["mon"] = DayOfWeek.Monday, ["tue"] = DayOfWeek.Tuesday, ["wed"] = DayOfWeek.Wednesday, ["thu"] = DayOfWeek.Thursday,
            ["fri"] = DayOfWeek.Friday, ["sat"] = DayOfWeek.Saturday, ["sun"] = DayOfWeek.Sunday,
        };
        var days = new List<DayOfWeek>();
        foreach (var part in s.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = part.ToLowerInvariant();
            if (p is "weekdays" or "workdays") { days.AddRange(new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday }); continue; }
            if (p is "weekend" or "weekends") { days.AddRange(new[] { DayOfWeek.Saturday, DayOfWeek.Sunday }); continue; }
            if (p.Length >= 3 && map.TryGetValue(p[..3], out var d)) days.Add(d);
        }
        return days.Distinct().ToList();
    }
}
