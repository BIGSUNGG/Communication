using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Connection;
using Communication.Shared.Reconnect;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Reconnect circuit breaker (COM-F09): the threshold opens the circuit, the cooldown blocks attempts,
/// exactly one half-open probe runs afterwards, and an unconfigured policy retries exactly as before.
/// </summary>
public class CircuitBreakerTests
{
    private sealed class TestConnection : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return default;
        }
    }

    /// <summary>Fast, deterministic backoff so only the breaker introduces a real wait.</summary>
    private static ReconnectPolicy FastPolicy(CircuitBreakerPolicy? breaker = null) => new()
    {
        InitialDelay = TimeSpan.FromMilliseconds(1),
        MaxDelay = TimeSpan.FromMilliseconds(5),
        Multiplier = 1.0,
        JitterFactor = 0,
        CircuitBreaker = breaker,
    };

    private static string NewTransport() => "test-" + Guid.NewGuid().ToString("N");

    [Fact]
    public void Policy_InvalidValues_Throw_AndDefaultsAreOff()
    {
        Assert.Equal(5, CircuitBreakerPolicy.Default.FailureThreshold);
        Assert.Equal(TimeSpan.FromSeconds(30), CircuitBreakerPolicy.Default.Cooldown);

        Assert.Throws<ArgumentOutOfRangeException>(() => new CircuitBreakerPolicy { FailureThreshold = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new CircuitBreakerPolicy { Cooldown = TimeSpan.Zero });
        Assert.Throws<ArgumentOutOfRangeException>(() => new CircuitBreakerPolicy { Cooldown = TimeSpan.FromMilliseconds(-1) });
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new CircuitBreakerPolicy { Cooldown = ReconnectPolicy.MaxDelayLimit + TimeSpan.FromMilliseconds(1) });

        Assert.Null(FastPolicy().CircuitBreaker); // default: no breaker
    }

    [Fact]
    public async Task Threshold_OpensCircuit_AndBlocksAttemptsDuringCooldown()
    {
        string transport = NewTransport();
        using var tap = new MetricTap();
        var states = new ConcurrentQueue<ReconnectState>();
        int attempts = 0;
        var policy = FastPolicy(new CircuitBreakerPolicy
        {
            FailureThreshold = 2,
            Cooldown = TimeSpan.FromSeconds(2),
        });
        await using var connector = new ReconnectingConnector<TestConnection>(policy, transport);
        connector.StateChanged += states.Enqueue;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        TestConnection? result = await connector.ConnectAsync(
            _ =>
            {
                Interlocked.Increment(ref attempts);
                throw new InvalidOperationException("down");
            },
            cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(result);
        Assert.Equal(2, attempts); // the cooldown blocked everything after the second failure
        Assert.Equal(2, connector.Attempt);
        Assert.Contains(states, s => s.Phase == ReconnectPhase.CircuitOpen && s.NextDelay > TimeSpan.Zero);
        Assert.Equal(1, tap.Sum("communication.reconnect.circuit_opened", transport));
        Assert.Equal(1, tap.Count("communication.reconnect.blocked", transport)); // one cooldown entry, one blocked attempt
    }

    [Fact]
    public async Task CircuitOpenState_ReportsTheFailureThatOpenedIt()
    {
        var states = new ConcurrentQueue<ReconnectState>();
        var policy = FastPolicy(new CircuitBreakerPolicy
        {
            FailureThreshold = 1,
            Cooldown = TimeSpan.FromSeconds(2),
        });
        await using var connector = new ReconnectingConnector<TestConnection>(policy);
        connector.StateChanged += states.Enqueue;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        TestConnection? result = await connector.ConnectAsync(
            _ => throw new TimeoutException("timed out"),
            cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(result);
        ReconnectState open = Assert.Single(states, s => s.Phase == ReconnectPhase.CircuitOpen);
        Assert.Equal(DisconnectReason.Timeout, open.Reason); // the cooldown belongs to that failure, not a generic Error
    }

    [Fact]
    public async Task CircuitOpenState_ReportsTheOpeningFailure_FromAnEarlierCall()
    {
        var states = new ConcurrentQueue<ReconnectState>();
        var policy = FastPolicy(new CircuitBreakerPolicy
        {
            FailureThreshold = 1,
            Cooldown = TimeSpan.FromSeconds(3),
        }) with { MaxAttempts = 1 };
        await using var connector = new ReconnectingConnector<TestConnection>(policy);
        connector.StateChanged += states.Enqueue;

        TestConnection? first = await connector.ConnectAsync(
            _ => throw new TimeoutException("timed out"),
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(first);

        // A second call starts while the circuit is still cooling down: no attempt runs, so the only
        // reason it can report is the one that opened the circuit in the previous call.
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        TestConnection? second = await connector.ConnectAsync(
            _ => throw new InvalidOperationException("the cooldown must hold the attempt back"),
            cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(second);
        ReconnectState open = Assert.Single(states, s => s.Phase == ReconnectPhase.CircuitOpen);
        Assert.Equal(DisconnectReason.Timeout, open.Reason);
    }

    [Fact]
    public async Task MaxAttempts_StopsOnTheOpeningFailure_WithoutCountingABlockedAttempt()
    {
        string transport = NewTransport();
        using var tap = new MetricTap();
        var states = new ConcurrentQueue<ReconnectState>();
        int attempts = 0;
        var policy = FastPolicy(new CircuitBreakerPolicy
        {
            FailureThreshold = 2,
            Cooldown = TimeSpan.FromSeconds(2),
        }) with { MaxAttempts = 2 };
        await using var connector = new ReconnectingConnector<TestConnection>(policy, transport);
        connector.StateChanged += states.Enqueue;

        TestConnection? result = await connector.ConnectAsync(_ =>
        {
            Interlocked.Increment(ref attempts);
            throw new InvalidOperationException("down");
        }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(result);
        Assert.Equal(2, attempts); // MaxAttempts wins over the cooldown: no third attempt and no 2 s wait
        Assert.Equal(1, tap.Sum("communication.reconnect.circuit_opened", transport));
        Assert.Equal(0, tap.Count("communication.reconnect.blocked", transport)); // the loop stopped instead of entering the cooldown
        Assert.DoesNotContain(states, s => s.Phase == ReconnectPhase.CircuitOpen);
        Assert.Equal(ReconnectPhase.Stopped, states.Last().Phase);
    }

    [Fact]
    public async Task ConcurrentConnectCalls_ShareOneHalfOpenProbe()
    {
        string transport = NewTransport();
        using var tap = new MetricTap();
        var connection = new TestConnection();
        int attempts = 0;
        var policy = FastPolicy(new CircuitBreakerPolicy
        {
            FailureThreshold = 2,
            Cooldown = TimeSpan.FromMilliseconds(40),
        });
        await using var connector = new ReconnectingConnector<TestConnection>(policy, transport);

        Task<TestConnection?>[] calls = Enumerable.Range(0, 8)
            .Select(_ => connector.ConnectAsync(_ =>
            {
                int attempt = Interlocked.Increment(ref attempts);
                if (attempt <= 2)
                {
                    throw new InvalidOperationException("down");
                }

                return Task.FromResult(connection);
            }))
            .ToArray();

        TestConnection?[] results = await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.All(results, result => Assert.Same(connection, result)); // every caller joined the same loop
        Assert.Equal(3, attempts); // two failures, then exactly one half-open probe
        Assert.Equal(1, tap.Sum("communication.reconnect.circuit_opened", transport));
        Assert.Equal(1, tap.Count("communication.reconnect.blocked", transport));
    }

    [Fact]
    public async Task HalfOpenProbe_Success_ClosesTheCircuitAndReconnects()
    {
        var states = new ConcurrentQueue<ReconnectState>();
        var connection = new TestConnection();
        int attempts = 0;
        var policy = FastPolicy(new CircuitBreakerPolicy
        {
            FailureThreshold = 2,
            Cooldown = TimeSpan.FromMilliseconds(40),
        });
        await using var connector = new ReconnectingConnector<TestConnection>(policy);
        connector.StateChanged += states.Enqueue;

        TestConnection? result = await connector.ConnectAsync(_ =>
        {
            if (Interlocked.Increment(ref attempts) <= 2)
            {
                throw new InvalidOperationException("down");
            }

            return Task.FromResult(connection);
        }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Same(connection, result);
        Assert.True(connector.IsConnected);
        Assert.Equal(0, connector.Attempt);
        Assert.Equal(3, attempts); // two failures, then exactly one probe after the cooldown

        var phases = states.Select(s => s.Phase).ToList();
        Assert.Contains(ReconnectPhase.CircuitOpen, phases);
        Assert.Equal(ReconnectPhase.Reconnected, phases[phases.Count - 1]);
    }

    [Fact]
    public async Task FailedHalfOpenProbe_ReopensTheCircuit()
    {
        string transport = NewTransport();
        using var tap = new MetricTap();
        var states = new ConcurrentQueue<ReconnectState>();
        int attempts = 0;
        var policy = FastPolicy(new CircuitBreakerPolicy
        {
            FailureThreshold = 1,
            Cooldown = TimeSpan.FromMilliseconds(40),
        });
        await using var connector = new ReconnectingConnector<TestConnection>(policy, transport);
        connector.StateChanged += states.Enqueue;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));

        TestConnection? result = await connector.ConnectAsync(
            _ =>
            {
                Interlocked.Increment(ref attempts);
                throw new InvalidOperationException("still down");
            },
            cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(result);
        Assert.True(attempts >= 3, $"expected a probe per cooldown, saw {attempts} attempts");
        Assert.True(states.Count(s => s.Phase == ReconnectPhase.CircuitOpen) >= 2);
        Assert.True(tap.Sum("communication.reconnect.circuit_opened", transport) >= 2);
    }

    [Fact]
    public async Task DefaultOff_RetriesOnTheBackoffSchedule_WithoutCircuitStates()
    {
        string transport = NewTransport();
        using var tap = new MetricTap();
        var states = new ConcurrentQueue<ReconnectState>();
        int attempts = 0;
        await using var connector = new ReconnectingConnector<TestConnection>(FastPolicy(), transport);
        connector.StateChanged += states.Enqueue;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));

        TestConnection? result = await connector.ConnectAsync(
            _ =>
            {
                Interlocked.Increment(ref attempts);
                throw new InvalidOperationException("down");
            },
            cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(result);
        Assert.True(attempts >= 3, $"expected repeated retries, saw {attempts}");
        Assert.DoesNotContain(states, s => s.Phase == ReconnectPhase.CircuitOpen);
        Assert.Equal(0, tap.Count("communication.reconnect.circuit_opened", transport));
        Assert.Equal(0, tap.Count("communication.reconnect.blocked", transport));
    }
}
