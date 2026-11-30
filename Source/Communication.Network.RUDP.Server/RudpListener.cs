using System;
using System.Diagnostics;
using System.Net;
using Communication.Shared.Channels;
using Communication.Shared.Observability;

namespace Communication.Network.RUDP;

/// <summary>
/// RUDP accept. Accepted channels are delivered via <see cref="Accepted"/>; the app creates sessions.
/// With <c>RudpTransportOptions.MaxConnections</c> (default 1000) and optionally
/// <c>MaxConnectionsPerIp</c> set, connection requests beyond the cap are rejected immediately and
/// accepting continues.
/// </summary>
/// <remarks>
/// Runs exactly one dedicated polling thread regardless of connection count. Receives move to
/// per-session dispatch queues, so app handlers never occupy the polling thread.
/// <para>
/// <b>Plaintext default is refused</b> (R3): <see cref="Start"/> throws when no TLS is configured
/// and the connection key is still the published <see cref="RudpTransportOptions.DefaultConnectionKey"/>.
/// That key validates any client, so the transport would hand attackers to the app as peers. Opt in
/// explicitly with <see cref="RudpTransportOptions.AllowInsecurePlaintextDefaults"/>
/// (loopback/development), or configure TLS / an app-specific key.
/// </para>
/// </remarks>
public sealed class RudpListener : IDisposable
{
    private readonly IPAddress _address;
    private readonly int _port;
    private RudpNetHost? _host;

    // Accept runs on the host's single polling thread, so a plain field is enough (no interlock).
    private long _lastNoSubscriberWarningMs;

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

    /// <exception cref="InvalidOperationException">
    /// Already started; binding failed; the listener is plaintext with the public default
    /// connection key while <see cref="RudpTransportOptions.AllowInsecurePlaintextDefaults"/> is unset;
    /// or TLS is configured without a usable <see cref="RudpTlsOptions.ServerCertificate"/>
    /// (null, no private key, or expired).
    /// </exception>
    public void Start(RudpTransportOptions? options = null)
    {
        if (_host != null)
        {
            throw new InvalidOperationException("The listener has already been started.");
        }

        // Fail closed (R3): a plaintext listener with the published default key accepts any client,
        // so refuse to start instead of relying on a log line nobody reads. Checked before binding —
        // a misconfigured listener must not occupy the port either.
        string connectionKey = options?.ConnectionKey ?? RudpTransportOptions.DefaultConnectionKey;
        if (options?.Tls is null
            && options?.AllowInsecurePlaintextDefaults != true
            && connectionKey == RudpTransportOptions.DefaultConnectionKey)
        {
            CommunicationMetrics.RecordConnectRejected("insecure_plaintext", CommunicationMetrics.TransportRudp);
            throw new InvalidOperationException(
                "Refusing to start a plaintext RUDP listener with the public default connection key: the key is a published constant, so any client passes key validation and the transport would treat an attacker as a peer. Use one of: " +
                "(1) enable TLS by setting RudpTransportOptions.Tls (RudpTlsOptions.ServerCertificate) — recommended on public networks; " +
                "(2) set RudpTransportOptions.ConnectionKey to an app-specific secret shared with the client; " +
                "or (3) explicitly accept the insecure default with RudpTransportOptions.AllowInsecurePlaintextDefaults = true (loopback/development only).");
        }

        // Fail closed (COM-ARCH-019): a Tls object alone does not mean TLS works. The old contract
        // only rejected a null Tls, so a missing/expired certificate (or one without its key) bound
        // the port successfully, served plaintext-key checks, and then failed every connection inside
        // the per-connection handshake task — the operator believed the port was encrypted while
        // peers were dropped with a trace line. Same up-front contract as TCP
        // (TcpListener.Start / RotateCertificate), checked before the host (socket) is created.
        if (options?.Tls is { } tls)
        {
            if (tls.ServerCertificate is not { } certificate)
            {
                throw new InvalidOperationException(
                    "Tls is configured but ServerCertificate is null; refusing to start. " +
                    "Set RudpTlsOptions.ServerCertificate (an X509Certificate2 with its private key), or leave Tls null to run without TLS.");
            }

            if (!certificate.HasPrivateKey)
            {
                throw new InvalidOperationException(
                    "The RUDP server certificate has no private key; refusing to start. " +
                    "Import the PFX (or otherwise attach the key) before assigning RudpTlsOptions.ServerCertificate.");
            }

            if (certificate.NotAfter <= DateTime.Now)
            {
                throw new InvalidOperationException(
                    $"The RUDP server certificate expired at {certificate.NotAfter:O}; refusing to start. " +
                    "Renew the certificate and assign it to RudpTlsOptions.ServerCertificate.");
            }
        }

        RudpNetHost host = new(options);
        host.PeerAccepted = channel =>
        {
            // Read the latest subscriber on every accept — subscribers added after Start still
            // receive channels (same contract as TcpListener).
            Action<IMessageChannel>? accepted = Accepted;
            if (accepted is null)
            {
                // No subscriber is an app wiring bug: the peer connects and is dropped immediately. Without a
                // line here an operator only sees "clients connect, then nothing" — the sibling path (a throwing
                // subscriber) already traces. Throttled so a connect storm cannot flood the log.
                long nowMs = Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1000);
                if (nowMs - _lastNoSubscriberWarningMs >= 1000)
                {
                    _lastNoSubscriberWarningMs = nowMs;
                    Trace.TraceWarning("RUDP accepted a connection but no Accepted subscriber is attached — the channel was disposed (throttled: at most one line per second).");
                }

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
        // defense — surface it to the operator at startup. Reaching this point with the default key
        // means the app opted in (AllowInsecurePlaintextDefaults) or configured TLS. Never log the
        // key value itself (secret-handling rule).
        if (connectionKey == RudpTransportOptions.DefaultConnectionKey)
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
