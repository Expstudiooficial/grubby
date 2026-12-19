using Gruby.Core.Diagnostics;
using Gruby.Core.Platform;
using SherpaOnnx;

namespace Gruby.Voice;

/// <summary>
/// On-device speech recognition for Gruby's instant commands: Whisper tiny (int8) through sherpa-onnx, English.
/// Measured in the dev sandbox (2 CPU threads): 110-260 ms for a 1-2 s command, about 1.2 s to load. The model
/// (sherpa-onnx release "sherpa-onnx-whisper-tiny", 116,204,861 bytes, checked 2026-12-19) downloads once into the
/// app's folder with a notice; only the int8 files are kept (about 100 MB).
/// </summary>
public sealed class SherpaLocalAsr : ILocalSpeechRecognizer, IDisposable
{
    public const string ModelName = "sherpa-onnx-whisper-tiny";
    public const string Url = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-whisper-tiny.tar.bz2";
    public const long Bytes = 116_204_861;
    private const string Encoder = "tiny-encoder.int8.onnx", Decoder = "tiny-decoder.int8.onnx", Tokens = "tiny-tokens.txt";

    private readonly string _dir;
    private readonly HttpClient _http;
    private readonly Action<string>? _notice;
    private readonly Func<bool> _autoInstall;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _decode = new(1, 1);
    private OfflineRecognizer? _recognizer;
    private Task? _preparing;
    private DateTime _retryAfter = DateTime.MinValue;

    public SherpaLocalAsr(string modelsDir, HttpClient http, Action<string>? notice = null, Func<bool>? autoInstall = null)
    {
        _dir = modelsDir;
        _http = http;
        _notice = notice;
        _autoInstall = autoInstall ?? (() => true);
    }

    private string ModelDir => Path.Combine(_dir, ModelName);
    public bool Installed => new[] { Encoder, Decoder, Tokens }.All(f => File.Exists(Path.Combine(ModelDir, f)));
    public bool IsReady => _recognizer is not null;

    public void Prepare()
    {
        lock (_lock)
        {
            if (_recognizer is not null || _preparing is { IsCompleted: false } || DateTime.UtcNow < _retryAfter) return;
            if (!Installed && !_autoInstall()) return;
            _preparing = Task.Run(PrepareAsync);
        }
    }

    private async Task PrepareAsync()
    {
        try
        {
            if (!Installed && !await DownloadAsync().ConfigureAwait(false)) { _retryAfter = DateTime.UtcNow.AddMinutes(15); return; }
            var r = Load(ModelDir);
            lock (_lock) _recognizer = r;
            Log.Info("fast", "Local speech recognizer loaded");
        }
        catch (Exception ex)
        {
            _retryAfter = DateTime.UtcNow.AddMinutes(15);
            Log.Warn("fast", "Local speech recognizer couldn't load: " + ex.Message);
        }
    }

    internal static OfflineRecognizer Load(string modelDir, int threads = 2)
    {
        var c = new OfflineRecognizerConfig();
        c.FeatConfig.SampleRate = 16000;
        c.FeatConfig.FeatureDim = 80;
        c.ModelConfig.Whisper.Encoder = Path.Combine(modelDir, Encoder);
        c.ModelConfig.Whisper.Decoder = Path.Combine(modelDir, Decoder);
        c.ModelConfig.Whisper.Language = "en";
        c.ModelConfig.Whisper.Task = "transcribe";
        c.ModelConfig.Whisper.TailPaddings = -1;
        c.ModelConfig.Tokens = Path.Combine(modelDir, Tokens);
        c.ModelConfig.NumThreads = threads;
        c.ModelConfig.Provider = "cpu";
        c.DecodingMethod = "greedy_search";
        return new OfflineRecognizer(c);
    }

    public async Task<string?> RecognizeAsync(byte[] pcm16k, CancellationToken ct)
    {
        var r = _recognizer;
        if (r is null || pcm16k.Length < 2) return null;
        var samples = new float[pcm16k.Length / 2];
        for (int i = 0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(pcm16k, i * 2) / 32768f;
        await _decode.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                using var s = r.CreateStream();
                s.AcceptWaveform(16000, samples);
                r.Decode(s);
                return s.Result.Text?.Trim();
            }, ct).ConfigureAwait(false);
        }
        finally { _decode.Release(); }
    }

    private async Task<bool> DownloadAsync()
    {
        var archive = Path.Combine(_dir, ModelName + ".tar.bz2");
        var temp = Path.Combine(_dir, ModelName + ".partial");
        try
        {
            Directory.CreateDirectory(_dir);
            _notice?.Invoke($"⚡ Downloading Gruby's instant-command listener ({Bytes / 1_000_000} MB, once)…");
            using (var resp = await _http.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                await using var dst = File.Create(archive);
                await src.CopyToAsync(dst).ConfigureAwait(false);
            }
            if (new FileInfo(archive).Length != Bytes)
                Log.Warn("fast", $"{ModelName}: size {new FileInfo(archive).Length} differs from the expected {Bytes} (the release may have been updated)");
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            Directory.CreateDirectory(temp);
            SherpaNeuralVoice.Unpack(archive, temp);
            var unpacked = Path.Combine(temp, ModelName);
            foreach (var f in new[] { Encoder, Decoder, Tokens })
                if (!File.Exists(Path.Combine(unpacked, f))) throw new InvalidDataException("The model archive didn't contain " + f);
            // Keep only what's used (the full-precision copies and test clips are another ~150 MB).
            foreach (var f in Directory.GetFiles(unpacked))
                if (Path.GetFileName(f) is not (Encoder or Decoder or Tokens)) File.Delete(f);
            if (Directory.Exists(Path.Combine(unpacked, "test_wavs"))) Directory.Delete(Path.Combine(unpacked, "test_wavs"), recursive: true);
            if (Directory.Exists(ModelDir)) Directory.Delete(ModelDir, recursive: true);
            Directory.Move(unpacked, ModelDir);
            _notice?.Invoke("⚡ Instant commands ready: \"open Spotify\", \"next song\", \"volume up\", \"stop\" now happen right away.");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("fast", $"Downloading {ModelName} failed: {ex.Message}");
            _notice?.Invoke($"Couldn't download the instant-command listener ({ex.Message}). Commands still work, just through the cloud.");
            return false;
        }
        finally
        {
            try { if (File.Exists(archive)) File.Delete(archive); } catch { }
            try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    public void Dispose()
    {
        lock (_lock) { _recognizer?.Dispose(); _recognizer = null; }
    }
}
