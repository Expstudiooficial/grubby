using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Gruby.Core.Security;
using Gruby.Windows.Windowing;

namespace Gruby.App.Ui;

/// <summary>Approval prompt for high-impact actions. Deny is the default (Enter/Esc); Allow needs a click or Alt+A.</summary>
public partial class ConfirmDialog : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _remaining;
    public bool Approved { get; private set; }

    public ConfirmDialog(ConfirmationRequest request, TimeSpan timeout)
    {
        InitializeComponent();
        TitleText.Text = request.Title;
        DetailText.Text = SecretRedactor.Redact(request.Detail);
        RequesterText.Text = request.Requester.StartsWith("task:") ? $"Background task {request.Requester[5..]} · {request.ToolName}" : $"Gruby · {request.ToolName}";
        RiskText.Text = request.Risk.ToString().ToUpperInvariant() + " RISK";
        RiskBadge.Background = new SolidColorBrush(request.Risk >= RiskLevel.Critical ? Color.FromRgb(0xF0, 0x6A, 0x6A) : Color.FromRgb(0xF5, 0xB8, 0x4B));
        _remaining = (int)timeout.TotalSeconds;
        UpdateCountdown();
        _timer.Tick += (_, _) =>
        {
            if (--_remaining <= 0) { _timer.Stop(); Approved = false; Close(); return; }
            UpdateCountdown();
        };
        SourceInitialized += (_, _) => WindowStyles.ExcludeFromCapture(new WindowInteropHelper(this).Handle);
        Loaded += (_, _) => { _timer.Start(); DenyButton.Focus(); };
        Closed += (_, _) => _timer.Stop();
    }

    private void UpdateCountdown() => CountdownText.Text = $"Auto-deny in {_remaining}s";

    private void Allow_Click(object sender, RoutedEventArgs e) { Approved = true; Close(); }
    private void Deny_Click(object sender, RoutedEventArgs e) { Approved = false; Close(); }
}
