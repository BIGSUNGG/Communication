using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Communication.Shared.Observability;

namespace Communication.Network.TCP;

/// <summary>
/// TCP accept loop. Accepted channels are delivered via <see cref="Accepted"/>; the app creates sessions.
/// With <c>TcpTransportOptions.MaxConnections</c> (default 1000) set, connections accepted beyond the cap are closed immediately.
/// With <see cref="TcpTlsOptions.ServerCertificate"/> set on <c>TcpTransportOptions.Tls</c>,
/// every accepted connection completes a TLS handshake first, then the channel is delivered.
/// <b>Stopping the listener also stops accepted sessions</b> — <see cref="Stop"/>/<see cref="Dispose"/>
/// dispose every accepted session (and any accepted channel the app has not turned into a session), so
/// each session ends with <c>Disconnected(Local)</c> instead of silently surviving the listener.
/// </summary>
public sealed class TcpListener : IDisposable
{
    private readonly IPAddress _address;
    private readonly int _port;
    private readonly object _connectionsGate = new();
    private readonly Dictionary<IByteChannel, byte> _acceptedChannels = new(); // guarded by _connectionsGate

    // HandOff runs on the single accept loop, so a plain field is enough (no interlock).
    private long _lastNoSubscriberWarningMs;
    private System.Net.Sockets.TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private int _connectionCount; // accepted-but-not-yet-disposed channels — basis for cap enforcement
    private bool _accepting;      // false until Start and after Stop — a handoff outside this window is not registered for the stop teardown
    private TcpTransportOptions? _options;            // guarded by _connectionsGate — the live options, so rotation sees the TLS knobs
    private X509Certificate? _activeServerCertificate; // volatile — swapped by RotateCertificate and re-read on every accept

    /// <summary>
    /// The platform default client-certificate verdict, restated so it can be observed: a certificate is accepted
    /// only when the platform reported no policy errors — the same rule <see cref="SslStream"/> applies when no
    /// validation callback is configured.
    /// </summary>
    private static readonly RemoteCertificateValidationCallback DefaultClientCertificateValidation =
        static (_, _, _, errors) => errors == SslPolicyErrors.None;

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

    /// <summary>Test seam — throws right before a TLS channel's hand-off, so the slot-reclaim path on a hand-off failure can be covered (COM-ARCH-001).</summary>
    internal Action? InjectHandOffFault { get; set; }

    /// <summary>Test seam — throws after a TLS channel is created but before it is handed off, so the created-channel failure branch is covered too (COM-ARCH-001).</summary>
    internal Action? InjectPostCreateFault { get; set; }

    /// <remarks>
    /// With <paramref name="options"/> <c>null</c>, a fresh <see cref="TcpTransportOptions"/> is used — so the
    /// safe defaults (<see cref="TcpTransportOptions.MaxConnections"/> = 1000, keep-alive on) apply to the
    /// plain overload too.
    /// </remarks>
    public void Start(TcpTransportOptions? options = null)
    {
        if (_listener != null)
        {
            throw new InvalidOperationException("The listener has already been started.");
        }

        TcpTransportOptions effective = options ?? new TcpTransportOptions();

        // A TLS option without a certificate would silently accept plaintext (fail-open): the
        // caller believes the port is encrypted. Refuse to start instead — RUDP's R3 guard is the
        // same contract.
        if (effective.Tls is not null && effective.Tls.ServerCertificate is null)
        {
            throw new InvalidOperationException(
                "Tls is configured but ServerCertificate is null; refusing to start in plaintext. " +
                "Set TcpTlsOptions.ServerCertificate, or leave Tls null to run without TLS.");
        }

        System.Net.Sockets.TcpListener listener = new(_address, _port);
        listener.Start();
        _listener = listener;
        _cts = new CancellationTokenSource();
        lock (_connectionsGate)
        {
            _accepting = true;
            _options = effective;
        }

        Volatile.Write(ref _activeServerCertificate, effective.Tls?.ServerCertificate);

        _ = AcceptLoopAsync(listener, _cts.Token, effective);
    }

