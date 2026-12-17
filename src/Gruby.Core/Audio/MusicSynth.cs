using System.Text;
using System.Text.RegularExpressions;

namespace Gruby.Core.Audio;

/// <summary>Small offline synthesizer: instruments, drums and sound effects at 24 kHz mono (no samples, no network).</summary>
public static class Synth
{
    public const int Rate = 24000;

    public static double Hz(double midi) => 440 * Math.Pow(2, (midi - 69) / 12.0);

    public static void Mix(float[] into, int at, float[] src, double gain = 1)
    {
        for (int i = 0; i < src.Length; i++)
        {
            int j = at + i;
            if (j < 0) continue;
            if (j >= into.Length) break;
            into[j] += (float)(src[i] * gain);
        }
    }

    private static float[] Buf(double seconds) => new float[Math.Max(1, (int)(seconds * Rate))];

    private static void Fade(float[] x, double inSec = 0.004, double outSec = 0.012)
    {
        int a = Math.Min(x.Length, (int)(inSec * Rate)), b = Math.Min(x.Length, (int)(outSec * Rate));
        for (int i = 0; i < a; i++) x[i] *= (float)i / a;
        for (int i = 0; i < b; i++) x[x.Length - 1 - i] *= (float)i / b;
    }

    // ------------------------------------------------------------------ instruments

    /// <summary>Plucked string (Karplus-Strong): guitar-like.</summary>
    public static float[] Pluck(double hz, double seconds, Random rnd, double decay = 0.996, double drive = 0)
    {
        var o = Buf(seconds);
        int period = Math.Max(2, (int)Math.Round(Rate / hz));
        var line = new float[period];
        for (int i = 0; i < period; i++) line[i] = (float)(rnd.NextDouble() * 2 - 1);
        int idx = 0;
        for (int i = 0; i < o.Length; i++)
        {
            int next = (idx + 1) % period;
            float v = line[idx];
            o[i] = drive > 0 ? (float)Math.Tanh(v * (1 + drive * 4)) * 0.6f : v;
            line[idx] = (float)(decay * 0.5 * (v + line[next]));
            idx = next;
        }
        Fade(o);
        return o;
    }

    /// <summary>Piano-ish: decaying harmonics.</summary>
    public static float[] Keys(double hz, double seconds)
    {
        var o = Buf(seconds);
        for (int i = 0; i < o.Length; i++)
        {
            double t = (double)i / Rate, v = 0;
            for (int k = 1; k <= 6; k++) v += Math.Sin(2 * Math.PI * hz * k * t) / Math.Pow(k, 1.6) * Math.Exp(-t * (1.2 + k * 0.9));
            o[i] = (float)(v * 0.5 * Math.Min(1, t / 0.004));
        }
        Fade(o);
        return o;
    }

    public static float[] MusicBox(double hz, double seconds)
    {
        var o = Buf(seconds);
        for (int i = 0; i < o.Length; i++)
        {
            double t = (double)i / Rate;
            o[i] = (float)((Math.Sin(2 * Math.PI * hz * t) + 0.35 * Math.Sin(2 * Math.PI * hz * 4 * t) * Math.Exp(-t * 9)) * Math.Exp(-t * 3.2) * 0.5);
        }
        Fade(o, 0.002);
        return o;
    }

    /// <summary>Soft synth pad/lead: a few harmonics, slow attack.</summary>
    public static float[] Pad(double hz, double seconds, double attack = 0.08)
    {
        var o = Buf(seconds);
        for (int i = 0; i < o.Length; i++)
        {
            double t = (double)i / Rate, v = 0;
            for (int k = 1; k <= 5; k++) v += Math.Sin(2 * Math.PI * hz * k * t * (1 + 0.0015 * k)) / k;
            o[i] = (float)(v * 0.3 * Math.Min(1, t / attack));
        }
        Fade(o, 0.01, 0.08);
        return o;
    }

    /// <summary>Brassy saw (fanfares, sad trombone), with optional vibrato.</summary>
    public static float[] Brass(double hz, double seconds, double vibrato = 0)
    {
        var o = Buf(seconds);
        double phase = 0;
        for (int i = 0; i < o.Length; i++)
        {
            double t = (double)i / Rate;
            double f = hz * (1 + vibrato * Math.Sin(2 * Math.PI * 5.5 * t) * Math.Min(1, t / 0.3));
            phase += f / Rate;
            double v = 0;
            for (int k = 1; k <= 8; k++) v += Math.Sin(2 * Math.PI * phase * k) / k * (k == 1 ? 1 : 0.8);
            o[i] = (float)(v * 0.35 * Math.Min(1, t / 0.03));
        }
        Fade(o, 0.01, 0.05);
        return o;
    }

    public static float[] Bass(double hz, double seconds, bool eightOhEight = false)
    {
        var o = Buf(seconds);
        for (int i = 0; i < o.Length; i++)
        {
            double t = (double)i / Rate;
            double env = eightOhEight ? Math.Exp(-t * 1.6) : Math.Exp(-t * 3.5);
            double f = eightOhEight ? hz * (1 + 0.5 * Math.Exp(-t * 30)) : hz;
            o[i] = (float)((Math.Sin(2 * Math.PI * f * t) + (eightOhEight ? 0.15 : 0.3) * Math.Sin(4 * Math.PI * f * t)) * env * 0.7 * Math.Min(1, t / 0.005));
        }
        Fade(o);
        return o;
    }

