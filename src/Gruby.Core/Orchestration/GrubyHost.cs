using System.Text.Json.Nodes;
using Gruby.Core.Agent;
using Gruby.Core.Config;
using Gruby.Core.Desktop;
using Gruby.Core.Diagnostics;
using Gruby.Core.Gemini;
using Gruby.Core.Gemini.Live;
using Gruby.Core.Memory;
using Gruby.Core.Platform;
using Gruby.Core.Security;
using Gruby.Core.Storage;
using Gruby.Core.Tasks;
using Gruby.Core.Tools;
using Gruby.Core.Tools.BuiltIn;

namespace Gruby.Core.Orchestration;

/// <summary>Platform services supplied by the host application (all optional for headless use).</summary>
public sealed class PlatformServices
{
    public ISecretStore SecretStore { get; init; } = new NullPlatform.NullSecretStore();
    public IConfirmationBroker ConfirmationBroker { get; init; } = new DenyAllConfirmationBroker();
    public IAudioInput? Microphone { get; init; }
    public IAudioOutput? Speaker { get; init; }
    public IWakeWordDetector? WakeWord { get; init; }
    public IScreenCapture? Screen { get; init; }
    public IInputController? Input { get; init; }
    public IWindowManager? Windows { get; init; }
    public IAppLauncher? Apps { get; init; }
    public ISystemControl? System { get; init; }
    public IUiAutomation? Uia { get; init; }
    public IBackgroundInput? Background { get; init; }
    public IUserActivityMonitor? UserActivity { get; init; }
    public IClipboard? Clipboard { get; init; }
    public IAgentCursor? Cursor { get; init; }
    /// <summary>Build-time embedded key (optional). The user's own key in the secret store always wins.</summary>
    public Func<string?> EmbeddedApiKey { get; init; } = () => null;
    public Func<ILiveTransport>? LiveTransportFactory { get; init; }
    public HttpMessageHandler? HttpHandler { get; init; }
}

public enum ApiKeySource { None, UserSettings, Environment, Embedded }

/// <summary>Builds and owns every Gruby service. One per process.</summary>
public sealed class GrubyHost : IAsyncDisposable
{
    public const string ApiKeySecretName = "gemini_api_key";
    /// <summary>Verified available on 2026-12-16 via models.list; used when auto-detection can't run.</summary>
    public const string FallbackWorkerModel = "gemini-3.5-flash-lite";

    public AppPaths Paths { get; }
    public SettingsStore Settings { get; }
    public GrubyDatabase Database { get; }
    public MemoryStore Memory { get; }
    public TaskManager Tasks { get; }
    public UsageTracker Usage { get; } = new();
    public KillSwitch KillSwitch { get; } = new();
    public NetworkLedger Ledger { get; } = new();
    public DesktopLease Lease { get; } = new();
    public PermissionEngine Permissions { get; }
    public ToolRegistry Tools { get; }
    public GeminiRestClient Rest { get; }
    public WorkerAgent Worker { get; }
    public GrubyBrain Brain { get; }
    public DesktopContext Desktop { get; }
    public BackupManager Backups { get; }
    public PlatformServices Platform { get; }

    public string? ResolvedWorkerModel { get; private set; }
    public string? ResolvedLiveModel { get; private set; }
    public IReadOnlyList<ModelInfo> AvailableModels { get; private set; } = Array.Empty<ModelInfo>();
    public string? ModelDetectionError { get; private set; }
    private readonly HttpClient _http;

