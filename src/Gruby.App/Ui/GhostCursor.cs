using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Gruby.Core.Platform;
using Gruby.Windows.Windowing;

namespace Gruby.App.Ui;

/// <summary>
/// Gruby's own "ghost" pointer: a glowing purple cursor that glides to where Gruby is about to act, shows a
/// short caption and a ripple on clicks. Click-through, never steals focus, and excluded from screen capture,
/// so Gruby's own screenshots never contain it. The user's real pointer is handed straight back after each action.
/// </summary>
public sealed class GhostCursor : IAgentCursor
{
    private readonly Dispatcher _ui;
    private GhostCursorWindow? _win;
    private CancellationTokenSource? _hideCts;

    public GhostCursor(Dispatcher ui) => _ui = ui;
    private double _pace = 1;
    public void SetPace(double factor) => _pace = Math.Clamp(factor, 0.5, 4);

    public async Task MoveToAsync(int x, int y, CancellationToken ct)
    {
        var done = new TaskCompletionSource();
        await _ui.InvokeAsync(() =>
        {
            CancelHide();
            _win ??= new GhostCursorWindow();
            _win.Pace = _pace;
            _win.GlideTo(x, y, done);
        });
        using (ct.Register(() => done.TrySetResult())) await done.Task.ConfigureAwait(false);
        ScheduleHide();
    }

    public void Pulse(string kind) => _ui.BeginInvoke(() => { _win?.Ripple(kind); ScheduleHide(); });

    public void Say(string? caption) => _ui.BeginInvoke(() => { _win ??= new GhostCursorWindow(); _win.SetCaption(caption); });

    public void Hide() => _ui.BeginInvoke(() => _win?.FadeOut());

    private void CancelHide() { _hideCts?.Cancel(); _hideCts = null; }

    private void ScheduleHide()
    {
        _ui.BeginInvoke(() =>
        {
            CancelHide();
            var cts = _hideCts = new CancellationTokenSource();
            Task.Delay(_pace > 1 ? 6000 : 2600, cts.Token).ContinueWith(t => { if (!t.IsCanceled) Hide(); }, TaskScheduler.Default);
        });
    }
}

