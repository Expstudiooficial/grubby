using Gruby.Core.Diagnostics;

namespace Gruby.Core.Gemini.Cascade;

/// <summary>
/// The brain models in order of preference (Hydrogen → Flash → Flash-Lite). When one runs out of quota it rests until its
/// limit resets and the next one takes over; when all are resting, Gemini Live is the last line of defence. Same API key
/// throughout: this is choosing a model, never rotating keys or accounts.
/// </summary>
public sealed class ModelLadder
{
    private readonly object _lock = new();
    private readonly Dictionary<string, (DateTimeOffset until, string why)> _resting = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<IReadOnlyList<string>> _models;
    private string? _lastCurrent;

    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>(from, to, why): to is null when every model is resting (Gemini Live takes over).</summary>
    public event Action<string?, string?, string>? Switched;

    public ModelLadder(Func<IReadOnlyList<string>> models) => _models = models;

    public IReadOnlyList<string> Models => _models();

    /// <summary>The best model that isn't resting, or null when all are.</summary>
    public string? Current
    {
        get
        {
            lock (_lock)
            {
                var now = Now();
                foreach (var m in _models())
                    if (!_resting.TryGetValue(m, out var r) || r.until <= now) return m;
                return null;
            }
        }
    }

    public bool AllResting => Current is null;

    /// <summary>When the first resting model is back (null if none rests).</summary>
    public DateTimeOffset? NextBack { get { lock (_lock) return _resting.Count == 0 ? null : _resting.Values.Min(v => v.until); } }

    /// <summary>A call to <paramref name="model"/> failed: rest it as long as the failure says, and report the switch.</summary>
    public void Failed(string model, GeminiApiException ex)
    {
        var now = Now();
        TimeSpan rest;
        string why;
        if (ex.IsDailyQuotaExhausted) { rest = UntilDailyReset(now); why = "daily limit reached"; }
        else if (ex.IsRateLimit) { rest = Clamp(ex.RetryAfter ?? TimeSpan.FromSeconds(60), 10, 600); why = "per-minute limit reached"; }
        else if (ex.StatusCode == 404) { rest = TimeSpan.FromHours(6); why = "not available for this key"; }
        else if (ex.StatusCode >= 500) { rest = TimeSpan.FromSeconds(20); why = "server error"; }
        else if (ex.IsAuthError) return; // the key itself is the problem: every model would fail the same way
        else { rest = TimeSpan.FromMinutes(2); why = $"error {ex.StatusCode}"; }
        Rest(model, rest, why);
    }

    public void Rest(string model, TimeSpan duration, string why)
    {
        string? before, after;
        lock (_lock)
        {
            before = _lastCurrent ?? Current;
            _resting[model] = (Now() + duration, why);
        }
        after = Current;
        Log.Warn("brain", $"{model}: {why}; resting {duration.TotalMinutes:0.#} min. Now using {after ?? "Gemini Live"}.");
        lock (_lock) _lastCurrent = after;
        if (!string.Equals(before, after, StringComparison.OrdinalIgnoreCase)) Switched?.Invoke(before, after, why);
    }

    /// <summary>Free-tier daily limits reset at midnight Pacific time.</summary>
    internal static TimeSpan UntilDailyReset(DateTimeOffset nowUtc)
    {
        TimeZoneInfo? pt = null;
        try { pt = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"); } catch { }
        try { pt ??= TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time"); } catch { }
        var local = pt is null ? nowUtc.ToOffset(TimeSpan.FromHours(-8)) : TimeZoneInfo.ConvertTime(nowUtc, pt);
        var midnight = new DateTimeOffset(local.Date.AddDays(1), local.Offset);
        var wait = midnight - local;
        return wait < TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : wait + TimeSpan.FromMinutes(2);
    }

    private static TimeSpan Clamp(TimeSpan t, int minS, int maxS) => TimeSpan.FromSeconds(Math.Clamp(t.TotalSeconds, minS, maxS));
}
