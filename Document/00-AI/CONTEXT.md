---
project: DS_Communication
type: context
status: draft
tags: [ai, entry]
updated: 2026-12-01
---

# CONTEXT — DS_Communication

> **AI: 이 vault를 다룰 때 먼저 이 파일을 읽는다.**

## 한 줄 요약

연결형 통신 전송 계층 재작성. Connector는 Channel만 열고 **앱이 Session 생성**. Converter는 **IBufferWriter / Span**. 끊김은 **Session `Disconnected(DisconnectReason)`만**. **재접속 정책·루프는 라이브러리**(`Communication.Shared.Reconnect`의 `ReconnectPolicy`/`ReconnectingConnector<T>`, 2026-11-29 — 세션 재수립·앱 상태 재전송은 여전히 앱). **하트비트는 앱**. TCP keep-alive는 **기본 활성**(60s/15s/4회, 관리 `SocketOptionName`으로 적용). 스택: TCP → RUDP(LiteNetLib) → IPC.Stream(Named Pipe + UDS) → TCP_IOCP. 순서: [[../02-Architecture/Implementation-Roadmap|Implementation-Roadmap]]. 로드맵 1~5단계 완료 — Shared·TCP·RUDP·IPC.Stream 구현, 테스트 433 통과(2026-12-01), Sandbox/Chat.TCP·Chat.RUDP·Chat.IPC 검증. 끊김 예외 계약: `DisconnectedEventArgs.Exception`은 `Error`·TCP 경로 `Timeout`·**모든 경로의 `FlowControl`**(파이프라인 수신 상한 + 전송 기원 DTLS 수신 큐 상한 — 상한 값·초과 레코드 크기를 담은 `InvalidOperationException`)·`RateLimit`(`ReceiveLimitPolicy.Disconnect`에서 `InvalidOperationException`)에 비null이고, 전송 기원 단절도 사유와 함께 예외를 래치해 경쟁해도 계약이 같다(2026-11-30). TCP는 **옵션 TLS(SslStream)** 지원(`TcpTransportOptions.Tls`, 핸드셰이크 상한 15초 — [[../05-Decisions/0008-tcp-tls-sslstream|ADR 0008]]), 3.0.0+로 **상호 TLS(`RequireClientCertificate`)·런타임 인증서 회전(`TcpListener.RotateCertificate`, 신규 연결부터 적용)·만료 임박 훅** 추가([[../05-Decisions/0015-uds-transport-and-mtls-rotation|ADR 0015]]), RUDP는 **옵션 TLS(DTLS 1.2, BouncyCastle)** 지원(`RudpTransportOptions.Tls` 2.5.0+ — 연결 후 핸드셰이크 선행, 클라 검증 핀닝 권장·`TargetHost` 이름일치는 옵트인 필요(2.7.0+ 기본 거부·만료검사 강제), 미설정 기본 거부, 메시지 경계는 내부 봉투+청킹 보존 — [[../05-Decisions/0009-rudp-tls-dtls|ADR 0009]]) + **옵션 무결성 검사**(`Crc32cEnabled` — 손상·위조 패킷 프로토콜 처리 전 폐기). 송신 직렬화 실패는 항목 격리(끊김 아님). **관측성은 `Meter("Communication")`/`ActivitySource`**(`Communication.Shared.Observability`, 2026-11-29 — [[../03-Reference/Observability|Observability]]), 송신 큐는 **`MessageQueueOptions.MaxPendingBytes`** 바이트 예산 지원(기본 null = 무제한, 초과 송신은 `SendRejectedException`으로 격리). **3.1.0(2026-11-30, [[../05-Decisions/0016-qos-and-payload-compression|ADR 0016]])** QoS — `SendOptions.Priority`/`Category` + `MessageQueueOptions.PriorityLevels`(기본 1 = 단일 FIFO)/`PriorityAntiStarvationBurst`/`CategoryByteBudgets`(수준 간 라운드로빈·범주별 바이트 예산) — 와 **옵트인 페이로드 압축**(`CompressionEnabled` 기본 false, Brotli `Fastest`, 임계 512B, 길이 접두사 최상위 비트 플래그, 기본 off에서 프레임 바이트 불변, 해제 폭탄은 `decompression_bomb` + Error 단절, `IMessageChannel`(RUDP) 경로는 옵션 켜면 생성 거부, 해제 상한 옵션은 `MaxDecompressedFrameBytes`). **3.2.0/3.3.0(2026-11-30, [[../05-Decisions/0017-streaming-channel|ADR 0017]]·[[../05-Decisions/0018-rate-limit-and-circuit-breaker|ADR 0018]])** 스트리밍은 **옵트인**(`MessageQueueOptions.Streams` — `OpenStreamAsync`/`IStreamHandle`/`StreamOpened`, 프레임 최상위 비트로 스트림 표시, 수신 창 기반 흐름 제어, `StreamOptions`가 창·`MaxStreamBytes`·`MaxTotalBytes`·`MaxRouteLength`·`AllowedRoutes`·`MaxConcurrentStreams` 상한이며 위반은 `StreamAbortedException`+`StreamAbortReason` 리셋, **바이트 스트림 채널 전용** — `IMessageChannel`(RUDP)은 생성 거부, 기본 null이면 프레임 바이트 불변), 수신 레이트 리밋(**옵트인** `MessageQueueOptions.ReceiveRateLimit` — `ReceiveRateLimitOptions`가 초당 메시지·바이트·버스트와 `ReceiveLimitPolicy`(기본 Drop)), 재접속 **서킷 브레이커**(**옵트인** `ReconnectPolicy.CircuitBreaker` — `CircuitBreakerPolicy` 임계·쿨다운, 열린 동안 `ReconnectPhase.CircuitOpen`과 `Reason`이 쿨다운을 연 실패 사유), 무음 연결 회수(`MessageQueueOptions.IdleTimeout`, 기본 null/opt-in → `DisconnectReason.Timeout`). RUDP는 TCP처럼 **Shared/Server/Client 3분할**, LiteNetLib 2.1.4를 **RUDP.Shared에만** 참조해 타입을 공개면에서 은닉, **호스트당 전용 폴링 스레드 1개**(접속 수와 무관) + 세션별 디스패치 큐, 메시지별 `RudpSendOptions`/`RudpDeliveryMethod` — [[../05-Decisions/0007-rudp-three-way-split-and-polling|ADR 0007]]. TCP_IOCP는 니즈 확인 전까지 **보류**(2026-09-08). **3.4.0(2026-12-01, 감사 수정 6건)** — Unix keep-alive 조정값이 실제로 적용되도록 관리 `SocketOptionName`(TcpKeepAliveTime/Interval/RetryCount) 전환, 압축 프레임을 **해제 후 크기**로 수신 레이트 리밋 청구(+해제 예산을 남은 바이트 토큰으로 상한), Windows UDS는 **opt-in 필수**(`UdsListenerOptions.AllowAnyLocalUser`, 없으면 `Start`가 `PlatformNotSupportedException` — 경계는 부모 디렉터리 ACL, [[../05-Decisions/0019-windows-uds-local-user-boundary|ADR 0019]]), `Disconnected` 구독자 예외 격리 + teardown `finally` 보장, `SendOptions.Priority`/`Category` **`init` 전용**(공용 `RudpSendOptions` 인스턴스 오염 방지). **3.4.1(2026-12-01, 최종2 감사 2건)** — `RudpListener.Start`가 서버 인증서를 **실제로 검증**(null·개인 키 없음·만료 → `InvalidOperationException`, 소켓 생성 전이라 포트 미점유·재기동 가능), Unix IPC 이름 잠금은 디렉터리 0700·파일 0600(적용 실패 시 기동 거부 — 가용성 장치이지 인증 아님). **3.4.3(2026-12-01)** — 주소별 **연결 시도** 레이트 상한(`RudpTransportOptions.ConnectionAttemptsPerSecond`, 기본 null = 무제한, 버스트 `ceil(rate)`, 추적 주소 4096 상한 + 공유 오버플로 버킷, 슬롯 예약 **전** 거절, 사유 `rate_limited_per_ip`, [[../05-Decisions/0020-connection-attempt-rate-limit|ADR 0020]]). **3.4.4(2026-12-01, 최종5 감사 1건)** — 표가 포화된 상태의 유휴 제거가 요청 경로에서 표 전체를 순회해 방어가 CPU 증폭기가 되던 문제: 시도당 검사 예산 8개 + 포화 시도 256회마다 전체 회수 1회로 요청 경로 비용을 표 크기와 분리. **3.4.2(2026-12-01, 최종3 감사 3건)** — TLS 리스너가 `Stop()` 경합으로 인증서를 읽지 못한 accept를 **평문으로 넘기지 않고 닫는다**, `MessageQueueOptions.FrameTimeout`/`IdleTimeout`은 상한 `MaxTimeoutLimit`(≈49.7일)을 넘으면 설정 시 거부한다(이전에는 수신 루프의 `CancelAfter` 예외로 전 연결 단절), 수신 레이트 리밋의 바이트 예산은 `int.MaxValue`로 포화한다(압축 해제 한도가 음수로 돌아 압축 프레임을 전량 버리던 경로 차단).

