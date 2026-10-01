---
name: communication-rudp
description: RUDP stack manual for DS_Communication (Communication.Network.RUDP.* packages, LiteNetLib-based) — RudpConnector, RudpListener, RudpSession, RudpMessageChannel, RudpDeliveryMethod/RudpSendOptions per-message delivery, RudpTransportOptions tuning, RudpTlsOptions DTLS 1.2, CRC32c integrity, polling-thread model, MTU guard, MaxConnections slot reservation, and complete client/server examples. Use when writing .NET/Unity RUDP client or server code against this library, choosing delivery methods, configuring DTLS or CRC options, or diagnosing RUDP disconnects and send failures.
---

# DS_Communication — RUDP Stack

Complete manual for the RUDP transport (LiteNetLib 2.1.4-based, DTLS 1.2 via BouncyCastle — neither dependency ever appears in the public API). Written for an agent consuming this library from another project. Common concepts (sessions, pipeline, converter/handler, disconnect reasons, backpressure) live in the sibling skill `communication-shared`; the TCP counterpart is `communication-tcp`.

## Overview

Three packages make up the RUDP stack (all `netstandard2.1`):

| Package | Provides | Dependencies |
| --- | --- | --- |
| `Communication.Network.RUDP.Shared` | `RudpSession`, `RudpMessageChannel`, `RudpSendOptions`/`RudpDeliveryMethod`, `RudpTransportOptions` (incl. `RudpTlsOptions`), internal host (NetManager ownership, polling loop, handshake gate) | LiteNetLib 2.1.4, BouncyCastle.Cryptography 2.7.0 (TLS option only) |
| `Communication.Network.RUDP.Server` | `RudpListener` accept (slot-reserving `MaxConnections`) | transitively RUDP.Shared |
| `Communication.Network.RUDP.Client` | `RudpConnector` — the client channel owns its host | transitively RUDP.Shared |

All types live in namespace `Communication.Network.RUDP`. UDP has no stream end: half-open detection rests entirely on `DisconnectTimeout` silence (default 5000 ms), and application heartbeat/reconnect remain your job.

## Quick Start

### Server

```csharp
using System.Net;
using Communication.Network.RUDP;

using var listener = new RudpListener(IPAddress.Any, 32000);
listener.Accepted += channel =>
{
    // REQUIRED: create the session synchronously here — the message channel does NOT
    // buffer messages that arrive before the pipeline attaches (see Wrong usage).
    var s = new RudpSession(channel, converter, sess => new ChatHandler(sess));
    s.Disconnected += (_, e) => Console.WriteLine($"client left: {e.Reason}");
};
listener.Start(new RudpTransportOptions { MaxConnections = 100 });
Console.WriteLine($"listening on {listener.LocalPort}");   // port 0 binding → real port here
```

### Client

```csharp
using Communication.Network.RUDP;

var connector = new RudpConnector();
if (!await connector.ConnectAsync("127.0.0.1", 32000)) return;
var session = new RudpSession(connector.Channel!, converter, s => new ChatHandler(s));

// per-message delivery control:
await session.SendAsync(chat,     RudpSendOptions.ReliableOrdered); // shared instance, zero alloc
await session.SendAsync(position, RudpSendOptions.Unreliable);      // frequent state sync
```

## Connecting — `RudpConnector`

| Member | Contract |
| --- | --- |
| `ConnectAsync(string host, int port, RudpTransportOptions? options = null, CancellationToken cancellationToken = default)` → `Task<bool>` | `true` on success; `false` on failure (timeout via `ConnectTimeout`, key rejection, TLS failure); `OperationCanceledException` only from the token |
| `Channel` → `IMessageChannel?` | set only after success; cleared to `null` at each attempt start (no stale channel reuse) |
| `host == null` | `ArgumentNullException` |

- **Single flight**: one in-flight `ConnectAsync` per connector; retry sequentially or use a fresh instance.
- **Client host rejects any incoming connection request** — no reverse connections into the client's ephemeral port.

## Accepting — `RudpListener`

| Member | Contract |
| --- | --- |
| `RudpListener(IPAddress address, int port)` | bind target; port 0 = OS-assigned |
| `Start(RudpTransportOptions? options = null)` | starts the internal host + its polling thread; `InvalidOperationException` if already started; **bind failure** (port in use) → `InvalidOperationException` |
| `event Accepted` → `Action<IMessageChannel>?` | fires per accepted peer. Latest-subscriber semantics like TCP. **Create the `RudpSession` synchronously in the callback** |
| `LocalPort` → `int` | real port (0 until started) |
| `ActiveConnectionCount` → `int` | current connections (basis for `MaxConnections`) |
| `Stop()` / `Dispose()` | stops the host; peers are notified of the disconnect (`NetManager.Stop(true)`) |

