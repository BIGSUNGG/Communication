---
name: communication-shared
description: Shared layer manual for DS_Communication (Communication.Shared package) — sessions, MessagePipeline, MessageQueueOptions tuning, MessageHandler dispatch, IMessageConverter authoring and safety, IByteChannel/IMessageChannel contracts, length-prefix framing internals, disconnect reasons, backpressure/flow-control semantics, and custom transport authoring. Use when writing code against Communication.Shared types in a .NET/Unity project, implementing converters or handlers, tuning queue/frame options, diagnosing session disconnects and send failures, or building a custom channel on top of this library.
---

# DS_Communication — Shared Layer (Communication.Shared)

Complete manual for the transport-agnostic layer. Written for an agent consuming this library from another project. The transport-specific skills are `communication-tcp`, `communication-rudp`, and `communication-ipc-stream`; this file covers everything that is identical across transports.

## Overview

`Communication.Shared` (netstandard2.1, zero dependencies) holds the contracts and the one shared message path that every transport reuses:

- **`Session`/`ISession`** — what your application holds per connection: send API, disconnect observation.
- **`MessagePipeline`** — the single send/receive path: queue → serialize → (frame) → channel, and channel → (unframe) → deserialize → handler.
- **`IMessageConverter`** — your serializer. The library ships **no serializer**; converter choice defines both the wire format and the security posture.
- **`MessageHandler`/`IMessageHandler`** — synchronous per-type dispatch of received messages.
- **`IByteChannel`/`IMessageChannel`** — the I/O seams transports implement. Byte channels are boundary-less streams (pipeline + framer add boundaries); message channels preserve boundaries themselves.
- **`LengthPrefixFramer`/`LengthPrefixFrameReader`** — the 4-byte length-prefix framing used on byte channels.
- **`MessageQueueOptions`** — queue, backpressure, coalescing, and frame-limit tuning.
- **`SendOptions`/`DisconnectReason`/`DisconnectedEventArgs`** — small contracts shared by all stacks.
- **`SendFailureEventArgs`** — why one outbound message was isolated (raised through `MessagePipeline.SendFailed`).
- `SignalGate` is **public** (`Communication.Shared.Threading`) — custom transports may use it to wake their loops; a repeated `Signal()` never throws `SemaphoreFullException`. Dispose it with the transport.

### Namespaces

| Namespace | Types |
| --- | --- |
| `Communication.Shared.Channels` | `IByteChannel`, `IMessageChannel`, `SendOptions` |
| `Communication.Shared.Connection` | `DisconnectedEventArgs`, `DisconnectReason` |
| `Communication.Shared.Framing` | `LengthPrefixFramer`, `LengthPrefixFrameReader` |
| `Communication.Shared.Messages` | `IMessageConverter`, `IMessageHandler`, `MessageHandler`, `MessagePipeline`, `MessageQueueOptions`, `SendFailureEventArgs` |
| `Communication.Shared.Sessions` | `ISession`, `Session` |

### Architecture recap

```text
app message
  → Session.SendAsync → MessagePipeline: enqueue → serialize (IMessageConverter)
      → [byte channel: length-prefix frame + coalesce] → Channel.Write
  Channel read / MessageReceived
  → MessagePipeline: [unframe] → deserialize → Handler.HandleMessage (typed dispatch)
```

The pipeline also observes channel death: EOF, I/O errors, protocol violations, and timeouts all end in `Session.Disconnected`. **Library contracts you must respect:** the app creates sessions over channels the connectors/listeners hand out; the app owns reconnection, heartbeat, and authentication (none exist here); the app owns serialization (no built-in converter).

## Sessions — `ISession` / `Session`

You never derive from `Session` yourself (transports do: `TcpSession`, `RudpSession`). You construct one over a channel and use it through `ISession`.

### Member reference

| Member | Semantics |
| --- | --- |
| `SendAsync(object message)` | enqueue; completes when the message is queued for the send loop — **not** when it hits the wire |
| `SendAsync(object message, SendOptions? options)` | same with per-message options (RUDP delivery; ignored-on-TCP `SendOptions` is an empty marker) |
| `SendAndFlushAsync(object message, SendOptions? = null, CancellationToken = default)` | completes only when **this message has been written/sent**, and by then it is already counted in `SentCount`/`communication.messages.sent` — accounting precedes the flush notification, only the slot release follows it; already-cancelled token returns an already-cancelled Task without queueing |
| `Disconnect()` | local close → `Disconnected(Local)` |
| `IsConnected()` | false once disconnected **or** when the underlying channel reports disconnected |
| `Dispose()` | equals disconnect (the session owns and disposes pipeline + channel) |
| `event Disconnected` | raised **exactly once**; see below |

### `Disconnected` event semantics

```csharp
session.Disconnected += (_, e) =>
{
    // e.Reason: DisconnectReason { Local, Remote, Error, Timeout, FlowControl, RateLimit }
    // e.Exception: non-null for Error, for FlowControl on every path (pipeline receive cap or a
    // transport-raised cap, e.g. the RUDP DTLS inbound queue), and for TCP-path Timeout; null otherwise
};
```

Handlers are **isolated**: one that throws is reported through `Trace` and the remaining handlers still run — and when the raise came from the pipeline's own teardown, the teardown (`FailAll` on live streams, stopped state, receive loop) runs in a `finally` regardless (2026-12-01). A throwing handler can therefore never leave a pipeline that still looks connected and keeps queueing sends into a dead channel.

- Exactly once per session. A subscriber attached **after** the disconnect gets the final args replayed immediately, once per subscription — no subscriber can miss the event regardless of subscription timing.
- Each subscriber is invoked in isolation: a throwing subscriber is traced and skipped; the rest still run.
- Raised **after** teardown — handlers observe an already-disposed session.

