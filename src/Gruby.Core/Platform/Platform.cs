namespace Gruby.Core.Platform;

/// <summary>Rectangle in physical (per-monitor-DPI-aware) virtual-screen pixels.</summary>
public readonly record struct ScreenRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool Contains(int px, int py) => px >= X && py >= Y && px < Right && py < Bottom;
    public ScreenRect Intersect(ScreenRect o)
    {
        int x1 = Math.Max(X, o.X), y1 = Math.Max(Y, o.Y), x2 = Math.Min(Right, o.Right), y2 = Math.Min(Bottom, o.Bottom);
        return x2 <= x1 || y2 <= y1 ? default : new ScreenRect(x1, y1, x2 - x1, y2 - y1);
    }
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

public sealed record MonitorInfo(int Index, string DeviceName, ScreenRect Bounds, ScreenRect WorkArea, bool IsPrimary, double Scale);

public sealed record WindowInfo(long Handle, string Title, string ProcessName, int ProcessId, string ClassName, ScreenRect Bounds,
    bool IsForeground, bool IsMinimized, bool IsMaximized, int MonitorIndex);

public sealed record CapturedImage(byte[] Jpeg, int Width, int Height, ScreenRect SourceRect, string Description);

public enum CaptureTarget { ActiveWindow, Monitor, AllMonitors, Region }

public interface IScreenCapture
{
    IReadOnlyList<MonitorInfo> Monitors();
    /// <summary>Capture and JPEG-encode, scaled so width &lt;= maxWidth. Excluded windows are blacked out.</summary>
    CapturedImage Capture(CaptureTarget target, int monitorIndex, ScreenRect? region, int maxWidth, int jpegQuality,
        IReadOnlyList<ScreenRect> redactions);
    /// <summary>Tiny grayscale thumbnail for change detection (cheap; no encoding).</summary>
    byte[] Thumbnail(ScreenRect rect, int width, int height);
    /// <summary>Small RGB picture (r,g,b bytes per pixel) for fast local game vision. Default: gray copied to all channels.</summary>
    byte[] ColorThumbnail(ScreenRect rect, int width, int height) =>
        Thumbnail(rect, width, height).SelectMany(g => new[] { g, g, g }).ToArray();
    /// <summary>OCR of a rectangle, if the platform offers it. Returns null when OCR is unavailable.</summary>
    Task<string?> RecognizeTextAsync(ScreenRect rect, CancellationToken ct);
    /// <summary>Capture one window's own pixels, even when other windows cover it (so Gruby can work behind yours).</summary>
    CapturedImage CaptureWindow(long handle, int maxWidth, int jpegQuality) =>
        Capture(CaptureTarget.ActiveWindow, 0, null, maxWidth, jpegQuality, Array.Empty<ScreenRect>());
    /// <summary>Change-detection thumbnail of one window's own pixels (works when covered).</summary>
    byte[] WindowThumbnail(long handle, ScreenRect bounds, int width, int height) => Thumbnail(bounds, width, height);
    /// <summary>The picture with a numbered box drawn on every mark (marks in screen px of <c>img.SourceRect</c>), as JPEG.
    /// Null when the platform can't draw (the caller then sends the plain picture plus the list).</summary>
    byte[]? DrawMarks(CapturedImage img, IReadOnlyList<Gruby.Core.Imaging.ScreenMark> marks, int jpegQuality) => null;
}

/// <summary>
/// Input that goes straight into one window (accessibility-free fallback): posted mouse/keyboard messages.
/// Never moves the user's pointer or changes which window they're typing in. Some apps ignore it.
/// </summary>
public interface IBackgroundInput
{
    bool Click(long window, int x, int y, MouseButton button, int count);
    bool Scroll(long window, int x, int y, int notches, bool horizontal);
    /// <summary>Press, hold and move to (toX,toY), then release, all as messages to the window (screen coordinates).</summary>
    bool Drag(long window, int fromX, int fromY, int toX, int toY, int durationMs) => false;
    /// <summary>Type into the focused control of <paramref name="window"/> (its own keyboard focus, not the user's).</summary>
    bool TypeText(long window, string text);
    /// <summary>Single named key (enter, tab, esc, backspace, delete, arrows, home/end, pageup/pagedown, space, f1-f12). No chords.</summary>
    bool PressKey(long window, string key);
    /// <summary>Time since the user last touched mouse or keyboard.</summary>
    TimeSpan UserIdleTime();
}

