---
project: DS_Communication
type: reference
status: draft
tags: [reference, packages]
updated: 2026-12-01
---

# Packages

| 패키지 | TFM | 의존 | 버전 · 게시 |
| -------- | ------------ | ------ | ------ |
| `Communication.Shared` | netstandard2.1 | (없음) | 3.3.1 — 게시됨(`v3.3.1`), 테스트 포함 |
| `Communication.Network.TCP.Shared` | netstandard2.1 | Shared | 3.3.1 — 게시됨(`tcp/v3.3.1`) · 상호 TLS·인증서 회전(3.0.0+) |
| `Communication.Network.TCP.Server` | netstandard2.1 | TCP.Shared | 3.3.1 — 게시됨(`tcp/v3.3.1`) · `RotateCertificate`·`RequireClientCertificate` |
| `Communication.Network.TCP.Client` | netstandard2.1 | TCP.Shared | 3.3.1 — 게시됨(`tcp/v3.3.1`) · 클라이언트 인증서 제시 |
| `Communication.Network.RUDP.Shared` | netstandard2.1 | Shared + **LiteNetLib 2.1.4** + **BouncyCastle.Cryptography 2.7.0**(TLS 옵션) | 3.3.1 — 게시됨(`rudp/v3.3.1`), 테스트 포함 |
| `Communication.Network.RUDP.Server` | netstandard2.1 | RUDP.Shared | 3.3.1 — 게시됨(`rudp/v3.3.1`) |
| `Communication.Network.RUDP.Client` | netstandard2.1 | RUDP.Shared | 3.3.1 — 게시됨(`rudp/v3.3.1`) |
| `Communication.Network.TCP_IOCP` | netstandard2.1 | Shared | 미착수 |
| `Communication.IPC.Stream` | netstandard2.1 | Shared | 3.3.1 — **nuget.org 미게시**(최신 태그 `ipc/v2.8.0`, 키 스코프 이슈) · Named Pipe + UDS: [[../05-Decisions/0013-ipc-stream-named-pipe]] (ADR 0013), [[../05-Decisions/0015-uds-transport-and-mtls-rotation]] (ADR 0015) |
| `Communication.IPC.SharedMemory` | netstandard2.1 | Shared | 후속 |

버전 열은 8개 `Source/*/*.csproj`의 `<Version>`(2026-12-01 확인), 게시 열은 저장소 태그 기준이다(태그 존재 = `nuget-publish.yml` 게시 관문 통과). 게시 버전을 확인하려면 `git tag --list 'v*' 'tcp/*' 'rudp/*' 'ipc/*'`로 본다.

구현 순서: [[../02-Architecture/Implementation-Roadmap|Implementation-Roadmap]]. RUDP 인터림: [[0005-rudp-litenetlib-interim]], RUDP 구성·스레딩: [[0007-rudp-three-way-split-and-polling]].

패키징 제외: `Test/Communication.Tests` (xUnit), `Sandbox/Chat.TCP`, `Sandbox/Chat.RUDP`, `Sandbox/Chat.IPC`, `Sandbox/Chat.Shared`.

**다음 릴리스 3.4.0(2026-12-01)** — 8개 패키지 `csproj`의 `<Version>`이 3.4.0으로 올라갔고 **아직 게시하지 않았다**. 위 표의 버전은 마지막 게시분(3.3.1)이다. 3.4.0의 사유: 새 공개 멤버(`UdsListenerOptions.AllowAnyLocalUser`) + `SendOptions.Priority`/`Category`의 `init` 전용 전환(대입하던 소스는 컴파일 실패) + Windows UDS 기동 조건 변경.

**3.4.1(2026-12-01, 미게시)** — 최종2 감사 2건. `RudpListener.Start`가 서버 인증서를 실제로 검증(null·개인 키 없음·만료 → `InvalidOperationException`, 소켓 생성 전)하고, Unix에서 `IpcListener`의 이름 잠금 디렉터리·파일을 0700/0600으로 제한한다(적용 실패 시 기동 거부). 공개 API 시그니처는 그대로이므로 패치 — 다만 기동 거부 조건이 늘어나 `Tls`에 인증서를 빠뜨린 서버는 이제 시작하지 않는다.

