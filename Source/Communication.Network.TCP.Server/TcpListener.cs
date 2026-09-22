using System;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;

namespace Communication.Network.TCP;

/// <summary>
/// TCP accept loop. Accepted channels are delivered via <see cref="Accepted"/>; the app creates sessions.
/// With <c>TcpTransportOptions.MaxConnections</c> set, connections accepted beyond the cap are closed immediately.
/// With <see cref="TcpTlsOptions.ServerCertificate"/> set on <c>TcpTransportOptions.Tls</c>,
/// every accepted connection completes a TLS handshake first, then the channel is delivered.
/// </summary>
public sealed class TcpListener : IDisposable
{
    private readonly IPAddress _address;
    private readonly int _port;
    private System.Net.Sockets.TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private int _connectionCount; // accepted-but-not-yet-disposed channels — basis for cap enforcement

    public TcpListener(IPAddress address, int port)
    {
        _address = address ?? throw new ArgumentNullException(nameof(address));
        _port = port;
    }

    /// <summary>Notifies an accepted channel. Exceptions thrown by app logic (session creation etc.) are isolated.</summary>
    public event Action<IByteChannel>? Accepted;

    /// <summary>The actual bound endpoint. Used for tests/registration when accepting on port 0 (ephemeral port).</summary>
    public EndPoint? LocalEndpoint => _listener?.LocalEndpoint;

    /// <summary>Channels accepted but not yet disposed. The basis for enforcing the <c>MaxConnections</c> cap.</summary>
    public int ActiveConnectionCount => Volatile.Read(ref _connectionCount);

    public void Start(TcpTransportOptions? options = null)
    {
        if (_listener != null)
        {
            throw new InvalidOperationException("The listener has already been started.");
        }

        System.Net.Sockets.TcpListener listener = new(_address, _port);
        listener.Start();
        _listener = listener;
        _cts = new CancellationTokenSource();
        _ = AcceptLoopAsync(listener, _cts.Token, options);
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        // Dispose the canceled CTS — Cancel pins the token state, so every escape path in the
        // accept loop ends through the canceled token (no new registrations after cancellation).
        // Disposing and nulling keeps the listener from holding the CTS after a stop (a restart
        // gets a fresh CTS; the pinned-old-CTS restart test protects this).
        try
        {
            _cts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        _cts = null;

        try
        {
            _listener?.Stop();
        }
        catch
        {
        }
        finally
        {
            _listener = null;
        }
    }

    public void Dispose() => Stop();

    private async Task AcceptLoopAsync(System.Net.Sockets.TcpListener listener, CancellationToken token, TcpTransportOptions? options)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                // Transient accept error — back off briefly, then retry. A persistent failure
                // would silently stop accepting, so leave a diagnostic (same convention as the
                // RUDP polling loop's exception logging).
                Trace.TraceError($"TCP accept exception — retrying in 50ms: {e}");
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

            // Apply socket options to the raw socket before wrapping. If a peer RSTs right
            // after the accept and the apply loses that race, drop only this connection —
            // letting the exception escape the loop would silently kill accepting and leave
            // the server taking no connections (total outage). KeepAliveApplicator isolates
            // internally already.
            try
            {
                client.NoDelay = options?.NoDelay ?? true;
                KeepAliveApplicator.Apply(client.Client, options?.KeepAlive);
            }
            catch (Exception e)
            {
                Trace.TraceError($"Failed to apply socket options to an accepted connection — closing it and continuing to accept: {e}");
                try
                {
                    client.Dispose();
                }
                catch
                {
                    // A close failure must not block the accept loop.
                }

                continue;
            }

            // Connection cap — when exceeded, roll back the count, close immediately, and keep accepting.
            int active = Interlocked.Increment(ref _connectionCount);
            if (options?.MaxConnections is { } max && active > max)
            {
                Interlocked.Decrement(ref _connectionCount);
                try
                {
                    client.Dispose();
                }
                catch
                {
                    // A close failure must not block the accept loop.
                }

                continue;
            }

            // TLS path — run the handshake in a per-connection task so the accept loop is
            // never occupied. A silent client's slowloris handshake then cannot delay
            // subsequent accepts. The cap slot is already reserved — on handshake failure
            // this task releases it; on success the channel's Dispose does.
            if (options?.Tls?.ServerCertificate is { } certificate)
            {
                _ = HandshakeTlsAsync(client, certificate, options.Tls, token);
                continue;
            }

            // The cap slot is released on Dispose — once the session disposes the channel (or
            // the session itself), the count drops. GetStream() can throw on a visibly dead
            // socket on Mono/.NET Framework-family runtimes — drop that window's failure per
            // connection too (the release hook is not yet registered at construction failure,
            // so the slot is reclaimed here).
            StreamByteChannel channel;
            try
            {
                channel = new StreamByteChannel(client, () => Interlocked.Decrement(ref _connectionCount));
            }
            catch (Exception e)
            {
                Trace.TraceError($"Failed to create the stream for an accepted connection — closing it and continuing to accept: {e}");
                try
                {
                    client.Dispose();
                }
                catch
                {
                    // A close failure must not block the accept loop.
                }

                Interlocked.Decrement(ref _connectionCount); // reclaim the reserved slot (hook not registered — exactly once)
                continue;
            }

            HandOff(channel);
        }
    }

    /// <summary>Completes the TLS handshake and hands off the channel only on success. Failures (protocol violations, timeout) are logged, cleaned up, and end quietly.</summary>
    private async Task HandshakeTlsAsync(TcpClient client, X509Certificate certificate, TcpTlsOptions tls, CancellationToken listenerToken)
    {
        SslStream? ssl = null;
        try
        {
            ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            Task handshake = ssl.AuthenticateAsServerAsync(
                certificate, clientCertificateRequired: false, enabledSslProtocols: SslProtocols.None, checkCertificateRevocation: false);
            if (!await TlsHandshake.AwaitAsync(ssl, handshake, tls.HandshakeTimeout).ConfigureAwait(false))
            {
                throw new TimeoutException($"The TLS handshake did not complete within {tls.HandshakeTimeout}ms.");
            }
        }
        catch (Exception e)
        {
            Trace.TraceError($"TLS handshake failed — closing the connection and continuing to accept: {e}");
            try
            {
                ssl?.Dispose(); // closing the stream also closes the inner NetworkStream → socket. If SslStream creation itself failed (null), the client is closed below.
            }
            catch
            {
                // A close failure must not block cleanup.
            }

            if (ssl is null)
            {
                try
                {
                    client.Dispose(); // failed before stream creation — dispose the client directly.
                }
                catch
                {
                    // A close failure must not block cleanup.
                }
            }

            Interlocked.Decrement(ref _connectionCount); // release the slot reserved by the accept loop
            return;
        }

        // Handshake completed after the listener stopped — discard it instead of raising
        // Accepted late from a stopped listener (release the slot the same way). The client
        // may finish its handshake, but the connection closes immediately. The nanosecond
        // window between check and raise is inherent residual racing in this class.
        if (listenerToken.IsCancellationRequested)
        {
            try
            {
                ssl.Dispose();
            }
            catch
            {
                // A close failure must not block cleanup.
            }

            Interlocked.Decrement(ref _connectionCount);
            return;
        }

        HandOff(new StreamByteChannel(ssl, client.Client, () => Interlocked.Decrement(ref _connectionCount)));
    }

    /// <summary>Hands a channel to <see cref="Accepted"/>. A missing subscriber or a subscriber exception is isolated by disposing the channel.</summary>
    private void HandOff(StreamByteChannel channel)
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
}
