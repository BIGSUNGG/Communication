---
project: DS_Communication
type: guide
status: stable
tags: [guide, security, production]
updated: 2026-11-30
---

# Security & Production Checklist

직렬화 선택은 앱의 책임이다(`IMessageConverter` 주입 — 라이브러리는 내장 직렬화기가 없다). **라이브러리의 안전성은 컨버터 선택에 그대로 의존한다.** 샌드박스 `JsonChatConverter`는 고정 타입 패턴의 예시다.

## 컨버터 안전 제약

### 금지 직렬화기

페이로드에서 CLR 타입을 선택·인스턴스화하는 직렬화기는 **원격 코드 실행(RCE)** 경로다. `IMessageConverter` 구현에 사용하지 않는다.

| 금지 | 이유 |
| ------ | ------ |
| `BinaryFormatter` | 임의 타입 인스턴스화 = RCE. .NET 8+에서 기본 제거됨(`SYSLIB0011`) |
| `NetDataContractSerializer` | 위와 동일 계열 |
| `ObjectStateFormatter`·`LosFormatter` | 동일 계열 |
| `SoapFormatter` | 동일 계열 |
| `XmlSerializer`(신뢰 못 하는 루트 타입) | 타입 지정이 느슨하면 같은 류의 인스턴스화 공격면이 생긴다 |

### 다형 타입 허용의 위험

페이로드가 타입 식별자(`$type` 등)를 통해 **자료를 만들 타입을 스스로 고르게 하면** 타입 혼동·가젯 인스턴스화 공격면이 열린다.

- System.Text.Json: 기본 설정은 다형 역직렬화를 **허용하지 않는다** — 안전. 위험해지는 건 `JsonPolymorphic`/`JsonDerivedType`으로 다형을 명시 허용할 때다. 허용해야 한다면 **파생 타입을 코드에서 명시 등록한 허용목록**만 사용한다.
- Newtonsoft.Json: `TypeNameHandling.All`/`Auto` 금지. `None` 유지가 원칙.

### 권장 패턴 — 고정 타입 역직렬화

타입은 **컨버터·와이어 프로토콜이 결정**하고, 페이로드는 타입 선택에 관여하지 못하게 한다.

1. 채널·메시지 종류당 고정 타입 `Deserialize<TMessage>()` 1개.
2. 여러 타입이 필요하면 앱 정의 식별자(열거형·접두어)로 **신뢰 범위 안의 `switch`** — 페이로드가 타입 이름을 직접 지정하지 않는다.
3. 역직렬화 실패는 예외 → 파이프라인이 `Error` 단절로 격리한다(손상 세션 유지 금지).

## 프로덕션 투입 체크리스트