### Send-failure contract (never a synchronous throw)

- Sending on a disconnected/disposed session returns a **faulted Task** (`InvalidOperationException` "Cannot send: the session is disconnected."). On a session whose pipeline was never attached (library-internal misuse) the fault message is "The session has no attached pipeline." If you ignore the returned Task the failure is silent — `await`, or use `SendAndFlushAsync` when delivery matters.
- **Backpressure, not drops**: a full send queue makes `SendAsync` asynchronously wait for space (bounded by `MaxPendingMessages`). No drops, no unbounded growth, no exception.
- **What the cap does not bound**: the number of callers *waiting* inside `SendAsync` for a free slot. Occupancy is capped, waiters are not — each waiting caller keeps its own message, and a waiting send has no deadline of its own: it ends only when a slot frees, the pipeline stops, or it is disposed. `SendAsync` takes no `CancellationToken`, and `SendAndFlushAsync`'s token cancels only the flush phase after the message is queued, so **no caller token can end the slot wait**. Bound your own producer concurrency; if you need a deadline, race the returned task against your own timeout (`Task.WhenAny`) — that abandons the wait, it does not cancel the send. A receive-side `FlowControl` overflow drops only the message that could not get a dispatch slot (`DroppedCount`, never retransmitted) and then disconnects — messages already accepted into the dispatch queue are still delivered during the teardown drain.
- **Isolated send failures are observable**: a message that is isolated instead of sent (serialization failure, empty/over-limit payload, transport refusal such as a saturated per-peer RUDP queue) raises `MessagePipeline.SendFailed` with `SendFailureEventArgs.Error`. Fire-and-forget `SendAsync` failures are invisible without it.

## MessagePipeline

`MessagePipeline` is normally created for you inside a session. Construct it directly only when building a custom transport (see Advanced) — then:

```csharp
using Communication.Shared.Messages;

var pipeline = new MessagePipeline(byteChannel, converter, handler, queueOptions); // byte path
var pipeline = new MessagePipeline(messageChannel, converter, handler, queueOptions); // message path
pipeline.Start();   // exactly once — opens send/receive loops; a never-started pipeline moves nothing
// pipeline.SendAsync(msg[, options]); pipeline.SendAndFlushAsync(msg[, options, ct]);
// pipeline.Disconnected: Action<DisconnectReason, Exception?>  ·  pipeline.IsChannelConnected
// pipeline.SendFailed: EventHandler<SendFailureEventArgs>  ·  pipeline.SentCount / SendFailedCount / DroppedCount
// pipeline.Dispose() on teardown
```

`SendFailed` fires once per isolated outbound message (`args.Error` carries the reason); `SentCount` counts messages handed to the transport, `SendFailedCount` those isolated, `DroppedCount` received messages rejected before dispatch (over-limit, flow control, deserialize failure). Since 2026-11-29 the same six aggregates (`SentCount`/`ReceivedCount`/`SendFailedCount`/`DroppedCount`/`PendingMessages`/`PendingBytes`) are readable through **`ISession`** as default interface members (0 when the implementation does not override them) — an app using sessions no longer needs a pipeline reference to read them. Set `pipeline.Transport` (`"tcp"`/`"rudp"`/`"ipc"`) and `pipeline.SessionId` to label the metrics; the built-in sessions do this for you.

### Send path

