---
project: DS_Communication
type: adr
status: stable
tags: [hardening, security, performance, structure, defaults]
updated: 2026-11-10
---

# ADR 0014 — 상용 하드닝 배치 설계 (R1·R3~R25)

## Status

stable (2026-11-10) — 배치 구현 완료. `dotnet test -c Release` 187 통과. 설계와 달라진 부분은 아래 `구현 편차`에 남겼다. 항목별 해결·잔여 판정은 [[../_meta/Changelog|Changelog]] 2026-11-10 섹션을 본다. 구현 편차 4(R5 바이트 상한)는 2026-11-29 라운드 2에서 구현 완료(`COM-BUDGET-001`).

## Context

`Commercial-Risk-Scan`의 R1~R13에 더해 2026-11-10 리뷰 라운드 1(보안·속도·구조, 모델 `opencode-go/deepseek-v4.1-flash`)이 R14~R31을 추가했다. 요구는 "상용 Unity 게임 서버에 그대로 넣어도 문제가 없게"이며, 호환 정책은 **공개 API 삭제·이름 변경 금지, 추가형 API와 더 안전한 기본값 변경 허용**(Changelog 명시)이다.

이 ADR은 위험 하나당 **책임·공개 표면·기본값·실패 방향**을 정하고, 구현자가 임의 설계를 만들지 않게 한다.

## Decision

### 공통 원칙

1. 새 옵션은 기존 옵션 타입(`MessageQueueOptions`, `TcpTransportOptions`, `RudpTransportOptions`, `RudpTlsOptions`, `IpcTransportOptions`)에 **추가형 프로퍼티**로 넣고, 기본값은 "안전한 쪽"으로 둔다.
2. 신뢰 경계·자원 상한 위반은 **fail-closed**(단절)이며, 조용히 계속하지 않는다.
3. 모든 새 동작에는 회귀 테스트를 같은 배치에서 추가한다. 테스트 파일은 전송별 기존 파일을 따른다.
4. 기본값 변경은 Changelog·README·`skills/communication-*`에 같은 세션에서 반영한다.

### Shared 계층 (R14·R1·R5·R6·R20·R25·R30·R31)

| 항목 | 설계 | 공개 표면 |
| --- | --- | --- |
| R14 끊김 통지 경합 | `Session`의 끊김 상태 전이(`_disconnected` 플래그·`_finalDisconnectArgs`·subscriber 스냅샷)를 **모두 `_disconnectGate` 안에서** 수행한다. 늦은 구독은 락 안에서 재생 인자를 읽으므로 인자 미확정 창이 사라진다 | 동작 계약만 수정(공개 표면 불변) |
| R1 침묵 연결 | (a) `MessageQueueOptions.IdleTimeout`(기본 `null` → 옵트인, 바이트 수신이 전혀 없을 때도 카운트) 추가. (b) `TcpTransportOptions.KeepAlive` 기본값을 `Enabled=true, IdleTime=60s, Interval=15s, RetryCount=4`로 바꿔 죽은 피어를 OS가 회수 | 옵션 2개(추가 + 기본값 변경) |
| R5 송신 바이트 백프레셔 | `MessageQueueOptions.MaxPendingBytes`(기본 4MB) 추가 — 직렬화된 바이트 기준 상한. 초과 시 TCP·RUDP 모두 `SendAsync`가 `SendFailed`(아래)로 관측되고 세션은 `FlowControl`로 단절하지 않고 **해당 송신만 거부**한다(수신 큐에는 적용하지 않음) | 옵션 1개 |
| R6 폴링 스레드 역직렬화 | `MessagePipeline`이 수신 payload를 **풀 버퍼로 복사해 큐에 넣고**, 역직렬화는 세션 디스패치 워커에서 수행한다. 폴링 스레드는 복사만 한다(평문·DTLS 경로 공통) | 동작 변경(스레드 계약), 공개 표면 불변 |
| R20/R10 프레임 버퍼 | `MessageQueueOptions.InitialReceiveBufferSize`(기본 16KB) 추가, 프레임 소비 후 용량이 초기값×4를 넘고 미처리 바이트가 없으면 축소, `Dispose`는 대여 버퍼를 풀에 반환 | 옵션 1개 + 내부 정리 |
| R25/R11 관측성 | `MessagePipeline`에 `SendFailed` 이벤트와 카운터(`SentCount`, `SendFailedCount`, `DroppedCount`, `PendingBytes`) 추가. `TcpListener`/`IpcListener`/`RudpListener`에 `RejectedConnectionCount`, `AcceptedCount` 추가. 세션 단위 끊김 사유는 `Disconnected` 인자로 이미 전달된다 | 이벤트·프로퍼티(추가) |
| R30 read별 CTS | 리더당 `CancellationTokenSource` 1개를 재사용하고 `Stopwatch`로 만료를 판정한다 | 내부 |
| R31 SignalGate | `public` 유지 + 커스텀 전송 저자용 사용법 문서화 | 공개 API 삭제 금지 경계 우선(기존 호출 코드 컴파일 보장) |

