using System.Text.Json;
using Gruby.Core.Diagnostics;
using Gruby.Core.Platform;

namespace Gruby.Core.Audio;

/// <summary>
/// Streaming MFCC front-end: 16 kHz PCM16 in, 13 cepstral coefficients + log energy out every 10 ms
/// (25 ms Hamming window, 512-point FFT, 26 mel bands 60–7600 Hz).
/// </summary>
public sealed class MfccExtractor
{
    public const int SampleRate = 16000, Win = 400, Hop = 160, Fft = 512, Mels = 26, Ceps = 13;
    private static readonly double[] Hamming = Enumerable.Range(0, Win).Select(n => 0.54 - 0.46 * Math.Cos(2 * Math.PI * n / (Win - 1))).ToArray();
    private static readonly double[][] MelBank = BuildMelBank();
    private static readonly double[,] Dct = BuildDct();
    private readonly float[] _ring = new float[Win];
    private int _filled, _sinceHop;
    private float _prev;

    /// <summary>Feed samples; invokes <paramref name="onFrame"/>(cepstra[1..12] + logEnergy) per 10 ms frame.</summary>
    public void Push(ReadOnlySpan<byte> pcm16, Action<float[], float> onFrame)
    {
        for (int i = 0; i + 1 < pcm16.Length; i += 2)
        {
            float x = (short)(pcm16[i] | (pcm16[i + 1] << 8)) / 32768f;
            float pre = x - 0.97f * _prev; _prev = x;
            Array.Copy(_ring, 1, _ring, 0, Win - 1);
            _ring[Win - 1] = pre;
            if (_filled < Win) _filled++;
            if (++_sinceHop >= Hop && _filled >= Win) { _sinceHop = 0; Frame(onFrame); }
        }
    }

    public void Reset() { Array.Clear(_ring); _filled = 0; _sinceHop = 0; _prev = 0; }

    private void Frame(Action<float[], float> onFrame)
    {
        var re = new double[Fft]; var im = new double[Fft];
        double energy = 1e-10;
        for (int n = 0; n < Win; n++) { re[n] = _ring[n] * Hamming[n]; energy += _ring[n] * _ring[n]; }
        FftInPlace(re, im);
        var power = new double[Fft / 2 + 1];
        for (int k = 0; k < power.Length; k++) power[k] = (re[k] * re[k] + im[k] * im[k]) / Fft;
        var logMel = new double[Mels];
        for (int m = 0; m < Mels; m++)
        {
            double s = 1e-10; var w = MelBank[m];
            for (int k = 0; k < w.Length; k++) s += w[k] * power[k];
            logMel[m] = Math.Log(s);
        }
        var c = new float[Ceps - 1];  // c1..c12 (c0 ~ loudness, excluded so volume doesn't matter)
        for (int i = 1; i < Ceps; i++)
        {
            double s = 0;
            for (int m = 0; m < Mels; m++) s += Dct[i, m] * logMel[m];
            c[i - 1] = (float)(s * (1 + 11 * Math.Sin(Math.PI * i / 22))); // sinusoidal lifter
        }
        onFrame(c, (float)Math.Log(energy / Win));
    }

    private static double[][] BuildMelBank()
    {
        static double Mel(double f) => 2595 * Math.Log10(1 + f / 700);
        static double Hz(double m) => 700 * (Math.Pow(10, m / 2595) - 1);
        double lo = Mel(60), hi = Mel(7600);
        var pts = Enumerable.Range(0, Mels + 2).Select(i => Hz(lo + (hi - lo) * i / (Mels + 1)) * Fft / SampleRate).ToArray();
        var bank = new double[Mels][];
        for (int m = 0; m < Mels; m++)
        {
            bank[m] = new double[Fft / 2 + 1];
            for (int k = 0; k <= Fft / 2; k++)
            {
                double l = pts[m], c = pts[m + 1], r = pts[m + 2];
                bank[m][k] = k < l || k > r ? 0 : k <= c ? (k - l) / Math.Max(1e-9, c - l) : (r - k) / Math.Max(1e-9, r - c);
            }
        }
        return bank;
    }

