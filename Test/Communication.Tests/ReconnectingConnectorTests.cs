using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Connection;
using Communication.Shared.Reconnect;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// The reconnect loop's contract: one loop per connector, wait between failures, reset on success,
/// and cancellation/disposal that returns instead of throwing.
/// </summary>
public class ReconnectingConnectorTests
{
    /// <summary>Connection object handed back on success — records whether disposal happened.</summary>
    private sealed class TrackedConnection : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return default;
        }
    }

    /// <summary>Fast, deterministic policy — no jitter, 1ms waits, so the tests never sleep for real backoff.</summary>
    private static ReconnectPolicy FastPolicy(int? maxAttempts = null) => new()
    {
        InitialDelay = TimeSpan.FromMilliseconds(1),
        MaxDelay = TimeSpan.FromMilliseconds(5),
        Multiplier = 1.0,
        JitterFactor = 0,
        MaxAttempts = maxAttempts,
    };

    private static async Task WaitForAsync(Task signal, int timeoutMs = 5000)
    {
        Task completed = await Task.WhenAny(signal, Task.Delay(timeoutMs));
        Assert.True(completed == signal, "The expected state did not arrive in time.");
    }

    [Fact]
    public async Task ConnectAsync_FirstAttemptSucceeds_ReportsReconnected()
    {
        await using var connector = new ReconnectingConnector<TrackedConnection>(FastPolicy());
        var states = new ConcurrentQueue<ReconnectState>();
        connector.StateChanged += states.Enqueue;
        var connection = new TrackedConnection();

        TrackedConnection? result = await connector.ConnectAsync(_ => Task.FromResult(connection));

        Assert.Same(connection, result);
        Assert.True(connector.IsConnected);
        Assert.Equal(0, connector.Attempt);
        Assert.True(states.TryDequeue(out ReconnectState state));
        Assert.Equal(ReconnectPhase.Reconnected, state.Phase);
        Assert.Empty(states);
    }

    [Fact]
    public async Task ConnectAsync_FailsTwiceThenSucceeds_ResetsAttempt()
    {
        await using var connector = new ReconnectingConnector<TrackedConnection>(FastPolicy());
        var states = new ConcurrentQueue<ReconnectState>();
        connector.StateChanged += states.Enqueue;
        var connection = new TrackedConnection();
        int calls = 0;

        TrackedConnection? result = await connector.ConnectAsync(
            _ => Task.FromResult<TrackedConnection>(++calls < 3 ? null! : connection));

        Assert.Same(connection, result);
        Assert.Equal(3, calls);
        Assert.Equal(0, connector.Attempt); // reset by the success
        ReconnectState[] observed = states.ToArray();
        Assert.Equal(5, observed.Length); // failed, wait, failed, wait, reconnected
        Assert.Equal(ReconnectPhase.AttemptFailed, observed[0].Phase);
        Assert.Equal(1, observed[0].Attempt);
        Assert.Equal(ReconnectPhase.Reconnecting, observed[1].Phase);
        Assert.Equal(ReconnectPhase.AttemptFailed, observed[2].Phase);
        Assert.Equal(2, observed[2].Attempt);
        Assert.Equal(ReconnectPhase.Reconnected, observed[4].Phase);
    }

    [Fact]
    public async Task ConnectAsync_AttemptCap_StopsWithNull()
    {
        await using var connector = new ReconnectingConnector<TrackedConnection>(FastPolicy(maxAttempts: 3));
        var states = new ConcurrentQueue<ReconnectState>();
        connector.StateChanged += states.Enqueue;
        int calls = 0;

        TrackedConnection? result = await connector.ConnectAsync(_ =>
        {
            calls++;
            return Task.FromResult<TrackedConnection>(null!);
        });

        Assert.Null(result);
        Assert.Equal(3, calls);
        Assert.Equal(3, connector.Attempt);
        ReconnectState[] observed = states.ToArray();
        Assert.Equal(ReconnectPhase.Stopped, observed[^1].Phase);
        Assert.Equal(3, observed[^1].Attempt);
    }

    [Fact]
    public async Task ConnectAsync_FailureWithoutException_ReportsErrorReason()
    {
        await using var connector = new ReconnectingConnector<TrackedConnection>(FastPolicy(maxAttempts: 1));
        var states = new ConcurrentQueue<ReconnectState>();
        connector.StateChanged += states.Enqueue;

        await connector.ConnectAsync(_ => Task.FromResult<TrackedConnection>(null!));

        Assert.True(states.TryDequeue(out ReconnectState failed));
        Assert.Equal(ReconnectPhase.AttemptFailed, failed.Phase);
        Assert.Equal(DisconnectReason.Error, failed.Reason);
        Assert.Null(failed.Exception);
    }

    [Fact]
    public async Task ConnectAsync_ThrownExceptions_MapToReasons()
    {
        await using var connector = new ReconnectingConnector<TrackedConnection>(FastPolicy(maxAttempts: 2));
        var states = new ConcurrentQueue<ReconnectState>();
        connector.StateChanged += states.Enqueue;
        int calls = 0;

        TrackedConnection? result = await connector.ConnectAsync(_ =>
        {
            calls++;
            if (calls == 1)
            {
                throw new TimeoutException("the server did not answer");
            }

            throw new InvalidOperationException("boom");
        });

        Assert.Null(result);
        ReconnectState[] observed = states.ToArray();
        Assert.Equal(DisconnectReason.Timeout, observed[0].Reason);
        Assert.IsType<TimeoutException>(observed[0].Exception);
        Assert.Equal(DisconnectReason.Error, observed[2].Reason);
        Assert.IsType<InvalidOperationException>(observed[2].Exception);
    }

    [Fact]
    public async Task ConnectAsync_ConcurrentCalls_RunOneLoop()
    {
        await using var connector = new ReconnectingConnector<TrackedConnection>(FastPolicy());
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new TrackedConnection();
        int calls = 0;

        async Task<TrackedConnection> Connect(CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult(true);
            await gate.Task.ConfigureAwait(false);
            return connection;
        }

        Task<TrackedConnection?> first = connector.ConnectAsync(Connect);
        await WaitForAsync(entered.Task);

        Task<TrackedConnection?>[] others =
        {
            connector.ConnectAsync(Connect),
            connector.ConnectAsync(Connect),
            connector.ConnectAsync(Connect),
            connector.ConnectAsync(Connect),
        };

        gate.SetResult(true);

        TrackedConnection?[] results = await Task.WhenAll(new[] { first }.Concat(others));

        Assert.Equal(1, Volatile.Read(ref calls)); // a single loop, not five
        foreach (TrackedConnection? result in results)
        {
            Assert.Same(connection, result);
        }
    }

    [Fact]
    public async Task ConnectAsync_CancelWhileAttemptIsInFlight_CancellationWinsAndDisposesTheConnection()
    {
        await using var connector = new ReconnectingConnector<TrackedConnection>(FastPolicy());
        var states = new ConcurrentQueue<ReconnectState>();
        connector.StateChanged += states.Enqueue;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new TrackedConnection();
        using var cts = new CancellationTokenSource();

        Task<TrackedConnection?> connect = connector.ConnectAsync(
            async _ =>
            {
                entered.TrySetResult(true);
                await gate.Task.ConfigureAwait(false);
                return connection;
            },
            cts.Token);

        await WaitForAsync(entered.Task);
        cts.Cancel();
        gate.SetResult(true); // the attempt succeeds after the cancel was observed

        TrackedConnection? result = await connect;

        Assert.Null(result);
        Assert.False(connector.IsConnected);
        Assert.True(connection.Disposed); // the connection the caller will not use is not leaked
        ReconnectState[] observed = states.ToArray();
        Assert.Equal(ReconnectPhase.Stopped, observed[^1].Phase);
        Assert.Equal(DisconnectReason.Local, observed[^1].Reason);
    }

    [Fact]
    public async Task ConnectAsync_CancelAfterTheConnectionIsHandedOver_DoesNotUndoTheSuccess()
    {
        await using var connector = new ReconnectingConnector<TrackedConnection>(FastPolicy());
        var connection = new TrackedConnection();
        using var cts = new CancellationTokenSource();
        // Cancel at the moment of the success notification: the loop has already committed, so the
        // late cancel must not flip the result to null or dispose the live connection.
        connector.StateChanged += state =>
        {
            if (state.Phase == ReconnectPhase.Reconnected)
            {
                cts.Cancel();
            }
        };

        TrackedConnection? result = await connector.ConnectAsync(_ => Task.FromResult(connection), cts.Token);

        Assert.Same(connection, result);
        Assert.True(connector.IsConnected);
        Assert.False(connection.Disposed);
    }

    [Fact]
    public async Task ConnectAsync_CancelWhileWaiting_ReturnsPromptlyWithNull()
    {
        var policy = new ReconnectPolicy
        {
            InitialDelay = TimeSpan.FromSeconds(30),
            MaxDelay = TimeSpan.FromSeconds(30),
            Multiplier = 1.0,
            JitterFactor = 0,
        };
        await using var connector = new ReconnectingConnector<TrackedConnection>(policy);
        var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        connector.StateChanged += state =>
        {
            if (state.Phase == ReconnectPhase.AttemptFailed)
            {
                failed.TrySetResult(true);
            }
        };
        using var cts = new CancellationTokenSource();

        Task<TrackedConnection?> connect = connector.ConnectAsync(_ => Task.FromResult<TrackedConnection>(null!), cts.Token);
        await WaitForAsync(failed.Task);
        cts.Cancel();

        Task completed = await Task.WhenAny(connect, Task.Delay(TimeSpan.FromSeconds(5)));

        Assert.True(completed == connect, "cancellation must end the wait immediately");
        Assert.Null(await connect);
    }

    [Fact]
    public async Task ConnectAsync_InvalidPolicy_ReportsStoppedInsteadOfFaultingTheTask()
    {
        // MaxDelay below InitialDelay is rejected by NextDelay, i.e. mid-loop rather than in the constructor.
        var policy = new ReconnectPolicy
        {
            InitialDelay = TimeSpan.FromMilliseconds(10),
            MaxDelay = TimeSpan.FromMilliseconds(1),
        };
        await using var connector = new ReconnectingConnector<TrackedConnection>(policy);
        var states = new ConcurrentQueue<ReconnectState>();
        connector.StateChanged += states.Enqueue;

        TrackedConnection? result = await connector.ConnectAsync(_ => Task.FromResult<TrackedConnection>(null!));

        Assert.Null(result);
        ReconnectState[] observed = states.ToArray();
        Assert.Equal(ReconnectPhase.Stopped, observed[^1].Phase);
        Assert.Equal(DisconnectReason.Error, observed[^1].Reason);
        Assert.IsType<ArgumentOutOfRangeException>(observed[^1].Exception);
    }

    [Fact]
    public async Task ConnectAsync_DelayAboveTheTimerLimit_StopsInsteadOfFaultingTheTask()
    {
        // 60 days is past the ~49.7-day timer ceiling: without a validation limit, Task.Delay would
        // throw out of the loop and the caller would never see Stopped.
        var policy = new ReconnectPolicy
        {
            InitialDelay = TimeSpan.FromDays(60),
            MaxDelay = TimeSpan.FromDays(60),
            Multiplier = 1.0,
            JitterFactor = 0,
        };
        await using var connector = new ReconnectingConnector<TrackedConnection>(policy);
        var states = new ConcurrentQueue<ReconnectState>();
        connector.StateChanged += states.Enqueue;

        TrackedConnection? result = await connector.ConnectAsync(_ => Task.FromResult<TrackedConnection>(null!));

        Assert.Null(result);
        Assert.False(connector.IsConnected);
        ReconnectState[] observed = states.ToArray();
        Assert.Equal(ReconnectPhase.Stopped, observed[^1].Phase);
        Assert.Equal(DisconnectReason.Error, observed[^1].Reason);
        Assert.IsType<ArgumentOutOfRangeException>(observed[^1].Exception);
    }

    [Fact]
    public async Task DisposeAsync_WhileWaiting_EndsTheLoopWithoutThrowing()
    {
        var policy = new ReconnectPolicy
        {
            InitialDelay = TimeSpan.FromSeconds(30),
            MaxDelay = TimeSpan.FromSeconds(30),
            Multiplier = 1.0,
            JitterFactor = 0,
        };
        var connector = new ReconnectingConnector<TrackedConnection>(policy);
        var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        connector.StateChanged += state =>
        {
            if (state.Phase == ReconnectPhase.AttemptFailed)
            {
                failed.TrySetResult(true);
            }
        };

        Task<TrackedConnection?> connect = connector.ConnectAsync(_ => Task.FromResult<TrackedConnection>(null!));
        await WaitForAsync(failed.Task);

        Task dispose = connector.DisposeAsync().AsTask();
        Task completed = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(5)));

        Assert.True(completed == dispose, "disposal must not wait out the backoff delay");
        await dispose; // must not throw
        Assert.Null(await connect);
    }

    [Fact]
    public async Task DisposeAsync_DisposesTheConnectedObject()
    {
        var connector = new ReconnectingConnector<TrackedConnection>(FastPolicy());
        var connection = new TrackedConnection();
        await connector.ConnectAsync(_ => Task.FromResult(connection));

        await connector.DisposeAsync();

        Assert.True(connection.Disposed);
        Assert.False(connector.IsConnected);
    }

    [Fact]
    public async Task ConnectAsync_AfterDispose_ReturnsNullWithoutAttempting()
    {
        var connector = new ReconnectingConnector<TrackedConnection>(FastPolicy());
        await connector.DisposeAsync();
        int calls = 0;

        TrackedConnection? result = await connector.ConnectAsync(_ =>
        {
            calls++;
            return Task.FromResult<TrackedConnection>(null!);
        });

        Assert.Null(result);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ConnectAsync_AfterASuccess_StartsANewLoop()
    {
        await using var connector = new ReconnectingConnector<TrackedConnection>(FastPolicy());
        var first = new TrackedConnection();
        var second = new TrackedConnection();

        await connector.ConnectAsync(_ => Task.FromResult(first));
        TrackedConnection? result = await connector.ConnectAsync(_ => Task.FromResult(second));

        Assert.Same(second, result);
        Assert.True(connector.IsConnected);
    }

    [Fact]
    public async Task ConnectAsync_ThrowingSubscriber_DoesNotBreakTheLoop()
    {
        await using var connector = new ReconnectingConnector<TrackedConnection>(FastPolicy());
        connector.StateChanged += _ => throw new InvalidOperationException("observer bug");
        var connection = new TrackedConnection();

        TrackedConnection? result = await connector.ConnectAsync(_ => Task.FromResult(connection));

        Assert.Same(connection, result);
    }
}
