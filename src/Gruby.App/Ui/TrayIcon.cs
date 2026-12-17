using Gruby.Core.Orchestration;
using WinForms = System.Windows.Forms;

namespace Gruby.App.Ui;

/// <summary>Notification-area icon: Gruby's always-visible microphone status and menu.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly GrubyHost _host;
    private readonly WinForms.ToolStripMenuItem _mute;

    public TrayIcon(GrubyHost host, Action openDashboard, Action showOverlay, Action quit)
    {
        _host = host;
        using var s = typeof(TrayIcon).Assembly.GetManifestResourceStream("Gruby.App.gruby.ico")!;
        _icon = new WinForms.NotifyIcon { Icon = new System.Drawing.Icon(s), Visible = true, Text = "Gruby" };
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Talk to Gruby", null, (_, _) => { if (host.Brain.IsActive) _ = host.Brain.DeactivateAsync("tray"); else _ = host.Brain.ActivateAsync("tray"); });
        _mute = new WinForms.ToolStripMenuItem("Mute microphone", null, (_, _) =>
        {
            var m = !host.Brain.MicMuted;
            host.Brain.SetMicMuted(m);
            host.Settings.Update(x => x.MicrophoneMuted = m);
            Update();
        });
        menu.Items.Add(_mute);
        var handsOn = new WinForms.ToolStripMenuItem("Hands-on mode (watch Gruby work)") { CheckOnClick = true, Checked = host.Settings.Current.HandsOn };
        handsOn.CheckedChanged += (_, _) => { if (host.Settings.Current.HandsOn != handsOn.Checked) host.Settings.Update(x => x.HandsOn = handsOn.Checked); };
        menu.Opening += (_, _) => handsOn.Checked = host.Settings.Current.HandsOn;
        menu.Items.Add(handsOn);
        menu.Items.Add("Show overlay", null, (_, _) => showOverlay());
        menu.Items.Add("Open Gruby (chat, settings…)", null, (_, _) => openDashboard());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Emergency stop", null, (_, _) => host.KillSwitch.Trigger("tray"));
        menu.Items.Add("Quit Gruby", null, (_, _) => quit());
        _icon.ContextMenuStrip = menu;
        _icon.DoubleClick += (_, _) => openDashboard();
        host.Brain.StateChanged += _ => Update();
        Update();
    }

    public void Update()
    {
        var b = _host.Brain;
        var text = b.MicMuted ? "Gruby · microphone muted"
            : b.IsActive ? "Gruby · LIVE: your voice is being sent to Gemini"
            : _host.Settings.Current.WakeWordEnabled ? "Gruby · listening locally for “Hey Gruby”" : "Gruby · press the hotkey to talk";
        try { _icon.Text = text.Length > 127 ? text[..127] : text; _mute.Checked = b.MicMuted; } catch { }
    }

    public void Balloon(string title, string text) { try { _icon.ShowBalloonTip(4000, title, text, WinForms.ToolTipIcon.Info); } catch { } }

    public void Dispose() { _icon.Visible = false; _icon.Dispose(); }
}
