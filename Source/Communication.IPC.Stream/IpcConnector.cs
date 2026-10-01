using System;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;

namespace Communication.IPC.Stream;

/// <summary>
/// Named-pipe client connection. Opens the connection only; the app creates the session —
/// <c>new IpcSession(connector.Channel!, converter, s => new MyHandler(s))</c>.
/// On success, exposes <see cref="Channel"/>.
/// </summary>
/// <remarks>
/// <b>At most one <see cref="ConnectAsync"/> at a time per connector instance</b> (single
/// flight) — concurrent calls are not protected. A reconnection loop should await each
/// attempt sequentially or create a fresh instance.
/// </remarks>
public sealed class IpcConnector
{
    /// <summary>The channel, available after a successful connect. <c>null</c> on failure.</summary>
    public IByteChannel? Channel { get; private set; }

    /// <returns>Whether the connection succeeded. Cancellation throws <see cref="OperationCanceledException"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="pipeName"/> is <c>null</c>.</exception>
    public async Task<bool> ConnectAsync(string pipeName, IpcTransportOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (pipeName is null) throw new ArgumentNullException(nameof(pipeName));

        // If a previous attempt's channel were left in place, a failed retry would still
        // expose a stale (already disposed) channel — cleared at attempt start to honor the
        // documented contract ("null on failure").
        Channel = null;

        NamedPipeClientStream client = new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            // netstandard2.1 has no cancellable ConnectAsync on pipes — cancellation disposes
            // the stream, which unblocks a blocked native connect (same pattern as the TCP
            // connector's netstandard2.1 workaround).
            using CancellationTokenRegistration registration = cancellationToken.Register(() =>
            {
                try
                {
                    client.Dispose();
                }
                catch
                {
                }
            });

            int timeout = options?.ConnectTimeout ?? Timeout.Infinite;
            await Task.Run(() => client.Connect(timeout), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception)
        {
            // No server / no free instance before the deadline (TimeoutException), pipe errors —
            // a definitively failed connect returns false, not a thrown exception.
            client.Dispose();
            return false;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            client.Dispose();
            throw new OperationCanceledException(cancellationToken);
        }

        Channel = new NamedPipeByteChannel(client);
        return true;
    }
}
