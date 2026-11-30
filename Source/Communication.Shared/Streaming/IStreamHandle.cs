using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Communication.Shared.Streaming;

/// <summary>
/// One bidirectional, ordered, flow-controlled byte stream multiplexed onto a session's connection.
/// Half-duplex use is fine; the two directions are independent.
/// </summary>
/// <remarks>
/// <b>Single waiter per direction:</b> one outstanding <see cref="WriteAsync"/> and one outstanding
/// <see cref="ReadAsync"/> may be pending at a time; a concurrent call in the same direction throws
/// <see cref="InvalidOperationException"/> instead of silently reordering bytes.
/// <para>
/// <b>Half-close:</b> <see cref="CompleteAsync"/> closes only the send direction (the peer's
/// <see cref="ReadAsync"/> returns 0 once it has drained the buffered data) while this side keeps
/// reading. Returning 0 always means "the peer finished cleanly".
/// </para>
/// <para>
/// <b>Abort:</b> <see cref="Abort"/> (also <see cref="IDisposable.Dispose"/>) resets the stream in both
/// directions — pending and future operations on both ends fail with
/// <see cref="StreamAbortedException"/> carrying the reason.
/// </para>
/// </remarks>
public interface IStreamHandle : IDisposable
{
    /// <summary>Stream id on this connection (assigned by the side that opened it).</summary>
    int StreamId { get; }

    /// <summary>The route the opener used.</summary>
    string Route { get; }

    /// <summary>Whether the stream is neither aborted nor closed by both halves.</summary>
    bool IsOpen { get; }

    /// <summary>
    /// Writes the whole buffer, splitting it into chunk frames and waiting for window credit as needed.
    /// </summary>
    /// <exception cref="StreamAbortedException">The stream ended (peer reset, size limit, connection lost).</exception>
    /// <exception cref="InvalidOperationException">The send direction is already completed, or another write is pending.</exception>
    ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads available bytes. Returns 0 only after the peer completed the stream and everything it sent has
    /// been read.
    /// </summary>
    /// <exception cref="StreamAbortedException">The stream ended abnormally (reset, size limit, connection lost).</exception>
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);

    /// <summary>Half-closes the send direction. Idempotent. The receive direction stays open.</summary>
    Task CompleteAsync();

    /// <summary>Resets the stream in both directions; the peer observes <see cref="StreamAbortReason.Aborted"/>.</summary>
    void Abort();
}

/// <summary>
/// Thrown when a stream is reset — by the peer, by the library (size limit, route rejection, protocol
/// violation), or because the connection ended.
/// </summary>
public sealed class StreamAbortedException : IOException
{
    /// <summary>Creates the exception.</summary>
    public StreamAbortedException(StreamAbortReason reason, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Reason = reason;
    }

    /// <summary>Why the stream was reset.</summary>
    public StreamAbortReason Reason { get; }
}

/// <summary>
/// Raised on the receive path when the peer opens a stream. Handle the stream (typically read it on your
/// own task) — a handler that blocks stalls the connection's receive loop.
/// </summary>
public sealed class StreamOpenedEventArgs : EventArgs
{
    /// <summary>Creates the event arguments for <paramref name="stream"/>.</summary>
    public StreamOpenedEventArgs(IStreamHandle stream) => Stream = stream ?? throw new ArgumentNullException(nameof(stream));

    /// <summary>The opened stream.</summary>
    public IStreamHandle Stream { get; }
}
