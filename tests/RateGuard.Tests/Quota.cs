using RateGuard.Core;

namespace RateGuard.Tests;

internal static class Quota
{
    /// <summary>
    /// The guarantee itself. For every pair of allowed requests, the tokens spent between them (both included) must not
    /// exceed capacity plus what refilled in that time. Checking pairs covers every possible window, not only the whole run.
    /// Returns the largest excess in units; zero or less means the guarantee held.
    /// </summary>
    public static long WorstExcess(BucketLimit limit, IEnumerable<(long AtMicros, int Cost)> allowed)
    {
        // For a window from i to j: spent(i..j) - refill * (t[j] - t[i]) - full. Written with running totals, this is
        // (total[j] - refill * t[j]) - min over i of (total[i-1] - refill * t[i]) - full, which needs one pass.
        var worst = long.MinValue;
        var lowest = long.MaxValue;
        long total = 0;
        long start = -1;
        foreach (var (at, cost) in allowed.OrderBy(a => a.AtMicros))
        {
            start = start < 0 ? at : start;
            var refilled = limit.Refill * (at - start);
            lowest = Math.Min(lowest, total - refilled);
            total += limit.PriceOf(cost);
            worst = Math.Max(worst, total - refilled - lowest - limit.FullLevel);
        }

        return worst;
    }
}
