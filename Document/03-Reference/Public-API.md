---
project: DS_Communication
type: reference
status: draft
tags: [reference, api]
updated: 2026-11-30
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
    bool Enabled;           // 기본 true — 아래 세 값의 전제(SO_KEEPALIVE)
    TimeSpan IdleTime;      // 유휴 후 첫 probe (TCP_KEEPIDLE, macOS TCP_KEEPALIVE), 0 = 미적용
    TimeSpan Interval;      // probe 간격 (TCP_KEEPINTVL), 0 = 미적용
    int RetryCount;         // 무응답 probe 횟수(TCP_KEEPCNT), 0 = 미적용(플랫폼 기본 유지)
}

class TcpTransportOptions
{
    SocketKeepAliveOptions? KeepAlive;  // 기본 활성 인스턴스(60s/15s/4). null = keep-alive 미적용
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
    bool CheckCertificateRevocation;                // 기본 false — true면 체인 검증에 CRL/OCSP 조회 포함(해지 거부·조회 불가 시 실패), 양쪽 적용

    // 상호 TLS · 회전 · 만료 경고 (2026-11-29, 3.0.0)
    bool RequireClientCertificate;                              // 서버 전용, 기본 false = 기존 동작(클라이언트 인증서 요청 안 함)
    X509CertificateCollection? ClientCertificates;               // 클라이언트 전용, 기본 null = 제시 안 함
    RemoteCertificateValidationCallback? ClientCertificateValidation; // 서버 전용 — 클라이언트 인증서 검증
    TimeSpan? CertificateExpiryWarningWindow;                    // 기본 null = 검사 꺼짐. 0·음수 거부
    Action<TcpCertificateExpiryWarning>? CertificateExpiringSoon;
}

readonly struct TcpCertificateExpiryWarning
{
    string Thumbprint;            // SHA-1 16진 — 주체(CN)는 담지 않는다(개인정보)
    DateTime NotAfter;            // 인증서 만료 시각(로컬)
    TimeSpan Remaining;           // 남은 시간(만료 후엔 음수)
    bool IsServerCertificate;     // true = 리스너 서버 인증서, false = 클라이언트 인증서
}

sealed class TcpConnector
{
    Task<bool> ConnectAsync(string host, int port, TcpTransportOptions? options = null,
                            CancellationToken cancellationToken = default);
    IByteChannel? Channel { get; }          // 성공 후; 실패·새 시도 시작 시 null(이전 값 제거)
}