    /// <summary>A sung "ooh" (used when no speech voice is available): harmonics shaped like a vowel, with vibrato.</summary>
    public static float[] Ooh(double hz, double seconds)
    {
        var o = Buf(seconds);
        double phase = 0;
        for (int i = 0; i < o.Length; i++)
        {
            double t = (double)i / Rate;
            double f = hz * Math.Pow(2, 0.25 / 12 * Math.Sin(2 * Math.PI * 5.2 * t) * Math.Min(1, t / 0.25));
            phase += f / Rate;
            double v = 0;
            for (int k = 1; k <= 10; k++)
            {
                double fk = f * k;
                double formant = Math.Exp(-Math.Pow((fk - 400) / 180, 2)) + 0.5 * Math.Exp(-Math.Pow((fk - 900) / 250, 2)) + 0.08;
                v += Math.Sin(2 * Math.PI * phase * k) * formant;
            }
            o[i] = (float)(v * 0.45 * Math.Min(1, t / 0.05));
        }
        Fade(o, 0.02, 0.06);
        return o;
    }

    // ------------------------------------------------------------------ drums

    public static float[] Kick()
    {
        var o = Buf(0.35);
        double phase = 0;
        for (int i = 0; i < o.Length; i++)
        {
            double t = (double)i / Rate;
            phase += (45 + 90 * Math.Exp(-t * 35)) / Rate;
            o[i] = (float)(Math.Sin(2 * Math.PI * phase) * Math.Exp(-t * 9));
        }
        return o;
    }

    public static float[] Snare(Random rnd)
    {
        var o = Buf(0.22);
        float prev = 0;
        for (int i = 0; i < o.Length; i++)
        {
            double t = (double)i / Rate;
            float n = (float)(rnd.NextDouble() * 2 - 1), hp = n - prev; prev = n;
            o[i] = (float)(hp * 0.55 * Math.Exp(-t * 20) + 0.45 * Math.Sin(2 * Math.PI * 190 * t) * Math.Exp(-t * 32));
        }
        return o;
    }

    public static float[] Hat(Random rnd, double len = 0.05)
    {
        var o = Buf(len);
        float prev = 0;
        for (int i = 0; i < o.Length; i++)
        {
            double t = (double)i / Rate;
            float n = (float)(rnd.NextDouble() * 2 - 1), hp = n - prev; prev = n;
            o[i] = (float)(hp * 0.35 * Math.Exp(-t * (len > 0.1 ? 9 : 75)));
        }
        return o;
    }

    public static float[] Tom(double from, double to, double seconds = 0.25)
    {
        var o = Buf(seconds);
        double phase = 0;
        for (int i = 0; i < o.Length; i++)
        {
            double t = (double)i / Rate;
            phase += (to + (from - to) * Math.Exp(-t * 18)) / Rate;
            o[i] = (float)(Math.Sin(2 * Math.PI * phase) * Math.Exp(-t * 11) * 0.8);
        }
        return o;
    }

    public static float[] Beep(double hz, double seconds, double vol = 0.5)
    {
        var o = Buf(seconds);
        for (int i = 0; i < o.Length; i++) o[i] = (float)(Math.Sin(2 * Math.PI * hz * i / Rate) * vol);
        Fade(o, 0.004, 0.006);
        return o;
    }

    // ------------------------------------------------------------------ sound effects

    public static readonly string[] EffectNames =
    {
        "rimshot", "airhorn", "applause", "sad_trombone", "tada", "drumroll", "boing", "ding", "laser", "victory", "crickets", "level_up",
    };