    /// <summary>
    /// Replaces the server certificate for connections accepted from now on — a runtime certificate
    /// rotation without a restart. Existing connections keep the certificate they handshook with
    /// (<see cref="SslStream"/> captured it), so a rotation never disconnects a live session: only new
    /// connections use the new certificate, and a client that still pins the old one is rejected on its
    /// next connect. The caller owns the certificate (an <see cref="X509Certificate2"/> with its private
    /// key) and must keep it valid for the whole rotation window.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="certificate"/> is null.</exception>
    /// <exception cref="ArgumentException">The certificate is not an <see cref="X509Certificate2"/>, has no
    /// private key, or has already expired — serving it could not succeed, so it is refused up front
    /// (fail-closed) instead of failing every new handshake.</exception>
    /// <exception cref="InvalidOperationException">The listener is not started, or TLS is not configured.</exception>
    public void RotateCertificate(X509Certificate certificate)
    {
        if (certificate is null)
        {
            throw new ArgumentNullException(nameof(certificate));
        }

        if (certificate is not X509Certificate2 certificate2)
        {
            throw new ArgumentException(
                "Rotation requires an X509Certificate2 that carries its private key; import the PFX instead of a bare certificate.",
                nameof(certificate));
        }

        if (!certificate2.HasPrivateKey)
        {
            throw new ArgumentException("The new server certificate must include its private key.", nameof(certificate));
        }

        if (certificate2.NotAfter <= DateTime.Now)
        {
            throw new ArgumentException(
                $"The new server certificate expired at {certificate2.NotAfter:O}; refusing to serve an expired certificate.",
                nameof(certificate));
        }

        TcpTlsOptions tls;
        lock (_connectionsGate)
        {
            if (!_accepting || _options is null)
            {
                throw new InvalidOperationException("Start the listener before rotating its certificate.");
            }

            if (_options.Tls is not { } liveOptions)
            {
                throw new InvalidOperationException(
                    "TLS is not configured for this listener; set TcpTransportOptions.Tls (with a ServerCertificate) before Start.");
            }

            tls = liveOptions;
            Volatile.Write(ref _activeServerCertificate, certificate2);
            tls.ServerCertificate = certificate2; // keep the options object the caller passed to Start in sync
        }

        // Report an already-near-expiry new certificate immediately — otherwise the first signal would
        // be the next accept (and none at all on an idle listener).
        TlsCertificateHealth.WarnIfExpiring(certificate2, tls, isServerCertificate: true);
    }

    public void Stop()
    {
        // Stop tracking first: a channel handed off after this point is disposed instead of
        // registered, so the teardown below cannot miss one.
        List<IByteChannel> channels;
        lock (_connectionsGate)
        {
            _accepting = false;
            _options = null;
            channels = new List<IByteChannel>(_acceptedChannels.Keys);
            _acceptedChannels.Clear();
        }

        Volatile.Write(ref _activeServerCertificate, null);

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

        // Symmetric with RUDP: closing the listener stops the connections it accepted. A session is
        // disposed (→ Disconnected(Local), its channel torn down by the session) and a channel the
        // app never wrapped in a session is closed directly.
        foreach (IByteChannel channel in channels)
        {
            StopAcceptedConnection(channel);
        }
    }

    public void Dispose() => Stop();

    /// <summary>
    /// Stops one accepted connection. The owner session is disposed first so the app observes
    /// <c>Disconnected(Local)</c> rather than a silent socket close (which would surface as a
    /// remote/EOF disconnect or not at all).
    /// </summary>
    private static void StopAcceptedConnection(IByteChannel channel)
    {
        TcpSession? session = TcpSessionRegistry.FindOwner(channel);
        if (session is not null)
        {
            try
            {
                session.Dispose();
                return;
            }
            catch (Exception e)
            {
                Trace.TraceError($"Failed to stop an accepted session — closing its channel instead: {e}");
            }
        }

        try
        {
            channel.Dispose();
        }
        catch
        {
            // A close failure must not block listener teardown.
        }
    }

    /// <summary>
    /// Registers an accepted channel for the stop teardown. Returns <c>false</c> when the listener
    /// stopped meanwhile — the connection is then already owned by the app and left alone.
    /// </summary>
    private bool TryTrack(IByteChannel channel)
    {
        lock (_connectionsGate)
        {
            if (!_accepting)
            {
                return false;
            }

            // The app may have disposed the channel inside the Accepted handler (a rejecting server
            // does exactly that). Its Dispose hook already ran, so registering it now would leave an
            // entry with no remover — one leak per rejected connection for the listener's lifetime
            // (round-3 NEW#1).
            if (!channel.IsConnected)
            {
                return false;
            }

            _acceptedChannels[channel] = 0;
            return true;
        }
    }

    /// <summary>
    /// Reclaims the connection slot and the accepted-channel registry entry. Runs exactly once per
    /// channel (the channel's Dispose hook) — whether the listener, the session or the app closed it,
    /// so a long-lived listener does not accumulate disposed entries.
    /// </summary>
    private void ReleaseConnection(IByteChannel? channel)
    {
        if (channel is not null)
        {
            lock (_connectionsGate)
            {
                _acceptedChannels.Remove(channel);
            }
        }

        Interlocked.Decrement(ref _connectionCount);
    }