    private static double[,] BuildDct()
    {
        var d = new double[Ceps, Mels];
        for (int i = 0; i < Ceps; i++) for (int m = 0; m < Mels; m++) d[i, m] = Math.Cos(Math.PI * i * (m + 0.5) / Mels);
        return d;
    }

    private static void FftInPlace(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2 * Math.PI / len, wr = Math.Cos(ang), wi = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = a + len / 2;
                    double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - tr; im[b] = im[a] - ti; re[a] += tr; im[a] += ti;
                    (cr, ci) = (cr * wr - ci * wi, cr * wi + ci * wr);
                }
            }
        }
    }

    /// <summary>Whole-clip features, trimmed to the spoken part and mean-normalized.</summary>
    public static float[][] ClipFeatures(byte[] pcm16)
    {
        var ex = new MfccExtractor();
        var frames = new List<(float[] c, float e)>();
        ex.Push(pcm16, (c, e) => frames.Add((c, e)));
        if (frames.Count == 0) return Array.Empty<float[]>();
        var energies = frames.Select(f => f.e).OrderBy(e => e).ToArray();
        float floor = energies[(int)(energies.Length * 0.1)], peak = energies[^1];
        float gate = floor + (peak - floor) * 0.25f;
        int first = frames.FindIndex(f => f.e > gate), last = frames.FindLastIndex(f => f.e > gate);
        if (first < 0) return Array.Empty<float[]>();
        first = Math.Max(0, first - 3); last = Math.Min(frames.Count - 1, last + 3);
        var seg = frames.Skip(first).Take(last - first + 1).ToList();
        return Features(seg.Select(f => f.c).ToList(), seg.Select(f => f.e).ToList(), _ => true);
    }

    private const float EnergyWeight = 3f, DeltaWeight = 1f;

    /// <summary>
    /// Matching features per frame: mean-normalized cepstra (voice colour), the loudness contour relative to the
    /// speech's average (syllable rhythm, volume-independent) and cepstral deltas (how fast the sound changes).
    /// Means are taken over the frames <paramref name="isSpeech"/> selects.
    /// </summary>
    public static float[][] Features(IReadOnlyList<float[]> c, IReadOnlyList<float> e, Func<int, bool> isSpeech)
    {
        int n = c.Count;
        if (n == 0) return Array.Empty<float[]>();
        int d = c[0].Length, cnt = 0;
        var mean = new float[d]; float meanE = 0;
        for (int t = 0; t < n; t++)
        {
            if (!isSpeech(t)) continue;
            cnt++; meanE += e[t];
            for (int i = 0; i < d; i++) mean[i] += c[t][i];
        }
        if (cnt == 0) return Array.Empty<float[]>();
        for (int i = 0; i < d; i++) mean[i] /= cnt;
        meanE /= cnt;
        var o = new float[n][];
        for (int t = 0; t < n; t++)
        {
            var v = new float[d * 2 + 1];
            float[] p1 = c[Math.Max(0, t - 1)], n1 = c[Math.Min(n - 1, t + 1)], p2 = c[Math.Max(0, t - 2)], n2 = c[Math.Min(n - 1, t + 2)];
            for (int i = 0; i < d; i++)
            {
                v[i] = c[t][i] - mean[i];
                v[d + i] = DeltaWeight * ((n1[i] - p1[i]) + 2 * (n2[i] - p2[i])) / 10f;
            }
            v[d * 2] = EnergyWeight * Math.Clamp(e[t] - meanE, -6f, 3f);
            o[t] = v;
        }
        return o;
    }
}

/// <summary>Dynamic time warping over MFCC sequences.</summary>
public static class Dtw
{
    private static float Dist(float[] a, float[] b)
    {
        float s = 0;
        for (int i = 0; i < a.Length; i++) { var d = a[i] - b[i]; s += d * d; }
        return MathF.Sqrt(s);
    }