| 상태 | 항목 |
| ------ | ------ |
| ✅ 옵션 | **TCP TLS(SslStream)** — `TcpTransportOptions.Tls` 설정 시 연결 확립 후·프레임 통신 전에 TLS 핸드셰이크를 완료한다(서버: `TcpTlsOptions.ServerCertificate`, 클라이언트: 옵션 자체). 핸드셰이크 상한 15초(슬로로리스 방어), 실패·상한 초과 연결은 즉시 닫히고 슬롯은 회수된다. **TLS 리스너는 인증서가 없으면 연결을 닫는다**(2026-12-01 COM-SEC-005) — `Stop()`이 인증서를 지운 뒤 도착한 accept가 평문 채널로 `Accepted`에 넘어가지 않는다(설정이 TLS인데 조용히 평문으로 강등되는 fail-open 제거). 인증서 검증은 기본 OS 검증 — 무조건 통과 콜백 금지([ADR 0008](../05-Decisions/0008-tcp-tls-sslstream.md)). 상호 TLS(`RequireClientCertificate`)에서 피어 인증서 때문에 실패한 핸드셰이크는 콜백 거부·인증서 부재·OS 기본 검증 거부를 가리지 않고 `reason=client_certificate`로 계상된다([Observability](../03-Reference/Observability.md)) |
| ✅ 옵션(RUDP 무결성) | `RudpTransportOptions.Crc32cEnabled`(기본 `false`) — 패킷별 CRC32c 체크섬(4바이트)으로 **손상·위조 패킷을 프로토콜 처리 전 폐기**(IPv4 UDP 체크섬은 0일 수 있어 앱까지 스며들 수 있다). 접속 요청도 버리므로 위조 패킷 슬롯 예약 고갈이 원천 차단. **양단 같은 설정 필요**(와이어 비호환). 위변조 **검출**뿐 방지 아님 — 키 없는 CRC라 능동 공격자는 재계산 가능 |
| ✅ 옵션(RUDP TLS) | **`RudpTransportOptions.Tls`**(DTLS 1.2, BouncyCastle — 2.5.0+) — 연결 확립 후 핸드셰이크 선행 완료(상한 15초, 실패·초과 폐기+슬롯 회수). 서버 `ServerCertificate`(개인 키 포함), 클라는 **핀닝(`RemoteCertificateValidation`) 권장** — `TargetHost` 이름 일치는 2.7.0부터 `AllowNameOnlyCertificateMatch=true` 옵트인 필요(기본 거부 — 자체서명 인증서 MITM 차단, 옵트인해도 유효기간 검사 강제). 검증 수단 없으면 기본 거부. 16,381B 초과 메시지는 `ReliableOrdered`만(청킹·재조립 64MB 상한, 위반 fail-closed). **양단 같은 설정 필요**(와이어 비호환) — [ADR 0009](../05-Decisions/0009-rudp-tls-dtls.md). **2026-12-01(COM-ARCH-019)**: 서버는 `Start`에서 `ServerCertificate`의 `null`·개인 키 없음·만료를 검사해 `InvalidOperationException`으로 거부한다(소켓·포트 생성 전, fail-closed) — TLS 가능 여부를 핸드셰이크 시점까지 미루지 않는다 |
| ✅ 옵션 | `FrameTimeout`(기본 30초) — 슬로로리스(부분 프레임 끌어안기) 방어. 상한 `MaxTimeoutLimit`(≈49.7일)을 넘는 값은 설정 시 거부된다 — 타이머 API가 `uint` ms를 받아 초과 값이 수신 루프에서 `ArgumentOutOfRangeException`으로 터지며 전 연결을 끊던 경로를 기동 전 실패로 옮겼다(2026-12-01 COM-ARCH-024) |
| ✅ 옵션 | `MaxFrameLength`(기본 4MB, 절대 상한 64MB) — 수신 메모리 증폭 방어. 바이트 경로는 프레이머, **메시지 단위 채널(RUDP)은 역직렬화 전 거부**(LiteNetLib 재조립 자체 상한 ≒90MB) |
| ✅ 옵션 | `MaxConnections`(TCP·RUDP 기본 `1000`) — 연결 고갈 방어. TCP는 수락 후 즉시 닫음, **RUDP는 접속 요청 시점에 슬롯을 예약**해 같은 폴링 배치의 다수 요청이 상한을 함께 넘지 못하게 하고 `Reject()` |
| ✅ 옵션 | RUDP `DisconnectTimeout`(기본 5000ms) — UDP는 스트림 끝이 없어 **half-open 감지의 유일한 신호**. 앱 하트비트와 별개 |
| ⚠️ 기본값 주의 | RUDP `ConnectionKey` 기본값(`"DS_Communication.RUDP"`)은 **공개 상수**다 — **2026-11-10부터 `Tls` 없이 이 기본 키로 서버를 시작하면 `RudpListener.Start()`가 예외로 거부**한다(탈출구: TLS 설정 / 키 교체 / `AllowInsecurePlaintextDefaults=true`). 키 검증은 여전히 인증 대체가 아니므로 공개망에서는 앱별 값으로 교체한다 |
| ✅ 구조 | RUDP 분할 불가 전송 방식(`Sequenced`·`ReliableSequenced`·`Unreliable`)의 MTU 초과 송신은 와이어에 나가기 전에 `ArgumentException`으로 거부 — 조용한 유실 없음. 단 이 예외는 **세션을 `Disconnected(Error)`로 끊는다**(자기 자신에 대한 서비스 거부 가능성이 있으므로 메시지 크기 상한은 앱이 관리) |
| ✅ 구조 | 수신 버퍼는 누적 데이터 기준 성장(선언 길이 선할당 없음) |
| ✅ 구조 | 변형 프레임(길이 0·음수·상한 초과) 수신 시 `InvalidDataException` → 단절(fail-closed) |
| ✅ 구조 | RUDP 클라이언트 호스트는 **들어오는 접속 요청을 무조건 거부** — 임시 로컬 포트로의 역방향 접속 차단 |
| ✅ 테스트 | RUDP `MaxConnections` 고갈 공격 회귀 테스트 2건 — ①검증 키로 **핸드셰이크를 완성하지 않는 공격자**(와이어 패킷 직접 구성)가 슬롯을 잡아도 상한 초과 거부가 유지되고 `DisconnectTimeout` 후 슬롯이 반환됨, ②**틀린 키 접속 폭주**가 슬롯 파편을 남기지 않고 이후 정상 수락이 가능 |
| ⚠️ 앱 책임 | 하트비트·재접속, 인증·세션 관리, 메시지 레벨 속도 제한(방송 증폭 — 샌드박스는 `Sandbox/Chat.Shared`의 `BroadcastRateLimiter`로 시범 구현), 로그 수집 시 예외 메시지 새니타이즈(공격자 제어 콘텐츠가 Trace에 남을 수 있음) |

