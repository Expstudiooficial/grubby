using System.Text.Json;
using System.Text.Json.Serialization;
using Gruby.Core.Diagnostics;
using Gruby.Core.Security;

namespace Gruby.Core.Config;

public enum ThemeMode { System, Light, Dark }
public enum ProfanityLevel { Off, Mild, Unfiltered }
public enum MemoryApprovalMode { Automatic, RequireApproval }
/// <summary>OneChat: every "Hey Gruby" continues the same conversation (default). NewChatEachTime: a fresh chat per activation.</summary>
public enum ChatMode { OneChat, NewChatEachTime }

/// <summary>Gruby's personality preset. Same Gruby, same skills and rules; only the style changes.</summary>
public enum PersonaStyle
{
    /// <summary>The sharp-tongued best friend who roasts you, then helps (default: recommended for emotional damage).</summary>
    Roast,
    /// <summary>No roasts: a warm, funny friend who hangs out with you.</summary>
    Cofriend,
    /// <summary>Your loudest supporter: big energy, celebrates every win.</summary>
    Hype,
    /// <summary>Calm, laid-back, easygoing; soft humor, never in a rush.</summary>
    Chill,
    /// <summary>Sharp, efficient assistant with a dry wit; minimal small talk.</summary>
    Pro,
}

/// <summary>How much screen video Gruby gets (only when screen video is on).</summary>
public enum ScreenVideoDetail
{
    /// <summary>A changed frame every few seconds.</summary>
    Saver,
    /// <summary>When you start talking he gets the last few seconds of what you did; 1 fps while you talk; slower otherwise.</summary>
    Balanced,
    /// <summary>1 changed frame per second, all the time (like AI Studio's screen sharing). Uses the most tokens.</summary>
    Max,
}

