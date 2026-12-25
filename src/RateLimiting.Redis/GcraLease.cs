using System.Threading.RateLimiting;

namespace RateLimiting.Redis;

/// <summary>Metadata a <see cref="RedisGcraRateLimiter"/> lease carries, beyond the standard RetryAfter and ReasonPhrase.</summary>
public static class GcraMetadata
{
    /// <summary>Requests left in the current burst.</summary>
    public static readonly MetadataName<int> Remaining = MetadataName.Create<int>("RATELIMIT_REMAINING");

    /// <summary>Time until the limit is fully replenished.</summary>
    public static readonly MetadataName<TimeSpan> Reset = MetadataName.Create<TimeSpan>("RATELIMIT_RESET");

    /// <summary>True when Redis was unreachable and the decision was made by the local fallback.</summary>
    public static readonly MetadataName<bool> Degraded = MetadataName.Create<bool>("RATELIMIT_DEGRADED");
}

internal sealed class GcraLease(bool acquired, int remaining, TimeSpan retryAfter, TimeSpan reset, bool degraded, string? reason = null) : RateLimitLease
{
    public static readonly GcraLease NotDecidedSynchronously =
        new(false, 0, TimeSpan.Zero, TimeSpan.Zero, degraded: false, "Redis is consulted asynchronously: use AcquireAsync.");

    public override bool IsAcquired => acquired;

    public override IEnumerable<string> MetadataNames
    {
        get
        {
            yield return GcraMetadata.Remaining.Name;
            yield return GcraMetadata.Reset.Name;
            yield return GcraMetadata.Degraded.Name;
            if (!acquired && retryAfter > TimeSpan.Zero)
            {
                yield return MetadataName.RetryAfter.Name;
            }

            if (reason is not null)
            {
                yield return MetadataName.ReasonPhrase.Name;
            }
        }
    }

    public override bool TryGetMetadata(string metadataName, out object? metadata)
    {
        metadata = metadataName switch
        {
            _ when metadataName == GcraMetadata.Remaining.Name => remaining,
            _ when metadataName == GcraMetadata.Reset.Name => reset,
            _ when metadataName == GcraMetadata.Degraded.Name => degraded,
            _ when metadataName == MetadataName.RetryAfter.Name && !acquired && retryAfter > TimeSpan.Zero => retryAfter,
            _ when metadataName == MetadataName.ReasonPhrase.Name && reason is not null => reason,
            _ => null,
        };
        return metadata is not null;
    }
}
