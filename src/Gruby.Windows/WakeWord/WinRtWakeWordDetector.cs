using Gruby.Core.Diagnostics;
using Gruby.Core.Platform;
using Windows.Globalization;
using Windows.Media.SpeechRecognition;

namespace Gruby.Windows.WakeWord;

/// <summary>
/// Wake word via Windows' modern on-device speech engine (Windows.Media.SpeechRecognition), which uses the
/// "Language.Speech" language capability. Fully local with a list constraint. Listens to the default microphone itself.
/// </summary>
public sealed class WinRtWakeWordDetector : IWakeWordDetector
{
    private SpeechRecognizer? _rec;
    private bool _running;
    private DateTime _lastFire;
    public event Action<double>? WakeWordDetected;
    public bool IsAvailable { get; }
    public string? UnavailableReason { get; }
    public double Sensitivity { get; set; } = 0.5;

    public WinRtWakeWordDetector()
    {
        try
        {
            var lang = SpeechRecognizer.SupportedGrammarLanguages.FirstOrDefault(l => l.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase));
            if (lang is null) { UnavailableReason = "No English speech language installed (Windows Settings → Time & language → Speech)."; return; }
            _rec = new SpeechRecognizer(new Language(lang.LanguageTag));
            _rec.Constraints.Add(new SpeechRecognitionListConstraint(SapiWakeWordDetector.WakePhrases, "wake"));
            var compile = _rec.CompileConstraintsAsync().AsTask().GetAwaiter().GetResult();
            if (compile.Status != SpeechRecognitionResultStatus.Success) { UnavailableReason = "Speech grammar failed: " + compile.Status; _rec = null; return; }
            _rec.ContinuousRecognitionSession.AutoStopSilenceTimeout = TimeSpan.FromDays(1);
            _rec.ContinuousRecognitionSession.ResultGenerated += (_, e) =>
            {
                var conf = e.Result.Confidence switch
                {
                    SpeechRecognitionConfidence.High => 0.9, SpeechRecognitionConfidence.Medium => 0.7,
                    SpeechRecognitionConfidence.Low => 0.3, _ => 0.0, // Low = "matched something to the only phrase it knows"
                };
                Log.Debug("wake", $"WinRT heard '{e.Result.Text}' ({e.Result.Confidence})");
                if (conf < SapiWakeWordDetector.Threshold(Sensitivity) || (DateTime.Now - _lastFire).TotalSeconds < 2) return;
                _lastFire = DateTime.Now;
                WakeWordDetected?.Invoke(conf);
            };
            _rec.ContinuousRecognitionSession.Completed += (_, e) =>
            {
                if (!_running) return;
                Log.Warn("wake", "WinRT session ended: " + e.Status + "; restarting");
                Task.Delay(1000).ContinueWith(t => { if (_running) TryStart(); });
            };
            IsAvailable = true;
        }
        catch (Exception ex)
        {
            UnavailableReason = "Windows speech recognition unavailable: " + ex.Message +
                                " (also check Settings → Privacy → Microphone → let desktop apps access your microphone).";
            _rec = null;
        }
    }

    public void Start() { if (_rec is null || _running) return; _running = true; TryStart(); }

    private void TryStart()
    {
        try { _rec!.ContinuousRecognitionSession.StartAsync().AsTask().GetAwaiter().GetResult(); Log.Info("wake", "Wake word listening locally (Windows speech engine)"); }
        catch (Exception ex) { Log.Error("wake", "WinRT wake start failed", ex); }
    }

    public void Stop()
    {
        if (_rec is null || !_running) return;
        _running = false;
        try { _rec.ContinuousRecognitionSession.CancelAsync().AsTask().GetAwaiter().GetResult(); } catch { }
    }

    public void Feed(byte[] pcm16k) { } // listens to the mic directly
    public void Dispose() { Stop(); _rec?.Dispose(); }
}