**3.4.2(2026-12-01, 미게시)** — 최종3 감사 3건. TLS 리스너가 `Stop()` 경합으로 인증서를 잃은 accept를 **평문으로 넘기지 않고 닫는다**. `MessageQueueOptions.FrameTimeout`/`IdleTimeout`에 `MaxTimeoutLimit`(≈49.7일) 상한 검증을 추가해 `CancelAfter`의 런타임 예외로 전 연결이 끊기던 경로를 막는다. 수신 레이트 리밋의 바이트 예산(`ByteBurst`/`BytesPerSecond`)을 `int.MaxValue`로 포화해 압축 해제 한도가 음수로 돌아 압축 프레임이 전량 드롭되던 문제를 막는다. 새 정적 속성 `MessageQueueOptions.MaxTimeoutLimit` 하나 외 공개 시그니처 변경 없음 → 패치.


## 역할

| 패키지 | 역할 |
| -------- | ------ |
| Shared | Session, Pipeline, Channel 계약, Framing, `SendOptions`, `DisconnectReason` |
| Network.TCP.Shared | `TcpSession`, Stream `IByteChannel`, `TcpTransportOptions`·`SocketKeepAliveOptions` |
| Network.TCP.Server | `TcpListener` 수락 루프 |
| Network.TCP.Client | `TcpConnector` 연결 |
| Network.RUDP.Shared | `RudpSession`, LiteNetLib `IMessageChannel`(`RudpMessageChannel`), `RudpSendOptions`·`RudpDeliveryMethod`, `RudpTransportOptions`(`RudpTlsOptions` — DTLS 1.2, BC 타입 비노출), 내부 `RudpNetHost`(NetManager 소유·폴링 루프 1개·peer 등록부·핸드셰이크 게이트) |
| Network.RUDP.Server | `RudpListener` 수락 (`Accepted(IMessageChannel)`, `MaxConnections` 슬롯 예약) |
| Network.RUDP.Client | `RudpConnector` 연결 (채널이 호스트까지 소유) |
| IPC.Stream | `IpcConnector`·`IpcListener`·`IpcSession`, Named Pipe `IByteChannel`(`NamedPipeByteChannel`)·`IpcTransportOptions` — Windows 다중 인스턴스 / Unix 단일 인스턴스. **3.0.0+**: Unix domain socket `UdsConnector`·`UdsListener`·`UdsSocketByteChannel`·`UdsListenerOptions`·`UdsPeerCredentials`(픽스 0600·피어 UID 확인) |
| Network.TCP_IOCP | IOCP `IByteChannel` |

## 규칙

- TCP·RUDP는 Shared/Server/Client 3 패키지로 분할 (서버·클라이언트 독립 설치 목적) — 「스택당 1 패키지」 규칙은 폐기
- 나머지 스택(TCP_IOCP·IPC)은 1 패키지 유지 (분할 필요 시 TCP·RUDP 선례 따름)
- 전송 패키지 상호 참조 없음 (같은 스택의 .Shared 제외)
- LiteNetLib `PackageReference`는 **RUDP.Shared에만** — Server·Client는 전이 참조, LiteNetLib 타입은 공개 API에 노출 금지 ([[0007-rudp-three-way-split-and-polling]])
- **BouncyCastle.Cryptography도 같은 규칙**(2.5.0+) — RUDP.Shared에만 참조, BC 타입 공개면 비노출, 어댑터의 Span 오버로드는 virtual 발행(netstandard2.0/net6.0 이중 빌드 호환 — [[0009-rudp-tls-dtls]])
- 자체 RUDP는 이후 **별 프로젝트**
- 배포: GitHub Actions `nuget-publish.yml` — `v*` 태그 → Communication.Shared, `tcp/v*` 태그 → TCP 3종, `rudp/v*` 태그 → RUDP 3종, `ipc/v*` 태그 → IPC.Stream

## 관련

- [[../02-Architecture/Overview|Overview]] · [[../02-Architecture/Code-Structure|Code-Structure]] · [[0002-tcp-backend-selection]] · [[0005-rudp-litenetlib-interim]] · [[0007-rudp-three-way-split-and-polling]]