1. Enqueue (async backpressure wait at the cap).
2. `Serialize(message, IBufferWriter<byte>)`.
3. Byte channel: `LengthPrefixFramer.WriteFrame` + coalesced batched writes. Message channel: payload handed through with `SendOptions`.
4. **Empty serialized payload → send rejected** (that item's flush faults): an empty frame is indistinguishable from EOF on a byte stream.
5. Serialization or frame-validation failure **isolates that item only** — its flush faults, partial bytes are discarded, the slot is freed, and the send loop continues. The session stays connected. Success paths guarantee flush completion happens before slot release, so a racing `Dispose` cannot strand the caller.
6. Message channel: `(options as RudpSendOptions)?.DeliveryMethod ?? ReliableOrdered` (see the RUDP skill for delivery semantics).

### Receive path

Byte channel: `LengthPrefixFrameReader` reassembles frames → zero-copy slice → `Deserialize` → handler. Message channel: the transport callback **only copies the payload into a pooled buffer**; `Deserialize` runs on the per-session dispatch worker (2026-11-10), so a slow converter no longer blocks the shared transport thread (on RUDP that thread is the host's single polling thread). EOF/I-O error → `MarkDisconnected`. Protocol violations (empty frame, over-limit frame, incomplete frame past `FrameTimeout`, absolute silence past `IdleTimeout`) are fail-closed disconnects — see Exception & Error.

## `MessageQueueOptions` — pipeline tuning

Pass to `TcpSession`/`RudpSession`/`MessagePipeline` as the last argument.

| Option | Default | Effect |
| --- | --- | --- |
| `MaxPendingMessages` | 10,000 | send/handler queue cap. Send side: senders asynchronously wait for space — no drops, no exceptions (the count of *waiting* callers is not capped; bound producer concurrency yourself). Message-channel receive path: slot waits (holding a message) count toward the same cap; exceeding it escalates to a **`FlowControl` disconnect** |
| `InlineDispatch` | `false` | `true` = dispatch received messages immediately on the receive thread — a slow handler then blocks receiving. **Ignored on message channels (RUDP)**: their receive callback runs on a polling thread shared by all sessions of the host, so queue dispatch is forced |
| `CoalesceLimitBytes` | 65,536 | byte-channel sends batch queued frames into one write up to this limit; at the limit send immediately (a batch may exceed the limit by at most one frame) |
| `FrameTimeout` | 30 s | a partially received frame must complete within this deadline **of its first byte**; otherwise `Timeout` disconnect (slowloris defense). Fully idle connections (zero bytes) are never timed out — heartbeat remains app work. `null`/`TimeSpan.Zero` disables. Capped at `MessageQueueOptions.MaxTimeoutLimit` (`uint.MaxValue - 1` ms ≈ 49.7 days) — a larger value throws at set time (3.4.2; before, `CancelAfter` threw inside the receive loop and disconnected the connection) |
| `MaxFrameLength` | 4 MB | per-frame cap. Send side: an oversized item faults only its own flush. Receive side: the frame is rejected → `Error` disconnect. Values above `LengthPrefixFramer.MaxFrameLength` (64 MB absolute) are refused at set time. Raise only when your converter genuinely needs larger messages |
| `IdleTimeout` | `null` (off) | absolute-silence deadline for byte-stream connections: **no bytes at all** for this long → `Timeout` disconnect. Complements `FrameTimeout`, which only measures a frame already in progress; it is the library-side answer to connections that connect and never send. Opt-in (2026-11-10) because a legitimately idle session must not be dropped — enable it **together with an app heartbeat**, otherwise a quiet-but-healthy client is disconnected. `null`/`TimeSpan.Zero` disables. Same `MaxTimeoutLimit` cap as `FrameTimeout` |
| `MaxPendingBytes` | `null` (unlimited) | **send-queue byte budget** over serialized frame bodies (2026-11-29). Reserved *before* the message enters the queue; an over-budget send is **isolated, not waited for**: `SendAndFlushAsync` throws `SendRejectedException`, fire-and-forget `SendAsync` drops that message, the session stays connected (`SendFailedCount`++, `communication.messages.dropped{reason=budget}`). Interlocked accounting, released exactly once on completion, isolation (rejection), cancellation of the send itself (pipeline cancel/dispose), transport failure, and dispose — a failed or cancelled in-flight send never leaves a residual behind, and the counter never goes negative. A caller flush-token cancellation keeps the message queued, so its reservation is held until that message is later sent or retired. Budget mode serializes on the caller's thread (the byte cost must be known up front); default mode still serializes on the send loop. `init`-only, `0`/negative is refused |
| `InitialReceiveBufferSize` | 16,384 | starting per-connection receive buffer (bytes). Grows only with accumulated bytes up to `MaxFrameLength`, shrinks back after a large frame, and the pooled array is returned on dispose. Raise it for connections dominated by large frames; lower it to save memory per connection (the previous effective default was ~64 KB) |
| `PriorityLevels` | `1` | **send-queue priority levels** (2026-11-30, COM-F05). `1` = one FIFO, exactly the pre-3.1 behavior. With `N > 1` the pipeline cycles the non-empty levels **round-robin** — highest first, one level at a time, wrapping from level `0` back to the top — and keeps **FIFO inside a level**; priority comes from `SendOptions.Priority` (0..N-1, higher is more urgent) and a value outside that range is **refused at enqueue** with `ArgumentOutOfRangeException` (raise `PriorityLevels` to use higher priorities). Range 1..`MessageQueueOptions.MaxPriorityLevels` (16) |
| `PriorityAntiStarvationBurst` | `16` | per-turn width of that rotation (2026-11-30): a level serves up to N messages, then the next lower non-empty level gets a turn, and level `0` closes the cycle with one message. A message therefore waits behind at most `(PriorityLevels - 1) × N` messages from other levels — `N + 1` at two levels, the same bound at three or more, so intermediate priorities cannot starve either. `0` = strict priority instead of round-robin (the highest non-empty level always wins, low levels can starve — an explicit choice). Meaningless when `PriorityLevels` is 1 |
| `CategoryByteBudgets` | `null` (unlimited) | per-`SendOptions.Category` **send-queue byte budget** (`{ "category": bytes }`, 2026-11-30). Same reserve/isolate/release accounting as `MaxPendingBytes`: an over-budget send is isolated (`SendRejectedException`, `dropped{reason=category_budget}`), never waited for, and the session stays connected. Uncategorized (`Category = null`) messages bypass it. Empty keys and values ≤ 0 are refused; an empty dictionary is treated as `null`. `init`-only. Enabling it moves serialization to the caller's thread |
| `CompressionEnabled` | `false` | **payload compression** (2026-11-30, COM-F06) with BCL `BrotliStream` at `CompressionLevel.Fastest`, applied **in the pipeline** on byte-channel frames. The flag is the high bit of the existing 4-byte length prefix (`LengthPrefixFramer.CompressedFlag`), so with it off the wire bytes are **identical to 3.0.0**. Peers opt in on **both** ends: a flagged frame at a pipeline with compression off is rejected (`dropped{reason=compression_unexpected}` → `Error` disconnect). `IMessageChannel` transports (RUDP) frame themselves and **refuse this option at construction** with `ArgumentException` |
| `CompressionThresholdBytes` | `512` | frames smaller than this are **never compressed** (no CPU, no byte change). Above it the compressed form is used only when actually smaller. Rationale in ADR 0016: the 512 B break-even point, measured 21.7% wire at 512 B, 2.8% at 4 KB, 0.2% at 64 KB |
| `MaxDecompressedFrameBytes` | `4 MB` | one decompressed frame's cap (decompression-bomb defense), measured against the **actual decompressed byte count**, not the rounded-up `ArrayPool` bucket — limit 1000 rejects 1001 and 1024 but accepts 1000. Exceeding it discards the partial result and closes the session with `DisconnectReason.Error` (`reason=decompression_bomb`); a corrupt stream is `decompression_error`. Range 1..`LengthPrefixFramer.MaxFrameLength` (64 MB) |
| `Streams` | `null` (off) | **streaming channel policy** (`StreamOptions`, 2026-11-30 COM-F08). `null` means literally no stream code path, no wire gate and no buffers — the wire bytes and behavior are **identical to 3.1.0** and `OpenStreamAsync` throws `NotSupportedException`. When set, bit 30 of the length prefix (`LengthPrefixFramer.StreamFlag`) marks stream frames, and stream writes share the message batch's wire gate so frames never interleave. **Byte-stream transports only** (TCP, IPC) — an `IMessageChannel` pipeline (RUDP) refuses it at construction with `ArgumentException` |
| `ReceiveRateLimit` | `null` (off) | **per-connection inbound rate limit** (`ReceiveRateLimitOptions`, 2026-11-30 COM-F09). Two token buckets checked after a frame is complete and before decompress/deserialize: `MessagesPerSecond`/`MessageBurst` and `BytesPerSecond`/`ByteBurst` (burst `0` derives from the rate; both rates `0` is refused at construction). Buckets start full and never bank more than the burst. **Compressed frames are billed at their decompressed size** (2026-12-01): the wire length is checked first, the delta is charged after inflating, and the inflate itself is capped by the remaining byte budget — so a small frame that expands hugely is refused as `reason=bytes` instead of burning CPU. `Policy = Drop` (default) drops that frame, keeps the session, and counts `rate_limit.rejected{reason=messages|bytes, action=drop}` + `dropped{reason=rate_limit}`; `Disconnect` closes with `DisconnectReason.RateLimit` (`action=disconnect`). Stream frames are exempt — their inbound bytes are already bounded by the stream window. With `null` no limiter object exists and behavior/wire are unchanged. Byte budgets saturate at `int.MaxValue` (3.4.2): a value above that is clamped in the bucket, so the `int` decompression budget can never wrap negative on runtimes with wrapping float→int conversion (Mono/.NET Framework) |

Invalid values (`0`/negative `MaxFrameLength`, etc.) throw `ArgumentOutOfRangeException` at set time.

## Handlers — `MessageHandler` / `IMessageHandler`

```csharp
using Communication.Shared.Messages;
using Communication.Shared.Sessions;

public sealed class ChatHandler : MessageHandler
{
    public ChatHandler(ISession session) : base(session)   // protected Session property available to you
    {
        Register<ChatMessage>(m => ...);                    // generic registration
        RegisterMessageType(typeof(Ping), m => ...);        // non-generic equivalent
    }

    public void HandleMessage(object message) { ... }       // IMessageHandler implementation
}
```

- Registration table is a `ConcurrentDictionary` — registering **after** traffic started is race-free; re-registering a type overwrites.
- **Fallback routing**: no exact-type match → the message routes to the most specific registered base type or interface (a linear scan per miss — assume few registrations; ties across interface/class crossings resolve arbitrarily). A message with no matching handler is skipped and logged **once per message type** (2026-11-10 — a peer flooding unregistered types can no longer amplify the log), never an exception.
- **Handler exceptions are isolated**: traced and swallowed; the receive loop continues; the session stays connected. Do not signal errors by throwing from handlers — report through your own app messages.
- Handlers are per-session state — never share one instance across sessions; wire a fresh one through the session's `handlerFactory`.

## Converters — `IMessageConverter`

```csharp
using System.Buffers;
using Communication.Shared.Messages;

public sealed class MyConverter : IMessageConverter
{
    public void Serialize(object message, IBufferWriter<byte> writer) { /* write wire format */ }
    public object Deserialize(ReadOnlySpan<byte> data) => /* parse wire format */ null!;
}
```

- No built-in serializer exists — the converter defines the wire format **and** the attack surface.
- Never use payload-controlled type instantiation: `BinaryFormatter`, `NetDataContractSerializer`, `ObjectStateFormatter`, `LosFormatter`, `SoapFormatter` are **forbidden** (RCE). Newtonsoft `TypeNameHandling.All/Auto` likewise.
- System.Text.Json is safe by default; polymorphism only via `JsonPolymorphic`/`JsonDerivedType` with a code-defined derived-type allow-list.
- Recommended pattern: fixed-type `Deserialize` per message kind; multiple kinds → app-defined enum/prefix + `switch` over trusted types — the payload never picks a type name.
- Deserialization failure throws → the pipeline closes the session with `Error` (fail-closed, by design; do not "rescue" corrupted sessions).

## Framing — `LengthPrefixFramer` / `LengthPrefixFrameReader`

Wire format on byte channels: **4-byte little-endian length prefix + payload**.

### `LengthPrefixFramer` (static)

| Member | Value |
| --- | --- |
| `HeaderSize` | `4` |
| `MaxFrameLength` | 64 MB absolute cap |
| `CompressedFlag` | `1 << 31` — the frame body is Brotli-compressed (COM-F06) |
| `StreamFlag` | `1 << 30` — the frame is a **stream frame**, not a message (COM-F08) |
| `FlagMask` | `CompressedFlag` OR `StreamFlag` — mask a header with `~(int)FlagMask` to get the payload length |
| `WriteFrame(IBufferWriter<byte>, ReadOnlySpan<byte>)` | writes prefix + payload; `ArgumentException` if payload exceeds 64 MB |

### `LengthPrefixFrameReader`

```csharp
var reader = new LengthPrefixFrameReader(channel);                 // direct construction: NO deadline (frameTimeout null), 64 MB absolute cap —
var reader = new LengthPrefixFrameReader(channel, frameTimeout: TimeSpan.FromSeconds(30), maxFrameLength: 4 * 1024 * 1024); // pass your MessageQueueOptions values explicitly to keep the defenses on
ReadOnlyMemory<byte> frame = await reader.ReadFrameAsync(ct);      // zero-copy slice
reader.Dispose();
```

- Accumulates partial reads into a **single pooled buffer** starting at `InitialReceiveBufferSize` (16 KB default) that grows only by **actually accumulated bytes** — never pre-allocates from a declared length (memory-amplification defense against a malicious 4-byte header claiming 64 MB). After a large frame it shrinks back, and the rented array goes back to the pool on `Dispose`.
- Completed frames are returned as **zero-copy slices valid only until the next read** — deserialize/copy before reading again.
- Compacts the buffer only when the read window runs out (per-frame compaction would make bundled frames O(N²)).
- Failure modes are fail-closed: header/payload EOF (`EndOfStreamException` on clean mid-frame close → transport layer turns it into a disconnect), length `<= 0` or `> max` (`InvalidDataException` → `Error` disconnect), incomplete frame past the deadline (`TimeoutException` → `Timeout` disconnect). Fully idle connections are exempt from the deadline.
- `LastFrameCompressed` / `LastFrameIsStream` report the flags of the frame you just read; the returned length is already masked. A frame with **both** flags set is a protocol violation (`InvalidDataException` → `Error`), never a guess.

## Streaming — `IStreamHandle` / `OpenStreamAsync` (3.2.0)

Big payloads that should not become messages (files, logs, buffers larger than one frame). Needs `MessageQueueOptions.Streams` on **both** ends. Design: ADR 0017; guide: `Document/04-Guides/Streaming.md`. End-to-end smoke: `dotnet run --project Sandbox/Chat.TCP -c Release -- --stream-selftest` (opens a route, pushes 256 KB across chunk/window boundaries, half-closes, byte-compares the echo).

```csharp
MessageQueueOptions options = new()
{
    Streams = new StreamOptions
    {
        AllowedRoutes = new[] { "file", "logs" }, // null (default) = any route
        MaxConcurrentStreams = 16,                 // inbound streams this side accepts
        InitialWindowBytes = 256 * 1024,           // per-stream receive window (credit)
        MaxChunkBytes = 64 * 1024,                 // max body per Data frame
        MaxStreamBytes = 128L * 1024 * 1024,       // per-stream total
        MaxTotalBytes = 64L * 1024 * 1024,         // unread buffered bytes, all streams
    },
};

using IStreamHandle stream = await session.OpenStreamAsync("file");
await stream.WriteAsync(payload);        // chunked + credit-gated for you
await stream.CompleteAsync();            // half-close the send direction
int read = await stream.ReadAsync(responseBuffer);  // 0 = remote completed and drained

session.StreamOpened += (_, e) => _ = Task.Run(async () =>   // fires on the receive loop — never block it
{
    byte[] buffer = new byte[16 * 1024];
    int n;
    while ((n = await e.Stream.ReadAsync(buffer)) > 0) Consume(buffer.AsSpan(0, n));
    await e.Stream.CompleteAsync();
});
```

| Contract | Behavior |
| --- | --- |
| Ordering | preserved within one stream; **independent** of message ordering |
| Half-close | `CompleteAsync()` closes only your send direction; the peer can still send. `ReadAsync` → `0` means *remote completed and you drained its bytes* |
| Abort | `Abort()`, or `Dispose()` of an unfinished stream, resets both directions; pending and later calls throw `StreamAbortedException` with `Reason` |
| Dispose after complete | local cleanup only — sends **no** Reset frame (the peer already knows) |
| Concurrency | one pending read and one pending write per stream; a concurrent second call throws `InvalidOperationException` (byte order is never silently interleaved) |
| Backpressure | a full receive window makes `WriteAsync` **wait**; a cancelled call sends nothing and **returns its credit**, so the stream stays writable |
| Read semantics | reads return **whatever is buffered** (not a frame, not a full buffer); `0` only at clean remote completion |
| `IsOpen` | false after either direction completed? **No** — false only once aborted or both directions closed |
| Failure | a disconnect fails every live stream with `StreamAbortReason.Disconnected` |
| Bounds | `MaxStreamBytes` / `MaxTotalBytes` / `MaxConcurrentStreams` / window overrun abort with `TooLarge` / `TooManyStreams` / `WindowExceeded` — never truncated, never partially applied; the reset reaches the opener, whose pending `WriteAsync` throws with that reason (connection stays up) |
| Route check | receiver-enforced whitelist: an unlisted (or over-long) route is reset with `RouteRejected` and never reaches `StreamOpened` |
| ID misuse | `Data` for an unknown stream id is answered with `ProtocolError` reset; **the connection stays up** |
| Per-open options | `OpenStreamAsync(route, options)` may only **tighten** the pipeline policy — asking for a larger `MaxStreamBytes`/`InitialWindowBytes`/`MaxChunkBytes` throws `ArgumentOutOfRangeException`. Those three are the only per-open values that take effect; `MaxTotalBytes`/`MaxConcurrentStreams`/`AllowedRoutes`/`MaxRouteLength` are receiver-side, pipeline-wide, and ignored if passed per stream |
| Scope of the receiver cap | `MaxConcurrentStreams` bounds streams the **peer** opened; streams you open are the application's own resource decision |

## Exception & Error

### Synchronous throws (shared layer)

| Exception | Where | Trigger |
| --- | --- | --- |
| `ArgumentNullException` | session/pipeline/handler/framer constructors and registrations | null channel/converter/handler/session; null message type or handler in `Register*` |
| `ArgumentException` | `LengthPrefixFramer.WriteFrame` | payload larger than the 64 MB absolute cap |
| `ArgumentOutOfRangeException` | `MessageQueueOptions` setters | non-positive `MaxFrameLength` (values above 64 MB are also refused) |
| `ArgumentException` | `MessagePipeline` ctor | `Streams` set on an `IMessageChannel` pipeline (RUDP) — the byte-stream framing is required |
| `ArgumentOutOfRangeException` | `StreamOptions` `init` | non-positive window / chunk / byte caps / concurrency / route length, or a per-open option looser than the pipeline policy |
| `NotSupportedException` | `OpenStreamAsync` | streaming is off (`MessageQueueOptions.Streams == null`) |
| `InvalidOperationException` | `OpenStreamAsync` / `IStreamHandle.ReadAsync`/`WriteAsync` | session already stopped; or a second concurrent read/write on the same stream |
| `IOException` (`StreamAbortedException`) | every stream call after a reset | `Reason`: `Aborted`, `TooLarge`, `RouteRejected`, `TooManyStreams`, `ProtocolError`, `WindowExceeded`, `Disconnected` |
| `InvalidOperationException` | `MessagePipeline.Start()` | called more than once ("Start can only be called once.") |
| `InvalidOperationException` | `Session.AttachPipeline` | called more than once (library-internal misuse) |
| `ObjectDisposedException` / `EndOfStreamException` | `LengthPrefixFrameReader.ReadFrameAsync` | reader disposed mid-read / clean stream end mid-frame (transports convert these into disconnects — you meet them only when using the reader directly) |

### Faulted tasks / disconnects (runtime failures)

| Situation | Behavior |
| --- | --- |
| `SendAsync`/`SendAndFlushAsync` on disconnected/disposed session | faulted Task (`InvalidOperationException`), never a sync throw, never silently queued |
| Serialization or frame-validation failure on send | only that item's flush faults; send loop continues; session stays connected |
| Handler throws | traced and isolated; receive loop continues |
| Send queue at `MaxPendingMessages` | async wait (no exception); message-channel receive path beyond the cap → `FlowControl` disconnect |
| Malformed frame (length `<= 0` / over `MaxFrameLength`) / deserialization failure | `InvalidDataException` → `Error` disconnect (fail-closed) |
| Incomplete frame within `FrameTimeout` (or byte-stream silence past `IdleTimeout`) | `Timeout` disconnect (fully idle connections are exempt from `FrameTimeout` only — `IdleTimeout` is *for* them, and is off by default) |
| Per-peer RUDP reliable queue at `MaxPendingReliablePackets` | that send fails locally, `SendFailed` fires, **the session stays connected** |
| Stream frame arriving while streaming is off | `dropped{reason=stream_unexpected}` → `Error` disconnect (never deserialized as a message) |
| Stream protocol violation (unknown op, bad header, both flags set, window overrun) | `dropped{reason=stream_protocol}` where it aborts the connection → `Error` disconnect; recoverable violations (unknown stream id) reset only that stream |

### `DisconnectReason` reference (shared contract)

| Reason | Meaning |
| --- | --- |
| `Local` | you called `Disconnect()`/`Dispose()` |
| `Remote` | peer closed cleanly (TCP FIN; RUDP `RemoteConnectionClose`) |
| `Error` | I/O error, protocol violation, deserialization failure — `Exception` attached |
| `Timeout` | `FrameTimeout` expiry (TCP), `IdleTimeout` absolute silence (byte channels), or `DisconnectTimeout` silence (RUDP) |
| `FlowControl` | message-channel receive path exceeded its bounded-wait limit, or a transport-level cap failed closed (RUDP DTLS inbound queue) — `Exception` names the cap |
| `RateLimit` | inbound message/byte rate limit exceeded with `ReceiveLimitPolicy.Disconnect` (3.3.0, opt-in) — `Exception` is an `InvalidOperationException`; the frame that crossed the limit is counted in `DroppedCount` |

Transport-specific triggers and mappings live in the sibling skills.

## Advanced

### Authoring a custom transport

Everything above the channel is transport-agnostic. To add a medium beyond the shipped transports (TCP, RUDP, named-pipe IPC — e.g. in-proc or memory):

1. Implement **`IByteChannel`** (stream semantics: `ReadAsync(Memory<byte>)`, `WriteAsync(ReadOnlyMemory<byte>)`, `IsConnected`, `Dispose`) — the pipeline then handles all framing — or **`IMessageChannel`** (boundary-preserving: payload `SendAsync` with `SendOptions`, receive callback, `IsConnected`, `Dispose`).
2. Construct `MessagePipeline(channel, converter, handler, options)` and call **`Start()` exactly once** (sessions do this via their constructor; a never-started pipeline silently moves no messages, a twice-started one throws).
3. Wrap the pipeline in a `Session`-derived type, or expose it directly. Reference implementation for streams: `StreamByteChannel` (TCP stack).
4. Wake your loops with `Communication.Shared.Threading.SignalGate` (public) — a `SemaphoreSlim(0,1)` behind an `Interlocked` gate so repeated signals cannot throw `SemaphoreFullException`.

### Reconnect & heartbeat patterns (application level)

```csharp
async Task RunClientAsync(CancellationToken ct)
{
    while (!ct.IsCancellationRequested)
    {
        var connector = CreateConnector();                        // fresh instance per attempt
        if (!await connector.ConnectAsync(host, port, options, ct))
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);        // backoff
            continue;
        }
        var session = CreateSession(connector.Channel);
        var tcs = new TaskCompletionSource<DisconnectReason>();
        session.Disconnected += (_, e) => tcs.TrySetResult(e.Reason);

        await RunSessionLoopAsync(session, ct);                   // includes app ping timer

        var reason = await tcs.Task;
        session.Dispose();
        if (reason == DisconnectReason.Local) break;              // intentional exit
        await Task.Delay(TimeSpan.FromSeconds(2), ct);
    }
}
```

Heartbeat = an ordinary app message on an app timer; on ping-timeout call `session.Disconnect()` (→ `Local`) and let the loop reconnect. There is **no** library reconnect, keep-alive application message, or session-restore.

### Threading model summary

- One **send loop** and one **dispatch queue** per pipeline; app handlers run on the dispatch queue (or inline when `InlineDispatch = true` on byte paths).
- Receive-side I/O runs on the channel's reader (TCP: receive loop; RUDP: the host's single polling thread — see the RUDP skill).
- `Disconnected` handlers run serially, each isolated; the final args are captured before teardown, so late subscribers replay deterministically.
- `MessageHandler` registration is thread-safe at any time.

### Production checklist (shared-layer items)

- Keep `FrameTimeout` and `MaxFrameLength` enabled (defaults) — slowloris and memory-amplification defenses.
- Set `IdleTimeout` **with** an app heartbeat if silent connections must be reaped; never set it alone.
- Observe isolated sends: subscribe to `SendFailed` when you construct the pipeline yourself; in a session-based app the only per-item signal is the faulted `SendAndFlushAsync` Task, so await delivery-sensitive sends.
- Treat any `Error` disconnect as poisoned state: create a fresh session; never reuse a corrupted one.
- Sanitize exception text before logging — peer-controlled content can appear in `Exception.Message`.
- Converter safety is the library's safety — see the forbidden-serializer list above.

## Known Limits

- `SendOptions` in the shared layer carries `Priority`/`Category` (2026-11-30) and both are **`init`-only** (2026-12-01): stacks hand out shared per-method instances (`RudpSendOptions.ReliableOrdered` and friends), so a settable property would let one caller retune a process-wide object for every session. Build your own instance with an object initializer instead. Only the RUDP stack attaches delivery meaning to subclasses (`RudpSendOptions`).
- Streaming (2026-11-30) needs the byte-stream framing: **TCP and IPC only**, refused on RUDP. A peer-opened stream stays registered on the transport until it is completed and consumed (or aborted) — a handler that never reads or aborts it keeps the peer's bytes in a bounded window buffer. Stream bytes are **not** compressed (compression is a message-frame flag) and are not retransmitted on RUDP (unsupported there).
- Base-type fallback handler routing assumes few registrations (linear scan per miss).
- No encryption, no multiplexing — TLS/DTLS is transport-level (see sibling skills). Payload compression exists but is **opt-in on byte channels only** (`CompressionEnabled`, 2026-11-30); it is not encryption, not DTLS-level compression, and not available on `IMessageChannel` (RUDP) pipelines.
- `SendFailed`/counters live on `MessagePipeline` **and** are exposed read-only on `ISession` (DIM aggregates, 2026-11-29); an isolated send is still invisible to a caller that ignores the returned Task, so `await` or use `SendAndFlushAsync` when failure matters.
- Teardown never waits for in-flight handlers: after `Dispose()`/`Disconnected` a handler that is already running finishes on the dispatch worker's own thread. Keep message handlers short and re-entrant — do not assume "no handler after Disconnected".
- Two receive bounds apply to **message-oriented channels (RUDP)**: `MaxPendingMessages` (count) and `MaxPendingReceiveBytes` (default 32MB, bytes held in the dispatch queue — exceeding it disconnects with `FlowControl`). On RUDP the peer's reliable send queue is additionally bounded by `RudpTransportOptions.MaxPendingReliablePackets`.

## Reconnect — `ReconnectingConnector<T>` / `ReconnectPolicy` (2026-11-29)

The retry loop lives in the library, not in your app (transport-layer ownership decision). Re-establishing session state / resending app data is still your (DRPC's) protocol.

```csharp
using Communication.Shared.Reconnect;

await using var reconnection = new ReconnectingConnector<MyConnection>(
    new ReconnectPolicy { InitialDelay = TimeSpan.FromMilliseconds(250), MaxAttempts = 10 });

reconnection.StateChanged += state =>
    Console.WriteLine($"{state.Phase} attempt={state.Attempt} reason={state.Reason} next={state.NextDelay}");

MyConnection? connection = await reconnection.ConnectAsync(async ct =>
{
    if (!await connector.ConnectAsync(host, port, cancellationToken: ct)) throw new IOException("connect failed");
    return new MyConnection(connector.Channel!);   // failure = throw (or return null)
}, cancellationToken);
```

- `ReconnectPolicy` defaults: `InitialDelay` 250 ms, `MaxDelay` 30 s (hard ceiling — jitter is applied **and then clamped again**), `Multiplier` 2.0, `JitterFactor` 0.2, `MaxAttempts` `null` (unlimited). `NextDelay(attempt, random)` is pure/testable; invalid policies throw `ArgumentOutOfRangeException` — including a `MaxDelay` above the absolute timer ceiling `ReconnectPolicy.MaxDelayLimit` (≈49.7 days = `uint.MaxValue - 1` ms, the longest `Task.Delay` accepts). The loop clamps to that limit and reports `Stopped` if a runtime still rejects the wait, never a faulted task.
- Contract: cancellable wait per failure, `Attempt` resets to 0 on success, `StateChanged` = `Reconnecting` / `Reconnected` / `AttemptFailed` (carries `DisconnectReason`) / `Stopped`, concurrent `ConnectAsync` calls share one loop (single flight), `DisposeAsync` exits a wait immediately and never throws. Returns `null` on cancellation or `MaxAttempts` exhaustion. **Cancellation wins a race with a completing attempt** — if it is observed before the loop takes ownership, that connection is disposed and you get `null` (`Stopped`), never a live connection you canceled; a cancel after hand-over does not undo the success. A joining call receives that same task, so its token cannot stop a loop it did not start (`DisposeAsync` breaks the wait). An invalid policy never faults the task: the loop reports `Stopped` with `DisconnectReason.Error` and returns `null`.
- `T` must be `IAsyncDisposable`; wrap an `IDisposable` session in a thin adapter (see `Sandbox/Chat.RUDP`'s `ClientConnection`).
- The connector does **not** watch for disconnects — call `ConnectAsync` again after `Disconnected` to start a fresh retry sequence.

## Inbound rate limit & circuit breaker (3.3.0, opt-in)

Two protections that are **off unless you ask**; both leave the wire and behavior of 3.2.2 untouched when unset. Design and rejected alternatives: `Document/05-Decisions/0018-rate-limit-and-circuit-breaker.md`.

- **Receive rate limit** — `new MessageQueueOptions { ReceiveRateLimit = new ReceiveRateLimitOptions { MessagesPerSecond = 200, MessageBurst = 400, BytesPerSecond = 4 * 1024 * 1024, ByteBurst = 8 * 1024 * 1024, Policy = ReceiveLimitPolicy.Disconnect } }`. The check runs at pipeline ingress (byte frames after the framer, message channels before the pooled copy), refuses a frame **whole** (no partial token spend), and costs one lock + one timestamp read per frame. `Drop` is the default because a short legitimate spike (a resend right after reconnect) must not kill the session; `Disconnect` maps to `DisconnectReason.RateLimit` with an `InvalidOperationException`. Metric: `communication.rate_limit.rejected`. The bucket is **per connection**, not per IP — pair it with listener `MaxConnections` / RUDP `MaxConnectionsPerIp` for resource caps.
- **Circuit breaker** — `new ReconnectPolicy { CircuitBreaker = new CircuitBreakerPolicy { FailureThreshold = 5, Cooldown = TimeSpan.FromSeconds(30) } }`. While open the connector starts **no attempt** (it reports `ReconnectPhase.CircuitOpen` with the remaining cooldown in `ReconnectState.NextDelay`); when the cooldown expires it runs **one** half-open probe. Success closes the circuit (`Reconnected`, `Attempt` 0); failure reopens it. `Attempt` still counts real attempts, `MaxAttempts` still caps them, and the cooldown **replaces** the `NextDelay` wait instead of adding to it. Pass `transport:` to the connector ctor (`new ReconnectingConnector<T>(policy, "tcp")`) so `communication.reconnect.circuit_opened` / `reconnect.blocked` carry a `transport` tag. `CircuitOpen` states also carry the failure `Reason` (e.g. `Timeout` when the opening failure was a timeout), and `reconnect.blocked` counts cooldown entries (one per open; a `MaxAttempts`-terminated open is not counted).
- **Not covered**: authentication, per-message authorization, and broadcast amplification (one inbound message causing N outbound sends). Keep those in app code — see the Security guide.

## Observability — `Meter("Communication")` (2026-11-29)

One static `Meter("Communication")` + `ActivitySource("Communication")` (chosen over `EventSource`). Every record path checks `Instrument.Enabled` before building tags, so an app with no listener pays ≈0. Existing `Trace` calls remain.

```csharp
var listener = new MeterListener();
listener.InstrumentPublished = (instrument, l) => { if (instrument.Meter.Name == "Communication") l.EnableMeasurementEvents(instrument); };
listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => { /* aggregate */ });
listener.Start();
```

- Counters: `communication.messages.sent` / `.received` / `.send_failed` / `.dropped`(reason) / `.payload.bytes_sent` / `.payload.bytes_received` / `.connect.attempts` / `.connect.rejected`(reason) / `.handshakes.failed`(reason).
- UpDownCounters: `communication.sessions.active`, `communication.queue.pending_messages`(direction), `communication.queue.pending_bytes`(direction, budget mode only). Histograms: `communication.handshake.duration`, `communication.send.duration` (ms).
- Tags: `transport` (`tcp`/`rudp`/`ipc`), `session_id` (active sessions only — high cardinality, aggregate by `transport`/`reason`), `reason`, `direction`.
- `dropped` reasons: `frame_too_large`, `flow_control`, `deserialize`, `budget`. `connect.rejected` reasons: `max_connections`, `max_connections_per_ip`, `key_mismatch`, `not_server`, `handshake_limit`, `tls_handshake`, `timeout`(TLS 핸드셰이크 시간 초과), `dtls_handshake`, `insecure_plaintext`.
- `payload.bytes_*` counts payload bytes only (no 4-byte frame prefix); on RUDP it is the pipeline's payload figure — LiteNetLib exposes no wire bytes (no retransmission/header overhead). Full table: `Document/03-Reference/Observability.md` in the DS_Communication repo.

## Related skills

- `communication-tcp` — `TcpConnector`/`TcpListener`/`TcpSession`, TCP options and TLS.
- `communication-rudp` — `RudpConnector`/`RudpListener`/`RudpSession`, delivery methods, DTLS, CRC32c.
- `communication-ipc-stream` — same-machine named-pipe transport (`IpcConnector`/`IpcListener`/`IpcSession`), platform matrix, Stop semantics.
