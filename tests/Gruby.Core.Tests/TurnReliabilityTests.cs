using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Gruby.Core.Config;
using Gruby.Core.Gemini;
using Gruby.Core.Gemini.Cascade;
using Gruby.Core.Gemini.Live;
using Xunit;

namespace Gruby.Core.Tests;

/// <summary>Every accepted turn ends in an answer, an action, a spoken error or a cancellation; the voice never eats an answer.</summary>
public class TurnReliabilityTests
{
    private sealed class Backend : ICascadeBackend
    {
        public readonly List<(string model, JsonObject req)> Calls = new();
        public Func<string, int, List<JsonObject>> Reply = (_, _) => new() { Chunk(Text("Sure.")) };
        public Func<string, int, TimeSpan> Delay = (_, _) => TimeSpan.Zero;
        public TimeSpan SpeakDelay = TimeSpan.Zero;
        public int Spoken;
        public async Task StreamAsync(string model, JsonObject request, Action<JsonObject> onChunk, CancellationToken ct)
        {
            int n;
            lock (Calls) { Calls.Add((model, request)); n = Calls.Count; }
            var d = Delay(model, n);
            if (d > TimeSpan.Zero) await Task.Delay(d, ct);
            foreach (var c in Reply(model, n)) onChunk(c);
        }
        public async Task<byte[]> SpeakAsync(string text, string voice, CancellationToken ct)
        {
            Interlocked.Increment(ref Spoken);
            if (SpeakDelay > TimeSpan.Zero) await Task.Delay(SpeakDelay, ct);
            return new byte[4800];
        }
    }

