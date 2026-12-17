using ouRoute.Shared.Models;

namespace ouRoute.Shared.Services;

/// <summary>
/// Sorts DPI strategies either in catalog order or best-first by DeepCheckResult
/// (errors ascending, then average response latency ascending, untested at the end).
/// </summary>
public static class StrategySorter
{
    public static List<DpiStrategy> Sort(
        IReadOnlyList<DpiStrategy> strategies,
        IReadOnlyDictionary<string, DeepCheckResult>? deepCheckResults,
        bool sortByBest)
    {
        if (!sortByBest || deepCheckResults is null || deepCheckResults.Count == 0)
            return [.. strategies];

        return strategies
            .Select((strategy, index) =>
            {
                bool hasResult = deepCheckResults.TryGetValue(strategy.Id, out var res) && res is { TotalChecks: > 0 };
                int untestedBucket = hasResult ? 0 : 1;
                int errors = hasResult ? res!.Errors : int.MaxValue;
                int avgMs = hasResult && res!.AverageLatencyMs > 0 ? res.AverageLatencyMs : int.MaxValue;
                return (strategy, index, untestedBucket, errors, avgMs);
            })
            .OrderBy(x => x.untestedBucket)
            .ThenBy(x => x.errors)
            .ThenBy(x => x.avgMs)
            .ThenBy(x => x.index)
            .Select(x => x.strategy)
            .ToList();
    }
}
