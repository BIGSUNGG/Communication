using System;

namespace Communication.IPC.Stream;

/// <summary>
/// Named-pipe transport options. Unset properties keep platform defaults — there is no
/// Nagle/keep-alive equivalent on pipes (same-machine transport, no half-open ocean crossing:
/// a closed peer breaks reads/writes immediately), so only the connect timeout and the
/// accept cap remain meaningful.
/// </summary>
public sealed class IpcTransportOptions
{
    private int? _connectTimeout;
    private int? _maxConnections;

    /// <summary>
    /// Connect attempt timeout (ms) for <see cref="IpcConnector.ConnectAsync"/>. A pipe server
    /// that does not exist (or has no free instance yet) blocks until this deadline, then the
    /// connect definitively fails (<c>false</c>). <c>null</c> waits indefinitely (platform
    /// default). Independent of cancellation — cancellation still throws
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
    /// Cap on concurrently accepted connections for <see cref="IpcListener.Start"/>. At the cap,
    /// newly accepted connections close immediately and accepting continues
    /// (connection-exhaustion defense). <c>null</c> = unlimited. A channel (session) leaves the
    /// count when disposed. On Unix the platform itself allows only one active server instance
    /// per pipe name — see <see cref="IpcListener"/> platform notes.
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
}