    /// <summary>Full DTW, cost normalized by path length.</summary>
    public static float Full(float[][] a, float[][] b)
    {
        int n = a.Length, m = b.Length;
        if (n == 0 || m == 0) return float.MaxValue;
        var D = new float[n, m]; var L = new int[n, m];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < m; j++)
            {
                float d = Dist(a[i], b[j]);
                if (i == 0 && j == 0) { D[i, j] = d; L[i, j] = 1; continue; }
                float best = float.MaxValue; int bl = 0;
                if (i > 0 && D[i - 1, j] < best) { best = D[i - 1, j]; bl = L[i - 1, j]; }
                if (j > 0 && D[i, j - 1] < best) { best = D[i, j - 1]; bl = L[i, j - 1]; }
                if (i > 0 && j > 0 && D[i - 1, j - 1] <= best) { best = D[i - 1, j - 1]; bl = L[i - 1, j - 1]; }
                D[i, j] = best + d; L[i, j] = bl + 1;
            }
        return D[n - 1, m - 1] / L[n - 1, m - 1];
    }

    /// <summary>
    /// Subsequence DTW: best match of <paramref name="t"/> ending at the last frame of <paramref name="x"/>, with a
    /// free start. The matched span must be 0.7–1.5× the template length (no squashing a word into a cough or
    /// stretching it over a whole sentence).
    /// </summary>
    public static float EndingAtLast(float[][] t, float[][] x)
    {
        int n = t.Length, m = x.Length;
        if (n == 0 || m < n * 0.7) return float.MaxValue;
        var D = new float[n, m]; var L = new int[n, m]; var S = new int[n, m];
        for (int j = 0; j < m; j++) { D[0, j] = Dist(t[0], x[j]); L[0, j] = 1; S[0, j] = j; }
        for (int i = 1; i < n; i++)
            for (int j = 0; j < m; j++)
            {
                float best = D[i - 1, j]; int bl = L[i - 1, j], bs = S[i - 1, j];
                if (j > 0 && D[i - 1, j - 1] <= best) { best = D[i - 1, j - 1]; bl = L[i - 1, j - 1]; bs = S[i - 1, j - 1]; }
                if (j > 0 && D[i, j - 1] < best) { best = D[i, j - 1]; bl = L[i, j - 1]; bs = S[i, j - 1]; }
                D[i, j] = best + Dist(t[i], x[j]); L[i, j] = bl + 1; S[i, j] = bs;
            }
        int span = m - S[n - 1, m - 1];
        if (span < n * 0.7 || span > n * 1.5) return float.MaxValue;
        return D[n - 1, m - 1] / L[n - 1, m - 1];
    }
}

/// <summary>
/// Gruby's own wake-word engine: learns "Hey Gruby" from 3 recordings of the user's voice and spots it in the live
/// microphone stream with subsequence DTW over MFCCs. 100% local, no OS speech components, no downloads, ~1% CPU.
/// </summary>
public sealed class TemplateWakeWordDetector : IWakeWordDetector
{
    private readonly string _dir;
    private readonly object _lock = new();
    private readonly MfccExtractor _mfcc = new();
    private readonly List<(float[] c, float e)> _buf = new();
    private List<float[][]> _templates = new();
    private Calibration _cal = new(1, 2);
    /// <summary>Recent match distances while the user was just talking (not saying the wake word): the "everyday speech" baseline.</summary>
    private readonly Queue<float> _recent = new();
    private bool _running;
    private int _sinceEval;
    private float _noise = -9;
    private int _cooldownFrames; // audio frames (10 ms) to ignore after a wake
    /// <summary>Sounds that woke Gruby by mistake (reported false wakes): a match much closer to one of these than to the
    /// user's samples is ignored. Persisted, capped, cleared on retraining.</summary>
    private List<float[][]> _negatives = new();
    private float[][]? _lastHit;
    private float _lastHitBest;
    public const int MaxNegatives = 20;
    public int NegativeCount { get { lock (_lock) return _negatives.Count; } }