## 저장소

- GitHub: <https://github.com/BIGSUNGG/DS_Communication>
- 문서 vault 루트: `Document/` (이 폴더가 Obsidian Vault)
- 아카이브: `Legacy/` (이전 TCP/TCP_IOCP/RUDP 스택·구 vault)

## 읽을 순서

1. [[../00-AI/CONTEXT|CONTEXT]] (지금)
2. [[../00-AI/GLOSSARY|GLOSSARY]]
3. [[../01-Overview/Scope|Scope]]
4. [[../02-Architecture/Overview|Overview]] (Architecture)
5. [[../02-Architecture/Code-Structure|Code-Structure]]
6. [[../02-Architecture/Data-Flow|Data-Flow]]
7. [[../02-Architecture/Components|Components]] — 요약; 상세 [[../02-Architecture/Session|Session]], [[../02-Architecture/Pipeline|Pipeline]], [[../02-Architecture/Channel|Channel]], [[../02-Architecture/Handler|Handler]]
8. [[../03-Reference/Public-API|Public-API]] · [[../04-Guides/Getting-Started|Getting-Started]] · [[../02-Architecture/Implementation-Roadmap|Implementation-Roadmap]]
9. [[../03-Reference/Packages|Packages]]
10. [[../04-Guides/Security|Security & Production Checklist]] — 컨버터 안전 제약·프로덕션 하드닝 현황 · [[../04-Guides/Troubleshooting|Troubleshooting]] — 끊김 사유 6종 → 원인 → 확인 절차
11. ADR — [[../05-Decisions/0001-transport-channel-abstraction|0001-transport-channel-abstraction]], [[../05-Decisions/0002-tcp-backend-selection|0002-tcp-backend-selection]], [[../05-Decisions/0003-connection-lifecycle-options|0003-connection-lifecycle-options]], [[../05-Decisions/0004-send-options-and-handler-api|0004-send-options-and-handler-api]], [[../05-Decisions/0005-rudp-litenetlib-interim|0005-rudp-litenetlib-interim]], [[../05-Decisions/0006-session-ownership-and-converter|0006-session-ownership-and-converter]], [[../05-Decisions/0007-rudp-three-way-split-and-polling|0007-rudp-three-way-split-and-polling]], [[../05-Decisions/0008-tcp-tls-sslstream|0008-tcp-tls-sslstream]], [[../05-Decisions/0009-rudp-tls-dtls|0009-rudp-tls-dtls]], [[../05-Decisions/0013-ipc-stream-named-pipe|0013-ipc-stream-named-pipe]], [[../05-Decisions/0014-commercial-hardening-batch|0014-commercial-hardening-batch]], [[../05-Decisions/0015-uds-transport-and-mtls-rotation|0015-uds-transport-and-mtls-rotation]], [[../05-Decisions/0016-qos-and-payload-compression|0016-qos-and-payload-compression]], [[../05-Decisions/0017-streaming-channel|0017-streaming-channel]], [[../05-Decisions/0018-rate-limit-and-circuit-breaker|0018-rate-limit-and-circuit-breaker]], [[../05-Decisions/0019-windows-uds-local-user-boundary|0019-windows-uds-local-user-boundary]], [[../05-Decisions/0020-connection-attempt-rate-limit|0020-connection-attempt-rate-limit]]
12. [[../00-AI/CONVENTIONS|CONVENTIONS]]

