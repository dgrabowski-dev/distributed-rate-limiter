# Distributed rate limiter for ASP.NET Core on Redis

[![CI](https://github.com/dgrabowski-dev/distributed-rate-limiter/actions/workflows/ci.yml/badge.svg)](https://github.com/dgrabowski-dev/distributed-rate-limiter/actions/workflows/ci.yml)

ASP.NET Core's built-in rate limiters count in memory, so with three instances behind a load balancer a client gets three times its limit. I wrote this library to fix that: it keeps the count in Redis, so every instance enforces **one** limit per key. It plugs into the standard `Microsoft.AspNetCore.RateLimiting` middleware as a `System.Threading.RateLimiting.RateLimiter`.

```csharp
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect("redis:6379,abortConnect=false,asyncTimeout=250"));
builder.Services.AddRateLimiter(options =>
{
    options.AddRedisGcraPolicy("per-client",
        http => http.Request.Headers["X-Api-Key"].ToString(),
        limit => { limit.PermitLimit = 10; limit.Period = TimeSpan.FromSeconds(1); limit.Burst = 20; });
    options.OnRejected = AspNetCoreExtensions.WriteRejectionAsync;   // 429 + Retry-After + RateLimit header
});
app.MapGet("/quote", ...).RequireRateLimiting("per-client");
```

## How it works

The main choices I made, and why:

```mermaid
sequenceDiagram
    participant C as Client
    participant A as API instance 1..N
    participant R as Redis
    C->>A: GET /quote (X-Api-Key: k)
    A->>R: EVALSHA gcra.lua  key=ratelimit:per-client:k
    Note over R: TIME → now<br/>GET tat<br/>allowed if tat + cost − burst ≤ now<br/>SET tat PX ttl (only if allowed)
    R-->>A: allowed, remaining, retry_after, reset
    A-->>C: 200, or 429 with Retry-After
```

- **One round trip, atomic.** I made the decision a single Lua script, so concurrent requests from different instances can't read the same count and both pass. One of my tests sends 300 requests at once against a burst of 50 and gets exactly 50 through.
- **GCRA, not a fixed window.** One number per key: the "theoretical arrival time". It allows a burst, then exactly the configured rate, with no double burst at window boundaries and no per-request list like a sliding log.
- **Redis's clock, not the instances'.** The script reads `TIME` on the server, so clock skew between app servers cannot hand out extra permits.
- **Rejected requests are free.** Nothing is written for a rejection, so a client hammering while limited gets its next permit on schedule.
- **Keys expire** as soon as they would be back to full capacity, so memory is bounded by active clients.
- **Redis down?** By default each instance falls back to the same algorithm in memory, so the API keeps working at up to N times the limit until Redis is back, and logs it once. `FailureMode = Reject` returns 503 instead, for limits that protect something that must not be overrun.

## What the tests prove

21 tests. I wanted the integration tests to hit a real server without forcing anyone to install Docker, so by default they use **Garnet** (Microsoft's Redis-compatible server) in the test process, so they need no Docker. CI also runs them against **Redis 7.4 through Testcontainers**.

| Test | Shows |
|---|---|
| `Concurrent_requests_never_exceed_the_burst` | 300 simultaneous calls, burst 50 → exactly 50 allowed |
| `Two_application_instances_share_one_limit` | two connections, one key → 10 allowed, not 20 |
| `Two_running_instances_enforce_one_limit_between_them` | two in-memory copies of the API, requests alternating → one shared limit |
| `Over_the_limit_is_429_with_retry_after_and_ratelimit_headers` | the client-visible contract |
| `Rejected_requests_do_not_use_up_capacity`, `There_is_no_boundary_burst_like_a_fixed_window` | the algorithm, with exact times |
| `Without_redis_it_falls_back…`, `…can_reject_instead`, `With_redis_down…503` | the failure modes |

## Cost of a decision (measured)

I measured this with `tools/RateLimiting.Benchmark`: each caller acquires permits as fast as it can for 10 s, never rejected, so every call runs the full script.

| Concurrent callers | Decisions/s | p50 | p99 |
|---:|---:|---:|---:|
| 1 | 13,248 | 0.07 ms | 0.18 ms |
| 16 | 72,816 | 0.20 ms | 0.50 ms |
| 64 | 107,994 | 0.56 ms | 1.38 ms |

**Read these carefully.** I measured them against **Garnet 1.1.10 in the same process** over loopback, on a Ryzen 7 2700X (16 logical CPUs) with .NET 9, so the server and the client share a CPU and there is no network. They show the client side and the script are cheap. They are **not** Redis numbers and say nothing about a network hop, which in a real deployment dominates: expect a decision to cost roughly one Redis round trip. To measure your own setup: `dotnet run -c Release --project tools/RateLimiting.Benchmark -- your-redis:6379`.

## Load test (k6)

`docker compose up --build` starts Redis, **two** instances of the sample API and nginx round-robining between them. `k6 run load/k6-rate-limit.js` then sends 400 requests/s from 20 API keys, twice what the limit allows. Its thresholds fail the run if any response is not 200 or 429, if the number of allowed requests is more than 5% away from 20 keys × (10/s × 60 s + burst 20) = 12,400 in either direction (too many means the limit leaks, too few that it rejects requests it should allow), or if p99 latency of allowed requests exceeds 50 ms. CI runs it on every push.

My run from a cold start, on a Ryzen 7 2700X with Docker Desktop (k6 inside the compose network):

| Requests | Allowed | Expected maximum | p99 (allowed) | Max |
|---:|---:|---:|---:|---:|
| 24,000 at 400/s | 12,370 | 12,400 | 2.5 ms | 207 ms |

Both instances together let through 99.8% of what one shared limit allows, and never more. The load test caught a real bug of mine before it passed: the sample created its Redis connection on the first rate-limited request, with a blocking `Connect`, so a cold instance hit by 400 requests/s stalled for about 6 seconds while the thread pool grew. I changed it to connect at startup, before taking traffic.

## Run it

```bash
dotnet test                                                   # Garnet in process, no Docker
RATELIMIT_TEST_SERVER=redis dotnet test                       # Redis 7.4 via Testcontainers
RATELIMIT_TEST_SERVER=localhost:6379 dotnet test              # your own Redis
dotnet run -c Release --project tools/RateLimiting.Benchmark
```

## Known limitations

- **`AttemptAcquire` never acquires.** Asking Redis synchronously would block a thread per request, so the synchronous path returns "not acquired" with a reason. ASP.NET Core's middleware tries it and then awaits `AcquireAsync`, so it works there; other callers must use `AcquireAsync`.
- **No queueing.** A request over the limit is rejected at once; it does not wait for a permit.
- **Redis Cluster:** each key is one slot, so the script should work, but I haven't tested it on a cluster.
- **The fallback is per instance.** During a Redis outage the effective limit is N times the configured one.
- **Every decision is a round trip.** For very high request rates per key, a local pre-check or a token lease would cut Redis traffic. I haven't built that.

## Licence

MIT
