# 3. Let each policy choose what happens when Redis is down

**Status:** accepted

## Context

The limiter now depends on Redis for every request. If Redis fails, the API must do something, and the right answer depends on the route. Search should keep working. A route that sends money or guards a login may be better closed than unlimited.

## Decision

Each policy picks one:

- `LimitLocally` (default): each server uses its own bucket, sized as its share of the quota.
- `Allow`: let requests through.
- `Reject`: answer `503`, not `429`, because the client did nothing wrong.

A circuit breaker opens after three failures in a row, so requests stop waiting for a dead server. After five seconds, one request tries again.

## Alternatives

- **Always fail open**, as Stripe's article recommends. A good default for most routes, but it removes protection at a bad moment.
- **Always fail closed.** Turns a Redis problem into a full outage.
- **A library such as Polly for the breaker.** The usual choice at work. Written by hand here because it is about 100 lines and the trial-call race is worth showing.

## Consequences

- An outage is not free. Local buckets start full, so a window that includes one can allow up to about twice the quota.
- `ExpectedInstances` must be kept roughly right. If it is too low, the servers together allow too much during an outage.
- Results from calls made before the breaker last changed state are ignored. A slow answer cannot close a breaker that has just opened.
