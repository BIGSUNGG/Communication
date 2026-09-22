using System;
using System.Diagnostics;
using System.Net;
using Communication.Shared.Channels;

namespace Communication.Network.RUDP;

/// <summary>
/// RUDP accept. Accepted channels are delivered via <see cref="Accepted"/>; the app creates sessions.
/// With <c>RudpTransportOptions.MaxConnections</c> set, connection requests beyond the cap are
/// rejected immediately and accepting continues.
/// </summary>
/// <remarks>
/// Runs exactly one dedicated polling thread regardless of connection count. Receives move to
/// per-session dispatch queues, so app handlers never occupy the polling thread.
/// </remarks>
public sealed class RudpListener : IDisposable
{
    private readonly IPAddress _address;
    private readonly int _port;
    private RudpNetHost? _host;

    public RudpListener(IPAddress address, int port)
    {
        _address = address ?? throw new ArgumentNullException(nameof(address));
        _port = port;
    }

    /// <summary>
    /// Notifies an accepted channel. Exceptions thrown by app logic (session creation etc.) are isolated.
    /// </summary>
    /// <remarks>
    /// Message-oriented channels (RUDP) do not buffer messages that arrived before you
    /// subscribed — the <c>RudpSession</c> must be created **synchronously** at notification
    /// time (<c>new</c> inside the handler, then return). Handing the channel off to another
    /// thread and deferring session creation loses any messages arriving in between. TCP has
    /// no such window thanks to stream buffering.
    /// </remarks>
    public event Action<IMessageChannel>? Accepted;

    /// <summary>The actual bound port. Used for tests/registration when accepting on port 0 (ephemeral port).</summary>
    public int LocalPort => _host?.LocalPort ?? 0;

    /// <summary>Channels accepted but not yet reclaimed. The basis for enforcing the <c>MaxConnections</c> cap.</summary>
    public int ActiveConnectionCount => _host?.ActiveConnectionCount ?? 0;

    /// <exception cref="InvalidOperationException">Already started, or binding failed.</exception>
    public void Start(RudpTransportOptions? options = null)
    {
        if (_host != null)
        {
            throw new InvalidOperationException("The listener has already been started.");
        }

        RudpNetHost host = new(options);
        host.PeerAccepted = channel =>
        {
            // Read the latest subscriber on every accept — subscribers added after Start still
            // receive channels (same contract as TcpListener).
            Action<IMessageChannel>? accepted = Accepted;
            if (accepted is null)
            {
                channel.Dispose(); // no subscriber — dispose so the connection doesn't leak, then keep accepting.
                return;
            }

            accepted.Invoke(channel); // the host isolates exceptions and disposes the channel
        };

        if (!host.StartServer(_address, _port))
        {
            host.Dispose();
            throw new InvalidOperationException($"Failed to bind the RUDP listener ({_address}:{_port}).");
        }

        // The default connection key is a public constant, so key validation is not a real
        // defense — surface it to the operator at startup. Never log the key value itself
        // (secret-handling rule).
        if ((options?.ConnectionKey ?? RudpTransportOptions.DefaultConnectionKey) == RudpTransportOptions.DefaultConnectionKey)
        {
            Trace.TraceWarning(
                "The RUDP connection key started with the public default — replace RudpTransportOptions.ConnectionKey with an app-specific value on public networks.");
        }

        _host = host;
    }

    public void Stop()
    {
        RudpNetHost? host = _host;
        _host = null;
        host?.Dispose(); // NetManager.Stop(true) sends a disconnect message to connected peers, then tears down the thread
    }

    public void Dispose() => Stop();
}
