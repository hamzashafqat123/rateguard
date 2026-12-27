using System.Reflection;
using RateGuard.Core;
using RateGuard.Redis;
using StackExchange.Redis;

namespace RateGuard.Tests;

/// <summary>
/// A retry is only safe when the first attempt certainly did not run. These tests fake the driver, because a real server
/// cannot be told to spend a token and then report an error.
/// </summary>
public class RetryTests
{
    private static readonly BucketLimit HundredOnly = new(100, 1, TimeSpan.FromHours(1));

    [Theory]
    [InlineData("ERR the connection broke after the script ran")]
    [InlineData("READONLY You can't write against a read only replica.")]
    [InlineData("ERR NOSCRIPT mentioned somewhere else")]
    public async Task An_error_that_might_mean_the_script_ran_is_never_retried(string error)
    {
        var calls = new List<string>();
        var limiter = new RedisRateLimiter(FakeRedis(calls, error));

        await Assert.ThrowsAsync<LimiterUnavailableException>(async () => await limiter.SpendAsync("k", HundredOnly));

        Assert.Equal([nameof(IDatabase.ScriptEvaluateAsync)], calls);
    }

    [Fact]
    public async Task A_missing_script_is_sent_again_once()
    {
        var calls = new List<string>();
        var limiter = new RedisRateLimiter(FakeRedis(calls, "NOSCRIPT No matching script. Please use EVAL."));

        var decision = await limiter.SpendAsync("k", HundredOnly);

        Assert.True(decision.Allowed);
        Assert.Equal([nameof(IDatabase.ScriptEvaluateAsync), nameof(IDatabase.ExecuteAsync)], calls);
    }

    private static IConnectionMultiplexer FakeRedis(List<string> calls, string error)
    {
        var database = Fake<IDatabase>(method =>
        {
            calls.Add(method);
            return method == nameof(IDatabase.ScriptEvaluateAsync)
                ? Task.FromException<RedisResult>(new RedisServerException(error))
                : Task.FromResult(RedisResult.Create([1L, HundredOnly.FullLevel - HundredOnly.PriceOf(1), 1L, 1L]));
        });
        return Fake<IConnectionMultiplexer>(_ => database);
    }

    private static T Fake<T>(Func<string, object> answer) where T : class
    {
        var fake = DispatchProxy.Create<T, Proxy>();
        ((Proxy)(object)fake).Answer = answer;
        return fake;
    }

    public class Proxy : DispatchProxy
    {
        public Func<string, object> Answer { get; set; } = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args) => Answer(method!.Name);
    }
}
