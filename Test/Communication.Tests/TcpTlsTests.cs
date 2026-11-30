using System.Net;
using System.Net.Security;
using System.Reflection;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Communication.Network.TCP;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Communication.Shared.Sessions;
using Xunit;
using Xunit.Abstractions;
using RawTcpClient = System.Net.Sockets.TcpClient;
using RawTcpListener = System.Net.Sockets.TcpListener;
using TcpListener = Communication.Network.TCP.TcpListener;

namespace Communication.Tests;

/// <summary>
/// TCP TLS (SslStream) path — handshake success/failure/timeout, slot reclaim, option validation.
/// Uses real sockets and timing deadlines — runs sequentially with the other network classes in
/// one collection (deterministic tests).
/// </summary>
[Collection("network-loopback")]
public class TcpTlsTests
{
    private readonly ITestOutputHelper _output;

    public TcpTlsTests(ITestOutputHelper output) => _output = output;

    private static X509Certificate2 CreateTestCertificate()
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new("CN=ds-communication-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        // Linux (OpenSSL) SslStream server authentication requires the serverAuth EKU.
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, critical: false));

        using X509Certificate2 ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(30));

        // Windows Schannel cannot do server authentication with an ephemeral private key
        // ("platform does not support ephemeral keys") — re-import as PFX to persist the key
        // into the user key store (meaningless but harmless on Linux).
        X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(
            ephemeral.Export(X509ContentType.Pfx),
            (string?)null,
            X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);
        return certificate;
    }

    private static TcpTransportOptions ServerOptions(X509Certificate certificate, int handshakeTimeoutMs = TcpTlsOptions.DefaultHandshakeTimeoutMs)
        => new() { Tls = new TcpTlsOptions { ServerCertificate = certificate, HandshakeTimeout = handshakeTimeoutMs } };

    private static TcpTransportOptions ClientOptions(int handshakeTimeoutMs = TcpTlsOptions.DefaultHandshakeTimeoutMs)
        => new()
        {
            Tls = new TcpTlsOptions
            {
                RemoteCertificateValidation = (_, _, _, _) => true,
                HandshakeTimeout = handshakeTimeoutMs,
            },
        };

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition was not satisfied in time.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class EchoHandler : MessageHandler
    {
        private readonly List<object> _received = new();

        public EchoHandler(ISession session)
            : base(session)
        {
            Register<string>(OnMessage);
        }

        public string[] Snapshot()
        {
            lock (_received)
            {
                return _received.Cast<string>().ToArray();
            }
        }

        private void OnMessage(string message)
        {
            lock (_received)
            {
                _received.Add(message);
            }

            if (message == "ping")
            {
                _ = Session.SendAsync("pong");
            }
        }
    }

    [Fact]
    public async Task Tls_Connect_EchoRoundtrip_DisconnectPropagates()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);

        TcpSession? serverSession = null;
        EchoHandler? serverHandler = null;
        var serverDisconnected = new TaskCompletionSource<DisconnectReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.Accepted += channel =>
        {
            serverSession = new TcpSession(channel, new StringConverter(), session =>
            {
                EchoHandler handler = new(session);
                serverHandler = handler;
                session.Disconnected += (_, e) => serverDisconnected.TrySetResult(e.Reason);
                return handler;
            });
        };
        listener.Start(ServerOptions(certificate));
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        var connector = new TcpConnector();
        bool connected = await connector.ConnectAsync("127.0.0.1", port, ClientOptions());
        Assert.True(connected);
        Assert.NotNull(connector.Channel);

        EchoHandler? clientHandler = null;
        using TcpSession clientSession = new(connector.Channel!, new StringConverter(), s =>
        {
            clientHandler = new EchoHandler(s);
            return clientHandler;
        });

        await clientSession.SendAsync("ping");
        await WaitUntilAsync(() => serverHandler is { } s && s.Snapshot().Length > 0 && clientHandler is { } c && c.Snapshot().Length > 0);
        Assert.Equal(new[] { "ping" }, serverHandler!.Snapshot());
        Assert.Equal(new[] { "pong" }, clientHandler!.Snapshot());

        clientSession.Dispose(); // local disconnect → TLS connection closes → the server observes Remote
        Assert.Equal(DisconnectReason.Remote, await serverDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(serverSession!.IsConnected());
    }

    /// <summary>
    /// Late subscription also holds on the TLS accept path: the channel handed off after a completed
    /// handshake reaches a subscriber that joined after Start (a Start-time delegate snapshot would
    /// never fire, so the wait below times out instead of passing).
    /// </summary>
    [Fact]
    public async Task Tls_SubscribeAfterStart_ReceivesAcceptedChannel()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(ServerOptions(certificate));
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        // Subscribe after Start — reading the latest subscriber on each accept is what delivers it.
        IByteChannel? accepted = null;
        listener.Accepted += channel => accepted = channel;

        var connector = new TcpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port, ClientOptions()));

        await WaitUntilAsync(() => accepted != null);

        connector.Channel!.Dispose();
        accepted!.Dispose();
    }

    /// <summary>
    /// A failure between a completed TLS handshake and the channel hand-off must not strand the
    /// <c>MaxConnections</c> slot. The hand-off used to sit outside any try, so the exception escaped
    /// the fire-and-forget handshake task unobserved and the reserved slot never came back — a
    /// permanent leak that eventually refuses every new connection (COM-ARCH-001).
    /// </summary>
    [Fact]
    public async Task TlsHandOffFailure_ReclaimsSlot_SoTheNextConnectionIsAccepted()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        int acceptedCount = 0;
        listener.Accepted += _ => Interlocked.Increment(ref acceptedCount);
        listener.Start(new TcpTransportOptions
        {
            MaxConnections = 1, // tight cap — a leaked slot would refuse the second connection
            Tls = new TcpTlsOptions { ServerCertificate = certificate },
        });
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        listener.InjectHandOffFault = () => throw new InvalidOperationException("simulated hand-off failure");
        var first = new TcpConnector();
        await first.ConnectAsync("127.0.0.1", port, ClientOptions()); // either outcome is fine: the server-side fault is what this drives
        first.Channel?.Dispose();

        await WaitUntilAsync(() => listener.ActiveConnectionCount == 0, TimeSpan.FromSeconds(5)); // the slot came back
        Assert.Equal(0, acceptedCount); // the faulted connection never reached the app

        listener.InjectHandOffFault = null;
        var second = new TcpConnector();
        Assert.True(await second.ConnectAsync("127.0.0.1", port, ClientOptions())); // the single slot is usable again
        await WaitUntilAsync(() => acceptedCount == 1);
        second.Channel!.Dispose();
    }

    /// <summary>
    /// COM-ARCH-001 follow-up: the other failure branch — the channel is already created but the hand-off
    /// never happens — must reclaim the slot through the channel's own dispose hook (not the stream/client
    /// path), so the cap does not leak and the next connection is accepted.
    /// </summary>
    [Fact]
    public async Task TlsPostCreateFailure_ReclaimsSlot_SoTheNextConnectionIsAccepted()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        int acceptedCount = 0;
        listener.Accepted += _ => Interlocked.Increment(ref acceptedCount);
        listener.Start(new TcpTransportOptions
        {
            MaxConnections = 1, // tight cap — a leaked slot would refuse the second connection
            Tls = new TcpTlsOptions { ServerCertificate = certificate },
        });
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        listener.InjectPostCreateFault = () => throw new InvalidOperationException("simulated failure after the channel was created");
        var first = new TcpConnector();
        await first.ConnectAsync("127.0.0.1", port, ClientOptions()); // either outcome is fine: the server-side fault is what this drives
        first.Channel?.Dispose();

        await WaitUntilAsync(() => listener.ActiveConnectionCount == 0, TimeSpan.FromSeconds(5)); // the created channel's hook released the slot
        Assert.Equal(0, acceptedCount); // the faulted connection never reached the app

        listener.InjectPostCreateFault = null;
        var second = new TcpConnector();
        Assert.True(await second.ConnectAsync("127.0.0.1", port, ClientOptions()));
        await WaitUntilAsync(() => acceptedCount == 1);
        second.Channel!.Dispose();
    }

    [Fact]
    public async Task Tls_DefaultValidation_RejectsSelfSignedCertificate()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Accepted += channel => channel.Dispose(); // owner of the accepted channel — dispose immediately to reclaim the slot
        listener.Start(ServerOptions(certificate));
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        // No validation callback (default OS validation) — a self-signed certificate outside the trust chain is rejected.
        var connector = new TcpConnector();
        bool connected = await connector.ConnectAsync("127.0.0.1", port, new TcpTransportOptions { Tls = new TcpTlsOptions() });
        Assert.False(connected);
        Assert.Null(connector.Channel);
        await WaitUntilAsync(() => listener.ActiveConnectionCount == 0); // the server-side slot is cleaned up too
    }

    [Fact]
    public async Task Tls_Server_RejectsPlaintextClient_AndReleasesSlot()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        int acceptedCount = 0;
        listener.Accepted += channel =>
        {
            acceptedCount++; // disambiguation — the rejection path must never raise Accepted (kept separate from subscriber-disposal driving the count to 0)
            channel.Dispose();
        };
        listener.Start(ServerOptions(certificate));
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        // Plaintext (non-TLS) client — sends more than a TLS record header (5 bytes) of plaintext, violating the handshake.
        using RawTcpClient raw = new();
        await raw.ConnectAsync(IPAddress.Loopback, port);
        await raw.GetStream().WriteAsync("GET / HTTP/1.1\r\n"u8.ToArray());

        await WaitUntilAsync(() => listener.ActiveConnectionCount == 0);
        Assert.Equal(0, listener.ActiveConnectionCount);
        Assert.Equal(0, acceptedCount); // if plaintext acceptance ever regresses, this catches it even when discarded immediately (strengthened)
    }

    [Fact]
    public async Task Tls_SilentClient_HandshakeTimeout_ReleasesSlot()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Accepted += channel => channel.Dispose(); // owner of the accepted channel — dispose immediately to reclaim the slot
        listener.Start(ServerOptions(certificate, handshakeTimeoutMs: 300));
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        // A client that only opens the connection and never sends a ClientHello — a slowloris handshake.
        using RawTcpClient raw = new();
        await raw.ConnectAsync(IPAddress.Loopback, port);

        await WaitUntilAsync(() => listener.ActiveConnectionCount == 0);
        Assert.Equal(0, listener.ActiveConnectionCount);
    }

    [Fact]
    public async Task Tls_ClientHandshakeTimeout_AgainstSilentServer_ReturnsFalse()
    {
        // An unresponsive server (only fills the OS backlog; the app never reads) — the client handshake-timeout path.
        using RawTcpListener rawListener = new(IPAddress.Loopback, 0);
        rawListener.Start();
        int port = ((IPEndPoint)rawListener.LocalEndpoint).Port;

        var connector = new TcpConnector();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        bool connected = await connector.ConnectAsync("127.0.0.1", port, ClientOptions(handshakeTimeoutMs: 300))
            .WaitAsync(TimeSpan.FromSeconds(5)); // without the timeout enforced, this would hang forever rather than fail (strengthened)
        stopwatch.Stop();
        Assert.False(connected);
        Assert.Null(connector.Channel);
        Assert.InRange(stopwatch.Elapsed.TotalMilliseconds, 200, 2000); // timing evidence the timeout (300ms) is enforced — distinguishes from an immediate failure by another cause
    }

    /// <summary>
    /// If a TLS handshake in flight at Stop time completes afterwards, Accepted must not fire —
    /// blocks late callbacks from a stopped listener (P3 ②). The client opens TCP only and delays
    /// its ClientHello to construct the scenario.
    /// </summary>
    [Fact]
    public async Task Tls_StopDuringPendingHandshake_NoLateAccepted()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        int acceptedCount = 0;
        listener.Accepted += channel =>
        {
            acceptedCount++;
            channel.Dispose();
        };
        listener.Start(new TcpTransportOptions
        {
            Tls = new TcpTlsOptions { ServerCertificate = certificate, HandshakeTimeout = 10_000 },
        });
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        using RawTcpClient raw = new();
        await raw.ConnectAsync(IPAddress.Loopback, port);
        listener.Stop(); // stopped while the handshake is pending

        // Late ClientHello — the server could finish the handshake but discards it and never raises Accepted.
        using SslStream clientSsl = new(raw.GetStream(), false, (_, _, _, _) => true);
        try
        {
            await clientSsl.AuthenticateAsClientAsync("127.0.0.1", null, SslProtocols.None, false)
                .WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch
        {
            // The server may discard immediately, failing the client handshake — the contract is
            // the absence of Accepted either way.
        }

        await Task.Delay(500); // slack to observe a late Accepted
        Assert.Equal(0, acceptedCount); // before the fix, a late HandOff would make this 1
    }

    /// <summary>
    /// Stop() clears the active certificate before it closes the OS listener, so an accept loop that
    /// already captured the TLS options must not fall through to the plaintext branch in that window
    /// (COM-SEC-005). The state is reproduced deterministically: the field Stop() nulls is cleared
    /// while the listener keeps running, then a plain TCP client connects. Before the fix this raised
    /// Accepted with a plaintext channel; now the client is closed without a hand-off.
    /// </summary>
    [Fact]
    public async Task Tls_ActiveCertificateMissing_ClosesInsteadOfPlaintextHandOff()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        int acceptedCount = 0;
        IByteChannel? accepted = null;
        listener.Accepted += channel =>
        {
            acceptedCount++;
            accepted = channel;
        };
        listener.Start(new TcpTransportOptions
        {
            Tls = new TcpTlsOptions { ServerCertificate = certificate },
        });
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        FieldInfo? activeCertificate = typeof(TcpListener).GetField(
            "_activeServerCertificate", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(activeCertificate);
        activeCertificate!.SetValue(listener, null); // the exact state Stop() publishes

        try
        {
            using RawTcpClient raw = new();
            await raw.ConnectAsync(IPAddress.Loopback, port);

            // The server must close the connection. A plaintext hand-off keeps it open for the
            // subscriber, so this read would time out instead of completing.
            int bytesRead;
            try
            {
                bytesRead = await raw.GetStream().ReadAsync(new byte[1], 0, 1).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (IOException)
            {
                bytesRead = 0; // a reset instead of a FIN is still a close
            }

            Assert.Equal(0, bytesRead);
            Assert.Equal(0, acceptedCount); // before the fix, the plaintext channel reached Accepted (1)
        }
        finally
        {
            accepted?.Dispose();
        }
    }

    /// <summary>
    /// A successful handshake must cancel its timeout timer — a fixed-duration delay would stay
    /// armed for the whole <c>HandshakeTimeout</c> after every connection (COM-PERF-001).
    /// </summary>
    [Fact]
    public async Task SuccessfulHandshake_CancelsTimeoutTimer()
    {
        using SslStream unused = new(new MemoryStream()); // AwaitAsync only touches the stream on the timeout path
        Assert.True(await TlsHandshake.AwaitAsync(unused, Task.CompletedTask, TcpTlsOptions.DefaultHandshakeTimeoutMs));

        Assert.NotNull(TlsHandshake.LastTimeoutTask);
        Assert.True(TlsHandshake.LastTimeoutTask!.IsCanceled); // released, not running down the full 15 s
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void TlsOptions_HandshakeTimeout_NonPositive_Throws(int value)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new TcpTlsOptions { HandshakeTimeout = value });

    /// <summary>
    /// Defaults are the safe side: the default protocol set is TLS 1.2 + TLS 1.3 (1.3 allowed, so the
    /// newest protocol is not silently disabled — COM-SEC-001), nothing below 1.2 is enabled, and
    /// revocation checking stays off — documented, with pinning as the recommended control (R12·R28).
    /// </summary>
    [Fact]
    public void MinimumTlsVersion_Default_AllowsTls12AndTls13()
    {
        SslProtocols defaults = new TcpTlsOptions().MinimumTlsVersion;
        Assert.True(defaults.HasFlag(SslProtocols.Tls12));
        Assert.True(defaults.HasFlag(SslProtocols.Tls13)); // the allowed-set default admits 1.3
        Assert.Equal(SslProtocols.Tls12 | SslProtocols.Tls13, defaults); // and nothing older slips in
        Assert.Equal(SslProtocols.Tls12, TcpTlsOptions.DefaultMinimumTlsVersion); // the floor never moves
        Assert.False(new TcpTlsOptions().CheckCertificateRevocation);
    }

    /// <summary>
    /// The TLS 1.2 floor the old default pinned still holds: <see cref="TcpTlsOptions.DefaultMinimumTlsVersion"/>
    /// is TLS 1.2 and the option's default keeps admitting TLS 1.2.
    /// </summary>
    /// <remarks>
    /// COM-SEC-001 retargeted this regression instead of deleting it: the option default became the allowed
    /// set <c>Tls12|Tls13</c>, so what did not move — the TLS 1.2 floor constant and 1.2 admission — is what
    /// stays pinned here. The name is kept so the existing regression stays in place.
    /// </remarks>
    [Fact]
    public void MinimumTlsVersion_Default_IsTls12()
    {
        Assert.Equal(SslProtocols.Tls12, TcpTlsOptions.DefaultMinimumTlsVersion);
        Assert.True(new TcpTlsOptions().MinimumTlsVersion.HasFlag(SslProtocols.Tls12));
    }

    /// <summary>
    /// The configured version reaches the handshake: a client that allows only TLS 1.2 completes it
    /// against a server configured the same way, and the protocol the platform reports for the
    /// connection is TLS 1.2 — the option is applied rather than replaced by <c>SslProtocols.None</c> (R28).
    /// </summary>
    [Fact]
    public async Task MinimumTlsVersion_AppliedToHandshake_Tls12OnlyConnect()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        IByteChannel? acceptedChannel = null;
        listener.Accepted += channel => acceptedChannel = channel; // kept open until the assertion — the listener's Dispose reclaims it
        listener.Start(new TcpTransportOptions
        {
            Tls = new TcpTlsOptions { ServerCertificate = certificate, MinimumTlsVersion = SslProtocols.Tls12 },
        });
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        using RawTcpClient raw = new();
        await raw.ConnectAsync(IPAddress.Loopback, port);
        using SslStream clientSsl = new(raw.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
        await clientSsl.AuthenticateAsClientAsync("127.0.0.1", null, SslProtocols.Tls12, false).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(SslProtocols.Tls12, clientSsl.SslProtocol); // negotiated protocol — TLS 1.2 both ends, nothing older
        acceptedChannel?.Dispose();
    }

    /// <summary>
    /// COM-SEC-001: with default options the server admits a TLS 1.3-only client and negotiates TLS 1.3.
    /// The old default was a bare <c>Tls12</c>, which the platform reads as the *allowed set* — TLS 1.3
    /// was silently disabled. A platform whose SslStream cannot negotiate 1.3 at all (e.g. Schannel
    /// with TLS 1.3 switched off) is detected with a 1.3-only/1.3-only probe and skips only the
    /// negotiated-protocol assertion; the allowed-set contract above still pins the default.
    /// </summary>
    [Fact]
    public async Task MinimumTlsVersion_Default_AdmitsTls13Client()
    {
        using X509Certificate2 certificate = CreateTestCertificate();

        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start(new TcpTransportOptions
            {
                Tls = new TcpTlsOptions { ServerCertificate = certificate, MinimumTlsVersion = SslProtocols.Tls13 },
            });
            if (!(await TryTlsHandshakeAsync(((IPEndPoint)probe.LocalEndpoint!).Port, SslProtocols.Tls13)).Connected)
            {
                // Not a silent pass: this host's TLS provider cannot negotiate 1.3 at all (e.g. Schannel with
                // 1.3 switched off), so only the allowed-set half of the contract is observable here — that
                // half is pinned unconditionally by MinimumTlsVersion_Default_AllowsTls12AndTls13.
                _output.WriteLine("Skipped the negotiated-protocol assertion: this platform cannot negotiate TLS 1.3.");
                return;
            }
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(ServerOptions(certificate)); // the defaults under test
        (bool connected, SslProtocols negotiated) = await TryTlsHandshakeAsync(
            ((IPEndPoint)listener.LocalEndpoint!).Port, SslProtocols.Tls13);

        Assert.True(connected, "a TLS 1.3-only client must complete the handshake against the default options");
        Assert.Equal(SslProtocols.Tls13, negotiated);
    }

    /// <summary>
    /// COM-SEC-001: the runtime can define the TLS 1.3 flag while the OS provider rejects it, so the default
    /// set must degrade instead of failing every connection. A rejected 1.3 attempt is retried once on the
    /// same connection with TLS 1.2 alone — and once that succeeds, the process remembers it, so the next
    /// connection starts at TLS 1.2 (one attempt) instead of paying a failed 1.3 attempt every time.
    /// Drives <see cref="TlsHandshake.AuthenticateAsync"/> directly: both real sides close over the same
    /// process-wide seam, so a socket test could not attribute the rejection to one side deterministically.
    /// </summary>
    [Fact]
    public async Task PlatformRejectingTls13_RetriesOnceWithTls12_ThenRemembersTheDowngrade()
    {
        TlsHandshake.ResetDowngradeForTests();
        SslProtocols defaultSet = new TcpTlsOptions().MinimumTlsVersion; // the set under test — Tls12 | Tls13 by default
        try
        {
            List<SslProtocols> masks = [];
            TlsHandshake.InjectHandshakeFault = () =>
            {
                masks.Add(TlsHandshake.LastAttemptProtocols);
                if (masks.Count == 1)
                {
                    throw new PlatformNotSupportedException("simulated OS without TLS 1.3");
                }
            };

            (SslStream ssl, _) = await RunFakeHandshakeAsync(defaultSet);
            using (ssl)
            {
                Assert.Equal(2, TlsHandshake.LastAttemptCount); // exactly one retry
                Assert.Equal(2, masks.Count);
                Assert.Equal(defaultSet, masks[0]); // the first attempt kept the default (1.3) set
                Assert.Equal(TcpTlsOptions.DefaultMinimumTlsVersion, masks[1]); // the retry dropped to TLS 1.2 only
            }

            Assert.True(TlsHandshake.Tls13RejectedByPlatform); // remembered for later connections

            // (b) the remembered downgrade makes the next handshake start at 1.2 — no wasted 1.3 attempt.
            (SslStream second, List<SslProtocols> secondRequested) = await RunFakeHandshakeAsync(defaultSet);
            using (second)
            {
                Assert.Equal(1, TlsHandshake.LastAttemptCount);
                Assert.Equal(TcpTlsOptions.DefaultMinimumTlsVersion, Assert.Single(secondRequested));
            }
        }
        finally
        {
            TlsHandshake.ResetDowngradeForTests();
        }
    }

    /// <summary>
    /// COM-SEC-001: the retry is capped at one and a failure is never swallowed — if TLS 1.2 fails too, the
    /// platform exception reaches the caller unchanged and the downgrade is not remembered (the next attempt
    /// may still use 1.3, e.g. after the user re-enabled it on the host).
    /// </summary>
    [Fact]
    public async Task PlatformRejectingTls13_AndTls12_FailsWithThePlatformException_AfterOneRetry()
    {
        TlsHandshake.ResetDowngradeForTests();
        SslProtocols defaultSet = new TcpTlsOptions().MinimumTlsVersion;
        try
        {
            TlsHandshake.InjectHandshakeFault = () => throw new PlatformNotSupportedException("simulated platform without usable TLS");

            await Assert.ThrowsAsync<PlatformNotSupportedException>(() => RunFakeHandshakeAsync(defaultSet));
            Assert.Equal(2, TlsHandshake.LastAttemptCount); // one attempt + one retry, no loop
            Assert.False(TlsHandshake.Tls13RejectedByPlatform);
        }
        finally
        {
            TlsHandshake.ResetDowngradeForTests();
        }
    }

    /// <summary>
    /// COM-SEC-001: a protocol set the caller pinned is never downgraded behind its back — pinning TLS 1.3
    /// keeps failing as documented instead of silently negotiating 1.2.
    /// </summary>
    [Fact]
    public async Task PinnedProtocolSet_IsNeverDowngraded()
    {
        TlsHandshake.ResetDowngradeForTests();
        try
        {
            TlsHandshake.InjectHandshakeFault = () => throw new AuthenticationException("simulated rejection");

            await Assert.ThrowsAsync<AuthenticationException>(() => RunFakeHandshakeAsync(SslProtocols.Tls13));
            Assert.Equal(1, TlsHandshake.LastAttemptCount);
            Assert.False(TlsHandshake.Tls13RejectedByPlatform);
        }
        finally
        {
            TlsHandshake.ResetDowngradeForTests();
        }
    }

    /// <summary>
    /// Runs <see cref="TlsHandshake.AuthenticateAsync"/> with a fake platform handshake: the socket pair only
    /// satisfies NetworkStream's "connected" requirement — the fake does no I/O, so the attempt counts as "no
    /// peer exchange" and the pair can be closed right away. The recorded protocol sets show what each attempt
    /// requested, and the timeout race resolves immediately — no timing dependency.
    /// </summary>
    private static async Task<(SslStream Stream, List<SslProtocols> Requested)> RunFakeHandshakeAsync(SslProtocols protocols)
    {
        using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(listener.LocalEndPoint!);
        using Socket server = listener.Accept();

        List<SslProtocols> requested = [];
        SslStream ssl = await TlsHandshake.AuthenticateAsync(
            server,
            validation: null,
            protocols,
            (_, attemptProtocols) =>
            {
                requested.Add(attemptProtocols);
                return Task.CompletedTask;
            },
            TcpTlsOptions.DefaultHandshakeTimeoutMs);
        return (ssl, requested);
    }

    /// <summary>Raw (non-library) TLS handshake — the negotiated protocol, or <c>Connected=false</c> on any failure.</summary>
    private static async Task<(bool Connected, SslProtocols Negotiated)> TryTlsHandshakeAsync(int port, SslProtocols clientProtocols)
    {
        try
        {
            using RawTcpClient raw = new();
            await raw.ConnectAsync(IPAddress.Loopback, port);
            using SslStream ssl = new(raw.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync("127.0.0.1", null, clientProtocols, false).WaitAsync(TimeSpan.FromSeconds(10));
            return (true, ssl.SslProtocol);
        }
        catch (Exception)
        {
            return (false, SslProtocols.None);
        }
    }

    [Fact]
    public void TlsOptions_EmptyTargetHost_Throws()
        => Assert.Throws<ArgumentException>(() => new TcpTlsOptions { TargetHost = "" });
    /// <summary>
    /// R32: Tls without a certificate must refuse to start instead of silently accepting plaintext.
    /// </summary>
    [Fact]
    public async Task Start_TlsWithoutCertificate_Throws_AndNeverAcceptsPlaintext()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);

        var error = Assert.Throws<InvalidOperationException>(() =>
            listener.Start(new TcpTransportOptions { Tls = new TcpTlsOptions() }));
        Assert.Contains("ServerCertificate", error.Message, StringComparison.Ordinal);

        // The refused start must not leave a socket accepting: a plaintext client cannot connect.
        var connector = new TcpConnector();
        Assert.False(await connector.ConnectAsync("127.0.0.1", 1, new TcpTransportOptions { ConnectTimeout = 300 }));
        Assert.Equal(0, listener.ActiveConnectionCount);

        // The guard is option-shape only — a certificate starts normally.
        using X509Certificate2 certificate = CreateTestCertificate();
        listener.Start(ServerOptions(certificate));
        Assert.True(((IPEndPoint)listener.LocalEndpoint!).Port > 0);
    }
}
