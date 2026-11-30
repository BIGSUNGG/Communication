using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Communication.Shared.Framing;

namespace Communication.Shared.Streaming;

/// <summary>
/// Multiplexes stream frames over a session's byte channel. Owned by <c>MessagePipeline</c>, which routes
/// stream frames here from the receive loop, serialises the writes with the message send loop through a
/// shared wire gate, and tears every stream down on disconnect.
/// </summary>
internal sealed class StreamMultiplexer
{
    private readonly IByteChannel _channel;
    private readonly StreamOptions _options;
    private readonly SemaphoreSlim _wireGate;
    private readonly CancellationToken _transportToken;
    private readonly Action<Exception> _onTransportFailure;
    private readonly Action<StreamOpenedEventArgs> _raiseOpened;
    private readonly object _gate = new();
    private readonly Dictionary<int, StreamHandle> _local = new();   // streams this side opened
    private readonly Dictionary<int, StreamHandle> _remote = new();  // streams the peer opened
    private int _nextLocalId;
    private long _totalBuffered;
    private int _disposed;

    internal StreamMultiplexer(
        IByteChannel channel,
        StreamOptions options,
        SemaphoreSlim wireGate,
        CancellationToken transportToken,
        Action<Exception> onTransportFailure,
        Action<StreamOpenedEventArgs> raiseOpened)
    {
        _channel = channel;
        _options = options;
        _wireGate = wireGate;
        _transportToken = transportToken;
        _onTransportFailure = onTransportFailure;
        _raiseOpened = raiseOpened;
    }

    /// <summary>
    /// Opens a stream and writes its <c>Open</c> frame. The peer grants the first window credit; until it
    /// arrives, writes on the returned handle wait (a rejected route arrives as a reset instead).
    /// </summary>
    /// <param name="requested">
    /// Per-stream limits. They may only tighten the pipeline policy — asking for more than the configured
    /// cap is refused, never silently widened.
    /// </param>
    /// <param name="route">Application-defined stream label the peer may filter with <see cref="StreamOptions.AllowedRoutes"/>.</param>
    /// <param name="cancellationToken">Cancels the open while it waits for the peer's first window credit.</param>
    internal async ValueTask<IStreamHandle> OpenAsync(string route, StreamOptions? requested, CancellationToken cancellationToken)
    {
        if (route is null) throw new ArgumentNullException(nameof(route));
        if (Volatile.Read(ref _disposed) != 0) throw new InvalidOperationException("The session has been closed.");

        byte[] routeBytes = StreamFrame.EncodeRoute(route);
        if (routeBytes.Length > _options.MaxRouteLength)
        {
            throw new ArgumentException(
                $"The route is {routeBytes.Length} UTF-8 bytes; the configured maximum is {_options.MaxRouteLength}.",
                nameof(route));
        }

        StreamOptions effective = ResolveOptions(requested);
        int id = Interlocked.Increment(ref _nextLocalId);
        StreamHandle handle = new(this, effective, id, route, openedRemotely: false, initialSendCredit: 0);
        lock (_gate)
        {
            _local.Add(id, handle);
        }

        try
        {
            // The Open frame declares the window this side grants for the reverse direction, so the peer
            // can start writing without a separate handshake.
            await SendFrameAsync(StreamFrameOp.Open, handle, effective.InitialWindowBytes, routeBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            Remove(handle);
            handle.AbortLocally(StreamAbortReason.Disconnected, "The open frame could not be sent.");
            throw;
        }

        return handle;
    }

    /// <summary>Handles one received stream frame. Throws <see cref="InvalidDataException"/> on a protocol violation, which disconnects the session.</summary>
    internal void OnFrame(ReadOnlyMemory<byte> frame)
    {
        ReadOnlySpan<byte> span = frame.Span;
        if (span.Length < StreamFrame.HeaderSize)
        {
            throw new InvalidDataException("A stream frame is shorter than its header.");
        }

        byte rawOp = span[0];
        if (rawOp < (byte)StreamFrameOp.Open || rawOp > (byte)StreamFrameOp.Window)
        {
            throw new InvalidDataException($"Unknown stream opcode {rawOp}.");
        }

        StreamFrameOp op = (StreamFrameOp)rawOp;
        int streamId = StreamFrame.ReadStreamId(span);
        if (streamId <= 0)
        {
            throw new InvalidDataException($"Invalid stream id {streamId}.");
        }

        int argument = StreamFrame.ReadArgument(span);
        bool opener = StreamFrame.ReadOpener(span);
        ReadOnlySpan<byte> body = StreamFrame.ReadBody(span);

        switch (op)
        {
            case StreamFrameOp.Open:
                OnOpen(opener, streamId, argument, body);
                break;
            case StreamFrameOp.Data:
                OnData(opener, streamId, argument, body);
                break;
            case StreamFrameOp.Complete:
            {
                StreamHandle? completed = Find(opener, streamId);
                if (completed is not null)
                {
                    completed.MarkRemoteCompleted();
                    OnHalfClosed(completed);
                }

                break;
            }
            case StreamFrameOp.Reset:
                OnReset(opener, streamId, argument);
                break;
            case StreamFrameOp.Window:
                if (argument <= 0)
                {
                    throw new InvalidDataException($"A Window frame must grant a positive credit ({argument}).");
                }

                Find(opener, streamId)?.AddCredit(argument);
                break;
        }
    }

    /// <summary>Fails every open stream with <see cref="StreamAbortReason.Disconnected"/>; sends nothing (the wire is gone).</summary>
    internal void FailAll()
    {
        List<StreamHandle> open;
        lock (_gate)
        {
            open = new List<StreamHandle>(_local.Count + _remote.Count);
            open.AddRange(_local.Values);
            open.AddRange(_remote.Values);
            _local.Clear();
            _remote.Clear();
        }

        foreach (StreamHandle handle in open)
        {
            handle.AbortLocally(StreamAbortReason.Disconnected, "The connection ended.");
        }
    }

    internal void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        FailAll();
    }
    internal void OnLocallyAborted(StreamHandle handle, StreamAbortReason reason)
    {
        Remove(handle);
        if (Volatile.Read(ref _disposed) == 0)
        {
            FireAndForget(SendResetAsync(handle, reason));
        }
    }