sealed class TcpListener : IDisposable
{
    void RotateCertificate(X509Certificate certificate);   // 실행 중 서버 인증서 교체 — 신규 연결부터 적용
}
```

- `KeepAlive = null` 또는 `Enabled = false`: keep-alive를 켜지 않는다(`SO_KEEPALIVE` 미적용). 기본은 **활성 인스턴스**(2026-11-10: `IdleTime` 60초, `Interval` 15초, `RetryCount` 4).
- 값은 **관리 `SocketOptionName`** 으로 넘기므로 플랫폼 매핑은 .NET 런타임이 소유한다(2026-12-01, COM-PERF-006). 적용은 필드 단위 best-effort — 한 필드가 플랫폼에 없으면 그 필드만 무시되고 나머지는 적용되며 예외를 던지지 않는다. 세부 매핑·플랫폼 차이는 [[../03-Reference/Configuration|Configuration]] `SocketKeepAliveOptions` 항.
- Unity/netstandard2.1에서 일부 필드는 OS가 무시할 수 있음 — 문서/Configuration에 플랫폼 노트.
- `Tls`는 하위호환 추가(기본 `null` = 평문 그대로). 서버는 `ServerCertificate`, 클라이언트는 옵션 자체로 TLS를 켠다 — 세부 계약·TLS 1.3 노트는 [[../03-Reference/Configuration|Configuration]] `TcpTlsOptions` 항.
- `TcpTlsOptions.MinimumTlsVersion`은 **허용 집합**(하한 아님)이고 기본은 TLS 1.2 + TLS 1.3이다(2026-11-28 기본값 수정 — 이전 기본 `Tls12`는 1.3을 조용히 꺼뜨렸다). 이름은 하위호환으로 유지됐고, `DefaultMinimumTlsVersion` 상수는 내려가지 않는 하한 `Tls12`로 남는다.

### 상호 TLS · 인증서 회전 (2026-11-29, COM-F07 · 3.0.0)

- **상호 TLS는 옵트인**이고 기본값은 기존 동작 그대로다(서버는 클라이언트 인증서를 요청하지 않는다). `RequireClientCertificate = true`면 클라이언트 인증서 없는 핸드셰이크가 실패한다(fail-closed). 검증은 `ClientCertificateValidation`이 있으면 그 콜백, 없으면 OS 신뢰 저장소·체인·유효기간 — 자체 서명 클라이언트 인증서는 사설 CA를 `X509Chain`(`CustomRootTrust`)으로 신뢰시키지 않는 한 거부된다.
- **클라이언트 인증서 제시**는 `ClientCertificates`(개인 키 포함)로 한다. 커넥터는 호출마다 옵션을 읽으므로, 다음 `ConnectAsync` 전에 컬렉션을 교체하면 그 연결부터 새 인증서가 쓰인다 — **진행 중 연결은 핸드셰이크한 인증서를 그대로 유지**한다.
- **서버 인증서 회전**: `TcpListener.RotateCertificate(cert)`가 실행 중 리스너의 인증서를 교체한다. 정책은 **신규 연결부터 적용, 기존 연결 유지** — `SslStream`은 핸드셰이크한 인증서를 계속 쓰므로 살아 있는 세션이 끊기지 않는다. 구 인증서를 고정(pinning)한 클라이언트는 다음 연결부터 거부된다(의도된 마이그레이션 창). 회전은 개인 키 없는 인증서·만료된 인증서·미기동 리스너·TLS 미설정 리스너를 거부한다(fail-closed: 실패할 핸드셰이크를 만들지 않는다). `Start`에 넘긴 옵션 객체의 `ServerCertificate`도 함께 갱신된다.
- **만료 임박 감지**: `CertificateExpiryWarningWindow`(기본 `null` = 꺼짐)를 설정하면 핸드셰이크 성공 직후(리스너: 서버 인증서, 클라이언트: `ClientCertificates`의 각 인증서)와 회전 직후에 `CertificateExpiringSoon`이 호출된다. 경고는 지문·만료 시각·남은 시간만 담는다(주체 미포함). 훅이 던진 예외는 Trace 후 무시되므로 **연결을 실패시키지 않는다** — 감지·운영 알림용이지 검증 수단이 아니다.
- **실패 사유 계상**: 서버는 `RequireClientCertificate`로 인증서를 요구한 상태에서 **피어 인증서 때문에** 핸드셰이크가 실패하면 — 검증 콜백 거부, 인증서 미제시, 콜백 없는 OS 기본 검증 거부 모두 — `communication.handshakes.failed`와 `communication.connect.rejected`에 `reason=client_certificate`를 붙인다(콜백이 없으면 플랫폼 기본 판정 규칙을 그대로 대신 물으므로 Windows·Linux 사유가 같다). 콜백 없는 상태의 그 밖의 TLS 실패는 `tls_handshake`, 시간 초과는 `timeout`이다. 클라이언트측 `reason=server_certificate`는 여전히 `RemoteCertificateValidation` 콜백이 거부를 결정한 경우에만 붙는다. 로그는 지문·`SslPolicyErrors`만 남기고 주체(CN)는 남기지 않는다.
- **RUDP(DTLS)는 대상 아님**: 클라이언트 인증서·회전은 TCP TLS 전용이다. DTLS 1.3/PSK/세션 재개와 함께 v1 범위 밖으로 남는다 — [[../05-Decisions/0009-rudp-tls-dtls|ADR 0009]].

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
// DisconnectedEventArgs.Reason: DisconnectReason { Local, Remote, Error, Timeout, FlowControl, RateLimit }
// DisconnectedEventArgs.Exception? (Error·FlowControl·TCP 경로 Timeout·RateLimit(Disconnect 정책)일 때; RUDP 전송 기원 FlowControl은 상한 값을 담은 예외 / Local·Remote는 null)
// 구독자 예외는 격리된다 — 던진 핸들러는 Trace로 남고 나머지 구독자는 그대로 호출되며, teardown(스트림 실패·수신 루프 종료)은 반드시 진행된다(2026-12-01, COM-ARCH-014)
```

