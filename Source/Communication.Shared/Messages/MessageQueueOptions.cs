namespace Communication.Shared.Messages;

/// <summary>
/// Options for the send queue, receive dispatch, and receive timeouts.
/// </summary>
public sealed class MessageQueueOptions
{
    /// <summary>Default <see cref="MaxFrameLength"/> (4MB) — also the basis for transport-level reassembly bounds.</summary>
    public const int DefaultMaxFrameLength = 4 * 1024 * 1024;

    private int _maxPendingMessages = 10_000;
    private int _coalesceLimitBytes = 64 * 1024;
    private TimeSpan? _frameTimeout = TimeSpan.FromSeconds(30);
    private int _maxFrameLength = DefaultMaxFrameLength;
    private int _initialReceiveBufferSize = 16 * 1024;
    private TimeSpan? _idleTimeout;
    private long _maxPendingReceiveBytes = 32L * 1024 * 1024;
    private long? _maxPendingBytes;

    /// <summary>
    /// Backpressure cap for the send queue. When the cap is reached, sends await asynchronously
    /// until space frees up. The same cap applies to the receive dispatch queue.
    /// </summary>
    /// <remarks>
    /// The message-channel path (<c>IMessageChannel</c>, e.g. RUDP) cannot slow the peer down
    /// (UDP semantics), so messages held while waiting for a slot count against the same cap;
    /// exceeding it fails closed with a **flow-control disconnect**
    /// (<see cref="Communication.Shared.Connection.DisconnectReason.FlowControl"/>) — memory
    /// stays within the declared bound instead of accumulating without limit.
    /// The byte-channel path keeps the cap because its single receive loop stops reading while
    /// waiting for a slot.
    /// <para>
    /// <b>What the cap does not bound:</b> the number of callers waiting inside a send for a free
    /// slot. Occupancy is capped, waiters are not — each waiting caller still holds its own
    /// message, so an application that fans in unbounded producers must bound its own concurrency
    /// and a waiting send has no deadline of its own: the wait ends only when a slot frees, the
    /// pipeline stops, or it is disposed. <c>SendAsync</c> takes no <c>CancellationToken</c>, and
    /// <c>SendAndFlushAsync</c>'s token cancels only the flush phase after the message is queued —
    /// it cannot end the slot wait. If you need a deadline, race the returned task against your own
    /// timeout (<c>Task.WhenAny</c>): that abandons the wait, it does not cancel the send.
    /// A receive-side flow-control overflow drops only the message that could not obtain a
    /// dispatch slot (counted in <see cref="MessagePipeline.DroppedCount"/>) and then disconnects;
    /// messages already accepted into the dispatch queue are still delivered during the teardown
    /// drain. Nothing is retransmitted by the library.
    /// </para>
    /// </remarks>
    public int MaxPendingMessages
    {
        get => _maxPendingMessages;
        set
        {
            if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _maxPendingMessages = value;
        }
    }

    /// <summary>
    /// When <c>true</c>, handlers are invoked immediately on the receive path (no queue).
    /// A slow handler then blocks receiving — hot-path use only. Default <c>false</c>:
    /// internal queue + dedicated dispatch loop.
    /// </summary>
    /// <remarks>
    /// <b>Ignored</b> on the message-channel path (<c>IMessageChannel</c>, e.g. RUDP) —
    /// receive callbacks run on transport threads (the polling thread) shared by multiple
    /// sessions, so an inline handler would let one slow handler block other sessions'
    /// receives and accepts. That path always forces queue dispatch.
    /// </remarks>
    public bool InlineDispatch { get; set; }

    /// <summary>
    /// Batch cap (bytes) for bundling byte-channel sends into a single write. Hitting the cap
    /// flushes immediately. The cap is checked after adding a frame, so a batch may exceed it
    /// by up to one frame.
    /// </summary>
    public int CoalesceLimitBytes
    {
        get => _coalesceLimitBytes;
        set
        {
            if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _coalesceLimitBytes = value;
        }
    }

    /// <summary>
    /// Deadline for completing a received frame (slowloris defense). Starts **the moment the
    /// first byte of a frame arrives**; if the frame does not complete within this time, the
    /// session is disconnected (<c>DisconnectReason.Timeout</c>). A fully idle connection that
    /// receives no bytes at all is not subject to it (keep-alive is the app's responsibility).
    /// <c>null</c> or <see cref="TimeSpan.Zero"/> disables it. Default: 30 seconds.
    /// </summary>
    public TimeSpan? FrameTimeout
    {
        get => _frameTimeout;
        set
        {
            if (value < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(value));
            _frameTimeout = value;
        }
    }

