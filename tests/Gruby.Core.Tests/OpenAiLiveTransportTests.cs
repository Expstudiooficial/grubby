using System.Text.Json.Nodes;
using System.Threading.Channels;
using Gruby.Core.Gemini.Live;
using Gruby.Core.OpenAi;
using Xunit;

namespace Gruby.Core.Tests;

public class OpenAiLiveTransportTests
{
    private sealed class FakeSocket : ILiveTransport
    {
        public readonly List<JsonObject> Sent = new();
        public readonly Channel<string> Incoming = Channel.CreateUnbounded<string>();
        public Uri? Uri; public IReadOnlyDictionary<string, string>? Headers;
        public int? CloseCode => null; public string? CloseReason => null;
        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct) { Uri = uri; Headers = headers; return Task.CompletedTask; }
        public Task SendAsync(string json, CancellationToken ct) { lock (Sent) Sent.Add((JsonObject)JsonNode.Parse(json)!); return Task.CompletedTask; }
        public async Task<string?> ReceiveAsync(CancellationToken ct) => await Incoming.Reader.ReadAsync(ct);
        public Task CloseAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public List<JsonObject> OfType(string t) { lock (Sent) return Sent.Where(e => e["type"]?.GetValue<string>() == t).ToList(); }
    }

    private static (OpenAiLiveTransport t, FakeSocket s, Func<DateTimeOffset> now, Action<double> advance) Make()
    {
        var s = new FakeSocket();
        var clock = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        var t = new OpenAiLiveTransport(new OpenAiLiveOptions { ApiKey = () => "sk-test", Socket = () => s, Now = () => clock });
        return (t, s, () => clock, ms => clock = clock.AddMilliseconds(ms));
    }

    private static readonly string Setup = new JsonObject
    {
        ["setup"] = new JsonObject
        {
            ["model"] = "models/gemini-4-live",
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = "You are Gruby." }) },
            ["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = new JsonArray(new JsonObject
            {
                ["name"] = "open_app", ["description"] = "Open an app.", ["behavior"] = "BLOCKING",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "OBJECT",
                    ["properties"] = new JsonObject { ["name"] = new JsonObject { ["type"] = "STRING" }, ["tabs"] = new JsonObject { ["type"] = "ARRAY", ["items"] = new JsonObject { ["type"] = "INTEGER" } } },
                    ["required"] = new JsonArray("name"),
                },
            }) }),
        },
    }.ToJsonString();

    private static async Task<List<JsonObject>> Drain(OpenAiLiveTransport t)
    {
        var list = new List<JsonObject>();
        using var cts = new CancellationTokenSource(300);
        try { while (await t.ReceiveAsync(cts.Token) is { } m) list.Add((JsonObject)JsonNode.Parse(m)!); }
        catch (OperationCanceledException) { }
        return list;
    }

    [Fact]
    public async Task Connects_to_OpenAI_with_bearer_key_and_starts_a_delegating_session()
    {
        var (t, s, _, _) = Make();
        await t.ConnectAsync(new Uri("wss://example.invalid/gemini"), new Dictionary<string, string> { ["x-goog-api-key"] = "gemini" }, default);
        Assert.Equal(OpenAiLiveTransport.Endpoint, s.Uri!.ToString());
        Assert.Equal("Bearer sk-test", s.Headers!["Authorization"]);
        Assert.False(s.Headers.ContainsKey("x-goog-api-key"));

        await t.SendAsync(Setup, default);
        var start = Assert.Single(s.OfType("session.start"))["session"]!;
        Assert.Equal("gpt-live-1.2", start["model"]!.GetValue<string>());
        Assert.Equal(24000, start["audio"]!["format"]!["rate"]!.GetValue<int>());
        Assert.Equal("high", start["speech_eagerness"]!.GetValue<string>());
        Assert.StartsWith("You are Gruby.", start["instructions"]!.GetValue<string>());
        var resp = start["delegation"]!["responses"]!;
        Assert.Equal("responses", start["delegation"]!["type"]!.GetValue<string>());
        Assert.Equal("gpt-6.1-terra", resp["model"]!.GetValue<string>());
        var tool = resp["tools"]![0]!;
        Assert.Equal("function", tool["type"]!.GetValue<string>());
        Assert.Equal("object", tool["parameters"]!["type"]!.GetValue<string>());
        Assert.Equal("string", tool["parameters"]!["properties"]!["name"]!["type"]!.GetValue<string>());
        Assert.Equal("integer", tool["parameters"]!["properties"]!["tabs"]!["items"]!["type"]!.GetValue<string>());
        Assert.Null(tool["behavior"]);
        await t.DisposeAsync();
    }

    [Fact]
    public async Task Missing_key_fails_before_any_connection()
    {
        var s = new FakeSocket();
        var t = new OpenAiLiveTransport(new OpenAiLiveOptions { ApiKey = () => null, Socket = () => s });
        await Assert.ThrowsAsync<InvalidOperationException>(() => t.ConnectAsync(new Uri("wss://x"), new Dictionary<string, string>(), default));
        Assert.Null(s.Uri);
    }

    [Fact]
    public async Task Audio_waits_for_session_started_then_goes_up_as_24kHz()
    {
        var (t, s, _, _) = Make();
        await t.ConnectAsync(new Uri("wss://x"), new Dictionary<string, string>(), default);
        await t.SendAsync(Setup, default);
        var pcm = Convert.ToBase64String(new byte[3200]); // 100 ms at 16 kHz
        string Audio() => new JsonObject { ["realtimeInput"] = new JsonObject { ["audio"] = new JsonObject { ["data"] = pcm } } }.ToJsonString();
        await t.SendAsync(Audio(), default);
        Assert.Empty(s.OfType("session.input_audio.append"));

        t.Handle("""{"type":"session.started","session":{"id":"s1"}}""");
        await t.SendAsync(Audio(), default);
        var sent = Convert.FromBase64String(Assert.Single(s.OfType("session.input_audio.append"))["audio"]!.GetValue<string>());
        Assert.InRange(sent.Length / 2, 2390, 2410); // ~2400 samples = 100 ms at 24 kHz
        Assert.Contains(await Drain(t), m => m.ContainsKey("setupComplete"));
        await t.DisposeAsync();
    }

    [Fact]
    public void Upsampler_is_continuous_across_chunks()
    {
        var up = new OpenAiLiveTransport.Upsampler();
        var ramp = Enumerable.Range(0, 320).Select(i => (short)(i * 50)).ToArray();
        byte[] Bytes(IEnumerable<short> x) => x.SelectMany(BitConverter.GetBytes).ToArray();
        var a = up.Process(Bytes(ramp.Take(160)));
        var b = up.Process(Bytes(ramp.Skip(160)));
        var all = a.Concat(b).ToArray();
        var outS = Enumerable.Range(0, all.Length / 2).Select(i => BitConverter.ToInt16(all, i * 2)).ToArray();
        for (int i = 1; i < outS.Length; i++) Assert.InRange(outS[i] - outS[i - 1], 30, 37); // 50 * 2/3 per step, no jumps
    }

    [Fact]
    public async Task Backend_function_calls_become_tool_calls_and_results_resume_the_backend_once()
    {
        var (t, s, _, _) = Make();
        await t.ConnectAsync(new Uri("wss://x"), new Dictionary<string, string>(), default);
        t.Handle("""{"type":"response.event","event":{"type":"response.output_item.done","item":{"id":"fc_1","call_id":"call_1","type":"function_call","name":"open_app","arguments":"{\"name\":\"Spotify\"}"}}}""");
        t.Handle("""{"type":"response.event","event":{"type":"response.output_item.done","item":{"id":"fc_2","call_id":"call_2","type":"function_call","name":"look","arguments":""}}}""");
        var calls = (await Drain(t)).Where(m => m.ContainsKey("toolCall")).Select(m => m["toolCall"]!["functionCalls"]![0]!).ToList();
        Assert.Equal(2, calls.Count);
        Assert.Equal("call_1", calls[0]["id"]!.GetValue<string>());
        Assert.Equal("Spotify", calls[0]["args"]!["name"]!.GetValue<string>());

        string Resp(string id, bool img) => new JsonObject { ["toolResponse"] = new JsonObject { ["functionResponses"] = new JsonArray(new JsonObject
        {
            ["id"] = id, ["name"] = "x", ["response"] = new JsonObject { ["ok"] = true },
            ["parts"] = img ? new JsonArray(new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = "image/jpeg", ["data"] = "AAAA" } }) : null,
        }) } }.ToJsonString();
        await t.SendAsync(Resp("call_1", false), default);
        Assert.Empty(s.OfType("response.create")); // call_2 still running
        await t.SendAsync(Resp("call_2", true), default);
        Assert.Single(s.OfType("response.create"));
        var items = s.OfType("response.item.create").Select(e => e["item"]!).ToList();
        Assert.Equal(new[] { "call_1", "call_2" }, items.Where(i => i["type"]!.GetValue<string>() == "function_call_output").Select(i => i["call_id"]!.GetValue<string>()));
        var image = items.Single(i => i["type"]!.GetValue<string>() == "message")["content"]!.AsArray().Last()!;
        Assert.Equal("input_image", image["type"]!.GetValue<string>());
        Assert.Equal("data:image/jpeg;base64,AAAA", image["image_url"]!.GetValue<string>());
        await t.DisposeAsync();
    }

    [Fact]
    public async Task Speech_is_forwarded_and_the_turn_ends_after_a_quiet_gap_but_not_while_a_tool_runs()
    {
        var (t, _, _, advance) = Make();
        await t.ConnectAsync(new Uri("wss://x"), new Dictionary<string, string>(), default);
        t.Handle("""{"type":"session.output_transcript.delta","delta":"On it."}""");
        t.Handle("""{"type":"session.output_audio.delta","delta":"AAAA"}""");
        t.Handle("""{"type":"response.event","event":{"type":"response.output_item.done","item":{"call_id":"c","type":"function_call","name":"open_app","arguments":"{}"}}}""");
        advance(5000); t.Tick();
        var first = await Drain(t);
        Assert.Contains(first, m => m["serverContent"]?["outputTranscription"]?["text"]?.GetValue<string>() == "On it.");
        Assert.Contains(first, m => m["serverContent"]?["modelTurn"]?["parts"]?[0]?["inlineData"]?["mimeType"]?.GetValue<string>() == "audio/pcm;rate=24000");
        Assert.DoesNotContain(first, m => m["serverContent"]?["turnComplete"] is not null); // tool still pending

        await t.SendAsync(new JsonObject { ["toolResponse"] = new JsonObject { ["functionResponses"] = new JsonArray(new JsonObject { ["id"] = "c", ["response"] = new JsonObject() }) } }.ToJsonString(), default);
        t.Handle("""{"type":"session.output_transcript.delta","delta":"Spotify is open."}""");
        advance(1000); t.Tick();
        Assert.Contains(await Drain(t), m => m["serverContent"]?["turnComplete"]?.GetValue<bool>() == true);
        await t.DisposeAsync();
    }

    [Fact]
    public async Task Talking_over_playback_flushes_it_when_the_model_stops_sending()
    {
        var (t, _, _, advance) = Make();
        await t.ConnectAsync(new Uri("wss://x"), new Dictionary<string, string>(), default);
        t.Handle("{\"type\":\"session.output_audio.delta\",\"delta\":\"" + Convert.ToBase64String(new byte[48000 * 3]) + "\"}"); // 3 s queued
        advance(200);
        t.Handle("""{"type":"session.input_transcript.delta","delta":"wait stop"}""");
        advance(500); t.Tick();
        Assert.Contains(await Drain(t), m => m["serverContent"]?["interrupted"]?.GetValue<bool>() == true);
        await t.DisposeAsync();
    }

    [Fact]
    public async Task Auth_errors_close_with_1008()
    {
        var (t, _, _, _) = Make();
        await t.ConnectAsync(new Uri("wss://x"), new Dictionary<string, string>(), default);
        t.Handle("""{"type":"error","error":{"type":"authentication_error","code":"invalid_api_key","message":"bad key"}}""");
        Assert.Equal(1008, t.CloseCode);
        await t.DisposeAsync();
    }
}
