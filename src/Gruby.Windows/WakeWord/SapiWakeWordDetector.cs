using System.Collections.Concurrent;
using System.Globalization;
using System.Speech.AudioFormat;
using System.Speech.Recognition;
using Gruby.Core.Diagnostics;
using Gruby.Core.Platform;

namespace Gruby.Windows.WakeWord;

/// <summary>
/// Local "Hey Gruby" detection with the Windows speech recognizer (System.Speech / SAPI), fed from Gruby's
/// own microphone stream. Nothing is sent to the network. A decoy grammar of common words and other
/// assistants' wake phrases absorbs ordinary speech to reduce false activations; the configured sensitivity
/// maps to the confidence threshold.
/// </summary>
public sealed class SapiWakeWordDetector : IWakeWordDetector
{
    public static readonly string[] WakePhrases = { "hey gruby", "hey grubby", "hey groobie", "hi gruby", "okay gruby", "yo gruby", "gruby", "grubby",
        "hey rubby", "hey grooby", "hey gravy", "hey rugby", "hey groupie", "hey grub", "a gruby", "hey grumpy" };

    private static readonly string[] Decoys =
    {
        "hey google", "okay google", "hey siri", "alexa", "hey cortana", "hey bobby", "hey baby",
        "hey you", "hey guys", "hello", "hi there", "grab it",
        "the", "a", "and", "is", "it", "to", "of", "in", "that", "you", "for", "on", "with", "this", "what", "yes", "no", "okay",
        "right", "so", "well", "like", "just", "now", "then", "there", "here", "good", "great", "thanks", "please", "sorry",
        "one", "two", "three", "time", "today", "tomorrow", "work", "game", "play", "stop", "go", "come", "look", "think", "know",
        "want", "need", "make", "get", "see", "say", "tell", "take", "give", "find", "call", "turn", "open", "close", "music",
    };

    private readonly RecognizerInfo? _recognizer;
    private SpeechRecognitionEngine? _engine;
    private BlockingAudioStream? _stream;
    private DateTimeOffset _lastFire = DateTimeOffset.MinValue;
    private readonly object _lock = new();

    public event Action<double>? WakeWordDetected;
    public bool IsAvailable => _recognizer is not null;
    public string? UnavailableReason { get; }
    public double Sensitivity { get; set; } = 0.55;
    public bool IsRunning => _engine is not null;

    /// <summary>
    /// Confidence needed for a match: 0.85 at sensitivity 0, 0.50 at sensitivity 1. A one-phrase grammar maps almost any
    /// speech onto "Hey Gruby" with low confidence, so low-confidence results must not count.
    /// </summary>
    public static double Threshold(double sensitivity) => 0.85 - 0.35 * Math.Clamp(sensitivity, 0, 1);

    public SapiWakeWordDetector()
    {
        try
        {
            var all = SpeechRecognitionEngine.InstalledRecognizers();
            _recognizer = all.FirstOrDefault(r => r.Culture.Name == "en-US")
                ?? all.FirstOrDefault(r => r.Culture.TwoLetterISOLanguageName == "en")
                ?? all.FirstOrDefault();
            if (_recognizer is null) UnavailableReason = "No Windows speech recognizer is installed (Settings → Time & language → Speech).";
        }
        catch (Exception ex) { UnavailableReason = "Windows speech recognition unavailable: " + ex.Message; }
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_engine is not null || _recognizer is null) return;
            try
            {
                _stream = new BlockingAudioStream();
                var engine = new SpeechRecognitionEngine(_recognizer);
                var culture = _recognizer.Culture;
                var wake = new Grammar(new GrammarBuilder(new Choices(WakePhrases)) { Culture = culture }) { Name = "wake", Priority = 10 };
                var decoy = new Grammar(new GrammarBuilder(new Choices(Decoys)) { Culture = culture }) { Name = "decoy", Priority = 0 };
                engine.LoadGrammar(wake);
                engine.LoadGrammar(decoy);
                engine.SetInputToAudioStream(_stream, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
                engine.EndSilenceTimeout = TimeSpan.FromMilliseconds(250);
                engine.EndSilenceTimeoutAmbiguous = TimeSpan.FromMilliseconds(400);
                engine.SpeechRecognized += OnRecognized;
                engine.RecognizeAsync(RecognizeMode.Multiple);
                _engine = engine;
                Log.Info("wake", $"Wake word listening locally ({_recognizer.Culture.Name}, threshold {Threshold(Sensitivity):0.00})");
            }
            catch (Exception ex)
            {
                Log.Error("wake", "Wake word engine failed to start", ex);
                _engine = null;
            }
        }
    }

    private void OnRecognized(object? sender, SpeechRecognizedEventArgs e)
    {
        if (e.Result.Grammar?.Name != "wake") return;
        var conf = e.Result.Confidence;
        Log.Debug("wake", $"Heard '{e.Result.Text}' conf={conf:0.00}");
        if (conf < Threshold(Sensitivity)) return;
        var now = DateTimeOffset.Now;
        if (now - _lastFire < TimeSpan.FromSeconds(2)) return;
        _lastFire = now;
        ThreadPool.QueueUserWorkItem(_ => WakeWordDetected?.Invoke(conf));
    }

    public void Feed(byte[] pcm16k) => _stream?.Write(pcm16k);

    public void Stop()
    {
        lock (_lock)
        {
            var e = _engine;
            _engine = null;
            var s = _stream;
            _stream = null;
            s?.Close();
            if (e is null) return;
            try { e.RecognizeAsyncCancel(); } catch { }
            try { e.Dispose(); } catch { }
        }
    }

    public void Dispose() => Stop();

    /// <summary>Non-seekable stream that blocks reads until audio arrives (SAPI pulls from it on its own thread).</summary>
    private sealed class BlockingAudioStream : Stream
    {
        private readonly BlockingCollection<byte[]> _queue = new(boundedCapacity: 500);
        private byte[]? _current;
        private int _pos;
        private volatile bool _closed;

        public void Write(byte[] data)
        {
            if (_closed) return;
            _queue.TryAdd(data); // drop when SAPI falls behind instead of blocking the audio thread
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int written = 0;
            while (written < count)
            {
                if (_current is null || _pos >= _current.Length)
                {
                    if (_closed) break;
                    try
                    {
                        if (!_queue.TryTake(out _current, written == 0 ? 1000 : 0)) { if (written > 0) break; if (_closed) break; continue; }
                    }
                    catch (ObjectDisposedException) { break; }
                    catch (InvalidOperationException) { break; }
                    _pos = 0;
                }
                var n = Math.Min(count - written, _current!.Length - _pos);
                Buffer.BlockCopy(_current, _pos, buffer, offset + written, n);
                _pos += n;
                written += n;
            }
            return written;
        }

        public override void Close()
        {
            _closed = true;
            try { _queue.CompleteAdding(); } catch { }
            base.Close();
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
