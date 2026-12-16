using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Gruby.Core.Diagnostics;
using Gruby.Core.Security;

namespace Gruby.Core.Gemini.Live;

public interface ILiveTransport : IAsyncDisposable
{
    Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct);
    Task SendAsync(string json, CancellationToken ct);
    /// <summary>Returns the next complete message, or null when the socket closed.</summary>
    Task<string?> ReceiveAsync(CancellationToken ct);
    int? CloseCode { get; }
    string? CloseReason { get; }
    Task CloseAsync(CancellationToken ct);
}

public sealed class WebSocketLiveTransport : ILiveTransport
{
    private readonly ClientWebSocket _ws = new();
    public int? CloseCode => (int?)_ws.CloseStatus;
    public string? CloseReason => _ws.CloseStatusDescription;

    public async Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        foreach (var (k, v) in headers) _ws.Options.SetRequestHeader(k, v);
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await _ws.ConnectAsync(uri, ct).ConfigureAwait(false);
    }

    public Task SendAsync(string json, CancellationToken ct) =>
        _ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);

    public async Task<string?> ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult r;
            try { r = await _ws.ReceiveAsync(buffer, ct).ConfigureAwait(false); }
            catch (WebSocketException) { return null; }
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, r.Count);
            // The server sends JSON in both text and binary frames; treat both as UTF-8 JSON.
            if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
    }

    public async Task CloseAsync(CancellationToken ct)
    {
        try
        {
            if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", ct).ConfigureAwait(false);
        }
        catch { /* already gone */ }
    }

    public ValueTask DisposeAsync() { _ws.Dispose(); return ValueTask.CompletedTask; }
}

public enum LiveState { Disconnected, Connecting, Connected, Reconnecting }

public enum LiveCloseKind { Requested, IdleTimeout, AuthError, QuotaExceeded, Failed }

/// <summary>
/// Manages one logical Gemini Live conversation across multiple WebSocket connections:
/// setup handshake, session resumption (handles valid ~2h), GoAway-driven reconnection, exponential
/// backoff on unexpected drops, and short audio buffering while reconnecting.
/// </summary>
public sealed class LiveSession : IAsyncDisposable
{
    public const string Endpoint = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";

    private readonly Func<string?> _apiKey;
    private readonly Func<string?, JsonObject> _setupFactory;
    private readonly Func<ILiveTransport> _transportFactory;
    private readonly UsageTracker? _usage;
    private readonly NetworkLedger? _ledger;
    private readonly string _model;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly Queue<byte[]> _pendingAudio = new();
    private int _pendingAudioBytes;

    private ILiveTransport? _transport;
    private CancellationTokenSource? _loopCts;
    private int _generation;
    private volatile bool _wantConnected;
    private volatile bool _modelBusy;
    private bool _goAwayPending;
    private DateTimeOffset _goAwayDeadline;

    public LiveState State { get; private set; } = LiveState.Disconnected;
    public string? ResumeHandle { get; private set; }
    public DateTimeOffset ResumeHandleTime { get; private set; }
    public int ConnectionGeneration => _generation;
    public TimeSpan ResumeHandleLifetime { get; set; } = TimeSpan.FromMinutes(110);
    public int MaxReconnectAttempts { get; set; } = 8;
    public TimeSpan SetupTimeout { get; set; } = TimeSpan.FromSeconds(15);
    /// <summary>Overridable for tests.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    public event Action<LiveEvent>? EventReceived;
    public event Action<LiveState>? StateChanged;
    public event Action<LiveCloseKind, string>? Closed;

    public LiveSession(string model, Func<string?> apiKey, Func<string?, JsonObject> setupFactory,
        Func<ILiveTransport>? transportFactory = null, UsageTracker? usage = null, NetworkLedger? ledger = null)
    {
        _model = model;
        _apiKey = apiKey;
        _setupFactory = setupFactory;
        _transportFactory = transportFactory ?? (() => new WebSocketLiveTransport());
        _usage = usage;
        _ledger = ledger;
    }

    public bool IsConnected => State == LiveState.Connected;

    public void ForgetResumeHandle() { ResumeHandle = null; }

    /// <summary>Whether the latest setup attempt asked the server to resume an earlier conversation.</summary>
    private bool _lastSetupResumed;

    public async Task StartAsync(CancellationToken ct)
    {
        _wantConnected = true;
        await ConnectWithRetryAsync(initial: true, ct).ConfigureAwait(false);
    }

