# 2. Store levels as whole numbers

**Status:** accepted

## Context

Refill is a fraction: 100 tokens a minute is 1.666... a second. Decimals cause two problems. Rounding down at each request can lose the refill completely on a slow, busy bucket. Rounding up gives tokens away. And if Lua and C# round differently, they disagree.

## Decision

Count in units, where one token is as many units as there are microseconds in the period. One microsecond then adds exactly `refill` units. For 100 a minute, a token is 60,000,000 units and each microsecond adds 100. There is nothing to round.

Lua numbers are doubles, which hold whole numbers exactly up to 2^53. `BucketLimit` rejects any quota that could go past that.

## Alternatives

- **Decimal tokens.** Shorter, but the guarantee becomes "about".
- **Add tokens only at each full interval.** Exact, but the refill arrives in steps.
- **GCRA**, which stores one timestamp per client. Just as good and slightly smaller. I kept the bucket because a level is easier to explain, inspect and show on a page.

## Consequences

- Tests can assert exact numbers, and `Retry-After` is exact to the microsecond before it is rounded up to seconds.
- Periods must be whole seconds, and capacity × period is limited: about 100,000 tokens for a one-day period.
- Values in Redis are not readable at a glance. Divide `level` by the period in microseconds.
- The script writes numbers with `%.0f`, because Lua 5.1 shortens large numbers when it turns them into text.
