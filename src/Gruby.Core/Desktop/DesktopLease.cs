using Gruby.Core.Diagnostics;

namespace Gruby.Core.Desktop;

/// <summary>
/// Exclusive ownership of mouse/keyboard/foreground window. Only one agent (Gruby Live or one worker task)
/// may drive the desktop at a time. Real user input suspends automation for a grace period.
/// Filesystem/terminal work never needs the lease and runs in parallel.
/// </summary>
public sealed class DesktopLease
{
    private readonly object _lock = new();
    private string? _owner;
    private DateTimeOffset _lastUse;
    private DateTimeOffset _suspendedUntil;
    private readonly TimeSpan _idleRelease;

    public TimeSpan UserGracePeriod { get; set; } = TimeSpan.FromSeconds(1.5);
    public string? Owner { get { lock (_lock) return ExpiredUnlocked() ? null : _owner; } }
    public bool IsSuspendedByUser => DateTimeOffset.Now < _suspendedUntil;
    public event Action<string?>? OwnerChanged;
    public event Action? SuspendedByUser;

    public DesktopLease(TimeSpan? idleRelease = null) => _idleRelease = idleRelease ?? TimeSpan.FromSeconds(15);

    private bool ExpiredUnlocked() => _owner is not null && DateTimeOffset.Now - _lastUse > _idleRelease;

    /// <summary>Wait to acquire (or renew) the lease. Throws <see cref="DesktopBusyException"/> on timeout.</summary>
    public async Task AcquireAsync(string owner, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.Now + timeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            string? reason = null;
            lock (_lock)
            {
                if (ExpiredUnlocked()) { _owner = null; }
                if (IsSuspendedByUser) reason = "The user is using the mouse/keyboard right now.";
                else if (_owner is null || _owner == owner)
                {
                    bool changed = _owner != owner;
                    _owner = owner;
                    _lastUse = DateTimeOffset.Now;
                    if (changed) Notify(owner);
                    return;
                }
                else reason = $"The desktop is being used by {_owner}.";
            }
            if (DateTimeOffset.Now >= deadline) throw new DesktopBusyException(reason!);
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
    }

    public void Touch(string owner)
    {
        lock (_lock) if (_owner == owner) _lastUse = DateTimeOffset.Now;
    }

    public void Release(string owner)
    {
        lock (_lock)
        {
            if (_owner != owner) return;
            _owner = null;
        }
        Notify(null);
    }

    public void ForceRelease()
    {
        lock (_lock) _owner = null;
        Notify(null);
    }

    /// <summary>Called by the user-activity monitor when the human moves the mouse or types.</summary>
    public void OnUserInput()
    {
        bool hadOwner;
        lock (_lock)
        {
            hadOwner = _owner is not null && !ExpiredUnlocked();
            _suspendedUntil = DateTimeOffset.Now + UserGracePeriod;
        }
        if (hadOwner)
        {
            Log.Info("desktop", "User took over the mouse/keyboard; automation paused.");
            SuspendedByUser?.Invoke();
        }
    }

    private void Notify(string? owner) { try { OwnerChanged?.Invoke(owner); } catch { } }
}

public sealed class DesktopBusyException : Exception
{
    public DesktopBusyException(string message) : base(message) { }
}
