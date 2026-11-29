using System;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Observability;

namespace Communication.Network.TCP;

/// <summary>
/// TLS (<see cref="SslStream"/>) options for the TCP transport. Set on <see cref="TcpTransportOptions.Tls"/>
/// to complete a TLS handshake after the connection is established, before any framed traffic.
/// The default (<c>null</c>) is plaintext — unchanged behavior. The server (listener) enables
/// TLS when <see cref="ServerCertificate"/> is set; the client (connector) when the options
/// object itself is set.
/// </summary>
public sealed class TcpTlsOptions
{
    private string? _targetHost;

    /// <summary>Default handshake timeout (ms).</summary>
    public const int DefaultHandshakeTimeoutMs = 15_000;

    /// <summary>
    /// Default minimum TLS protocol version — TLS 1.2: TLS 1.0/1.1 (and older) are refused, and the
    /// default protocol set never goes below this floor.
    /// </summary>
    public const SslProtocols DefaultMinimumTlsVersion = SslProtocols.Tls12;

    // netstandard2.1 has no SslProtocols.Tls13 member, and a runtime whose enum lacks it may reject
    // the flag — so TLS 1.3 joins the default set only where the running runtime defines it.
    private const int Tls13Flag = 0x3000;

    /// <summary>
    /// The default allowed-protocol set (COM-SEC-001). Also the marker that the caller left this
    /// property alone: only that set auto-downgrades when the platform rejects TLS 1.3.
    /// </summary>
    internal static readonly SslProtocols DefaultProtocolSet =
        Enum.IsDefined(typeof(SslProtocols), Tls13Flag)
            ? DefaultMinimumTlsVersion | (SslProtocols)Tls13Flag
            : DefaultMinimumTlsVersion;

    /// <summary>
    /// Server certificate. **Used only by the listener** — when set, every accepted connection
    /// completes the handshake first and is then delivered via <c>Accepted</c>. Connections
    /// that fail the handshake, or that arrive when the concurrent-accept cap is exceeded,
    /// close immediately; accepting continues. Not used for client connections.
    /// </summary>
    public X509Certificate? ServerCertificate { get; set; }

    /// <summary>
    /// Whether the handshake also checks certificate revocation (CRL/OCSP). **Default
    /// <c>false</c> — revocation checking is skipped, so a revoked certificate is still
    /// accepted.** Prefer pinning (<see cref="RemoteCertificateValidation"/>, or a pinned
    /// fingerprint) over relying on revocation; enable this only when your PKI publishes
    /// reachable CRL/OCSP endpoints (an unreachable endpoint fails the handshake).
    /// Applies to both sides.
    /// </summary>
    public bool CheckCertificateRevocation { get; set; }

    /// <summary>
    /// TLS protocol set requested for the handshake. Default: TLS 1.2 + TLS 1.3 (TLS 1.3 is omitted
    /// on a runtime that does not know it, e.g. the .NET Standard 2.1 enum) — TLS 1.0/1.1 and SSL 3.0
    /// are refused, so a downgrade attack cannot negotiate them. The value is passed to the platform
    /// as the handshake's *allowed set*, not as a lower bound (<see cref="SslProtocols"/> is a set):
    /// the name is historical and kept for compatibility. <c>SslProtocols.Tls12</c> alone pins TLS 1.2
    /// and refuses 1.3, <c>SslProtocols.Tls13</c> alone pins TLS 1.3 — pin a single version only when
    /// every peer supports it. A value the runtime does not support surfaces as a handshake failure.
    /// <para>
    /// The default set auto-downgrades: the runtime can know the TLS 1.3 flag while the OS TLS
    /// provider (e.g. Schannel) does not support it, and then the flag fails every handshake. Such a
    /// failure is retried once with TLS 1.2 on the same connection (one warning trace), and after that
    /// success every later connection starts at TLS 1.2. A pinned set is never downgraded — pinning
    /// <c>Tls13</c> keeps failing, as documented.
    /// </para>
    /// </summary>
    public SslProtocols MinimumTlsVersion { get; set; } = DefaultProtocolSet;

    /// <summary>
    /// The host name the client validates against (SNI / name-match validation). With
    /// <c>null</c> (default), the <c>host</c> argument passed to <c>TcpConnector.ConnectAsync</c>
    /// is used as-is. Set it e.g. when connecting by IP while the certificate was issued for a
    /// host name. **Client side only.**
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
    /// Server certificate validation callback (**client only**). With <c>null</c>, the OS
    /// default validation (trust chain + name match) applies — self-signed certificates are
    /// rejected by the default validation. Use for custom policies, e.g. accepting self-signed
    /// certificates in development. <b>In production, an always-pass callback (<c>=&gt; true</c>)
    /// opens the door to man-in-the-middle attacks and is forbidden</b> — if needed, verify
    /// the certificate fingerprint or trust chain precisely.
    /// </summary>
    public RemoteCertificateValidationCallback? RemoteCertificateValidation { get; set; }