### RUDP 계층 (R3·R4·R7·R8·R9·R13·R15~R18·R21)

| 항목 | 설계 | 공개 표면 |
| --- | --- | --- |
| R15 슬롯 누수 | `OnPeerDisconnected`에서 `_isServer && !_channels.ContainsKey(peer.Id)`이면 예약 슬롯을 반납한다(채널 경로와 배타적이라 이중 감소 없음) | 내부 |
| R17 핸드셰이크 스레드 | 핸드셰이크 Task를 `TaskCreationOptions.LongRunning`으로 실행하고 `SemaphoreSlim`으로 동시 수를 `MaxConcurrentHandshakes`(기본 `ProcessorCount*2`)로 제한한다 | 옵션 1개 |
| R16 pump 무음 종료 | 수신 pump의 `catch`에서 `_disposed==0`이면 `TransportDisconnected(Error)` 1회 + `Close()`로 fail-closed. `WaitDataAsync`도 try 안으로 | 내부 |
| R18 수신 큐 상한 | `RudpDtlsTransport`에 `MaxPendingRecords`(기본 256)·`MaxPendingBytes`(기본 1MB) 상한, 초과 시 fail-closed | `RudpTlsOptions` 옵션 2개 |
| R21 세션 수신 버퍼 | `ArrayPool<byte>.Shared` 대여로 교체(수신 버퍼=암호문이므로 clear 불필요) | 내부 |
| R27 송신 평문 잔류 | 송신 청크 버퍼 반납 시 `clearArray: true` | 내부 |
| R13 핸드셰이크 캐싱 | 서버 인스턴스당 `SecureRandom`과 내보낸 개인키를 1회 생성해 재사용 | 내부 |
| R3 평문 기본값 | `RudpListener.Start()`가 `Tls == null`이고 `ConnectionKey`가 공개 기본값이면 **기본 예외**(`InvalidOperationException`). `AllowInsecurePlaintextDefaults`(기본 `false`)로 옵트인 탈출 | 옵션 1개(기본 fail-closed) |
| R4 인증 전 자원 | `MaxConnections` 기본값 `1000`, `MaxConnectionsPerIp`(기본 `null`) 추가(연결 요청의 원격 주소로 집계, 해제 시 반납). 앱 인증 이후 레이트 제한·메시지 상한은 문서대로 앱 책임 | 옵션 2개 + 기본값 변경 |
| R7 재조립 상한 | `MaxFragmentsCount`를 `RudpTransportOptions`로 노출하고, 기본값은 프레임 예산(4MB)에서 유도한 ≈3503분할(≈4.2MB)로 둔다. DTLS 봉투 상한은 `RudpTlsOptions.MaxReassembledMessageLength`(기본 4MB)로 노출 | 옵션 2개 |
| R9 폴링 | 2026-11-10 설계안(이벤트 없으면 1ms→5ms→15ms)은 **폐기** — 15ms는 접속 0개 전용이라 접속 중 사다리로 쓸 수 없다. 실제 구현(2026-11-11, [[0007-rudp-three-way-split-and-polling]]): 이벤트 시 1ms · 접속 중 100사이클 연속 무이벤트 시 5ms 상한 · 무채널 15ms, 이벤트 발생 시 즉시 1ms 복귀 | 내부(동작) |
| R8 DTLS 동기 암호화 | 구조 변경 없이 **문서+가드**: `RudpTlsOptions.MaxMessageLength`로 대형 메시지를 상한(기본 4MB)하고, 대형 메시지 정책은 앱 책임으로 문서화 | 문서 + 기존 옵션 노출 |

### TCP·IPC 계층 (R12·R19·R22·R24·R26·R28)

| 항목 | 설계 | 공개 표면 |
| --- | --- | --- |
| R12 폐기 검사 | `TcpTlsOptions.CheckCertificateRevocation`(기본 `false` 유지, 주석으로 위험 명시) | 옵션 1개 |
| R28 TLS 하한 | `TcpTlsOptions.MinimumTlsVersion`(기본 `Tls12`) | 옵션 1개 |
| R19 IPC 보안 | `IpcListenerOptions`(신규): `CurrentUserOnly`(Windows 기본 `true`), `MaxInstances`(기본 1 → `PipeOptions.FirstPipeInstance`로 이름 선점), 앱 ACL 훅 없음. `IpcConnector`는 이름만 신뢰한다는 한계를 XML·가이드에 명시하고, **공유 비밀 인증은 앱 책임**으로 문서화 | 옵션 타입 신규 + 문서 |
| R26 IPC 타임아웃 | `IpcTransportOptions.ConnectTimeout` 기본값을 5초로 변경(현재 무한) | 기본값 변경 |
| R22 ctor 누수 | 세션 생성자에서 `handlerFactory`/`AttachPipeline` 실패 시 채널을 `Dispose`하고 rethrow | 동작 계약(문서) |
| R24 리스너 종료 | `TcpListener`가 수용 세션을 추적해 `Stop()`/`Dispose()`에서 함께 정리(RUDP와 대칭). 종료 시 세션에 `Disconnected(Local)` 발행 | 동작 변경(문서) |

