using System.Text.Json;
using System.Text.Json.Nodes;
using Gruby.Core.Audio;
using Gruby.Core.Config;
using Gruby.Core.Gemini;
using Gruby.Core.Gemini.Live;
using Gruby.Core.Security;
using Gruby.Core.Tools.BuiltIn;

namespace Gruby.Core.Tests;

public class WakeEngineTests
{
    // Synthetic "voice": a short harmonic glide with a syllable-like envelope. Different glides stand in for different words.
    private static byte[] Glide(double f0, double f1, double seconds, double gain = 0.3, int seed = 1, double padSeconds = 0.25)
    {
        var rnd = new Random(seed);
        int pad = (int)(16000 * padSeconds), n = (int)(16000 * seconds);
        var pcm = new byte[(pad * 2 + n) * 2];
        double phase = 0;
        for (int i = 0; i < pad * 2 + n; i++)
        {
            double v = (rnd.NextDouble() - 0.5) * 0.004; // room noise
            int j = i - pad;
            if (j >= 0 && j < n)
            {
                double t = (double)j / n;
                double f = f0 + (f1 - f0) * t;
                phase += 2 * Math.PI * f / 16000;
                double env = Math.Sin(Math.PI * t) * (0.6 + 0.4 * Math.Abs(Math.Sin(Math.PI * 2 * t)));
                v += gain * env * (Math.Sin(phase) + 0.5 * Math.Sin(2 * phase) + 0.25 * Math.Sin(3 * phase));
            }
            short s = (short)Math.Clamp(v * 32767, short.MinValue, short.MaxValue);
            pcm[i * 2] = (byte)s; pcm[i * 2 + 1] = (byte)(s >> 8);
        }
        return pcm;
    }

    private static int Stream(TemplateWakeWordDetector d, byte[] audio)
    {
        int hits = 0;
        d.WakeWordDetected += _ => hits++;
        d.Start();
        for (int i = 0; i + 640 <= audio.Length; i += 640) d.Feed(audio[i..(i + 640)]);
        return hits;
    }

    [Fact]
    public void Dtw_of_identical_sequences_is_zero()
    {
        var f = MfccExtractor.ClipFeatures(Glide(200, 400, 0.6));
        Assert.True(f.Length > 25);
        Assert.Equal(0, Dtw.Full(f, f), 3);
    }

    [Fact]
    public void Trained_engine_wakes_on_its_phrase_but_not_on_a_different_one()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gruby-wake-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var d = new TemplateWakeWordDetector(dir) { Sensitivity = 0.6 };
            Assert.False(d.IsAvailable);
            var (ok, msg) = d.Train(new[] { Glide(200, 420, 0.60, seed: 1), Glide(205, 410, 0.65, seed: 2), Glide(195, 430, 0.58, seed: 3) });
            Assert.True(ok, msg);
            Assert.True(d.IsAvailable);

            Assert.True(Stream(d, Glide(202, 418, 0.62, gain: 0.2, seed: 9, padSeconds: 1.0)) >= 1, "should wake on its own phrase");

            var other = new TemplateWakeWordDetector(dir) { Sensitivity = 0.6 }; // reloads from disk
            Assert.True(other.IsAvailable);
            Assert.Equal(0, Stream(other, Glide(600, 150, 0.62, seed: 10, padSeconds: 1.0)));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Training_rejects_too_few_or_silent_samples()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gruby-wake-test-" + Guid.NewGuid().ToString("N"));
        var d = new TemplateWakeWordDetector(dir);
        Assert.False(d.Train(new[] { Glide(200, 400, 0.6) }).ok);
        Assert.False(d.Train(new[] { new byte[32000], new byte[32000] }).ok);
    }
}

public class ShortcutTests
{
    [Theory]
    [InlineData("browser.back")]
    [InlineData("chrome.new_tab")]
    [InlineData("copy")]
    public void Common_shortcuts_resolve(string name) => Assert.NotNull(ShortcutCatalog.Find(name));

