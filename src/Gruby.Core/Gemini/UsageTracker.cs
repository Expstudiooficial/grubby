using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Gruby.Core.Gemini;

public sealed class ModelUsage
{
    public string Model { get; init; } = "";
    public long Requests;
    public long PromptTokens;
    public long ResponseTokens;
    public long ThoughtTokens;
    public long TotalTokens;
    public long RateLimitErrors;
    public long OtherErrors;
    public DateTimeOffset? LastRateLimit;
    public DateTimeOffset? ExhaustedUntil;
    public string? LastQuotaDescription;
    public int LiveSessions;
}

/// <summary>
/// Tracks provider-reported usage per model for the current local day. Numbers come from the API's
/// usageMetadata; nothing here is estimated except where explicitly labelled.
/// </summary>
public sealed class UsageTracker
{
    private ConcurrentDictionary<string, ModelUsage> _byModel = new();
    public DateOnly Day { get; private set; } = DateOnly.FromDateTime(DateTime.Now);
    public event Action? Changed;
    /// <summary>Optional persistence hook (day, usage) called after changes.</summary>
    public Action<DateOnly, ModelUsage>? Persist { get; set; }

    private ModelUsage Get(string model)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (today != Day)
        {
            Day = today;
            _byModel = new ConcurrentDictionary<string, ModelUsage>();
        }
        model = model.StartsWith("models/") ? model[7..] : model;
        return _byModel.GetOrAdd(model, m => new ModelUsage { Model = m });
    }

    public void Seed(ModelUsage u) => _byModel[u.Model] = u;

    // ------------------------------------------------------------------ rolling tokens-per-minute window
    // Input (prompt) tokens are what Gemini's TPM limits count. Every Live turn and every worker step re-reads
    // its whole context, so this is the number that runs out first on the free tier.
    private readonly object _windowLock = new();
    private readonly Queue<(DateTimeOffset time, string model, long tokens)> _window = new();
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.Now;

    private void RecordInputTokens(string model, long tokens)
    {
        if (tokens <= 0) return;
        model = model.StartsWith("models/") ? model[7..] : model;
        lock (_windowLock) { _window.Enqueue((Clock(), model, tokens)); TrimWindow(); }
    }

    private void TrimWindow()
    {
        var cutoff = Clock() - TimeSpan.FromMinutes(1);
        while (_window.Count > 0 && _window.Peek().time < cutoff) _window.Dequeue();
    }

    /// <summary>Most recent single input-token report for a model (≈ what the next turn will cost).</summary>
    public long LastLivePromptTokens(string model)
    {
        model = model.StartsWith("models/") ? model[7..] : model;
        lock (_windowLock) return _window.LastOrDefault(w => w.model == model).tokens;
    }

    /// <summary>Input tokens reported for <paramref name="model"/> in the last 60 seconds.</summary>
    public long InputTokensLastMinute(string model)
    {
        model = model.StartsWith("models/") ? model[7..] : model;
        lock (_windowLock) { TrimWindow(); return _window.Where(w => w.model == model).Sum(w => w.tokens); }
    }

    /// <summary>How long until spending <paramref name="estimate"/> more input tokens keeps the model under
    /// <paramref name="budgetPerMinute"/>. Zero when it already fits (or the budget is 0 = unguarded).</summary>
    public TimeSpan DelayForBudget(string model, long estimate, long budgetPerMinute)
    {
        if (budgetPerMinute <= 0) return TimeSpan.Zero;
        model = model.StartsWith("models/") ? model[7..] : model;
        lock (_windowLock)
        {
            TrimWindow();
            var entries = _window.Where(w => w.model == model).ToList();
            long used = entries.Sum(w => w.tokens);
            if (used + estimate <= budgetPerMinute) return TimeSpan.Zero;
            // Wait until enough of the oldest entries age out of the window.
            long mustFree = used + Math.Min(estimate, budgetPerMinute) - budgetPerMinute;
            long freed = 0;
            foreach (var e in entries)
            {
                freed += e.tokens;
                if (freed >= mustFree)
                {
                    var wait = e.time + TimeSpan.FromMinutes(1) - Clock();
                    return wait > TimeSpan.Zero ? wait + TimeSpan.FromMilliseconds(250) : TimeSpan.Zero;
                }
            }
            return TimeSpan.FromMinutes(1);
        }
    }

    /// <summary>Waits (at most ~1 minute per call) until the estimate fits the per-minute budget.</summary>
    public async Task WaitForBudgetAsync(string model, long estimate, long budgetPerMinute, CancellationToken ct, Action<TimeSpan>? onWait = null)
    {
        var delay = DelayForBudget(model, estimate, budgetPerMinute);
        if (delay <= TimeSpan.Zero) return;
        if (delay > TimeSpan.FromSeconds(65)) delay = TimeSpan.FromSeconds(65);
        onWait?.Invoke(delay);
        await Task.Delay(delay, ct).ConfigureAwait(false);
    }

    public void RecordRest(string model, JsonObject? usageMetadata)
    {
        var u = Get(model);
        Interlocked.Increment(ref u.Requests);
        Apply(u, usageMetadata);
        Notify(u);
    }

    public void RecordLiveSessionStart(string model)
    {
        var u = Get(model);
        Interlocked.Increment(ref u.Requests);
        Interlocked.Increment(ref u.LiveSessions);
        Notify(u);
    }

    public void RecordLiveUsage(string model, JsonObject? usageMetadata)
    {
        var u = Get(model);
        Apply(u, usageMetadata);
        Notify(u);
    }

    private void Apply(ModelUsage u, JsonObject? m)
    {
        if (m is null) return;
        long Read(string k) => m[k] is JsonValue v ? (v.TryGetValue<long>(out var x) ? x : v.TryGetValue<int>(out var i) ? i : 0) : 0;
        Interlocked.Add(ref u.PromptTokens, Read("promptTokenCount"));
        RecordInputTokens(u.Model, Read("promptTokenCount"));
        Interlocked.Add(ref u.ResponseTokens, Read("candidatesTokenCount") + Read("responseTokenCount"));
        Interlocked.Add(ref u.ThoughtTokens, Read("thoughtsTokenCount"));
        Interlocked.Add(ref u.TotalTokens, Read("totalTokenCount"));
    }

    public void RecordError(string model, GeminiApiException ex)
    {
        var u = Get(model);
        if (ex.IsRateLimit)
        {
            Interlocked.Increment(ref u.RateLimitErrors);
            u.LastRateLimit = DateTimeOffset.Now;
            var q = ex.QuotaViolations.FirstOrDefault();
            if (q is not null) u.LastQuotaDescription = $"{q.QuotaId ?? q.QuotaMetric} (limit {q.QuotaValue ?? "?"})";
            if (ex.IsDailyQuotaExhausted)
            {
                // Gemini daily quotas reset at midnight Pacific time.
                u.ExhaustedUntil = NextPacificMidnight();
            }
            else if (ex.RetryAfter is { } ra)
            {
                u.ExhaustedUntil = DateTimeOffset.Now + ra;
            }
        }
        else Interlocked.Increment(ref u.OtherErrors);
        Notify(u);
    }

    public bool IsExhausted(string model, out DateTimeOffset until)
    {
        var u = Get(model);
        until = u.ExhaustedUntil ?? default;
        return u.ExhaustedUntil is { } t && t > DateTimeOffset.Now;
    }

    public IReadOnlyList<ModelUsage> Snapshot() => _byModel.Values.OrderBy(v => v.Model).ToList();

    private void Notify(ModelUsage u)
    {
        try { Persist?.Invoke(Day, u); } catch { }
        try { Changed?.Invoke(); } catch { }
    }

    public static DateTimeOffset NextPacificMidnight()
    {
        TimeZoneInfo tz;
        try { tz = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"); }
        catch
        {
            try { tz = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time"); }
            catch { return DateTimeOffset.Now.AddHours(24); }
        }
        var nowPt = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz);
        var midnight = new DateTime(nowPt.Year, nowPt.Month, nowPt.Day).AddDays(1);
        return new DateTimeOffset(midnight, tz.GetUtcOffset(midnight));
    }
}
