namespace RateGuard.AspNetCore;

public enum BreakerState
{
    /// <summary>Calls go through.</summary>
    Closed,

    /// <summary>Calls are refused until the break is over.</summary>
    Open,

    /// <summary>One trial call is in flight; the rest are refused.</summary>
    HalfOpen,
}

/// <summary>Stops calling a store that keeps failing, so requests do not each wait for a timeout.</summary>
public sealed class CircuitBreaker(int failureThreshold, TimeSpan breakFor, TimeProvider clock)
{
    private readonly object _gate = new();
    private int _failures;
    private int _generation;
    private long _openedAt;
    private BreakerState _state = BreakerState.Closed;

    public BreakerState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    /// <summary>How long until the next trial call.</summary>
    public TimeSpan TimeToTrial
    {
        get
        {
            lock (_gate)
            {
                var left = _state == BreakerState.Open ? breakFor - clock.GetElapsedTime(_openedAt) : TimeSpan.Zero;
                return left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }
        }
    }

    /// <summary>
    /// Asks to make a call. The ticket must be handed back to <see cref="Report"/>. Tickets from before the last state
    /// change are ignored there, so a slow old call cannot close or reopen the breaker.
    /// </summary>
    public bool TryEnter(out int ticket)
    {
        lock (_gate)
        {
            if (_state == BreakerState.Open && clock.GetElapsedTime(_openedAt) >= breakFor)
            {
                MoveTo(BreakerState.HalfOpen);
                ticket = _generation;
                return true;
            }

            ticket = _generation;
            return _state == BreakerState.Closed;
        }
    }

    /// <returns>True if this result changed the state.</returns>
    public bool Report(int ticket, bool succeeded)
    {
        lock (_gate)
        {
            if (ticket != _generation)
            {
                return false;
            }

            if (succeeded)
            {
                _failures = 0;
                if (_state == BreakerState.Closed)
                {
                    return false;
                }

                MoveTo(BreakerState.Closed);
                return true;
            }

            if (_state == BreakerState.Closed && ++_failures < failureThreshold)
            {
                return false;
            }

            _openedAt = clock.GetTimestamp();
            MoveTo(BreakerState.Open);
            return true;
        }
    }

    private void MoveTo(BreakerState state)
    {
        _state = state;
        _failures = 0;
        _generation++;
    }
}
