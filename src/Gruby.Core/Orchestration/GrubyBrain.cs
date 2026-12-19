using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Gruby.Core.Audio;
using Gruby.Core.Config;
using Gruby.Core.Desktop;
using Gruby.Core.Diagnostics;
using Gruby.Core.Gemini;
using Gruby.Core.Gemini.Live;
using Gruby.Core.Memory;
using Gruby.Core.Persona;
using Gruby.Core.Platform;
using Gruby.Core.Security;
using Gruby.Core.Tasks;
using Gruby.Core.Tools;

namespace Gruby.Core.Orchestration;

public enum BrainState { Dormant, Connecting, Listening, Thinking, Speaking, Error }

public enum NoticeKind { Info, TaskDone, TaskFailed, TaskQuestion, Warning, Error, Reminder }

public sealed record Notice(string Message, NoticeKind Kind);

/// <summary>
/// Gruby's runtime coordinator: wake word → Live session → audio in/out, tool execution, background task
/// notifications, idle shutdown, transcript logging and episodic summaries.
/// </summary>
public sealed class GrubyBrain : IAsyncDisposable
{
    private readonly Func<GrubySettings> _settings;
    private readonly ToolRegistry _tools;
    private readonly TaskManager _tasks;
    private readonly MemoryStore _memory;
    private readonly UsageTracker _usage;
    private readonly KillSwitch _kill;
    private readonly DesktopLease _lease;
    private readonly Func<string?> _apiKey;
    private readonly Func<string> _liveModel;
    private readonly Func<ILiveTransport>? _transportFactory;
    private readonly NetworkLedger? _ledger;
    private readonly IAudioInput? _mic;
    private readonly IAudioOutput? _speaker;
    private readonly IWakeWordDetector? _wake;
    private readonly IInputController? _input;
    private readonly Func<string, string, Task<string?>>? _summarize; // (systemPrompt, text) -> summary

    private LiveSession? _session;
    private string? _sessionModel;
    private readonly EchoGate _echo = new();
    private readonly EnergyVad _vad = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _pendingCalls = new();
    private readonly ConcurrentDictionary<string, AgentTaskStatus> _notifiedTaskStatus = new();
    private readonly ConcurrentQueue<string> _queuedEvents = new();
    private readonly StringBuilder _userTurn = new();
    private string _lastUserSaid = "";
    private DateTimeOffset _userTurnStarted = DateTimeOffset.MinValue;

    /// <summary>What the user is saying now, or said last (e.g. to check a tool call matches what they asked for).</summary>
    public string RecentUserText { get { lock (_turnLock) { var cur = _userTurn.ToString().Trim(); return cur.Length > 0 ? cur : _lastUserSaid; } } }
    private readonly StringBuilder _grubyTurn = new();
    private readonly object _turnLock = new();
    private readonly SemaphoreSlim _activationLock = new(1, 1);
    private Timer? _idleTimer;
    private DateTimeOffset _lastActivity = DateTimeOffset.Now;
    private DateTimeOffset _conversationStarted;
    private string _conversationId = "main";
    private string? _handleChatId;          // chat the current resume handle belongs to
    private string? _requestedChatId;       // set by SwitchChat / StartNewChat
    private bool _active;
    private bool _awaitingResponse;
    private DateTimeOffset _lastTpmWarning;
    private DateTimeOffset _stateSince = DateTimeOffset.Now;
    private DateTimeOffset _lastAudioSent = DateTimeOffset.Now;
    private DateTimeOffset _lastVoiceFrame = DateTimeOffset.MinValue;
    private bool _micStreaming;                      // currently forwarding mic audio to Live
    private readonly Queue<byte[]> _preRoll = new(); // last ~400 ms of mic audio while gated
    // ---- local fast commands ("open Spotify", "next song"): the utterance is recognised on this PC as well
    private readonly FastLedger _fastLedger = new();
    private readonly Queue<byte[]> _fastPre = new();
    private List<byte[]>? _fastUtterance;
    private int _fastBytes;
    private DateTimeOffset _fastStartedAt;
    private const int FastMaxBytes = 16000 * 2 * 7;   // a command is short: 7 s cap
    private const int FastMinBytes = 16000 * 2 * 3 / 10; // and at least 0.3 s
    private const int PreRollFrames = 20;            // 20 x 20 ms
    /// <summary>Keep streaming a little past the reply pause so Gemini, not our token saver, decides the turn ended.</summary>
    private double StreamHangoverMs => _settings().PauseBeforeReplyMs + 300;
    private volatile bool _stopAfterSpeech;          // stop_listening: go dormant once the goodbye has played

    public BrainState State { get; private set; } = BrainState.Dormant;
    public bool IsActive => _active;
    public bool MicMuted { get; private set; }
    /// <summary>The chat currently being continued (one persistent chat by default).</summary>
    public string ConversationId => _conversationId;
    public event Action<string>? ChatChanged;

    public event Action<BrainState>? StateChanged;
    public event Action<string, bool>? UserTranscript;   // text so far, final?
    public event Action<string>? GrubyTranscript;        // text so far this turn
    public event Action? TurnCompleted;
    public event Action<Notice>? NoticeRaised;
    public event Action<float>? MicLevel;
    public event Action<bool>? ActiveChanged;

    public GrubyBrain(
        Func<GrubySettings> settings, ToolRegistry tools, TaskManager tasks, MemoryStore memory, UsageTracker usage,
        KillSwitch kill, DesktopLease lease, Func<string?> apiKey, Func<string> liveModel,
        IAudioInput? mic = null, IAudioOutput? speaker = null, IWakeWordDetector? wake = null, IInputController? input = null,
        Func<ILiveTransport>? transportFactory = null, NetworkLedger? ledger = null,
        Func<string, string, Task<string?>>? summarize = null)
    {
        _settings = settings;
        _tools = tools;
        _tasks = tasks;
        _memory = memory;
        _usage = usage;
        _kill = kill;
        _lease = lease;
        _apiKey = apiKey;
        _liveModel = liveModel;
        _mic = mic;
        _speaker = speaker;
        _wake = wake;
        _input = input;
        _transportFactory = transportFactory;
        _ledger = ledger;
        _summarize = summarize;
        MicMuted = settings().MicrophoneMuted;
        _conversationId = settings().ActiveChatId;

        _tasks.TaskChanged += OnTaskChanged;
        _kill.Triggered += OnEmergencyStop;
        _kill.Triggered += () => Missions.End("emergency stop");
        _kill.Triggered += () => Autopilot.Stop("emergency stop");
        Autopilot.Started += name => Raise($"🎮 {Capitalize(name)}… (say “stop” or grab the mouse to take over)", NoticeKind.Info);
        Autopilot.Ended += (name, how) =>
        {
            Raise($"🎮 Done {name}: {how}", NoticeKind.Info);
            if (_active && _session?.IsConnected == true)
                DeliverEvent($"[GRUBY SYSTEM EVENT] Stopped {name}: {how}. Tell the user in one short line (don't repeat earlier lines).", wake: false);
        };
        Missions.Started += m => Raise($"🎯 On it until it's done: {m.Goal}  (say “stop” to end)", NoticeKind.Info);
        Missions.Ended += (m, reason, byGruby) =>
        {
            Raise($"🎯 Mission ended: {reason}", NoticeKind.Info);
            var session = _session;
            if (!byGruby && _active && session?.IsConnected == true) // tell him, so he really stops
                _ = Task.Run(async () =>
                {
                    await PaceLiveAsync().ConfigureAwait(false);
                    await session.SendTextAsync($"[GRUBY SYSTEM EVENT] Your mission \"{m.Goal}\" was ended ({reason}). Stop working on it now; " +
                                                "say one short line about where it got to.").ConfigureAwait(false);
                });
        };
        _vad.SpeechStarted += () => { _lastActivity = DateTimeOffset.Now; Metrics.Mark("speech_end"); };
        _vad.SpeechEnded += () =>
        {
            _lastActivity = DateTimeOffset.Now;
            if (_active) { Metrics.Mark("speech_end"); _awaitingResponse = true; if (State == BrainState.Listening) SetState(BrainState.Thinking); }
        };
        if (_mic is not null)
        {
            _mic.Frame += OnMicFrame;
            _mic.DeviceLost += reason => Raise($"Microphone problem: {reason}. Trying to recover…", NoticeKind.Warning);
        }
        if (_wake is not null) _wake.WakeWordDetected += conf =>
        {
            if (WakeTestMode) { try { WakeTestHit?.Invoke(conf); } catch { } return; }
            Log.Info("wake", $"Wake word detected (confidence {conf:0.00})");
            Metrics.Mark("wake");
            _wakeAt = DateTimeOffset.Now; _wakeHeardUser = false;
            _ = ActivateAsync("wake word");
        };
    }

