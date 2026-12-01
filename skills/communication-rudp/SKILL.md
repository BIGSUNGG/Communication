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
| `Start(RudpTransportOptions? options = null)` | starts the internal host + its polling thread; `InvalidOperationException` if already started; **bind failure** (port in use) → `InvalidOperationException`; **insecure defaults refused** (2026-11-10): `Tls == null` + default `ConnectionKey` + `AllowInsecurePlaintextDefaults == false` → `InvalidOperationException` naming the three escape hatches; **unusable TLS certificate refused** (3.4.1): `Tls` set but `ServerCertificate` is null, has no private key, or is past `NotAfter` → `InvalidOperationException` **before** the UDP socket exists (the port stays free and the same listener can be retried) |
| `event Accepted` → `Action<IMessageChannel>?` | fires per accepted peer. Latest-subscriber semantics like TCP. **Create the `RudpSession` synchronously in the callback** |
| `LocalPort` → `int` | real port (0 until started) |
| `ActiveConnectionCount` → `int` | current connections (basis for `MaxConnections`) |
| `Stop()` / `Dispose()` | stops the host; peers are notified of the disconnect (`NetManager.Stop(true)`) |

`MaxConnections` is enforced by **slot reservation at connection-request time**: a burst of requests in one polling batch cannot collectively overshoot the cap; excess requests are `Reject()`ed immediately (no `Accepted` fires for them). Slots are reclaimed on peer disconnect or channel `Dispose()`, including peers that vanish before becoming a channel. Wrong-key requests are rejected the same way. Default **1000** (was unlimited before 2026-11-10); server-side only. `MaxConnectionsPerIp` adds a per-remote-IP cap on top.

## `RudpMessageChannel`

The `IMessageChannel` a peer connection surfaces as:

| Member | Contract |
| --- | --- |
| `IsConnected` | current peer state |
| `SendAsync(ReadOnlyMemory<byte> payload, SendOptions? options = null, CancellationToken ct = default)` | hands the payload to the delivery method; **returns a faulted `ValueTask` on rejection** (peer gone, MTU guard, chunking violation) — never throws synchronously |
| `event MessageReceived` → `Action<ReadOnlyMemory<byte>>` | fires on the **polling thread**; the payload is valid **only inside the callback** — the pipeline copies it into a pooled buffer there and deserializes later on the session's dispatch worker (2026-11-10), so do not hold the span either |
| `Dispose()` | client-side: also tears down the internal host (polling thread + NetManager). Server-side: frees the connection slot only — the host belongs to the listener |

### Threading model