**송신 거부 예외** — `SendAndFlushAsync`는 `MaxPendingBytes`·`CategoryByteBudgets` 예산을 넘는 메시지에서 `SendRejectedException`(사유 문자열 포함)을 던진다. 발사-망각 `SendAsync`는 같은 상황에서 그 메시지만 드롭하고 세션을 유지한다(`SendFailedCount`로 계측) — 어느 쪽도 세션을 끊지 않는다.

`Session.SessionId`(long)는 프로세스 전역 단조 증가 식별자다 — 계측 태그 `session_id`로 쓰이며, 앱 로깅 상관관계에도 쓸 수 있다.

**재접속 이벤트 없음.** 재시도 루프는 `ReconnectingConnector<T>`가 제공하고, 세션 재수립·상태 재전송은 여전히 앱(DRPC) 몫이다 — 아래 § 재연결.

## 스트리밍 — `OpenStreamAsync` / `IStreamHandle` (2026-11-30, COM-F08 · 3.2.0)

큰 페이로드를 **메시지 큐를 거치지 않고** 조각내어 흘려보내는 채널. `ISession`이 아니라 `Session`·`MessagePipeline`에 붙는다(이벤트 멤버는 인터페이스 기본 구현으로 표현할 수 없고, 기존 구현체를 깨지 않기 위해). 결정: [[../05-Decisions/0017-streaming-channel|ADR 0017]], 사용법: [[../04-Guides/Streaming|Streaming]].

```text
// MessagePipeline · Session 공통
Task<IStreamHandle> OpenStreamAsync(string route, StreamOptions? options = null, CancellationToken cancellationToken = default);
event EventHandler<StreamOpenedEventArgs> StreamOpened;   // 피어가 스트림을 열었을 때

public interface IStreamHandle : IDisposable
{
    int StreamId { get; }        // 이 연결에서의 id (연 스트림 쪽이 매긴다)
    string Route { get; }
    bool IsOpen { get; }         // 중단되지 않았고 양방향이 닫히지 않음
    ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default);
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);
    Task CompleteAsync();        // 송신 방향만 닫는 half-close (멱등)
    void Abort();                // 양방향 리셋 (Dispose와 동일 — 단, Complete 후 Dispose는 로컬 정리)
}

public sealed class StreamOpenedEventArgs : EventArgs { IStreamHandle Stream { get; } }
public sealed class StreamAbortedException : IOException { StreamAbortReason Reason { get; } }
public enum StreamAbortReason { Aborted = 1, TooLarge = 2, RouteRejected = 3, TooManyStreams = 4, ProtocolError = 5, WindowExceeded = 6, Disconnected = 7 }
```

**와이어** — 기존 길이 접두사 프레임을 그대로 쓰고 **길이 필드의 비트 30**을 스트림 표시로 예약한다. 바디는 10바이트 헤더(`op`, 오프너 플래그, `int32` id, `int32` 인자, 선택 바디)다. 비트 31은 압축(COM-F06) — 둘을 같이 세운 프레임은 프로토콜 위반으로 **단절**한다. 헤더 레이아웃·opcode·흐름 제어 근거는 ADR 0017.

