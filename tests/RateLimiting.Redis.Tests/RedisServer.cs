using System.Net;
using System.Net.Sockets;
using Garnet;
using StackExchange.Redis;
using Testcontainers.Redis;

[assembly: AssemblyFixture(typeof(RateLimiting.Redis.Tests.RedisServer))]

namespace RateLimiting.Redis.Tests;

/// <summary>
/// The server the integration tests run against, chosen by RATELIMIT_TEST_SERVER:
/// <list type="bullet">
/// <item><c>garnet</c> (default): Microsoft's Redis-compatible server, in this process. No Docker needed.</item>
/// <item><c>redis</c>: Redis 7 in Docker via Testcontainers. CI runs both.</item>
/// <item>anything else: a connection string to an existing Redis.</item>
/// </list>
/// </summary>
public sealed class RedisServer : IAsyncLifetime
{
    private GarnetServer? garnet;
    private RedisContainer? container;

    public string ConnectionString { get; private set; } = "";

    public string Name { get; private set; } = "";

    public IConnectionMultiplexer Connection { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var choice = Environment.GetEnvironmentVariable("RATELIMIT_TEST_SERVER") ?? "garnet";
        switch (choice)
        {
            case "garnet":
                var port = FreePort();
                garnet = new GarnetServer(["--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture), "--bind", "127.0.0.1", "--lua"]);
                garnet.Start();
                (ConnectionString, Name) = ($"127.0.0.1:{port}", "Garnet (in process)");
                break;
            case "redis":
                container = new RedisBuilder("redis:7.4-alpine").Build();
                await container.StartAsync();
                (ConnectionString, Name) = (container.GetConnectionString(), "Redis 7.4 (Testcontainers)");
                break;
            default:
                (ConnectionString, Name) = (choice, "Redis (RATELIMIT_TEST_SERVER)");
                break;
        }

        Connection = await ConnectionMultiplexer.ConnectAsync(ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        await Connection.DisposeAsync();
        garnet?.Dispose();
        if (container is not null)
        {
            await container.DisposeAsync();
        }
    }

    /// <summary>A multiplexer that cannot connect: nothing listens on the port.</summary>
    public static IConnectionMultiplexer Unreachable()
    {
        var options = ConfigurationOptions.Parse($"127.0.0.1:{FreePort()}");
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 200;
        return ConnectionMultiplexer.Connect(options);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
