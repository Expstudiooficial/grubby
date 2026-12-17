using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using Gruby.Core.Diagnostics;
using Gruby.Core.Platform;
using NAudio.Wave;

namespace Gruby.Windows.Audio;

/// <summary>Windows speech voice rendered to samples, so Gruby can sing words on pitch.</summary>
public sealed class SapiVoiceRenderer : IVoiceRenderer
{
    private readonly object _lock = new();

    public float[]? Render(string text)
    {
        lock (_lock)
        {
            try
            {
                using var synth = new SpeechSynthesizer();
                synth.Rate = 1;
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

    public bool IsPlaying { get { lock (_lock) return _out?.PlaybackState == PlaybackState.Playing; } }

    public void Play(byte[] pcm24kMono, bool loop)
    {
        lock (_lock)
        {
            StopLocked();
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
