using System;

namespace Communication.Network.RUDP;

/// <summary>
/// RUDP transport options. Unset properties all use defaults, and LiteNetLib's remaining
/// tuning values are left untouched.
/// </summary>
public sealed class RudpTransportOptions
{
    /// <summary>
    /// Transport TLS (DTLS 1.2) options. When set, the handshake completes over the reliable
    /// channel after the connection is established, before the channel is delivered. The client
    /// enables TLS by setting the options object; the server does too, and
    /// <c>RudpListener.Start</c> requires a usable <see cref="RudpTlsOptions.ServerCertificate"/>
    /// (non-null, with its private key, unexpired) — a certificate-less TLS option is refused at
    /// startup (fail-closed) instead of failing every connection later. The default (<c>null</c>) is plaintext —
    /// unchanged behavior. **Both ends must use the same setting** (wire-incompatible).
    /// Adds the BouncyCastle.Cryptography dependency; BC types never appear on the public surface.
    /// </summary>
    public RudpTlsOptions? Tls { get; set; }

    /// <summary>Default connection key. Unless the app replaces it as a token/handshake identifier, connections are validated against this value.</summary>
    public const string DefaultConnectionKey = "DS_Communication.RUDP";

    /// <summary>
    /// Whether a <b>plaintext</b> listener may start with the public <see cref="DefaultConnectionKey"/>
    /// (<c>RudpListener.Start()</c>). Default <c>false</c> — fail-closed.
    /// </summary>
    /// <remarks>
    /// The default key is a published constant, so key validation with it accepts any client that
    /// read the documentation: the listener would treat an attacker as a peer before the app
    /// authenticates anything. A plaintext listener therefore refuses to start unless this is set
    /// or the key is replaced. Setting it is intended for loopback/development setups (and for
    /// tests that exercise transport behavior, not default security) — on a public network prefer
    /// <see cref="Tls"/> or at least an app-specific <see cref="ConnectionKey"/>.
    /// </remarks>
    public bool AllowInsecurePlaintextDefaults { get; set; }

    /// <summary>
    /// Default cap on concurrently accepted connections (<see cref="MaxConnections"/>). 1000 is a
    /// safe public-internet starting point: every accepted request holds a peer slot (and, with
    /// TLS, a handshake) before the app can authenticate it, so an unbounded default turns a
    /// connect flood into process memory/thread exhaustion. Raise it explicitly when the server
    /// really serves more.
    /// </summary>
    public const int DefaultMaxConnections = 1000;

    /// <summary>Default disconnect-detection time (ms). With no packets from the peer for this long, the peer is considered disconnected.</summary>
    public const int DefaultDisconnectTimeoutMs = 5000;

    /// <summary>
    /// Default cap on DTLS handshakes running at the same time — <see cref="Environment.ProcessorCount"/> × 2.
    /// The handshake blocks for up to <see cref="RudpTlsOptions.HandshakeTimeout"/>, so without a
    /// cap a connect flood can exhaust the process thread budget and stall every session.
    /// </summary>
    public static int DefaultMaxConcurrentHandshakes => Environment.ProcessorCount * 2;

