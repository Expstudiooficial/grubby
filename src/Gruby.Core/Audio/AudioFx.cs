namespace Gruby.Core.Audio;

/// <summary>Studio bits for the music engine: filters, reverb, compression and a formant-preserving pitch shifter (autotune).</summary>
public sealed class Biquad
{
    private double _b0, _b1, _b2, _a1, _a2, _x1, _x2, _y1, _y2;

    private Biquad() { }

    private static Biquad Make(double b0, double b1, double b2, double a0, double a1, double a2) =>
        new() { _b0 = b0 / a0, _b1 = b1 / a0, _b2 = b2 / a0, _a1 = a1 / a0, _a2 = a2 / a0 };

    public static Biquad LowPass(double hz, double q = 0.707)
    {
        double w = 2 * Math.PI * hz / Synth.Rate, c = Math.Cos(w), al = Math.Sin(w) / (2 * q);
        return Make((1 - c) / 2, 1 - c, (1 - c) / 2, 1 + al, -2 * c, 1 - al);
    }

    public static Biquad HighPass(double hz, double q = 0.707)
    {
        double w = 2 * Math.PI * hz / Synth.Rate, c = Math.Cos(w), al = Math.Sin(w) / (2 * q);
        return Make((1 + c) / 2, -(1 + c), (1 + c) / 2, 1 + al, -2 * c, 1 - al);
    }

    public static Biquad BandPass(double hz, double q = 1)
    {
        double w = 2 * Math.PI * hz / Synth.Rate, c = Math.Cos(w), al = Math.Sin(w) / (2 * q);
        return Make(al, 0, -al, 1 + al, -2 * c, 1 - al);
    }

    /// <summary>Peaking EQ (+/- dB around hz).</summary>
    public static Biquad Peak(double hz, double db, double q = 1)
    {
        double A = Math.Pow(10, db / 40), w = 2 * Math.PI * hz / Synth.Rate, c = Math.Cos(w), al = Math.Sin(w) / (2 * q);
        return Make(1 + al * A, -2 * c, 1 - al * A, 1 + al / A, -2 * c, 1 - al / A);
    }

    public float Next(float x)
    {
        double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
        _x2 = _x1; _x1 = x; _y2 = _y1; _y1 = y;
        return (float)y;
    }

    public float[] Run(float[] x)
    {
        var o = new float[x.Length];
        for (int i = 0; i < x.Length; i++) o[i] = Next(x[i]);
        return o;
    }

    public void RunInPlace(float[] x) { for (int i = 0; i < x.Length; i++) x[i] = Next(x[i]); }
}

public static class AudioFx
{
    /// <summary>Small room/plate reverb (Schroeder: 4 combs + 2 allpasses). Returns the wet signal only.</summary>
    public static float[] Reverb(float[] x, double size = 0.8, double damp = 0.35)
    {
        int[] combs = { 1116, 1188, 1277, 1356 }, alls = { 556, 441 };
        double scale = Synth.Rate / 44100.0;
        var wet = new float[x.Length + Synth.Rate]; // room for the tail
        foreach (var c0 in combs)
        {
            int n = (int)(c0 * scale);
            var buf = new float[n];
            int idx = 0; float lp = 0;
            for (int i = 0; i < wet.Length; i++)
            {
                float input = i < x.Length ? x[i] : 0, y = buf[idx];
                lp = (float)(y * (1 - damp) + lp * damp);
                buf[idx] = (float)(input + lp * (0.7 + 0.28 * size));
                wet[i] += y * 0.25f;
                if (++idx == n) idx = 0;
            }
        }
        foreach (var a0 in alls)
        {
            int n = (int)(a0 * scale);
            var buf = new float[n];
            int idx = 0;
            for (int i = 0; i < wet.Length; i++)
            {
                float b = buf[idx], input = wet[i];
                wet[i] = -input + b;
                buf[idx] = input + b * 0.5f;
                if (++idx == n) idx = 0;
            }
        }
        return wet;
    }

    /// <summary>Glue compressor + soft limiter for the master bus.</summary>
    public static void Master(float[] x, double thresholdDb = -14, double ratio = 3)
    {
        double env = 0, att = Math.Exp(-1 / (0.005 * Synth.Rate)), rel = Math.Exp(-1 / (0.12 * Synth.Rate));
        double peak = 1e-6;
        foreach (var v in x) peak = Math.Max(peak, Math.Abs(v));
        double pre = 0.9 / peak, th = Math.Pow(10, thresholdDb / 20);
        for (int i = 0; i < x.Length; i++)
        {
            double v = x[i] * pre, a = Math.Abs(v);
            env = a > env ? att * env + (1 - att) * a : rel * env + (1 - rel) * a;
            double gain = env > th ? Math.Pow(env / th, 1 / ratio - 1) : 1;
            x[i] = (float)Math.Tanh(v * gain * 1.6);
        }
    }

