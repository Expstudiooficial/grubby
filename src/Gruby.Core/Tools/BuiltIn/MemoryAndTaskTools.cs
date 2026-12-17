using System.Text.Json.Nodes;
using Gruby.Core.Config;
using Gruby.Core.Memory;
using Gruby.Core.Tasks;

namespace Gruby.Core.Tools.BuiltIn;

public static class MemoryTools
{
    public static IEnumerable<ToolDefinition> Create(MemoryStore store, Func<GrubySettings> settings)
    {
        yield return new ToolDefinition
        {
            Name = "remember",
            Description =
                "Save a lasting fact about the user to long-term memory (preferences, people, projects, routines). " +
                "Use when the user asks you to remember something, or states a clear durable preference. Never store passwords, keys, " +
                "financial/ID numbers or health details. Keep it to one short sentence.",
            Parameters = Schema.Object()
                .Str("content", "The fact, phrased in third person, e.g. 'Prefers dark mode in every app.'", required: true)
                .Str("kind", "Category.", enumValues: MemoryStore.Kinds)
                .Str("tags", "Optional comma-separated keywords.").Build(),
            Audience = ToolAudience.Live,
            Handler = (a, ctx) =>
            {
                var approved = settings().MemoryApproval == MemoryApprovalMode.Automatic;
                try
                {
                    var id = store.Add(a.Str("kind", "note"), a.Str("content"), a.Str("tags"), "conversation", approved);
                    return Task.FromResult(ToolResult.Success(new JsonObject
                    {
                        ["memory_id"] = id,
                        ["status"] = approved ? "saved" : "saved as pending; the user must approve it in the dashboard",
                    }));
                }
                catch (ArgumentException ex) { return Task.FromResult(ToolResult.Fail(ex.Message)); }
            },
        };

        yield return new ToolDefinition
        {
            Name = "recall",
            Description = "Search long-term memory, conversation summaries and everything said in past conversations (transcript search).",
            Parameters = Schema.Object().Str("query", "What to look for.", required: true).Int("limit", "Default 6.", min: 1, max: 20).Build(),
            Audience = ToolAudience.Both,
            Handler = (a, ctx) =>
            {
                var limit = (int)a.Int("limit", 6);
                var mems = store.Search(a.Str("query"), limit);
                var eps = store.SearchEpisodes(a.Str("query"), Math.Max(2, limit / 2));
                var said = store.SearchTranscript(a.Str("query"), null, limit);
                return Task.FromResult(ToolResult.Success(new JsonObject
                {
                    ["said_earlier"] = new JsonArray(said.Select(l => (JsonNode)new JsonObject
                    {
                        ["when"] = l.Time.LocalDateTime.ToString("yyyy-MM-dd HH:mm"), ["who"] = l.Role == "user" ? "user" : "you",
                        ["text"] = l.Text.Length > 400 ? l.Text[..400] + "…" : l.Text,
                    }).ToArray()),
                    ["memories"] = new JsonArray(mems.Select(m => (JsonNode)new JsonObject { ["id"] = m.Id, ["kind"] = m.Kind, ["content"] = m.Content }).ToArray()),
                    ["past_conversations"] = new JsonArray(eps.Select(e => (JsonNode)new JsonObject { ["when"] = e.Ended.LocalDateTime.ToString("yyyy-MM-dd HH:mm"), ["summary"] = e.Summary }).ToArray()),
                }));
            },
        };

        yield return new ToolDefinition
        {
            Name = "forget",
            Description = "Delete memories when the user asks you to forget something. Pass memory_id for one item or a query to delete the best matches.",
            Parameters = Schema.Object().Int("memory_id", "Exact memory id.").Str("query", "What to forget.").Build(),
            Audience = ToolAudience.Live,
            Handler = (a, ctx) =>
            {
                if (a.ContainsKey("memory_id"))
                    return Task.FromResult(store.Delete(a.Int("memory_id")) ? ToolResult.Success("Forgotten.") : ToolResult.Fail("No memory with that id."));
                var q = a.StrOrNull("query");
                if (q is null) return Task.FromResult(ToolResult.Fail("Pass memory_id or query."));
                var removed = store.Forget(q, 5);
                return Task.FromResult(ToolResult.Success(new JsonObject
                {
                    ["deleted"] = new JsonArray(removed.Select(m => (JsonNode)JsonValue.Create(m.Content)!).ToArray()),
                    ["count"] = removed.Count,
                }));
            },
        };
    }
}

