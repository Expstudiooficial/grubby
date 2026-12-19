namespace Gruby.Core.Audio;

public static class Pcm
{
    public static float Rms(ReadOnlySpan<byte> pcm16)
    {
        int n = pcm16.Length / 2;
        if (n == 0) return 0;
        double sum = 0;
        for (int i = 0; i < n; i++)
        {
            short s = (short)(pcm16[2 * i] | (pcm16[2 * i + 1] << 8));
            double f = s / 32768.0;
            sum += f * f;
        }
        return (float)Math.Sqrt(sum / n);
    }

    /// <summary>
    /// Synthesized speech, made safe to join: removes DC offset/very-low drift (one-pole DC blocker, ~20 Hz at 24 kHz),
    /// fades the first/last 6 ms (no click at chunk edges), and scales down only if a peak would clip. In place.
    /// </summary>
    public static void CleanSpeech(float[] s, int rate)
    {
        if (s.Length == 0) return;
        // start from the opening mean so the filter doesn't ring on a DC step at sample 0
        int warm = Math.Min(s.Length, rate / 20);
        double mean = 0;
        for (int i = 0; i < warm; i++) mean += s[i];
        mean /= warm;
        double r = 1 - 2 * Math.PI * 20.0 / rate, prevX = mean, prevY = 0;
        for (int i = 0; i < s.Length; i++)
        {
            double x = s[i], y = x - prevX + r * prevY;
            prevX = x; prevY = y;
            s[i] = (float)y;
        }
        int fade = Math.Min(s.Length / 2, rate * 6 / 1000);
        for (int i = 0; i < fade; i++)
        {
            float g = (float)i / fade;
            s[i] *= g;
            s[s.Length - 1 - i] *= g;
        }
        float peak = 0;
        foreach (var v in s) peak = Math.Max(peak, Math.Abs(v));
        if (peak > 0.98f) { float k = 0.98f / peak; for (int i = 0; i < s.Length; i++) s[i] *= k; }
    }

    public static byte[] FloatToPcm16(ReadOnlySpan<float> samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            var v = (short)Math.Clamp((int)Math.Round(samples[i] * 32767f), short.MinValue, short.MaxValue);
            bytes[2 * i] = (byte)(v & 0xFF);
            bytes[2 * i + 1] = (byte)((v >> 8) & 0xFF);
        }
        return bytes;
    }

    public static float[] Pcm16ToFloat(ReadOnlySpan<byte> pcm16)
    {
        var f = new float[pcm16.Length / 2];
        for (int i = 0; i < f.Length; i++) f[i] = (short)(pcm16[2 * i] | (pcm16[2 * i + 1] << 8)) / 32768f;
        return f;
    }

    public static byte[] Silence(int sampleRate, int ms) => new byte[sampleRate * ms / 1000 * 2];
}

/// <summary>
/// Streaming resampler for mono float audio (linear interpolation with a one-pole anti-alias low-pass
/// when downsampling). Good enough for speech at 16/24 kHz; keeps phase across calls.
/// </summary>
public sealed class StreamingResampler
{
    private readonly double _ratio; // in / out
    private double _pos;            // fractional read position relative to _prev
    private float _prev;
    private float _lp;
    private readonly float _alpha;
    private readonly bool _down;

    public int InRate { get; }
    public int OutRate { get; }

    public StreamingResampler(int inRate, int outRate)
    {
        InRate = inRate;
        OutRate = outRate;
        _ratio = (double)inRate / outRate;
        _down = outRate < inRate;
        // one-pole low-pass at ~0.45 * outRate
        var fc = 0.45 * outRate;
        var x = Math.Exp(-2 * Math.PI * fc / inRate);
        _alpha = (float)(1 - x);
    }

