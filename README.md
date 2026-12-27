# RateGuard

A rate limiter for ASP.NET Core 8 that lets several API servers share one quota per client, without letting extra requests through.

[![CI](https://github.com/hamzashafqat123/rateguard/actions/workflows/ci.yml/badge.svg)](https://github.com/hamzashafqat123/rateguard/actions/workflows/ci.yml) [![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

![RateGuard demo page](docs/screenshot.jpg)

This is a reference implementation, built to study one problem properly. It has not run in production.

## What it does

- Gives each client a token bucket in Redis: a burst up to the capacity, then a steady refill. All servers spend from the same bucket.
- Limits routes by named policy, with a cost per route, so an expensive report can use five tokens where a search uses one.
- Answers `429` with `Retry-After`, `RateLimit-*` headers and a problem+json body.
- Keeps working when Redis does not. Each policy chooses to limit locally, let requests through, or refuse them with `503`. A circuit breaker stops requests from queueing behind a dead server.

**The guarantee:** however many servers hit one key at the same moment, the requests allowed in any time window never exceed capacity + refill for that window. It holds while Redis is up and keeps its data. [Limits](#limits) says what happens otherwise.

## Why it's interesting

- **The decision is one step inside Redis.** A [Lua script of about 50 lines](src/RateGuard.Redis/spend.lua) reads the bucket, refills it, spends and saves. No other server can act in between.
- **One clock.** The script reads the Redis server's time, so app servers with different clocks still agree.
- **No rounding.** Levels are whole numbers, in units chosen so that one microsecond refills an exact amount. The C# and Lua versions give identical answers, to the microsecond, and a test checks it.
- **Retries cannot spend twice.** The only error that is retried is `NOSCRIPT`, which proves the script did not run.
- **Mistakes stop the app from starting.** An unknown policy, a cost larger than the bucket or a forgotten `UseRateGuard()` fails at startup instead of silently limiting nothing.

## Architecture

```mermaid
flowchart LR
    C[Clients] --> A1 & A2
    subgraph A1[API server A]
        M1[Middleware] --> G1[Breaker and<br/>failure policy]
        G1 -. store down .-> L1[Local bucket]
    end
    subgraph A2[API server B]
        M2[Middleware] --> G2[Breaker and<br/>failure policy]
        G2 -. store down .-> L2[Local bucket]
    end
    G1 & G2 -- EVALSHA spend.lua --> R[(Redis<br/>one hash per bucket)]
```

| Project | Role |
|---|---|
| `RateGuard.Core` | The bucket arithmetic. No I/O, no clock, no dependencies. Start with [`TokenBucket.cs`](src/RateGuard.Core/TokenBucket.cs). |
| `RateGuard.Redis` | The Lua script and the code that calls it. |
| `RateGuard.AspNetCore` | Middleware, policies, headers, circuit breaker, local fallback. |
| `RateGuard.LocalServer` | Runs Microsoft Garnet, a Redis-protocol server, inside the process. For the demo, benchmark and local tests only. |
| `RateGuard.Demo` | Two web apps and the demo page. |

More detail: [design notes](docs/DESIGN.md) and the decision records for [the atomic script](docs/adr/0001-one-lua-script.md), [whole-number levels](docs/adr/0002-whole-number-levels.md) and [store failure](docs/adr/0003-when-redis-is-down.md).

## Using it

```csharp
builder.Services.AddSingleton<IConnectionMultiplexer>(ConnectionMultiplexer.Connect("redis:6379,abortConnect=false"));
builder.Services.AddRateGuard(
    services => new RedisRateLimiter(services.GetRequiredService<IConnectionMultiplexer>()),
    options =>
    {
        options.ExpectedInstances = 2;
        options.AddPolicy(new RateGuardPolicy("api", new BucketLimit(capacity: 20, refill: 2, period: TimeSpan.FromSeconds(1))));
    });

app.UseRateGuard();
app.MapGet("/search", Search).RequireRateGuard("api");
app.MapGet("/report", Report).RequireRateGuard("api", cost: 5);
```

Clients are identified by signed-in user, or by network address if anonymous. Behind a proxy, set up ASP.NET Core's forwarded headers first, or everyone shares the proxy's address. Set `ClientKey` on a policy to identify clients another way.

## How I know it works

74 tests. All but the four for the retry rule run against a real server, not a mock. Four limiters, each with its own connection, attack one key in parallel.

| Test | Result |
|---|---|
| 2,000 parallel requests, quota of 100, five rounds | Exactly 100 allowed every round |
| 3 seconds of constant demand, quota 20 + 50 per second | Every possible time window stays within the quota. Replayed through a single bucket, the four limiters allow exactly the same number, with steady traffic and after a pause |
| Same arithmetic, but a separate read and write (tests only) | Correct when used alone. With four servers and one request each in flight, it allowed 299 to 339 on a quota of 100 over ten runs |
| RateGuard on a server told not to run scripts atomically | Breaks: 133 to 210 allowed on a quota of 100 over ten runs |

The whole suite passed ten times in a row. I also broke the code on purpose and ran the tests:

| Change | What the tests did |
|---|---|
| Split the script into a read and a write | 6 failed. One round allowed 2,000 instead of 100 |
| Save the bucket without moving its time forward | 3 failed, including the time-window test |
| Remove the cap on refill | 1 failed |
| Let the key expire before the bucket is full | 2 failed |
| Remove the `NOSCRIPT` fallback | 12 failed |
| Retry after any Redis error | 3 failed |
| Let every request through a half-open breaker | 1 failed |

## Benchmark

`dotnet run -c Release --project bench/RateGuard.Bench` on an 8-thread Intel i5-8250U laptop with 8 GB RAM. Client and server (embedded Garnet) share the same CPU and there is no network, so treat these as a rough guide, not as Redis figures.

| Callers | Buckets | Checks per second | p50 | p99 |
|---|---|---|---|---|
| 1 | 1 | 3,676 | 0.249 ms | 0.540 ms |
| 16 | 1 | 29,017 | 0.543 ms | 1.290 ms |
| 64 | 1 | 46,817 | 1.269 ms | 3.312 ms |
| 64 | 10,000 | 45,868 | 1.297 ms | 3.634 ms |

The arithmetic alone takes about 45 ns per decision, so nearly all the cost is the round trip. Results moved by up to about 40% between runs on this laptop.

## Tech stack

C# 12, .NET 8, ASP.NET Core, Redis 5+ (CI uses 7), Lua, StackExchange.Redis, Microsoft Garnet, xUnit, Docker, GitHub Actions.

## API overview (demo app)

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/search` | Costs 1 token |
| GET | `/api/report` | Costs 5 tokens from the same bucket |
| GET | `/api/payments` | Own bucket, refused with 503 if the store is down |
| POST | `/demo/burst` | Sends parallel requests for one client across both servers |
| GET | `/demo/state` | Quotas, servers and circuit breakers |
| POST | `/demo/redis/stop`, `/demo/redis/start` | Really stops or starts the embedded store |
| GET | `/health` | Liveness |

Swagger UI is at `/swagger`. The `/api` routes read the client from an `X-Client-Id` header so the page can play several clients. A real service must not trust such a header.

## Run locally

Needs only the .NET 8 SDK. No Redis, no Docker.

```powershell
dotnet run -c Release --project src/RateGuard.Demo
```

Open http://localhost:8204. The second server listens on 8205. Demo clients start sending traffic when the page opens.

## Run tests

```powershell
dotnet test
```

This uses embedded Garnet. To use a real Redis, set `RATEGUARD_TEST_REDIS` (for example `localhost:6379`) first. CI does both.

## Run with Docker

```powershell
docker compose up --build
```

This starts Redis 7 and two separate app containers. The page is at http://localhost:8204.

## Limits

- **Lost Redis data means a full bucket.** A restart without persistence, a failover to a replica that was behind, or an evicted key can let a client spend its quota again. Set `maxmemory-policy noeviction`.
- **An outage can add extra requests.** Local buckets start full, so a window that includes an outage can allow up to about twice the quota. More if `ExpectedInstances` is lower than the real number of servers, or higher than the capacity.
- **A timed-out check may still have spent tokens.** Under `LimitLocally` or `Allow` the request can then pass on top of that.
- **If the Redis clock jumps back, buckets stop refilling** until it catches up. This refuses too much rather than allowing too much.
- **Changing a policy's period starts new buckets.** During a rolling deploy, old and new servers count separately.
- **Every request costs a round trip to Redis**, and a very busy key is limited by one Redis thread.

## Prior art

- [Redis: token bucket rate limiter](https://redis.io/docs/latest/develop/use-cases/rate-limiter/) and its [Go example](https://github.com/redis/docs/blob/main/content/develop/use-cases/rate-limiter/go/token_bucket.go). I read it as a checklist after settling on the algorithm. It confirmed the first-request and script-cache cases. RateGuard differs where the example keeps things simple. The example takes the time from the app server; RateGuard uses the Redis clock. Its keys do not expire; these do, once full. It falls back to `EVAL` after any error; RateGuard only after `NOSCRIPT`. It has no request cost; RateGuard rejects a cost above the capacity.
- [Stripe: Scaling your API with rate limiters](https://stripe.com/blog/rate-limiters). It argues for failing open, so a limiter fault never takes the API down. I made it a choice per policy, because a payments route may prefer the opposite.
- [Cloudflare: How we built rate limiting capable of scaling to millions of domains](https://blog.cloudflare.com/counting-things-a-lot-of-different-things/). It explains why reading and then writing a counter is unsafe, and trades exactness for speed with a sliding window. RateGuard makes the opposite trade.
- [IETF draft: RateLimit header fields, version 06](https://datatracker.ietf.org/doc/html/draft-ietf-httpapi-ratelimit-headers-06), for the header names.

No code was copied from any of these.

## Project structure

```
src/      Core, Redis, AspNetCore, LocalServer, Demo
tests/    RateGuard.Tests
bench/    RateGuard.Bench
docs/     DESIGN.md, adr/
```

## What I'd add next

- A dry-run mode that reports what a policy would refuse before it is enforced.
- Leasing tokens in small batches, to save round trips on very busy keys.
- Several quotas on one route, such as per second and per day, checked in one script call.

Hamza Shafqat · https://hamza-shafqat.pages.dev
