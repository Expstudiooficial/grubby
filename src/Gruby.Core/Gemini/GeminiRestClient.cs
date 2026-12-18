using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gruby.Core.Diagnostics;
using Gruby.Core.Security;

namespace Gruby.Core.Gemini;

public sealed class GeminiApiException : Exception
{
    public int StatusCode { get; }
    public string? Status { get; }
    public TimeSpan? RetryAfter { get; }
    public IReadOnlyList<QuotaViolation> QuotaViolations { get; }
    public bool IsRateLimit => StatusCode == 429 || Status == "RESOURCE_EXHAUSTED";
    /// <summary>True when the provider reports a per-day quota (retrying today will not help).</summary>
    public bool IsDailyQuotaExhausted => IsRateLimit && QuotaViolations.Any(v => v.IsDaily);
    public bool IsAuthError => StatusCode is 401 or 403 || (StatusCode == 400 && (Message.Contains("API key", StringComparison.OrdinalIgnoreCase)));
    public bool IsTransient => StatusCode is 500 or 502 or 503 or 504 || (IsRateLimit && !IsDailyQuotaExhausted);

    public GeminiApiException(int statusCode, string? status, string message, TimeSpan? retryAfter, IReadOnlyList<QuotaViolation> quota)
        : base(message)
    {
        StatusCode = statusCode;
        Status = status;
        RetryAfter = retryAfter;
        QuotaViolations = quota;
    }
}

public sealed record QuotaViolation(string? QuotaMetric, string? QuotaId, string? QuotaValue, string? Model)
{
    public bool IsDaily => (QuotaId ?? "").Contains("PerDay", StringComparison.OrdinalIgnoreCase) ||
                           (QuotaMetric ?? "").Contains("per_day", StringComparison.OrdinalIgnoreCase);
}

public sealed record ModelInfo(string Name, string DisplayName, string Version, IReadOnlyList<string> Methods, int InputTokenLimit, int OutputTokenLimit)
{
    public string Id => Name.StartsWith("models/") ? Name[7..] : Name;
}

/// <summary>Thin REST client for the Gemini API (generativelanguage.googleapis.com, v1beta).</summary>
public sealed class GeminiRestClient
{
    public const string BaseUrl = "https://generativelanguage.googleapis.com/v1beta";
    private readonly HttpClient _http;
    private readonly Func<string?> _apiKey;
    private readonly UsageTracker? _usage;
    private readonly NetworkLedger? _ledger;

    public GeminiRestClient(HttpClient http, Func<string?> apiKey, UsageTracker? usage = null, NetworkLedger? ledger = null)
    {
        _http = http;
        _apiKey = apiKey;
        _usage = usage;
        _ledger = ledger;
    }

    private HttpRequestMessage NewRequest(HttpMethod method, string url)
    {
        var key = _apiKey();
        if (string.IsNullOrWhiteSpace(key)) throw new GeminiApiException(401, "UNAUTHENTICATED", "No Gemini API key configured.", null, Array.Empty<QuotaViolation>());
        var req = new HttpRequestMessage(method, url);
        // Key goes in a header, never in the URL (URLs end up in logs and proxies).
        req.Headers.Add("x-goog-api-key", key);
        return req;
    }

