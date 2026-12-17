namespace Gruby.Core.Audio;

/// <summary>
/// Cuts one recorded read-through of the lyrics (Gruby reading them, a pause between lines) into lines and words, so the
/// song maker can autotune each word onto its note. Pauses split the lines; the quietest dips inside a line split the words.
/// </summary>
public static class VoiceTake
{
    private const int Frame = Synth.Rate / 100; // 10 ms

    /// <summary>Map each lyric line (words joined by spaces, as SongMaker asks for it) to its slice of the take.</summary>
    public static Dictionary<string, VoiceLine> Split(float[] take, IReadOnlyList<IReadOnlyList<string>> lines)
    {
        var result = new Dictionary<string, VoiceLine>(StringComparer.OrdinalIgnoreCase);
        lines = lines.Where(l => l.Count > 0).ToList();
        if (lines.Count == 0 || take.Length < Frame * 10) return result;

        var env = Envelope(take);
        double peak = env.Max();
        if (peak < 1e-4) return result;
        double gate = Math.Max(peak * 0.08, Percentile(env, 0.2) * 2.5);

        // trim the silence around the whole take
        int first = Array.FindIndex(env, e => e > gate), last = Array.FindLastIndex(env, e => e > gate);
        if (first < 0 || last <= first) return result;

        // pauses: runs of quiet frames, longest first
        var pauses = new List<(int start, int end)>();
        for (int i = first; i <= last; i++)
        {
            if (env[i] > gate) continue;
            int j = i;
            while (j <= last && env[j] <= gate) j++;
            pauses.Add((i, j));
            i = j;
        }

        // line cuts at the longest pauses (at least 150 ms); else split by word count
        var lineCuts = pauses.Where(g => g.end - g.start >= 15).OrderByDescending(g => g.end - g.start).Take(lines.Count - 1)
            .OrderBy(g => g.start).ToList();
        var bounds = new List<(int s, int e)>();
        if (lineCuts.Count == lines.Count - 1)
        {
            int s = first;
            foreach (var c in lineCuts) { bounds.Add((s, c.start)); s = c.end; }
            bounds.Add((s, last + 1));
        }
        else bounds = Proportional(first, last + 1, lines.Select(l => (double)l.Sum(w => w.Length + 1)).ToList());

        for (int li = 0; li < lines.Count; li++)
        {
            var words = lines[li];
            var (ls, le) = bounds[li];
            if (le - ls < 3) continue;
            var cuts = WordCuts(env, ls, le, words, gate);
            var spans = new List<(string, int, int)>();
            int a = ls;
            for (int k = 0; k < words.Count; k++)
            {
                int b = k < cuts.Count ? cuts[k] : le;
                spans.Add((words[k], (a - ls) * Frame, Math.Max(a + 1, b) * Frame - ls * Frame));
                a = b;
            }
            int from = ls * Frame, to = Math.Min(take.Length, le * Frame);
            result[string.Join(" ", words)] = new VoiceLine(take[from..to], spans);
        }
        return result;
    }

    /// <summary>Where to cut a line into its words: the quietest dips, spaced out, biased toward where each word should start.</summary>
    private static List<int> WordCuts(double[] env, int s, int e, IReadOnlyList<string> words, double gate)
    {
        int n = words.Count;
        if (n <= 1) return new();
        // expected cut positions from word lengths (syllables say more than letters, but letters are close enough)
        double total = words.Sum(w => Math.Max(2, w.Length));
        var expected = new List<double>();
        double acc = 0;
        for (int k = 0; k < n - 1; k++) { acc += Math.Max(2, words[k].Length); expected.Add(s + (e - s) * acc / total); }

        // candidate dips: local minima of the smoothed envelope
        var smooth = new double[e - s];
        for (int i = s; i < e; i++)
        {
            double sum = 0; int c = 0;
            for (int j = Math.Max(s, i - 2); j <= Math.Min(e - 1, i + 2); j++) { sum += env[j]; c++; }
            smooth[i - s] = sum / c;
        }
        double lineMax = Math.Max(1e-9, smooth.Max());
        int len = e - s, minWord = Math.Max(4, Math.Min(len / (n * 3), 8)); // a word is at least ~40-80 ms
        if (len < minWord * n) return expected.Select(x => (int)x).ToList();

        // best set of cuts (dynamic programming): quiet dips win, drifting far from where a word "should" end costs a little
        double Cost(int k, int i) => smooth[i] / lineMax - (smooth[i] <= gate ? 0.5 : 0) + 0.25 * Math.Abs(s + i - expected[k]) / (len / (double)n);
        var f = new double[n - 1, len];
        var from = new int[n - 1, len];
        for (int k = 0; k < n - 1; k++)
        {
            double best = double.MaxValue; int arg = -1;
            for (int i = 0; i < len; i++)
            {
                f[k, i] = double.MaxValue;
                int lo = minWord * (k + 1), hi = len - minWord * (n - 1 - k);
                if (k > 0)
                {
                    int j = i - minWord; // best previous cut at least one word earlier
                    if (j >= 0 && f[k - 1, j] < best) { best = f[k - 1, j]; arg = j; }
                }
                if (i < lo || i > hi) continue;
                if (k == 0) f[k, i] = Cost(k, i);
                else if (arg >= 0) { f[k, i] = best + Cost(k, i); from[k, i] = arg; }
            }
        }
        int end = -1; double bestEnd = double.MaxValue;
        for (int i = 0; i < len; i++) if (f[n - 2, i] < bestEnd) { bestEnd = f[n - 2, i]; end = i; }
        if (end < 0) return expected.Select(x => (int)x).ToList();
        var cuts = new int[n - 1];
        for (int k = n - 2; k >= 0; k--) { cuts[k] = s + end; if (k > 0) end = from[k, end]; }
        return cuts.ToList();
    }

    private static List<(int, int)> Proportional(int s, int e, List<double> weights)
    {
        double total = weights.Sum(), acc = 0;
        var r = new List<(int, int)>();
        int a = s;
        foreach (var w in weights)
        {
            acc += w;
            int b = s + (int)Math.Round((e - s) * acc / total);
            r.Add((a, b));
            a = b;
        }
        return r;
    }

    /// <summary>RMS per 10 ms frame.</summary>
    internal static double[] Envelope(float[] x)
    {
        var env = new double[x.Length / Frame];
        for (int f = 0; f < env.Length; f++)
        {
            double sum = 0;
            for (int i = f * Frame; i < (f + 1) * Frame; i++) sum += x[i] * x[i];
            env[f] = Math.Sqrt(sum / Frame);
        }
        return env;
    }

    private static double Percentile(double[] v, double q)
    {
        var s = v.OrderBy(x => x).ToArray();
        return s[(int)Math.Clamp(q * (s.Length - 1), 0, s.Length - 1)];
    }

    /// <summary>PCM16 chunks back to floats.</summary>
    public static float[] FromPcm16(IEnumerable<byte[]> chunks)
    {
        var list = chunks.ToList();
        var o = new float[list.Sum(c => c.Length / 2)];
        int k = 0;
        foreach (var c in list)
            for (int i = 0; i + 1 < c.Length; i += 2) o[k++] = BitConverter.ToInt16(c, i) / 32768f;
        return o;
    }
}