internal sealed class GhostCursorWindow : Window
{
    private const double TipX = 14, TipY = 12; // pointer tip inside the window (DIP)
    private readonly TextBlock _caption = new() { Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 3, 8, 4) };
    private readonly Border _pill;
    private readonly Ellipse _ripple = new() { Width = 10, Height = 10, StrokeThickness = 2.5, Opacity = 0 };
    private readonly Ellipse _halo = new() { Width = 34, Height = 34, Opacity = 0.35 };
    private readonly RotateTransform _tilt = new(0);
    private IntPtr _hwnd;
    private double _x = double.NaN, _y = double.NaN; // current tip position, physical px
    private double _fromX, _fromY, _toX, _toY;
    private DateTime _start;
    private TimeSpan _duration;
    private TaskCompletionSource? _arrival;
    private bool _animating;

    public GhostCursorWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        Width = 240; Height = 90;
        Left = -10000; Top = -10000;

        var purple = Color.FromRgb(0x8B, 0x6C, 0xFF);
        var pink = Color.FromRgb(0xFF, 0x5C, 0xC8);
        var canvas = new Canvas { IsHitTestVisible = false };

        _halo.Fill = new RadialGradientBrush(Color.FromArgb(0xC0, purple.R, purple.G, purple.B), Color.FromArgb(0, purple.R, purple.G, purple.B));
        Canvas.SetLeft(_halo, TipX - 17); Canvas.SetTop(_halo, TipY - 17);
        canvas.Children.Add(_halo);

        _ripple.Stroke = new SolidColorBrush(pink);
        Canvas.SetLeft(_ripple, TipX - 5); Canvas.SetTop(_ripple, TipY - 5);
        _ripple.RenderTransformOrigin = new Point(0.5, 0.5);
        _ripple.RenderTransform = new ScaleTransform(1, 1);
        canvas.Children.Add(_ripple);

        // Classic arrow silhouette, tip at (0,0), drawn with a purple→pink gradient and a white rim.
        var arrow = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M0,0 L0,19 L4.8,14.6 L8.2,22.2 L11.4,20.8 L8.1,13.4 L14.5,13.4 Z"),
            Fill = new LinearGradientBrush(purple, pink, new Point(0, 0), new Point(1, 1)),
            Stroke = Brushes.White, StrokeThickness = 1.4, StrokeLineJoin = PenLineJoin.Round,
            Effect = new DropShadowEffect { Color = purple, BlurRadius = 14, ShadowDepth = 0, Opacity = 0.95 },
            RenderTransform = _tilt,
        };
        Canvas.SetLeft(arrow, TipX); Canvas.SetTop(arrow, TipY);
        canvas.Children.Add(arrow);

        _pill = new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = new LinearGradientBrush(Color.FromArgb(0xE6, purple.R, purple.G, purple.B), Color.FromArgb(0xE6, pink.R, pink.G, pink.B), 0),
            Child = _caption,
            Opacity = 0,
        };
        _caption.Text = "Gruby";
        Canvas.SetLeft(_pill, TipX + 18); Canvas.SetTop(_pill, TipY + 18);
        canvas.Children.Add(_pill);

        Content = canvas;
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            WindowStyles.MakeToolWindow(_hwnd, noActivate: true);
            WindowStyles.SetClickThrough(_hwnd, true);
            WindowStyles.ExcludeFromCapture(_hwnd);
        };
        CompositionTarget.Rendering += OnFrame;
    }

    public double Pace { get; set; } = 1;

    public void GlideTo(int x, int y, TaskCompletionSource arrival)
    {
        _arrival?.TrySetResult();
        _arrival = arrival;
        if (!IsVisible) { Opacity = 0; Show(); }
        BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(140)));
        if (double.IsNaN(_x) || Opacity < 0.05)
        {
            // Appear next to the user's own pointer, then fly from there.
            GetCursorPos(out var p);
            _x = p.X + 6; _y = p.Y + 6;
            Place();
        }
        _fromX = _x; _fromY = _y; _toX = x; _toY = y;
        var dist = Math.Sqrt((_toX - _fromX) * (_toX - _fromX) + (_toY - _fromY) * (_toY - _fromY));
        _duration = TimeSpan.FromMilliseconds(Math.Clamp(160 + dist * 0.28, 180, 560) * Pace);
        _start = DateTime.UtcNow;
        _animating = true;
        if (dist < 2) Arrive();
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        if (!_animating) return;
        double t = Math.Min(1, (DateTime.UtcNow - _start).TotalMilliseconds / _duration.TotalMilliseconds);
        double k = 1 - Math.Pow(1 - t, 3); // ease-out cubic
        var nx = _fromX + (_toX - _fromX) * k;
        // Slight lean in the direction of travel for a "flying" feel.
        _tilt.Angle = Math.Clamp((nx - _x) * 0.9, -14, 14);
        _x = nx; _y = _fromY + (_toY - _fromY) * k;
        Place();
        if (t >= 1) Arrive();
    }

    private void Arrive()
    {
        _animating = false;
        _tilt.Angle = 0;
        _x = _toX; _y = _toY; Place();
        _arrival?.TrySetResult();
        _arrival = null;
    }

    private void Place()
    {
        if (_hwnd == IntPtr.Zero) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        int px = (int)Math.Round(_x - TipX * dpi.DpiScaleX), py = (int)Math.Round(_y - TipY * dpi.DpiScaleY);
        SetWindowPos(_hwnd, new IntPtr(-1), px, py, 0, 0, 0x0001 | 0x0010 | 0x0200); // HWND_TOPMOST, NOSIZE|NOACTIVATE|NOOWNERZORDER
    }

    public void Ripple(string kind)
    {
        var dur = TimeSpan.FromMilliseconds(kind == "double_click" ? 260 : kind == "point" ? 700 : 420);
        var st = (ScaleTransform)_ripple.RenderTransform;
        var grow = new DoubleAnimation(1, kind == "scroll" ? 3 : kind == "point" ? 7.5 : 5.5, dur) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
        if (kind == "double_click") grow.RepeatBehavior = new RepeatBehavior(2);
        st.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        _ripple.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, dur) { RepeatBehavior = grow.RepeatBehavior });
        var pop = new DoubleAnimation(0.35, 0.9, TimeSpan.FromMilliseconds(110)) { AutoReverse = true };
        _halo.BeginAnimation(OpacityProperty, pop);
    }

    public void SetCaption(string? caption)
    {
        if (string.IsNullOrWhiteSpace(caption)) { _pill.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(150))); return; }
        _caption.Text = caption;
        _pill.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(150)));
    }

    public void FadeOut()
    {
        var a = new DoubleAnimation(0, TimeSpan.FromMilliseconds(350));
        a.Completed += (_, _) => { if (Opacity < 0.05) { _x = double.NaN; SetCaption(null); } };
        BeginAnimation(OpacityProperty, a);
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
