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
        var seg = frames.Skip(first).Take(last - first + 1).Select(f => f.c).ToArray();
        return Normalize(seg);
    }

    public static float[][] Normalize(IReadOnlyList<float[]> seg)
    {
        int d = seg[0].Length;
        var mean = new float[d];
        foreach (var f in seg) for (int i = 0; i < d; i++) mean[i] += f[i] / seg.Count;
        return seg.Select(f => f.Select((v, i) => v - mean[i]).ToArray()).ToArray();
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
    /// free start. The matched span must be 0.6–1.7× the template length (no squashing a word into a cough).
    /// </summary>
    public static float EndingAtLast(float[][] t, float[][] x)
    {
        int n = t.Length, m = x.Length;
        if (n == 0 || m < n * 0.6) return float.MaxValue;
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
        if (span < n * 0.6 || span > n * 1.7) return float.MaxValue;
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
    private float _intra = 1;
    private bool _running;
    private int _sinceEval;
    private float _noise = -9;
    private DateTime _cooldownUntil;

    public event Action<double>? WakeWordDetected;
    /// <summary>Live match quality 0..1 (1 = perfect) for the training UI's test meter.</summary>
    public event Action<double>? Score;
    public bool IsAvailable { get { lock (_lock) return _templates.Count >= 2; } }
    public string? UnavailableReason => IsAvailable ? null : "Teach Gruby your voice first: Settings → Wake word → Train.";
    public double Sensitivity { get; set; } = 0.6;
    public int TemplateCount { get { lock (_lock) return _templates.Count; } }
    public const int MaxFrames = 250;

    public TemplateWakeWordDetector(string directory)
    {
        _dir = directory;
        Load();
    }

    /// <summary>Distance threshold: generous multiple of how much the user's own samples differ from each other.</summary>
    public float Threshold => _intra * (float)(1.25 + 0.65 * Math.Clamp(Sensitivity, 0, 1));

    public void Start() { lock (_lock) { _running = true; _buf.Clear(); _mfcc.Reset(); } }
    public void Stop() { lock (_lock) _running = false; }
    public void Dispose() => Stop();

    public void Feed(byte[] pcm16k)
    {
        List<float[][]> templates; float[][]? window = null;
        lock (_lock)
        {
            if (!_running || _templates.Count == 0) return;
            _mfcc.Push(pcm16k, (c, e) =>
            {
                _buf.Add((c, e));
                if (_buf.Count > MaxFrames) _buf.RemoveAt(0);
                _noise = e < _noise ? e : _noise + 0.002f * (e - _noise); // slow-rising noise floor
                _sinceEval++;
            });
            if (_sinceEval < 5 || DateTime.Now < _cooldownUntil) return;
            _sinceEval = 0;
            int maxT = _templates.Max(t => t.Length);
            // Only evaluate right after speech: the last 300 ms must contain clearly-above-noise frames.
            if (!_buf.TakeLast(30).Any(f => f.e > _noise + 2.0f)) return;
            int take = Math.Min(_buf.Count, (int)(maxT * 1.8) + 5);
            var tail = _buf.Skip(_buf.Count - take).ToList();
            var speech = tail.Where(f => f.e > _noise + 1.0f).Select(f => f.c).ToList();
            if (speech.Count < 10) return;
            var mean = new float[speech[0].Length];
            foreach (var s in speech) for (int i = 0; i < mean.Length; i++) mean[i] += s[i] / speech.Count;
            window = tail.Select(f => f.c.Select((v, i) => v - mean[i]).ToArray()).ToArray();
            templates = _templates;
        }
        float best = templates.Min(t => Dtw.EndingAtLast(t, window));
        var thr = Threshold;
        try { Score?.Invoke(Math.Clamp(1 - (best - thr * 0.5) / thr, 0, 1)); } catch { }
        if (best < thr)
        {
            lock (_lock) { _cooldownUntil = DateTime.Now.AddSeconds(2); _buf.Clear(); }
            Log.Info("wake", $"Wake word (own engine) distance {best:0.00} < {thr:0.00}");
            WakeWordDetected?.Invoke(Math.Clamp(1 - best / (thr * 2), 0.5, 1));
        }
    }

    // ------------------------------------------------------------------ training

    /// <summary>Replace the voice samples with new recordings (16 kHz PCM16). Returns a human-readable verdict.</summary>
    public (bool ok, string message) Train(IReadOnlyList<byte[]> samples)
    {
        if (samples.Count < 2) return (false, "Record at least 2 samples.");
        var feats = samples.Select(MfccExtractor.ClipFeatures).ToList();
        if (feats.Any(f => f.Length < 25)) return (false, "One recording was too short or too quiet. Say “Hey Gruby” a bit louder.");
        if (feats.Any(f => f.Length > 300)) return (false, "One recording was too long. Just say “Hey Gruby”.");
        var pair = new List<float>();
        for (int i = 0; i < feats.Count; i++) for (int j = i + 1; j < feats.Count; j++) pair.Add(Dtw.Full(feats[i], feats[j]));
        float intra = pair.Count == 0 ? 10 : pair.Average();
        Directory.CreateDirectory(_dir);
        foreach (var f in Directory.GetFiles(_dir, "sample*.pcm")) File.Delete(f);
        for (int i = 0; i < samples.Count; i++) File.WriteAllBytes(Path.Combine(_dir, $"sample{i}.pcm"), samples[i]);
        File.WriteAllText(Path.Combine(_dir, "wake.json"), JsonSerializer.Serialize(new { intra, created = DateTimeOffset.Now }));
        lock (_lock) { _templates = feats; _intra = intra; _buf.Clear(); }
        Log.Info("wake", $"Trained own wake word: {feats.Count} samples, intra-distance {intra:0.00}");
        return (true, "Got it! Gruby now knows your “Hey Gruby”.");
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
            float intra = 10;
            var meta = Path.Combine(_dir, "wake.json");
            if (File.Exists(meta)) intra = JsonDocument.Parse(File.ReadAllText(meta)).RootElement.GetProperty("intra").GetSingle();
            lock (_lock) { _templates = feats; _intra = intra; }
        }
        catch (Exception ex) { Log.Warn("wake", "Couldn't load wake samples: " + ex.Message); }
    }
}

/// <summary>Runs Gruby's own engine and (optionally) an OS engine side by side; either can wake Gruby.</summary>
public sealed class CompositeWakeWordDetector : IWakeWordDetector
{
    private readonly IWakeWordDetector[] _all;
    public event Action<double>? WakeWordDetected;
    public CompositeWakeWordDetector(params IWakeWordDetector[] detectors)
    {
        _all = detectors;
        foreach (var d in _all) d.WakeWordDetected += c => WakeWordDetected?.Invoke(c);
    }
    public IReadOnlyList<IWakeWordDetector> Detectors => _all;
    public bool IsAvailable => _all.Any(d => d.IsAvailable);
    public string? UnavailableReason => IsAvailable ? null : string.Join(" ", _all.Select(d => d.UnavailableReason).Distinct());
    public double Sensitivity { get => _all[0].Sensitivity; set { foreach (var d in _all) d.Sensitivity = value; } }
    public void Start() { foreach (var d in _all) if (d.IsAvailable) d.Start(); }
    public void Stop() { foreach (var d in _all) d.Stop(); }
    public void Feed(byte[] pcm16k) { foreach (var d in _all) d.Feed(pcm16k); }
    public void Dispose() { foreach (var d in _all) d.Dispose(); }
}
