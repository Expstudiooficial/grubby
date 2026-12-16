using System.Text;
using System.Text.Json.Nodes;
using Gruby.Core.Diagnostics;
using Gruby.Core.Gemini;
using Gruby.Core.Persona;
using Gruby.Core.Security;
using Gruby.Core.Tasks;
using Gruby.Core.Tools;

namespace Gruby.Core.Agent;

/// <summary>Abstraction over generateContent so the loop can be unit-tested with a scripted model.</summary>
public interface IGenerateClient
{
    Task<JsonObject> GenerateAsync(string model, JsonObject request, CancellationToken ct);
}

public sealed class RestGenerateClient : IGenerateClient
{
    private readonly GeminiRestClient _rest;
    public RestGenerateClient(GeminiRestClient rest) => _rest = rest;
    public Task<JsonObject> GenerateAsync(string model, JsonObject request, CancellationToken ct) => _rest.GenerateContentAsync(model, request, ct);
}

public sealed class WorkerOptions
{
    public required Func<string> Model { get; init; }
    public Func<int> MaxSteps { get; init; } = () => 80;
    public Func<string?> ThinkingLevel { get; init; } = () => null;
    /// <summary>Prompt tokens above which old tool outputs are compacted.</summary>
    /// <summary>Every step re-sends the whole history, so this also caps the input tokens each step costs.</summary>
    public int CompactAboveTokens { get; init; } = 64_000;
    /// <summary>Client-side input tokens/minute guard for the worker model (0 = off).</summary>
    public Func<int> TokensPerMinute { get; init; } = () => 0;
    public int MaxToolOutputChars { get; init; } = 24_000;
    public TimeSpan AskUserTimeout { get; init; } = TimeSpan.FromMinutes(20);
}

/// <summary>
/// The Flash-Lite execution agent. Runs a function-calling loop against generateContent using the shared
/// tool registry (worker audience), within the task's token budget, until it calls finish_task.
/// </summary>
public sealed class WorkerAgent
{
    private readonly IGenerateClient _client;
    private readonly ToolRegistry _tools;
    private readonly UsageTracker? _usage;
    private readonly WorkerOptions _options;

    public WorkerAgent(IGenerateClient client, ToolRegistry tools, WorkerOptions options, UsageTracker? usage = null)
    {
        _client = client;
        _tools = tools;
        _options = options;
        _usage = usage;
    }

    /// <summary>Worker-only control tools; registered once into the shared registry.</summary>
    public static IEnumerable<ToolDefinition> ControlTools() => new[]
    {
        new ToolDefinition
        {
            Name = "report_progress",
            Description = "Report a meaningful milestone to Gruby (one short sentence).",
            Parameters = Schema.Object().Str("message", "What was achieved / what's next.", required: true).Build(),
            Audience = ToolAudience.Worker,
            Handler = (a, ctx) => { ctx.Progress?.Invoke(a.Str("message")); return Task.FromResult(ToolResult.Success("noted")); },
        },
        new ToolDefinition
        {
            Name = "ask_user",
            Description = "Ask the user one question through Gruby and wait for the answer (only when truly blocked).",
            Parameters = Schema.Object().Str("question", "One clear question.", required: true).Build(),
            Audience = ToolAudience.Worker,
            // Intercepted by the agent loop (needs the task context); this handler is a fallback.
            Handler = (a, ctx) => Task.FromResult(ToolResult.Fail("ask_user is only available inside a task.")),
        },
        new ToolDefinition
        {
            Name = "finish_task",
            Description = "Finish the task. Call exactly once when done (or when it cannot be completed).",
            Parameters = Schema.Object()
                .Bool("success", "True only if the goal was achieved and verified as far as possible.", required: true)
                .Str("summary", "Factual summary for Gruby to tell the user (2-5 sentences, no fluff).", required: true)
                .Str("verification", "How it was verified: commands run and their actual results, or why verification wasn't possible.", required: true)
                .StrArray("changed_files", "Files created or modified.").Build(),
            Audience = ToolAudience.Worker,
            Handler = (a, ctx) => Task.FromResult(ToolResult.Fail("finish_task is only available inside a task.")),
        },
    };

