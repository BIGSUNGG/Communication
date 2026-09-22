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
    /// channel after the connection is established, before the channel is delivered. The
    /// server enables TLS when <see cref="RudpTlsOptions.ServerCertificate"/> is set; the
    /// client when the options object itself is set. The default (<c>null</c>) is plaintext —
    /// unchanged behavior. **Both ends must use the same setting** (wire-incompatible).
    /// Adds the BouncyCastle.Cryptography dependency; BC types never appear on the public surface.
    /// </summary>
    public RudpTlsOptions? Tls { get; set; }

    /// <summary>Default connection key. Unless the app replaces it as a token/handshake identifier, connections are validated against this value.</summary>
    public const string DefaultConnectionKey = "DS_Communication.RUDP";

    /// <summary>Default disconnect-detection time (ms). With no packets from the peer for this long, the peer is considered disconnected.</summary>
    public const int DefaultDisconnectTimeoutMs = 5000;

    /// <summary>
    /// Cap on concurrently accepted connections. At the cap, connection requests are rejected
    /// immediately and accepting continues (connection-exhaustion defense). <c>null</c> =
    /// unlimited. A peer leaves the count when disconnected or when the channel is disposed.
    /// Meaningful on the server side only.
    /// </summary>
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

    private int? _maxConnections;
    private int _disconnectTimeout = DefaultDisconnectTimeoutMs;
    private string _connectionKey = DefaultConnectionKey;
    private int? _connectTimeout;
}
