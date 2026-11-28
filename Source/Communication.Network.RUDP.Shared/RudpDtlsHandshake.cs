using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using BcX509Certificate = Org.BouncyCastle.X509.X509Certificate;
using BcCertificateRequest = Org.BouncyCastle.Tls.CertificateRequest;

namespace Communication.Network.RUDP;

/// <summary>
/// DTLS 1.2 handshake runner — drives <c>DtlsClientProtocol</c>/<c>DtlsServerProtocol</c> over
/// the established channel and, on success, returns the <c>DtlsTransport</c> (encrypted record
/// send/receive). A timeout closes the transport, aborting the in-flight handshake immediately
/// (same approach as TCP's <c>TlsHandshake.AwaitAsync</c>). Called on a dedicated task, never
/// the polling thread.
/// </summary>
/// <remarks>
/// <b>Randomness stays per connection (R13).</b> Sharing one <c>SecureRandom</c> (a static, or a
/// pooled instance) was evaluated and rejected: BouncyCastle's <c>SecureRandom</c> documents no
/// thread-safety guarantee for 2.7.0, and its default <c>CryptoApiRandomGenerator</c> wraps a
/// <c>RandomNumberGenerator</c> that is not thread-safe. The instance is also handed to
/// <c>BcTlsCrypto</c>, which lives for the whole connection (handshake signatures included), so a
/// pooled instance could be used concurrently by two live connections — releasing it safely would
/// need a lease/release hook on the transport, not a factory-level tweak. Concurrent handshakes
/// are already capped by <c>RudpTransportOptions.MaxConcurrentHandshakes</c> (R17), so the cost is
/// bounded work per handshake rather than a scaling risk.
/// </remarks>
internal static class RudpDtlsHandshake
{
    /// <summary>
    /// Test seam: the timeout task armed by the last handshake. A decided race must leave it
    /// canceled — otherwise the timer stays armed for the full timeout (COM-PERF-001).
    /// </summary>
    internal static Task? LastTimeoutTask;

    /// <summary>
    /// Per-certificate cache of the parsed server key. Parsing per handshake exported the private
    /// key to the managed heap on every connection, so under a connect flood several parseable
    /// copies accumulated; one entry per certificate (weak key — the options own the certificate)
    /// removes both the repeated export and the repeated allocation (R38).
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<X509Certificate2, AsymmetricKeyParameter> ServerKeyCache = new();