    public async Task<TaskOutcome> RunAsync(TaskRunContext run)
    {
        var task = run.Task;
        var ct = run.CancellationToken;
        var model = _options.Model();
        var caller = ToolCaller.Task(task.Id);
        var declarations = _tools.Declarations(ToolAudience.Worker);
        var contents = new JsonArray { GeminiRestClient.UserText(BuildTaskPrompt(task)) };
        int nudges = 0;
        long lastPromptTokens = 0;
        var changedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failures = new Dictionary<string, int>();   // identical failing calls → loop breaker

        run.ReportProgress("🚀 Started");
        for (int step = 1; step <= _options.MaxSteps(); step++)
        {
            ct.ThrowIfCancellationRequested();
            if (_usage is not null && _usage.IsExhausted(model, out var until))
                return new TaskOutcome(false, $"The worker model ({model}) is out of quota until {until.LocalDateTime:HH:mm}.", null, changedFiles.ToList(),
                    "quota_exhausted");

            foreach (var extra in run.DrainInstructions())
                contents.Add(GeminiRestClient.UserText("[Additional instruction from Gruby] " + extra));

            if (lastPromptTokens > _options.CompactAboveTokens) Compact(contents);

            var request = new JsonObject
            {
                ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = GrubyPersona.WorkerInstruction + WorkspaceNote(task) }) },
                ["contents"] = contents.DeepClone(),
                ["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = new JsonArray(declarations.Select(d => (JsonNode)d.DeepClone()).ToArray()) }),
                ["toolConfig"] = new JsonObject { ["functionCallingConfig"] = new JsonObject { ["mode"] = "AUTO" } },
            };
            if (_options.ThinkingLevel() is { } tl)
                request["generationConfig"] = new JsonObject { ["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = tl } };

            if (_usage is not null && _options.TokensPerMinute() is var tpm and > 0)
                await _usage.WaitForBudgetAsync(model, Math.Max(lastPromptTokens, 4_000), tpm, ct,
                    wait => run.ReportProgress($"⏳ Pacing to stay under {tpm:N0} tokens/min")).ConfigureAwait(false);

            JsonObject response;
            try { response = await _client.GenerateAsync(model, request, ct).ConfigureAwait(false); }
            catch (GeminiApiException ex) when (ex.IsRateLimit)
            {
                return new TaskOutcome(false,
                    ex.IsDailyQuotaExhausted ? $"The worker hit its daily quota ({model})." : $"The worker was rate limited ({model}) and gave up after retries.",
                    null, changedFiles.ToList(), "rate_limited: " + ex.Message);
            }
            catch (GeminiApiException ex) when (ex.IsAuthError)
            {
                return new TaskOutcome(false, "The API key was rejected.", null, changedFiles.ToList(), ex.Message);
            }

            var usage = response["usageMetadata"] as JsonObject;
            lastPromptTokens = usage?["promptTokenCount"]?.GetValue<long>() ?? 0;
            var total = usage?["totalTokenCount"]?.GetValue<long>() ?? 0;
            run.AddTokens(total);
            run.IncrementStep();
            if (step == _options.MaxSteps() - 2)
                contents.Add(GeminiRestClient.UserText("[Runtime] Only 2 steps left. Wrap up now and call finish_task with an honest summary of what is and isn't done."));
            // run.Task is the manager's live object, so TokensUsed already includes this call.
            if (task.TokensUsed > task.TokenBudget && task.TokenBudget > 0)
                return new TaskOutcome(false, $"Stopped: the task used its token budget ({task.TokenBudget:N0}).",
                    null, changedFiles.ToList(), "budget_exceeded");

            var candidate = response["candidates"]?[0];
            var content = candidate?["content"] as JsonObject;
            var finish = candidate?["finishReason"]?.GetValue<string>();
            if (content is null)
            {
                var block = response["promptFeedback"]?["blockReason"]?.GetValue<string>();
                if (++nudges > 3) return new TaskOutcome(false, "The worker model returned no content.", null, changedFiles.ToList(), block ?? finish ?? "empty");
                contents.Add(GeminiRestClient.UserText("Your last response was empty. Continue the task using tools, and call finish_task when done."));
                continue;
            }
            content["role"] = "model";
            // Keep the model turn verbatim (including thoughtSignature fields required by thinking models).
            contents.Add(content.DeepClone());

            var calls = (content["parts"] as JsonArray ?? new JsonArray())
                .Where(p => p?["functionCall"] is JsonObject).Select(p => (JsonObject)p!["functionCall"]!).ToList();

            if (calls.Count == 0)
            {
                var text = GeminiRestClient.ExtractText(response) ?? "";
                if (++nudges > 3)
                    return new TaskOutcome(false, "The worker stopped without calling finish_task. Last message: " + Truncate(text, 400), null, changedFiles.ToList());
                contents.Add(GeminiRestClient.UserText(
                    "Continue working with your tools. If the task is complete (or impossible), call finish_task with an honest summary and verification."));
                continue;
            }
            nudges = 0;

            var responseParts = new JsonArray();
            var imageParts = new List<JsonObject>();
            TaskOutcome? final = null;
            foreach (var call in calls)
            {
                var name = call["name"]?.GetValue<string>() ?? "";
                var args = call["args"] as JsonObject ?? new JsonObject();
                var id = call["id"]?.GetValue<string>();
                JsonObject responseJson;

                if (name == "finish_task")
                {
                    var files = args.StrList("changed_files");
                    foreach (var f in files) changedFiles.Add(f);
                    final = new TaskOutcome(args.Bool("success"), args.Str("summary"), args.Str("verification"), changedFiles.ToList());
                    responseJson = new JsonObject { ["ok"] = true };
                }
                else if (name == "ask_user")
                {
                    var q = args.Str("question");
                    run.ReportProgress("❓ Asked you: " + Truncate(q, 160));
                    var answer = await run.AskUserAsync(q, _options.AskUserTimeout).ConfigureAwait(false);
                    responseJson = answer is null
                        ? new JsonObject { ["ok"] = false, ["error"] = "No answer yet (timed out). Make a sensible, reversible choice and note it, or finish with what you have." }
                        : new JsonObject { ["ok"] = true, ["answer"] = answer };
                }
                else
                {
                    var result = await _tools.InvokeAsync(name, args, caller, ct, task.WorkingDirectory, msg => run.ReportProgress(msg)).ConfigureAwait(false);
                    responseJson = result.ToResponseJson();
                    if (name != "report_progress") run.ReportProgress(ActivityLine(name, args, result.Ok, result.Error));
                    var sig = name + "|" + args.ToJsonString();
                    if (!result.Ok && (failures[sig] = failures.GetValueOrDefault(sig) + 1) >= 3)
                        responseJson["note"] = "This exact call has now failed 3 times. Do NOT repeat it: try a different approach, inspect the problem first, " +
                                               "or call finish_task with success=false and an honest explanation.";
                    TrimLargeStrings(responseJson, _options.MaxToolOutputChars);
                    if (result.Ok && name is "write_file" or "edit_file" && responseJson["path"] is JsonValue pv) changedFiles.Add(pv.GetValue<string>());
                    foreach (var img in result.Images)
                        imageParts.Add(new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = img.MimeType, ["data"] = Convert.ToBase64String(img.Data) } });
                    if (result.Images.Count > 0) responseJson["image"] = "attached below";
                }

                var fr = new JsonObject { ["name"] = name, ["response"] = responseJson };
                if (id is not null) fr["id"] = id;
                responseParts.Add(new JsonObject { ["functionResponse"] = fr });
            }
            // Screenshots go right after the function responses in the same user turn.
            foreach (var ip in imageParts) responseParts.Add(ip);
            contents.Add(new JsonObject { ["role"] = "user", ["parts"] = responseParts });
            run.SetCheckpoint($"step {step}; last tools: {string.Join(", ", calls.Select(c => c["name"]?.GetValue<string>()))}");

