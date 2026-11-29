---
project: DS_Communication
type: reference
status: draft
tags: [reference, api]
updated: 2026-11-29
---

# Public API

합의된 공개 계약. ADR: [[0004-send-options-and-handler-api]], [[0006-session-ownership-and-converter]], [[0003-connection-lifecycle-options]], [[0007-rudp-three-way-split-and-polling]].

## Connect / Listen — Session은 앱이 생성

```text
// Client
Task<bool> ConnectAsync(..., CancellationToken cancellationToken = default);
IByteChannel? Channel { get; }     // TCP / TCP_IOCP — Connect 성공 후; 새 시도 시작 시 이전 값 제거(실패 시 null)
IMessageChannel? Channel { get; }  // RUDP — Connect 성공 후; 새 시도 시작 시 이전 값 제거(실패 시 null)

// 앱
if (!await connector.ConnectAsync(host, port)) return;
var session = new TcpSession(connector.Channel, converter, s => new ChatHandler(s));   // TCP
var session = new RudpSession(connector.Channel, converter, s => new ChatHandler(s));   // RUDP

// Server
listener.Accepted += channel => { var session = new TcpSession(channel, ...); };
listener.Start(...);
```

`Accepted`는 수락 루프가 수락마다 최신 구독자를 읽는다 - `Start` 이후 구독자도 채널을 받는다. `TcpListener.Accepted`는 `IByteChannel`, `RudpListener.Accepted`는 `IMessageChannel`을 넘긴다(세션 생성은 언제나 앱 - [[0006-session-ownership-and-converter]]). **RUDP `Accepted`에서는 세션을 통지 시점에 동기 생성해야 한다** - 메시지 단위 채널은 구독 전 도착 메시지를 버퍼링하지 않아, 채널을 다른 스레드로 넘겨 생성을 미루면 그 사이 메시지가 유실된다(TCP는 스트림 버퍼링으로 동일 창구가 없다).

**커넥터 단일 비행** — 커넥터 인스턴스당 한 번에 하나의 `ConnectAsync`만 진행한다(동시 호출은 비보호 — 재시도는 순차 진행하거나 인스턴스를 새로 만든다). 인자 검증은 양 스택 공통: `host`가 `null`이면 `ArgumentNullException`(직전 버전까지 TCP는 `false`를 반환했음 — 통일). **검사 순서도 동일** — 취소 토큰을 먼저 검사하므로, 이미 취소된 토큰과 `null` host를 함께 넘기면 양 스택 모두 `OperationCanceledException`이 이긴다(`ConnectorValidationParityTests`가 고정).

## TCP keep-alive (사용자 설정)

TCP / TCP_IOCP Connector·Listener 생성 시 옵션으로 전달.

```text
class SocketKeepAliveOptions
{
    bool Enabled;
    TimeSpan IdleTime;      // 유휴 후 첫 probe (OS 지원 범위)
    TimeSpan Interval;      // probe 간격
}

class TcpTransportOptions
{
    SocketKeepAliveOptions? KeepAlive;  // null = OS 기본, 명시 시 적용
    bool NoDelay;                       // TCP_NODELAY, 기본 true (라이브러리 coalesce와 중복되는 Nagle 해제)
    int? MaxConnections;                // 동시 수락 상한, null = 무제한
    int? ConnectTimeout;                // 연결 시도 상한(ms), null = OS 기본(SYN 재시도 수십 초)
    TcpTlsOptions? Tls;                 // TLS(SslStream) 옵션, null = 평문(기존 동작)
}

class TcpTlsOptions
{
    X509Certificate? ServerCertificate;             // 리스너 전용 — 설정 시 수락 연결마다 핸드셰이크 선행
    string? TargetHost;                             // 클라이언트 SNI·이름 검증, null = ConnectAsync의 host
    RemoteCertificateValidationCallback? RemoteCertificateValidation; // 클라이언트 검증 콜백, null = OS 기본
    int HandshakeTimeout;                           // 핸드셰이크 상한(ms), 기본 15000
}
```