    /// <summary>
    /// Cap on concurrently accepted connections. At the cap, connection requests are rejected
    /// immediately and accepting continues (connection-exhaustion defense). Default
    /// <see cref="DefaultMaxConnections"/> (1000); <c>null</c> = unlimited. A peer leaves the
    /// count when disconnected or when the channel is disposed. Meaningful on the server side only.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int? MaxConnections
    {
        get => _maxConnections;
        set
        {
            if (value is { } v && v <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _maxConnections = value;
        }
    }

    /// <summary>
    /// Cap on concurrently accepted connections <b>per remote IP address</b> — the narrower
    /// ceiling next to <see cref="MaxConnections"/>: a single host cannot fill the global budget.
    /// Counted from the connection request's remote address (IPv4-mapped IPv6 addresses are
    /// folded onto IPv4, so changing address family does not buy a second budget) and released on
    /// every path that returns the slot (cap rejection, key mismatch, channel reclaim,
    /// disconnect before the channel exists). <c>null</c> (default) = no per-address cap.
    /// Meaningful on the server side only.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int? MaxConnectionsPerIp
    {
        get => _maxConnectionsPerIp;
        set
        {
            if (value is { } v && v <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _maxConnectionsPerIp = value;
        }
    }

    /// <summary>
    /// Cap on connection <b>attempts per remote IP address per second</b> — the rate axis next to
    /// the concurrent ceiling <see cref="MaxConnectionsPerIp"/>. A peer that connects and drops
    /// immediately keeps its slot count low while churning bookings; this gate refuses the attempt
    /// <b>before any slot is booked</b>, so a flood cannot cycle the per-address and global budgets.
    /// Burst capacity is <c>ceil(rate)</c> attempts (a sub-1/s rate still admits one) and tokens
    /// refill continuously at the configured rate. Over-limit attempts are rejected without
    /// accepting a peer and are counted as <c>communication.connect.rejected</c> with reason
    /// <c>rate_limited_per_ip</c>. <c>null</c> (default) = no attempt-rate limit, so existing
    /// deployments keep their behavior. Meaningful on the server side only.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero, negative, NaN or infinite.</exception>
    public double? ConnectionAttemptsPerSecond
    {
        get => _connectionAttemptsPerSecond;
        set
        {
            if (value is { } v && (!(v > 0) || double.IsInfinity(v)))
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            _connectionAttemptsPerSecond = value;
        }
    }

    /// <summary>
    /// Default cap on packets already waiting in a peer's reliable send queue — see
    /// <see cref="MaxPendingReliablePackets"/>.
    /// </summary>
    public const int DefaultMaxPendingReliablePackets = 2048;

    /// <summary>
    /// Cap on packets already waiting in a peer's reliable send queue (backpressure in packets).
    /// A send on a reliable method (<see cref="RudpDeliveryMethod.ReliableOrdered"/>,
    /// <see cref="RudpDeliveryMethod.ReliableUnordered"/>) whose queue has reached the cap fails
    /// locally with <see cref="Communication.Shared.Messages.SendRejectedException"/> instead of queueing more — the message
    /// never reaches the wire, and the failure surfaces through <c>MessagePipeline.SendFailed</c>.
    /// LiteNetLib exposes no byte counter for that queue, so the bound is in packets. Unreliable
    /// sends are unaffected, and so is <see cref="RudpDeliveryMethod.ReliableSequenced"/> (LiteNetLib
    /// keeps only its last packet). Default <see cref="DefaultMaxPendingReliablePackets"/>;
    /// <c>null</c> disables the check.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int? MaxPendingReliablePackets
    {
        get => _maxPendingReliablePackets;
        set
        {
            if (value is { } v && v <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _maxPendingReliablePackets = value;
        }
    }

    /// <summary>
    /// Reassembly cap in fragments (LiteNetLib's <c>MaxFragmentsCount</c>). A reliable message is
    /// reassembled up to <c>fragments × (MTU − headers)</c> bytes, and the LiteNetLib default
    /// (65535 ≈ 90MB at a 1400-byte MTU) lets one peer push far more memory into reassembly than
    /// <c>MessageQueueOptions.MaxFrameLength</c> ever accepts. Lowering this keeps the reassembly
    /// bound just above the frame limit: it is the <b>outermost</b> memory ceiling on the receive
    /// path — it applies <b>before</b> the pipeline-level <c>MaxFrameLength</c> check (which only
    /// sees the already assembled message, and before deserialization). With TLS the DTLS
    /// envelope layer reassembles first under its own record caps. <c>null</c> (default) derives the
    /// bound from the pipeline frame budget (4MB / 1200B payload + slack ≈ 3503 fragments), so a
    /// default deployment cannot buffer ~90MB per peer. <b>If you raise
    /// <c>MessageQueueOptions.MaxFrameLength</c> above 4MB, set this explicitly</b> — otherwise
    /// LiteNetLib drops the oversized message during reassembly and the pipeline never sees it.
    /// Values above 65535 are pointless (the wire fragment counter is 16-bit). Applies to whichever host the options are passed to (server or client).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int? MaxFragmentsCount
    {
        get => _maxFragmentsCount;
        set
        {
            if (value is { } v && v <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _maxFragmentsCount = value;
        }
    }

    /// <summary>
    /// Disconnect-detection time (ms). Default <see cref="DefaultDisconnectTimeoutMs"/>.
    /// UDP has no end-of-stream, so this is the only half-open detection signal — separate
    /// from app-level heartbeats.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int DisconnectTimeout
    {
        get => _disconnectTimeout;
        set
        {
            if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _disconnectTimeout = value;
        }
    }

    /// <summary>
    /// Connection-request validation key. The server accepts only requests carrying this key;
    /// the client connects with it. Default <see cref="DefaultConnectionKey"/>.
    /// </summary>
    /// <exception cref="ArgumentNullException">The value is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The value is an empty string.</exception>
    public string ConnectionKey
    {
        get => _connectionKey;
        set
        {
            if (value is null) throw new ArgumentNullException(nameof(value));
            if (value.Length == 0) throw new ArgumentException("The connection key cannot be an empty string.", nameof(value));
            _connectionKey = value;
        }
    }

    /// <summary>Whether to also bind an IPv6 socket. Default <c>false</c> (IPv4 only).</summary>
    public bool IPv6 { get; set; }

    /// <summary>
    /// Enables packet integrity checking (CRC32c layer). Appends a CRC32c checksum (4 bytes) to
    /// every sent packet and discards checksum-violating packets on receive **before any
    /// protocol processing** — since the IPv4 UDP checksum may be 0 (disabled), this stops
    /// corrupted packets from seeping through to the app at the transport edge (violating
    /// connection requests never even reserve a slot).
    /// <b>Both ends must use the same setting</b> (wire-incompatible — CRC-enabled peers cannot
    /// talk to CRC-disabled peers). This is tamper <b>detection</b>, not prevention — an
    /// unkeyed CRC can be recomputed by an active attacker. No confidentiality or
    /// authentication (traffic stays plaintext). Default <c>false</c>.
    /// </summary>
    public bool Crc32cEnabled { get; set; }

    /// <summary>
    /// Client connect-attempt timeout (ms). When the host stays silent (packet loss, black
    /// hole), connect failure is decided only by LiteNetLib's retransmission exhaustion, whose
    /// default is fixed at ~5 seconds (500ms × 10). Setting this makes the connect definitively
    /// fail within that time (converted to an attempt count at a 100ms retry interval).
    /// <c>null</c> keeps the LiteNetLib default. Does not affect the server.
    /// </summary>
    public int? ConnectTimeout
    {
        get => _connectTimeout;
        set
        {
            if (value is { } v && v <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _connectTimeout = value;
        }
    }

    /// <summary>
    /// Cap on DTLS handshakes running at the same time. Each handshake blocks for up to
    /// <see cref="RudpTlsOptions.HandshakeTimeout"/> (15s by default), so an uncapped connect
    /// flood can starve every other session. A handshake that finds no free permit is rejected
    /// immediately — the peer is disconnected and no queue forms (a client sees ConnectAsync fail);
    /// the timeout still applies to admitted handshakes.
    /// <c>null</c> (default) uses <see cref="DefaultMaxConcurrentHandshakes"/>. Meaningful only
    /// when <see cref="Tls"/> is set.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int? MaxConcurrentHandshakes
    {
        get => _maxConcurrentHandshakes;
        set
        {
            if (value is { } v && v <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _maxConcurrentHandshakes = value;
        }
    }

    private int? _maxConnections = DefaultMaxConnections;
    private int? _maxConnectionsPerIp;
    private double? _connectionAttemptsPerSecond;
    private int? _maxPendingReliablePackets = DefaultMaxPendingReliablePackets;
    private int? _maxFragmentsCount;
    private int _disconnectTimeout = DefaultDisconnectTimeoutMs;
    private string _connectionKey = DefaultConnectionKey;
    private int? _connectTimeout;
    private int? _maxConcurrentHandshakes;
}
