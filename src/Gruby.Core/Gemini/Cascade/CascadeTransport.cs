using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Gruby.Core.Audio;
using Gruby.Core.Diagnostics;
using Gruby.Core.Gemini.Live;

namespace Gruby.Core.Gemini.Cascade;

/// <summary>What the cascade needs from the outside world (the Gemini REST API in the app, fakes in tests).</summary>
public interface ICascadeBackend
{
    /// <summary>Streamed generateContent; throws <see cref="GeminiApiException"/> on API errors.</summary>
    Task StreamAsync(string model, JsonObject request, Action<JsonObject> onChunk, CancellationToken ct);
    /// <summary>Speech for one sentence: 24 kHz mono 16-bit PCM.</summary>
    Task<byte[]> SpeakAsync(string text, string voice, CancellationToken ct);
}

public sealed class GeminiCascadeBackend : ICascadeBackend
{
    private readonly GeminiRestClient _rest;
    private readonly Func<string> _speechModel;
    public GeminiCascadeBackend(GeminiRestClient rest, Func<string> speechModel) { _rest = rest; _speechModel = speechModel; }
    public Task StreamAsync(string model, JsonObject request, Action<JsonObject> onChunk, CancellationToken ct) =>
        _rest.StreamGenerateContentAsync(model, request, onChunk, ct);
    public Task<byte[]> SpeakAsync(string text, string voice, CancellationToken ct) =>
        _rest.SpeakAsync(_speechModel(), text, voice, "casual, warm and expressive, like a friend talking", ct);
}

public sealed class CascadeOptions
{
    public required ICascadeBackend Backend { get; init; }
    public required ModelLadder Ladder { get; init; }
    /// <summary>low | medium | high (only sent to models that take a thinking level).</summary>
    public Func<string> Thinking { get; init; } = () => "low";
    /// <summary>Offline voices, tried in order when the cloud voice can't speak (e.g. a bundled neural voice, then Windows).
    /// Each returns 24 kHz mono 16-bit PCM or null.</summary>
    public IReadOnlyList<Func<string, CancellationToken, Task<byte[]?>>> LocalVoices { get; init; } = Array.Empty<Func<string, CancellationToken, Task<byte[]?>>>();
    /// <summary>false = skip the cloud voice and speak with the local one (saves quota).</summary>
    public Func<bool> CloudVoice { get; init; } = () => true;
    /// <summary>Tool rounds per answer before Gruby has to talk to the user again.</summary>
    public int MaxHops { get; init; } = 60;
    /// <summary>Conversation turns kept word-for-word (older ones live on in the chat summary).</summary>
    public int MaxTurns { get; init; } = 40;
    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;
    /// <summary>Raised when the cloud voice gives up for a while and a local voice takes over (or comes back).</summary>
    public Action<string>? Notice { get; init; }
}

/// <summary>
/// Gruby's own real-time conversation engine around a regular (non-Live) Gemini model such as Gemini 4 Hydrogen.
/// It speaks the Live API's wire protocol towards <see cref="LiveSession"/>, so the rest of Gruby doesn't change:
/// <list type="bullet">
/// <item>listening and turn-taking are local (an adaptive voice detector cuts the microphone stream into utterances),</item>
/// <item>barge-in: the user talking over Gruby stops him at once (and cancels tools that were waiting),</item>
/// <item>each utterance goes to the model as audio together with the newest screen frames (he always sees the screen),</item>
/// <item>the answer streams back, sentence by sentence, into a voice (Gemini TTS, else an offline voice),</item>
/// <item>function calls go out as Live tool calls and their results come back into the same answer,</item>
/// <item>when a model runs out of quota the next one on the <see cref="ModelLadder"/> answers instead; when all are out,
/// the transport closes so the session reconnects to Gemini Live.</item>
/// </list>
/// </summary>
public sealed class CascadeTransport : ILiveTransport
{
    /// <summary>Close reason that makes the session reconnect (to Gemini Live, since the ladder is empty).</summary>
    public const string HandOffReason = "cascade: all brain models are resting, handing over to Gemini Live";

    private readonly CascadeOptions _o;
    private readonly Channel<string> _out = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _life = new();
    private readonly object _lock = new();
    private readonly LinkedList<Input> _inputs = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly UtteranceSegmenter _seg = new();
    private readonly List<(DateTimeOffset at, byte[] jpeg)> _frames = new();
    private readonly Dictionary<string, TaskCompletionSource<JsonObject>> _pendingTools = new();
    private readonly List<List<JsonObject>> _turns = new(); // history, one list of contents per finished turn
    private CancellationTokenSource? _turnCts;
    private volatile bool _turnActive;
    private DateTimeOffset _speakingUntil;
    private DateTimeOffset _cloudVoiceRestsUntil;
    private string _system = "";
    private JsonArray? _tools;
    private string _voice = "Puck";
    private Task? _worker;

