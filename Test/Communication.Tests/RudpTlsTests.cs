using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Communication.Network.RUDP;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Communication.Shared.Sessions;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// RUDP TLS (DTLS 1.2) path — pinning success/rejection, TargetHost default-reject without
/// opt-in, opt-in match/mismatch/expiry rejection, reject-by-default (fail-closed), handshake
/// timeout and mid-handshake disconnect slot reclaim, mixed delivery methods, large payload
/// chunking.
/// Uses real sockets and timing deadlines — runs sequentially with the other network classes
/// in one collection (deterministic tests).
/// </summary>
[Collection("network-loopback")]
public class RudpTlsTests
{
    private static X509Certificate2 CreateRsaTestCertificate(DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null)
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new("CN=ds-communication-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, critical: false));

        using X509Certificate2 ephemeral = request.CreateSelfSigned(
            notBefore ?? DateTimeOffset.UtcNow.AddMinutes(-5),
            notAfter ?? DateTimeOffset.UtcNow.AddMinutes(30));

        // Re-import as PFX so the key-owning path (BC PKCS8 export) works regardless of
        // platform key stores (same pattern as TcpTlsTests).
        return X509CertificateLoader.LoadPkcs12(
            ephemeral.Export(X509ContentType.Pfx),
            (string?)null,
            X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);
    }

