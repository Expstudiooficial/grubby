using System.Text.Json.Nodes;
using System.Threading.Channels;
using Gruby.Core.Diagnostics;
using Gruby.Core.Gemini.Live;

namespace Gruby.Core.OpenAi;

public sealed class OpenAiLiveOptions
{
    public required Func<string?> ApiKey { get; init; }
    /// <summary>The voice model (OpenAI GPT-Live). Docs: developers.openai.com/api/docs/models/gpt-live-1.2</summary>
    public Func<string> LiveModel { get; init; } = () => "gpt-live-1.2";
    /// <summary>The backend GPT-Live delegates work to (Responses delegation); it calls Gruby's tools.</summary>
    public Func<string> BrainModel { get; init; } = () => "gpt-6.1-terra";
    public Func<string> Voice { get; init; } = () => "marin";
    /// <summary>low | medium | high (fixed for a session).</summary>
    public Func<string> SpeechEagerness { get; init; } = () => "high";
    /// <summary>The raw text WebSocket (swapped in tests).</summary>
    public Func<ILiveTransport> Socket { get; init; } = () => new WebSocketLiveTransport();
    /// <summary>No output for this long (and no tool pending) = Gruby's turn is over. GPT-Live has no "turn done" event.</summary>
    public TimeSpan TurnEndGap { get; init; } = TimeSpan.FromMilliseconds(900);
    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;
    public Action<string, string>? Report { get; init; }
}

/// <summary>
/// Gruby's brain speaks the Gemini Live protocol; this transport translates it to OpenAI's Live API
/// (wss://api.openai.com/v1/live/sessions): GPT-Live does the talking and hands real work to a Responses backend
/// (e.g. gpt-6.1-terra) that calls Gruby's own tools. Tool calls and results go through the same brain code as with
/// Gemini, so the look-before-click gate and result checks still apply.
/// Built from the published docs (Dec 2026); not yet run against the real API.
/// </summary>
public sealed class OpenAiLiveTransport : ILiveTransport
{
    public const string Endpoint = "wss://api.openai.com/v1/live/sessions";

    internal const string Addendum =
        "How you work: you talk; your backend does the work with Gruby's tools. Whenever the user wants something done on the " +
        "computer (open, click, type, look at the screen, files, music, settings…), hand it to the backend immediately and say " +
        "one very short line while it works (\"On it.\" / \"Jasné, idem na to.\"). Never say something worked until the " +
        "backend's result shows it did; if it failed, say so plainly and what you'll try next.";

    private readonly OpenAiLiveOptions _o;
    private readonly Channel<string> _out = Channel.CreateUnbounded<string>();
    private readonly CancellationTokenSource _life = new();
    private readonly object _lock = new();
    private readonly HashSet<string> _pendingCalls = new();
    private readonly Upsampler _up = new();
    private ILiveTransport? _sock;
    private Task? _reader, _ticker;
    private bool _started;
    private int _eventN;
    private byte[]? _lastFrame;
    private DateTimeOffset _lastFrameAt;
    // turn / playback bookkeeping
    private bool _speaking;
    private DateTimeOffset _lastOutputAt, _lastAudioAt, _playbackUntil, _heardDuringPlaybackAt;

    public int? CloseCode { get; private set; }
    public string? CloseReason { get; private set; }

    public OpenAiLiveTransport(OpenAiLiveOptions options) { _o = options; }

    // ===================================================================== ILiveTransport

