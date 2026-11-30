using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Communication.Shared.Observability;

namespace Communication.IPC.Stream;

/// <summary>
/// Unix-domain-socket client connection (AF_UNIX stream socket). Opens the connection only; the app
/// creates the session — <c>new IpcSession(connector.Channel!, converter, s => new MyHandler(s))</c>.
/// On success, exposes <see cref="Channel"/>.
/// </summary>
/// <remarks>
/// <b>Trust limitation — the connector addresses the socket path only and never verifies the
/// server's identity</b>: any process that can create or listen on the path is indistinguishable
/// from the intended server, so authentication is the application's responsibility (inspect the
/// server-provided credential via <see cref="UdsSocketByteChannel.TryGetPeerCredentials"/> where the
/// platform supports it, plus a shared-secret handshake). <b>At most one <see cref="ConnectAsync"/>
/// at a time per connector instance</b> (single flight) — concurrent calls are not protected. A
/// reconnection loop should await each attempt sequentially or create a fresh instance — the
/// reconnection contract matches <see cref="IpcConnector"/> and the TCP connector: a new attempt
/// clears <see cref="Channel"/>, a failed attempt leaves it <c>null</c>.
/// </remarks>
public sealed class UdsConnector
{
    /// <summary>The channel, available after a successful connect. <c>null</c> on failure.</summary>
    public IByteChannel? Channel { get; private set; }

    /// <summary>
    /// Test seam: the timeout task armed by the last connect attempt. A completed connect leaves it
    /// canceled (COM-PERF-007).
    /// </summary>
    internal Task? LastConnectTimeoutTask { get; private set; }

    /// <returns>Whether the connection succeeded. Cancellation throws <see cref="OperationCanceledException"/>.</returns>
    /// <remarks>
    /// With <paramref name="options"/> <c>null</c>, a fresh <see cref="IpcTransportOptions"/> is used — so
    /// the default <see cref="IpcTransportOptions.ConnectTimeout"/> (5s) applies to the plain overload
    /// too, and an absent socket fails the connect instead of hanging.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="socketPath"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The path is empty, contains a control character, or exceeds the platform limit.</exception>
    public async Task<bool> ConnectAsync(string socketPath, IpcTransportOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        UdsPath.Validate(socketPath, nameof(socketPath));

        CommunicationMetrics.RecordConnectAttempt(CommunicationMetrics.TransportIpc);

        IpcTransportOptions effective = options ?? new IpcTransportOptions();

        // Same contract as the other connectors: a new attempt drops the previous channel, so a
        // failed retry never exposes a stale (already disposed) one.
        Channel = null;

        Socket socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            // netstandard2.1 has no cancellable ConnectAsync on Socket — user cancellation disposes
            // the socket, failing the in-flight connect immediately.
            using CancellationTokenRegistration registration = cancellationToken.Register(() => socket.Dispose());

            Task connectTask = socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath));

            if (effective.ConnectTimeout is { } timeoutMs)
            {
                // Dedicated CTS, same as TcpConnector: the delay holds a timer until it fires, so a
                // connect that wins the race must cancel it in finally or every successful connect
                // leaves a timer armed for the whole timeout (COM-PERF-007).
                using CancellationTokenSource connectTimeout = new(timeoutMs);
                Task timeoutTask = Task.Delay(Timeout.Infinite, connectTimeout.Token);
                LastConnectTimeoutTask = timeoutTask; // test seam
                try
                {
                    if (await Task.WhenAny(connectTask, timeoutTask).ConfigureAwait(false) == timeoutTask)
                    {
                        socket.Dispose();
                        ObserveFault(connectTask);
                        return false;
                    }
                }
                finally
                {
                    connectTimeout.Cancel();
                }
            }

            await connectTask.ConfigureAwait(false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception)
        {
            // Missing path, permission denied, refused — a definitively failed connect returns
            // false, not a thrown exception (TCP/RUDP/IPC parity).
            socket.Dispose();
            return false;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            throw new OperationCanceledException(cancellationToken);
        }

        Channel = new UdsSocketByteChannel(socket);
        return true;
    }

    /// <summary>Observes the fault of an abandoned connect so it is never reported as unobserved.</summary>
    private static void ObserveFault(Task task)
    {
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