    /// <summary>Wraps an established plaintext connection in a channel whose Dispose reclaims the cap slot and the registry entry.</summary>
    private StreamByteChannel CreateTrackedChannel(TcpClient client)
    {
        StreamByteChannel? channel = null;
        channel = new StreamByteChannel(client, () => ReleaseConnection(channel));
        return channel!; // assigned before the hook can run (the hook fires on Dispose only)
    }

    /// <summary>Wraps an authenticated TLS stream in a channel whose Dispose reclaims the cap slot and the registry entry.</summary>
    private StreamByteChannel CreateTrackedChannel(SslStream ssl, Socket socket)
    {
        StreamByteChannel? channel = null;
        channel = new StreamByteChannel(ssl, socket, () => ReleaseConnection(channel));
        return channel!; // assigned before the hook can run (the hook fires on Dispose only)
    }

    private async Task AcceptLoopAsync(System.Net.Sockets.TcpListener listener, CancellationToken token, TcpTransportOptions options)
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
                client.NoDelay = options.NoDelay;
                KeepAliveApplicator.Apply(client.Client, options.KeepAlive);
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
            if (options.MaxConnections is { } max && active > max)
            {
                Interlocked.Decrement(ref _connectionCount);
                CommunicationMetrics.RecordConnectRejected("max_connections", CommunicationMetrics.TransportTcp);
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
            if (options.Tls is { } tls)
            {
                // The certificate is published before this loop starts and only Stop clears it, so a
                // null certificate here means Stop is racing the accept: close rather than hand a
                // plaintext channel to an app that configured the listener as encrypted.
                if (Volatile.Read(ref _activeServerCertificate) is not { } certificate)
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

                _ = HandshakeTlsAsync(client, certificate, tls, token);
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
                channel = CreateTrackedChannel(client);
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

    /// <summary>Completes the TLS handshake and hands off the channel only on success. Failures (protocol violations, timeout, rejected certificates) are logged, cleaned up, and end quietly.</summary>
    private async Task HandshakeTlsAsync(TcpClient client, X509Certificate certificate, TcpTlsOptions tls, CancellationToken listenerToken)
    {
        // The flag set here is what distinguishes a client-certificate rejection from any other TLS failure in the
        // accounts. With RequireClientCertificate the platform verdict has to be observable too: when the app
        // configures no callback, the default one below reproduces exactly the rule SslStream applies on its own
        // (accept only when the platform reported no policy errors), so a denied peer certificate reports
        // client_certificate on every platform instead of the generic tls_handshake.
        bool clientCertificateRejected = false;
        RemoteCertificateValidationCallback? clientCertificateValidation = tls.ClientCertificateValidation;
        if (clientCertificateValidation is not null || tls.RequireClientCertificate)
        {
            RemoteCertificateValidationCallback userValidation = clientCertificateValidation ?? DefaultClientCertificateValidation;
            string decidedBy = clientCertificateValidation is null ? "the platform default validation" : "the configured validation";
            clientCertificateValidation = (sender, peerCertificate, chain, errors) =>
            {
                bool accepted = userValidation(sender, peerCertificate, chain, errors);
                if (!accepted)
                {
                    clientCertificateRejected = true;
                    Trace.TraceWarning(
                        "TLS client certificate rejected by " + decidedBy + " (thumbprint " +
                        TlsCertificateHealth.DescribeThumbprint(peerCertificate) + ", policy errors " + errors +
                        ") — the peer's subject is not logged (privacy).");
                }

                return accepted;
            };
        }

        SslStream? ssl = null;
        try
        {
            ssl = await TlsHandshake.AuthenticateAsync(
                client.Client,
                clientCertificateValidation, // null only when no client certificate is required and the app configured no callback
                tls.MinimumTlsVersion,
                (stream, protocols) => stream.AuthenticateAsServerAsync(
                    certificate,
                    clientCertificateRequired: tls.RequireClientCertificate,
                    enabledSslProtocols: protocols,
                    checkCertificateRevocation: tls.CheckCertificateRevocation),
                tls.HandshakeTimeout,
                () => clientCertificateRejected ? "client_certificate" : "tls_handshake").ConfigureAwait(false);

            // Advisory only, and never fails the handshake (the helper swallows hook exceptions).
            TlsCertificateHealth.WarnIfExpiring(certificate, tls, isServerCertificate: true);
        }
        catch (Exception e)
        {
            if (clientCertificateRejected)
            {
                // The rejection warning above already names the peer by thumbprint; the stack trace can
                // echo the certificate, so it is left out of this line.
                Trace.TraceError(
                    "TLS handshake failed — the client certificate was rejected; closing the connection and continuing to accept.");
            }
            else
            {
                Trace.TraceError($"TLS handshake failed — closing the connection and continuing to accept: {e}");
            }

            CommunicationMetrics.RecordConnectRejected(
                e is TimeoutException ? "timeout" : clientCertificateRejected ? "client_certificate" : "tls_handshake",
                CommunicationMetrics.TransportTcp);
            try
            {
                ssl?.Dispose(); // the handshake wrapper leaves the inner stream open (COM-SEC-001 retry seam), so…
            }
            catch
            {
                // A close failure must not block cleanup.
            }

            try
            {
                client.Dispose(); // …the client is closed on every failure path, which closes the NetworkStream and the socket too
            }
            catch
            {
                // A close failure must not block cleanup.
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

            try
            {
                client.Dispose(); // the stream left its inner stream open (handshake retry seam)
            }
            catch
            {
                // A close failure must not block cleanup.
            }

            Interlocked.Decrement(ref _connectionCount);
            return;
        }

        StreamByteChannel? channel = null;
        try
        {
            InjectHandOffFault?.Invoke(); // test seam — a hand-off failure must still reclaim the slot (COM-ARCH-001)
            channel = CreateTrackedChannel(ssl, client.Client);
            InjectPostCreateFault?.Invoke(); // test seam — fails after the channel exists, before the hand-off (COM-ARCH-001)
            HandOff(channel); // takes ownership: disposes the channel on every failure path
            channel = null;
        }
        catch (Exception e)
        {
            // Moving the channel into the Accepted fan-out used to sit outside any try: an exception here
            // escaped this fire-and-forget task unobserved and stranded the slot the accept loop reserved —
            // a permanent MaxConnections leak (COM-ARCH-001).
            Trace.TraceError($"Failed to hand off the TLS connection — closing it and continuing to accept: {e}");
            if (channel is not null)
            {
                try
                {
                    channel.Dispose(); // its dispose hook reclaims the slot exactly once
                }
                catch
                {
                    // A close failure must not escape the fire-and-forget task.
                }

                return;
            }

            try
            {
                ssl.Dispose(); // the handshake wrapper leaves the inner stream open (COM-SEC-001 retry seam), so…
            }
            catch
            {
                // A close failure must not escape the fire-and-forget task.
            }

            try
            {
                client.Dispose(); // …the socket is closed here — nothing else owns it on this path
            }
            catch
            {
                // A close failure must not escape the fire-and-forget task.
            }

            Interlocked.Decrement(ref _connectionCount); // nothing else reclaims the reserved slot
        }
    }

    /// <summary>
    /// Hands a channel to <see cref="Accepted"/> and registers it for the stop teardown. A missing
    /// subscriber or a subscriber exception is isolated by disposing the channel (which also
    /// reclaims its slot).
    /// </summary>
    private void HandOff(StreamByteChannel channel)
    {
        // Read the latest subscriber on every accept — subscribers added after Start still receive channels.
        Action<IByteChannel>? accepted = Accepted;
        if (accepted is null)
        {
            // No subscriber is an app wiring bug: the peer connects and is dropped immediately. Without a line
            // here an operator only sees "clients connect, then nothing" — the throwing-subscriber path below
            // already traces. Throttled so a connect storm cannot flood the log.
            long nowMs = Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1000);
            if (nowMs - _lastNoSubscriberWarningMs >= 1000)
            {
                _lastNoSubscriberWarningMs = nowMs;
                Trace.TraceWarning("TCP accepted a connection but no Accepted subscriber is attached — the channel was disposed (throttled: at most one line per second).");
            }

            channel.Dispose(); // no subscriber — dispose so the connection doesn't leak, then keep accepting.
            return;
        }

        try
        {
            accepted.Invoke(channel); // the app owns the channel from here on (it creates the session synchronously)
        }
        catch (Exception e)
        {
            Trace.TraceError($"Accept handler exception — disposing the channel and continuing to accept: {e}");
            channel.Dispose();
            return;
        }

        // Registered after the handoff (not before): a session created by the handler is already in
        // TcpSessionRegistry by now, so the stop teardown sees it. Tracking earlier would let a Stop
        // raced from inside the handler dispose the channel under the session being created on it.
        if (!TryTrack(channel))
        {
            // The listener stopped between accept and handoff: nobody else can stop this connection,
            // so it must be closed here or it survives as a live socket with no owner (round-2 NEW#3).
            try
            {
                channel.Dispose();
            }
            catch
            {
                // Teardown failures must not break the accept loop's shutdown.
            }
        }
    }
}
