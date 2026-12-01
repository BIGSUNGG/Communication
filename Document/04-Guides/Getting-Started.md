---
project: DS_Communication
type: guide
status: draft
tags: [guide, usage, examples]
updated: 2026-12-01
---

# Getting Started — 사용 예시

[Public-API](../03-Reference/Public-API.md), [ADR 0006](../05-Decisions/0006-session-ownership-and-converter.md), [ADR 0003](../05-Decisions/0003-connection-lifecycle-options.md).

## 0. 설치

패키지는 NuGet에 있고 대상 프레임워크는 `netstandard2.1`이다(`Source/Directory.Build.props:3`) — .NET(6 이상)과 Unity에서 같은 패키지를 쓴다. 필요한 쪽만 받는다:

```bash
dotnet add package Communication.Shared                 # 세션·파이프라인·프레이밍(모든 전송의 공통)
dotnet add package Communication.Network.TCP.Server     # TCP 서버
dotnet add package Communication.Network.TCP.Client     # TCP 클라이언트
dotnet add package Communication.Network.RUDP.Server    # RUDP 서버
dotnet add package Communication.Network.RUDP.Client    # RUDP 클라이언트
dotnet add package Communication.IPC.Stream             # 같은 머신 IPC(파이프·UDS)
```

`Server`/`Client`는 각각 짝이 되는 `.Shared` 패키지를 전이 의존으로 끌어온다. 버전을 고정하려면 `--version <x.y.z>`를 붙인다 — 현재 게시 버전은 [Packages](../03-Reference/Packages.md) 표가 기준이다(예: IPC.Stream의 3.x는 아직 미게시). README의 동일 목록은 영문이며 NuGet 패키지 페이지에 그대로 실린다.

## 1. Converter · Handler

```csharp
using System.Buffers;
using Communication.Shared.Messages;
using Communication.Shared.Sessions;

public sealed class ChatMessage { public string Text { get; set; } = ""; }

public sealed class DemoConverter : IMessageConverter
{
    public void Serialize(object message, IBufferWriter<byte> writer) { /* ... */ }
    public object Deserialize(ReadOnlySpan<byte> data) => /* ... */;
}

public sealed class ChatHandler : MessageHandler
{
    public ChatHandler(ISession session) : base(session)
    {
        Register<ChatMessage>(m => Console.WriteLine($"recv: {m.Text}"));
    }
}
```

## 2. TCP + keep-alive 옵션

```csharp
using Communication.Network.TCP;

var options = new TcpTransportOptions
{
    KeepAlive = new SocketKeepAliveOptions
    {
        Enabled = true,
        IdleTime = TimeSpan.FromSeconds(30),
        Interval = TimeSpan.FromSeconds(5),
    }
};

var connector = new TcpConnector();
if (!await connector.ConnectAsync("127.0.0.1", 7777, options)) return;

var session = new TcpSession(connector.Channel!, converter, s => new ChatHandler(s));

session.Disconnected += (_, e) =>
    Console.WriteLine($"disconnected: {e.Reason}" + (e.Exception is null ? "" : $" {e.Exception.Message}"));
```

서버 `TcpListener`에도 동일하게 `TcpTransportOptions.KeepAlive` 전달.

## 3. TCP 서버

```csharp
var listener = new TcpListener(IPAddress.Any, 7777); // using System.Net
listener.Accepted += channel =>
{
    var session = new TcpSession(channel, converter, s => new ChatHandler(s));
    session.Disconnected += (_, e) => Console.WriteLine($"peer left: {e.Reason}");
};
listener.Start(options);
```

## 4. 재접속 — `ReconnectingConnector<T>` (2026-11-29)

**재시도 수열(백오프·지터·상한)은 라이브러리 소관**이다(`Communication.Shared.Reconnect`). 끊기면 새 Session을 만드는 것은 그대로지만, “얼마나 기다려 재시도할지”를 앱이 직접 쓰지 않는다. 세션 재수립·상태 재전송은 여전히 앱 몫이다.

```csharp
using Communication.Shared.Reconnect;
using Communication.Shared.Sessions;

async Task RunClientAsync(CancellationToken ct)
{
    await using var reconnection = new ReconnectingConnector<TcpSession>(
        new ReconnectPolicy { InitialDelay = TimeSpan.FromMilliseconds(250), MaxDelay = TimeSpan.FromSeconds(30) });

    reconnection.StateChanged += state =>
        Console.WriteLine($"{state.Phase} attempt={state.Attempt} reason={state.Reason} next={state.NextDelay}");

    // 델리게이트는 “연결 + 세션 생성”을 한 번에 하고, 실패는 예외로 알린다.
    TcpSession? session = await reconnection.ConnectAsync(async token =>
    {
        var connector = new TcpConnector();
        if (!await connector.ConnectAsync(host, port, options, token))
            throw new IOException("connect failed");

        return new TcpSession(connector.Channel!, converter, s => new ChatHandler(s));
    }, ct);

    if (session is null) return; // 취소·MaxAttempts 소진

    var disconnect = new TaskCompletionSource<DisconnectReason>(TaskCreationOptions.RunContinuationsAsynchronously);
    session.Disconnected += (_, e) => disconnect.TrySetResult(e.Reason);
    await session.SendAsync(new ChatMessage { Text = "hello" });
    // ... 채팅 루프 ...

    if (await disconnect.Task == DisconnectReason.Local) return; // 사용자 종료 — 재접속 안 함
    // 끊겼으면 재connection.ConnectAsync(델리게이트, ct)를 다시 호출해 재시도 루프를 시작한다.
}
```