public enum MouseButton { Left, Right, Middle }

public interface IInputController
{
    void MoveMouse(int x, int y);
    void Click(int x, int y, MouseButton button, int clicks);
    void MouseDown(MouseButton button);
    void MouseUp(MouseButton button);
    void Drag(int fromX, int fromY, int toX, int toY, MouseButton button, int durationMs);
    void Scroll(int x, int y, int deltaClicks, bool horizontal);
    void TypeText(string text);
    /// <summary>"ctrl+shift+s", "alt+tab", "enter", "win+r", "f5"...</summary>
    void PressKeys(string combo, int repeat = 1);
    /// <summary>Paste text via clipboard (restores previous clipboard text).</summary>
    void PasteText(string text);
    (int x, int y) CursorPosition();
    /// <summary>Hold keys down until <see cref="KeyUp"/> (e.g. hold shift while clicking).</summary>
    void KeyDown(string combo);
    void KeyUp(string combo);
    /// <summary>Release every modifier key and mouse button (used by the emergency stop).</summary>
    void ReleaseAll();
}

/// <summary>
/// Gruby's own on-screen pointer ("ghost cursor"): shows where Gruby is acting, separately from the user's mouse.
/// Coordinates are physical screen pixels.
/// </summary>
public interface IAgentCursor
{
    /// <summary>Glide to a point (returns when the animation has arrived).</summary>
    Task MoveToAsync(int x, int y, CancellationToken ct);
    /// <summary>Visual click ripple at the current position.</summary>
    void Pulse(string kind);
    /// <summary>Short caption next to the cursor ("Scrolling", "Typing…").</summary>
    void Say(string? caption);
    void Hide();
    /// <summary>Animation pace: 1 = normal, &gt;1 = slower, showier glides (hands-on mode).</summary>
    void SetPace(double factor) { }
}

public interface IWindowManager
{
    IReadOnlyList<WindowInfo> ListWindows(bool includeMinimized = true);
    WindowInfo? Foreground();
    /// <summary>One window by handle, as long as it exists (even if the list would hide it). Null once it's really gone.</summary>
    WindowInfo? Get(long handle) =>
        ListWindows().FirstOrDefault(w => w.Handle == handle) ?? (Foreground() is { } f && f.Handle == handle ? f : null);
    /// <summary>Is this one of Gruby's own windows (overlay, dashboard)?</summary>
    bool IsOwn(long handle) => false;
    bool Focus(long handle);
    bool SetState(long handle, string state); // minimize | maximize | restore
    bool MoveResize(long handle, int? x, int? y, int? width, int? height);
    /// <summary>Asks the window to close (WM_CLOSE), letting the app prompt to save.</summary>
    bool RequestClose(long handle);
}

public sealed record InstalledApp(string Name, string LaunchTarget, string Source);

public interface IAppLauncher
{
    IReadOnlyList<InstalledApp> FindApps(string query, int max = 10);
    /// <summary>Launch by friendly name, path or URI. Returns process id if known.</summary>
    Task<(bool ok, string message, int? pid)> LaunchAsync(string nameOrPath, string? arguments, CancellationToken ct);
    bool OpenWithDefault(string pathOrUrl);
}

public interface ISystemControl
{
    int? GetVolume();
    bool SetVolume(int percent);
    bool? GetMuted();
    bool SetMuted(bool muted);
    bool MediaKey(string action); // play_pause | next | previous | stop
}

public sealed record UiElementInfo(int Id, string Name, string ControlType, string AutomationId, ScreenRect Bounds, bool IsEnabled, bool CanInvoke, string? Value, int Depth);

public interface IUiAutomation
{
    /// <summary>Snapshot the accessibility tree of a window (bounded depth/count). Ids are valid until the next snapshot.</summary>
    IReadOnlyList<UiElementInfo> Inspect(long windowHandle, int maxDepth, int maxElements);
    /// <summary>Invoke (or click) an element from the last snapshot.</summary>
    (bool ok, string message) Invoke(int elementId);
    (bool ok, string message) SetValue(int elementId, string value);
    /// <summary>Press the actionable element at a screen point inside <paramref name="window"/> (works behind other windows).</summary>
    (bool ok, string message) InvokeAt(long window, int x, int y) => (false, "unsupported");
    /// <summary>The nearest real control (button, link, tab…) at or within <paramref name="radius"/> px of a point: its center and name.</summary>
    (int x, int y, string name)? SnapToControl(long window, int x, int y, int radius) => null;
    /// <summary>Find a visible control in <paramref name="window"/> by its label (button text, link text, menu item…) and
    /// return its center. <paramref name="nth"/> picks among equally good matches (1 = first, top-to-bottom).</summary>
    (int x, int y, string name)? FindByText(long window, string text, int nth = 1) => null;
    /// <summary>Scroll the scrollable area at a screen point inside <paramref name="window"/>; notches &gt; 0 = down/right.</summary>
    (bool ok, string message) ScrollAt(long window, int x, int y, int notches, bool horizontal) => (false, "unsupported");
    /// <summary>Did <paramref name="typed"/> actually land in a text field of <paramref name="window"/>? true/false, or null when no
    /// field could be read (password fields are never read). Only a yes/no comes back: field contents never leave this method.</summary>
    bool? TextPresent(long window, string typed) => null;
}