| 계약 | 동작 |
| --- | --- |
| 기본값 | `MessageQueueOptions.Streams`가 `null`이면 스트림 경로 없음, **와이어 바이트 3.1.0과 동일**, `OpenStreamAsync`는 `NotSupportedException` |
| 전송 | TCP · IPC(Named Pipe/UDS) 지원. **RUDP는 미지원** — `IMessageChannel` 파이프라인 생성 시 `ArgumentException`(명시적 실패) |
| 흐름 제어 | 수신 윈도우(`InitialWindowBytes`)만큼만 버퍼링하고 소비분을 크레딧으로 돌려줌 → 창이 비면 `WriteAsync`가 **대기**(백프레셔). 취소 토큰으로 끊은 호출은 아무 바이트도 내보내지 않았으므로 그 조각의 크레딧을 **반납**한다(스트림은 계속 쓸 수 있다) |
| 상한 | 스트림별 총 바이트(`MaxStreamBytes`), 전체 미소비 버퍼 합(`MaxTotalBytes`), 동시 수락 스트림(`MaxConcurrentStreams`) — 초과는 **부분 적용 없이** 리셋하고, 그 리셋이 **송신자의 `WriteAsync`를 `StreamAbortedException`으로 실패**시킨다(연결은 유지) |
| 보안 | `AllowedRoutes` 화이트리스트(기본 `null`=전부 허용, 수신 측 강제), 라우트 길이 상한, 없는 스트림 id로 온 `Data`는 좌표 오용으로 **리셋**(연결은 유지) |
| 동시성 | 방향별 대기 1건 — 동시 2회는 `InvalidOperationException` |
| 반쪽 닫힘 | `CompleteAsync` 후에도 반대 방향 읽기 계속. `ReadAsync`가 0이면 상대 정상 종료 + 버퍼 소진 |
| 중단 | 양쪽 대기·이후 호출이 `StreamAbortedException(Reason)` |
| 실패 전파 | 연결 끊김 시 모든 스트림이 `Disconnected` 사유로 실패(`Disconnect` 1회 보장과 독립) |

`LengthPrefixFrameReader.LastFrameIsStream`(bool)은 방금 읽은 프레임이 스트림 프레임이었는지 노출한다 — 커스텀 수신 경로·진단용(길이는 플래그를 마스킹한 값).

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
class SendOptions                           // Shared — 베이스(3.1.0에서 필드 2개 추가)
{
    int Priority { get; init; }             // 2026-11-30, 기본 0(낮음) — 높을수록 급함, 0..PriorityLevels-1. 2026-12-01부터 init 전용
    string? Category { get; init; }         // 2026-11-30, 기본 null(무범주) — CategoryByteBudgets 키. 2026-12-01부터 init 전용
}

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
- 공용 인스턴스(`ReliableOrdered` 등)는 **불변**이다 — `Priority`/`Category` 는 `init` 전용이라(2026-12-01, COM-ARCH-015) 생성 후 대입이 컴파일 오류다. 호출자별 우선도·범주가 필요하면 객체 초기자로 자기 인스턴스를 만든다(`new RudpSendOptions(RudpDeliveryMethod.Unreliable) { Priority = 3, Category = "bulk" }`). 한때 `set`이어서 한 호출자가 공용 인스턴스를 바꾸면 프로세스 전 세션의 우선도가 바뀌었다.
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
    bool AllowInsecurePlaintextDefaults; // 기본 false — true면 루프백/개발용으로 평문 기본값 수용(공인망에서는 Tls/ConnectionKey 사용)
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

## IPC.Stream (Named Pipe · UDS)

같은 머신 전송 두 종류: **Windows Named Pipe**(`IpcConnector`/`IpcListener`)와 **Unix domain socket**(`UdsConnector`/`UdsListener`, 3.0.0+). 둘 다 `IByteChannel`을 넘기므로 파이프라인·세션·계측 계약은 동일하다. Named Pipe는 Windows·Unix 양쪽에서 동작하지만 Unix 커널이 이름당 활성 인스턴스 1개만 허용하므로, Unix에서 다중 연결 서버가 필요하면 UDS를 쓴다.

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
    int? ConnectTimeout;                        // 클라 연결 상한(ms), null = 무한 대기(플랫폼 기본). 0·음수 거부 — UDS도 같은 옵션을 쓴다
    int? MaxConnections;                        // 리스너 동시 수락 상한, null = 무제한. 0·음수 거부 — UDS도 같은 옵션을 쓴다
}

