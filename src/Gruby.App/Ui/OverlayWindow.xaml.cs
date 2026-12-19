using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Gruby.Core.Config;
using Gruby.Core.Orchestration;
using Gruby.Core.Tasks;
using Gruby.Windows.Windowing;

namespace Gruby.App.Ui;

/// <summary>
/// The small floating companion. Hidden while Gruby is dormant (background listening only); it appears when the
/// wake word / hotkey activates Gruby or something needs the user's attention, and tucks itself away again after.
/// </summary>
public partial class OverlayWindow : Window
{
    private readonly GrubyHost _host;
    private readonly Action<string?> _openDashboard;
    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _activityTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private DateTimeOffset _dormantSince = DateTimeOffset.Now;
    private DateTimeOffset _noticeUntil;
    private DateTimeOffset _indicatorUntil;
    private bool _pinned;                    // user opened it manually → don't auto-hide until collapsed
    private bool _compact;                   // card collapsed to just the orb

    // animation state
    private Color _bodyColor = StateColor(BrainState.Dormant), _targetColor = StateColor(BrainState.Dormant);
    private double _level, _scale = 1, _eyeOpen = 0.35, _blinkT = -1, _t;
    private DateTime _nextBlink = DateTime.Now.AddSeconds(3);
    private float _micLevel;
    private TimeSpan _lastRender;
    private double _popT = -1, _eyeFlash, _wavePhase, _mouthOpen, _lookX, _lookY;

    public OverlayWindow(GrubyHost host, Action<string?> openDashboard)
    {
        _host = host;
        _openDashboard = openDashboard;
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            WindowStyles.MakeToolWindow(hwnd, noActivate: false);
            WindowStyles.ExcludeFromCapture(hwnd);          // Gruby never sees (or leaks) its own UI in screenshots
            (_host.Platform.Windows as Gruby.Windows.Windowing.WindowManager)?.RegisterOwnWindow(hwnd);
            ApplyClickThrough();
        };
        Loaded += (_, _) => { RestorePosition(); RefreshTasks(); };
        LocationChanged += (_, _) => SavePositionDebounced();

        var brain = host.Brain;
        brain.StateChanged += s => Ui(() => OnState(s));
        brain.UserTranscript += (t, final) => Ui(() => ShowLine(UserLine, "You: " + t));
        brain.GrubyTranscript += t => Ui(() => ShowLine(GrubyLine, t));
        brain.NoticeRaised += n => Ui(() => OnNotice(n));
        brain.MicLevel += l => _micLevel = l;
        brain.ActiveChanged += on => Ui(() => { if (on) _popT = 0; });
        host.ScreenWatcher.FrameSent += () => Ui(() => _eyeFlash = 1);
        host.Tasks.TaskChanged += _ => Ui(RefreshTasks);
        host.Desktop.ScreenShared += who => Ui(() => ShowIndicator("\U0001F441  Gruby looked at your screen" + (who.StartsWith("task:") ? $" (background {who[5..]})" : ""), 3));
        host.Lease.OwnerChanged += owner => Ui(() =>
        {
            if (owner is not null) ShowIndicator("\U0001F5B1  Gruby is using your mouse/keyboard. Move the mouse to take over · press Esc three times to stop everything.", 3600);
            else HideIndicator();
        });
        host.Lease.SuspendedByUser += () => Ui(() => ShowIndicator("✋  Your turn: Gruby waits a moment, then carries on.", 4));
        host.Settings.Changed += _ => Ui(ApplySettings);