    public GrubyHost(AppPaths paths, PlatformServices platform)
    {
        Paths = paths;
        Platform = platform;
        paths.EnsureCreated();
        Log.UseFile(paths.LogFile);
        Settings = new SettingsStore(paths.SettingsFile);
        if (Settings.Current.WorkspaceRoots.Count == 0)
            Settings.Update(s => s.WorkspaceRoots.Add(paths.DefaultWorkspace));

        Database = new GrubyDatabase(paths.DatabaseFile);
        Memory = new MemoryStore(Database);
        Tasks = new TaskManager(Database, () => Settings.Current.MaxConcurrentTasks);
        LoadUsage();
        Usage.Persist = (day, u) => Database.Exec(
            "INSERT INTO usage_daily(day, model, json) VALUES ($d,$m,$j) ON CONFLICT(day, model) DO UPDATE SET json=$j",
            ("$d", day.ToString("yyyy-MM-dd")), ("$m", u.Model), ("$j", System.Text.Json.JsonSerializer.Serialize(u, UsageJson)));

        _http = platform.HttpHandler is null ? new HttpClient() : new HttpClient(platform.HttpHandler);
        _http.Timeout = TimeSpan.FromMinutes(5);
        Rest = new GeminiRestClient(_http, GetApiKey, Usage, Ledger);

        Permissions = new PermissionEngine(() => Settings.Current, platform.ConfirmationBroker);
        Tools = new ToolRegistry(Permissions, KillSwitch);
        Tools.Audited += e => Database.Exec(
            "INSERT INTO tool_audit(ts, caller, tool, args, ok, error, duration_ms) VALUES ($t,$c,$n,$a,$o,$e,$d)",
            ("$t", e.Time.ToString("o")), ("$c", e.Caller), ("$n", e.Tool), ("$a", e.ArgsSummary), ("$o", e.Ok ? 1 : 0), ("$e", e.Error), ("$d", e.DurationMs));

        Backups = new BackupManager(paths.BackupDir);
        var guard = new PathGuard(() => Settings.Current.WorkspaceRoots);
        Desktop = new DesktopContext
        {
            Screen = platform.Screen, Input = platform.Input, Windows = platform.Windows, Apps = platform.Apps,
            System = platform.System, Uia = platform.Uia, Background = platform.Background, Clipboard = platform.Clipboard, Cursor = platform.Cursor, Lease = Lease, Settings = () => Settings.Current, Ledger = Ledger,
        };
        Tools.RegisterAll(FileTools.Create(guard, Backups, () => paths.DefaultWorkspace));
        Tools.Register(TerminalTool.Create(() => paths.DefaultWorkspace, () => Settings.Current.AllowTerminal));
        Tools.Register(WebTools.FetchUrl(_http, () => Settings.Current.AllowNetworkFetch));
        Tools.RegisterAll(MemoryTools.Create(Memory, () => Settings.Current));
        Tools.RegisterAll(TaskTools.Create(Tasks, () => Settings.Current, () => paths.DefaultWorkspace));
        Tools.RegisterAll(DesktopTools.Create(Desktop));
        Tools.Register(DesktopTools.DateTimeTool());
        Tools.RegisterAll(WorkerAgent.ControlTools());

        if (platform.UserActivity is not null) platform.UserActivity.UserInput += Lease.OnUserInput;
        KillSwitch.Triggered += () => Permissions.ClearGrants();

        Worker = new WorkerAgent(new RestGenerateClient(Rest), Tools, new WorkerOptions
        {
            Model = () => ResolveWorkerModel(),
            MaxSteps = () => Settings.Current.MaxStepsPerTask,
            ThinkingLevel = () => Settings.Current.WorkerThinkingLevel,
            TokensPerMinute = () => Settings.Current.WorkerTokensPerMinute,
        }, Usage);

        Brain = new GrubyBrain(() => Settings.Current, Tools, Tasks, Memory, Usage, KillSwitch, Lease, GetApiKey,
            () => ResolvedLiveModel ?? Settings.Current.LiveModel,
            platform.Microphone, platform.Speaker, platform.WakeWord, platform.Input, platform.LiveTransportFactory, Ledger,
            SummarizeAsync);
        Brain.AttachSpeakerEvents();
        Tools.Register(new ToolDefinition
        {
            Name = "stop_listening",
            Description = "User asked you to stop listening / go to sleep. Say a very short goodbye; you'll stop after it and wait for \"Hey Gruby\".",
            Audience = ToolAudience.Live,
            Handler = (a, ctx) => { Brain.StopListeningAfterReply(); return Task.FromResult(ToolResult.Success("ok")); },
        });
        Tools.Register(new ToolDefinition
        {
            Name = "watch_screen",
            Description = "Turn live screen video on/off (user asked you to watch / stop watching their screen). on=true|false.",
            Audience = ToolAudience.Live,
            Parameters = Schema.Object().Bool("on", "true to start watching, false to stop", required: true).Build(),
            Handler = (a, ctx) =>
            {
                bool on = a.Bool("on", true);
                if (on && !Settings.Current.ScreenObservationEnabled) return Task.FromResult(ToolResult.Fail("Screen viewing is turned off in Gruby's settings."));
                Settings.Update(x => x.ScreenVideo = on);
                return Task.FromResult(ToolResult.Success(on ? "watching (frames arrive in your video feed)" : "stopped watching"));
            },
        });
        ScreenWatcher = new ScreenWatcher(Brain, Desktop, () => Settings.Current);
    }

    public ScreenWatcher ScreenWatcher { get; }

    private static readonly System.Text.Json.JsonSerializerOptions UsageJson = new() { IncludeFields = true };

