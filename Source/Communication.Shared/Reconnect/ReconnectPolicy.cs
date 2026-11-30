using System;

namespace Communication.Shared.Reconnect;

/// <summary>
/// Exponential-backoff parameters for <see cref="ReconnectingConnector{T}"/>. The policy is a pure
/// calculation (<see cref="NextDelay"/>) — no timers, no state — so it is trivially testable and the
/// same values can be shared by an app that runs its own loop.
/// </summary>
/// <remarks>
/// Defaults: 250ms → up to 30s, ×2 per attempt, ±20% jitter, unlimited attempts. Jitter spreads
/// reconnect storms after a server restart; keeping it at the policy level means every consumer
/// (DS_RPC, UniNet, apps) backs off the same way.
/// </remarks>
public sealed record ReconnectPolicy
{
    /// <summary>Delay before the first retry. Must be positive.</summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Upper bound of one delay, after the multiplier and after the jitter. Must be at least
    /// <see cref="InitialDelay"/> and no more than <see cref="MaxDelayLimit"/>.
    /// </summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Growth factor per attempt. Must be at least 1 (1 = constant delay).</summary>
    public double Multiplier { get; init; } = 2.0;

    /// <summary>
    /// Jitter amplitude as a fraction of the computed delay: 0.2 spreads each retry over ±20%.
    /// Clamped to [0, 1] — above 1 the delay could be zero (busy retry loop), so it is rejected.
    /// </summary>
    public double JitterFactor { get; init; } = 0.2;

    /// <summary>
    /// Attempt cap: <c>null</c> (default) retries forever. <see cref="ReconnectingConnector{T}"/>
    /// stops after this many consecutive failed attempts and raises <see cref="ReconnectPhase.Stopped"/>.
    /// </summary>
    public int? MaxAttempts { get; init; }

    /// <summary>
    /// Optional circuit breaker (COM-F09). <c>null</c> (default) is off — retries follow the backoff
    /// schedule indefinitely (or until <see cref="MaxAttempts"/>). Setting
    /// <see cref="CircuitBreakerPolicy"/> stops the loop from hammering an endpoint that has failed
    /// <see cref="CircuitBreakerPolicy.FailureThreshold"/> times in a row: it waits out the cooldown,
    /// then lets one probe attempt through.
    /// </summary>
    public CircuitBreakerPolicy? CircuitBreaker { get; init; }

    /// <summary>Default policy (250ms initial, 30s cap, ×2, ±20% jitter, unlimited attempts).</summary>
    public static ReconnectPolicy Default { get; } = new();

    /// <summary>
    /// Largest delay a timer-based wait accepts (≈49.7 days). <see cref="System.Threading.Tasks.Task.Delay(TimeSpan, System.Threading.CancellationToken)"/>
    /// and <see cref="System.Threading.Timer"/> take a <see cref="uint"/> millisecond count, so the
    /// runtime rejects anything above <c>uint.MaxValue - 1</c> ms with <see cref="ArgumentOutOfRangeException"/>.
    /// <see cref="MaxDelay"/> cannot exceed this value.
    /// </summary>
    public static TimeSpan MaxDelayLimit { get; } = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>
    /// Delay to wait after <paramref name="attempt"/> consecutive failures: <c>0</c> is the wait
    /// before the first retry (after one failure), <c>1</c> the second, and so on.
    /// </summary>
    /// <param name="attempt">Zero-based retry index. Negative values are rejected.</param>
    /// <param name="random">
    /// Jitter source. Pass a seeded <see cref="Random"/> for a deterministic sequence (tests);
    /// <c>null</c> uses a process-wide instance.
    /// </param>
    /// <returns>The delay, never above <see cref="MaxDelay"/> and never negative.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="attempt"/> is negative, or the policy itself is invalid
    /// (<see cref="InitialDelay"/> ≤ 0, <see cref="MaxDelay"/> smaller than <see cref="InitialDelay"/> or above
    /// <see cref="MaxDelayLimit"/>, <see cref="Multiplier"/> &lt; 1 or not finite, <see cref="JitterFactor"/> outside [0, 1]).
    /// </exception>
    public TimeSpan NextDelay(int attempt, Random? random = null)
    {
        Validate();

        if (attempt < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(attempt), attempt, "The attempt number cannot be negative.");
        }

        double cap = MaxDelay.TotalMilliseconds;
        double delay = InitialDelay.TotalMilliseconds;

        // Multiply only while the result still matters: once the cap is reached the loop can stop,
        // so a large attempt number cannot overflow to infinity (the same delay would result).
        for (int i = 0; i < attempt && delay < cap; i++)
        {
            delay *= Multiplier;
        }

        delay = Math.Min(delay, cap);

        if (JitterFactor > 0)
        {
            double sample = Sample(random);
            double factor = 1 + (((sample * 2) - 1) * JitterFactor);
            delay *= factor;

            // Re-clamp: jitter must not push the delay past the cap or below zero.
            delay = Math.Min(Math.Max(delay, 0), cap);
        }

        return TimeSpan.FromMilliseconds(delay);
    }

    /// <exception cref="ArgumentOutOfRangeException">One of the properties is out of range.</exception>
    private void Validate()
    {
        if (InitialDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(InitialDelay), InitialDelay, "InitialDelay must be positive.");
        }

        if (MaxDelay < InitialDelay)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxDelay), MaxDelay, "MaxDelay cannot be smaller than InitialDelay.");
        }

        // The timer ceiling is the CLR's (uint.MaxValue - 1 ms), not a platform guess — a policy that
        // exceeds it would only fail later, inside Task.Delay, as an exception from ConnectAsync.
        if (MaxDelay > MaxDelayLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxDelay), MaxDelay, $"MaxDelay cannot exceed the timer limit {MaxDelayLimit} (uint.MaxValue - 1 ms).");
        }

        if (!IsFinite(Multiplier) || Multiplier < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(Multiplier), Multiplier, "Multiplier must be a finite value of at least 1.");
        }

        if (!IsFinite(JitterFactor) || JitterFactor < 0 || JitterFactor > 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(JitterFactor), JitterFactor, "JitterFactor must be a finite value between 0 and 1.");
        }
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    // netstandard2.1 has no Random.Shared, and Random is not thread-safe — one locked instance keeps
    // the jitter allocation-free without correlating concurrent callers.
    private static readonly Random SharedRandom = new();

    private static double Sample(Random? random)
    {
        if (random is not null)
        {
            return random.NextDouble();
        }

        lock (SharedRandom)
        {
            return SharedRandom.NextDouble();
        }
    }
}