- `Enabled = false` 또는 옵션 생략: keep-alive 변경 없음(또는 OS 기본).
- Unity/netstandard2.1에서 일부 필드는 OS가 무시할 수 있음 — 문서/Configuration에 플랫폼 노트.
- `Tls`는 하위호환 추가(기본 `null` = 평문 그대로). 서버는 `ServerCertificate`, 클라이언트는 옵션 자체로 TLS를 켠다 — 세부 계약·TLS 1.3 노트는 [[../03-Reference/Configuration|Configuration]] `TcpTlsOptions` 항.
- `TcpTlsOptions.MinimumTlsVersion`은 **허용 집합**(하한 아님)이고 기본은 TLS 1.2 + TLS 1.3이다(2026-11-28 기본값 수정 — 이전 기본 `Tls12`는 1.3을 조용히 꺼뜨렸다). 이름은 하위호환으로 유지됐고, `DefaultMinimumTlsVersion` 상수는 내려가지 않는 하한 `Tls12`로 남는다.

## ISession

```text
Task SendAsync(object message);
Task SendAsync(object message, SendOptions? options);
Task SendAndFlushAsync(object message, SendOptions? options = null, CancellationToken cancellationToken = default);

void Disconnect();
bool IsConnected();

// 읽기 전용 집계(2026-11-29) — 기본 구현(DIM)은 0을 반환하므로 기존 구현체는 깨지지 않는다
long SentCount { get; }
long ReceivedCount { get; }
long SendFailedCount { get; }
long DroppedCount { get; }
long PendingMessages { get; }
long PendingBytes { get; }

event EventHandler<DisconnectedEventArgs> Disconnected; // 세션당 1회 + 늦은 구독 즉시 재생(구독당 1회)
// DisconnectedEventArgs.Reason: DisconnectReason { Local, Remote, Error, Timeout, FlowControl }
// DisconnectedEventArgs.Exception? (Error·FlowControl·TCP 경로 Timeout일 때; RUDP 전송 끊김 통지는 null)
```

`Session.SessionId`(long)는 프로세스 전역 단조 증가 식별자다 — 계측 태그 `session_id`로 쓰이며, 앱 로깅 상관관계에도 쓸 수 있다.

**재접속 이벤트 없음.** 재시도 루프는 `ReconnectingConnector<T>`가 제공하고, 세션 재수립·상태 재전송은 여전히 앱(DRPC) 몫이다 — 아래 § 재연결.

## 런타임 의미 (합의 2026-08-31)