- **One dedicated polling thread per host** (listener or connector), regardless of connection count; drains `PollEvents()` at **1 ms while events keep coming**. A connected host that stays event-free for **100 cycles (~100 ms) backs off to a 5 ms cap**; a host with **zero channels** polls at **15 ms**; any receive, connect, disconnect or latency update returns it to 1 ms immediately (2026-11-11; the connected-quiet 5 ms tier is new — it was a fixed 1 ms before). **Sends are unaffected by the cadence** — LiteNetLib triggers its own update/send path, so the interval only bounds inbound drain latency. **Not configurable**, and `UnsyncedEvents` is deliberately not exposed (a callback on the socket thread would freeze every connection if your code blocked once).
- Your handlers run on the pipeline's per-session dispatch queues, so slow app code never blocks the polling thread; **deserialization also runs there** (not on the polling thread) — but never block inside `MessageReceived`-driven code paths that still run on it.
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
| `MaxConnections` | `1000` | server-side cap with **slot reservation at request time**; excess/wrong-key requests `Reject()`ed silently; slots reclaimed on disconnect/dispose, including peers that die before becoming a channel. **Default changed from `null` (unlimited) to `1000` (2026-11-10)** — assign `null` for unlimited |
| `ConnectionAttemptsPerSecond` | `null` | **new (2026-12-01)** — per-remote-IP **connection-attempt** rate (attempts/second); the rate axis next to `MaxConnectionsPerIp`. Refused **before a slot is booked**, so connect/drop churn cannot cycle the budgets. Burst = `ceil(rate)`; refusals surface as `communication.connect.rejected` reason `rate_limited_per_ip`. `null` = no limit; `0`/negative/NaN/`Infinity` throw. One attempt = one token (retries included) — a low rate can refuse your own reconnect loop. Server side only |
| `MaxConnectionsPerIp` | `null` | **new (2026-11-10)** — per-remote-IP concurrent-connection cap (IPv4-mapped IPv6 normalized to IPv4). Stops one host from consuming the whole `MaxConnections` budget. `null` = no per-IP limit; server-side only |
| `AllowInsecurePlaintextDefaults` | `false` | **new (2026-11-10)** — explicit escape hatch: allow starting a server with **no `Tls` and the public default `ConnectionKey`**. Leaving it `false` makes `RudpListener.Start` throw instead of silently serving a plaintext server on a public constant key |
| `MaxPendingReliablePackets` | `2048` | **new (2026-11-10)** — per-peer LiteNetLib reliable-queue depth cap (packets, the only unit LiteNetLib exposes). Reliable sends (`ReliableOrdered`, `ReliableUnordered`) attempted while the queue is at the cap fail **locally**: that message is isolated (`SendFailed`), the session stays up. `Unreliable`/`ReliableSequenced` are unaffected (the latter keeps only its last packet). `null` disables the check. This is the enforced bound against unbounded growth toward a slow peer |
| `MaxFragmentsCount` | `null` → derived ≈3503 (≈4.2 MB) | **new (2026-11-10)** — applied to `NetManager.MaxFragmentsCount`, the reassembly ceiling **below** the pipeline's `MaxFrameLength` check. `null` derives the bound from the 4 MB frame budget, so the ~90 MB LiteNetLib default is no longer the deployed behaviour. **Raise it explicitly if you raise `MessageQueueOptions.MaxFrameLength` above 4 MB** — otherwise the peer's oversized message is dropped during reassembly. Values above 65535 are pointless (the wire fragment counter is 16-bit) |
| `MaxConcurrentHandshakes` | `ProcessorCount * 2` | **new (2026-11-10)** — cap on concurrent DTLS handshakes; a handshake that finds no free permit is **rejected immediately** — the peer is disconnected and no queue is formed (a client sees `ConnectAsync` fail), so a connect flood cannot stack reservations (`HandshakeTimeout` still applies to admitted handshakes). They run on dedicated long-running threads (not the thread pool), so a flood of slow handshakes cannot starve pool threads. `null` = `ProcessorCount * 2`; only meaningful with `Tls` |
| `DisconnectTimeout` | 5000 | ms of silence before the peer is declared dead — on UDP this is the **only** half-open signal; `<= 0` refused. Not a heartbeat: app pings remain your job |
| `ConnectTimeout` | `null` (≈5 s) | bounds the client connect attempt against black-holed hosts |
| `ConnectionKey` | `"DS_Communication.RUDP"` | accept filter (`AcceptIfKey`): server accepts only matching requests. `null`/empty refused. **The default is a public constant** — replace on public networks (a filter, not authentication). Since 2026-11-10 a server with **no `Tls` and this default key refuses to start** (`RudpListener.Start` throws; opt in with `AllowInsecurePlaintextDefaults = true`) |
| `IPv6` | `false` | also bind an IPv6 socket |
| `Crc32cEnabled` | `false` | per-packet CRC32c (4 bytes): corrupted/forged packets dropped **before protocol processing** (bogus connect requests never reserve slots). Detection only — keyless CRC, an active attacker can recompute. **Both ends must match (wire-incompatible)** |
| `Tls` | `null` (plain) | `RudpTlsOptions` — DTLS 1.2; **both ends must match (wire-incompatible)** |

