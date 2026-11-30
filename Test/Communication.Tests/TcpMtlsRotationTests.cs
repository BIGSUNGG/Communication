using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Communication.Network.TCP;
using Communication.Shared.Channels;
using Communication.Shared.Messages;
using Communication.Shared.Observability;
using Communication.Shared.Sessions;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// COM-F07 — mutual TLS (<c>RequireClientCertificate</c>), certificate validation reasons, runtime
/// certificate rotation, and the expiry warning hook. Real sockets + real certificates; runs in the
/// network-loopback collection so handshakes do not race other network tests.
/// </summary>
[Collection("network-loopback")]
public class TcpMtlsRotationTests
{
    // ── certificates ────────────────────────────────────────────────────────────────────────────

    /// <summary>Windows Schannel cannot use an ephemeral private key, so every certificate is re-imported as a PFX.</summary>
    private static X509Certificate2 LoadAsPfx(X509Certificate2 certificate)
        => X509CertificateLoader.LoadPkcs12(
            certificate.Export(X509ContentType.Pfx),
            (string?)null,
            X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);

    private static X509Certificate2 CreateCertificate(string subject, DateTimeOffset notBefore, DateTimeOffset notAfter, string ekuOid)
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        // Linux (OpenSSL) refuses a certificate without the role EKU.
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(ekuOid) }, critical: false));
        using X509Certificate2 ephemeral = request.CreateSelfSigned(notBefore, notAfter);
        return LoadAsPfx(ephemeral);
    }

    private static X509Certificate2 CreateServerCertificate(string subject = "CN=ds-communication-test", int validMinutes = 30)
        => CreateCertificate(subject, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(validMinutes), "1.3.6.1.5.5.7.3.1");

    private static X509Certificate2 CreateClientCertificate(string subject = "CN=ds-communication-client", int validMinutes = 30)
        => CreateCertificate(subject, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(validMinutes), "1.3.6.1.5.5.7.3.2");

    private static X509Certificate2 CreateExpiredCertificate(string subject = "CN=ds-communication-expired")
        => CreateCertificate(subject, DateTimeOffset.UtcNow.AddHours(-2), DateTimeOffset.UtcNow.AddHours(-1), "1.3.6.1.5.5.7.3.1");

    private static byte[] NewSerialNumber()
    {
        byte[] serial = RandomNumberGenerator.GetBytes(8);
        serial[0] &= 0x7F; // keep the DER INTEGER positive
        return serial;
    }

    /// <summary>
    /// A private test CA plus a client certificate issued by it — the only way to tell "expired" apart
    /// from "untrusted": the platform rejects a self-signed test certificate either way.
    /// </summary>
    private static (X509Certificate2 Root, X509Certificate2 Client) CreateIssuedClientCertificate(DateTimeOffset notAfter)
    {
        using RSA rootKey = RSA.Create(2048);
        CertificateRequest rootRequest = new("CN=ds-communication-test-root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        using X509Certificate2 rootEphemeral = rootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-6), DateTimeOffset.UtcNow.AddHours(6));
        X509Certificate2 root = LoadAsPfx(rootEphemeral);

        using RSA clientKey = RSA.Create(2048);
        CertificateRequest clientRequest = new("CN=ds-communication-issued-client", clientKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        clientRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.2") }, critical: false));
        // An expired certificate needs a notBefore before its notAfter — derive it from the requested end.
        using X509Certificate2 issued = clientRequest.Create(root, notAfter.AddHours(-2), notAfter, NewSerialNumber());
        using X509Certificate2 issuedWithKey = issued.CopyWithPrivateKey(clientKey);
        return (root, LoadAsPfx(issuedWithKey));
    }

    /// <summary>Server-side validation that trusts exactly one private root (the realistic private-CA path).</summary>
    private static RemoteCertificateValidationCallback CustomRootValidation(X509Certificate2 root)
        => (_, peerCertificate, _, _) =>
        {
            if (peerCertificate is not X509Certificate2 peer)
            {
                return false;
            }

            using X509Chain chain = new();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(root);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return chain.Build(peer);
        };

    private static RemoteCertificateValidationCallback ThumbprintValidation(X509Certificate2 expected)
        => (_, peerCertificate, _, _) => peerCertificate is not null && peerCertificate.GetCertHashString() == expected.Thumbprint;

    // ── options ─────────────────────────────────────────────────────────────────────────────────

    private static TcpTransportOptions ServerOptions(X509Certificate2 certificate, TcpTlsOptions? tls = null)
        => new()
        {
            Tls = tls ?? new TcpTlsOptions { ServerCertificate = certificate },
            ConnectTimeout = 5_000,
        };

    private static TcpTransportOptions ClientOptions(RemoteCertificateValidationCallback? validation = null, X509CertificateCollection? clientCertificates = null, TcpTlsOptions? tls = null)
    {
        TcpTlsOptions options = tls ?? new TcpTlsOptions();
        options.RemoteCertificateValidation = validation ?? ((_, _, _, _) => true);
        options.ClientCertificates = clientCertificates;
        return new TcpTransportOptions { Tls = options, ConnectTimeout = 5_000 };
    }

    private sealed class EchoHandler : MessageHandler
    {
        private readonly ConcurrentQueue<string> _received = new();

        public EchoHandler(ISession session)
            : base(session)
        {
            Register<string>(OnMessage);
        }

        public string[] Snapshot() => _received.ToArray();

        private void OnMessage(string message)
        {
            _received.Enqueue(message);
            if (message == "ping")
            {
                _ = Session.SendAsync("pong");
            }
        }
    }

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

    /// <summary>
    /// TLS 1.3 can complete the client side before the server rejects the client certificate, so a
    /// "rejected" connection may still be reported as connected. What must hold either way is that no
    /// application data flows — fail-closed is about the data plane, not just the return value.
    /// </summary>
    private static async Task AssertNoApplicationDataAsync(IByteChannel? channel)
    {
        if (channel is null)
        {
            return;
        }

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        try
        {
            int read = await channel.ReadAsync(new byte[16], timeout.Token);
            Assert.Equal(0, read);
        }
        catch (Exception e) when (e is not Xunit.Sdk.XunitException)
        {
            // A reset/timeout is the same outcome as an EOF here: nothing usable arrived.
        }
    }

    /// <summary>Captures metric measurements of the "Communication" meter so failure reasons can be asserted.</summary>
    private sealed class ReasonCollector : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<(string Instrument, Dictionary<string, string> Tags)> _samples = new();

        public ReasonCollector()
        {
            _ = CommunicationMetrics.ActivitySource; // force the meter's static initialization before Start
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == CommunicationMetrics.Name)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) => Record(instrument.Name, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => Record(instrument.Name, tags));
            _listener.Start();
        }

        public bool Any(string instrument, string reason) =>
            _samples.Any(s => s.Instrument == instrument
                && s.Tags.TryGetValue("reason", out string? value) && value == reason
                && s.Tags.TryGetValue("transport", out string? transport) && transport == CommunicationMetrics.TransportTcp);

        public void Dispose() => _listener.Dispose();

        private void Record(string instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            Dictionary<string, string> dictionary = new(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                dictionary[tag.Key] = tag.Value?.ToString() ?? string.Empty;
            }

            _samples.Enqueue((instrument, dictionary));
        }
    }

    // ── mutual TLS ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task MutualTls_AcceptedClientCertificate_CarriesTraffic()
    {
        using X509Certificate2 serverCertificate = CreateServerCertificate();
        using X509Certificate2 clientCertificate = CreateClientCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);

        TcpTlsOptions serverTls = new()
        {
            ServerCertificate = serverCertificate,
            RequireClientCertificate = true,
            ClientCertificateValidation = ThumbprintValidation(clientCertificate),
        };

        listener.Accepted += channel => new TcpSession(channel, new StringConverter(), session => new EchoHandler(session));
        listener.Start(ServerOptions(serverCertificate, serverTls));

        var connector = new TcpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint!).Port,
            ClientOptions(clientCertificates: new X509CertificateCollection { clientCertificate })));
        Assert.NotNull(connector.Channel);

        EchoHandler? clientHandler = null;
        using TcpSession clientSession = new(connector.Channel!, new StringConverter(), session =>
        {
            clientHandler = new EchoHandler(session);
            return clientHandler;
        });

        await clientSession.SendAsync("ping");
        await WaitUntilAsync(() => clientHandler!.Snapshot().Contains("pong"));
    }

    [Fact]
    public async Task MutualTls_RequiredButClientPresentsNone_NeverCarriesTraffic()
    {
        using X509Certificate2 serverCertificate = CreateServerCertificate();
        using ReasonCollector collector = new();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Accepted += channel => new TcpSession(channel, new StringConverter(), session => new EchoHandler(session));
        listener.Start(ServerOptions(serverCertificate, new TcpTlsOptions
        {
            ServerCertificate = serverCertificate,
            RequireClientCertificate = true,
        }));

        var connector = new TcpConnector();
        bool connected = await connector.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint!).Port, ClientOptions());

        // A missing peer certificate is a client-certificate failure, so it reports the same normalized
        // reason as a rejected one — this holds on Schannel and OpenSSL alike (RemoteCertificateNotAvailable).
        await WaitUntilAsync(() => collector.Any("communication.handshakes.failed", "client_certificate"));
        await WaitUntilAsync(() => collector.Any("communication.connect.rejected", "client_certificate"));

        if (connected)
        {
            await AssertNoApplicationDataAsync(connector.Channel);
        }
    }

    [Fact]
    public async Task MutualTls_ClientCertificateRejectedByValidation_FailsClosedAndRecordsReason()
    {
        using X509Certificate2 serverCertificate = CreateServerCertificate();
        using X509Certificate2 clientCertificate = CreateClientCertificate();
        using ReasonCollector collector = new();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Accepted += channel => new TcpSession(channel, new StringConverter(), session => new EchoHandler(session));
        listener.Start(ServerOptions(serverCertificate, new TcpTlsOptions
        {
            ServerCertificate = serverCertificate,
            RequireClientCertificate = true,
            ClientCertificateValidation = (_, _, _, _) => false, // an app policy that refuses everyone
        }));

        var connector = new TcpConnector();
        bool connected = await connector.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint!).Port,
            ClientOptions(clientCertificates: new X509CertificateCollection { clientCertificate }));

        // Both instruments carry the reason, but they are recorded on either side of an async hop: the shared
        // helper accounts for the failed handshake before the exception reaches the listener's catch, so the
        // connect counter can land a scheduling slice later. Waiting for both asserts the same contract without
        // assuming that ordering (a 144 ms GitHub-runner run failed on exactly that assumption).
        await WaitUntilAsync(() => collector.Any("communication.handshakes.failed", "client_certificate"));
        await WaitUntilAsync(() => collector.Any("communication.connect.rejected", "client_certificate"));

        if (connected)
        {
            await AssertNoApplicationDataAsync(connector.Channel);
        }
    }

    [Fact]
    public async Task MutualTls_DefaultValidationRejectsClientCertificate_FailsClosedAndRecordsReason()
    {
        // No ClientCertificateValidation: the platform's own verdict denies this untrusted certificate.
        // The reason is still client_certificate — the listener restates the platform rule so the account
        // does not depend on which TLS stack (Schannel or OpenSSL) answered.
        using X509Certificate2 serverCertificate = CreateServerCertificate();
        using X509Certificate2 clientCertificate = CreateClientCertificate();
        using ReasonCollector collector = new();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Accepted += channel => new TcpSession(channel, new StringConverter(), session => new EchoHandler(session));
        listener.Start(ServerOptions(serverCertificate, new TcpTlsOptions
        {
            ServerCertificate = serverCertificate,
            RequireClientCertificate = true,
        }));

        var connector = new TcpConnector();
        bool connected = await connector.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint!).Port,
            ClientOptions(clientCertificates: new X509CertificateCollection { clientCertificate }));

        await WaitUntilAsync(() => collector.Any("communication.handshakes.failed", "client_certificate"));
        await WaitUntilAsync(() => collector.Any("communication.connect.rejected", "client_certificate"));

        if (connected)
        {
            await AssertNoApplicationDataAsync(connector.Channel);
        }
    }

    [Fact]
    public async Task MutualTls_ExpiredClientCertificate_RejectedByChainValidation()
    {
        using X509Certificate2 serverCertificate = CreateServerCertificate();
        (X509Certificate2 root, X509Certificate2 validClient) = CreateIssuedClientCertificate(DateTimeOffset.UtcNow.AddHours(1));
        (X509Certificate2 expiredRoot, X509Certificate2 expiredClient) = CreateIssuedClientCertificate(DateTimeOffset.UtcNow.AddHours(-1));
        using (root)
        using (validClient)
        using (expiredRoot)
        using (expiredClient)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Accepted += channel => new TcpSession(channel, new StringConverter(), session => new EchoHandler(session));
            listener.Start(ServerOptions(serverCertificate, new TcpTlsOptions
            {
                ServerCertificate = serverCertificate,
                RequireClientCertificate = true,
                ClientCertificateValidation = CustomRootValidation(root),
            }));

            int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

            // The same private CA and the same chain policy accept a valid certificate — the rejection
            // below is then attributable to expiry, not to trust.
            var validConnector = new TcpConnector();
            Assert.True(await validConnector.ConnectAsync("127.0.0.1", port,
                ClientOptions(clientCertificates: new X509CertificateCollection { validClient })));

            using ReasonCollector collector = new();
            var expiredConnector = new TcpConnector();
            bool connected = await expiredConnector.ConnectAsync("127.0.0.1", port,
                ClientOptions(clientCertificates: new X509CertificateCollection { expiredClient }));

            await WaitUntilAsync(() => collector.Any("communication.handshakes.failed", "client_certificate"));
            if (connected)
            {
                await AssertNoApplicationDataAsync(expiredConnector.Channel);
            }
        }
    }

    [Fact]
    public async Task Tls_ServerCertificateRejectedByClientValidation_RecordsServerCertificateReason()
    {
        using X509Certificate2 serverCertificate = CreateServerCertificate();
        using ReasonCollector collector = new();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Accepted += channel => new TcpSession(channel, new StringConverter(), session => new EchoHandler(session));
        listener.Start(ServerOptions(serverCertificate));

        var connector = new TcpConnector();
        Assert.False(await connector.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint!).Port,
            ClientOptions((_, _, _, _) => false)));
        Assert.Null(connector.Channel);

        await WaitUntilAsync(() => collector.Any("communication.handshakes.failed", "server_certificate"));
    }

    [Fact]
    public async Task Tls_DefaultOsValidationRejection_RecordsTlsHandshakeNotServerCertificate()
    {
        // Contract lock: server_certificate is emitted only when the app's callback makes the decision.
        // A denial by the platform's default validation is reported as the generic tls_handshake.
        using X509Certificate2 serverCertificate = CreateServerCertificate();
        using ReasonCollector collector = new();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Accepted += channel => new TcpSession(channel, new StringConverter(), session => new EchoHandler(session));
        listener.Start(ServerOptions(serverCertificate));

        var connector = new TcpConnector();
        // Built by hand: ClientOptions' test default trusts every certificate, and this test needs the OS default policy.
        TcpTransportOptions clientOptions = new()
        {
            Tls = new TcpTlsOptions(), // no RemoteCertificateValidation — the self-signed server is rejected by the OS
            ConnectTimeout = 5_000,
        };
        bool connected = await connector.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint!).Port, clientOptions);

        Assert.False(connected);
        await WaitUntilAsync(() => collector.Any("communication.handshakes.failed", "tls_handshake"));
        Assert.False(collector.Any("communication.handshakes.failed", "server_certificate"));
    }

    // ── rotation ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task RotateCertificate_NewConnectionsUseNewCertificate_ExistingConnectionSurvives()
    {
        using X509Certificate2 certificateA = CreateServerCertificate();
        using X509Certificate2 certificateB = CreateServerCertificate("CN=ds-communication-test-rotated");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Accepted += channel => new TcpSession(channel, new StringConverter(), session => new EchoHandler(session));
        listener.Start(ServerOptions(certificateA));
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        string? firstPeerThumbprint = null;
        var firstConnector = new TcpConnector();
        Assert.True(await firstConnector.ConnectAsync("127.0.0.1", port,
            ClientOptions((_, certificate, _, _) =>
            {
                firstPeerThumbprint = certificate?.GetCertHashString();
                return true;
            })));
        Assert.Equal(certificateA.Thumbprint, firstPeerThumbprint);

        EchoHandler? clientHandler = null;
        using TcpSession clientSession = new(firstConnector.Channel!, new StringConverter(), session =>
        {
            clientHandler = new EchoHandler(session);
            return clientHandler;
        });

        listener.RotateCertificate(certificateB);

        // The live session was handshook with A and keeps working after the rotation.
        await clientSession.SendAsync("ping");
        await WaitUntilAsync(() => clientHandler!.Snapshot().Contains("pong"));
        Assert.True(clientSession.IsConnected());

        string? secondPeerThumbprint = null;
        var secondConnector = new TcpConnector();
        Assert.True(await secondConnector.ConnectAsync("127.0.0.1", port,
            ClientOptions((_, certificate, _, _) =>
            {
                secondPeerThumbprint = certificate?.GetCertHashString();
                return true;
            })));
        Assert.Equal(certificateB.Thumbprint, secondPeerThumbprint);
    }

    [Fact]
    public async Task RotateCertificate_ExpiredCertificateIsRefused_AndOldCertificateKeepsServing()
    {
        using X509Certificate2 certificateA = CreateServerCertificate();
        using X509Certificate2 expired = CreateExpiredCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Accepted += channel => new TcpSession(channel, new StringConverter(), session => new EchoHandler(session));
        listener.Start(ServerOptions(certificateA));

        Assert.Throws<ArgumentException>(() => listener.RotateCertificate(expired));

        var connector = new TcpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint!).Port, ClientOptions()));
    }

    [Fact]
    public void RotateCertificate_CertificateWithoutPrivateKey_IsRefused()
    {
        using X509Certificate2 certificateA = CreateServerCertificate();
        using X509Certificate2 publicOnly = X509CertificateLoader.LoadCertificate(certificateA.Export(X509ContentType.Cert));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(ServerOptions(certificateA));

        Assert.False(publicOnly.HasPrivateKey);
        Assert.Throws<ArgumentException>(() => listener.RotateCertificate(publicOnly));
    }

    [Fact]
    public void RotateCertificate_ThrowsWhenNotStarted_OrWhenTlsIsNotConfigured()
    {
        using X509Certificate2 certificate = CreateServerCertificate();

        using (var notStarted = new TcpListener(IPAddress.Loopback, 0))
        {
            Assert.Throws<InvalidOperationException>(() => notStarted.RotateCertificate(certificate));
        }

        using var plaintext = new TcpListener(IPAddress.Loopback, 0);
        plaintext.Start();
        try
        {
            Assert.Throws<InvalidOperationException>(() => plaintext.RotateCertificate(certificate));
        }
        finally
        {
            plaintext.Stop();
        }
    }

    // ── expiry hook ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ExpiryHook_ReportsServerAndClientCertificates_AndAThrowingHookDoesNotBreakTheHandshake()
    {
        using X509Certificate2 serverCertificate = CreateServerCertificate(validMinutes: 20);
        using X509Certificate2 clientCertificate = CreateClientCertificate(validMinutes: 20);
        ConcurrentQueue<TcpCertificateExpiryWarning> warnings = new();

        TcpTlsOptions serverTls = new()
        {
            ServerCertificate = serverCertificate,
            RequireClientCertificate = true,
            ClientCertificateValidation = ThumbprintValidation(clientCertificate),
            CertificateExpiryWarningWindow = TimeSpan.FromHours(1),
            CertificateExpiringSoon = _ => throw new InvalidOperationException("an app hook must not break the handshake"),
        };
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Accepted += channel => new TcpSession(channel, new StringConverter(), session => new EchoHandler(session));
        listener.Start(ServerOptions(serverCertificate, serverTls));

        TcpTlsOptions clientTls = new()
        {
            CertificateExpiryWarningWindow = TimeSpan.FromHours(1),
            CertificateExpiringSoon = warning => warnings.Enqueue(warning),
        };
        var connector = new TcpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint!).Port,
            ClientOptions(
                ThumbprintValidation(serverCertificate),
                new X509CertificateCollection { clientCertificate },
                clientTls)));

        await WaitUntilAsync(() => warnings.Count > 0);
        TcpCertificateExpiryWarning warning = warnings.First();
        Assert.False(warning.IsServerCertificate);
        Assert.Equal(clientCertificate.Thumbprint, warning.Thumbprint);
        Assert.InRange(warning.Remaining, TimeSpan.Zero, TimeSpan.FromHours(1));

        // Opt-in: the default (null window) reports nothing.
        TcpTlsOptions noWindow = new();
        Assert.Null(noWindow.CertificateExpiryWarningWindow);
        Assert.Throws<ArgumentOutOfRangeException>(() => noWindow.CertificateExpiryWarningWindow = TimeSpan.Zero);
    }
}