class IpcListenerOptions
{
    bool CurrentUserOnly;                       // 기본 true — 생성 계정만 접속(PipeOptions.CurrentUserOnly). Unix에서는 무시(소켓 파일·디렉터리 권한이 담당)
    int MaxInstances;                           // 리스너 동시 서버 인스턴스 상한, 기본 -1(무제한). 양수면 인스턴스가 반환될 때까지 수용 대기 — Unix는 이름당 1개로 고정
                                                // 라이브러리는 이름만 다룬다: ACL·인증은 앱 책임(IpcListenerOptions 요약 참고)
}

// Unix domain socket (3.0.0+, 경로 기반 — Linux/macOS/Windows AF_UNIX; Windows는 피어 UID 옵션 미지원)
sealed class UdsConnector
{
    Task<bool> ConnectAsync(string socketPath, IpcTransportOptions? options = null,
                            CancellationToken cancellationToken = default);
    IByteChannel? Channel { get; }              // 성공 후; 실패 시 null(재시도 시작 시 이전 채널 제거)
}

sealed class UdsListener : IDisposable
{
    UdsListener(string socketPath, UdsListenerOptions? listenerOptions = null);
    void Start(IpcTransportOptions? options = null);
    void Stop();                                // 수락 루프 종료 bounded(2초) 대기 + 소켓 파일 삭제
    event Action<IByteChannel> Accepted;        // 세션 생성은 앱이 · 최신 구독자
    string SocketPath { get; }
    int ActiveConnectionCount { get; }          // MaxConnections 상한 기준
}

sealed class UdsListenerOptions
{
    bool AllowAnyLocalUser;                     // 신규 2026-12-01 — Windows에서 부모 디렉터리 ACL 경계를 수용. 이 값이 false인 채 Windows에서 Start하면 PlatformNotSupportedException
    int SocketFilePermissions;                  // 기본 0x180(0600, 소유자만 RW). 0..0x1FF 밖은 거부
    uint? RequiredPeerUserId;                   // 설정 시 피어 UID 불일치 연결 거부(Unix). Windows에서는 Start가 PlatformNotSupportedException
}

sealed class UdsSocketByteChannel : IByteChannel
{
    bool IsConnected { get; }
    bool TryGetPeerCredentials(out UdsPeerCredentials credentials);   // Linux SO_PEERCRED / macOS getpeereid
}