    /// <summary>
    /// Maximum single-frame length (bytes). Larger frames are isolated on send and rejected on
    /// receive (disconnect). The absolute cap is
    /// <see cref="Communication.Shared.Framing.LengthPrefixFramer.MaxFrameLength"/> (64MB).
    /// Default <c>4MB</c> — raise it in app code if needed.
    /// </summary>
    public int MaxFrameLength
    {
        get => _maxFrameLength;
        set
        {
            if (value <= 0 || value > Communication.Shared.Framing.LengthPrefixFramer.MaxFrameLength)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            _maxFrameLength = value;
        }
    }

    /// <summary>
    /// Absolute silence deadline for byte-stream connections: if **no bytes at all** arrive for this
    /// long, the session is disconnected with <c>DisconnectReason.Timeout</c>. This is the library
    /// counterpart of <see cref="FrameTimeout"/> (which only measures a frame already in progress) and
    /// closes the silent-connection slot hoarding path: a peer that connects and never sends is reaped
    /// without application heartbeats. <c>null</c> or <see cref="TimeSpan.Zero"/> disables it.
    /// Default: <c>null</c> (opt-in) because a legitimately idle session (login screen, paused client)
    /// must not be dropped by the library — enable it together with an application heartbeat.
    /// </summary>
    public TimeSpan? IdleTimeout
    {
        get => _idleTimeout;
        set
        {
            if (value < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(value));
            _idleTimeout = value;
        }
    }

    /// <summary>
    /// Initial per-connection receive buffer size (bytes). The buffer grows up to
    /// <see cref="MaxFrameLength"/> and shrinks back after a large frame completes. Default
    /// <c>16KB</c> — raise it for connections that carry mostly large frames, lower it to save
    /// memory per connection.
    /// </summary>
    public int InitialReceiveBufferSize
    {
        get => _initialReceiveBufferSize;
        set
        {
            if (value <= 0 || value > _maxFrameLength)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            _initialReceiveBufferSize = value;
        }
    }

    /// <summary>
    /// Byte ceiling for received messages waiting in the dispatch queue. <see cref="MaxPendingMessages"/>
    /// bounds the count only, so 10,000 queued large frames could hold tens of gigabytes; this bound
    /// keeps the receive side proportional to bytes. Exceeding it fails closed with a flow-control
    /// disconnect. Default 32MB.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    /// <para>
    /// <b>Receive-side exemption:</b> byte-stream channels (TCP/IPC) never build a receive backlog — their receive loop awaits dispatch inline, so at most one message is pending and the peer is slowed by not reading.
    /// </para>
    /// <seealso cref="MaxPendingBytes"/>
    public long MaxPendingReceiveBytes
    {
        get => _maxPendingReceiveBytes;
        set
        {
            if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _maxPendingReceiveBytes = value;
        }
    }

    /// <summary>
    /// Serialized-byte ceiling for outbound messages waiting in the send queue. <see cref="MaxPendingMessages"/>
    /// bounds the count only, so 10,000 queued large messages could hold tens of gigabytes per session;
    /// this bound keeps the send side proportional to bytes. A send that would exceed it is isolated
    /// (<c>SendRejectedException</c> reported through <see cref="MessagePipeline.SendFailed"/>, counted in
    /// <see cref="MessagePipeline.SendFailedCount"/> and in the <c>communication.messages.dropped</c> metric
    /// with <c>reason=budget</c>) — the session stays connected and backpressure never waits on the budget.
    /// <c>null</c> (default) means unlimited, which is the pre-existing behavior.
    /// </summary>
    /// <remarks>
    /// <b>What the budget counts:</b> the serialized payload length of every message that has entered the
    /// queue and has not yet been retired. Reserved before enqueueing and released exactly once on every
    /// path that leaves the queue — written to the transport, isolated as oversized/refused, cancelled by
    /// <c>Dispose</c>/stop, or failed by the transport mid-send — so <see cref="MessagePipeline.PendingBytes"/>
    /// is the exact residual under concurrency and never goes negative.
    /// <para>
    /// <b>Cost when set:</b> the message is serialized on the caller's thread (the unset path serializes on the
    /// send loop) so its size is known before it can enter the queue — this makes <c>SendAsync</c> the point
    /// where serialization cost and converter exceptions surface. The trade-off buys a hard byte ceiling;
    /// leave it unset unless you need one.
    /// </para>
    /// <para>
    /// <b>RUDP limit:</b> LiteNetLib does not expose its transport-side byte occupancy, so this budget counts the
    /// pipeline queue only — the peer's reliable queue stays bounded by <c>RudpTransportOptions.MaxPendingReliablePackets</c>.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public long? MaxPendingBytes
    {
        get => _maxPendingBytes;
        init
        {
            if (value is { } budget && budget <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _maxPendingBytes = value;
        }
    }
}