- `ConnectAsync`는 **한 번의 재시도 수열**을 돌린다 — 성공(`Reconnected`) 또는 `MaxAttempts` 소진·취소(`Stopped`)로 끝난다. 끊긴 뒤 다시 부르면 `Attempt`가 0에서 새로 시작한다.
- 실패마다 `ReconnectPolicy.NextDelay(attempt)`만큼 취소 가능한 대기 — 지연은 상한(`MaxDelay`)으로 클램프한 뒤 지터를 적용하고 **다시 클램프**한다(상한 초과 없음).
- `T`는 `IAsyncDisposable`이어야 한다. 세션 타입이 `IDisposable`이면 얇은 어댑터로 감싼다 — `Sandbox/Chat.RUDP`의 `ClientConnection` 참고.
- `DisposeAsync`는 30초 대기 중이라도 즉시 반환하고 예외를 흘리지 않는다.

서버 측: Accept → Session B 생성 → 첫 메시지에 `reconnectToken` → 앱 `PlayerRegistry`에서 유저에 Session B 장착, Session A 정리.

## 4-1. 관측성 — Meter 구독

라이브러리는 `Meter("Communication")` 하나로 세션·큐·핸드셰이크 지표를 노출한다(EventSource 아님). 구독하지 않으면 계측 비용은 0에 가깝다.

```csharp
using System.Diagnostics.Metrics;

var listener = new MeterListener
{
    InstrumentPublished = (instrument, l) => { if (instrument.Meter.Name == "Communication") l.EnableMeasurementEvents(instrument); },
};
listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
    Console.WriteLine($"{instrument.Name} += {value} ({string.Join(",", tags.ToArray().Select(t => $"{t.Key}={t.Value}"))})"));
listener.Start();
```

계측 이름·태그·의미 전체는 [Observability](../03-Reference/Observability.md). 계측을 구독하지 않아도 `ISession.SentCount`·`PendingBytes` 같은 **읽기 전용 집계**를 직접 읽을 수 있다.

## 5. RUDP

```csharp
using System.Net;
using Communication.Network.RUDP;
using Communication.Shared.Sessions;

// 서버 — 수락된 채널 위에 앱이 세션을 생성한다 (TCP와 동일 원칙)
using var listener = new RudpListener(IPAddress.Any, 32000);
listener.Accepted += channel =>
{
    var session = new RudpSession(channel, converter, s => new ChatHandler(s));
    session.Disconnected += (_, e) => Console.WriteLine($"client left: {e.Reason}");
};
listener.Start(new RudpTransportOptions { MaxConnections = 100 });
Console.WriteLine($"listening on {listener.LocalPort}");

// 클라이언트
var connector = new RudpConnector();
if (!await connector.ConnectAsync("127.0.0.1", 32000)) return;
var session = new RudpSession(connector.Channel!, converter, s => new ChatHandler(s));

// 메시지별로 전송 방식을 다르게 — RudpSendOptions
await session.SendAsync(chat,     RudpSendOptions.ReliableOrdered);   // 공용 인스턴스 — 할당 0
await session.SendAsync(position, RudpSendOptions.Unreliable);        // 빈도 높은 상태 동기화
await session.SendAndFlushAsync(important, new RudpSendOptions(RudpDeliveryMethod.ReliableSequenced));
```

- 옵션을 넘기지 않으면 **`ReliableOrdered`**로 간다.
- 분할 불가 방식(`Sequenced`·`ReliableSequenced`·`Unreliable`)으로 MTU 초과 payload를 보내면 `ArgumentException`이 나고 **세션이 `Disconnected(Error)`로 끊긴다** — 큰 메시지는 `ReliableOrdered`/`ReliableUnordered`로.
- 클라이언트는 세션(또는 채널)만 Dispose하면 내부 폴링 스레드·NetManager까지 정리된다. 서버는 `listener.Stop()`이 접속 중 peer에 끊김 메시지를 보낸다.
- 접속 수와 무관하게 호스트당 폴링 스레드 1개 — [ADR 0007](../05-Decisions/0007-rudp-three-way-split-and-polling.md).
- 실행 검증: `dotnet run --project Sandbox/Chat.RUDP -- --selftest` (5개 전송 방식 왕복 후 exit 0), 채팅은 `server [port]` / `client [port] [이름]` — `'!'` 접두 줄은 Unreliable로 전송.