    private static X509Certificate2 CreateEcdsaTestCertificate()
    {
        using ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new("CN=ds-communication-test", ecdsa, HashAlgorithmName.SHA256);

        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, critical: false));

        using X509Certificate2 ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(30));

        return X509CertificateLoader.LoadPkcs12(
            ephemeral.Export(X509ContentType.Pfx),
            (string?)null,
            X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);
    }

    private static RudpTransportOptions ServerOptions(X509Certificate2 certificate, int handshakeTimeoutMs = RudpTlsOptions.DefaultHandshakeTimeoutMs)
        => new() { Tls = new RudpTlsOptions { ServerCertificate = certificate, HandshakeTimeout = handshakeTimeoutMs } };

    private static RudpTransportOptions PinnedClientOptions(byte[] expectedDer, int handshakeTimeoutMs = RudpTlsOptions.DefaultHandshakeTimeoutMs)
        => new()
        {
            Tls = new RudpTlsOptions
            {
                RemoteCertificateValidation = der => der.AsSpan().SequenceEqual(expectedDer),
                HandshakeTimeout = handshakeTimeoutMs,
            },
        };

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 15000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }

    private static byte[] Payload(int size)
    {
        byte[] payload = new byte[size];
        new Random(42).NextBytes(payload);
        return payload;
    }

    /// <summary>Echo server — returns received payloads as-is (channel-level test — no session/converter needed).</summary>
    private static RudpListener StartEchoListener(RudpTransportOptions options, ConcurrentQueue<byte[]>? serverReceived = null)
    {
        RudpListener listener = new(IPAddress.Loopback, 0);
        listener.Accepted += channel =>
        {
            channel.MessageReceived += payload =>
            {
                serverReceived?.Enqueue(payload.ToArray());
                _ = channel.SendAsync(payload.ToArray()); // the payload is only valid inside the callback — copy to echo
            };
        };
        listener.Start(options);
        return listener;
    }

    private static async Task<RudpConnector> ConnectPinnedClientAsync(int port, byte[] serverCertificateDer)
    {
        RudpConnector connector = new();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port, PinnedClientOptions(serverCertificateDer)));
        return connector;
    }

    [Fact]
    public async Task PinnedConnection_RsaCertificate_EchoRoundTrip()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));

        RudpConnector connector = await ConnectPinnedClientAsync(listener.LocalPort, certificate.GetRawCertData());
        using IDisposable _ = connector.Channel!;

        ConcurrentQueue<byte[]> received = new();
        connector.Channel!.MessageReceived += payload => received.Enqueue(payload.ToArray());

        byte[] message = Payload(256);
        await connector.Channel.SendAsync(message);

        await WaitUntilAsync(() => received.Count >= 1);
        Assert.Single(received);
        Assert.Equal(message, received.Single());
    }

    /// <summary>
    /// One DTLS handshake must cost exactly the dedicated long-running thread that blocks in the
    /// handshake (<c>RudpDtlsHandshake</c>) — not a second wrapper thread scheduled on top of it,
    /// which only ran the few instructions before that await (COM-PERF-003).
    /// </summary>
    [Fact]
    public async Task Handshake_StartsOnDispatchThread_NotOnAnExtraDedicatedThread()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));

        RudpConnector connector = await ConnectPinnedClientAsync(listener.LocalPort, certificate.GetRawCertData());
        using IMessageChannel channel = connector.Channel!;

        RudpDtlsTransport transport = ((RudpTlsChannel)channel).TransportForTests;
        Assert.NotEqual(0, transport.DispatchThreadId);
        Assert.Equal(transport.DispatchThreadId, transport.HandshakeStartThreadId); // same thread — no wrapper hop
    }

    /// <summary>
    /// A successful DTLS handshake must cancel its timeout timer — a fixed-duration delay would
    /// stay armed for the whole <c>HandshakeTimeout</c> after every connection (COM-PERF-001).
    /// Both ends handshake, so wait until the last armed timer (either end) is released.
    /// </summary>
    [Fact]
    public async Task SuccessfulHandshake_CancelsTimeoutTimer()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));

        Task? previous = RudpDtlsHandshake.LastTimeoutTask; // static across tests — only a fresh arm counts, never a stale canceled task
        RudpConnector connector = await ConnectPinnedClientAsync(listener.LocalPort, certificate.GetRawCertData());
        using IDisposable _ = connector.Channel!;

        // The timer must be released promptly (3 s ≪ the 15 s HandshakeTimeout), not left to expire.
        Task? released = null;
        for (int i = 0; i < 300 && released is null; i++)
        {
            Task? current = RudpDtlsHandshake.LastTimeoutTask;
            if (current is not null && !ReferenceEquals(current, previous) && current.IsCanceled)
            {
                released = current;
                break;
            }

            await Task.Delay(10);
        }

        Assert.NotNull(released); // a fresh timer was canceled right after the handshake, not 15 s later
    }

    [Fact]
    public async Task PinnedConnection_EcdsaCertificate_EchoRoundTrip()
    {
        using X509Certificate2 certificate = CreateEcdsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));

        RudpConnector connector = await ConnectPinnedClientAsync(listener.LocalPort, certificate.GetRawCertData());
        using IDisposable _ = connector.Channel!;

        ConcurrentQueue<byte[]> received = new();
        connector.Channel!.MessageReceived += payload => received.Enqueue(payload.ToArray());

        byte[] message = Payload(128);
        await connector.Channel.SendAsync(message);

        await WaitUntilAsync(() => received.Count >= 1);
        Assert.Single(received);
        Assert.Equal(message, received.Single());
    }

    [Fact]
    public async Task TargetHost_WithoutOptIn_RejectsByNameOnlyDefault()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));

        // 2.7.0 default — name-match alone is rejected by default (fail-closed). Closes the R2
        // hole where a MITM with a self-signed certificate matching only the CN would pass.
        RudpConnector connector = new();
        Assert.False(await connector.ConnectAsync("127.0.0.1", listener.LocalPort, new RudpTransportOptions
        {
            Tls = new RudpTlsOptions { TargetHost = "ds-communication-test" },
        }));

        await WaitUntilAsync(() => listener.ActiveConnectionCount == 0); // server slot reclaim
        Assert.Equal(0, listener.ActiveConnectionCount);
    }

    [Fact]
    public async Task TargetHost_OptIn_ValidCertificate_Connects()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));

        RudpConnector connector = new();
        Assert.True(await connector.ConnectAsync("127.0.0.1", listener.LocalPort, new RudpTransportOptions
        {
            Tls = new RudpTlsOptions { TargetHost = "ds-communication-test", AllowNameOnlyCertificateMatch = true },
        }));
        using IDisposable _ = connector.Channel!;

        ConcurrentQueue<byte[]> received = new();
        connector.Channel!.MessageReceived += payload => received.Enqueue(payload.ToArray());
        await connector.Channel.SendAsync(Payload(64));
        await WaitUntilAsync(() => received.Count >= 1);
        Assert.Single(received);
    }

    [Fact]
    public void Start_WithNullServerCertificate_Throws()
    {
        // COM-ARCH-019: a Tls object alone does not mean TLS works. Before this guard the listener
        // bound the port with no certificate, answered the plaintext key check, and then failed every
        // connection inside the per-connection handshake task — the operator believed the port was
        // encrypted while peers were dropped. Now Start refuses, like TcpListener.Start.
        using RudpListener listener = new(IPAddress.Loopback, 0);

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            () => listener.Start(new RudpTransportOptions { Tls = new RudpTlsOptions() }));

        Assert.Contains("ServerCertificate is null", error.Message);
        listener.Stop(); // the failed Start left no host behind — Stop must be a no-op, not a throw
    }

    [Fact]
    public void Start_WithCertificateWithoutPrivateKey_Throws()
    {
        using X509Certificate2 withKey = CreateRsaTestCertificate();
        // Public part only — the DER round-trip drops the private key (the shape a deployed
        // certificate file has when the key was never imported).
        using X509Certificate2 publicOnly = X509CertificateLoader.LoadCertificate(withKey.Export(X509ContentType.Cert));
        Assert.False(publicOnly.HasPrivateKey);

        using RudpListener listener = new(IPAddress.Loopback, 0);
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            () => listener.Start(ServerOptions(publicOnly)));

        Assert.Contains("no private key", error.Message);
        listener.Stop();
    }

    [Fact]
    public void Start_WithExpiredServerCertificate_Throws()
    {
        using X509Certificate2 expired = CreateRsaTestCertificate(
            DateTimeOffset.UtcNow.AddHours(-2),
            DateTimeOffset.UtcNow.AddHours(-1));

        using RudpListener listener = new(IPAddress.Loopback, 0);
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            () => listener.Start(ServerOptions(expired)));

        Assert.Contains("expired", error.Message);
        listener.Stop();
    }

    /// <summary>
    /// Rollback probe: the refusal happens before the host (and its UDP socket) exists, so a refused
    /// Start must leave the port free and the same listener instance reusable — otherwise a mistyped
    /// certificate would wedge the port until the process restarts.
    /// </summary>
    [Fact]
    public void Start_RefusedForBadTls_DoesNotBindThePortAndAllowsRetry()
    {
        int port;
        using (var probe = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        }

        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = new(IPAddress.Loopback, port);

        Assert.Throws<InvalidOperationException>(
            () => listener.Start(new RudpTransportOptions { Tls = new RudpTlsOptions() }));

        // The packet was never bound: a second listener can take the same UDP port...
        using (RudpListener other = new(IPAddress.Loopback, port))
        {
            other.Start(ServerOptions(certificate));
            other.Stop();
        }

        // ...and the refused instance itself accepts a corrected Start (no half-started state).
        listener.Start(ServerOptions(certificate));
        listener.Stop();
    }

    [Fact]
    public void ServerStart_WithExpiredCertificate_RefusesToStart()
    {
        // Supersedes the old TargetHost_OptIn_ExpiredCertificate_RejectsConnection: an expired
        // server certificate can no longer be served at all, so the client-side validity path is
        // unreachable through the listener. The stronger guarantee — the listener never binds a
        // port it cannot authenticate peers on — is what Start now enforces (COM-ARCH-019).
        using X509Certificate2 certificate = CreateRsaTestCertificate(
            DateTimeOffset.UtcNow.AddHours(-2),
            DateTimeOffset.UtcNow.AddHours(-1));

        using RudpListener listener = new(IPAddress.Loopback, 0);
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            () => listener.Start(ServerOptions(certificate)));

        Assert.Contains("expired at", error.Message);
    }

    [Fact]
    public async Task TargetHost_Mismatch_RejectsConnection()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));

        RudpConnector connector = new();
        Assert.False(await connector.ConnectAsync("127.0.0.1", listener.LocalPort, new RudpTransportOptions
        {
            // must be opted in to reach the name-mismatch path (without opt-in, the opt-in gate rejects first)
            Tls = new RudpTlsOptions { TargetHost = "other-host", AllowNameOnlyCertificateMatch = true },
        }));

        await WaitUntilAsync(() => listener.ActiveConnectionCount == 0); // server slot reclaim
        Assert.Equal(0, listener.ActiveConnectionCount);
    }

    [Fact]
    public async Task PinningMismatch_RejectsConnectionAndRecoversSlot()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));

        RudpConnector connector = new();
        Assert.False(await connector.ConnectAsync("127.0.0.1", listener.LocalPort, new RudpTransportOptions
        {
            Tls = new RudpTlsOptions { RemoteCertificateValidation = _ => false },
        }));

        await WaitUntilAsync(() => listener.ActiveConnectionCount == 0);
        Assert.Equal(0, listener.ActiveConnectionCount);
    }

    [Fact]
    public async Task NoValidationConfigured_RejectsByDefault()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));

        RudpConnector connector = new();
        Assert.False(await connector.ConnectAsync("127.0.0.1", listener.LocalPort, new RudpTransportOptions
        {
            Tls = new RudpTlsOptions(), // no validation configured — rejected by default (fail-closed)
        }));
    }

    [Fact]
    public async Task HandshakeTimeout_PlaintextPeer_SlotRecovered()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate, handshakeTimeoutMs: 1000));

        // Plaintext client — completes the LiteNetLib connect (key acceptance) but never sends
        // a DTLS ClientHello.
        RudpConnector plainClient = new();
        Assert.True(await plainClient.ConnectAsync("127.0.0.1", listener.LocalPort));
        using IDisposable _ = plainClient.Channel!;

        await WaitUntilAsync(() => listener.ActiveConnectionCount == 0, timeoutMs: 10_000); // 1s timeout + margin
        Assert.Equal(0, listener.ActiveConnectionCount); // handshake timeout exceeded → disposal + slot reclaim
    }

    [Fact]
    public async Task DisconnectDuringHandshake_SlotRecovered()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));

        RudpConnector plainClient = new();
        Assert.True(await plainClient.ConnectAsync("127.0.0.1", listener.LocalPort));
        plainClient.Channel!.Dispose(); // disconnects immediately, mid-handshake — before the timeout

        await WaitUntilAsync(() => listener.ActiveConnectionCount == 0);
        Assert.Equal(0, listener.ActiveConnectionCount);
    }

    [Fact]
    public async Task MixedDeliveryMethods_AllRoundTripThroughTls()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));

        RudpConnector connector = await ConnectPinnedClientAsync(listener.LocalPort, certificate.GetRawCertData());
        using IDisposable _ = connector.Channel!;

        ConcurrentQueue<byte[]> received = new();
        connector.Channel!.MessageReceived += payload => received.Enqueue(payload.ToArray());

        RudpDeliveryMethod[] methods =
        {
            RudpDeliveryMethod.ReliableOrdered,
            RudpDeliveryMethod.ReliableUnordered,
            RudpDeliveryMethod.Sequenced,
            RudpDeliveryMethod.ReliableSequenced,
            RudpDeliveryMethod.Unreliable,
        };

        // Confirm arrival per method before sending the next — avoids ordering-loss races
        // (same pattern as RudpLoopbackTests).
        for (int i = 0; i < methods.Length; i++)
        {
            byte[] message = Payload(32 + i);
            await connector.Channel.SendAsync(message, new RudpSendOptions(methods[i]));

            int expected = i + 1;
            await WaitUntilAsync(() => received.Count >= expected);
            Assert.Equal(expected, received.Count);
        }
    }

    [Fact]
    public async Task LargeReliablePayload_FragmentsThroughTlsRecords()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));

        RudpConnector connector = await ConnectPinnedClientAsync(listener.LocalPort, certificate.GetRawCertData());
        using IDisposable _ = connector.Channel!;

        ConcurrentQueue<byte[]> received = new();
        connector.Channel!.MessageReceived += payload => received.Enqueue(payload.ToArray());

        byte[] message = Payload(200_000); // over the TLS record cap (16,384) — the channel envelope chunks and reassembles it
        await connector.Channel.SendAsync(message);

        await WaitUntilAsync(() => received.Any(p => p.Length == message.Length), timeoutMs: 20_000);
        Assert.Contains(received, p => p.AsSpan().SequenceEqual(message));
    }

    [Fact]
    public async Task OversizePayload_NonFragmentableMethod_Rejected()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));

        RudpConnector connector = await ConnectPinnedClientAsync(listener.LocalPort, certificate.GetRawCertData());
        using IDisposable _ = connector.Channel!;

        // Only ReliableOrdered can be chunked — an over-cap payload with an unreliable method
        // fails immediately instead of silently dropping.
        ArgumentException? error = await Assert.ThrowsAsync<ArgumentException>(
            () => connector.Channel!.SendAsync(Payload(66_000), RudpSendOptions.Unreliable).AsTask());
        Assert.Contains("cannot be chunked", error.Message);
    }

    /// <summary>
    /// R16 — a decryption/MAC failure on the receive path must not leave a session that still
    /// reports "connected" while never receiving again. The pump fails closed: exactly one
    /// disconnect reaches the session and it reports not-connected.
    /// </summary>
    [Fact]
    public async Task FaultedTransport_ReportsDisconnected_AndStopsReceiving()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));

        RudpConnector connector = await ConnectPinnedClientAsync(listener.LocalPort, certificate.GetRawCertData());
        IMessageChannel channel = connector.Channel!;
        using var session = new RudpSession(channel, new StringConverter(), s => new NullHandler(s));
        Assert.True(session.IsConnected()); // the DTLS handshake completed — the session is live

        int disconnectCount = 0;
        DisconnectReason? observedReason = null;
        session.Disconnected += (_, e) =>
        {
            Interlocked.Increment(ref disconnectCount);
            observedReason = e.Reason;
        };

        // Fault injection into the receive path: the next record the pump pulls from the DTLS
        // transport fails the way an undecryptable record (bad MAC) does — the pump must fail
        // closed instead of dying silently (R16).
        RudpDtlsTransport transport = ((RudpTlsChannel)channel).TransportForTests;
        transport.InjectReceiveFault(new IOException("simulated DTLS record decryption failure (bad record MAC)"));
        transport.InjectRecord(new byte[] { 23, 0xFE, 0xFD, 0x00, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x01, 0x00 });

        await WaitUntilAsync(() => Volatile.Read(ref disconnectCount) > 0, timeoutMs: 5000);
        Assert.False(session.IsConnected()); // reports not-connected instead of silently dead
        Assert.Equal(DisconnectReason.Error, observedReason);

        // Exactly one disconnect — the fail-closed path must not notify on top of the close path —
        // and the receive path stays dead: later records are not delivered.
        int messagesAfterFault = 0;
        channel.MessageReceived += _ => Interlocked.Increment(ref messagesAfterFault);
        transport.InjectRecord(new byte[] { 23, 0xFE, 0xFD, 0x00, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x01, 0x00 });

        await Task.Delay(200);
        Assert.Equal(1, Volatile.Read(ref disconnectCount));
        Assert.Equal(0, Volatile.Read(ref messagesAfterFault));
    }

    /// <summary>
    /// R18 — a peer that outruns the decrypt pump must not grow memory without bound: exceeding
    /// <see cref="RudpTlsOptions.MaxPendingRecords"/> / <see cref="RudpTlsOptions.MaxPendingBytes"/>
    /// fails closed (FlowControl) and the queue stops growing.
    /// </summary>
    [Fact]
    public async Task InboundQueueOverflow_FailsClosed()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));

        // The same options object sizes the inbound queue for the whole session, so the caps are
        // tightened only after the handshake (a tiny cap would abort the handshake itself).
        RudpTlsOptions clientTls = new()
        {
            RemoteCertificateValidation = der => der.AsSpan().SequenceEqual(certificate.GetRawCertData()),
        };
        RudpConnector connector = new();
        Assert.True(await connector.ConnectAsync("127.0.0.1", listener.LocalPort, new RudpTransportOptions { Tls = clientTls }));

        IMessageChannel channel = connector.Channel!;
        using var session = new RudpSession(channel, new StringConverter(), s => new NullHandler(s));
        Assert.True(session.IsConnected());

        int disconnectCount = 0;
        DisconnectReason? observedReason = null;
        session.Disconnected += (_, e) =>
        {
            Interlocked.Increment(ref disconnectCount);
            observedReason = e.Reason;
        };

        RudpDtlsTransport transport = ((RudpTlsChannel)channel).TransportForTests;
        Assert.False(transport.IsFaulted);

        // Below a single record — the next record cannot be queued, so the transport must fail closed.
        clientTls.MaxPendingRecords = 1;
        clientTls.MaxPendingBytes = 1;

        byte[] record = new byte[64];
        transport.InjectRecord(record);

        await WaitUntilAsync(() => Volatile.Read(ref disconnectCount) > 0, timeoutMs: 5000);
        Assert.True(transport.IsFaulted);
        Assert.False(session.IsConnected());
        Assert.Equal(DisconnectReason.FlowControl, observedReason);

        // The queue really stops growing — later records are dropped, not buffered.
        int pendingAfterFault = transport.PendingRecordCount;
        for (int i = 0; i < 32; i++)
        {
            transport.InjectRecord(record);
        }

        await Task.Delay(200);
        Assert.True(
            transport.PendingRecordCount <= pendingAfterFault,
            $"the queue grew after the fail-closed overflow ({pendingAfterFault} → {transport.PendingRecordCount})");
        Assert.Equal(1, Volatile.Read(ref disconnectCount));
    }

    /// <summary>
    /// Transport-origin flow control (inbound cap exceeded) must reach <c>Disconnected</c> with its
    /// causing exception, never <c>null</c>. The pipeline's flow-control path always carries an
    /// <see cref="InvalidOperationException"/> and the session latches whichever producer won, so a
    /// transport-origin disconnect without a cause would silently downgrade the contract.
    /// </summary>
    [Fact]
    public async Task InboundQueueOverflow_DisconnectedEventCarriesTransportCause()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));

        // The same options object sizes the inbound queue for the whole session, so the caps are
        // tightened only after the handshake (a tiny cap would abort the handshake itself).
        RudpTlsOptions clientTls = new()
        {
            RemoteCertificateValidation = der => der.AsSpan().SequenceEqual(certificate.GetRawCertData()),
        };
        RudpConnector connector = new();
        Assert.True(await connector.ConnectAsync("127.0.0.1", listener.LocalPort, new RudpTransportOptions { Tls = clientTls }));

        IMessageChannel channel = connector.Channel!;
        using var session = new RudpSession(channel, new StringConverter(), s => new NullHandler(s));

        // One snapshot, published atomically — reading the reason and the exception as two separate
        // fields would let this thread observe the reason before the writer stored the exception.
        DisconnectedEventArgs? observed = null;
        session.Disconnected += (_, e) => Volatile.Write(ref observed, e);

        RudpDtlsTransport transport = ((RudpTlsChannel)channel).TransportForTests;
        clientTls.MaxPendingRecords = 1;
        clientTls.MaxPendingBytes = 1;
        transport.InjectRecord(new byte[64]);

        await WaitUntilAsync(() => Volatile.Read(ref observed) is not null, timeoutMs: 5000);
        DisconnectedEventArgs disconnect = Volatile.Read(ref observed)!;
        Assert.Equal(DisconnectReason.FlowControl, disconnect.Reason);
        Assert.NotNull(disconnect.Exception);
        Assert.IsType<InvalidOperationException>(disconnect.Exception);
        Assert.Contains("inbound queue exceeded its cap", disconnect.Exception!.Message);
        Assert.Contains("flow control", disconnect.Exception!.Message);
    }

    /// <summary>
    /// The DTLS transport's wait semaphore is the only resource that can outlive a close — teardown must
    /// dispose it, and the repeat teardown that races it (host-driven dispose on top of the pump's own)
    /// must stay harmless instead of throwing <see cref="ObjectDisposedException"/> at the caller.
    /// </summary>
    [Fact]
    public async Task Dispose_DisposesWaitSemaphore_AndRepeatTeardownIsHarmless()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        using RudpListener listener = StartEchoListener(ServerOptions(certificate));
        RudpConnector connector = await ConnectPinnedClientAsync(listener.LocalPort, certificate.GetRawCertData());
        try
        {
            IMessageChannel channel = connector.Channel!;
            RudpDtlsTransport transport = ((RudpTlsChannel)channel).TransportForTests;

            transport.Dispose();

            // The semaphore itself, not just the closing token: after Dispose, CancellationTokenSource.Token
            // and every guarded path mask a live semaphore, so only the handle proves it was released.
            Assert.Throws<ObjectDisposedException>(() => _ = WaitSemaphore(transport).AvailableWaitHandle);

            // Every path a second teardown can take (double dispose, close-after-dispose, the channel's
            // own dispose) must not surface ObjectDisposedException to the host.
            transport.Dispose();
            transport.Close();
            channel.Dispose();
        }
        finally
        {
            connector.Channel?.Dispose();
        }
    }

    /// <summary>
    /// The transport's wait semaphore. Reflection is deliberate: disposal is otherwise unobservable —
    /// <c>Dispose</c> disposes the closing token first, so every wait throws before reaching the semaphore,
    /// and a live-but-signalled semaphore looks identical from the outside.
    /// </summary>
    private static SemaphoreSlim WaitSemaphore(RudpDtlsTransport transport)
        => (SemaphoreSlim)typeof(RudpDtlsTransport)
            .GetField("_available", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(transport)!;

    /// <summary>
    /// The DTLS send path runs once per record, so send options must not be built there: every
    /// delivery method resolves to its shared instance (an allocation-free steady-state send).
    /// Measured before/after: building options per record cost ~24B of garbage per chunk.
    /// </summary>
    [Theory]
    [InlineData(RudpDeliveryMethod.Unreliable, nameof(RudpSendOptions.Unreliable))]
    [InlineData(RudpDeliveryMethod.Sequenced, nameof(RudpSendOptions.Sequenced))]
    [InlineData(RudpDeliveryMethod.ReliableUnordered, nameof(RudpSendOptions.ReliableUnordered))]
    [InlineData(RudpDeliveryMethod.ReliableOrdered, nameof(RudpSendOptions.ReliableOrdered))]
    [InlineData(RudpDeliveryMethod.ReliableSequenced, nameof(RudpSendOptions.ReliableSequenced))]
    public void DtlsSendOptions_ResolveToSharedInstances(RudpDeliveryMethod method, string sharedProperty)
    {
        RudpSendOptions expected = (RudpSendOptions)typeof(RudpSendOptions)
            .GetProperty(sharedProperty)!
            .GetValue(null)!;

        // Reference equality is the contract: a new options object here would be garbage per record.
        Assert.Same(expected, RudpDtlsTransport.SharedOptions(method));
    }

    [Fact]
    public void DtlsSendOptions_UnknownMethod_FallsBackToReliableOrdered()
    {
        Assert.Same(RudpSendOptions.ReliableOrdered, RudpDtlsTransport.SharedOptions((RudpDeliveryMethod)99));
    }

    /// <summary>Minimal handler — the fail-closed tests only observe the session lifecycle.</summary>
    private sealed class NullHandler : MessageHandler
    {
        public NullHandler(ISession session)
            : base(session)
        {
        }
    }

    /// <summary>
    /// R17 pin: at the handshake cap the peer is rejected immediately — no channel is delivered,
    /// no slot leaks, and the client sees a connect failure (round-3 structure review).
    /// </summary>
    [Fact]
    public async Task HandshakeGate_AtCap_RejectsWithoutAccept_AndFreesTheSlot()
    {
        using X509Certificate2 certificate = CreateRsaTestCertificate();
        RudpTransportOptions options = ServerOptions(certificate, handshakeTimeoutMs: 2000);
        options.MaxConcurrentHandshakes = 1;
        options.ConnectionKey = "gate-cap-key";
        options.MaxConnections = 4;

        using var listener = new RudpListener(IPAddress.Loopback, 0);
        int accepted = 0;
        listener.Accepted += _ => Interlocked.Increment(ref accepted);
        listener.Start(options);
        int port = listener.LocalPort;

        // A raw socket sends a keyed connection request and then never answers the DTLS handshake,
        // so it holds the only handshake permit for the whole timeout.
        using var silent = new System.Net.Sockets.UdpClient();
        silent.Connect(IPAddress.Loopback, port);
        IPEndPoint silentEndpoint = (IPEndPoint)silent.Client.LocalEndPoint!;
        byte[] request = BuildGateConnectRequest(options.ConnectionKey!, silentEndpoint);
        await silent.SendAsync(request, request.Length);
        await WaitUntilAsync(() => listener.ActiveConnectionCount >= 1, 5000);

        // A second peer must be rejected by the gate: no Accepted delivery, and its reservation
        // must be returned immediately rather than held for the handshake timeout.
        using var second = new System.Net.Sockets.UdpClient();
        second.Connect(IPAddress.Loopback, port);
        IPEndPoint secondEndpoint = (IPEndPoint)second.Client.LocalEndPoint!;
        byte[] secondRequest = BuildGateConnectRequest(options.ConnectionKey!, secondEndpoint);
        await second.SendAsync(secondRequest, secondRequest.Length);

        await Task.Delay(500);
        Assert.Equal(0, Volatile.Read(ref accepted)); // neither peer produced a channel

        // The rejected peer must not leave a live reservation behind.
        await WaitUntilAsync(() => listener.ActiveConnectionCount <= 1, 5000);
        Assert.InRange(listener.ActiveConnectionCount, 0, 1);

        // A real client still fails while the gate is held — it never becomes a session.
        var connector = new RudpConnector();
        bool connected = await connector.ConnectAsync("127.0.0.1", port, new RudpTransportOptions
        {
            ConnectionKey = options.ConnectionKey,
            Tls = new RudpTlsOptions { RemoteCertificateValidation = der => der.AsSpan().SequenceEqual(certificate.GetRawCertData()), HandshakeTimeout = 1500 },
            DisconnectTimeout = 1000,
        });

        Assert.False(connected, "the handshake gate was saturated, so a third peer must not connect");
        listener.Stop();
    }

    /// <summary>LiteNetLib 2.1.4 connect-request packet with a connection key (same layout as the loopback tests).</summary>
    private static byte[] BuildGateConnectRequest(string key, IPEndPoint endpoint)
    {
        byte[] keyBytes = System.Text.Encoding.UTF8.GetBytes(key);
        System.Net.SocketAddress address = new IPEndPoint(IPAddress.Loopback, endpoint.Port).Serialize();

        int dataOffset = 18 + address.Size;
        byte[] packet = new byte[dataOffset + 2 + keyBytes.Length];
        packet[0] = 0x06;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(1, 4), 13);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(5, 8), DateTime.UtcNow.Ticks);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(13, 4), 0x12345678);
        packet[17] = (byte)address.Size;
        for (int i = 0; i < address.Size; i++)
        {
            packet[18 + i] = address[i];
        }

        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(dataOffset, 2), (ushort)(keyBytes.Length + 1));
        Buffer.BlockCopy(keyBytes, 0, packet, dataOffset + 2, keyBytes.Length);
        return packet;
    }
}
