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
        "If there's something genuinely funny, helpful or roast-worthy about what they're doing, say ONE short line, " +
        "in the user's language. Otherwise say nothing at all — produce no audio and don't mention this note.]";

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
        bool wantNudge = s.ProactiveComments && quiet >= TimeSpan.FromSeconds(Math.Min(s.ProactiveIntervalSeconds, 25)) &&
                         now - _lastNudge >= TimeSpan.FromSeconds(s.ProactiveIntervalSeconds);
        if (!wantVideo && !wantNudge) return;

        var fg = _desktop.Windows?.Foreground();
        if (fg is not null && DesktopContext.IsExcluded(fg, s)) return; // never peek at excluded apps
        var rect = fg is { Bounds.IsEmpty: false } ? fg.Bounds : default;
        var target = rect.IsEmpty ? CaptureTarget.Monitor : CaptureTarget.ActiveWindow;
        var thumb = _desktop.Screen.Thumbnail(rect.IsEmpty ? _desktop.Screen.Monitors().FirstOrDefault()?.Bounds ?? default : rect,
            FrameDiff.ThumbW, FrameDiff.ThumbH);

        bool changedSinceSent = _lastSentThumb is null || _lastSentThumb.Length != thumb.Length || FrameDiff.Changed(_lastSentThumb, thumb);
        bool changedSinceNudge = _lastNudgeThumb is null || _lastNudgeThumb.Length != thumb.Length || FrameDiff.Changed(_lastNudgeThumb, thumb);

        if (wantNudge && !changedSinceNudge) { _lastNudge = now; wantNudge = false; } // same screen as last nudge: don't nag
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
            if (_brain.SendAmbientAsync(AmbientNudge).GetAwaiter().GetResult())
                Log.Info("screenwatch", "Ambient nudge sent");
        }
    }

    public void Dispose() => _timer.Dispose();
}
