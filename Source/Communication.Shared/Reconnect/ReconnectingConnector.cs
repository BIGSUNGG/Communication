using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Connection;
using Communication.Shared.Observability;

namespace Communication.Shared.Reconnect;

/// <summary>
/// Runs the reconnect loop for one connection: calls a caller-supplied connect delegate, waits
/// <see cref="ReconnectPolicy.NextDelay"/> after each failure, and hands back the connected object
/// on success. Reconnect policy belongs to the transport (COM) — application state, session
/// re-establishment and message replay stay in the app (DS_RPC/UniNet).
/// </summary>
/// <remarks>
/// <para>
/// <b>Single flight</b> — while a loop is running, further <see cref="ConnectAsync"/> calls return
/// that same task instead of starting a second loop, so a retry cannot double the attempts. The
/// loop belongs to the caller that started it: a joining call cannot cancel it, because there is
/// no per-caller wait to end — call <see cref="DisposeAsync"/> to break the wait.
/// </para>
/// <para>
/// <b>Cancellation returns</b> — a canceled token (or a <see cref="DisposeAsync"/> while waiting)
/// ends the loop and completes the task with <c>null</c>; it does not throw, so teardown code never
/// has to swallow a cancellation. Cancellation wins a race with a completing attempt: if it is
/// observed before the loop takes ownership, the connection the attempt produced is disposed and
/// the call still returns <c>null</c>. A cancel that arrives after the connection was handed over
/// does not undo that success. Failures are reported through <see cref="StateChanged"/> instead of
/// through the returned task.
/// </para>
/// <para>
/// Only connection-level retry is here. If the <typeparamref name="T"/> produced on success later
/// disconnects, call <see cref="ConnectAsync"/> again (after disposing the old object) — the loop
/// resets <see cref="Attempt"/> to 0 on every success.
/// </para>
/// </remarks>
public sealed class ReconnectingConnector<T> : IAsyncDisposable
    where T : IAsyncDisposable
{
    private readonly ReconnectPolicy _policy;
    private readonly CircuitBreaker? _breaker;
    private readonly string? _transport;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private Task<T?>? _loop;
    private T? _connection;
    private int _attempt;
    private int _disposed;

    // The reason of the last failed attempt. It outlives one ConnectAsync call on purpose: an open
    // circuit keeps its cooldown, so a later call must still report why it is holding back.
    private DisconnectReason _lastFailureReason = DisconnectReason.Error;

    /// <param name="policy">
    /// Backoff policy; <c>null</c> uses <see cref="ReconnectPolicy.Default"/>. Set
    /// <see cref="ReconnectPolicy.CircuitBreaker"/> to hold attempts back while the endpoint stays down.
    /// </param>
    /// <param name="transport">
    /// Optional transport label (<c>tcp</c>, <c>rudp</c>, <c>ipc</c>) attached to the circuit-breaker
    /// metrics. <c>null</c> records them without a transport tag.
    /// </param>
    public ReconnectingConnector(ReconnectPolicy? policy = null, string? transport = null)
    {
        _policy = policy ?? ReconnectPolicy.Default;
        _breaker = _policy.CircuitBreaker is { } breakerPolicy ? new CircuitBreaker(breakerPolicy) : null;
        _transport = transport;
    }

    /// <summary>
    /// Raised for every attempt outcome. Subscriber exceptions are isolated — a broken observer
    /// cannot stop the loop. Raised on the loop's thread (a thread-pool thread).
    /// </summary>
    public event Action<ReconnectState>? StateChanged;

    /// <summary>Whether the last successful attempt's connection is still owned by this connector.</summary>
    public bool IsConnected { get; private set; }

    /// <summary>Consecutive failed attempts so far; reset to 0 by a success.</summary>
    public int Attempt => Volatile.Read(ref _attempt);

    /// <summary>
    /// Attempts the connection until it succeeds, the attempt cap is reached, the token is canceled,
    /// or this connector is disposed.
    /// </summary>
    /// <param name="connect">One attempt. Return <c>null</c> (or throw) to report failure.</param>
    /// <param name="cancellationToken">
    /// Cancels the loop this call starts, including an in-progress wait. A call that joins an
    /// already-running loop returns that loop's task, which its own token cannot stop.
    /// </param>
    /// <returns>The connected object, or <c>null</c> when the loop stopped without success.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="connect"/> is <c>null</c>.</exception>
    public Task<T?> ConnectAsync(Func<CancellationToken, Task<T>> connect, CancellationToken cancellationToken = default)
    {
        if (connect is null) throw new ArgumentNullException(nameof(connect));

        lock (_gate)
        {
            if (_loop is { IsCompleted: false } running)
            {
                return running; // single flight — a concurrent caller joins the loop in progress
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return Task.FromResult<T?>(default);
            }

            IsConnected = false;

            // Started on the pool so no loop code runs under _gate: an event subscriber that calls
            // ConnectAsync again would otherwise re-enter the lock and start a second loop.
            _loop = Task.Run(() => RunAsync(connect, cancellationToken));
            return _loop;
        }
    }

    /// <summary>
    /// Stops the loop (an in-progress wait ends immediately), disposes the current connection, and
    /// never throws — disposal of a connection that is already gone is expected, not an error.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed — the loop is gone too.
        }

        Task<T?>? loop;
        lock (_gate)
        {
            loop = _loop;
        }

        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false); // the loop reports failures via StateChanged, never via this task
            }
            catch
            {
                // A loop that faulted must not make disposal throw.
            }
        }

        T? connection = _connection;
        _connection = default;
        IsConnected = false;

        if (connection is not null)
        {
            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Same rule as the loop: teardown is not allowed to throw.
            }
        }

        _disposeCts.Dispose();
    }

    private async Task<T?> RunAsync(Func<CancellationToken, Task<T>> connect, CancellationToken cancellationToken)
    {
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        CancellationToken token = linked.Token;
        int failedAttempts = 0;

        while (true)
        {
            if (token.IsCancellationRequested)
            {
                Raise(new ReconnectState(ReconnectPhase.Stopped, failedAttempts, DisconnectReason.Local));
                return default;
            }

            // Circuit breaker (COM-F09): while open, no attempt runs. The cooldown wait replaces the
            // backoff wait of the failure that opened it, so the loop never waits twice.
            if (_breaker?.CooldownRemaining(Stopwatch.GetTimestamp()) is { } cooldown)
            {
                Raise(new ReconnectState(ReconnectPhase.CircuitOpen, failedAttempts, _lastFailureReason, null, cooldown));
                try
                {
                    await Task.Delay(cooldown, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Raise(new ReconnectState(ReconnectPhase.Stopped, failedAttempts, DisconnectReason.Local));
                    return default;
                }
                catch (ArgumentOutOfRangeException e)
                {
                    Raise(new ReconnectState(ReconnectPhase.Stopped, failedAttempts, DisconnectReason.Error, e));
                    return default;
                }

                continue; // cooldown elapsed (or nearly): the next pass runs the half-open probe
            }

            T? connection = default;
            Exception? error = null;
            try
            {
                connection = await connect(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException e) when (token.IsCancellationRequested)
            {
                Raise(new ReconnectState(ReconnectPhase.Stopped, failedAttempts, DisconnectReason.Local, e));
                return default;
            }
            catch (Exception e)
            {
                error = e;
            }

            if (connection is not null)
            {
                // Cancellation wins if it is seen before the loop takes ownership: the caller that
                // canceled must not receive a live connection it is not going to use.
                if (token.IsCancellationRequested)
                {
                    await DisposeQuietlyAsync(connection).ConfigureAwait(false);
                    Raise(new ReconnectState(ReconnectPhase.Stopped, failedAttempts, DisconnectReason.Local));
                    return default;
                }

                _connection = connection;
                IsConnected = true;
                _breaker?.RecordSuccess();
                Interlocked.Exchange(ref _attempt, 0);
                Raise(new ReconnectState(ReconnectPhase.Reconnected, 0, DisconnectReason.Local));
                return connection;
            }

            failedAttempts++;
            Interlocked.Exchange(ref _attempt, failedAttempts);
            DisconnectReason reason = MapReason(error);
            _lastFailureReason = reason; // the cooldown this failure opens (or re-opens) reports this reason, from any later call too
            Raise(new ReconnectState(ReconnectPhase.AttemptFailed, failedAttempts, reason, error));

            if (_breaker is { } breaker && breaker.RecordFailure(Stopwatch.GetTimestamp()))
            {
                CommunicationMetrics.RecordCircuitOpened(_transport);
            }

            if (_policy.MaxAttempts is { } maxAttempts && failedAttempts >= maxAttempts)
            {
                Raise(new ReconnectState(ReconnectPhase.Stopped, failedAttempts, reason, error));
                return default;
            }

            if (_breaker is { IsOpen: true })
            {
                // The open circuit takes over the wait: the loop top raises CircuitOpen and sleeps out the
                // remaining cooldown, so this failure schedules no backoff.
                CommunicationMetrics.RecordReconnectBlocked(_transport);
                continue;
            }

            TimeSpan delay;
            try
            {
                delay = _policy.NextDelay(failedAttempts - 1);
            }
            catch (ArgumentOutOfRangeException e)
            {
                // An invalid policy is a configuration failure, not a loop crash: report it the same
                // way as every other failure (StateChanged) instead of faulting the returned task.
                Raise(new ReconnectState(ReconnectPhase.Stopped, failedAttempts, DisconnectReason.Error, e));
                return default;
            }

            // Defence in depth: validation above rejects a policy past the timer ceiling, but the wait
            // must stay valid even if that check moves — the ceiling is the CLR's, not the policy's.
            if (delay > ReconnectPolicy.MaxDelayLimit)
            {
                delay = ReconnectPolicy.MaxDelayLimit;
            }

            Raise(new ReconnectState(ReconnectPhase.Reconnecting, failedAttempts, reason, null, delay));

            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Raise(new ReconnectState(ReconnectPhase.Stopped, failedAttempts, DisconnectReason.Local, error));
                return default;
            }
            catch (ArgumentOutOfRangeException e)
            {
                // A runtime whose timer limit is below the portable ceiling still rejects the wait. Same
                // rule as an invalid policy: report through StateChanged instead of faulting the task.
                Raise(new ReconnectState(ReconnectPhase.Stopped, failedAttempts, DisconnectReason.Error, e));
                return default;
            }
        }
    }

    private static async ValueTask DisposeQuietlyAsync(T connection)
    {
        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Same rule as DisposeAsync: teardown of an abandoned connection is not an error.
        }
    }

    private static DisconnectReason MapReason(Exception? error) =>
        error switch
        {
            null => DisconnectReason.Error, // the delegate reported failure by returning null
            TimeoutException => DisconnectReason.Timeout,
            OperationCanceledException => DisconnectReason.Local,
            _ => DisconnectReason.Error,
        };

    private void Raise(ReconnectState state)
    {
        Action<ReconnectState>? handler = StateChanged;
        if (handler is null)
        {
            return;
        }

        foreach (Delegate subscriber in handler.GetInvocationList())
        {
            try
            {
                ((Action<ReconnectState>)subscriber)(state);
            }
            catch
            {
                // An observer must not be able to break the reconnect loop.
            }
        }
    }
}
