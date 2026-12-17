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
        /// <summary>Listen to Gruby's voice while he sings (dispose to stop): his performance goes into the saved song.</summary>
        public Func<Action<byte[]>, IDisposable>? TapGrubyVoice { get; init; }
        public Action<string>? Notify { get; init; }
        /// <summary>Called when Gruby finishes a turn (dispose to stop).</summary>
        public Func<Action, IDisposable>? TapTurnDone { get; init; }
        /// <summary>Mute/unmute Gruby's voice on the speaker (he keeps talking to the recorder).</summary>
        public Action<bool>? MuteGruby { get; init; }
        /// <summary>Hand Gruby a system event in the running conversation.</summary>
        public Action<string>? TellGruby { get; init; }
        /// <summary>What the user said last: songs only start when they actually asked for one.</summary>
        public Func<string?>? RecentUserText { get; init; }
    }

    private static readonly Regex SongAsk = new(
        @"\b(sing|sings|singing|singer|sang|sung|songs?|rap|raps|rapping|rapper|jingle\w*|lullab\w*|melod\w*|tunes?|verses?|chorus|anthem\w*|serenad\w*|karaoke|ditty|lyrics?|" +
        @"spiev\w*|spev\w*|zaspiev\w*|piese\w*|piesn\w*|pesni\w*|pesnick\w*|zpív\w*|zpiv\w*|píse\w*|písn\w*|canta\w*|canci\w*|canção|chant\w*|chanson\w*|" +
        @"śpiew\w*|piosenk\w*|canzon\w*|спой\w*|песн\w*|песен\w*|петь|piosnk\w*)\b|🎵|🎶|🎤",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Did the user ask for a song? (Unknown/empty transcript counts as yes, so a missing transcript never blocks it.)</summary>
    public static bool AskedForSong(string? userText) => string.IsNullOrWhiteSpace(userText) || SongAsk.IsMatch(userText);

    /// <summary>
    /// One song made from Gruby's own voice: record his (muted) read-through, cut it into words, autotune it onto the melody
    /// over the band, then let him introduce it and play it.
    /// </summary>
    internal sealed class SingJob
    {
        private static int _busy;
        private readonly Deps _p;
        private readonly string _lyrics, _file;
        private readonly string? _style;
        private readonly int? _bpm;
        private readonly List<byte[]> _take = new();
        private volatile bool _turnDone;
        private DateTimeOffset _lastAudio = DateTimeOffset.MinValue;

        public SingJob(Deps p, string lyrics, string? style, int? bpm, string file) { _p = p; _lyrics = lyrics; _style = style; _bpm = bpm; _file = file; }

        public bool Start()
        {
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return false;
            _ = Task.Run(async () =>
            {
                try { await RunAsync().ConfigureAwait(false); }
                catch (Exception ex) { _p.Notify?.Invoke("Couldn't make the song: " + ex.Message); }
                finally { _p.MuteGruby?.Invoke(false); Volatile.Write(ref _busy, 0); }
            });
            return true;
        }

        private void OnAudio(byte[] pcm) { lock (_take) _take.Add(pcm); _lastAudio = DateTimeOffset.Now; }

        /// <summary>Wait until Gruby has spoken and finished his turn (or went quiet), up to the limits.</summary>
        private async Task WaitForTurnAsync(Func<int> audioCount, TimeSpan firstAudio, TimeSpan max, TimeSpan quiet)
        {
            var t0 = DateTimeOffset.Now;
            while (DateTimeOffset.Now - t0 < max)
            {
                await Task.Delay(100).ConfigureAwait(false);
                if (audioCount() == 0) { if (DateTimeOffset.Now - t0 > firstAudio) return; continue; }
                if (_turnDone || DateTimeOffset.Now - _lastAudio > quiet) return;
            }
        }

        private async Task RunAsync()
        {
            // 1) record his read-through, muted
            _p.MuteGruby?.Invoke(true);
            using (_p.TapGrubyVoice!(OnAudio))
            using (_p.TapTurnDone?.Invoke(() => { if (_take.Count > 0) _turnDone = true; }))
            {
                await WaitForTurnAsync(() => { lock (_take) return _take.Count; }, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                bool empty; lock (_take) empty = _take.Count == 0;
                if (empty && _p.TellGruby is not null && _p.ConversationActive())
                {
                    // he answered with text or not at all: ask once more before falling back to the Windows voice
                    _turnDone = false;
                    _p.TellGruby("[GRUBY SYSTEM EVENT] The song recorder got nothing. Read ONLY the lyrics out loud now (it's recorded quietly), " +
                                 "with a one-second pause after each line, nothing before or after:\n" + _lyrics);
                    await WaitForTurnAsync(() => { lock (_take) return _take.Count; }, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }
            _p.MuteGruby?.Invoke(false);

            // 2) make the song (silently)
            float[] take; lock (_take) take = VoiceTake.FromPcm16(_take);
            var lines = SongMaker.SplitLines(_lyrics).Select(l => (IReadOnlyList<string>)SongMaker.Words(l)).ToList();
            var cut = VoiceTake.Split(take, lines);
            var fallback = _p.Voice;
            if (cut.Count == 0) _p.Notify?.Invoke("Couldn't record Gruby's voice for the song, so the Windows voice sings it this time.");
            var song = SongMaker.Make(_lyrics, _style, _bpm, seed: Environment.TickCount,
                voice: line => cut.TryGetValue(line, out var v) ? v : fallback?.RenderLine(line));
            string name = Path.GetFileName(_file);
            try { Synth.WriteWav(_file, Synth.ToPcm16(song.Samples, 0.9)); }
            catch (IOException) { name = "(couldn't save it)"; }
            catch (UnauthorizedAccessException) { name = "(couldn't save it)"; }

            // 3) he introduces it, then it plays
            if (_p.ConversationActive() && _p.TellGruby is not null)
            {
                _turnDone = false;
                int before; lock (_take) before = _take.Count;
                using (_p.TapGrubyVoice!(OnAudio))
                using (_p.TapTurnDone?.Invoke(() => _turnDone = true))
                {
                    _p.TellGruby("[GRUBY SYSTEM EVENT] Your song is ready" + (cut.Count > 0 ? ", sung with your voice" : "") +
                                 $" ({Math.Round(song.Seconds)} s, saved as {name}). Say ONE short excited line to introduce it, like " +
                                 "\"Here's your song!\", then stop talking: it starts playing right after you and you must not talk over it.");
                    await WaitForTurnAsync(() => { lock (_take) return _take.Count - before; }, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                }
                for (int i = 0; i < 100 && _p.Speaker?.IsPlaying == true; i++) await Task.Delay(100).ConfigureAwait(false);
                await Task.Delay(300).ConfigureAwait(false);
            }
            _p.Player!.Play(Synth.ToPcm16(song.Samples, 0.9 * Volume(_p)), loop: false, gateMic: true);
            _p.Notify?.Invoke("🎵 Playing your song: " + name);
        }
    }

    /// <summary>Places Gruby's streamed voice on the song's timeline, the way the speaker plays it (queued, back to back).</summary>
    internal sealed class LiveRecorder
    {
        private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
        private readonly List<(long at, byte[] pcm)> _chunks = new();
        private long _cursor;
        private readonly Func<long>? _clock;

        public LiveRecorder(Func<long>? clockSamples = null) { _clock = clockSamples; }

        public void Add(byte[] pcm)
        {
            lock (_chunks)
            {
                long now = _clock?.Invoke() ?? (long)(_sw.Elapsed.TotalSeconds * Synth.Rate);
                long at = Math.Max(now, _cursor);
                _chunks.Add((at, pcm));
                _cursor = at + pcm.Length / 2;
            }
        }

        public int Count { get { lock (_chunks) return _chunks.Count; } }

        /// <summary>Beat + voice, ready to save.</summary>
        public float[] MixOver(float[] beat, double beatGain)
        {
            lock (_chunks)
            {
                long end = Math.Max(beat.Length, _chunks.Count == 0 ? 0 : _chunks.Max(c => c.at + c.pcm.Length / 2));
                var o = new float[end];
                for (int i = 0; i < beat.Length; i++) o[i] = (float)(beat[i] * beatGain);
                foreach (var (at, pcm) in _chunks)
                    for (int i = 0; i < pcm.Length / 2; i++)
                    {
                        long j = at + i;
                        if (j < o.Length) o[j] += BitConverter.ToInt16(pcm, i * 2) / 32768f;
                    }
                return o;
            }
        }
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
                "Make and play a song with a real backing band (guitar/keys, bass, drums), made on this PC. By default it's sung with " +
                "YOUR voice: you read the lyrics once (recorded quietly, the user doesn't hear it), it's autotuned onto the melody in the " +
                "background, then you introduce it and it plays. voice=robot uses an autotuned robot singer instead. Saved as a .wav in " +
                "Music\\Gruby Songs. ONLY when the user explicitly asks for a song / to sing / a rap or jingle; NEVER for normal requests. " +
                "Use for songs, jingles, birthday songs, diss tracks, lullabies, raps. Write the lyrics yourself unless the user gives them: " +
                "4-8 short rhyming lines with a hook. Styles: " + styleList + ".",
            Parameters = Schema.Object()
                .Str("lyrics", "The lyrics, one line per line (max ~16 lines).", required: true)
                .Str("style", "Music style.", enumValues: styleNames)
                .Int("bpm", "Tempo (optional).", min: 50, max: 180)
                .Str("title", "Song title (for the file name).")
                .Str("voice", "Leave this out (your own voice). robot ONLY if the user explicitly asks for a robot voice.", enumValues: new[] { "gruby", "robot" }).Build(),
            Audience = ToolAudience.Live,
            BaseRisk = RiskLevel.Safe,
            Timeout = TimeSpan.FromSeconds(90),
            Handler = async (a, ctx) =>
            {
                if (ctx.Caller.Id == ToolCaller.Live.Id && !AskedForSong(p.RecentUserText?.Invoke()))
                    return ToolResult.Fail("Not started: the user didn't ask for a song. Do what they actually asked, in a normal answer: " +
                                           "no singing, no rhyming.");
                var lyrics = a.Str("lyrics").Trim();
                if (lyrics.Length == 0) return ToolResult.Fail("Give the lyrics (write them yourself if the user didn't).");
                if (lyrics.Length > 1200) lyrics = lyrics[..1200];
                var title = a.StrOrNull("title") ?? string.Join(" ", lyrics.Split(new[] { ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries).Take(4));
                var file = Path.Combine(p.SongsFolder(), $"{SafeFileName(title)} ({DateTime.Now:yyyy-MM-dd HH-mm}).wav");
                int? bpm = a.ContainsKey("bpm") ? (int)a.Int("bpm") : null;
                bool live = (a.StrOrNull("voice") ?? p.Settings().SingVoice) != "robot" && p.ConversationActive() && p.Player is not null
                            && p.TapGrubyVoice is not null && p.MuteGruby is not null;
                if (live)
                {
                    // Gruby reads the lyrics once, muted; that take is cut into words and autotuned onto the melody in the
                    // background. When the song is ready he gets an event, says one line, and then it plays.
                    var job = new SingJob(p, lyrics, a.StrOrNull("style"), bpm, file);
                    if (!job.Start()) return ToolResult.Fail("Already making a song. Wait for it to finish.");
                    return ToolResult.Success(new JsonObject
                    {
                        ["status"] = "recording your voice for the song (the user can't hear this take)",
                        ["now"] = "Read the lyrics out loud NOW, exactly as written: clearly, a bit slowly and rhythmically, with " +
                                  "feeling, and a ONE-SECOND PAUSE after every line. Say NOTHING before or after them: no intro, no " +
                                  "comments (it all goes into the song). Then stay silent: the song gets made in the background and " +
                                  "you'll get a \"song ready\" event.\n" + lyrics,
                    });
                }
                var voice = p.Voice;
                var song = await Task.Run(() => SongMaker.Make(lyrics, a.StrOrNull("style"), bpm,
                    voice: voice is null ? null : voice.RenderLine), ctx.CancellationToken);
                string? saved = null;
                try { Synth.WriteWav(file, Synth.ToPcm16(song.Samples, 0.9)); saved = file; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                var status = Play(p, song.Samples);
                return ToolResult.Success(new JsonObject
                {
                    ["status"] = status, ["seconds"] = Math.Round(song.Seconds), ["style"] = song.Style.Name, ["bpm"] = song.Bpm, ["key"] = song.Key,
                    ["voice"] = voice is null ? "synth ooh (no speech voice available)" : "robot singer (autotuned)",
                    ["saved_to"] = saved,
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