        _hideTimer.Tick += (_, _) => AutoHideTick();
        // live "what is he doing on his own" bar: refreshed often (cheap), and right away when something starts/ends
        _activityTimer.Tick += (_, _) => RefreshActivity();
        _activityTimer.Start();
        brain.Autopilot.Started += _ => Ui(RefreshActivity);
        brain.Autopilot.Ended += (_, _) => Ui(RefreshActivity);
        brain.Missions.Started += _ => Ui(RefreshActivity);
        brain.Missions.Ended += (_, _, _) => Ui(RefreshActivity);
        _hideTimer.Start();
        CompositionTarget.Rendering += OnRender;
        ApplySettings();
        OnState(brain.State);
    }

    private void Ui(Action a)
    {
        if (Dispatcher.CheckAccess()) a(); else Dispatcher.BeginInvoke(a);
    }

    // ------------------------------------------------------------------ visibility

    /// <summary>Show the overlay (without stealing focus unless asked).</summary>
    public void Reveal(bool pin = false, bool focusInput = false)
    {
        if (pin) _pinned = true;
        if (!IsVisible) { Show(); EnsureOnScreen(); }
        SetCompact(false);
        if (focusInput) { Activate(); InputBox.Focus(); }
    }

    private void AutoHideTick()
    {
        var now = DateTimeOffset.Now;
        if (_indicatorUntil != default && now > _indicatorUntil) HideIndicator();
        if (_noticeUntil != default && now > _noticeUntil) { NoticeText.Visibility = Visibility.Collapsed; _noticeUntil = default; }
        if (!IsVisible || _pinned || InputBox.IsKeyboardFocusWithin || IsMouseOver) return;
        var s = _host.Settings.Current;
        bool busy = _host.Brain.State != BrainState.Dormant || _noticeUntil > now || IndicatorBar.Visibility == Visibility.Visible
                    || ActivityBar.Visibility == Visibility.Visible; // stays up while a job runs, so you always see what he's doing
        if (busy) return;
        if (s.OverlayAutoHideSeconds > 0 && now - _dormantSince > TimeSpan.FromSeconds(s.OverlayAutoHideSeconds)) Hide();
    }

    private void SetCompact(bool compact)
    {
        _compact = compact;
        Card.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    // ------------------------------------------------------------------ brain → UI

    private void OnState(BrainState s)
    {
        _targetColor = StateColor(s);
        var (title, sub) = s switch
        {
            BrainState.Dormant => ("Gruby", _host.Brain.MicMuted ? "Microphone muted" : WakeHint()),
            BrainState.Connecting => ("Waking up…", "Connecting to Gemini"),
            BrainState.Listening => ("Listening", _host.Settings.Current.StayListening ? "All ears · say “stop listening” when done" : "Go ahead, I'm all ears"),
            BrainState.Thinking => ("Thinking…", "Give me a sec"),
            BrainState.Speaking => ("Gruby", "Speaking · just talk to interrupt"),
            _ => ("Uh-oh", "Something went wrong — see the notice below"),
        };
        StatusText.Text = title;
        SubStatusText.Text = sub;
        LiveDot.Visibility = _host.Brain.IsActive && !_host.Brain.MicMuted ? Visibility.Visible : Visibility.Collapsed;
        MutedBadge.Visibility = _host.Brain.MicMuted ? Visibility.Visible : Visibility.Collapsed;
        EyeBadge.Visibility = _host.Brain.IsActive && _host.Settings.Current.ScreenVideo && _host.Settings.Current.ScreenObservationEnabled
            ? Visibility.Visible : Visibility.Collapsed;
        MicButton.Content = _host.Brain.MicMuted ? "" : "";
        if (s == BrainState.Dormant) _dormantSince = DateTimeOffset.Now;
        else Reveal();
        if (s == BrainState.Connecting) { UserLine.Visibility = Visibility.Collapsed; GrubyLine.Visibility = Visibility.Collapsed; }
    }

    private string WakeHint()
    {
        var s = _host.Settings.Current;
        return s.WakeWordEnabled ? $"Say “Hey Gruby” or press {s.ActivationHotkey}" : $"Press {s.ActivationHotkey} to talk";
    }

    private static void ShowLine(TextBlock tb, string text)
    {
        tb.Text = text;
        tb.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnNotice(Notice n)
    {
        NoticeText.Text = n.Message;
        NoticeText.Foreground = n.Kind switch
        {
            NoticeKind.Error or NoticeKind.TaskFailed => (Brush)FindResource("Danger"),
            NoticeKind.TaskDone => (Brush)FindResource("Ok"),
            NoticeKind.Warning or NoticeKind.TaskQuestion => new SolidColorBrush(Color.FromRgb(0xF5, 0xB8, 0x4B)),
            _ => (Brush)FindResource("Muted"),
        };
        NoticeText.Visibility = Visibility.Visible;
        _noticeUntil = DateTimeOffset.Now.AddSeconds(n.Kind is NoticeKind.Error or NoticeKind.TaskQuestion ? 15 : 7);
        if (n.Kind != NoticeKind.Info) Reveal();
    }

    public void ShowIndicator(string text, double seconds)
    {
        IndicatorText.Text = text;
        IndicatorBar.Visibility = Visibility.Visible;
        _indicatorUntil = DateTimeOffset.Now.AddSeconds(seconds);
        Reveal();
    }

    private void HideIndicator()
    {
        IndicatorBar.Visibility = Visibility.Collapsed;
        _indicatorUntil = default;
    }

    private void RefreshActivity()
    {
        var brain = _host.Brain;
        var job = brain.Autopilot.Current;
        var mission = brain.Missions.Current;
        if (job is null && mission is null)
        {
            if (ActivityBar.Visibility != Visibility.Collapsed) { ActivityBar.Visibility = Visibility.Collapsed; _dormantSince = DateTimeOffset.Now; }
            return;
        }
        string title, status;
        if (job is not null)
        {
            title = $"{JobIcon(job)}  {Capitalize(job)} · {Clock(DateTimeOffset.Now - brain.Autopilot.StartedAt)}";
            status = brain.Autopilot.Status;
            if (mission is not null) status += $"\n🎯 {Trim(mission.Goal, 60)}";
        }
        else
        {
            title = $"🎯  {Trim(mission!.Goal, 48)} · {Clock(DateTimeOffset.Now - mission.Started)}";
            status = $"working on it · step {mission.Steps}";
        }
        if (ActivityTitle.Text != title) ActivityTitle.Text = title;
        if (ActivityStatus.Text != status) ActivityStatus.Text = status;
        if (ActivityBar.Visibility != Visibility.Visible) { ActivityBar.Visibility = Visibility.Visible; Reveal(); }
    }

    private static string JobIcon(string job) =>
        job.Contains("scroll", StringComparison.OrdinalIgnoreCase) ? "📱" :
        job.Contains("chess", StringComparison.OrdinalIgnoreCase) ? "♟" : "🎮";

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static string Clock(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    private void ActivityStop_Click(object sender, RoutedEventArgs e)
    {
        _host.Brain.Autopilot.Stop("you pressed Stop");
        _host.Brain.Missions.End("you pressed Stop");
        RefreshActivity();
    }

    private void RefreshTasks()
    {
        TaskChips.Items.Clear();
        foreach (var t in _host.Tasks.List(includeFinished: false).Where(t => !t.IsTerminal).Take(4))
        {
            var chip = new Button
            {
                Content = $"{(t.Status == AgentTaskStatus.WaitingForUser ? "❓" : "⚙")} {Trim(t.Title, 26)} · {StatusWord(t)}",
                FontSize = 11.5, Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 4, 4),
                ToolTip = $"{t.Id}: {t.Title}\n{t.Progress.LastOrDefault()?.Message}",
            };
            var id = t.Id;
            chip.Click += (_, _) => _openDashboard("tasks:" + id);
            TaskChips.Items.Add(chip);
        }
    }

    private static string StatusWord(AgentTask t) => t.Status switch
    {
        AgentTaskStatus.Queued => "queued",
        AgentTaskStatus.Running => $"step {t.Steps}",
        AgentTaskStatus.WaitingForUser => "needs you",
        AgentTaskStatus.Interrupted => "paused",
        _ => t.Status.ToString().ToLowerInvariant(),
    };

    private static string Trim(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    // ------------------------------------------------------------------ settings

    private void ApplySettings()
    {
        var s = _host.Settings.Current;
        ApplyClickThrough();
        if (!s.WakeWordEnabled || _host.Brain.State == BrainState.Dormant) OnState(_host.Brain.State);
    }

    private bool ReducedMotion => _host.Settings.Current.ReducedMotion || !Theme.SystemAnimationsEnabled();

    private void ApplyClickThrough()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) WindowStyles.SetClickThrough(hwnd, _host.Settings.Current.OverlayClickThrough);
    }

    // ------------------------------------------------------------------ position (DPI/multi-monitor safe)

    private DispatcherTimer? _saveTimer;

    private void RestorePosition()
    {
        var s = _host.Settings.Current;
        if (s.OverlayLeft is double l && s.OverlayTop is double t) { Left = l; Top = t; }
        else DefaultPosition();
        EnsureOnScreen();
    }

    private void DefaultPosition()
    {
        var wa = SystemParameters.WorkArea;
        UpdateLayout();
        Left = wa.Right - Math.Max(ActualWidth, 440) - 12;
        Top = wa.Bottom - Math.Max(ActualHeight, 160) - 12;
    }

    /// <summary>Keeps the orb reachable when a monitor was unplugged or the resolution changed.</summary>
    private void EnsureOnScreen()
    {
        double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
        double vr = vl + SystemParameters.VirtualScreenWidth, vb = vt + SystemParameters.VirtualScreenHeight;
        if (Left < vl - 40 || Top < vt - 40 || Left > vr - 80 || Top > vb - 80) DefaultPosition();
    }

    private void SavePositionDebounced()
    {
        _saveTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Stop();
        _saveTimer.Tick -= SaveTick;
        _saveTimer.Tick += SaveTick;
        _saveTimer.Start();
    }

    private void SaveTick(object? sender, EventArgs e)
    {
        _saveTimer!.Stop();
        double l = Left, t = Top;
        _host.Settings.Update(s => { s.OverlayLeft = l; s.OverlayTop = t; });
    }

    // ------------------------------------------------------------------ input

    private void Orb_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var before = new Point(Left, Top);
        try { DragMove(); } catch (InvalidOperationException) { }
        if (Math.Abs(Left - before.X) + Math.Abs(Top - before.Y) > 4) return; // it was a drag
        if (_compact) { SetCompact(false); return; }
        if (_host.Brain.IsActive) _ = _host.Brain.DeactivateAsync("orb clicked");
        else _ = _host.Brain.ActivateAsync("orb clicked");
    }

    private void MicButton_Click(object sender, RoutedEventArgs e)
    {
        var mute = !_host.Brain.MicMuted;
        _host.Brain.SetMicMuted(mute);
        _host.Settings.Update(s => s.MicrophoneMuted = mute);
        OnState(_host.Brain.State);
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_host.Brain.State == BrainState.Speaking) _host.Brain.StopSpeaking();
        else _ = _host.Brain.DeactivateAsync("stop button");
    }

    private void DashboardButton_Click(object sender, RoutedEventArgs e) => _openDashboard(null);

    private void CollapseButton_Click(object sender, RoutedEventArgs e)
    {
        _pinned = false;
        if (_host.Brain.State == BrainState.Dormant) Hide(); else SetCompact(true);
    }

    private void SendButton_Click(object sender, RoutedEventArgs e) => SendTyped();

    private void InputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { SendTyped(); e.Handled = true; }
        else if (e.Key == Key.Escape) { InputBox.Clear(); Keyboard.ClearFocus(); }
    }

    private void SendTyped()
    {
        var text = InputBox.Text.Trim();
        if (text.Length == 0) return;
        InputBox.Clear();
        ShowLine(UserLine, "You: " + text);
        _ = _host.Brain.SendTextAsync(text);
    }

    // ------------------------------------------------------------------ the orb's little life

    private static Color StateColor(BrainState s) => s switch
    {
        BrainState.Dormant => Color.FromRgb(0x8B, 0x8F, 0x97),
        BrainState.Connecting => Color.FromRgb(0xD9, 0xA4, 0x41),
        BrainState.Listening => Color.FromRgb(0x6F, 0xA8, 0xDC),
        BrainState.Thinking => Color.FromRgb(0xA9, 0x9C, 0xD6),
        BrainState.Speaking => Color.FromRgb(0x4C, 0xAF, 0x6E),
        _ => Color.FromRgb(0xE5, 0x53, 0x4B),
    };

    private void OnRender(object? sender, EventArgs e)
    {
        if (!IsVisible) return;
        var now = ((RenderingEventArgs)e).RenderingTime;
        var dt = _lastRender == default ? 0.016 : Math.Clamp((now - _lastRender).TotalSeconds, 0, 0.1);
        _lastRender = now;
        _t += dt;
        bool reduced = ReducedMotion;
        var state = _host.Brain.State;

        // colour easing
        double k = reduced ? 1 : Math.Min(1, dt * 6);
        _bodyColor = Lerp(_bodyColor, _targetColor, k);
        BodyDark.Color = _bodyColor;
        BodyLight.Color = Lerp(_bodyColor, Colors.White, 0.45);
        GlowStop.Color = _bodyColor;

        // audio-reactive size
        double target = state switch
        {
            BrainState.Speaking => Math.Min(1, (_host.Platform.Speaker?.CurrentLevel ?? 0) * 6),
            BrainState.Listening => Math.Min(1, _micLevel * 8),
            _ => 0,
        };
        _level += (target - _level) * Math.Min(1, dt * 14);
        double breathe = reduced ? 0 : (state == BrainState.Dormant ? 0.015 : 0.025) * Math.Sin(_t * 2.2);
        double thinkingPulse = !reduced && state == BrainState.Thinking ? 0.04 * Math.Sin(_t * 7) : 0;
        _scale = 1 + (reduced ? 0 : _level * 0.22) + breathe + thinkingPulse;
        // wake-up "pop": squash & stretch bounce
        double sx = _scale, sy = _scale;
        if (_popT >= 0 && !reduced)
        {
            _popT += dt;
            double p = _popT / 0.55;
            if (p >= 1) _popT = -1;
            else { double w = Math.Sin(p * Math.PI * 3) * (1 - p) * 0.22; sx += w; sy -= w; }
        }
        BodyScale.ScaleX = sx; BodyScale.ScaleY = sy;
        Glow.Opacity = 0.25 + (reduced ? 0.1 : _level * 0.6) + _eyeFlash * 0.4;

        // sound waves ripple out while listening/speaking, faster and brighter with louder audio
        bool waves = !reduced && state is BrainState.Listening or BrainState.Speaking;
        _wavePhase = (_wavePhase + dt * (0.55 + _level * 1.6)) % 1;
        SetWave(Wave1, Wave1Scale, Wave1Brush, waves, _wavePhase);
        SetWave(Wave2, Wave2Scale, Wave2Brush, waves, (_wavePhase + 0.5) % 1);

        // orbiting sparks while thinking/connecting
        bool orbit = state is BrainState.Thinking or BrainState.Connecting;
        Orbit.Opacity += ((orbit ? 1 : 0) - Orbit.Opacity) * Math.Min(1, dt * 6);
        if (!reduced && Orbit.Opacity > 0.01) OrbitSpin.Angle = (OrbitSpin.Angle + dt * (state == BrainState.Connecting ? 260 : 170)) % 360;

        // mouth: talks with the speaker level, grins when idle
        double mouthTarget = state == BrainState.Speaking ? Math.Min(1, (_host.Platform.Speaker?.CurrentLevel ?? 0) * 9) : 0;
        _mouthOpen += (mouthTarget - _mouthOpen) * Math.Min(1, dt * 18);
        double lower = 46 + _mouthOpen * 8, upper = state == BrainState.Speaking ? 42 - _mouthOpen * 2 : lower;
        Mouth.Data = Geometry.Parse(FormattableString.Invariant($"M 22,40 Q 31,{lower:0.0} 40,40 Q 31,{upper:0.0} 22,40 Z"));
        double blush = state == BrainState.Speaking ? 0.55 : _eyeFlash * 0.6;
        CheekL.Opacity = CheekR.Opacity = CheekL.Opacity + (blush - CheekL.Opacity) * Math.Min(1, dt * 5);
        _eyeFlash = Math.Max(0, _eyeFlash - dt * 1.5);

        // eyes: sleepy when dormant, blink now and then
        double open = state == BrainState.Dormant ? 0.35 : 1;
        _eyeOpen += (open - _eyeOpen) * Math.Min(1, dt * 8);
        double blink = 1;
        if (!reduced)
        {
            if (_blinkT < 0 && DateTime.Now > _nextBlink) _blinkT = 0;
            if (_blinkT >= 0)
            {
                _blinkT += dt;
                blink = _blinkT < 0.08 ? 1 - _blinkT / 0.08 : _blinkT < 0.16 ? (_blinkT - 0.08) / 0.08 : 1;
                if (_blinkT >= 0.16) { _blinkT = -1; _nextBlink = DateTime.Now.AddSeconds(2.5 + Random.Shared.NextDouble() * 4); }
            }
        }
        EyeLScale.ScaleY = EyeRScale.ScaleY = Math.Max(0.08, _eyeOpen * blink);

        // pupils: wander while thinking, otherwise follow your mouse pointer around the screen
        double px = 0, py = 0;
        if (!reduced && state == BrainState.Thinking) { px = 1.8 * Math.Cos(_t * 3); py = 1.6 * Math.Sin(_t * 3); }
        else if (!reduced)
        {
            var mouse = System.Windows.Forms.Control.MousePosition;
            try
            {
                var c = Orb.PointToScreen(new Point(Orb.ActualWidth / 2, Orb.ActualHeight / 2));
                double dx = mouse.X - c.X, dy = mouse.Y - c.Y, len = Math.Max(1, Math.Sqrt(dx * dx + dy * dy));
                double reach = Math.Min(1, len / 300);
                px = dx / len * 2.2 * reach; py = dy / len * 2.6 * reach;
            }
            catch (InvalidOperationException) { }
        }
        _lookX += (px - _lookX) * Math.Min(1, dt * 10);
        _lookY += (py - _lookY) * Math.Min(1, dt * 10);
        PupilLMove.X = PupilRMove.X = _lookX;
        PupilLMove.Y = PupilRMove.Y = _lookY + 2.5;
    }

    private void SetWave(System.Windows.Shapes.Ellipse e, ScaleTransform st, SolidColorBrush b, bool on, double phase)
    {
        if (!on) { e.Opacity = Math.Max(0, e.Opacity - 0.08); return; }
        st.ScaleX = st.ScaleY = 1 + phase * 0.42;
        e.Opacity = (1 - phase) * (0.25 + _level * 0.6);
        b.Color = _bodyColor;
    }

    private static Color Lerp(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    protected override void OnClosed(EventArgs e)
    {
        CompositionTarget.Rendering -= OnRender;
        _hideTimer.Stop();
        base.OnClosed(e);
    }
}