readonly struct UdsPeerCredentials
{
    int ProcessId;      // macOS에서는 0(플랫폼이 제공하지 않음)
    uint UserId;
    uint GroupId;
}
```

**IPC 런타임 의미** — 전송이 같은 머신에 한정되므로 keep-alive·TLS 옵션이 없다(신뢰 경계는 Unix 소켓 파일 퍼미션/피어 UID, Windows는 부모 디렉터리 ACL + `AllowAnyLocalUser` opt-in). 나머지 공개 계약(연결 실패=`false`·취소=`OperationCanceledException`, 끊긴 세션 송신=faulted Task, `Disconnected` 1회·늦은 구독 재생)은 TCP와 동일.

- **UDS 경로 규칙**: 절대/상대 경로 모두 허용하되 NUL·제어문자·빈 문자열은 거부(`ArgumentException`)하고, 인코딩 후 길이가 플랫폼 상한(Linux 107·Windows 103·macOS 103바이트)을 넘으면 거부한다. **기존 파일은 자동 삭제하지 않는다** — 이미 존재하면 `Start`가 `InvalidOperationException`으로 실패한다(다른 살아 있는 서버의 소켓을 지워 하이재킹하는 사고를 막는 fail-closed). 정상 종료(`Stop`)만 자기가 만든 소켓 파일을 지운다.
- **UDS 권한**: 소켓 파일은 `Bind` 직후 `chmod`로 `SocketFilePermissions`(기본 0600)을 적용하고, 실패하면 리스너를 기동하지 않는다(fail-closed — 기본 허용 퍼미스로 서비스하는 것보다 실패가 낫다). Windows AF_UNIX 소켓 파일에는 퍼미션 비트가 없으므로 이 옵션은 무시되며, 대신 **`AllowAnyLocalUser = true`를 명시하지 않은 `Start`가 `PlatformNotSupportedException`으로 거부된다**(2026-12-01, COM-SEC-003) — 경계가 "부모 디렉터리 DACL이 허용하는 모든 로컬 계정"이라는 사실을 암묵적으로 받아들이지 않게 한다. 위협 모델: [[../03-Reference/Configuration|Configuration]] `UDS 위협 모델`.
- **피어 자격 증명**: `UdsListenerOptions.RequiredPeerUserId`를 설정하면 Linux `SO_PEERCRED`/macOS `getpeereid`로 피어 UID를 확인하고 불일치 연결을 `Accepted` 전에 닫는다(`reason=peer_credentials`). Windows에서는 커널이 UID를 제공하지 않으므로 이 옵션을 설정한 `Start`가 `bind` 전에 `PlatformNotSupportedException`으로 거부된다(fail-closed) — Windows UDS를 쓰려면 옵션을 두지 않고 앱에서 인증하거나 Named Pipe의 same-user ACL을 쓴다. `UdsSocketByteChannel.TryGetPeerCredentials`로 앱이 직접 확인할 수도 있다.
- **재연결**: `UdsConnector`의 `ConnectAsync`는 델리게이트 기반 `ReconnectingConnector<IByteChannel>`에 그대로 넘길 수 있다(인터페이스 불필요).

- **플랫폼 노트**: Windows는 파이프 인스턴스 다중 수락. Unix는 파이프명당 활성 서버 인스턴스 1개(플랫폼 제약) — 활성 연결이 이름을 점유하는 동안 다음 인스턴스 생성을 50ms 백오프로 재시기하고, 연결 종료 시 자동 재개. 다중 연결 Unix IPC는 위 `UdsListener`가 담당한다 ([[../05-Decisions/0013-ipc-stream-named-pipe|ADR 0013]], [[../05-Decisions/0015-uds-transport-and-mtls-rotation|ADR 0015]]).
- **`Stop()` 의미론**: 파이프는 인스턴스별 핸들이라 제거가 비동기면 Stop→재시작 직후 연결이 "폐기 중 인스턴스"에 붙어 connect 성공 직후 단절되는 창구가 생긴다. `Stop()`은 이 창구를 없애기 위해 수락 루프 종료를 bounded 대기한다(TCP의 단일 리스닝 소켓에는 이 창구가 없음).
- **UDS가 있으면 Unix 다중 연결 문제는 해소된다** — Named Pipe 쪽의 Unix 단일 인스턴스 제약은 플랫폼 그대로 남고, 다중 연결 서버는 `UdsListener`를 쓴다 ([[../05-Decisions/0015-uds-transport-and-mtls-rotation|ADR 0015]]).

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

## 수신 레이트 리밋 — `ReceiveRateLimitOptions` (2026-11-30, COM-F09 · 3.3.0)

`MessageQueueOptions.ReceiveRateLimit`(기본 `null` = off)로 연결별 **수신** 메시지·바이트 속도를 제한한다. 검사는 프레임 리더가 프레임을 완성한 직후, **압축 해제·역직렬화 이전**이다.

```text
public enum ReceiveLimitPolicy { Drop, Disconnect }   // 기본 Drop