    private void LoadUsage()
    {
        var today = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd");
        foreach (var json in Database.Query("SELECT json FROM usage_daily WHERE day=$d", r => r.GetString(0), ("$d", today)))
        {
            try
            {
                var u = System.Text.Json.JsonSerializer.Deserialize<ModelUsage>(json, UsageJson);
                if (u is not null) Usage.Seed(u);
            }
            catch { }
        }
    }

    /// <summary>Start background services. Model detection runs asynchronously.</summary>
    public void Start()
    {
        Tasks.Start(ctx => Worker.RunAsync(ctx));
        Brain.StartBackground();
        _ = DetectModelsAsync();
    }

    public async Task DetectModelsAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(GetApiKey())) { ModelDetectionError = "No API key."; return; }
        try
        {
            AvailableModels = await Rest.ListModelsAsync(ct);
            ResolvedLiveModel = ModelCatalog.PickLiveModel(AvailableModels, Settings.Current.LiveModel) ?? Settings.Current.LiveModel;
            ResolvedWorkerModel = Settings.Current.WorkerModel == "auto"
                ? ModelCatalog.PickNewestFlashLite(AvailableModels) ?? FallbackWorkerModel
                : Settings.Current.WorkerModel;
            ModelDetectionError = null;
            if (ResolvedLiveModel != Settings.Current.LiveModel)
                Log.Warn("models", $"Configured live model {Settings.Current.LiveModel} not available; using {ResolvedLiveModel}.");
            Log.Info("models", $"Live model: {ResolvedLiveModel}; worker model: {ResolvedWorkerModel} ({AvailableModels.Count} models visible to this key)");
        }
        catch (Exception ex)
        {
            ModelDetectionError = ex.Message;
            Log.Warn("models", "Model detection failed: " + ex.Message);
        }
    }

    public string ResolveWorkerModel() =>
        Settings.Current.WorkerModel != "auto" ? Settings.Current.WorkerModel : ResolvedWorkerModel ?? FallbackWorkerModel;

    public string ResolveUtilityModel() =>
        Settings.Current.UtilityModel != "auto" ? Settings.Current.UtilityModel : ResolveWorkerModel();

    // --------------------------------------------------------------------- API key

    public string? GetApiKey() => GetApiKeyWithSource().key;

    public (string? key, ApiKeySource source) GetApiKeyWithSource()
    {
        var user = Platform.SecretStore.Get(ApiKeySecretName);
        if (!string.IsNullOrWhiteSpace(user)) return (user.Trim(), ApiKeySource.UserSettings);
        var env = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        if (!string.IsNullOrWhiteSpace(env)) return (env.Trim(), ApiKeySource.Environment);
        var embedded = Platform.EmbeddedApiKey();
        if (!string.IsNullOrWhiteSpace(embedded)) return (embedded.Trim(), ApiKeySource.Embedded);
        return (null, ApiKeySource.None);
    }

    public void SetUserApiKey(string? key) => Platform.SecretStore.Set(ApiKeySecretName, string.IsNullOrWhiteSpace(key) ? null : key.Trim());

    /// <summary>Validates a key by listing models (cheap, no generation quota used).</summary>
    public async Task<(bool ok, string message)> ValidateKeyAsync(string key, CancellationToken ct)
    {
        var probe = new GeminiRestClient(_http, () => key);
        try
        {
            var models = await probe.ListModelsAsync(ct);
            var live = ModelCatalog.PickLiveModel(models, Settings.Current.LiveModel);
            var worker = ModelCatalog.PickNewestFlashLite(models);
            if (live is null) return (false, "Key works, but no Live (bidiGenerateContent) model is available to it.");
            return (true, $"Key works. Live model: {live}. Worker model: {worker ?? "none found"}.");
        }
        catch (GeminiApiException ex) { return (false, ex.IsAuthError ? "The key was rejected: " + ex.Message : ex.Message); }
        catch (Exception ex) { return (false, "Couldn't reach Google: " + ex.Message); }
    }

    private async Task<string?> SummarizeAsync(string instruction, string text)
    {
        var req = new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = instruction }) },
            ["contents"] = new JsonArray(GeminiRestClient.UserText(text)),
            ["generationConfig"] = new JsonObject { ["maxOutputTokens"] = 300 },
        };
        var resp = await Rest.GenerateContentAsync(ResolveUtilityModel(), req, CancellationToken.None, maxAttempts: 2);
        return GeminiRestClient.ExtractText(resp);
    }

    public async ValueTask DisposeAsync()
    {
        ScreenWatcher.Dispose();
        try { await Brain.DisposeAsync(); } catch { }
        Tasks.Dispose();
        Database.Dispose();
        _http.Dispose();
    }
}