    public async Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken ct)
    {
        var all = new List<ModelInfo>();
        string? pageToken = null;
        do
        {
            var url = $"{BaseUrl}/models?pageSize=1000" + (pageToken is null ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken));
            using var req = NewRequest(HttpMethod.Get, url);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw ParseError((int)resp.StatusCode, body, resp.Headers.RetryAfter);
            var root = JsonNode.Parse(body)!.AsObject();
            foreach (var m in root["models"]?.AsArray() ?? new JsonArray())
            {
                if (m is null) continue;
                all.Add(new ModelInfo(
                    m["name"]?.GetValue<string>() ?? "",
                    m["displayName"]?.GetValue<string>() ?? "",
                    m["version"]?.GetValue<string>() ?? "",
                    m["supportedGenerationMethods"]?.AsArray().Select(x => x!.GetValue<string>()).ToList() ?? new List<string>(),
                    m["inputTokenLimit"]?.GetValue<int>() ?? 0,
                    m["outputTokenLimit"]?.GetValue<int>() ?? 0));
            }
            pageToken = root["nextPageToken"]?.GetValue<string>();
        } while (!string.IsNullOrEmpty(pageToken));
        return all;
    }

    /// <summary>
    /// Calls models/{model}:generateContent. Retries transient failures (5xx, per-minute 429) with exponential
    /// backoff honouring the provider's RetryInfo. Daily quota exhaustion is NOT retried.
    /// </summary>
    public async Task<JsonObject> GenerateContentAsync(string model, JsonObject request, CancellationToken ct, int maxAttempts = 5)
    {
        model = model.StartsWith("models/") ? model[7..] : model;
        var url = $"{BaseUrl}/models/{model}:generateContent";
        var payload = request.ToJsonString();
        var delay = TimeSpan.FromSeconds(1.5);
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var req = NewRequest(HttpMethod.Post, url);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            _ledger?.Record("gemini-rest:" + model, payload.Length);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (attempt < maxAttempts)
            {
                Log.Warn("gemini", $"Network error calling {model} (attempt {attempt}): {ex.Message}");
                await Task.Delay(delay, ct).ConfigureAwait(false);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
                continue;
            }
            using (resp)
            {
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    var obj = JsonNode.Parse(body)!.AsObject();
                    Metrics.Record("rest." + model + ".latency_ms", sw.Elapsed.TotalMilliseconds);
                    _usage?.RecordRest(model, obj["usageMetadata"] as JsonObject);
                    return obj;
                }
                var err = ParseError((int)resp.StatusCode, body, resp.Headers.RetryAfter);
                _usage?.RecordError(model, err);
                if (!err.IsTransient || attempt >= maxAttempts) throw err;
                var wait = err.RetryAfter ?? delay;
                if (wait > TimeSpan.FromSeconds(90)) throw err; // don't block a task for minutes; caller decides
                Log.Warn("gemini", $"{model} {err.StatusCode} {err.Status}; retrying in {wait.TotalSeconds:0.#}s (attempt {attempt}/{maxAttempts})");
                await Task.Delay(wait, ct).ConfigureAwait(false);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
        }
    }

    /// <summary>
    /// models/{model}:streamGenerateContent (server-sent events): each chunk is handed to <paramref name="onChunk"/> as it
    /// arrives, so speech can start before the whole answer exists. No retries: a voice turn can't wait, the caller moves
    /// to the next model instead. Errors before the first chunk throw <see cref="GeminiApiException"/>.
    /// </summary>
    public async Task StreamGenerateContentAsync(string model, JsonObject request, Action<JsonObject> onChunk, CancellationToken ct)
    {
        model = model.StartsWith("models/") ? model[7..] : model;
        var payload = request.ToJsonString();
        using var req = NewRequest(HttpMethod.Post, $"{BaseUrl}/models/{model}:streamGenerateContent?alt=sse");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        _ledger?.Record("gemini-rest:" + model, payload.Length);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var err = ParseError((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), resp.Headers.RetryAfter);
            _usage?.RecordError(model, err);
            throw err;
        }
        using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        JsonObject? usage = null;
        bool first = true;
        var data = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null || line.Length == 0)
            {
                // a blank line ends one event
                if (data.Length > 0)
                {
                    JsonObject? chunk = null;
                    try { chunk = JsonNode.Parse(data.ToString()) as JsonObject; } catch (JsonException) { }
                    data.Clear();
                    if (chunk is not null)
                    {
                        if (chunk["error"] is not null) throw ParseError(500, chunk.ToJsonString());
                        if (first) { first = false; Metrics.Record("rest." + model + ".first_chunk_ms", sw.Elapsed.TotalMilliseconds); }
                        if (chunk["usageMetadata"] is JsonObject u) usage = u;
                        onChunk(chunk);
                    }
                }
                if (line is null) break;
                continue;
            }
            if (line.StartsWith("data:")) data.Append(line.AsSpan(5).TrimStart());
        }
        _usage?.RecordRest(model, usage);
    }

    /// <summary>
    /// Text to speech with a Gemini TTS model through the Interactions API (verified against the speech-generation docs,
    /// 2026-12-18): returns raw 24 kHz mono 16-bit PCM. <paramref name="voice"/> is a prebuilt voice name (Puck, Kore, …).
    /// </summary>
    public async Task<byte[]> SpeakAsync(string model, string text, string voice, string? style, CancellationToken ct)
    {
        var content = new JsonObject { ["type"] = "text", ["text"] = text };
        if (!string.IsNullOrWhiteSpace(style))
            content["annotations"] = new JsonArray(new JsonObject { ["type"] = "speech_metadata", ["style"] = style });
        var body = new JsonObject
        {
            ["model"] = model,
            ["input"] = new JsonArray(new JsonObject { ["type"] = "user_input", ["content"] = new JsonArray(content) }),
            ["response_format"] = new JsonObject { ["type"] = "audio", ["mime_type"] = "audio/l16", ["sample_rate"] = 24000 },
            ["generation_config"] = new JsonObject { ["speech_config"] = new JsonArray(new JsonObject { ["voice"] = voice }) },
        };
        var payload = body.ToJsonString();
        using var req = NewRequest(HttpMethod.Post, $"{BaseUrl}/interactions");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        _ledger?.Record("gemini-tts:" + model, payload.Length);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var respBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var err = ParseError((int)resp.StatusCode, respBody, resp.Headers.RetryAfter);
            _usage?.RecordError(model, err);
            throw err;
        }
        var pcm = ExtractInteractionAudio(JsonNode.Parse(respBody) as JsonObject);
        _usage?.RecordRest(model, (JsonNode.Parse(respBody) as JsonObject)?["usage"] as JsonObject);
        return pcm ?? throw new GeminiApiException(500, "NO_AUDIO", "The speech model returned no audio.", null, Array.Empty<QuotaViolation>());
    }

    /// <summary>The last audio block of an Interactions response (steps[].content[] with type "audio"), WAV header removed.</summary>
    public static byte[]? ExtractInteractionAudio(JsonObject? root)
    {
        string? b64 = null;
        foreach (var step in root?["steps"]?.AsArray() ?? new JsonArray())
            foreach (var c in step?["content"]?.AsArray() ?? new JsonArray())
                if (c?["type"]?.GetValue<string>() == "audio" && c["data"] is JsonValue v) b64 = v.GetValue<string>();
        if (b64 is null) return null;
        var bytes = Convert.FromBase64String(b64);
        // a unary default would be WAV: skip the RIFF header if one came back anyway
        if (bytes.Length > 44 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F')
        {
            int i = 12;
            while (i + 8 <= bytes.Length)
            {
                int size = BitConverter.ToInt32(bytes, i + 4);
                if (bytes[i] == 'd' && bytes[i + 1] == 'a' && bytes[i + 2] == 't' && bytes[i + 3] == 'a')
                    return bytes.AsSpan(i + 8, Math.Min(size, bytes.Length - i - 8)).ToArray();
                i += 8 + Math.Max(0, size);
            }
            return bytes[44..];
        }
        return bytes;
    }

    public static GeminiApiException ParseError(int status, string body, RetryConditionHeaderValue? retryHeader = null)
    {
        string? statusText = null;
        string message = $"HTTP {status}";
        TimeSpan? retry = retryHeader?.Delta;
        var quotas = new List<QuotaViolation>();
        try
        {
            var root = JsonNode.Parse(body);
            var err = root?["error"];
            if (err is not null)
            {
                statusText = err["status"]?.GetValue<string>();
                message = err["message"]?.GetValue<string>() ?? message;
                foreach (var d in err["details"]?.AsArray() ?? new JsonArray())
                {
                    var type = d?["@type"]?.GetValue<string>() ?? "";
                    if (type.EndsWith("RetryInfo"))
                        retry = ParseDuration(d!["retryDelay"]?.GetValue<string>()) ?? retry;
                    else if (type.EndsWith("QuotaFailure"))
                        foreach (var v in d!["violations"]?.AsArray() ?? new JsonArray())
                            quotas.Add(new QuotaViolation(
                                v?["quotaMetric"]?.GetValue<string>(),
                                v?["quotaId"]?.GetValue<string>(),
                                v?["quotaValue"]?.ToString(),
                                v?["quotaDimensions"]?["model"]?.GetValue<string>()));
                }
            }
        }
        catch (JsonException) { message = $"HTTP {status}: {Truncate(body, 300)}"; }
        return new GeminiApiException(status, statusText, SecretRedactor.Redact(message), retry, quotas);
    }

    /// <summary>Parses protobuf JSON durations such as "36s", "1.5s", "0.250s".</summary>
    public static TimeSpan? ParseDuration(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        if (s.EndsWith("s") && double.TryParse(s[..^1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var secs))
            return TimeSpan.FromSeconds(secs);
        return null;
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "...";

    // ---- helpers for building/reading generateContent payloads -------------------------------------

    public static string? ExtractText(JsonObject response)
    {
        var parts = response["candidates"]?[0]?["content"]?["parts"]?.AsArray();
        if (parts is null) return null;
        var sb = new StringBuilder();
        foreach (var p in parts)
            if (p?["text"] is JsonValue v && p["thought"]?.GetValue<bool>() != true) sb.Append(v.GetValue<string>());
        return sb.Length == 0 ? null : sb.ToString();
    }

    public static JsonObject UserText(string text) =>
        new() { ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["text"] = text }) };
}