public static class TaskTools
{
    public static JsonObject Describe(AgentTask t, bool detailed)
    {
        var o = new JsonObject
        {
            ["task_id"] = t.Id,
            ["title"] = t.Title,
            ["status"] = t.Status.ToString(),
            ["steps"] = t.Steps,
            ["tokens_used"] = t.TokensUsed,
            ["elapsed_s"] = t.Duration is { } d ? Math.Round(d.TotalSeconds) : null,
        };
        var last = t.Progress.LastOrDefault();
        if (last is not null) o["latest_progress"] = last.Message;
        if (t.Question is not null) o["question_for_user"] = t.Question;
        if (t.ResultSummary is not null) o["result"] = t.ResultSummary;
        if (t.Verification is not null) o["verification"] = t.Verification;
        if (t.Error is not null) o["error"] = t.Error;
        if (detailed)
        {
            o["recent_progress"] = new JsonArray(t.Progress.TakeLast(6).Select(p => (JsonNode)JsonValue.Create(p.Message)!).ToArray());
            if (t.ChangedFiles.Count > 0) o["changed_files"] = new JsonArray(t.ChangedFiles.Take(30).Select(f => (JsonNode)JsonValue.Create(f)!).ToArray());
        }
        return o;
    }

    /// <summary>What a subagent knows: Gruby's working note, extra context, and the recent chat (as background, clipped).</summary>
    public static string? BuildContext(string? note, string? context, string? history)
    {
        var sb = new System.Text.StringBuilder();
        if (!string.IsNullOrWhiteSpace(note)) sb.Append("Working note from Gruby (the voice assistant who handed you this job):\n").Append(note.Trim()).Append("\n\n");
        if (!string.IsNullOrWhiteSpace(context)) sb.Append("Extra context:\n").Append(context.Trim()).Append("\n\n");
        if (!string.IsNullOrWhiteSpace(history))
        {
            var h = history.Trim();
            if (h.Length > 8_000) h = "…" + h[^8_000..];
            sb.Append("Recent conversation between the user and Gruby (background only; your job is the instructions above):\n").Append(h);
        }
        return sb.Length == 0 ? null : sb.ToString().Trim();
    }