### `[수용]` 후보 (코드 수정 대신 근거·가이드)

- **R4의 "인증 전 역직렬화"** — 앱 인증 경계는 라이브러리에 없다. 라이브러리는 상한(`MaxConnections`, `MaxConnectionsPerIp`, `MaxConcurrentHandshakes`, `MaxFrameLength`)을 제공하고, 인증 전 허용 메시지 제한·레이트 제한은 앱 책임으로 `Security` 가이드에 구체 예시와 함께 명시한다.
- **R8 대형 메시지 동기 암호화** — DTLS 레코드 청킹 비용은 BC 구현 제약이다. 상한 노출은 하지 못했고(`구현 편차` 3) "대형 메시지는 앱이 분할" 가이드로 수용한다.

## Consequences

- 기본값이 바뀌는 항목: `TcpTransportOptions.KeepAlive`(활성), `TcpTransportOptions.MaxConnections`(1000), `TcpTlsOptions.MinimumTlsVersion`(TLS 1.2), `IpcTransportOptions.ConnectTimeout`(5초), `RudpTransportOptions.MaxConnections`(1000), `RudpListener` 평문 기본 키 사용 시 예외. 모두 Changelog·README·스킬에 명시한다.
- 새 옵션이 늘어나지만 각 옵션은 위험 하나의 봉쇄 수단이며 기본값이 안전한 쪽이다.
- `[수용]` 항목은 코드로 봉쇄되지 않으므로 `Security` 가이드에서 앱 의무로 명시한다: 인증 게이트, 레이트 제한, 대형 메시지 분할, IPC 공유 비밀.

## 구현 편차

이 ADR의 설계와 실제 구현이 갈린 부분 — 구현이 옳은 이유를 같이 남긴다.

1. **IPC 이름 선점(anti-squat) 불가** — R19는 `MaxInstances=1` + `PipeOptions.FirstPipeInstance`로 이름을 원자적으로 선점하는 계획이었지만, **`FirstPipeInstance`가 netstandard2.1에 없다**. 대신 (a) `IpcListenerOptions.CurrentUserOnly = true`(Windows, 같은 계정만 접속) + (b) 앱 핸드셰이크(공유 비밀·피어 계정 확인)로 이름 선점·스푸핑 위험을 메운다. `MaxInstances` 기본은 **무제한(`-1`)** — 1로 두면 다중 클라이언트 IPC 서버가 직렬화되어 옵트인이 아닌 제약이 된다.
2. **R13(핸드셰이크 `SecureRandom` 캐싱) 이연** — 설계는 서버 인스턴스당 1회 생성·재사용이었지만, **BouncyCastle이 `SecureRandom`의 스레드 안전성을 문서로 보장하지 않고** 인스턴스가 핸드셰이크 종료 후에도 TLS crypto 객체 안에서 살아남아 동시 접근이 생길 수 있다. 안전한 공유는 전송 계층 차원의 대여·반납 훅을 전제로 하므로 이 배치에서는 보류하고 **잔여**로 둔다(이유는 코드에 기록).
3. **DTLS 봉투 상한** — 설계의 `RudpTlsOptions.MaxMessageLength` 이름 대신 `MaxReassembledMessageLength`(기본 4MB, 최대 64MB)로 공개했고 `RudpTlsChannel`이 이를 강제한다(초과 시 fail-closed). `MessageQueueOptions.MaxFrameLength`를 올릴 때는 이 값과 `MaxFragmentsCount`를 함께 올려야 한다.
4. **R5의 바이트 상한 미구현 → 2026-11-29 구현 완료** — 설계는 `MessageQueueOptions.MaxPendingBytes`(직렬화 바이트 상한)였으나 이 배치 당시에는 **피어별 신뢰 큐 패킷 수**(`MaxPendingReliablePackets` = 2048)와 `SendFailed` 관측으로만 봉쇄했고, LiteNetLib이 바이트를 노출하지 않는 것이 직접 이유였다. 이후 **파이프라인 공통 송신 바이트 예산**으로 구현했다(라운드 2, `COM-BUDGET-001`): 기본 `null`(무제한, 동작 불변), 예산 초과 송신은 `SendRejectedException`으로 격리되고 인터락 회계로 잔량이 음수가 되지 않는다. RUDP는 여전히 LiteNetLib이 와이어 바이트를 노출하지 않으므로 **파이프라인 계상만** 하며, 이 한계는 [[../03-Reference/Observability|Observability]]·`Configuration`에 명시했다. `MaxPendingReliablePackets`는 그대로 유지된다(둘은 다른 계층의 상한).

## 관련

- [[../01-Overview/Commercial-Risk-Scan|Commercial-Risk-Scan]]
- [[../04-Guides/Security|Security]]
- [[0013-ipc-stream-named-pipe|ADR 0013]] · [[0009-rudp-tls-dtls|ADR 0009]] · [[0008-tcp-tls-sslstream|ADR 0008]]
