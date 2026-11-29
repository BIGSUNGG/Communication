using System;
using System.IO.Pipes;

namespace Communication.IPC.Stream;

/// <summary>
/// Same-machine transport options, shared by the named-pipe transport (<see cref="IpcConnector"/>/<see cref="IpcListener"/>)
/// and the Unix domain socket transport (<see cref="UdsConnector"/>/<see cref="UdsListener"/>). Unset properties keep
/// platform defaults — there is no Nagle/keep-alive equivalent on either (same-machine transport, no half-open ocean
/// crossing: a closed peer breaks reads/writes immediately), so only the connect timeout and the accept cap remain
/// meaningful. Listener-side security knobs live in <see cref="IpcListenerOptions"/> and <see cref="UdsListenerOptions"/>.
/// </summary>
public sealed class IpcTransportOptions
{
    /// <summary>Default connect timeout (ms) — 5 seconds.</summary>
    public const int DefaultConnectTimeoutMs = 5_000;

    private int? _connectTimeout = DefaultConnectTimeoutMs;
    private int? _maxConnections;

    /// <summary>
    /// Connect attempt timeout (ms) for <see cref="IpcConnector.ConnectAsync"/>. A pipe server
    /// that does not exist (or has no free instance yet) blocks until this deadline, then the
    /// connect definitively fails (<c>false</c>). Default
    /// <see cref="DefaultConnectTimeoutMs"/> — an unbounded wait lets a reconnection loop pin a
    /// thread-pool thread per attempt (the connect call is blocking), so the timeout is short by
    /// default. <c>null</c> waits indefinitely (platform default). Independent of cancellation —
    /// cancellation still throws <see cref="OperationCanceledException"/>.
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

/// <summary>
/// Named-pipe listener (server) security options.
/// </summary>
/// <remarks>
/// <b>The library only addresses the pipe by name — it applies no ACL and no authentication.</b>
/// Tightening the ACL (e.g. a group/SID-scoped <c>PipeSecurity</c>) and any shared-secret
/// handshake are the application's responsibility; a same-machine attacker that can open the
/// name can talk to the server until the app rejects it.
/// </remarks>
public sealed class IpcListenerOptions
{
    /// <summary>
    /// Creates the server instance with <c>PipeOptions.CurrentUserOnly</c> so that only the account
    /// that created the pipe can connect to it. Default <c>true</c>. <b>Ignored on Unix</b> — there
    /// the platform governs access through the socket file and its directory permissions, and the
    /// flag has no effect.
    /// </summary>
    public bool CurrentUserOnly { get; set; } = true;

    /// <summary>
    /// Number of concurrent server instances created for the pipe name — the value handed to
    /// <see cref="NamedPipeServerStream"/> as <c>maxNumberOfServerInstances</c>. Default
    /// <see cref="UnboundedInstances"/> (unbounded): a server accepts concurrent
    /// connections as the platform allows. Set a positive value to cap concurrency — the listener then
    /// waits (once logged) until an instance is released before accepting the next connection. Unix
    /// caps it at one active instance per name regardless.
    /// </summary>
    /// <remarks>
    /// netstandard2.1 does not expose <c>PipeOptions.FirstPipeInstance</c>, so the listener cannot
    /// claim the name atomically: a same-account process that pre-creates the name is not rejected by
    /// the library. Use a handshake check (peer account/SID) or a shared secret in the application
    /// protocol when that threat matters.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or below <c>-1</c>.</exception>
    public int MaxInstances
    {
        get => _maxInstances;
        set
        {
            if (value == 0 || value < -1) throw new ArgumentOutOfRangeException(nameof(value));
            _maxInstances = value;
        }
    }

    /// <summary>
    /// Platform maximum for <c>maxNumberOfServerInstances</c>. netstandard2.1 does not expose
    /// <c>PipeStream.MaxAllowedServerInstances</c>, so the documented -1 value is used directly.
    /// </summary>
    public const int UnboundedInstances = -1;

    private int _maxInstances = UnboundedInstances;
}
