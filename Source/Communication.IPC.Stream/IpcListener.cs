using System;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Communication.Shared.Observability;

namespace Communication.IPC.Stream;

/// <summary>
/// Named-pipe accept loop. Accepted channels are delivered via <see cref="Accepted"/>; the app
/// creates sessions. With <c>IpcTransportOptions.MaxConnections</c> set, connections accepted
/// beyond the cap are closed immediately.
/// **The library only addresses the pipe by name — it applies no ACL and no authentication**:
/// tightening the ACL and any shared-secret handshake are the application's responsibility
/// (see <see cref="IpcListenerOptions"/>). The first instance is created synchronously, so a name this
/// account cannot create fails <see cref="Start"/> with <see cref="InvalidOperationException"/> instead
/// of retrying forever. netstandard2.1 has no <c>PipeOptions.FirstPipeInstance</c>, so name squatting
/// by the *same* account is not prevented by the library — use a peer-account check or a shared
/// secret in the application handshake.
/// </summary>
/// <remarks>
/// <b>Platform note</b> — how many connections the listener serves at the same time follows
/// <see cref="IpcListenerOptions.MaxInstances"/> (one server instance per connection): the default
/// allows the platform maximum (unbounded budget), and a positive value caps it (a quiet wait, logged
/// once per burst, then the next instance is created when one is released). Unix (where
/// <c>System.IO.Pipes</c> is backed by a single domain socket per name) always allows one active
/// server instance per name — <see cref="IpcListenerOptions.MaxInstances"/> is ignored there.
/// Multi-connection Unix IPC is a follow-up transport (UDS), not a named-pipe concern.
/// </remarks>
public sealed class IpcListener : IDisposable
{
    // Contract note (R24): unlike TcpListener/RudpListener this listener does not track accepted
    // channels — IPC hands a raw IByteChannel to the app and the app owns the session. Stopping the
    // listener closes the listening pipe only; a server that reuses one shutdown path across
    // transports must dispose its IPC sessions itself.
    // Bounded retry for transient instance-creation failures (≈1s at the poll interval below).
    // A persistent failure stops accepting loudly instead of spinning forever (documented bound).
    private const int InstanceCreateRetryLimit = 20;
    private const int InstanceRetryDelayMs = 50;

    private readonly string _pipeName;
    private readonly IpcListenerOptions _listenerOptions;
    private readonly bool _windows;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _connectionCount; // accepted-but-not-yet-disposed channels — basis for cap enforcement
    private FileStream? _nameClaim; // cross-process claim on the pipe name (lock file) — prevents a second server sharing it
    private int _liveInstances;   // created-but-not-yet-disposed server instances (pending + connected) — basis for MaxInstances
    private bool _loggedInstanceWait; // instance-budget wait — trace once per wait burst
    private long _lastNoSubscriberWarningMs; // HandOff runs on the single accept loop — no interlock needed

    /// <param name="pipeName">The pipe name clients connect to (server machine local).</param>
    public IpcListener(string pipeName)
        : this(pipeName, null)
    {
    }

    /// <param name="pipeName">The pipe name clients connect to (server machine local).</param>
    /// <param name="listenerOptions">Listener security options — <c>null</c> uses the <see cref="IpcListenerOptions"/> defaults.</param>
    public IpcListener(string pipeName, IpcListenerOptions? listenerOptions)
    {
        _pipeName = pipeName ?? throw new ArgumentNullException(nameof(pipeName));
        _listenerOptions = listenerOptions ?? new IpcListenerOptions();
        _windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
    }

    /// <summary>The pipe name this listener serves.</summary>
    public string PipeName => _pipeName;

    /// <summary>Notifies an accepted channel. Exceptions thrown by app logic (session creation etc.) are isolated.</summary>
    public event Action<IByteChannel>? Accepted;

    /// <summary>Channels accepted but not yet disposed. The basis for enforcing the <c>MaxConnections</c> cap.</summary>
    public int ActiveConnectionCount => Volatile.Read(ref _connectionCount);

    /// <summary>
    /// Server instances this listener may hold at the same time. Unix enforces one active instance
    /// per pipe name itself, so the configured value is ignored there (documented platform note).
    /// </summary>
    private int MaxInstances => _windows ? _listenerOptions.MaxInstances : 1;

