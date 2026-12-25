namespace RateLimiting.Redis;

/// <summary>What to do when Redis cannot be reached.</summary>
public enum RedisFailureMode
{
    /// <summary>
    /// Keep serving, limited per instance by an in-memory token bucket with the same rate. With N instances the
    /// effective limit is up to N times higher until Redis is back. Usually right: an outage of the limiter should
    /// not become an outage of the API.
    /// </summary>
    FallBackToLocal,

    /// <summary>Reject every request. For limits that protect something that must not be overrun (an SMS gateway, a payment API).</summary>
    Reject,
}

/// <summary>Settings for one rate limit: <see cref="PermitLimit"/> requests per <see cref="Period"/>, with bursts up to <see cref="Burst"/>.</summary>
public sealed class GcraOptions
{
    /// <summary>Sustained requests allowed per <see cref="Period"/>.</summary>
    public int PermitLimit { get; set; } = 10;

    /// <summary>The period <see cref="PermitLimit"/> applies to.</summary>
    public TimeSpan Period { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Requests that may arrive at once after a quiet spell. Defaults to <see cref="PermitLimit"/>.</summary>
    public int? Burst { get; set; }

    /// <summary>Prefix for Redis keys, so several limits and applications can share a Redis.</summary>
    public string KeyPrefix { get; set; } = "ratelimit";

    /// <summary>What happens when Redis is unreachable or too slow.</summary>
    public RedisFailureMode FailureMode { get; set; } = RedisFailureMode.FallBackToLocal;

    internal int EffectiveBurst => Burst ?? PermitLimit;

    /// <summary>The time one permit costs, in microseconds.</summary>
    internal long EmissionIntervalMicroseconds => Period.Ticks / 10 / PermitLimit;

    internal void Validate()
    {
        if (PermitLimit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(PermitLimit), PermitLimit, "PermitLimit must be at least 1.");
        }

        if (Period <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(Period), Period, "Period must be positive.");
        }

        if (EffectiveBurst < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(Burst), Burst, "Burst must be at least 1.");
        }

        if (EmissionIntervalMicroseconds < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(PermitLimit), PermitLimit, "More than one permit per microsecond cannot be represented.");
        }
    }
}
