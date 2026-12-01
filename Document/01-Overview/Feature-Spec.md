---
project: DS_Communication
type: overview
status: draft
tags: [overview, feature-spec]
updated: 2026-11-30
---

# Feature Spec — 레거시에서 이어받을 기능 명세

레거시 스택(`Legacy/`)이 지원하는 기능 중 새 구현으로 이어받을 항목의 스펙이다.
구현 완료 판단은 이 문서를 기준으로 한다. 범위 경계는 [Scope](../01-Overview/Scope.md), API 형태는 [Public-API](../03-Reference/Public-API.md), 순서는 [Implementation-Roadmap](../02-Architecture/Implementation-Roadmap.md).

레거시 기준 자료: `Legacy/Document/03-Reference/Public-API.md`, `Configuration.md`, `06-Troubleshooting/Known-Issues.md`.

## F1. 연결·수락

| ID | 기능 | 스펙 |
| ---- | ------ | ------ |
| F1-1 | TCP 연결 | `TCPConnector`로 host/port 연결. Connector는 **Channel만 열고** Session 생성은 앱 책임 (ADR 0006, [0006-session-ownership-and-converter](../05-Decisions/0006-session-ownership-and-converter.md)) |
| F1-2 | TCP 수락 | `TCPListener`가 Accept → `IByteChannel` 전달(`Accepted`). 세션 생성은 앱 |
| F1-3 | TCP_IOCP 연결·수락 | SocketAsyncEventArgs 기반 Connect/Accept. 동작은 F1-1·F1-2와 동일 |
| F1-4 | RUDP 연결 | `RudpConnector`가 LiteNetLib 연결 + 전용 폴링 루프. **연결 키** 불일치 시 서버가 `AcceptIfKey`로 거부. 실패(거부·호스트 해석 불가·재시도 소진)는 `false` |
| F1-5 | RUDP 수락 | `RudpListener`가 peer 수락 → `Accepted(IMessageChannel)`; 수신은 호스트의 peer 등록부가 채널로 분배 (F4-3) |
| F1-6 | 연결 취소 | `ConnectAsync`의 `CancellationToken` 지원 |

## F2. 세션 수명·송신

| ID | 기능 | 스펙 |
| ---- | ------ | ------ |
| F2-1 | 큐잉 송신 | `SendAsync(message, SendOptions?)` — fire-and-forget 큐잉 |
| F2-2 | 완료 대기 송신 | `SendAndFlushAsync` — 큐잉 후 **wire 기록까지** await |
| F2-3 | 끊김 통지 | `Disconnected(DisconnectedEventArgs)` 1회 — **늦은 구독자(이미 끊긴 후 구독)에게도 구독 즉시 1회 재생**(2.4.0+, 구독당 1회). `Reason = Local / Remote / Error / Timeout / FlowControl / RateLimit`(`RateLimit`은 `ReceiveLimitPolicy.Disconnect`일 때만 — 기본 정책은 드롭). Error는 원인 예외, TCP 경로 Timeout(`TimeoutException`)·FlowControl(`InvalidOperationException`)·RateLimit(`InvalidOperationException`)도 예외 포함 — **전송 기원 FlowControl(RUDP DTLS 수신 큐 상한 초과)도 같은 규칙**: 상한 값과 초과 레코드 크기를 담은 예외가 사유와 함께 래치되어 어느 생산자가 먼저 래치하든 동일 계약 (ADR 0003, [0003-connection-lifecycle-options](../05-Decisions/0003-connection-lifecycle-options.md)) |
| F2-4 | 연결 상태 | `IsConnected()` = 로컬 끊김 플래그 AND transport 상태 |
| F2-5 | 명시 끊김 | `Disconnect()` — 로컬 주도, `Reason=Local` 통지 |
| F2-6 | 리소스 정리·끊김 후 송신 | Session/파이프라인 Dispose; 끊김·Dispose 후 송신은 **예외로 완료된 Task** 반환 (동기 throw 아님) |

재접속·하트비트 이벤트는 없다 — 앱이 `Disconnected` 후 Connect + 새 Session ([Scope](../01-Overview/Scope.md)).

## F3. 메시지 파이프라인

