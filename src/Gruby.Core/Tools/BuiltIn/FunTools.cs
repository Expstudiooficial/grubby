using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gruby.Core.Audio;
using Gruby.Core.Config;
using Gruby.Core.Platform;
using Gruby.Core.Security;

namespace Gruby.Core.Tools.BuiltIn;

/// <summary>Music and sound tools: Gruby sings songs, jams, plays notes, sound effects, ambience, metronome, morse. All offline.</summary>
public static class FunTools
{
    public sealed class Deps
    {
        /// <summary>Gruby's voice output (the echo gate knows about it, so the mic won't mistake a song for the user).</summary>
        public IAudioOutput? Speaker { get; init; }
        /// <summary>Separate player for long/looping sounds.</summary>
        public ISoundPlayer? Player { get; init; }
        public IVoiceRenderer? Voice { get; init; }
        public required Func<GrubySettings> Settings { get; init; }
        /// <summary>True while a conversation is running (the speaker is live).</summary>
        public Func<bool> ConversationActive { get; init; } = () => false;
        public required Func<string> SongsFolder { get; init; }
    }

    private static CancellationTokenSource? _loopTimer;

    private static double Volume(Deps p) => Math.Clamp(p.Settings().MusicVolume, 0, 100) / 100.0;

    /// <summary>Play a finished clip: through Gruby's voice channel during a conversation, else the side player.</summary>
    internal static string Play(Deps p, float[] samples, double gain = 1)
    {
        var pcm = Synth.ToPcm16(samples, 0.9 * Volume(p) * gain);
        if (p.Speaker is not null && p.ConversationActive()) { p.Speaker.Enqueue(pcm); return "playing"; }
        if (p.Player is not null) { p.Player.Play(pcm, loop: false); return "playing"; }
        return "no audio output";
    }

    private static void StopAll(Deps p)
    {
        _loopTimer?.Cancel();
        p.Player?.Stop();
        p.Speaker?.Clear();
    }

    private static string StartLoop(Deps p, float[] loop, double minutes, double gain)
    {
        if (p.Player is null) return "no audio output";
        _loopTimer?.Cancel();
        p.Player.Play(Synth.ToPcm16(loop, 0.9 * Volume(p) * gain), loop: true);
        var cts = _loopTimer = new CancellationTokenSource();
        _ = Task.Delay(TimeSpan.FromMinutes(Math.Clamp(minutes, 0.1, 240)), cts.Token).ContinueWith(t => { if (!t.IsCanceled) p.Player.Stop(); });
        return "playing";
    }

    internal static string SafeFileName(string s)
    {
        var clean = Regex.Replace(s, @"[^\p{L}\p{N} \-_]", "").Trim();
        if (clean.Length > 40) clean = clean[..40].Trim();
        return clean.Length == 0 ? "song" : clean;
    }

