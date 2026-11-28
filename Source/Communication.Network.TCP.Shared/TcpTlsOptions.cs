using System;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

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

    private static readonly SslProtocols DefaultProtocolSet =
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
    /// every peer supports it. A value the runtime does not support surfaces as a handshake failure —
    /// the library never silently downgrades.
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
/// Shared path for waiting on the handshake timeout (internal to the server and client connector).
/// The netstandard2.1 <see cref="SslStream"/> auth API takes no cancellation token, so the
/// timeout is enforced with a time race.
/// </summary>
internal static class TlsHandshake
{
    /// <summary>
    /// Waits for the handshake within the timeout. On timeout, disposes the stream to abort
    /// the in-flight handshake and returns <c>false</c> (the abort faults the handshake task,
    /// so its exception is observed here too). If the handshake itself fails, the exception
    /// propagates to the caller as-is.
    /// </summary>
    /// <summary>
    /// Test seam: the timeout task armed by the last call. A finished race must leave it canceled —
    /// otherwise the timer stays armed for the full timeout (COM-PERF-001).
    /// </summary>
    internal static Task? LastTimeoutTask;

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
