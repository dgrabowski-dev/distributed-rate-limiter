namespace RateLimiting.Redis.Tests;

/// <summary>The algorithm itself, with exact times: the C# model that gcra.lua mirrors.</summary>
public sealed class GcraTests
{
    private const long Second = 1_000_000;
    private const long Emission = Second / 10; // 10 per second

    [Fact]
    public void A_full_burst_is_allowed_at_once_and_the_next_request_waits_one_interval()
    {
        long? tat = null;
        for (var i = 0; i < 5; i++)
        {
            var decision = Gcra.Decide(tat, now: 0, Emission, burst: 5, cost: 1);
            Assert.True(decision.Allowed);
            Assert.Equal(4 - i, decision.Remaining);
            tat = decision.NewTat;
        }

        var rejected = Gcra.Decide(tat, now: 0, Emission, burst: 5, cost: 1);
        Assert.False(rejected.Allowed);
        Assert.Equal(Emission, rejected.RetryAfterMicroseconds);
    }

    [Fact]
    public void Rejected_requests_do_not_use_up_capacity()
    {
        long? tat = null;
        for (var i = 0; i < 5; i++)
        {
            tat = Gcra.Decide(tat, 0, Emission, 5, 1).NewTat;
        }

        // A client hammering while limited...
        for (var i = 0; i < 100; i++)
        {
            Assert.False(Gcra.Decide(tat, now: i * 100, Emission, 5, 1).Allowed);
        }

        // ...still gets its next permit exactly one interval after the burst.
        Assert.True(Gcra.Decide(tat, now: Emission, Emission, 5, 1).Allowed);
    }

    [Fact]
    public void Over_a_long_run_the_rate_converges_on_the_limit_plus_the_burst()
    {
        long? tat = null;
        var allowed = 0;
        for (long now = 0; now < 60 * Second; now += 10_000) // a request every 10 ms: 10x the limit, for a minute
        {
            var decision = Gcra.Decide(tat, now, Emission, burst: 20, cost: 1);
            if (decision.Allowed)
            {
                allowed++;
                tat = decision.NewTat;
            }
        }

        Assert.InRange(allowed, (60 * 10) + 20 - 1, (60 * 10) + 20);
    }

    [Fact]
    public void There_is_no_boundary_burst_like_a_fixed_window()
    {
        // A fixed window of 10 per second allows 10 at 0.999s and 10 more at 1.000s: 20 in 1 ms.
        // GCRA with burst 10 allows the first 10 and then one per 100 ms, wherever the "boundary" is.
        long? tat = null;
        var allowed = 0;
        foreach (var now in new long[] { 999_000, 999_100, 999_200, 999_300, 999_400, 999_500, 999_600, 999_700, 999_800, 999_900,
                                         1_000_000, 1_000_100, 1_000_200, 1_000_300, 1_000_400, 1_000_500, 1_000_600, 1_000_700, 1_000_800, 1_000_900 })
        {
            var decision = Gcra.Decide(tat, now, Emission, burst: 10, cost: 1);
            if (decision.Allowed)
            {
                allowed++;
                tat = decision.NewTat;
            }
        }

        Assert.Equal(10, allowed);
    }

    [Fact]
    public void A_request_can_cost_several_permits()
    {
        var first = Gcra.Decide(null, 0, Emission, burst: 10, cost: 4);
        Assert.Equal((true, 6), (first.Allowed, first.Remaining));

        var tooBig = Gcra.Decide(first.NewTat, 0, Emission, burst: 10, cost: 7);
        Assert.False(tooBig.Allowed);
        Assert.Equal(Emission, tooBig.RetryAfterMicroseconds); // one more permit is needed
    }

    [Fact]
    public void Capacity_comes_back_at_the_configured_rate()
    {
        long? tat = null;
        for (var i = 0; i < 10; i++)
        {
            tat = Gcra.Decide(tat, 0, Emission, 10, 1).NewTat;
        }

        var later = Gcra.Decide(tat, now: 350_000, Emission, 10, 1); // 3.5 intervals later: 3 permits back, 1 used now
        Assert.True(later.Allowed);
        Assert.Equal(2, later.Remaining);
    }
}