    public static IEnumerable<ToolDefinition> Create(Deps p)
    {
        var styleNames = SongMaker.Styles.Select(s => s.Name).ToArray();
        string styleList = string.Join(", ", SongMaker.Styles.Select(s => $"{s.Name} ({s.Vibe})"));

        yield return new ToolDefinition
        {
            Name = "sing",
            Description =
                "Sing a song: Gruby's voice sings the lyrics on a melody that goes up and down, over a backing band (guitar/keys, bass, drums), " +
                "and the song is saved as a .wav in Music\\Gruby Songs. Use when the user asks you to sing, make a song, a jingle, a birthday " +
                "song, a diss track, a lullaby… Write the lyrics yourself unless they give them: 2-8 short lines, rhyming, about the topic. " +
                "Styles: " + styleList + ". Runs on this PC (no API use). After calling, stay quiet until the song ends.",
            Parameters = Schema.Object()
                .Str("lyrics", "The lyrics, one line per line (max ~16 lines).", required: true)
                .Str("style", "Music style.", enumValues: styleNames)
                .Int("bpm", "Tempo (optional).", min: 50, max: 180)
                .Str("title", "Song title (for the file name).").Build(),
            Audience = ToolAudience.Live,
            BaseRisk = RiskLevel.Safe,
            Timeout = TimeSpan.FromSeconds(90),
            Handler = async (a, ctx) =>
            {
                var lyrics = a.Str("lyrics").Trim();
                if (lyrics.Length == 0) return ToolResult.Fail("Give the lyrics (write them yourself if the user didn't).");
                if (lyrics.Length > 1200) lyrics = lyrics[..1200];
                var voice = p.Voice;
                var song = await Task.Run(() => SongMaker.Make(lyrics, a.StrOrNull("style"), a.ContainsKey("bpm") ? (int)a.Int("bpm") : null,
                    voice: voice is null ? null : voice.Render), ctx.CancellationToken);
                string? saved = null;
                try
                {
                    var title = a.StrOrNull("title") ?? string.Join(" ", lyrics.Split(new[] { ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries).Take(4));
                    saved = Path.Combine(p.SongsFolder(), $"{SafeFileName(title)} ({DateTime.Now:yyyy-MM-dd HH-mm}).wav");
                    Synth.WriteWav(saved, Synth.ToPcm16(song.Samples, 0.9));
                }
                catch { saved = null; }
                var status = Play(p, song.Samples);
                return ToolResult.Success(new JsonObject
                {
                    ["status"] = status, ["seconds"] = Math.Round(song.Seconds), ["style"] = song.Style.Name, ["bpm"] = song.Bpm, ["key"] = song.Key,
                    ["voice"] = voice is null ? "synth ooh (no speech voice available)" : "Gruby's voice",
                    ["saved"] = saved,
                    ["note"] = $"The song is playing now ({Math.Round(song.Seconds)} s). Don't talk over it; after it ends, one short line.",
                });
            },
        };

        yield return new ToolDefinition
        {
            Name = "music",
            Description = "Instrumental music made on this PC: action jam (a backing track/beat in a style, for vibes, to rap/sing over, " +
                          "or as a joke intro) | stop (stop any music, song, sound or ambience Gruby is playing). Styles: " + styleList + ".",
            Parameters = Schema.Object()
                .Str("action", "jam|stop", required: true, enumValues: new[] { "jam", "stop" })
                .Str("style", "Style.", enumValues: styleNames)
                .Int("bars", "Length in bars (default 8).", min: 2, max: 48).Int("bpm", "Tempo.", min: 50, max: 180).Build(),
            Audience = ToolAudience.Live,
            BaseRisk = RiskLevel.Safe,
            Timeout = TimeSpan.FromSeconds(60),
            Handler = async (a, ctx) =>
            {
                if (a.Str("action") == "stop") { StopAll(p); return ToolResult.Success("Stopped."); }
                var song = await Task.Run(() => SongMaker.Make("", a.StrOrNull("style"), a.ContainsKey("bpm") ? (int)a.Int("bpm") : null,
                    seed: Environment.TickCount, instrumentalBars: (int)a.Int("bars", 8)), ctx.CancellationToken);
                return ToolResult.Success(new JsonObject { ["status"] = Play(p, song.Samples, 0.8), ["seconds"] = Math.Round(song.Seconds), ["style"] = song.Style.Name, ["bpm"] = song.Bpm, ["key"] = song.Key });
            },
        };

        yield return new ToolDefinition
        {
            Name = "piano",
            Description = "Play notes on an instrument: notes like \"C4 E4 G4 C5:2\" (note+octave, :beats for length, - for a rest, " +
                          "C4+E4+G4 for a chord). Use for little tunes, a melody the user hums or names, intros, teaching notes/chords.",
            Parameters = Schema.Object()
                .Str("notes", "The notes.", required: true)
                .Str("instrument", "piano (default)|guitar|musicbox|synth|brass", enumValues: new[] { "piano", "guitar", "musicbox", "synth", "brass" })
                .Int("bpm", "Tempo (default 110).", min: 30, max: 240).Build(),
            Audience = ToolAudience.Live,
            BaseRisk = RiskLevel.Safe,
            Handler = (a, ctx) =>
            {
                var seq = NoteParser.Parse(a.Str("notes"), out var err);
                if (seq is null) return Task.FromResult(ToolResult.Fail(err!));
                if (seq.Count > 400) return Task.FromResult(ToolResult.Fail("That's too many notes (max 400)."));
                var samples = SongMaker.PlayNotes(seq, (int)a.Int("bpm", 110), a.Str("instrument", "piano"));
                return Task.FromResult(ToolResult.Success(new JsonObject { ["status"] = Play(p, samples), ["notes"] = seq.Count, ["seconds"] = Math.Round(samples.Length / (double)Synth.Rate, 1) }));
            },
        };

        yield return new ToolDefinition
        {
            Name = "sound_effect",
            Description = "Play a quick sound effect for comedy and moments: rimshot (ba-dum-tss after a joke), airhorn, applause, " +
                          "sad_trombone (fails), tada, drumroll (before a reveal), boing, ding, laser, victory, crickets (awkward silence), level_up. " +
                          "Use them now and then when they're actually funny, not on every line.",
            Parameters = Schema.Object().Str("name", "Which effect.", required: true, enumValues: Synth.EffectNames).Build(),
            Audience = ToolAudience.Live,
            BaseRisk = RiskLevel.Safe,
            Handler = (a, ctx) =>
            {
                var fx = Synth.Effect(a.Str("name"), Environment.TickCount);
                return Task.FromResult(fx is null
                    ? ToolResult.Fail("Unknown effect. Known: " + string.Join(", ", Synth.EffectNames))
                    : ToolResult.Success(new JsonObject { ["status"] = Play(p, fx), ["effect"] = a.Str("name") }));
            },
        };

        yield return new ToolDefinition
        {
            Name = "ambience",
            Description = "Background sound to focus, relax or sleep: rain, white_noise, brown_noise, ocean, fireplace, for some minutes " +
                          "(it keeps playing quietly while you talk). action: start|stop.",
            Parameters = Schema.Object()
                .Str("action", "start|stop", required: true, enumValues: new[] { "start", "stop" })
                .Str("kind", "Which sound.", enumValues: Synth.AmbienceNames)
                .Int("minutes", "How long (default 30).", min: 1, max: 240)
                .Int("volume", "0-100 (default 35).", min: 0, max: 100).Build(),
            Audience = ToolAudience.Live,
            BaseRisk = RiskLevel.Safe,
            Handler = async (a, ctx) =>
            {
                if (a.Str("action") == "stop") { _loopTimer?.Cancel(); p.Player?.Stop(); return ToolResult.Success("Ambience stopped."); }
                var loop = await Task.Run(() => Synth.Ambience(a.Str("kind", "rain")), ctx.CancellationToken);
                if (loop is null) return ToolResult.Fail("Unknown sound. Known: " + string.Join(", ", Synth.AmbienceNames));
                int min = (int)a.Int("minutes", 30);
                return ToolResult.Success(new JsonObject { ["status"] = StartLoop(p, loop, min, a.Int("volume", 35) / 100.0), ["kind"] = a.Str("kind", "rain"), ["minutes"] = min });
            },
        };

        yield return new ToolDefinition
        {
            Name = "metronome",
            Description = "A metronome for practicing music: action start (bpm, beats per bar, minutes) | stop.",
            Parameters = Schema.Object()
                .Str("action", "start|stop", required: true, enumValues: new[] { "start", "stop" })
                .Int("bpm", "Beats per minute (default 100).", min: 20, max: 300)
                .Int("beats", "Beats per bar (default 4).", min: 1, max: 12)
                .Int("minutes", "How long (default 10).", min: 1, max: 120).Build(),
            Audience = ToolAudience.Live,
            BaseRisk = RiskLevel.Safe,
            Handler = (a, ctx) =>
            {
                if (a.Str("action") == "stop") { _loopTimer?.Cancel(); p.Player?.Stop(); return Task.FromResult(ToolResult.Success("Metronome stopped.")); }
                int bpm = (int)a.Int("bpm", 100), beats = (int)a.Int("beats", 4);
                var status = StartLoop(p, Synth.MetronomeBar(bpm, beats), a.Int("minutes", 10), 0.6);
                return Task.FromResult(ToolResult.Success(new JsonObject { ["status"] = status, ["bpm"] = bpm, ["beats_per_bar"] = beats }));
            },
        };

        yield return new ToolDefinition
        {
            Name = "morse",
            Description = "Turn text into Morse code: returns the dots and dashes and (by default) beeps it out loud.",
            Parameters = Schema.Object().Str("text", "Text to encode.", required: true).Bool("play", "Beep it (default true).").Build(),
            Audience = ToolAudience.Live,
            BaseRisk = RiskLevel.Safe,
            Handler = (a, ctx) =>
            {
                var text = a.Str("text");
                if (text.Length > 200) text = text[..200];
                var code = Synth.MorseCode(text);
                if (code.Trim().Length == 0) return Task.FromResult(ToolResult.Fail("Nothing to encode (letters, digits and . , ? ! / @ only)."));
                var o = new JsonObject { ["morse"] = code };
                if (!a.ContainsKey("play") || a.Bool("play")) o["status"] = Play(p, Synth.Morse(text), 0.7);
                return Task.FromResult(ToolResult.Success(o));
            },
        };
    }
}