    public static float[]? Effect(string name, int seed = 1)
    {
        var rnd = new Random(seed);
        switch (name.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_'))
        {
            case "rimshot" or "ba_dum_tss" or "badumtss":
            {
                var o = Buf(1.6);
                Mix(o, 0, Tom(220, 140), 0.9);
                Mix(o, (int)(0.17 * Rate), Tom(170, 100), 0.9);
                Mix(o, (int)(0.34 * Rate), Hat(rnd, 1.2), 1.6);
                Mix(o, (int)(0.34 * Rate), Kick(), 0.6);
                return o;
            }
            case "airhorn":
            {
                var o = Buf(1.6);
                foreach (var (at, len) in new[] { (0.0, 0.2), (0.28, 0.2), (0.56, 0.85) })
                {
                    var blast = Brass(466, len);
                    Mix(o, (int)(at * Rate), blast, 1.0);
                    Mix(o, (int)(at * Rate), Brass(587, len), 0.6);
                }
                for (int i = 0; i < o.Length; i++) o[i] = (float)Math.Tanh(o[i] * 2.5) * 0.6f;
                return o;
            }
            case "applause" or "clap" or "cheer":
            {
                var o = Buf(3.0);
                for (int k = 0; k < 420; k++)
                {
                    double at = rnd.NextDouble() * 2.8;
                    double swell = Math.Sin(Math.PI * Math.Min(1, at / 2.8));
                    Mix(o, (int)(at * Rate), Hat(rnd, 0.03), 0.9 * swell + 0.1);
                }
                return o;
            }
            case "sad_trombone" or "womp_womp" or "fail":
            {
                var o = Buf(2.6);
                double[] notes = { 293.7, 277.2, 261.6 };
                for (int i = 0; i < 3; i++) Mix(o, (int)(i * 0.45 * Rate), Brass(notes[i], 0.42), 0.8);
                Mix(o, (int)(1.35 * Rate), Brass(246.9, 1.2, vibrato: 0.02), 0.8);
                return o;
            }
            case "tada":
            {
                var o = Buf(1.6);
                Mix(o, 0, Brass(Hz(67), 0.12), 0.7);
                foreach (var m in new[] { 60, 64, 67, 72 }) Mix(o, (int)(0.16 * Rate), Brass(Hz(m), 1.3), 0.45);
                Mix(o, (int)(0.16 * Rate), Hat(rnd, 1.2), 0.8);
                return o;
            }
            case "drumroll":
            {
                var o = Buf(3.4);
                for (double t = 0; t < 2.2; t += 0.045) Mix(o, (int)(t * Rate), Snare(rnd), 0.2 + 0.5 * t / 2.2);
                Mix(o, (int)(2.25 * Rate), Kick(), 1.0);
                Mix(o, (int)(2.25 * Rate), Hat(rnd, 1.1), 2.0);
                return o;
            }
            case "boing":
            {
                var o = Buf(0.8);
                double phase = 0;
                for (int i = 0; i < o.Length; i++)
                {
                    double t = (double)i / Rate;
                    phase += (180 + 420 * Math.Min(1, t / 0.15) + 40 * Math.Sin(2 * Math.PI * 14 * t)) / Rate;
                    o[i] = (float)(Math.Sin(2 * Math.PI * phase) * Math.Exp(-t * 4.5) * 0.7);
                }
                return o;
            }
            case "ding" or "bell":
            {
                var o = Buf(2.0);
                for (int i = 0; i < o.Length; i++)
                {
                    double t = (double)i / Rate;
                    o[i] = (float)((Math.Sin(2 * Math.PI * 880 * t) + 0.5 * Math.Sin(2 * Math.PI * 880 * 2.76 * t) * Math.Exp(-t * 3) +
                                    0.25 * Math.Sin(2 * Math.PI * 880 * 5.4 * t) * Math.Exp(-t * 6)) * Math.Exp(-t * 2.2) * 0.45);
                }
                return o;
            }
            case "laser" or "pew":
            {
                var o = Buf(0.7);
                for (int shot = 0; shot < 2; shot++)
                {
                    var p = Buf(0.28);
                    double phase = 0;
                    for (int i = 0; i < p.Length; i++)
                    {
                        double t = (double)i / Rate;
                        phase += (1900 * Math.Exp(-t * 9) + 150) / Rate;
                        p[i] = (float)(Math.Sign(Math.Sin(2 * Math.PI * phase)) * 0.25 * Math.Exp(-t * 6));
                    }
                    Mix(o, (int)(shot * 0.3 * Rate), p);
                }
                return o;
            }
            case "victory" or "fanfare" or "win":
            {
                var o = Buf(2.2);
                (int m, double at, double len)[] seq = { (67, 0, 0.14), (67, 0.15, 0.14), (67, 0.3, 0.14), (72, 0.45, 0.5), (68, 0.95, 0.3), (70, 1.25, 0.3), (72, 1.55, 0.6) };
                foreach (var (m, at, len) in seq) { Mix(o, (int)(at * Rate), Brass(Hz(m), len), 0.6); Mix(o, (int)(at * Rate), Brass(Hz(m - 12), len), 0.3); }
                Mix(o, (int)(1.55 * Rate), Hat(rnd, 0.6), 1.0);
                return o;
            }
            case "crickets" or "awkward":
            {
                var o = Buf(2.8);
                for (double t = 0.1; t < 2.6; t += 0.55)
                    for (int c = 0; c < 3; c++) Mix(o, (int)((t + c * 0.045) * Rate), Beep(4600, 0.03, 0.18));
                return o;
            }
            case "level_up" or "powerup":
            {
                var o = Buf(0.9);
                int[] ms = { 60, 64, 67, 72, 76, 79, 84 };
                for (int i = 0; i < ms.Length; i++)
                {
                    var sq = Buf(0.09);
                    for (int s = 0; s < sq.Length; s++) sq[s] = (float)(Math.Sign(Math.Sin(2 * Math.PI * Hz(ms[i]) * s / Rate)) * 0.18);
                    Mix(o, (int)(i * 0.07 * Rate), sq);
                }
                return o;
            }
            default: return null;
        }
    }

    // ------------------------------------------------------------------ ambience, metronome, morse

    public static readonly string[] AmbienceNames = { "rain", "white_noise", "brown_noise", "ocean", "fireplace" };

    /// <summary>A seamless loop of background sound (looped by the player).</summary>
    public static float[]? Ambience(string kind, double seconds = 20, int seed = 3)
    {
        var rnd = new Random(seed);
        double fade = 1.0;
        var o = Buf(seconds + fade);
        double brown = 0, lp = 0;
        string k = kind.Trim().ToLowerInvariant().Replace(' ', '_');
        for (int i = 0; i < o.Length; i++)
        {
            double t = (double)i / Rate, n = rnd.NextDouble() * 2 - 1;
            brown = Math.Clamp(brown * 0.995 + n * 0.06, -1, 1);
            lp += (n - lp) * 0.25;
            o[i] = k switch
            {
                "white" or "white_noise" or "noise" => (float)(n * 0.12),
                "brown" or "brown_noise" or "focus" => (float)(brown * 0.35),
                "rain" => (float)(lp * 0.16 + brown * 0.08),
                "ocean" or "waves" => (float)(brown * 0.45 * (0.35 + 0.65 * Math.Pow(Math.Sin(Math.PI * t / 7.0), 2))),
                "fire" or "fireplace" => (float)(brown * 0.25),
                _ => float.NaN,
            };
            if (float.IsNaN(o[i])) return null;
        }
        if (k == "rain") for (int d = 0; d < seconds * 25; d++) Mix(o, rnd.Next(o.Length), Hat(rnd, 0.012), 0.25);
        if (k is "fire" or "fireplace") for (int c = 0; c < seconds * 6; c++) Mix(o, rnd.Next(o.Length), Hat(rnd, 0.02), 0.6 + rnd.NextDouble());
        // crossfade the tail into the head so the loop has no seam
        int f = (int)(fade * Rate), body = o.Length - f;
        var loop = new float[body];
        Array.Copy(o, loop, body);
        for (int i = 0; i < f; i++) { double w = (double)i / f; loop[i] = (float)(loop[i] * w + o[body + i] * (1 - w)); }
        return loop;
    }

    /// <summary>One bar of metronome clicks (accent on beat 1), to loop.</summary>
    public static float[] MetronomeBar(int bpm, int beats)
    {
        double beat = 60.0 / Math.Clamp(bpm, 20, 300);
        var o = Buf(beat * beats);
        for (int b = 0; b < beats; b++) Mix(o, (int)(b * beat * Rate), Beep(b == 0 ? 1600 : 1000, 0.025, 0.6));
        return o;
    }

    private static readonly Dictionary<char, string> MorseTable = new()
    {
        ['a'] = ".-", ['b'] = "-...", ['c'] = "-.-.", ['d'] = "-..", ['e'] = ".", ['f'] = "..-.", ['g'] = "--.", ['h'] = "....", ['i'] = "..",
        ['j'] = ".---", ['k'] = "-.-", ['l'] = ".-..", ['m'] = "--", ['n'] = "-.", ['o'] = "---", ['p'] = ".--.", ['q'] = "--.-", ['r'] = ".-.",
        ['s'] = "...", ['t'] = "-", ['u'] = "..-", ['v'] = "...-", ['w'] = ".--", ['x'] = "-..-", ['y'] = "-.--", ['z'] = "--..",
        ['0'] = "-----", ['1'] = ".----", ['2'] = "..---", ['3'] = "...--", ['4'] = "....-", ['5'] = ".....", ['6'] = "-....", ['7'] = "--...",
        ['8'] = "---..", ['9'] = "----.", ['.'] = ".-.-.-", [','] = "--..--", ['?'] = "..--..", ['!'] = "-.-.--", ['/'] = "-..-.", ['@'] = ".--.-.",
    };

    public static string MorseCode(string text) =>
        string.Join(" / ", text.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => string.Join(" ", w.Where(MorseTable.ContainsKey).Select(c => MorseTable[c]))));

