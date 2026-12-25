using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace RateLimiting.Redis.Tests;

/// <summary>The sample API with ASP.NET Core's rate-limiting middleware, as a client sees it.</summary>
public sealed class MiddlewareTests(RedisServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WebApplicationFactory<Program> App(string burst = "3", string? connection = null, string failureMode = "FallBackToLocal") =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Redis", connection ?? server.ConnectionString);
            b.UseSetting("RateLimit:PermitLimit", "1");
            b.UseSetting("RateLimit:Period", "00:01:00");
            b.UseSetting("RateLimit:Burst", burst);
            b.UseSetting("RateLimit:FailureMode", failureMode);
            b.UseSetting("RateLimit:RedisTimeoutMilliseconds", "1000");
        });

    private static async Task<List<HttpResponseMessage>> Send(HttpClient client, string apiKey, int count)
    {
        var responses = new List<HttpResponseMessage>();
        for (var i = 0; i < count; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/quote");
            request.Headers.Add("X-Api-Key", apiKey);
            responses.Add(await client.SendAsync(request, Ct));
        }

        return responses;
    }

    [Fact]
    public async Task Over_the_limit_is_429_with_retry_after_and_ratelimit_headers()
    {
        await using var app = App(burst: "3");
        using var client = app.CreateClient();

        var responses = await Send(client, $"key-{Guid.NewGuid():N}", 4);

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests], responses.Select(r => r.StatusCode));
        var rejected = responses[3];
        Assert.InRange(rejected.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60));
        Assert.StartsWith("remaining=0, reset=", rejected.Headers.GetValues("RateLimit").Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_api_key_has_its_own_limit()
    {
        await using var app = App(burst: "1");
        using var client = app.CreateClient();

        var a = await Send(client, $"a-{Guid.NewGuid():N}", 2);
        var b = await Send(client, $"b-{Guid.NewGuid():N}", 1);

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.TooManyRequests, HttpStatusCode.OK], a.Concat(b).Select(r => r.StatusCode));
    }

    [Fact]
    public async Task Two_running_instances_enforce_one_limit_between_them()
    {
        await using var first = App(burst: "4");
        await using var second = App(burst: "4");
        using var firstClient = first.CreateClient();
        using var secondClient = second.CreateClient();
        var key = $"shared-{Guid.NewGuid():N}";

        var responses = new List<HttpResponseMessage>();
        for (var i = 0; i < 4; i++)
        {
            responses.AddRange(await Send(firstClient, key, 1));
            responses.AddRange(await Send(secondClient, key, 1));
        }

        Assert.Equal(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(4, responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task With_redis_down_and_reject_configured_the_api_answers_503()
    {
        await using var down = RedisServer.Unreachable();
        await using var app = App(connection: down.Configuration, failureMode: "Reject");
        using var client = app.CreateClient();

        var response = (await Send(client, "any", 1)).Single();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task With_redis_down_by_default_the_api_keeps_serving_within_a_local_limit()
    {
        await using var down = RedisServer.Unreachable();
        await using var app = App(burst: "2", connection: down.Configuration);
        using var client = app.CreateClient();

        var responses = await Send(client, "any", 3);

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests], responses.Select(r => r.StatusCode));
    }
}
