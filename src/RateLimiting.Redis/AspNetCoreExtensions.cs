using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace RateLimiting.Redis;

/// <summary>Wiring for ASP.NET Core's rate-limiting middleware.</summary>
public static class AspNetCoreExtensions
{
    /// <summary>
    /// Adds a policy limiting each partition (an API key, a user, an IP address) with a Redis-backed GCRA.
    /// The <see cref="IConnectionMultiplexer"/> comes from the request's services.
    /// </summary>
    /// <param name="options">The rate limiter options being configured.</param>
    /// <param name="policyName">The name endpoints refer to with RequireRateLimiting.</param>
    /// <param name="partitionKey">The key requests are counted under, for example the API key header.</param>
    /// <param name="configure">Rate, burst and failure behaviour.</param>
    public static RateLimiterOptions AddRedisGcraPolicy(this RateLimiterOptions options, string policyName, Func<HttpContext, string> partitionKey, Action<GcraOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(options);
        var settings = new GcraOptions { KeyPrefix = $"ratelimit:{policyName}" };
        configure(settings);
        settings.Validate();

        return options.AddPolicy(policyName, http =>
        {
            var key = partitionKey(http);
            return RateLimitPartition.Get(key, k => new RedisGcraRateLimiter(
                k,
                settings,
                http.RequestServices.GetRequiredService<IConnectionMultiplexer>(),
                http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger<RedisGcraRateLimiter>(),
                http.RequestServices.GetService<TimeProvider>()));
        });
    }

    /// <summary>
    /// Writes a 429 with <c>Retry-After</c> and the IETF <c>RateLimit</c> headers, or a 503 when the limiter was
    /// unavailable and configured to reject. Assign to <see cref="RateLimiterOptions.OnRejected"/>.
    /// </summary>
    public static ValueTask WriteRejectionAsync(OnRejectedContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var response = context.HttpContext.Response;
        var lease = context.Lease;
        var unavailable = lease.TryGetMetadata(GcraMetadata.Degraded, out var degraded) && degraded && lease.TryGetMetadata(MetadataName.ReasonPhrase, out _);
        response.StatusCode = unavailable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status429TooManyRequests;

        if (lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            response.Headers.RetryAfter = Seconds(retryAfter);
        }

        if (lease.TryGetMetadata(GcraMetadata.Remaining, out var remaining) && lease.TryGetMetadata(GcraMetadata.Reset, out var reset))
        {
            response.Headers["RateLimit"] = $"remaining={remaining}, reset={Seconds(reset)}";
        }

        return ValueTask.CompletedTask;
    }

    private static string Seconds(TimeSpan value) => Math.Max(1, (int)Math.Ceiling(value.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
}
