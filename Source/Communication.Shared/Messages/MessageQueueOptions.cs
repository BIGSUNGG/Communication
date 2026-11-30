namespace Communication.Shared.Messages;

/// <summary>
/// Options for the send queue, receive dispatch, and receive timeouts.
/// </summary>
public sealed class MessageQueueOptions
{
    /// <summary>Default <see cref="MaxFrameLength"/> (4MB) — also the basis for transport-level reassembly bounds.</summary>
    public const int DefaultMaxFrameLength = 4 * 1024 * 1024;

    /// <summary>
    /// Largest value <see cref="FrameTimeout"/> and <see cref="IdleTimeout"/> accept (≈49.7 days).
    /// Both are armed through <see cref="System.Threading.CancellationTokenSource.CancelAfter(TimeSpan)"/>,
    /// whose timer takes a <see cref="uint"/> millisecond count — anything above
    /// <c>uint.MaxValue - 1</c> ms throws <see cref="ArgumentOutOfRangeException"/> on the first frame
    /// and drops every connection.
    /// </summary>
    public static TimeSpan MaxTimeoutLimit { get; } = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private int _maxPendingMessages = 10_000;
    private int _coalesceLimitBytes = 64 * 1024;
    private TimeSpan? _frameTimeout = TimeSpan.FromSeconds(30);
    private int _maxFrameLength = DefaultMaxFrameLength;
    private int _initialReceiveBufferSize = 16 * 1024;
    private TimeSpan? _idleTimeout;
    private long _maxPendingReceiveBytes = 32L * 1024 * 1024;
    private long? _maxPendingBytes;
    private int _priorityLevels = 1;
    private int _priorityAntiStarvationBurst = 16;
    private IReadOnlyDictionary<string, long>? _categoryByteBudgets;
    private int _compressionThresholdBytes = 512;
    private int _maxDecompressedFrameBytes = DefaultMaxFrameLength;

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
    /// <c>null</c> or <see cref="TimeSpan.Zero"/> disables it. Default: 30 seconds. Cannot exceed
    /// <see cref="MaxTimeoutLimit"/> (≈49.7 days).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative or above <see cref="MaxTimeoutLimit"/>.</exception>
    public TimeSpan? FrameTimeout
    {
        get => _frameTimeout;
        set
        {
            if (value < TimeSpan.Zero || value > MaxTimeoutLimit)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value), value, $"The frame timeout must be between zero and MaxTimeoutLimit ({MaxTimeoutLimit}).");
            }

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
    /// Cannot exceed <see cref="MaxTimeoutLimit"/> (≈49.7 days).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative or above <see cref="MaxTimeoutLimit"/>.</exception>
    public TimeSpan? IdleTimeout
    {
        get => _idleTimeout;
        set
        {
            if (value < TimeSpan.Zero || value > MaxTimeoutLimit)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value), value, $"The idle timeout must be between zero and MaxTimeoutLimit ({MaxTimeoutLimit}).");
            }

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

    /// <summary>Upper bound accepted by <see cref="PriorityLevels"/>.</summary>
    public const int MaxPriorityLevels = 16;

    /// <summary>
    /// Number of send-queue priority levels, <c>0</c> (lowest) to <c>PriorityLevels - 1</c> (highest).
    /// Default <c>1</c>: a single FIFO queue — the pre-existing behavior, unchanged. With more levels the
    /// pipeline serves the non-empty levels round-robin — highest first, down to <c>0</c>, then wrapping back
    /// to the highest — keeping FIFO inside each level. A level keeps its turn for up to
    /// <see cref="PriorityAntiStarvationBurst"/> messages, so every level, the intermediate ones included,
    /// gets a regular turn instead of only the two extremes.
    /// <para>
    /// <see cref="Communication.Shared.Channels.SendOptions.Priority"/> is validated against this value; a
    /// send that names a level the queue does not have is refused with
    /// <see cref="ArgumentOutOfRangeException"/> instead of being silently clamped.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is outside <c>1..16</c>.</exception>
    public int PriorityLevels
    {
        get => _priorityLevels;
        set
        {
            if (value < 1 || value > MaxPriorityLevels) throw new ArgumentOutOfRangeException(nameof(value));
            _priorityLevels = value;
        }
    }

    /// <summary>
    /// Per-turn burst of the round-robin between priority levels: a level serves at most this many messages
    /// before the next lower non-empty level gets a turn (continuing the rotation and wrapping from the
    /// lowest level back to the highest). A message therefore waits behind at most
    /// <c>(PriorityLevels - 1) * burst</c> messages from the other levels, plus the FIFO backlog of its own
    /// level — for two levels that is the familiar <c>burst + 1</c> bound. <c>0</c> uses strict priority
    /// instead of round-robin: the highest non-empty level always wins and lower levels can starve, which is
    /// an explicit choice and never the default. Default <c>16</c>. Ignored when
    /// <see cref="PriorityLevels"/> is <c>1</c>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int PriorityAntiStarvationBurst
    {
        get => _priorityAntiStarvationBurst;
        set
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
            _priorityAntiStarvationBurst = value;
        }
    }

    /// <summary>
    /// Per-category ceiling on the serialized bytes waiting in the send queue, keyed by
    /// <see cref="Communication.Shared.Channels.SendOptions.Category"/> (ordinal match).
    /// <c>null</c> (default) disables category budgets — behavior unchanged, and no per-category
    /// accounting is kept.
    /// </summary>
    /// <remarks>
    /// A send whose category would exceed its ceiling is isolated exactly like an over-budget
    /// <see cref="MaxPendingBytes"/> send: <c>SendAndFlushAsync</c> throws <c>SendRejectedException</c>,
    /// fire-and-forget <c>SendAsync</c> drops only that message, the session stays connected, and the
    /// refusal is counted in <see cref="MessagePipeline.SendFailedCount"/> and in
    /// <c>communication.messages.dropped</c> with <c>reason=category_budget</c>. Reservation is released
    /// exactly once on every path that leaves the queue, like <see cref="MaxPendingBytes"/>.
    /// <para>
    /// <b>Cost:</b> like <see cref="MaxPendingBytes"/>, setting any category budget switches the pipeline
    /// into budget mode — the message is serialized on the caller's thread so its size is known before it
    /// can enter the queue. Unconfigured categories keep no accounting and are never refused.
    /// </para>
    /// <para>
    /// <b>Not a total cap:</b> categories are independent ceilings; use <see cref="MaxPendingBytes"/> for a
    /// whole-queue ceiling. Both can be set together and whichever limit is hit first refuses the send.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">A category name is null or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A category ceiling is not positive.</exception>
    public IReadOnlyDictionary<string, long>? CategoryByteBudgets
    {
        get => _categoryByteBudgets;
        init
        {
            if (value is null)
            {
                _categoryByteBudgets = null;
                return;
            }

            Dictionary<string, long> copy = new(value.Count, StringComparer.Ordinal);
            foreach (KeyValuePair<string, long> pair in value)
            {
                if (string.IsNullOrEmpty(pair.Key))
                {
                    throw new ArgumentException("Category names must be non-empty.", nameof(value));
                }

                if (pair.Value <= 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(value), pair.Value, $"The budget of category '{pair.Key}' must be positive.");
                }

                copy.Add(pair.Key, pair.Value);
            }

            _categoryByteBudgets = copy.Count == 0 ? null : copy;
        }
    }

    /// <summary>
    /// Compresses payloads before they hit the wire (Brotli) — <b>off by default</b>. Only turns on a
    /// connection when <b>both</b> peers enable it: two peers must agree on the framing, and the default
    /// wire bytes stay byte-for-byte identical to 3.0.0 while this is off.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Wire:</b> a compressed payload sets the high bit of the 4-byte length prefix
    /// (<see cref="Framing.LengthPrefixFramer.CompressedFlag"/>). Valid lengths are at most 64MB, so that bit is
    /// never set on an uncompressed frame.
    /// </para>
    /// <para>
    /// <b>Where:</b> compression lives in the pipeline, not the transport — the frame is still
    /// <c>length + payload</c>, so the transport sees ordinary bytes. Message-channel transports (RUDP) have no
    /// length prefix and therefore cannot use it.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">The pipeline uses a message channel.</exception>
    public bool CompressionEnabled { get; set; }

    /// <summary>
    /// Smallest serialized payload that is compressed, in bytes (default 512). Below it the frame is sent
    /// raw: Brotli needs some input to pay for its own header, so compressing small payloads costs CPU and
    /// usually bytes.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public int CompressionThresholdBytes
    {
        get => _compressionThresholdBytes;
        set
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The compression threshold must be positive.");
            }

            _compressionThresholdBytes = value;
        }
    }

    /// <summary>
    /// Ceiling on a single decompressed frame (default <see cref="DefaultMaxFrameLength"/>, 4MB). A compressed
    /// frame may claim far more bytes than it occupies, so the receive side stops growing at this size and
    /// closes the session instead of letting a decompression bomb exhaust memory.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not in 1..<see cref="Framing.LengthPrefixFramer.MaxFrameLength"/>.</exception>
    public int MaxDecompressedFrameBytes
    {
        get => _maxDecompressedFrameBytes;
        set
        {
            if (value <= 0 || value > Framing.LengthPrefixFramer.MaxFrameLength)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value), value, $"The decompressed frame limit must be in 1..{Framing.LengthPrefixFramer.MaxFrameLength}.");
            }

            _maxDecompressedFrameBytes = value;
        }
    }

    /// <summary>
    /// Streaming (COM-F08) policy. <c>null</c> (default) leaves the stream channel off: no stream bytes are
    /// ever written and an inbound stream frame is refused, so a pipeline that never uses it behaves exactly
    /// as before. Setting it enables <see cref="MessagePipeline.OpenStreamAsync"/> and
    /// <see cref="MessagePipeline.StreamOpened"/>. Byte-stream transports only (TCP, IPC) — a message-channel
    /// pipeline (RUDP) rejects the configuration.
    /// </summary>
    public Streaming.StreamOptions? Streams { get; set; }

    /// <summary>
    /// Inbound rate limit (COM-F09). <c>null</c> (default) leaves it off — every received message is
    /// accepted, exactly as before. When set, each connection spends messages and bytes from two token
    /// buckets; a message over the limit is dropped (or disconnects the session, per
    /// <see cref="ReceiveRateLimitOptions.Policy"/>) and counted, while the burst allowance keeps normal
    /// spikes from being misread as abuse.
    /// </summary>
    public ReceiveRateLimitOptions? ReceiveRateLimit { get; set; }
}