            if (final is not null)
            {
                Log.Info("worker", $"Task {task.Id} finished (success={final.Success}) after {step} steps, {task.TokensUsed:N0} tokens.");
                return final;
            }
        }
        return new TaskOutcome(false, $"Stopped after the maximum of {_options.MaxSteps()} steps without finishing.", null, changedFiles.ToList(), "max_steps");
    }

    /// <summary>One readable timeline line per worker action, e.g. "✓ Wrote primes.py" / "✗ Ran: pytest — exit code 1".</summary>
    public static string ActivityLine(string tool, JsonObject a, bool ok, string? error)
    {
        static string F(string? p) => string.IsNullOrEmpty(p) ? "" : Path.GetFileName(p.TrimEnd('/', '\\')) is { Length: > 0 } n ? n : p;
        string what = tool switch
        {
            "read_file" => "Read " + F(a.Str("path")),
            "write_file" => "Wrote " + F(a.Str("path")),
            "edit_file" => "Edited " + F(a.Str("path")),
            "list_directory" => "Listed " + F(a.Str("path", ".")),
            "search_files" or "grep" => "Searched for “" + Truncate(a.Str("pattern", a.Str("query")), 40) + "”",
            "create_directory" => "Created folder " + F(a.Str("path")),
            "delete_path" => "Deleted " + F(a.Str("path")),
            "move_path" or "copy_path" => (tool == "move_path" ? "Moved " : "Copied ") + F(a.Str("source", a.Str("path"))),
            "run_terminal" => "Ran: " + Truncate(a.Str("command"), 70),
            "fetch_url" => "Opened " + Truncate(a.Str("url"), 60),
            "look" => "Looked at the screen",
            "mouse" => a.Str("action", "click") switch
            {
                "scroll" => "Scrolled", "click" => "Clicked", "double_click" => "Double-clicked", "right_click" => "Right-clicked",
                "drag" => "Dragged", "move" => "Moved the pointer", var x => "Mouse: " + x,
            },
            "keyboard" => a.Str("action") == "type" ? "Typed text" : "Pressed " + Truncate(a.Str("name", a.Str("keys")), 30),
            "window" => "Window: " + a.Str("action"),
            "app" => "Opened " + Truncate(a.Str("name", a.Str("target")), 40),
            "zip_archive" => "Zipped " + F(a.Str("path", a.Str("source"))),
            _ => tool.Replace('_', ' '),
        };
        return ok ? "✓ " + what : "✗ " + what + (string.IsNullOrWhiteSpace(error) ? "" : " — " + Truncate(error!, 120));
    }

    private static string WorkspaceNote(AgentTask t) =>
        $"\n\nWORKING DIRECTORY: {t.WorkingDirectory ?? "(none)"}\nOS: {Environment.OSVersion.VersionString}\nDate: {DateTimeOffset.Now:yyyy-MM-dd HH:mm}";

    private static string BuildTaskPrompt(AgentTask t)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"TASK {t.Id}: {t.Title}");
        sb.AppendLine();
        sb.AppendLine(t.Instructions);
        if (!string.IsNullOrWhiteSpace(t.Context))
        {
            sb.AppendLine();
            sb.AppendLine("CONTEXT FROM THE CONVERSATION:");
            sb.AppendLine(SecretRedactor.Redact(t.Context));
        }
        if (t.NeedsDesktop) sb.AppendLine("\nThis task needs GUI interaction (desktop tools are available).");
        if (!string.IsNullOrWhiteSpace(t.Checkpoint) || t.Progress.Count > 1)
        {
            sb.AppendLine();
            sb.AppendLine("THIS TASK WAS INTERRUPTED BEFORE. Progress so far (inspect the current state before continuing; don't redo finished work):");
            foreach (var p in t.Progress.TakeLast(15)) sb.Append("- ").AppendLine(p.Message);
            if (t.Checkpoint is not null) sb.AppendLine("Last checkpoint: " + t.Checkpoint);
        }
        return sb.ToString();
    }

    /// <summary>Shrinks old tool outputs and drops old screenshots, keeping the last few turns intact.</summary>
    internal static void Compact(JsonArray contents, int keepLast = 8)
    {
        for (int i = 1; i < contents.Count - keepLast; i++)
        {
            if (contents[i]?["parts"] is not JsonArray parts) continue;
            for (int j = parts.Count - 1; j >= 0; j--)
            {
                var p = parts[j];
                if (p?["inlineData"] is not null && contents[i]?["role"]?.GetValue<string>() == "user")
                {
                    parts[j] = new JsonObject { ["text"] = "[old screenshot removed to save context]" };
                    continue;
                }
                if (p?["functionResponse"]?["response"] is JsonObject resp) TrimLargeStrings(resp, 600);
            }
        }
    }

    internal static void TrimLargeStrings(JsonObject o, int max)
    {
        foreach (var key in o.Select(kv => kv.Key).ToList())
        {
            switch (o[key])
            {
                case JsonValue v when v.TryGetValue<string>(out var s) && s.Length > max:
                    o[key] = s[..(max / 2)] + $"\n[... {s.Length - max} chars omitted ...]\n" + s[^(max / 2)..];
                    break;
                case JsonObject child:
                    TrimLargeStrings(child, max);
                    break;
                case JsonArray arr when arr.Count > 200:
                    while (arr.Count > 200) arr.RemoveAt(arr.Count - 1);
                    arr.Add("[... more items omitted ...]");
                    break;
            }
        }
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
