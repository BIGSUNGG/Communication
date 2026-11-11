---
name: communication-ipc-stream
description: Named-pipe IPC transport manual for DS_Communication (Communication.IPC.Stream package) — IpcConnector, IpcListener, IpcSession, NamedPipeByteChannel, IpcTransportOptions (ConnectTimeout, MaxConnections), IpcListenerOptions (CurrentUserOnly, MaxInstances), Windows multi-instance vs Unix single-instance platform notes, Stop/restart semantics, and complete same-machine client/server examples. Use when writing .NET/Unity code that talks between processes on one machine (gateway↔game server, server↔tool) against this library, or diagnosing IPC connect failures and disconnects.
---

# DS_Communication — IPC.Stream (Named Pipe)

Complete manual for the same-machine inter-process transport. Written for an agent consuming this library from another project. Common concepts (sessions, pipeline, converter/handler, framing, tuning, disconnect reasons) live in the sibling skill `communication-shared` — read it first if those are unfamiliar. The network transports are `communication-tcp` / `communication-rudp`.

## Overview

`Communication.IPC.Stream` (netstandard2.1, depends on `Communication.Shared` only, namespace `Communication.IPC.Stream`) carries app messages between **processes on one machine** over **named pipes** (`System.IO.Pipes`). Typical use: gateway↔game server, server↔local tooling — anywhere TCP-to-localhost would work but a pipe is lighter and OS-secured.

- **Transport**: Named Pipe. On Windows a native named pipe with multi-instance support; on Unix a socket-backed `System.IO.Pipes` implementation with a platform limit of **one active server instance per pipe name**.
- **Wire format**: identical to TCP — 4-byte little-endian length prefix + payload (framing handled by the shared pipeline).
- **Follow-up transports** (not implemented): UDS as an additional transport for multi-connection Unix IPC, and `IPC.SharedMemory` — see the architecture decision record.
- **No TLS / no keep-alive options**: a pipe never crosses a machine boundary — OS ACLs (default: same user) provide the trust boundary, and a dead peer breaks reads/writes immediately, so Nagle/keep-alive have no equivalent here.

### Platform matrix (important)

| Capability | Windows | Unix |
| --- | --- | --- |
| Concurrent accepted connections per pipe name | many (multi-instance) | **1** (platform limit — while a connection is active, the next instance waits with a short backoff until it frees) |
| Client connect while server holds a connection | accepted as a new instance | blocks (retry) until the active connection ends or `ConnectTimeout` |
| Same API surface | ✓ | ✓ |

For multi-connection IPC on Unix, run one listener per connection (distinct pipe names) or wait for the UDS follow-up transport.

## Quick Start

### Server

```csharp
using Communication.IPC.Stream;

using var listener = new IpcListener("my-game-gateway", new IpcListenerOptions()); // CurrentUserOnly = true (Windows)
listener.Accepted += channel =>
{
    // the app owns session creation — do it right here in the callback
    var s = new IpcSession(channel, converter, sess => new ChatHandler(sess));
    s.Disconnected += (_, e) => Console.WriteLine($"peer left: {e.Reason}");
};
listener.Start(new IpcTransportOptions { MaxConnections = 16 });
Console.WriteLine($"serving pipe '{listener.PipeName}'");
// later: listener.Stop()  (Dispose() == Stop())
```

### Client

```csharp
using Communication.IPC.Stream;

var connector = new IpcConnector();
if (!await connector.ConnectAsync("my-game-gateway", new IpcTransportOptions { ConnectTimeout = 5000 }))
    return;                                        // false = connect failed (not an exception)

var session = new IpcSession(connector.Channel!, converter, s => new ChatHandler(s));
session.Disconnected += (_, e) => Console.WriteLine($"disconnected: {e.Reason}");
await session.SendAsync(new ChatMessage { Text = "hello" });
```

The converter/handler wiring is identical to TCP — see the `communication-shared` skill for `IMessageConverter` and `MessageHandler` authoring.

