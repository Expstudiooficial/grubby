using Gruby.Core.Diagnostics;

namespace Gruby.Core.Orchestration;

/// <summary>
/// Long-running hands-free jobs that run on their own, without the voice model in the loop every step (playing a chess game,
/// scrolling shorts when they end…). One at a time. Stops on "stop", the emergency stop, or its own end.
/// </summary>
public sealed class Autopilot
{
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private string? _name;
    private string _status = "";

    public string? Current { get { lock (_lock) return _name; } }
    /// <summary>When the running job started (so the request that started it isn't mistaken for a "stop").</summary>
    public DateTimeOffset StartedAt { get; private set; }
    public string Status { get { lock (_lock) return _status; } }

    /// <summary>(name)</summary>
    public event Action<string>? Started;
    /// <summary>(name, how it ended)</summary>
    public event Action<string, string>? Ended;
    /// <summary>The running job's status line changed (also fired on start and end), for the UI.</summary>
    public event Action? Changed;
    /// <summary>Something Gruby should know/say (game over, stuck…).</summary>
    public event Action<string>? Report;

    /// <summary>Start <paramref name="job"/> (replacing any running one). The job gets a token and a status setter.</summary>
    public void Start(string name, Func<CancellationToken, Action<string>, Task<string>> job)
    {
        Stop("replaced by " + name);
        var cts = new CancellationTokenSource();
        lock (_lock) { _cts = cts; _name = name; _status = "starting"; StartedAt = DateTimeOffset.Now; }
        Started?.Invoke(name);
        Changed?.Invoke();
        _ = Task.Run(async () =>
        {
            string how;
            try { how = await job(cts.Token, s => { bool changed; lock (_lock) { changed = ReferenceEquals(_cts, cts) && _status != s; if (changed) _status = s; } if (changed) Changed?.Invoke(); }).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; } // Stop() already reported it
            catch (Exception ex) { how = "failed: " + ex.Message; Log.Warn("autopilot", $"{name} failed: {ex}"); }
            bool mine;
            lock (_lock) { mine = ReferenceEquals(_cts, cts); if (mine) { _cts = null; _name = null; } }
            if (mine) { Ended?.Invoke(name, how); Changed?.Invoke(); }
        });
    }

    public bool Stop(string reason)
    {
        CancellationTokenSource? cts; string? name;
        lock (_lock) { cts = _cts; name = _name; _cts = null; _name = null; }
        if (cts is null) return false;
        cts.Cancel();
        Ended?.Invoke(name!, reason);
        Changed?.Invoke();
        return true;
    }

    public void Tell(string message) => Report?.Invoke(message);
}