    /// <param name="options">Connection cap options — <c>null</c> uses the <see cref="IpcTransportOptions"/> defaults.</param>
    /// <exception cref="InvalidOperationException">Already started, or the pipe name is already taken (another server instance exists for it).</exception>
    public void Start(IpcTransportOptions? options = null)
    {
        if (_cts != null)
        {
            throw new InvalidOperationException("The listener has already been started.");
        }

        IpcTransportOptions effective = options ?? new IpcTransportOptions();

        // Claim the pipe name before creating any instance. Named-pipe server instances are shareable
        // by design (the OS hands a client to any instance), so without this claim a second server or
        // a squatter could serve the same name — the client would have no way to tell which one it
        // reached (security review round 2, R19).
        ClaimPipeName();

        // The first instance is created synchronously so that a pipe name this account cannot create
        // fails Start() loudly instead of leaving the accept loop retrying forever.
        NamedPipeServerStream first;
        try
        {
            first = CreateServerInstance();
        }
        catch (Exception e)
        {
            ReleasePipeNameClaim(); // otherwise this process keeps its own claim file and any later Start for the name fails permanently
            throw new InvalidOperationException(
                $"Failed to create the named pipe '{_pipeName}' — the name is already taken by another server instance, or this account cannot create it (see the inner exception for the platform error).",
                e);
        }

        _cts = new CancellationTokenSource();
        _acceptLoop = AcceptLoopAsync(first, _cts.Token, effective);
    }

    /// <summary>
    /// Stops accepting. Returns after the accept loop has exited and its pending pipe instance
    /// is disposed (bounded wait) — unlike TCP's single listening socket, a named pipe has one
    /// handle per pending instance, so returning before the teardown completes would leave a
    /// brief window where a client can connect to an instance that is about to be disposed
    /// (connect succeeds, connection immediately dead, never handed to <see cref="Accepted"/>).
    /// The join is bounded; a Stop raced from inside an <see cref="Accepted"/> handler stalls at
    /// most until the bound expires.
    /// </summary>
    public void Stop()
    {
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _cts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        _cts = null;

        Task? loop = _acceptLoop;
        _acceptLoop = null;
        if (loop != null)
        {
            try
            {
                loop.Wait(TimeSpan.FromSeconds(2)); // bounded — unexpected loop crashes must not hang Stop
            }
            catch (AggregateException)
            {
                // The accept loop exits clean on cancel; any residual fault must not block teardown.
            }
        }

        ReleasePipeNameClaim(); // the name is free again — another listener may claim it
    }

    public void Dispose() => Stop();

    private async Task AcceptLoopAsync(NamedPipeServerStream firstInstance, CancellationToken token, IpcTransportOptions options)
    {
        NamedPipeServerStream? server = firstInstance;
        int consecutiveCreateFailures = 0;

        while (!token.IsCancellationRequested)
        {
            if (server is null)
            {
                // Instance budget — only when a positive cap was configured (the default is
                // unbounded, so a normal server accepts concurrent connections).
                if (MaxInstances > 0 && Volatile.Read(ref _liveInstances) >= MaxInstances)
                {
                    if (!_loggedInstanceWait)
                    {
                        Trace.TraceInformation($"IPC listener: every server instance for the pipe '{_pipeName}' is in use (MaxInstances={MaxInstances}) — waiting for one to be released before accepting the next connection.");
                        _loggedInstanceWait = true;
                    }

                    if (!await DelayAsync(token).ConfigureAwait(false))
                    {
                        return;
                    }

                    continue;
                }

                try
                {
                    server = CreateServerInstance();
                    _loggedInstanceWait = false;
                    consecutiveCreateFailures = 0;
                }
                catch (Exception e)
                {
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    // Bounded retry — a creation failure that keeps repeating means accepting can
                    // never continue, so stop loudly instead of retrying forever (documented bound).
                    if (++consecutiveCreateFailures > InstanceCreateRetryLimit)
                    {
                        Trace.TraceError($"IPC listener: creating a server instance for the pipe '{_pipeName}' failed {consecutiveCreateFailures} times in a row — accepting is stopped: {e}");
                        return;
                    }

                    Trace.TraceError($"IPC accept exception — retrying in {InstanceRetryDelayMs}ms: {e}");
                    if (!await DelayAsync(token).ConfigureAwait(false))
                    {
                        return;
                    }

                    continue;
                }
            }

            if (server is null)
            {
                continue; // unreachable — documents the invariant above for the nullable flow analysis
            }

            try
            {
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                DisposeInstance(server);
                return;
            }
            catch (Exception e)
            {
                if (token.IsCancellationRequested)
                {
                    DisposeInstance(server);
                    return;
                }

                Trace.TraceError($"IPC WaitForConnection exception — retrying in {InstanceRetryDelayMs}ms: {e}");
                DisposeInstance(server);
                server = null;
                if (!await DelayAsync(token).ConfigureAwait(false))
                {
                    return;
                }

                continue;
            }

            // Connection cap — when exceeded, close immediately and keep accepting. The client's
            // connect may have succeeded at the pipe level; closing the server side breaks that
            // connection right away (same semantics as the TCP accept-and-close cap).
            int active = Interlocked.Increment(ref _connectionCount);
            if (options.MaxConnections is { } max && active > max)
            {
                Interlocked.Decrement(ref _connectionCount);
                CommunicationMetrics.RecordConnectRejected("max_connections", CommunicationMetrics.TransportIpc);
                DisposeInstance(server);
                server = null;
                continue;
            }

            // The cap slot and the instance budget are released on Dispose — once the session
            // disposes the channel (or the session itself), the counts drop.
            HandOff(new NamedPipeByteChannel(server, ReleaseConnection));
            server = null;
        }

        // Cancelled between creating an instance and waiting on it — release the pending one.
        if (server is not null)
        {
            DisposeInstance(server);
        }
    }

