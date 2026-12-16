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

public enum NoticeKind { Info, TaskDone, TaskFailed, TaskQuestion, Warning, Error }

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
    private readonly StringBuilder _grubyTurn = new();
    private readonly object _turnLock = new();
    private readonly SemaphoreSlim _activationLock = new(1, 1);
    private Timer? _idleTimer;
    private DateTimeOffset _lastActivity = DateTimeOffset.Now;
    private DateTimeOffset _conversationStarted;
    private string _conversationId = NewConversationId();
    private bool _active;
    private bool _awaitingResponse;
    private int _transcriptLinesSinceSummary;

    public BrainState State { get; private set; } = BrainState.Dormant;
    public bool IsActive => _active;
    public bool MicMuted { get; private set; }
    public string ConversationId => _conversationId;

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

        _tasks.TaskChanged += OnTaskChanged;
        _kill.Triggered += OnEmergencyStop;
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
            Log.Info("wake", $"Wake word detected (confidence {conf:0.00})");
            Metrics.Mark("wake");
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
            ActiveChanged?.Invoke(true);
            _wake?.Stop();
            EnsureMicState();
            try { _speaker?.Start(_settings().OutputDeviceId); } catch (Exception ex) { Log.Error("audio", "Speaker start failed", ex); }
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
            bool resumed = _session.ResumeHandle is not null && DateTimeOffset.Now - _session.ResumeHandleTime < _session.ResumeHandleLifetime;
            if (!resumed)
            {
                _conversationId = NewConversationId();
                _conversationStarted = DateTimeOffset.Now;
                _transcriptLinesSinceSummary = 0;
            }
            try
            {
                await _session.StartAsync(CancellationToken.None).ConfigureAwait(false);
                Metrics.Complete("wake", "wake_to_session_ready_ms");
                SetState(BrainState.Listening);
                while (_queuedEvents.TryDequeue(out var ev)) await _session.SendTextAsync(ev).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error("brain", "Could not start Live session", ex);
                Raise(ex is LiveFatalException lf && lf.Kind == LiveCloseKind.AuthError
                    ? "Gemini rejected the API key. Check it in Settings."
                    : $"Couldn't reach Gemini Live: {ex.Message}", NoticeKind.Error);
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

    private async Task DeactivateCoreAsync(string reason, bool summarize)
    {
        if (!_active && _session?.IsConnected != true) { SetState(BrainState.Dormant); return; }
        Log.Info("brain", "Deactivating: " + reason);
        _active = false;
        foreach (var c in _pendingCalls.Values) { try { c.Cancel(); } catch { } }
        _pendingCalls.Clear();
        if (_session is not null) await _session.StopAsync().ConfigureAwait(false);
        _speaker?.Clear();
        _vad.Reset();
        FlushTurn();
        ActiveChanged?.Invoke(false);
        SetState(BrainState.Dormant);
        var s = _settings();
        if (s.WakeWordEnabled && _wake is { IsAvailable: true } && !MicMuted) _wake.Start();
        EnsureMicState();
        if (summarize) _ = Task.Run(SummarizeConversationAsync);
    }

    private void OnSessionClosed(LiveCloseKind kind, string message)
    {
        if (kind == LiveCloseKind.Requested) return;
        Log.Warn("brain", $"Live session closed: {kind} {message}");
        switch (kind)
        {
            case LiveCloseKind.AuthError: Raise("Gemini rejected the API key. Check it in Settings.", NoticeKind.Error); break;
            case LiveCloseKind.QuotaExceeded: Raise("Gemini Live quota is used up for now. Background tasks may still run.", NoticeKind.Error); break;
            case LiveCloseKind.Failed: Raise("Lost the connection to Gemini Live: " + message, NoticeKind.Error); break;
        }
        _ = DeactivateAsync("session closed: " + kind);
    }

    private void IdleTick()
    {
        try
        {
            if (!_active) return;
            var timeout = TimeSpan.FromSeconds(_settings().SessionIdleTimeoutSeconds);
            bool busy = State is BrainState.Speaking or BrainState.Thinking or BrainState.Connecting || _pendingCalls.Count > 0 ||
                        _vad.IsSpeaking || (_speaker?.IsPlaying ?? false);
            if (busy) { _lastActivity = DateTimeOffset.Now; return; }
            if (DateTimeOffset.Now - _lastActivity > timeout) _ = DeactivateAsync("idle");
        }
        catch (Exception ex) { Log.Error("brain", "Idle tick failed", ex); }
    }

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
        _vad.Process(rms);
        var session = _session;
        if (session is null) return;
        bool speaking = _speaker?.IsPlaying ?? false;
        var forward = _echo.ShouldForward(rms, _speaker?.CurrentLevel ?? 0, speaking);
        // Substitute silence (same duration) when the frame is probably our own voice from the speakers.
        _ = session.SendAudioAsync(forward ? pcm16k : new byte[pcm16k.Length]);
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
        foreach (var c in _pendingCalls.Values) { try { c.Cancel(); } catch { } }
        _lease.Release("live");
        if (_active) SetState(BrainState.Listening);
    }

    private void OnEmergencyStop()
    {
        try { _input?.ReleaseAll(); } catch { }
        _speaker?.Clear();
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
        lock (_turnLock) { _userTurn.Clear(); _userTurn.Append(text); }
        UserTranscript?.Invoke(text, true);
        Metrics.Mark("speech_end");
        _awaitingResponse = true;
        SetState(BrainState.Thinking);
        await _session.SendTextAsync(text).ConfigureAwait(false);
    }

    // ===================================================================== Live events

    private JsonObject BuildSetup(string? resumeHandle)
    {
        var s = _settings();
        var active = _tasks.Active();
        var tasksSummary = active.Count == 0 ? null :
            string.Join("; ", active.Select(t => $"{t.Id} \"{t.Title}\" ({t.Status})"));
        string memoryContext = "";
        try { memoryContext = _memory.BuildPromptContext(); } catch (Exception ex) { Log.Error("brain", "Memory context failed", ex); }
        var opts = new LiveSetupOptions
        {
            Model = _liveModel(),
            SystemInstruction = GrubyPersona.BuildSystemInstruction(s, memoryContext, tasksSummary, DateTimeOffset.Now),
            Voice = s.Voice,
            LanguageCode = s.LanguageCode,
            FunctionDeclarations = _tools.Declarations(ToolAudience.Live),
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
                _speaker?.Enqueue(a.Pcm);
                _lastActivity = DateTimeOffset.Now;
                if (State != BrainState.Speaking) SetState(BrainState.Speaking);
                break;
            case InputTranscriptEvent it:
                lock (_turnLock)
                {
                    if (_grubyTurn.Length > 0) FlushTurnUnlocked();
                    _userTurn.Append(it.Text);
                }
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
                FlushTurn();
                TurnCompleted?.Invoke();
                if (State is BrainState.Thinking) SetState(BrainState.Listening);
                break;
            case ToolCallEvent tc:
                _lastActivity = DateTimeOffset.Now;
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

    private async Task<FunctionResponsePayload> ExecuteAsync(FunctionCall call, string? scheduling, CancellationToken ct)
    {
        var result = await _tools.InvokeAsync(call.Name, call.Args, ToolCaller.Live, ct, workingDirectory: null).ConfigureAwait(false);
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
        if (_active && _session?.IsConnected == true)
        {
            _ = _session.SendTextAsync(ev);
        }
        else if (_settings().AnnounceTaskCompletion && !MicMuted)
        {
            _queuedEvents.Enqueue(ev);
            _ = ActivateAsync("task notification");
        }
    }

    private static string Clip(string? s, int n = 900)
    {
        s = SecretRedactor.Redact(s ?? "");
        return s.Length <= n ? s : s[..n] + "…";
    }

    // ===================================================================== transcripts & episodes

    private void FlushTurn() { lock (_turnLock) FlushTurnUnlocked(); }

    private void FlushTurnUnlocked()
    {
        var u = _userTurn.ToString().Trim();
        var g = _grubyTurn.ToString().Trim();
        try
        {
            if (u.Length > 0) { _memory.AppendTranscript(_conversationId, "user", u); _transcriptLinesSinceSummary++; }
            if (g.Length > 0) { _memory.AppendTranscript(_conversationId, "gruby", g); _transcriptLinesSinceSummary++; }
        }
        catch (Exception ex) { Log.Error("brain", "Transcript write failed", ex); }
        if (u.Length > 0) UserTranscript?.Invoke(u, true);
        _userTurn.Clear();
        _grubyTurn.Clear();
    }

    private async Task SummarizeConversationAsync()
    {
        try
        {
            if (!_settings().SummarizeSessions || _summarize is null || _transcriptLinesSinceSummary < 3) return;
            var lines = _memory.Transcript(_conversationId);
            if (lines.Count < 3) return;
            var text = string.Join("\n", lines.TakeLast(80).Select(l => $"{l.Role}: {l.Text}"));
            var summary = await _summarize(
                "Summarize this voice conversation between a user and their desktop companion Gruby for Gruby's episodic memory. " +
                "Return one line: a 3-6 word title, then ' | ', then a 1-3 sentence factual summary of what was discussed/done and anything unresolved. " +
                "No secrets, no filler.", text).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(summary)) return;
            var parts = summary.Split('|', 2);
            var title = parts.Length == 2 ? parts[0].Trim() : "Conversation";
            var body = parts.Length == 2 ? parts[1].Trim() : summary.Trim();
            _memory.AddEpisode(_conversationId, _conversationStarted == default ? lines[0].Time : _conversationStarted, DateTimeOffset.Now, title, body);
            _transcriptLinesSinceSummary = 0;
            Log.Info("brain", "Saved episode summary: " + title);
        }
        catch (Exception ex) { Log.Warn("brain", "Episode summary skipped: " + ex.Message); }
    }

    // ===================================================================== misc

    private void SetState(BrainState s)
    {
        if (State == s) return;
        State = s;
        try { StateChanged?.Invoke(s); } catch (Exception ex) { Log.Error("brain", "StateChanged handler failed", ex); }
    }

    private void Raise(string message, NoticeKind kind)
    {
        Log.Info("notice", $"{kind}: {message}");
        try { NoticeRaised?.Invoke(new Notice(message, kind)); } catch { }
    }

    private static string NewConversationId() => "c" + DateTimeOffset.Now.ToString("yyyyMMddHHmmss") + Random.Shared.Next(1000, 9999);

    public async ValueTask DisposeAsync()
    {
        _idleTimer?.Dispose();
        if (_session is not null) await _session.DisposeAsync().ConfigureAwait(false);
    }
}
