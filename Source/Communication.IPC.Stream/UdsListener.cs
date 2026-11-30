using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Communication.Shared.Observability;

namespace Communication.IPC.Stream;

/// <summary>
/// Unix-domain-socket listener (AF_UNIX stream socket). Accepts connections and hands each one to
/// <see cref="Accepted"/> as an <see cref="IByteChannel"/>; the app creates the session
/// (<c>new IpcSession(channel, converter, s => new MyHandler(s))</c>), exactly like the named-pipe
/// and TCP listeners.
/// </summary>
/// <remarks>
/// <para>
/// <b>Security.</b> On start the socket file is given <see cref="UdsListenerOptions.SocketFilePermissions"/>
/// (default <c>0600</c>); granting group/other access is an explicit opt-in. The socket file is
/// created by <c>bind</c> with the process umask for the moment before <c>chmod</c> runs, so keep
/// the parent directory owner-only when that window matters. <see cref="UdsListenerOptions.RequiredPeerUserId"/>
/// additionally rejects peers whose kernel-reported user id differs.
/// </para>
/// <para>
/// <b>Existing socket file.</b> A path that already exists is never deleted implicitly — start
/// fails with an <see cref="InvalidOperationException"/> so a stale socket from a crashed process is
/// removed deliberately (after confirming no server is running). <see cref="Stop"/> deletes the file
/// it bound; a replacement server must not bind the same path until Stop returns.
/// </para>
/// <para>
/// <b>Connection ownership.</b> Accepted channels belong to the app (and its sessions): <see cref="Stop"/>
/// stops accepting but does not dispose them, matching <see cref="IpcListener"/>. The
/// <see cref="IpcTransportOptions.MaxConnections"/> slot returns when the channel is disposed.
/// </para>
/// <para>
/// <b>Platform notes.</b> Windows 10 1803+ / Windows Server 2019+ support AF_UNIX, but socket file
/// permissions and peer credentials are Unix-only. The path limit is the platform's
/// <c>sockaddr_un.sun_path</c> (107 UTF-8 bytes on Linux/Windows, 103 on macOS) and is validated on
/// start and connect.
/// </para>
/// </remarks>
public sealed class UdsListener : IDisposable
{
    private const int ListenBacklog = 128;
    private const int RetryDelayMs = 50;

    private readonly string _socketPath;
    private readonly UdsListenerOptions _listenerOptions;
    private readonly object _gate = new();

    private Socket? _listener;
    private CancellationTokenSource? _cancellation;
    private Task? _acceptLoop;
    private bool _started;
    private bool _disposed;
    private bool _ownsSocketFile;
    private int _connectionCount;

    // Throttle for the no-subscriber warning: the accept loop is single-threaded, so a plain field is enough.
    private long _lastNoSubscriberWarningMs;

    /// <summary>Creates a listener for the given socket path. Nothing is bound until <see cref="Start"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="socketPath"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The path is empty, contains a control character, or exceeds the platform limit.</exception>
    public UdsListener(string socketPath, UdsListenerOptions? listenerOptions = null)
    {
        _socketPath = UdsPath.Validate(socketPath, nameof(socketPath));
        _listenerOptions = listenerOptions ?? new UdsListenerOptions();
    }

    /// <summary>The socket path this listener binds.</summary>
    public string SocketPath => _socketPath;

    /// <summary>Receives each accepted channel. The latest subscriber is read on every accept, so subscribing after <see cref="Start"/> works.</summary>
    public event Action<IByteChannel>? Accepted;

    /// <summary>Connections accepted and not yet released (channel disposed).</summary>
    public int ActiveConnectionCount => Volatile.Read(ref _connectionCount);

