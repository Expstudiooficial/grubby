using System.Windows.Threading;
using Gruby.Core.Diagnostics;
using Gruby.Core.Security;

namespace Gruby.App.Ui;

/// <summary>
/// Shows approvals as on-screen dialogs (never voice-only, so a prompt-injected "say yes" can't approve anything).
/// One dialog at a time; cancelled requests (emergency stop, task cancelled) close the dialog as a denial.
/// </summary>
public sealed class WpfConfirmationBroker : IConfirmationBroker
{
    private readonly Dispatcher _dispatcher;
    private readonly SemaphoreSlim _one = new(1, 1);
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(2);
    public event Action<ConfirmationRequest>? Requested;

    public WpfConfirmationBroker(Dispatcher dispatcher) => _dispatcher = dispatcher;

    public async Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            try { Requested?.Invoke(request); } catch { }
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ConfirmDialog? dialog = null;
            await _dispatcher.InvokeAsync(() =>
            {
                dialog = new ConfirmDialog(request, Timeout);
                dialog.Closed += (_, _) => tcs.TrySetResult(dialog.Approved);
                dialog.Show();
                dialog.Activate();
            });
            using var reg = ct.Register(() => _dispatcher.BeginInvoke(() => { dialog?.Close(); tcs.TrySetResult(false); }));
            var ok = await tcs.Task.ConfigureAwait(false);
            Log.Info("permissions", $"{(ok ? "APPROVED" : "DENIED")} by user: {request.Title}");
            return ok;
        }
        finally { _one.Release(); }
    }
}