## 목표 패키지 요약

| 패키지 | 설명 |
| -------- | ------ |
| `Communication.Shared` | Session·Channel·Framing·Pipeline·`SendOptions`·`DisconnectReason` (3.3.0 배포) |
| `Communication.Network.TCP.Shared` | TcpSession·StreamByteChannel·TcpTransportOptions (3.3.0 배포) |
| `Communication.Network.TCP.Server` | TcpListener 수락 루프 (3.3.0 배포) |
| `Communication.Network.TCP.Client` | TcpConnector 연결 (3.3.0 배포) |
| `Communication.Network.TCP_IOCP` | SocketAsyncEventArgs 기반 Connector·Listener·Session |
| `Communication.Network.RUDP.Shared` | RudpSession·RudpMessageChannel·RudpSendOptions/RudpDeliveryMethod·RudpTransportOptions·내부 RudpNetHost (LiteNetLib 2.1.4) |
| `Communication.Network.RUDP.Server` | RudpListener 수락 (호스트당 폴링 스레드 1개) |
| `Communication.Network.RUDP.Client` | RudpConnector 연결 |
| `Communication.IPC.Stream` | IpcConnector·IpcListener·IpcSession·NamedPipeByteChannel — Named Pipe(System.IO.Pipes), Windows 다중 인스턴스·Unix 단일 인스턴스 ([ADR 0013](../05-Decisions/0013-ipc-stream-named-pipe.md)). 3.0.0+: `UdsConnector`·`UdsListener`·`UdsSocketByteChannel`·`UdsListenerOptions`·`UdsPeerCredentials` — Unix domain socket(경로 기반, Linux·macOS·Windows AF_UNIX; 0600·피어 UID는 Unix 전용, Windows는 피어 UID 옵션 설정 시 fail-closed 거부) ([ADR 0015](../05-Decisions/0015-uds-transport-and-mtls-rotation.md)) |
| `Communication.IPC.SharedMemory` | `ISharedMemoryChannel` 어댑터 (후속) |

