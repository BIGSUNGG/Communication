---
project: DS_Communication
type: architecture
status: draft
tags: [architecture, components]
updated: 2026-10-01
---

# Components

핵심 타입의 책임 요약. 시그니처는 [[../03-Reference/Public-API|Public-API]].

**핵심 개념 상세:** [[Session]] · [[Pipeline]] · [[Channel]] · [[Handler]]

## Shared — 연결·세션

| 타입 | 책임 |
| ------ | ------ |
| `ISession` | Send / Disconnect / IsConnected / `Disconnected(DisconnectReason)`. |
| `Session` | 앱이 `new`. Pipeline 소유. |
| `DisconnectReason` | `Local` \| `Remote` \| `Error` \| `Timeout` \| `FlowControl` \| `RateLimit`. |
| `IMessageConverter` | `Serialize(..., IBufferWriter<byte>)` / `Deserialize(ReadOnlySpan<byte>)`. |
| `IMessageHandler` / `MessageHandler` | `void HandleMessage`만. 끊김 콜백 없음. |
| `SendOptions` | 송신 부가 옵션 기반 타입. |

이벤트: **`Disconnected`만** (재접속 이벤트 없음 — [[0003-connection-lifecycle-options]]).

Connector/Listener는 **공용 인터페이스가 없다** — 각 스택 패키지의 구체 타입(`TcpConnector`·`TcpListener`, `RudpConnector`·`RudpListener`)이 같은 사용 패턴(`ConnectAsync` → `bool` + `Channel`, `Accepted(Channel)`)을 따른다. 인터페이스 도입 없이 구체 타입 직접 노출 — [[0001-transport-channel-abstraction]] Decision 4.

## Shared — 메시지

| 타입 | 책임 |
|------|------|
| `MessagePipeline` | 큐, coalesce, flush, Converter writer/span, Framer·Channel. |
| `MessageQueueOptions` | MaxPendingMessages, coalesce, InlineDispatch. |

## Shared — 채널·프레이밍

| 타입 | 책임 |
| ------ | ------ |
| `IByteChannel` | Read/Write. TCP·TCP_IOCP·IPC.Stream. |
| `IMessageChannel` | 메시지 Send + 수신 콜백. RUDP (`RudpMessageChannel`). |
| `ISharedMemoryChannel` | Claim/Commit·Consume. 후속. |
| `LengthPrefixFramer` | 4B LE length-prefix. |

## Shared — 유틸

| 타입 | 책임 |
|------|------|
| `SignalGate` | 송신 루프 깨우기 등. |

## 소유권

- **앱**이 Session을 `new`하고 Dispose/Disconnect를 통제한다.
- Session → Pipeline → Channel(세션 소유분).
- RUDP는 내부 `RudpNetHost`가 LiteNetLib `NetManager` + **전용 폴링 스레드 1개**를 소유. 클라이언트는 peer가 하나뿐이라 **채널이 호스트까지 소유**, 서버는 리스너가 소유한다 — [[0007-rudp-three-way-split-and-polling]].
- **하트비트·재접속**은 앱.

## Network.TCP

| 타입 | 책임 |
| ------ | ------ |
| `TcpConnector` / `TcpListener` | TCP 연결·수락. 리스너는 `MaxConnections` 상한 강제 — 초과 수락 연결은 즉시 닫고 수락 계속, `ActiveConnectionCount`로 현황 노출. `Tls.ServerCertificate` 설정 시 수락 연결마다 TLS 핸드셰이크를 연결별 태스크로 선행 완료(실패·상한 초과는 슬롯 회수 후 조용히 폐기), 커넥터는 `Tls` 설정 시 핸드셰이크 후 채널 노출 — [ADR 0008](../05-Decisions/0008-tcp-tls-sslstream.md). — `Stop()`는 수용 세션까지 정지한다(`TcpSessionRegistry` 추적). |
| `TcpSession` | `IByteChannel` + Framer + Pipeline. |
| `TcpTransportOptions` | `NoDelay`·`KeepAlive`·**`MaxConnections`**(동시 수락 상한). |
| `SocketKeepAliveOptions` | OS TCP keep-alive (사용자 설정). |
| `StreamByteChannel` | `NetworkStream` → `IByteChannel`. Dispose 훅으로 리스너 연결 수 회수. |