| ID | 기능 | 스펙 |
| ---- | ------ | ------ |
| F3-1 | Converter | `Serialize(object, IBufferWriter<byte>)` / `Deserialize(ReadOnlySpan<byte>)` — 송신 힙 할당 제거 (레거시 `byte[]` 계약 폐기) |
| F3-2 | TCP 프레이밍 | length-prefix(4B LE) + payload 단일 write; 송신 coalesce 배치; 직렬화·프레임 검증 실패는 **해당 항목만 격리**(플러시 예외 완료)하고 송신 계속 — 끊김으로 격상 안 함 |
| F3-3 | 백프레셔 | 송신/Handler 큐 상한(`MaxPendingMessages`, 기본 `10_000`); 상한 도달 시 **공간 날 때까지 비동기 대기**. 메시지 채널(`IMessageChannel`) 수신은 **슬롯 대기(메시지 보유)까지 상한에 포함**해 강제하고, 초과 시 `DisconnectReason.FlowControl`로 **실패 폐쇄 단절** — 무제한 누적 없음 (바이트 채널은 수신 루프가 추가 읽기를 멈추는 백프레셔 유지). **한계**: 상한은 큐 점유만 재고 `SendAsync` 슬롯 대기자 수는 재지 않으므로(대기자도 메시지 보유, 대기 타임아웃 없음) 생산자 동시성은 앱 책임이다. 끊김 시 버려지는 것은 슬롯을 얻지 못한 그 메시지 하나뿐이고(`DroppedCount` 계수, 재전송 없음) — 이미 큐에 들어간 메시지는 종료 드레인에서 핸들러로 계속 전달된다 |
| F3-4 | 핸들러 디스패치 | 타입→핸들러 등록 디스패치; 정확 타입 미등록 시 **등록된 베이스 타입(상속·인터페이스) 중 가장 구체적인 것으로 폴백**, 맞는 핸들러가 전혀 없을 때만 **skip**(예외 아님); 핸들러 `Action` 예외는 **Trace 후 수신 루프 계속** |
| F3-5 | 디스패치 모드 | 내부 큐 / `InlineDispatch`(수신 경로 동기 디스패치) 선택 — 기본 **내부 큐**. **메시지 단위 채널(`IMessageChannel`) 경로는 `InlineDispatch`를 무시하고 항상 큐 강제**(수신 콜백이 세션 간 공유 폴링 스레드 — 느린 핸들러로 인한 타세션 차단 방지) |
| F3-6 | 수신 버퍼 | 수신 버퍼 풀 렌탈/반환(ArrayPool 등) |
| F3-7 | 웨이크업 | 연속 신호에도 안전 단일 시그널 게이트(레거시 `SignalGate` 역할) |
| F3-8 | 정리 순서 | Dispose 시 Cancel → 신호; 루프는 자체 스레드에서 Dispose가 호출될 수 있어 조인 없이 취소·채널 닫기로 탈출 보장 (레거시 '대기'는 앱 스레드 Dispose 전용이었음) |
| F3-9 | 수신 프레임 마감 | `FrameTimeout`(기본 `30초`, `null`/`0` 비활성화): 프레임 첫 바이트 도착 시 시작, 마감 내 미완성 시 `DisconnectReason.Timeout` 단절 — 슬로로리스(부분 프레임 끌어안기) 방어. 완전 유휴 연결은 대상 아님(하트비트는 앱 책임) |
| F3-10 | 프레임 길이 상한 | `MaxFrameLength`(기본 `4MB`, 절대 상한 `64MB`) — **바이트 경로**: 프레이머가 초과 프레임 거부(단절), 송신은 해당 항목만 격리. **메시지 경로(RUDP)**: 송신은 보내기 전 항목 격리, 수신은 역직렬화 전 거부(단절) — 양 경로 동일 계약 |

## F4. 전송별 기능

