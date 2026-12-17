using Gruby.Core.Config;
using Gruby.Core.Diagnostics;
using Gruby.Core.Imaging;
using Gruby.Core.Platform;
using Gruby.Core.Tools.BuiltIn;

namespace Gruby.Core.Orchestration;

/// <summary>
/// While a conversation is active:
///  • Screen video: pushes a small JPEG of the active window/screen into the Live session whenever it changed
///    (diff-gated, low fps), so Gruby "sees" what you're doing without a tool call.
///  • Proactive comments: when things go quiet for a while and the screen changed, nudges Gruby with an
///    ambient note so he can chime in on his own (or stay silent).
/// Never captures privacy-excluded or blocked windows. Never runs while dormant.
/// </summary>
public sealed class ScreenWatcher : IDisposable
{
    private readonly GrubyBrain _brain;
    private readonly DesktopContext _desktop;
    private readonly Func<GrubySettings> _settings;
    private readonly Timer _timer;
    private int _busy;
    private byte[]? _lastSentThumb;
    private byte[]? _lastNudgeThumb;
    private DateTimeOffset _lastFrame = DateTimeOffset.MinValue;
    private DateTimeOffset _lastNudge = DateTimeOffset.Now;
    private bool _wasActive;

    /// <summary>Raised whenever a frame actually left the machine (UI shows a little eye).</summary>
    public event Action? FrameSent;

    public const string AmbientNudge =
        "[ambient — not from the user: nobody has spoken for a bit. The latest screen frame is in your video feed. " +
        "This is your moment to be a buddy, not a butler: say ONE short line in the user's language, in your personality's style: a joke, a tip, a question " +
        "about what they're doing, or an offer (\"want me to…?\"). Lean towards speaking. Stay silent only if you'd just repeat yourself " +
        "or they're clearly focused (a call, a game in a tense moment, typing fast). Don't mention this note.]";

    public const string AmbientActNudge =
        " [You may also DO one small thing nobody asked for if it's clearly helpful, safe and easy to undo, e.g. dismiss a cookie/popup " +
        "banner, skip an ad, scroll to what they're obviously looking for, open something they'll need next. Say what you did in one line. " +
        "Never anything high-impact (deleting, sending, buying, installing, closing their work), never fight their mouse, never repeat it.]";

    /// <summary>On an unchanged screen, still check in now and then (every this many intervals).</summary>
    public const int StillScreenEvery = 3;