    internal static async Task<DtlsTransport> RunAsync(RudpDtlsTransport transport, RudpTlsOptions options, bool isServer)
    {
        transport.HandshakeStartThreadId = Environment.CurrentManagedThreadId; // test seam (COM-PERF-003)
        // Run the blocking BouncyCastle handshake on the calling thread: the caller is the
        // dedicated long-running handshake task, so a Task.Run hop would only move the block onto a
        // pool thread and starve the pool under a connect flood (round-2 review N-1).
        Task<DtlsTransport> handshake = Task.Factory.StartNew(
            () => isServer
                ? (DtlsTransport)new DtlsServerProtocol().Accept(new RudpDtlsServer(options), transport)
                : new DtlsClientProtocol().Connect(new RudpDtlsClient(options), transport),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        // A cancellable delay: the timer is released as soon as the race is decided, so a
        // successful handshake never keeps a HandshakeTimeout-long timer alive.
        using CancellationTokenSource timeoutCancellation = new(options.HandshakeTimeout);
        Task timeout = Task.Delay(Timeout.Infinite, timeoutCancellation.Token);
        LastTimeoutTask = timeout; // test seam
        try
        {
            if (await Task.WhenAny(handshake, timeout).ConfigureAwait(false) == timeout)
            {
                transport.Close(); // fails the pending Receive immediately, aborting the handshake
                _ = handshake.ContinueWith(static t => { _ = t.Exception; }, TaskScheduler.Default); // observe the aborted handshake's exception — prevents an unobserved exception
                throw new TimeoutException($"The RUDP TLS handshake did not complete within {options.HandshakeTimeout}ms.");
            }

            return await handshake.ConfigureAwait(false); // propagate failure exceptions (pinning rejection, protocol errors, etc.)
        }
        finally
        {
            timeoutCancellation.Cancel();
        }
    }

    /// <summary>Server peer — offers only ECDHE + AES-GCM suites matching the certificate key type (RSA/ECDSA).</summary>
    private sealed class RudpDtlsServer : DefaultTlsServer
    {
        private readonly byte[] _certificateDer;
        private readonly AsymmetricKeyParameter _privateKey;
        private readonly bool _isRsa;

        internal RudpDtlsServer(RudpTlsOptions options)
            : base(new BcTlsCrypto(new SecureRandom()))
        {
            X509Certificate2? certificate = options.ServerCertificate;
            if (certificate is null)
            {
                throw new InvalidOperationException("The server requires RudpTlsOptions.ServerCertificate (an X509Certificate2 with private key).");
            }

            _certificateDer = certificate.GetRawCertData();
            _privateKey = ServerKeyCache.GetValue(certificate, static cert => LoadPrivateKey(cert));
            _isRsa = _privateKey is Org.BouncyCastle.Crypto.Parameters.RsaKeyParameters;
        }

        private static AsymmetricKeyParameter LoadPrivateKey(X509Certificate2 certificate)
        {
            using RSA? rsa = certificate.GetRSAPrivateKey();
            if (rsa is not null)
            {
                return ImportPrivateKey(rsa.ExportPkcs8PrivateKey());
            }

            using ECDsa? ecdsa = certificate.GetECDsaPrivateKey();
            if (ecdsa is not null)
            {
                return ImportPrivateKey(ecdsa.ExportPkcs8PrivateKey());
            }

            throw new NotSupportedException("The server certificate private key must be RSA or ECDSA.");
        }

        /// <summary>
        /// Imports the exported PKCS#8 key and zeroes the intermediate copy: the export puts the
        /// server private key on the managed heap, where a crash dump or heap read would expose it
        /// (R38).
        /// </summary>
        private static AsymmetricKeyParameter ImportPrivateKey(byte[] pkcs8)
        {
            try
            {
                return PrivateKeyFactory.CreateKey(pkcs8);
            }
            finally
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(pkcs8);
            }
        }

        protected override int[] GetSupportedCipherSuites() => _isRsa
            ? new[] { CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256, CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384 }
            : new[] { CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256, CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384 };

        protected override ProtocolVersion[] GetSupportedVersions()
            => new[] { ProtocolVersion.DTLSv12 }; // without this, the server has no version to negotiate (fails with a protocol_version alert)

        protected override TlsCredentialedSigner GetRsaSignerCredentials() => CreateSigner(isRsa: true);

        protected override TlsCredentialedSigner GetECDsaSignerCredentials() => CreateSigner(isRsa: false);

        private TlsCredentialedSigner CreateSigner(bool isRsa)
        {
            if (_isRsa != isRsa)
            {
                // Suites for the other key type are already excluded in GetSupportedCipherSuites —
                // this path is unreachable.
                return null!;
            }

            BcTlsCertificate leaf = new((BcTlsCrypto)Crypto, _certificateDer);
            Certificate chain = new(new Org.BouncyCastle.Tls.Crypto.TlsCertificate[] { leaf });
            return new BcDefaultTlsCredentialedSigner(
                new Org.BouncyCastle.Tls.Crypto.TlsCryptoParameters(m_context), // 'Crypto' collides with an inherited property — fully qualified
                (BcTlsCrypto)Crypto,
                _privateKey,
                chain,
                new SignatureAndHashAlgorithm(
                    Org.BouncyCastle.Tls.HashAlgorithm.sha256,
                    isRsa ? Org.BouncyCastle.Tls.SignatureAlgorithm.rsa : Org.BouncyCastle.Tls.SignatureAlgorithm.ecdsa));
        }
    }

    /// <summary>Client peer — pinned to DTLS 1.2; server certificate validation is delegated to <see cref="RudpDtlsAuthentication"/>.</summary>
    private sealed class RudpDtlsClient : DefaultTlsClient
    {
        private readonly RudpTlsOptions _options;

