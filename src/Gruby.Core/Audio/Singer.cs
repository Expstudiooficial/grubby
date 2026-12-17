namespace Gruby.Core.Audio;

/// <summary>
/// Turns a spoken line into a sung one, keeping it sounding like the same person:
/// - the melody is moved into the speaker's own range (no chipmunk octave jumps),
/// - only the vowels are held long; consonants keep their natural speed (no stuttering "lag"),
/// - pitch glides between notes, keeps a little of the natural speech inflection, and gets vibrato on long notes,
/// - grains follow the voice's real pitch pulses, so it stays smooth instead of buzzy.
/// </summary>
public static class Singer
{
    public const int Hop = 240; // 10 ms analysis frames

    /// <summary>A note to sing, in seconds from the start of the line.</summary>
    public sealed record Note(double Start, double Length, double Hz);

    /// <summary>Pitch period per 10 ms frame (0 = unvoiced), with dropouts filled and octave jumps smoothed.</summary>
    public static int[] TrackPitch(float[] x)
    {
        int frames = x.Length / Hop + 1;
        var p = new int[frames];
        for (int f = 0; f < frames; f++) p[f] = AudioFx.DetectPeriod(x, f * Hop);
        for (int f = 1; f < frames - 1; f++)
            if (p[f] == 0 && p[f - 1] > 0 && p[f + 1] > 0) p[f] = (p[f - 1] + p[f + 1]) / 2;
        // median of 3 against single-frame octave errors
        var o = (int[])p.Clone();
        for (int f = 1; f < frames - 1; f++)
            if (p[f - 1] > 0 && p[f] > 0 && p[f + 1] > 0)
                o[f] = new[] { p[f - 1], p[f], p[f + 1] }.OrderBy(v => v).ElementAt(1);
        return o;
    }

    /// <summary>The speaker's typical pitch over several lines (Hz), or 0 if nothing was voiced.</summary>
    public static double MedianHz(IEnumerable<int[]> tracks)
    {
        var hz = tracks.SelectMany(t => t).Where(v => v > 0).Select(v => (double)Synth.Rate / v).OrderBy(v => v).ToList();
        return hz.Count == 0 ? 0 : hz[hz.Count / 2];
    }

    /// <summary>Octaves (in semitones) to move a melody so it sits just above the speaking voice, where singing feels natural.</summary>
    public static int OctaveShift(double voiceHz, IEnumerable<int> melodyMidi)
    {
        var m = melodyMidi.OrderBy(v => v).ToList();
        if (voiceHz <= 0 || m.Count == 0) return 0;
        double voiceMidi = 69 + 12 * Math.Log2(voiceHz / 440);
        return 12 * (int)Math.Round((voiceMidi + 4 - m[m.Count / 2]) / 12.0);
    }

    public static double MidiHz(double midi) => 440 * Math.Pow(2, (midi - 69) / 12);