## 라이브러리가 강제하는 안전장치 (2026-11-10)

위 체크리스트가 "앱이 옵션으로 켜는" 항목이라면, 아래는 **기본값으로 강제되거나 상한이 걸려 앱이 잊어도 동작하는** 방어선이다. 모두 fail-closed 방향이다.

| 가드 | 동작 | 근거 옵션·기본값 |
| --- | --- | --- |
| RUDP 불안전 기본값 거부 | `Tls == null` + 기본 `ConnectionKey` + 옵트인 안 함 → `RudpListener.Start()`가 `InvalidOperationException`(메시지에 탈출구 3종 명시). 업그레이드 후 기존 평문 서버가 즉시 실패하는 것이 의도된 결과다 | `AllowInsecurePlaintextDefaults` = `false` |
| TLS 프로토콜 집합 | 핸드셰이크가 `SslProtocols.None`(OS 기본)이나 구 프로토콜로 나가지 않고 TLS 1.2 이상을 요구한다. 기본 집합은 TLS 1.2 + TLS 1.3 — 최신 프로토콜이 기본 설정에서 조용히 꺼지지 않는다(1.3 미지원 런타임은 1.2만) | `TcpTlsOptions.MinimumTlsVersion` = `Tls12 \| Tls13`. OS TLS 공급자가 TLS 1.3을 지원하지 않아 기본 집합의 핸드셰이크가 거부되면 TLS 1.2 단독으로 1회 재시도하고, 성공 시 이후 연결은 TLS 1.2로 시작한다(경고 1줄) — 1.3을 기본으로 유지하면서 1.3 미지원 호스트의 연결 실패를 막는다 |
| 접속 수 상한(기본 활성) | TCP `MaxConnections`와 RUDP `MaxConnections`의 기본이 무제한 → **1000**. RUDP는 접속 요청 시점에 슬롯을 예약하므로 한 폴링 배치의 다수 요청이 상한을 함께 넘지 못한다 | TCP·RUDP `MaxConnections` = `1000` |
| IP당 접속 상한 | 한 호스트가 전체 슬롯을 독점하지 못하게 한다(IPv4-mapped IPv6 정규화 후 집계) | `RudpTransportOptions.MaxConnectionsPerIp`(`null` = 제한 없음) |
| IP당 **시도 레이트** | 연결→즉시 끊기로 슬롯 예약·회수를 계속 돌리는 폭주를 슬롯을 잡기 전에 거절(초과는 `rate_limited_per_ip`) | `RudpTransportOptions.ConnectionAttemptsPerSecond`(`null` = 제한 없음, 버스트 `ceil(rate)`). 주소 표는 4096개로 상한을 두되, 넘칠 때는 **토큰이 가득 찬 유휴 항목을 먼저 제거**하고 그래도 자리가 없을 때만 공유 버킷을 쓴다 — 스푸핑한 4096개 주소가 표를 점유해 새 피어를 전부 막는 것을 방지. 제거는 요청 경로에서 **최대 8개 버킷**만 검사하고(포화 시도 256회마다 전체 회수 1회), 상각 검사 수는 8 + 4096/256 = 24로 표 상한이 커지면 그만큼 선형으로 늘어난다(상한을 키우려면 `FullSweepEvery`도 함께 키운다). **시도 1회가 토큰 1개를 쓰며 재시도도 포함**하므로, rate를 낮게 잡으면 앱 자신의 재연결 루프가 거절될 수 있다 |
| 핸드셰이크 동시성 상한 | DTLS 핸드셰이크는 전용 long-running 스레드 + 상한(기본 `ProcessorCount*2`) — 폭주·지연 피어로 스레드풀이 고갈되지 않는다 | `MaxConcurrentHandshakes` |
| 재조립 상한 노출 | LiteNetLib 재조립 상한(기본 ≒90MB)을 프레임 상한 근처로 낮출 수 있다 — 파이프라인 4MB 검사보다 아래 계층의 메모리 증폭을 막는 유일한 수단 | `MaxFragmentsCount`(`null` = 4MB 프레임 예산에서 유도한 ≈3503 분할) |
| DTLS 수신 큐 상한 | 폴링 스레드가 적재하고 세션 펌프가 소비하는 레코드 큐를 개수(256)·바이트(1MB)로 제한 — 초과 시 **조용히 버티지 않고** `FlowControl`로 단절, 원인 예외가 상한 값·초과 레코드 크기를 명시 | `RudpTlsOptions.MaxPendingRecords`/`MaxPendingBytes` |
| DTLS 펌프 fail-closed | 수신 펌프가 예기치 못한 예외에서 조용히 종료하지 않고 `Disconnected(Error)`로 내린다(이전에는 연결이 살아 있는 채 수신만 영구 정지) | 내부 동작 |
| 수신 레이트 리밋(옵트인, 2026-11-30 COM-F09) | 연결별 메시지·바이트 토큰 버킷으로 폭주를 상한에서 멈춘다. `Drop`(기본)은 초과 프레임만 버리고 `dropped{reason=rate_limit}`로 남기며 세션은 유지, `Disconnect`는 `DisconnectReason.RateLimit` 단절. 두 축 중 하나라도 모자라면 프레임 전체를 거부하고 토큰을 부분 소모하지 않는다. 버킷은 가득 찬 상태로 시작해 정상 버스트를 허용하되, 유휴가 길어도 용량을 넘지 않는다 | `MessageQueueOptions.ReceiveRateLimit` = `null`(off) — 켜려면 최소 한 축(`MessagesPerSecond`/`BytesPerSecond`)을 정해야 한다 |
| 재연결 서킷 브레이커(옵트인, 2026-11-30 COM-F09) | 죽은 서버에 대한 재시도 폭주를 백오프가 아니라 **시도 중지**로 완화한다. 연속 `FailureThreshold` 실패 → `Cooldown` 휴지 → 반개방 프로브 1건(성공 시 닫힘). 열린 회로는 `reconnect.circuit_opened`/`reconnect.blocked`로 관측 | `ReconnectPolicy.CircuitBreaker` = `null`(off) |
| 느린 피어 메모리 봉쇄 | 피어별 신뢰 큐가 상한(2048 패킷)에 달하면 그 메시지만 로컬 실패 + `SendFailed` → 앱이 관측하고 세션은 유지된다. 바이트 상한이 아니라 패킷 수인 것은 LiteNetLib이 노출하는 단위가 그것뿐이기 때문 | `MaxPendingReliablePackets` = `2048` |
| 송신 실패 관측 훅 | 직렬화 실패·빈/초과 페이로드·전송 거부로 격리된 송신이 `MessagePipeline.SendFailed`(`args.Error`)로 올라오고 `SentCount`/`SendFailedCount`/`DroppedCount`가 증가한다 — 방어선은 아니지만 방어선이 작동했는지를 볼 수 있게 한다 | 이벤트·카운터(추가) |
| 침묵 연결 회수 수단 | `FrameTimeout`(부분 프레임)·`IdleTimeout`(절대 침묵, 옵트인)·TCP keep-alive 기본 활성(60s/15s/4회) — 셋 다 있고, 라이브러리는 정당한 유휴를 끊지 않도록 `IdleTimeout`만 옵트인으로 둔다 | 위 옵션 참조 |
| 자원 반납 | 세션 생성자에서 `handlerFactory`/파이프라인 부착이 실패하면 채널을 Dispose 후 rethrow(스레드·소켓 잔류 없음), 리스너 `Stop()`/`Dispose()`는 수용 세션까지 끊어 `Disconnected(Local)`을 발행(TCP·RUDP 대칭), 프레임·DTLS 버퍼는 풀로 반납되고 큰 프레임 후 축소된다 | 동작 계약 |
| IPC 최소 보강 | Windows에서 서버 인스턴스를 `CurrentUserOnly`(같은 계정만 접속)로 생성, 인스턴스 수 상한 지정 가능, 클라 연결 기본 타임아웃 5초. Unix의 파이프명 잠금은 디렉터리 0700·파일 0600으로 제한되고, 적용 실패 시 기동 거부(2026-12-01, COM-SEC-004) | `IpcListenerOptions.CurrentUserOnly`=`true`, `MaxInstances`=`-1`, `IpcTransportOptions.ConnectTimeout`=`5000` |

