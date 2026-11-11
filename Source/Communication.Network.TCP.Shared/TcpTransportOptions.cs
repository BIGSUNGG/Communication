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
/// from app-level heartbeats. Depending on the platform (notably the Unity Player),
/// <see cref="IdleTime"/>/<see cref="Interval"/> may be ignored.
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
internal static class KeepAliveApplicator
{
    // SIO_KEEPALIVE_VALS (Windows): [onoff 4B][keepalivetime ms 4B][keepaliveinterval ms 4B]
    private const int SioKeepAliveVals = unchecked((int)0x98000004);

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

        if (options.IdleTime <= TimeSpan.Zero && options.Interval <= TimeSpan.Zero && options.RetryCount <= 0)
        {
            return; // only "enable" was requested.
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            ApplyWindows(socket, options);
        }
        else
        {
            ApplyUnix(socket, options);
        }
    }

    private static void ApplyWindows(Socket socket, SocketKeepAliveOptions options)
    {
        // SIO_KEEPALIVE_VALS resets all three values at once. Unspecified fields get OS defaults.
        int idleMs = options.IdleTime > TimeSpan.Zero ? (int)options.IdleTime.TotalMilliseconds : 7_200_000;
        int intervalMs = options.Interval > TimeSpan.Zero ? (int)options.Interval.TotalMilliseconds : 1_000;

        byte[] input = new byte[12];
        BitConverter.GetBytes(1).CopyTo(input, 0);
        BitConverter.GetBytes(idleMs).CopyTo(input, 4);
        BitConverter.GetBytes(intervalMs).CopyTo(input, 8);

        try
        {
            socket.IOControl(SioKeepAliveVals, input, null);
        }
        catch
        {
            // ignored — covered by the platform note.
        }

        // SIO_KEEPALIVE_VALS has no retry count, so it is set separately (TCP_KEEPCNT=16 on
        // Windows 10 1709+; older builds reject it and keep the default).
        TrySetRaw(socket, 16, options.RetryCount);
    }

    private static void ApplyUnix(Socket socket, SocketKeepAliveOptions options)
    {
        // Linux: TCP_KEEPIDLE=4, TCP_KEEPINTVL=5 / macOS idle: TCP_KEEPALIVE=16.
        // Unsupported numbers are quietly filtered out via exceptions.
        if (options.IdleTime > TimeSpan.Zero)
        {
            int idleSeconds = (int)options.IdleTime.TotalSeconds;
            TrySetRaw(socket, 4, idleSeconds);
            TrySetRaw(socket, 16, idleSeconds);
        }

        if (options.Interval > TimeSpan.Zero)
        {
            TrySetRaw(socket, 5, (int)options.Interval.TotalSeconds);
        }

        // Retry count: Linux TCP_KEEPCNT=6 / macOS TCP_KEEPCNT=0x102. Unsupported numbers are
        // quietly filtered out via exceptions.
        TrySetRaw(socket, 6, options.RetryCount);
        TrySetRaw(socket, 0x102, options.RetryCount);
    }

    private static void TrySetRaw(Socket socket, int optionNumber, int value)
    {
        if (value <= 0)
        {
            return;
        }

        try
        {
            socket.SetSocketOption(SocketOptionLevel.Tcp, (SocketOptionName)optionNumber, value);
        }
        catch
        {
            // unsupported on this platform — ignore.
        }
    }
}