    public static float[] Morse(string text, double unit = 0.07)
    {
        var parts = new List<(bool on, double len)>();
        foreach (var ch in MorseCode(text))
        {
            switch (ch)
            {
                case '.': parts.Add((true, unit)); parts.Add((false, unit)); break;
                case '-': parts.Add((true, unit * 3)); parts.Add((false, unit)); break;
                case ' ': parts.Add((false, unit * 2)); break;
                case '/': parts.Add((false, unit * 2)); break;
            }
        }
        var o = Buf(parts.Sum(p => p.len) + 0.1);
        double at = 0;
        foreach (var (on, len) in parts) { if (on) Mix(o, (int)(at * Rate), Beep(700, len, 0.45)); at += len; }
        return o;
    }

    // ------------------------------------------------------------------ output

    /// <summary>Normalize, soft-limit and convert to 24 kHz 16-bit PCM.</summary>
    public static byte[] ToPcm16(float[] x, double volume = 0.85)
    {
        double peak = 1e-6;
        foreach (var v in x) peak = Math.Max(peak, Math.Abs(v));
        double g = volume / peak;
        var pcm = new byte[x.Length * 2];
        for (int i = 0; i < x.Length; i++)
        {
            short s = (short)Math.Clamp(Math.Tanh(x[i] * g * 1.1) * 32000, short.MinValue, short.MaxValue);
            pcm[i * 2] = (byte)s; pcm[i * 2 + 1] = (byte)(s >> 8);
        }
        return pcm;
    }