    /// <summary>Sing <paramref name="v"/> on <paramref name="notes"/> (one note per word). Strength 1 = hard autotune, 0 = speech.</summary>
    public static float[] SingLine(VoiceLine v, IReadOnlyList<Note> notes, int[]? track = null, double strength = 0.85)
    {
        var x = v.Samples;
        int n = Math.Min(notes.Count, v.Words.Count);
        if (n == 0 || x.Length < 800) return Array.Empty<float>();
        var period = track ?? TrackPitch(x);
        int PeriodAt(double i) => period[Math.Clamp((int)(i / Hop), 0, period.Length - 1)];

        // ---- time map: each word starts on its note; the voiced middle (vowel) is what gets held
        var segs = new List<(int o0, int o1, int i0, int i1, int note)>();
        var noteOut = new int[n];
        var wordHz = new double[n];
        int prevEnd = 0;
        for (int k = 0; k < n; k++)
        {
            var (_, st0, en0) = v.Words[k];
            int st = Math.Clamp(st0, 0, x.Length - 1), en = Math.Clamp(en0, st + 1, x.Length);
            int len = en - st;
            int oStart = Math.Max((int)(notes[k].Start * Synth.Rate), prevEnd);
            int want = (int)(notes[k].Length * 0.92 * Synth.Rate);
            int L = Math.Clamp(want, (int)(len * 0.8), (int)(len * 2.6) + Synth.Rate / 5);
            noteOut[k] = oStart;

            int v0 = -1, v1 = -1;
            for (int i = st; i < en; i += Hop) if (PeriodAt(i) > 0) { if (v0 < 0) v0 = i; v1 = Math.Min(en, i + Hop); }
            var hz = new List<double>();
            for (int i = st; i < en; i += Hop) if (PeriodAt(i) is > 0 and var pp) hz.Add((double)Synth.Rate / pp);
            wordHz[k] = hz.Count == 0 ? 0 : hz.OrderBy(h => h).ElementAt(hz.Count / 2);

            if (L > len && v0 >= 0 && v1 - v0 >= 2 * Hop)
            {
                int pre = v0 - st, post = en - v1, nuc = L - pre - post;
                segs.Add((oStart, oStart + pre, st, v0, k));
                segs.Add((oStart + pre, oStart + pre + nuc, v0, v1, k));
                segs.Add((oStart + pre + nuc, oStart + L, v1, en, k));
            }
            else segs.Add((oStart, oStart + L, st, en, k));
            prevEnd = oStart + L;
        }
        int outLen = prevEnd + Synth.Rate / 20;

        // ---- analysis pitch marks: one per glottal pulse, following the real waveform
        var marks = new List<int>();
        for (int i = 0; i < x.Length;)
        {
            int pp = PeriodAt(i);
            if (pp == 0) { i += Hop / 2; continue; }
            int best = i;
            for (int j = i; j < Math.Min(x.Length, i + pp); j++) if (x[j] > x[best]) best = j;
            marks.Add(best);
            int m = best;
            while (true)
            {
                int q = PeriodAt(m);
                if (q == 0) break;
                int lo = m + (int)(q * 0.85), hi = Math.Min(x.Length - 1, m + (int)(q * 1.15));
                if (lo >= x.Length) break;
                int b = lo;
                for (int j = lo; j <= hi; j++) if (x[j] > x[b]) b = j;
                marks.Add(b);
                m = b;
            }
            i = m + Math.Max(Hop / 2, PeriodAt(m) is var z && z > 0 ? z : Hop / 2);
        }
        var markArr = marks.Distinct().OrderBy(q => q).ToArray();
        int NearestMark(double ta)
        {
            int idx = Array.BinarySearch(markArr, (int)ta);
            if (idx >= 0) return markArr[idx];
            idx = ~idx;
            int a = idx > 0 ? markArr[idx - 1] : int.MinValue / 2, b = idx < markArr.Length ? markArr[idx] : int.MaxValue / 2;
            return ta - a < b - ta ? a : b;
        }

        // ---- synthesis (PSOLA along the time map)
        var y = new float[outLen + 1200];
        var wsum = new float[outLen + 1200];
        double logHz = double.NaN;
        int si = 0;
        double t = 0;
        while (t < outLen && si < segs.Count)
        {
            var s = segs[si];
            if (t >= s.o1) { si++; continue; }
            if (t < s.o0) { t = s.o0; logHz = si > 0 && segs[si - 1].o1 >= s.o0 - Hop ? logHz : double.NaN; continue; }
            double ta = s.o1 == s.o0 ? s.i0 : s.i0 + (t - s.o0) * (s.i1 - s.i0) / (double)(s.o1 - s.o0);
            int pa = PeriodAt(ta);
            int center, half, step;
            int mk = pa > 0 && markArr.Length > 0 ? NearestMark(ta) : -1;
            if (pa > 0 && mk >= 0 && Math.Abs(mk - ta) <= pa)
            {
                var note = notes[s.note];
                double natural = (double)Synth.Rate / pa, wm = wordHz[s.note] > 0 ? wordHz[s.note] : natural;
                double target = note.Hz * Math.Pow(natural / wm, 1 - strength);
                double since = (t - noteOut[s.note]) / Synth.Rate;
                if (since > 0.22)
                {
                    double depth = Math.Min(1, (since - 0.22) / 0.25) * 0.3; // semitones
                    target *= Math.Pow(2, depth / 12 * Math.Sin(2 * Math.PI * 5.4 * since));
                }
                double lt = Math.Log(Math.Clamp(target, 60, 1100));
                logHz = double.IsNaN(logHz) ? lt : logHz + (lt - logHz) * (1 - Math.Exp(-(double)pa / (0.035 * Synth.Rate)));
                center = mk; half = pa;
                step = Math.Max(20, (int)Math.Round(Synth.Rate / Math.Exp(logHz)));
            }
            else { center = (int)ta; half = 120; step = 120; }
            int oc = (int)t;
            for (int k = -half; k < half; k++)
            {
                int i = center + k, o = oc + k;
                if (i < 0 || i >= x.Length || o < 0 || o >= y.Length) continue;
                float w = (float)(0.5 + 0.5 * Math.Cos(Math.PI * k / half));
                y[o] += x[i] * w;
                wsum[o] += w;
            }
            t += step;
        }
        var outp = new float[outLen];
        for (int i = 0; i < outLen; i++) outp[i] = wsum[i] > 1f ? y[i] / wsum[i] : y[i];
        Synth.FadeEdges(outp, 0.005, 0.05);
        return outp;
    }
}
