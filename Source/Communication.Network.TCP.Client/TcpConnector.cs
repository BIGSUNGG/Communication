using System;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Communication.Shared.Observability;

namespace Communication.Network.TCP;

/// <summary>
/// TCP client connection. Opens the connection only; the app creates the session.
/// On success, exposes <see cref="Channel"/>.
/// With <c>TcpTransportOptions.Tls</c> set, completes the TLS handshake after connecting
/// before exposing the channel.
/// </summary>
/// <remarks>
/// <b>At most one <see cref="ConnectAsync"/> at a time per connector instance</b> (single
/// flight) — concurrent calls are not protected. A reconnection loop should await each
/// attempt sequentially or create a fresh instance.
/// </remarks>
public sealed class TcpConnector
{
    /// <summary>The channel, available after a successful connect. <c>null</c> on failure.</summary>
    public IByteChannel? Channel { get; private set; }

    /// <summary>
    /// Test seam: the timeout task armed by the last connect attempt. A completed connect leaves it
    /// canceled (COM-PERF-001).
    /// </summary>
    internal Task? LastConnectTimeoutTask { get; private set; }

    /// <returns>Whether the connection succeeded. Cancellation throws <see cref="OperationCanceledException"/>.</returns>
    /// <remarks>
    /// With <paramref name="options"/> <c>null</c>, a fresh <see cref="TcpTransportOptions"/> is used —
    /// so the safe defaults (keep-alive on, <see cref="TcpTransportOptions.MaxConnections"/> cap)
    /// apply to the plain overload too.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="host"/> is <c>null</c>.</exception>
    public async Task<bool> ConnectAsync(string host, int port, TcpTransportOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (host is null) throw new ArgumentNullException(nameof(host));

        CommunicationMetrics.RecordConnectAttempt(CommunicationMetrics.TransportTcp);

        TcpTransportOptions effective = options ?? new TcpTransportOptions();

        // If a previous attempt's channel were left in place, a failed retry would still
        // expose a stale (already disposed) channel — cleared at attempt start to honor the
        // documented contract ("null on failure").
        Channel = null;

        TcpClient client = new();
        try
        {
            // netstandard2.1 TcpClient.ConnectAsync has no cancellation support — on cancel,
            // dispose the client to sever it.
            using CancellationTokenRegistration registration = cancellationToken.Register(() =>
            {
                try
                {
                    client.Dispose();
                }
                catch
                {
                }
            });

            Task connectTask = client.ConnectAsync(host, port);

            // Against a half-open host (silent path), OS SYN retries can stretch to tens of
            // seconds — if the timeout fires first, definitively fail the connect (false) and
            // only observe the in-flight connect's eventual exception (avoiding an unobserved
            // exception). User cancellation never reaches here: the registration above
            // disposes the client, failing connectTask immediately.
            if (effective.ConnectTimeout is { } connectTimeoutMs)
            {
                using CancellationTokenSource connectTimeout = new(connectTimeoutMs);
                Task timeoutTask = Task.Delay(Timeout.Infinite, connectTimeout.Token);
                LastConnectTimeoutTask = timeoutTask; // test seam
                try
                {
                    if (await Task.WhenAny(connectTask, timeoutTask).ConfigureAwait(false) == timeoutTask)
                    {
                        client.Dispose();
                        _ = connectTask.ContinueWith(static t => { _ = t.Exception; }, TaskScheduler.Default);
                        return false;
                    }
                }
                finally
                {
                    connectTimeout.Cancel(); // a completed connect must not leave the timer armed
                }
            }

            await connectTask.ConfigureAwait(false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception)
        {
            client.Dispose();
            return false;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            client.Dispose();
            throw new OperationCanceledException(cancellationToken);
        }

        StreamByteChannel channel;
        if (effective.Tls is { } tls)
        {
            // TLS handshake — failures (certificate rejection, protocol violation, timeout)
            // definitively fail the connect (false). Stream creation (GetStream / SslStream
            // ctor) is inside the try — thrown outside, it would leak the client and blast
            // the exception at the caller.
            SslStream? ssl = null;
            bool serverCertificateRejected = false;
            RemoteCertificateValidationCallback? serverCertificateValidation = tls.RemoteCertificateValidation;
            if (serverCertificateValidation is not null)
            {
                // The app's callback decides, and the flag it sets gives the rejection its own reason
                // tag/long instead of the generic tls_handshake failure.
                RemoteCertificateValidationCallback userValidation = serverCertificateValidation;
                serverCertificateValidation = (sender, peerCertificate, chain, errors) =>
                {
                    bool accepted = userValidation(sender, peerCertificate, chain, errors);
                    if (!accepted)
                    {
                        serverCertificateRejected = true;
                        Trace.TraceWarning(
                            "TLS server certificate rejected by the configured validation (thumbprint " +
                            TlsCertificateHealth.DescribeThumbprint(peerCertificate) + ", policy errors " + errors +
                            ") — the server's subject is not logged (privacy).");
                    }

                    return accepted;
                };
            }

            try
            {
                ssl = await TlsHandshake.AuthenticateAsync(
                    client.Client,
                    serverCertificateValidation,
                    tls.MinimumTlsVersion,
                    (stream, protocols) => stream.AuthenticateAsClientAsync(
                        tls.TargetHost ?? host,
                        clientCertificates: tls.ClientCertificates,
                        enabledSslProtocols: protocols,
                        checkCertificateRevocation: tls.CheckCertificateRevocation),
                    tls.HandshakeTimeout,
                    () => serverCertificateRejected ? "server_certificate" : "tls_handshake").ConfigureAwait(false);

                WarnForClientCertificates(tls);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                // The cancellation registration disposed the client, failing the handshake — report as cancellation.
                client.Dispose();
                throw new OperationCanceledException(cancellationToken);
            }
            catch (Exception)
            {
                try
                {
                    ssl?.Dispose();
                }
                catch
                {
                    // A close failure must not block cleanup.
                }

                client.Dispose();
                return false;
            }

            channel = new StreamByteChannel(ssl!, client.Client);
        }
        else
        {
            // GetStream failure (a visibly dead socket on Mono-family runtimes) also
            // definitively fails the connect (false) — no thrown exception, no leaked client
            // (same contract as the TLS path).
            try
            {
                channel = new StreamByteChannel(client);
            }
            catch (Exception)
            {
                client.Dispose();
                return false;
            }
        }

        // Socket options apply to the raw socket (shared beneath the TLS stream). If the
        // apply loses a race with a disconnect right after establishment, definitively fail
        // the connect (false) — no thrown exception, no leaked resources.
        try
        {
            channel.Socket.NoDelay = effective.NoDelay;
            KeepAliveApplicator.Apply(channel.Socket, effective.KeepAlive);
        }
        catch (Exception)
        {
            channel.Dispose();
            return false;
        }

        Channel = channel;
        return true;
    }

    /// <summary>Advisory expiry check for every configured client certificate (opt-in window; never fails the connect).</summary>
    private static void WarnForClientCertificates(TcpTlsOptions tls)
    {
        X509CertificateCollection? certificates = tls.ClientCertificates;
        if (certificates is null)
        {
            return;
        }

        foreach (X509Certificate certificate in certificates)
        {
            TlsCertificateHealth.WarnIfExpiring(certificate, tls, isServerCertificate: false);
        }
    }
}