### 남아 있는 구멍 (과장 없이)

- DTLS `SecureRandom`은 **여전히 연결당 생성**된다(R13 잔여) — BouncyCastle이 스레드 안전성을 보장하지 않고 인스턴스가 핸드셰이크 이후까지 TLS 객체 안에서 살아남아, 공유하려면 전송 계층 차원의 대여·반납 훅이 필요하다. 핸드셰이크율이 높은 서버에서는 접속당 비용으로 남는다.
- DTLS 봉투 재조립 상한은 **내부 64MB 상수**다 — `RudpTlsOptions.MaxMessageLength`는 존재하지 않는다. 4MB `MaxFrameLength` 검사는 재조립 뒤에 온다.
- DTLS 대형 메시지 암호화는 **동기**(BouncyCastle)다 — 한 세션의 큰 메시지가 그 세션의 송신 루프를 점유한다.
- 라이브러리에 **인증 개념이 없다** — 상한(`MaxConnections`, `MaxConnectionsPerIp`, `ConnectionAttemptsPerSecond`, `MaxConcurrentHandshakes`, `MaxFrameLength`)으로 자원은 묶었고 3.3.0부터 **옵트인 수신 레이트 리밋**까지 제공하지만, 둘 다 "속도·량"을 제한할 뿐 **누가** 말하는지는 모른다. 인증 전 역직렬화는 여전히 허용되고, 레이트 리밋을 켜지 않으면 연결당 처리율 상한도 없다.