    // ===================================================================== lifecycle

    /// <summary>Start background listening (wake word) if enabled. Nothing is sent to the network.</summary>
    public void StartBackground()
    {
        var s = _settings();
        _echo.Enabled = !s.HeadphonesMode;
        if (_wake is not null)
        {
            _wake.Sensitivity = s.WakeWordSensitivity;
            if (s.WakeWordEnabled && _wake.IsAvailable) _wake.Start();
            else if (s.WakeWordEnabled) Raise("Wake word unavailable: " + (_wake.UnavailableReason ?? "unknown") + ". Use the hotkey instead.", NoticeKind.Warning);
        }
        EnsureMicState();
        _idleTimer ??= new Timer(_ => IdleTick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    public void ApplySettings()
    {
        var s = _settings();
        _echo.Enabled = !s.HeadphonesMode;
        if (_wake is not null)
        {
            _wake.Sensitivity = s.WakeWordSensitivity;
            if (s.WakeWordEnabled && _wake.IsAvailable && !_active) _wake.Start(); else if (!s.WakeWordEnabled) _wake.Stop();
        }
        EnsureMicState(restart: true);
    }

    private void EnsureMicState(bool restart = false)
    {
        if (_mic is null) return;
        var s = _settings();
        bool needMic = !MicMuted && (_active || (s.WakeWordEnabled && (_wake?.IsAvailable ?? false)));
        try
        {
            if (needMic && (!_mic.IsRunning || restart))
            {
                if (_mic.IsRunning) _mic.Stop();
                _mic.Start(s.MicrophoneDeviceId);
            }
            else if (!needMic && _mic.IsRunning) _mic.Stop();
        }
        catch (Exception ex)
        {
            Log.Error("audio", "Microphone start failed", ex);
            Raise("Couldn't open the microphone: " + ex.Message, NoticeKind.Error);
        }
    }

    public async Task ActivateAsync(string reason)
    {
        if (string.IsNullOrWhiteSpace(_apiKey()))
        {
            Raise("I need a Gemini API key first. Open Settings → API key.", NoticeKind.Error);
            return;
        }
        await _activationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _lastActivity = DateTimeOffset.Now;
            if (_active && _session?.IsConnected == true) return;
            Log.Info("brain", "Activating: " + reason);
            _active = true;
            if (_settings().FastCommands) LocalSpeech?.Prepare(); // load (or fetch once) the on-device recognizer
            ActiveChanged?.Invoke(true);
            _wake?.Stop();
            EnsureMicState();
            try
            {
                _speaker?.Start(_settings().OutputDeviceId);
                if (_settings().WakeSound) _speaker?.Enqueue(Gruby.Core.Audio.Earcons.Wake()); // instant "I heard you"
            }
            catch (Exception ex) { Log.Error("audio", "Speaker start failed", ex); }
            SetState(BrainState.Connecting);

            var model = _liveModel();
            if (_session is null || _sessionModel != model)
            {
                if (_session is not null) await _session.DisposeAsync().ConfigureAwait(false);
                _session = new LiveSession(model, _apiKey, BuildSetup, _transportFactory, _usage, _ledger);
                _sessionModel = model;
                _session.EventReceived += OnLiveEvent;
                _session.Closed += OnSessionClosed;
                _session.StateChanged += st =>
                {
                    if (st == LiveState.Reconnecting) Raise("Reconnecting…", NoticeKind.Info);
                };
            }
            var chatId = ChooseChatForActivation();
            if (_session.ResumeHandle is not null && _handleChatId != chatId) _session.ForgetResumeHandle();
            bool resumed = _session.ResumeHandle is not null && DateTimeOffset.Now - _session.ResumeHandleTime < _session.ResumeHandleLifetime;
            if (chatId != _conversationId) { _conversationId = chatId; try { ChatChanged?.Invoke(chatId); } catch { } }
            try { _memory.EnsureChat(chatId); } catch (Exception ex) { Log.Error("brain", "Chat bookkeeping failed", ex); }
            _handleChatId = chatId;
            if (!resumed) _conversationStarted = DateTimeOffset.Now;
            Log.Info("brain", resumed ? $"Continuing chat {chatId} via session resumption (no context re-sent)" : $"Continuing chat {chatId} from its summary");
            try
            {
                await _session.StartAsync(CancellationToken.None).ConfigureAwait(false);
                Metrics.Complete("wake", "wake_to_session_ready_ms");
                SetState(BrainState.Listening);
                while (_queuedEvents.TryDequeue(out var ev))
                {
                    await PaceLiveAsync().ConfigureAwait(false);
                    await _session.SendTextAsync(ev).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log.Error("brain", "Could not start Live session", ex);
                Raise(FriendlyError(ex), NoticeKind.Error);
                await DeactivateCoreAsync("connect failed", summarize: false).ConfigureAwait(false);
                SetState(BrainState.Error);
            }
        }
        finally { _activationLock.Release(); }
    }

    public async Task DeactivateAsync(string reason)
    {
        await _activationLock.WaitAsync().ConfigureAwait(false);
        try { await DeactivateCoreAsync(reason, summarize: true).ConfigureAwait(false); }
        finally { _activationLock.Release(); }
    }

    /// <summary>The goal Gruby keeps working on until it's done or the user says stop (games, long jobs).</summary>
    public MissionRunner Missions { get; } = new();
    /// <summary>Hands-free loops (game autoplay, shorts scrolling) running on their own.</summary>
    public Autopilot Autopilot { get; } = new();
    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
    private int _turnToolCalls;
    private string? _lastUserAsk;
    private string _nudgedFor = "";
    private int _nudges;

    /// <summary>Second player (songs Gruby performs over, ambience): its music level feeds the echo gate.</summary>
    public ISoundPlayer? SidePlayer { get; set; }

    /// <summary>Gruby's voice audio as it arrives (24 kHz PCM16), e.g. to record him singing.</summary>
    public event Action<byte[]>? ModelAudio;

    /// <summary>On-device recognizer for instant commands; null = the fast path is off.</summary>
    public ILocalSpeechRecognizer? LocalSpeech { get; set; }

    /// <summary>While true, Gruby's voice is not played (it still goes to <see cref="ModelAudio"/>): used to record his singing quietly.</summary>
    public bool MuteVoice { get; set; }

    private async Task DeactivateCoreAsync(string reason, bool summarize)
    {
        Missions.End("the conversation ended");
        MuteVoice = false;
        if (!_active && _session?.IsConnected != true) { SetState(BrainState.Dormant); return; }
        Log.Info("brain", "Deactivating: " + reason);
        _active = false;
        foreach (var c in _pendingCalls.Values) { try { c.Cancel(); } catch { } }
        _pendingCalls.Clear();
        if (_session is not null) await _session.StopAsync().ConfigureAwait(false);
        _speaker?.Clear();
        _vad.Reset();
        _micStreaming = false;
        _preRoll.Clear();
        _stopAfterSpeech = false;
        FlushTurn();
        ActiveChanged?.Invoke(false);
        SetState(BrainState.Dormant);
        var s = _settings();
        if (s.WakeWordEnabled && _wake is { IsAvailable: true } && !MicMuted) _wake.Start();
        EnsureMicState();
        if (summarize) { var chat = _conversationId; _ = Task.Run(() => SummarizeChatAsync(chat)); }
    }

    /// <summary>Turns connection errors into something a person can act on (no raw socket codes).</summary>
    internal static string FriendlyError(Exception ex, bool connected = false)
    {
        var m = ex.Message;
        var l = m.ToLowerInvariant();
        if (ex is LiveFatalException { Kind: LiveCloseKind.AuthError })
            return l.Contains("expired") ? m : "Gemini rejected the API key. Check it in Settings → Gemini API key.";
        if (ex is LiveFatalException { Kind: LiveCloseKind.QuotaExceeded })
            return "Gemini's free quota is used up for now. Try again in a minute (or tomorrow if the daily limit is hit).";
        if (ex is HttpRequestException || ex is System.Net.WebSockets.WebSocketException || l.Contains("no such host") ||
            l.Contains("unable to connect") || l.Contains("name or service not known") || l.Contains("network"))
            return "I can't reach Google's servers. Check your internet connection, then say “Hey Gruby” again.";
        if (l.Contains("1011") || l.Contains("internal") || l.Contains("unavailable") || l.Contains("503") || l.Contains("overloaded"))
            return "Gemini Live is having a moment on Google's side. Say “Hey Gruby” again in a few seconds.";
        if (l.Contains("not found") && l.Contains("model"))
            return "That Live model isn't available for this key. Pick another one in Settings (or leave it on auto).";
        return (connected ? "Lost the connection to Gemini Live" : "Couldn't connect to Gemini Live") + ". Say “Hey Gruby” to try again. (" + m + ")";
    }

    private void OnSessionClosed(LiveCloseKind kind, string message)
    {
        if (kind == LiveCloseKind.Requested) return;
        Log.Warn("brain", $"Live session closed: {kind} {message}");
        switch (kind)
        {
            case LiveCloseKind.AuthError: Raise(FriendlyError(new LiveFatalException(kind, message)), NoticeKind.Error); break;
            case LiveCloseKind.QuotaExceeded:
                Raise(_usage.InputTokensLastMinute(_sessionModel ?? _liveModel()) > 0.8 * Math.Max(1, _settings().LiveTokensPerMinute)
                    ? "Hit Gemini Live's tokens-per-minute limit. Give me a few seconds, then say \"Hey Gruby\" again — we'll pick up right where we left off."
                    : "Gemini Live quota is used up for now. Background tasks may still run.", NoticeKind.Error);
                break;
            case LiveCloseKind.Failed: Raise(FriendlyError(new LiveFatalException(kind, message), connected: true), NoticeKind.Error); break;
        }
        _ = DeactivateAsync("session closed: " + kind);
    }

    private DateTimeOffset? _wakeAt;
    private volatile bool _wakeHeardUser;

    /// <summary>Nobody said anything after a wake: it was probably a false alarm, so the wake engine learns that sound.</summary>
    private void CheckFalseWake()
    {
        if (_wakeAt is not { } at) return;
        if (_wakeHeardUser) { _wakeAt = null; return; }
        if (DateTimeOffset.Now - at < TimeSpan.FromSeconds(12)) return;
        _wakeAt = null;
        if (_session?.IsConnected != true) return; // couldn't connect: says nothing about the wake itself
        Log.Info("wake", "No one spoke after the wake word: treating it as a false wake");
        try { _wake?.ReportFalseWake(); } catch (Exception ex) { Log.Warn("wake", ex.Message); }
    }

    private void IdleTick()
    {
        try
        {
            CheckFalseWake();
            if (!_active) return;
            var s = _settings();
            bool playing = _speaker?.IsPlaying ?? false;

            if (_stopAfterSpeech && !playing && State != BrainState.Speaking && _pendingCalls.IsEmpty)
            {
                _stopAfterSpeech = false;
                _ = DeactivateAsync("user asked to stop listening");
                return;
            }

            // Watchdog: never sit in "thinking" when nothing is actually happening (e.g. a noise was taken for speech).
            // Live answers in ~1-2 s; a thinking brain model can take longer, and the cascade ends every turn itself (deadlines).
            var thinkLimit = _liveModel().Contains("live", StringComparison.OrdinalIgnoreCase) ? TimeSpan.FromSeconds(12) : TimeSpan.FromSeconds(100);
            if (State == BrainState.Thinking && _pendingCalls.IsEmpty && !playing && DateTimeOffset.Now - _stateSince > thinkLimit)
            {
                Log.Info("brain", "Thinking watchdog: no reply, back to listening");
                _awaitingResponse = false;
                SetState(BrainState.Listening);
            }

            // Keep a gated (silent) session alive: the server drops clients that send nothing for ~2 minutes.
            var session = _session;
            if (session?.IsConnected == true && !_micStreaming && DateTimeOffset.Now - _lastAudioSent > TimeSpan.FromSeconds(75))
            {
                _lastAudioSent = DateTimeOffset.Now;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await session.SendAudioAsync(new byte[3200]).ConfigureAwait(false); // 100 ms of silence
                        await session.SendAudioStreamEndAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) { Log.Warn("brain", "Keep-alive failed: " + ex.Message); }
                });
            }

            // Missions: whenever he goes quiet, nudge him to keep going (until done, stopped or timed out).
            if (Missions.Current is not null)
            {
                _lastActivity = DateTimeOffset.Now; // a mission keeps the conversation alive
                if (Missions.NextNudge(DateTimeOffset.Now, QuietFor, session?.IsConnected == true) is { } nudge && session is not null)
                    _ = Task.Run(async () =>
                    {
                        await PaceLiveAsync().ConfigureAwait(false);
                        await session.SendTextAsync(nudge).ConfigureAwait(false);
                    });
            }

            if (s.StayListening) return;
            var timeout = TimeSpan.FromSeconds(s.SessionIdleTimeoutSeconds);
            bool busy = State is BrainState.Speaking or BrainState.Thinking or BrainState.Connecting || !_pendingCalls.IsEmpty ||
                        _vad.IsSpeaking || playing;
            if (busy) { _lastActivity = DateTimeOffset.Now; return; }
            if (DateTimeOffset.Now - _lastActivity > timeout) _ = DeactivateAsync("idle");
        }
        catch (Exception ex) { Log.Error("brain", "Idle tick failed", ex); }
    }

    /// <summary>While true (wake-word training/test dialog), detections raise <see cref="WakeTestHit"/> instead of activating.</summary>
    public bool WakeTestMode { get; set; }
    public event Action<double>? WakeTestHit;

    /// <summary>Re-evaluate microphone + wake detector after training or settings changes.</summary>
    public void RefreshWakeWord()
    {
        if (_wake is not null) _wake.Sensitivity = _settings().WakeWordSensitivity;
        EnsureMicState();
        if (_wake is null || _active) return;
        _wake.Stop();
        if (_settings().WakeWordEnabled && _wake.IsAvailable && !MicMuted) _wake.Start();
    }

    /// <summary>Push one screen frame into the live conversation (screen "video" mode).</summary>
    /// <summary>The user is talking right now (in an active conversation).</summary>
    public bool UserIsSpeaking => _active && _vad.IsSpeaking;

    public Task<bool> SendVideoFrameAsync(byte[] jpeg)
    {
        var session = _session;
        return _active && session?.IsConnected == true ? session.SendVideoFrameAsync(jpeg) : Task.FromResult(false);
    }

    /// <summary>Called by the stop_listening tool: finish the current reply, then go back to waiting for "Hey Gruby".</summary>
    public void StopListeningAfterReply() => _stopAfterSpeech = true;

    // ===================================================================== audio

    private void OnMicFrame(byte[] pcm16k)
    {
        var rms = Pcm.Rms(pcm16k);
        try { MicLevel?.Invoke(rms); } catch { }
        if (MicMuted) return;
        if (!_active)
        {
            _wake?.Feed(pcm16k);
            return;
        }
        bool wasSpeaking = _vad.IsSpeaking;
        _vad.Process(rms);
        var session = _session;
        if (session is null) return;
        // A beat Gruby sings over counts as his own output too, so it isn't sent to the model as the user talking.
        bool music = SidePlayer is { GatesMic: true, IsPlaying: true };
        bool speaking = (_speaker?.IsPlaying ?? false) || music;
        var forward = _echo.ShouldForward(rms, Math.Max(_speaker?.CurrentLevel ?? 0, music ? SidePlayer!.CurrentLevel : 0), speaking);
        // Substitute silence (same duration) when the frame is probably our own voice from the speakers.
        var frame = forward ? pcm16k : new byte[pcm16k.Length];
        FastCapture(frame, wasSpeaking, _vad.IsSpeaking);

        if (!_settings().SaveTokensWhenSilent)
        {
            _micStreaming = true;
            _lastAudioSent = DateTimeOffset.Now;
            _ = session.SendAudioAsync(frame);
            return;
        }

        // Token saver: only stream while the user is talking (plus a short pre-roll so first syllables aren't lost),
        // then tell Gemini the stream paused. Silence otherwise costs ~25 tokens/s and bloats the context.
        var now = DateTimeOffset.Now;
        if (_vad.IsSpeaking && forward) _lastVoiceFrame = now;
        bool want = (now - _lastVoiceFrame).TotalMilliseconds < StreamHangoverMs;
        if (want)
        {
            if (!_micStreaming)
            {
                _micStreaming = true;
                while (_preRoll.TryDequeue(out var pre)) _ = session.SendAudioAsync(pre);
            }
            _lastAudioSent = now;
            _ = session.SendAudioAsync(frame);
        }
        else
        {
            if (_micStreaming)
            {
                _micStreaming = false;
                _ = session.SendAudioStreamEndAsync();
            }
            _preRoll.Enqueue(frame);
            while (_preRoll.Count > PreRollFrames) _preRoll.Dequeue();
        }
    }

    // ===================================================================== local fast commands

    /// <summary>Keeps the current utterance (with a short pre-roll) and hands it to the local recognizer when it ends.
    /// The audio still streams to the cloud model as usual: this runs alongside, it never holds anything back.</summary>
    private void FastCapture(byte[] frame, bool wasSpeaking, bool speaking)
    {
        if (LocalSpeech is null || !_settings().FastCommands) { _fastUtterance = null; _fastPre.Clear(); return; }
        if (!wasSpeaking && speaking)
        {
            _fastUtterance = new List<byte[]>(_fastPre);
            _fastBytes = _fastUtterance.Sum(f => f.Length);
            _fastStartedAt = DateTimeOffset.Now;
            _fastPre.Clear();
        }
        if (_fastUtterance is { } u)
        {
            u.Add(frame);
            _fastBytes += frame.Length;
            if (_fastBytes > FastMaxBytes) _fastUtterance = null; // a long sentence isn't a quick command
        }
        else
        {
            _fastPre.Enqueue(frame);
            while (_fastPre.Count > 12) _fastPre.Dequeue();
        }
        if (wasSpeaking && !speaking && _fastUtterance is { } done)
        {
            _fastUtterance = null;
            if (_fastBytes < FastMinBytes) return;
            var pcm = new byte[_fastBytes];
            int at = 0;
            foreach (var f in done) { Buffer.BlockCopy(f, 0, pcm, at, f.Length); at += f.Length; }
            var started = _fastStartedAt;
            _ = Task.Run(() => FastPathAsync(pcm, started));
        }
    }

    /// <summary>English only for now: the small on-device model can't hear Slovak reliably, so Slovak goes to the model.</summary>
    private bool FastLanguageOk()
    {
        var code = _settings().LanguageCode;
        if (!string.IsNullOrWhiteSpace(code) && !code.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return false;
        return _lastUserSaid is not { Length: > 0 } last || !Lang.LooksSlovak(last);
    }

    private async Task FastPathAsync(byte[] pcm, DateTimeOffset started)
    {
        var asr = LocalSpeech;
        if (asr is null || !_active) return;
        if (!asr.IsReady) { asr.Prepare(); return; }
        if (!FastLanguageOk()) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string? text;
        try { text = await asr.RecognizeAsync(pcm, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { Log.Warn("fast", "Local recognition failed: " + ex.Message); return; }
        var cmd = FastCommands.Parse(text);
        Log.Info("fast", $"Heard \"{text}\" locally in {sw.ElapsedMilliseconds} ms → {(cmd is null ? "no quick command" : cmd.Done)}");
        if (cmd is null || !_active) return;
        await RunFastAsync(cmd, started).ConfigureAwait(false);
    }

    /// <summary>Do a recognised command now. False when it couldn't be done here (then the model does it as usual).</summary>
    internal async Task<bool> RunFastAsync(FastCommand cmd, DateTimeOffset utteranceStarted)
    {
        if (cmd.Kind == FastKind.Stop)
        {
            StopSpeaking();
            if (Missions.Current is { } mission && utteranceStarted > mission.Started) Missions.End("you said stop");
            if (Autopilot.Current is not null && utteranceStarted > Autopilot.StartedAt) Autopilot.Stop("you said stop");
            Raise("⚡ Stopped.", NoticeKind.Info);
            return true;
        }
        if (cmd.Tool is null || !_fastLedger.TryBegin(cmd.Tool, cmd.Args, cmd.Done)) return false;
        ToolResult r;
        try { r = await _tools.InvokeAsync(cmd.Tool, cmd.Args, ToolCaller.Fast, CancellationToken.None, workingDirectory: null).ConfigureAwait(false); }
        catch (Exception ex) { r = ToolResult.Fail(ex.Message); }
        if (!r.Ok)
        {
            _fastLedger.Complete(cmd.Tool, cmd.Args, null);
            Log.Info("fast", $"Quick command \"{cmd.Done}\" didn't work here ({r.Error}); the model handles it");
            return false;
        }
        _fastLedger.Complete(cmd.Tool, cmd.Args, r.ToResponseJson());
        _lastActivity = DateTimeOffset.Now;
        Metrics.Mark("fast_command");
        Raise("⚡ " + Capitalize(cmd.Done), NoticeKind.Info);
        return true;
    }

    public void SetMicMuted(bool muted)
    {
        MicMuted = muted;
        if (muted && _active && _session?.IsConnected == true) _ = _session.SendAudioStreamEndAsync();
        EnsureMicState();
        if (_wake is not null)
        {
            if (muted) _wake.Stop();
            else if (!_active && _settings().WakeWordEnabled && _wake.IsAvailable) _wake.Start();
        }
        Raise(muted ? "Microphone muted." : "Microphone on.", NoticeKind.Info);
    }

    /// <summary>"Stop" button: cut Gruby's current speech and cancel in-flight desktop actions (not background tasks).</summary>
    public void StopSpeaking()
    {
        _speaker?.Clear();
        if (SidePlayer is { GatesMic: true }) SidePlayer.Stop(); // a song he's performing stops with him
        foreach (var c in _pendingCalls.Values) { try { c.Cancel(); } catch { } }
        _lease.Release("live");
        if (_active) SetState(BrainState.Listening);
    }

    private void OnEmergencyStop()
    {
        try { _input?.ReleaseAll(); } catch { }
        _speaker?.Clear();
        try { SidePlayer?.Stop(); } catch { }
        _lease.ForceRelease();
        var n = _tasks.CancelAll("emergency stop");
        Raise($"Emergency stop: all automation halted{(n > 0 ? $", {n} task(s) cancelled" : "")}.", NoticeKind.Warning);
        _ = DeactivateAsync("emergency stop");
    }

    // ===================================================================== typed input

    /// <summary>Send typed text as if spoken (keyboard accessibility; also used by tests).</summary>
    public async Task SendTextAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (!_active || _session?.IsConnected != true) await ActivateAsync("typed message").ConfigureAwait(false);
        if (_session?.IsConnected != true) return;
        _lastActivity = DateTimeOffset.Now;
        lock (_turnLock) { _userTurn.Clear(); _userTurn.Append(text); _userTurnStarted = DateTimeOffset.Now; }
        _wakeHeardUser = true;
        UserTranscript?.Invoke(text, true);
        Metrics.Mark("speech_end");
        _awaitingResponse = true;
        SetState(BrainState.Thinking);
        await _session.SendTextAsync(text).ConfigureAwait(false);
    }

    /// <summary>How long nobody (user or Gruby) has said anything in the active conversation.</summary>
    // ---- anti-repetition for chiming in: remember what he said on his own, and back off when nobody answers
    private volatile bool _ambientPending;
    private int _unansweredAmbient;
    private readonly LinkedList<string> _ambientRemarks = new();

    /// <summary>What Gruby said on his own recently (newest last), so the next nudge can tell him not to repeat it.</summary>
    public IReadOnlyList<string> RecentAmbientRemarks { get { lock (_ambientRemarks) return _ambientRemarks.ToList(); } }

    /// <summary>Remarks in a row the user didn't respond to: the watcher waits longer each time.</summary>
    public int UnansweredAmbient => Volatile.Read(ref _unansweredAmbient);

    public TimeSpan QuietFor =>
        !_active || State != BrainState.Listening || _vad.IsSpeaking || (_speaker?.IsPlaying ?? false) || !_pendingCalls.IsEmpty
            ? TimeSpan.Zero
            : DateTimeOffset.Now - (_lastActivity > _stateSince ? _lastActivity : _stateSince);

    /// <summary>
    /// A note to Gemini that is not from the user (e.g. an ambient "anything worth saying?" nudge).
    /// Not shown or stored as a user turn. Only sent while the conversation is quiet.
    /// </summary>
    public async Task<bool> SendAmbientAsync(string text)
    {
        if (Missions.Current is not null) return false; // on a mission: no side chatter
        var session = _session;
        if (!_active || session?.IsConnected != true || QuietFor == TimeSpan.Zero) return false;
        _lastActivity = DateTimeOffset.Now;
        _ambientPending = true;
        Interlocked.Increment(ref _unansweredAmbient);
        await PaceLiveAsync().ConfigureAwait(false);
        return await session.SendTextAsync(text).ConfigureAwait(false);
    }

    // ===================================================================== Live events

    private JsonObject BuildSetup(string? resumeHandle)
    {
        var s = _settings();
        var active = _tasks.Active();
        var tasksSummary = active.Count == 0 ? null :
            string.Join("; ", active.Select(t => $"{t.Id} \"{t.Title}\" ({t.Status})"));
        string memoryContext = "", chatContext = "";
        try
        {
            bool oneChat = s.ChatMode == ChatMode.OneChat;
            memoryContext = _memory.BuildPromptContext(episodes: oneChat ? 0 : 3, excludeEpisodesOf: _conversationId);
            // With a valid resume handle the server still holds the conversation: don't pay for it twice.
            if (resumeHandle is null) chatContext = _memory.BuildChatContext(_conversationId, s.ChatRecentTurns);
        }
        catch (Exception ex) { Log.Error("brain", "Memory context failed", ex); }
        var opts = new LiveSetupOptions
        {
            Model = _liveModel(),
            SystemInstruction = GrubyPersona.BuildSystemInstruction(s, memoryContext, tasksSummary, DateTimeOffset.Now, chatContext),
            Voice = s.Voice,
            LanguageCode = s.LanguageCode,
            FunctionDeclarations = _tools.Declarations(ToolAudience.Live),
            CompressionTriggerTokens = s.LiveContextTriggerTokens,
            SilenceDurationMs = s.PauseBeforeReplyMs,
        };
        return LiveMessages.Setup(opts, resumeHandle);
    }

    private void OnLiveEvent(LiveEvent e)
    {
        switch (e)
        {
            case AudioChunkEvent a:
                if (_awaitingResponse)
                {
                    _awaitingResponse = false;
                    Metrics.Complete("speech_end", "first_audio_after_user_turn_ms");
                }
                if (!MuteVoice) _speaker?.Enqueue(a.Pcm); // muted while he records his singing for a song: only the recorder hears it
                ModelAudio?.Invoke(a.Pcm);
                _lastActivity = DateTimeOffset.Now;
                if (State != BrainState.Speaking) SetState(BrainState.Speaking);
                break;
            case InputTranscriptEvent it:
                lock (_turnLock)
                {
                    if (_grubyTurn.Length > 0) FlushTurnUnlocked();
                    if (_userTurn.Length == 0) _userTurnStarted = DateTimeOffset.Now;
                    _userTurn.Append(it.Text);
                }
                if (it.Text.Any(char.IsLetter)) _wakeHeardUser = true;
                _lastActivity = DateTimeOffset.Now;
                UserTranscript?.Invoke(_userTurn.ToString().Trim(), false);
                break;
            case OutputTranscriptEvent ot:
                lock (_turnLock) _grubyTurn.Append(ot.Text);
                GrubyTranscript?.Invoke(_grubyTurn.ToString().Trim());
                break;
            case InterruptedEvent:
                _speaker?.Clear();
                Log.Debug("brain", "Interrupted by user (barge-in)");
                SetState(BrainState.Listening);
                break;
            case TurnCompleteEvent:
                _lastActivity = DateTimeOffset.Now;
                FlushTurn(turnDone: true);
                CheckTpm();
                TurnCompleted?.Invoke();
                if (State is BrainState.Thinking) SetState(BrainState.Listening);
                break;
            case ToolCallEvent tc:
                _lastActivity = DateTimeOffset.Now;
                Interlocked.Add(ref _turnToolCalls, tc.Calls.Count);
                _ = HandleToolCallsAsync(tc.Calls);
                break;
            case ToolCallCancellationEvent cancel:
                foreach (var id in cancel.Ids)
                    if (_pendingCalls.TryRemove(id, out var cts)) { try { cts.Cancel(); } catch { } }
                break;
        }
        // Speaking → Listening once playback drains is handled by the speaker's PlaybackDrained hook (see Attach).
    }

    /// <summary>Hook speaker drain → state transitions (called by the host after construction).</summary>
    public void AttachSpeakerEvents()
    {
        if (_speaker is null) return;
        _speaker.PlaybackDrained += () =>
        {
            _lastActivity = DateTimeOffset.Now;
            if (_active && State == BrainState.Speaking) SetState(BrainState.Listening);
        };
    }

    private async Task HandleToolCallsAsync(IReadOnlyList<FunctionCall> calls)
    {
        var session = _session;
        if (session is null) return;
        var blocking = new List<Task<FunctionResponsePayload>>();
        foreach (var call in calls)
        {
            var cts = new CancellationTokenSource();
            _pendingCalls[call.Id] = cts;
            if (_tools.TryGet(call.Name, out var def) && def.NonBlockingOnLive)
            {
                _ = Task.Run(async () =>
                {
                    var payload = await ExecuteAsync(call, def.LiveScheduling ?? "WHEN_IDLE", cts.Token).ConfigureAwait(false);
                    if (_pendingCalls.TryRemove(call.Id, out _)) await session.SendToolResponsesAsync(new[] { payload }).ConfigureAwait(false);
                });
            }
            else blocking.Add(ExecuteAsync(call, null, cts.Token));
        }
        if (blocking.Count == 0) return;
        var results = await Task.WhenAll(blocking).ConfigureAwait(false);
        var stillWanted = results.Where(r => _pendingCalls.TryRemove(r.Id, out _)).ToList();
        if (stillWanted.Count > 0) await session.SendToolResponsesAsync(stillWanted).ConfigureAwait(false);
    }

    /// <summary>Tools that change something: the same call (same arguments) twice within a few seconds is almost always the
    /// model repeating itself (e.g. after a reconnect), and would type twice / click twice.</summary>
    private static readonly HashSet<string> SideEffectTools = new(StringComparer.Ordinal)
    {
        "mouse", "keyboard", "element", "window", "app", "system", "pc_control", "automation", "notes", "remember",
        "write_file", "edit_file", "terminal", "model_3d",
    };
    private readonly Dictionary<string, (DateTimeOffset at, JsonObject result)> _recentCalls = new();

    internal static readonly TimeSpan DuplicateWindow = TimeSpan.FromSeconds(2.5);
    internal static string CallKey(string name, JsonObject? args) => name + "|" + (args?.ToJsonString() ?? "");

    private async Task<FunctionResponsePayload> ExecuteAsync(FunctionCall call, string? scheduling, CancellationToken ct)
    {
        // The user's words were already carried out by the local fast path: don't do it twice (play/pause would undo it).
        if (await _fastLedger.TakeMatchAsync(call.Name, call.Args).ConfigureAwait(false) is { } already)
        {
            Log.Info("fast", $"The model's {call.Name} call was already done locally; not repeated");
            return new FunctionResponsePayload(call.Id, call.Name, already, scheduling, Array.Empty<ImageData>());
        }
        if (SideEffectTools.Contains(call.Name))
        {
            var key = CallKey(call.Name, call.Args);
            lock (_recentCalls)
            {
                foreach (var k in _recentCalls.Where(kv => DateTimeOffset.Now - kv.Value.at > TimeSpan.FromSeconds(10)).Select(kv => kv.Key).ToList())
                    _recentCalls.Remove(k);
                bool scroll = call.Name == "mouse" && (call.Args?["action"]?.ToString() == "scroll"); // "scroll more" repeats on purpose
                bool pressRepeat = call.Name == "keyboard" && call.Args?["action"]?.ToString() is "press" or "shortcut";
                if (!scroll && !pressRepeat && _recentCalls.TryGetValue(key, out var prev) && DateTimeOffset.Now - prev.at < DuplicateWindow)
                {
                    Log.Info("brain", $"Ignored a duplicate {call.Name} call (same arguments {(DateTimeOffset.Now - prev.at).TotalSeconds:0.0}s apart)");
                    var dup = (JsonObject)prev.result.DeepClone();
                    dup["note"] = "Duplicate call ignored: this exact action was just done a moment ago (result above). If you really meant to do it twice, call it again in a few seconds; otherwise check the screen.";
                    return new FunctionResponsePayload(call.Id, call.Name, dup, scheduling, Array.Empty<ImageData>());
                }
            }
            var payload = await ExecuteCoreAsync(call, scheduling, ct).ConfigureAwait(false);
            lock (_recentCalls) _recentCalls[key] = (DateTimeOffset.Now, (JsonObject)payload.Response.DeepClone());
            return payload;
        }
        return await ExecuteCoreAsync(call, scheduling, ct).ConfigureAwait(false);
    }

    private async Task<FunctionResponsePayload> ExecuteCoreAsync(FunctionCall call, string? scheduling, CancellationToken ct)
    {
        // A tool must ALWAYS answer: an unanswered call leaves the model waiting forever ("stuck thinking").
        ToolResult result;
        try { result = await _tools.InvokeAsync(call.Name, call.Args, ToolCaller.Live, ct, workingDirectory: null).ConfigureAwait(false); }
        catch (OperationCanceledException) { result = ToolResult.Fail("Cancelled."); }
        catch (Exception ex) { Log.Error("brain", $"Tool {call.Name} crashed", ex); result = ToolResult.Fail($"{call.Name} failed: {ex.Message}"); }
        _lastActivity = DateTimeOffset.Now;
        var json = result.ToResponseJson();
        WorkerAgentTrim(json);
        return new FunctionResponsePayload(call.Id, call.Name, json, scheduling, result.Images);
    }

    private static void WorkerAgentTrim(JsonObject o) => Agent.WorkerAgent.TrimLargeStrings(o, 12_000);

    // ===================================================================== tasks → Gruby

    private void OnTaskChanged(AgentTask t)
    {
        if (_notifiedTaskStatus.TryGetValue(t.Id, out var last) && last == t.Status) return;
        string? ev = null;
        switch (t.Status)
        {
            case AgentTaskStatus.Completed:
                ev = $"[GRUBY SYSTEM EVENT] Background task {t.Id} \"{t.Title}\" finished successfully. Worker summary: {Clip(t.ResultSummary)} " +
                     $"Verification: {Clip(t.Verification, 400)} Tell the user briefly and naturally.";
                Raise($"Done: {t.Title}", NoticeKind.TaskDone);
                break;
            case AgentTaskStatus.Failed:
                ev = $"[GRUBY SYSTEM EVENT] Background task {t.Id} \"{t.Title}\" did NOT succeed. Worker summary: {Clip(t.ResultSummary)} Error: {Clip(t.Error, 300)} " +
                     "Tell the user honestly what happened and offer next steps (e.g. resume_task or doing a smaller part yourself).";
                Raise($"Task failed: {t.Title}", NoticeKind.TaskFailed);
                break;
            case AgentTaskStatus.WaitingForUser:
                ev = $"[GRUBY SYSTEM EVENT] Background task {t.Id} \"{t.Title}\" needs the user's input: \"{Clip(t.Question, 400)}\". " +
                     $"Ask the user, then send the answer with update_task(task_id=\"{t.Id}\").";
                Raise($"{t.Title}: {t.Question}", NoticeKind.TaskQuestion);
                break;
        }
        _notifiedTaskStatus[t.Id] = t.Status;
        if (ev is null) return;
        var session = _session;
        if (_active && session?.IsConnected == true)
        {
            _ = Task.Run(async () => { await PaceLiveAsync().ConfigureAwait(false); await session.SendTextAsync(ev).ConfigureAwait(false); });
        }
        else
        {
            // Never lost: delivered at the start of the next conversation if not announced now.
            _queuedEvents.Enqueue(ev);
            if (_settings().AnnounceTaskCompletion && !MicMuted) _ = ActivateAsync("task notification");
        }
    }

    /// <summary>
    /// Hands Gruby a "[GRUBY SYSTEM EVENT]" (automations, subagents…). Sent now if he's in a conversation; otherwise queued for the
    /// next one, and with <paramref name="wake"/> he wakes up to deliver it.
    /// </summary>
    public void DeliverEvent(string ev, bool wake)
    {
        var session = _session;
        if (_active && session?.IsConnected == true)
            _ = Task.Run(async () => { await PaceLiveAsync().ConfigureAwait(false); await session.SendTextAsync(ev).ConfigureAwait(false); });
        else
        {
            _queuedEvents.Enqueue(ev);
            if (wake && !MicMuted) _ = ActivateAsync("automation");
        }
    }

    /// <summary>Shows a notice on the overlay (and as a Windows notification when Gruby isn't in a conversation).</summary>
    public void Notify(string message, NoticeKind kind = NoticeKind.Info) => Raise(message, kind);

    private static string Clip(string? s, int n = 900)
    {
        s = SecretRedactor.Redact(s ?? "");
        return s.Length <= n ? s : s[..n] + "…";
    }

    // ===================================================================== transcripts & episodes

    private void FlushTurn(bool turnDone = false) { lock (_turnLock) FlushTurnUnlocked(turnDone); }

    /// <param name="turnDone">Gruby's turn ended (so silence now means he really did nothing).</param>
    private void FlushTurnUnlocked(bool turnDone = false)
    {
        var u = _userTurn.ToString().Trim();
        var g = _grubyTurn.ToString().Trim();
        try
        {
            if (u.Length > 0) _memory.AppendTranscript(_conversationId, "user", u);
            if (g.Length > 0) _memory.AppendTranscript(_conversationId, "gruby", g);
            if (u.Length > 0 || g.Length > 0) _memory.TouchChat(_conversationId);
        }
        catch (Exception ex) { Log.Error("brain", "Transcript write failed", ex); }
        if (u.Length > 0) { UserTranscript?.Invoke(u, true); Interlocked.Exchange(ref _unansweredAmbient, 0); }
        // Only words said AFTER it started can stop it: the request itself ("play until I say stop") is not a stop.
        bool saidStop = u.Length > 0 && MissionRunner.IsStopCommand(u);
        if (saidStop && Missions.Current is { } mission && _userTurnStarted > mission.Started) Missions.End("you said stop");
        if (saidStop && Autopilot.Current is not null && _userTurnStarted > Autopilot.StartedAt) Autopilot.Stop("you said stop");
        // Safety net: he said "sure / one sec / take your time" to a PC request but called no tool, so nothing happened.
        int calls = Interlocked.Exchange(ref _turnToolCalls, 0);
        if (u.Length > 0) { _lastUserAsk = u; _lastUserSaid = u; }
        // (also when he went completely silent: no words and no tools is the worst case of "did nothing")
        if ((g.Length > 0 || turnDone) && (u.Length > 0 || g.Length > 0) && _lastUserAsk is { } ask && _settings().AllowDesktopControl && ActionNudge.ShouldNudge(ask, g, calls))
        {
            if (!_nudgedFor.Equals(ask)) { _nudgedFor = ask; _nudges = 0; }
            if (_nudges < ActionNudge.MaxNudges)
                DeliverEvent(_nudges++ == 0 ? ActionNudge.Text : ActionNudge.Again, wake: false);
        }
        if (g.Length > 0 || calls > 0 || turnDone) Missions.ReportTurn(calls, g, DateTimeOffset.Now);
        if (calls > 0) _lastUserAsk = null;
        if (_ambientPending && g.Length > 0 && u.Length == 0)
        {
            lock (_ambientRemarks)
            {
                _ambientRemarks.AddLast(g.Length > 160 ? g[..160] + "…" : g);
                while (_ambientRemarks.Count > 6) _ambientRemarks.RemoveFirst();
            }
        }
        if (g.Length > 0 || u.Length > 0) _ambientPending = false;
        _userTurn.Clear();
        _grubyTurn.Clear();
    }

    /// <summary>
    /// Folds the newest exchanges of a chat into its rolling summary (one cheap Flash-Lite call per conversation).
    /// The summary is what lets a brand-new Live session continue the same chat for a few hundred tokens instead
    /// of re-sending the whole history.
    /// </summary>
    private async Task SummarizeChatAsync(string chatId)
    {
        try
        {
            var s = _settings();
            if (!s.SummarizeSessions || _summarize is null) return;
            var chat = _memory.GetChat(chatId);
            if (chat is null) return;
            var fresh = _memory.TranscriptAfter(chatId, chat.SummarizedThrough, 400);
            if (fresh.Count < 2) return;
            var lines = fresh.TakeLast(160).Select(l => $"{(l.Role == "user" ? "User" : "Gruby")}: {(l.Text.Length > 500 ? l.Text[..500] + "…" : l.Text)}");
            var input = (string.IsNullOrWhiteSpace(chat.Summary) ? "PREVIOUS SUMMARY: (none yet)\n\n" : "PREVIOUS SUMMARY:\n" + chat.Summary + "\n\n") +
                        "NEW EXCHANGES:\n" + string.Join("\n", lines);
            var result = await _summarize(
                "You maintain the running memory of ONE ongoing voice conversation between a user and their desktop companion Gruby. " +
                "Merge the new exchanges into the previous summary. Keep what matters later: facts about the user's work and life they shared, " +
                "decisions, things Gruby promised or did, open threads and unanswered questions, running jokes worth continuing. Drop greetings and filler. " +
                "Never include passwords, keys or other secrets. Write plain sentences, oldest first, newest last, at most 1200 characters. " +
                "Output exactly: a 3-6 word title for the most recent topic, then ' | ', then the full updated summary.", input).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(result)) return;
            var parts = result.Split('|', 2);
            var title = parts.Length == 2 ? parts[0].Trim() : "Conversation";
            var body = (parts.Length == 2 ? parts[1] : result).Trim();
            if (body.Length > 2400) body = body[..2400];
            _memory.SetChatSummary(chatId, body, fresh[^1].Id);
            if (s.ChatMode == ChatMode.NewChatEachTime)
            {
                if (chat.Title.StartsWith("Chat ")) _memory.RenameChat(chatId, title);
                _memory.AddEpisode(chatId, _conversationStarted == default ? fresh[0].Time : _conversationStarted, DateTimeOffset.Now, title, body);
            }
            Log.Info("brain", $"Updated summary of chat {chatId} ({body.Length} chars, through line {fresh[^1].Id})");
        }
        catch (Exception ex) { Log.Warn("brain", "Chat summary skipped: " + ex.Message); }
    }

    // ===================================================================== chats

    private string ChooseChatForActivation()
    {
        var requested = Interlocked.Exchange(ref _requestedChatId, null);
        if (requested is not null) return requested;
        var s = _settings();
        if (s.ChatMode == ChatMode.OneChat) return s.ActiveChatId;
        // NewChatEachTime: keep going while the resume handle is fresh (a quick follow-up), else start over.
        bool handleFresh = _session?.ResumeHandle is not null && DateTimeOffset.Now - _session.ResumeHandleTime < TimeSpan.FromMinutes(5);
        return handleFresh && _handleChatId is not null ? _handleChatId : NewChatId();
    }

    /// <summary>Make the next activation continue <paramref name="chatId"/> (ends the current conversation if one is live).</summary>
    public async Task SwitchChatAsync(string chatId)
    {
        _memory.EnsureChat(chatId);
        if (_active) await DeactivateAsync("switching chat").ConfigureAwait(false);
        _requestedChatId = chatId;
        _session?.ForgetResumeHandle();
        _conversationId = chatId;
        try { ChatChanged?.Invoke(chatId); } catch { }
    }

    public static string NewChatId() => "c" + DateTimeOffset.Now.ToString("yyyyMMddHHmmss") + Random.Shared.Next(1000, 9999);

    // ===================================================================== token pacing

    /// <summary>
    /// Before Gruby itself injects something (task announcements etc.), wait if the Live model is close to its
    /// tokens-per-minute budget. The user's own speech is never delayed.
    /// </summary>
    private async Task PaceLiveAsync()
    {
        var s = _settings();
        var model = _sessionModel ?? _liveModel();
        long perTurn = Math.Max(4_000, _usage.LastLivePromptTokens(model));
        var delay = _usage.DelayForBudget(model, perTurn, s.LiveTokensPerMinute);
        if (delay <= TimeSpan.Zero) return;
        if (delay > TimeSpan.FromSeconds(60)) delay = TimeSpan.FromSeconds(60);
        Log.Info("brain", $"Pacing a system message by {delay.TotalSeconds:0}s to stay under {s.LiveTokensPerMinute:N0} TPM");
        await Task.Delay(delay).ConfigureAwait(false);
    }

    private void CheckTpm()
    {
        var s = _settings();
        if (s.LiveTokensPerMinute <= 0) return;
        var used = _usage.InputTokensLastMinute(_sessionModel ?? _liveModel());
        if (used > 0.85 * s.LiveTokensPerMinute && DateTimeOffset.Now - _lastTpmWarning > TimeSpan.FromMinutes(2))
        {
            _lastTpmWarning = DateTimeOffset.Now;
            Raise($"Heads-up: {used:N0} of {s.LiveTokensPerMinute:N0} tokens used this minute. Long screen sessions burn through it fastest.", NoticeKind.Warning);
        }
    }

    // ===================================================================== misc

    private void SetState(BrainState s)
    {
        if (State == s) return;
        State = s;
        _stateSince = DateTimeOffset.Now;
        try { StateChanged?.Invoke(s); } catch (Exception ex) { Log.Error("brain", "StateChanged handler failed", ex); }
    }

    private void Raise(string message, NoticeKind kind)
    {
        Log.Info("notice", $"{kind}: {message}");
        try { NoticeRaised?.Invoke(new Notice(message, kind)); } catch { }
    }


    public async ValueTask DisposeAsync()
    {
        _idleTimer?.Dispose();
        if (_session is not null) await _session.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>Catches "I'll do it" replies to PC requests that never called a tool.</summary>
public static class ActionNudge
{
    private const System.Text.RegularExpressions.RegexOptions O =
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant;

    // English + Slovak/Czech (the user's languages) + a few common German/Spanish verbs.
    private static readonly System.Text.RegularExpressions.Regex Command = new(
        @"\b(click|press|tap|open|launch|start|play|pause|resume|skip|type|write|search|scroll|close|go to|select|drag|move|turn (on|off)|mute|unmute|" +
        @"put on|switch to|minimi[sz]e|maximi[sz]e|download|install|send|fill|log ?in|sign ?in|navigate|sing|make (me )?a song|rap|" +
        @"klikn\w*|otvor\w*|otevř\w*|otevr\w*|spust\w*|zahraj\w*|hraj\w*|hrajme|pust\w*|napíš\w*|napis\w*|napiš\w*|hľadaj|hladaj|vyhľadaj|vyhladaj|" +
        @"nájdi|najdi|posuň\w*|posun\w*|scrolluj|skroluj|skroll\w*|zatvor\w*|zavri|zavři|choď|chod|jdi|prejdi|stlač\w*|stlac\w*|zmáčkni|zmackni|" +
        @"vypni|zapni|nainštaluj|nainstaluj|stiahni|stáhni|stahni|pošli|posli|vyplň|vyplni|prihlás\w*|prihlas\w*|vyber|presuň|presun|ťahaj|tahaj|" +
        @"sprav|urob|udělej|udelej|skús|skus|zkus|pokračuj|pokracuj|daj|dej|ukáž|ukaz|" +
        @"klick\w*|öffne|offne|spiel\w*|haz|abre|juega)\b", O);
    private static readonly System.Text.RegularExpressions.Regex Question = new(
        @"^\s*(how|why|what|when|who|which|do you|did you|have you|is it|are you|should i|can i|ako|prečo|preco|čo|co|kedy|kto|ktor\w*|" +
        @"jak|proč|proc|kdy|wie|warum|was)\b", O);
    private static readonly System.Text.RegularExpressions.Regex Declined = new(
        @"\b(can'?t|cannot|not allowed|won'?t|unable|blocked|excluded|need your|you need to|captcha|password|log ?in yourself|" +
        @"nemôžem|nemozem|nemůžu|nemuzu|neviem|nevím|nevim|nedá sa|neda sa|nejde to|heslo|musíš|musis|potrebujem tvoj\w*|prihlás sa)\b", O);
    // "sure, let's go" / "jasné, ideme na to": a promise to act, in any of the user's languages
    private static readonly System.Text.RegularExpressions.Regex Promise = new(
        @"\b(on it|let'?s go|let me|i'?ll|i will|right away|one sec|take your time|here we go|" +
        @"ideme na to|idem na to|ideme|poďme|podme|pojďme|pojdme|hneď|hned|spravím|spravim|urobím|urobim|udělám|udelam|zahrám|zahram|pustím|pustim|" +
        @"otvorím|otvorim|kliknem|kliknu|idem hrať|idem hrat|počkaj|pockaj|moment\w*|vamos|los geht'?s|mach ich)\b", O);

    public const string Text =
        "[GRUBY SYSTEM EVENT] You answered the user (e.g. \"sure, let's go\") but called NO tool, so NOTHING happened on the PC. Do it " +
        "now with your tools (look, then mouse/keyboard/game/open), in this turn. Don't say you'll do it, don't ask again, don't mention this note.";

    public const string Again =
        "[GRUBY SYSTEM EVENT] Still nothing done: again no tool call. Stop talking. Call look now, then act on what you see " +
        "(mouse/keyboard/game). If you truly can't, say exactly what blocks you in one short sentence.";

    /// <summary>How many times one request may be nudged.</summary>
    public const int MaxNudges = 2;

    public static bool ShouldNudge(string userAsk, string grubyReply, int toolCalls) =>
        toolCalls == 0 && !Question.IsMatch(userAsk) && !grubyReply.TrimEnd().EndsWith('?') && !Declined.IsMatch(grubyReply) &&
        (Command.IsMatch(userAsk) || Promise.IsMatch(grubyReply));
}
