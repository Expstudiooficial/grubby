using System.Windows;
using System.Windows.Threading;
using Gruby.App.Ui;
using Gruby.Core.Config;
using Gruby.Core.Diagnostics;
using Gruby.Core.Orchestration;
using Gruby.Windows.Apps;
using Gruby.Windows.Audio;
using Gruby.Windows.Automation;
using Gruby.Windows.Hotkeys;
using Gruby.Windows.Input;
using Gruby.Windows.Screen;
using Gruby.Windows.Security;
using Gruby.Windows.SystemControl;
using Gruby.Windows.WakeWord;
using Gruby.Windows.Windowing;

namespace Gruby.App;

/// <summary>
/// Composition root. Gruby lives in the background (tray + local wake word). Launching it again — e.g. from
/// Windows Search — just opens the dashboard of the already-running instance.
/// </summary>
public partial class App : System.Windows.Application
{
    private const string MutexName = @"Local\Gruby.SingleInstance";
    private const string ShowEventName = @"Local\Gruby.ShowDashboard";
    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private GrubyHost? _host;
    private Gruby.Voice.SherpaNeuralVoice? _neural;
    private Gruby.Voice.SherpaLocalAsr? _localAsr;
    private TrayIcon? _tray;
    private OverlayWindow? _overlay;
    private DashboardWindow? _dashboard;
    private GlobalHotkeys? _hotkeys;
    private UserActivityMonitor? _activity;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool background = e.Args.Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));
        if (e.Args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase))) { SelfInstaller.Uninstall(); Shutdown(); return; }
        if (SelfInstaller.InstallIfNeeded(e.Args)) { Shutdown(); return; }

        _mutex = new Mutex(true, MutexName, out bool first);
        if (!first)
        {
            // Already running: ask that instance to show its dashboard, then exit.
            try { using var ev = EventWaitHandle.OpenExisting(ShowEventName); ev.Set(); } catch { }
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, ex) => { Log.Error("app", "Unhandled UI exception", ex.Exception); ex.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => Log.Error("app", "Unhandled exception", ex.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, ex) => { Log.Error("app", "Unobserved task exception", ex.Exception); ex.SetObserved(); };

        var paths = new AppPaths();
        var screen = new GdiScreenCapture();
        var input = new SendInputController();
        var windows = new WindowManager(screen);
        var apps = new AppLauncher();
        _activity = new UserActivityMonitor();
        var broker = new WpfConfirmationBroker(Dispatcher);

        var neural = new Gruby.Voice.SherpaNeuralVoice(Path.Combine(paths.LocalDir, "voices"), new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(30) },
            speaker: () => _host?.Settings.Current.NeuralVoiceSpeaker ?? 18,
            speed: () => _host?.Settings.Current.NeuralVoiceSpeed ?? 1f,
            notice: m => _host?.Brain.Notify(m),
            autoInstall: () => _host?.Settings.Current.NeuralVoiceAutoInstall ?? false);
        _neural = neural;
        // Instant local commands ("open Spotify", "next song"): small on-device recognizer, fetched once on first use.
        var localAsr = new Gruby.Voice.SherpaLocalAsr(Path.Combine(paths.LocalDir, "models"), new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(30) },
            notice: m => _host?.Brain.Notify(m),
            autoInstall: () => _host?.Settings.Current.FastCommands ?? false);
        _localAsr = localAsr;
        _host = new GrubyHost(paths, new PlatformServices
        {
            SecretStore = new DpapiSecretStore(Path.Combine(paths.LocalDir, "secrets")),
            ConfirmationBroker = broker,
            Microphone = new WasapiMicrophone(),
            Speaker = new WasapiSpeaker(),
            WakeWord = new Gruby.Core.Audio.CompositeWakeWordDetector(
                WakeEngine = new Gruby.Core.Audio.TemplateWakeWordDetector(Path.Combine(paths.LocalDir, "wakeword")), PickWakeWord()),
            Screen = screen, Input = input, Windows = windows, Apps = apps,
            System = new WindowsSystemControl(),
            Uia = new UiaAutomation(input),
            UserActivity = _activity,
            Clipboard = new StaClipboard(),
            Background = new BackgroundInput(), Extras = new Gruby.Windows.SystemControl.PcExtras(),
            Cursor = new GhostCursor(Dispatcher),
            SingingVoice = new SapiVoiceRenderer(), SoundPlayer = new NAudioSoundPlayer(),
            NeuralVoice = neural,
            LocalSpeech = localAsr,
            EmbeddedApiKey = EmbeddedKey.Get,
        });
        var host = _host;
        Theme.Apply(host.Settings.Current.Theme);
        // Fetch the offline neural voice once, in the background, so it's ready before it's needed.
        if (host.Settings.Current.NeuralVoiceAutoInstall && host.Settings.Current.Brain == Gruby.Core.Config.BrainMode.Cascade)
            _ = Task.Delay(TimeSpan.FromSeconds(20)).ContinueWith(_ => neural.InstallAsync(Gruby.Voice.VoicePack.Kokoro, CancellationToken.None), TaskScheduler.Default);

        // Desktop control safety: watch real user input only while Gruby holds the mouse/keyboard.
        host.Lease.OwnerChanged += owner => { if (owner is null) _activity.Disable(); else _activity.Enable(); };
        _activity.EmergencyGesture += () => host.KillSwitch.Trigger("Esc pressed three times");
        host.KillSwitch.Triggered += () => Dispatcher.BeginInvoke(() => _overlay?.ShowIndicator("⛔  Emergency stop: everything halted.", 5));
        broker.Requested += r => Dispatcher.BeginInvoke(() => _overlay?.ShowIndicator("✋  Waiting for your OK on screen: " + r.Title, 8));

        _overlay = new OverlayWindow(host, OpenDashboard);
        _tray = new TrayIcon(host, () => OpenDashboard(null), () => _overlay.Reveal(pin: true, focusInput: true), Quit);
        host.Brain.NoticeRaised += n =>
        {
            if (n.Kind is NoticeKind.TaskDone or NoticeKind.TaskFailed or NoticeKind.TaskQuestion or NoticeKind.Warning or NoticeKind.Error or NoticeKind.Reminder && !host.Brain.IsActive)
                Dispatcher.BeginInvoke(() => _tray?.Balloon("Gruby", n.Message));
        };

        _hotkeys = new GlobalHotkeys();
        ApplySystemSettings();
        host.Settings.Changed += _ => Dispatcher.BeginInvoke(() => Theme.Apply(host.Settings.Current.Theme));

        try { host.Platform.Speaker?.Start(host.Settings.Current.OutputDeviceId); } catch (Exception ex) { Log.Error("audio", "Speaker start failed", ex); }
        apps.WarmUp();
        host.Start(windowsStartup: background);

        // Make "Gruby" findable in Windows Search / Start.
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is not null && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) Gruby.Windows.Shell.StartMenuShortcut.Ensure(exe);
        }
        catch (Exception ex) { Log.Warn("app", "Start Menu shortcut: " + ex.Message); }

        // Second launches signal us through this event.
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        new Thread(() =>
        {
            while (_showEvent.WaitOne()) Dispatcher.BeginInvoke(() => OpenDashboard(null));
        }) { IsBackground = true, Name = "gruby-show" }.Start();

        bool needsWakeTraining = host.Settings.Current.WakeWordEnabled && WakeEngine is { IsAvailable: false } && host.Platform.WakeWord?.IsAvailable != true;
        if (needsWakeTraining) _tray.Balloon("Gruby", "Teach me your “Hey Gruby” (20 s, offline): Settings → Wake word.");
        if (!background) OpenDashboard(host.GetApiKey() is null || needsWakeTraining ? "settings" : "chat");
        else if (host.GetApiKey() is null) _tray.Balloon("Gruby", "Add your Gemini API key: open Gruby from the Start menu.");
    }

    /// <summary>Gruby's own, trainable wake-word engine (runs alongside the Windows recognizer).</summary>
    public static Gruby.Core.Audio.TemplateWakeWordDetector? WakeEngine { get; private set; }

    /// <summary>Classic SAPI first (works on English Windows); else the modern engine that uses the Language.Speech pack.</summary>
    private static Gruby.Core.Platform.IWakeWordDetector PickWakeWord()
    {
        var sapi = new SapiWakeWordDetector();
        if (sapi.IsAvailable) return sapi;
        Log.Warn("wake", "SAPI: " + sapi.UnavailableReason + " Trying the Windows speech engine.");
        var winrt = new WinRtWakeWordDetector();
        if (winrt.IsAvailable) return winrt;
        Log.Warn("wake", "WinRT: " + winrt.UnavailableReason);
        return sapi;
    }

    private void ApplySystemSettings()
    {
        var host = _host!;
        var s = host.Settings.Current;
        _hotkeys!.UnregisterAll();
        if (!_hotkeys.Register(s.ActivationHotkey, () => Dispatcher.BeginInvoke(() =>
            { if (host.Brain.IsActive) _ = host.Brain.DeactivateAsync("hotkey"); else { _overlay?.Reveal(); _ = host.Brain.ActivateAsync("hotkey"); } })))
            Log.Warn("app", $"Couldn't register hotkey {s.ActivationHotkey} (another app may own it).");
        if (!_hotkeys.Register(s.EmergencyStopHotkey, () => host.KillSwitch.Trigger("emergency hotkey")))
            Log.Warn("app", $"Couldn't register hotkey {s.EmergencyStopHotkey}.");
        try { if (Environment.ProcessPath is { } exe && AutoStart.IsEnabled() != s.StartWithWindows) AutoStart.Set(s.StartWithWindows, exe); }
        catch (Exception ex) { Log.Warn("app", "Autostart: " + ex.Message); }
        try { host.Platform.Speaker?.Stop(); host.Platform.Speaker?.Start(s.OutputDeviceId); } catch (Exception ex) { Log.Error("audio", "Speaker restart failed", ex); }
        host.Brain.ApplySettings();
        _tray?.Update();
    }

    private void OpenDashboard(string? tab)
    {
        if (_host is null) return;
        _dashboard ??= new DashboardWindow(_host, () => Dispatcher.BeginInvoke(ApplySystemSettings));
        _dashboard.Show();
        if (_dashboard.WindowState == WindowState.Minimized) _dashboard.WindowState = WindowState.Normal;
        _dashboard.Activate();
        _dashboard.ShowTab(tab);
        _host.Automations.OnAppOpened();
    }

    private async void Quit()
    {
        try
        {
            _hotkeys?.Dispose();
            _activity?.Dispose();
            _tray?.Dispose();
            if (_host is not null) await _host.DisposeAsync();
            _neural?.Dispose();
            _localAsr?.Dispose();
        }
        catch (Exception ex) { Log.Error("app", "Shutdown error", ex); }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        try { _mutex?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }
}
