using System.Collections.Concurrent;
using System.Diagnostics;

namespace Gruby.Core.Diagnostics;

public sealed record MetricSummary(string Name, int Count, double LastMs, double MeanMs, double P50Ms, double P95Ms, double MinMs, double MaxMs);

/// <summary>Records real measured latencies (no synthetic numbers). Used by the dashboard and the dev report.</summary>
public static class Metrics
{
    private static readonly ConcurrentDictionary<string, List<double>> Samples = new();
    private static readonly ConcurrentDictionary<string, long> Marks = new();

    public static void Record(string name, double ms)
    {
        var list = Samples.GetOrAdd(name, _ => new List<double>());
        lock (list)
        {
            list.Add(ms);
            if (list.Count > 500) list.RemoveAt(0);
        }
    }

    /// <summary>Remember a start timestamp for a named span.</summary>
    public static void Mark(string name) => Marks[name] = Stopwatch.GetTimestamp();

    /// <summary>Complete a span started with <see cref="Mark"/>; returns elapsed ms or null if not marked.</summary>
    public static double? Complete(string markName, string metricName)
    {
        if (!Marks.TryRemove(markName, out var start)) return null;
        var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Record(metricName, ms);
        return ms;
    }

    public static bool IsMarked(string name) => Marks.ContainsKey(name);

    public static IReadOnlyList<MetricSummary> Summaries()
    {
        var result = new List<MetricSummary>();
        foreach (var (name, list) in Samples)
        {
            double[] arr;
            lock (list) arr = list.ToArray();
            if (arr.Length == 0) continue;
            var sorted = arr.OrderBy(x => x).ToArray();
            result.Add(new MetricSummary(name, arr.Length, arr[^1], arr.Average(),
                Percentile(sorted, 0.5), Percentile(sorted, 0.95), sorted[0], sorted[^1]));
        }
        return result.OrderBy(r => r.Name).ToList();
    }

    public static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        var idx = p * (sorted.Length - 1);
        var lo = (int)Math.Floor(idx);
        var hi = (int)Math.Ceiling(idx);
        return lo == hi ? sorted[lo] : sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
    }

    public static void Reset() { Samples.Clear(); Marks.Clear(); }
}
