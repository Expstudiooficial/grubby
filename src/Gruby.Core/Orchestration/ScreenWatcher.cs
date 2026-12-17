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
        "This is your moment to be a buddy, not a butler: say ONE short line in the user's language: a roast, a joke, a tip, a question " +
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

    private void TickCore()
    {
        var s = _settings();
        bool active = _brain.IsActive;
        if (active && !_wasActive) { _lastNudge = DateTimeOffset.Now; _lastSentThumb = null; _lastNudgeThumb = null; }
        _wasActive = active;
        if (!active || _desktop.Screen is null || !s.ScreenObservationEnabled) return;

        var now = DateTimeOffset.Now;
        bool wantVideo = s.ScreenVideo && now - _lastFrame >= TimeSpan.FromSeconds(s.ScreenVideoIntervalSeconds);
        var quiet = _brain.QuietFor;
        // Each remark nobody answers doubles the wait (up to 8×): a buddy who keeps talking to a silent room gets annoying fast.
        double backoff = Math.Pow(2, Math.Min(3, _brain.UnansweredAmbient));
        var interval = TimeSpan.FromSeconds(s.ProactiveIntervalSeconds * backoff);
        bool wantNudge = s.ProactiveComments && quiet >= TimeSpan.FromSeconds(Math.Min(s.ProactiveIntervalSeconds, 25)) &&
                         now - _lastNudge >= interval;
        if (!wantVideo && !wantNudge) return;

        var fg = _desktop.Windows?.Foreground();
        if (fg is not null && DesktopContext.IsExcluded(fg, s)) return; // never peek at excluded apps
        var rect = fg is { Bounds.IsEmpty: false } ? fg.Bounds : default;
        var target = rect.IsEmpty ? CaptureTarget.Monitor : CaptureTarget.ActiveWindow;
        var thumb = _desktop.Screen.Thumbnail(rect.IsEmpty ? _desktop.Screen.Monitors().FirstOrDefault()?.Bounds ?? default : rect,
            FrameDiff.ThumbW, FrameDiff.ThumbH);

        bool changedSinceSent = _lastSentThumb is null || _lastSentThumb.Length != thumb.Length || FrameDiff.Changed(_lastSentThumb, thumb);
        bool changedSinceNudge = _lastNudgeThumb is null || _lastNudgeThumb.Length != thumb.Length || FrameDiff.Changed(_lastNudgeThumb, thumb);

        // Same screen as last nudge: don't nag every time, but do check in now and then (bored buddies talk).
        if (wantNudge && !changedSinceNudge && now - _lastNudge < TimeSpan.FromSeconds(s.ProactiveIntervalSeconds * StillScreenEvery)) wantNudge = false;
        if ((wantVideo && changedSinceSent) || (wantNudge && changedSinceSent))
        {
            var img = _desktop.Screen.Capture(target, 0, null, Math.Min(s.ScreenshotMaxWidth, 1024), Math.Min(s.JpegQuality, 70), _desktop.Redactions());
            _lastFrame = now;
            if (_brain.SendVideoFrameAsync(img.Jpeg).GetAwaiter().GetResult())
            {
                _lastSentThumb = thumb;
                _desktop.Ledger?.Record("screen-video", img.Jpeg.Length);
                try { FrameSent?.Invoke(); } catch { }
            }
        }
        else if (wantVideo) _lastFrame = now;

        if (wantNudge)
        {
            _lastNudge = now;
            _lastNudgeThumb = thumb;
            var nudge = AmbientNudge + (s.ProactiveActions && s.AllowDesktopControl ? AmbientActNudge : "") + RecentNote(_brain.RecentAmbientRemarks);
            if (_brain.SendAmbientAsync(nudge).GetAwaiter().GetResult())
                Log.Info("screenwatch", "Ambient nudge sent");
        }
    }

    /// <summary>Lists what he already said on his own, so he says something new (or nothing) instead of the same joke again.</summary>
    public static string RecentNote(IReadOnlyList<string> remarks) =>
        remarks.Count == 0 ? "" :
        " [You already said these on your own recently; don't repeat them or their topic: " +
        string.Join(" | ", remarks.TakeLast(4).Select(r => "\"" + r + "\"")) + "]";

    public void Dispose() => _timer.Dispose();
}
