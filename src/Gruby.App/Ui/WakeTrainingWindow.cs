using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Gruby.Core.Audio;
using Gruby.Core.Diagnostics;
using Gruby.Core.Orchestration;

namespace Gruby.App.Ui;

/// <summary>
/// "Teach Gruby your voice": records a few "Hey Gruby" samples locally, trains the built-in wake engine,
/// then lets the user test it. Nothing leaves the PC.
/// </summary>
public sealed class WakeTrainingWindow : Window
{
    private const int SamplesNeeded = 4;
    private readonly GrubyHost _host;
    private readonly TemplateWakeWordDetector _engine;
    private readonly TextBlock _title = new() { FontSize = 22, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center };
    private readonly TextBlock _status = new() { FontSize = 14, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Opacity = 0.8, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Ellipse _orb = new() { Width = 120, Height = 120 };
    private readonly Ellipse _ring = new() { Width = 120, Height = 120, StrokeThickness = 3 };
    private readonly StackPanel _dots = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0) };
    private readonly Button _primary = new() { Style = (Style)Application.Current.FindResource("AccentButton"), Content = "Start", MinWidth = 120, Margin = new Thickness(6, 0, 6, 0) };
    private readonly Button _secondary = new() { Content = "Close", MinWidth = 100, Margin = new Thickness(6, 0, 6, 0) };
    private readonly ScaleTransform _orbScale = new(1, 1);

    private readonly List<byte[]> _samples = new();
    private readonly List<byte[]> _current = new();
    private readonly Queue<byte[]> _preRoll = new();
    private enum Phase { Idle, Calibrating, Waiting, Recording, Testing }
    private volatile Phase _phase = Phase.Idle;
    private double _noise = 0.004;
    private int _calFrames, _silentFrames, _recFrames;
    private bool _startedMic;

    public WakeTrainingWindow(GrubyHost host, TemplateWakeWordDetector engine)
    {
        _host = host;
        _engine = engine;
        Title = "Teach Gruby your voice";
        Width = 460; Height = 470;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = (Brush)Application.Current.FindResource("Bg");
        Foreground = (Brush)Application.Current.FindResource("Fg");

        var accent = (Color)ColorConverter.ConvertFromString("#7C9EEB");
        _orb.Fill = new RadialGradientBrush(Color.FromRgb(0xB3, 0xA2, 0xFF), accent) { GradientOrigin = new Point(0.35, 0.3) };
        _orb.RenderTransformOrigin = new Point(0.5, 0.5);
        _orb.RenderTransform = _orbScale;
        _orb.Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = accent, BlurRadius = 28, ShadowDepth = 0, Opacity = 0.35 };
        _ring.Stroke = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF));

        var orbHost = new Grid { Width = 180, Height = 180, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 0) };
        orbHost.Children.Add(_ring); orbHost.Children.Add(_orb);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(_primary); buttons.Children.Add(_secondary);

        var root = new StackPanel { Margin = new Thickness(26) };
        root.Children.Add(_title); root.Children.Add(_status); root.Children.Add(orbHost); root.Children.Add(_dots); root.Children.Add(buttons);
        Content = root;

        _primary.Click += (_, _) => OnPrimary();
        _secondary.Click += (_, _) => Close();
        RenderDots();
        SetIdleText();

        host.Brain.WakeTestMode = true;
        host.Brain.WakeTestHit += OnTestHit;
        _engine.Score += OnScore;
        var mic = host.Platform.Microphone;
        if (mic is not null) mic.Frame += OnFrame;
        Closed += (_, _) => Cleanup();
    }

    private void SetIdleText()
    {
        _title.Text = _engine.IsAvailable ? "Gruby knows your voice ✓" : "Teach Gruby your voice";
        _status.Text = _engine.IsAvailable
            ? "Retrain any time, or test it. Everything stays on this PC."
            : $"You'll say “Hey Gruby” {SamplesNeeded} times, normally, like you'd call him. Takes ~20 seconds. Nothing leaves this PC.";
        _primary.Content = _engine.IsAvailable ? "Retrain" : "Start";
        _secondary.Content = "Close";
        if (_engine.IsAvailable)
        {
            var test = new Button { Content = "Test it", MinWidth = 100, Margin = new Thickness(6, 0, 6, 0) };
            if (_primary.Parent is StackPanel sp && sp.Children.Count == 2)
            {
                sp.Children.Insert(1, test);
                test.Click += (_, _) => { sp.Children.Remove(test); StartTest(); };
            }
        }
    }

    private void OnPrimary()
    {
        if (_phase == Phase.Testing) { _phase = Phase.Idle; _engine.Stop(); SetIdleText(); return; }
        if (_phase != Phase.Idle) return;
        if (_host.Platform.Microphone is null) { _status.Text = "No microphone found."; return; }
        if (_host.Brain.IsActive) _ = _host.Brain.DeactivateAsync("wake-word training");
        EnsureMic();
        _samples.Clear();
        RenderDots();
        BeginCalibration();
    }

    private void EnsureMic()
    {
        var mic = _host.Platform.Microphone!;
        if (!mic.IsRunning)
        {
            try { mic.Start(_host.Settings.Current.MicrophoneDeviceId); _startedMic = true; }
            catch (Exception ex) { _status.Text = "Couldn't open the microphone: " + ex.Message; }
        }
    }

    private void BeginCalibration()
    {
        _calFrames = 0; _noise = 0.004;
        _phase = Phase.Calibrating;
        _title.Text = "Shh… listening to the room";
        _status.Text = "One second of quiet so I can hear the background noise.";
        _primary.Content = "…";
        SetOrbColor("#5B6478");
    }

    private void BeginWaiting()
    {
        _current.Clear(); _preRoll.Clear(); _silentFrames = 0; _recFrames = 0;
        _phase = Phase.Waiting;
        _title.Text = $"Say “Hey Gruby”  ({_samples.Count + 1}/{SamplesNeeded})";
        _status.Text = _samples.Count == 0 ? "Go ahead, normal voice." : "Again! Same way you'd normally say it.";
        SetOrbColor("#4CAF6E");
    }

    // Audio thread.
    private void OnFrame(byte[] pcm)
    {
        var phase = _phase;
        if (phase is Phase.Idle or Phase.Testing) return;
        double rms = Pcm.Rms(pcm);
        Dispatcher.BeginInvoke(() => Pulse(rms));
        switch (phase)
        {
            case Phase.Calibrating:
                _noise = _calFrames == 0 ? rms : _noise * 0.9 + rms * 0.1;
                if (++_calFrames >= 40) Dispatcher.BeginInvoke(BeginWaiting);
                break;
            case Phase.Waiting:
                _preRoll.Enqueue(pcm);
                while (_preRoll.Count > 15) _preRoll.Dequeue();
                if (rms > Math.Max(_noise * 3.2, 0.012))
                {
                    _current.AddRange(_preRoll); _preRoll.Clear();
                    _phase = Phase.Recording;
                    Dispatcher.BeginInvoke(() => SetOrbColor("#E5534B"));
                }
                break;
            case Phase.Recording:
                _current.Add(pcm);
                _recFrames++;
                _silentFrames = rms < Math.Max(_noise * 2.2, 0.008) ? _silentFrames + 1 : 0;
                if (_silentFrames >= 25 || _recFrames >= 125) // ~0.5 s of quiet, or 2.5 s max
                {
                    _phase = Phase.Idle;
                    var clip = _current.SelectMany(b => b).ToArray();
                    Dispatcher.BeginInvoke(() => OnSampleDone(clip));
                }
                break;
        }
    }

    private void OnSampleDone(byte[] clip)
    {
        var frames = MfccExtractor.ClipFeatures(clip).Length;
        if (frames < 25)
        {
            _status.Text = "That was too short or too quiet; once more, a bit louder.";
            BeginWaiting();
            _status.Text = "That was too short or too quiet; once more, a bit louder.";
            return;
        }
        if (frames > 250)
        {
            BeginWaiting();
            _status.Text = "That was a bit long; just “Hey Gruby”, nothing else.";
            return;
        }
        _samples.Add(clip);
        RenderDots();
        if (_samples.Count < SamplesNeeded) { BeginWaiting(); return; }

        var (ok, msg) = _engine.Train(_samples);
        _title.Text = ok ? "Nice. Gruby knows your voice ✓" : "Hmm, let's try again";
        _status.Text = ok ? msg + " Say “Hey Gruby” now to test it." : msg;
        if (ok) { _host.Settings.Update(s => s.WakeWordEnabled = true); StartTest(); }
        else { _phase = Phase.Idle; _primary.Content = "Try again"; }
    }

    private void StartTest()
    {
        EnsureMic();
        _engine.Sensitivity = _host.Settings.Current.WakeWordSensitivity;
        _engine.Start();
        _phase = Phase.Testing;
        _title.Text = "Test: say “Hey Gruby”";
        _primary.Content = "Stop test";
        SetOrbColor("#7C9EEB");
    }

    private void OnScore(double score) => Dispatcher.BeginInvoke(() =>
    {
        if (_phase != Phase.Testing) return;
        _ring.Stroke = new SolidColorBrush(Color.FromArgb((byte)(80 + 175 * score), 0xFF, 0xFF, 0xFF));
    });

    private void OnTestHit(double conf) => Dispatcher.BeginInvoke(() =>
    {
        if (_phase != Phase.Testing) return;
        _status.Text = $"✓ Heard you! (confidence {conf:0.00}). Try from across the room or with music on. Raise sensitivity in Settings if it misses.";
        SetOrbColor("#4CAF6E");
        var a = new DoubleAnimation(1.0, 1.35, TimeSpan.FromMilliseconds(160)) { AutoReverse = true };
        _orbScale.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        _orbScale.BeginAnimation(ScaleTransform.ScaleYProperty, a);
        Task.Delay(1200).ContinueWith(_ => Dispatcher.BeginInvoke(() => { if (_phase == Phase.Testing) SetOrbColor("#7C9EEB"); }));
    });

    private void Pulse(double rms)
    {
        var target = 1 + Math.Min(0.45, rms * 9);
        _orbScale.ScaleX = _orbScale.ScaleX * 0.6 + target * 0.4;
        _orbScale.ScaleY = _orbScale.ScaleX;
    }

    private void SetOrbColor(string hex)
    {
        var c = (Color)ColorConverter.ConvertFromString(hex);
        _orb.Fill = new RadialGradientBrush(Color.FromArgb(0xFF, (byte)Math.Min(255, c.R + 70), (byte)Math.Min(255, c.G + 70), (byte)Math.Min(255, c.B + 70)), c)
            { GradientOrigin = new Point(0.35, 0.3) };
        if (_orb.Effect is System.Windows.Media.Effects.DropShadowEffect fx) fx.Color = c;
    }

    private void RenderDots()
    {
        _dots.Children.Clear();
        for (int i = 0; i < SamplesNeeded; i++)
            _dots.Children.Add(new Ellipse
            {
                Width = 12, Height = 12, Margin = new Thickness(5, 0, 5, 0),
                Fill = i < _samples.Count ? new SolidColorBrush(Color.FromRgb(0x2B, 0xD9, 0x8A)) : new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
            });
    }

    private void Cleanup()
    {
        try
        {
            _phase = Phase.Idle;
            var mic = _host.Platform.Microphone;
            if (mic is not null) mic.Frame -= OnFrame;
            _engine.Score -= OnScore;
            _host.Brain.WakeTestHit -= OnTestHit;
            _host.Brain.WakeTestMode = false;
            if (_startedMic) { try { mic?.Stop(); } catch { } }
            _host.Brain.RefreshWakeWord();
        }
        catch (Exception ex) { Log.Warn("wake", "Training window cleanup: " + ex.Message); }
    }
}