    private async Task ConnectWithRetryAsync(bool initial, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(1);
        for (int attempt = 1; _wantConnected; attempt++)
        {
            try
            {
                await ConnectOnceAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { SetState(LiveState.Disconnected); throw; }
            catch (LiveFatalException ex) when (_lastSetupResumed && ex.Kind == LiveCloseKind.Failed)
            {
                // The server no longer knows the conversation we tried to resume (expired / not found). That's not
                // fatal: start a fresh session right away; the setup factory restores continuity from the chat summary.
                Log.Info("live", $"Resume rejected ({ex.Message}); starting a fresh session.");
                ResumeHandle = null;
                if (attempt >= MaxReconnectAttempts) { _wantConnected = false; SetState(LiveState.Disconnected); if (initial) throw; Closed?.Invoke(ex.Kind, ex.Message); return; }
            }
            catch (LiveFatalException ex)
            {
                _wantConnected = false;
                SetState(LiveState.Disconnected);
                if (initial) throw;
                Closed?.Invoke(ex.Kind, ex.Message);
                return;
            }
            catch (Exception ex)
            {
                Log.Warn("live", $"Connect attempt {attempt} failed: {ex.Message}");
                if (_lastSetupResumed && IsResumeRejection(ex.Message))
                {
                    Log.Info("live", "Resumption handle no longer valid; starting a fresh session.");
                    ResumeHandle = null;
                    if (attempt < MaxReconnectAttempts) continue;
                }
                // Right after a stop the server can still hold the old connection for this handle
                // ("already connected to an existing client"). Don't wait for it: start a fresh session at once;
                // the caller's setup factory rebuilds continuity (summary + recent turns) when handle == null.
                if (ResumeHandle is not null && ex.Message.Contains("already connected", StringComparison.OrdinalIgnoreCase))
                {
                    ResumeHandle = null;
                    if (attempt < MaxReconnectAttempts) continue;
                }
                // A stale resumption handle can make setup fail; drop it after the first failure.
                if (attempt == 2) ResumeHandle = null;
                if (attempt >= MaxReconnectAttempts)
                {
                    _wantConnected = false;
                    SetState(LiveState.Disconnected);
                    if (initial) throw;
                    Closed?.Invoke(LiveCloseKind.Failed, ex.Message);
                    return;
                }
                SetState(LiveState.Reconnecting);
                await Delay(delay, ct).ConfigureAwait(false);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
        }
    }

    private async Task ConnectOnceAsync(CancellationToken ct)
    {
        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var key = _apiKey();
            if (string.IsNullOrWhiteSpace(key)) throw new LiveFatalException(LiveCloseKind.AuthError, "No Gemini API key configured.");
            await TearDownTransportAsync().ConfigureAwait(false);
            SetState(State == LiveState.Disconnected ? LiveState.Connecting : LiveState.Reconnecting);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var t = _transportFactory();
            await t.ConnectAsync(new Uri(Endpoint), new Dictionary<string, string> { ["x-goog-api-key"] = key }, ct).ConfigureAwait(false);

            string? handle = ResumeHandle is not null && DateTimeOffset.Now - ResumeHandleTime < ResumeHandleLifetime ? ResumeHandle : null;
            _lastSetupResumed = handle is not null;
            var setup = _setupFactory(handle).ToJsonString();
            await t.SendAsync(setup, ct).ConfigureAwait(false);
            _ledger?.Record("gemini-live:setup", setup.Length);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(SetupTimeout);
            while (true)
            {
                var msg = await t.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                if (msg is null)
                {
                    var code = t.CloseCode; var reason = t.CloseReason ?? "";
                    await t.DisposeAsync().ConfigureAwait(false);
                    throw ClassifyClose(code, reason, duringSetup: true);
                }
                var evs = LiveMessageParser.Parse(msg);
                foreach (var e in evs) if (e is ResumptionUpdateEvent ru) OnResumption(ru);
                if (evs.Any(e => e is SetupCompleteEvent)) break;
            }

            _transport = t;
            _generation++;
            _goAwayPending = false;
            _modelBusy = false;
            Metrics.Record("live.connect_ms", sw.Elapsed.TotalMilliseconds);
            _usage?.RecordLiveSessionStart(_model);
            Log.Info("live", $"Connected to {_model} (gen {_generation}, resumed={(handle is not null)}) in {sw.ElapsedMilliseconds} ms");
            SetState(LiveState.Connected);
            EventReceived?.Invoke(new SetupCompleteEvent());

            _loopCts = new CancellationTokenSource();
            var gen = _generation;
            _ = Task.Run(() => ReceiveLoopAsync(t, gen, _loopCts.Token));
            await FlushPendingAudioAsync().ConfigureAwait(false);
        }
        finally { _connectLock.Release(); }
    }

    /// <summary>Close reasons that mean "that resumption handle/session is gone", not "your request is bad".</summary>
    internal static bool IsResumeRejection(string reason)
    {
        var r = reason.ToLowerInvariant();
        if (r.Contains("api key")) return false;
        return r.Contains("expired") || r.Contains("not found") || r.Contains("resum") || r.Contains("handle") ||
               r.Contains("precondition") || r.Contains("412") || r.Contains("404") || r.Contains("invalid session") ||
               r.Contains("session is not") || r.Contains("no longer");
    }

    private static Exception ClassifyClose(int? code, string reason, bool duringSetup)
    {
        var r = reason.ToLowerInvariant();
        if (r.Contains("api key") && (r.Contains("expired") || r.Contains("renew")))
            return new LiveFatalException(LiveCloseKind.AuthError, "Your Gemini API key has expired. Create a new one at aistudio.google.com/apikey and paste it into Settings.");
        if (r.Contains("api key") || r.Contains("permission") || r.Contains("unauthenticated") || (code == 1008 && (r.Contains("401") || r.Contains("403"))))
            return new LiveFatalException(LiveCloseKind.AuthError, $"Authentication failed: {reason}");
        if (r.Contains("quota") || r.Contains("resource_exhausted") || r.Contains("resource exhausted") || r.Contains("429"))
            return new LiveFatalException(LiveCloseKind.QuotaExceeded, $"Quota exceeded: {reason}");
        if (code == 1007 || (code == 1008 && r.Contains("not found")))
            return new LiveFatalException(LiveCloseKind.Failed, $"Setup rejected ({code}): {reason}");
        return new IOException($"Socket closed during {(duringSetup ? "setup" : "session")} ({code}): {reason}");
    }

    private async Task ReceiveLoopAsync(ILiveTransport t, int gen, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? msg;
                if (_goAwayPending)
                {
                    // reconnect proactively once the model is idle or the deadline approaches
                    if (!_modelBusy || DateTimeOffset.Now >= _goAwayDeadline)
                    {
                        _ = Task.Run(() => ReconnectAsync("GoAway"));
                        return;
                    }
                }
                msg = await t.ReceiveAsync(ct).ConfigureAwait(false);
                if (msg is null)
                {
                    // Superseded or deliberately torn down (stop / reconnect): a late close from an old socket must not
                    // be mistaken for a drop and trigger a reconnect that fights the next session.
                    if (gen != _generation || ct.IsCancellationRequested || !ReferenceEquals(t, _transport)) return;
                    await HandleUnexpectedCloseAsync(t.CloseCode, t.CloseReason ?? "").ConfigureAwait(false);
                    return;
                }
                foreach (var e in LiveMessageParser.Parse(msg))
                {
                    switch (e)
                    {
                        case ResumptionUpdateEvent ru: OnResumption(ru); break;
                        case GoAwayEvent ga:
                            _goAwayPending = true;
                            _goAwayDeadline = DateTimeOffset.Now + (ga.TimeLeft ?? TimeSpan.FromSeconds(10)) - TimeSpan.FromSeconds(3);
                            Log.Info("live", $"GoAway received, time left {ga.TimeLeft}");
                            break;
                        case AudioChunkEvent or ModelTextEvent or OutputTranscriptEvent: _modelBusy = true; break;
                        case TurnCompleteEvent or InterruptedEvent: _modelBusy = false; break;
                        case UsageEvent u: _usage?.RecordLiveUsage(_model, u.Usage); break;
                    }
                    try { EventReceived?.Invoke(e); }
                    catch (Exception ex) { Log.Error("live", "Event handler failed", ex); }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Error("live", "Receive loop crashed", ex);
            if (gen == _generation && _wantConnected && ReferenceEquals(t, _transport)) await HandleUnexpectedCloseAsync(null, ex.Message).ConfigureAwait(false);
        }
    }

    private void OnResumption(ResumptionUpdateEvent ru)
    {
        if (ru.Resumable && !string.IsNullOrEmpty(ru.Handle))
        {
            ResumeHandle = ru.Handle;
            ResumeHandleTime = DateTimeOffset.Now;
        }
    }

    private async Task HandleUnexpectedCloseAsync(int? code, string reason)
    {
        if (!_wantConnected) { SetState(LiveState.Disconnected); return; }
        var lower = reason.ToLowerInvariant();
        if (code == 1008 && lower.Contains("inactivity"))
        {
            Log.Info("live", "Session closed by server due to inactivity.");
            _wantConnected = false;
            SetState(LiveState.Disconnected);
            Closed?.Invoke(LiveCloseKind.IdleTimeout, reason);
            return;
        }
        var classified = ClassifyClose(code, reason, false);
        if (classified is LiveFatalException { Kind: LiveCloseKind.Failed } && IsResumeRejection(reason))
        {
            Log.Warn("live", $"Session ended by server ({code}: {reason}); reconnecting with a fresh session.");
            ResumeHandle = null;
            await ReconnectAsync("session expired").ConfigureAwait(false);
            return;
        }
        if (classified is LiveFatalException fatal)
        {
            _wantConnected = false;
            SetState(LiveState.Disconnected);
            Closed?.Invoke(fatal.Kind, fatal.Message);
            return;
        }
        if (IsResumeRejection(reason))
        {
            Log.Warn("live", $"Session ended by server ({code}: {reason}); reconnecting with a fresh session.");
            ResumeHandle = null;
        }
        else Log.Warn("live", $"Connection dropped ({code}: {reason}); reconnecting with resumption.");
        await ReconnectAsync("drop").ConfigureAwait(false);
    }

    private async Task ReconnectAsync(string why)
    {
        if (!_wantConnected) return;
        Log.Info("live", $"Reconnecting ({why})");
        SetState(LiveState.Reconnecting);
        try { await ConnectWithRetryAsync(initial: false, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { Log.Error("live", "Reconnect failed", ex); }
    }

    private async Task TearDownTransportAsync()
    {
        var old = _transport;
        _transport = null;
        try { _loopCts?.Cancel(); } catch { }
        if (old is not null)
        {
            try { await old.CloseAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            try { await old.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    // ---------------------------------------------------------------- sending

    private async Task<bool> SendRawAsync(JsonObject msg, string category)
    {
        var t = _transport;
        if (t is null || State != LiveState.Connected) return false;
        var json = msg.ToJsonString();
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await t.SendAsync(json, CancellationToken.None).ConfigureAwait(false);
            _ledger?.Record(category, json.Length);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("live", $"Send failed ({category}): {ex.Message}");
            return false;
        }
        finally { _sendLock.Release(); }
    }

    /// <summary>Send 16 kHz mono 16-bit PCM. Buffers up to ~3 s while (re)connecting.</summary>
    public async Task SendAudioAsync(byte[] pcm16k)
    {
        if (State != LiveState.Connected)
        {
            lock (_pendingAudio)
            {
                _pendingAudio.Enqueue(pcm16k);
                _pendingAudioBytes += pcm16k.Length;
                while (_pendingAudioBytes > 16000 * 2 * 3 && _pendingAudio.Count > 0)
                    _pendingAudioBytes -= _pendingAudio.Dequeue().Length;
            }
            return;
        }
        await SendRawAsync(LiveMessages.Audio(pcm16k), "gemini-live:audio").ConfigureAwait(false);
    }

    private async Task FlushPendingAudioAsync()
    {
        byte[][] chunks;
        lock (_pendingAudio)
        {
            chunks = _pendingAudio.ToArray();
            _pendingAudio.Clear();
            _pendingAudioBytes = 0;
        }
        foreach (var c in chunks) await SendRawAsync(LiveMessages.Audio(c), "gemini-live:audio").ConfigureAwait(false);
    }

    public void ClearPendingAudio()
    {
        lock (_pendingAudio) { _pendingAudio.Clear(); _pendingAudioBytes = 0; }
    }

    public Task<bool> SendAudioStreamEndAsync() => SendRawAsync(LiveMessages.AudioStreamEnd(), "gemini-live:control");

    public Task<bool> SendVideoFrameAsync(byte[] jpeg) =>
        State == LiveState.Connected ? SendRawAsync(LiveMessages.Video(jpeg), "gemini-live:video") : Task.FromResult(false);

    public Task<bool> SendTextAsync(string text) => SendRawAsync(LiveMessages.Text(text), "gemini-live:text");

    public Task<bool> SendToolResponsesAsync(IReadOnlyList<FunctionResponsePayload> responses)
    {
        var category = responses.Any(r => r.Images.Count > 0) ? "gemini-live:tool+image" : "gemini-live:tool";
        return SendRawAsync(LiveMessages.ToolResponse(responses), category);
    }

    /// <summary>Gracefully end the conversation. The resumption handle is kept so the next activation can continue it.</summary>
    public async Task StopAsync()
    {
        _wantConnected = false;
        ClearPendingAudio();
        await TearDownTransportAsync().ConfigureAwait(false);
        SetState(LiveState.Disconnected);
        Closed?.Invoke(LiveCloseKind.Requested, "stopped");
    }

    private void SetState(LiveState s)
    {
        if (State == s) return;
        State = s;
        try { StateChanged?.Invoke(s); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        _wantConnected = false;
        await TearDownTransportAsync().ConfigureAwait(false);
    }
}

public sealed class LiveFatalException : Exception
{
    public LiveCloseKind Kind { get; }
    public LiveFatalException(LiveCloseKind kind, string message) : base(message) => Kind = kind;
}
