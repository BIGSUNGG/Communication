using System;
using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;

namespace Communication.Network.TCP;

/// <summary>
/// Raised (through <see cref="TcpTlsOptions.CertificateExpiringSoon"/>) when a local certificate
/// used by the TCP TLS transport is inside the configured
/// <see cref="TcpTlsOptions.CertificateExpiryWarningWindow"/>. Carries no subject or personal data —
/// the thumbprint is the identity to match against the certificate the application already holds.
/// </summary>
public readonly struct TcpCertificateExpiryWarning
{
    internal TcpCertificateExpiryWarning(string thumbprint, DateTime notAfter, TimeSpan remaining, bool isServerCertificate)
    {
        Thumbprint = thumbprint;
        NotAfter = notAfter;
        Remaining = remaining;
        IsServerCertificate = isServerCertificate;
    }

    /// <summary>SHA-1 thumbprint of the local certificate (hex, upper case) — the value the app compares against.</summary>
    public string Thumbprint { get; }

    /// <summary>Expiry instant (local time) of the certificate.</summary>
    public DateTime NotAfter { get; }

    /// <summary>Time left until <see cref="NotAfter"/>; negative once expired.</summary>
    public TimeSpan Remaining { get; }

    /// <summary><c>true</c> for the listener's server certificate, <c>false</c> for a client certificate.</summary>
    public bool IsServerCertificate { get; }
}

/// <summary>
/// Certificate health helpers shared by the listener and the connector. The expiry check is
/// advisory only — it never decides the handshake (the platform or the app's validation callback
/// does), so a failure inside the app hook cannot break a connection.
/// </summary>
internal static class TlsCertificateHealth
{
    /// <summary>
    /// Invokes <see cref="TcpTlsOptions.CertificateExpiringSoon"/> when the certificate is inside the
    /// configured window. A disabled window, a non-<see cref="X509Certificate2"/> certificate, or a
    /// hook that throws is a no-op (with a trace for the hook failure).
    /// </summary>
    public static void WarnIfExpiring(X509Certificate? certificate, TcpTlsOptions tls, bool isServerCertificate)
    {
        try
        {
            if (tls.CertificateExpiryWarningWindow is not { } window || certificate is not X509Certificate2 certificate2)
            {
                return;
            }

            TimeSpan remaining = certificate2.NotAfter - DateTime.Now;
            if (remaining > window)
            {
                return;
            }

            Action<TcpCertificateExpiryWarning>? hook = tls.CertificateExpiringSoon;
            if (hook is null)
            {
                return;
            }

            hook(new TcpCertificateExpiryWarning(
                DescribeThumbprint(certificate2), certificate2.NotAfter, remaining, isServerCertificate));
        }
        catch (Exception e)
        {
            // The hook (or a certificate read) must never fail a completed handshake.
            Trace.TraceWarning($"TCP TLS: the certificate expiry warning hook threw and was ignored — {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>Thumbprint for a log line, or <c>unknown</c> — never the subject (which can carry identities).</summary>
    public static string DescribeThumbprint(X509Certificate? certificate)
    {
        try
        {
            return certificate is X509Certificate2 certificate2 && !string.IsNullOrEmpty(certificate2.Thumbprint)
                ? certificate2.Thumbprint!
                : "unknown";
        }
        catch
        {
            return "unknown";
        }
    }
}
