// Measures the cost of one rate-limit decision: the round trip plus the Lua script.
//
//   dotnet run -c Release --project tools/RateLimiting.Benchmark                       # Garnet, in this process
//   dotnet run -c Release --project tools/RateLimiting.Benchmark -- localhost:6379     # an existing Redis
//
// Each worker asks for permits on its own key with a limit too high to reject, so every call runs the full script.
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Garnet;
using RateLimiting.Redis;
using StackExchange.Redis;

var duration = TimeSpan.FromSeconds(10);
GarnetServer? garnet = null;
string target;
string connection;
if (args.Length > 0)
{
    connection = args[0];
    target = $"Redis at {connection}";
}
else
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    garnet = new GarnetServer(["--port", port.ToString(CultureInfo.InvariantCulture), "--bind", "127.0.0.1", "--lua"]);
    garnet.Start();
    connection = $"127.0.0.1:{port}";
    target = "Garnet 1.1.10 in the same process (loopback)";
}

await using var redis = await ConnectionMultiplexer.ConnectAsync(connection);
Console.WriteLine($"Target: {target}; {Environment.ProcessorCount} logical CPUs; .NET {Environment.Version}; {duration.TotalSeconds:0}s per run");
Console.WriteLine();
Console.WriteLine("| Concurrent callers | Decisions/s | p50 | p99 |");
Console.WriteLine("|---:|---:|---:|---:|");

foreach (var callers in new[] { 1, 16, 64 })
{
    var options = new GcraOptions { PermitLimit = 1_000_000, Period = TimeSpan.FromSeconds(1), Burst = 1_000_000, KeyPrefix = $"bench:{Guid.NewGuid():N}" };
    var limiters = Enumerable.Range(0, callers).Select(i => new RedisGcraRateLimiter($"caller-{i}", options, redis)).ToArray();

    // Warm up the connection and the script cache.
    for (var i = 0; i < 1_000; i++)
    {
        using var _ = await limiters[0].AcquireAsync(1);
    }

    var latencies = new List<double>[callers];
    using var stop = new CancellationTokenSource(duration);
    var total = Stopwatch.StartNew();
    await Task.WhenAll(Enumerable.Range(0, callers).Select(async i =>
    {
        var mine = latencies[i] = new List<double>(200_000);
        while (!stop.IsCancellationRequested)
        {
            var start = Stopwatch.GetTimestamp();
            using var lease = await limiters[i].AcquireAsync(1);
            mine.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
            if (!lease.IsAcquired || lease.TryGetMetadata(GcraMetadata.Degraded, out var degraded) && degraded)
            {
                throw new InvalidOperationException("The benchmark must not be rejected or fall back.");
            }
        }
    }));
    total.Stop();

    var all = latencies.SelectMany(l => l).Order().ToArray();
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"| {callers} | {all.Length / total.Elapsed.TotalSeconds:N0} | {all[all.Length / 2] / 1000:0.00} ms | {all[(int)(all.Length * 0.99)] / 1000:0.00} ms |"));

    foreach (var limiter in limiters)
    {
        limiter.Dispose();
    }
}

garnet?.Dispose();