    public event Action<double>? WakeWordDetected;
    /// <summary>When the own engine last heard something close to the user's "Hey Gruby" (a hit or a near miss).
    /// An OS recognizer's hit only counts if this engine heard something like it at the same moment.</summary>
    public DateTimeOffset LastNearMatch { get; internal set; } = DateTimeOffset.MinValue;
    /// <summary>Live match quality 0..1 (1 = perfect) for the training UI's test meter.</summary>
    public event Action<double>? Score;
    public bool IsAvailable { get { lock (_lock) return _templates.Count >= 2; } }
    public string? UnavailableReason => IsAvailable ? null : "Teach Gruby your voice first: Settings → Wake word → Train.";
    public double Sensitivity { get; set; } = 0.5;
    public int TemplateCount { get { lock (_lock) return _templates.Count; } }
    public const int MaxFrames = 250;

    public TemplateWakeWordDetector(string directory)
    {
        _dir = directory;
        Load();
    }

    /// <summary>
    /// How far apart the user's own samples are (<see cref="Genuine"/>) versus how close the same voice saying the
    /// same sounds in the wrong order gets (<see cref="Impostor"/>: reversed and shuffled samples). Everyday speech
    /// in the user's voice looks like the impostors, so the threshold sits between the two, close to the genuine side.
    /// </summary>
    public readonly record struct Calibration(float Genuine, float Impostor);

    public Calibration Calib { get { lock (_lock) return _cal; } }

    /// <summary>Distance a match must beat. Sensitivity 0 = strict (just above the user's own spread), 1 = eager.</summary>
    public float Threshold => ThresholdFor(Calib, Sensitivity);

    public static float ThresholdFor(Calibration c, double sensitivity)
    {
        float floor = c.Genuine * 1.1f;
        if (c.Impostor <= floor * 1.05f) return floor; // samples barely separable from impostors: stay strict
        return floor + (c.Impostor - floor) * (float)(0.14 + 0.36 * Math.Clamp(sensitivity, 0, 1));
    }

    /// <summary>Builds the calibration from the trimmed training clips' features.</summary>
    public static Calibration Calibrate(IReadOnlyList<float[][]> feats)
    {
        float genuine = 0;
        for (int i = 0; i < feats.Count; i++)
            for (int j = 0; j < feats.Count; j++)
            {
                if (i == j) continue;
                var d = Dtw.EndingAtLast(feats[i], feats[j]);
                if (d == float.MaxValue) d = Dtw.Full(feats[i], feats[j]); // very different lengths: compare whole clips
                genuine = Math.Max(genuine, d);
            }
        float impostor = float.MaxValue;
        foreach (var t in feats)
            foreach (var x in feats)
                foreach (var fake in Impostors(x))
                    impostor = Math.Min(impostor, Dtw.EndingAtLast(t, fake));
        if (impostor == float.MaxValue) impostor = genuine * 2;
        return new Calibration(Math.Max(genuine, 1e-3f), impostor);
    }

    /// <summary>Same voice, same sounds, wrong order: the clip reversed, and its quarters shuffled.</summary>
    private static IEnumerable<float[][]> Impostors(float[][] x)
    {
        yield return x.Reverse().ToArray();
        int q = x.Length / 4;
        if (q < 3) yield break;
        float[][] Part(int k) => x.Skip(k * q).Take(k == 3 ? x.Length - 3 * q : q).ToArray();
        yield return Part(2).Concat(Part(3)).Concat(Part(0)).Concat(Part(1)).ToArray();
        yield return Part(1).Concat(Part(0)).Concat(Part(3)).Concat(Part(2)).ToArray();
        yield return Part(3).Concat(Part(1)).Concat(Part(2)).Concat(Part(0)).ToArray();
    }

