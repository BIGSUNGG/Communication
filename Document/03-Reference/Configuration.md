---
project: DS_Communication
type: reference
status: draft
tags: [reference, configuration]
updated: 2026-11-30
---

# Configuration

런타임·전송 옵션 요약. 상세 API: [[../03-Reference/Public-API|Public-API]].

## MessageQueueOptions (Shared)

| 옵션 | 설명 | 기본(목표) |
| ------ | ------ | ------------ |
| `MaxPendingMessages` | 송신/Handler 큐 백프레셔 상한; 도달 시 **비동기 대기** — 메시지 단위 채널(RUDP) 경로는 슬롯 대기(메시지 보유)까지 동일 상한으로 강제하고 초과 시 **흐름 제어 단절**(`FlowControl`) | `10_000` |
| `MaxPendingReceiveBytes` | **신규(2026-11-10)** — 수신 디스패치 큐의 **바이트 상한**(기본 32MB). `MaxPendingMessages`는 개수만 제한하므로 큰 메시지 10,000건이 수십 GB가 될 수 있다. 초과 시 `FlowControl` 단절(fail-closed) | `32MB` — **적용 범위(2026-12-01 정정)**: 이 바이트 회계는 **원시 프레임을 큐에 넣는 경로**(메시지 지향 채널, RUDP)에만 걸린다(`Source/Communication.Shared/Messages/MessagePipeline.cs:1135-1155`, 회계 필드 `_pendingReceiveBytes`는 `:66`). 바이트 스트림 채널(TCP·IPC)의 수신 경로(`:1125` `_receiveQueue.Enqueue(message)`)는 **개수 상한(`MaxPendingMessages`)만** 적용되고 바이트 회계를 하지 않는다 — "바이트 스트림은 큐 깊이가 1을 넘지 않는다"는 이전 서술은 `InlineDispatch = true`일 때만 참이고, **기본값은 `false`**라 성립하지 않는다. 즉 기본 설정의 TCP/IPC 세션은 디스패치 큐에 최대 10,000건을 보유할 수 있고, 그 메모리는 프레임 크기에 비례한다. 앱이 이 축을 조이려면 `MaxPendingMessages`를 낮추거나 `InlineDispatch = true`(느린 핸들러가 수신을 막음)를 쓴다 — 바이트 스트림 경로에 바이트 예산을 적용하는 것은 아직 결정되지 않은 변경이다. |
| `MaxPendingBytes` | **신규(2026-11-29)** — **송신** 큐의 바이트 예산(직렬화 후 프레임 바디 길이 합). 큐에 넣기 **전에** 예약하고, 예산을 넘기는 송신은 대기하지 않고 **격리**된다 — `SendAndFlushAsync`는 `SendRejectedException`을 던지고, 발사-망각 `SendAsync`는 그 메시지만 드롭되며 세션은 유지된다. 예약·반납은 인터락 회계이고, 반납은 송신 완료·격리·직렬화 실패·취소·전송 실패·Dispose 모든 경로에서 **정확히 1회** 일어나 잔량이 0으로 복구된다(동시 송신·실패·취소에서도 음수 불가). `init` 전용 — 옵션 구성 시에만 설정하고 런타임에 바꾸지 않는다(검증도 초기화 시점). `null`(무제한)·`0` 이하 거부. **비용**: 예산 모드에서는 직렬화가 호출자 스레드에서 일어나 프레임 길이를 미리 알 수 있어야 한다(기본 모드는 지금처럼 송신 루프에서 직렬화 — 동작 불변). `FrameTimeout`·`MaxFrameLength`와 함께 쓰면 1프레임 상한을 넘는 예약이 불가능해 사실상 무의미 | `null`(무제한) |
| `InlineDispatch` | `true`면 수신 경로 즉시 디스패치(느린 핸들러가 수신 차단) — **단, 메시지 단위 채널(RUDP) 경로에서는 무시**된다(수신 콜백이 세션 간 공유 폴링 스레드에서 실행되므로 항상 큐 디스패치 강제) | `false` (내부 큐) |
| `CoalesceLimitBytes` | 바이트 채널 송신 시 한 번의 write로 묶는 배치 상한(바이트); 상한 도달 시 즉시 전송 — 배치는 상한 후 최대 1프레임 초과 허용 | `65_536` |
| `FrameTimeout` | 수신 프레임 완료 마감(슬로로리스 방어). 프레임의 **첫 바이트 도착 순간** 시작, 마감 내 미완성 시 `DisconnectReason.Timeout` 단절. 완전 유휴 연결(바이트 0)은 대상 아님 — 하트비트는 앱 책임. `null`/`TimeSpan.Zero`로 비활성화. **상한 `MessageQueueOptions.MaxTimeoutLimit`**(`uint.MaxValue - 1`ms ≈ 49.7일 — 타이머 API가 받는 최대치)이며 초과 값은 설정 시 `ArgumentOutOfRangeException`으로 거부된다(2026-12-01 COM-ARCH-024: 이전에는 수신 루프의 `CancelAfter`에서 던져져 전 연결이 단절됐다) | `30초` |
| `MaxFrameLength` | 단일 프레임 길이 상한(바이트). 초과 프레임은 송신에서 **격리**(해당 항목만 플러시 예외), 수신에서 **거부**(`Error` 단절) — **메시지 단위 채널(RUDP) 수신에도 동일 적용**(LiteNetLib 재조립 자체 상한 ≒90MB라 역직렬화 전 거부). 절대 상한 `LengthPrefixFramer.MaxFrameLength`(64MB) — 초과 값은 설정 시 거부. 필요 시 앱이 상향 | `4MB` |
| `IdleTimeout` | **신규(2026-11-10)** — 바이트 스트림의 **절대 침묵 마감**. 이 시간 동안 바이트가 하나도 도착하지 않으면 `DisconnectReason.Timeout` 단절. `FrameTimeout`(이미 시작된 프레임만 측정)의 짝이며, 연결만 맺고 아무것도 보내지 않는 침묵 연결 점유를 회수한다. `null`/`TimeSpan.Zero` 비활성 — **기본이 옵트인인 이유**: 정당하게 유휴한 세션(로그인 화면·일시정지 클라이언트)을 라이브러리가 끊으면 안 되므로, 켤 때는 앱 하트비트와 함께 켠다. `FrameTimeout`과 같은 `MaxTimeoutLimit` 상한(초과 시 설정 거부) | `null`(옵트인) |
| `InitialReceiveBufferSize` | **신규(2026-11-10)** — 연결당 수신 버퍼 초기 크기(바이트). 실제 누적 바이트만큼 `MaxFrameLength`까지 성장하고, 큰 프레임 처리 후 다시 축소되며, Dispose 시 `ArrayPool`로 반납된다. 이전 구현은 연결당 64KB를 선할당했다 | `16384`(16KB) |
| `PriorityLevels` | **신규(2026-11-30, COM-F05)** — 송신 큐 우선순위 수준 수(`SendOptions.Priority`의 상한+1). `1`이면 **단일 FIFO(3.0.0 동작)**. 2 이상이면 비어있지 않은 수준을 **라운드로빈**으로 순환한다 — 최고 수준부터 내려가며 수준마다 `PriorityAntiStarvationBurst`건까지 서비스하고 수준 `0` 차례는 1건으로 끝난 뒤 최고로 되감기며, 수준 내부는 FIFO다. 1~`MaxPriorityLevels`(16)만 허용, 밖이면 `ArgumentOutOfRangeException`. `SendOptions.Priority`가 `0..PriorityLevels-1` 밖이면 **송신이 즉시 거부**된다(기본 1단계에서 `Priority=1`은 예외 — 조용히 무시하지 않는다) | `1`(FIFO) |
| `PriorityAntiStarvationBurst` | **신규(2026-11-30, COM-F05)** — 수준 간 라운드로빈의 **한 차례 서비스 폭**. 한 수준이 N건을 서비스하면 다음 낮은 비어있지 않은 수준으로 넘어가고, 수준 `0`은 1건으로 차례를 마친다(그 다음 최고 수준으로 되감김). 그래서 다른 수준이 앞서 나갈 수 있는 양은 최대 `(PriorityLevels-1) × N`건이고, 저우선 메시지는 최악 `(PriorityLevels-1) × N + 1`번째에 나간다(2수준이면 종전 서술의 `N+1`). `0`이면 라운드로빈 대신 **엄격 우선순위**(최고 비어있지 않은 수준이 항상 이김 — 저우선 굶주림 허용, 앱의 명시 선택). 음수 거부. `PriorityLevels=1`이면 무의미 | `16` |
| `CategoryByteBudgets` | **신규(2026-11-30, COM-F05)** — `SendOptions.Category`별 송신 큐 **바이트 예산**(`{ "범주": 바이트 }`). `MaxPendingBytes`와 같은 회계·격리 경로를 쓴다: 예산을 넘기는 송신은 대기하지 않고 격리(`SendRejectedException`, 사유 `category_budget`), 예약·반납은 모든 경로에서 정확히 1회. 무범주(`Category=null`) 메시지는 범주 예산에 걸리지 않는다. 빈 키·0 이하 값 거부, 빈 사전은 null과 동일. `init` 전용. **비용**: 켜면 직렬화가 호출자 스레드로 올라온다(`MaxPendingBytes`와 동일) | `null`(무제한) |
| `CompressionEnabled` | **신규(2026-11-30, COM-F06)** — 페이로드 압축(Brotli `Fastest`) 옵트인. 바이트 채널 프레임의 **길이 접두사 최상위 비트**로 표시되어 압축 프레임은 **켠 피어끼리만** 교환된다. 기본 off에서 프레임 바이트는 3.0.0과 **완전히 동일**하다. `IMessageChannel`(RUDP) 경로는 파이프라인 프레임 헤더가 없어 생성 시 `ArgumentException` | `false` |
| `CompressionThresholdBytes` | **신규(2026-11-30, COM-F06)** — 이 길이(프레임 바디 바이트) **미만은 압축을 시도하지 않는다**. 0 이하 거부. 근거: 벤치에서 512B까지는 이득이 미미하고 CPU만 소모(ADR 0016) | `512` |
| `MaxDecompressedFrameBytes` | **신규(2026-11-30, COM-F06)** — 압축 프레임 **1건의 해제 상한**(폭탄 방어). 판정은 `ArrayPool` 버킷 올림과 무관하게 **실제 해제 바이트 수**로 한다(한도 1000이면 1001·1024 모두 거부, 1000은 수용). 초과 시 부분 결과를 버리고 `reason=decompression_bomb` + `DisconnectReason.Error` **단절**(fail-closed). 손상 스트림은 `decompression_error`, 압축을 끈 파이프라인이 플래그 프레임을 받으면 `compression_unexpected`. 1~`LengthPrefixFramer.MaxFrameLength`(64MB)만 허용 | `4MB`(`DefaultMaxFrameLength`) |
| `Streams` | **신규(2026-11-30, COM-F08)** — 스트리밍 채널 정책(`StreamOptions`). `null`(기본)이면 스트림 코드 경로·와이어 게이트·버퍼가 존재하지 않고 **와이어 바이트·동작이 3.1.0과 동일**하며 `OpenStreamAsync`가 `NotSupportedException`을 낸다. 켜면 길이 접두사의 비트 30이 스트림 프레임 표시가 되고, 프레임 쓰기는 메시지 배치와 **같은 와이어 게이트**를 공유한다(프레임이 배치 중간에 끼지 않는다). 바이트 스트림 전송(TCP·IPC) 전용 — `IMessageChannel`(RUDP) 파이프라인은 생성 시 `ArgumentException` | `null`(off) |

