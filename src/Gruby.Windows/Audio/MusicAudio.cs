using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using Gruby.Core.Diagnostics;
using Gruby.Core.Platform;
using NAudio.Wave;

namespace Gruby.Windows.Audio;

/// <summary>Windows speech voice rendered to samples, so Gruby can sing words on pitch.</summary>
public sealed class SapiVoiceRenderer : IVoiceRenderer, IDisposable
{
    private readonly object _lock = new();
    private SpeechSynthesizer? _synth; // reused: creating one per word was the slow part

    public void Dispose() { lock (_lock) { _synth?.Dispose(); _synth = null; } }

    /// <summary>The whole line in one go, with each word's position from the engine's progress events.</summary>
    public Gruby.Core.Audio.VoiceLine? RenderLine(string text)
    {
        lock (_lock)
        {
            try
            {
                _synth ??= new SpeechSynthesizer();
                _synth.Rate = -2; // a bit slower: longer vowels to sing on, less stretching
                using var ms = new MemoryStream();
                var starts = new List<(string word, TimeSpan at)>();
                void OnProgress(object? s, SpeakProgressEventArgs e) => starts.Add((e.Text, e.AudioPosition));
                _synth.SpeakProgress += OnProgress;
                try
                {
                    _synth.SetOutputToAudioStream(ms, new SpeechAudioFormatInfo(24000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
                    _synth.Speak(text);
                }
                finally { _synth.SpeakProgress -= OnProgress; _synth.SetOutputToNull(); }
                var b = ms.ToArray();
                var samples = new float[b.Length / 2];
                for (int i = 0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(b, i * 2) / 32768f;
                var words = new List<(string, int, int)>();
                for (int i = 0; i < starts.Count; i++)
                {
                    int st = (int)(starts[i].at.TotalSeconds * 24000);
                    int en = i + 1 < starts.Count ? (int)(starts[i + 1].at.TotalSeconds * 24000) : samples.Length;
                    words.Add((starts[i].word, Math.Clamp(st, 0, samples.Length), Math.Clamp(en, 0, samples.Length)));
                }
                return new Gruby.Core.Audio.VoiceLine(samples, words);
            }
            catch (Exception ex)
            {
                Log.Warn("sing", "Speech voice unavailable: " + ex.Message);
                return null;
            }
        }
    }

    public float[]? Render(string text)
    {
        lock (_lock)
        {
            try
            {
                var synth = _synth ??= new SpeechSynthesizer();
                synth.Rate = 0;
                using var ms = new MemoryStream();
                synth.SetOutputToAudioStream(ms, new SpeechAudioFormatInfo(24000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
                synth.Speak(text);
                synth.SetOutputToNull();
                var b = ms.ToArray();
                var o = new float[b.Length / 2];
                for (int i = 0; i < o.Length; i++) o[i] = BitConverter.ToInt16(b, i * 2) / 32768f;
                return o;
            }
            catch (Exception ex)
            {
                Log.Warn("sing", "Speech voice unavailable: " + ex.Message);
                return null;
            }
        }
    }
}

/// <summary>Side player for ambience/metronome/music outside a conversation (separate from Gruby's voice).</summary>
public sealed class NAudioSoundPlayer : ISoundPlayer, IDisposable
{
    private readonly object _lock = new();
    private WaveOutEvent? _out;
    private byte[] _pcm = Array.Empty<byte>();
    private bool _loop;
    private readonly System.Diagnostics.Stopwatch _since = new();

    public bool IsPlaying { get { lock (_lock) return _out?.PlaybackState == PlaybackState.Playing; } }
    public bool GatesMic { get; private set; }

    /// <summary>RMS of the 20 ms being played now (from the clip and the time since it started).</summary>
    public float CurrentLevel
    {
        get
        {
            lock (_lock)
            {
                if (_out is null || _pcm.Length < 960) return 0;
                long pos = (long)(_since.Elapsed.TotalSeconds * 24000) * 2;
                if (_loop) pos %= _pcm.Length;
                if (pos + 960 > _pcm.Length) return 0;
                double sum = 0;
                for (long i = pos; i < pos + 960; i += 2) { double v = BitConverter.ToInt16(_pcm, (int)i) / 32768.0; sum += v * v; }
                return (float)Math.Sqrt(sum / 480);
            }
        }
    }

    public void Play(byte[] pcm24kMono, bool loop, bool gateMic = false)
    {
        lock (_lock)
        {
            StopLocked();
            _pcm = pcm24kMono; _loop = loop; GatesMic = gateMic;
            _since.Restart();
            var stream = new RawSourceWaveStream(new MemoryStream(pcm24kMono), new WaveFormat(24000, 16, 1));
            _out = new WaveOutEvent();
            _out.Init(loop ? new LoopStream(stream) : stream);
            _out.Play();
        }
    }

    public void Stop() { lock (_lock) StopLocked(); }

    private void StopLocked()
    {
        try { _out?.Stop(); _out?.Dispose(); } catch { }
        _out = null;
        GatesMic = false;
    }

    public void Dispose() => Stop();

    private sealed class LoopStream(WaveStream src) : WaveStream
    {
        public override WaveFormat WaveFormat => src.WaveFormat;
        public override long Length => long.MaxValue / 2;
        public override long Position { get => src.Position; set => src.Position = value; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = src.Read(buffer, offset + total, count - total);
                if (n == 0) { if (src.Length == 0) break; src.Position = 0; }
                total += n;
            }
            return total;
        }
    }
}
