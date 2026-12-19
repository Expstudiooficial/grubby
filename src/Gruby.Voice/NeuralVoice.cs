using System.Formats.Tar;
using System.Text.RegularExpressions;
using Gruby.Core.Diagnostics;
using Gruby.Core.Platform;
using ICSharpCode.SharpZipLib.BZip2;
using SherpaOnnx;

namespace Gruby.Voice;

/// <summary>One downloadable voice pack (a sherpa-onnx release archive) and how to load it.</summary>
public sealed record VoicePack(string Name, string Url, long Bytes, string Kind, string ModelFile, string[] Lexicons, string Note)
{
    /// <summary>Kokoro v1.0 int8 (Apache-2.0): 54 voices, English + Chinese. Checked 2026-12-18: 132,353,410 bytes.</summary>
    public static readonly VoicePack Kokoro = new("kokoro-int8-multi-lang-v1_0",
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/kokoro-int8-multi-lang-v1_0.tar.bz2", 132_353_410,
        "kokoro", "model.int8.onnx", new[] { "lexicon-us-en.txt", "lexicon-zh.txt" }, "English (54 voices)");

    /// <summary>Piper "lili" Slovak voice (dataset CC0). Checked 2026-12-18: 67,183,092 bytes.</summary>
    public static readonly VoicePack Slovak = new("vits-piper-sk_SK-lili-medium",
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/vits-piper-sk_SK-lili-medium.tar.bz2", 67_183_092,
        "vits", "sk_SK-lili-medium.onnx", Array.Empty<string>(), "Slovak");
}

/// <summary>
/// Gruby's offline neural voice (no quota, no internet once installed). Kokoro speaks English; a Piper voice speaks
/// Slovak/Czech text. Voice packs download once into the app's folder (shown as a notice) and load on first use.
/// Output is 24 kHz mono 16-bit PCM like Gemini's voice.
/// </summary>
public sealed class SherpaNeuralVoice : INeuralVoice, IDisposable
{
    private readonly string _dir;
    private readonly HttpClient _http;
    private readonly Func<int> _speaker;
    private readonly Func<float> _speed;
    private readonly Action<string>? _notice;
    private readonly object _lock = new();
    private readonly Dictionary<string, OfflineTts> _loaded = new();
    private readonly Dictionary<string, Task<bool>> _installing = new();
    private readonly Dictionary<string, DateTime> _failedUntil = new();
    private readonly Func<bool> _autoInstall;

    /// <param name="speaker">Kokoro speaker id (18 = am_puck, 16 = am_michael, 11 = am_adam, 3 = af_heart…).</param>
    public SherpaNeuralVoice(string voicesDir, HttpClient http, Func<int> speaker, Func<float> speed, Action<string>? notice = null, Func<bool>? autoInstall = null)
    {
        _autoInstall = autoInstall ?? (() => true);
        _dir = voicesDir;
        _http = http;
        _speaker = speaker;
        _speed = speed;
        _notice = notice;
    }

    public bool IsReady => Installed(VoicePack.Kokoro);

    public bool Installed(VoicePack p) => File.Exists(Path.Combine(_dir, p.Name, p.ModelFile)) && File.Exists(Path.Combine(_dir, p.Name, "tokens.txt"));

    /// <summary>Text that should be read by the Slovak voice (Slovak/Czech letters in it).</summary>
    internal static bool LooksSlovak(string text) => Gruby.Core.Persona.Lang.LooksSlovak(text);

    private VoicePack? _lastPack;
    private DateTime _lastPackAt;

    /// <summary>Slovak text → Piper sk_SK, else Kokoro. A short bit with no clue either way ("OK!", "Spotify.") keeps the
    /// voice of the sentence before it, so one answer never jumps between two voices.</summary>
    internal VoicePack PackFor(string text)
    {
        if (LooksSlovak(text)) return VoicePack.Slovak;
        bool shortAndNeutral = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 3;
        if (shortAndNeutral && _lastPack is { } last && DateTime.UtcNow - _lastPackAt < TimeSpan.FromSeconds(30)) return last;
        return VoicePack.Kokoro;
    }

    public async Task<byte[]?> SpeakAsync(string text, CancellationToken ct)
    {
        var pack = PackFor(text);
        _lastPack = pack; _lastPackAt = DateTime.UtcNow;
        if (!Installed(pack))
        {
            if (_autoInstall()) _ = InstallAsync(pack, CancellationToken.None); // in the background; another voice speaks meanwhile
            return null;
        }
        return await Task.Run(() => Synthesize(pack, text), ct).ConfigureAwait(false);
    }

    internal byte[]? Synthesize(VoicePack pack, string text)
    {
        lock (_lock) // one generation at a time (and the engine isn't thread-safe)
        {
            var tts = Load(pack);
            int sid = pack.Kind == "kokoro" ? Math.Clamp(_speaker(), 0, Math.Max(0, tts.NumSpeakers - 1)) : 0;
            var audio = tts.Generate(text, Math.Clamp(_speed(), 0.6f, 1.6f), sid);
            try
            {
                var samples = audio.Samples;
                if (samples is null || samples.Length == 0) return null;
                if (audio.SampleRate != 24000) samples = Resample(samples, audio.SampleRate, 24000);
                // Kokoro int8 output carries a drifting DC offset (measured ~4% of full scale): it pops where chunks join
                Gruby.Core.Audio.Pcm.CleanSpeech(samples, 24000);
                return Gruby.Core.Audio.Pcm.FloatToPcm16(samples);
            }
            finally { audio.Dispose(); }
        }
    }