    public int? CloseCode { get; private set; }
    public string? CloseReason { get; private set; }

    public CascadeTransport(CascadeOptions options)
    {
        _o = options;
        _seg.SpeechStarted += OnSpeechStarted;
        _seg.Utterance += pcm => Enqueue(Input.FromVoice(pcm), front: true);
    }

    private abstract record Input
    {
        public sealed record VoiceInput(byte[] Pcm16k) : Input;
        public sealed record TextInput(string Text) : Input;
        public static Input FromVoice(byte[] pcm) => new VoiceInput(pcm);
        public static Input FromText(string t) => new TextInput(t);
    }

    // ===================================================================== ILiveTransport

    public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        _worker = Task.Run(WorkerAsync);
        return Task.CompletedTask;
    }

    public Task SendAsync(string json, CancellationToken ct)
    {
        JsonObject? root;
        try { root = JsonNode.Parse(json) as JsonObject; } catch { return Task.CompletedTask; }
        if (root is null) return Task.CompletedTask;
        if (root["setup"] is JsonObject setup)
        {
            OnSetup(setup);
            Emit(new JsonObject { ["setupComplete"] = new JsonObject() });
        }
        else if (root["realtimeInput"] is JsonObject ri)
        {
            if (ri["audio"]?["data"] is JsonValue a) _seg.Feed(Convert.FromBase64String(a.GetValue<string>()), _o.Now());
            if (ri["video"]?["data"] is JsonValue v) AddFrame(Convert.FromBase64String(v.GetValue<string>()));
            if (ri["audioStreamEnd"]?.GetValue<bool>() == true) _seg.ForceEnd();
            if (ri["text"] is JsonValue t && t.GetValue<string>() is { Length: > 0 } text) Enqueue(Input.FromText(text), front: false);
        }
        else if (root["toolResponse"]?["functionResponses"] is JsonArray frs)
        {
            foreach (var fr in frs.OfType<JsonObject>())
            {
                var id = fr["id"]?.GetValue<string>() ?? "";
                TaskCompletionSource<JsonObject>? tcs;
                lock (_lock) { if (_pendingTools.Remove(id, out tcs)) { } }
                tcs?.TrySetResult(fr);
            }
        }
        return Task.CompletedTask;
    }

    public async Task<string?> ReceiveAsync(CancellationToken ct)
    {
        try
        {
            if (await _out.Reader.WaitToReadAsync(ct).ConfigureAwait(false) && _out.Reader.TryRead(out var msg)) return msg;
        }
        catch (ChannelClosedException) { }
        return null; // closed: CloseCode/CloseReason say why
    }

    public Task CloseAsync(CancellationToken ct) { Shutdown(1000, "closed"); return Task.CompletedTask; }

    public async ValueTask DisposeAsync()
    {
        Shutdown(1000, "disposed");
        if (_worker is not null) try { await _worker.ConfigureAwait(false); } catch { }
        _life.Dispose();
    }

    private void Shutdown(int code, string reason)
    {
        if (_life.IsCancellationRequested) return;
        CloseCode ??= code;
        CloseReason ??= reason;
        try { _life.Cancel(); } catch (ObjectDisposedException) { }
        lock (_lock) { foreach (var t in _pendingTools.Values) t.TrySetCanceled(); _pendingTools.Clear(); }
        _out.Writer.TryComplete();
    }

    // ===================================================================== input

    private void OnSetup(JsonObject setup)
    {
        var sys = setup["systemInstruction"]?["parts"]?[0]?["text"]?.GetValue<string>() ?? "";
        _system = sys + "\n\n" + Addendum;
        _voice = setup["generationConfig"]?["speechConfig"]?["voiceConfig"]?["prebuiltVoiceConfig"]?["voiceName"]?.GetValue<string>() ?? "Puck";
        if (setup["realtimeInputConfig"]?["automaticActivityDetection"]?["silenceDurationMs"] is JsonValue sil)
            _seg.SilenceMs = Math.Clamp(sil.GetValue<int>(), 400, 4000);
        var decls = new JsonArray();
        foreach (var t in setup["tools"]?.AsArray() ?? new JsonArray())
            foreach (var f in t?["functionDeclarations"]?.AsArray() ?? new JsonArray())
                if (f is JsonObject fo)
                {
                    var copy = (JsonObject)fo.DeepClone();
                    copy.Remove("behavior"); // Live-only field
                    decls.Add(copy);
                }
        _tools = decls.Count == 0 ? null : new JsonArray(new JsonObject { ["functionDeclarations"] = decls });
    }

    /// <summary>How the cascade differs from Live, told to the model once (appended to Gruby's instructions).</summary>
    internal const string Addendum = """
        VOICE PIPELINE (how you hear and speak right now)
        - The user's speech reaches you as audio. Start EVERY reply to audio with exactly what the user said, in the language
          they spoke, inside ⟦ ⟧, e.g. ⟦open spotify and play avicii⟧, then your answer (and/or tool calls). If the audio was
          only noise, music, a video playing or someone not talking to you, reply with just ⟦⟧ and nothing else.
        - Everything you write after ⟦…⟧ is spoken aloud by your voice. Write it the way you'd say it: no markdown, no lists,
          no emoji, no code, no URLs. Short sentences sound best. Use the same language as the user.
        - Images labelled "the user's screen" are live screen frames (newest last). Use them like your eyes: you always see
          what they're doing, without having to ask.
        - Your tool calls run on the user's PC and their results come back to you in the same turn; chain as many as the job needs.
        """;

    private void AddFrame(byte[] jpeg)
    {
        lock (_lock)
        {
            _frames.Add((_o.Now(), jpeg));
            var cutoff = _o.Now() - TimeSpan.FromSeconds(20);
            _frames.RemoveAll(f => f.at < cutoff);
            while (_frames.Count > 4) _frames.RemoveAt(0);
        }
    }

    private void Enqueue(Input input, bool front)
    {
        lock (_lock) { if (front) _inputs.AddFirst(input); else _inputs.AddLast(input); }
        _signal.Release();
    }

    /// <summary>The user started talking: if Gruby is answering or still speaking, stop him (barge-in).</summary>
    private void OnSpeechStarted()
    {
        var now = _o.Now();
        CancellationTokenSource? cts;
        string[] cancelled;
        lock (_lock)
        {
            if (!_turnActive && now >= _speakingUntil) return;
            cts = _turnCts;
            cancelled = _pendingTools.Keys.ToArray();
            foreach (var t in _pendingTools.Values) t.TrySetCanceled();
            _pendingTools.Clear();
            _speakingUntil = now;
        }
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        if (cancelled.Length > 0)
            Emit(new JsonObject { ["toolCallCancellation"] = new JsonObject { ["ids"] = new JsonArray(cancelled.Select(i => (JsonNode)i).ToArray()) } });
        Emit(new JsonObject { ["serverContent"] = new JsonObject { ["interrupted"] = true } });
    }

    // ===================================================================== turns

    private async Task WorkerAsync()
    {
        var life = _life.Token;
        while (!life.IsCancellationRequested)
        {
            try { await _signal.WaitAsync(life).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            Input? input;
            lock (_lock)
            {
                input = _inputs.First?.Value;
                if (input is not null) _inputs.RemoveFirst();
            }
            if (input is null) continue;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(life);
            lock (_lock) { _turnCts = cts; _turnActive = true; }
            try { await RunTurnAsync(input, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { } // barge-in or shutdown
            catch (OperationCanceledException ex) { await FailTurnAsync("the brain took too long to answer", ex).ConfigureAwait(false); } // HTTP timeout
            catch (Exception ex) { await FailTurnAsync(ex is GeminiApiException g ? $"{g.StatusCode} {g.Message}" : ex.Message, ex).ConfigureAwait(false); }
            finally { lock (_lock) { _turnCts = null; _turnActive = false; } }
        }
    }

    /// <summary>A turn died: never leave the user in silence. Say so out loud (offline voice if needed) and end the turn.</summary>
    private async Task FailTurnAsync(string why, Exception ex)
    {
        Log.Error("cascade", "Turn failed: " + why, ex);
        _o.Notice?.Invoke("🧠 No answer: " + why);
        if (_life.IsCancellationRequested) return;
        try
        {
            var speech = new Speaker(this, _life.Token);
            speech.Add("Sorry, my brain didn't answer that time. Say it again?");
            await speech.DrainAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or GeminiApiException or IOException) { }
        EmitTurnComplete();
    }

    /// <summary>One user turn: their words (+ screen) in, as many model/tool rounds as needed, spoken answer out.</summary>
    private async Task RunTurnAsync(Input input, CancellationToken ct)
    {
        var turn = new List<JsonObject>();
        var userParts = new JsonArray();
        bool voice = input is Input.VoiceInput;
        if (input is Input.VoiceInput vi)
        {
            userParts.Add(new JsonObject { ["text"] = "(the user, speaking:)" });
            userParts.Add(new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = "audio/wav", ["data"] = Convert.ToBase64String(Wav.FromPcm16(vi.Pcm16k, 16000)) } });
        }
        else if (input is Input.TextInput ti) userParts.Add(new JsonObject { ["text"] = ti.Text });
        List<byte[]> frames;
        lock (_lock) frames = _frames.Where(f => _o.Now() - f.at < TimeSpan.FromSeconds(12)).Select(f => f.jpeg).ToList();
        if (frames.Count > 0)
        {
            userParts.Add(new JsonObject { ["text"] = frames.Count == 1 ? "(the user's screen right now:)" : $"(the user's screen, last {frames.Count} frames, newest last:)" });
            foreach (var f in frames) userParts.Add(new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = "image/jpeg", ["data"] = Convert.ToBase64String(f) } });
        }
        var userContent = new JsonObject { ["role"] = "user", ["parts"] = userParts };
        turn.Add(userContent);

        var speech = new Speaker(this, ct);
        var heard = new HeardParser(true); // a ⟦…⟧ prefix is never read out, even when the model adds one to a typed message
        string? transcript = null;
        var spoken = new StringBuilder();
        bool interrupted = false;
        try
        {
            for (int hop = 0; hop < _o.MaxHops; hop++)
            {
                var (modelContent, calls) = await GenerateAsync(turn, heard, speech, spoken, ct).ConfigureAwait(false);
                if (modelContent is null) return; // handed over to Gemini Live
                if (transcript is null && heard.Transcript is { } said)
                {
                    transcript = said;
                    if (voice && said.Length > 0) Emit(new JsonObject { ["serverContent"] = new JsonObject { ["inputTranscription"] = new JsonObject { ["text"] = said } } });
                }
                turn.Add(modelContent);
                if (calls.Count == 0) break;
                // tools: out as a Live tool call, wait for every result (or the user talking over him)
                await speech.DrainAsync().ConfigureAwait(false);
                speech = new Speaker(this, ct);
                var waits = new List<(JsonObject call, Task<JsonObject> result)>();
                var wire = new JsonArray();
                lock (_lock)
                    foreach (var c in calls)
                    {
                        var id = c["id"]?.GetValue<string>() is { Length: > 0 } given ? given : "c" + Guid.NewGuid().ToString("N")[..12];
                        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
                        _pendingTools[id] = tcs;
                        waits.Add((c, tcs.Task));
                        wire.Add(new JsonObject { ["id"] = id, ["name"] = c["name"]?.DeepClone(), ["args"] = c["args"]?.DeepClone() ?? new JsonObject() });
                    }
                Emit(new JsonObject { ["toolCall"] = new JsonObject { ["functionCalls"] = wire } });
                var responses = new JsonArray();
                foreach (var (call, result) in waits)
                {
                    var fr = await result.WaitAsync(ct).ConfigureAwait(false);
                    var resp = fr["response"] as JsonObject ?? new JsonObject();
                    resp = (JsonObject)resp.DeepClone();
                    resp.Remove("scheduling"); // Live-only
                    var part = new JsonObject { ["name"] = call["name"]?.DeepClone(), ["response"] = resp };
                    if (call["id"] is JsonValue cid) part["id"] = cid.DeepClone();
                    if (fr["parts"] is JsonArray media && media.Count > 0) part["parts"] = media.DeepClone();
                    responses.Add(new JsonObject { ["functionResponse"] = part });
                }
                turn.Add(new JsonObject { ["role"] = "user", ["parts"] = responses });
            }
            await speech.DrainAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { interrupted = true; throw; }
        finally
        {
            if (transcript is null && heard.Transcript is { } late) transcript = late;
            if (!voice) transcript = null;
            Remember(turn, transcript, voice, interrupted ? spoken.ToString() : null);
        }
        Emit(new JsonObject { ["serverContent"] = new JsonObject { ["generationComplete"] = true } });
        EmitTurnComplete();
    }

    /// <summary>One model round, streamed: text goes to the voice as it arrives. Walks down the ladder on quota errors.</summary>
    private async Task<(JsonObject? content, List<JsonObject> calls)> GenerateAsync(List<JsonObject> turn, HeardParser heard, Speaker speech, StringBuilder spoken, CancellationToken ct)
    {
        while (true)
        {
            var model = _o.Ladder.Current;
            if (model is null)
            {
                // the last line of defence: Gemini Live (the session reconnects; the factory now picks Live)
                Shutdown(1011, HandOffReason);
                return (null, new List<JsonObject>());
            }
            var request = BuildRequest(model, turn);
            var parts = new JsonArray();
            var calls = new List<JsonObject>();
            bool anyOutput = false;
            try
            {
                await _o.Backend.StreamAsync(model, request, chunk =>
                {
                    if (chunk["usageMetadata"] is JsonObject um) Emit(new JsonObject { ["usageMetadata"] = um.DeepClone() });
                    foreach (var p in chunk["candidates"]?[0]?["content"]?["parts"]?.AsArray() ?? new JsonArray())
                    {
                        if (p is not JsonObject po) continue;
                        anyOutput = true;
                        parts.Add(po.DeepClone()); // verbatim, thought signatures included (required by thinking models)
                        if (po["functionCall"] is JsonObject fc) calls.Add(fc);
                        else if (po["text"] is JsonValue tv && po["thought"]?.GetValue<bool>() != true)
                        {
                            var say = heard.Feed(tv.GetValue<string>());
                            if (say.Length > 0) { spoken.Append(say); speech.Add(say); }
                        }
                    }
                }, ct).ConfigureAwait(false);
            }
            catch (GeminiApiException ex) when (!anyOutput && !ct.IsCancellationRequested)
            {
                if (ex.IsAuthError) { Shutdown(1008, "API key rejected: " + ex.Message); throw new OperationCanceledException(); }
                _o.Ladder.Failed(model, ex);
                continue; // same turn, next model
            }
            var rest = heard.Flush();
            if (rest.Length > 0) { spoken.Append(rest); speech.Add(rest); }
            speech.FlushSentence();
            if (parts.Count == 0) parts.Add(new JsonObject { ["text"] = "" });
            return (new JsonObject { ["role"] = "model", ["parts"] = parts }, calls);
        }
    }

    internal JsonObject BuildRequest(string model, List<JsonObject> turn)
    {
        var contents = new JsonArray();
        lock (_lock)
            foreach (var t in _turns) foreach (var c in t) contents.Add(c.DeepClone());
        foreach (var c in turn) contents.Add(c.DeepClone());
        var gen = new JsonObject();
        if (TakesThinkingLevel(model)) gen["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = _o.Thinking() };
        var req = new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = _system }) },
            ["contents"] = contents,
            ["generationConfig"] = gen,
        };
        if (_tools is not null) req["tools"] = _tools.DeepClone();
        return req;
    }

    /// <summary>Models whose docs list thinking levels low/medium/high (Hydrogen, 3.8 Flash and newer Flash/Gemini 4).</summary>
    internal static bool TakesThinkingLevel(string model) =>
        model.Contains("hydrogen", StringComparison.OrdinalIgnoreCase) || model.Contains("carbon", StringComparison.OrdinalIgnoreCase) ||
        model.Contains("neon", StringComparison.OrdinalIgnoreCase) || model.Contains("3.8-flash", StringComparison.OrdinalIgnoreCase) && !model.Contains("lite", StringComparison.OrdinalIgnoreCase);

    /// <summary>Keep the finished turn as compact history: the user's audio becomes their words, old screen frames go.</summary>
    private void Remember(List<JsonObject> turn, string? transcript, bool voice, string? interruptedAfter)
    {
        if (turn.Count == 0) return;
        if (voice && string.IsNullOrEmpty(transcript) && turn.Count <= 2 && interruptedAfter is null)
        {
            // just noise (⟦⟧): forget it entirely
            if (turn.Count == 1 || IsEmptyModel(turn[1])) return;
        }
        var first = turn[0];
        var parts = new JsonArray();
        if (voice) parts.Add(new JsonObject { ["text"] = string.IsNullOrEmpty(transcript) ? "(the user said something unclear)" : $"(the user said:) {transcript}" });
        foreach (var p in first["parts"]?.AsArray() ?? new JsonArray())
        {
            if (p?["inlineData"] is not null) continue;
            var text = p?["text"]?.GetValue<string>() ?? "";
            if (text.StartsWith("(the user") ) continue;
            if (text.Length > 0) parts.Add(new JsonObject { ["text"] = text });
        }
        if (first["parts"]?.AsArray().Any(p => p?["inlineData"]?["mimeType"]?.GetValue<string>() == "image/jpeg") == true)
            parts.Add(new JsonObject { ["text"] = "(screen frames were attached here)" });
        if (parts.Count == 0) parts.Add(new JsonObject { ["text"] = "(…)" });
        var compact = new List<JsonObject> { new() { ["role"] = "user", ["parts"] = parts } };
        if (interruptedAfter is not null)
        {
            // an answer cut off mid-way: keep only what was actually said (no half tool rounds)
            compact.Add(new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["text"] = (interruptedAfter.Trim() + " [interrupted by the user]").Trim() }) });
        }
        else compact.AddRange(turn.Skip(1).Select(StripMedia));
        lock (_lock)
        {
            _turns.Add(compact);
            while (_turns.Count > _o.MaxTurns) _turns.RemoveAt(0);
        }
    }

    private static bool IsEmptyModel(JsonObject c) =>
        c["parts"]?.AsArray().All(p => p?["functionCall"] is null && string.IsNullOrWhiteSpace(p?["text"]?.GetValue<string>()?.Replace("⟦⟧", ""))) ?? true;

    /// <summary>Screenshots inside old tool results are dropped from history (they cost a lot and are out of date anyway).</summary>
    private static JsonObject StripMedia(JsonObject content)
    {
        var c = (JsonObject)content.DeepClone();
        foreach (var p in c["parts"]?.AsArray() ?? new JsonArray())
            if (p?["functionResponse"] is JsonObject fr && fr["parts"] is JsonArray media && media.Count > 0)
            {
                fr.Remove("parts");
                if (fr["response"] is JsonObject r) r["_note"] = "(a screenshot was attached here)";
            }
        return c;
    }

    // ===================================================================== output

    private void Emit(JsonObject msg) => _out.Writer.TryWrite(msg.ToJsonString());

    private void EmitTurnComplete() => Emit(new JsonObject { ["serverContent"] = new JsonObject { ["turnComplete"] = true } });

    /// <summary>Sentences in, voice out (in order), while the model keeps writing. One per transport turn.</summary>
    private sealed class Speaker
    {
        private readonly CascadeTransport _t;
        private readonly CancellationToken _ct;
        private readonly StringBuilder _pending = new();
        private readonly Channel<string> _sentences = Channel.CreateUnbounded<string>();
        private Task? _loop;

        public Speaker(CascadeTransport t, CancellationToken ct) { _t = t; _ct = ct; }

        public void Add(string text)
        {
            _pending.Append(text);
            foreach (var s in SentenceSplitter.TakeComplete(_pending)) Queue(s);
        }

        public void FlushSentence()
        {
            var rest = _pending.ToString().Trim();
            _pending.Clear();
            if (rest.Length > 0) Queue(rest);
        }

        private void Queue(string sentence)
        {
            _sentences.Writer.TryWrite(sentence);
            _loop ??= Task.Run(RunAsync);
        }

        public async Task DrainAsync()
        {
            FlushSentence();
            _sentences.Writer.TryComplete();
            if (_loop is not null) await _loop.ConfigureAwait(false);
            _ct.ThrowIfCancellationRequested();
        }

        private async Task RunAsync()
        {
            // synthesize the next sentence while the current one is still playing
            Task<byte[]?>? next = null;
            string? nextText = null;
            await foreach (var s in _sentences.Reader.ReadAllAsync(_ct).ConfigureAwait(false))
            {
                if (next is null) { nextText = s; next = _t.SynthesizeAsync(s, _ct); continue; }
                await PlayAsync(nextText!, next).ConfigureAwait(false);
                nextText = s; next = _t.SynthesizeAsync(s, _ct);
            }
            if (next is not null) await PlayAsync(nextText!, next).ConfigureAwait(false);
        }

        private async Task PlayAsync(string text, Task<byte[]?> audio)
        {
            var pcm = await audio.ConfigureAwait(false);
            _ct.ThrowIfCancellationRequested();
            _t.Emit(new JsonObject { ["serverContent"] = new JsonObject { ["outputTranscription"] = new JsonObject { ["text"] = text + " " } } });
            if (pcm is null || pcm.Length == 0) return;
            // chunks of ~0.5 s so a barge-in cuts him off quickly
            const int chunk = 24000; // bytes = 0.5 s at 24 kHz 16-bit
            for (int i = 0; i < pcm.Length; i += chunk)
            {
                _ct.ThrowIfCancellationRequested();
                var part = pcm.AsSpan(i, Math.Min(chunk, pcm.Length - i));
                _t.Emit(new JsonObject
                {
                    ["serverContent"] = new JsonObject
                    {
                        ["modelTurn"] = new JsonObject
                        {
                            ["parts"] = new JsonArray(new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = "audio/pcm;rate=24000", ["data"] = Convert.ToBase64String(part) } })
                        }
                    }
                });
            }
            var secs = pcm.Length / 48000.0;
            lock (_t._lock)
            {
                var now = _t._o.Now();
                _t._speakingUntil = (_t._speakingUntil > now ? _t._speakingUntil : now) + TimeSpan.FromSeconds(secs);
            }
        }
    }

    /// <summary>Cloud voice first (same voices as Gemini Live), then the offline voices; null = text only.</summary>
    internal async Task<byte[]?> SynthesizeAsync(string text, CancellationToken ct)
    {
        var speakable = SentenceSplitter.Speakable(text);
        if (speakable.Length == 0) return null;
        if (_o.CloudVoice() && _o.Now() >= _cloudVoiceRestsUntil)
        {
            try { return await _o.Backend.SpeakAsync(speakable, _voice, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (GeminiApiException ex)
            {
                var rest = ex.IsDailyQuotaExhausted ? ModelLadder.UntilDailyReset(_o.Now())
                         : ex.IsRateLimit ? TimeSpan.FromSeconds(Math.Clamp((ex.RetryAfter ?? TimeSpan.FromSeconds(60)).TotalSeconds, 10, 600))
                         : TimeSpan.FromMinutes(2);
                _cloudVoiceRestsUntil = _o.Now() + rest;
                Log.Warn("cascade", $"Cloud voice unavailable ({ex.StatusCode} {ex.Status}): local voice for {rest.TotalMinutes:0.#} min");
                _o.Notice?.Invoke(ex.IsRateLimit ? "Gemini voice is out of quota for now: using the offline voice." : "Gemini voice failed: using the offline voice.");
            }
            catch (Exception ex) { Log.Warn("cascade", "Cloud voice failed: " + ex.Message); }
        }
        foreach (var local in _o.LocalVoices)
        {
            try { if (await local(speakable, ct).ConfigureAwait(false) is { Length: > 0 } pcm) return pcm; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Log.Warn("cascade", "Local voice failed: " + ex.Message); }
        }
        return null;
    }
}

/// <summary>Pulls the ⟦what the user said⟧ prefix off a streamed answer; everything after it is the spoken reply.</summary>
internal sealed class HeardParser
{
    private readonly StringBuilder _head = new();
    private bool _done;
    public string? Transcript { get; private set; }

    public HeardParser(bool expectTag) { _done = !expectTag; }

    /// <summary>Feed streamed text; returns the part that should be spoken.</summary>
    public string Feed(string text)
    {
        if (_done) return text;
        _head.Append(text);
        var s = _head.ToString();
        var trimmed = s.TrimStart();
        if (trimmed.Length == 0) return "";
        if (trimmed[0] != '⟦') { _done = true; _head.Clear(); return s; }
        int close = trimmed.IndexOf('⟧');
        if (close < 0)
        {
            if (trimmed.Length > 2000) { _done = true; _head.Clear(); return ""; } // never closed: don't read it out
            return "";
        }
        Transcript = trimmed[1..close].Trim();
        _done = true;
        _head.Clear();
        return trimmed[(close + 1)..].TrimStart();
    }

    /// <summary>End of a model round: anything still held back.</summary>
    public string Flush()
    {
        if (_done) return "";
        _done = true;
        var s = _head.ToString();
        _head.Clear();
        return s.TrimStart().StartsWith('⟦') ? "" : s;
    }
}

internal static class SentenceSplitter
{
    /// <summary>Takes complete sentences off the front of <paramref name="buf"/> (the first one early, so speech starts fast).</summary>
    public static List<string> TakeComplete(StringBuilder buf)
    {
        var list = new List<string>();
        var s = buf.ToString();
        int start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            bool end = c is '.' or '!' or '?' or '…' or '\n' or '。' or '！' or '？';
            if (!end) continue;
            // "3.5", "e.g." and "..." aren't sentence ends
            if (c == '.' && i + 1 < s.Length && (char.IsDigit(s[i + 1]) || s[i + 1] == '.')) continue;
            if (i + 1 < s.Length && !char.IsWhiteSpace(s[i + 1]) && s[i + 1] is not ('"' or '\'' or ')' or '”')) continue;
            if (i + 1 >= s.Length) break; // maybe more punctuation/abbreviation coming
            var sentence = s[start..(i + 1)].Trim();
            if (sentence.Length >= 2) { list.Add(sentence); start = i + 1; }
        }
        // a long clause with no end in sight: break at a comma so he doesn't wait in silence
        if (list.Count == 0 && s.Length - start > 160)
        {
            int comma = s.LastIndexOfAny(new[] { ',', ';', ':', '—' }, s.Length - 1, s.Length - start);
            if (comma > start + 40) { list.Add(s[start..(comma + 1)].Trim()); start = comma + 1; }
        }
        if (start > 0) buf.Remove(0, start);
        return list;
    }

    /// <summary>Text a voice can read: markdown/emoji/URLs removed.</summary>
    public static string Speakable(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var r in text.EnumerateRunes())
        {
            if (r.Value is '*' or '#' or '`' or '_' or '~' or '|' or '>') continue;
            if (System.Text.Rune.GetUnicodeCategory(r) is System.Globalization.UnicodeCategory.OtherSymbol) continue; // emoji
            sb.Append(r.ToString());
        }
        var s = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"https?://\S+", "a link");
        return System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();
    }
}