/// <summary>Fuzzy "is this typed text in that field" check (apps reformat spaces, case, autocorrect a letter…).</summary>
public static class TypedCheck
{
    private static string Squash(string s) => new(s.Where(c => !char.IsWhiteSpace(c)).Select(char.ToLowerInvariant).ToArray());

    public static bool Contains(string? fieldValue, string typed)
    {
        if (string.IsNullOrEmpty(fieldValue)) return false;
        var f = Squash(fieldValue); var t = Squash(typed);
        if (t.Length == 0) return true;
        if (f.Contains(t)) return true;
        if (t.Length < 12) return false;
        // long text: accept if its start and its end are both there (one autocorrected word in the middle is fine)
        return f.Contains(t[..8]) && f.Contains(t[^8..]);
    }
}

/// <summary>Extra Windows features for the pc_info / pc_control tools. Every member may return null/false when unsupported.</summary>
/// <summary>Renders speech to 24 kHz mono samples (used to make Gruby sing).</summary>
public interface IVoiceRenderer
{
    float[]? Render(string text);

    /// <summary>A whole line in one go (natural flow between words) plus where each word sits. Default: word by word.</summary>
    Gruby.Core.Audio.VoiceLine? RenderLine(string text)
    {
        var all = new List<float>();
        var words = new List<(string, int, int)>();
        foreach (var w in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var s = Render(w);
            if (s is null) return null;
            words.Add((w, all.Count, all.Count + s.Length));
            all.AddRange(s);
        }
        return new Gruby.Core.Audio.VoiceLine(all.ToArray(), words);
    }
}

/// <summary>A second audio player, separate from Gruby's voice: long or looping sounds (ambience, metronome).</summary>
public interface ISoundPlayer
{
    /// <param name="gateMic">Music Gruby performs over: the mic treats it like his own voice (so the beat isn't sent as the user talking).</param>
    void Play(byte[] pcm24kMono, bool loop, bool gateMic = false);
    void Stop();
    bool IsPlaying { get; }
    bool GatesMic => false;
    /// <summary>RMS level (0..1) of what's playing right now.</summary>
    float CurrentLevel => 0;
}

public interface IPcExtras
{
    /// <summary>Color of one screen pixel (physical coordinates), or null.</summary>
    (byte r, byte g, byte b)? PixelAt(int x, int y) => null;
    int? GetBrightness();
    bool SetBrightness(int percent);
    /// <summary>true = dark, false = light, null = unknown.</summary>
    bool? GetDarkMode();
    bool SetDarkMode(bool dark);
    /// <summary>(percent, charging, minutes left) or null on desktops without a battery.</summary>
    (int percent, bool charging, int? minutesLeft)? Battery();
    /// <summary>(used, total) physical memory in bytes.</summary>
    (long used, long total)? Memory();
    bool MonitorOff();
    bool SetWallpaper(string imagePath);
    bool EmptyRecycleBin();
    IReadOnlyList<string> WifiNetworks();
    IReadOnlyList<string> RecentFiles(int max);
}

public interface ISecretStore
{
    string? Get(string name);
    void Set(string name, string? value);
}

public interface IClipboard
{
    string? GetText();
    void SetText(string text);
}

/// <summary>Raised when real (non-injected) user input is observed; used to yield desktop control.</summary>
public interface IUserActivityMonitor
{
    event Action? UserInput;
    DateTimeOffset LastUserInput { get; }
    /// <summary>Whether the input hooks are running right now (LastUserInput is only fresh while they are).</summary>
    bool Enabled => true;
}

public sealed record AudioDevice(string Id, string Name, bool IsDefault);