    [Fact]
    public void Catalog_is_big_and_scoped()
    {
        Assert.True(ShortcutCatalog.All.Count > 300, $"only {ShortcutCatalog.All.Count}");
        Assert.Contains("youtube", ShortcutCatalog.Scopes());
        Assert.Null(ShortcutCatalog.Find("definitely.not.a.shortcut"));
    }
}

public class UsageWindowTests
{
    [Fact]
    public void Rolling_minute_window_counts_and_expires()
    {
        var now = DateTimeOffset.Parse("2026-12-16T12:00:00Z");
        var u = new UsageTracker { Clock = () => now };
        u.RecordLiveUsage("gemini-4-live", new JsonObject { ["promptTokenCount"] = 4400 });
        u.RecordLiveUsage("gemini-4-live", new JsonObject { ["promptTokenCount"] = 4600 });
        Assert.Equal(9000, u.InputTokensLastMinute("gemini-4-live"));
        Assert.Equal(4600, u.LastLivePromptTokens("models/gemini-4-live"));
        Assert.Equal(TimeSpan.Zero, u.DelayForBudget("gemini-4-live", 5000, 65000));
        Assert.True(u.DelayForBudget("gemini-4-live", 60000, 65000) > TimeSpan.Zero);
        now = now.AddSeconds(61);
        Assert.Equal(0, u.InputTokensLastMinute("gemini-4-live"));
    }
}

public class SafetyTests
{
    [Theory]
    [InlineData("format c:", RiskLevel.Critical)]
    [InlineData("Set-MpPreference -DisableRealtimeMonitoring $true", RiskLevel.Critical)]
    public void Dangerous_commands_are_critical(string cmd, RiskLevel expected) => Assert.Equal(expected, CommandRiskClassifier.Classify(cmd).risk);

    [Fact]
    public void Harmless_command_is_not_critical() => Assert.NotEqual(RiskLevel.Critical, CommandRiskClassifier.Classify("dotnet --version").risk);
}

public class ProtocolAndSettingsTests
{
    [Fact]
    public void Video_frame_message_shape()
    {
        var m = LiveMessages.Video(new byte[] { 1, 2, 3 });
        Assert.Equal("image/jpeg", m["realtimeInput"]!["video"]!["mimeType"]!.GetValue<string>());
        Assert.Equal("AQID", m["realtimeInput"]!["video"]!["data"]!.GetValue<string>());
    }

    [Fact]
    public void Old_default_humor_is_upgraded_once_and_new_defaults_hold()
    {
        var old = JsonSerializer.Deserialize<GrubySettings>("{\"HumorIntensity\":6}", SettingsStore.JsonOptions)!;
        old.Normalize();
        Assert.Equal(8, old.HumorIntensity);
        old.HumorIntensity = 6; old.Normalize();
        Assert.Equal(6, old.HumorIntensity); // user's later choice is respected

        var fresh = new GrubySettings();
        fresh.Normalize();
        Assert.True(fresh.StayListening);
        Assert.True(fresh.SaveTokensWhenSilent);
        Assert.False(fresh.ScreenVideo);
    }
}

public class WorkerTimelineTests
{
    [Fact]
    public void Activity_lines_are_short_and_readable()
    {
        Assert.Equal("✓ Wrote primes.py", Gruby.Core.Agent.WorkerAgent.ActivityLine("write_file", new JsonObject { ["path"] = "C:/x/primes/primes.py" }, true, null));
        Assert.Equal("✓ Scrolled", Gruby.Core.Agent.WorkerAgent.ActivityLine("mouse", new JsonObject { ["action"] = "scroll" }, true, null));
        var bad = Gruby.Core.Agent.WorkerAgent.ActivityLine("run_terminal", new JsonObject { ["command"] = "pytest -q" }, false, "exit code 1");
        Assert.Equal("✗ Ran: pytest -q — exit code 1", bad);
    }
}