/// <summary>
/// Cuts a continuous 16 kHz microphone stream into utterances: an adaptive noise floor, a short run of louder audio
/// starts one (with a little pre-roll so first syllables aren't lost), a pause of <see cref="SilenceMs"/> ends it.
/// The brain already replaces Gruby's own voice from the speakers with silence (echo gate) before it gets here.
/// </summary>
public sealed class UtteranceSegmenter
{
    public int SilenceMs { get; set; } = 700;
    public int StartMs { get; set; } = 60;
    public int MinSpeechMs { get; set; } = 120;
    public int PreRollMs { get; set; } = 300;
    public int MaxMs { get; set; } = 60_000;
    public float MinLevel { get; set; } = 0.012f;
    public float Ratio { get; set; } = 3.0f;

    private float _noise = 0.005f;
    private bool _inSpeech;
    private int _loudMs, _quietMs, _voicedMs, _totalMs;
    private readonly List<byte[]> _buf = new();
    private readonly Queue<byte[]> _pre = new();
    private int _preMs;

    public bool InSpeech => _inSpeech;
    public event Action? SpeechStarted;
    public event Action<byte[]>? Utterance;

    public void Feed(byte[] pcm, DateTimeOffset now)
    {
        int ms = Math.Max(1, pcm.Length / 32);
        float rms = Pcm.Rms(pcm);
        bool loud = rms > Math.Max(MinLevel, _noise * Ratio);
        if (!loud) _noise = Math.Clamp(rms < _noise ? _noise * 0.9f + rms * 0.1f : _noise * 0.995f + rms * 0.005f, 0.0005f, 0.2f);
        if (!_inSpeech)
        {
            _pre.Enqueue(pcm); _preMs += ms;
            while (_preMs - _pre.Peek().Length / 32 >= PreRollMs) _preMs -= _pre.Dequeue().Length / 32;
            _loudMs = loud ? _loudMs + ms : 0;
            if (_loudMs >= StartMs)
            {
                _inSpeech = true;
                _buf.Clear(); _buf.AddRange(_pre); _pre.Clear(); _preMs = 0;
                _voicedMs = _loudMs; _quietMs = 0; _totalMs = _buf.Sum(b => b.Length / 32);
                SpeechStarted?.Invoke();
            }
            return;
        }
        _buf.Add(pcm); _totalMs += ms;
        if (loud) { _voicedMs += ms; _quietMs = 0; } else _quietMs += ms;
        if (_quietMs >= SilenceMs || _totalMs >= MaxMs) End();
    }