public interface IAudioInput : IDisposable
{
    IReadOnlyList<AudioDevice> Devices();
    /// <summary>16 kHz mono 16-bit PCM frames (~20-40 ms each).</summary>
    event Action<byte[]>? Frame;
    event Action<string>? DeviceLost;
    bool IsRunning { get; }
    void Start(string? deviceId);
    void Stop();
}

public interface IAudioOutput : IDisposable
{
    IReadOnlyList<AudioDevice> Devices();
    void Start(string? deviceId);
    /// <summary>Queue 24 kHz mono 16-bit PCM for playback.</summary>
    void Enqueue(byte[] pcm24k);
    /// <summary>Drop everything queued (barge-in).</summary>
    void Clear();
    bool IsPlaying { get; }
    TimeSpan Buffered { get; }
    /// <summary>RMS level (0..1) of audio currently being played; used by the echo gate.</summary>
    float CurrentLevel { get; }
    event Action? PlaybackStarted;
    event Action? PlaybackDrained;
    void Stop();
}

public interface IWakeWordDetector : IDisposable
{
    event Action<double>? WakeWordDetected; // confidence
    bool IsAvailable { get; }
    string? UnavailableReason { get; }
    double Sensitivity { get; set; }
    void Start();
    void Stop();
    /// <summary>Feed 16 kHz mono PCM16 audio (the detector runs fully locally).</summary>
    void Feed(byte[] pcm16k);
    /// <summary>The last wake was a false alarm (nobody talked to Gruby afterwards): learn from it.</summary>
    void ReportFalseWake() { }
}

/// <summary>Null implementations so the core can run headless (tests, Linux tooling).</summary>
public static class NullPlatform
{
    public sealed class NullSecretStore : ISecretStore
    {
        private readonly Dictionary<string, string?> _d = new();
        public string? Get(string name) => _d.GetValueOrDefault(name);
        public void Set(string name, string? value) => _d[name] = value;
    }
}

/// <summary>How well a control's label matches what the model asked to click. Pure so it can be tested.</summary>
public static class TextTarget
{
    public static string Norm(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var c in s.ToLowerInvariant())
            if (char.IsLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
        return sb.ToString().Trim();
    }

    private static readonly string[] Generic = { "button", "btn", "icon", "link", "tab", "menu", "item", "the", "a" };

    /// <summary>"the play button" → "play": words people add that never appear in the label.</summary>
    public static string StripGeneric(string q)
    {
        var words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var kept = words.Where(w => !Generic.Contains(w)).ToList();
        return kept.Count == 0 ? q : string.Join(' ', kept);
    }

    /// <summary>0 = no match. Higher is better: exact label &gt; starts with &gt; whole word &gt; substring;
    /// pressable controls beat plain text; smaller controls beat big panes that merely contain the words.</summary>
    public static double Score(string? label, string query, bool pressable, double area)
    {
        if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(query)) return 0;
        string l = Norm(label), q = StripGeneric(Norm(query));
        if (l.Length == 0 || q.Length == 0) return 0;
        double s;
        if (l == q) s = 100;
        else if (l.StartsWith(q + " ") || l.StartsWith(q)) s = 70;
        else if ((" " + l + " ").Contains(" " + q + " ")) s = 55;
        else if (l.Contains(q)) s = 35;
        else if (q.Contains(l) && l.Length >= 3 && l.Length * 2 >= q.Length) s = 30; // label "Play" for query "play video"
        else return 0;
        if (pressable) s += 20;
        if (l.Length > q.Length * 4 + 20) s -= 20; // a paragraph that happens to contain the word
        if (area > 0) s -= Math.Min(15, Math.Log10(Math.Max(area, 1)) * 2);
        return Math.Max(s, 1);
    }
}

/// <summary>On-device speech recognition for short spoken commands (no network once its model is installed).
/// Input: 16 kHz mono 16-bit PCM of one utterance.</summary>
public interface ILocalSpeechRecognizer
{
    bool IsReady { get; }
    /// <summary>Start the one-time model download/load in the background if allowed. Returns at once.</summary>
    void Prepare();
    Task<string?> RecognizeAsync(byte[] pcm16k, CancellationToken ct);
}

/// <summary>A local neural text-to-speech voice (runs on this PC, no quota). Output: 24 kHz mono 16-bit PCM.</summary>
public interface INeuralVoice
{
    bool IsReady { get; }
    Task<byte[]?> SpeakAsync(string text, CancellationToken ct);
}