| ID | 기능 | 스펙 |
| ---- | -------------- | ------------------------------------------------------------------------------------------------------------------------------------ |
| F4-1 | TCP keep-alive | `SocketKeepAliveOptions { Enabled, IdleTime, Interval, RetryCount }` — 기본 활성(60s/15s/4), `null`이면 미적용 ([Configuration](../03-Reference/Configuration.md)) |
| F4-2 | RUDP 신뢰성 선택 | 메시지별 전송 방식 선택 — `RudpSendOptions`(불변) + `RudpDeliveryMethod` 5값(레거시 `MessageSendContext`/`ReliableType` 대응). 기본 `ReliableOrdered`, 전송 방식별 공용 인스턴스로 송신 할당 0 ([Public-API](../03-Reference/Public-API.md)) |
| F4-3 | RUDP 수신 분배 | peer → 채널 등록부(`RudpNetHost`)가 `MessageReceived`로 분배(레거시 `RUDPNetworkReceiveDispatcher` 역할) |
| F4-4 | RUDP poll | 호스트당 **전용 폴링 스레드 1개**, 간격: 이벤트 있으면 1ms · 접속 중 100사이클(≈100ms) 연속 조용하면 5ms(상한) · 무접속 15ms(옵션 아님). 스레드 수는 접속 수와 무관 — [0007-rudp-three-way-split-and-polling](../05-Decisions/0007-rudp-three-way-split-and-polling.md) |
| F4-5 | RUDP MTU 가드 | 분할 불가 방식(`Sequenced`·`ReliableSequenced`·`Unreliable`)으로 MTU 초과 payload 송신 시 `ArgumentException` — 조용한 유실 대신 즉시 실패 (**신규**, 레거시 없음) |
| F4-6 | 연결 시도 상한 | 침묵 호스트(반개방 경로·블랙홀)에 대한 연결 실패를 선언된 시간 안에 확정 — **TCP**: `TcpTransportOptions.ConnectTimeout`(기본 `null`=OS SYN 재시도 ≈21초), **RUDP**: `RudpTransportOptions.ConnectTimeout`(기본 `null`=LiteNetLib 재전송 ≈5초), **IPC**: `IpcTransportOptions.ConnectTimeout`(기본 `null`=무한 대기 — 서버 부재 시 블록되므로 명시 권장). 초과 시 `false`, 사용자 취소(`OperationCanceledException`)와는 독립 (**신규**) |
| F4-7 | TCP TLS (SslStream) | `TcpTransportOptions.Tls`(2.1.0+) — 서버는 `ServerCertificate` 설정 시 수락 연결마다 **핸드셰이크 선행 완료**(실패·`HandshakeTimeout` 기본 15초 초과는 폐기 후 수락 계속, 상한 슬롯 회수), 클라이언트는 옵션 설정 시 핸드셰이크 후 채널(실패=`false`). 기본 `null`=평문. TLS 1.3: 클라이언트 검증 거부 후에도 서버 `Accepted` 발생 가능 (ADR [0008-tcp-tls-sslstream](../05-Decisions/0008-tcp-tls-sslstream.md)) (**신규**) |
| F4-8 | RUDP 패킷 무결성 | `RudpTransportOptions.Crc32cEnabled`(2.2.0+, 기본 `false`, **양단 같은 설정 필요**) — 체크섬 위반 패킷(손상·위조)을 **프로토콜 처리 전 폐기**(위조 접속 요청은 슬롯 예약 없음). 검출 전용 — 기밀성·인증 없음 (**신규**) |
| F4-9 | 기본 키 시작 경고 | `RudpListener.Start`가 공개 상수 기본 `ConnectionKey`로 시작되면 Trace 경고(키 값 미노출) — 공개망 교체 유도 (2.3.0+) (**신규**) |
| F4-10 | RUDP TLS (DTLS 1.2) | `RudpTransportOptions.Tls`(`RudpTlsOptions`, 2.5.0+, 기본 `null`=평문, **양단 같은 설정 필요**) — 연결 확립 후 신뢰 채널 위 핸드셰이크 선험 완료(상한 15초, 실패·초과 폐지+슬롯 회수). 서버는 `ServerCertificate`(개인 키 포함) 설정 시, 클라는 옵션 자체 설정 시 TLS. 클라 검증은 핀닝 권장/`TargetHost` 옵트인 필요(2.7.0+ `AllowNameOnlyCertificateMatch`, 만료검사 강제·미설정 기본 거부). 메시지 경계는 내부 봉투+청킹로 보존(16,381B 초과 `ReliableOrdered`만, 64MB 상한). BC 타입 공개면 비노출 ([ADR 0009](../05-Decisions/0009-rudp-tls-dtls.md)) (**신규**) |
| F4-11 | UDS IPC 전송 | **신규(2026-11-29, 3.0.0)** — `UdsConnector`·`UdsListener`·`UdsSocketByteChannel`·`UdsListenerOptions`·`UdsPeerCredentials`(`Communication.IPC.Stream`, 경로 기반 — Linux/macOS/Windows AF_UNIX). Named Pipe와 같은 `IByteChannel`→세션·파이프라인 계약·같은 `IpcTransportOptions`·`transport=ipc` 계측. fail-closed: 소켓 `chmod` 0600 기본(실패 시 기동 중단, Windows는 퍼미션 비트가 없어 무시), 기존 경로 자동 삭제 금지(`Start` 예외), NUL·제어문자·길이 상한 거부, `RequiredPeerUserId`로 피어 UID 확인(`SO_PEERCRED`/`getpeereid`; Windows는 UID가 없어 옵션 설정 시 `Start`가 `PlatformNotSupportedException`으로 거부). Windows도 경로·전송은 지원하며, 피어 인증은 앱 핸드셰이크나 Named Pipe same-user ACL로 한다 ([ADR 0015](../05-Decisions/0015-uds-transport-and-mtls-rotation.md)) |
| F4-12 | TCP 상호 TLS·인증서 회전 | **신규(2026-11-29, 3.0.0, 전부 옵트인)** — `TcpTlsOptions.RequireClientCertificate`(서버, 기본 `false`=기존 동작)·`ClientCertificates`(클라 제시)·`ClientCertificateValidation`(서버 검증 콜백, 없으면 OS 정책), `TcpListener.RotateCertificate(X509Certificate)`(정책: **신규 연결부터 적용, 기존 연결 유지** — `SslStream`은 핸드셰이크 인증서 유지), `CertificateExpiryWarningWindow`+`CertificateExpiringSoon`(만료 임박 훅, 기본 꺼짐, 지문만 — 주체 미노출, 훅 예외는 핸드셰이크 미실패). 서버는 `RequireClientCertificate`에서 **피어 인증서 때문에** 실패한 핸드셰이크 — 콜백 거부·인증서 부재·콜백 없는 OS 기본 검증 거부 — 를 플랫폼(Schannel/OpenSSL)과 무관하게 `reason=client_certificate`로 계상하고(로그에는 지문·`SslPolicyErrors`만), 클라이언트의 `server_certificate`는 `RemoteCertificateValidation` 콜백이 결정한 경우에만 붙이며 그 외 기본 검증 거부·기타 TLS 실패는 `tls_handshake`(시간 초과는 `timeout`)다. RUDP DTLS는 범위 밖([ADR 0009](../05-Decisions/0009-rudp-tls-dtls.md)) ([ADR 0015](../05-Decisions/0015-uds-transport-and-mtls-rotation.md)) |