public sealed class ReceiveRateLimitOptions
{
    double MessagesPerSecond { get; set; }   // 0 = off; <0/NaN/∞ 거부
    int    MessageBurst { get; set; }        // 0 = ceil(MessagesPerSecond)에서 유도, >= 1
    long   BytesPerSecond { get; set; }      // 0 = off; <0 거부 (페이로드 바이트, 접두 제외)
    long   ByteBurst { get; set; }           // 0 = BytesPerSecond에서 유도, >= 1 · int.MaxValue로 클램프
    ReceiveLimitPolicy Policy { get; set; }  // Drop = 프레임만 버림 · Disconnect = RateLimit 단절
}
```

계약:

- 버킷은 **가득 찬 상태로 시작**하고 유휴가 길어도 용량을 넘지 않는다 — `MessageBurst`/`ByteBurst`가 허용 버스트의 전부다.
- 두 축 중 하나라도 모자라면 프레임을 거부하고 토큰을 **하나도 소모하지 않는다**(부분 소모 없음). 바이트 비용은 프레임 바디 길이이며 압축 프레임은 압축된 길이로 센다.
- `Drop`은 그 프레임만 버리고 연결을 유지한다 — `DroppedCount`와 `communication.messages.dropped{reason=rate_limit}`, `communication.rate_limit.rejected{action=drop}`. `Disconnect`는 `DisconnectReason.RateLimit` + `InvalidOperationException`으로 단절하고 `action=disconnect`를 남긴다.
- 두 축 모두 `0`인 옵션을 넘기면 파이프라인 생성이 `ArgumentException` — 켤 거면 최소 한 축을 정해야 한다.
- **스트림 프레임은 리밋 대상이 아니다**(`StreamOptions`의 수신 윈도우가 바이트를 제한하고, 조각 거부는 스트림 회계를 깬다).
- **바이트 예산은 `int.MaxValue`에서 포화된다**(2026-12-01, COM-ARCH-025) — `AvailableBytes`는 `int`이고 버킷 용량도 `int.MaxValue`로 클램프된다. 이전에는 초과 예산이 래핑 변환 런타임(Mono·.NET Framework)에서 음수가 되어 압축 해제 한도(`프레임 길이 + AvailableBytes`)를 무너뜨리고 압축 프레임을 전량 드롭했다. 최대 프레임(64MB)보다 큰 값이라 정상 트래픽에는 영향이 없다.
- 기본 off에서 동작·와이어는 3.2.2와 동일하다. 배경·기각 대안: [[../05-Decisions/0018-rate-limit-and-circuit-breaker|ADR 0018]].

```csharp
var options = new MessageQueueOptions
{
    ReceiveRateLimit = new ReceiveRateLimitOptions
    {
        MessagesPerSecond = 200,
        MessageBurst = 400,
        Policy = ReceiveLimitPolicy.Drop,
    },
};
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
    CircuitBreakerPolicy? CircuitBreaker { get; init; } // 기본 null = off (COM-F09)

    static TimeSpan MaxDelayLimit { get; } // ≈49.7일 — 타이머가 받는 최대 지연(uint.MaxValue-1 ms)

    TimeSpan NextDelay(int attempt, Random? random = null); // 순수 계산 — 같은 입력이면 같은 출력(결정적 난수 주입 가능)
}

public sealed record CircuitBreakerPolicy          // COM-F09
{
    static CircuitBreakerPolicy Default { get; }    // FailureThreshold 5, Cooldown 30s
    int      FailureThreshold { get; init; }        // >= 1
    TimeSpan Cooldown { get; init; }                // > 0, ReconnectPolicy.MaxDelayLimit 이하
}

public sealed class ReconnectingConnector<T> : IAsyncDisposable where T : IAsyncDisposable
{
    ReconnectingConnector(ReconnectPolicy? policy = null, string? transport = null);   // policy null이면 ReconnectPolicy.Default; transport는 재연결 지표 태그

    bool IsConnected { get; }
    int  Attempt { get; }                                    // 연속 실패 횟수(성공 시 0으로 리셋)
    event Action<ReconnectState>? StateChanged;              // Reconnecting | Reconnected | AttemptFailed | Stopped | CircuitOpen

