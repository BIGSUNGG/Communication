# DS_Communication

Connection-oriented transport layer library for .NET. It provides **Session**, **Channel**, **Framing**, and **Pipeline**, and leaves serialization entirely to the application via the `IMessageConverter` interface — the library ships no built-in serializer (pair it with [DS_MessageProtocol](https://github.com/BIGSUNGG/DS_MessageProtocol) or any `IBufferWriter<byte>`-based formatter). Targets **.NET Standard 2.1** and is Unity compatible.

Three transports are implemented today:

- **TCP** — `NetworkStream`/`SslStream` byte streams with 4-byte little-endian length-prefix framing. Optional TLS via `SslStream`, including mutual TLS (`RequireClientCertificate`) and live certificate rotation (`TcpListener.RotateCertificate`).
- **RUDP** — reliable/unordered/sequenced delivery over UDP (LiteNetLib 2.1.4, hidden behind library-owned types). Optional DTLS 1.2 (BouncyCastle) and optional CRC32c packet integrity.
- **IPC.Stream** — same-machine inter-process messaging over named pipes (`System.IO.Pipes`) and Unix domain sockets (`UdsConnector`/`UdsListener`, Linux/macOS/Windows AF_UNIX). Windows serves concurrent connections per pipe name; Unix allows one active pipe instance per name (platform limit) — use UDS there for concurrent servers.

Sister projects: **DS_MessageProtocol** (serialization) and **DS_RPC** (distributed RPC, built on both).

## Packages

| Package | Contents | Dependencies |
| --- | --- | --- |
| `Communication.Shared` | `Session`/`ISession`, `MessagePipeline`, `IByteChannel`/`IMessageChannel` contracts, `LengthPrefixFramer`/`LengthPrefixFrameReader`, `SendOptions`, `DisconnectReason` | none |
| `Communication.Network.TCP.Shared` | `TcpSession`, `StreamByteChannel`, `TcpTransportOptions`, `TcpTlsOptions`, `SocketKeepAliveOptions` | Shared |
| `Communication.Network.TCP.Server` | `TcpListener` accept loop | TCP.Shared |
| `Communication.Network.TCP.Client` | `TcpConnector` connect | TCP.Shared |
| `Communication.Network.RUDP.Shared` | `RudpSession`, `RudpMessageChannel`, `RudpSendOptions`/`RudpDeliveryMethod`, `RudpTransportOptions`, `RudpTlsOptions` (internal LiteNetLib/BouncyCastle hosts) | Shared, LiteNetLib 2.1.4, BouncyCastle.Cryptography 2.7.0 |
| `Communication.Network.RUDP.Server` | `RudpListener` accept loop | RUDP.Shared |
| `Communication.Network.RUDP.Client` | `RudpConnector` connect | RUDP.Shared |
| `Communication.IPC.Stream` | `IpcConnector`, `IpcListener`, `IpcSession`, `NamedPipeByteChannel`, `IpcTransportOptions`, `IpcListenerOptions` (named pipes) + `UdsConnector`, `UdsListener`, `UdsSocketByteChannel`, `UdsListenerOptions`, `UdsPeerCredentials` (Unix domain sockets, 3.0.0+) | Shared |

## Installation

```console
dotnet add package Communication.Shared
dotnet add package Communication.Network.TCP.Server   # TCP server apps
dotnet add package Communication.Network.TCP.Client   # TCP client apps
dotnet add package Communication.Network.RUDP.Server  # RUDP server apps
dotnet add package Communication.Network.RUDP.Client  # RUDP client apps
dotnet add package Communication.IPC.Stream            # same-machine IPC apps (server or client)
```

Install only the side you need; `Server` and `Client` each pull in the matching `.Shared` package transitively. LiteNetLib and BouncyCastle are referenced only by `Communication.Network.RUDP.Shared` and their types never appear in the public API.

## Quick Start

A converter and a handler are all you write. Serialization format is your choice — the example uses JSON for brevity.

```csharp
using System.Buffers;
using System.Text.Json;
using Communication.Shared.Messages;
using Communication.Shared.Sessions;

public sealed class ChatMessage { public string Text { get; set; } = ""; }

// Injected by the app — the library has no built-in serializer.
public sealed class JsonChatConverter : IMessageConverter
{
    public void Serialize(object message, IBufferWriter<byte> writer) =>
        writer.Write(JsonSerializer.SerializeToUtf8Bytes(message, message.GetType()));

    public object Deserialize(ReadOnlySpan<byte> message) =>
        JsonSerializer.Deserialize<ChatMessage>(message) ?? new ChatMessage();
}

// Type-registered synchronous dispatcher.
public sealed class ChatHandler : MessageHandler
{
    public ChatHandler(ISession session) : base(session) =>
        Register<ChatMessage>(m => Console.WriteLine($"recv: {m.Text}"));
}
```

### TCP server + client

```csharp
using System.Net;
using Communication.Network.TCP;
using Communication.Shared.Sessions;

// Server — the accept loop hands out channels; the app creates sessions.
using var listener = new TcpListener(IPAddress.Any, 32000);
listener.Accepted += channel =>
{
    var session = new TcpSession(channel, new JsonChatConverter(), s => new ChatHandler(s));
    session.Disconnected += (_, e) => Console.WriteLine($"peer left: {e.Reason}");
};
listener.Start(new TcpTransportOptions { MaxConnections = 1000 });

// Client — ConnectAsync returns bool; the channel is exposed afterwards, session is the app's.
var connector = new TcpConnector();
if (!await connector.ConnectAsync("127.0.0.1", 32000)) return;

using var client = new TcpSession(connector.Channel!, new JsonChatConverter(), s => new ChatHandler(s));
client.Disconnected += (_, e) => Console.WriteLine($"disconnected: {e.Reason}");

await client.SendAndFlushAsync(new ChatMessage { Text = "hello" }); // waits until written to the wire
```

### RUDP server + client

```csharp
using System.Net;
using Communication.Network.RUDP;
using Communication.Shared.Sessions;

// Server — same ownership rule as TCP: the app creates sessions in Accepted.
// Accepted channels are IMessageChannel; create the session synchronously inside
// the callback (message channels do not buffer messages received before you subscribe).
using var listener = new RudpListener(IPAddress.Any, 32000);
listener.Accepted += channel =>
{
    var session = new RudpSession(channel, new JsonChatConverter(), s => new ChatHandler(s));
    session.Disconnected += (_, e) => Console.WriteLine($"client left: {e.Reason}");
};
listener.Start(new RudpTransportOptions { MaxConnections = 100, ConnectionKey = "my-app-key" });
Console.WriteLine($"listening on {listener.LocalPort}");

// Client
var connector = new RudpConnector();
if (!await connector.ConnectAsync("127.0.0.1", 32000,
        new RudpTransportOptions { ConnectionKey = "my-app-key" })) return;

using var client = new RudpSession(connector.Channel!, new JsonChatConverter(), s => new ChatHandler(s));

// Per-message delivery — pass RudpSendOptions (shared instances, zero allocation).
// Omitting options sends as ReliableOrdered.
await client.SendAsync(new ChatMessage { Text = "chat" }, RudpSendOptions.ReliableOrdered);
await client.SendAsync(new ChatMessage { Text = "!" },  RudpSendOptions.Unreliable);
await client.SendAndFlushAsync(new ChatMessage { Text = "final" }); // default: ReliableOrdered
```

Runnable end-to-end samples live in [`Sandbox/Chat.TCP`](Sandbox/Chat.TCP/) and [`Sandbox/Chat.RUDP`](Sandbox/Chat.RUDP/) (both support a `--selftest` in-process round-trip mode). TCP-specific behavior is detailed in [TCP.md](TCP.md), RUDP in [RUDP.md](RUDP.md).

## Features

### Session lifecycle

- Connectors/listeners only open channels (`ConnectAsync` → `bool`, then `Channel`; `Accepted` event). The **application creates every session** (`new TcpSession(channel, converter, handlerFactory)`), injecting converter, handler factory, and queue options (ADR 0006).
- Disconnect is observed through exactly one event: `Session.Disconnected` with `DisconnectReason` — `Local`, `Remote`, `Error`, `Timeout`, or `FlowControl`. `DisconnectedEventArgs.Exception` is non-null for `Error`, for `FlowControl` on **every** path (pipeline receive cap, and a transport-raised cap such as the DTLS inbound queue — its message names the cap and the offending record size), and for TCP-path `Timeout`; a clean close carries `null`, and whichever producer latches the disconnect first supplies the same reason-plus-exception pair. Fires exactly once per session; a subscriber added after the disconnect is replayed once immediately, so late subscription can never miss it. Subscriber exceptions are isolated.
- `session.Disconnect()` and `Dispose()` produce `Disconnected(Local)`. Sending on a disconnected (or not-yet-attached) session returns an already-faulted `Task` — it never throws synchronously and never silently drops.
- **No heartbeat.** After `Disconnected`, the app creates a new session and implements ping/keep-alive at the application level; the *retry policy* (backoff, jitter, cap, attempt limit) is the library's job — see [Reconnect policy](#reconnect-policy). TCP keep-alive is **on by default** (60 s idle, 15 s interval, 4 retries) so the OS reaps dead peers, and the three values are mapped through the managed socket options on every platform (3.4.0 — earlier builds passed Windows option numbers on Unix and the tuning was silently dropped there); a live-but-idle connection is unaffected, and keep-alive says nothing about application health.
- **Read-only aggregates on the session** — `ISession.SentCount`, `ReceivedCount`, `SendFailedCount`, `DroppedCount`, `PendingMessages`, `PendingBytes` (default interface implementations returning 0, so custom `ISession` implementations keep compiling). Same numbers drive the metrics below.

### Serialization injection (`IMessageConverter`)

- `void Serialize(object message, IBufferWriter<byte> writer)` — writes into pooled buffers; no per-message `byte[]` on the send path.
- `object Deserialize(ReadOnlySpan<byte> message)` — span is valid only for the call.
- You own the format and its safety: never use type-selecting serializers (`BinaryFormatter`, `TypeNameHandling.All`, …) on untrusted input. See [Security](Document/04-Guides/Security.md).

### Framing and frame limits (byte channels)

- Wire format: 4-byte little-endian length prefix + payload (`LengthPrefixFramer`).
- `MessageQueueOptions.MaxFrameLength` (default **4 MB**, absolute ceiling 64 MB) — oversized frames are isolated on send and rejected with an `Error` disconnect on receive. Message channels (RUDP) enforce the same limit before deserialization.
- The receive buffer grows only with actually accumulated bytes (never pre-allocates from a declared length), defending against memory-amplification attacks. `MessageQueueOptions.InitialReceiveBufferSize` (default **16 KB** per connection) sets the starting size; the buffer shrinks back after a large frame and its pooled array is returned on dispose.
- `MessageQueueOptions.FrameTimeout` (default **30 s**, from the first byte of a frame) — an incomplete frame disconnects with `DisconnectReason.Timeout` (slowloris defense). Fully idle connections are not affected; heartbeat remains an app concern. `MessageQueueOptions.IdleTimeout` (default **`null`** = off) adds the absolute-silence deadline: set it (together with an app heartbeat) to reap connections that connect and never send. Both are capped at `MessageQueueOptions.MaxTimeoutLimit` (`uint.MaxValue - 1` ms ≈ 49.7 days, the largest delay the timer API accepts); a larger value throws `ArgumentOutOfRangeException` when set, instead of failing `CancelAfter` inside the receive loop and disconnecting the connection (3.4.2).

### Send queue, backpressure, and coalesce batching

- Sends are queued; at `MessageQueueOptions.MaxPendingMessages` (default **10,000**) the sender asynchronously waits for space — no drops, no exceptions.
- **`MessageQueueOptions.MaxPendingBytes`** (default **`null`** = unlimited, behavior unchanged) caps the *serialized* bytes sitting in the send queue. Reserving happens before the message enters the queue, so an over-budget send is isolated instead of waited for: `SendAndFlushAsync` throws `SendRejectedException`, fire-and-forget `SendAsync` drops just that message, and the session stays connected. Accounting is interlocked — concurrent senders never leave the residual negative, and completion, rejection (isolation), cancellation of the send itself (pipeline cancel/dispose), transport failure, and dispose paths all release their reservation exactly once, so a failed or cancelled in-flight send never leaves a residual behind. A caller flush-token cancellation keeps the message queued, so its reservation stays held until that message is sent or retired. `MaxPendingBytes` is `init`-only (set it when constructing the options) and budget mode serializes on the caller's thread (the byte cost must be known up front); RUDP still measures only the pipeline payload, since LiteNetLib does not expose wire bytes.
- Byte-channel sends are coalesced: queued frames are batched into a single channel write up to `CoalesceLimitBytes` (default **65,536** bytes; a batch may overshoot by at most one frame).
- A failing serialization or length check isolates only that item — its `SendAndFlushAsync` faults, slots are returned, and the send loop keeps running. A send failure never tears down the session.
- **`MessagePipeline.SendFailed`** (`EventHandler<SendFailureEventArgs>`, `args.Error`) reports each isolated outbound message — serialization failure, empty/over-limit payload, or a transport refusal (e.g. the RUDP per-peer reliable queue at its cap). Without it a fire-and-forget `SendAsync` failure is invisible; `SentCount`, `SendFailedCount`, and `DroppedCount` expose the same picture as counters.
- `SendAndFlushAsync` completes only after the message is on the wire; `SendAsync` is the fire-and-forget queueing path.

### QoS: priority, anti-starvation, category budgets (3.1.0, opt-in)

- **Default is still one FIFO.** `MessageQueueOptions.PriorityLevels` defaults to **1** and `CategoryByteBudgets` to **`null`**, so nothing about queue order, accounting, or allocation changes until you opt in.
- **Priority** rides on `SendOptions` (the per-send object you already pass): `Priority` (default `0`, higher is more urgent) and `Category` (default `null`). With `PriorityLevels = N` the queue serves the non-empty levels **round-robin** — highest first, one level at a time, wrapping from level `0` back to the top — and keeps FIFO **within** a level. A `Priority` outside `0..N-1` is refused at enqueue with `ArgumentOutOfRangeException` — a priority the pipeline would silently ignore is worse than a refusal, so raising priority requires raising `PriorityLevels` too (`MaxPriorityLevels` = 16).
- **No permanent starvation, at any level count.** `PriorityAntiStarvationBurst` (default **16**) is the per-turn width of that rotation: a level serves up to N messages, then the next lower non-empty level gets a turn, and level `0` closes the cycle with one message. Any message therefore waits behind at most `(PriorityLevels - 1) × N` messages from other levels (plus the FIFO backlog of its own level) — `N + 1` at two levels, and the same bound at three or more, so **intermediate priorities cannot be starved** either. `0` opts into strict priority instead (the highest non-empty level always wins and low levels can starve — an explicit choice, not a default).
- **Category budgets** (`CategoryByteBudgets`, `init`-only) cap queued bytes per `SendOptions.Category` through the exact same reserve/isolate/release path as `MaxPendingBytes`: an over-budget send is isolated (`SendAndFlushAsync` throws `SendRejectedException`, fire-and-forget drops that one message, session stays connected) and is counted as `communication.messages.dropped{reason=category_budget}`. Uncategorized messages bypass category budgets. Enabling either budget moves serialization to the caller's thread (the byte cost must be known before queueing).

### Payload compression (3.1.0, opt-in)

- `MessageQueueOptions.CompressionEnabled` (default **`false`**) compresses large frame bodies with BCL `BrotliStream` (`CompressionLevel.Fastest`) **in the pipeline**, not in the transport — every byte channel (TCP, IPC, UDS) gets it with no transport change, and `IMessageChannel` transports (RUDP, which frame themselves) refuse the option at construction with `ArgumentException`.
- **Compression is for the pipeline framing, not the transport:** the flag is the high bit of the existing 4-byte length prefix (`LengthPrefixFramer.CompressedFlag`). Valid lengths stay under 64 MB, so that bit is never set on an uncompressed frame — with compression off the wire bytes are **identical to 3.0.0** (`LengthPrefixFrameReader.LastFrameCompressed` reports the flag).
- `CompressionThresholdBytes` (default **512**) is a floor: smaller frames are never compressed, so short messages pay **no** CPU and lose **no** bytes. Above it, compression is used only when the result is actually smaller (already-compressed payloads pass through).
- **Decompression-bomb defense:** `MaxDecompressedFrameBytes` (default **4 MB**, ceiling 64 MB) caps one expanded frame, measured against the **actual decompressed byte count** rather than the rounded-up `ArrayPool` bucket it is decompressed into — so a limit of 1000 rejects 1001 and 1024 bytes while accepting exactly 1000. Exceeding it discards the partial result and closes the session with `DisconnectReason.Error` (`reason=decompression_bomb`); a corrupt stream is `decompression_error`, and a compressed-flagged frame arriving at a pipeline with compression off is `compression_unexpected` — never silently deserialized. Counters: `CompressedSendCount`, `DecompressedReceiveCount`, `communication.compression.sent|received|bytes_saved`.
- **Wire compatibility is opt-in on both ends:** a compressed frame is only exchanged between peers that both enabled compression. Measured cost/benefit (ADR 0016): at 512 B the wire shrinks to **21.7%**, at 4 KB to **2.8%**, at 64 KB to **0.2%**, for ~5–14 µs of Brotli per message.


### Streaming channel (3.2.0, opt-in)

- **Busy payloads that outgrow a message.** `MessageQueueOptions.Streams` (default **`null`**) turns on a stream layer: `await session.OpenStreamAsync("route")` returns an `IStreamHandle` whose `WriteAsync`/`ReadAsync` move arbitrary-length bytes **without going through the message queue**, or chunking them yourself. The peer gets `Session.StreamOpened` (equivalently `MessagePipeline.StreamOpened`).
- **Wire stays the message wire.** A stream frame is the same length-prefixed frame with a reserved bit (`LengthPrefixFramer.StreamFlag`, bit 30; bit 31 stays compression) and a 10-byte body header — so messages and streams share one connection, and two flag bits on one frame is a protocol violation that closes the session. **With streaming off the wire bytes are identical to 3.1.0** and `OpenStreamAsync` throws `NotSupportedException`.
- **Backpressure is real:** the receiver buffers at most `InitialWindowBytes` (default **256 KB**) per stream and returns credit as you consume, so a `WriteAsync` into a full window *waits* instead of growing memory. `MaxChunkBytes` (default **64 KB**) is how large one `Data` frame gets.
- **Bounds fail closed:** `MaxStreamBytes` (default **128 MB** per stream), `MaxTotalBytes` (default **64 MB** of unread buffered bytes across all streams) and `MaxConcurrentStreams` (default **16** inbound) abort the stream with a `StreamAbortedException` reason (`TooLarge`, `TooManyStreams`) instead of truncating — and the reset reaches the opener, so its pending `WriteAsync` fails with that reason instead of hanging (the connection stays up). `AllowedRoutes` (default **`null`** = all) is a receiver-enforced whitelist — an unlisted route is reset with `RouteRejected` and never reaches your code, and a `Data` frame for an unknown stream id is answered with `ProtocolError` (connection stays up). A cancelled `WriteAsync` sends nothing and gives its credit back, so the stream stays writable.
- **Graceful and abrupt ends are distinct:** `CompleteAsync()` half-closes the sending direction (reads on the other side keep working, `ReadAsync` returning `0` means *remote finished and you drained it*), `Abort()`/`Dispose()` of an unfinished stream resets both directions, and a disconnect fails every live stream with reason `Disconnected`. One read and one write may be in flight per direction — a concurrent second call throws `InvalidOperationException` rather than silently interleaving bytes.
- **Transports:** TCP and IPC (named pipe, UDS) — they are byte channels. RUDP frames its own messages, so **streaming is unsupported there and refuses loudly** (`ArgumentException` at pipeline construction), never silently.


### Inbound rate limit and reconnect circuit breaker (3.3.0, opt-in)

- **Per-connection receive budget.** `MessageQueueOptions.ReceiveRateLimit` (default **`null`**) installs two token buckets per connection — `MessagesPerSecond`/`MessageBurst` and `BytesPerSecond`/`ByteBurst` — checked as soon as a frame is complete and *before* decompression/deserialization. Buckets start full, so the burst size is the allowance for a normal spike, and idle time never banks more than the bucket. A frame that does not fit is refused whole (no partial token spend). **Compressed frames are billed at their decompressed size** (3.4.0): the wire length is checked first, the expansion delta is charged after inflating, and the inflate is capped by the remaining byte budget, so a 98-byte frame that would expand to 512 KB costs 512 KB (and is inflated at most as far as the budget allows). Byte budgets saturate at `int.MaxValue` (3.4.2), so a "practically unlimited" value can never wrap the decompression cap negative on runtimes whose float→int conversion wraps (Mono/.NET Framework). Stream frames are exempt: their inbound bytes are already bounded by the stream window.
- **Policy is explicit:** `ReceiveLimitPolicy.Drop` (default) discards just that frame, keeps the connection, and counts `communication.rate_limit.rejected{reason=messages|bytes, action=drop}` plus `messages.dropped{reason=rate_limit}`; `Disconnect` closes with `DisconnectReason.RateLimit` (exception included) and `action=disconnect`.
- **Reconnect circuit breaker.** `ReconnectPolicy.CircuitBreaker` (default **`null`**) opens after `FailureThreshold` (**5**) consecutive failures and stops *starting* attempts for `Cooldown` (**30 s**) — backoff lengthens the gap, a breaker actually rests. When the cooldown expires, exactly one half-open probe runs: success closes the circuit (`Reconnected`, `Attempt` 0), failure reopens it. `Attempt` counts real attempts only, `MaxAttempts` still caps them, and the open state is reported as `ReconnectPhase.CircuitOpen` with the remaining cooldown in `ReconnectState.NextDelay`. Instrumented as `communication.reconnect.circuit_opened` / `communication.reconnect.blocked`.
- **Default off means unchanged.** Both features add no objects, no metrics and no wire bytes when unconfigured; rollback probes pin a 200-message flood being fully accepted and a breaker-less retry loop producing no circuit states. Design and rejected alternatives: [ADR 0018](Document/05-Decisions/0018-rate-limit-and-circuit-breaker.md).

### Receive path

- Byte channels: EOF at a frame boundary → `Disconnected(Remote)`; mid-frame EOF or malformed length (≤ 0, over limit) → `Disconnected(Error)`.
- Message channels: payloads arrive with boundaries preserved (no framer); the transport callback only copies the payload into a pooled buffer and deserialization runs on the per-session dispatch worker, so a slow converter no longer blocks the RUDP polling thread. The over-limit pending-receive guard force-closes with `DisconnectReason.FlowControl` instead of accumulating without bound.
- Deserialized messages go to your `IMessageHandler`. Handlers are synchronous (`void HandleMessage(object)`); `MessageHandler` provides concurrent-safe `Register<T>()` and falls back to the most specific registered base type/interface. Handler exceptions are traced and isolated — the receive loop survives.
- `MessageQueueOptions.InlineDispatch` (default `false`) runs handlers directly on the receive loop for hot paths; the message-channel (RUDP) path always queues because receive callbacks share the transport's polling thread.

### Reconnect policy (`ReconnectingConnector<T>`, 2026-11-29)

- `ReconnectPolicy` is a value record: `InitialDelay` (**250 ms**), `MaxDelay` (**30 s**), `Multiplier` (**2.0**), `JitterFactor` (**0.2**), `MaxAttempts` (**`null`** = unlimited), `CircuitBreaker` (**`null`** = off). `NextDelay(attempt, random)` is a pure function — capped, jittered, clamped again so the cap is a hard ceiling — and rejects invalid policies with `ArgumentOutOfRangeException`. `MaxDelay` also cannot exceed `ReconnectPolicy.MaxDelayLimit` (≈49.7 days — the longest delay `Task.Delay`/`Timer` accept, `uint.MaxValue - 1` ms); the loop clamps to that limit and, if a runtime still rejects the wait, reports `Stopped` instead of faulting the task.
- `ReconnectingConnector<T>` owns the retry loop: waits a cancellable `NextDelay` per failure, resets `Attempt` to 0 on success, reports `StateChanged` (`Reconnecting` / `Reconnected` / `AttemptFailed` with `DisconnectReason` / `Stopped`), returns `null` on cancellation or `MaxAttempts` exhaustion, collapses concurrent `ConnectAsync` calls onto one loop, and `DisposeAsync` exits a 30-second wait immediately without throwing. Cancellation wins a race with a completing attempt: if it is observed before the loop takes ownership, the attempted connection is disposed and the call returns `null`; a cancel after hand-over does not undo the success. Because a joining call gets that same task, its own token cannot stop a loop it did not start — call `DisposeAsync` to break the wait.
- Out of scope by design: session re-establishment and application-state resend — those remain the app's (DS_RPC's) protocol. `Sandbox/Chat.RUDP --client` is the working example.

### Observability (`Meter("Communication")`, 2026-11-29)

- One static `Meter("Communication")` and one `ActivitySource("Communication")` for the whole library (not `EventSource`). Instruments are checked with `Instrument.Enabled` before any tag is built, so a process with no listener pays essentially nothing.
- Counters for messages/payload bytes/connect attempts/connect rejections/handshake failures, up-down counters for active sessions and queue depth (`direction=send|receive`), histograms for handshake and send duration, plus rate-limit rejections (`reason`, `action`) and circuit-breaker opens/blocks (3.3.0). Tags: `transport` (`tcp`/`rudp`/`ipc`), `session_id` (active sessions only), `reason`, `direction`, `action`.
- Existing `Trace` calls stay — metrics are an additional layer, not a replacement. Full instrument table, tag rules, and `MeterListener` / OpenTelemetry snippets: [Document/03-Reference/Observability.md](Document/03-Reference/Observability.md).

### Flow control

- Message-channel (RUDP) receive path counts slot-waits toward `MaxPendingMessages` and closes with `FlowControl` when exceeded. The byte-channel path applies backpressure by pausing reads. Either way, memory use stays inside declared limits.

## Security overview

Transport security is optional and opt-in, but the insecure *defaults* are no longer silent: a plaintext RUDP server on the public default key now refuses to start.

- **TCP TLS (`SslStream`)** — set `TcpTransportOptions.Tls` (`TcpTlsOptions`). The server sets `ServerCertificate`; the TLS handshake completes before the channel reaches `Accepted`/`Channel`. Client certificate validation defaults to OS policy; `TargetHost` and `RemoteCertificateValidation` allow overrides (never install an always-true callback). `HandshakeTimeout` defaults to 15 s (slowloris defense); failed/timed-out handshakes close the connection without affecting the accept loop. A TLS listener never downgrades: if the accept loop cannot read the active certificate (a connection accepted while `Stop()` is clearing it), that connection is closed — it is never handed to `Accepted` as a plaintext channel (3.4.2). `MinimumTlsVersion` is the handshake's *allowed protocol set*, not a floor (the name is historical): it defaults to TLS 1.2 + TLS 1.3 (TLS 1.3 is dropped only on a runtime whose `SslProtocols` enum lacks it), so TLS 1.3 is not silently disabled; setting `Tls12` alone pins TLS 1.2 and refuses 1.3, `Tls13` alone pins TLS 1.3; `CheckCertificateRevocation` is available but defaults to `false` — pinning makes revocation checks moot. If the OS TLS provider rejects TLS 1.3 while the runtime knows the flag, the handshake is retried once with TLS 1.2 on the same connection and the process uses TLS 1.2 from then on (one warning trace). **Mutual TLS and rotation (3.0.0, opt-in)**: `RequireClientCertificate = true` makes the server demand a client certificate (verified by `ClientCertificateValidation` or OS policy; fail-closed); `ClientCertificates` lets the connector present one. `TcpListener.RotateCertificate(cert)` swaps the server certificate at runtime — **new connections use the new certificate, existing connections keep the one they handshook with** — and refuses certificates without a private key, expired certificates, a stopped listener, or a listener without TLS. `CertificateExpiryWarningWindow` + `CertificateExpiringSoon` deliver a thumbprint-only expiry warning after a successful handshake (a throwing hook never fails the connection; nothing is reported unless you opt in). On the server, every handshake a peer certificate ends while `RequireClientCertificate` is on — a validation callback denying it, the certificate missing, or the default OS validation denying it — is counted as `client_certificate` (logs carry the thumbprint and `SslPolicyErrors`, never the subject), so the reason is the same whether the platform runs Schannel or OpenSSL; anything else is `tls_handshake` (`timeout` when the handshake timed out). On the client, `server_certificate` still requires a `RemoteCertificateValidation` denial — a default OS denial there is `tls_handshake`.
- **RUDP packet integrity (CRC32c)** — `RudpTransportOptions.Crc32cEnabled` (default `false`; **both ends must match** — wire-incompatible). Each packet carries a CRC32c checksum and checksum-violating packets (corrupted or forged) are discarded before protocol processing. Detection only: an unkeyed CRC can be recomputed by an active attacker; no confidentiality or authentication.
- **RUDP connection key** — `RudpTransportOptions.ConnectionKey` gates connection requests. The default value `"DS_Communication.RUDP"` is a public constant, so `RudpListener.Start()` now throws `InvalidOperationException` when there is no `Tls`, the key is still that default, and `AllowInsecurePlaintextDefaults` is `false` (the message names all three escape hatches). Replace the key per app on public networks — it is a filter, not authentication.
- **RUDP DTLS** — set `RudpTransportOptions.Tls` (`RudpTlsOptions`, BouncyCastle, DTLS 1.2). The handshake runs on the established connection before the channel is delivered. The client must provide pinning (`RemoteCertificateValidation`, e.g. via `RudpTlsOptions.GetSha256Fingerprint`, recommended) or `TargetHost` name matching — name matching alone now requires an explicit opt-in (`AllowNameOnlyCertificateMatch = true`, 2.7.0+; without it the certificate is rejected, and even when opted in the certificate validity period is enforced, since name-only matching cannot stop a self-signed MITM). With neither, the server certificate is rejected by default (fail-closed). Messages over 16,381 bytes travel only as `ReliableOrdered` (internal chunking, 64 MB reassembly ceiling). The server side validates its own certificate at `Start` (3.4.1, fail-closed): a null `ServerCertificate`, one without a private key, or an expired one throws `InvalidOperationException` **before** the UDP port is bound — previously the port opened and every peer was dropped inside the per-connection handshake.
- **Bounded resources (defaults, not extras)** — `MaxConnections` defaults to `1000` on TCP and RUDP; `MaxConnectionsPerIp` caps a single remote IP; `ConnectionAttemptsPerSecond` (default `null`) caps how often one address may *try* to connect, refused before a slot is booked so a connect-and-drop storm cannot churn the budget; `MaxConcurrentHandshakes` (default `ProcessorCount * 2`) bounds DTLS handshakes on dedicated threads; `MaxFragmentsCount` derives a ~4.2 MB reassembly ceiling from the frame budget by default (raise it together with `MaxFrameLength`); `RudpTlsOptions.MaxReassembledMessageLength` (default 4 MB) bounds the DTLS envelope reassembly; `MaxPendingReliablePackets` (default `2048`) bounds the per-peer reliable queue; `RudpTlsOptions.MaxPendingRecords`/`MaxPendingBytes` bound the DTLS inbound queue and fail closed with `FlowControl`, carrying an `InvalidOperationException` that names the cap and the oversized record.
- **IPC (same machine)** — `new IpcListener(pipeName, new IpcListenerOptions())` creates the pipe with `PipeOptions.CurrentUserOnly` (default `true`, Windows only) and can cap instances via `MaxInstances` (default unbounded). A pipe name is claimed cross-process through a lock file under `%TEMP%/ds-communication-ipc/<user>/`; on Unix that directory is `0700` and the lock file `0600` (3.4.1), and `Start` refuses rather than run with a claim another account could pre-create or read. The library still addresses the pipe **by name only** — a shared secret or peer-account check in the application protocol remains your job.
- **UDS (Unix domain socket, 3.0.0+)** — `new UdsListener(socketPath)` / `new UdsConnector().ConnectAsync(socketPath)` give the same `IByteChannel` → session → pipeline contract as named pipes, with concurrent servers per path on Linux/macOS and the same `IpcTransportOptions` (`ConnectTimeout`, `MaxConnections`). The path transport also works on Windows 10 1803+/Server 2019+ AF_UNIX, but Windows exposes neither socket file permissions nor peer UIDs: `SocketFilePermissions` has no meaning there and `RequiredPeerUserId` is refused by `Start` with `PlatformNotSupportedException` before bind (fail-closed). Reachability on Windows is decided by the **parent directory's ACL**, so `Start` also refuses until `UdsListenerOptions.AllowAnyLocalUser = true` (3.4.0) — bind under an account-private directory first, authenticate in the app, or use named pipes, whose same-user ACL covers that ground. Fail-closed by default: the socket file is `chmod`-ed to 0600 (`UdsListenerOptions.SocketFilePermissions`, failure aborts `Start`), an existing path is never deleted implicitly (`Start` throws instead — no hijacking of a live server's socket), and `RequiredPeerUserId` rejects connections from other users via `SO_PEERCRED`/`getpeereid`. Named pipes still work on Unix but the kernel allows one active instance per name there.