`MaxConnections` is enforced by **slot reservation at connection-request time**: a burst of requests in one polling batch cannot collectively overshoot the cap; excess requests are `Reject()`ed immediately (no `Accepted` fires for them). Slots are reclaimed on peer disconnect or channel `Dispose()`. Wrong-key requests are rejected the same way. `null` = unlimited; server-side only.

## `RudpMessageChannel`

The `IMessageChannel` a peer connection surfaces as:

| Member | Contract |
| --- | --- |
| `IsConnected` | current peer state |
| `SendAsync(ReadOnlyMemory<byte> payload, SendOptions? options = null, CancellationToken ct = default)` | hands the payload to the delivery method; **returns a faulted `ValueTask` on rejection** (peer gone, MTU guard, chunking violation) — never throws synchronously |
| `event MessageReceived` → `Action<ReadOnlyMemory<byte>>` | fires on the **polling thread**; the payload is valid **only inside the callback** — the pipeline deserializes within it |
| `Dispose()` | client-side: also tears down the internal host (polling thread + NetManager). Server-side: frees the connection slot only — the host belongs to the listener |

### Threading model

- **One dedicated polling thread per host** (listener or connector), regardless of connection count; drains `PollEvents()` at 1 ms while connected, 15 ms idle backoff — **not configurable**, and `UnsyncedEvents` is deliberately not exposed (a callback on the socket thread would freeze every connection if your code blocked once).
- Your handlers run on the pipeline's per-session dispatch queues, so slow app code never blocks the polling thread; but never block inside `MessageReceived`-driven code paths that run on it.
- Options never expose poll intervals.

## Delivery methods — `RudpDeliveryMethod` / `RudpSendOptions`

| Method | Loss | Duplicates | Order | Fragmentable | Typical use |
| --- | --- | --- | --- | --- | --- |
| `ReliableOrdered` *(default)* | no | no | yes | yes | chat, commands, large messages |
| `ReliableUnordered` | no | no | no | yes | reliable state that tolerates reordering |
| `Sequenced` | possible (old dropped) | no | newest-wins | **no** | "latest wins" telemetry |
| `ReliableSequenced` | only latest survives | no | newest-wins | **no** | latest-critical state |
| `Unreliable` | possible | possible | no | **no** | per-tick position sync |

- `RudpSendOptions` offers allocation-free shared singletons: `RudpSendOptions.ReliableOrdered`, `.ReliableUnordered`, `.Sequenced`, `.ReliableSequenced`, `.Unreliable` — or construct `new RudpSendOptions(RudpDeliveryMethod.X)`.
- `null` options, or a plain (non-RUDP) `SendOptions`, mean **`ReliableOrdered`**.
- Wire mapping to LiteNetLib happens inside `RudpMessageChannel`; LiteNetLib types never surface.

### MTU guard (fragmentable vs not)

Fragmentable methods (`ReliableOrdered`, `ReliableUnordered`) split large payloads automatically. **Unfragmentable methods** (`Sequenced`, `ReliableSequenced`, `Unreliable`) reject a payload larger than the peer's max single-packet size *before it hits the wire* — no silent loss. The rejection is an `ArgumentException` surfaced as a **channel error** (see Exception & Error): that item's flush faults **and the session disconnects with `Error`**. A payload bigger than your own MTU on `Unreliable` is a self-inflicted disconnect — enforce size caps in app code.

## Options — `RudpTransportOptions`

