using System;
using Communication.Shared.Connection;

namespace Communication.Shared.Reconnect;

/// <summary>Stage of a <see cref="ReconnectingConnector{T}"/> attempt that <see cref="ReconnectingConnector{T}.StateChanged"/> reports.</summary>
public enum ReconnectPhase
{
    /// <summary>A wait before the next attempt started (see <see cref="ReconnectState.NextDelay"/>).</summary>
    Reconnecting,

    /// <summary>An attempt succeeded — the connection was produced.</summary>
    Reconnected,

    /// <summary>An attempt failed. The reason is on <see cref="ReconnectState.Reason"/>.</summary>
    AttemptFailed,

    /// <summary>
    /// The circuit breaker is open (COM-F09): the loop is waiting out the cooldown and no attempt runs.
    /// <see cref="ReconnectState.NextDelay"/> is the remaining wait. Emitted only when
    /// <see cref="ReconnectPolicy.CircuitBreaker"/> is configured.
    /// </summary>
    CircuitOpen,

    /// <summary>The loop gave up: the attempt cap was reached, the caller canceled, or the connector was disposed.</summary>
    Stopped,
}

/// <summary>One observation of the reconnect loop, delivered to <see cref="ReconnectingConnector{T}.StateChanged"/>.</summary>
public readonly struct ReconnectState
{
    /// <param name="phase">Stage of the attempt.</param>
    /// <param name="attempt">Consecutive failed attempts so far (0 on <see cref="ReconnectPhase.Reconnected"/>).</param>
    /// <param name="reason">Why the attempt failed (only meaningful for non-success phases; <see cref="DisconnectReason.Local"/> when unknown).</param>
    /// <param name="exception">The attempt's exception, when it threw.</param>
    /// <param name="nextDelay">The wait that follows this observation (<see cref="ReconnectPhase.Reconnecting"/>), otherwise <see cref="TimeSpan.Zero"/>.</param>
    public ReconnectState(
        ReconnectPhase phase,
        int attempt,
        DisconnectReason reason,
        Exception? exception = null,
        TimeSpan nextDelay = default)
    {
        Phase = phase;
        Attempt = attempt;
        Reason = reason;
        Exception = exception;
        NextDelay = nextDelay;
    }

    /// <summary>Stage of the attempt.</summary>
    public ReconnectPhase Phase { get; }

    /// <summary>Consecutive failed attempts so far — 0 after a successful reconnect.</summary>
    public int Attempt { get; }

    /// <summary>Why the attempt failed. <see cref="DisconnectReason.Local"/> when the caller canceled or the connector was disposed.</summary>
    public DisconnectReason Reason { get; }

    /// <summary>The attempt's exception, or <c>null</c> when the connect delegate reported failure by returning <c>null</c>.</summary>
    public Exception? Exception { get; }

    /// <summary>The wait before the next attempt — set on <see cref="ReconnectPhase.Reconnecting"/> and <see cref="ReconnectPhase.CircuitOpen"/> only.</summary>
    public TimeSpan NextDelay { get; }

    /// <inheritdoc />
    public override string ToString() =>
        Phase is ReconnectPhase.Reconnecting or ReconnectPhase.CircuitOpen
            ? $"{Phase} (attempt {Attempt}, wait {NextDelay.TotalMilliseconds:0}ms, reason {Reason})"
            : $"{Phase} (attempt {Attempt}, reason {Reason})";
}