Invalid values (non-positive `DisconnectTimeout`, null/empty `ConnectionKey`, `0`/negative on the new caps) throw at set time.

## DTLS 1.2 — `RudpTlsOptions`

Handshake runs over the established UDP channel before the `IMessageChannel` is handed out; failure or `HandshakeTimeout` expiry disposes the connection and frees the slot (client sees connect failure). No BouncyCastle type ever appears in the API.

| Option | Effect |
| --- | --- |
| `ServerCertificate` | server-only; `X509Certificate2` **with private key**, RSA-2048+ or ECDSA P-256. A non-RSA/ECDSA key fails every handshake (internal `NotSupportedException`). Since 3.4.1 `RudpListener.Start` checks it first: null → `InvalidOperationException`, no private key → `InvalidOperationException`, expired (`NotAfter` in the past) → `InvalidOperationException` |
| `RemoteCertificateValidation` | client-only; `delegate bool RudpRemoteCertificateValidation(byte[] serverCertificateDer)`. **Unset with no `TargetHost` validation → every connection refused (fail-closed)**; set either this (pinning, recommended) or `TargetHost` name matching. Pinning helper: `RudpTlsOptions.GetSha256Fingerprint(der)` (hex, colon-separated) compared to a known value |
| `TargetHost` | client-only; SAN/CN name match. Name-only matching requires `AllowNameOnlyCertificateMatch = true` (opt-in since 2.7.0; certificate expiry checks stay enforced even when opted in) |
| `HandshakeTimeout` | default 15000 ms — slowloris defense |
| `MaxPendingRecords` | **new (2026-11-10)** — cap on the inbound DTLS record queue (default `256`). The polling thread enqueues and the session pump drains; overflow fails closed with `DisconnectReason.FlowControl` |
| `MaxPendingBytes` | **new (2026-11-10)** — byte cap on the same queue (default `1048576` = 1 MB). Whichever cap is hit first disconnects with `FlowControl` |

### Chunking rule under DTLS

Payloads over 16,381 bytes are chunked+reassembled **only for `ReliableOrdered`** (hard cap 64 MB; oversized inbound is fail-closed). Other methods over 16,381 B: the send faults with `ArgumentException` and the session closes with `Error`.

Known DTLS limits (2026-11-10, unchanged by the hardening batch): the 64 MB envelope-reassembly ceiling is an internal constant — there is **no** `RudpTlsOptions.MaxMessageLength`; encryption of large messages is synchronous (BouncyCastle), so one big payload occupies that session's send path; `SecureRandom` is still created per connection (sharing needs a transport-level lease because BouncyCastle documents no thread-safety guarantee). Keep messages moderate and split large payloads in the application.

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
| `SendRejectedException` | `SendAsync` on a saturated peer | `RudpTransportOptions.MaxPendingReliablePackets` reached — that message is isolated (`SendFailed`), **the session stays connected**; catch it per message |
| `ArgumentOutOfRangeException` | option setters | non-positive `DisconnectTimeout`; `MaxConnections`/`MaxConnectionsPerIp`/`MaxPendingReliablePackets`/`MaxFragmentsCount`/`MaxConcurrentHandshakes` at `0` or below; `ConnectionAttemptsPerSecond` at `0`, negative, NaN or infinity |
| `InvalidOperationException` | `RudpListener.Start` | already started; **bind failure** (port in use); **insecure plaintext defaults** (no `Tls` + default `ConnectionKey` + `AllowInsecurePlaintextDefaults = false`); **unusable TLS certificate** (`ServerCertificate` null / no private key / expired — 3.4.1, thrown before binding) |

(Shared-layer throws apply unchanged — see `communication-shared`.)

### Faulted sends → channel errors (the important RUDP distinction)

`RudpMessageChannel.SendAsync` **never throws synchronously** — rejections come back as a faulted `ValueTask`, which the pipeline escalates:

| Situation | Behavior |
| --- | --- |
| **MTU guard**: payload > peer max single-packet size with `Sequenced`/`ReliableSequenced`/`Unreliable` | send faults (`ArgumentException`) **and session disconnects with `Disconnected(Error)`**; the exception is preserved in `DisconnectedEventArgs.Exception` |
| **Chunking violation** (under DTLS): payload > 16,381 B with a method other than `ReliableOrdered` | same escalation as the MTU guard |
| Peer already disconnected | send faults (`InvalidOperationException`); session disconnect follows |
| Per-peer reliable queue at `MaxPendingReliablePackets` | that send is isolated (`SendFailed`), **session stays connected** — the app decides whether to slow down or drop the peer |
| With plain `SendAsync` (no flush) | the exception is **unobservable** — the `Disconnected(Error)` event is the only signal |

### Disconnect semantics

| Trigger | Result |
| --- | --- |
| 5 s silence (default) | `Disconnected(Timeout)` — the only half-open signal on UDP |
| Peer closed (`RemoteConnectionClose`) | `Disconnected(Remote)` |
| Peer called disconnect (`DisconnectPeerCalled`) | `Disconnected(Local)` |
| Any other LiteNetLib reason | `Disconnected(Error)` |
| Receive path above `MaxPendingMessages` bounded wait | `Disconnected(FlowControl)` (fail-closed) — `Exception` carries the cap that was exceeded |
| DTLS inbound record queue above `MaxPendingRecords`/`MaxPendingBytes` | `Disconnected(FlowControl)` (fail-closed) — `InvalidOperationException` names both caps and the offending record size, and is latched with the reason, so it survives racing the pipeline's own flow-control path |
| DTLS receive pump hits an unexpected exception | `Disconnected(Error)` — the pump fails closed instead of leaving a half-alive session |
| Excess or wrong-key connect request | silently `Reject()`ed — **no `Accepted` fires** |
| Oversized inbound (reassembled > 64 MB) | fail-closed: connection dropped |
| Handshake failure/timeout (DTLS) | channel disposed, slot freed, accepting continues (client: connect `false`) |

## Wrong usage → symptom → fix

| Wrong usage | Symptom | Fix |
| --- | --- | --- |
| Creating the `RudpSession` outside `Accepted` (posting the channel elsewhere) | first messages **silently lost** — no buffering before the pipeline attaches | create the session synchronously inside `Accepted` |
| No `Accepted` subscriber attached when a peer connects (or subscribing much later) | the accepted peer is disposed at once — client connects, then drops; server Trace shows one `no Accepted subscriber` warning per second | subscribe before/inside `Start`; the listener reads the latest subscriber per accept, so a later subscription picks up the next peer |
| Expecting `MessageQueueOptions.Streams` (streaming) to work over RUDP | `ArgumentException` at session construction | streaming needs the byte-stream framing — use TCP or IPC for bulk transfer (2026-11-30) |
| Big payloads on `Unreliable`/`Sequenced`/`ReliableSequenced` | send faults + **session dies with `Error`** — self-DoS | keep them small; use `ReliableOrdered`/`ReliableUnordered` for large messages; app-side size caps |
| `catch (ArgumentException)` around plain `SendAsync` for the MTU guard | dead code — never executes | observe `SendAndFlushAsync`, and handle the `Disconnected(Error)` event |
| Blocking inside `MessageReceived` callback code | the host's single polling thread stalls → **all** its connections freeze | never block; the pipeline already queues for you |
| Public server with default `ConnectionKey` and no TLS | **`RudpListener.Start` throws** `InvalidOperationException` | set `Tls`, change the key, or opt in with `AllowInsecurePlaintextDefaults = true` (still not authentication) |
| Sending reliably to a peer that stopped reading | reliable queue hits `MaxPendingReliablePackets`; those sends fail locally | observe `SendFailed`/`SendAndFlushAsync`, then throttle or drop the peer in app code |
| Expecting `MaxFrameLength` to bound reassembly memory | the derived default (≈4.2 MB) bounds it, but raising `MaxFrameLength` without raising `MaxFragmentsCount` drops large messages during reassembly | raise both together, or set `MaxFragmentsCount` explicitly |
| Expecting CRC32c to provide confidentiality/authenticity | false security — keyless CRC detects corruption only | DTLS (or VPN) for confidentiality; pin certificates |
| `Crc32c`/`Tls` enabled on one end only | wire-incompatible — connection fails | identical settings both ends |
| Replacing `DisconnectTimeout` with "heartbeat handles it" | dead peers linger 5 s+ | app ping + explicit `Disconnect()` on ping timeout; `DisconnectTimeout` is the transport backstop |
| Concurrent `ConnectAsync` on one connector | unprotected in-flight attempts | sequential or fresh instance |
| Reusing `connector.Channel` after a failed retry | stale disposed channel | use only after `true` (nulled at attempt start) |

