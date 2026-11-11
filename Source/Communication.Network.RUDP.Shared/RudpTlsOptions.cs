using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Communication.Network.RUDP;

/// <summary>
/// Callback validating the server certificate on the client. The argument is the server
/// certificate DER bytes; the handshake proceeds only if the callback returns <c>true</c>.
/// Use to implement pinning (fingerprint comparison).
/// </summary>
/// <remarks>An always-true callback opens the door to man-in-the-middle attacks and is
/// forbidden — verify the fingerprint or trust chain precisely.</remarks>
public delegate bool RudpRemoteCertificateValidation(byte[] serverCertificateDer);

/// <summary>
/// TLS options for the RUDP transport (DTLS 1.2, BouncyCastle). Set on
/// <see cref="RudpTransportOptions.Tls"/> to complete the DTLS handshake over the reliable
/// channel after the connection is established (LiteNetLib key acceptance), before the channel
/// is delivered. The default (<c>null</c>) is plaintext — unchanged behavior.
/// </summary>
/// <remarks>
/// In the same family as TCP's <c>TcpTlsOptions</c> but with different validation: there is no
/// OS certificate-store validation, so the client must set either
/// <see cref="RemoteCertificateValidation"/> (pinning) or <see cref="TargetHost"/> (name match —
/// requires the <see cref="AllowNameOnlyCertificateMatch"/> opt-in); with neither set, the
/// server certificate is **rejected by default** (fail-closed). BouncyCastle types never appear
/// on the public surface (same as the ADR 0007 hiding pattern).
/// </remarks>
public sealed class RudpTlsOptions
{
    /// <summary>Default DTLS receive reassembly cap (4MB) — matches the pipeline's default frame limit.</summary>
    public const int DefaultMaxReassembledMessageLength = 4 * 1024 * 1024;

    private int _maxReassembledMessageLength = DefaultMaxReassembledMessageLength;

    private string? _targetHost;

    /// <summary>Default handshake timeout (ms).</summary>
    public const int DefaultHandshakeTimeoutMs = 15_000;

    /// <summary>Default cap on records queued for decryption — see <see cref="MaxPendingRecords"/>.</summary>
    public const int DefaultMaxPendingRecords = 256;

    /// <summary>Default byte cap on records queued for decryption — see <see cref="MaxPendingBytes"/>.</summary>
    public const int DefaultMaxPendingBytes = 1_048_576;

    /// <summary>
    /// Server certificate (<see cref="X509Certificate2"/> — must include the private key).
    /// **Used only by the listener**. RSA-2048+ or ECDSA P-256 signing keys are recommended
    /// (suites are ECDHE + AES-GCM). Connections that fail the handshake, or that arrive when
    /// the concurrent-accept cap is exceeded, are torn down immediately and accepting continues
    /// (slot reclaim included).
    /// </summary>
    /// <remarks>Must hold the private key, hence the <see cref="X509Certificate2"/> type — unlike TCP's <c>X509Certificate</c>.</remarks>
    public X509Certificate2? ServerCertificate { get; set; }

    /// <summary>
    /// The host name the client validates against — case-insensitive match against the
    /// certificate's SAN (dNSName) and CN. Ignored when <see cref="RemoteCertificateValidation"/>
    /// is set. Use e.g. when connecting by IP while the certificate was issued for a host name.
    /// **Client side only.** Accepting name-match alone requires the
    /// <see cref="AllowNameOnlyCertificateMatch"/> opt-in (rejected by default).
    /// </summary>
    /// <exception cref="ArgumentException">The value is an empty string.</exception>
    public string? TargetHost
    {
        get => _targetHost;
        set
        {
            if (value is not null && value.Length == 0)
            {
                throw new ArgumentException("The target host name cannot be an empty string.", nameof(value));
            }

            _targetHost = value;
        }
    }