Given to `RudpListener.Start(options)` and `RudpConnector.ConnectAsync(..., options)`; `null` = all defaults (LiteNetLib's other internals are untouched).

| Option | Default | Effect |
| --- | --- | --- |
| `MaxConnections` | `null` (unlimited) | server-side cap with **slot reservation at request time**; excess/wrong-key requests `Reject()`ed silently; slots reclaimed on disconnect/dispose |
| `DisconnectTimeout` | 5000 | ms of silence before the peer is declared dead — on UDP this is the **only** half-open signal; `<= 0` refused. Not a heartbeat: app pings remain your job |
| `ConnectTimeout` | `null` (≈5 s) | bounds the client connect attempt against black-holed hosts |
| `ConnectionKey` | `"DS_Communication.RUDP"` | accept filter (`AcceptIfKey`): server accepts only matching requests. `null`/empty refused. **The default is a public constant** — replace on public networks (a filter, not authentication). Running a server on the default key logs a Trace warning (key value itself never logged) |
| `IPv6` | `false` | also bind an IPv6 socket |
| `Crc32cEnabled` | `false` | per-packet CRC32c (4 bytes): corrupted/forged packets dropped **before protocol processing** (bogus connect requests never reserve slots). Detection only — keyless CRC, an active attacker can recompute. **Both ends must match (wire-incompatible)** |
| `Tls` | `null` (plain) | `RudpTlsOptions` — DTLS 1.2; **both ends must match (wire-incompatible)** |

Invalid values (non-positive `DisconnectTimeout`, null/empty `ConnectionKey`) throw at set time.

## DTLS 1.2 — `RudpTlsOptions`

Handshake runs over the established UDP channel before the `IMessageChannel` is handed out; failure or `HandshakeTimeout` expiry disposes the connection and frees the slot (client sees connect failure). No BouncyCastle type ever appears in the API.

| Option | Effect |
| --- | --- |
| `ServerCertificate` | server-only; `X509Certificate2` **with private key**, RSA-2048+ or ECDSA P-256. A non-RSA/ECDSA key fails every handshake (internal `NotSupportedException`) |
| `RemoteCertificateValidation` | client-only; `delegate bool RudpRemoteCertificateValidation(byte[] serverCertificateDer)`. **Unset with no `TargetHost` validation → every connection refused (fail-closed)**; set either this (pinning, recommended) or `TargetHost` name matching. Pinning helper: `RudpTlsOptions.GetSha256Fingerprint(der)` (hex, colon-separated) compared to a known value |
| `TargetHost` | client-only; SAN/CN name match. Name-only matching requires `AllowNameOnlyCertificateMatch = true` (opt-in since 2.7.0; certificate expiry checks stay enforced even when opted in) |
| `HandshakeTimeout` | default 15000 ms — slowloris defense |

### Chunking rule under DTLS

Payloads over 16,381 bytes are chunked+reassembled **only for `ReliableOrdered`** (hard cap 64 MB; oversized inbound is fail-closed). Other methods over 16,381 B: the send faults with `ArgumentException` and the session closes with `Error`.

### DTLS and CRC32c in practice

Server — certificate with private key + app-specific key + integrity screening:

```csharp
using System.Security.Cryptography.X509Certificates;

using X509Certificate2 certificate = LoadServerCertificate(); // RSA-2048+ or ECDSA P-256, private key required
listener.Start(new RudpTransportOptions
{
    ConnectionKey   = "my-game-v1",     // replace the public default on real networks
    MaxConnections  = 200,
    Crc32cEnabled   = true,              // both ends identical — wire-incompatible option
    Tls = new RudpTlsOptions { ServerCertificate = certificate },
});
```

Client — fingerprint pinning (recommended over name matching):

```csharp
bool ok = await connector.ConnectAsync("203.0.113.10", 32000, new RudpTransportOptions
{
    ConnectionKey   = "my-game-v1",
    Crc32cEnabled   = true,              // must match the server
    Tls = new RudpTlsOptions
    {
        RemoteCertificateValidation = der =>
            RudpTlsOptions.GetSha256Fingerprint(der) == "ab:cd:…:ef",
    },
});
```

### Delivery-method cookbook

```csharp
// position sync 20 Hz — loss tolerable, always want the freshest value
await session.SendAsync(new Position(x, y), RudpSendOptions.Unreliable);

// inventory change — must arrive exactly once, in order
await session.SendAsync(new InventoryUpdate(...), RudpSendOptions.ReliableOrdered);

// “latest wins” state where only the newest value matters (small payloads!)
await session.SendAsync(new Health(hp), RudpSendOptions.Sequenced);
```

### Observing a disconnect with its cause

```csharp
session.Disconnected += (_, e) =>
{
    Console.WriteLine($"[{e.Reason}] {e.Exception?.Message}");
    // Error + "does not support fragmentation; the payload must be at most …" → an unfragmentable method got an
    // oversized payload: the send you ignored faulted, and the session was closed for it.
};
```

## Exception & Error

### Synchronous throws (RUDP stack)

| Exception | Where | Trigger |
| --- | --- | --- |
| `ArgumentNullException` | connectors/listeners/options | `host == null` on `ConnectAsync`; null channel/converter/session args; null `ConnectionKey` |
| `ArgumentException` | option setters | empty `ConnectionKey` |
| `ArgumentOutOfRangeException` | option setters | non-positive `DisconnectTimeout` |
| `InvalidOperationException` | `RudpListener.Start` | already started, or **bind failure** (port in use) |

(Shared-layer throws apply unchanged — see `communication-shared`.)

### Faulted sends → channel errors (the important RUDP distinction)

`RudpMessageChannel.SendAsync` **never throws synchronously** — rejections come back as a faulted `ValueTask`, which the pipeline escalates:

| Situation | Behavior |
| --- | --- |
| **MTU guard**: payload > peer max single-packet size with `Sequenced`/`ReliableSequenced`/`Unreliable` | send faults (`ArgumentException`) **and session disconnects with `Disconnected(Error)`**; the exception is preserved in `DisconnectedEventArgs.Exception` |
| **Chunking violation** (under DTLS): payload > 16,381 B with a method other than `ReliableOrdered` | same escalation as the MTU guard |
| Peer already disconnected | send faults (`InvalidOperationException`); session disconnect follows |
| With plain `SendAsync` (no flush) | the exception is **unobservable** — the `Disconnected(Error)` event is the only signal |

### Disconnect semantics

| Trigger | Result |
| --- | --- |
| 5 s silence (default) | `Disconnected(Timeout)` — the only half-open signal on UDP |
| Peer closed (`RemoteConnectionClose`) | `Disconnected(Remote)` |
| Peer called disconnect (`DisconnectPeerCalled`) | `Disconnected(Local)` |
| Any other LiteNetLib reason | `Disconnected(Error)` |
| Receive path above `MaxPendingMessages` bounded wait | `Disconnected(FlowControl)` (fail-closed) |
| Excess or wrong-key connect request | silently `Reject()`ed — **no `Accepted` fires** |
| Oversized inbound (reassembled > 64 MB) | fail-closed: connection dropped |
| Handshake failure/timeout (DTLS) | channel disposed, slot freed, accepting continues (client: connect `false`) |

## Wrong usage → symptom → fix

| Wrong usage | Symptom | Fix |
| --- | --- | --- |
| Creating the `RudpSession` outside `Accepted` (posting the channel elsewhere) | first messages **silently lost** — no buffering before the pipeline attaches | create the session synchronously inside `Accepted` |
| Big payloads on `Unreliable`/`Sequenced`/`ReliableSequenced` | send faults + **session dies with `Error`** — self-DoS | keep them small; use `ReliableOrdered`/`ReliableUnordered` for large messages; app-side size caps |
| `catch (ArgumentException)` around plain `SendAsync` for the MTU guard | dead code — never executes | observe `SendAndFlushAsync`, and handle the `Disconnected(Error)` event |
| Blocking inside `MessageReceived` callback code | the host's single polling thread stalls → **all** its connections freeze | never block; the pipeline already queues for you |
| Public server with default `ConnectionKey` | key filter decorative (public constant); Trace warning logged | app-specific key (still not authentication) |
| Expecting CRC32c to provide confidentiality/authenticity | false security — keyless CRC detects corruption only | DTLS (or VPN) for confidentiality; pin certificates |
| `Crc32c`/`Tls` enabled on one end only | wire-incompatible — connection fails | identical settings both ends |
| Replacing `DisconnectTimeout` with "heartbeat handles it" | dead peers linger 5 s+ | app ping + explicit `Disconnect()` on ping timeout; `DisconnectTimeout` is the transport backstop |
| Concurrent `ConnectAsync` on one connector | unprotected in-flight attempts | sequential or fresh instance |
| Reusing `connector.Channel` after a failed retry | stale disposed channel | use only after `true` (nulled at attempt start) |

## Advanced

- **Polling internals**: 1 ms `PollEvents()` drain while any peer is connected, 15 ms idle backoff; one thread per host, connection count irrelevant. Handshakes (connection key, DTLS) gate the channel before `Accepted`/`Channel` surface it.
- **Slot lifecycle**: reserved at request time → consumed on accept → freed on `Disconnected` or channel `Dispose()`; connection-flood attacks cannot wedge the cap (regression-tested: non-completing attackers' slots return after `DisconnectTimeout`).
- **Heartbeat/reconnect for UDP**: same canonical loop as the shared skill, but remember disconnect detection = silence. A ping interval comfortably below `DisconnectTimeout` (e.g. 1–2 s) keeps idle sessions alive *and* detects death quickly. Server-side reconnect: token-in-first-message + player registry swap (see shared skill).
- **Production checklist (RUDP-specific)**: app-specific `ConnectionKey` on public networks; `Crc32cEnabled` for corruption screening; DTLS with certificate **pinning** for confidentiality; keep `AllowNameOnlyCertificateMatch` off unless you understand the MITM trade-off; sanitize exception text in logs; enforce app-level payload size caps to avoid MTU-guard self-disconnects.
- **Session-level tuning**: same `MessageQueueOptions` as TCP (see `communication-shared`), but note the RUDP-specific semantics: `InlineDispatch` is **ignored** (the shared polling thread forces queue dispatch), and the receive path enforces the `MaxPendingMessages` cap with `FlowControl` disconnect — raise the cap or speed up handlers if you see `FlowControl` closes.

## Related skills

- `communication-shared` — sessions, pipeline, converter/handler, framing, tuning, disconnect semantics.
- `communication-tcp` — reliable stream transport with SslStream TLS.
- `communication-ipc-stream` — same-machine named-pipe transport with the same session contract.
