using System;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;

namespace Communication.IPC.Stream;

/// <summary>
/// Named-pipe accept loop. Accepted channels are delivered via <see cref="Accepted"/>; the app
/// creates sessions. With <c>IpcTransportOptions.MaxConnections</c> set, connections accepted
/// beyond the cap are closed immediately.
/// </summary>
/// <remarks>
/// <b>Platform note</b> — Windows supports multiple concurrent server instances per pipe name
/// (accepting keeps up as instances free up). Unix (where <c>System.IO.Pipes</c> is backed by
/// a single domain socket per name) allows one active server instance at a time: while a
/// connection is active, creating the next instance fails and the loop retries with a short
/// backoff until the active channel is disposed — effectively one concurrent connection per
/// pipe name on Unix. Multi-connection Unix IPC is a follow-up transport (UDS), not a named-pipe
/// concern.
/// </remarks>
public sealed class IpcListener : IDisposable
{
    private readonly string _pipeName;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _connectionCount; // accepted-but-not-yet-disposed channels — basis for cap enforcement
    private bool _loggedInstanceWait; // Unix single-instance backoff — trace once per wait burst

    /// <param name="pipeName">The pipe name clients connect to (server machine local).</param>
    public IpcListener(string pipeName)
    {
        _pipeName = pipeName ?? throw new ArgumentNullException(nameof(pipeName));
    }

    /// <summary>The pipe name this listener serves.</summary>
    public string PipeName => _pipeName;

    /// <summary>Notifies an accepted channel. Exceptions thrown by app logic (session creation etc.) are isolated.</summary>
    public event Action<IByteChannel>? Accepted;

    /// <summary>Channels accepted but not yet disposed. The basis for enforcing the <c>MaxConnections</c> cap.</summary>
    public int ActiveConnectionCount => Volatile.Read(ref _connectionCount);

    public void Start(IpcTransportOptions? options = null)
    {
        if (_cts != null)
        {
            throw new InvalidOperationException("The listener has already been started.");
        }

        _cts = new CancellationTokenSource();
        _acceptLoop = AcceptLoopAsync(_cts.Token, options);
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
    }

    public void Dispose() => Stop();

    private async Task AcceptLoopAsync(CancellationToken token, IpcTransportOptions? options)
    {
        bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        while (!token.IsCancellationRequested)
        {
            // Windows serves any number of concurrent instances; Unix caps at one per name.
            int maxInstances = windows ? NamedPipeServerStream.MaxAllowedServerInstances : 1;
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                _loggedInstanceWait = false;
            }
            catch (Exception e) when (!windows && IsNameHeldByActiveInstance(e))
            {
                // Unix: the single per-name instance is held by an active connection — wait for
                // it to end, then retry. Trace once per wait burst (the retry cadence is short).
                if (!_loggedInstanceWait)
                {
                    Trace.TraceInformation($"IPC listener: the pipe '{_pipeName}' has one active connection (Unix single-instance) — waiting for it to free the name before accepting the next.");
                    _loggedInstanceWait = true;
                }

                try
                {
                    await Task.Delay(50, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }
            catch (Exception e)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                // Transient instance-creation error — back off briefly, then retry. A persistent
                // failure would silently stop accepting, so leave a diagnostic (same convention
                // as the TCP accept loop's exception logging).
                Trace.TraceError($"IPC accept exception — retrying in 50ms: {e}");
                try
                {
                    await Task.Delay(50, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            try
            {
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryDispose(server);
                return;
            }
            catch (Exception e)
            {
                if (token.IsCancellationRequested)
                {
                    TryDispose(server);
                    return;
                }

                Trace.TraceError($"IPC WaitForConnection exception — retrying in 50ms: {e}");
                TryDispose(server);
                try
                {
                    await Task.Delay(50, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            // Connection cap — when exceeded, close immediately and keep accepting. The client's
            // connect may have succeeded at the pipe level; closing the server side breaks that
            // connection right away (same semantics as the TCP accept-and-close cap).
            int active = Interlocked.Increment(ref _connectionCount);
            if (options?.MaxConnections is { } max && active > max)
            {
                Interlocked.Decrement(ref _connectionCount);
                TryDispose(server);
                continue;
            }

            // The cap slot is released on Dispose — once the session disposes the channel (or
            // the session itself), the count drops.
            HandOff(new NamedPipeByteChannel(server, () => Interlocked.Decrement(ref _connectionCount)));
        }
    }

    /// <summary>Hands a channel to <see cref="Accepted"/>. A missing subscriber or a subscriber exception is isolated by disposing the channel.</summary>
    private void HandOff(NamedPipeByteChannel channel)
    {
        // Read the latest subscriber on every accept — subscribers added after Start still receive channels.
        Action<IByteChannel>? accepted = Accepted;
        if (accepted is null)
        {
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

    /// <summary>
    /// Whether an instance-creation failure means "the pipe name is held by an active instance"
    /// (Unix single-instance platform limit) — the wait-and-retry path. Anything else is a
    /// genuine creation error and takes the diagnostic retry path instead of masquerading as
    /// an active-connection wait.
    /// </summary>
    private static bool IsNameHeldByActiveInstance(Exception e)
        => e is IOException && e.InnerException is System.Net.Sockets.SocketException se
            && se.SocketErrorCode == System.Net.Sockets.SocketError.AddressAlreadyInUse;

    private static void TryDispose(NamedPipeServerStream server)
    {
        try
        {
            server.Dispose();
        }
        catch
        {
            // An exception during closing must not block the accept loop.
        }
    }
}