/// <summary>
/// User-adjustable settings. Note: Gruby's core personality is NOT here on purpose:
/// it is developer-defined in <see cref="Persona.GrubyPersona"/> and only tunable within bounds
/// (humor intensity, profanity, voice).
/// The API key is never stored in this file (see ISecretStore).
/// </summary>
public sealed class GrubySettings
{
    // --- Models ---------------------------------------------------------------------------
    /// <summary>Live (conversational) model. Verified available on 2026-12-16: models/gemini-4-live.</summary>
    public string LiveModel { get; set; } = "gemini-4-live";
    /// <summary>
    /// Who runs the conversation. Cascade (default): the brain is a regular Gemini model (Hydrogen first) with Gruby doing
    /// listening, turn-taking, interruptions, screen frames and the voice himself; falls down <see cref="BrainModels"/>
    /// when one runs out of quota, and to Gemini Live (<see cref="LiveModel"/>) as the last resort. Live: Gemini Live only.
    /// </summary>
    public BrainMode Brain { get; set; } = BrainMode.Cascade;
    /// <summary>Brain models in order of preference (verified in Google's model docs on 2026-12-18).</summary>
    public List<string> BrainModels { get; set; } = new() { "gemini-4-hydrogen", "gemini-3.8-flash", "gemini-3.5-flash-lite" };
    /// <summary>How hard the brain thinks: auto (light, more after a step fails), low = Fast, medium = Balanced, high = Deep,
    /// xhigh (Hydrogen only; others get high).</summary>
    public string BrainThinking { get; set; } = "auto";
    /// <summary>Which company's models Gruby talks with. Gemini stays the default; OpenAI needs the user's own OpenAI key.</summary>
    public AiProvider Provider { get; set; } = AiProvider.Gemini;
    /// <summary>A UCI chess engine to use (e.g. stockfish.exe). Empty = find Stockfish automatically, else the built-in engine.</summary>
    public string ChessEnginePath { get; set; } = "";
    /// <summary>OpenAI voice model (GPT-Live) and the backend it hands work to. IDs from developers.openai.com (Dec 2026).</summary>
    public string OpenAiLiveModel { get; set; } = "gpt-live-1.2";
    public string OpenAiBrainModel { get; set; } = "gpt-6.1-terra";
    public string OpenAiVoice { get; set; } = "marin";
    /// <summary>low | medium | high: how quickly GPT-Live jumps in.</summary>
    public string OpenAiSpeechEagerness { get; set; } = "high";
    /// <summary>Gruby's voice in Cascade mode: a Gemini TTS model using the same prebuilt voices as Live (<see cref="Voice"/>).
    /// When it's out of quota, the Windows voice speaks instead.</summary>
    public string SpeechModel { get; set; } = "gemini-3.8-flash-lite-tts";
    /// <summary>Speak with the Gemini voice (true) or always with the offline voice (false: no voice quota used at all).</summary>
    public bool CloudVoice { get; set; } = true;
    /// <summary>Which voice speaks (null = from <see cref="CloudVoice"/> in older settings).</summary>
    public VoiceOutputMode? VoiceOutput { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public VoiceOutputMode EffectiveVoiceOutput => VoiceOutput ?? (CloudVoice ? VoiceOutputMode.Auto : VoiceOutputMode.OfflineOnly);
    /// <summary>Offline neural voice (Kokoro, Apache-2.0) used when the cloud voice is off or resting.
    /// Speaker id in the Kokoro v1.0 voice list (18 = am_puck). Slovak text uses the Piper sk_SK voice.</summary>
    public int NeuralVoiceSpeaker { get; set; } = 18;
    /// <summary>Offline voice speed, 0.6 - 1.6.</summary>
    public float NeuralVoiceSpeed { get; set; } = 1.0f;
    /// <summary>Download the offline voice (about 130 MB, once) in the background when Gruby starts.</summary>
    public bool NeuralVoiceAutoInstall { get; set; } = true;
    /// <summary>Instant local commands: short English commands ("open Spotify", "next song", "volume up", "stop") are
    /// recognised on this PC (Whisper tiny, about 116 MB downloaded once) and done before the cloud model answers.</summary>
    public bool FastCommands { get; set; } = true;
    /// <summary>"auto" picks the newest available Flash-Lite text model from the models list.</summary>
    public string WorkerModel { get; set; } = "auto";
    /// <summary>Used for cheap internal jobs (session summaries). "auto" = same as worker.</summary>
    public string UtilityModel { get; set; } = "auto";
    /// <summary>Model behind the think tool (hard questions). "auto" = newest Flash; any listed model can be named (substring ok).</summary>
    public string SmartModel { get; set; } = "auto";
    /// <summary>Let Gruby hand hard questions to the smarter model (one extra request each time).</summary>
    public bool ThinkHard { get; set; } = true;
    /// <summary>Longest a think call may take before Gruby gives up and answers himself (seconds).</summary>
    public int ThinkMaxSeconds { get; set; } = 20;
    /// <summary>Hands-on mode: Gruby's own cursor glides slowly and visibly to everything he clicks and captions what he types,
    /// and he works through the visible UI like a person. Input still goes to apps in the background: the user's mouse stays theirs.</summary>
    public bool HandsOn { get; set; }
    /// <summary>Hands-on cursor speed: 1 = quick, 4 = very slow and showy.</summary>
    public double HandsOnPace { get; set; } = 2.2;

    // --- Voice & personality bounds --------------------------------------------------------
    public string Voice { get; set; } = "Puck";
    /// <summary>Volume of songs, music, sound effects and ambience Gruby plays (0-100).</summary>
    public int MusicVolume { get; set; } = 70;
    /// <summary>Who sings songs: "gruby" = Gruby's own voice live over the beat (recorded into the saved song), "robot" = the
    /// Windows speech voice autotuned onto the melody (works offline, outside conversations too).</summary>
    public string SingVoice { get; set; } = "gruby";
    /// <summary>Tools the user switched off on the Tools page (by name).</summary>
    public List<string> DisabledTools { get; set; } = new();
    public string? LanguageCode { get; set; }
    public PersonaStyle Personality { get; set; } = PersonaStyle.Roast;
    public int HumorIntensity { get; set; } = 8;          // 0..10
    public ProfanityLevel Profanity { get; set; } = ProfanityLevel.Mild;
    public string? UserName { get; set; }

    // --- Wake word & audio -------------------------------------------------------------------
    public bool WakeWordEnabled { get; set; } = true;
    public double WakeWordSensitivity { get; set; } = 0.5;  // 0 (strict) .. 1 (eager)
    /// <summary>Play a short sound the moment Gruby hears his name (before he's connected and can answer).</summary>
    public bool WakeSound { get; set; } = true;
    /// <summary>How long you can pause mid-sentence before Gruby answers (ms).</summary>
    public int PauseBeforeReplyMs { get; set; } = 1300;
    public string? MicrophoneDeviceId { get; set; }
    public string? OutputDeviceId { get; set; }
    /// <summary>When true the echo gate is disabled (no speaker bleed into the mic).</summary>
    public bool HeadphonesMode { get; set; }
    public bool MicrophoneMuted { get; set; }

    // --- Startup & hotkeys ---------------------------------------------------------------------
    public bool StartWithWindows { get; set; }
    public string ActivationHotkey { get; set; } = "Ctrl+Alt+G";
    public string EmergencyStopHotkey { get; set; } = "Ctrl+Alt+Q";

    // --- Overlay ---------------------------------------------------------------------------------
    public ThemeMode Theme { get; set; } = ThemeMode.Dark;
    public bool ReducedMotion { get; set; }
    public double? OverlayLeft { get; set; }
    public double? OverlayTop { get; set; }
    public int OverlayAutoHideSeconds { get; set; } = 8;
    public bool OverlayClickThrough { get; set; }

    // --- Session ---------------------------------------------------------------------------------
    /// <summary>Seconds of conversational silence before the Live session is closed to save quota.</summary>
    public int SessionIdleTimeoutSeconds { get; set; } = 30;
    /// <summary>After "Hey Gruby", keep listening until told to stop ("Gruby, stop listening") or stopped in the app.</summary>
    public bool StayListening { get; set; } = true;
    /// <summary>Only stream microphone audio while you're actually talking (with a short pre-roll). Saves a lot of tokens.</summary>
    public bool SaveTokensWhenSilent { get; set; } = true;
    /// <summary>While Gruby is listening, stream your screen to him like a low-fps video (only changed frames).</summary>
    public bool ScreenVideo { get; set; } = true; // on for new installs (Balanced detail); existing settings keep their choice
    public double ScreenVideoIntervalSeconds { get; set; } = 2.0;
    public ScreenVideoDetail ScreenVideoDetail { get; set; } = ScreenVideoDetail.Balanced;
    /// <summary>Let Gruby chime in on his own (a quip, a tip, a roast) when things go quiet.</summary>
    public bool ProactiveComments { get; set; } = true;
    public int ProactiveIntervalSeconds { get; set; } = 30;
    /// <summary>When chiming in, Gruby may also do small, safe, easily undone things nobody asked for (and says what he did).</summary>
    public bool ProactiveActions { get; set; } = true;
    public bool AnnounceTaskCompletion { get; set; } = true;

    // --- Chat continuity & token economy -----------------------------------------------------------
    public ChatMode ChatMode { get; set; } = ChatMode.OneChat;
    /// <summary>The chat that new activations continue (OneChat) or that is currently open.</summary>
    public string ActiveChatId { get; set; } = "main";
    /// <summary>How many recent chat turns are re-sent verbatim when a fresh Live session starts.</summary>
    public int ChatRecentTurns { get; set; } = 8;
    /// <summary>Live context size at which server-side sliding-window compression kicks in. Every turn re-reads the
    /// whole context, so this bounds the input tokens each turn costs.</summary>
    public int LiveContextTriggerTokens { get; set; } = 16_000;
    /// <summary>Input tokens per minute Gruby tries to stay under on the Live model (Google's published free-tier
    /// limit for gemini-4-live is 65,000 TPM; check your own limits in AI Studio). 0 = no guard.</summary>
    public int LiveTokensPerMinute { get; set; } = 65_000;
    /// <summary>Input tokens per minute for background (worker) requests. 0 = no client-side guard; the server's
    /// 429 retry hints are always honored.</summary>
    public int WorkerTokensPerMinute { get; set; }

    // --- Screen ----------------------------------------------------------------------------------
    public bool ScreenObservationEnabled { get; set; } = true;
    public int ScreenshotMaxWidth { get; set; } = 1366;
    public int JpegQuality { get; set; } = 70;
    public List<string> ExcludedProcesses { get; set; } = new()
    {
        "KeePass", "KeePassXC", "1Password", "Bitwarden", "LastPass", "Dashlane", "ProtonPass"
    };
    public List<string> ExcludedWindowTitleKeywords { get; set; } = new() { "password manager", "private browsing", "inprivate" };

    // --- Permissions -------------------------------------------------------------------------------
    /// <summary>Operations at or below this risk run without asking. High/Critical always ask.</summary>
    public RiskLevel AutoApproveUpTo { get; set; } = RiskLevel.Medium;
    public List<string> WorkspaceRoots { get; set; } = new();
    public bool AllowTerminal { get; set; } = true;
    public bool AllowDesktopControl { get; set; } = true;
    /// <summary>Gruby uses its own animated pointer and gives the real mouse straight back after each action.</summary>
    public bool GhostCursor { get; set; } = true;
    /// <summary>Let Gruby work without taking over your mouse: accessibility + window messages first, a quick real click only as a fallback.</summary>
    public bool BackgroundControl { get; set; } = true;
    public bool AllowNetworkFetch { get; set; } = true;
    public List<string> BlockedApplications { get; set; } = new();

    // --- Tasks ------------------------------------------------------------------------------------------
    public int MaxConcurrentTasks { get; set; } = 2;
    /// <summary>Steps a subagent may take; 0 = no limit (games and long jobs run until they're done or you cancel them).</summary>
    public int MaxStepsPerTask { get; set; } = 0;
    public string? WorkerThinkingLevel { get; set; }  // null = model default

    // --- Memory -------------------------------------------------------------------------------------
    public MemoryApprovalMode MemoryApproval { get; set; } = MemoryApprovalMode.Automatic;
    public bool SummarizeSessions { get; set; } = true;

    // --- Usage ---------------------------------------------------------------------------------------
    /// <summary>User-configurable ESTIMATES of daily request limits (0 = unknown). Not provider facts.</summary>
    public Dictionary<string, int> DailyRequestEstimates { get; set; } = new();

    public GrubySettings Clone() =>
        JsonSerializer.Deserialize<GrubySettings>(JsonSerializer.Serialize(this, SettingsStore.JsonOptions), SettingsStore.JsonOptions)!;

    /// <summary>Settings format version, used to upgrade old defaults once.</summary>
    public int SchemaVersion { get; set; }

    public void Normalize()
    {
        if (SchemaVersion < 2)
        {
            if (HumorIntensity == 6) HumorIntensity = 8; // old default → new, roastier default
            SchemaVersion = 2;
        }
        if (SchemaVersion < 3)
        {
            // The old default (0.7) woke Gruby on ordinary speech. Move users who never changed it to the new default.
            if (Math.Abs(WakeWordSensitivity - 0.7) < 0.001) WakeWordSensitivity = 0.5;
            SchemaVersion = 3;
        }
        if (SchemaVersion < 4)
        {
            if (ProactiveIntervalSeconds == 45) ProactiveIntervalSeconds = 30; // old default → chattier new default
            SchemaVersion = 4;
        }
        if (SchemaVersion < 5)
        {
            if (MaxStepsPerTask == 80) MaxStepsPerTask = 0; // old cap stopped chess games halfway → no limit
            SchemaVersion = 5;
        }
        HumorIntensity = Math.Clamp(HumorIntensity, 0, 10);
        WakeWordSensitivity = Math.Clamp(WakeWordSensitivity, 0, 1);
        PauseBeforeReplyMs = Math.Clamp(PauseBeforeReplyMs, 400, 4000);
        SessionIdleTimeoutSeconds = Math.Clamp(SessionIdleTimeoutSeconds, 10, 600);
        ScreenVideoIntervalSeconds = Math.Clamp(ScreenVideoIntervalSeconds, 0.5, 30);
        ProactiveIntervalSeconds = Math.Clamp(ProactiveIntervalSeconds, 20, 1800);
        ScreenshotMaxWidth = Math.Clamp(ScreenshotMaxWidth, 640, 3840);
        JpegQuality = Math.Clamp(JpegQuality, 30, 95);
        MaxConcurrentTasks = Math.Clamp(MaxConcurrentTasks, 1, 6);
        MaxStepsPerTask = MaxStepsPerTask <= 0 ? 0 : Math.Clamp(MaxStepsPerTask, 5, 5000);
        OverlayAutoHideSeconds = Math.Clamp(OverlayAutoHideSeconds, 0, 600);
        ChatRecentTurns = Math.Clamp(ChatRecentTurns, 0, 40);
        LiveContextTriggerTokens = Math.Clamp(LiveContextTriggerTokens, 8_000, 128_000);
        LiveTokensPerMinute = Math.Max(0, LiveTokensPerMinute);
        WorkerTokensPerMinute = Math.Max(0, WorkerTokensPerMinute);
        if (string.IsNullOrWhiteSpace(ActiveChatId)) ActiveChatId = "main";
        if (AutoApproveUpTo > RiskLevel.Medium) AutoApproveUpTo = RiskLevel.Medium; // High+ always confirm
        if (string.IsNullOrWhiteSpace(LiveModel)) LiveModel = "gemini-4-live";
        if (string.IsNullOrWhiteSpace(WorkerModel)) WorkerModel = "auto";
        if (string.IsNullOrWhiteSpace(SmartModel)) SmartModel = "auto";
        if (string.IsNullOrWhiteSpace(Voice)) Voice = "Puck";
        BrainModels = (BrainModels ?? new()).Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()).Distinct().ToList();
        if (BrainModels.Count == 0) BrainModels = new() { "gemini-4-hydrogen", "gemini-3.8-flash", "gemini-3.5-flash-lite" };
        BrainThinking = (BrainThinking ?? "").Trim().ToLowerInvariant();
        if (BrainThinking is not ("auto" or "low" or "medium" or "high" or "xhigh")) BrainThinking = "auto";
        if (string.IsNullOrWhiteSpace(OpenAiLiveModel)) OpenAiLiveModel = "gpt-live-1.2";
        if (string.IsNullOrWhiteSpace(OpenAiBrainModel)) OpenAiBrainModel = "gpt-6.1-terra";
        if (string.IsNullOrWhiteSpace(OpenAiVoice)) OpenAiVoice = "marin";
        OpenAiLiveModel = OpenAiLiveModel.Trim(); OpenAiBrainModel = OpenAiBrainModel.Trim(); OpenAiVoice = OpenAiVoice.Trim().ToLowerInvariant();
        OpenAiSpeechEagerness = (OpenAiSpeechEagerness ?? "").Trim().ToLowerInvariant();
        if (OpenAiSpeechEagerness is not ("low" or "medium" or "high")) OpenAiSpeechEagerness = "high";
        VoiceOutput ??= CloudVoice ? VoiceOutputMode.Auto : VoiceOutputMode.OfflineOnly;
        CloudVoice = VoiceOutput != VoiceOutputMode.OfflineOnly;
        if (string.IsNullOrWhiteSpace(SpeechModel)) SpeechModel = "gemini-3.8-flash-lite-tts";
        if (NeuralVoiceSpeaker is < 0 or > 53) NeuralVoiceSpeaker = 18;
        if (float.IsNaN(NeuralVoiceSpeed) || NeuralVoiceSpeed < 0.6f || NeuralVoiceSpeed > 1.6f) NeuralVoiceSpeed = 1.0f;
    }
}

