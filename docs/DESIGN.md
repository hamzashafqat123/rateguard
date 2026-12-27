# Design notes

## Problem

Several API servers sit behind a load balancer. A client may make a limited number of requests, counted across all of them. If each server counts alone, the client gets one quota per server. If they share a counter but read it and then write it, two servers can read the same value and both say yes.

## Approach

One token bucket per client and policy, stored in Redis. A Lua script refills and spends in one step. Redis runs one script at a time, so requests for a key form a queue and each sees the result of the one before.

**Why the guarantee holds.** Take any window of length *t* on the Redis clock. The bucket holds at most the capacity when the window opens, and gains at most *t* × refill during it. Every allowed request removes its cost, and the level never goes below zero. So the tokens spent cannot exceed capacity + *t* × refill.

## Data model

| | |
|---|---|
| Key | `rateguard:{policy}:{hash of client}:{period in seconds}s` |
| `level` | What is left, in units. One token is as many units as there are microseconds in the period |
| `at` | Redis time, in microseconds, when `level` was true |
| Expiry | The time needed to refill, plus one second |

A missing key means a full bucket. That covers new clients, and it is why expiry is safe: the key only disappears once the bucket would be full anyway. A refused request writes nothing, because the old level and time still describe the bucket.

The client is hashed because it may be an API key, and Redis keys show up in logs and tools.

## One request

```mermaid
sequenceDiagram
    participant C as Client
    participant S as API server
    participant B as Circuit breaker
    participant R as Redis
    C->>S: GET /search
    S->>B: may I call the store?
    alt breaker closed, or this is the trial call
        S->>R: EVALSHA spend.lua (key, full, refill, price)
        opt script not cached
            R-->>S: NOSCRIPT (nothing ran)
            S->>R: EVAL spend.lua
        end
        R-->>S: allowed, level, at, now
        S->>B: success
    else breaker open, or Redis fails or takes over 250 ms
        S->>S: apply the policy: local bucket, allow or refuse
    end
    S-->>C: 200, 429 or 503, with Retry-After when refused
```

## When things go wrong

| Event | Result |
|---|---|
| Redis is down or slow | Requests wait up to 250 ms each until three in a row have failed. Then the breaker opens for 5 s, and one request at a time tests whether Redis is back |
| Redis restarts | Buckets start full. The script is sent again on the first call |
| A check times out after running | The tokens are spent and the fallback decides. Never retried |
| An app server crashes | Nothing to clean up, because all state is in Redis |
| Redis clock steps back | No refill until it passes the saved time. `Retry-After` includes the wait |
| Thousands of invented clients during an outage | Local memory stops at 10,000 buckets, and newcomers share one more |

## Trade-offs

- **Exact, but a round trip per request.** Counting locally and syncing later is faster, but lets extra requests through.
- **Token bucket over sliding window.** Two numbers per client, natural bursts and an exact `Retry-After`. The cost: a client can use a full bucket and the refill in the same window, so the most it can do in a window is capacity + refill, not capacity.
- **One real request tests a recovering store.** It is simpler than a background health check, but that request may wait 250 ms.

## Limits

They are listed in the [README](../README.md#limits).

## At 100 times the traffic

1. **Many clients:** move to Redis Cluster. Each script touches one key, so it already works with sharding.
2. **A few very busy clients:** lease tokens. A server takes, say, 50 at once and spends them from memory. The limit still holds, because leased tokens are already spent in Redis, but a crashed server wastes its lease.
3. **Clients far over their quota:** remember a refusal locally until its `Retry-After`. This saves the round trip exactly when traffic is worst. It is safe, because it can only refuse too much.
4. **Several regions:** split the quota between regions. One global bucket would add tens of milliseconds to every request.