    Task<T?> ConnectAsync(Func<CancellationToken, Task<T>> connect, CancellationToken cancellationToken = default);
}
```

`ReconnectState`는 `readonly struct`로 `Phase`(`enum ReconnectPhase { Reconnecting, Reconnected, AttemptFailed, CircuitOpen, Stopped }`)·`Attempt`·`Reason`·`Exception?`·`NextDelay`를 담는다. `NextDelay`는 `Reconnecting`·`CircuitOpen`에서만 채워진다.

계약:

- **attempt 번호**: `NextDelay(0)`이 첫 재시도 지연이다 — `NextDelay(attempt)`는 `InitialDelay * Multiplier^attempt`를 상한·지터로 클램프한 값.
- **지연 상한은 두 겹**: `MaxDelay`(기본 30s)는 지터 적용 후의 상한이고, 절대 상한 `ReconnectPolicy.MaxDelayLimit`(≈49.7일 = `uint.MaxValue - 1` ms — `Task.Delay`/`Timer`가 받는 최대값)을 넘으면 `NextDelay`가 `ArgumentOutOfRangeException`으로 거부한다. 루프도 그 상한으로 지연을 한 번 더 클램프하고, 그래도 런타임이 거부하면(더 작은 타이머 한계) `Stopped`(`DisconnectReason.Error`)로 보고하고 `null`을 반환한다 — `ConnectAsync`의 Task는 fault하지 않는다.
- `connect` 델리게이트가 `null`을 반환하거나 예외를 던지면 실패로 보고 `NextDelay`만큼 **취소 가능한** 대기 후 재시도한다(대기 중 취소 → `Stopped`, 예외 없이 `null` 반환).
- **취소는 성공과의 경합에서 이긴다**: 루프가 연결을 인계받기 전에 취소가 관측되면 그 시도가 만든 연결은 Dispose되고 호출자는 `null`(과 `Stopped`)을 받는다 — 취소한 호출자가 살아 있는 연결을 돌려받지 않는다. 인계·`Reconnected` 통지 뒤에 도착한 취소는 성공을 뒤집지 않는다.
- 성공 시 `Attempt = 0`, `IsConnected = true`, `Reconnected` 이벤트. 이전 연결은 반환하지 않는다 — 델리게이트가 소유권을 갖는다.
- `StateChanged`의 `AttemptFailed`는 `ReconnectState.Reason`(`DisconnectReason`: `Timeout`/`Error`/`Local`)과 원인 예외를 담는다. `CircuitOpen`도 `Reason`을 담는다 — 쿨다운을 시작한 실패의 사유이며, 타임아웃 실패면 `Timeout`이다(2026-11-30 정정, 종전 항상 `Error`).
- **바이너리 호환**: 3.3.0에서 생성자 시그니처가 `(ReconnectPolicy? policy = null, string? transport = null)`로 바뀌었다. 소스 호출부(`new ReconnectingConnector<T>(policy)`)는 그대로지만 **3.2.2로 컴파일한 어셈블리는 재컴파일해야 한다**.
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

    long CompressedSendCount { get; }     // 2026-11-30 — 압축해서 내보낸 프레임 수(CompressionEnabled 시)
    long DecompressedReceiveCount { get; } // 2026-11-30 — 압축을 풀어 전달한 프레임 수

    event EventHandler<SendFailureEventArgs>? SendFailed;   // 송신 큐 경로에서 메시지 1건이 실패할 때(직렬화·격리·전송 오류)
}

sealed class SendFailureEventArgs : EventArgs
{
    Exception Error { get; }              // 그 1건의 실패 원인 — 세션은 끊지 않는다
}
```

`SendFailed`는 **`MessagePipeline` 단위**이고 `Session`에는 없다 — `Session`은 `SendFailedCount`(집계)만 노출하고 `MessagePipeline` 필드는 비공개다(`Session.cs:25`·`:54`). 개별 실패의 원인 예외까지 보려면 파이프라인을 직접 구성해 구독한다. 구독자 예외는 개별 격리되므로(전파되지 않아) 송신 경로를 깨지 않는다 — 로깅·계측용 훅이다(`MessagePipeline.cs:212`·`:1460-1471`).

`LengthPrefixFrameReader.LastFrameCompressed`(bool)는 방금 읽은 프레임이 압축 플래그를 갖고 있었는지 노출한다 — 커스텀 수신 경로·진단용이며 길이는 플래그를 마스킹한 값이다.

## 관련

- [[../04-Guides/Getting-Started|Getting-Started]]
- [[../03-Reference/Observability|Observability]] — 계측 이름표·태그·구독 코드
- [[Session]] · [[Handler]] · [[Pipeline]] · [[Channel]]
- [[Implementation-Roadmap]] · [[../03-Reference/Configuration|Configuration]]