    /// <summary>
    /// Binds the socket path, applies the file permissions, and starts accepting.
    /// </summary>
    /// <param name="options">Accept options — only <see cref="IpcTransportOptions.MaxConnections"/> applies to a listener.</param>
    /// <exception cref="InvalidOperationException">Already started, disposed, or the path is already in use / cannot be bound.</exception>
    /// <exception cref="IOException">The socket file permissions could not be applied (fail-closed on Unix).</exception>
    /// <exception cref="PlatformNotSupportedException"><see cref="UdsListenerOptions.RequiredPeerUserId"/> is set on
    /// Windows, or Windows without <see cref="UdsListenerOptions.AllowAnyLocalUser"/> (an AF_UNIX socket has no file
    /// mode there, so the parent directory ACL alone decides who can connect).</exception>
    public void Start(IpcTransportOptions? options = null)
    {
        IpcTransportOptions effective = options ?? new IpcTransportOptions();

        lock (_gate)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(UdsListener));
            }

            if (_started)
            {
                throw new InvalidOperationException("The listener is already started.");
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                if (_listenerOptions.RequiredPeerUserId.HasValue)
                {
                    throw new PlatformNotSupportedException(
                        "Peer user-id validation is not available on Windows AF_UNIX sockets. " +
                        "Leave UdsListenerOptions.RequiredPeerUserId unset and authenticate in the application protocol.");
                }

                if (!_listenerOptions.AllowAnyLocalUser)
                {
                    // Fail-closed: on Windows the socket file has no mode, so whoever the parent directory ACL
                    // lets through can connect — and the library cannot see or tighten that ACL (COM-SEC-003).
                    throw new PlatformNotSupportedException(
                        "Windows AF_UNIX sockets have no file permissions, so every local account the socket path's " +
                        "parent directory ACL allows can connect. Bind under a directory restricted to this account " +
                        "(for example %LOCALAPPDATA%) and set UdsListenerOptions.AllowAnyLocalUser = true to accept " +
                        "that boundary, or use the named-pipe stack (IpcListenerOptions.CurrentUserOnly) instead.");
                }
            }

            Socket socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                // Never delete a path implicitly: an existing file means another server or a stale
                // socket from a crashed process — removing it silently could hijack a live server.
                if (File.Exists(_socketPath))
                {
                    throw new InvalidOperationException(
                        $"The unix-domain socket path '{_socketPath}' already exists — another server may be listening, " +
                        "or the file is a stale socket left by an earlier process. Remove the stale file only when no server is running.");
                }

                socket.Bind(new UnixDomainSocketEndPoint(_socketPath));
            }
            catch (SocketException e)
            {
                socket.Dispose();
                throw new InvalidOperationException(
                    $"Failed to bind the unix-domain socket '{_socketPath}' — the path is already in use by another server, " +
                    "its directory does not exist, or this account cannot create it (see the inner exception for the platform error).",
                    e);
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            try
            {
                UdsPath.SetPermissions(_socketPath, _listenerOptions.SocketFilePermissions);
                socket.Listen(ListenBacklog);
            }
            catch
            {
                socket.Dispose();
                DeleteSocketFile(); // never leave a half-configured socket behind
                throw;
            }

            _listener = socket;
            _ownsSocketFile = true;
            _started = true;
            _cancellation = new CancellationTokenSource();
            _acceptLoop = Task.Run(() => AcceptLoopAsync(socket, effective.MaxConnections, _cancellation.Token));
        }
    }

    /// <summary>
    /// Stops accepting and deletes the socket file (bounded wait for the accept loop). Accepted
    /// channels/sessions are left to the app, matching <see cref="IpcListener"/>.
    /// </summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (!_started)
            {
                return;
            }

            _started = false;

            try
            {
                _cancellation?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _listener?.Dispose();
            _listener = null;

            Task? loop = _acceptLoop;
            _acceptLoop = null;
            try
            {
                loop?.Wait(TimeSpan.FromSeconds(2)); // bounded — an unexpected loop fault must not hang Stop
            }
            catch (AggregateException)
            {
            }

            _cancellation?.Dispose();
            _cancellation = null;

            if (_ownsSocketFile)
            {
                _ownsSocketFile = false;
                DeleteSocketFile();
            }
        }
    }

    /// <summary>Stops the listener. Disposing twice is a no-op; a later <see cref="Start"/> is refused.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
        }

        Stop();

        lock (_gate)
        {
            _disposed = true;
            Accepted = null;
        }
    }

    private async Task AcceptLoopAsync(Socket listener, int? maxConnections, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.AcceptAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException e)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                Trace.TraceError($"IPC UDS accept exception — retrying in {RetryDelayMs}ms: {e}");
                if (!await DelayAsync(token).ConfigureAwait(false))
                {
                    return;
                }

                continue;
            }

            // Connection cap — the client's connect may already have succeeded; closing the
            // server side breaks it immediately (TCP/IPC parity). The count is always taken so the
            // slot exists for the channel's dispose hook.
            int active = Interlocked.Increment(ref _connectionCount);
            if (maxConnections is { } max && active > max)
            {
                Interlocked.Decrement(ref _connectionCount);
                CommunicationMetrics.RecordConnectRejected("max_connections", CommunicationMetrics.TransportIpc);
                client.Dispose();
                continue;
            }

            UdsSocketByteChannel channel;
            try
            {
                channel = new UdsSocketByteChannel(client, ReleaseConnection);
            }
            catch (Exception e)
            {
                Interlocked.Decrement(ref _connectionCount);
                client.Dispose();
                Trace.TraceError($"IPC UDS channel creation failed — closing the connection: {e.Message}");
                continue;
            }

            if (_listenerOptions.RequiredPeerUserId is { } requiredUserId)
            {
                if (!channel.TryGetPeerCredentials(out UdsPeerCredentials peer) || peer.UserId != requiredUserId)
                {
                    CommunicationMetrics.RecordConnectRejected("peer_credentials", CommunicationMetrics.TransportIpc);
                    channel.Dispose(); // releases the cap slot through the dispose hook
                    continue;
                }
            }

            HandOff(channel);
        }
    }

    /// <summary>Hands a channel to <see cref="Accepted"/>. A missing subscriber or a subscriber exception disposes the channel.</summary>
    private void HandOff(UdsSocketByteChannel channel)
    {
        Action<IByteChannel>? accepted = Accepted;
        if (accepted is null)
        {
            long now = Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1000);
            if (now - Interlocked.Read(ref _lastNoSubscriberWarningMs) >= 1000)
            {
                Interlocked.Exchange(ref _lastNoSubscriberWarningMs, now);
                Trace.TraceWarning("UDS accepted a connection but no Accepted subscriber is attached — the channel was disposed (throttled: at most one line per second).");
            }

            channel.Dispose();
            return;
        }

        try
        {
            accepted.Invoke(channel);
        }
        catch (Exception e)
        {
            Trace.TraceError($"Accept handler exception — disposing the channel and continuing to accept: {e.Message}");
            channel.Dispose();
        }
    }

    /// <summary>Releases the cap slot when a handed-off channel is disposed — by the session, the listener or the app.</summary>
    private void ReleaseConnection() => Interlocked.Decrement(ref _connectionCount);

    /// <summary>Waits one retry interval; returns <c>false</c> when the listener was cancelled meanwhile.</summary>
    private static async Task<bool> DelayAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(RetryDelayMs, token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Removes the socket file; a missing file or a permission error must not break teardown.</summary>
    private void DeleteSocketFile()
    {
        try
        {
            File.Delete(_socketPath);
        }
        catch (Exception e)
        {
            Trace.TraceWarning($"IPC UDS listener: could not delete the socket file '{_socketPath}': {e.Message}");
        }
    }
}