public enum BrainMode { Cascade, Live }

/// <summary>Auto: Gemini voice, offline when it fails (and for a while if it keeps failing). CloudPreferred: always tries
/// the Gemini voice first. OfflinePreferred: offline first. OfflineOnly: never uses voice quota.</summary>
public enum AiProvider { Gemini, OpenAI }

public enum VoiceOutputMode { Auto, CloudPreferred, OfflinePreferred, OfflineOnly }

/// <summary>Three-way merge for the settings form: copies only the properties the user changed in the form.</summary>
public static class SettingsMerge
{
    /// <summary>Copies into <paramref name="target"/> every property whose value in <paramref name="edited"/> differs from
    /// <paramref name="baseline"/> (the values when the form opened). Returns how many were copied.</summary>
    public static int ApplyChanges(GrubySettings baseline, GrubySettings edited, GrubySettings target)
    {
        int n = 0;
        foreach (var prop in typeof(GrubySettings).GetProperties())
        {
            if (!prop.CanWrite || !prop.CanRead || prop.GetIndexParameters().Length > 0) continue;
            if (prop.IsDefined(typeof(JsonIgnoreAttribute), true)) continue;
            var before = JsonSerializer.Serialize(prop.GetValue(baseline), prop.PropertyType, SettingsStore.JsonOptions);
            var after = JsonSerializer.Serialize(prop.GetValue(edited), prop.PropertyType, SettingsStore.JsonOptions);
            if (before == after) continue;
            prop.SetValue(target, prop.GetValue(edited));
            n++;
        }
        return n;
    }
}