    public ScreenWatcher(GrubyBrain brain, DesktopContext desktop, Func<GrubySettings> settings)
    {
        _brain = brain;
        _desktop = desktop;
        _settings = settings;
        _timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500));
    }

    private void Tick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try { TickCore(); }
        catch (Exception ex) { Log.Warn("screenwatch", "Tick failed: " + ex.Message); }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private sealed class Frame
    {
        public required DateTimeOffset At { get; init; }
        public required byte[] Thumb { get; init; }
        public required byte[] Jpeg { get; init; }
        public ScreenRect Rect { get; init; }
        public long Window { get; init; }
        public bool Sent { get; set; }
    }

    /// <summary>Last ~10 s of changed screen frames, kept in memory only while a conversation is active (never written to disk).</summary>
    private readonly List<Frame> _replay = new();
    private DateTimeOffset _lastSample = DateTimeOffset.MinValue;
    private bool _wasSpeaking;

    private void TickCore()
    {
        var s = _settings();
        bool active = _brain.IsActive;
        if (active && !_wasActive) { _lastNudge = DateTimeOffset.Now; _lastSentThumb = null; _lastNudgeThumb = null; }
        if (!active && _wasActive) _replay.Clear(); // conversation over: forget the frames
        _wasActive = active;
        if (!active || _desktop.Screen is null || !s.ScreenObservationEnabled) { _replay.Clear(); return; }

        var now = DateTimeOffset.Now;
        bool videoOn = s.ScreenVideo;
        if (!videoOn) _replay.Clear();
        bool speaking = _brain.UserIsSpeaking;
        bool speechStarted = speaking && !_wasSpeaking;
        _wasSpeaking = speaking;
        var (sampleEvery, sendEvery) = VideoPolicy.Cadence(s.ScreenVideoDetail, speaking, s.ScreenVideoIntervalSeconds);
        bool wantSample = videoOn && now - _lastSample >= sampleEvery;
        bool wantSend = videoOn && now - _lastFrame >= sendEvery;

        // Each remark nobody answers doubles the wait (up to 8×): a buddy who keeps talking to a silent room gets annoying fast.
        double backoff = Math.Pow(2, Math.Min(3, _brain.UnansweredAmbient));
        var interval = TimeSpan.FromSeconds(s.ProactiveIntervalSeconds * backoff);
        var quiet = _brain.QuietFor;
        bool wantNudge = s.ProactiveComments && quiet >= TimeSpan.FromSeconds(Math.Min(s.ProactiveIntervalSeconds, 25)) &&
                         now - _lastNudge >= interval;
        if (!wantSample && !wantNudge && !(videoOn && speechStarted) && !(wantSend && _replay.Any(f => !f.Sent))) return;

        var fg = _desktop.Windows?.Foreground();
        if (fg is not null && DesktopContext.IsExcluded(fg, s)) return; // never peek at excluded apps
        var rect = fg is { Bounds.IsEmpty: false } ? fg.Bounds : default;
        var target = rect.IsEmpty ? CaptureTarget.Monitor : CaptureTarget.ActiveWindow;
        var thumb = _desktop.Screen.Thumbnail(rect.IsEmpty ? _desktop.Screen.Monitors().FirstOrDefault()?.Bounds ?? default : rect,
            FrameDiff.ThumbW, FrameDiff.ThumbH);
        CapturedImage Capture() => _desktop.Screen!.Capture(target, 0, null, Math.Min(s.ScreenshotMaxWidth, 1024), Math.Min(s.JpegQuality, 70), _desktop.Redactions());

        // ---- local replay buffer: a frame whenever the screen changed
        if (wantSample)
        {
            _lastSample = now;
            var last = _replay.LastOrDefault();
            if (last is null || last.Thumb.Length != thumb.Length || FrameDiff.Changed(last.Thumb, thumb))
            {
                var img = Capture();
                _replay.Add(new Frame { At = now, Thumb = thumb, Jpeg = img.Jpeg, Rect = img.SourceRect, Window = fg?.Handle ?? 0 });
            }
            _replay.RemoveAll(f => now - f.At > VideoPolicy.ReplayWindow);
            while (_replay.Count > VideoPolicy.MaxReplayFrames) _replay.RemoveAt(0);
        }

        if (videoOn)
        {
            // You just started talking: show him what you did in the last few seconds (like a short clip), oldest first.
            if (speechStarted)
                foreach (var f in VideoPolicy.PreRoll(_replay.Select(f => (f.At, f.Sent)).ToList(), now).Select(i => _replay[i]).ToList())
                    Send(f.Jpeg, f.Thumb, f, f.Rect, f.Window);
            else if (wantSend && _replay.LastOrDefault(f => !f.Sent) is { } latest)
                Send(latest.Jpeg, latest.Thumb, latest, latest.Rect, latest.Window);
        }

        if (wantNudge)
        {
            bool changedSinceSent = _lastSentThumb is null || _lastSentThumb.Length != thumb.Length || FrameDiff.Changed(_lastSentThumb, thumb);
            bool changedSinceNudge = _lastNudgeThumb is null || _lastNudgeThumb.Length != thumb.Length || FrameDiff.Changed(_lastNudgeThumb, thumb);
            // Same screen as last nudge: don't nag every time, but do check in now and then (bored buddies talk).
            if (!changedSinceNudge && now - _lastNudge < interval * StillScreenEvery) return;
            if (changedSinceSent) { var img = Capture(); Send(img.Jpeg, thumb, null, img.SourceRect, fg?.Handle ?? 0); }
            _lastNudge = now;
            _lastNudgeThumb = thumb;
            var nudge = AmbientNudge + (s.ProactiveActions && s.AllowDesktopControl ? AmbientActNudge : "") + RecentNote(_brain.RecentAmbientRemarks);
            if (_brain.SendAmbientAsync(nudge).GetAwaiter().GetResult())
                Log.Info("screenwatch", "Ambient nudge sent");
        }
    }

    private void Send(byte[] jpeg, byte[] thumb, Frame? frame, ScreenRect rect, long window)
    {
        _lastFrame = DateTimeOffset.Now;
        if (!_brain.SendVideoFrameAsync(jpeg).GetAwaiter().GetResult()) return;
        // Remember what this picture covers: if Gruby clicks off it, his x,y are mapped onto THIS picture, not an older look.
        if (!rect.IsEmpty) _desktop.LastVideoFrame = new DesktopContext.Observation(rect, 0, 0, thumb, DateTimeOffset.Now, window);
        if (frame is not null) frame.Sent = true;
        _lastSentThumb = thumb;
        _desktop.Ledger?.Record("screen-video", jpeg.Length);
        try { FrameSent?.Invoke(); } catch { }
    }

    /// <summary>Lists what he already said on his own, so he says something new (or nothing) instead of the same joke again.</summary>
    public static string RecentNote(IReadOnlyList<string> remarks) =>
        remarks.Count == 0 ? "" :
        " [You already said these on your own recently; don't repeat them or their topic: " +
        string.Join(" | ", remarks.TakeLast(4).Select(r => "\"" + r + "\"")) + "]";

    public void Dispose() => _timer.Dispose();
}

/// <summary>When to sample and send screen frames. Pure, so it can be tested.</summary>
public static class VideoPolicy
{
    public static readonly TimeSpan ReplayWindow = TimeSpan.FromSeconds(10);
    public const int MaxReplayFrames = 10;
    /// <summary>Frames of "what you just did" sent when the user starts talking.</summary>
    public const int PreRollFrames = 4;
    public static readonly TimeSpan PreRollWindow = TimeSpan.FromSeconds(8);

    /// <summary>(how often to grab a local frame, how often to send one).</summary>
    public static (TimeSpan sample, TimeSpan send) Cadence(ScreenVideoDetail detail, bool userSpeaking, double intervalSeconds)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(intervalSeconds, 0.5, 30));
        var oneSec = TimeSpan.FromSeconds(1);
        return detail switch
        {
            ScreenVideoDetail.Max => (oneSec, oneSec),
            ScreenVideoDetail.Saver => (interval, interval),
            _ => (oneSec, userSpeaking ? oneSec : interval * 1.5),
        };
    }

    /// <summary>Indexes (oldest first) of the unsent frames to replay when the user starts talking.</summary>
    public static IReadOnlyList<int> PreRoll(IReadOnlyList<(DateTimeOffset at, bool sent)> frames, DateTimeOffset now) =>
        frames.Select((f, i) => (f, i))
              .Where(x => !x.f.sent && now - x.f.at <= PreRollWindow)
              .Select(x => x.i)
              .TakeLast(PreRollFrames)
              .ToList();
}