/// <summary>Picks concrete model ids based on what the key can actually use.</summary>
public static class ModelCatalog
{
    /// <summary>Newest Flash-Lite text model (excludes tts/image/live variants). Prefers stable over preview.</summary>
    public static string? PickNewestFlashLite(IEnumerable<ModelInfo> models)
    {
        var candidates = models
            .Where(m => m.Methods.Contains("generateContent"))
            .Select(m => m.Id)
            .Where(id => id.Contains("flash-lite", StringComparison.OrdinalIgnoreCase))
            .Where(id => !id.Contains("tts") && !id.Contains("image") && !id.Contains("live") && !id.Contains("audio"))
            .Where(id => id.StartsWith("gemini-"))
            .ToList();
        var versioned = candidates
            .Select(id => (id, ver: ParseVersion(id), preview: id.Contains("preview") || id.Contains("exp")))
            .Where(x => x.ver is not null)
            .OrderByDescending(x => x.ver!.Value)
            .ThenBy(x => x.preview)
            .ToList();
        if (versioned.Count > 0) return versioned[0].id;
        return candidates.FirstOrDefault(c => c.Contains("latest")) ?? candidates.FirstOrDefault();
    }

    /// <summary>
    /// Model for the think tool: the newest stable Flash (not Lite) text model this key lists, else the newest Flash-Lite.
    /// Pro models are skipped on purpose: their free-tier limits are much tighter.
    /// </summary>
    public static string? PickSmart(IEnumerable<ModelInfo> models)
    {
        var flash = models
            .Where(m => m.Methods.Contains("generateContent"))
            .Select(m => m.Id)
            .Where(id => id.StartsWith("gemini-") && id.Contains("flash", StringComparison.OrdinalIgnoreCase) && !id.Contains("lite"))
            .Where(id => !id.Contains("tts") && !id.Contains("image") && !id.Contains("live") && !id.Contains("audio"))
            .Select(id => (id, ver: ParseVersion(id), preview: id.Contains("preview") || id.Contains("exp")))
            .Where(x => x.ver is not null)
            .OrderByDescending(x => x.ver!.Value).ThenBy(x => x.preview).ThenBy(x => x.id.Length)
            .Select(x => x.id)
            .FirstOrDefault();
        return flash ?? PickNewestFlashLite(models);
    }