상세: [[../03-Reference/Packages|Packages]], [[../02-Architecture/Overview|Overview]], [[../02-Architecture/Code-Structure|Code-Structure]]

## 형제 프로젝트

- DS_Communication — 네트워크·IPC 전송
- DS_MessageProtocol — 메시지 직렬화
- DS_RPC — 분산 RPC (위 둘에 의존)

의존 방향: **DS_RPC → DS_MessageProtocol, DS_Communication**

## 관련 노트

- 사람용 시작: [[../01-Overview/Home|Home]]
- 5개 영역 전수 스캔 감사(2026-09-09): [[../01-Overview/Audit-Full-Scan|Audit-Full-Scan]]
- 상용 서버 라이브러리 투입 검토(2026-09-09): [[../01-Overview/Production-Readiness-Review|Production-Readiness-Review]]
- 상용화 리스크 재스캔(2026-09-13): [[../01-Overview/Commercial-Risk-Scan|Commercial-Risk-Scan]]
- 상위(DS_RPC) 활용 제안: [[../01-Overview/Proposals-Upstream|Proposals-Upstream]]
- 기능 스펙(이어받을 레거시 기능): [[../01-Overview/Feature-Spec|Feature-Spec]]
- 사용 예시: [[../04-Guides/Getting-Started|Getting-Started]]
- 범위: [[../01-Overview/Scope|Scope]]
- 규칙: [[../00-AI/CONVENTIONS|CONVENTIONS]]