    /// <summary>
    /// Directory holding the per-user pipe-name claims. Internal because the security note in
    /// <c>Document/03-Reference/Configuration.md</c> documents its location and mode (0700 on Unix);
    /// tests assert both.
    /// </summary>
    internal static string ClaimDirectory => Path.Combine(
        Path.GetTempPath(),
        "ds-communication-ipc",
        Environment.UserName.Length == 0 ? "default" : SafeFileToken(Environment.UserName));

    /// <summary>Lock file that claims <paramref name="pipeName"/> for this machine/session (0600 on Unix).</summary>
    internal static string ClaimPath(string pipeName) => Path.Combine(ClaimDirectory, SafeFileToken(pipeName) + ".lock");

    /// <summary>
    /// Takes a cross-process claim on the pipe name so two servers cannot silently share it.
    /// The global namespace is used where permitted (covers every session on the machine); a session
    /// without that privilege falls back to the local namespace, which still blocks same-session squatters.
    /// On Unix the claim directory is made owner-only (0700) and the lock file 0600 — the shared temp
    /// root is world-traversable, so the default umask mode would expose the claim set and let another
    /// local account hold a lock to deny service.
    /// </summary>
    /// <exception cref="InvalidOperationException">Another live listener (or a squatter) already holds the name, or the claim directory/file cannot be restricted to this account (fail-closed).</exception>
    private void ClaimPipeName()
    {
        // A cross-process lock file, not a named Mutex: Mutex ownership is thread-affine, so a
        // listener started on one thread and stopped on another could never release it
        // (round-2 review NEW#4). FileShare.None is enforced cross-process on Windows and Unix.
        string directory = ClaimDirectory;
        Directory.CreateDirectory(directory);

        // COM-SEC-004: the claim lives under the shared temp root (/tmp is 1777), so a
        // umask-derived 0755 directory lets another local account list the claim set and
        // pre-create/hold a lock file, making every Start fail (a permanent local DoS). On Unix
        // keep the directory owner-only. A directory that cannot be made owner-only belongs to
        // someone else (or is immutable) — refuse to start instead of trusting a name that
        // account controls. Windows %TEMP% is already per-user, so its behavior is unchanged.
        if (!_windows)
        {
            try
            {
                UdsPath.SetMode(directory, 0x1C0); // 0700
            }
            catch (IOException e)
            {
                throw new InvalidOperationException(
                    $"The IPC name-claim directory '{directory}' is not private to this user (chmod 0700 failed): another local account may own it and could deny service or read the claim set. Refusing to start.",
                    e);
            }
        }

        string path = ClaimPath(_pipeName);
        FileStream claim;
        try
        {
            claim = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new InvalidOperationException(
                $"The named pipe '{_pipeName}' is already served by another listener (or a process holds the name). Two servers must not share a pipe name — clients cannot tell the instances apart.");
        }
        catch (UnauthorizedAccessException e)
        {
            // Fail-open with a diagnostic: silently disabling the claim would hide a security
            // control (round-3 NEW#3), but refusing to start would break deployments whose temp
            // directory is managed elsewhere.
            _nameClaim = null;
            Trace.TraceWarning($"IPC listener: could not claim the pipe name '{_pipeName}' (temp directory not writable) — name exclusivity is not enforced: {e.Message}");
            return;
        }

        // The file may pre-exist from an older build (umask mode, often 0644) — tighten it while
        // this process holds the claim. Failure means another account owns the file, so fail closed.
        if (!_windows)
        {
            try
            {
                UdsPath.SetMode(path, 0x180); // 0600
            }
            catch (IOException e)
            {
                claim.Dispose();
                throw new InvalidOperationException(
                    $"The IPC name-claim file '{path}' could not be restricted to owner-only (0600): another local account could read or pre-create the claim. Refusing to start.",
                    e);
            }
        }

        _nameClaim = claim;
    }