## 앱이 반드시 이행할 것 (2026-11-10)

라이브러리가 상한과 fail-closed만 제공하지 정책은 제공하지 않는다. 아래 다섯 항목은 앱 코드에서 직접 해야 한다.

1. **업무 메시지 전에 앱 인증 게이트** — 첫 연결에서 토큰/티켓을 제시하게 하고, 인증 성공 전에는 업무 핸들러로 라우팅하지 않는다. 인증 실패는 지연 없이 `Disconnect()`(로그·재시도 허용 전에 노출 시간을 줄인다). 라이브러리에는 "인증된 세션" 상태가 없다 — 세션 상태 플래그를 앱이 가지고 핸들러 입구에서 검사한다.
2. **메시지 레이트 제한** — 3.3.0부터는 연결당 수신 예산을 라이브러리가 제공한다(`MessageQueueOptions.ReceiveRateLimit`, 기본 off). 프로덕션에서는 `MessagesPerSecond`/`BytesPerSecond`를 트래픽 실측에서 유도해 **켜고**, `communication.rate_limit.rejected`와 `messages.dropped{reason=rate_limit}`를 경보에 묶는다. 라이브러리 리밋은 "한 연결이 보내는 속도"만 보므로 **방송 증폭**(클라 하나가 N개 메시지를 유발)은 여전히 앱 몫이다 — 샌드박스 `Chat` 서버는 수신자별 토큰 버킷(`Sandbox/Chat.Shared/BroadcastRateLimiter`, 기본 20 msg/s·burst 20)으로 방송 송신을 제한하고 초과분을 버린다. 재연결 폭주에는 `ReconnectPolicy.CircuitBreaker`를 함께 켜 죽은 서버를 계속 두드리지 않게 한다.
3. **IPC 공유 비밀·피어 계정 확인** — 라이브러리는 **파이프를 이름으로만 주소지정**한다(ACL·인증 없음). 같은 머신의 다른 계정이 이름을 선점하거나 대화를 열 수 있으므로, 앱 프로토콜 첫 메시지에 공유 비밀(또는 예상 프로세스 계정 확인)을 넣는다. `IpcListenerOptions.MaxInstances` 기본이 무제한인 이유와 직결된다 — 이름 선점 방지는 `PipeOptions.FirstPipeInstance`가 netstandard2.1에 없어 라이브러리 몫이 아니다. **UDS도 같은 보강이 필요하다**: Unix는 소켓 파일 0600과(원하면) `RequiredPeerUserId`로 계정을 좁혀 주지만, **Windows AF_UNIX는 파일 퍼미션도 피어 UID도 없어 소켓 경로 부모 디렉터리의 ACL이 전부**다 — 3.4.0부터 옵트인(`AllowAnyLocalUser = true`) 없이는 기동하지 않고(fail-closed), 그 opt-in은 계정 전용 디렉터리에 소켓을 둔 뒤에만 의미가 있다. 커널이 same-user를 강제해야 한다면 Windows에서는 Named Pipe(`CurrentUserOnly`)를 쓴다 — [[../05-Decisions/0019-windows-uds-local-user-boundary|ADR 0019]]. **2026-12-01(COM-SEC-004)**: Unix의 이름 잠금 파일은 이제 디렉터리 0700·파일 0600이라 다른 계정이 잠금을 미리 잡아 `Start`를 영구 실패시키면 기동 오류로 드러나고(`chmod` 실패 시 fail-closed) 잠금 집합도 열람되지 않는다 — 다만 이는 가용성·정보노출 보강이고 **인증이 아니다**.
4. **DTLS 대형 메시지 분할** — 암호화가 동기라 큰 페이로드는 세션 송신을 오래 점유한다. 16,381B 청킹 상한은 `ReliableOrdered`만 가능하고 봉투 상한도 내부 64MB 상수이므로, 앱이 메시지를 작게 유지하거나 큰 데이터는 조각내어 보낸다.
5. **`IdleTimeout`은 앱 하트비트와 함께 켜기** — 라이브러리는 정당한 유휴 세션(로그인 화면·일시정지)을 끊지 않으려고 기본을 옵트인으로 두었다. 침묵 연결 회수를 원하면 `IdleTimeout`을 설정하고, 동시에 앱 ping 간격을 그보다 촘촘하게 잡아 살아 있는 세션이 끊기지 않게 한다(TCP는 keep-alive가 기본 활성이나 앱 건강성과는 무관하다).

## 관련

- [[../02-Architecture/Pipeline|Pipeline]](수신·송신 검증) · [[../03-Reference/Configuration|Configuration]](타임아웃·상한 옵션)
- [[../05-Decisions/0006-session-ownership-and-converter|ADR 0006]] — Converter는 앱 주입
- [[../05-Decisions/0007-rudp-three-way-split-and-polling|ADR 0007]] — RUDP 수락 정책·MTU 가드·접속 수 예약
