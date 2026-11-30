using System;

namespace Communication.Shared.Reconnect;

/// <summary>
/// Reconnect circuit breaker (COM-F09), attached through
/// <see cref="ReconnectPolicy.CircuitBreaker"/>. Off by default: a policy without one retries on the
/// plain backoff schedule exactly as before.
/// </summary>
/// <remarks>
/// <para>
/// After <see cref="FailureThreshold"/> consecutive failed attempts the circuit opens and the loop
/// stops hammering the endpoint for <see cref="Cooldown"/>. When the cooldown expires exactly one
/// half-open probe attempt is allowed: success closes the circuit and resets the failure count, a
/// failure re-opens it for another cooldown. This bounds connection storms against a server that is
/// down without giving up retrying (use <see cref="ReconnectPolicy.MaxAttempts"/> for a hard cap).
/// </para>
/// <para>
/// The breaker is per <see cref="ReconnectingConnector{T}"/> — one connection's failures never block
/// another. Only real attempts count; time spent waiting out a cooldown is reported as
/// <see cref="ReconnectPhase.CircuitOpen"/> and does not advance <see cref="ReconnectState.Attempt"/>.
/// </para>
/// </remarks>
public sealed record CircuitBreakerPolicy
{
    /// <summary>Default consecutive failed attempts before the circuit opens.</summary>
    public const int DefaultFailureThreshold = 5;

    /// <summary>Default cooldown while the circuit is open.</summary>
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromSeconds(30);

    private int _failureThreshold = DefaultFailureThreshold;
    private TimeSpan _cooldown = DefaultCooldown;

    /// <summary>A policy with the default threshold and cooldown.</summary>
    public static CircuitBreakerPolicy Default { get; } = new();

    /// <summary>
    /// Consecutive failed attempts that open the circuit. Default
    /// <see cref="DefaultFailureThreshold"/> (5).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int FailureThreshold
    {
        get => _failureThreshold;
        init
        {
            if (value < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The failure threshold must be at least 1.");
            }

            _failureThreshold = value;
        }
    }

    /// <summary>
    /// How long the circuit stays open before the half-open probe. Default
    /// <see cref="DefaultCooldown"/> (30s); at most <see cref="ReconnectPolicy.MaxDelayLimit"/> so the
    /// wait stays inside the CLR timer range.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive, or exceeds the timer ceiling.</exception>
    public TimeSpan Cooldown
    {
        get => _cooldown;
        init
        {
            if (value <= TimeSpan.Zero || value > ReconnectPolicy.MaxDelayLimit)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value), value, $"The cooldown must be in 1ms..{ReconnectPolicy.MaxDelayLimit}.");
            }

            _cooldown = value;
        }
    }
}