## 6. 전송 보안 옵션 — TCP TLS · RUDP TLS · RUDP CRC32c

### RUDP TLS (DTLS 1.2)

```csharp
// 서버 — 개인 키 포함 인증서 설정(자체 서명·사내 CA 모두 가능, 게임 전용 서버는 핀닝 조합이 표준)
using X509Certificate2 certificate = LoadServerCertificate(); // RSA-2048+ 또는 ECDSA P-256
listener.Start(new RudpTransportOptions
{
    Tls = new RudpTlsOptions { ServerCertificate = certificate },
});

// 클라이언트 — 서버 인증서 DER의 SHA-256 지문으로 핀닝(미설정 시 기본 거부)
byte[] expectedDer = LoadPinnedCertificateDer();
await connector.ConnectAsync("127.0.0.1", port, new RudpTransportOptions
{
    Tls = new RudpTlsOptions
    {
        RemoteCertificateValidation = der =>
            RudpTlsOptions.GetSha256Fingerprint(der) == "ab:cd:…:ef",
    },
});
```

- 실행 검증: `dotnet run --project Sandbox/Chat.RUDP -- --tls-selftest`(핀닝 연결·전 방식 왕복·청킹 후 exit 0), 성능 게이트: `--bench [--tls] [크기] [횟수]`
- 상세 계약: [ADR 0009](../05-Decisions/0009-rudp-tls-dtls.md) · [Security & Production Checklist](Security.md)

### TCP TLS (SslStream)

```csharp
// 서버 — 인증서 설정 시 모든 수락 연결에 대해 핸드셰이크를 먼저 완료한 뒤 Accepted가 온다
listener.Start(new TcpTransportOptions
{
    Tls = new TcpTlsOptions { ServerCertificate = serverCert }, // X509Certificate
});

// 클라이언트 — 옵션만 설정하면 연결 후 핸드셰이크까지 마친 뒤 채널 노출
bool ok = await connector.ConnectAsync("game.example.com", 32000, new TcpTransportOptions
{
    Tls = new TcpTlsOptions(), // 기본 OS 검증(신뢰 체인·이름 일치). TargetHost 기본 = host 인자
});
```

- 핸드셰이크 실패(인증서 거부·프로토콜 위반)와 `HandshakeTimeout`(기본 15초) 초과는 — 클라이언트는 **연결 실패(`false`)**, 서버는 **연결 폐기 후 수락 계속**(상한 슬롯도 회수). 세션·프레이밍은 그대로.
- 개발용 자체 서명 인증서는 `RemoteCertificateValidation` 콜백에서 수용(지문 검사 권장) — **무조건 통과 콜백 금지(중간자 공격)**.
- TLS 1.3 주의: 클라이언트가 인증서를 거부해도 서버 쪽 핸드셰이크는 완료돼 `Accepted`가 발생할 수 있다 — 수용 핸들러는 언제나처럼 채널(세션)을 소유·정리.
- 실행 검증: `dotnet run --project Sandbox/Chat.TCP -- --tls-selftest`(자기서명 인증서를 지문으로 핀닝한 TLS 왕복 3회, 실패 시 exit 1), 평문 경로는 `--selftest`.
- 상세 계약: [ADR 0008](../05-Decisions/0008-tcp-tls-sslstream.md) · [Security & Production Checklist](Security.md)

### RUDP 패킷 무결성 (CRC32c)

```csharp
var options = new RudpTransportOptions { Crc32cEnabled = true }; // 양단 같은 설정 — 와이어 비호환
listener.Start(options);
bool ok = await connector.ConnectAsync("127.0.0.1", 32000, options);
```

- 패킷마다 CRC32c(4바이트) — 체크섬 위반 패킷(손상·위조)을 **프로토콜 처리 전에 폐기**한다(위조 접속 요청은 슬롯 예약도 없이 버림). IPv4 UDP 체크섬은 0일 수 있어 이 선별이 유일한 방어선이 될 수 있다.
- **검출 전용**이다 — 키 없는 CRC라 능동 공격자는 재계산할 수 있다. 기밀성·인증은 없다(평문 유지): 기밀성은 TCP TLS 또는 VPN 위 운용으로 확보.

## 7. 앱 하트비트

일반 메시지 + 앱 타이머. 타임아웃 시 `session.Disconnect()` → `Disconnected(Local)` 또는 앱이 `Remote`로 간주하고 재접속 루프.

## 관련

- [Configuration](../03-Reference/Configuration.md) · [Public-API](../03-Reference/Public-API.md) · [Implementation-Roadmap](../02-Architecture/Implementation-Roadmap.md)
