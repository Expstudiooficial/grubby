using System.Text.Json.Nodes;

namespace Gruby.Core.Gemini.Live;

public sealed record FunctionCall(string Id, string Name, JsonObject Args);

public abstract record LiveEvent;
public sealed record SetupCompleteEvent : LiveEvent;
public sealed record AudioChunkEvent(byte[] Pcm, int SampleRate) : LiveEvent;
public sealed record ModelTextEvent(string Text, bool IsThought) : LiveEvent;
public sealed record InputTranscriptEvent(string Text, bool Interim) : LiveEvent;
public sealed record OutputTranscriptEvent(string Text) : LiveEvent;
public sealed record InterruptedEvent : LiveEvent;
public sealed record GenerationCompleteEvent : LiveEvent;
public sealed record TurnCompleteEvent(string? InteractionStatus) : LiveEvent;
public sealed record WaitingForInputEvent : LiveEvent;
public sealed record ToolCallEvent(IReadOnlyList<FunctionCall> Calls) : LiveEvent;
public sealed record ToolCallCancellationEvent(IReadOnlyList<string> Ids) : LiveEvent;
public sealed record GoAwayEvent(TimeSpan? TimeLeft) : LiveEvent;
public sealed record ResumptionUpdateEvent(string? Handle, bool Resumable) : LiveEvent;
public sealed record UsageEvent(JsonObject Usage) : LiveEvent;
public sealed record VoiceActivityEvent(bool Start) : LiveEvent;