    internal void OnHalfClosed(StreamHandle handle)
    {
        if (handle.IsOpen)
        {
            return;
        }

        // The wire path is finished, so the id is free again, but the handle lives on for the application:
        // bytes it still holds keep counting against MaxTotalBytes until the application disposes it.
        Remove(handle);
    }

    internal async ValueTask SendDataAsync(StreamHandle handle, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        => await SendFrameAsync(StreamFrameOp.Data, handle, data.Length, data, cancellationToken).ConfigureAwait(false);

    internal async ValueTask SendWindowAsync(StreamHandle handle, int credit, CancellationToken cancellationToken)
        => await SendFrameAsync(StreamFrameOp.Window, handle, credit, null, cancellationToken).ConfigureAwait(false);

    internal async ValueTask SendCompleteAsync(StreamHandle handle, CancellationToken cancellationToken)
        => await SendFrameAsync(StreamFrameOp.Complete, handle, 0, null, cancellationToken).ConfigureAwait(false);

    internal bool TryReserveTotal(int bytes)
    {
        long total = Interlocked.Add(ref _totalBuffered, bytes);
        if (total <= _options.MaxTotalBytes)
        {
            return true;
        }

        Interlocked.Add(ref _totalBuffered, -bytes);
        return false;
    }

    internal void ReleaseTotal(long bytes)
    {
        if (bytes > 0)
        {
            Interlocked.Add(ref _totalBuffered, -bytes);
        }
    }

    private void OnOpen(bool opener, int streamId, int argument, ReadOnlySpan<byte> routeBytes)
    {
        if (!opener)
        {
            throw new InvalidDataException("An Open frame must declare the sender as the stream's opener.");
        }

        if (argument < 0)
        {
            throw new InvalidDataException($"An Open frame declared a negative window ({argument}).");
        }

        if (routeBytes.Length > _options.MaxRouteLength)
        {
            FireAndForget(SendResetAsync(streamId, StreamAbortReason.RouteRejected));
            return;
        }

        string route = StreamFrame.DecodeRoute(routeBytes);
        if (_options.AllowedRoutes is { } allowed && !allowed.Contains(route))
        {
            FireAndForget(SendResetAsync(streamId, StreamAbortReason.RouteRejected));
            return;
        }

        StreamHandle handle;
        lock (_gate)
        {
            if (_remote.ContainsKey(streamId))
            {
                throw new InvalidDataException($"Duplicate stream id {streamId}.");
            }

            if (_remote.Count >= _options.MaxConcurrentStreams)
            {
                handle = null!;
            }
            else
            {
                handle = new StreamHandle(this, _options, streamId, route, openedRemotely: true, initialSendCredit: argument);
                _remote.Add(streamId, handle);
            }
        }

        if (handle is null)
        {
            FireAndForget(SendResetAsync(streamId, StreamAbortReason.TooManyStreams));
            return;
        }

        // Grant this side's receive window, then hand the stream to the application. The grant goes first
        // so a handler that reads immediately finds the peer already allowed to send.
        FireAndForget(SendWindowAsync(handle, _options.InitialWindowBytes, CancellationToken.None));
        _raiseOpened(new StreamOpenedEventArgs(handle));
    }

    private void OnData(bool opener, int streamId, int argument, ReadOnlySpan<byte> body)
    {
        if (argument != body.Length)
        {
            throw new InvalidDataException(
                $"A Data frame declared {argument} bytes but carried {body.Length} — the frame boundary is untrustworthy.");
        }

        StreamHandle? handle = Find(opener, streamId);
        if (handle is null)
        {
            // A payload addressed to a stream id that does not exist in the sender's space is a coordinate
            // misuse (e.g. guessing an id in the peer's space). Fail closed on that stream: answer with a
            // reset so the sender learns, instead of silently absorbing bytes into nowhere. The flag is
            // inverted because it describes the sender of *this* frame (us), not the frame we answered —
            // mirroring it would file the answer under the wrong side and the peer would drop it unseen.
            if (Volatile.Read(ref _disposed) == 0)
            {
                FireAndForget(SendResetAsync(streamId, !opener, StreamAbortReason.ProtocolError));
            }

            return;
        }

        StreamAbortReason? violation = handle.TryAppendReceived(body);
        if (violation is { } reason)
        {
            handle.AbortLocally(reason, $"The stream was reset ({reason}).");
            Remove(handle);
            FireAndForget(SendResetAsync(handle, reason));
        }
    }

    private void OnReset(bool opener, int streamId, int argument)
    {
        StreamHandle? handle = Find(opener, streamId);
        if (handle is null)
        {
            return;
        }

        StreamAbortReason reason = Enum.IsDefined(typeof(StreamAbortReason), argument)
            ? (StreamAbortReason)argument
            : StreamAbortReason.Aborted;
        handle.AbortLocally(reason, $"The peer reset the stream ({reason}).");
        Remove(handle);
    }

    private StreamHandle? Find(bool opener, int streamId)
    {
        lock (_gate)
        {
            Dictionary<int, StreamHandle> streams = opener ? _remote : _local;
            return streams.TryGetValue(streamId, out StreamHandle? handle) ? handle : null;
        }
    }

    private void Remove(StreamHandle handle)
    {
        lock (_gate)
        {
            Dictionary<int, StreamHandle> streams = handle.OpenedRemotely ? _remote : _local;
            if (streams.TryGetValue(handle.StreamId, out StreamHandle? current) && ReferenceEquals(current, handle))
            {
                streams.Remove(handle.StreamId);
            }
        }
    }

    private StreamOptions ResolveOptions(StreamOptions? requested)
    {
        if (requested is null)
        {
            return _options;
        }

        if (requested.MaxStreamBytes > _options.MaxStreamBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(requested), "A stream cannot be opened with a size cap above the pipeline's configured cap.");
        }

        if (requested.InitialWindowBytes > _options.InitialWindowBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(requested), "A stream cannot demand a larger window than the pipeline's configured window.");
        }

