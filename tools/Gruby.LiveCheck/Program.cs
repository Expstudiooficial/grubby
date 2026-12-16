using System.Diagnostics;
using System.Text.Json.Nodes;
using Gruby.Core.Config;
using Gruby.Core.Diagnostics;
using Gruby.Core.Gemini;
using Gruby.Core.Orchestration;
using Gruby.Core.Platform;
using Gruby.Core.Security;
using Gruby.Core.Tasks;
using Gruby.Core.Tools;

// Gruby LiveCheck: end-to-end verification against the REAL Gemini API (no mocks).
// Usage: GEMINI_API_KEY=... dotnet run -- [all|models|live-tool|memory|screen|chat|delegate|worker-image]
// Runs headless: audio output is counted, not played; the "screen" is a fixture image.

var key = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
if (string.IsNullOrWhiteSpace(key)) { Console.Error.WriteLine("Set GEMINI_API_KEY."); return 2; }
var which = args.Length > 0 ? args[0] : "all";
var root = Path.Combine(Path.GetTempPath(), "gruby-livecheck-" + DateTime.Now.ToString("yyyyMMddHHmmss"));
Log.MinimumLevel = LogLevel.Info;
Log.EntryWritten += e => { if (e.Level >= LogLevel.Warn || e.Category is "tools" or "worker" or "models" or "tasks") Console.WriteLine($"   · [{e.Category}] {e.Message}"); };

var paths = new AppPaths(root);
var fakeScreen = new FixtureScreen(Path.Combine(AppContext.BaseDirectory, "fixtures", "fake_screen.jpg"));
await using var host = new GrubyHost(paths, new PlatformServices
{
    ConfirmationBroker = new AutoApproveConfirmationBroker(),
    Screen = fakeScreen,
});
host.Settings.Update(s => { s.SummarizeSessions = true; s.AnnounceTaskCompletion = true; });
host.Start();
await host.DetectModelsAsync();

var results = new List<(string name, bool ok, string detail)>();
void Report(string name, bool ok, string detail) { results.Add((name, ok, detail)); Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}: {detail}"); }

var brain = host.Brain;
var grubySaid = new System.Text.StringBuilder();
var turnDone = new SemaphoreSlim(0);
brain.GrubyTranscript += t => { lock (grubySaid) { grubySaid.Clear(); grubySaid.Append(t); } };
brain.TurnCompleted += () => turnDone.Release();
brain.NoticeRaised += n => Console.WriteLine($"   ! notice {n.Kind}: {n.Message}");

async Task<string> Say(string text, int timeoutSec = 60)
{
    while (turnDone.CurrentCount > 0) turnDone.Wait(0);
    lock (grubySaid) grubySaid.Clear();
    Console.WriteLine($"\n>> USER: {text}");
    await brain.SendTextAsync(text);
    var ok = await turnDone.WaitAsync(TimeSpan.FromSeconds(timeoutSec));
    // tool calls produce more than one turn sometimes; wait for trailing speech
    for (int i = 0; i < 6; i++)
    {
        var more = await turnDone.WaitAsync(TimeSpan.FromSeconds(4));
        if (!more) break;
    }
    string said;
    lock (grubySaid) said = grubySaid.ToString();
    Console.WriteLine($"<< GRUBY: {said}{(ok ? "" : "  [timed out]")}");
    return said;
}

