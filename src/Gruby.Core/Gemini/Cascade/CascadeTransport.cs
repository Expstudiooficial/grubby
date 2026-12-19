using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Gruby.Core.Audio;
using Gruby.Core.Config;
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

/// <summary>An offline voice: a name for logs/notices and a function returning 24 kHz mono PCM16 (or null).</summary>
public sealed record LocalVoice(string Name, Func<string, CancellationToken, Task<byte[]?>> Speak);

public sealed class CascadeOptions
{
    public required ICascadeBackend Backend { get; init; }
    public required ModelLadder Ladder { get; init; }
    /// <summary>auto | low | medium | high | xhigh (only sent to models that take a thinking level).</summary>
    public Func<string> Thinking { get; init; } = () => "auto";
    /// <summary>Offline voices, tried in order when the cloud voice can't speak (e.g. a bundled neural voice, then Windows).
    /// Each returns 24 kHz mono 16-bit PCM or null.</summary>
    public IReadOnlyList<LocalVoice> LocalVoices { get; init; } = Array.Empty<LocalVoice>();
    /// <summary>Which voice speaks first (Auto/CloudPreferred: Gemini voice, then offline; OfflinePreferred; OfflineOnly: no voice quota at all).</summary>
    public Func<VoiceOutputMode> VoiceMode { get; init; } = () => VoiceOutputMode.Auto;
    /// <summary>"auto" or a thinking level; the conversation language for local error lines ("sk", "en", null = follow the user).</summary>
    public Func<string?>? Language { get; init; }
    /// <summary>How long a model may stay silent before the next model is asked (by thinking level).</summary>
    public Func<string, TimeSpan> FirstOutputTimeout { get; init; } = level => level switch
    {
        "medium" => TimeSpan.FromSeconds(40), "high" => TimeSpan.FromSeconds(60), "xhigh" => TimeSpan.FromSeconds(90), _ => TimeSpan.FromSeconds(25),
    };
    /// <summary>Longest pause inside a streamed answer before it counts as stalled.</summary>
    public TimeSpan StreamIdleTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Longest wait for one tool's result before the turn goes on without it.</summary>
    public TimeSpan ToolWaitLimit { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan NetworkRetryDelay { get; init; } = TimeSpan.FromMilliseconds(800);
    /// <summary>Deadline for one cloud voice request (grows with the text).</summary>
    public Func<string, TimeSpan> CloudVoiceTimeout { get; init; } = text => TimeSpan.FromSeconds(Math.Clamp(4 + text.Length * 0.05, 5, 20));
    /// <summary>Diagnostics: ("turn", "turn7 (voice): answered, 2140 ms") and ("voice", fallback reason).</summary>
    public Action<string, string>? Report { get; init; }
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
        _seg.Discarded += OnDiscarded;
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
        - Doing something: say ONE very short line ("On it.", "Jasné, idem na to.") and call the tool in the SAME reply; your
          voice plays while the tool runs. Then check the result and say one short line about what actually happened.
          Never say it worked before a tool result shows it worked.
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

    /// <summary>Sound the brain may have taken for speech turned out too short/quiet to send. Say so (log) and, when nothing
    /// else is going on, end the "turn" so the UI doesn't sit in "thinking".</summary>
    private void OnDiscarded(string why)
    {
        bool idle;
        lock (_lock) idle = !_turnActive && _inputs.Count == 0 && _o.Now() >= _speakingUntil;
        Log.Info("cascade", $"Heard sound but didn't send it ({why})");
        _o.Report?.Invoke("turn", $"sound ignored ({why})");
        if (idle) EmitTurnComplete();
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

    private int _turnSeq;
    private string? _lastHeard;

    /// <summary>The last turn's id and how it ended (diagnostics).</summary>
    public string? LastOutcome { get; private set; }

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
            var id = "turn" + Interlocked.Increment(ref _turnSeq);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(life);
            lock (_lock) { _turnCts = cts; _turnActive = true; }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string outcome;
            // Every turn ends in exactly one of: an answer, an action, a spoken error, a cancellation. Never silence.
            try { outcome = await RunTurnAsync(id, input, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { outcome = life.IsCancellationRequested ? "closed" : "cancelled (the user talked over him)"; }
            catch (OperationCanceledException ex) { outcome = "error: timeout"; await FailTurnAsync(id, Phrase.NoAnswer, "the brain took too long to answer", ex).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or IOException) { outcome = "error: network"; await FailTurnAsync(id, Phrase.Network, "can't reach Gemini (" + ex.Message + ")", ex).ConfigureAwait(false); }
            catch (Exception ex) { outcome = "error: " + ex.GetType().Name; await FailTurnAsync(id, Phrase.NoAnswer, ex is GeminiApiException g ? $"{g.StatusCode} {g.Message}" : ex.Message, ex).ConfigureAwait(false); }
            finally { lock (_lock) { _turnCts = null; _turnActive = false; } }
            Metrics.Record("cascade.turn_ms", sw.Elapsed.TotalMilliseconds);
            LastOutcome = $"{id} ({(input is Input.VoiceInput ? "voice" : "text")}): {outcome}, {sw.ElapsedMilliseconds} ms";
            Log.Info("cascade", LastOutcome);
            _o.Report?.Invoke("turn", LastOutcome);
        }
    }

    /// <summary>A turn died: say so out loud (offline voice if needed, no extra model call) and end the turn.</summary>
    private async Task FailTurnAsync(string id, Phrase phrase, string why, Exception ex)
    {
        Log.Error("cascade", $"{id} failed: {why}", ex);
        _o.Notice?.Invoke("🧠 No answer: " + why);
        if (_life.IsCancellationRequested) return;
        await SayAsync(Say(phrase), _life.Token).ConfigureAwait(false);
        EmitTurnComplete();
    }

    private async Task SayAsync(string text, CancellationToken ct)
    {
        try
        {
            var speech = new Speaker(this, ct);
            speech.Add(text);
            await speech.DrainAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or GeminiApiException or IOException or HttpRequestException) { }
    }

    internal enum Phrase { NoAnswer, Network, Empty, Blocked, HandOff }

    /// <summary>Short local lines for when the brain can't answer (in the conversation's language).</summary>
    internal string Say(Phrase p)
    {
        var lang = _o.Language?.Invoke();
        bool sk = string.IsNullOrWhiteSpace(lang) ? Gruby.Core.Persona.Lang.LooksSlovak(_lastHeard ?? "") : lang.StartsWith("sk", StringComparison.OrdinalIgnoreCase);
        return (p, sk) switch
        {
            (Phrase.Network, false) => "I can't reach Gemini right now. Check the internet?",
            (Phrase.Network, true) => "Neviem sa spojiť s Gemini. Skontroluješ internet?",
            (Phrase.Empty, false) => "Hmm, my brain sent back an empty answer. Say it again?",
            (Phrase.Empty, true) => "Hm, mozog mi poslal prázdnu odpoveď. Povieš to ešte raz?",
            (Phrase.Blocked, false) => "I can't answer that one.",
            (Phrase.Blocked, true) => "Na toto ti odpovedať nemôžem.",
            (Phrase.HandOff, false) => "My main brains aren't answering right now, so I'm switching to Gemini Live. Say that again?",
            (Phrase.HandOff, true) => "Hlavné mozgy teraz neodpovedajú, prepínam na Gemini Live. Povieš to ešte raz?",
            (_, true) => "Prepáč, mozog mi teraz neodpovedal. Povieš to ešte raz?",
            _ => "Sorry, my brain didn't answer that time. Say it again?",
        };
    }

    /// <summary>One user turn: their words (+ screen) in, as many model/tool rounds as needed, spoken answer out.
    /// Returns how it ended.</summary>
    private async Task<string> RunTurnAsync(string id, Input input, CancellationToken ct)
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
        turn.Add(new JsonObject { ["role"] = "user", ["parts"] = userParts });

        // one voice per turn: speech keeps playing while tools run (he says "on it" and starts at the same time)
        var speech = new Speaker(this, ct);
        var heard = new HeardParser(true); // a ⟦…⟧ prefix is never read out, even when the model adds one to a typed message
        string? transcript = null;
        var spoken = new StringBuilder();
        bool interrupted = false, anyCalls = false, retriedEmpty = false;
        int toolFailures = 0;
        string outcome = "answered";
        try
        {
            for (int hop = 0; hop < _o.MaxHops; hop++)
            {
                var r = await GenerateAsync(id, turn, heard, speech, spoken, ThinkingFor(toolFailures), ct).ConfigureAwait(false);
                if (r.Content is null)
                {
                    // the last line of defence: Gemini Live (the session reconnects; the factory now picks Live)
                    await SayAsync(Say(Phrase.HandOff), ct).ConfigureAwait(false);
                    Shutdown(1011, HandOffReason);
                    return "handed over to Gemini Live";
                }
                if (transcript is null && heard.Transcript is { } said)
                {
                    transcript = said;
                    if (said.Length > 0) _lastHeard = said;
                    if (voice && said.Length > 0) Emit(new JsonObject { ["serverContent"] = new JsonObject { ["inputTranscription"] = new JsonObject { ["text"] = said } } });
                }
                turn.Add(r.Content);
                if (r.Calls.Count == 0)
                {
                    if (spoken.Length > 0 || anyCalls) break;
                    if (voice && transcript is { Length: 0 }) { outcome = "ignored (not speech meant for Gruby)"; break; }
                    if (r.Blocked is not null) { outcome = "blocked: " + r.Blocked; speech.Add(Say(Phrase.Blocked)); break; }
                    if (!retriedEmpty)
                    {
                        // one bounded retry: an empty answer is a model hiccup, not a reply
                        retriedEmpty = true;
                        Log.Warn("cascade", $"{id}: empty answer from the model, asking once more");
                        turn.Add(new JsonObject { ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["text"] = "(runtime: your reply was empty. Answer the user now, out loud, or call the tool you need.)" }) });
                        continue;
                    }
                    outcome = "error: empty answer";
                    _o.Notice?.Invoke("🧠 The brain sent an empty answer twice.");
                    speech.Add(Say(Phrase.Empty));
                    break;
                }
                // tools: out as a Live tool call right away, wait for every result (or the user talking over him)
                anyCalls = true;
                speech.FlushSentence();
                var waits = new List<(string id, JsonObject call, Task<JsonObject> result)>();
                var wire = new JsonArray();
                lock (_lock)
                    foreach (var c in r.Calls)
                    {
                        var cid = c["id"]?.GetValue<string>() is { Length: > 0 } given ? given : "c" + Guid.NewGuid().ToString("N")[..12];
                        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
                        _pendingTools[cid] = tcs;
                        waits.Add((cid, c, tcs.Task));
                        wire.Add(new JsonObject { ["id"] = cid, ["name"] = c["name"]?.DeepClone(), ["args"] = c["args"]?.DeepClone() ?? new JsonObject() });
                    }
                Emit(new JsonObject { ["toolCall"] = new JsonObject { ["functionCalls"] = wire } });
                var responses = new JsonArray();
                foreach (var (cid, call, result) in waits)
                {
                    JsonObject fr;
                    try { fr = await result.WaitAsync(_o.ToolWaitLimit, ct).ConfigureAwait(false); }
                    catch (TimeoutException)
                    {
                        lock (_lock) _pendingTools.Remove(cid);
                        Log.Warn("cascade", $"{id}: tool {call["name"]} gave no result within {_o.ToolWaitLimit.TotalSeconds:0} s");
                        fr = new JsonObject { ["response"] = new JsonObject { ["ok"] = false, ["error"] = "The tool didn't report back in time. Look at the screen before assuming anything happened." } };
                    }
                    var resp = fr["response"] as JsonObject ?? new JsonObject();
                    resp = (JsonObject)resp.DeepClone();
                    resp.Remove("scheduling"); // Live-only
                    if (resp["ok"] is JsonValue okv && okv.TryGetValue<bool>(out var ok) && !ok) toolFailures++;
                    var part = new JsonObject { ["name"] = call["name"]?.DeepClone(), ["response"] = resp };
                    if (call["id"] is JsonValue callId) part["id"] = callId.DeepClone();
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
        return anyCalls && outcome == "answered" ? "answered with actions" : outcome;
    }

    /// <summary>AUTO reasoning: light thinking for ordinary turns, more after tools fail (a plan that isn't working).</summary>
    internal string ThinkingFor(int toolFailures)
    {
        var level = (_o.Thinking() ?? "auto").Trim().ToLowerInvariant();
        if (level != "auto") return level;
        return toolFailures switch { 0 => "low", 1 => "medium", _ => "high" };
    }

    internal sealed record GenResult(JsonObject? Content, List<JsonObject> Calls, string? Blocked);

    private static readonly HashSet<string> BlockedFinish = new(StringComparer.Ordinal) { "SAFETY", "PROHIBITED_CONTENT", "BLOCKLIST", "SPII", "RECITATION" };

    /// <summary>One model round, streamed: text goes to the voice as it arrives. Walks down the ladder on quota errors and
    /// on timeouts; every attempt has a deadline, and the number of attempts is bounded.</summary>
    private async Task<GenResult> GenerateAsync(string id, List<JsonObject> turn, HeardParser heard, Speaker speech, StringBuilder spoken, string thinking, CancellationToken ct)
    {
        int attempts = 0, networkRetries = 0;
        while (true)
        {
            var model = _o.Ladder.Current;
            if (model is null) return new GenResult(null, new List<JsonObject>(), null);
            if (++attempts > 6) throw new InvalidOperationException("no brain model answered after 6 attempts");
            var request = BuildRequest(model, turn, thinking);
            var parts = new JsonArray();
            var calls = new List<JsonObject>();
            bool anyOutput = false;
            string? blocked = null;
            var firstWait = _o.FirstOutputTimeout(TakesThinkingLevel(model) ? thinking : "low");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(firstWait);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await _o.Backend.StreamAsync(model, request, chunk =>
                {
                    try { deadline.CancelAfter(_o.StreamIdleTimeout); } catch (ObjectDisposedException) { } // still streaming
                    if (chunk["usageMetadata"] is JsonObject um) Emit(new JsonObject { ["usageMetadata"] = um.DeepClone() });
                    if (chunk["promptFeedback"]?["blockReason"] is JsonValue br) blocked ??= br.ToString();
                    var cand = chunk["candidates"]?[0];
                    if (cand?["finishReason"] is JsonValue fin && BlockedFinish.Contains(fin.ToString())) blocked ??= fin.ToString();
                    foreach (var p in cand?["content"]?["parts"]?.AsArray() ?? new JsonArray())
                    {
                        if (p is not JsonObject po) continue;
                        if (!anyOutput) { anyOutput = true; Metrics.Record("cascade.first_output_ms", sw.Elapsed.TotalMilliseconds); }
                        parts.Add(po.DeepClone()); // verbatim, thought signatures included (required by thinking models)
                        if (po["functionCall"] is JsonObject fc) calls.Add(fc);
                        else if (po["text"] is JsonValue tv && po["thought"]?.GetValue<bool>() != true)
                        {
                            var say = heard.Feed(tv.GetValue<string>());
                            if (say.Length > 0) { spoken.Append(say); speech.Add(say); }
                        }
                    }
                }, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (!anyOutput)
                {
                    // nothing at all in time: let the next model answer (this one rests briefly, as for a server error)
                    Log.Warn("cascade", $"{id}: {model} sent nothing within {firstWait.TotalSeconds:0} s");
                    _o.Ladder.Failed(model, new GeminiApiException(504, "DEADLINE_EXCEEDED", $"no reply within {firstWait.TotalSeconds:0} s", null, Array.Empty<QuotaViolation>()));
                    continue;
                }
                Log.Warn("cascade", $"{id}: {model} stalled mid-answer; keeping what arrived");
            }
            catch (GeminiApiException ex) when (!anyOutput && !ct.IsCancellationRequested)
            {
                if (ex.IsAuthError) { Shutdown(1008, "API key rejected: " + ex.Message); throw new OperationCanceledException(); }
                Log.Warn("cascade", $"{id}: {model} failed: {ex.StatusCode} {ex.Status} {ex.Message}");
                _o.Ladder.Failed(model, ex);
                continue; // same turn, next model
            }
            catch (Exception ex) when ((ex is HttpRequestException or IOException) && !anyOutput && !ct.IsCancellationRequested)
            {
                // the network, not the model: switching models wouldn't help; one quick retry, then say so
                if (networkRetries++ >= 1) throw;
                Log.Warn("cascade", $"{id}: network error ({ex.Message}), retrying once");
                await Task.Delay(_o.NetworkRetryDelay, ct).ConfigureAwait(false);
                continue;
            }
            var rest = heard.Flush();
            if (rest.Length > 0) { spoken.Append(rest); speech.Add(rest); }
            speech.FlushSentence();
            // never store an empty text part: the API rejects "empty text parameter" and every later turn would fail
            if (parts.Count == 0) parts.Add(new JsonObject { ["text"] = "…" });
            return new GenResult(new JsonObject { ["role"] = "model", ["parts"] = parts }, calls, blocked);
        }
    }

    internal JsonObject BuildRequest(string model, List<JsonObject> turn, string thinking = "low")
    {
        var contents = new JsonArray();
        lock (_lock)
            foreach (var t in _turns) foreach (var c in t) contents.Add(c.DeepClone());
        foreach (var c in turn) contents.Add(c.DeepClone());
        var gen = new JsonObject();
        if (TakesThinkingLevel(model))
        {
            // Hydrogen: low/medium/high/xhigh; 3.8 Flash: low/medium/high (Google's model pages, 2026-12-18)
            var level = thinking is "low" or "medium" or "high" or "xhigh" ? thinking : "low";
            if (level == "xhigh" && !model.Contains("hydrogen", StringComparison.OrdinalIgnoreCase)) level = "high";
            gen["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = level };
        }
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
        c["parts"]?.AsArray().All(p => p?["functionCall"] is null && string.IsNullOrWhiteSpace(p?["text"]?.GetValue<string>()?.Replace("⟦⟧", "").Replace("…", ""))) ?? true;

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

    /// <summary>Sentences in, voice out (in order), while the model keeps writing and tools run. One per turn.</summary>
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
            // The first sentence goes alone (fast start). While it's being voiced, later sentences pile up and go out as one
            // chunk: fewer voice requests (quota) and smoother speech than sentence-by-sentence.
            var reader = _sentences.Reader;
            Task<byte[]?>? current = null;
            while (await reader.WaitToReadAsync(_ct).ConfigureAwait(false))
            {
                if (!reader.TryRead(out var s)) continue;
                if (current is not null) await PlayAsync(current).ConfigureAwait(false);
                var chunk = new StringBuilder(s);
                if (current is not null)
                    while (chunk.Length < 280 && reader.TryRead(out var more)) chunk.Append(' ').Append(more);
                var text = chunk.ToString();
                // the words show up right away, even if the voice is slow or fails
                _t.Emit(new JsonObject { ["serverContent"] = new JsonObject { ["outputTranscription"] = new JsonObject { ["text"] = text + " " } } });
                current = _t.SynthesizeAsync(text, _ct);
            }
            if (current is not null) await PlayAsync(current).ConfigureAwait(false);
        }

        private async Task PlayAsync(Task<byte[]?> audio)
        {
            var pcm = await audio.ConfigureAwait(false);
            _ct.ThrowIfCancellationRequested(); // a cancelled turn's audio never plays later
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

    private const string CloudVoiceName = "Gemini voice";
    private string? _lastVoice;
    private readonly Queue<DateTimeOffset> _cloudFailures = new();

    /// <summary>Why the voice last left the Gemini voice (diagnostics), e.g. "12:01:07 Gemini voice: 429 …; offline for 1 min".</summary>
    public string? LastVoiceFallbackReason { get; private set; }

    /// <summary>Voice for one chunk, in the order the voice mode asks for; null = no voice could speak (the text is already shown).</summary>
    internal async Task<byte[]?> SynthesizeAsync(string text, CancellationToken ct)
    {
        var speakable = SentenceSplitter.Speakable(text);
        if (!speakable.Any(char.IsLetterOrDigit)) return null;
        var mode = _o.VoiceMode();
        if (mode == VoiceOutputMode.OfflineOnly) return await LocalAsync(speakable, ct).ConfigureAwait(false);
        if (mode == VoiceOutputMode.OfflinePreferred)
            return await LocalAsync(speakable, ct).ConfigureAwait(false) ?? await CloudAsync(speakable, ct).ConfigureAwait(false);
        return await CloudAsync(speakable, ct).ConfigureAwait(false) ?? await LocalAsync(speakable, ct).ConfigureAwait(false);
    }

    private async Task<byte[]?> CloudAsync(string speakable, CancellationToken ct)
    {
        if (_o.Now() < _cloudVoiceRestsUntil) return null;
        var limit = _o.CloudVoiceTimeout(speakable);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(limit);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var pcm = await _o.Backend.SpeakAsync(speakable, _voice, deadline.Token).ConfigureAwait(false);
            if (pcm is null || pcm.Length < 2) { CloudFailed("returned no audio", TimeSpan.FromMinutes(1)); return null; }
            Metrics.Record("voice.cloud_ms", sw.Elapsed.TotalMilliseconds);
            UsedVoice(CloudVoiceName);
            return pcm;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { CloudFailed($"no audio within {limit.TotalSeconds:0} s", TimeSpan.FromMinutes(1)); }
        catch (GeminiApiException ex)
        {
            var rest = ex.IsDailyQuotaExhausted ? ModelLadder.UntilDailyReset(_o.Now())
                     : ex.IsRateLimit ? TimeSpan.FromSeconds(Math.Clamp((ex.RetryAfter ?? TimeSpan.FromSeconds(60)).TotalSeconds, 10, 600))
                     : ex.IsAuthError ? TimeSpan.FromMinutes(30)
                     : TimeSpan.FromMinutes(2);
            CloudFailed(ex.IsDailyQuotaExhausted ? "daily quota used up" : ex.IsRateLimit ? "per-minute quota hit (429)" : $"{ex.StatusCode} {ex.Status} {ex.Message}", rest);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { CloudFailed("network: " + ex.Message, TimeSpan.FromSeconds(30)); }
        return null;
    }

    private void CloudFailed(string why, TimeSpan rest)
    {
        var now = _o.Now();
        lock (_cloudFailures)
        {
            _cloudFailures.Enqueue(now);
            while (_cloudFailures.Count > 0 && now - _cloudFailures.Peek() > TimeSpan.FromMinutes(10)) _cloudFailures.Dequeue();
            if (_o.VoiceMode() == VoiceOutputMode.Auto && _cloudFailures.Count >= 3 && rest < TimeSpan.FromMinutes(15))
            {
                rest = TimeSpan.FromMinutes(15); // keeps failing: stop paying the wait on every sentence for a while
                why += " (3 failures in 10 min)";
            }
        }
        _cloudVoiceRestsUntil = now + rest;
        LastVoiceFallbackReason = $"{now.ToLocalTime():HH:mm:ss} Gemini voice: {why}; offline voice for {(rest.TotalMinutes >= 1 ? $"{rest.TotalMinutes:0.#} min" : $"{rest.TotalSeconds:0} s")}";
        Log.Warn("voice", LastVoiceFallbackReason);
        _o.Report?.Invoke("voice", LastVoiceFallbackReason);
    }

    private async Task<byte[]?> LocalAsync(string speakable, CancellationToken ct)
    {
        foreach (var v in _o.LocalVoices)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (await v.Speak(speakable, ct).ConfigureAwait(false) is { Length: > 1 } pcm)
                {
                    Metrics.Record("voice.local_ms", sw.Elapsed.TotalMilliseconds);
                    UsedVoice(v.Name);
                    return pcm;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Log.Warn("voice", $"{v.Name} failed: {ex.Message}"); }
        }
        UsedVoice("text only");
        return null;
    }

    /// <summary>Logs (and tells the user once) whenever the speaking voice changes, with the reason.</summary>
    private void UsedVoice(string provider)
    {
        var previous = Interlocked.Exchange(ref _lastVoice, provider);
        if (previous == provider) return;
        var why = provider == CloudVoiceName ? "Gemini voice available" : LastVoiceFallbackReason ?? "voice mode setting";
        Log.Info("voice", $"Voice: {previous ?? "(start)"} → {provider} ({why})");
        if (previous is null && provider == CloudVoiceName) return;
        _o.Notice?.Invoke(provider switch
        {
            CloudVoiceName => "🔊 Gemini voice is back.",
            "text only" => "🔇 No voice could speak just now: the answer is shown as text.",
            _ => $"🔊 Speaking with the {provider}" + (_o.VoiceMode() == VoiceOutputMode.OfflineOnly || previous is null && _o.VoiceMode() == VoiceOutputMode.OfflinePreferred ? "." : $" ({LastVoiceFallbackReason?.Split(": ", 2).Last() ?? "Gemini voice unavailable"})."),
        });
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
    /// <summary>Sound that was not sent, with the reason (never a silent drop).</summary>
    public event Action<string>? Discarded;

    // Everything streamed since the last utterance while not "in speech". The brain only streams while ITS detector hears
    // speech (token saver), so a stream that ends (audioStreamEnd) with real sound in it is a turn the brain accepted:
    // it's sent even if this detector never got to "in speech" (one owner decides; no second veto).
    private readonly List<byte[]> _stream = new();
    private int _streamMs, _streamLoudMs;

    public void Feed(byte[] pcm, DateTimeOffset now)
    {
        int ms = Math.Max(1, pcm.Length / 32);
        float rms = Pcm.Rms(pcm);
        bool loud = rms > Math.Max(MinLevel, _noise * Ratio);
        if (!loud) _noise = Math.Clamp(rms < _noise ? _noise * 0.9f + rms * 0.1f : _noise * 0.995f + rms * 0.005f, 0.0005f, 0.2f);
        if (!_inSpeech)
        {
            _stream.Add(pcm); _streamMs += ms;
            if (rms > Math.Max(MinLevel * 0.6f, _noise * 2f)) _streamLoudMs += ms;
            while (_streamMs > 15_000 && _stream.Count > 1) { _streamMs -= _stream[0].Length / 32; _stream.RemoveAt(0); }
            _pre.Enqueue(pcm); _preMs += ms;
            while (_preMs - _pre.Peek().Length / 32 >= PreRollMs) _preMs -= _pre.Dequeue().Length / 32;
            _loudMs = loud ? _loudMs + ms : 0;
            if (_loudMs >= StartMs)
            {
                _inSpeech = true;
                _buf.Clear(); _buf.AddRange(_pre); _pre.Clear(); _preMs = 0;
                _voicedMs = _loudMs; _quietMs = 0; _totalMs = _buf.Sum(b => b.Length / 32);
                ClearStream();
                SpeechStarted?.Invoke();
            }
            return;
        }
        _buf.Add(pcm); _totalMs += ms;
        if (loud) { _voicedMs += ms; _quietMs = 0; } else _quietMs += ms;
        if (_quietMs >= SilenceMs || _totalMs >= MaxMs) End();
    }

    /// <summary>The audio stream paused (the brain stops sending during silence): end the utterance now.</summary>
    public void ForceEnd()
    {
        if (_inSpeech) { End(); return; }
        if (_streamLoudMs >= 100 && _streamMs >= 200) { var all = Concat(_stream); ClearStream(); Utterance?.Invoke(all); return; }
        bool heardSomething = _streamLoudMs > 0;
        ClearStream();
        if (heardSomething) Discarded?.Invoke("too short or too quiet to be words");
    }

    private void ClearStream() { _stream.Clear(); _streamMs = 0; _streamLoudMs = 0; }

    private void End()
    {
        _inSpeech = false;
        _loudMs = 0;
        var keep = _voicedMs >= MinSpeechMs;
        var all = keep ? Concat(_buf) : null;
        _buf.Clear(); _voicedMs = 0; _quietMs = 0; _totalMs = 0;
        ClearStream();
        if (all is not null) Utterance?.Invoke(all);
        else Discarded?.Invoke("a click or noise shorter than a word");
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