## F5. 플랫폼·패키지

| ID | 기능 | 스펙 |
| ---- | -------- | ---------------------------------------------------------------------------------------------------------- |
| F5-1 | 대상 프레임워크 | `netstandard2.1` (Unity 호환), nullable·XML 문서 |
| F5-2 | 패키지 구성 | TCP·RUDP는 **Shared/Server/Client 3분할**(서버·클라이언트 독립 설치), TCP_IOCP·IPC는 1 패키지. 초기 「전송당 1 패키지」 규칙은 폐기 |
| F5-3 | 채널 추상 | `IByteChannel`로 전송 추상; 세션·파이프라인은 전송 비의존 (ADR 0001, [0001-transport-channel-abstraction](../05-Decisions/0001-transport-channel-abstraction.md)) |

## F6. 검증

| ID   | 기준        | 스펙                                        |
| ---- | --------- | ----------------------------------------- |
| F6-1 | Shared 단위 | 프레이밍·큐 백프레셔·끊김 플래그 등 순수 로직 테스트            |
| F6-2 | 전송 통합     | 스택별 loopback 연결·송수신·끊김 테스트(전송 완료 시점마다 추가) |
| F6-3 | Sandbox   | 스택별 채팅 샘플로 연결·메시지·끊김 수동 확인                |

순서·완료 조건 상세: [Implementation-Roadmap](../02-Architecture/Implementation-Roadmap.md).

## 이어받지 않음 (레거시와 차이)

