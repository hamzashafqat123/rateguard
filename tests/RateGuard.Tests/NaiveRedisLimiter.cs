using RateGuard.Core;
using StackExchange.Redis;

namespace RateGuard.Tests;

/// <summary>
/// The obvious limiter, kept only to show why it is wrong: same arithmetic, same server, but read and write are two
/// separate commands. Another server can read in between and spend the same tokens.
/// </summary>
internal sealed class NaiveRedisLimiter(IDatabase db)
{
    public async Task<RateDecision> SpendAsync(string key, BucketLimit limit)
    {
        var saved = await db.HashGetAsync(key, ["level", "at"]);
        BucketState? state = saved[0].IsNull ? null : new BucketState((long)saved[0], (long)saved[1]);
        var now = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond;

        var (next, decision) = TokenBucket.Spend(limit, state, now, 1);
        if (decision.Allowed)
        {
            await db.HashSetAsync(key, [new("level", next.Level), new("at", next.AtMicros)]);
        }

        return decision;
    }
}
