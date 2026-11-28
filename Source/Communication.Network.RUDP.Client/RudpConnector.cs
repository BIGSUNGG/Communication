using System;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Communication.Shared.Observability;

namespace Communication.Network.RUDP;

/// <summary>
/// RUDP client connection. Opens the connection only; the app creates the session. On success,
/// exposes <see cref="Channel"/>.
/// </summary>
/// <remarks>
/// The client has exactly one peer, so the channel owns the internal host (polling thread +
/// NetManager) too — disposing the session or channel cleans up everything with nothing left
/// over. Incoming connection requests are rejected.
/// <b>At most one <see cref="ConnectAsync"/> at a time per connector instance</b> (single
/// flight) — concurrent calls are not protected. A reconnection loop should await each attempt
/// sequentially or create a fresh instance.
/// </remarks>
public sealed class RudpConnector
{
    /// <summary>The channel, available after a successful connect. <c>null</c> on failure.</summary>
    public IMessageChannel? Channel { get; private set; }

    /// <returns>Whether the connection succeeded. <c>false</c> on failure (rejected, unresolvable host, retries exhausted).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="host"/> is <c>null</c>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public async Task<bool> ConnectAsync(string host, int port, RudpTransportOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (host is null) throw new ArgumentNullException(nameof(host));

        CommunicationMetrics.RecordConnectAttempt(CommunicationMetrics.TransportRudp);

        // If a previous attempt's channel were left in place, a failed retry would still
        // expose a stale (already disposed) channel — cleared at attempt start to honor the
        // documented contract ("null on failure").
        Channel = null;

        RudpNetHost netHost = new(options);
        TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        netHost.PeerAccepted = channel =>
        {
            if (Channel is null)
            {
                Channel = channel;
                completion.TrySetResult(true);
                return;
            }

            channel.Dispose(); // a client keeps one connection — dispose extras
        };
        netHost.PeerFailed = () => completion.TrySetResult(false);

        if (!netHost.StartClient())
        {
            netHost.Dispose();
            return false;
        }

        // Cancellation cannot abort the connect attempt, so cancel the result wait and tear
        // down the host (same approach as TcpConnector).
        using CancellationTokenRegistration registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));

        if (!netHost.RequestConnect(host, port))
        {
            netHost.Dispose();
            return false;
        }

        bool connected;
        try
        {
            connected = await completion.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            netHost.Dispose();
            Channel = null;
            throw new OperationCanceledException(cancellationToken);
        }

        if (!connected)
        {
            netHost.Dispose();
            Channel = null;
            return false;
        }

        return true; // success — the channel takes ownership of the host
    }
}