    public static void WriteWav(string path, byte[] pcm16, int rate = Rate)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var f = File.Create(path);
        using var w = new BinaryWriter(f);
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + pcm16.Length); w.Write(Encoding.ASCII.GetBytes("WAVE"));
        w.Write(Encoding.ASCII.GetBytes("fmt ")); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data")); w.Write(pcm16.Length); w.Write(pcm16);
    }

    // ------------------------------------------------------------------ voice processing

    /// <summary>Change length without changing pitch (WSOLA: overlap-add with waveform alignment).</summary>
    public static float[] Stretch(float[] x, int outLen)
    {
        outLen = Math.Max(1, outLen);
        const int N = 720, Hs = N / 2, Tol = 160;
        if (x.Length < N * 2) return Resample(x, (double)x.Length / outLen, outLen);
        double ha = Hs * (double)x.Length / outLen;
        var y = new float[outLen + N];
        var wsum = new float[outLen + N];
        int prev = 0;
        for (int k = 0; k * Hs < outLen; k++)
        {
            int nominal = (int)Math.Round(k * ha), best = nominal;
            if (k > 0)
            {
                int natural = prev + Hs;
                double bestScore = double.MinValue;
                for (int dlt = -Tol; dlt <= Tol; dlt += 2)
                {
                    int c = nominal + dlt;
                    if (c < 0 || c + N > x.Length) continue;
                    double s = 0;
                    for (int i = 0; i < N; i += 4) { int a = natural + i; if (a >= x.Length) break; s += x[a] * x[c + i]; }
                    if (s > bestScore) { bestScore = s; best = c; }
                }
            }
            best = Math.Clamp(best, 0, Math.Max(0, x.Length - N));
            int outPos = k * Hs;
            for (int i = 0; i < N; i++)
            {
                if (best + i >= x.Length || outPos + i >= y.Length) break;
                float w = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / N));
                y[outPos + i] += x[best + i] * w;
                wsum[outPos + i] += w;
            }
            prev = best;
        }
        var o = new float[outLen];
        for (int i = 0; i < outLen; i++) o[i] = wsum[i] > 1e-3f ? y[i] / wsum[i] : 0;
        return o;
    }

    /// <summary>Read <paramref name="x"/> at <paramref name="ratio"/> speed (ratio 2 = an octave up and half as long).</summary>
    public static float[] Resample(float[] x, double ratio, int? outLen = null)
    {
        int n = outLen ?? Math.Max(1, (int)(x.Length / ratio));
        var o = new float[n];
        for (int i = 0; i < n; i++)
        {
            double p = i * ratio;
            int a = (int)p;
            if (a >= x.Length - 1) { o[i] = a < x.Length ? x[a] : 0; continue; }
            double f = p - a;
            o[i] = (float)(x[a] * (1 - f) + x[a + 1] * f);
        }
        return o;
    }

    /// <summary>Make a spoken word sing: shift it by <paramref name="semitones"/> and fit it to <paramref name="seconds"/>.</summary>
    public static float[] SingWord(float[] spoken, double semitones, double seconds)
    {
        var w = TrimSilence(spoken);
        double r = Math.Pow(2, semitones / 12.0);
        int target = Math.Max(1, (int)(seconds * Rate));
        var stretched = Stretch(w, (int)(target * r));
        var sung = Resample(stretched, r, target);
        // gentle vibrato-free fade so words don't click
        Fade(sung, 0.008, 0.03);
        return sung;
    }

    public static float[] TrimSilence(float[] x, float threshold = 0.02f)
    {
        double peak = 1e-6;
        foreach (var v in x) peak = Math.Max(peak, Math.Abs(v));
        float th = (float)(peak * threshold * 5);
        int a = 0, b = x.Length - 1;
        while (a < b && Math.Abs(x[a]) < th) a++;
        while (b > a && Math.Abs(x[b]) < th) b--;
        a = Math.Max(0, a - Rate / 100); b = Math.Min(x.Length - 1, b + Rate / 50);
        return x[a..(b + 1)];
    }
}

/// <summary>A note sequence like "C4 E4 G4:2 - C5+E5+G5:2" (notes, :beats, - or r = rest, + = chord).</summary>
public static class NoteParser
{
    private static readonly Regex Note = new(@"^([A-Ga-g])([#b]?)(-?\d)?$");

    public static int? Midi(string token)
    {
        var m = Note.Match(token.Trim());
        if (!m.Success) return null;
        int pc = char.ToUpperInvariant(m.Groups[1].Value[0]) switch { 'C' => 0, 'D' => 2, 'E' => 4, 'F' => 5, 'G' => 7, 'A' => 9, _ => 11 };
        if (m.Groups[2].Value == "#") pc++; else if (m.Groups[2].Value == "b") pc--;
        int oct = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 4;
        return 12 * (oct + 1) + pc;
    }

    /// <summary>(midi notes (empty = rest), beats) per step; null when something can't be read.</summary>
    public static List<(int[] notes, double beats)>? Parse(string seq, out string? error)
    {
        error = null;
        var list = new List<(int[], double)>();
        foreach (var raw in seq.Replace("|", " ").Replace(",", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = raw.Split(':');
            double beats = 1;
            if (parts.Length > 1 && !double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out beats))
            { error = $"Bad length in '{raw}'."; return null; }
            beats = Math.Clamp(beats, 0.125, 16);
            if (parts[0] is "-" or "r" or "R" or "rest") { list.Add((Array.Empty<int>(), beats)); continue; }
            var notes = new List<int>();
            foreach (var n in parts[0].Split('+'))
            {
                if (Midi(n) is not { } m) { error = $"'{n}' isn't a note (use like C4, F#3, Bb5)."; return null; }
                notes.Add(Math.Clamp(m, 21, 108));
            }
            list.Add((notes.ToArray(), beats));
        }
        if (list.Count == 0) { error = "No notes."; return null; }
        return list;
    }
}

/// <summary>Turns lyrics into a little song: chords, guitar/keys, bass, drums and a sung melody.</summary>
public static class SongMaker
{
    public sealed record Style(string Name, int Bpm, int[] Chords, string Instrument, string Drums, double SyllableBeats, string Vibe);