## Connecting — `IpcConnector`

| Member | Contract |
| --- | --- |
| `ConnectAsync(string pipeName, IpcTransportOptions? options = null, CancellationToken cancellationToken = default)` → `Task<bool>` | `true` on success. `false` on failure (no server / no free instance before `ConnectTimeout`, pipe error). `OperationCanceledException` only from the token |
| `Channel` → `IByteChannel?` | set only after success; **cleared to `null` at the start of every attempt** (a failed retry never exposes a stale disposed channel) |
| `pipeName == null` | `ArgumentNullException` |

- **Single flight**: one in-flight `ConnectAsync` per connector instance — retry sequentially or create a fresh instance per attempt.
- Without an explicit `ConnectTimeout` you now get **5 s** (2026-11-10; previously an indefinite wait). Raise it for a server that may take longer to come up; set `null` only if you really want an unbounded wait.
- Reconnection is app-level: on `Disconnected`, connect again and construct a **new** `IpcSession` (canonical loop in `communication-shared` § Advanced).

## Accepting — `IpcListener`

| Member | Contract |
| --- | --- |
| `IpcListener(string pipeName)` | the pipe name to serve; `null` → `ArgumentNullException` |
| `IpcListener(string pipeName, IpcListenerOptions options)` | **new (2026-11-10)** — same, plus listener security options (`CurrentUserOnly`, `MaxInstances`); see below |
| `Start(IpcTransportOptions? options = null)` | starts the accept loop; `InvalidOperationException` if already started |
| `event Accepted` → `Action<IByteChannel>?` | fires per accepted connection; the **latest** subscriber is read on every accept (subscribing after `Start` works); an accepted connection with no subscriber is disposed immediately |
| `PipeName` → `string` | the served pipe name |
| `ActiveConnectionCount` → `int` | accepted-but-not-disposed channels (basis for `MaxConnections`) |
| `Stop()` / `Dispose()` | stops accepting. **Returns after the accept loop has exited and its pending pipe instance is disposed** (bounded ~2 s wait) — unlike TCP's single listening socket, a pipe has one handle per pending instance, so this join closes the window where a client could connect to an instance that is being torn down (connect succeeds, connection immediately dead, never handed to `Accepted`) |