    /// <summary>
    /// Everyday-speech gate: once Gruby has heard some ordinary talk, a wake word must also beat almost all of it
    /// (the lowest ~1–2% of recent distances), so chatter that happens to sit under the threshold doesn't wake him.
    /// </summary>
    private bool StandsOut(float best, double sensitivity)
    {
        float[] r;
        lock (_lock) { if (_recent.Count < 60) return true; r = _recent.ToArray(); }
        Array.Sort(r);
        double q = 0.005 + 0.02 * Math.Clamp(sensitivity, 0, 1);
        return best < r[(int)(r.Length * q)];
    }

    public void Start() { lock (_lock) { _running = true; _buf.Clear(); _mfcc.Reset(); } }

    /// <summary>Clears the everyday-speech baseline (after retraining, or for tests).</summary>
    public void ResetBaseline() { lock (_lock) _recent.Clear(); }
    public void Stop() { lock (_lock) _running = false; }
    public void Dispose() => Stop();

    public void Feed(byte[] pcm16k)
    {
        List<float[][]> templates; float[][]? window = null; int speechFrom = 0;
        lock (_lock)
        {
            if (!_running || _templates.Count == 0) return;
            _mfcc.Push(pcm16k, (c, e) =>
            {
                _buf.Add((c, e));
                if (_buf.Count > MaxFrames) _buf.RemoveAt(0);
                _noise = e < _noise ? e : _noise + 0.002f * (e - _noise); // slow-rising noise floor
                _sinceEval++;
                if (_cooldownFrames > 0) _cooldownFrames--;
            });
            if (_sinceEval < 5 || _cooldownFrames > 0) return;
            _sinceEval = 0;
            int maxT = _templates.Max(t => t.Length);
            // Only evaluate right after speech: the last 300 ms must contain clearly-above-noise frames.
            if (!_buf.TakeLast(30).Any(f => f.e > _noise + 2.0f)) return;
            int take = Math.Min(_buf.Count, (int)(maxT * 1.8) + 5);
            var tail = _buf.Skip(_buf.Count - take).ToList();
            float gate = _noise + 1.0f;
            int minT = _templates.Min(t => t.Length);
            if (tail.Count(f => f.e > gate) < Math.Max(12, (int)(minT * 0.55))) return; // a click, cough or blip isn't "Hey Gruby"
            window = MfccExtractor.Features(tail.Select(f => f.c).ToList(), tail.Select(f => f.e).ToList(), t => tail[t].e > gate);
            speechFrom = tail.FindIndex(f => f.e > gate);
            templates = _templates;
        }
        var scores = templates.Select(t => Dtw.EndingAtLast(t, window)).OrderBy(v => v).ToArray();
        float best = scores[0];
        double sens = Sensitivity;
        var thr = ThresholdFor(Calib, sens);
        try { Score?.Invoke(Math.Clamp(1 - (best - thr * 0.5) / thr, 0, 1)); } catch { }
        // More than one of the user's samples must agree (a random word can resemble one recording by chance).
        bool agree = scores.Length < 2 || scores[1] < thr * 1.15f;
        if (best < thr * 1.2f) LastNearMatch = DateTimeOffset.Now;
        if (best < thr && agree && LooksLikeFalseWake(window, best))
        {
            lock (_lock) { _cooldownFrames = 120; _buf.Clear(); } // that sound again: ignore the rest of it
            return;
        }
        if (best < thr && agree && StandsOut(best, sens))
        {
            // remember just the spoken part, so a reported false wake can be recognized again later (like a template)
            lock (_lock) { _cooldownFrames = 200; _buf.Clear(); _lastHit = window[Math.Max(0, speechFrom)..]; _lastHitBest = best; }
            Log.Info("wake", $"Wake word (own engine) distance {best:0.00} < {thr:0.00}");
            WakeWordDetected?.Invoke(Math.Clamp(1 - best / (thr * 2), 0.5, 1));
            return;
        }
        if (best == float.MaxValue) return;
        lock (_lock)
        {
            _recent.Enqueue(best);
            while (_recent.Count > 600) _recent.Dequeue();
        }
        if (best < thr) Log.Debug("wake", $"Near-miss ignored: distance {best:0.00} (agree={agree}), sounds like everyday speech");
    }

