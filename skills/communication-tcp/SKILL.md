---
name: communication-tcp
description: TCP stack manual for DS_Communication (Communication.Network.TCP.* packages) — TcpConnector, TcpListener, TcpSession, StreamByteChannel, TcpTransportOptions (NoDelay, keep-alive, MaxConnections, ConnectTimeout), TcpTlsOptions (SslStream), connection lifecycle, error and disconnect semantics, and complete client/server examples. Use when writing .NET/Unity TCP client or server code against this library, configuring TCP transport or TLS options, or diagnosing TCP connect failures and disconnects.
---

# DS_Communication — TCP Stack

Complete manual for the TCP transport. Written for an agent consuming this library from another project. Common concepts (sessions, pipeline, converter/handler, framing, tuning, disconnect reasons) live in the sibling skill `communication-shared` — read it first if those are unfamiliar.

## Overview

Three packages make up the TCP stack (all `netstandard2.1`, no external dependencies):

| Package | Provides |
| --- | --- |
| `Communication.Network.TCP.Shared` | `TcpSession`, `StreamByteChannel`, `TcpTransportOptions`, `TcpTlsOptions`, `SocketKeepAliveOptions` (namespace `Communication.Network.TCP`) |
| `Communication.Network.TCP.Server` | `TcpListener` accept loop |
| `Communication.Network.TCP.Client` | `TcpConnector` |

Wire format: 4-byte little-endian length prefix + payload (framing handled by the pipeline — see `communication-shared`).

## Quick Start

### Client

```csharp
using Communication.Network.TCP;
using Communication.Shared.Sessions;

var connector = new TcpConnector();
if (!await connector.ConnectAsync("127.0.0.1", 7777))
    return;                                        // false = connect failed (not an exception)

var session = new TcpSession(connector.Channel!, converter, s => new ChatHandler(s));
session.Disconnected += (_, e) => Console.WriteLine($"disconnected: {e.Reason}");
await session.SendAsync(new ChatMessage { Text = "hello" });
```

### Server

```csharp
using System.Net;
using Communication.Network.TCP;

var listener = new TcpListener(IPAddress.Any, 7777);
listener.Accepted += channel =>
{
    // the app owns session creation — do it right here in the callback
    var s = new TcpSession(channel, converter, sess => new ChatHandler(sess));
    s.Disconnected += (_, e) => Console.WriteLine($"peer left: {e.Reason}");
};
listener.Start();
// later: listener.Stop()  (Dispose() == Stop())
```

### Converter and handler wiring (used by all examples)

The examples assume these app-provided pieces (full contracts in `communication-shared`):

```csharp
using System.Buffers;
using Communication.Shared.Messages;
using Communication.Shared.Sessions;

public sealed class ChatMessage { public string Text { get; set; } = ""; }

public sealed class DemoConverter : IMessageConverter
{
    public void Serialize(object message, IBufferWriter<byte> writer) { /* write wire format */ }
    public object Deserialize(ReadOnlySpan<byte> data) => /* parse wire format */ null!;
}

public sealed class ChatHandler : MessageHandler
{
    public ChatHandler(ISession session) : base(session)
    {
        Register<ChatMessage>(m => Console.WriteLine($"recv: {m.Text}"));
    }
}
```

### Full client with reconnect

```csharp
async Task RunClientAsync(CancellationToken ct)
{
    while (!ct.IsCancellationRequested)
    {
        var connector = new TcpConnector();                       // fresh instance per attempt
        if (!await connector.ConnectAsync(host, port, options, ct))
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);        // backoff
            continue;
        }

        var session = new TcpSession(connector.Channel!, converter, s => new ChatHandler(s));
        var tcs = new TaskCompletionSource<DisconnectReason>();
        session.Disconnected += (_, e) => tcs.TrySetResult(e.Reason);

        await RunChatLoopAsync(session, ct);                      // includes app ping timer

        var reason = await tcs.Task;
        session.Dispose();
        if (reason == DisconnectReason.Local) break;              // intentional exit — don't reconnect
        await Task.Delay(TimeSpan.FromSeconds(2), ct);
    }
}
```

## Connecting — `TcpConnector`