## Network.TCP_IOCP (후속 — 로드맵 6단계 보류, 미구현)

| 타입 | 책임 |
| ------ | ------ |
| `TcpIocpConnector` / `TcpIocpListener` | Socket 연결·수락. |
| `TcpIocpSession` | 동일 Framer·Pipeline, IOCP 채널. |
| `TcpIocpTransportOptions` | IOCP 버퍼·풀·동시성·**`KeepAlive`**. |
| `IocpByteChannel` | SAEA → `IByteChannel`. |

## Network.RUDP

| 타입 | 책임 |
| ------ | ------ |
| `RudpListener` (`.Server`) | 수락. `Accepted(IMessageChannel)`, `LocalPort`, `ActiveConnectionCount`. `MaxConnections`는 접속 요청 시점에 슬롯 예약으로 강제 — 초과·키 불일치는 `Reject()`, `Accepted` 통지 없음. |
| `RudpConnector` (`.Client`) | 연결 → `IMessageChannel Channel`. 실패(거부·호스트 해석 불가·재시도 소진) 시 `false`. 들어오는 접속 요청은 거부. |
| `RudpSession` (`.Shared`) | `IMessageChannel` + Pipeline. 채널의 peer 끊김 통지를 `Session.Disconnected`로 이어 붙인다(메시지 채널에는 수신 루프가 없어 원격 끊김을 스스로 못 본다). |
| `RudpMessageChannel` (`.Shared`) | LiteNetLib `NetPeer` → `IMessageChannel`. 메시지별 `RudpDeliveryMethod` 매핑, **분할 불가 방식의 MTU 초과 사전 검사**(`ArgumentException`). |
| `RudpSendOptions` · `RudpDeliveryMethod` (`.Shared`) | `SendOptions` 파생(불변) + 5값 enum. 전송 방식별 공용 인스턴스 5개로 송신 할당 0. 기본 `ReliableOrdered`. |
| `RudpTransportOptions` (`.Shared`) | `MaxConnections`·`DisconnectTimeout`(5000ms)·`ConnectionKey`·`IPv6`. |
| `RudpNetHost` (`.Shared`, **내부**) | `NetManager` 소유, 폴링 스레드 1개, peer ↔ 채널 등록부, 수락 정책, 수신 `Recycle()`, LiteNetLib → Shared `DisconnectReason` 매핑. LiteNetLib 타입은 이 타입과 `RudpMessageChannel`에만 등장. |

## IPC.Stream (구현 완료 — ADR 0013)

| 타입 | 책임 |
| ------ | ------ |
| `IpcConnector` | 연결 → `IByteChannel Channel`. 실패 시 `false`·취소 시 `OperationCanceledException`. 단일 비행. |
| `IpcListener` | 수락. `Accepted(IByteChannel)`, `PipeName`, `ActiveConnectionCount`. `MaxConnections` 슬롯 회수. `Stop()`은 수락 루프 종료까지 bounded 대기 후 반환. |
| `IpcSession` | `IByteChannel` + Pipeline (TCP 세션과 동일 계약). |
| `NamedPipeByteChannel` | `PipeStream` → `IByteChannel`. Windows 다중 인스턴스 / Unix 단일 인스턴스(백오프 후 재수락). |
| `IpcTransportOptions` | `ConnectTimeout`·`MaxConnections` (파이프엔 keep-alive/Nagle 해당 없음). |

## IPC.SharedMemory (후속)

| 패키지 | 핵심 |
|--------|------|
| `IPC.SharedMemory` | `ISharedMemoryChannel` |

## 관련

- [[../02-Architecture/Overview|Overview]]
- [[../02-Architecture/Data-Flow|Data-Flow]]
- [[Code-Structure]]
- [[Session]]
- [[Pipeline]]
- [[Channel]]
- [[Handler]]
- [[../03-Reference/Public-API|Public-API]]
- [[../03-Reference/Configuration|Configuration]]
- [[0003-connection-lifecycle-options]]
- [[0004-send-options-and-handler-api]]
- [[0006-session-ownership-and-converter]]
- [[0007-rudp-three-way-split-and-polling]]
- [[../03-Reference/Packages|Packages]]