- 끊김·Dispose·파이프라인 미부착 세션의 `SendAsync` / `SendAndFlushAsync`는 **예외로 완료된 Task**를 반환한다 (동기 throw 아님, 무시 아님). `SendAndFlushAsync`는 토큰이 이미 취소됐으면 큐잉 없이 즉시 취소 완료 Task를 반환한다.
- **`SendAndFlushAsync` 완료 시점의 계상 순서**: flush가 완료된 메시지는 그 시점에 **이미 `SentCount`와 `communication.messages.sent`에 반영되어 있다** — `await SendAndFlushAsync(...)` 직후 `SentCount`를 읽으면 그 메시지가 포함된다. 계상(`SentCount`·`RecordSent`)이 flush 통지보다 **먼저**이고, `MaxPendingMessages` 슬롯 해제만 Dispose 경합 안전을 위해 flush 뒤에 남는다(해제는 계상과 무관하므로 관측 순서에 영향 없음). 바이트 채널 경로는 배치 단위로 계상하므로, 한 배치의 flush가 완료된 시점의 `SentCount`는 그 배치 메시지 전부를 포함할 수 있다 (2026-11-29, COM-ARCH-003).
- 큐 백프레셔 상한 도달 시 **공간 날 때까지 비동기 대기**한다 (드롭·예외 아님). 메시지 채널(`IMessageChannel`) 수신 경로는 **슬롯 대기(메시지 보유)까지 상한에 포함**해 강제하고, 초과 시 `DisconnectReason.FlowControl`로 **실패 폐쇄 단절** — 무제한 누적 없음 (바이트 채널 경로는 수신 루프가 추가 읽기를 멈추는 백프레셔 유지).
- **대기자 수는 상한 밖**이다: `MaxPendingMessages`는 큐 점유를 제한할 뿐 `SendAsync`에서 슬롯을 기다리는 호출자 수를 세지 않는다 — 대기 중인 호출자도 자기 메시지를 보유하므로, 생산자를 무제한으로 몰아넣는 앱은 자체 동시성 상한으로 막아야 한다. **대기 자체엔 타임아웃이 없고 호출자 토큰으로 끝낼 수도 없다**(`SendAsync`엔 토큰 인자가 없고, `SendAndFlushAsync`의 토큰은 메시지가 큐에 들어간 뒤 flush 단계만 취소한다) — 대기는 슬롯이 나거나 파이프라인이 멈추거나 Dispose될 때만 끝난다. 마감이 필요하면 반환된 Task를 자체 타임아웃과 `Task.WhenAny`로 경주시켜 **대기를 포기**해야 하며(전송 취소 아님). 수신측 상한 초과로 끊길 때 버려지는 것은 **슬롯을 얻지 못한 그 메시지 하나**뿐이며(`MessagePipeline.DroppedCount`에 계수, 재전송 없음) — 이미 디스패치 큐에 들어간 메시지는 종료 드레인에서 핸들러로 계속 전달된다.
- 핸들러 `Action`이 던진 예외는 **Trace 후 수신 루프 계속** — 세션 끊김으로 격상하지 않는다.
- 송신 직렬화·프레임 검증 실패는 **해당 항목의 플러시만 예외 완료**하고 송신 루프 계속 — 세션 끊김으로 격상하지 않는다 (수신 격리와 대칭).
- `InlineDispatch` 기본 `false` (내부 큐) — [[../03-Reference/Configuration|Configuration]].

## SendOptions

```text
class SendOptions { }                       // Shared — 빈 마커 클래스

enum RudpDeliveryMethod                     // LiteNetLib DeliveryMethod와 같은 이름·같은 값
{
    ReliableUnordered = 0,                  // 유실·중복 없음, 순서 보장 없음
    Sequenced         = 1,                  // 유실 가능, 중복 없음, 순서 보장 (오래된 패킷 드롭)
    ReliableOrdered   = 2,                  // 유실·중복 없음, 순서 보장 (기본값)
    ReliableSequenced = 3,                  // 마지막 패킷만 신뢰, 분할 불가
    Unreliable        = 4,                  // 유실·중복 가능, 순서 보장 없음
}

sealed class RudpSendOptions : SendOptions
{
    RudpSendOptions(RudpDeliveryMethod deliveryMethod);
    RudpDeliveryMethod DeliveryMethod { get; }

    // 송신 경로 할당 0 — 공용 인스턴스
    static RudpSendOptions ReliableOrdered { get; }
    static RudpSendOptions ReliableUnordered { get; }
    static RudpSendOptions Sequenced { get; }
    static RudpSendOptions ReliableSequenced { get; }
    static RudpSendOptions Unreliable { get; }
}
```

메시지별로 다른 전송 방식을 지정할 수 있다:

```text
await session.SendAsync(chatMessage, RudpSendOptions.ReliableOrdered);
await session.SendAsync(position,    RudpSendOptions.Unreliable);
```

- `options`가 `null`이거나 `RudpSendOptions`가 아니면 **`ReliableOrdered`**로 보낸다.
- LiteNetLib 타입은 공개 API에 나타나지 않는다 — `RudpDeliveryMethod` → `DeliveryMethod` 매핑은 `RudpMessageChannel` 내부.

## RUDP (LiteNetLib)