| Member | Contract |
| --- | --- |
| `ConnectAsync(string host, int port, TcpTransportOptions? options = null, CancellationToken cancellationToken = default)` → `Task<bool>` | `true` on success. `false` on failure (refused, timed out via `ConnectTimeout`, TLS rejected). `OperationCanceledException` only when the **token** fires — a distinct path from "connect failed" |
| `Channel` → `IByteChannel?` | set only after a successful connect; **cleared to `null` at the start of every attempt**, so a failed retry never exposes a stale disposed channel |
| `host == null` | `ArgumentNullException` |

- **Single flight**: one in-flight `ConnectAsync` per connector instance — concurrent calls are unprotected. Retry sequentially or create a fresh instance per attempt (the reconnect pattern does this).
- Reconnection: not a library feature. On `Disconnected`, connect again and construct a **new** `TcpSession` (canonical loop in `communication-shared` § Advanced).

## Accepting — `TcpListener`

| Member | Contract |
| --- | --- |
| `TcpListener(IPAddress address, int port)` | bind target; port 0 = OS-assigned (read via `LocalEndpoint`) |
| `Start(TcpTransportOptions? options = null)` | starts the accept loop; applies `options` to every accepted socket. Throws `InvalidOperationException` if already started |
| `event Accepted` → `Action<IByteChannel>?` | fires per accepted connection. The **latest** subscriber is read on every accept — subscribing after `Start` still receives channels. An accepted connection with no subscriber is disposed immediately (no leak) and accepting continues |
| `LocalEndpoint` → `EndPoint?` | bound endpoint (null before start) |
| `ActiveConnectionCount` → `int` | current accepted-connection count (basis for `MaxConnections`) |
| `Stop()` / `Dispose()` | stop accepting **and stop the sessions accepted through this listener** — each running session receives `Disconnected(Local)` and its channel is closed (symmetric with `RudpListener.Stop()`, 2026-11-10). Sessions the app created over channels from *another* listener/connector are untouched. With `Tls` set, a connection accepted while `Stop()` is clearing the certificate is closed instead of being handed to `Accepted` as a plaintext channel (3.4.2) |

Session creation is always the app's job — do it synchronously inside `Accepted` (TCP's stream buffering makes later creation safe for data, but the callback pattern keeps ownership unambiguous). If the `TcpSession` constructor fails (e.g. `handlerFactory` throws), the session disposes the channel and rethrows — the socket and the `MaxConnections` slot are returned, not leaked.

`MaxConnections` (see options): excess accepted sockets are closed immediately and never surface via `Accepted`; slots free when the channel is disposed.

## `StreamByteChannel`

The `IByteChannel` implementation wrapping a TCP connection. Use it directly only for custom pipelines (see `communication-shared` § Advanced):

| Member | Contract |
| --- | --- |
| `StreamByteChannel(TcpClient client)` | wrap a connected `TcpClient` |
| `StreamByteChannel(Stream stream, Socket socket)` | custom stream + socket pair |
| `Socket` | underlying socket (e.g. for keep-alive inspection) |
| `IsConnected` | `!disposed && Socket.Connected` (best-effort signal; real detection is read/write driven) |
| `ReadAsync(Memory<byte>, CancellationToken)` / `WriteAsync(ReadOnlyMemory<byte>, CancellationToken)` | stream semantics, no message boundaries |
| `Dispose()` | disposes stream + socket |

## `TcpSession`

```csharp
public TcpSession(IByteChannel channel, IMessageConverter converter,
                  Func<ISession, IMessageHandler> handlerFactory,
                  MessageQueueOptions? queueOptions = null)
```

The session **owns** the channel and its pipeline — disposing the session disposes the channel. All send/disconnect semantics are the shared `ISession` contract (see `communication-shared`); `SendOptions` subclasses carry no meaning on TCP (plain `SendOptions` is an empty marker).

### Streaming on TCP (3.2.0)

TCP is a byte channel, so it **supports the streaming API** (`MessageQueueOptions.Streams`, `session.OpenStreamAsync`, `session.StreamOpened`) — the stream frames ride the same length-prefix wire as messages. Pass the same `StreamOptions` to both ends:

```csharp
MessageQueueOptions options = new() { Streams = new StreamOptions { InitialWindowBytes = 256 * 1024 } };
using TcpSession session = new(channel, converter, s => handler, options);

using IStreamHandle upload = await session.OpenStreamAsync("file");
await upload.WriteAsync(largeBuffer);   // chunked + credit-gated; waits instead of buffering
await upload.CompleteAsync();
```

