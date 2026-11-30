using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Threading;

namespace Communication.Shared.Streaming;

/// <summary>
/// One stream's state: the local receive buffer with its window accounting, the send credit granted by
/// the peer, and the completion/abort flags. Both ends of a stream keep one instance of this type — the
/// directions are symmetric, so a single implementation serves the opener and the accepter.
/// </summary>
internal sealed class StreamHandle : IStreamHandle
{
    private readonly StreamMultiplexer _owner;
    private readonly StreamOptions _options;
    private readonly object _gate = new();
    private readonly Queue<ArraySegment<byte>> _received = new();
    private readonly SignalGate _dataChanged = new();
    private readonly SignalGate _creditChanged = new();
    private int _headOffset;
    private long _bufferedBytes;
    private long _receivedBytes;
    private long _sentBytes;
    private long _sendCredit;
    private long _unackedCredit;
    private int _writeBusy;
    private int _readBusy;
    private bool _localCompleted;
    private bool _remoteCompleted;
    private bool _aborted;
    private StreamAbortReason _abortReason;
    private string? _abortDetail;

    internal StreamHandle(
        StreamMultiplexer owner,
        StreamOptions options,
        int streamId,
        string route,
        bool openedRemotely,
        int initialSendCredit)
    {
        _owner = owner;
        _options = options;
        StreamId = streamId;
        Route = route;
        OpenedRemotely = openedRemotely;
        _sendCredit = initialSendCredit;
    }

    public int StreamId { get; }

    public string Route { get; }

    /// <summary>True when the peer opened this stream (our frames then carry opener = 0).</summary>
    internal bool OpenedRemotely { get; }

    public bool IsOpen
    {
        get
        {
            lock (_gate)
            {
                return !_aborted && !(_localCompleted && _remoteCompleted);
            }
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _writeBusy, 1) != 0)
        {
            throw new InvalidOperationException("Another write is already pending on this stream — one writer at a time.");
        }

        try
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int chunk = await AcquireCreditAsync(Math.Min(buffer.Length - offset, _options.MaxChunkBytes), cancellationToken)
                    .ConfigureAwait(false);
                ReserveSend(chunk);
                try
                {
                    await _owner.SendDataAsync(this, buffer.Slice(offset, chunk), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The caller's token can only break the wait for the shared wire gate — the write itself is
                    // scoped to the transport token — so a cancellation here means the frame never left. Give the
                    // credit and the size back: credit pays for bytes on the wire, and burning it on a cancelled
                    // chunk would shrink the window for good and stall the stream after a few cancellations.
                    RefundSend(chunk);
                    throw;
                }

                offset += chunk;
            }