    public static readonly Style[] Styles =
    {
        new("pop", 104, new[] { 0, 4, 5, 3 }, "guitar", "pop", 0.5, "bright, catchy"),
        new("rock", 126, new[] { 0, 3, 4, 3 }, "crunch", "rock", 0.5, "loud guitars"),
        new("chill", 84, new[] { 1, 4, 0, 5 }, "keys", "chill", 1, "lofi, relaxed"),
        new("sad", 70, new[] { 5, 3, 0, 4 }, "keys_arp", "none", 1, "slow piano ballad"),
        new("hype", 140, new[] { 5, 3, 0, 4 }, "synth", "trap", 0.5, "trap beat, 808s"),
        new("lullaby", 66, new[] { 0, 3, 0, 4 }, "musicbox", "none", 1, "soft music box"),
        new("campfire", 96, new[] { 0, 3, 4, 0 }, "guitar", "campfire", 0.5, "acoustic sing-along"),
    };

    public static Style FindStyle(string? name) =>
        Styles.FirstOrDefault(s => s.Name.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? Styles.FirstOrDefault(s => name is not null && (s.Vibe.Contains(name, StringComparison.OrdinalIgnoreCase) || name.Contains(s.Name, StringComparison.OrdinalIgnoreCase)))
        ?? Styles[0];

    private static readonly int[] Major = { 0, 2, 4, 5, 7, 9, 11 };

    private static int Degree(int root, int d) => root + Major[((d % 7) + 7) % 7] + 12 * (int)Math.Floor(d / 7.0);

    /// <summary>Triad (or 7th chord) on scale degree <paramref name="deg"/>.</summary>
    private static int[] Chord(int root, int deg, bool seventh = false) =>
        seventh ? new[] { Degree(root, deg), Degree(root, deg + 2), Degree(root, deg + 4), Degree(root, deg + 6) }
                : new[] { Degree(root, deg), Degree(root, deg + 2), Degree(root, deg + 4) };

    public static int Syllables(string word)
    {
        var w = new string(word.ToLowerInvariant().Where(char.IsLetter).ToArray());
        if (w.Length == 0) return 1;
        int count = 0; bool prevVowel = false;
        foreach (var c in w) { bool v = "aeiouy".Contains(c); if (v && !prevVowel) count++; prevVowel = v; }
        if (w.EndsWith('e') && count > 1 && !w.EndsWith("le")) count--;
        return Math.Clamp(count, 1, 5);
    }

    public sealed record SungNote(string Word, int Midi, double StartBeat, double Beats);

    public sealed class Song
    {
        public required float[] Samples { get; init; }
        public required Style Style { get; init; }
        public required int Bpm { get; init; }
        public required string Key { get; init; }
        public required List<SungNote> Melody { get; init; }
        public double Seconds => Samples.Length / (double)Synth.Rate;
    }

    private static readonly string[] KeyNames = { "C", "C#", "D", "Eb", "E", "F", "F#", "G", "Ab", "A", "Bb", "B" };

    /// <summary>Compose and render. <paramref name="voice"/> speaks one word (24 kHz mono); null = an "ooh" synth voice sings.
    /// Empty lyrics = instrumental of <paramref name="instrumentalBars"/> bars.</summary>
    public static Song Make(string lyrics, string? styleName, int? bpm = null, int seed = 0, Func<string, float[]?>? voice = null, int instrumentalBars = 8)
    {
        var style = FindStyle(styleName);
        int tempo = Math.Clamp(bpm ?? style.Bpm, 50, 180);
        var rnd = new Random(seed != 0 ? seed : lyrics.Aggregate(17, (h, c) => h * 31 + c));
        int[] keyOffsets = { 0, 2, -3, 5, -5, -1 };
        int keyRoot = 60 + keyOffsets[rnd.Next(keyOffsets.Length)];
        double spb = 60.0 / tempo;

        // ---- melody from lyrics: one line = a phrase of whole bars
        var lines = Regex.Split(lyrics.Trim(), @"\r?\n|(?<=[.!?;])\s+").Select(l => l.Trim()).Where(l => l.Length > 0).Take(16).ToList();
        var melody = new List<SungNote>();
        double beat = 4; // one bar of intro
        int scaleIdx = 2; // start on the third
        int lastStep = 1;
        int lineNo = 0;
        foreach (var line in lines)
        {
            var words = Regex.Matches(line, @"[\p{L}\p{N}']+").Select(m => m.Value).Take(24).ToList();
            if (words.Count == 0) continue;
            double start = beat;
            for (int wi = 0; wi < words.Count; wi++)
            {
                double len = Syllables(words[wi]) * style.SyllableBeats;
                bool last = wi == words.Count - 1;
                if (last) len += style.SyllableBeats >= 1 ? 1 : 1.5;
                int chordDeg = style.Chords[(int)(beat / 4) % style.Chords.Length];
                if (last)
                {
                    // end the phrase on a chord tone near the middle of the range (answer phrases prefer the root)
                    var tones = new[] { chordDeg, chordDeg + 2, chordDeg + 4 }.SelectMany(t => new[] { t % 7, t % 7 + 7 }).Where(t => t is >= 1 and <= 8);
                    int prefer = lineNo % 2 == 1 ? chordDeg % 7 : -1;
                    scaleIdx = tones.OrderBy(t => (t % 7 == prefer ? -3 : 0) + Math.Abs(t - scaleIdx) + Math.Abs(t - 4) * 0.5).First();
                }
                else
                {
                    int step = rnd.Next(5) - 2; // -2..+2 scale steps
                    if (Math.Abs(beat % 2) < 0.01) // strong beat: move toward a chord tone
                    {
                        int[] tones = { chordDeg % 7, (chordDeg + 2) % 7, (chordDeg + 4) % 7 };
                        int target = tones.OrderBy(t => Math.Abs(t - (scaleIdx % 7))).First();
                        step = Math.Sign(target - (scaleIdx % 7));
                    }
                    if (scaleIdx >= 7) step = -1 - rnd.Next(2);      // pull back toward the middle
                    else if (scaleIdx <= 1) step = 1 + rnd.Next(2);
                    if (step == 0 && lastStep == 0) step = rnd.Next(2) == 0 ? -1 : 1; // no three same notes in a row
                    lastStep = step;
                    scaleIdx += step;
                }
                scaleIdx = Math.Clamp(scaleIdx, 0, 9);
                if (melody.Count >= 2 && melody[^1].Midi == melody[^2].Midi && Degree(keyRoot, scaleIdx) == melody[^1].Midi)
                    scaleIdx += scaleIdx >= 5 ? -1 : 1; // never three same notes in a row
                melody.Add(new SungNote(words[wi], Degree(keyRoot, scaleIdx), beat, len));
                beat += len;
            }
            beat = start + Math.Ceiling((beat - start + 0.5) / 4) * 4; // round the phrase up to whole bars
            lineNo++;
        }
        double totalBeats = melody.Count == 0 ? 4 + Math.Clamp(instrumentalBars, 1, 64) * 4 : beat + 4; // + outro bar
        int bars = (int)Math.Ceiling(totalBeats / 4);
        var mixBuf = new float[(int)((bars * 4 * spb + 2.5) * Synth.Rate)];
        int At(double b) => (int)(b * spb * Synth.Rate);

        // ---- backing
        for (int bar = 0; bar < bars; bar++)
        {
            bool outro = bar == bars - 1 && melody.Count > 0;
            int deg = outro ? 0 : style.Chords[bar % style.Chords.Length];
            var chord = Chord(keyRoot - 12, deg, seventh: style.Name == "chill");
            double b0 = bar * 4;
            // bass
            if (style.Instrument != "musicbox")
            {
                bool eight = style.Drums == "trap";
                double[] bassBeats = outro ? new[] { 0.0 } : style.Drums switch { "rock" => new[] { 0.0, 1, 2, 3 }, "campfire" => new[] { 0.0, 2 }, "trap" => new[] { 0.0, 2.5 }, _ => new[] { 0.0, 2 } };
                foreach (var bb in bassBeats) Synth.Mix(mixBuf, At(b0 + bb), Synth.Bass(Synth.Hz(chord[0] - 12), spb * (outro ? 4 : eight ? 2.5 : 1.9), eight), 0.42);
            }
            // chords
            switch (style.Instrument)
            {
                case "guitar" or "crunch":
                {
                    double[] strums = outro ? new[] { 0.0 } : style.Drums == "campfire" ? new[] { 0.0, 1, 1.5, 2, 3, 3.5 } : new[] { 0.0, 1, 1.5, 2.5, 3, 3.5 };
                    foreach (var sb in strums)
                    {
                        bool down = Math.Abs(sb % 1) < 0.01;
                        var notes = style.Instrument == "crunch" ? new[] { chord[0], chord[0] + 7, chord[0] + 12 } : chord.Concat(new[] { chord[0] + 12 }).ToArray();
                        if (!down) notes = notes.Reverse().ToArray();
                        for (int n = 0; n < notes.Length; n++)
                            Synth.Mix(mixBuf, At(b0 + sb) + n * (int)(0.012 * Synth.Rate),
                                Synth.Pluck(Synth.Hz(notes[n]), spb * (outro ? 4 : 1.2), rnd, 0.996, style.Instrument == "crunch" ? 0.8 : 0), down ? 0.16 : 0.1);
                    }
                    break;
                }
                case "keys":
                    foreach (var n in chord) Synth.Mix(mixBuf, At(b0), Synth.Keys(Synth.Hz(n + 12), spb * 4), 0.16);
                    if (!outro) foreach (var n in chord) Synth.Mix(mixBuf, At(b0 + 2.5), Synth.Keys(Synth.Hz(n + 12), spb * 1.5), 0.08);
                    break;
                case "keys_arp":
                case "musicbox":
                {
                    int[] pattern = { 0, 1, 2, 1, 0, 1, 2, 1 };
                    for (int s = 0; s < (outro ? 1 : 8); s++)
                    {
                        int n = chord[pattern[s]] + 12;
                        var tone = style.Instrument == "musicbox" ? Synth.MusicBox(Synth.Hz(n + 12), spb * 1.5) : Synth.Keys(Synth.Hz(n), spb * 1.5);
                        Synth.Mix(mixBuf, At(b0 + s * 0.5), tone, 0.18);
                    }
                    if (style.Instrument == "keys_arp") Synth.Mix(mixBuf, At(b0), Synth.Keys(Synth.Hz(chord[0]), spb * 4), 0.12);
                    break;
                }
                case "synth":
                    for (int s = 0; s < (outro ? 1 : 8); s++)
                        Synth.Mix(mixBuf, At(b0 + s * 0.5), Synth.Pluck(Synth.Hz(chord[s % 3] + 24), spb * 0.6, rnd, 0.993), 0.12);
                    Synth.Mix(mixBuf, At(b0), Synth.Pad(Synth.Hz(chord[0] + 12), spb * 4), 0.08);
                    break;
            }
            // drums
            if (bar == 0 && melody.Count > 0 && style.Drums != "none") { Synth.Mix(mixBuf, At(b0 + 3), Synth.Snare(rnd), 0.2); Synth.Mix(mixBuf, At(b0 + 3.5), Synth.Snare(rnd), 0.3); continue; }
            if (outro) { if (style.Drums != "none") { Synth.Mix(mixBuf, At(b0), Synth.Kick(), 0.6); Synth.Mix(mixBuf, At(b0), Synth.Hat(rnd, 1.2), 0.8); } continue; }
            switch (style.Drums)
            {
                case "pop" or "rock" or "campfire":
                    double[] kicks = style.Drums == "rock" ? new[] { 0.0, 1.5, 2 } : style.Drums == "campfire" ? new[] { 0.0, 2 } : new[] { 0.0, 2, 2.5 };
                    foreach (var k in kicks) Synth.Mix(mixBuf, At(b0 + k), Synth.Kick(), 0.55);
                    foreach (var sn in new[] { 1.0, 3 }) Synth.Mix(mixBuf, At(b0 + sn), Synth.Snare(rnd), style.Drums == "campfire" ? 0.2 : 0.4);
                    for (double h = 0; h < 4; h += 0.5) Synth.Mix(mixBuf, At(b0 + h), Synth.Hat(rnd), h % 1 == 0 ? 0.35 : 0.22);
                    break;
                case "chill":
                    foreach (var k in new[] { 0.0, 1.75 }) Synth.Mix(mixBuf, At(b0 + k), Synth.Kick(), 0.4);
                    Synth.Mix(mixBuf, At(b0 + 2), Synth.Snare(rnd), 0.22);
                    for (int h = 0; h < 8; h++) Synth.Mix(mixBuf, At(b0 + h * 0.5 + (h % 2 == 1 ? 0.08 : 0)), Synth.Hat(rnd), 0.18); // swing
                    break;
                case "trap":
                    Synth.Mix(mixBuf, At(b0), Synth.Kick(), 0.5);
                    Synth.Mix(mixBuf, At(b0 + 2), Synth.Snare(rnd), 0.45);
                    for (double h = 0; h < 4; h += 0.25)
                    {
                        Synth.Mix(mixBuf, At(b0 + h), Synth.Hat(rnd, 0.03), 0.22);
                        if (bar % 2 == 1 && h >= 3) Synth.Mix(mixBuf, At(b0 + h + 0.125), Synth.Hat(rnd, 0.02), 0.18); // roll
                    }
                    break;
            }
        }

        // ---- vocals
        if (melody.Count > 0)
        {
            var cache = new Dictionary<string, float[]?>(StringComparer.OrdinalIgnoreCase);
            int center = Degree(keyRoot, 4); // the voice sings around its natural pitch; the melody moves it up and down
            foreach (var n in melody)
            {
                double secs = n.Beats * spb * 0.94;
                float[]? sung = null;
                if (voice is not null)
                {
                    if (!cache.TryGetValue(n.Word, out var spoken)) cache[n.Word] = spoken = SafeVoice(voice, n.Word);
                    if (spoken is { Length: > 200 }) sung = Synth.SingWord(spoken, Math.Clamp(n.Midi - center, -7, 7), secs);
                }
                sung ??= Synth.Ooh(Synth.Hz(n.Midi), secs);
                Synth.Mix(mixBuf, At(n.StartBeat), sung, voice is not null ? 1.0 : 0.5);
            }
        }
        return new Song { Samples = mixBuf, Style = style, Bpm = tempo, Key = KeyNames[((keyRoot % 12) + 12) % 12] + " major", Melody = melody };
    }

    private static float[]? SafeVoice(Func<string, float[]?> voice, string word)
    {
        try { return voice(word); } catch { return null; }
    }

    /// <summary>Play a note sequence on an instrument.</summary>
    public static float[] PlayNotes(List<(int[] notes, double beats)> seq, int bpm, string instrument, int seed = 5)
    {
        var rnd = new Random(seed);
        double spb = 60.0 / Math.Clamp(bpm, 30, 240);
        double total = seq.Sum(s => s.beats);
        var o = new float[(int)((total * spb + 2) * Synth.Rate)];
        double b = 0;
        foreach (var (notes, beats) in seq)
        {
            foreach (var m in notes)
            {
                double hz = Synth.Hz(m), len = Math.Max(beats * spb, 0.15) + 0.4;
                var tone = instrument.ToLowerInvariant() switch
                {
                    "guitar" => Synth.Pluck(hz, len, rnd),
                    "musicbox" or "music_box" => Synth.MusicBox(hz, len),
                    "synth" => Synth.Pad(hz, beats * spb, 0.02),
                    "brass" or "trumpet" => Synth.Brass(hz, beats * spb),
                    _ => Synth.Keys(hz, len),
                };
                Synth.Mix(o, (int)(b * spb * Synth.Rate), tone, 0.5);
            }
            b += beats;
        }
        return o;
    }
}