    private static JsonObject Chunk(params JsonObject[] parts) => new()
    {
        ["candidates"] = new JsonArray(new JsonObject { ["content"] = new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(parts) } })
    };
    private static JsonObject Finish(string reason) => new() { ["candidates"] = new JsonArray(new JsonObject { ["finishReason"] = reason }) };
    private static JsonObject Text(string t) => new() { ["text"] = t };
    private static JsonObject Call(string name) => new() { ["functionCall"] = new JsonObject { ["name"] = name, ["args"] = new JsonObject() } };
    private static ModelLadder Ladder() => new(() => new[] { "gemini-4-hydrogen", "gemini-3.8-flash", "gemini-3.5-flash-lite" });

    private static async Task<CascadeTransport> Open(CascadeOptions o)
    {
        var t = new CascadeTransport(o);
        await t.ConnectAsync(new Uri("wss://x"), new Dictionary<string, string>(), default);
        var setup = LiveMessages.Setup(new LiveSetupOptions
        {
            SystemInstruction = "You are Gruby.", Voice = "Kore",
            FunctionDeclarations = { new JsonObject { ["name"] = "app", ["description"] = "d" } },
        }, null);
        await t.SendAsync(setup.ToJsonString(), default);
        return t;
    }

    private static async Task<List<string>> Read(CascadeTransport t, Func<string, bool> stop, int ms = 6000)
    {
        var got = new List<string>();
        using var cts = new CancellationTokenSource(ms);
        try
        {
            while (true)
            {
                var m = await t.ReceiveAsync(cts.Token);
                if (m is null) return got;
                got.Add(m);
                if (stop(m)) return got;
            }
        }
        catch (OperationCanceledException) { return got; }
    }

    private static bool Done(string m) => m.Contains("turnComplete");
    private static Task Say(CascadeTransport t, string text) => t.SendAsync(LiveMessages.Text(text).ToJsonString(), default);
    private static int IndexOf(List<string> got, string needle) => got.FindIndex(m => m.Contains(needle));

    [Fact]
    public async Task An_empty_answer_is_retried_once_then_said_out_loud()
    {
        var b = new Backend { Reply = (_, _) => new() { Chunk() } };
        var t = await Open(new CascadeOptions { Backend = b, Ladder = Ladder() });
        await Say(t, "hello");
        var got = await Read(t, Done);
        Assert.Equal(2, b.Calls.Count);
        Assert.Contains(got, m => m.Contains("outputTranscription") && m.Contains("empty answer"));
        Assert.True(IndexOf(got, "turnComplete") >= 0);
        await t.DisposeAsync();
    }

    [Fact]
    public async Task An_empty_text_part_is_never_sent_back_to_the_api()
    {
        var b = new Backend { Reply = (_, n) => n <= 2 ? new() { Chunk() } : new() { Chunk(Text("Hi.")) } };
        var t = await Open(new CascadeOptions { Backend = b, Ladder = Ladder() });
        await Say(t, "one");
        await Read(t, Done);
        await Say(t, "two");
        await Read(t, Done);
        Assert.DoesNotContain("\"text\":\"\"", b.Calls.Last().req.ToJsonString());
        await t.DisposeAsync();
    }

    [Fact]
    public async Task A_blocked_answer_is_explained_without_retrying()
    {
        var b = new Backend { Reply = (_, _) => new() { Finish("SAFETY") } };
        var t = await Open(new CascadeOptions { Backend = b, Ladder = Ladder() });
        await Say(t, "something");
        var got = await Read(t, Done);
        Assert.Single(b.Calls);
        Assert.Contains(got, m => m.Contains("answer that one"));
        await t.DisposeAsync();
    }

    [Fact]
    public async Task Noise_is_ignored_without_a_retry_or_speech()
    {
        var b = new Backend { Reply = (_, _) => new() { Chunk(Text("⟦⟧")) } };
        var t = await Open(new CascadeOptions { Backend = b, Ladder = Ladder() });
        var sound = Concat(Tone(0.3, 600), Tone(0, 1000));
        for (int i = 0; i < sound.Length; i += 3200)
            await t.SendAsync(LiveMessages.Audio(sound.AsSpan(i, Math.Min(3200, sound.Length - i))).ToJsonString(), default);
        var got = await Read(t, Done);
        Assert.Single(b.Calls);
        Assert.Equal(0, b.Spoken);
        Assert.DoesNotContain(got, m => m.Contains("outputTranscription"));
        await t.DisposeAsync();
    }

    [Fact]
    public async Task A_silent_model_hits_its_deadline_and_the_next_model_answers()
    {
        var b = new Backend
        {
            Delay = (model, _) => model == "gemini-4-hydrogen" ? TimeSpan.FromSeconds(10) : TimeSpan.Zero,
            Reply = (model, _) => new() { Chunk(Text("From " + model + ".")) },
        };
        var ladder = Ladder();
        var t = await Open(new CascadeOptions { Backend = b, Ladder = ladder, FirstOutputTimeout = _ => TimeSpan.FromMilliseconds(300) });
        await Say(t, "hi");
        var got = await Read(t, Done);
        Assert.Contains(got, m => m.Contains("From gemini-3.8-flash"));
        Assert.Equal("gemini-3.8-flash", ladder.Current); // hydrogen rests briefly, as after a server error
        await t.DisposeAsync();
    }

    [Fact]
    public async Task A_tool_that_never_reports_back_does_not_hang_the_turn()
    {
        var b = new Backend { Reply = (_, n) => n == 1 ? new() { Chunk(Call("app")) } : new() { Chunk(Text("It didn't open, sorry.")) } };
        var t = await Open(new CascadeOptions { Backend = b, Ladder = Ladder(), ToolWaitLimit = TimeSpan.FromMilliseconds(300) });
        await Say(t, "open spotify");
        var got = await Read(t, Done);
        Assert.Equal(2, b.Calls.Count);
        Assert.Contains("report back in time", b.Calls[1].req.ToJsonString());
        Assert.Contains(got, m => m.Contains("open, sorry"));
        await t.DisposeAsync();
    }

    [Fact]
    public async Task Tools_start_while_on_it_is_still_being_voiced()
    {
        var b = new Backend { SpeakDelay = TimeSpan.FromMilliseconds(800), Reply = (_, n) => n == 1 ? new() { Chunk(Text("On it, boss. "), Call("app")) } : new() { Chunk(Text("Done.")) } };
        var t = await Open(new CascadeOptions { Backend = b, Ladder = Ladder() });
        await Say(t, "open spotify");
        var got = await Read(t, m => m.Contains("toolCall"));
        Assert.Contains(got, m => m.Contains("toolCall"));
        Assert.True(IndexOf(got, "toolCall") < Math.Max(0, IndexOf(got, "audio/pcm")) || IndexOf(got, "audio/pcm") < 0,
            "the tool call must not wait for the voice");
        await t.DisposeAsync();
    }

    [Fact]
    public async Task Auto_thinking_goes_deeper_after_a_failed_step()
    {
        var b = new Backend { Reply = (_, n) => n == 1 ? new() { Chunk(Call("app")) } : new() { Chunk(Text("Trying another way.")) } };
        var t = await Open(new CascadeOptions { Backend = b, Ladder = Ladder(), Thinking = () => "auto" });
        await Say(t, "open spotify");
        var call = await Read(t, m => m.Contains("toolCall"));
        var id = JsonNode.Parse(call.Last())!["toolCall"]!["functionCalls"]![0]!["id"]!.GetValue<string>();
        await t.SendAsync(new JsonObject { ["toolResponse"] = new JsonObject { ["functionResponses"] = new JsonArray(new JsonObject
            { ["id"] = id, ["name"] = "app", ["response"] = new JsonObject { ["ok"] = false, ["error"] = "not found" } }) } }.ToJsonString(), default);
        await Read(t, Done);
        Assert.Equal("low", b.Calls[0].req["generationConfig"]!["thinkingConfig"]!["thinkingLevel"]!.GetValue<string>());
        Assert.Equal("medium", b.Calls[1].req["generationConfig"]!["thinkingConfig"]!["thinkingLevel"]!.GetValue<string>());
        await t.DisposeAsync();
    }

    [Fact]
    public async Task Offline_only_never_touches_the_cloud_voice()
    {
        var b = new Backend { Reply = (_, _) => new() { Chunk(Text("Hello there. How are you?")) } };
        int local = 0;
        var t = await Open(new CascadeOptions
        {
            Backend = b, Ladder = Ladder(), VoiceMode = () => VoiceOutputMode.OfflineOnly,
            LocalVoices = new[] { new LocalVoice("test voice", (_, _) => { Interlocked.Increment(ref local); return Task.FromResult<byte[]?>(new byte[4800]); }) },
        });
        await Say(t, "hi");
        var got = await Read(t, Done);
        Assert.Equal(0, b.Spoken);
        Assert.True(local > 0);
        Assert.Contains(got, m => m.Contains("audio/pcm"));
        await t.DisposeAsync();
    }

    [Fact]
    public async Task A_slow_cloud_voice_falls_back_offline_and_the_text_shows_first()
    {
        var b = new Backend { SpeakDelay = TimeSpan.FromSeconds(10), Reply = (_, _) => new() { Chunk(Text("Your answer is forty two.")) } };
        var t = await Open(new CascadeOptions
        {
            Backend = b, Ladder = Ladder(), CloudVoiceTimeout = _ => TimeSpan.FromMilliseconds(200),
            LocalVoices = new[] { new LocalVoice("test voice", (_, _) => Task.FromResult<byte[]?>(new byte[4800])) },
        });
        await Say(t, "what's the answer");
        var got = await Read(t, Done);
        Assert.True(IndexOf(got, "forty two") >= 0 && IndexOf(got, "forty two") < IndexOf(got, "audio/pcm"));
        Assert.Contains("no audio within", t.LastVoiceFallbackReason);
        await t.DisposeAsync();
    }

    [Fact]
    public async Task When_no_voice_works_the_answer_is_still_shown()
    {
        var b = new Backend { Reply = (_, _) => new() { Chunk(Text("Still here.")) } };
        var t = await Open(new CascadeOptions { Backend = b, Ladder = Ladder(), VoiceMode = () => VoiceOutputMode.OfflineOnly });
        await Say(t, "hi");
        var got = await Read(t, Done);
        Assert.Contains(got, m => m.Contains("outputTranscription") && m.Contains("Still here"));
        await t.DisposeAsync();
    }

    // ---------------------------------------------------------------- voice detector ownership

    [Fact]
    public void A_stream_the_brain_accepted_is_sent_even_if_this_detector_stayed_quiet()
    {
        var seg = new UtteranceSegmenter();
        byte[]? sent = null; string? dropped = null;
        seg.Utterance += p => sent = p;
        seg.Discarded += why => dropped = why;
        // quiet speech: loud enough for the soft bar, flickering so it never stays loud for the full start window
        var now = DateTimeOffset.UtcNow;
        for (int i = 0; i < 25; i++) seg.Feed(Tone(i % 3 == 2 ? 0.0 : 0.012, 20), now);
        seg.ForceEnd(); // the brain says the user stopped talking
        Assert.NotNull(sent);
        Assert.Null(dropped);
    }

    [Fact]
    public void A_click_is_dropped_with_a_reason_never_silently()
    {
        var seg = new UtteranceSegmenter();
        byte[]? sent = null; string? dropped = null;
        seg.Utterance += p => sent = p;
        seg.Discarded += why => dropped = why;
        var now = DateTimeOffset.UtcNow;
        seg.Feed(Tone(0.4, 40), now);
        for (int i = 0; i < 10; i++) seg.Feed(Tone(0, 20), now);
        seg.ForceEnd();
        Assert.Null(sent);
        Assert.NotNull(dropped);
    }

    // ---------------------------------------------------------------- audio

    [Fact]
    public void Clean_speech_removes_the_dc_offset_and_edge_clicks_without_clipping()
    {
        var s = new float[24000];
        for (int i = 0; i < s.Length; i++) s[i] = 0.05f + 0.5f * MathF.Sin(2 * MathF.PI * 200 * i / 24000f); // DC 0.05 like Kokoro int8
        Gruby.Core.Audio.Pcm.CleanSpeech(s, 24000);
        double dc = s.Skip(2400).Average(v => (double)v);
        Assert.InRange(dc, -0.005, 0.005);
        Assert.Equal(0f, s[0]);
        Assert.InRange(Math.Abs(s[^1]), 0f, 0.001f);
        Assert.True(s.Max(MathF.Abs) <= 0.98f + 1e-4);
    }

    [Theory]
    [InlineData("Ahoj, ako sa mas?", true)]
    [InlineData("Pusti mi to prosim", true)]
    [InlineData("I want to go home now", false)]
    [InlineData("Okay, opening Spotify.", false)]
    public void Slovak_is_recognized_without_diacritics(string text, bool sk) => Assert.Equal(sk, Gruby.Core.Persona.Lang.LooksSlovak(text));

    private static byte[] Tone(double amp, int ms)
    {
        int n = 16 * ms;
        var o = new byte[n * 2];
        for (int i = 0; i < n; i++)
        {
            var v = (short)(amp * 32767 * Math.Sin(2 * Math.PI * 220 * i / 16000.0));
            o[2 * i] = (byte)v; o[2 * i + 1] = (byte)(v >> 8);
        }
        return o;
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
}
