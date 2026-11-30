using System;
using System.Collections.Generic;

namespace Communication.Shared.Streaming;

/// <summary>
/// Policy and limits for the stream channel: receive window (flow control), concurrent stream count,
/// per-stream and aggregate byte ceilings, and the inbound route whitelist.
/// </summary>
/// <remarks>
/// Streaming is **opt-in**: it is enabled by assigning an instance to
/// <see cref="Communication.Shared.Messages.MessageQueueOptions.Streams"/>. With <c>null</c> (default) no
/// stream frame ever leaves or is accepted, and ordinary message frames are byte-identical to a build
/// without streaming.
/// <para>
/// Instances are immutable (<c>init</c> only) because the pipeline snapshots the policy at construction:
/// limits are a security boundary, so they cannot change under a running connection.
/// </para>
/// <para>
/// Only byte-stream transports (<c>IByteChannel</c>: TCP, IPC) support streaming. A pipeline over a
/// message-oriented channel (RUDP) refuses the configuration at construction with
/// <see cref="ArgumentException"/> — there is no length-prefixed frame to carry a stream header without
/// changing every message's bytes.
/// </para>
/// </remarks>
public sealed class StreamOptions
{
    private IReadOnlyCollection<string>? _allowedRoutes;
    private int _maxConcurrentStreams = 16;
    private int _initialWindowBytes = 256 * 1024;
    private int _maxChunkBytes = 64 * 1024;
    private long _maxStreamBytes = 128L * 1024 * 1024;
    private long _maxTotalBytes = 64L * 1024 * 1024;
    private int _maxRouteLength = 256;

    /// <summary>
    /// Routes this endpoint accepts on **inbound** <c>Open</c> frames. <c>null</c> (default) accepts every
    /// route. A route not in the set is refused with <see cref="StreamAbortReason.RouteRejected"/> before
    /// any data is buffered — fail closed, never "accept then ignore". Matching is ordinal.
    /// </summary>
    public IReadOnlyCollection<string>? AllowedRoutes
    {
        get => _allowedRoutes;
        init => _allowedRoutes = value is null ? null : new HashSet<string>(value, StringComparer.Ordinal);
    }

    /// <summary>
    /// Maximum number of concurrently open streams the peer may open on one connection. An
    /// <c>Open</c> beyond it is refused with <see cref="StreamAbortReason.TooManyStreams"/>. Local
    /// opens are not capped — they are the application's own resource decision. Default 16.
    /// </summary>
    public int MaxConcurrentStreams
    {
        get => _maxConcurrentStreams;
        init
        {
            if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _maxConcurrentStreams = value;
        }
    }

    /// <summary>
    /// Receive window per stream, in bytes: the most unread data the peer may have in flight before it
    /// must wait. It is also the receiver's per-stream memory ceiling, because credit is only returned
    /// as the application reads. Default 256KB.
    /// </summary>
    public int InitialWindowBytes
    {
        get => _initialWindowBytes;
        init
        {
            if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _initialWindowBytes = value;
        }
    }

    /// <summary>
    /// Maximum payload bytes per <c>Data</c> frame. A larger <c>WriteAsync</c> is split into chunks of at
    /// most this size, and each chunk waits for window credit. Default 64KB — small enough that one
    /// chunk never monopolises the wire shared with ordinary messages.
    /// </summary>
    public int MaxChunkBytes
    {
        get => _maxChunkBytes;
        init
        {
            if (value <= 0 || value > Communication.Shared.Framing.LengthPrefixFramer.MaxFrameLength - 10)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            _maxChunkBytes = value;
        }
    }

    /// <summary>
    /// Cumulative byte ceiling for one stream (in either direction; each side enforces its own). A write
    /// that would exceed it is refused and the stream is reset with
    /// <see cref="StreamAbortReason.TooLarge"/> — a stream never silently truncates. Default 128MB.
    /// </summary>
    public long MaxStreamBytes
    {
        get => _maxStreamBytes;
        init
        {
            if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _maxStreamBytes = value;
        }
    }

    /// <summary>
    /// Aggregate ceiling on **unread received bytes** across all open streams of a connection — the
    /// process-memory bound that a peer cannot exceed, whatever its window. An append beyond it resets
    /// that stream with <see cref="StreamAbortReason.TooLarge"/> (fail closed). Default 64MB.
    /// </summary>
    public long MaxTotalBytes
    {
        get => _maxTotalBytes;
        init
        {
            if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _maxTotalBytes = value;
        }
    }

    /// <summary>
    /// Maximum route length in UTF-8 bytes accepted on an inbound <c>Open</c>. Longer routes are refused
    /// with <see cref="StreamAbortReason.RouteRejected"/>. Default 256.
    /// </summary>
    public int MaxRouteLength
    {
        get => _maxRouteLength;
        init
        {
            if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _maxRouteLength = value;
        }
    }
}