```text
sealed class RudpListener : IDisposable
{
    RudpListener(IPAddress address, int port);
    void Start(RudpTransportOptions? options = null);
    void Stop();
    event Action<IMessageChannel> Accepted;   // 세션 생성은 앱이
    int LocalPort { get; }                    // 포트 0 바인딩 시 실제 포트
    int ActiveConnectionCount { get; }        // MaxConnections 상한 기준
}

sealed class RudpConnector
{
    Task<bool> ConnectAsync(string host, int port, RudpTransportOptions? options = null,
                            CancellationToken cancellationToken = default);
    IMessageChannel? Channel { get; }         // 성공 후; 실패 시 null(재시도 시작 시 이전 채널 노출 제거 — 오래된 채널 재사용 방지)
                                              // 단일 비행: 인스턴스당 1개 동시 시도만 · host == null → ArgumentNullException
}

class RudpTransportOptions
{
    int? MaxConnections;            // 동시 수락 상한, null = 무제한
    int DisconnectTimeout;          // 끊김 판정(ms), 기본 5000 — UDP half-open 감지의 유일한 신호
    string ConnectionKey;           // 접속 검증 키, 기본 "DS_Communication.RUDP"
    bool IPv6;                      // 기본 false (IPv4만)
    bool Crc32cEnabled;             // 패킷 무결성(CRC32c) 검사, 기본 false — 양단 같은 설정 필요(와이어 비호환)
    int? ConnectTimeout;            // 연결 시도 상한(ms), null = LiteNetLib 기본(≈5초)
    RudpTlsOptions? Tls;            // 전송 TLS(DTLS 1.2, BouncyCastle), 기본 null = 평문 — 양단 같은 설정 필요
}

delegate bool RudpRemoteCertificateValidation(byte[] serverCertificateDer);

sealed class RudpTlsOptions
{
    X509Certificate2? ServerCertificate;             // 서버 전용 — 개인 키 포함 필수(RSA/ECDSA)
    string? TargetHost;                              // 클라 전용 — SAN/CN 이름 일치 검증(옵트인 필요)
    bool AllowNameOnlyCertificateMatch;              // 이름 일치 단독 수용 옵트인(2.7.0+, 기본 false — 만료검사는 강제)
    RudpRemoteCertificateValidation? RemoteCertificateValidation;  // 클라 전용 — 핀닝(검증 수단 없으면 기본 거부)
    int HandshakeTimeout;                            // 핸드셰이크 상한(ms), 기본 15000 — 슬로로리스 방어
    static string GetSha256Fingerprint(byte[] certificateDer);      // 핀닝 비교용 지문(16진 콜론)
}

class RudpSession : Session
{
    RudpSession(IMessageChannel channel, IMessageConverter converter,
                Func<ISession, IMessageHandler> handlerFactory, MessageQueueOptions? queueOptions = null);
}

sealed class RudpMessageChannel : IMessageChannel
{
    bool IsConnected { get; }
    ValueTask SendAsync(ReadOnlyMemory<byte> payload, SendOptions? options = null, CancellationToken ct = default);
    event Action<ReadOnlyMemory<byte>> MessageReceived;   // 폴링 스레드에서 발생, payload는 콜백 안에서만 유효
    void Dispose();
}
```

**RUDP 런타임 의미**