    /// <summary>Releases the cross-process name claim (Stop/Dispose).</summary>
    private void ReleasePipeNameClaim()
    {
        FileStream? claim = _nameClaim;
        _nameClaim = null;
        claim?.Dispose();
    }

    /// <summary>
    /// Maps a name to a collision-free filesystem-safe token (SHA-256 hex). A character
    /// substitution would let "svc-1" and "svc_1" share a claim file and fail each other
    /// (round-3 review NEW#2).
    /// </summary>
    private static string SafeFileToken(string name)
    {
        using System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create();
        byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(name));
        char[] token = new char[hash.Length * 2];
        for (int i = 0; i < hash.Length; i++)
        {
            token[i * 2] = HexDigit(hash[i] >> 4);
            token[i * 2 + 1] = HexDigit(hash[i] & 0x0F);
        }

        return new string(token);
    }

    private static char HexDigit(int value) => (char)(value < 10 ? '0' + value : 'a' + (value - 10));

    /// <summary>
    /// Creates one server instance and reserves its instance budget.
    /// </summary>
    private NamedPipeServerStream CreateServerInstance()
    {
        PipeOptions pipeOptions = PipeOptions.Asynchronous;

        if (_windows && _listenerOptions.CurrentUserOnly)
        {
            pipeOptions |= PipeOptions.CurrentUserOnly;
        }

        NamedPipeServerStream server = new(_pipeName, PipeDirection.InOut, MaxInstances, PipeTransmissionMode.Byte, pipeOptions);
        Interlocked.Increment(ref _liveInstances);
        return server;
    }

    /// <summary>Disposes a server instance that was not handed off (its instance budget returns immediately).</summary>
    private void DisposeInstance(NamedPipeServerStream server)
    {
        try
        {
            server.Dispose();
        }
        catch
        {
            // An exception during closing must not block the accept loop.
        }

        Interlocked.Decrement(ref _liveInstances);
    }

    /// <summary>
    /// Reclaims the connection slot and the instance budget when a handed-off channel is disposed —
    /// whether the session, the listener or the app closed it.
    /// </summary>
    private void ReleaseConnection()
    {
        Interlocked.Decrement(ref _connectionCount);
        Interlocked.Decrement(ref _liveInstances);
    }

    /// <summary>
    /// Waits one retry/poll interval. Returns <c>false</c> when the listener was cancelled meanwhile
    /// (not an error — the loop exits quietly).
    /// </summary>
    private static async Task<bool> DelayAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(InstanceRetryDelayMs, token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Hands a channel to <see cref="Accepted"/>. A missing subscriber or a subscriber exception is isolated by disposing the channel.</summary>
    private void HandOff(NamedPipeByteChannel channel)
    {
        // Read the latest subscriber on every accept — subscribers added after Start still receive channels.
        Action<IByteChannel>? accepted = Accepted;
        if (accepted is null)
        {
            // No subscriber is an app wiring bug: the client connects and is dropped immediately. Without a
            // line here an operator only sees "connects, then nothing" — the throwing-subscriber path below
            // already traces. Throttled so a connect storm cannot flood the log.
            long nowMs = Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1000);
            if (nowMs - _lastNoSubscriberWarningMs >= 1000)
            {
                _lastNoSubscriberWarningMs = nowMs;
                Trace.TraceWarning("IPC accepted a connection but no Accepted subscriber is attached — the channel was disposed (throttled: at most one line per second).");
            }

            channel.Dispose(); // no subscriber — dispose so the connection doesn't leak, then keep accepting.
            return;
        }

        try
        {
            accepted.Invoke(channel);
        }
        catch (Exception e)
        {
            Trace.TraceError($"Accept handler exception — disposing the channel and continuing to accept: {e}");
            channel.Dispose();
        }
    }
}