    public static IEnumerable<ToolDefinition> Create(TaskManager tasks, Func<GrubySettings> settings, Func<string> defaultWorkspace,
        Func<string?>? chatId = null, Func<string?>? chatHistory = null)
    {
        yield return new ToolDefinition
        {
            Name = "delegate_task",
            Description =
                "Spawn a subagent (a fast worker model with all your tools) that takes over a harder job while you keep talking. It shows up " +
                "live in the user's chat. It automatically gets the recent chat history, plus your working_note. Use for: software projects, " +
                "debugging, multi-file changes, long terminal work, big documents, media pipelines, research, long multi-step desktop " +
                "automation; anything needing many steps or roughly 20,000+ tokens. Do quick things yourself. Several can run at once.",
            Parameters = Schema.Object()
                .Str("title", "Short name for the task (shown to the user).", required: true)
                .Str("instructions", "The goal and what 'done' looks like / how to verify.", required: true)
                .Str("working_note", "Your note to the subagent: what you understood, decisions made, paths, preferences, pitfalls, what to report back.")
                .Str("context", "Extra facts (optional; the chat history is attached automatically).")
                .Str("working_directory", "Folder to work in. Defaults to the Gruby Workspace folder.")
                .Str("priority", "low, normal or high.", enumValues: new[] { "low", "normal", "high" })
                .Bool("needs_desktop", "True if the worker must operate GUI apps with mouse/keyboard.").Build(),
            Audience = ToolAudience.Live,
            Handler = (a, ctx) =>
            {
                var s = settings();
                var wd = a.StrOrNull("working_directory");
                if (wd is not null)
                {
                    wd = Path.GetFullPath(Environment.ExpandEnvironmentVariables(wd));
                    Directory.CreateDirectory(wd);
                }
                var t = tasks.Create(a.Str("title"), a.Str("instructions"),
                    BuildContext(a.StrOrNull("working_note"), a.StrOrNull("context"), chatHistory?.Invoke()), wd ?? defaultWorkspace(),
                    a.Str("priority", "normal") switch { "high" => TaskPriority.High, "low" => TaskPriority.Low, _ => TaskPriority.Normal },
                    a.Bool("needs_desktop"), s.DefaultTaskTokenBudget, chatId: chatId?.Invoke());
                var running = tasks.Active().Count(x => x.Status == AgentTaskStatus.Running);
                return Task.FromResult(ToolResult.Success(new JsonObject
                {
                    ["task_id"] = t.Id,
                    ["status"] = "accepted",
                    ["note"] = $"Subagent {t.Id} is working ({running} running); the user sees it live in the chat. You'll get a [GRUBY SYSTEM EVENT] when it finishes or needs input. Tell the user briefly; don't wait.",
                }));
            },
        };

        yield return new ToolDefinition
        {
            Name = "get_task_status",
            Description = "Check background tasks. Without task_id returns all active and recent tasks.",
            Parameters = Schema.Object().Str("task_id", "Specific task id, e.g. t3.").Build(),
            Audience = ToolAudience.Live,
            Handler = (a, ctx) =>
            {
                if (a.StrOrNull("task_id") is { } id)
                {
                    var t = tasks.Get(id);
                    return Task.FromResult(t is null ? ToolResult.Fail("No such task.") : ToolResult.Success(Describe(t, true)));
                }
                var list = tasks.List().Take(8).Select(t => (JsonNode)Describe(t, false)).ToArray();
                return Task.FromResult(ToolResult.Success(new JsonObject { ["tasks"] = new JsonArray(list) }));
            },
        };

        yield return new ToolDefinition
        {
            Name = "update_task",
            Description = "Send extra instructions to a running task, or answer a question the worker asked.",
            Parameters = Schema.Object().Str("task_id", "Task id.", required: true).Str("instructions", "Message for the worker.", required: true).Build(),
            Audience = ToolAudience.Live,
            Handler = (a, ctx) => Task.FromResult(tasks.AddInstruction(a.Str("task_id"), a.Str("instructions"))
                ? ToolResult.Success("Delivered to the worker.")
                : ToolResult.Fail("Task not found or already finished.")),
        };

        yield return new ToolDefinition
        {
            Name = "cancel_task",
            Description = "Stop a background task.",
            Parameters = Schema.Object().Str("task_id", "Task id.", required: true).Build(),
            Audience = ToolAudience.Live,
            Handler = (a, ctx) => Task.FromResult(tasks.Cancel(a.Str("task_id"), "cancelled by user")
                ? ToolResult.Success("Cancelled.") : ToolResult.Fail("Task not found or already finished.")),
        };

        yield return new ToolDefinition
        {
            Name = "resume_task",
            Description = "Restart an interrupted or failed task from its last checkpoint.",
            Parameters = Schema.Object().Str("task_id", "Task id.", required: true).Build(),
            Audience = ToolAudience.Live,
            Handler = (a, ctx) => Task.FromResult(tasks.Resume(a.Str("task_id"))
                ? ToolResult.Success("Re-queued.") : ToolResult.Fail("Only interrupted or failed tasks can be resumed.")),
        };
    }
}