Contract details (windows, abort reasons, half-close, limits) live in `communication-shared`; keep handlers off the receive loop — `StreamOpened` fires on it.

## Options — `TcpTransportOptions`

Given to `TcpConnector.ConnectAsync(..., options)` and `TcpListener.Start(options)`. `null` = all defaults.

| Option | Default | Effect |
| --- | --- | --- |
| `NoDelay` | `true` | sets TCP_NODELAY on connect/accept sockets. Keep it: the pipeline already coalesces queued frames into batched writes (`CoalesceLimitBytes`), so Nagle would only add latency. `false` leaves the OS default |
| `KeepAlive` | enabled — `IdleTime` 60 s, `Interval` 15 s, `RetryCount` 4 | `SocketKeepAliveOptions` — OS keep-alive probing. **Default changed to enabled (2026-11-10)**: the OS now reaps dead peers; a live-but-idle connection is unaffected (no probes while traffic flows). Assign `null` to disable, or a custom instance to tune; see below |
| `MaxConnections` | `1000` | concurrent-accept cap for the listener. **Default changed from `null` (unlimited) to `1000` (2026-11-10)**. Excess accepted sockets are closed immediately and never appear via `Accepted`; `ActiveConnectionCount` exposes the count; slots free on channel dispose. Assign `null` explicitly for unlimited. `0`/negative → `ArgumentOutOfRangeException` |
| `ConnectTimeout` | `null` (OS default) | bounds the whole connect attempt — without it a black-holed host can hang on OS SYN retries (~21 s on Windows). Expiry → `ConnectAsync` returns `false`; independent of the `CancellationToken`. `0`/negative → `ArgumentOutOfRangeException` |
| `Tls` | `null` (plain) | `TcpTlsOptions`; see TLS section |

### `SocketKeepAliveOptions`

| Field | Meaning |
| --- | --- |
| `Enabled` | apply SO_KEEPALIVE-style probing (prerequisite for the three values below) |
| `IdleTime` | idle time before the first probe (`TCP_KEEPIDLE`, macOS `TCP_KEEPALIVE`); `0` = not applied |
| `Interval` | spacing between probes (`TCP_KEEPINTVL`); `0` = not applied |
| `RetryCount` | unanswered probes before the OS gives up on the connection (`TCP_KEEPCNT`); `0` = not applied (platform default) |

- Applied through the **managed `SocketOptionName`** values (`TcpKeepAliveTime`=3, `TcpKeepAliveInterval`=17, `TcpKeepAliveRetryCount`=16) since 2026-12-01: the .NET runtime owns the platform mapping (Linux `TCP_KEEPIDLE`/`TCP_KEEPINTVL`/`TCP_KEEPCNT`, macOS `TCP_KEEPALIVE`/`TCP_KEEPINTVL`/`TCP_KEEPCNT`, Windows via `setsockopt`, with `SIO_KEEPALIVE_VALS` on pre-10-1709). Earlier builds passed Windows option numbers (4/5/16) on Unix, where they mean something else or nothing — **`IdleTime`/`Interval`/`RetryCount` were silently dropped on Linux/macOS** and only `SO_KEEPALIVE` took effect. Each field is best-effort: an unsupported one is skipped alone, the rest still apply.
- **Default is an enabled instance** (`IdleTime` 60 s, `Interval` 15 s, `RetryCount` 4) since 2026-11-10; `null` restores the old "no keep-alive" behavior.
- It is a half-open-detection **assist** only: OS probing cannot tell a dead peer from an idle one in every topology, and it says nothing about application health. Keep an app-level ping message (see `communication-shared` § reconnect/heartbeat). To reap *silent but alive* connections, set `MessageQueueOptions.IdleTimeout` together with that heartbeat.

## TLS — `TcpTlsOptions` (SslStream)

Set `TcpTransportOptions.Tls` on both ends. The handshake completes **before any frame traffic and before `Accepted`** — sessions, pipelines, and framing are completely unaware of TLS.