try
{
    if (which is "all" or "models")
    {
        Report("models.detect", host.ResolvedLiveModel is not null && host.ResolvedWorkerModel is not null,
            $"live={host.ResolvedLiveModel} worker={host.ResolvedWorkerModel} ({host.AvailableModels.Count} visible)");
    }

    if (which is "all" or "live-tool")
    {
        var sw = Stopwatch.StartNew();
        var said = await Say("Hey Gruby, what's the exact date and time right now? Use your tool.");
        var audit = host.Tools.AuditLog();
        Report("live.tool_call", audit.Any(a => a.Tool == "get_datetime" && a.Ok) && said.Length > 0,
            $"get_datetime called={audit.Any(a => a.Tool == "get_datetime")}; spoke {said.Length} chars in {sw.ElapsedMilliseconds} ms");
        var first = Metrics.Summaries().FirstOrDefault(m => m.Name == "first_audio_after_user_turn_ms");
        if (first is not null) Console.WriteLine($"   first audio after user turn: {first.LastMs:0} ms");
    }

    if (which is "all" or "memory")
    {
        await Say("Remember this for later: my favourite code editor is Neovim and I hate light themes.");
        var mems = host.Memory.All();
        Report("live.remember", mems.Any(m => m.Content.Contains("Neovim", StringComparison.OrdinalIgnoreCase)),
            "stored: " + string.Join(" | ", mems.Select(m => m.Content)));
        var said = await Say("Quick check, which editor do I like?");
        Report("live.recall_in_session", said.Contains("Neovim", StringComparison.OrdinalIgnoreCase) || said.Contains("Neo vim", StringComparison.OrdinalIgnoreCase), said);
    }

    if (which is "all" or "screen")
    {
        var said = await Say("Take a look at my screen. What's the window title and what does the green button say?");
        bool sawIt = said.Contains("shopping", StringComparison.OrdinalIgnoreCase) && said.Contains("save", StringComparison.OrdinalIgnoreCase);
        Report("live.look", sawIt && host.Tools.AuditLog().Any(a => a.Tool == "look" && a.Ok), said);
    }

    if (which is "video")
    {
        // Screen "video": frames pushed via realtimeInput.video, no tool call.
        await brain.ActivateAsync("test: video");
        var jpeg = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "fake_screen.jpg"));
        for (int i = 0; i < 2; i++) { Console.WriteLine($"   video frame sent: {await brain.SendVideoFrameAsync(jpeg)}"); await Task.Delay(700); }
        var before = host.Tools.AuditLog().Count;
        var said = await Say("Don't use any tools. From the live screen video you're receiving, what's the window title and what does the green button say?");
        bool sawIt = said.Contains("shopping", StringComparison.OrdinalIgnoreCase) && said.Contains("save", StringComparison.OrdinalIgnoreCase);
        var toolsUsed = host.Tools.AuditLog().Skip(before).Select(a => a.Tool).ToList();
        Report("live.video_frames", sawIt && toolsUsed.Count == 0, $"{said} | tools used: {string.Join(",", toolsUsed)}; turn cost {host.Usage.LastLivePromptTokens(host.ResolvedLiveModel ?? ""):N0} tokens");
        await brain.DeactivateAsync("test: end video");
    }

    if (which is "ambient")
    {
        // Proactive: no user speech; Gruby gets a frame + ambient nudge and may chime in (or stay silent).
        await brain.ActivateAsync("test: ambient");
        await Task.Delay(1500);
        var jpeg = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "fake_screen.jpg"));
        for (int round = 1; round <= 2; round++)
        {
            while (turnDone.CurrentCount > 0) turnDone.Wait(0);
            lock (grubySaid) grubySaid.Clear();
            await brain.SendVideoFrameAsync(jpeg);
            var sent = await brain.SendAmbientAsync(Gruby.Core.Orchestration.ScreenWatcher.AmbientNudge);
            await turnDone.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(2500);
            string said; lock (grubySaid) said = grubySaid.ToString();
            Console.WriteLine($"   ambient round {round}: sent={sent} said=\"{said}\" tokens={host.Usage.LastLivePromptTokens(host.ResolvedLiveModel ?? ""):N0}");
            if (round == 1) Report("live.ambient_chime_in", sent, said.Length == 0 ? "(stayed silent)" : said);
            await Task.Delay(26000); // let QuietFor build up again
        }
        var r = await Say("hey can you fix this bug real quick");
        Report("live.persona_roast", r.Length > 0, r);
        await brain.DeactivateAsync("test: end ambient");
    }

    if (which is "all" or "chat")
    {
        // One continuous chat across activations: (a) fresh session rebuilt from the rolling summary,
        // (b) session resumption. Also records what each turn costs in input tokens.
        var live = host.ResolvedLiveModel ?? host.Settings.Current.LiveModel;
        var chatId = host.Brain.ConversationId;
        await Say("Quick thing to keep in mind: my cat is called Pixel and this weekend I'm repainting the hallway sage green. Just say got it.");
        Console.WriteLine($"   input tokens last minute after turn: {host.Usage.InputTokensLastMinute(live):N0} (last turn {host.Usage.LastLivePromptTokens(live):N0})");
        await brain.DeactivateAsync("test: end conversation 1");
        // wait for the rolling summary (Flash-Lite)
        for (int i = 0; i < 30 && string.IsNullOrWhiteSpace(host.Memory.GetChat(chatId)?.Summary); i++) await Task.Delay(1000);
        var chat = host.Memory.GetChat(chatId);
        Report("chat.summary", !string.IsNullOrWhiteSpace(chat?.Summary), $"\"{chat?.Summary}\"");

        // (a) force a brand-new Live session (no resume handle): continuity must come from the summary.
        await brain.SwitchChatAsync(chatId);
        var said = await Say("Hey Gruby, remind me: what's my cat's name and what colour am I painting the hallway?");
        Report("chat.continuity_fresh_session", said.Contains("Pixel", StringComparison.OrdinalIgnoreCase) && said.Contains("green", StringComparison.OrdinalIgnoreCase),
            $"answer mentions Pixel+green; first turn cost {host.Usage.LastLivePromptTokens(live):N0} input tokens");
        await Say("And I just decided to use a matte finish. Got it?");
        await brain.DeactivateAsync("test: end conversation 2");

        // (b) quick re-activation (tries resumption; falls back to summary + recent turns if the server still holds the old socket).
        said = await Say("Hey Gruby, which finish did I pick?");
        Report("chat.continuity_quick_reactivation", said.Contains("matte", StringComparison.OrdinalIgnoreCase),
            $"answer mentions matte; turn cost {host.Usage.LastLivePromptTokens(live):N0} input tokens");
        Console.WriteLine($"   chat lines stored: {host.Memory.GetChat(chatId)?.Lines}; TPM window now {host.Usage.InputTokensLastMinute(live):N0}");
        await brain.DeactivateAsync("test: end conversation 3");
    }

    if (which is "all" or "delegate")
    {
        var said = await Say(
            "Delegate this to your worker: in my workspace create a folder named primes, write a Python script primes.py that prints the " +
            "first 15 prime numbers comma-separated, write a test_primes.py using plain asserts, and run both to verify. " +
            "Then keep chatting with me.", 60);
        var task = host.Tasks.List().FirstOrDefault();
        Report("live.delegate_task", task is not null, task is null ? "no task created" : $"task {task.Id} '{task.Title}' status {task.Status}");
        if (task is not null)
        {
            var chat = await Say("While that runs: tell me a one-sentence joke about compilers.");
            Report("live.chat_during_task", chat.Length > 0, chat);
            var sw = Stopwatch.StartNew();
            AgentTask? t = null;
            while (sw.Elapsed < TimeSpan.FromMinutes(6))
            {
                t = host.Tasks.Get(task.Id);
                if (t is not null && t.IsTerminal) break;
                await Task.Delay(1000);
            }
            Console.WriteLine($"   task {t?.Id} -> {t?.Status} in {sw.Elapsed.TotalSeconds:0}s, steps {t?.Steps}, tokens {t?.TokensUsed:N0}");
            foreach (var p in t?.Progress ?? new()) Console.WriteLine($"     - {p.Message}");
            var script = Path.Combine(paths.DefaultWorkspace, "primes", "primes.py");
            string? output = null;
            if (File.Exists(script))
            {
                var r = await Gruby.Core.Tools.BuiltIn.TerminalTool.RunAsync($"python3 \"{script}\"", "bash", paths.DefaultWorkspace, TimeSpan.FromSeconds(20), CancellationToken.None);
                output = r.Output.Trim();
            }
            const string expected = "2, 3, 5, 7, 11, 13, 17, 19, 23, 29, 31, 37, 41, 43, 47";
            bool correct = output is not null && output.Replace(" ", "") == expected.Replace(" ", "");
            Report("worker.primes_task", t?.Status == AgentTaskStatus.Completed && correct,
                $"status={t?.Status}; independently re-ran script output='{output}'; summary={t?.ResultSummary}; verification={t?.Verification}");
            // Gruby should now narrate the system event
            var announced = await turnDone.WaitAsync(TimeSpan.FromSeconds(30));
            string ann; lock (grubySaid) ann = grubySaid.ToString();
            Report("live.task_completion_announced", announced && ann.Length > 0, ann);
        }
    }

    if (which is "all" or "worker-image")
    {
        var t = host.Tasks.Create("Read the screen", "Use the look tool to look at the screen. Then call finish_task with success=true and a summary " +
            "that states the exact window title text and the label on the green button.", workingDirectory: paths.DefaultWorkspace);
        var sw = Stopwatch.StartNew();
        AgentTask? r = null;
        while (sw.Elapsed < TimeSpan.FromMinutes(3)) { r = host.Tasks.Get(t.Id); if (r!.IsTerminal) break; await Task.Delay(500); }
        var s = r?.ResultSummary ?? "";
        Report("worker.multimodal_tool_image", r?.Status == AgentTaskStatus.Completed && s.Contains("shopping", StringComparison.OrdinalIgnoreCase) &&
            s.Contains("SAVE", StringComparison.OrdinalIgnoreCase), $"{r?.Status}: {s}");
    }

    await brain.DeactivateAsync("livecheck done");
    await Task.Delay(TimeSpan.FromSeconds(8)); // allow episode summary
    var eps = host.Memory.RecentEpisodes(1);
    if (which == "all") Report("memory.episode_summary", eps.Count > 0, eps.FirstOrDefault()?.Title + " | " + eps.FirstOrDefault()?.Summary);
}
catch (Exception ex)
{
    Report("exception", false, ex.ToString());
}