- **수신 스레딩**: 호스트(리스너/커넥터)당 전용 폴링 스레드 1개. 스레드 수는 접속 수와 무관하게 고정이고, 앱 핸들러는 `MessagePipeline`의 세션별 디스패치 큐에서 돌아 폴링 스레드를 점유하지 않는다.
- **MTU 가드**: 분할 불가 방식(`Sequenced`·`ReliableSequenced`·`Unreliable`)으로 `peer.GetMaxSinglePacketSize(method)` 초과 payload를 보내면 `SendAsync`가 **`ArgumentException`**. 이 예외는 파이프라인에서 채널 오류로 취급되어 해당 항목 flush를 예외 완료시키고 **세션을 `Disconnected(Error)`로 끊는다**(예외는 `DisconnectedEventArgs.Exception`에 보존). 「송신 실패 항목 격리」는 직렬화 실패에만 적용된다.
- **원격 끊김**: 메시지 채널 경로에는 수신 루프가 없어 `RudpSession`이 채널의 peer 끊김 통지를 `Session.Disconnected`로 이어 붙인다. LiteNetLib 이유 → Shared `DisconnectReason` 매핑: `Timeout`→Timeout, `RemoteConnectionClose`→Remote, `DisconnectPeerCalled`→Local, 나머지→Error.
- **접속 수 상한**: `MaxConnections`는 접속 요청 시점에 슬롯을 **예약**해 검사한다(같은 폴링 배치의 다수 요청이 상한을 함께 넘지 못함). 초과·키 불일치는 `Reject()` 되고 `Accepted` 통지가 없다. peer 끊김 또는 채널 Dispose 시 슬롯 회수.
- **자원 소유**: 클라이언트는 peer가 하나뿐이라 `RudpMessageChannel.Dispose()`가 내부 호스트(폴링 스레드·NetManager)까지 정리한다. 서버 채널은 호스트를 소유하지 않으며 `RudpListener.Stop()`이 `NetManager.Stop(true)`로 접속 중 peer에 끊김 메시지를 보낸다.
- **TLS(DTLS 1.2)**: `Tls` 설정 시 연결 확립 후 신뢰 채널 위에서 핸드셰이크를 완료한 뒤에만 채널 전달(실패·상한 초과는 폐기 + 슬롯 회수). 앱은 `IMessageChannel` 그대로 — BC 타입 비노출, 메시지 경계는 내부 3바이트 봉투+청킹로 보존(16,381B 초과는 `ReliableOrdered`만, 64MB 상한, 위반 수신 fail-closed). 클라 검증 미설정 시 기본 거부 — [[../05-Decisions/0009-rudp-tls-dtls|ADR 0009]].
- **하트비트·재접속은 앱**. `DisconnectTimeout`(기본 5000ms)이 UDP half-open 감지의 유일한 신호다 — [[0003-connection-lifecycle-options]].

## IPC.Stream (Named Pipe)

```text
sealed class IpcConnector
{
    Task<bool> ConnectAsync(string pipeName, IpcTransportOptions? options = null,
                            CancellationToken cancellationToken = default);
    IByteChannel? Channel { get; }              // 성공 후; 실패 시 null(재시도 시작 시 이전 채널 제거)
                                               // 단일 비행: 인스턴스당 1개 동시 시도만 · pipeName == null → ArgumentNullException
}

sealed class IpcListener : IDisposable
{
    IpcListener(string pipeName);
    void Start(IpcTransportOptions? options = null);
    void Stop();                                // 수락 루프 종료까지 bounded(2초) 대기 후 반환 — 인스턴스 제거 경합 차단
    event Action<IByteChannel> Accepted;        // 세션 생성은 앱이 · 최신 구독자
    string PipeName { get; }
    int ActiveConnectionCount { get; }          // MaxConnections 상한 기준
}

class IpcSession : Session
{
    IpcSession(IByteChannel channel, IMessageConverter converter,
               Func<ISession, IMessageHandler> handlerFactory, MessageQueueOptions? queueOptions = null);
}

sealed class NamedPipeByteChannel : IByteChannel
{
    NamedPipeByteChannel(PipeStream stream);    // Dispose가 파이프를 닫는다(연결 단절)
    bool IsConnected { get; }                   // 최선 신호 — 실제 감지는 읽기/쓰기 기반(TCP Socket.Connected와 동일 주의)
}

class IpcTransportOptions
{
    int? ConnectTimeout;                        // 클라 연결 상한(ms), null = 무한 대기(플랫폼 기본). 0·음수 거부
    int? MaxConnections;                        // 리스너 동시 수락 상한, null = 무제한. 0·음수 거부
}
```