    // ------------------------------------------------------------------ pitch

    /// <summary>Pitch period (samples) around <paramref name="center"/>, or 0 if unvoiced. Normalized autocorrelation.</summary>
    public static int DetectPeriod(float[] x, int center, int minLag = 50, int maxLag = 340)
    {
        int w = 520, start = center - w / 2;
        if (start < 0 || start + w + maxLag >= x.Length) return 0;
        double e0 = 0;
        for (int i = 0; i < w; i += 2) e0 += x[start + i] * x[start + i];
        if (e0 < 1e-4) return 0;
        double best = 0; int bestLag = 0;
        for (int lag = minLag; lag <= maxLag; lag++)
        {
            double s = 0, e1 = 0;
            for (int i = 0; i < w; i += 2) { float b = x[start + i + lag]; s += x[start + i] * b; e1 += b * b; }
            double r = s / Math.Sqrt(e0 * e1 + 1e-9);
            if (r > best) { best = r; bestLag = lag; }
        }
        if (best < 0.5) return 0;
        // prefer the shortest lag that's nearly as good (avoid octave errors)
        for (int div = 3; div >= 2; div--)
        {
            int l = bestLag / div;
            if (l < minLag) continue;
            double s = 0, e1 = 0;
            for (int i = 0; i < w; i += 2) { float b = x[start + i + l]; s += x[start + i] * b; e1 += b * b; }
            if (s / Math.Sqrt(e0 * e1 + 1e-9) > best * 0.9) return l;
        }
        return bestLag;
    }

    /// <summary>
    /// TD-PSOLA: re-sing <paramref name="x"/> at <paramref name="hz"/>(t) for <paramref name="outLen"/> samples, keeping the voice's
    /// formants (so it sounds like the same person singing, not a chipmunk). Unvoiced parts (s, t, k…) are time-stretched as they are.
    /// </summary>
    public static float[] Psola(float[] x, Func<double, double> hz, int outLen)
    {
        outLen = Math.Max(1, outLen);
        var y = new float[outLen + 800];
        var wsum = new float[outLen + 800];
        if (x.Length < 400) return new float[outLen];
        const int hop = 120;
        // analysis: period per hop
        int frames = x.Length / hop + 1;
        var period = new int[frames];
        for (int f = 0; f < frames; f++) period[f] = DetectPeriod(x, f * hop);
        // smooth single-frame dropouts
        for (int f = 1; f < frames - 1; f++) if (period[f] == 0 && period[f - 1] > 0 && period[f + 1] > 0) period[f] = (period[f - 1] + period[f + 1]) / 2;

        double map = (double)x.Length / outLen;
        double t = 0;
        while (t < outLen)
        {
            double ta = t * map;
            int f = Math.Clamp((int)(ta / hop), 0, frames - 1);
            int pa = period[f];
            int step;
            int grainHalf;
            int centerIn;
            if (pa > 0)
            {
                // snap to the nearest glottal peak so grains line up
                centerIn = (int)ta;
                int best = centerIn; float bestV = -1;
                for (int k = -pa / 2; k <= pa / 2; k++)
                {
                    int j = centerIn + k;
                    if (j < 0 || j >= x.Length) continue;
                    if (x[j] > bestV) { bestV = x[j]; best = j; }
                }
                centerIn = best;
                grainHalf = pa;
                step = Math.Max(20, (int)Math.Round(Synth.Rate / Math.Clamp(hz(t / Synth.Rate), 60, 1200)));
            }
            else { centerIn = (int)ta; grainHalf = hop; step = hop; }
            int outC = (int)t;
            for (int k = -grainHalf; k < grainHalf; k++)
            {
                int i = centerIn + k, o = outC + k;
                if (i < 0 || i >= x.Length || o < 0 || o >= y.Length) continue;
                float w = (float)(0.5 + 0.5 * Math.Cos(Math.PI * k / grainHalf));
                y[o] += x[i] * w;
                wsum[o] += w;
            }
            t += step;
        }
        var outp = new float[outLen];
        for (int i = 0; i < outLen; i++) outp[i] = wsum[i] > 0.15f ? y[i] / Math.Max(1f, wsum[i]) : y[i];
        return outp;
    }
}