| Option | Default | Effect |
| --- | --- | --- |
| `ServerCertificate` | `null` | listener-only (`X509Certificate`). Set → every accepted connection handshakes first; handshake failure or timeout closes that connection, frees the slot, and accepting continues |
| `TargetHost` | `null` → uses `ConnectAsync`'s `host` | client-side SNI/name validation target; empty string refused |
| `RemoteCertificateValidation` | `null` = OS validation (chain + name match; self-signed rejected) | client-side custom validation callback. **An always-true callback is forbidden (MITM)** — accept self-signed only via fingerprint matching |
| `HandshakeTimeout` | 15000 | slowloris defense; `0`/negative refused. Client: timeout confirms connect failure (`false`). Server: connection dropped, accepting continues |
| `MinimumTlsVersion` | `Tls12 \| Tls13` | **allowed protocol set, not a floor** (historical name, kept for compatibility) — the value is handed to `SslStream` as-is. The default admits TLS 1.2 and 1.3 (1.3 is omitted on a runtime whose `SslProtocols` enum lacks the member), so TLS 1.3 is not silently disabled; `Tls12` alone pins 1.2 and refuses 1.3, `Tls13` alone pins 1.3. Changed 2026-11-28 (the old default was a bare `Tls12`, which refused 1.3). The default also auto-downgrades: if the OS TLS provider (e.g. Schannel) rejects TLS 1.3, the handshake is retried once with `Tls12` on the same connection, and after that success every later connection starts at TLS 1.2 (one warning trace). A pinned set is never downgraded |
| `CheckCertificateRevocation` | `false` | **new (2026-11-10)** — revocation (CRL/OCSP) checking, previously hardcoded off. Leave it off when you pin (`RemoteCertificateValidation`): fetching revocation lists affects handshake latency and can fail without network reachability |
| `RequireClientCertificate` | `false` | **new (2026-11-29, COM-F07, server only)** — mutual TLS. `true` makes a handshake without a client certificate fail (fail-closed), and every peer-certificate failure is counted as `client_certificate` on both TLS platforms (2026-11-30 normalization). Default `false` keeps the historical behavior (server never requests one) |
| `ClientCertificates` | `null` | **new (2026-11-29, client only)** — `X509CertificateCollection` presented to the server. The connector reads options per call, so replacing the collection rotates the client certificate for the **next** connection; live connections keep the one they handshook with |
| `ClientCertificateValidation` | `null` = OS chain/trust validation | **new (2026-11-29, server only)** — client-certificate validation callback. Without it, a self-signed client certificate is rejected unless its CA is trusted by the machine/`X509Chain`; validate thumbprints or a private CA explicitly |
| `CertificateExpiryWarningWindow` | `null` (off) | **new (2026-11-29)** — set a `TimeSpan` to get an expiry warning after each successful handshake (server: its own certificate; client: each entry in `ClientCertificates`) and after `RotateCertificate`. `0`/negative → `ArgumentOutOfRangeException` |
| `CertificateExpiringSoon` | `null` | **new (2026-11-29)** — `Action<TcpCertificateExpiryWarning>` (`Thumbprint`, `NotAfter`, `Remaining`, `IsServerCertificate`; no subject/CN). A **throwing hook is traced and ignored** — it can never fail a handshake, so treat it as alerting, not enforcement |

### Mutual TLS and certificate rotation (3.0.0, opt-in)

Everything here is off by default — upgrading does not change existing behavior.

```csharp
// Server: demand and verify client certificates, warn 30 days out, rotate live
using var listener = new TcpListener(IPAddress.Any, 7777);
listener.Start(new TcpTransportOptions
{
    Tls = new TcpTlsOptions
    {
        ServerCertificate = LoadServerCert(),
        RequireClientCertificate = true,
        ClientCertificateValidation = (_, cert, _, errors) =>
            cert is X509Certificate2 c && c.Thumbprint == TrustedClientThumbprint && errors == SslPolicyErrors.None,
        CertificateExpiryWarningWindow = TimeSpan.FromDays(30),
        CertificateExpiringSoon = w => log.Warn($"cert {w.Thumbprint} expires in {w.Remaining.TotalDays:F1}d (server={w.IsServerCertificate})"),
    },
});
// later, without dropping live sessions:
listener.RotateCertificate(LoadRenewedServerCert());
```