public sealed class SettingsStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _path;
    private readonly object _lock = new();
    public GrubySettings Current { get; private set; }
    public event Action<GrubySettings>? Changed;

    public SettingsStore(string path)
    {
        _path = path;
        Current = Load();
    }

    private GrubySettings Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var s = JsonSerializer.Deserialize<GrubySettings>(File.ReadAllText(_path), JsonOptions) ?? new GrubySettings();
                s.Normalize();
                return s;
            }
        }
        catch (Exception ex)
        {
            Log.Error("settings", "Settings file unreadable, using defaults (a copy is kept as .bad)", ex);
            try { File.Copy(_path, _path + ".bad", true); } catch { }
        }
        var d = new GrubySettings();
        d.Normalize();
        return d;
    }

    public void Update(Action<GrubySettings> mutate)
    {
        GrubySettings snapshot;
        lock (_lock)
        {
            var copy = Current.Clone();
            mutate(copy);
            copy.Normalize();
            Current = copy;
            Save(copy);
            snapshot = copy;
        }
        Changed?.Invoke(snapshot);
    }

    private void Save(GrubySettings s)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        var json = JsonSerializer.Serialize(s, JsonOptions);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.WriteAllText(tmp, json);
                File.Move(tmp, _path, overwrite: true);
                return;
            }
            catch (IOException ex) when (attempt < 5)
            {
                // antivirus / backup / sync tools briefly lock the file: try again instead of losing the change
                Log.Warn("settings", $"Settings file busy ({ex.Message}), retrying");
                Thread.Sleep(60 * attempt);
            }
            catch (UnauthorizedAccessException ex) when (attempt < 5)
            {
                Log.Warn("settings", $"Settings file not writable yet ({ex.Message}), retrying");
                Thread.Sleep(60 * attempt);
            }
        }
    }
}
