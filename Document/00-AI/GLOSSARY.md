---
project: DS_Communication
type: context
status: draft
tags: [ai, glossary]
updated: 2026-10-01
---

# Glossary

| 용어 | 정의 |
| ------ | ------ |
| Session | 앱이 Channel 위에 `new`. 끊김은 Session 이벤트만. 상세: [[Session]] |
| Connector | `ConnectAsync` → `bool`, 성공 시 `Channel`. Session 비생성. |
| Listener | Accept 시 Channel 콜백. Session은 앱. |
| Message Pipeline | Serialize(writer) → Framing → Channel / 역방향 span → Handler. [[Pipeline]] |
| Framing | 4B LE length-prefix (스트림). |
| `IByteChannel` / `IMessageChannel` | I/O. 상세: [[Channel]] |
| `SendOptions` | Shared의 빈 마커 클래스 — 스택별 파생. 기본 송신은 할당 없음. |
| `RudpSendOptions` | `SendOptions` 파생(불변). `RudpDeliveryMethod` 하나를 담고, 전송 방식별 공용 인스턴스 5개를 제공해 송신 할당 0. 기본 `ReliableOrdered`. |
| `RudpDeliveryMethod` | RUDP 패킷 전송 방식 5값 — `ReliableUnordered`=0, `Sequenced`=1, `ReliableOrdered`=2, `ReliableSequenced`=3, `Unreliable`=4. LiteNetLib `DeliveryMethod`와 같은 이름·값이지만 공개면은 이 enum이다(내부 매핑). |
| `RudpTransportOptions` | RUDP 전송 옵션 — `MaxConnections`·`DisconnectTimeout`·`ConnectionKey`·`IPv6`. |
| IPC.Stream | 같은 머신 프로세스 간 Named Pipe 전송(`System.IO.Pipes`) — Windows 파이프 인스턴스 다중 수락 / Unix 파이프명당 활성 1개. `IpcConnector`·`IpcListener`·`IpcSession`·`IpcTransportOptions` — [[0013-ipc-stream-named-pipe]]. |
| RUDP 폴링 스레드 | 호스트(리스너/커넥터)당 **1개**의 전용 스레드. `PollEvents()`를 드레인하며 주기: **이벤트가 있으면 항상 1ms**, 접속이 있는 채로 **100사이클(≈100ms) 연속 조용**하면 5ms로 감속(상한), 무접속이면 15ms. 어떤 이벤트든 즉시 1ms로 복귀하므로 부하 중 지연은 그대로다. 접속 수와 무관하게 스레드 1개 — [[0007-rudp-three-way-split-and-polling]]. |
| Converter | `Serialize(object, IBufferWriter<byte>)` / `Deserialize(ReadOnlySpan<byte>)`. |
| Handler | `void HandleMessage`만. [[Handler]] |
| Coalesce / SendAndFlush | 배치 Write / wire await. |
| Reconnect | **앱 책임** — `ConnectAsync` + `new Session` + (서버) 토큰/핸드셰이크. |
| DisconnectReason | `Local` \| `Remote` \| `Error` \| `Timeout` \| `FlowControl` \| `RateLimit`(수신 리밋 + `ReceiveLimitPolicy.Disconnect`일 때만) — `Disconnected` 이벤트 인자. |
| 끊김 재생 보장 | 이미 끊긴 세션에 늦게 구독해도 구독 즉시 1회 재생(2.4.0+, 구독당 1회 — 표준 이벤트 의미론). |
| SocketKeepAliveOptions | TCP/TCP_IOCP 전송 옵션 — OS keep-alive (half-open 보조). |
| Disconnect detection | 스트림: EOF·오류. RUDP: peer 끊김 통지(수신 루프가 없어 채널 통지를 세션이 이어 받음)·`DisconnectTimeout`. → `Disconnected(Reason)`. `Timeout`은 프레임 완료 마감(`FrameTimeout`) 초과 시. |
| Heartbeat | 앱 책임. |

## 관련

- [[../00-AI/CONTEXT|CONTEXT]] · [[../03-Reference/Public-API|Public-API]] · [[0006-session-ownership-and-converter]] · [[0007-rudp-three-way-split-and-polling]]