## Advanced

- **Polling internals**: 1 ms `PollEvents()` drain while events keep arriving; a connected host with 100 quiet cycles (~100 ms) drops to a **5 ms cap**; a host with no channels polls at 15 ms (2026-11-11). Sends do not depend on this cadence — LiteNetLib triggers its own update/send path, so only inbound drain latency is affected. One thread per host, connection count irrelevant. Handshakes (connection key, DTLS) gate the channel before `Accepted`/`Channel` surface it, and their concurrency is bounded by `MaxConcurrentHandshakes` on dedicated threads.
- **Slot lifecycle**: reserved at request time → consumed on accept → freed on `Disconnected` or channel `Dispose()`, **including peers that die before becoming a channel** (fixed 2026-11-10 — previously leaked, making cap exhaustion unrecoverable); connection-flood attacks cannot wedge the cap (regression-tested: non-completing attackers' slots return after `DisconnectTimeout`).
- **Heartbeat/reconnect for UDP**: same canonical loop as the shared skill, but remember disconnect detection = silence. A ping interval comfortably below `DisconnectTimeout` (e.g. 1–2 s) keeps idle sessions alive *and* detects death quickly. Server-side reconnect: token-in-first-message + player registry swap (see shared skill).
- **Production checklist (RUDP-specific)**: app-specific `ConnectionKey` on public networks (no TLS + default key now refuses to start); `MaxConnectionsPerIp` for per-host fairness and `ConnectionAttemptsPerSecond` when connect/drop churn is a concern; `Crc32cEnabled` for corruption screening; DTLS with certificate **pinning** for confidentiality; lower `MaxFragmentsCount` near your frame size; keep `AllowNameOnlyCertificateMatch` off unless you understand the MITM trade-off; sanitize exception text in logs; enforce app-level payload size caps to avoid MTU-guard self-disconnects.
- **Session-level tuning**: same `MessageQueueOptions` as TCP (see `communication-shared`), but note the RUDP-specific semantics: `InlineDispatch` is **ignored** (the shared polling thread forces queue dispatch), the receive path enforces the `MaxPendingMessages` cap with `FlowControl` disconnect — raise the cap or speed up handlers if you see `FlowControl` closes — and **payload compression (`CompressionEnabled`, 2026-11-30) cannot be used here**: RUDP frames inside LiteNetLib (`IMessageChannel`), so the pipeline has no length prefix to flag; the session constructor throws `ArgumentException` if it is enabled. **Streaming (`MessageQueueOptions.Streams`, 2026-11-30) is unsupported for the same reason** — it needs the byte-stream framing and is refused at construction with `ArgumentException`; move bulk payloads over TCP or IPC instead.

## Related skills

- `communication-shared` — sessions, pipeline, converter/handler, framing, tuning, disconnect semantics.
- `communication-tcp` — reliable stream transport with SslStream TLS.
- `communication-ipc-stream` — same-machine named-pipe transport with the same session contract.