| 레거시 | 새 프로젝트 | 근거 |
| -------- | ------------- | ------ |
| `byte[] Serialize(object)` | `IBufferWriter`/`Span` | Known-Issues §3.1 · ADR 0006 |
| 레거시 네임스페이스 별칭(`RUDP.Client` 등 프로젝트별) | 3분할은 유지하되 **네임스페이스는 스택당 하나**(`Communication.Network.RUDP`) + `InternalsVisibleTo` | [CONVENTIONS](../00-AI/CONVENTIONS.md) · [0007-rudp-three-way-split-and-polling](../05-Decisions/0007-rudp-three-way-split-and-polling.md) |
| 라이브러리 재접속·하트비트 | 없음 — 앱 책임 | ADR 0003 · [Scope](../01-Overview/Scope.md) |
| 생성자 노출 `pollIntervalMs` | 옵션 아님 — 전용 폴링 스레드(이벤트 시 1ms·장기 무이벤트 5ms 상한·무접속 15ms) | [Configuration](../03-Reference/Configuration.md) |
| 레거시 `ReliableType`(byte enum) | `RudpDeliveryMethod` — LiteNetLib `DeliveryMethod`와 같은 이름·값, 공개면은 자체 enum | [0007-rudp-three-way-split-and-polling](../05-Decisions/0007-rudp-three-way-split-and-polling.md) |

## 구현 상태 (2026-11-29)

| 영역 | 상태 |
| ---- | ---- |
| F1-1·F1-2·F1-6 TCP 연결·수락·취소 | 구현 — `TcpConnector`·`TcpListener`, loopback 테스트 통과 |
| F1-4·F1-5 RUDP 연결·수락 | 구현 — `RudpConnector`·`RudpListener`(연결 키·`MaxConnections` 슬롯 예약), loopback 테스트 통과 |
| F1 IPC.Stream 연결·수락 | 구현 — `IpcConnector`·`IpcListener`(Named Pipe, Windows 다중/Unix 단일 인스턴스) + `UdsConnector`·`UdsListener`(3.0.0), loopback 테스트 11건 + UDS 13건 통과 — [ADR 0013](../05-Decisions/0013-ipc-stream-named-pipe.md) |
| F2 세션 수명·송신 (F2-1~F2-6) | 구현 — 끊김 후 송신 faulted Task 포함. RUDP는 `RudpSession`이 peer 끊김 통지를 `Disconnected`로 이어 붙임 |
| F3 메시지 파이프라인 (F3-1~F3-10) | 구현 — `IBufferWriter` Converter, 백프레셔 대기, 핸들러 예외 격리, 직렬화 실패 항목 격리. `IMessageChannel` 경로(F3-2 프레이밍 제외) RUDP에서 사용 |
| F4-1 TCP keep-alive | 구현 — 관리 `SocketOptionName`(TcpKeepAliveTime/Interval/RetryCount)으로 적용, 플랫폼 매핑은 런타임 소유·미지원 필드만 무시. 값 readback 테스트 + Linux CI 레그로 고정 (2026-12-01) |
| F4-7·F4-12 TCP TLS·상호 TLS·회전 | 구현 — `SslStream` 핸드셰이크 선행, `RequireClientCertificate`·클라이언트 인증서·`RotateCertificate`(신규 연결부터 적용)·만료 임박 훅, 상호 인증 성공/실패·만료 거부·회전 중 기존 연결 유지 테스트 10건 통과 — [ADR 0015](../05-Decisions/0015-uds-transport-and-mtls-rotation.md) |
| F4-2~F4-5 RUDP 전송 옵션·분배·poll·MTU 가드 | 구현 — `RudpSendOptions`/`RudpDeliveryMethod` 5방식 왕복 테스트, 폴링 스레드 1개, 분할 불가 방식 MTU 초과 `ArgumentException` 테스트 |
| F5 플랫폼·패키지 | 구현 — netstandard2.1, TCP·RUDP 3분할 + IPC.Stream 단일 패키지, `IByteChannel`+`IMessageChannel` |
| F6 검증 (Shared·TCP·RUDP·IPC.Stream 범위) | 충족 — `Test/Communication.Tests` **433건 통과**, `Sandbox/Chat.TCP`·`Sandbox/Chat.RUDP`·`Sandbox/Chat.IPC`(`--selftest`, exit 0) 실행 확인 |
| F1-3 (TCP_IOCP), F4-1의 IOCP keep-alive | 미착수 — 로드맵 6단계(보류) |

## 관련

- [Scope](../01-Overview/Scope.md) · [Home](../01-Overview/Home.md)
- [Implementation-Roadmap](../02-Architecture/Implementation-Roadmap.md) · [Public-API](../03-Reference/Public-API.md) · [Configuration](../03-Reference/Configuration.md)
- [Session](../02-Architecture/Session.md) · [Pipeline](../02-Architecture/Pipeline.md) · [Handler](../02-Architecture/Handler.md)