        internal RudpDtlsClient(RudpTlsOptions options)
            : base(new BcTlsCrypto(new SecureRandom()))
        {
            _options = options;
        }

        protected override ProtocolVersion[] GetSupportedVersions()
            => new[] { ProtocolVersion.DTLSv12 };

        protected override int[] GetSupportedCipherSuites() => new[]
        {
            CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
            CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
            CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256,
            CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384,
        };

        public override TlsAuthentication GetAuthentication() => new RudpDtlsAuthentication(_options);
    }

    /// <summary>
    /// Client authentication — pinning callback → TargetHost (name match — opt-in required +
    /// validity enforced) → reject by default (fail-closed). DTLS has no OS certificate-store
    /// validation contract, so accepting without validation opens the door to man-in-the-middle attacks.
    /// </summary>
    private sealed class RudpDtlsAuthentication : TlsAuthentication
    {
        private readonly RudpTlsOptions _options;

        internal RudpDtlsAuthentication(RudpTlsOptions options)
        {
            _options = options;
        }

        public TlsCredentials GetClientCredentials(BcCertificateRequest certificateRequest)
            => null!; // client certificates unsupported (v1) — server authentication only

        public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
        {
            Certificate certificate = serverCertificate.Certificate;
            if (certificate.IsEmpty)
            {
                throw new TlsFatalAlert(AlertDescription.certificate_unknown, "The server did not send a certificate.");
            }

            byte[] der = certificate.GetCertificateAt(0).GetEncoded();

            if (_options.RemoteCertificateValidation is { } validate)
            {
                if (!validate(der))
                {
                    throw new TlsFatalAlert(AlertDescription.certificate_unknown, "The server certificate was rejected by the validation callback (e.g. pinning mismatch).");
                }

                return;
            }

            if (_options.TargetHost is { } targetHost)
            {
                // Name match compares only SAN/CN, with no trust chain — a man-in-the-middle
                // presenting a self-signed certificate with the same name could pass, so it is
                // rejected by default (fail-closed) since 2.7.0. Accepted only with an explicit
                // opt-in, and validity-period checks are enforced even then (Commercial-Risk-Scan
                // R2 mitigation).
                if (!_options.AllowNameOnlyCertificateMatch)
                {
                    throw new TlsFatalAlert(
                        AlertDescription.certificate_unknown,
                        "TargetHost name-match validation is rejected by default — explicitly opt in with RudpTlsOptions.AllowNameOnlyCertificateMatch=true or use RemoteCertificateValidation (pinning).");
                }

                BcX509Certificate parsed = new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(der);
                DateTime now = DateTime.UtcNow;
                if (now < parsed.NotBefore || now > parsed.NotAfter)
                {
                    throw new TlsFatalAlert(
                        AlertDescription.certificate_expired,
                        $"The server certificate is outside its validity period ({parsed.NotBefore:u} ~ {parsed.NotAfter:u}).");
                }

                if (!MatchesHost(parsed, targetHost))
                {
                    throw new TlsFatalAlert(AlertDescription.bad_certificate, $"The certificate name does not match the target host '{targetHost}'.");
                }

                return;
            }

            throw new TlsFatalAlert(
                AlertDescription.certificate_unknown,
                "No server certificate validation is configured — set RudpTlsOptions.RemoteCertificateValidation (pinning) or TargetHost.");
        }

        /// <summary>Matches the target host name against SAN dNSName (preferred) and CN — case-insensitive. Parsing is already done by the caller.</summary>
        private static bool MatchesHost(BcX509Certificate certificate, string targetHost)
        {
            System.Collections.Generic.IList<System.Collections.Generic.IList<object>>? subjectAlternativeNames = certificate.GetSubjectAlternativeNames();
            if (subjectAlternativeNames is not null)
            {
                foreach (System.Collections.Generic.IList<object> san in subjectAlternativeNames)
                {
                    if (san.Count >= 2
                        && Convert.ToInt32(san[0]) == 2 // dNSName
                        && string.Equals(san[1] as string, targetHost, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            foreach (string commonName in certificate.SubjectDN.GetValueList(X509Name.CN))
            {
                if (string.Equals(commonName, targetHost, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