- **Unix behavior**: one active server instance per pipe name. While a connection is active, creating the next instance fails; the loop retries with a 50 ms backoff (one Trace note per wait burst) until the active channel is disposed — then accepting continues automatically. Nothing for the app to do; it just means one concurrent connection per name on Unix.
- **`Stop()` determinism**: because Stop joins the accept loop, a `Stop()` → `Start()` cycle on the same listener accepts the next client cleanly — connecting immediately after restart is safe. A `Stop()` called from *inside* an `Accepted` handler stalls at most until the bounded wait expires.
- **Slot lifecycle**: `MaxConnections` slots are claimed on accept and released on channel `Dispose()` — the same accept-and-close-beyond-cap semantics as TCP (excess clients' connects succeed at the pipe level, then the connection closes immediately and `Accepted` never fires).

## `IpcSession`

```csharp
public IpcSession(IByteChannel channel, IMessageConverter converter,
                  Func<ISession, IMessageHandler> handlerFactory,
                  MessageQueueOptions? queueOptions = null)
```

Same shape and ownership as `TcpSession`: the session owns the channel and pipeline; all send/disconnect semantics are the shared `ISession` contract (`communication-shared`). `SendOptions` carries no per-message meaning on pipes (no delivery methods — that is RUDP-only).

## `NamedPipeByteChannel`

The `IByteChannel` adapter over a connected `PipeStream`. Constructed for you by the connector/listener; construct directly only for custom pipelines:

| Member | Contract |
| --- | --- |
| `NamedPipeByteChannel(PipeStream stream)` | wraps a connected pipe; `Dispose()` closes it (severing the connection) |
| `IsConnected` | best-effort (`!disposed && PipeStream.IsConnected`) — real death detection is read/write driven, exactly like TCP's `Socket.Connected` caveat |
| `ReadAsync` / `WriteAsync` | stream semantics, no message boundaries (the pipeline frames) |

## Options — `IpcTransportOptions`

| Option | Default | Effect |
| --- | --- | --- |
| `ConnectTimeout` | `5000` | client connect deadline (ms). No server / no free instance until the deadline → `ConnectAsync` returns `false`. **Default changed from `null` (wait indefinitely) to `5000` (2026-11-10)** — the connect call blocks, so an unbounded wait let a reconnect loop pin a pool thread per attempt. `null` restores the indefinite wait. `0`/negative → `ArgumentOutOfRangeException` at set time. Independent of the `CancellationToken` (cancellation still throws) |
| `MaxConnections` | `null` (unlimited) | listener cap: connections accepted beyond the cap close immediately, never surface via `Accepted`, and accepting continues; slots free on channel `Dispose()`. On Unix the platform already caps concurrency at 1 per name — the cap mainly matters on Windows. `0`/negative → `ArgumentOutOfRangeException` |

## Options — `IpcListenerOptions` (new 2026-11-10)

Passed through `new IpcListener(pipeName, options)`. The library **addresses the pipe by name only** — these options are the minimum the platform allows, not authentication.

| Option | Default | Effect |
| --- | --- | --- |
| `CurrentUserOnly` | `true` | creates the server instance with `PipeOptions.CurrentUserOnly` so only the account that created the pipe can connect. **Windows only** — ignored on Unix, where the socket file and directory permissions govern access |
| `MaxInstances` | `-1` (`UnboundedInstances`) | `maxNumberOfServerInstances` for the pipe name. Positive values cap concurrency: the listener waits (logged once) until an instance is released. **Unbounded by default**, because a default of 1 would serialize a multi-client IPC server and netstandard2.1 cannot use `PipeOptions.FirstPipeInstance` to claim the name atomically anyway. `0` or `< -1` → `ArgumentOutOfRangeException` |

The name-squat gap this leaves (another same-account process creating the name first) is closed in the **application protocol** — shared secret or peer-account check on the first message. Unix caps the name at one active instance regardless of `MaxInstances`.

## Exception & Error

### Synchronous throws

| Exception | Where | Trigger |
| --- | --- | --- |
| `ArgumentNullException` | `IpcConnector.ConnectAsync`, `IpcListener` ctor | `pipeName == null` |
| `ArgumentOutOfRangeException` | `IpcTransportOptions` setters | `0`/negative `ConnectTimeout` or `MaxConnections` |
| `ArgumentOutOfRangeException` | `IpcListenerOptions.MaxInstances` setter | `0` or below `-1` |
| `InvalidOperationException` | `IpcListener.Start` | already started |

(Shared-layer throws — session/pipeline/handler/converter — apply unchanged; see `communication-shared` § Exception & Error.)

### Runtime failures and disconnects

| Situation | Behavior |
| --- | --- |
| Peer process exits / closes the pipe | `Disconnected(Remote)` |
| Pipe I/O error, protocol violation, deserialization failure | `Disconnected(Error)` with `Exception` attached |
| Incomplete frame past `FrameTimeout` (30 s) | `Disconnected(Timeout)` (idle connections exempt) |
| Connect timeout (no server / no free Unix instance) | `ConnectAsync` → `false` |
| Cancellation token fired during connect | `OperationCanceledException` |
| Send after disconnect | **faulted Task** (`InvalidOperationException`), never a synchronous throw |
| Serialization failure | only that item's flush faults; session stays connected |
| Handler throws | traced and isolated; receive loop continues |
| Client racing `Stop()` (connect lands on a tearing-down instance) | connect may succeed, then the connection dies immediately — retry (this is the pre-join window for *external* clients not serializing with Stop) |

### Wrong usage → symptom → fix

| Wrong usage | Symptom | Fix |
| --- | --- | --- |
| Connecting without a deliberate connect timeout to a server that never starts | waits the default **5 s** per attempt (pre-2026-11-10: forever) | keep the default or set a shorter `ConnectTimeout` for faster retry cadence |
| Expecting concurrent clients on one Unix pipe name | second client blocks until the first disconnects | one listener+name per connection, or await the UDS follow-up |
| Reusing `connector.Channel` after a failed retry | stale disposed channel | use only after `true` (nulled at attempt start) |
| Long `Stop()` assumed instant from inside `Accepted` | stalls up to the bounded join (~2 s) | return from the handler before stopping, or accept the bound |
| Sharing one pipe name between different apps on the machine | cross-talk / refusals | names are machine-global — prefix per app (`my-game-gateway`) |
| Treating a successful pipe connect as a trusted peer | any same-account process (or, with `CurrentUserOnly = false`, any process that can open the name) can connect | `CurrentUserOnly` (default `true`, Windows) + a shared secret / peer-account check in the application protocol |
| Expecting `MaxInstances` to prevent name squatting | it only caps concurrency; `PipeOptions.FirstPipeInstance` is unavailable on netstandard2.1 | app-level handshake — the library cannot claim the name atomically |
| Expecting `Start()` to fail loudly on a bad/held pipe name | unlike TCP (whose `Start()` throws on bind failure), IPC instance creation happens inside the accept loop — a held name (Unix: an active connection) retries with one Trace note per wait burst; a persistent creation error retries with a TraceError every 50 ms, and `Start()` itself returns | check Trace output after `Start()`; on Unix, one active instance per name — accept resumes when the connection ends |
| Expecting TLS/encryption | none — same-user OS ACL is the boundary | pipes stay on one machine; restrict via OS user, not library options |
| Ignoring the Task from `SendAsync` on a dying connection | silent message loss | `SendAndFlushAsync` for delivery-sensitive messages |

## Advanced

- **Security model**: `IpcListenerOptions.CurrentUserOnly` (default `true`, Windows) creates the server instance so only the creating account can connect; on Unix the socket file sits in a runtime temp dir with user permissions, and the flag has no effect. The library still addresses the pipe **by name only** — it applies no ACL hook and no authentication, so a shared secret / peer-account check on the first message remains app work (ADR 0013, ADR 0014).
- **Threading**: one accept loop per listener (a dedicated task); handlers run on the pipeline's per-session dispatch queue — identical to TCP. No polling thread (that is RUDP-only).
- **Reconnect pattern**: identical to the shared skill's canonical loop — fresh `IpcConnector` per attempt, backoff, `Disconnected`-driven. For gateway↔server pairs, both sides usually restart together, so a client-side connect retry with a longer `ConnectTimeout` (or a polling loop) is the pragmatic pattern.
- **Server-to-server fan-out (Unix)**: because of the single-instance limit, a Unix server that needs N peer connections serves N pipe names (one `IpcListener` each) and the peers connect to their assigned name — a static mapping beats multiplexing.
- **Performance notes**: same-machine pipes skip the network stack's checksums/routing; the pipeline's coalescing (`CoalesceLimitBytes`) applies as on TCP. For higher-throughput local transport than pipes, the follow-up `IPC.SharedMemory` stack is the planned answer.
- **Production checklist (IPC-specific)**: unique per-app pipe names; keep `CurrentUserOnly = true` and add an app handshake; set a deliberate `ConnectTimeout` (default 5 s); `MaxConnections` as an accidental-flood cap (Windows); `MaxInstances` if clients should not exceed a known count; treat `Remote` disconnects as peer restarts and reconnect; `Stop()` before process exit so pipes free deterministically.

## Related skills

- `communication-shared` — sessions, pipeline, converter/handler, framing, tuning, disconnect semantics.
- `communication-tcp` — network stream transport (SslStream TLS), same session contract.
- `communication-rudp` — datagram transport with delivery methods, DTLS, CRC32c.