Console.WriteLine("\n==== METRICS (measured) ====");
foreach (var m in Metrics.Summaries()) Console.WriteLine($"{m.Name}: n={m.Count} last={m.LastMs:0} mean={m.MeanMs:0} p50={m.P50Ms:0} p95={m.P95Ms:0} ms");
Console.WriteLine("==== USAGE (provider-reported) ====");
foreach (var u in host.Usage.Snapshot()) Console.WriteLine($"{u.Model}: requests={u.Requests} prompt={u.PromptTokens} response={u.ResponseTokens} total={u.TotalTokens} 429s={u.RateLimitErrors}");
Console.WriteLine("==== NETWORK LEDGER ====");
foreach (var (k, v) in host.Ledger.Snapshot()) Console.WriteLine($"{k}: {v.count} msgs, {v.bytes:N0} bytes");
Console.WriteLine($"\n{results.Count(r => r.ok)}/{results.Count} checks passed. Data dir: {root}");
return results.All(r => r.ok) ? 0 : 1;

/// <summary>A fake screen backed by a fixture JPEG, so screen understanding can be verified headlessly.</summary>
sealed class FixtureScreen : IScreenCapture
{
    private readonly byte[] _jpeg;
    public FixtureScreen(string path) => _jpeg = File.ReadAllBytes(path);
    public IReadOnlyList<MonitorInfo> Monitors() => new[] { new MonitorInfo(0, "FIXTURE", new ScreenRect(0, 0, 800, 450), new ScreenRect(0, 0, 800, 450), true, 1.0) };
    public CapturedImage Capture(CaptureTarget target, int monitorIndex, ScreenRect? region, int maxWidth, int jpegQuality, IReadOnlyList<ScreenRect> redactions)
        => new(_jpeg, 800, 450, new ScreenRect(0, 0, 800, 450), "fixture screen 800x450");
    public byte[] Thumbnail(ScreenRect rect, int width, int height) => new byte[width * height];
    public Task<string?> RecognizeTextAsync(ScreenRect rect, CancellationToken ct) => Task.FromResult<string?>(null);
}