    public async Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        // uri/headers are the Gemini ones from the brain: ignored. The OpenAI key goes only to OpenAI.
        var key = _o.ApiKey();
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("No OpenAI API key. Add one in Settings → AI provider.");
        _sock = _o.Socket();
        await _sock.ConnectAsync(new Uri(Endpoint), new Dictionary<string, string> { ["Authorization"] = "Bearer " + key.Trim() }, ct)
            .ConfigureAwait(false);
        _reader = Task.Run(ReadLoopAsync);
        _ticker = Task.Run(TickLoopAsync);
    }

    public async Task SendAsync(string json, CancellationToken ct)
    {
        JsonObject? root;
        try { root = JsonNode.Parse(json) as JsonObject; } catch { return; }
        if (root is null || _sock is null) return;

        if (root["setup"] is JsonObject setup)
        {
            await SendEventAsync(BuildSessionStart(setup), ct).ConfigureAwait(false);
        }
        else if (root["realtimeInput"] is JsonObject ri)
        {
            if (ri["audio"]?["data"] is JsonValue a && Volatile.Read(ref _started))
            {
                var pcm24 = _up.Process(Convert.FromBase64String(a.GetValue<string>()));
                if (pcm24.Length > 0)
                    await SendEventAsync(new JsonObject { ["type"] = "session.input_audio.append", ["audio"] = Convert.ToBase64String(pcm24) }, ct)
                        .ConfigureAwait(false);
            }
            if (ri["video"]?["data"] is JsonValue v)
                lock (_lock) { _lastFrame = Convert.FromBase64String(v.GetValue<string>()); _lastFrameAt = _o.Now(); }
            if (ri["text"] is JsonValue t && t.GetValue<string>() is { Length: > 0 } text)
            {
                // Typed text goes to the backend as a user message; GPT-Live voices what comes back.
                await SendEventAsync(ItemCreate(new JsonObject
                {
                    ["type"] = "message", ["role"] = "user",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = text }),
                }), ct).ConfigureAwait(false);
                await SendEventAsync(new JsonObject { ["type"] = "response.create" }, ct).ConfigureAwait(false);
            }
            // audioStreamEnd: GPT-Live detects turns itself.
        }
        else if (root["toolResponse"]?["functionResponses"] is JsonArray frs)
        {
            var images = new List<JsonObject>();
            foreach (var fr in frs.OfType<JsonObject>())
            {
                var id = fr["id"]?.GetValue<string>() ?? "";
                lock (_lock) _pendingCalls.Remove(id);
                var resp = fr["response"]?.ToJsonString() ?? "{}";
                await SendEventAsync(ItemCreate(new JsonObject { ["type"] = "function_call_output", ["call_id"] = id, ["output"] = resp }), ct)
                    .ConfigureAwait(false);
                if (fr["parts"] is JsonArray parts)
                    foreach (var p in parts.OfType<JsonObject>())
                        if (p["inlineData"] is JsonObject img && img["data"] is JsonValue d)
                            images.Add(new JsonObject
                            {
                                ["type"] = "input_image",
                                ["image_url"] = $"data:{img["mimeType"]?.GetValue<string>() ?? "image/jpeg"};base64,{d.GetValue<string>()}",
                            });
            }
            if (images.Count > 0)
            {
                // The screenshot the tool took, so the backend sees what Gruby sees.
                var content = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = "(screenshot from the tool result above)" });
                foreach (var i in images) content.Add(i);
                await SendEventAsync(ItemCreate(new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = content }), ct)
                    .ConfigureAwait(false);
            }
            bool allIn;
            lock (_lock) allIn = _pendingCalls.Count == 0;
            // "Appending an item alone does not resume the backend": one response.create once every call has its output.
            if (allIn) await SendEventAsync(new JsonObject { ["type"] = "response.create" }, ct).ConfigureAwait(false);
        }
    }

    public async Task<string?> ReceiveAsync(CancellationToken ct)
    {
        try
        {
            if (await _out.Reader.WaitToReadAsync(ct).ConfigureAwait(false) && _out.Reader.TryRead(out var msg)) return msg;
        }
        catch (ChannelClosedException) { }
        return null;
    }

    public async Task CloseAsync(CancellationToken ct)
    {
        if (_sock is not null && !_life.IsCancellationRequested)
            try { await SendEventAsync(new JsonObject { ["type"] = "session.close" }, ct).ConfigureAwait(false); } catch { }
        Shutdown(1000, "closed");
        if (_sock is not null) try { await _sock.CloseAsync(ct).ConfigureAwait(false); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        Shutdown(1000, "disposed");
        foreach (var t in new[] { _reader, _ticker })
            if (t is not null) try { await t.ConfigureAwait(false); } catch { }
        if (_sock is not null) await _sock.DisposeAsync().ConfigureAwait(false);
        _life.Dispose();
    }

    // ===================================================================== outgoing

    internal JsonObject BuildSessionStart(JsonObject setup)
    {
        var sys = setup["systemInstruction"]?["parts"]?[0]?["text"]?.GetValue<string>() ?? "";
        var tools = new JsonArray();
        if (setup["tools"] is JsonArray ts)
            foreach (var decl in ts.OfType<JsonObject>().SelectMany(t => (t["functionDeclarations"] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>()))
                tools.Add(ToOpenAiTool(decl));
        var eager = _o.SpeechEagerness() is "low" or "medium" or "high" ? _o.SpeechEagerness() : "high";
        return new JsonObject
        {
            ["type"] = "session.start",
            ["session"] = new JsonObject
            {
                ["model"] = _o.LiveModel(),
                ["instructions"] = (sys + "\n\n" + Addendum).Trim(),
                ["speech_eagerness"] = eager,
                ["audio"] = new JsonObject
                {
                    ["format"] = new JsonObject { ["type"] = "audio/pcm", ["rate"] = 24000 },
                    ["output"] = new JsonObject { ["voice"] = _o.Voice() },
                },
                ["delegation"] = new JsonObject
                {
                    ["type"] = "responses",
                    ["responses"] = new JsonObject { ["model"] = _o.BrainModel(), ["tools"] = tools, ["tool_choice"] = "auto" },
                },
            },
        };
    }

    /// <summary>Gemini function declaration → Responses API function tool (JSON Schema types are lower-case there).</summary>
    internal static JsonObject ToOpenAiTool(JsonObject decl)
    {
        var parameters = decl["parameters"] is JsonObject p ? LowerTypes((JsonObject)p.DeepClone())
            : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
        return new JsonObject
        {
            ["type"] = "function",
            ["name"] = decl["name"]?.GetValue<string>() ?? "",
            ["description"] = decl["description"]?.GetValue<string>() ?? "",
            ["parameters"] = parameters,
        };
    }

    private static JsonObject LowerTypes(JsonObject o)
    {
        foreach (var (k, v) in o.ToList())
        {
            if (k == "type" && v is JsonValue tv && tv.TryGetValue<string>(out var s)) o[k] = s.ToLowerInvariant();
            else if (v is JsonObject child) LowerTypes(child);
            else if (v is JsonArray arr) foreach (var item in arr.OfType<JsonObject>()) LowerTypes(item);
        }
        return o;
    }

    private static JsonObject ItemCreate(JsonObject item) => new() { ["type"] = "response.item.create", ["item"] = item };

    private Task SendEventAsync(JsonObject ev, CancellationToken ct)
    {
        ev["event_id"] = "gruby_" + Interlocked.Increment(ref _eventN);
        return _sock!.SendAsync(ev.ToJsonString(), ct);
    }

    // ===================================================================== incoming

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_life.IsCancellationRequested)
            {
                var msg = await _sock!.ReceiveAsync(_life.Token).ConfigureAwait(false);
                if (msg is null) { Shutdown(_sock.CloseCode ?? 1006, _sock.CloseReason ?? "OpenAI connection lost"); return; }
                try { Handle(msg); }
                catch (Exception ex) when (ex is FormatException or InvalidOperationException or System.Text.Json.JsonException)
                { Log.Warn("openai", "Unreadable event: " + ex.Message); }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Shutdown(1006, "OpenAI connection failed: " + ex.Message); }
    }

    internal void Handle(string msg)
    {
        if (JsonNode.Parse(msg) is not JsonObject ev) return;
        var now = _o.Now();
        switch (ev["type"]?.GetValue<string>())
        {
            case "session.started":
                Volatile.Write(ref _started, true);
                Emit(new JsonObject { ["setupComplete"] = new JsonObject() });
                Report("session", "OpenAI Live session started");
                break;
            case "session.output_audio.delta" when ev["delta"] is JsonValue d:
            {
                var b64 = d.GetValue<string>();
                lock (_lock)
                {
                    _speaking = true; _lastOutputAt = _lastAudioAt = now;
                    var secs = b64.Length * 3 / 4 / 48000.0; // 24 kHz mono 16-bit
                    _playbackUntil = (_playbackUntil > now ? _playbackUntil : now) + TimeSpan.FromSeconds(secs);
                }
                Emit(ServerContent(new JsonObject
                {
                    ["modelTurn"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject
                    {
                        ["inlineData"] = new JsonObject { ["mimeType"] = "audio/pcm;rate=24000", ["data"] = b64 },
                    }) },
                }));
                break;
            }
            case "session.output_transcript.delta" when ev["delta"] is JsonValue d:
                lock (_lock) { _speaking = true; _lastOutputAt = now; }
                Emit(ServerContent(new JsonObject { ["outputTranscription"] = new JsonObject { ["text"] = d.GetValue<string>() } }));
                break;
            case "session.input_transcript.delta" when ev["delta"] is JsonValue d:
                lock (_lock) if (now < _playbackUntil && _heardDuringPlaybackAt == default) _heardDuringPlaybackAt = now;
                Emit(ServerContent(new JsonObject { ["inputTranscription"] = new JsonObject { ["text"] = d.GetValue<string>() } }));
                break;
            case "response.event" when ev["event"] is JsonObject inner:
                HandleBackend(inner);
                break;
            case "error":
            {
                var code = ev["error"]?["code"]?.GetValue<string>() ?? "";
                var type = ev["error"]?["type"]?.GetValue<string>() ?? "";
                var text = ev["error"]?["message"]?.GetValue<string>() ?? code;
                Log.Warn("openai", $"error {type}/{code}: {text}");
                Report("error", $"{code} {text}".Trim());
                if (type.Contains("auth", StringComparison.OrdinalIgnoreCase) || code.Contains("api_key", StringComparison.OrdinalIgnoreCase))
                    Shutdown(1008, "OpenAI rejected the API key: " + text);
                else if (code.Contains("quota", StringComparison.OrdinalIgnoreCase) || code.Contains("rate_limit", StringComparison.OrdinalIgnoreCase))
                    Shutdown(1011, "OpenAI quota or rate limit: " + text);
                break;
            }
            case "session.closed":
                Shutdown(1000, "OpenAI closed the session: " + (ev["reason"]?.GetValue<string>() ?? "no reason given"));
                break;
        }
    }

    private void HandleBackend(JsonObject inner)
    {
        switch (inner["type"]?.GetValue<string>())
        {
            case "response.output_item.done" when inner["item"] is JsonObject item && item["type"]?.GetValue<string>() == "function_call":
            {
                var callId = item["call_id"]?.GetValue<string>() ?? item["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N");
                var name = item["name"]?.GetValue<string>() ?? "";
                JsonObject args;
                try { args = JsonNode.Parse(item["arguments"]?.GetValue<string>() is { Length: > 0 } s ? s : "{}") as JsonObject ?? new(); }
                catch (System.Text.Json.JsonException) { args = new JsonObject(); }
                lock (_lock) { _pendingCalls.Add(callId); _speaking = true; _lastOutputAt = _o.Now(); }
                Emit(new JsonObject
                {
                    ["toolCall"] = new JsonObject { ["functionCalls"] = new JsonArray(new JsonObject
                    {
                        ["id"] = callId, ["name"] = name, ["args"] = args,
                    }) },
                });
                break;
            }
            case "response.failed" or "error":
                Report("backend", inner.ToJsonString());
                Log.Warn("openai", "Backend: " + inner.ToJsonString());
                break;
        }
    }

    /// <summary>Synthesizes what GPT-Live doesn't send: "turn complete" after a quiet gap, and "interrupted" when the user
    /// talks over audio that is still playing and the model stops sending more.</summary>
    private async Task TickLoopAsync()
    {
        try
        {
            while (!_life.IsCancellationRequested)
            {
                await Task.Delay(150, _life.Token).ConfigureAwait(false);
                Tick();
            }
        }
        catch (OperationCanceledException) { }
    }

    internal void Tick()
    {
        var now = _o.Now();
        bool interrupt = false, done = false;
        lock (_lock)
        {
            if (_heardDuringPlaybackAt != default && _lastAudioAt < _heardDuringPlaybackAt
                && now - _heardDuringPlaybackAt > TimeSpan.FromMilliseconds(400) && now < _playbackUntil)
            {
                interrupt = true; _playbackUntil = now; _heardDuringPlaybackAt = default;
            }
            else if (_heardDuringPlaybackAt != default && (now >= _playbackUntil || _lastAudioAt >= _heardDuringPlaybackAt))
                _heardDuringPlaybackAt = default; // the model kept talking (a backchannel) or playback ended
            if (_speaking && _pendingCalls.Count == 0 && now - _lastOutputAt > _o.TurnEndGap) { _speaking = false; done = true; }
        }
        if (interrupt) Emit(ServerContent(new JsonObject { ["interrupted"] = true }));
        if (done) Emit(ServerContent(new JsonObject { ["turnComplete"] = true }));
    }

    private static JsonObject ServerContent(JsonObject inner) => new() { ["serverContent"] = inner };
    private void Emit(JsonObject msg) => _out.Writer.TryWrite(msg.ToJsonString());
    private void Report(string kind, string text) => _o.Report?.Invoke("openai." + kind, text);

    private void Shutdown(int code, string reason)
    {
        if (_life.IsCancellationRequested) return;
        CloseCode ??= code;
        CloseReason ??= reason;
        try { _life.Cancel(); } catch (ObjectDisposedException) { }
        _out.Writer.TryComplete();
    }

    /// <summary>16 kHz → 24 kHz mono PCM16, linear, continuous across chunks.</summary>
    internal sealed class Upsampler
    {
        private short _prev;
        private double _pos;
        public byte[] Process(byte[] pcm16k)
        {
            int n = pcm16k.Length / 2;
            if (n == 0) return Array.Empty<byte>();
            var outp = new List<short>(n * 3 / 2 + 2);
            double pos = _pos;
            while (pos <= n - 1)
            {
                int i = (int)Math.Floor(pos);
                double f = pos - i;
                short a = i < 0 ? _prev : BitConverter.ToInt16(pcm16k, i * 2);
                short b = BitConverter.ToInt16(pcm16k, (i + 1) * 2 > pcm16k.Length - 2 ? pcm16k.Length - 2 : (i + 1) * 2);
                outp.Add((short)Math.Round(a + (b - a) * f));
                pos += 2.0 / 3.0;
            }
            _pos = pos - n;
            _prev = BitConverter.ToInt16(pcm16k, (n - 1) * 2);
            var bytes = new byte[outp.Count * 2];
            for (int k = 0; k < outp.Count; k++) BitConverter.TryWriteBytes(bytes.AsSpan(k * 2), outp[k]);
            return bytes;
        }
    }
}
