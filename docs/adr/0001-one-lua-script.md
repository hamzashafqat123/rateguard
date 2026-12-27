# 1. Decide inside Redis, in one Lua script, on the Redis clock

**Status:** accepted

## Context

A decision needs three steps: read the bucket, work out the refill, save the result. If two servers interleave those steps, both can spend the same token. The refill also needs a time, and app servers' clocks differ.

## Decision

One Lua script does all three steps and reads the time with `TIME`. It is called by hash (`EVALSHA`). If Redis answers `NOSCRIPT`, the full script is sent once with `EVAL`, which also caches it. No other error is retried.

## Alternatives

- **`INCR` with expiry.** Atomic and simple, but it counts fixed windows, so a client can get double the quota around a boundary.
- **`WATCH`/`MULTI` (optimistic locking).** Correct, but it needs several round trips and retries most when a key is busiest.
- **A distributed lock per client.** More round trips, plus the question of what happens when the holder dies.
- **Time sent by the app server.** Easier to test, but a server whose clock runs ahead would refill buckets early for everyone.

## Consequences

- The limit holds for any number of servers.
- Needs Redis 5 or later, because older versions by default refuse a write after `TIME`.
- The logic exists twice, in Lua and in C# for the local fallback. A test replays Redis's own answers through the C# version and compares every field.
- Garnet is multi-threaded and needs `--lua-transaction-mode` to run scripts atomically. A test shows the limit breaking without it.