    /// <summary>True when the window is clearly closer to a sound that woke Gruby by mistake than to the user's samples.</summary>
    internal bool LooksLikeFalseWake(float[][] window, float best)
    {
        List<float[][]> negs;
        lock (_lock) negs = _negatives;
        foreach (var n in negs)
        {
            var d = Dtw.EndingAtLast(n, window);
            if (d == float.MaxValue) continue;
            if (d < best * 0.85f)
            {
                Log.Debug("wake", $"Match ignored: sounds like an earlier false wake ({d:0.00} vs {best:0.00})");
                return true;
            }
        }
        return false;
    }

    public void ReportFalseWake()
    {
        float[][]? hit;
        List<float[][]> snapshot;
        lock (_lock)
        {
            hit = _lastHit; _lastHit = null;
            if (hit is null) return;
            // A near-perfect match is almost certainly the user really saying it (then going quiet): never learn that as "wrong".
            if (_lastHitBest <= _cal.Genuine * 1.1f) { Log.Debug("wake", "Not learning a false wake from a near-perfect match"); return; }
            _negatives = _negatives.Append(hit).TakeLast(MaxNegatives).ToList();
            snapshot = _negatives;
        }
        Log.Info("wake", $"Learned from a false wake ({snapshot.Count} remembered)");
        try
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, "negatives.json"), JsonSerializer.Serialize(snapshot));
        }
        catch (Exception ex) { Log.Warn("wake", "Couldn't save false-wake sample: " + ex.Message); }
    }

    /// <summary>Test hook: remember a sound as a false wake directly.</summary>
    internal void AddNegative(float[][] window) { lock (_lock) _negatives = _negatives.Append(window).TakeLast(MaxNegatives).ToList(); }

    // ------------------------------------------------------------------ training

    /// <summary>Replace the voice samples with new recordings (16 kHz PCM16). Returns a human-readable verdict.</summary>
    public (bool ok, string message) Train(IReadOnlyList<byte[]> samples)
    {
        if (samples.Count < 2) return (false, "Record at least 2 samples.");
        var feats = samples.Select(MfccExtractor.ClipFeatures).ToList();
        if (feats.Any(f => f.Length < 25)) return (false, "One recording was too short or too quiet. Say “Hey Gruby” a bit louder.");
        if (feats.Any(f => f.Length > 300)) return (false, "One recording was too long. Just say “Hey Gruby”.");
        var cal = Calibrate(feats);
        Directory.CreateDirectory(_dir);
        foreach (var f in Directory.GetFiles(_dir, "sample*.pcm")) File.Delete(f);
        try { File.Delete(Path.Combine(_dir, "negatives.json")); } catch { }
        for (int i = 0; i < samples.Count; i++) File.WriteAllBytes(Path.Combine(_dir, $"sample{i}.pcm"), samples[i]);
        File.WriteAllText(Path.Combine(_dir, "wake.json"), JsonSerializer.Serialize(new { genuine = cal.Genuine, impostor = cal.Impostor, created = DateTimeOffset.Now }));
        lock (_lock) { _templates = feats; _cal = cal; _buf.Clear(); _recent.Clear(); _negatives = new(); _lastHit = null; }
        Log.Info("wake", $"Trained own wake word: {feats.Count} samples, genuine {cal.Genuine:0.00}, impostor {cal.Impostor:0.00}");
        return cal.Impostor <= cal.Genuine * 1.15f
            ? (true, "Saved, but your recordings varied a lot, so Gruby will be strict. For best results, retrain somewhere quiet and say it the same way each time.")
            : (true, "Got it! Gruby now knows your “Hey Gruby”.");
    }

    public void Forget()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
        lock (_lock) _templates = new();
    }

    private void Load()
    {
        try
        {
            if (!Directory.Exists(_dir)) return;
            var samples = Directory.GetFiles(_dir, "sample*.pcm").OrderBy(f => f).Select(File.ReadAllBytes).ToList();
            var feats = samples.Select(MfccExtractor.ClipFeatures).Where(f => f.Length >= 25).ToList();
            var cal = feats.Count >= 2 ? Calibrate(feats) : new Calibration(1, 2); // recomputed from the samples, so older trainings get the fix too
            List<float[][]> negs = new();
            var nf = Path.Combine(_dir, "negatives.json");
            if (File.Exists(nf))
                try { negs = JsonSerializer.Deserialize<List<float[][]>>(File.ReadAllText(nf)) ?? new(); } catch { }
            lock (_lock) { _templates = feats; _cal = cal; _negatives = negs.TakeLast(MaxNegatives).ToList(); }
        }
        catch (Exception ex) { Log.Warn("wake", "Couldn't load wake samples: " + ex.Message); }
    }
}