    public float[] Process(ReadOnlySpan<float> input)
    {
        if (InRate == OutRate) return input.ToArray();
        var output = new List<float>((int)(input.Length / _ratio) + 2);
        for (int i = 0; i < input.Length; i++)
        {
            float s = input[i];
            if (_down) { _lp += _alpha * (s - _lp); s = _lp; }
            // produce outputs between _prev (t=0) and s (t=1)
            while (_pos < 1.0)
            {
                output.Add((float)(_prev + (s - _prev) * _pos));
                _pos += _ratio;
            }
            _pos -= 1.0;
            _prev = s;
        }
        return output.ToArray();
    }
}

/// <summary>Energy-based voice activity detector with adaptive noise floor and hangover.</summary>
public sealed class EnergyVad
{
    private float _noiseFloor = 0.005f;
    private int _speechFrames;
    private int _silenceFrames;
    public bool IsSpeaking { get; private set; }
    public float Ratio { get; set; } = 3.0f;
    public float MinLevel { get; set; } = 0.012f;
    public int StartFrames { get; set; } = 3;
    public int HangoverFrames { get; set; } = 18;

    public event Action? SpeechStarted;
    public event Action? SpeechEnded;

    public float NoiseFloor => _noiseFloor;

    /// <summary>Process one frame's RMS; returns IsSpeaking.</summary>
    public bool Process(float rms)
    {
        bool loud = rms > Math.Max(MinLevel, _noiseFloor * Ratio);
        if (!loud)
        {
            // adapt quickly downward, slowly upward
            _noiseFloor = rms < _noiseFloor ? _noiseFloor * 0.9f + rms * 0.1f : _noiseFloor * 0.995f + rms * 0.005f;
            _noiseFloor = Math.Clamp(_noiseFloor, 0.0005f, 0.2f);
        }
        if (loud) { _speechFrames++; _silenceFrames = 0; }
        else { _silenceFrames++; if (!IsSpeaking) _speechFrames = 0; }

        if (!IsSpeaking && _speechFrames >= StartFrames)
        {
            IsSpeaking = true;
            SpeechStarted?.Invoke();
        }
        else if (IsSpeaking && _silenceFrames >= HangoverFrames)
        {
            IsSpeaking = false;
            _speechFrames = 0;
            SpeechEnded?.Invoke();
        }
        return IsSpeaking;
    }

    public void Reset() { IsSpeaking = false; _speechFrames = 0; _silenceFrames = 0; }
}

/// <summary>
/// Echo suppression for speakers (not a full acoustic echo canceller). While Gruby is talking, the microphone
/// frame is only forwarded when its level clearly exceeds the expected speaker bleed, i.e. the user is
/// barging in. Otherwise silence is sent so the server never hears Gruby's own voice as a new instruction.
/// The coupling factor (mic level / speaker level) is learned online during Gruby's speech.
/// </summary>
public sealed class EchoGate
{
    private float _coupling = 0.6f;
    private int _bargeFrames;
    public bool Enabled { get; set; } = true;
    /// <summary>How much louder than the predicted echo the mic must be to count as the user speaking.</summary>
    public float Margin { get; set; } = 2.2f;
    public float MinBargeLevel { get; set; } = 0.03f;
    public int BargeFramesRequired { get; set; } = 3;
    public float Coupling => _coupling;

    /// <summary>Returns true if the mic frame should be forwarded as-is; false to substitute silence.</summary>
    public bool ShouldForward(float micRms, float speakerRms, bool speakerActive)
    {
        if (!Enabled || !speakerActive || speakerRms < 0.002f)
        {
            _bargeFrames = 0;
            return true;
        }
        float predictedEcho = speakerRms * _coupling;
        bool clearlyLouder = micRms > Math.Max(MinBargeLevel, predictedEcho * Margin);
        if (clearlyLouder)
        {
            _bargeFrames++;
        }
        else
        {
            _bargeFrames = 0;
            // learn coupling from frames that are probably pure echo
            var observed = Math.Clamp(micRms / Math.Max(speakerRms, 1e-4f), 0.01f, 4f);
            _coupling = _coupling * 0.97f + observed * 0.03f;
        }
        return _bargeFrames >= BargeFramesRequired;
    }
}