            // An empty write still observes the stream state instead of reporting a phantom success.
            lock (_gate)
            {
                ThrowIfUnwritableLocked();
            }
        }
        finally
        {
            Volatile.Write(ref _writeBusy, 0);
        }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }

        if (Interlocked.Exchange(ref _readBusy, 1) != 0)
        {
            throw new InvalidOperationException("Another read is already pending on this stream — one reader at a time.");
        }

        try
        {
            while (true)
            {
                int read = -1;
                int grant = 0;
                bool aborted = false;
                bool drained = false;
                lock (_gate)
                {
                    if (_bufferedBytes > 0)
                    {
                        read = CopyOut(buffer.Span);
                        _unackedCredit += read;
                        _owner.ReleaseTotal(read);

                        // Return credit in halves (chatty enough to keep the peer moving, coarse enough not
                        // to emit a frame per read) and always flush the tail once the buffer is empty —
                        // otherwise a final sub-half chunk would strand the sender until the next read.
                        if (_unackedCredit >= _options.InitialWindowBytes / 2 || (_bufferedBytes == 0 && _unackedCredit > 0))
                        {
                            grant = (int)_unackedCredit;
                            _unackedCredit = 0;
                        }
                    }
                    else if (_aborted)
                    {
                        aborted = true;
                    }
                    else if (_remoteCompleted)
                    {
                        drained = true;
                    }
                }

                if (aborted)
                {
                    throw AbortException();
                }

                if (drained)
                {
                    return 0;
                }

                if (read >= 0)
                {
                    if (grant > 0)
                    {
                        // Credit for bytes that are already off the wire must not be lost to caller
                        // cancellation — the token guards this read, not the protocol bookkeeping.
                        await _owner.SendWindowAsync(this, grant, CancellationToken.None).ConfigureAwait(false);
                    }

                    return read;
                }

                await _dataChanged.WaitAsync(cancellationToken).ConfigureAwait(false);

                // SignalGate here is single-shot: the consumer must clear the pending flag, or every later
                // Signal would be a no-op and the reader would sleep through the rest of the stream.
                _dataChanged.ResetPendingAndResignalIf(() =>
                {
                    lock (_gate)
                    {
                        return _bufferedBytes > 0 || _aborted || _remoteCompleted;
                    }
                });
            }
        }
        finally
        {
            Volatile.Write(ref _readBusy, 0);
        }
    }

    public async Task CompleteAsync()
    {
        lock (_gate)
        {
            if (_aborted)
            {
                throw AbortException();
            }

            if (_localCompleted)
            {
                return;
            }

            _localCompleted = true;
        }

        await _owner.SendCompleteAsync(this, CancellationToken.None).ConfigureAwait(false);
        _owner.OnHalfClosed(this);
    }

    public void Abort()
    {
        if (AbortLocally(StreamAbortReason.Aborted, "The stream was aborted locally."))
        {
            _owner.OnLocallyAborted(this, StreamAbortReason.Aborted);
        }
    }

    /// <summary>
    /// Releases the stream. A stream whose send direction was already completed is closed locally without
    /// a frame — the peer was told by <see cref="CompleteAsync"/>, and a reset would report an abort that
    /// never happened. Otherwise disposal is an abort, so the peer is never left waiting.
    /// </summary>
    public void Dispose()
    {
        bool completed;
        lock (_gate)
        {
            completed = _localCompleted;
        }

        if (completed && AbortLocally(StreamAbortReason.Aborted, "The stream was disposed after it was completed."))
        {
            _owner.OnHalfClosed(this);
            return;
        }

        Abort();
    }

    /// <summary>Marks the stream aborted (first caller wins) and wakes both waiters. Returns false if already aborted.</summary>
    internal bool AbortLocally(StreamAbortReason reason, string detail)
    {
        long released;
        lock (_gate)
        {
            if (_aborted)
            {
                return false;
            }

            _aborted = true;
            _abortReason = reason;
            _abortDetail = detail;
            released = FlushBufferLocked();
        }

        if (released > 0)
        {
            _owner.ReleaseTotal(released);
        }

        _dataChanged.Signal();
        _creditChanged.Signal();
        return true;
    }

    /// <summary>
    /// Buffers an inbound data payload. Returns the reset reason when the peer broke a limit (fail closed,
    /// nothing is buffered) or <c>null</c> on success.
    /// </summary>
    internal StreamAbortReason? TryAppendReceived(ReadOnlySpan<byte> data)
    {
        // Under the same gate as ReadAsync: the receive loop and the reader run on different threads, so the
        // queue and its byte counters must not be touched concurrently.
        lock (_gate)
        {
            if (_aborted)
            {
                return null; // late data after a local abort — ignore, the stream is already gone
            }

            if (_remoteCompleted)
            {
                return StreamAbortReason.ProtocolError;
            }

            if (_bufferedBytes + data.Length > _options.InitialWindowBytes)
            {
                return StreamAbortReason.WindowExceeded;
            }

            if (_receivedBytes + data.Length > _options.MaxStreamBytes)
            {
                return StreamAbortReason.TooLarge;
            }

            if (!_owner.TryReserveTotal(data.Length))
            {
                return StreamAbortReason.TooLarge;
            }

            byte[] chunk = ArrayPool<byte>.Shared.Rent(Math.Max(data.Length, 1));
            data.CopyTo(chunk);

            // The segment (not the array) carries the payload length: a rented buffer is longer than the
            // data, and copying the whole array out would leak its zero padding into the stream.
            _received.Enqueue(new ArraySegment<byte>(chunk, 0, data.Length));
            _bufferedBytes += data.Length;
            _receivedBytes += data.Length;
        }

        _dataChanged.Signal();
        return null;
    }

    internal void MarkRemoteCompleted()
    {
        lock (_gate)
        {
            _remoteCompleted = true;
        }

        _dataChanged.Signal();
    }

    internal void AddCredit(int bytes)
    {
        lock (_gate)
        {
            _sendCredit += bytes;
        }

        _creditChanged.Signal();
    }

    private async ValueTask<int> AcquireCreditAsync(int maxBytes, CancellationToken cancellationToken)
    {
        while (true)
        {
            lock (_gate)
            {
                ThrowIfUnwritableLocked();
                if (_sendCredit > 0)
                {
                    int take = (int)Math.Min(_sendCredit, maxBytes);
                    _sendCredit -= take;
                    return take;
                }
            }

            await _creditChanged.WaitAsync(cancellationToken).ConfigureAwait(false);

            // Same single-shot reset as the data gate: without it the second grant would never wake the writer.
            _creditChanged.ResetPendingAndResignalIf(() =>
            {
                lock (_gate)
                {
                    return _sendCredit > 0 || _aborted || _localCompleted;
                }
            });
        }
    }

    private void ReserveSend(int bytes)
    {
        bool tooLarge = false;
        lock (_gate)
        {
            ThrowIfUnwritableLocked();
            if (_sentBytes + bytes > _options.MaxStreamBytes)
            {
                tooLarge = true;
            }
            else
            {
                _sentBytes += bytes;
            }
        }

        if (!tooLarge)
        {
            return;
        }

        // The stream itself is over its ceiling: reset it instead of truncating mid-way.
        const string detail = "The stream exceeded the configured maximum size.";
        AbortLocally(StreamAbortReason.TooLarge, detail);
        _owner.OnLocallyAborted(this, StreamAbortReason.TooLarge);
        throw new StreamAbortedException(StreamAbortReason.TooLarge, detail);
    }

    private void RefundSend(int bytes)
    {
        lock (_gate)
        {
            _sendCredit += bytes;
            _sentBytes -= bytes;
        }

        _creditChanged.Signal();
    }

    private void ThrowIfUnwritableLocked()
    {
        if (_aborted)
        {
            throw AbortException();
        }

        if (_localCompleted)
        {
            throw new InvalidOperationException("The send direction is already completed on this stream.");
        }
    }

    private StreamAbortedException AbortException()
        => new(_abortReason, _abortDetail ?? $"The stream was reset ({_abortReason}).");

    /// <summary>Copies buffered bytes out and advances the head. Caller holds the gate.</summary>
    private int CopyOut(Span<byte> destination)
    {
        int copied = 0;
        while (copied < destination.Length && _received.Count > 0)
        {
            ArraySegment<byte> head = _received.Peek();
            int available = head.Count - _headOffset;
            int take = Math.Min(available, destination.Length - copied);
            head.Array!.AsSpan(head.Offset + _headOffset, take).CopyTo(destination.Slice(copied));
            copied += take;
            _headOffset += take;
            if (_headOffset == head.Count)
            {
                _received.Dequeue();
                ArrayPool<byte>.Shared.Return(head.Array!);
                _headOffset = 0;
            }
        }

        _bufferedBytes -= copied;
        return copied;
    }

    /// <summary>Empties the receive buffer and returns its byte count. Caller holds the gate.</summary>
    private long FlushBufferLocked()
    {
        long released = _bufferedBytes;
        while (_received.Count > 0)
        {
            ArrayPool<byte>.Shared.Return(_received.Dequeue().Array!);
        }

        _headOffset = 0;
        _bufferedBytes = 0;
        return released;
    }
}
