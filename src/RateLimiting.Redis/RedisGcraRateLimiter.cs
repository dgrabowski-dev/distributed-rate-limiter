using System.Diagnostics;
using System.Reflection;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace RateLimiting.Redis;

/// <summary>
/// A rate limiter whose state lives in Redis, so every instance of an application shares one limit per key.
/// One round trip per decision: a Lua script runs the GCRA atomically using the Redis server's clock.
/// </summary>
/// <remarks>
/// Use <c>AcquireAsync</c>. <c>AttemptAcquire</c> cannot consult Redis
/// without blocking a thread, so it returns a lease that is not acquired. ASP.NET Core's rate-limiting middleware
/// tries AttemptAcquire first and then awaits AcquireAsync, which is the path that decides.
/// </remarks>
public sealed partial class RedisGcraRateLimiter : RateLimiter
{
    private static readonly string Script = LoadScript();

    private readonly IConnectionMultiplexer redis;
    private readonly GcraOptions options;
    private readonly RedisKey key;
    private readonly ILogger logger;
    private readonly TimeProvider clock;
    private readonly Lock fallbackLock = new();
    private readonly long startTicks;
    private long? fallbackTat;
    private long lastUsed;
    private long successful;
    private long failed;
    private int degradedLogged;

    /// <summary>Creates a limiter for one partition key. Usually created per key by <see cref="AspNetCoreExtensions.AddRedisGcraPolicy"/>.</summary>
    /// <param name="partitionKey">What is being limited: an API key, a user id, an IP address.</param>
    /// <param name="options">Rate, burst, key prefix and failure behaviour.</param>
    /// <param name="redis">A shared connection; create one per application, not per limiter.</param>
    /// <param name="logger">Logs when Redis becomes unreachable.</param>
    /// <param name="clock">Time for idle tracking and the local fallback.</param>
    public RedisGcraRateLimiter(string partitionKey, GcraOptions options, IConnectionMultiplexer redis, ILogger? logger = null, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(partitionKey);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(redis);
        options.Validate();

        this.options = options;
        this.redis = redis;
        this.logger = logger ?? NullLogger.Instance;
        this.clock = clock ?? TimeProvider.System;
        key = $"{options.KeyPrefix}:{partitionKey}";
        startTicks = this.clock.GetTimestamp();
        lastUsed = startTicks;
    }

    /// <summary>Lets PartitionedRateLimiter drop limiters for keys not seen for a while; the state stays in Redis.</summary>
    public override TimeSpan? IdleDuration => clock.GetElapsedTime(Interlocked.Read(ref lastUsed));

    /// <inheritdoc/>
    public override RateLimiterStatistics? GetStatistics() => new()
    {
        TotalSuccessfulLeases = Interlocked.Read(ref successful),
        TotalFailedLeases = Interlocked.Read(ref failed),
        CurrentAvailablePermits = 0, // known only to Redis
        CurrentQueuedCount = 0,
    };

    /// <inheritdoc/>
    protected override RateLimitLease AttemptAcquireCore(int permitCount)
    {
        Validate(permitCount);
        return GcraLease.NotDecidedSynchronously;
    }

    /// <inheritdoc/>
    protected override async ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken)
    {
        Validate(permitCount);
        Interlocked.Exchange(ref lastUsed, clock.GetTimestamp());

        if (!redis.IsConnected)
        {
            // Without this, every request would wait for the connect timeout while Redis is down.
            return Count(Degrade(permitCount, "not connected"));
        }

        try
        {
            var result = (RedisResult[])(await redis.GetDatabase()
                .ScriptEvaluateAsync(Script, [key], [options.EmissionIntervalMicroseconds, options.EffectiveBurst, permitCount])
                .WaitAsync(cancellationToken))!;

            Interlocked.Exchange(ref degradedLogged, 0);
            return Count(new GcraLease(
                acquired: (long)result[0] == 1,
                remaining: (int)(long)result[1],
                retryAfter: FromMicroseconds((long)result[2]),
                reset: FromMicroseconds((long)result[3]),
                degraded: false));
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            return Count(Degrade(permitCount, ex.GetType().Name, ex));
        }
    }

    private GcraLease Degrade(int permitCount, string why, Exception? exception = null)
    {
        if (Interlocked.Exchange(ref degradedLogged, 1) == 0)
        {
            LogDegraded(exception, key.ToString(), why, options.FailureMode);
        }

        if (options.FailureMode == RedisFailureMode.Reject)
        {
            return new GcraLease(false, 0, TimeSpan.FromSeconds(1), TimeSpan.Zero, degraded: true, "Rate limiter unavailable.");
        }

        // The same algorithm in memory: per instance, so N instances allow up to N times the limit until Redis returns.
        Gcra.Decision decision;
        lock (fallbackLock)
        {
            var now = (long)clock.GetElapsedTime(startTicks).TotalMicroseconds;
            decision = Gcra.Decide(fallbackTat, now, options.EmissionIntervalMicroseconds, options.EffectiveBurst, permitCount);
            fallbackTat = decision.NewTat ?? fallbackTat;
        }

        return new GcraLease(decision.Allowed, decision.Remaining, FromMicroseconds(decision.RetryAfterMicroseconds), FromMicroseconds(decision.ResetAfterMicroseconds), degraded: true);
    }

    private GcraLease Count(GcraLease lease)
    {
        Interlocked.Increment(ref lease.IsAcquired ? ref successful : ref failed);
        return lease;
    }

    private void Validate(int permitCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(permitCount);
        if (permitCount > options.EffectiveBurst)
        {
            throw new ArgumentOutOfRangeException(nameof(permitCount), permitCount, $"Cannot ask for more than the burst of {options.EffectiveBurst} permits at once.");
        }
    }

    private static TimeSpan FromMicroseconds(long microseconds) => TimeSpan.FromTicks(microseconds * 10);

    private static string LoadScript()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("RateLimiting.Redis.gcra.lua")
            ?? throw new UnreachableException("gcra.lua is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [LoggerMessage(LogLevel.Warning, "Rate limiter for {Key} cannot reach Redis ({Reason}); {FailureMode} until it is back")]
    private partial void LogDegraded(Exception? exception, string key, string reason, RedisFailureMode failureMode);
}