    /// <summary>
    /// Client certificates presented to the server during the handshake (**client side only**).
    /// <c>null</c> (default) presents none — the existing behavior. With
    /// <see cref="RequireClientCertificate"/> set on the server, the collection must contain the
    /// client's certificate (with its private key). Replace the collection (or its contents) before
    /// the next <c>TcpConnector.ConnectAsync</c> to rotate the client certificate — a connection in
    /// progress keeps the certificate it handshook with.
    /// </summary>
    public X509CertificateCollection? ClientCertificates
    {
        get => _clientCertificates;
        set => _clientCertificates = value;
    }

    /// <summary>
    /// Requests a client certificate during the server handshake (mutual TLS). **Server side only**, default
    /// <c>false</c> — the existing behavior, where no client certificate is requested. When <c>true</c>, a
    /// client that presents no certificate fails the handshake (fail-closed); the presented certificate is
    /// validated by <see cref="ClientCertificateValidation"/> when set, otherwise by the platform trust store
    /// and chain rules (including validity period). Ignored by the client and the connector.
    /// </summary>
    public bool RequireClientCertificate { get; set; }

    /// <summary>
    /// Validation callback for the client certificate (**server side only**, used when
    /// <see cref="RequireClientCertificate"/> is set). <c>null</c> (default) keeps the platform
    /// validation: the trust store, the chain to a trusted root, and the validity period — a
    /// self-signed client certificate is rejected unless it is trusted. Supply a callback for a
    /// private CA (build an <see cref="System.Security.Cryptography.X509Certificates.X509Chain"/> with
    /// <c>CustomRootTrust</c>) or for certificate pinning. Returning <c>false</c> fails the handshake
    /// and is counted as <c>connect.rejected</c>/<c>handshakes.failed</c> with reason
    /// <c>client_certificate</c>. **Never return <c>true</c> unconditionally in production.**
    /// </summary>
    public RemoteCertificateValidationCallback? ClientCertificateValidation { get; set; }

    /// <summary>
    /// How long before a local certificate's expiry the transport starts reporting it through
    /// <see cref="CertificateExpiringSoon"/>. <c>null</c> (default) disables the check — no new behavior
    /// unless opted in. The check runs after each successful handshake (listener: its server
    /// certificate; client: each entry of <see cref="ClientCertificates"/>) and immediately when the
    /// listener's certificate is rotated; it is advisory and never fails the connection.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public TimeSpan? CertificateExpiryWarningWindow
    {
        get => _certificateExpiryWarningWindow;
        set
        {
            if (value is { } window && window <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value), value, "The expiry warning window must be positive; use null to disable the check.");
            }

            _certificateExpiryWarningWindow = value;
        }
    }

    /// <summary>
    /// Receives a <see cref="TcpCertificateExpiryWarning"/> when a local certificate is inside
    /// <see cref="CertificateExpiryWarningWindow"/>. Called on the handshake/rotation path — keep it fast
    /// and non-throwing (an exception is logged and ignored, so it cannot fail a connection). The warning
    /// carries the thumbprint and expiry only, never the subject.
    /// </summary>
    public Action<TcpCertificateExpiryWarning>? CertificateExpiringSoon { get; set; }

    private X509CertificateCollection? _clientCertificates;
    private TimeSpan? _certificateExpiryWarningWindow;

    /// <summary>
    /// TLS handshake timeout (ms). Defense against slowloris clients that open a connection
    /// but never finish the handshake — if it does not complete in time, the connection is
    /// dropped (server: close + slot reclaim; client: connection definitively fails).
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

    private int _handshakeTimeoutMs = DefaultHandshakeTimeoutMs;
}

/// <summary>
/// Shared path for the TLS handshake on both sides (internal to the server and the client
/// connector): the timeout race, and the one-shot TLS 1.2 retry when the platform rejects TLS 1.3.
/// The netstandard2.1 <see cref="SslStream"/> auth API takes no cancellation token, so the
/// timeout is enforced with a time race.
/// </summary>
internal static class TlsHandshake
{
    private static int _tls13Rejected;

    /// <summary>Test seam: the timeout task armed by the last call — a finished race must leave it canceled (COM-PERF-001).</summary>
    internal static Task? LastTimeoutTask;

    /// <summary>
    /// Test seam: <c>true</c> once the platform rejected TLS 1.3 and a TLS 1.2 retry succeeded —
    /// later connections then start at TLS 1.2 (COM-SEC-001).
    /// </summary>
    internal static bool Tls13RejectedByPlatform => Volatile.Read(ref _tls13Rejected) != 0;

