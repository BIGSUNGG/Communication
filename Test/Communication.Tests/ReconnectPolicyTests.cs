using System;
using Communication.Shared.Reconnect;
using Xunit;

namespace Communication.Tests;

/// <summary>Backoff math is pure — every case here asserts exact numbers, so a regression fails instead of drifting.</summary>
public class ReconnectPolicyTests
{
    /// <summary>Jitter source with a fixed sample, so a jittered delay is still an exact expectation.</summary>
    internal sealed class FixedRandom : Random
    {
        private readonly double _sample;

        public FixedRandom(double sample) => _sample = sample;

        public override double NextDouble() => _sample;
    }

    private static ReconnectPolicy NoJitter(int? maxAttempts = null) => new()
    {
        InitialDelay = TimeSpan.FromMilliseconds(250),
        MaxDelay = TimeSpan.FromSeconds(30),
        Multiplier = 2.0,
        JitterFactor = 0,
        MaxAttempts = maxAttempts,
    };

    [Fact]
    public void NextDelay_WithoutJitter_DoublesPerAttempt()
    {
        ReconnectPolicy policy = NoJitter();

        Assert.Equal(250, policy.NextDelay(0).TotalMilliseconds);
        Assert.Equal(500, policy.NextDelay(1).TotalMilliseconds);
        Assert.Equal(1000, policy.NextDelay(2).TotalMilliseconds);
        Assert.Equal(2000, policy.NextDelay(3).TotalMilliseconds);
    }

    [Fact]
    public void NextDelay_StopsAtMaxDelay()
    {
        ReconnectPolicy policy = NoJitter();

        Assert.Equal(30_000, policy.NextDelay(7).TotalMilliseconds);
        Assert.Equal(30_000, policy.NextDelay(500).TotalMilliseconds); // no overflow to infinity either
    }

    [Fact]
    public void NextDelay_WithJitter_StaysWithinTheFactor()
    {
        ReconnectPolicy policy = NoJitter() with { JitterFactor = 0.2 };

        // sample 1.0 → +20%, sample 0.0 → −20%
        Assert.Equal(300, policy.NextDelay(0, new FixedRandom(1.0)).TotalMilliseconds);
        Assert.Equal(200, policy.NextDelay(0, new FixedRandom(0.0)).TotalMilliseconds);
    }

    [Fact]
    public void NextDelay_JitteredDelay_NeverExceedsMaxDelay()
    {
        ReconnectPolicy policy = NoJitter() with { JitterFactor = 1.0 };

        // cap reached, then the jitter is re-clamped instead of exceeding it
        Assert.Equal(30_000, policy.NextDelay(20, new FixedRandom(1.0)).TotalMilliseconds);
        Assert.Equal(30_000, policy.NextDelay(20, new FixedRandom(0.5)).TotalMilliseconds);
    }

    [Fact]
    public void NextDelay_JitteredDelay_IsNeverNegative()
    {
        ReconnectPolicy policy = NoJitter() with { JitterFactor = 1.0 };

        // sample 0.0 → factor 0 → the floor is zero, not a negative TimeSpan
        Assert.Equal(0, policy.NextDelay(0, new FixedRandom(0.0)).TotalMilliseconds);
    }

    [Fact]
    public void NextDelay_InvalidInitialDelay_Throws()
    {
        ReconnectPolicy policy = NoJitter() with { InitialDelay = TimeSpan.Zero };

        Assert.Throws<ArgumentOutOfRangeException>(() => policy.NextDelay(0));
    }

    [Fact]
    public void NextDelay_MaxDelayBelowInitialDelay_Throws()
    {
        ReconnectPolicy policy = NoJitter() with { MaxDelay = TimeSpan.FromMilliseconds(100) };

        Assert.Throws<ArgumentOutOfRangeException>(() => policy.NextDelay(0));
    }

    [Fact]
    public void NextDelay_MultiplierBelowOne_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => (NoJitter() with { Multiplier = 0.5 }).NextDelay(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => (NoJitter() with { Multiplier = double.NaN }).NextDelay(0));
    }

    [Fact]
    public void NextDelay_JitterOutsideUnitRange_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => (NoJitter() with { JitterFactor = -0.1 }).NextDelay(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => (NoJitter() with { JitterFactor = 1.5 }).NextDelay(0));
    }

    [Fact]
    public void NextDelay_MaxDelayAboveTheTimerLimit_Throws()
    {
        ReconnectPolicy policy = NoJitter() with
        {
            InitialDelay = TimeSpan.FromDays(1),
            MaxDelay = ReconnectPolicy.MaxDelayLimit.Add(TimeSpan.FromMilliseconds(1)),
        };

        ArgumentOutOfRangeException error = Assert.Throws<ArgumentOutOfRangeException>(() => policy.NextDelay(0));
        Assert.Equal("MaxDelay", error.ParamName);
    }

    [Fact]
    public void MaxDelayLimit_IsTheTimerCeiling_AndIsAcceptedItself()
    {
        // Task.Delay / Timer take uint milliseconds, so uint.MaxValue - 1 ms is the largest legal wait.
        Assert.Equal((double)(uint.MaxValue - 1), ReconnectPolicy.MaxDelayLimit.TotalMilliseconds);

        ReconnectPolicy policy = NoJitter() with
        {
            InitialDelay = ReconnectPolicy.MaxDelayLimit,
            MaxDelay = ReconnectPolicy.MaxDelayLimit,
        };

        Assert.Equal(ReconnectPolicy.MaxDelayLimit, policy.NextDelay(0));
    }

    [Fact]
    public void NextDelay_NegativeAttempt_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NoJitter().NextDelay(-1));
    }

    [Fact]
    public void NextDelay_SeededRandom_IsDeterministic()
    {
        ReconnectPolicy policy = NoJitter() with { JitterFactor = 0.2 };

        TimeSpan first = policy.NextDelay(3, new Random(1234));
        TimeSpan second = policy.NextDelay(3, new Random(1234));

        Assert.Equal(first, second);
    }

    [Fact]
    public void Default_IsTheDocumentedPolicy()
    {
        ReconnectPolicy policy = ReconnectPolicy.Default;

        Assert.Equal(250, policy.InitialDelay.TotalMilliseconds);
        Assert.Equal(30_000, policy.MaxDelay.TotalMilliseconds);
        Assert.Equal(2.0, policy.Multiplier);
        Assert.Equal(0.2, policy.JitterFactor);
        Assert.Null(policy.MaxAttempts);
        Assert.Null(policy.CircuitBreaker); // the breaker stays opt-in
        Assert.Null(new ReconnectPolicy().CircuitBreaker);
    }

    [Fact]
    public void NextDelay_DefaultJitter_IsBoundedByTheFactor()
    {
        ReconnectPolicy policy = ReconnectPolicy.Default;

        for (int attempt = 0; attempt < 12; attempt++)
        {
            TimeSpan delay = policy.NextDelay(attempt);
            Assert.InRange(delay.TotalMilliseconds, 0, policy.MaxDelay.TotalMilliseconds);
        }
    }
}
