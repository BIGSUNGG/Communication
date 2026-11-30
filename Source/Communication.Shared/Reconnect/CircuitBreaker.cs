using System;
using System.Diagnostics;

namespace Communication.Shared.Reconnect;

/// <summary>
/// The circuit breaker state of one reconnect loop. Single-threaded by construction (the loop owns
/// it), so it needs no locks; timestamps are <see cref="Stopwatch.GetTimestamp"/> values.
/// </summary>
internal sealed class CircuitBreaker
{
    private readonly CircuitBreakerPolicy _policy;
    private int _consecutiveFailures;
    private bool _open;
    private long _openUntilTimestamp;

    public CircuitBreaker(CircuitBreakerPolicy policy)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
    }

    /// <summary>Whether attempts are currently held back (open, cooldown elapsed or not).</summary>
    public bool IsOpen => _open;

    /// <summary>
    /// The remaining cooldown while the circuit is open, or <c>null</c> when an attempt may run —
    /// either the circuit is closed, or the cooldown elapsed and the next attempt is the half-open
    /// probe.
    /// </summary>
    public TimeSpan? CooldownRemaining(long now)
    {
        if (!_open)
        {
            return null;
        }

        long remaining = _openUntilTimestamp - now;
        if (remaining <= 0)
        {
            return null; // half-open: exactly one probe may run
        }

        return TimeSpan.FromMilliseconds(Math.Ceiling(remaining * 1000.0 / Stopwatch.Frequency));
    }

    /// <summary>Counts one failed attempt. Returns <c>true</c> when it opened (or re-opened) the circuit.</summary>
    public bool RecordFailure(long now)
    {
        _consecutiveFailures++;
        if (!_open && _consecutiveFailures < _policy.FailureThreshold)
        {
            return false;
        }

        _open = true;
        _openUntilTimestamp = now + ToTimestamp(_policy.Cooldown);
        return true;
    }

    /// <summary>Closes the circuit and resets the failure count after a successful attempt.</summary>
    public void RecordSuccess()
    {
        _consecutiveFailures = 0;
        _open = false;
        _openUntilTimestamp = 0;
    }

    private static long ToTimestamp(TimeSpan duration)
        => (long)Math.Ceiling(duration.TotalSeconds * Stopwatch.Frequency);
}