Details: [Document/04-Guides/Security.md](Document/04-Guides/Security.md) · TCP TLS: [TCP.md](TCP.md#security-tls-via-sslstream) · RUDP security: [RUDP.md](RUDP.md#security-crc32c-connection-key-and-dtls) · ADRs [0008](Document/05-Decisions/0008-tcp-tls-sslstream.md), [0009](Document/05-Decisions/0009-rudp-tls-dtls.md).

## Documentation

| Document | Contents |
| --- | --- |
| [TCP.md](TCP.md) | TCP usage and behavior — listener, connector, options, TLS, lifecycle, full example |
| [RUDP.md](RUDP.md) | RUDP usage and behavior — delivery methods, options, polling thread model, DTLS, full example |
| [Document/03-Reference/Public-API.md](Document/03-Reference/Public-API.md) | Full public API contract |
| [Document/03-Reference/Configuration.md](Document/03-Reference/Configuration.md) | Every option and default |
| [Document/03-Reference/Observability.md](Document/03-Reference/Observability.md) | Metrics — every instrument name, tags, `MeterListener`/OpenTelemetry subscription, RUDP byte-accounting limits |
| [Document/02-Architecture/Overview.md](Document/02-Architecture/Overview.md) | Architecture — layers, channels, pipeline ([Session](Document/02-Architecture/Session.md), [Pipeline](Document/02-Architecture/Pipeline.md), [Channel](Document/02-Architecture/Channel.md), [Handler](Document/02-Architecture/Handler.md)) |
| [Document/04-Guides/Getting-Started.md](Document/04-Guides/Getting-Started.md) | More usage patterns (reconnect policy, metrics subscription, keep-alive, heartbeat) |
| [Document/04-Guides/Security.md](Document/04-Guides/Security.md) | Converter safety constraints and production checklist |
| [Document/05-Decisions/](Document/05-Decisions/) | ADRs 0001–0014 — why the stack is shaped this way |

## Repository layout

| Path | Contents |
| --- | --- |
| `Source/` | The 8 library packages |
| `Test/Communication.Tests` | xUnit tests (`dotnet test`) |
| `Sandbox/Chat.TCP` | TCP chat sample (`--selftest`, `--tls-selftest`, `--stream-selftest`, `--compression-selftest` for in-process verification) |
| `Sandbox/Chat.RUDP` | RUDP chat sample (`--selftest`, `--tls-selftest`, `--bench`) |
| `Sandbox/Chat.IPC` | IPC.Stream chat sample (`--selftest` pipe, `--uds-selftest` Unix socket round-trip) |
| `Document/` | Documentation vault — entry point [Document/01-Overview/Home.md](Document/01-Overview/Home.md) |
| `Legacy/` | Archive of the previous stack; not maintained |

## Release

GitHub Actions (`nuget-publish.yml`): a `v*` tag publishes `Communication.Shared`, `tcp/v*` the three TCP packages, `rudp/v*` the three RUDP packages, and `ipc/v*` the IPC.Stream package (current version 3.0.0; the IPC package is not published yet).