/// <summary>Parses BidiGenerateContentServerMessage JSON into strongly typed events.</summary>
public static class LiveMessageParser
{
    public static IReadOnlyList<LiveEvent> Parse(string json)
    {
        var list = new List<LiveEvent>();
        JsonObject? root;
        try { root = JsonNode.Parse(json) as JsonObject; }
        catch { return list; }
        if (root is null) return list;

        if (root.ContainsKey("setupComplete")) list.Add(new SetupCompleteEvent());

        if (root["serverContent"] is JsonObject sc)
        {
            if (sc["interrupted"]?.GetValue<bool>() == true) list.Add(new InterruptedEvent());
            if (sc["inputTranscription"]?["text"] is JsonValue it) list.Add(new InputTranscriptEvent(it.GetValue<string>(), false));
            if (sc["interimInputTranscription"]?["text"] is JsonValue iit) list.Add(new InputTranscriptEvent(iit.GetValue<string>(), true));
            if (sc["modelTurn"]?["parts"] is JsonArray parts)
            {
                foreach (var p in parts)
                {
                    if (p?["inlineData"] is JsonObject inline)
                    {
                        var mime = inline["mimeType"]?.GetValue<string>() ?? "audio/pcm;rate=24000";
                        var data = inline["data"]?.GetValue<string>();
                        if (data is not null && mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                            list.Add(new AudioChunkEvent(Convert.FromBase64String(data), ParseRate(mime) ?? 24000));
                    }
                    else if (p?["text"] is JsonValue t)
                    {
                        list.Add(new ModelTextEvent(t.GetValue<string>(), p["thought"]?.GetValue<bool>() == true));
                    }
                }
            }
            if (sc["outputTranscription"]?["text"] is JsonValue ot) list.Add(new OutputTranscriptEvent(ot.GetValue<string>()));
            if (sc["waitingForInput"]?.GetValue<bool>() == true) list.Add(new WaitingForInputEvent());
            if (sc["generationComplete"]?.GetValue<bool>() == true) list.Add(new GenerationCompleteEvent());
            if (sc["turnComplete"]?.GetValue<bool>() == true) list.Add(new TurnCompleteEvent(sc["interactionStatus"]?.GetValue<string>()));
        }

        if (root["toolCall"]?["functionCalls"] is JsonArray calls)
        {
            var fcs = new List<FunctionCall>();
            foreach (var c in calls)
            {
                if (c is null) continue;
                var args = c["args"] as JsonObject ?? new JsonObject();
                fcs.Add(new FunctionCall(c["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N"),
                    c["name"]?.GetValue<string>() ?? "", (JsonObject)args.DeepClone()));
            }
            if (fcs.Count > 0) list.Add(new ToolCallEvent(fcs));
        }

        if (root["toolCallCancellation"]?["ids"] is JsonArray ids)
            list.Add(new ToolCallCancellationEvent(ids.Select(i => i!.GetValue<string>()).ToList()));

        if (root["goAway"] is JsonObject ga)
            list.Add(new GoAwayEvent(GeminiRestClient.ParseDuration(ga["timeLeft"]?.GetValue<string>())));

        if (root["sessionResumptionUpdate"] is JsonObject ru)
            list.Add(new ResumptionUpdateEvent(ru["newHandle"]?.GetValue<string>(), ru["resumable"]?.GetValue<bool>() ?? false));

        if (root["usageMetadata"] is JsonObject um) list.Add(new UsageEvent((JsonObject)um.DeepClone()));

        if (root["voiceActivity"]?["type"] is JsonValue va)
        {
            var type = va.GetValue<string>();
            if (type == "ACTIVITY_START") list.Add(new VoiceActivityEvent(true));
            else if (type == "ACTIVITY_END") list.Add(new VoiceActivityEvent(false));
        }
        return list;
    }

    private static int? ParseRate(string mime)
    {
        var idx = mime.IndexOf("rate=", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var s = new string(mime[(idx + 5)..].TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(s, out var r) ? r : null;
    }
}

/// <summary>Builds client messages for the Live API.</summary>
public static class LiveMessages
{
    public static JsonObject Setup(LiveSetupOptions o, string? resumeHandle)
    {
        var gen = new JsonObject { ["responseModalities"] = new JsonArray("AUDIO") };
        var speech = new JsonObject();
        if (!string.IsNullOrWhiteSpace(o.Voice))
            speech["voiceConfig"] = new JsonObject { ["prebuiltVoiceConfig"] = new JsonObject { ["voiceName"] = o.Voice } };
        if (!string.IsNullOrWhiteSpace(o.LanguageCode)) speech["languageCode"] = o.LanguageCode;
        if (speech.Count > 0) gen["speechConfig"] = speech;
        if (!string.IsNullOrWhiteSpace(o.ThinkingLevel))
            gen["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = o.ThinkingLevel };

        var setup = new JsonObject
        {
            ["model"] = o.Model.StartsWith("models/") ? o.Model : "models/" + o.Model,
            ["generationConfig"] = gen,
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = o.SystemInstruction }) },
            ["inputAudioTranscription"] = new JsonObject(),
            ["outputAudioTranscription"] = new JsonObject(),
            // Without compression audio sessions end after ~15 min (2 min with images). Sliding window = unlimited.
            // triggerTokens bounds how much context each turn re-reads (and so the input tokens/minute it costs).
            ["contextWindowCompression"] = o.CompressionTriggerTokens is int trig
                ? new JsonObject { ["triggerTokens"] = trig.ToString(), ["slidingWindow"] = new JsonObject { ["targetTokens"] = (trig * 6 / 10).ToString() } }
                : new JsonObject { ["slidingWindow"] = new JsonObject() },
            ["sessionResumption"] = resumeHandle is null ? new JsonObject() : new JsonObject { ["handle"] = resumeHandle },
            ["realtimeInputConfig"] = new JsonObject
            {
                ["automaticActivityDetection"] = new JsonObject
                {
                    ["startOfSpeechSensitivity"] = o.StartSensitivityHigh ? "START_SENSITIVITY_HIGH" : "START_SENSITIVITY_LOW",
                    ["endOfSpeechSensitivity"] = "END_SENSITIVITY_LOW", // don't treat a thinking pause as the end
                    ["prefixPaddingMs"] = 200,
                    ["silenceDurationMs"] = o.SilenceDurationMs,
                },
                ["activityHandling"] = "START_OF_ACTIVITY_INTERRUPTS",
            },
        };
        if (o.FunctionDeclarations.Count > 0)
            setup["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = new JsonArray(o.FunctionDeclarations.Select(f => (JsonNode)f.DeepClone()).ToArray()) });
        return new JsonObject { ["setup"] = setup };
    }

    public static JsonObject Audio(ReadOnlySpan<byte> pcm16k) => new()
    {
        ["realtimeInput"] = new JsonObject
        {
            ["audio"] = new JsonObject { ["data"] = Convert.ToBase64String(pcm16k), ["mimeType"] = "audio/pcm;rate=16000" }
        }
    };

    /// <summary>One frame of a continuous screen "video" stream (JPEG).</summary>
    public static JsonObject Video(ReadOnlySpan<byte> jpeg) => new()
    {
        ["realtimeInput"] = new JsonObject
        {
            ["video"] = new JsonObject { ["data"] = Convert.ToBase64String(jpeg), ["mimeType"] = "image/jpeg" }
        }
    };

    public static JsonObject AudioStreamEnd() => new() { ["realtimeInput"] = new JsonObject { ["audioStreamEnd"] = true } };

    public static JsonObject Text(string text) => new() { ["realtimeInput"] = new JsonObject { ["text"] = text } };

    public static JsonObject ToolResponse(IEnumerable<FunctionResponsePayload> responses)
    {
        var arr = new JsonArray();
        foreach (var r in responses)
        {
            var resp = (JsonObject)r.Response.DeepClone();
            if (r.Scheduling is not null) resp["scheduling"] = r.Scheduling;
            var fr = new JsonObject { ["id"] = r.Id, ["name"] = r.Name, ["response"] = resp };
            if (r.Images.Count > 0)
            {
                // Verified 2026-12-16 against gemini-4-live: images attached as FunctionResponse.parts are seen by
                // the model, whereas frames pushed via realtimeInput.video during a tool call were ignored.
                fr["parts"] = new JsonArray(r.Images.Select(img => (JsonNode)new JsonObject
                {
                    ["inlineData"] = new JsonObject { ["mimeType"] = img.MimeType, ["data"] = Convert.ToBase64String(img.Data) }
                }).ToArray());
            }
            arr.Add(fr);
        }
        return new JsonObject { ["toolResponse"] = new JsonObject { ["functionResponses"] = arr } };
    }
}

public sealed record ImageData(string MimeType, byte[] Data);

public sealed record FunctionResponsePayload(string Id, string Name, JsonObject Response, string? Scheduling, IReadOnlyList<ImageData> Images);

public sealed class LiveSetupOptions
{
    public string Model { get; set; } = "gemini-4-live";
    public string SystemInstruction { get; set; } = "";
    public string? Voice { get; set; }
    public string? LanguageCode { get; set; }
    /// <summary>gemini-4-live: omit/MINIMAL for lowest latency (and sync+async tools); LOW/MEDIUM/HIGH force async-only tools.</summary>
    public string? ThinkingLevel { get; set; }
    public bool StartSensitivityHigh { get; set; } = true;
    public int SilenceDurationMs { get; set; } = 700;
    public List<JsonObject> FunctionDeclarations { get; set; } = new();
    /// <summary>Context size that triggers sliding-window compression (null = server default, 80% of the window).</summary>
    public int? CompressionTriggerTokens { get; set; }
}
