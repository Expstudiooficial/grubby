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
    /// <param name="respectUser">false = the caller already waited for a pause in the user's input itself (cooperative mode),
    /// so the user moving their mouse doesn't block it.</param>
    public async Task AcquireAsync(string owner, TimeSpan timeout, CancellationToken ct, bool respectUser = true)
    {
        var deadline = DateTimeOffset.Now + timeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            string? reason = null;
            lock (_lock)
            {
                if (ExpiredUnlocked()) { _owner = null; }
                if (respectUser && IsSuspendedByUser) reason = "The user is using the mouse/keyboard right now.";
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

    private int _realInput;
    /// <summary>True while Gruby is driving the real mouse/keyboard (a click, a glide, typing).</summary>
    public bool RealInputActive => Volatile.Read(ref _realInput) > 0;
    public void BeginRealInput() => Interlocked.Increment(ref _realInput);
    public void EndRealInput() => Interlocked.Decrement(ref _realInput);

    /// <summary>
    /// Called by the user-activity monitor when the human moves the mouse or types. Gruby and the user share the PC: this never
    /// cancels Gruby's work. Background actions don't care at all; a real-input action in progress pauses and continues
    /// once the user stops for a moment.
    /// </summary>
    public void OnUserInput()
    {
        lock (_lock) _suspendedUntil = DateTimeOffset.Now + UserGracePeriod;
        if (RealInputActive)
        {
            Log.Debug("desktop", "User input during a real-input action: pausing it until they stop");
            SuspendedByUser?.Invoke();
        }
    }

    private void Notify(string? owner) { try { OwnerChanged?.Invoke(owner); } catch { } }
}

public sealed class DesktopBusyException : Exception
{
    public DesktopBusyException(string message) : base(message) { }
}