    /// <summary>
    /// Whether to accept the server certificate on <see cref="TargetHost"/> name match (SAN/CN)
    /// alone — default <c>false</c> (rejected by default). Name-match validation compares only
    /// the name, with no trust-chain check, so it cannot stop a man-in-the-middle presenting a
    /// self-signed certificate issued with the same name (rejected by default since 2.7.0 —
    /// keeps the vault's fail-closed philosophy). Even when opted in, validity-period
    /// (NotBefore/NotAfter) checks are enforced. In production, prefer
    /// <see cref="RemoteCertificateValidation"/> (pinning).
    /// </summary>
    public bool AllowNameOnlyCertificateMatch { get; set; }

    /// <summary>
    /// Server certificate validation callback (**client only**) — game-dedicated servers often
    /// lack a public CA and domain, so pinning via
    /// <see cref="RudpTlsOptions.GetSha256Fingerprint"/> comparison is the standard path.
    /// When unset, falls back to the <see cref="TargetHost"/> path (opt-in required); with
    /// neither, the certificate is rejected by default.
    /// </summary>
    public RudpRemoteCertificateValidation? RemoteCertificateValidation { get; set; }

    /// <summary>
    /// DTLS handshake timeout (ms). Defense against slowloris clients that open a connection
    /// but never finish the handshake — if it does not complete in time, the connection is
    /// dropped (server: channel disposal + slot reclaim; client: definitive connect failure).
    /// Default <see cref="DefaultHandshakeTimeoutMs"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int HandshakeTimeout
    {
        get => _handshakeTimeoutMs;
        set
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            _handshakeTimeoutMs = value;
        }
    }

    /// <summary>
    /// Cap on received records queued for decryption (received but not yet decrypted). A peer
    /// that sends faster than the decrypt pump runs would otherwise grow memory without bound;
    /// exceeding this cap (or <see cref="MaxPendingBytes"/>) fails closed — the connection is
    /// dropped with <c>DisconnectReason.FlowControl</c> instead of buffering further.
    /// Default <see cref="DefaultMaxPendingRecords"/>. The cap applies from the handshake on, so
    /// keep it comfortably above the handshake's record burst.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int MaxPendingRecords
    {
        get => _maxPendingRecords;
        set
        {
            if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _maxPendingRecords = value;
        }
    }

    /// <summary>
    /// Byte cap on received records queued for decryption — the byte counterpart of
    /// <see cref="MaxPendingRecords"/>; exceeding either cap fails closed with
    /// <c>DisconnectReason.FlowControl</c>. Default <see cref="DefaultMaxPendingBytes"/> (1MB).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int MaxPendingBytes
    {
        get => _maxPendingBytes;
        set
        {
            if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            _maxPendingBytes = value;
        }
    }

    /// <summary>SHA-256 fingerprint for pinning comparisons and display (hex, colon-separated). The argument is the certificate DER bytes.</summary>
    public static string GetSha256Fingerprint(byte[] certificateDer)
    {
        if (certificateDer is null) throw new ArgumentNullException(nameof(certificateDer));
        using SHA256 sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(certificateDer);
        return string.Join(':', Array.ConvertAll(hash, static b => b.ToString("x2")));
    }

    private int _handshakeTimeoutMs = DefaultHandshakeTimeoutMs;
    private int _maxPendingRecords = DefaultMaxPendingRecords;
    private int _maxPendingBytes = DefaultMaxPendingBytes;

    /// <summary>
    /// Maximum size of a DTLS message reassembled from chunked records. Records are decrypted before
    /// the pipeline sees them, so this is the receive-memory ceiling for the TLS path — keep it at or
    /// near <c>MessageQueueOptions.MaxFrameLength</c> so a peer cannot buffer more than one maximal
    /// frame before the frame check rejects it. Default 4MB.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive or exceeds 64MB.</exception>
    public int MaxReassembledMessageLength
    {
        get => _maxReassembledMessageLength;
        set
        {
            if (value <= 0 || value > 64 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(value));
            _maxReassembledMessageLength = value;
        }
    }
}