Rotation policy — **new connections use the new certificate, existing connections keep the old one.** `SslStream` holds the certificate it handshook with, so live sessions are untouched; a client that pinned the old certificate is rejected from its next connection on (that is the migration window, not a bug). `RotateCertificate` refuses a certificate without a private key, an expired certificate, a listener that was not started, and a listener without TLS configured — it never installs a certificate that would only fail later. It also updates `TcpTransportOptions.Tls.ServerCertificate` on the options object you passed to `Start`.

Client certificate ("rotation" for the client side): replace `Tls.ClientCertificates` before calling `ConnectAsync` again. There is deliberately no `RotateCertificate` on `TcpConnector` — the connector keeps no TLS state between calls.

Metric reasons for authentication failures, on both `communication.handshakes.failed` and `communication.connect.rejected`. **Server, `client_certificate`**: every handshake that a peer certificate ends while `RequireClientCertificate` is on — `ClientCertificateValidation` denying it, no certificate presented, or the default OS validation denying it. With no callback configured the listener asks the platform verdict itself (accept only when the reported `SslPolicyErrors` are `None`), so the reason is identical on Schannel and OpenSSL. **Client, `server_certificate`**: only when a `RemoteCertificateValidation` callback made the decision; a default OS denial there is `tls_handshake`. Anything else is `tls_handshake`, `timeout` when the handshake timed out — alert on all three. Logs carry the thumbprint and `SslPolicyErrors` only — never the subject. DTLS (RUDP) has no client-certificate support; this section is TCP only (ADR 0009).

### Failure semantics

- Client: handshake rejection or timeout → `ConnectAsync` returns `false`.
- Server: handshake failure/timeout → that connection is silently dropped; the accept loop continues; `MaxConnections` slot is reclaimed.
- **TLS 1.3 / Schannel caveat**: the client rejecting the certificate can still let the *server-side* handshake complete, so the server sees `Accepted` for a connection the client is about to kill. The accepted handler must keep owning and cleaning up sessions exactly as usual.

### Development self-signed certificates

Server:

```csharp
using System.Security.Cryptography.X509Certificates;

using X509Certificate serverCert = LoadDevCertificate();
listener.Start(new TcpTransportOptions
{
    Tls = new TcpTlsOptions { ServerCertificate = serverCert },
});
```

Client — accept the dev certificate by fingerprint (never `=> true`):

```csharp
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

bool ok = await connector.ConnectAsync("localhost", 7777, new TcpTransportOptions
{
    Tls = new TcpTlsOptions
    {
        RemoteCertificateValidation = (_, cert, _, _) =>
            cert is X509Certificate2 c &&
            BitConverter.ToString(SHA256.Create().ComputeHash(c.GetRawCertData())).Replace("-", "")   // netstandard2.1-safe hex
                == "<EXPECTED DEV FINGERPRINT HEX>",   // same format/case as your stored value
    },
});
```

Production: use a CA-issued certificate and the default OS validation (`RemoteCertificateValidation = null`), or pin a production fingerprint with the same pattern.

## Exception & Error

### Synchronous throws (TCP stack)

| Exception | Where | Trigger |
| --- | --- | --- |
| `ArgumentNullException` | `TcpConnector.ConnectAsync` | `host == null` |
| `ArgumentException` | `TcpTlsOptions.TargetHost` setter | empty string |
| `ArgumentOutOfRangeException` | `TcpTransportOptions` setters | `0`/negative `MaxConnections`, `ConnectTimeout` |
| `ArgumentOutOfRangeException` | `TcpTlsOptions` setter | `0`/negative `HandshakeTimeout` |
| `InvalidOperationException` | `TcpListener.Start` | already started |

All shared-layer throws (converter/handler/pipeline/session) apply unchanged — see `communication-shared` § Exception & Error.

### Runtime failures and disconnects

| Situation | Behavior |
| --- | --- |
| Clean peer close (FIN/EOF) | `Disconnected(Remote)` |
| I/O error, reset | `Disconnected(Error)` with `Exception` attached |
| Incomplete frame past `FrameTimeout` (30 s) | `Disconnected(Timeout)` (fully idle connections exempt; set `IdleTimeout` to cover those) |
| Malformed frame (length `<= 0`, over `MaxFrameLength`), deserialization failure | `Disconnected(Error)` (fail-closed) |
| Connect timeout / refusal / TLS rejection | `ConnectAsync` → `false` (not an exception) |
| Cancellation token fired during connect | `OperationCanceledException` |
| Send after disconnect | **faulted Task** (`InvalidOperationException`), never a sync throw |
| Serialization failure | only that item's flush faults; loop continues; session stays connected (`MessagePipeline.SendFailed` reports it on a hand-built pipeline) |
| Handler throws | traced and isolated; receive loop continues |