    private OfflineTts Load(VoicePack pack)
    {
        if (_loaded.TryGetValue(pack.Name, out var t)) return t;
        var root = Path.Combine(_dir, pack.Name);
        var config = new OfflineTtsConfig();
        config.Model.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        config.Model.Provider = "cpu";
        config.Model.Debug = 0;
        config.MaxNumSentences = 1;
        if (pack.Kind == "kokoro")
        {
            config.Model.Kokoro.Model = Path.Combine(root, pack.ModelFile);
            config.Model.Kokoro.Voices = Path.Combine(root, "voices.bin");
            config.Model.Kokoro.Tokens = Path.Combine(root, "tokens.txt");
            config.Model.Kokoro.DataDir = Path.Combine(root, "espeak-ng-data");
            config.Model.Kokoro.Lexicon = string.Join(",", pack.Lexicons.Select(l => Path.Combine(root, l)).Where(File.Exists));
            config.Model.Kokoro.LengthScale = 1.0f;
        }
        else
        {
            config.Model.Vits.Model = Path.Combine(root, pack.ModelFile);
            config.Model.Vits.Tokens = Path.Combine(root, "tokens.txt");
            config.Model.Vits.DataDir = Path.Combine(root, "espeak-ng-data");
            config.Model.Vits.NoiseScale = 0.667f;
            config.Model.Vits.NoiseScaleW = 0.8f;
            config.Model.Vits.LengthScale = 1.0f;
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        t = new OfflineTts(config);
        Log.Info("voice", $"Loaded {pack.Name} ({t.NumSpeakers} voices, {t.SampleRate} Hz) in {sw.ElapsedMilliseconds} ms");
        _loaded[pack.Name] = t;
        return t;
    }

    /// <summary>Download and unpack a voice pack once (safe to call repeatedly; one download at a time per pack).</summary>
    public Task<bool> InstallAsync(VoicePack pack, CancellationToken ct)
    {
        lock (_installing)
        {
            if (Installed(pack)) return Task.FromResult(true);
            if (_installing.TryGetValue(pack.Name, out var running)) return running;
            // After a failed download, wait before trying again (no download loop on every sentence).
            if (_failedUntil.TryGetValue(pack.Name, out var until) && DateTime.UtcNow < until) return Task.FromResult(false);
            var task = Task.Run(() => DownloadAndUnpackAsync(pack, ct));
            _installing[pack.Name] = task;
            _ = task.ContinueWith(t =>
            {
                lock (_installing)
                {
                    _installing.Remove(pack.Name);
                    if (t.IsCompletedSuccessfully && t.Result) _failedUntil.Remove(pack.Name);
                    else _failedUntil[pack.Name] = DateTime.UtcNow.AddMinutes(15);
                }
            }, TaskScheduler.Default);
            return task;
        }
    }

    private async Task<bool> DownloadAndUnpackAsync(VoicePack pack, CancellationToken ct)
    {
        var temp = Path.Combine(_dir, pack.Name + ".partial");
        var archive = Path.Combine(_dir, pack.Name + ".tar.bz2");
        try
        {
            Directory.CreateDirectory(_dir);
            _notice?.Invoke($"🔊 Downloading Gruby's offline {pack.Note} voice ({pack.Bytes / 1_000_000} MB, once)…");
            using (var resp = await _http.GetAsync(pack.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dst = File.Create(archive);
                await src.CopyToAsync(dst, ct).ConfigureAwait(false);
            }
            if (new FileInfo(archive).Length != pack.Bytes)
                Log.Warn("voice", $"{pack.Name}: size {new FileInfo(archive).Length} differs from the expected {pack.Bytes} (the release may have been updated)");
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            Directory.CreateDirectory(temp);
            Unpack(archive, temp);
            var unpacked = Path.Combine(temp, pack.Name);
            if (!File.Exists(Path.Combine(unpacked, pack.ModelFile))) throw new InvalidDataException("The voice pack didn't contain " + pack.ModelFile);
            var final = Path.Combine(_dir, pack.Name);
            if (Directory.Exists(final)) Directory.Delete(final, recursive: true);
            Directory.Move(unpacked, final);
            _notice?.Invoke($"🔊 Offline {pack.Note} voice installed.");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("voice", $"Installing {pack.Name} failed: {ex.Message}");
            _notice?.Invoke($"Couldn't download the offline voice ({ex.Message}). The Windows voice fills in.");
            return false;
        }
        finally
        {
            try { if (File.Exists(archive)) File.Delete(archive); } catch { }
            try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    /// <summary>.tar.bz2 → folder, refusing entries that would land outside it.</summary>
    internal static void Unpack(string archive, string into)
    {
        var root = Path.GetFullPath(into) + Path.DirectorySeparatorChar;
        using var file = File.OpenRead(archive);
        using var bz = new BZip2InputStream(file);
        using var tar = new TarReader(bz);
        while (tar.GetNextEntry() is { } e)
        {
            var target = Path.GetFullPath(Path.Combine(into, e.Name));
            if (!target.StartsWith(root, StringComparison.Ordinal)) throw new InvalidDataException("Unsafe path in voice pack: " + e.Name);
            switch (e.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(target);
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile:
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    e.ExtractToFile(target, overwrite: true);
                    break;
                // links and anything else: skipped
            }
        }
    }

    internal static float[] Resample(float[] x, int from, int to)
    {
        if (from == to || x.Length == 0) return x;
        int n = (int)((long)x.Length * to / from);
        var y = new float[n];
        double step = (double)from / to;
        for (int i = 0; i < n; i++)
        {
            double p = i * step;
            int k = (int)p;
            double f = p - k;
            y[i] = (float)(k + 1 < x.Length ? x[k] * (1 - f) + x[k + 1] * f : x[Math.Min(k, x.Length - 1)]);
        }
        return y;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var t in _loaded.Values) t.Dispose();
            _loaded.Clear();
        }
    }
}