    /// <summary>Text models this key can use for subagents (newest first), for the settings picker.</summary>
    public static IReadOnlyList<string> WorkerCandidates(IEnumerable<ModelInfo> models) => models
        .Where(m => m.Methods.Contains("generateContent"))
        .Select(m => m.Id)
        .Where(id => !id.Contains("tts") && !id.Contains("image") && !id.Contains("live") && !id.Contains("audio") && !id.Contains("embedding"))
        .OrderByDescending(id => ParseVersion(id) ?? 0).ThenBy(id => id)
        .ToList();

    /// <summary>
    /// Resolves what the user typed (an exact id like "gemini-x-flash", or a family word like "hydrogen") to a model this key
    /// really lists: exact match first, else the newest listed model whose id contains the text. Null = nothing matches.
    /// </summary>
    public static string? Match(IEnumerable<ModelInfo> models, string wanted)
    {
        wanted = wanted.Trim();
        if (wanted.StartsWith("models/")) wanted = wanted[7..];
        var list = WorkerCandidates(models);
        if (list.Contains(wanted, StringComparer.OrdinalIgnoreCase)) return list.First(x => x.Equals(wanted, StringComparison.OrdinalIgnoreCase));
        var hits = list.Where(x => x.Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (hits.Count == 0) return null;
        return hits.OrderBy(x => x.Contains("preview") || x.Contains("exp")).First(); // list is newest-first; prefer stable
    }

    public static string? PickLiveModel(IEnumerable<ModelInfo> models, string preferred)
    {
        var live = models.Where(m => m.Methods.Contains("bidiGenerateContent")).Select(m => m.Id).ToList();
        preferred = preferred.StartsWith("models/") ? preferred[7..] : preferred;
        if (live.Contains(preferred)) return preferred;
        // fall back to the newest general conversational live model (not translate/transcribe/robotics)
        return live
            .Where(id => id.StartsWith("gemini-") && !id.Contains("translate") && !id.Contains("transcribe") && !id.Contains("robotics"))
            .Select(id => (id, ver: ParseVersion(id)))
            .OrderByDescending(x => x.ver ?? 0)
            .ThenBy(x => x.id.Contains("preview"))
            .Select(x => x.id)
            .FirstOrDefault();
    }

    /// <summary>"gemini-3.5-flash-lite" -> 3.5 ; "gemini-4-live" -> 4.</summary>
    public static double? ParseVersion(string id)
    {
        var m = System.Text.RegularExpressions.Regex.Match(id, @"^gemini-(\d+(?:\.\d+)?)");
        return m.Success ? double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }
}