    /// <summary>Test seam: the protocol set of the last handshake attempt.</summary>
    internal static SslProtocols LastAttemptProtocols { get; private set; }

    /// <summary>Test seam: how many handshake attempts the last call made (1, or 2 after a downgrade).</summary>
    internal static int LastAttemptCount { get; private set; }

    /// <summary>Test seam: throws in place of the handshake, i.e. fails the attempt as a platform rejection.</summary>
    internal static Action? InjectHandshakeFault { get; set; }

    /// <summary>Test seam: forgets the process-wide downgrade so tests do not leak into each other.</summary>
    internal static void ResetDowngradeForTests()
    {
        Volatile.Write(ref _tls13Rejected, 0);
        LastAttemptCount = 0;
        LastAttemptProtocols = default;
        InjectHandshakeFault = null;
    }

    /// <summary>
    /// Runs the handshake on a newly opened <see cref="SslStream"/>, retrying once at TLS 1.2 when
    /// the default set's TLS 1.3 flag is rejected by the platform. Called by both sides so the
    /// client and the server get the same behavior. Records the attempt
    /// (<c>communication.handshake.duration</c>, <c>communication.handshakes.failed</c>) — a thin
    /// shell around <see cref="AuthenticateCoreAsync"/> so the retry logic stays untouched.
    /// </summary>
    /// <param name="socket">The connected socket. A fresh stream is opened over it for each attempt —
    /// the failed attempt's stream stays open, so the retry reuses the same connection.</param>
    /// <param name="validation">Client certificate validation callback (<c>null</c> = platform default).</param>
    /// <param name="configuredProtocols">The options' allowed-protocol set.</param>
    /// <param name="startHandshake">Starts the side's platform authentication on the stream.</param>
    /// <param name="timeoutMs">Handshake timeout.</param>
    /// <param name="failureReason">Reason tag for a failed attempt that is not a timeout (e.g. a certificate
    /// rejection) — <c>null</c> reports <c>tls_handshake</c>.</param>
    /// <returns>The authenticated stream — the caller owns it.</returns>
    internal static async Task<SslStream> AuthenticateAsync(
        Socket socket,
        RemoteCertificateValidationCallback? validation,
        SslProtocols configuredProtocols,
        Func<SslStream, SslProtocols, Task> startHandshake,
        int timeoutMs,
        Func<string>? failureReason = null)
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        try
        {
            SslStream ssl = await AuthenticateCoreAsync(socket, validation, configuredProtocols, startHandshake, timeoutMs).ConfigureAwait(false);
            CommunicationMetrics.RecordHandshakeDuration(
                CommunicationMetrics.ElapsedMilliseconds(startTimestamp), CommunicationMetrics.TransportTcp);
            return ssl;
        }
        catch (Exception e)
        {
            string reason = e is TimeoutException
                ? "timeout"
                : failureReason?.Invoke() ?? "tls_handshake";
            CommunicationMetrics.RecordHandshakeFailed(reason, CommunicationMetrics.TransportTcp);
            CommunicationMetrics.RecordHandshakeDuration(
                CommunicationMetrics.ElapsedMilliseconds(startTimestamp), CommunicationMetrics.TransportTcp);
            throw;
        }
    }

    private static async Task<SslStream> AuthenticateCoreAsync(
        Socket socket,
        RemoteCertificateValidationCallback? validation,
        SslProtocols configuredProtocols,
        Func<SslStream, SslProtocols, Task> startHandshake,
        int timeoutMs)
    {
        // Only the library default auto-downgrades: a set the caller pinned (e.g. Tls13 alone) must
        // fail as documented rather than be lowered behind its back.
        bool downgradeAllowed = configuredProtocols == TcpTlsOptions.DefaultProtocolSet;
        SslProtocols protocols = downgradeAllowed && Tls13RejectedByPlatform
            ? TcpTlsOptions.DefaultMinimumTlsVersion
            : configuredProtocols;

        bool downgraded = false;
        LastAttemptCount = 0;
        while (true)
        {
            LastAttemptCount++;
            LastAttemptProtocols = protocols;
            AttemptStream? inner = null;
            SslStream? ssl = null;
            try
            {
                inner = new AttemptStream(socket);
                ssl = new SslStream(inner, leaveInnerStreamOpen: true, validation);
                InjectHandshakeFault?.Invoke(); // test seam — fails the attempt like a platform rejection
                Task handshake = startHandshake(ssl, protocols);
                if (!await AwaitAsync(ssl, handshake, timeoutMs).ConfigureAwait(false))
                {
                    throw new TimeoutException($"The TLS handshake did not complete within {timeoutMs}ms.");
                }

                if (downgraded)
                {
                    Volatile.Write(ref _tls13Rejected, 1);
                }

                return ssl;
            }
            catch (Exception e) when (
                downgradeAllowed
                && protocols != TcpTlsOptions.DefaultMinimumTlsVersion
                && inner is { Exchanged: false } // the platform refused before touching the peer — a peer that
                                                  // already sent bytes (e.g. plaintext) must not be retried
                && IsPlatformRejection(e))
            {
                // Retry the same connection once at TLS 1.2 — the floor stays 1.2, so this is not a
                // security downgrade. Disposing with leaveInnerStreamOpen keeps the socket for the
                // retry; any handshake bytes already consumed make it fail, which propagates as-is.
                // shortcut: no second retry and no per-protocol probing — an OS that cannot do 1.2
                // fails every connection, upgrade if mixed-version environments need more.
                DisposeQuietly(ssl);
                Trace.TraceWarning(
                    "The platform's TLS provider does not support TLS 1.3 — retrying the handshake with TLS 1.2; connections will use TLS 1.2 from now on.");
                protocols = TcpTlsOptions.DefaultMinimumTlsVersion;
                downgraded = true;
            }
            catch
            {
                DisposeQuietly(ssl);
                throw;
            }
        }
    }

    // The platform rejects a protocol it does not implement this way. A timeout is a
    // TimeoutException, so it never reaches the retry.
    private static bool IsPlatformRejection(Exception e) =>
        e is PlatformNotSupportedException
            or NotSupportedException
            or AuthenticationException;

    private static void DisposeQuietly(SslStream? ssl)
    {
        try
        {
            ssl?.Dispose();
        }
        catch
        {
            // A close failure must not mask the handshake exception.
        }
    }

    /// <summary>
    /// The connection's stream for one attempt, recording whether the handshake exchanged bytes at all. A
    /// platform that rejects the configured protocol set fails before its first read or write; a peer that
    /// spoke the wrong protocol (plaintext on a TLS port) has been read by then. Only the former is retried —
    /// a stream that already lost bytes cannot be replayed, so retrying it would only sit until the timeout
    /// and hold the connection slot.
    /// <para>
    /// This derives from <see cref="NetworkStream"/> on purpose: with a plain <see cref="Stream"/> wrapper,
    /// SslStream buffered application writes instead of sending them (caught by the TLS echo roundtrip), so
    /// the stream SslStream wraps has to stay a NetworkStream. The socket is not owned — the caller closes it.
    /// </para>
    /// </summary>
    private sealed class AttemptStream : NetworkStream
    {
        internal AttemptStream(Socket socket)
            : base(socket, ownsSocket: false)
        {
        }

        /// <summary>Whether the handshake read or wrote anything on this attempt.</summary>
        internal bool Exchanged { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);
            Exchanged |= read > 0;
            return read;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Exchanged |= count > 0; // before the write: a partially written handshake is still a peer exchange
            base.Write(buffer, offset, count);
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            int read = await base.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            Exchanged |= read > 0;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Exchanged |= read > 0;
            return read;
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Exchanged |= count > 0;
            await base.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Exchanged |= buffer.Length > 0;
            await base.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits for the handshake within the timeout. On timeout, disposes the stream to abort
    /// the in-flight handshake and returns <c>false</c> (the abort faults the handshake task,
    /// so its exception is observed here too). If the handshake itself fails, the exception
    /// propagates to the caller as-is.
    /// </summary>
    public static async Task<bool> AwaitAsync(SslStream ssl, Task handshake, int timeoutMs)
    {
        // A cancellable delay (not a fixed duration): the timer is released as soon as the race is
        // decided, so a successful handshake never keeps a 15 s timer alive.
        using CancellationTokenSource timeoutCancellation = new(timeoutMs);
        Task timeout = Task.Delay(Timeout.Infinite, timeoutCancellation.Token);
        LastTimeoutTask = timeout; // test seam
        try
        {
            if (await Task.WhenAny(handshake, timeout).ConfigureAwait(false) == timeout)
            {
                try
                {
                    ssl.Dispose(); // disposal immediately fails the in-flight handshake.
                }
                catch
                {
                    // A disposal failure must not block the timeout path.
                }

                // Observe the aborted handshake task's exception — prevents an unobserved exception.
                _ = handshake.ContinueWith(static t => { _ = t.Exception; }, TaskScheduler.Default);
                return false;
            }

            await handshake.ConfigureAwait(false); // propagate the failure exception
            return true;
        }
        finally
        {
            timeoutCancellation.Cancel();
        }
    }
}