## Wrong usage → symptom → fix

| Wrong usage | Symptom | Fix |
| --- | --- | --- |
| Reusing `connector.Channel` after a failed retry | stale disposed channel | `Channel` is nulled at attempt start; use only after `true` |
| No `Accepted` subscriber attached when a client connects (or subscribing much later) | the accepted connection is disposed at once — client connects, then drops; server Trace shows one `no Accepted subscriber` warning per second | subscribe before/inside `Start`; the listener reads the latest subscriber per accept, so a later subscription picks up the next connection |
| Concurrent `ConnectAsync` on one connector | unprotected in-flight attempts | sequential retries or fresh instance per attempt |
| Ignoring the Task from `SendAsync` on a dying connection | silent message loss | `SendAndFlushAsync` for delivery-sensitive messages; observe the Task |
| `InlineDispatch = true` with slow handlers | receive path stalls | keep the default (`false`) or offload work |
| Always-true `RemoteCertificateValidation` | MITM | validate chain or pin fingerprint |
| Assuming OS keep-alive replaces heartbeat | dead-peer detection gaps | app ping messages remain your job |
| Expecting reconnect/session-restore | none exists | reconnect loop + new `TcpSession` (shared skill) |
| Serializing to an empty payload | send rejected (flush faults) — indistinguishable from EOF | never produce empty payloads |

## Advanced

- **Coalescing + NoDelay**: queued frames are batched up to `CoalesceLimitBytes` (65,536) into single writes; `NoDelay = true` ships each batch immediately. This combination is why the library turns Nagle off by default.
- **Keep-alive tuning**: keep-alive is on by default (60 s/15 s/4) and the three values are mapped by the runtime on every platform (see § `SocketKeepAliveOptions`); they still silently no-op on a platform that lacks one of the knobs, so read the value back per target if wake-up latency matters. `null` disables it.
- **`Stop()` now stops sessions**: since 2026-11-10 a listener `Stop()`/`Dispose()` also disconnects the sessions accepted through it (`Disconnected(Local)`). Do not rely on surviving listener shutdown — close sessions first if you need a graceful send.
- **Session-level tuning**: pass `MessageQueueOptions` as the last `TcpSession` argument —

```csharp
var session = new TcpSession(channel, converter, s => new ChatHandler(s), new MessageQueueOptions
{
    MaxPendingMessages = 20_000,      // deeper send/handler queue (async backpressure wait at the cap)
    CoalesceLimitBytes = 32 * 1024,   // smaller write batches → lower latency, more syscalls
    FrameTimeout      = TimeSpan.FromSeconds(15),  // tighter slowloris deadline
    MaxFrameLength    = 8 * 1024 * 1024, // raise only if your converter needs bigger messages (abs cap 64 MB)
});
```

- **Accept-loop monitoring**: `listener.ActiveConnectionCount` reflects the `MaxConnections` basis — log it to watch for connection-exhaustion attempts; excess accepts are closed before you ever see them.
- **Threading**: the receive loop reads the channel on one path; handlers run on the pipeline's dispatch queue (or inline when `InlineDispatch = true`). `Accepted` handlers run on the accept loop — keep them fast, create the session and return.
- **Production checklist (TCP-specific)**: TLS on for anything non-local (`MinimumTlsVersion` defaults to TLS 1.2 + 1.3); validate certificates (never always-true); `MaxConnections` is now `1000` — raise or lower it deliberately; `ConnectTimeout` to bound black-holed connects; `IdleTimeout` + app heartbeat if silent connections must be reaped; sanitize exception text in logs (peer-controlled content appears in `Exception.Message`).
- **Reconnect**: full canonical loop in `communication-shared` § Advanced — swap `CreateConnector`/`CreateSession` for the TCP types above.

## Related skills

- `communication-shared` — sessions, pipeline, converter/handler, framing, tuning, disconnect semantics.
- `communication-rudp` — unreliable-ordered transport with delivery methods, DTLS, CRC32c.
- `communication-ipc-stream` — same-machine named-pipe transport with the same session contract.
