using ApiRateLimiter.RateLimiting;
using Microsoft.Extensions.Time.Testing;

namespace ApiRateLimiter.Tests;

public class MemoryBucketStoreTests
{
    private readonly FakeTimeProvider _clock = new();

    private static Decision Consume(MemoryBucketStore store, string org, Limit limit)
    {
        var decision = store.ConsumeAsync([new LimitCheck(new BucketKey(org, "total"), limit)], default);
        Assert.True(decision.IsCompletedSuccessfully);
        return decision.Result;
    }

    [Fact]
    public void Parallel_requests_never_get_more_than_the_limit()
    {
        using var store = new MemoryBucketStore(_clock);
        var limit = new Limit(50_000);
        var allowed = 0;
        Parallel.For(0, 200_000, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ =>
        {
            if (Consume(store, "org", limit).Allowed) Interlocked.Increment(ref allowed);
        });
        Assert.Equal(50_000, allowed);
    }

    [Fact]
    public void Sweep_drops_refilled_buckets_and_keeps_ones_still_in_use()
    {
        using var store = new MemoryBucketStore(_clock);
        for (var i = 0; i < 1000; i++) Consume(store, $"org{i}", new Limit(60));
        for (var i = 0; i < 10; i++) Consume(store, "busy", new Limit(1, Burst: 10));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, store.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)] // Leaves fractional tokens behind, where float error shows up.
    [InlineData(333)]
    public void Rounding_never_rejects_a_client_that_waited_the_exact_retry_time(int msBetweenRequests)
    {
        for (var perMinute = 1; perMinute <= 600; perMinute++)
        {
            using var store = new MemoryBucketStore(_clock);
            var limit = new Limit(perMinute, Burst: 3);
            for (var i = 0; i < 12; i++)
            {
                var decision = Consume(store, "org", limit);
                if (decision.Allowed)
                {
                    _clock.Advance(TimeSpan.FromMilliseconds(msBetweenRequests));
                    continue;
                }
                _clock.Advance(decision.States[0].RetryAfter);
                Assert.True(Consume(store, "org", limit).Allowed, $"perMinute={perMinute}, attempt={i}");
            }
        }
    }
}