**IPC 런타임 의미** — 전송이 같은 머신에 한정되므로 keep-alive·TLS 옵션이 없다(신뢰 경계는 OS ACL 기본 same-user). 나머지 공개 계약(연결 실패=`false`·취소=`OperationCanceledException`, 끊긴 세션 송신=faulted Task, `Disconnected` 1회·늦은 구독 재생)은 TCP와 동일.

- **플랫폼 노트**: Windows는 파이프 인스턴스 다중 수락. Unix는 파이프명당 활성 서버 인스턴스 1개(플랫폼 제약) — 활성 연결이 이름을 점유하는 동안 다음 인스턴스 생성을 50ms 백오프로 재시기하고, 연결 종료 시 자동 재개. 다중 연결 Unix IPC는 UDS 후속 전송 과제 ([[../05-Decisions/0013-ipc-stream-named-pipe|ADR 0013]]).
- **`Stop()` 의미론**: 파이프는 인스턴스별 핸들이라 제거가 비동기면 Stop→재시작 직후 연결이 "폐기 중 인스턴스"에 붙어 connect 성공 직후 단절되는 창구가 생긴다. `Stop()`은 이 창구를 없애기 위해 수락 루프 종료를 bounded 대기한다(TCP의 단일 리스닝 소켓에는 이 창구가 없음).

## Handler

```text
interface IMessageHandler
{
    void HandleMessage(object message);
}
```

## Converter

```text
interface IMessageConverter
{
    void Serialize(object message, IBufferWriter<byte> writer);
    object Deserialize(ReadOnlySpan<byte> message);
}
```

## 재연결 — `ReconnectingConnector<T>` / `ReconnectPolicy` (2026-11-29)

재연결 **정책·루프는 전송 계층(Shared) 소관**이다. 앱(DS_RPC 등)은 이 API를 소비만 한다. 세션 재수립·애플리케이션 상태 재전송 프로토콜은 범위 밖(앱 몫).

```text
public sealed record ReconnectPolicy
{
    TimeSpan InitialDelay { get; init; }   // 기본 250ms
    TimeSpan MaxDelay { get; init; }       // 기본 30s — 지터 적용 후에도 절대 넘지 않는다
    double   Multiplier { get; init; }     // 기본 2.0 (>= 1)
    double   JitterFactor { get; init; }   // 기본 0.2 (0~1) — 지연의 ±비율
    int?     MaxAttempts { get; init; }    // 기본 null = 무제한

    static TimeSpan MaxDelayLimit { get; } // ≈49.7일 — 타이머가 받는 최대 지연(uint.MaxValue-1 ms)

    TimeSpan NextDelay(int attempt, Random? random = null); // 순수 계산 — 같은 입력이면 같은 출력(결정적 난수 주입 가능)
}

public sealed class ReconnectingConnector<T> : IAsyncDisposable where T : IAsyncDisposable
{
    ReconnectingConnector(ReconnectPolicy? policy = null);   // null이면 ReconnectPolicy.Default

    bool IsConnected { get; }
    int  Attempt { get; }                                    // 연속 실패 횟수(성공 시 0으로 리셋)
    event Action<ReconnectState>? StateChanged;              // Reconnecting | Reconnected | AttemptFailed | Stopped

    Task<T?> ConnectAsync(Func<CancellationToken, Task<T>> connect, CancellationToken cancellationToken = default);
}
```

계약:

- **attempt 번호**: `NextDelay(0)`이 첫 재시도 지연이다 — `NextDelay(attempt)`는 `InitialDelay * Multiplier^attempt`를 상한·지터로 클램프한 값.
- **지연 상한은 두 겹**: `MaxDelay`(기본 30s)는 지터 적용 후의 상한이고, 절대 상한 `ReconnectPolicy.MaxDelayLimit`(≈49.7일 = `uint.MaxValue - 1` ms — `Task.Delay`/`Timer`가 받는 최대값)을 넘으면 `NextDelay`가 `ArgumentOutOfRangeException`으로 거부한다. 루프도 그 상한으로 지연을 한 번 더 클램프하고, 그래도 런타임이 거부하면(더 작은 타이머 한계) `Stopped`(`DisconnectReason.Error`)로 보고하고 `null`을 반환한다 — `ConnectAsync`의 Task는 fault하지 않는다.
- `connect` 델리게이트가 `null`을 반환하거나 예외를 던지면 실패로 보고 `NextDelay`만큼 **취소 가능한** 대기 후 재시도한다(대기 중 취소 → `Stopped`, 예외 없이 `null` 반환).
- **취소는 성공과의 경합에서 이긴다**: 루프가 연결을 인계받기 전에 취소가 관측되면 그 시도가 만든 연결은 Dispose되고 호출자는 `null`(과 `Stopped`)을 받는다 — 취소한 호출자가 살아 있는 연결을 돌려받지 않는다. 인계·`Reconnected` 통지 뒤에 도착한 취소는 성공을 뒤집지 않는다.
- 성공 시 `Attempt = 0`, `IsConnected = true`, `Reconnected` 이벤트. 이전 연결은 반환하지 않는다 — 델리게이트가 소유권을 갖는다.
- `StateChanged`의 `AttemptFailed`는 `ReconnectState.Reason`(`DisconnectReason`: `Timeout`/`Error`/`Local`)과 원인 예외를 담는다.
- **동시 호출**: 진행 중인 루프가 있으면 새 루프를 만들지 않고 같은 Task를 돌려준다(단일 비행). 루프는 시작한 호출자의 것이므로 **합류 호출의 토큰은 그 루프를 멈추지 않는다** — 대기를 끝내려면 `DisposeAsync`를 호출한다.
- `DisposeAsync`는 대기 중이면 즉시 종료하고 예외를 흘리지 않는다. 보유 중인 연결(`T`)도 함께 Dispose한다.
- `T`는 `IAsyncDisposable`이어야 한다 — 세션 계층(`IDisposable`)은 앱이 어댑터로 감싼다(Sandbox `Sandbox/Chat.RUDP` 예시).
- **루프는 끊김을 스스로 감지하지 않는다** — 재시도는 `ConnectAsync`를 다시 호출할 때(또는 앱이 `Disconnected`를 받고 호출할 때) 시작된다.

```csharp
await using var reconnection = new ReconnectingConnector<MyTransport>(
    new ReconnectPolicy { InitialDelay = TimeSpan.FromMilliseconds(250), MaxAttempts = 10 });

MyTransport? connection = await reconnection.ConnectAsync(async ct =>
{
    if (!await connector.ConnectAsync(host, port, cancellationToken: ct)) throw new InvalidOperationException("connect failed");
    return new MyTransport(connector.Channel!);   // 실패는 예외로 알린다(또는 null)
});
```

## 관측성 — `Meter("Communication")`

계측 이름·태그·구독 예시는 [[../03-Reference/Observability|Observability]]에 고정했다. `MessagePipeline`의 기존 카운터(`SentCount`/`SendFailedCount`/`DroppedCount`)는 그대로 두고 계측에 연결했다.

```text
MessagePipeline
{
    string? Transport { get; set; }   // "tcp" | "rudp" | "ipc" — 계측 태그
    string? SessionId { get; set; }   // 계측 태그(활성 세션만)
    long SentCount { get; }
    long ReceivedCount { get; }
    long SendFailedCount { get; }
    long DroppedCount { get; }
    long PendingMessages { get; }
    long PendingBytes { get; }        // 예산 모드에서만 0이 아니다
}
```

## 관련

- [[../04-Guides/Getting-Started|Getting-Started]]
- [[../03-Reference/Observability|Observability]] — 계측 이름표·태그·구독 코드
- [[Session]] · [[Handler]] · [[Pipeline]] · [[Channel]]
- [[Implementation-Roadmap]] · [[../03-Reference/Configuration|Configuration]]
