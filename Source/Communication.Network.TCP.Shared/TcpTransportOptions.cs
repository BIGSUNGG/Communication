using System;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Communication.Network.TCP;

/// <summary>
/// TCP transport options. Defaults are the safe side for a public network (see each property) —
/// unset properties in that list keep the OS/platform default (untouched).
/// </summary>
public sealed class TcpTransportOptions
{
    /// <summary>Default cap on concurrently accepted connections (public-internet safety).</summary>
    public const int DefaultMaxConnections = 1000;

    /// <summary>
    /// OS keep-alive settings. **Default: enabled, idle 60s, interval 15s, 4 retries** — a peer that
    /// vanishes without a FIN (power loss, NAT timeout) is reaped by the OS instead of holding a
    /// connection slot forever, while a live-but-idle session survives (public-internet safety).
    /// With <c>null</c>, keep-alive is left untouched (OS default).
    /// </summary>
    public SocketKeepAliveOptions? KeepAlive { get; set; } = CreateDefaultKeepAlive();

    /// <summary>
    /// Whether to disable Nagle's algorithm (TCP_NODELAY). Default <c>true</c> — the library
    /// already batches sends via coalescing, so Nagle would only add redundant latency.
    /// With <c>false</c>, the OS setting (Nagle enabled) is kept.
    /// </summary>
    public bool NoDelay { get; set; } = true;

    /// <summary>
    /// Cap on concurrently accepted connections. At the cap, newly accepted connections close
    /// immediately and accepting continues (connection-exhaustion defense). Default
    /// <see cref="DefaultMaxConnections"/> — shipping an uncapped listener is a slot-exhaustion
    /// surface on a public network (public-internet safety). <c>null</c> = unlimited. A channel
    /// (session) leaves the count when disposed.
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
    /// Connect attempt timeout (ms). Against an unresponsive host (half-open path), OS SYN
    /// retries can stretch to tens of seconds — setting this makes the connect definitively
    /// fail (<c>false</c>) within that time. <c>null</c> keeps the OS default. Independent of
    /// cancellation (<see cref="CancellationToken"/>) — cancellation still throws
    /// <see cref="OperationCanceledException"/>.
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
    /// TLS (SslStream) options. With <c>null</c> (default), the stream is plaintext — unchanged
    /// behavior. The server enables TLS when <see cref="TcpTlsOptions.ServerCertificate"/> is
    /// set; the client when this value is set. In both cases the TLS handshake completes after
    /// the connection is established, before any framed traffic. Handshake timeout:
    /// <see cref="TcpTlsOptions.HandshakeTimeout"/> (default 15s) — slowloris defense.
    /// </summary>
    public TcpTlsOptions? Tls { get; set; }

    private int? _maxConnections = DefaultMaxConnections;
    private int? _connectTimeout;

    private static SocketKeepAliveOptions CreateDefaultKeepAlive() => new()
    {
        Enabled = true,
        IdleTime = TimeSpan.FromSeconds(60),
        Interval = TimeSpan.FromSeconds(15),
        RetryCount = 4,
    };
}

/// <summary>
/// User settings for TCP keep-alive. An aid for detecting half-open connections, separate
/// from app-level heartbeats. Values are applied through the managed socket option names, which
/// .NET maps per platform (Windows, Linux, macOS). A platform or runtime that does not expose a
/// field (notably some Unity Players) ignores that field only — the others still apply.
/// </summary>
public sealed class SocketKeepAliveOptions
{
    /// <summary>Whether to enable keep-alive. With <c>false</c>, the entire option object is ignored.</summary>
    public bool Enabled { get; set; }

    /// <summary>Time after connection idle before the first probe. <see cref="TimeSpan.Zero"/> keeps the default (only on platforms that support it).</summary>
    public TimeSpan IdleTime { get; set; } = TimeSpan.Zero;

    /// <summary>Interval between probes. <see cref="TimeSpan.Zero"/> keeps the default (only on platforms that support it).</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// Number of unanswered probes before the OS reports the connection as dead (TCP_KEEPCNT).
    /// <c>0</c> keeps the platform default. Ignored on platforms that do not expose the setting.
    /// </summary>
    public int RetryCount { get; set; }
}

/// <summary>
/// Applies keep-alive socket options. Unsupported platform fields are silently ignored
/// (documented platform note).
/// </summary>
/// <remarks>
/// The detailed values use the managed <see cref="SocketOptionName"/> names, never raw platform
/// numbers. The managed numbers (<c>TcpKeepAliveTime</c>=3, <c>TcpKeepAliveRetryCount</c>=16,
/// <c>TcpKeepAliveInterval</c>=17) are the Winsock values; the .NET Unix socket PAL translates
/// them to the platform constants (Linux <c>TCP_KEEPIDLE</c>/<c>TCP_KEEPCNT</c>/<c>TCP_KEEPINTVL</c>,
/// macOS <c>TCP_KEEPALIVE</c>/<c>TCP_KEEPCNT</c>/<c>TCP_KEEPINTVL</c>) and returns <c>ENOTSUP</c> for
/// anything else. Passing the platform numbers directly therefore failed silently on Unix (Linux
/// <c>TCP_KEEPIDLE</c>=4 is not a managed option name) — and turned option 16 into
/// <c>TcpKeepAliveRetryCount</c>, writing the idle seconds into the retry count (COM-PERF-006).
/// On Windows the same names go to <c>setsockopt</c>, with the runtime falling back to
/// <c>SIO_KEEPALIVE_VALS</c> on builds older than 10 1709.
/// </remarks>
internal static class KeepAliveApplicator
{
    // The managed names from System.Net.Sockets on .NET 5+ (and the equivalent integer values the
    // runtime passes to the OS PAL). They are spelled out here because this library targets
    // netstandard2.1, whose SocketOptionName surface predates them.
    private const SocketOptionName TcpKeepAliveTime = (SocketOptionName)3;
    private const SocketOptionName TcpKeepAliveInterval = (SocketOptionName)17;
    private const SocketOptionName TcpKeepAliveRetryCount = (SocketOptionName)16;

    public static void Apply(Socket socket, SocketKeepAliveOptions? options)
    {
        if (options is null || !options.Enabled)
        {
            return;
        }

        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        }
        catch
        {
            return; // if keep-alive itself can't be enabled, the detailed values are moot.
        }

        if (options.IdleTime > TimeSpan.Zero)
        {
            TrySet(socket, TcpKeepAliveTime, (int)options.IdleTime.TotalSeconds);
        }

        if (options.Interval > TimeSpan.Zero)
        {
            TrySet(socket, TcpKeepAliveInterval, (int)options.Interval.TotalSeconds);
        }

        if (options.RetryCount > 0)
        {
            TrySet(socket, TcpKeepAliveRetryCount, options.RetryCount);
        }
    }

    private static void TrySet(Socket socket, SocketOptionName optionName, int value)
    {
        if (value <= 0)
        {
            return;
        }

        try
        {
            socket.SetSocketOption(SocketOptionLevel.Tcp, optionName, value);
        }
        catch
        {
            // unsupported on this platform — ignore.
        }
    }
}
