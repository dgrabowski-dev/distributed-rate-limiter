using System.Threading.RateLimiting;
using StackExchange.Redis;

namespace RateLimiting.Redis.Tests;

/// <summary>The Lua script on a real server (Garnet or Redis, see <see cref="RedisServer"/>).</summary>
public sealed class RedisLimiterTests(RedisServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private RedisGcraRateLimiter Limiter(string key, int limit = 10, int burst = 5, TimeSpan? period = null, IConnectionMultiplexer? redis = null, RedisFailureMode mode = RedisFailureMode.FallBackToLocal) =>
        new(key, new GcraOptions { PermitLimit = limit, Burst = burst, Period = period ?? TimeSpan.FromSeconds(1), KeyPrefix = $"test:{Guid.NewGuid():N}", FailureMode = mode }, redis ?? server.Connection);

    [Fact]
    public async Task The_burst_is_allowed_then_requests_are_rejected_with_a_retry_after()
    {
        using var limiter = Limiter("client", limit: 10, burst: 5);

        var remaining = new List<int>();
        for (var i = 0; i < 5; i++)
        {
            using var lease = await limiter.AcquireAsync(1, Ct);
            Assert.True(lease.IsAcquired, $"request {i + 1} of the burst on {server.Name}");
            remaining.Add(lease.TryGetMetadata(GcraMetadata.Remaining, out var r) ? r : -1);
        }

        using var rejected = await limiter.AcquireAsync(1, Ct);
        Assert.False(rejected.IsAcquired);
        Assert.True(rejected.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter));
        Assert.InRange(retryAfter, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(100)); // one interval at most
        Assert.Equal([4, 3, 2, 1, 0], remaining);
    }

    [Fact]
    public async Task Concurrent_requests_never_exceed_the_burst()
    {
        using var limiter = Limiter("busy", limit: 1, burst: 50, period: TimeSpan.FromMinutes(1));

        var leases = await Task.WhenAll(Enumerable.Range(0, 300).Select(_ => limiter.AcquireAsync(1, Ct).AsTask()));

        Assert.Equal(50, leases.Count(l => l.IsAcquired)); // the script is atomic: no lost updates under contention
        foreach (var lease in leases)
        {
            lease.Dispose();
        }
    }

    [Fact]
    public async Task Two_application_instances_share_one_limit()
    {
        await using var otherInstance = await ConnectionMultiplexer.ConnectAsync(server.ConnectionString);
        var options = new GcraOptions { PermitLimit = 1, Burst = 10, Period = TimeSpan.FromMinutes(1), KeyPrefix = $"test:{Guid.NewGuid():N}" };
        using var first = new RedisGcraRateLimiter("shared", options, server.Connection);
        using var second = new RedisGcraRateLimiter("shared", options, otherInstance);

        var allowed = 0;
        for (var i = 0; i < 10; i++)
        {
            using var a = await first.AcquireAsync(1, Ct);
            using var b = await second.AcquireAsync(1, Ct);
            allowed += (a.IsAcquired ? 1 : 0) + (b.IsAcquired ? 1 : 0);
        }

        Assert.Equal(10, allowed); // not 20: the limit is per key, not per instance
    }

    [Fact]
    public async Task Keys_are_limited_independently()
    {
        using var alice = Limiter("alice", burst: 1);
        using var bob = Limiter("bob", burst: 1);

        using var a1 = await alice.AcquireAsync(1, Ct);
        using var a2 = await alice.AcquireAsync(1, Ct);
        using var b1 = await bob.AcquireAsync(1, Ct);

        Assert.Equal((true, false, true), (a1.IsAcquired, a2.IsAcquired, b1.IsAcquired));
    }

    [Fact]
    public async Task Capacity_returns_at_the_configured_rate()
    {
        using var limiter = Limiter("refill", limit: 20, burst: 2); // one permit per 50 ms
        for (var i = 0; i < 2; i++)
        {
            using var _ = await limiter.AcquireAsync(1, Ct);
        }

        using (var empty = await limiter.AcquireAsync(1, Ct))
        {
            Assert.False(empty.IsAcquired);
        }

        await Task.Delay(TimeSpan.FromMilliseconds(130), Ct); // 2.6 intervals: 2 permits back
        using var again1 = await limiter.AcquireAsync(1, Ct);
        using var again2 = await limiter.AcquireAsync(1, Ct);
        using var again3 = await limiter.AcquireAsync(1, Ct);
        Assert.Equal((true, true, false), (again1.IsAcquired, again2.IsAcquired, again3.IsAcquired));
    }

    [Fact]
    public async Task Keys_expire_once_they_no_longer_matter()
    {
        var prefix = $"test:{Guid.NewGuid():N}";
        using var limiter = new RedisGcraRateLimiter("ttl", new GcraOptions { PermitLimit = 10, Burst = 5, KeyPrefix = prefix }, server.Connection);

        using var _ = await limiter.AcquireAsync(1, Ct);
        var ttl = await server.Connection.GetDatabase().KeyTimeToLiveAsync($"{prefix}:ttl");

        Assert.NotNull(ttl);
        Assert.InRange(ttl.Value, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(100)); // one interval: then the key is as good as new
    }

    [Fact]
    public void AttemptAcquire_does_not_block_on_redis()
    {
        using var limiter = Limiter("sync");

        using var lease = limiter.AttemptAcquire(1);

        Assert.False(lease.IsAcquired);
        Assert.True(lease.TryGetMetadata(MetadataName.ReasonPhrase, out var reason));
        Assert.Contains("AcquireAsync", reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Asking_for_more_than_the_burst_is_an_error_not_a_permanent_rejection()
    {
        using var limiter = Limiter("big", burst: 5);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await limiter.AcquireAsync(6, Ct));
    }

    [Fact]
    public async Task Without_redis_it_falls_back_to_a_local_limit_with_the_same_rate()
    {
        await using var down = RedisServer.Unreachable();
        using var limiter = Limiter("down", burst: 3, redis: down);

        var results = new List<bool>();
        for (var i = 0; i < 5; i++)
        {
            using var lease = await limiter.AcquireAsync(1, Ct);
            results.Add(lease.IsAcquired);
            Assert.True(lease.TryGetMetadata(GcraMetadata.Degraded, out var degraded) && degraded);
        }

        Assert.Equal([true, true, true, false, false], results);
    }

    [Fact]
    public async Task Without_redis_it_can_reject_instead()
    {
        await using var down = RedisServer.Unreachable();
        using var limiter = Limiter("down-strict", redis: down, mode: RedisFailureMode.Reject);

        using var lease = await limiter.AcquireAsync(1, Ct);

        Assert.False(lease.IsAcquired);
        Assert.True(lease.TryGetMetadata(MetadataName.ReasonPhrase, out var reason));
        Assert.Equal("Rate limiter unavailable.", reason);
    }
}
