using System.Text.Json.Nodes;
using Gruby.Core.Agent;
using Gruby.Core.Automation;
using Gruby.Core.Config;
using Gruby.Core.Desktop;
using Gruby.Core.Diagnostics;
using Gruby.Core.Gemini;
using Gruby.Core.Gemini.Live;
using Gruby.Core.Gemini.Cascade;
using Gruby.Core.Memory;
using Gruby.Core.Persona;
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
    public IPcExtras? Extras { get; init; }
    public IVoiceRenderer? SingingVoice { get; init; }
    public ISoundPlayer? SoundPlayer { get; init; }
    /// <summary>Build-time embedded key (optional). The user's own key in the secret store always wins.</summary>
    public Func<string?> EmbeddedApiKey { get; init; } = () => null;
    public Func<ILiveTransport>? LiveTransportFactory { get; init; }
    /// <summary>Bundled offline neural voice (optional): Gruby's voice when the Gemini voice is out of quota or off.</summary>
    public INeuralVoice? NeuralVoice { get; init; }
    /// <summary>Local speech recognition for instant commands ("open Spotify", "next song").</summary>
    public ILocalSpeechRecognizer? LocalSpeech { get; init; }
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
    /// <summary>The user's own tools (JSON files in the custom-tools folder).</summary>
    public CustomToolStore CustomTools { get; private set; } = null!;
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
    /// <summary>Brain models in order (Hydrogen → Flash → Flash-Lite); resting ones are skipped until their quota is back.</summary>
    public ModelLadder BrainLadder { get; }
    /// <summary>The model answering right now (a brain model, or the Live model as the last resort).</summary>
    public string? ActiveBrainModel { get; private set; }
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
            // The hook (ignores Gruby's own injected input) only runs while Gruby drives the desktop; otherwise Windows' idle timer.
            HumanIdle = platform.UserActivity is { } ua
                ? () => ua.Enabled ? DateTimeOffset.Now - ua.LastUserInput : platform.Background?.UserIdleTime() ?? TimeSpan.FromHours(1)
                : null,
        };
        Tools.RegisterAll(FileTools.Create(guard, Backups, () => paths.DefaultWorkspace));
        Tools.Register(TerminalTool.Create(() => paths.DefaultWorkspace, () => Settings.Current.AllowTerminal));
        Tools.Register(WebTools.FetchUrl(_http, () => Settings.Current.AllowNetworkFetch));
        Tools.RegisterAll(MemoryTools.Create(Memory, () => Settings.Current));
        // Subagents are gone: Gruby (Hydrogen) does every job himself, on screen, so the user sees it all.
        Automations = new AutomationManager(Path.Combine(paths.RoamingDir, "automations.json"))
        {
            Foreground = () => platform.Windows?.Foreground() is { } w ? $"{w.Title} | {w.ProcessName}" : null,
            UserIdle = () => platform.Background?.UserIdleTime() ?? TimeSpan.Zero,
        };
        Automations.Fired += OnAutomationFired;
        Tools.Register(AutomationTools.Create(Automations));
        var think = ThinkTool.Create(new ThinkTool.Deps
        {
            Rest = Rest, Model = ResolveSmartModel,
            ChatHistory = () => Brain is null ? null : Memory.BuildChatContext(Brain.ConversationId, 12, 6_000),
            Enabled = () => Settings.Current.ThinkHard,
            MaxSeconds = () => Settings.Current.ThinkMaxSeconds,
        });
        Tools.Register(think);
        Tools.RegisterAll(PowerTools.Create(new PowerTools.Deps
        {
            Desktop = Desktop, Extras = platform.Extras, NotesFile = Path.Combine(paths.RoamingDir, "notes.json"),
            Notify = text => Brain?.Notify(text, NoticeKind.Reminder),
        }));
        Tools.RegisterAll(DesktopTools.Create(Desktop));
        Tools.RegisterAll(HandyTools.Create(new HandyTools.Deps { Desktop = Desktop, Extras = platform.Extras, Http = _http, Settings = () => Settings.Current }));
        CustomTools = new CustomToolStore(Path.Combine(paths.RoamingDir, "custom-tools"));
        try { CustomTools.WriteExample(); } catch (IOException) { }
        Tools.Register(CustomToolsTool.Create(new CustomToolsTool.Deps { Store = CustomTools, Desktop = Desktop, Http = _http, Settings = () => Settings.Current }));
        Tools.Register(DesktopTools.DateTimeTool());
        Tools.Register(Model3DTool.Create(new Model3DTool.Deps { OutputDir = () => Path.Combine(paths.DefaultWorkspace, "3D") }));

        if (platform.UserActivity is not null) platform.UserActivity.UserInput += Lease.OnUserInput;
        KillSwitch.Triggered += () => Permissions.ClearGrants();

        Worker = new WorkerAgent(new RestGenerateClient(Rest), Tools, new WorkerOptions
        {
            Model = () => ResolveWorkerModel(),
            MaxSteps = () => Settings.Current.MaxStepsPerTask,
            ThinkingLevel = () => Settings.Current.WorkerThinkingLevel,
            TokensPerMinute = () => Settings.Current.WorkerTokensPerMinute,
        }, Usage);

        // The conversation engine: Gruby's own cascade around the brain models (Hydrogen first), Gemini Live as the last resort.
        BrainLadder = new ModelLadder(() => Settings.Current.BrainModels);
        Func<ILiveTransport> liveTransport = platform.LiveTransportFactory ?? (() => new WebSocketLiveTransport());
        Func<ILiveTransport> transport = () =>
        {
            var st = Settings.Current;
            if (st.Provider == AiProvider.OpenAI)
            {
                ActiveBrainModel = st.OpenAiLiveModel;
                return new Gruby.Core.OpenAi.OpenAiLiveTransport(new Gruby.Core.OpenAi.OpenAiLiveOptions
                {
                    ApiKey = GetOpenAiKey,
                    LiveModel = () => Settings.Current.OpenAiLiveModel,
                    BrainModel = () => Settings.Current.OpenAiBrainModel,
                    Voice = () => Settings.Current.OpenAiVoice,
                    SpeechEagerness = () => Settings.Current.OpenAiSpeechEagerness,
                    Socket = liveTransport,
                    Report = (kind, text) => Diagnostics[kind] = $"{DateTime.Now:HH:mm:ss} {text}",
                });
            }
            if (st.Brain == BrainMode.Cascade && BrainLadder.Current is { } brainModel)
            {
                ActiveBrainModel = brainModel;
                return new CascadeTransport(new CascadeOptions
                {
                    Backend = new GeminiCascadeBackend(Rest, () => Settings.Current.SpeechModel),
                    Ladder = BrainLadder,
                    Thinking = () => Settings.Current.BrainThinking,
                    VoiceMode = () => Settings.Current.EffectiveVoiceOutput,
                    Language = () => Settings.Current.LanguageCode,
                    LocalVoices = LocalVoices(platform),
                    Notice = text => Brain?.Notify(text, NoticeKind.Info),
                    Report = (kind, text) => Diagnostics[kind] = $"{DateTime.Now:HH:mm:ss} {text}",
                });
            }
            ActiveBrainModel = ResolvedLiveModel ?? st.LiveModel;
            return liveTransport();
        };
        Brain = new GrubyBrain(() => Settings.Current, Tools, Tasks, Memory, Usage, KillSwitch, Lease,
            () => Settings.Current.Provider == AiProvider.OpenAI ? GetOpenAiKey() : GetApiKey(),
            () => ActiveBrainModel ?? ResolvedLiveModel ?? Settings.Current.LiveModel,
            platform.Microphone, platform.Speaker, platform.WakeWord, platform.Input, transport, Ledger,
            SummarizeAsync) { LocalSpeech = platform.LocalSpeech };
        BrainLadder.Switched += (from, to, why) => Brain.Notify(to is null
            ? $"🧠 {from}: {why}. Switching to Gemini Live until it's back."
            : $"🧠 {from}: {why}. {to} takes over.", NoticeKind.Warning);
        Brain.AttachSpeakerEvents();
        Brain.SidePlayer = platform.SoundPlayer;
        Tools.IsAllowed = name => !Settings.Current.DisabledTools.Contains(name);
        Tools.Register(Brain.Missions.CreateTool());
        Desktop.Autopilot = Brain.Autopilot;
        Tools.RegisterAll(DesktopTools.CreateGames(Desktop));
        Tools.RegisterAll(FunTools.Create(new FunTools.Deps
        {
            Speaker = platform.Speaker, Player = platform.SoundPlayer, Voice = platform.SingingVoice, Settings = () => Settings.Current,
            ConversationActive = () => Brain.IsActive,
            TapGrubyVoice = handler => { Brain.ModelAudio += handler; return new Unsubscribe(() => Brain.ModelAudio -= handler); },
            TapTurnDone = handler => { Brain.TurnCompleted += handler; return new Unsubscribe(() => Brain.TurnCompleted -= handler); },
            MuteGruby = on => Brain.MuteVoice = on,
            RecentUserText = () => Brain.RecentUserText,
            TellGruby = ev => Brain.DeliverEvent(ev, wake: false),
            Notify = text => Brain.Notify(text, NoticeKind.Info),
            SongsFolder = () => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic) is { Length: > 0 } music ? music : paths.RoamingDir, "Gruby Songs"),
        }));
        // Hands-on toggled mid-conversation: tell Gruby right away (his instructions were written when the chat started).
        bool handsOn = Settings.Current.HandsOn;
        Settings.Changed += s =>
        {
            if (s.HandsOn == handsOn) return;
            handsOn = s.HandsOn;
            if (Brain.IsActive) Brain.DeliverEvent(GrubyPersona.HandsOnEvent(s.HandsOn), wake: false);
        };
        Tools.Register(new ToolDefinition
        {
            Name = "hands_on",
            Description = "Turn hands-on mode on/off when the user asks (\"do it with your cursor\", \"show me how\", \"do it the cool way\", " +
                          "\"just do it fast\"). On: you work visibly with your own cursor, Windows search and the browser's address bar.",
            Parameters = Schema.Object().Bool("on", "true = hands-on, false = quick mode.", required: true).Build(),
            Audience = ToolAudience.Live,
            BaseRisk = RiskLevel.Safe,
            Handler = (a, _) =>
            {
                bool on = a.Bool("on");
                handsOn = on; // the result below already tells him; no extra event
                Settings.Update(x => x.HandsOn = on);
                return Task.FromResult(ToolResult.Success(GrubyPersona.HandsOnEvent(on)));
            },
        });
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
    public AutomationManager Automations { get; }

    private void OnAutomationFired(Automation.Automation a)
    {
        var text = a.Action.Text ?? "";
        switch (a.Action.Kind)
        {
            case AutomationActionKind.Say:
                Brain.Notify($"⏰ {a.Name}: {text}", NoticeKind.Reminder);
                if (Brain.IsActive)
                    Brain.DeliverEvent($"[GRUBY SYSTEM EVENT] Automation “{a.Name}” ({a.TriggerText}) fired. Tell the user, in your own words: {text}", wake: false);
                break;
            case AutomationActionKind.Wake:
                Brain.DeliverEvent($"[GRUBY SYSTEM EVENT] Automation “{a.Name}” ({a.TriggerText}) woke you. Do this now: {text}", wake: true);
                break;
            case AutomationActionKind.Subagent: // "do": Gruby does the job himself (subagents were removed)
                Brain.Notify($"⏰ {a.Name}: on it", NoticeKind.Info);
                Brain.DeliverEvent($"[GRUBY SYSTEM EVENT] Automation “{a.Name}” ({a.TriggerText}) fired, not a live request. Do this job now, " +
                    $"quietly and fully, verify it, then tell the user in one or two sentences what you did: {text}", wake: true);
                break;
            case AutomationActionKind.Open:
                var target = Environment.ExpandEnvironmentVariables(a.Action.Target ?? "");
                _ = Task.Run(async () =>
                {
                    bool ok = Platform.Apps?.OpenWithDefault(target) == true;
                    if (!ok && Platform.Apps is not null) ok = (await Platform.Apps.LaunchAsync(target, null, CancellationToken.None)).ok;
                    if (!ok) Brain.Notify($"⏰ {a.Name}: couldn't open {target}", NoticeKind.Warning);
                });
                break;
        }
    }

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
    /// <param name="windowsStartup">Gruby was launched in the background by Windows autostart.</param>
    public void Start(bool windowsStartup = false)
    {
        Brain.StartBackground();
        Automations.Start();
        _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(8)); Automations.OnGrubyStarted(windowsStartup); });
        _ = DetectModelsAsync();
    }

    public async Task DetectModelsAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(GetApiKey())) { ModelDetectionError = "No API key."; return; }
        try
        {
            AvailableModels = await Rest.ListModelsAsync(ct);
            ResolvedLiveModel = ModelCatalog.PickLiveModel(AvailableModels, Settings.Current.LiveModel) ?? Settings.Current.LiveModel;
            ResolvedWorkerModel = PickWorker(Settings.Current.WorkerModel);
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

    private string? _warnedModel;

    public string ResolveWorkerModel()
    {
        var want = Settings.Current.WorkerModel;
        if (want == "auto") return ResolvedWorkerModel ?? FallbackWorkerModel;
        return AvailableModels.Count > 0 ? PickWorker(want) : want;
    }

    /// <summary>"auto" = newest Flash-Lite; anything else is matched against the models this key lists (falls back to Flash-Lite if nothing matches).</summary>
    private string PickWorker(string want)
    {
        var flashLite = ModelCatalog.PickNewestFlashLite(AvailableModels) ?? FallbackWorkerModel;
        if (want == "auto" || AvailableModels.Count == 0) return want == "auto" ? flashLite : want;
        var m = ModelCatalog.Match(AvailableModels, want);
        if (m is null && _warnedModel != want)
        {
            _warnedModel = want;
            Log.Warn("models", $"No model matching “{want}” is available to this key; subagents use {flashLite}.");
        }
        return m ?? flashLite;
    }

    /// <summary>Model for hard questions (think tool): "auto" = newest Flash this key lists; else matched by name; else Flash-Lite.</summary>
    public string ResolveSmartModel()
    {
        var want = Settings.Current.SmartModel;
        if (AvailableModels.Count == 0) return want == "auto" ? FallbackWorkerModel : want;
        if (want != "auto" && ModelCatalog.Match(AvailableModels, want) is { } m) return m;
        return ModelCatalog.PickSmart(AvailableModels) ?? ResolveWorkerModel();
    }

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

    public const string OpenAiKeySecretName = "openai_api_key";

    /// <summary>The user's own OpenAI key (DPAPI-encrypted), else OPENAI_API_KEY. Never embedded in a build.</summary>
    public string? GetOpenAiKey()
    {
        var user = Platform.SecretStore.Get(OpenAiKeySecretName);
        if (!string.IsNullOrWhiteSpace(user)) return user.Trim();
        var env = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
    }

    public void SetUserOpenAiKey(string? key) =>
        Platform.SecretStore.Set(OpenAiKeySecretName, string.IsNullOrWhiteSpace(key) ? null : key.Trim());

    public void SetUserApiKey(string? key) => Platform.SecretStore.Set(ApiKeySecretName, string.IsNullOrWhiteSpace(key) ? null : key.Trim());

    /// <summary>Validates a key by listing models (cheap, no generation quota used).</summary>
    /// <summary>Checks an OpenAI key with the free model list (no tokens used) and says whether the chosen models are on it.</summary>
    public async Task<(bool ok, string message)> ValidateOpenAiKeyAsync(string key, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.openai.com/v1/models");
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key.Trim());
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if ((int)resp.StatusCode is 401 or 403) return (false, "OpenAI says this key isn't valid (or has no access).");
            if (!resp.IsSuccessStatusCode) return (false, $"OpenAI answered {(int)resp.StatusCode}. Try again in a moment.");
            var ids = (JsonNode.Parse(body)?["data"] as JsonArray)?.Select(m => m?["id"]?.GetValue<string>()).OfType<string>().ToHashSet()
                      ?? new HashSet<string>();
            var st = Settings.Current;
            var missing = new[] { st.OpenAiLiveModel, st.OpenAiBrainModel }.Where(m => !ids.Contains(m)).ToList();
            return (true, missing.Count == 0
                ? $"Key works ✓ · {st.OpenAiLiveModel} and {st.OpenAiBrainModel} are available."
                : $"Key works ✓, but this key doesn't list: {string.Join(", ", missing)}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            return (false, "Couldn't reach OpenAI: " + ex.Message);
        }
    }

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

    /// <summary>Offline voices, best first: the bundled neural voice (if installed), then the Windows voice.</summary>
    private static IReadOnlyList<LocalVoice> LocalVoices(PlatformServices platform)
    {
        var list = new List<LocalVoice>();
        if (platform.NeuralVoice is { } neural) list.Add(new LocalVoice("offline neural voice", (text, ct) => neural.SpeakAsync(text, ct)));
        if (platform.SingingVoice is { } win)
            list.Add(new LocalVoice("Windows voice", (text, ct) => Task.Run(() => win.Render(text) is { Length: > 0 } f ? Gruby.Core.Audio.Pcm.FloatToPcm16(f) : null, ct)));
        return list;
    }

    /// <summary>Latest diagnostics by kind ("turn": how the last turn ended; "voice": why the voice last changed).</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, string> Diagnostics { get; } = new();

    public async ValueTask DisposeAsync()
    {
        ScreenWatcher.Dispose();
        try { await Brain.DisposeAsync(); } catch { }
        Tasks.Dispose();
        Database.Dispose();
        _http.Dispose();
    }
}

internal sealed class Unsubscribe(Action undo) : IDisposable
{
    private Action? _undo = undo;
    public void Dispose() => Interlocked.Exchange(ref _undo, null)?.Invoke();
}