| `ReceiveRateLimit` | **신규(2026-11-30, COM-F09)** — 연결별 **수신** 레이트 리밋(`ReceiveRateLimitOptions`: 메시지·바이트 토큰 버킷 + `Drop`/`Disconnect` 정책). `null`(기본)이면 버킷 객체조차 만들지 않고 동작·와이어가 3.2.2와 동일하다. 검사는 프레임 완성 직후·압축 해제/역직렬화 이전이며 스트림 프레임은 제외된다. 아래 [수신 레이트 리밋](#수신-레이트-리밋-2026-11-30-com-f09--330) 절 참조 | `null`(off) |

## StreamOptions (스트리밍, 2026-11-30, COM-F08)

`MessageQueueOptions.Streams`에 넘기는 **불변(`init`) 정책 객체**. 파이프라인이 생성 시점에 스냅샷한다. 기본값은 전부 보수적이며, **기본 `Streams=null`에서는 아래 값이 전혀 쓰이지 않는다**. [[../05-Decisions/0017-streaming-channel|ADR 0017]].

| 옵션 | 설명 | 기본 |
| ------ | ------ | ------ |
| `AllowedRoutes` | **보안** — 수락할 라우트 화이트리스트(순서 무관 `HashSet`, `Ordinal` 비교). 목록에 없거나 `MaxRouteLength`를 넘는 라우트는 **거부**하고 여는 쪽 스트림을 `RouteRejected`로 리셋한다(수신 측 애플리케이션에는 전달되지 않는다). `null` = 모두 허용 | `null` |
| `MaxConcurrentStreams` | **이쪽이 수락하는** 피어-발 동시 스트림 상한. 초과 `Open`은 `TooManyStreams`로 리셋. 내가 여는 스트림은 이 상한에 포함되지 않는다(애플리케이션의 자원 결정) | `16` |
| `InitialWindowBytes` | 스트림 1건의 **수신 버퍼 상한 = 크레딧 창**. 수신 버퍼가 이 값을 넘을 수 없고, 소비한 만큼 `Window` 프레임으로 되돌려 준다(반 창 이상 모이면, 또는 버퍼가 비면 즉시). 결과적으로 스트림당 메모리가 상한을 갖고, 송신자의 `WriteAsync`가 자연히 감속한다 | `256KB` |
| `MaxChunkBytes` | `WriteAsync` 한 번이 만들 수 있는 **`Data` 프레임 바디의 최대 크기**. 큰 write는 이 크기로 쪼개지고 조각마다 크레딧을 기다린다. `MaxFrameLength`(기본 4MB)보다 커도 무의미 | `64KB` |
| `MaxStreamBytes` | 스트림 1건의 **총 바이트 상한**(송신·수신 각각). 초과는 잘라내지 않고 `TooLarge`로 리셋한다(fail-closed). 수신 측 판정은 실제 누적 바이트 | `128MB` |
| `MaxTotalBytes` | **모든 스트림의 미소비 버퍼 합** 상한(인터락 회계). 초과 시 그 스트림을 `TooLarge`로 리셋 — 동시 다수 스트림이 메모리를 무제한으로 먹지 못한다 | `64MB` |
| `MaxRouteLength` | 라우트 UTF-8 바이트 상한. 초과 라우트는 여는 쪽에서 `ArgumentException`, 수신 측에서는 `RouteRejected` | `256` |

**스트림별 재정의** — `OpenStreamAsync(route, options)`의 `options`는 **파이프라인 정책을 조일 수만 있다**(더 큰 `MaxStreamBytes`·`InitialWindowBytes`·`MaxChunkBytes` 요구는 `ArgumentOutOfRangeException`). 조용히 넓히지 않는다. 실제로 스트림별로 적용되는 값은 이 **세 가지뿐**이다 — `MaxTotalBytes`·`MaxConcurrentStreams`·`AllowedRoutes`·`MaxRouteLength`는 **수신 측·파이프라인 전역 정책**이므로 여는 쪽이 넘겨도 상대(또는 내 파이프라인)의 값이 그대로 적용되고 무시된다.

**검증** — 모든 값은 `init`에서 0 이하를 `ArgumentOutOfRangeException`으로 거부한다(라우트 목록만 `null` 허용). 잘못된 설정은 첫 스트림이 아니라 **옵션 구성 시점**에 드러난다.

**호환성** — (1) 스트림을 켠 파이프라인도 **일반 메시지 프레임에는 스트림 비트를 세우지 않는다**(수신 측은 비트만 보고 종류를 가른다). (2) 스트림을 끈 피어가 스트림 프레임을 받으면 `stream_unexpected` + `Error` 단절 — 양쪽 다 켜야 한다. (3) 압축(비트 31)과 스트림(비트 30)을 동시에 세운 프레임은 `Error` 단절(프로토콜 위반).

## 3.1.0 마이그레이션·기본값 (QoS·압축)

**마이그레이션 없음** — 새 옵션 6개가 모두 3.0.0 동작을 그대로 재현하는 기본값을 갖고, 압축은 와이어 바이트까지 불변이다. [[../05-Decisions/0016-qos-and-payload-compression|ADR 0016]].

| 옵션 | 기본값 | 3.0.0과 다른가? | 켜면 달라지는 것 |
| ------ | ------ | --- | --- |
| `PriorityLevels` | `1` | 아니오(단일 FIFO 유지) | 2 이상: 수준별 큐 + 비어있지 않은 수준의 라운드로빈(최고 → 0 → 최고) |
| `PriorityAntiStarvationBurst` | `16` | 아니오(`PriorityLevels=1`이면 무의미) | 수준 간 라운드로빈 폭 N — 수준별 최악 대기 `(levels-1)×N+1`건 |
| `CategoryByteBudgets` | `null` | 아니오(회계 경로 미진입) | 범주별 송신 큐 바이트 예산 + 격리 |
| `CompressionEnabled` | `false` | 아니오(프레임 바이트 동일) | 임계 이상 프레임 Brotli 압축 |
| `CompressionThresholdBytes` | `512` | 아니오(압축 off면 미사용) | 미만은 압축 시도 안 함(CPU·바이트 손해 0) |
| `MaxDecompressedFrameBytes` | `4MB` | 아니오(압축 off면 미사용) | 해제 폭탄 한도(실제 해제 바이트 수 기준), 초과 시 `Error` 단절 |

**실행 가능한 검증** — `dotnet run --project Sandbox/Chat.TCP -c Release -- --compression-selftest`가 실제 TCP 소켓 위에서 256KB 반복 텍스트를 압축해 보내고(계측 `compression.sent`·`bytes_saved`), 수신 측이 바이트 단위로 같은 텍스트를 받았는지(`compression.received`)와 전선 바이트가 절반 아래로 줄었는지 확인한다. 유닛 테스트는 가짜 채널이라 이 경로(프레임 플래그·해제·계측)를 함께 돌리지 못한다. 같은 실행의 두 번째 단계는 해제 폭탄 경로다 — 상한을 8KB로 낮춘 서버가 256KB 프레임을 받으면 `communication.messages.dropped{reason=decompression_bomb}`가 오르고, 그 프레임은 애플리케이션에 **한 건도 전달되지 않으며** 연결이 끊긴다(fail-closed). 보낸 쪽은 사유를 받지 못하고 원격 종료(`DisconnectReason.Remote`)만 관측한다 — 폭탄 판정은 받는 쪽의 지역 사유다.

**호환성 계약** — (1) 압축은 **양쪽 다 켜야** 한다: 압축 프레임은 길이 접두사 최상위 비트로 표시되므로, 압축을 끈 피어는 그 프레임을 `compression_unexpected`로 거부하고 `Error` 단절한다(조용한 쓰레기 데이터 없음). (2) `SendOptions.Priority`는 **기본 1단계에서 0이 아니면 거부**된다 — 우선순위를 쓰려면 `PriorityLevels`도 같이 올린다. (3) 범주·총 바이트 예산을 켜면 직렬화 스레드가 호출자 쪽으로 올라온다(`MaxPendingBytes`와 동일한 비용).

## NoDelay (TCP)

| 옵션 | 설명 | 기본 |
| ------ | ------ | ------------ |
| `NoDelay` | TCP_NODELAY(Nagle 해제). 라이브러리가 이미 coalesce로 송신을 묶으므로 Nagle은 중복 지연만 추가 | `true` |

`TcpTransportOptions.NoDelay`에 설정 — `TcpConnector`/`TcpListener`가 연결·수락 소켓에 적용. `false`면 OS 설정을 유지한다.

## MaxConnections (TCP)

| 옵션 | 설명 | 기본 |
| ------ | ------ | ------------ |
| `MaxConnections` | 동시 수락 연결 수 상한(연결 고갈 공격 방어). 상한 도달 시 새 수락 연결은 **즉시 닫고 수락 계속** — 거부 연결은 `Accepted` 통지를 받지 않는다. 채널(세션) Dispose 시 슬롯 회수. `0`·음수 거부. **기본값 변경(2026-11-10)**: `null`(무제한) → `1000` — 상한 없는 서버가 기본이던 상태를 없앴다 | `1000` |

`TcpTransportOptions.MaxConnections`에 설정 — `TcpListener`가 수락 루프에서 강제하고 `ActiveConnectionCount`로 현황을 노출한다. 무제한이 필요하면 명시적으로 `null`을 대입한다. 핸드셰이크 성공 후 채널 전달(hand-off)이 실패한 연결도 슬롯을 반환하므로, 전달 실패가 상한을 영구히 잠그지 않는다(COM-ARCH-001).

## ConnectTimeout (TCP)

| 옵션 | 설명 | 기본 |
| ------ | ------ | ------------ |
| `ConnectTimeout` | 연결 시도 상한(ms). 호스트가 응답하지 않으면(반개방 경로) OS SYN 재시도가 기본 수십 초(Windows ≈21초)까지 끄는 것을 상한 안으로 끌어당긴다. 초과 시 연결 실패(`false`) — 취소(`OperationCanceledException`)와는 독립. `0`·음수 거부 | `null`(OS 기본) |

`TcpTransportOptions.ConnectTimeout`에 설정 — `TcpConnector`가 연결 경로에서 적용.

## TcpTlsOptions (TCP)

| 옵션 | 설명 | 기본 |
| ------ | ------ | ------------ |
| `ServerCertificate` | 서버 인증서(리스너 전용). 설정 시 모든 수락 연결에 대해 핸드셰이크를 먼저 완료한 뒤 `Accepted` 전달. 실패·상한 초과 연결은 즉시 닫히고 슬롯 회수 후 수락 계속 | `null`(TLS 끔) |
| `TargetHost` | 클라이언트가 검증할 대상 호스트명(SNI·이름 일치). `null`이면 `ConnectAsync`의 `host` 인자 사용. 빈 문자열 거부 | `null` |
| `RemoteCertificateValidation` | 클라이언트의 서버 인증서 검증 콜백. `null`이면 OS 기본 검증(신뢰 체인·이름 일치) — 자체 서명은 거부됨. **무조건 통과 콜백은 금지(중간자 공격)** | `null` |
| `HandshakeTimeout` | TLS 핸드셰이크 상한(ms) — 핸드셰이크만 열어두는 슬로로리스 방어. 서버: 연결 닫기·슬롯 회수, 클라이언트: 연결 실패(`false`) 확정. `0`·음수 거부 | `15000` |
| `MinimumTlsVersion` | **신규(2026-11-10), 기본값 수정(2026-11-28)** — 핸드셰이크에 넘기는 **허용 프로토콜 집합**(`SslProtocols`). 이름은 하위호환으로 유지된 역사적 이름이고 **하한이 아니다**: `Tls12`만 지정하면 TLS 1.3이 거부된다. 기본은 TLS 1.2 + TLS 1.3이며, 런타임의 `SslProtocols` 열거형이 `Tls13`을 정의하지 않으면(.NET Standard 2.1 참조 어셈블리) TLS 1.2만 남긴다. 그 아래(TLS 1.0/1.1·SSL 3.0)는 어느 경우에도 거부된다. 단일 버전 고정은 모든 피어가 그 버전을 지원할 때만. 런타임이 1.3 플래그를 알아도 OS TLS 공급자(Schannel 등)가 지원하지 않으면 기본 집합의 첫 핸드셰이크가 거부되는데, 이때 같은 연결에서 TLS 1.2 단독으로 **1회** 재시도하고 성공하면 프로세스가 그 사실을 기억해 이후 연결은 TLS 1.2로 시작한다(경고 추적 1줄). 고정한 집합은 강등하지 않는다 | `Tls12 \| Tls13`(1.3 미지원 런타임은 `Tls12`) |
| `CheckCertificateRevocation` | **신규(2026-11-10)** — 인증서 폐기(CRL/OCSP) 검사 여부. 이전에는 코드에 `false`로 하드코딩돼 있었다. `true`는 폐기 목록 조회 지연·실패를 감수해야 하므로 기본은 꺼짐 — 핀닝(`RemoteCertificateValidation`)을 쓰면 폐기 검사와 무관하다 | `false` |
| `RequireClientCertificate` | **신규(2026-11-29, 서버 전용)** — 클라이언트 인증서를 요구(상호 TLS). `true`면 인증서 없는 핸드셰이크가 실패하고 연결을 닫는다(fail-closed). 검증은 `ClientCertificateValidation`, 없으면 OS 신뢰 저장소·체인. **2026-11-30 정규화**: 인증서 부재·OS 기본 검증 거부를 포함해 **피어 인증서 때문에** 실패한 핸드셰이크는 플랫폼(Schannel/OpenSSL)과 무관하게 `reason=client_certificate`로 계상한다. 기본 `false` = 기존 동작(인증서 요청 안 함) | `false` |
| `ClientCertificates` | **신규(2026-11-29, 클라이언트 전용)** — 서버에 제시할 클라이언트 인증서(개인 키 포함). 커넥터는 호출마다 옵션을 읽으므로 다음 연결 전에 교체하면 그 연결부터 새 인증서를 쓴다(진행 중 연결은 기존 인증서 유지) | `null` |
| `ClientCertificateValidation` | **신규(2026-11-29, 서버 전용)** — 클라이언트 인증서 검증 콜백. `null`이면 OS 기본 검증(자체 서명은 사설 CA를 신뢰시키지 않는 한 거부)을 쓰되, 리스너가 그 판정 규칙(플랫폼이 보고한 `SslPolicyErrors` 없음 = 수락)을 그대로 대신 물어 거부 사유를 관측한다. 어느 쪽이든 거부는 `reason=client_certificate`로 계상하고 주체(CN) 대신 지문·`SslPolicyErrors`만 로그에 남긴다 | `null` |
| `CertificateExpiryWarningWindow` | **신규(2026-11-29)** — 만료 임박 감지 창. 설정하면 핸드셰이크 성공 직후(서버: 서버 인증서, 클라이언트: `ClientCertificates` 각각)와 `RotateCertificate` 직후에 `CertificateExpiringSoon`을 호출한다. `0`·음수 거부 | `null`(꺼짐) |
| `CertificateExpiringSoon` | **신규(2026-11-29)** — 만료 임박 콜백(`TcpCertificateExpiryWarning`: 지문·만료 시각·남은 시간·서버 여부, 주체 미포함). 훅 예외는 Trace 후 무시 — **핸드셰이크를 실패시키지 않는다** | `null` |

`TcpTransportOptions.Tls`에 설정 — `TcpConnector`(클라이언트)·`TcpListener`(서버, `ServerCertificate` 필요)가 적용. 핸드셰이크는 프레임 통신 전에 완료되므로 세션·파이프라인은 변경 없이 그대로 동작한다. TLS 1.3 노트: 클라이언트가 인증서 검증 실패로 끊어도 서버 측 핸드셰이크가 완료돼 `Accepted`가 발생할 수 있다(Schannel은 검증 결과를 핸드셰이크 완료 후 보고) — 수용 핸들러는 언제나처럼 세션·채널을 소유·정리해야 한다.

인증서 회전(2026-11-29, [[../05-Decisions/0015-uds-transport-and-mtls-rotation|ADR 0015]]): 서버는 `TcpListener.RotateCertificate(X509Certificate)`로 실행 중 인증서를 바꾼다 — **신규 연결부터 적용, 기존 연결 유지**. 개인 키 없음·만료·미기동·TLS 미설정이면 `InvalidOperationException`/`ArgumentException`으로 거부(실패할 핸드셰이크를 만들지 않는다). 회전 시 이 옵션 객체의 `ServerCertificate`도 함께 갱신된다. 클라이언트는 `ClientCertificates`를 교체해 회전한다.

## SocketKeepAliveOptions (TCP / TCP_IOCP)

| 옵션 | 설명 |
| ---------- | ------------------------------- |
| `Enabled` | `SO_KEEPALIVE` 활성 — 아래 세 값의 전제 |
| `IdleTime` | 연결 유휴 후 첫 probe까지 (`TCP_KEEPIDLE`, macOS `TCP_KEEPALIVE`) |
| `Interval` | probe 간격 (`TCP_KEEPINTVL`) |
| `RetryCount` | 응답 없는 probe 허용 횟수 (`TCP_KEEPCNT`), `0` = 플랫폼 기본 |

`TcpTransportOptions.KeepAlive` / `TcpIocpTransportOptions.KeepAlive`에 설정.

- **기본값 변경(2026-11-10)**: `KeepAlive` 기본이 `null`(미적용) → **활성 인스턴스**(`Enabled=true`, `IdleTime=60초`, `Interval=15초`, `RetryCount=4`). 죽은 피어를 OS가 회수하는 경로를 기본으로 켠 것이며, **살아 있지만 조용한 연결에는 영향이 없다**(정상 트래픽이 있는 세션은 probe 자체가 나가지 않는다). 명시적으로 `null`을 대입하면 이전처럼 미적용.
- half-open 감지 보조용. 앱 하트비트(ping 메시지)와 별개.
- Windows는 `SIO_KEEPALIVE_VALS` IOControl, Unix는 원시 TCP 옵션(Linux `TCP_KEEPIDLE`=4/`TCP_KEEPINTVL`=5, macOS 유휴 `TCP_KEEPALIVE`=16)으로 적용한다. 미지원 필드는 조용히 무시된다.
- **적용 방식 수정(2026-12-01, COM-PERF-006)**: 플랫폼별 원시 번호를 넘기지 않고 **관리 `SocketOptionName`**(`TcpKeepAliveTime`=3, `TcpKeepAliveInterval`=17, `TcpKeepAliveRetryCount`=16)으로 넘긴다. 플랫폼 매핑은 .NET 런타임이 소유한다 — Linux `TCP_KEEPIDLE`/`TCP_KEEPINTVL`/`TCP_KEEPCNT`, macOS `TCP_KEEPALIVE`/`TCP_KEEPINTVL`/`TCP_KEEPCNT`, Windows는 `setsockopt`(10 1709 이전은 `SIO_KEEPALIVE_VALS` 경유). 이전 구현은 Unix에 Windows 소켓 옵션 번호(4·5·16)를 그대로 넘겼고, 그 값들은 Unix `SOL_TCP`에서 다른 옵션(4=`TCP_KEEPIDLE` 아님)이거나 미정의여서 **Unix에서 세 값이 조용히 무시됐다**(`SO_KEEPALIVE`만 켜지고 유휴 2시간 기본값 유지). 플랫폼별 미지원 필드는 여전히 그 필드만 무시된다(나머지는 적용). 회귀 장벽: `KeepAliveApplicatorTests`가 적용 후 `GetSocketOption`으로 60/15/4를 되읽어 확인하고, CI의 Linux 레그가 원시 상수 회귀를 실제 커널 오류로 잡는다.

## RUDP (LiteNetLib)

`RudpTransportOptions` — `RudpListener.Start(options)` · `RudpConnector.ConnectAsync(..., options)`에 전달. 미설정 시 전부 기본값이며 LiteNetLib의 나머지 튜닝 값은 건드리지 않는다.

| 옵션 | 설명 | 기본 |
| ------ | ------ | ------ |
| `MaxConnections` | 동시 수락 접속 수 상한. 도달 시 접속 요청을 **수락 전에 예약한 슬롯** 기준으로 즉시 `Reject()`하고 수락은 계속(거부 접속은 `Accepted` 통지 없음). peer 끊김·채널 Dispose 시 슬롯 회수. **기본값 변경(2026-11-10)**: `null`(무제한) → `1000`. `null`이면 무제한. 서버 쪽에서만 의미 | `1000` |
| `ConnectionAttemptsPerSecond` | **신규(2026-12-01)** — 원격 IP당 **초당 연결 시도** 상한(시도 레이트 축). 동시 연결 상한(`MaxConnectionsPerIp`)과 별개로, 연결→즉시 끊기를 반복해 슬롯 예약·회수를 계속 돌리는 폭주를 **슬롯을 잡기 전에** 막는다. 버스트 허용량은 `ceil(rate)`(1/s 미만이어도 1회는 통과)이고 토큰은 초당 rate로 연속 충전. 초과 시 피어를 받지 않고 `communication.connect.rejected` 사유 `rate_limited_per_ip`로 계상. `null`이면 제한 없음(기존 동작). 음수·`0`·`NaN`·`Infinity`는 거부. 시도 1회가 토큰 1개를 쓰며 **재시도도 포함**하므로, rate를 낮게 잡으면 앱 자신의 재연결 루프가 거절될 수 있다. 서버 쪽에서만 의미 | `null` |
| `MaxConnectionsPerIp` | **신규(2026-11-10)** — 원격 IP당 동시 접속 상한(IPv4-mapped IPv6는 IPv4로 정규화해 집계). IP 하나의 독점을 막는 단일 IP 폭주 방어 — `MaxConnections`만으로는 한 호스트가 상한을 다 쓸 수 있다. `null`이면 IP당 제한 없음. 서버 쪽에서만 의미 | `null` |
| `AllowInsecurePlaintextDefaults` | **신규(2026-11-10)** — 평문 + 기본 `ConnectionKey`로 서버를 시작하는 것을 명시적으로 허용하는 탈출 플래그. `false`면 `RudpListener.Start()`가 `InvalidOperationException`으로 refuse한다(아래 규칙) | `false` |
| `MaxPendingReliablePackets` | **신규(2026-11-10)** — 피어별 **LiteNetLib 신뢰 큐 깊이 상한**(패킷 수). 도달한 상태에서 신뢰 송신(`ReliableOrdered`·`ReliableUnordered`)을 시도하면 그 메시지만 로컬 실패하고 세션은 유지되며 `MessagePipeline.SendFailed`로 관측된다(느린 피어에 의한 무한 메모리 누적 차단). `Unreliable`·`ReliableSequenced`는 영향받지 않는다. `null`이면 검사 안 함. LiteNetLib이 노출하는 것은 바이트가 아니라 패킷 수이므로 이것이 강제할 수 있는 경계다 | `2048` |
| `MaxFragmentsCount` | **신규(2026-11-10)** — LiteNetLib 재조립 분할 수 상한(`NetManager.MaxFragmentsCount`에 적용). LiteNetLib 기본값은 `MaxFrameLength`(4MB)와 어관하게 ≒90MB까지 재조립을 허용하므로, 앱이 재조립 상한을 프레임 상한 근처로 끌어내린다. `null` = 프레임 예산(4MB)에서 유도한 ≈3503(≈4.2MB) — `MaxFrameLength`를 4MB 넘게 올리면 반드시 함께 올릴 것 | `null` |
| `MaxConcurrentHandshakes` | **신규(2026-11-10)** — 동시 DTLS 핸드셰이크 상한. 핸드셰이크는 스레드풀이 아니라 전용 long-running 스레드에서 돌아 풀 고갈을 막는다(리뷰 R17). `null`이면 `ProcessorCount * 2` | `ProcessorCount * 2` |
| `DisconnectTimeout` | 끊김 판정 시간(ms). UDP는 스트림 끝이 없어 이 값이 **half-open 감지의 유일한 신호**다. 0 이하 거부 | `5000` |
| `ConnectTimeout` | 클라이언트 연결 시도 상한(ms). 침묵 호스트(블랙홀)에 대한 연결 실패를 이 시간 이내에 확정 — LiteNetLib 기본은 약 5초(500ms × 10회) 고정. `null`이면 기본 유지 | `null` |
| `ConnectionKey` | 접속 요청 검증 키. 서버는 이 키와 일치하는 요청만 수락(`AcceptIfKey`), 클라이언트는 이 키로 접속. `null`·빈 문자열 거부. **기본 값은 공개 상수** — 2026-11-10부터 `Tls` 없이 이 기본 키로 시작하면 `RudpListener.Start()`가 거부한다(키 값은 예외 메시지에도 미노출) | `"DS_Communication.RUDP"` |
| `IPv6` | IPv6 소켓도 함께 바인딩 | `false` |
| `Crc32cEnabled` | 패킷 무결성 검사(CRC32c 레이어). 송신마다 체크섬(4바이트)을 붙이고 수신은 **위반 패킷을 프로토콜 처리 전 폐기** — IPv4 UDP 체크섬이 0일 수 있어 손상 패킷이 앱까지 스며드는 것을 막는다. 위변조 **검출**뿐 방지 아님(키 없는 CRC). **양단 같은 설정 필요**(와이어 비호환). 기밀성은 없음(평문 유지) | `false` |
| `Tls` | 전송 TLS(DTLS 1.2, BouncyCastle). 설정 시 연결 확립 후 신뢰 채널 위에서 핸드셰이크 선행 완료 — 실패·`HandshakeTimeout`(기본 15초) 초과는 채널 폐기 + 슬롯 회수(수락 계속). 서버는 `ServerCertificate`(개인 키 포함 `X509Certificate2`), 클라는 `RemoteCertificateValidation`(핀닝, 권장) 또는 `TargetHost`(이름 일치 — 2.7.0부터 `AllowNameOnlyCertificateMatch=true` 옵트인 필요, 옵트인해도 유효기간 검사 강제) **필수** — 검증 수단이 없거나 옵트인 없는 이름 일치는 기본 거부(fail-closed). **서버는 `Start`에서 인증서를 실제로 검증한다(2026-12-01, COM-ARCH-019)** — `ServerCertificate`가 `null`·개인 키 없음·만료면 `RudpListener.Start()`가 `InvalidOperationException`으로 거부하고 소켓을 열지 않는다(TCP `TcpListener.Start`·`RotateCertificate`와 같은 계약). 16,381바이트 초과 메시지는 `ReliableOrdered`만 가능(내부 청킹·재조립, 상한 64MB), 그 외 방식 초과는 `ArgumentException`. **양단 같은 설정 필요**(와이어 비호환) — [ADR 0009](../05-Decisions/0009-rudp-tls-dtls.md) | `null`(평문) |

- **poll 간격은 옵션이 아니다** — 호스트당 전용 폴링 스레드 1개가 `PollEvents()`를 드레인한다(리스너 이벤트가 있으면 1ms, 접속이 있는 채로 100사이클≈100ms 연속 조용하면 5ms 상한, 접속이 하나도 없으면 15ms). 어떤 이벤트든 즉시 1ms로 복귀하며, 송신은 LiteNetLib 자체 업데이트/송신 스레드가 처리하므로 이 주기의 영향을 받지 않는다. 스레드 수는 접속 수와 무관하게 고정 — [[../05-Decisions/0007-rudp-three-way-split-and-polling|ADR 0007]].
- **불안전 기본값 거부(2026-11-10, 공개 동작 변화)** — `RudpListener.Start()`는 **`Tls == null` 이고 `ConnectionKey`가 공개 기본값이며 `AllowInsecurePlaintextDefaults`가 `false`**일 때 `InvalidOperationException`으로 시작을 거부한다. 예외 메시지에 세 가지 탈출구(TLS 설정 / `ConnectionKey` 교체 / 플래그 설정)를 모두 명시한다. 기본 키로 시작하던 기존 코드는 업그레이드 즉시 실패한다(의도된 fail-closed).
- **TLS는 Start에서 결정된다(2026-12-01, COM-ARCH-019)** — `Tls` 객체의 존재만으로는 TLS가 동작하지 않는다. 이전에는 `Tls`만 설정하면 `ServerCertificate`가 없어도 포트가 열렸고, 모든 피어가 연결별 핸드셰이크 태스크 안에서 조용히 끊겼다(운영자는 암호화 포트로 오인). 이제 인증서 `null`·개인 키 없음·만료는 `RudpListener.Start()`의 `InvalidOperationException`이고, 검사는 호스트·UDP 소켓 생성 **전에** 끝나므로 포트는 비어 있으며 같은 리스너 인스턴스로 올바른 설정 재기동이 가능하다.
- **재조립 상한은 DTLS보다 앞선 계층에도 있다** — `MaxFragmentsCount`는 LiteNetLib 재조립, `MaxFrameLength`는 파이프라인 검사다. DTLS 봉투 재조립 상한은 `RudpTlsOptions.MaxReassembledMessageLength`(기본 4MB, 최대 64MB)로 공개되어 있고, 초과 시 fail-closed로 끊긴다 — `MaxFrameLength`를 올리면 이 값도 함께 올려야 한다.
- `UnsyncedEvents`는 노출하지 않는다(기본 `false` 유지) — `true`면 수신 콜백이 소켓 스레드에서 실행되어 앱 코드가 한 번만 블럭해도 전체 접속의 수신이 멈춘다.
- LiteNetLib 자체 keep-alive(`DisconnectTimeout`)와 앱 하트비트(ping 메시지)는 별개 — 앱이 조율. 라이브러리 하트비트 없음 ([[0003-connection-lifecycle-options]]).
- 분할 불가 전송 방식의 MTU 초과 송신은 `ArgumentException`이며 **세션이 `Disconnected(Error)`로 끊긴다** — [[../03-Reference/Public-API|Public-API]] § RUDP 런타임 의미.

## RudpTlsOptions (RUDP DTLS)

`RudpTransportOptions.Tls`에 설정. 인증서·검증 항목은 [[../03-Reference/Public-API|Public-API]]·[[../03-Reference/Configuration|Configuration]]의 `Tls` 행을 참조하고, 아래는 **2026-11-10 신규** 수신 큐 상한이다.

| 옵션 | 설명 | 기본 |
| ------ | ------ | ------ |
| `MaxPendingRecords` | DTLS 수신 레코드 큐의 최대 개수. 큐는 폴링 스레드가 적재하고 세션 펌프가 소비하므로, 소비가 느리면 원격 트래픽만으로 메모리가 늘어난다. 초과 시 **fail-closed** — `DisconnectReason.FlowControl`로 단절(조용한 계속 없음), 초과를 일으킨 레코드 크기와 이 상한 값을 담은 `InvalidOperationException`이 `DisconnectedEventArgs.Exception`으로 전달된다 | `256` |
| `MaxPendingBytes` | 같은 큐의 바이트 상한. 개수와 함께 둘 중 하나라도 넘으면 위와 동일하게 `FlowControl` 단절(원인 예외 포함) | `1048576`(1MB) |

**잔여**: DTLS 대형 메시지 암호화는 동기(BouncyCastle)이고 봉투 재조립 상한은 내부 64MB 상수다 — 메시지를 적당한 크기로 유지하고 큰 페이로드는 앱이 분할한다.

## IPC.Stream (Named Pipe)

`IpcTransportOptions` — `IpcListener.Start(options)` · `IpcConnector.ConnectAsync(..., options)`에 전달. 같은 머신 전송이라 keep-alive·TLS·NoDelay 해당 없음(신뢰 경계는 OS ACL 기본 same-user — [[../05-Decisions/0013-ipc-stream-named-pipe|ADR 0013]]).

| 옵션 | 설명 | 기본 |
| ------ | ------ | ------ |
| `ConnectTimeout` | 클라 연결 시도 상한(ms). 서버 부재·Unix 무료 인스턴스 부재 시 이 시간 내 실패 확정(`false`). `null`은 무한 대기(플랫폼 기본) — 무한 대기를 원할 때만 명시한다. 취소(`OperationCanceledException`)와는 독립. `0`·음수 거부. **기본값 변경(2026-11-10)**: 무한 → `5000`. 연결 호출이 블로킹이라 재접속 루프가 시도당 스레드풀 스레드를 무한 점유하던 경로를 막았다 | `5000` |
| `MaxConnections` | 리스너 동시 수락 상한. 초과 수락 연결은 즉시 닫고 `Accepted` 통지 없이 수락 계속. 채널 Dispose 시 슬롯 회수. Windows 인스턴스 다중 수락 / Unix는 플랫폼이 파이프명당 1개로 제한(상한 강제의 주된 무대는 Windows). `0`·음수 거부 | `null` |

플랫폼 노트: Unix에서 활성 연결이 파이프명을 점유하는 동안 리스너는 다음 인스턴스 생성을 50ms 백오프로 재시기한다(활성 연결 종료 시 자동 재개). `IpcListener.Stop()`은 수락 루프 종료까지 bounded(2초) 대기 후 반환한다.

**이름 선점 잠금(2026-12-01, COM-SEC-004)** — `IpcListener.Start()`는 `%TEMP%` 아래 `ds-communication-ipc/<user-token>/<pipe-token>.lock`을 `FileShare.None`으로 잡아 같은 이름의 두 서버를 막는다. Unix에서는 공유 `/tmp`(1777)에서 다른 계정이 잠금 파일을 미리 만들어 두고 `Start`를 영구히 실패시키는 로컬 DoS를 막기 위해 **디렉터리 0700·잠금 파일 0600**을 적용하고, 적용에 실패하면(다른 계정 소유·불변) `InvalidOperationException`으로 기동을 거부한다(fail-closed). 이미 선점된 이름은 "already served by another listener" 예외로 드러난다. Windows `%TEMP%`는 사용자별이라 동작 변화가 없다. 이 잠금은 이름 독점만 보장하며 인증이 아니다 — 신뢰 경계는 여전히 앱 핸드셰이크다([[../04-Guides/Security|Security]]).

## IpcListenerOptions (IPC, 신규 2026-11-10)

`new IpcListener(pipeName, IpcListenerOptions)` 오버로드로 전달한다. 파이프명만으로는 서버 신원을 보장할 수 없다는 전제에서, 라이브러리가 줄 수 있는 최소 보강만 담았다.

| 옵션 | 설명 | 기본 |
| ------ | ------ | ------ |
| `CurrentUserOnly` | 서버 인스턴스를 `PipeOptions.CurrentUserOnly`로 생성 — 파이프를 만든 계정만 접속할 수 있다. **Windows 전용**, Unix에서는 무시된다(플랫폼이 소켓 파일·디렉터리 권한으로 통제) | `true` |
| `MaxInstances` | 파이프명당 동시 서버 인스턴스 수(`maxNumberOfServerInstances`). 양수면 동시성 상한 — 인스턴스가 비워질 때까지 수락을 기다린다(대기 1회 로깅). Unix는 이 값과 무관하게 이름당 활성 1개 | `-1`(`UnboundedInstances`, 무제한) |

`MaxInstances` 기본이 1이 아니라 무제한인 이유: netstandard2.1에는 `PipeOptions.FirstPipeInstance`가 없어 이름 선점(anti-squat)을 원자적으로 할 수 없고, 기본 1로 두면 다중 클라이언트 IPC 서버가 직렬화된다. 이름 선점 공백은 앱 핸드셰이크(공유 비밀·피어 계정 확인)로 매우는 것을 전제한다 — [[../04-Guides/Security|Security]].

## UDS (Unix domain socket, 2026-11-29)

`UdsListener.Start(options)` · `UdsConnector.ConnectAsync(..., options)`에 **같은 `IpcTransportOptions`**를 넘긴다(위 표의 `ConnectTimeout`·`MaxConnections`가 그대로 적용). 경로 기반 전송이라 Linux·macOS·Windows 10 1803+/Server 2019+ AF_UNIX에서 동작한다. Windows는 소켓 파일퍼미션과 피어 UID를 커널이 제공하지 않으므로 `RequiredPeerUserId`를 설정한 `Start`는 `PlatformNotSupportedException`으로 거부되고(fail-closed), **같은 이유로 Windows에서 `UdsListenerOptions.AllowAnyLocalUser = true`를 명시하지 않은 `Start`도 `PlatformNotSupportedException`으로 거부된다**(2026-12-01, COM-SEC-003 — 아래 표와 [위협 모델](#uds-위협-모델-2026-12-01-com-sec-003)).

| `UdsListenerOptions` | 설명 | 기본 |
| ------ | ------ | ------ |
| `AllowAnyLocalUser` | **신규(2026-12-01, COM-SEC-003)** — Windows에서 "소켓 경로 부모 디렉터리 ACL이 허용하는 모든 로컬 계정이 접속할 수 있다"는 경계를 명시적으로 수용. `false`인 채로 Windows에서 `Start`하면 `PlatformNotSupportedException`(fail-closed). Unix에서는 의미 없음(파일 퍼미션이 경계) | `false` |
| `SocketFilePermissions` | `Bind` 직후 소켓 파일에 적용할 `chmod` 모드. 실패하면 리스너를 기동하지 않는다(fail-closed). `0..0x1FF` 밖은 거부. Windows에는 파일 퍼미스가 없어 무시되며, 대신 `AllowAnyLocalUser` opt-in을 요구한다 | `0x180`(0600) |
| `RequiredPeerUserId` | 피어 UID 확인(Linux `SO_PEERCRED` / macOS `getpeereid`). 불일치 연결은 `Accepted` 전에 닫고 `reason=peer_credentials`로 계상. **Windows에서 설정하면 `Start`가 `PlatformNotSupportedException`** — 커널이 UID를 주지 않는다(Named Pipe의 same-user ACL을 쓰라) | `null`(미검사) |

경로 규칙: NUL·제어문자·빈 문자열 거부, 인코딩 길이 상한(Linux 107·Windows 103·macOS 103바이트). **기존 파일은 자동 삭제하지 않는다** — 이미 존재하면 `Start`가 `InvalidOperationException`으로 실패(다른 서버 소켓을 지워 하이재킹하는 사고 방지). 정상 `Stop`만 자기가 만든 소켓 파일을 지운다. 세션·파이프라인·계측은 Named Pipe와 동일(`transport=ipc`).

### UDS 위협 모델 (2026-12-01, COM-SEC-003)

경계가 플랫폼마다 다르고, Windows 쪽이 **문서화되지 않은 암묵적 경계**였다는 것이 문제였다.

| 플랫폼 | 누가 접속할 수 있는가 | 라이브러리가 강제하는 것 |
| ------ | ------ | ------ |
| Linux·macOS | 소켓 파일 `chmod`(기본 0600) + 부모 디렉터리 탐색 권한. 커널 UID 대조(`RequiredPeerUserId`, `SO_PEERCRED`/`getpeereid`)까지 가능 | 퍼미션 적용 실패 시 기동 거부, UID 불일치 연결 거부 |
| Windows | **부모 디렉터리 DACL이 허용하는 모든 로컬 계정** — 소켓 파일 자체에는 퍼미션 비트가 없고, 커널이 피어 UID를 주지 않는다 | `AllowAnyLocalUser = true` 없으면 기동 거부(명시적 opt-in) |

- Windows에서 경로를 `C:\ProgramData\...`처럼 `Users`에 쓰기·탐색을 허용하는 디렉터리에 두면 **같은 머신의 다른 계정이 서버 소켓에 접속할 수 있다**(경로 선점도 가능). `%LOCALAPPDATA%`처럼 계정 전용 디렉터리에 두거나, 디렉터리 ACL을 해당 계정/서비스 SID로 조인 뒤 옵트인한다.
- 서버 권위 경계(누가 무엇을 할 수 있는가)는 여전히 앱 핸드셰이크의 몫이다 — 라이브러리는 "어느 계정이 소켓에 닿을 수 있는가"까지만 좁힌다.
- same-user 경계가 계약의 일부라면 Windows에서는 **Named Pipe**(`IpcListenerOptions.CurrentUserOnly = true`, 기본값)를 쓰는 편이 낫다 — 커널이 파이프 ACL을 계정 단위로 만든다.

## 재접속 (2026-11-29)

재연결 **정책·루프는 라이브러리 소관**이다(`Communication.Shared.Reconnect`) — 앱이 재시도 수열을 직접 돌리지 않는다. 세션 재수립·애플리케이션 상태 재전송은 여전히 앱(DRPC) 몫이다.

| 멤버 | 설명 | 기본 |
| ------ | ------ | ------ |
| `ReconnectPolicy.InitialDelay` | 첫 재시도 지연. 0 이하 거부 | `250ms` |
| `ReconnectPolicy.MaxDelay` | 지연 상한 — **지터 적용 후에도** 이 값을 넘지 않는다. `InitialDelay`보다 작거나, 타이머 한계 `ReconnectPolicy.MaxDelayLimit`(≈49.7일 = `uint.MaxValue - 1` ms)보다 크면 거부 | `30s` |
| `ReconnectPolicy.Multiplier` | 지수 계수(1 이상). `NextDelay(attempt)` = `InitialDelay * Multiplier^attempt`를 상한·지터로 클램프 | `2.0` |
| `ReconnectPolicy.JitterFactor` | 지터 비율(0~1). 지연에 `±JitterFactor` 범위의 균등 난수를 곱한다. 0이면 결정적 | `0.2` |
| `ReconnectPolicy.MaxAttempts` | 연속 실패 허용 횟수. 초과 시 `Stopped` 이벤트 후 `null` 반환. `null` = 무제한 | `null` |
| `ReconnectPolicy.CircuitBreaker` | **신규(2026-11-30, COM-F09)** — 재연결 서킷 브레이커(`CircuitBreakerPolicy`). `null`이면 종전 백오프 루프 그대로. 설정하면 연속 `FailureThreshold` 실패 시 회로가 열려 `Cooldown` 동안 **시도를 시작하지 않고**, 쿨다운 만료 후 반개방 프로브 1건만 보낸다(성공 → 닫힘·`Reconnected`, 실패 → 재쿨다운). 아래 [서킷 브레이커](#서킷-브레이커-2026-11-30-com-f09--330) 절 참조 | `null`(off) |

`ReconnectingConnector<T>.ConnectAsync(connect, ct)`는 실패마다 `NextDelay`만큼 **취소 가능한** 대기 후 재시도하고, 성공 시 `Attempt`를 0으로 리셋한다. 진행 중 루프가 있으면 새 루프를 만들지 않는다(단일 비행). `DisposeAsync`는 대기 중이어도 즉시 반환하며 예외를 흘리지 않는다 — 상세 계약·예시는 [[../03-Reference/Public-API|Public-API]] § 재연결.

### 서킷 브레이커 (2026-11-30, COM-F09 · 3.3.0)

`ReconnectPolicy.CircuitBreaker`(기본 `null` = off)는 재연결 루프에 **휴지**를 넣는다. 백오프가 시도 간격을 늘리는 것과 달리, 회로가 열린 동안에는 **시도 자체를 시작하지 않는다**.

| 멤버 | 설명 | 기본 |
| ------ | ------ | ------ |
| `CircuitBreakerPolicy.FailureThreshold` | 연속 실패가 이 값에 도달하면 회로를 연다. 1 미만 거부 | `5` |
| `CircuitBreakerPolicy.Cooldown` | 회로가 열린 뒤 시도를 시작하지 않는 시간. 0 이하·`ReconnectPolicy.MaxDelayLimit` 초과 거부 | `30s` |

동작: 임계 도달 → `ReconnectPhase.CircuitOpen` 상태(`ReconnectState.NextDelay` = 남은 쿨다운, `Reason` = 쿨다운을 연 실패 사유) → 쿨다운 만료 후 **반개방 프로브 1건** → 성공하면 회로를 닫고 `Reconnected`(`Attempt` 0), 실패하면 다시 쿨다운. `Attempt`는 **실제로 시도한 횟수**만 세고 쿨다운 대기는 세지 않으며, `MaxAttempts`는 그대로 시도 상한이다. 쿨다운 동안에는 `NextDelay` 백오프가 진행되지 않으므로, 회로가 닫힌 뒤 첫 재시도는 다시 `NextDelay(0)`부터다. 계측: `communication.reconnect.circuit_opened`(열린 횟수), `communication.reconnect.blocked`(**쿨다운에 들어가 시도를 시작하지 못한 횟수** — 열림 1회당 정확히 1회이며, `MaxAttempts`로 그 자리에서 `Stopped`가 된 열림은 세지 않으므로 `circuit_opened` 이하일 수 있다. `transport` 태그는 커넥터에 전달했을 때만).

```csharp
await using var reconnection = new ReconnectingConnector<ClientConnection>(new ReconnectPolicy { MaxAttempts = 5 });
reconnection.StateChanged += state => logger.LogInformation("{Phase} attempt={Attempt} reason={Reason}", state.Phase, state.Attempt, state.Reason);
ClientConnection? connection = await reconnection.ConnectAsync(async ct => { /* 연결 실패는 예외로 */ });
```

`ReconnectingConnector`는 **끊김을 스스로 감지하지 않는다** — 세션의 `Disconnected`를 받은 앱이 `ConnectAsync`를 다시 호출해야 루프가 시작된다. `Sandbox/Chat.RUDP --client`가 이 형태의 최소 예시다.

## 수신 레이트 리밋 (2026-11-30, COM-F09 · 3.3.0)

`MessageQueueOptions.ReceiveRateLimit`(기본 `null` = off)은 **연결별 수신** 속도를 메시지·바이트 두 토큰 버킷으로 제한한다. 검사는 프레임 리더가 프레임을 완성한 직후, **압축 해제·역직렬화 이전**에 일어나므로 한도 초과 프레임은 변환기까지 가지 않는다. 압축 프레임의 바이트는 **해제 후 길이**로 청구된다(2026-12-01).

| 멤버 | 설명 | 기본 |
| ------ | ------ | ------ |
| `MessagesPerSecond` | 초당 허용 메시지 수. `0` = 메시지 축 비활성. 0 미만·`NaN`·무한대 거부 | `0` |
| `MessageBurst` | 메시지 버킷 용량(순간 허용). `0`이면 `max(1, ceil(MessagesPerSecond))`로 유도. 0 미만 거부 | `0`(유도) |
| `BytesPerSecond` | 초당 허용 페이로드 바이트(4바이트 길이 접두 제외, 압축 프레임은 **해제 후** 길이). `0` = 바이트 축 비활성. 0 미만 거부 | `0` |
| `ByteBurst` | 바이트 버킷 용량. `0`이면 `max(1, BytesPerSecond)`로 유도. 0 미만 거부 | `0`(유도) |
| `Policy` | `Drop` = 초과 프레임만 버리고 연결 유지. `Disconnect` = `DisconnectReason.RateLimit`으로 단절(원인 예외 포함) | `Drop` |

- 두 축을 모두 `0`으로 둔 옵션 객체를 넣으면 파이프라인 생성이 `ArgumentException` — "리밋을 켠다"와 "아무 축도 설정하지 않음"을 조용히 같은 뜻으로 만들지 않는다.
- 버킷은 **가득 찬 상태로 시작**하고 유휴 시간이 길어도 용량을 넘지 않는다. `MessageBurst`/`ByteBurst`가 곧 허용 버스트이며, 오래 쉰 피어가 무제한으로 몰아 보낼 수는 없다.
- ⚠️ **`ByteBurst`(또는 `BytesPerSecond`에서 유도된 1초분)보다 큰 정상 프레임은 영원히 거부된다** — 바이트 버킷은 용량을 넘게 리필되지 않으므로 그 프레임은 `Drop` 정책에서 매번 드롭되고(세션은 유지) 절대 통과하지 못한다. 가장 큰 정상 프레임보다 크게 `ByteBurst`를 잡아라(압축을 켰다면 **해제 후** 크기 기준).
- **압축 프레임 청구 = `max(압축 길이, 해제 후 길이)`(2026-12-01, COM-SEC-002)** — 수신 직후 압축 길이로 1차 확인(빠른 거부)하고, 해제가 끝나면 차액(`해제 후 길이 − 압축 길이`)을 추가 청구한다. 차액을 낼 예산이 없으면 그 메시지는 드롭/단절되고 `reason=bytes`로 계상된다. 해제 작업 자체도 예산 안에서만 한다 — 해제 상한을 `압축 길이 + 남은 바이트 토큰`으로 잡으므로, 예산보다 큰 출력을 내는 프레임은 **해제 도중** 중단된다(그 경우도 `reason=bytes`이며 `decompression_bomb`이 아니다 — 폭탄이 아니라 예산 초과다). 실측(98B→512KB 브로틀리 프레임 200건, `ByteBurst`=1MB): 수정 전 200건 전부 해제(출력 100MB, CPU 391ms), 수정 후 2건만 해제(출력 1MB, CPU 78ms).
- 거부 판정에서 토큰을 **부분 소모하지 않는다** — 바이트가 모자라 거부된 프레임이 메시지 버킷을 잠식하지 않는다.
- **스트림 프레임은 제외**된다(스트림은 `StreamOptions`의 수신 윈도우가 바이트를 제한하고, 조각 거부는 스트림 회계·순서를 깬다).
- **바이트 예산은 `int` 상한으로 포화된다**(2026-12-01, COM-ARCH-025) — `ByteBurst`/`BytesPerSecond`가 `int.MaxValue`를 넘어도 `AvailableBytes`는 `int.MaxValue`이고 버킷 용량도 그 값으로 클램프된다. 압축 해제 상한이 `int`라, 래핑 변환 런타임(Mono·.NET Framework — Unity 타깃)에서 음수로 돌아 전 압축 프레임이 드롭되던 경로를 막는다. 1프레임 상한(`MaxFrameLength`, 최대 64MB)보다 훨씬 크므로 실사용 손실은 없다.
- 계측: 거부마다 `communication.rate_limit.rejected{reason=messages|bytes, action=drop|disconnect}`와 `communication.messages.dropped{reason=rate_limit}`.
- 기본 off에서 코드 경로·와이어·동작은 3.2.2와 동일하며, 리미터 객체가 만들어지지 않고, 200건 폭주(리밋이 기본 on이면 파생 버스트 100에서 드롭이 시작되므로 그 두 배)가 전부 수용되며 `communication.rate_limit.rejected`가 0건인 것을 테스트가 고정한다. 결정·기각 대안: [[../05-Decisions/0018-rate-limit-and-circuit-breaker|ADR 0018]].

```csharp
new MessageQueueOptions
{
    ReceiveRateLimit = new ReceiveRateLimitOptions
    {
        MessagesPerSecond = 200, MessageBurst = 400,     // 순간 400건까지, 이후 초당 200건
        BytesPerSecond = 4 * 1024 * 1024, ByteBurst = 8 * 1024 * 1024,
        Policy = ReceiveLimitPolicy.Disconnect,           // 기본은 Drop
    },
};
```

## 관련

- [[../03-Reference/Public-API|Public-API]]
- [[../03-Reference/Observability|Observability]] — 계측 이름표·태그
- [[0003-connection-lifecycle-options]]
- [[../05-Decisions/0007-rudp-three-way-split-and-polling|0007-rudp-three-way-split-and-polling]]
- [[../03-Reference/Packages|Packages]]