        if (requested.MaxChunkBytes > _options.MaxChunkBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(requested), "A stream cannot use larger chunks than the pipeline's configured chunk size.");
        }

        return new StreamOptions
        {
            AllowedRoutes = requested.AllowedRoutes,
            MaxConcurrentStreams = requested.MaxConcurrentStreams,
            InitialWindowBytes = requested.InitialWindowBytes,
            MaxChunkBytes = requested.MaxChunkBytes,
            MaxStreamBytes = requested.MaxStreamBytes,
            MaxTotalBytes = requested.MaxTotalBytes,
            MaxRouteLength = requested.MaxRouteLength,
        };
    }

    private ValueTask SendResetAsync(int streamId, StreamAbortReason reason)
        => SendResetAsync(streamId, opener: false, reason);

    private ValueTask SendResetAsync(int streamId, bool opener, StreamAbortReason reason)
    {
        // A rejected open has no handle on this side, so the frame is built from the id alone. The flag must
        // describe the sender of this frame, not the frame that triggered it: the peer files a reset under
        // its own streams when the flag is set and under ours when it is clear.
        return SendFrameAsync(StreamFrameOp.Reset, streamId, opener, (int)reason, null, CancellationToken.None);
    }

    private ValueTask SendResetAsync(StreamHandle handle, StreamAbortReason reason)
        => SendFrameAsync(StreamFrameOp.Reset, handle, (int)reason, null, CancellationToken.None);

    private async ValueTask SendFrameAsync(
        StreamFrameOp op,
        StreamHandle handle,
        int argument,
        ReadOnlyMemory<byte>? body,
        CancellationToken cancellationToken)
        => await SendFrameAsync(op, handle.StreamId, !handle.OpenedRemotely, argument, body, cancellationToken).ConfigureAwait(false);

    private async ValueTask SendFrameAsync(
        StreamFrameOp op,
        int streamId,
        bool opener,
        int argument,
        ReadOnlyMemory<byte>? body,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return; // teardown: the wire is gone, the local state is already failing
        }

        int bodyLength = body?.Length ?? 0;
        int frameLength = StreamFrame.HeaderSize + bodyLength;
        byte[] rented = ArrayPool<byte>.Shared.Rent(LengthPrefixFramer.HeaderSize + frameLength);
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(rented, frameLength | LengthPrefixFramer.StreamFlag);
            StreamFrame.Write(
                rented.AsSpan(LengthPrefixFramer.HeaderSize),
                op,
                opener,
                streamId,
                argument,
                body.HasValue ? body.Value.Span : ReadOnlySpan<byte>.Empty);

            await _wireGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                // The frame is complete before the first byte leaves, and the transport token (not the
                // caller's) scopes the write: a cancelled caller must never leave half a frame on the wire.
                await _channel.WriteAsync(rented.AsMemory(0, LengthPrefixFramer.HeaderSize + frameLength), _transportToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                _wireGate.Release();
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || _transportToken.IsCancellationRequested)
        {
            // A failed wire write means the connection is unusable — the same call the message send loop
            // makes. Rethrow so the caller of WriteAsync/OpenAsync sees it too.
            if (Volatile.Read(ref _disposed) == 0)
            {
                _onTransportFailure(e);
            }

            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static async void FireAndForget(ValueTask task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The transport failure path already reported the disconnect; nothing else may surface from a
            // fire-and-forget frame (it would be an unobserved task exception).
            Trace.TraceError($"Stream control frame failed: {e}");
        }
    }
}
