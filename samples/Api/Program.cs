using RateLimiting.Redis;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

// One multiplexer for the whole application. AbortOnConnectFail=false lets the app start while Redis is down
// (the limiter falls back); a short AsyncTimeout stops a slow Redis from adding seconds to every request.
builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
{
    var configuration = ConfigurationOptions.Parse(builder.Configuration.GetConnectionString("Redis") ?? "localhost:6379");
    configuration.AbortOnConnectFail = false;
    configuration.AsyncTimeout = builder.Configuration.GetValue("RateLimit:RedisTimeoutMilliseconds", 250);
    configuration.ConnectTimeout = 2_000;
    return ConnectionMultiplexer.Connect(configuration);
});

builder.Services.AddRateLimiter(options =>
{
    // Per API key when there is one, otherwise per client IP.
    options.AddRedisGcraPolicy(
        "per-client",
        http => http.Request.Headers["X-Api-Key"] is { Count: > 0 } apiKey ? $"key:{apiKey}" : $"ip:{http.Connection.RemoteIpAddress}",
        limit => builder.Configuration.GetSection("RateLimit").Bind(limit));
    options.OnRejected = (context, cancellationToken) => AspNetCoreExtensions.WriteRejectionAsync(context, cancellationToken);
});

var app = builder.Build();

// Connect before taking traffic. Created lazily, the blocking Connect runs inside the first rate-limited request
// while every request behind it waits, which under load starves the thread pool for seconds on a cold start.
app.Services.GetRequiredService<IConnectionMultiplexer>();

app.UseRateLimiter();

app.MapGet("/quote", () => Results.Ok(new { quote = "Measure, then optimise.", at = DateTimeOffset.UtcNow }))
    .RequireRateLimiting("per-client");
app.MapGet("/health", () => Results.Ok("Healthy"));

await app.RunAsync();

/// <summary>Visible to WebApplicationFactory.</summary>
public partial class Program;