/// <summary>
/// Runs Gruby's own engine (first) and optionally an OS engine side by side. Once the user has trained their voice,
/// the own engine decides; an OS engine can then only wake Gruby on its own with a high-confidence hit, because a
/// one-phrase OS grammar tends to map any speech onto "Hey Gruby".
/// </summary>
public sealed class CompositeWakeWordDetector : IWakeWordDetector
{
    public const double OsAloneMinConfidence = 0.85;
    private readonly IWakeWordDetector[] _all;
    public event Action<double>? WakeWordDetected;
    public CompositeWakeWordDetector(params IWakeWordDetector[] detectors)
    {
        _all = detectors;
        for (int i = 0; i < _all.Length; i++)
        {
            bool primary = i == 0;
            _all[i].WakeWordDetected += c =>
            {
                if (!primary && !AcceptOsHit(c)) return;
                WakeWordDetected?.Invoke(c);
            };
        }
    }

    /// <summary>
    /// Windows' recognizers map almost any speech onto their only phrase, often with "high" confidence. Once the user trained
    /// their voice, an OS hit only counts when Gruby's own engine heard something close to "Hey Gruby" at the same moment.
    /// Untrained, the OS recognizer's own sensitivity threshold decides.
    /// </summary>
    internal bool AcceptOsHit(double confidence)
    {
        if (_all[0] is TemplateWakeWordDetector own && own.IsAvailable)
        {
            bool corroborated = DateTimeOffset.Now - own.LastNearMatch < CorroborationWindow;
            if (!corroborated) Log.Debug("wake", $"OS recognizer hit ({confidence:0.00}) ignored: your trained voice model didn't hear “Hey Gruby”");
            return corroborated && confidence >= 0.5;
        }
        return true; // no trained voice yet: the OS recognizer (gated by its own sensitivity threshold) is all we have
    }

    public static readonly TimeSpan CorroborationWindow = TimeSpan.FromSeconds(1.5);

    public IReadOnlyList<IWakeWordDetector> Detectors => _all;
    public bool IsAvailable => _all.Any(d => d.IsAvailable);
    public string? UnavailableReason => IsAvailable ? null : string.Join(" ", _all.Select(d => d.UnavailableReason).Distinct());
    public double Sensitivity { get => _all[0].Sensitivity; set { foreach (var d in _all) d.Sensitivity = value; } }
    public void Start() { foreach (var d in _all) if (d.IsAvailable) d.Start(); }
    public void Stop() { foreach (var d in _all) d.Stop(); }
    public void Feed(byte[] pcm16k) { foreach (var d in _all) d.Feed(pcm16k); }
    public void ReportFalseWake() { foreach (var d in _all) d.ReportFalseWake(); }
    public void Dispose() { foreach (var d in _all) d.Dispose(); }
}