    /// <summary>The audio stream paused (the brain stops sending during silence): end the utterance now.</summary>
    public void ForceEnd() { if (_inSpeech) End(); }

    private void End()
    {
        _inSpeech = false;
        _loudMs = 0;
        var keep = _voicedMs >= MinSpeechMs;
        var all = keep ? Concat(_buf) : null;
        _buf.Clear(); _voicedMs = 0; _quietMs = 0; _totalMs = 0;
        if (all is not null) Utterance?.Invoke(all);
    }

    private static byte[] Concat(List<byte[]> parts)
    {
        var o = new byte[parts.Sum(p => p.Length)];
        int i = 0;
        foreach (var p in parts) { Buffer.BlockCopy(p, 0, o, i, p.Length); i += p.Length; }
        return o;
    }
}

/// <summary>Minimal WAV container for PCM16 mono.</summary>
public static class Wav
{
    public static byte[] FromPcm16(byte[] pcm, int rate)
    {
        var o = new byte[44 + pcm.Length];
        void Str(int at, string s) { for (int i = 0; i < 4; i++) o[at + i] = (byte)s[i]; }
        void I32(int at, int v) => BitConverter.TryWriteBytes(o.AsSpan(at, 4), v);
        void I16(int at, short v) => BitConverter.TryWriteBytes(o.AsSpan(at, 2), v);
        Str(0, "RIFF"); I32(4, 36 + pcm.Length); Str(8, "WAVE");
        Str(12, "fmt "); I32(16, 16); I16(20, 1); I16(22, 1); I32(24, rate); I32(28, rate * 2); I16(32, 2); I16(34, 16);
        Str(36, "data"); I32(40, pcm.Length);
        Buffer.BlockCopy(pcm, 0, o, 44, pcm.Length);
        return o;
    }
}
