---
project: DS_Communication
type: guide
status: draft
tags: [guide, operations, disconnect]
updated: 2026-12-01
---

# 트러블슈팅 — 세션이 왜 끊겼는지 3분 안에 좁히기

운영 중에 "연결이 끊긴다 / 메시지가 안 온다"를 만났을 때, **사유 → 무슨 일이었나 → 무엇을 볼지**를
한 표로 모은 문서. 값의 정의는 [[../03-Reference/Configuration|Configuration]](옵션),
[[../03-Reference/Observability|Observability]](메트릭·사유 태그), [[../03-Reference/Public-API|Public-API]]가
정본이고, 이 문서는 그 위의 진단 절차다.

## 1. 순서대로 세 걸음

1. **끊긴 쪽에서 사유를 읽는다.** `Session.Disconnected`는 구독 시점과 무관하게 **마지막 사유를 재생**한다
   (`Source/Communication.Shared/Sessions/Session.cs:67-79`) — 사후에 붙여도 `DisconnectedEventArgs.Reason`과
   `Exception`을 얻는다. 사유가 `Error`면 예외 메시지가 원인을 말해 주는 경우가 대부분이다.
2. **집계에서 사유 태그를 본다.** `MeterListener`나 OpenTelemetry로 `communication.messages.dropped`
   (`reason`)·`communication.connect.rejected`(`reason`)·`communication.reconnect.*`를 확인한다. 태그 값
   전체 목록은 [[../03-Reference/Observability|Observability]] §사유 태그.
3. **옵션과 대조한다.** 사유는 거의 항상 "이 옵션이 켜져 있었나"로 갈린다 — 아래 표의 `관련 옵션` 열.

## 2. `DisconnectReason` — 라이브러리가 남기는 6가지 사유

열거형 정의: `Source/Communication.Shared/Connection/DisconnectReason.cs:4`.

| 사유 | 라이브러리가 본 것 | 관련 옵션 | 운영자가 확인할 것 |
| --- | --- | --- | --- |
| `Local` | 내 코드가 `Disconnect()`/Dispose를 호출 | — | 앱이 스스로 닫은 것. 서버라면 종료·재배포·헬스체크 로직 |
| `Remote` | 프레임 리더가 EOF를 받음(상대가 소켓을 닫음) | — | **상대 쪽 로그**를 봐야 원인이 있다. 상대가 `RateLimit`/`FlowControl`/`Timeout`으로 끊었을 수 있다 |
| `Error` | I/O·프로토콜·압축 해제·핸드오프 오류 | — | `DisconnectedEventArgs.Exception` 메시지. `InvalidDataException`이면 프레이밍/압축, `IOException`/`SocketException`이면 전송 |
| `Timeout` | 프레임 완성 마감 초과(슬로우로리스 방어). `IdleTimeout`이면 무음 연결 | `MessageQueueOptions.FrameTimeout`·`IdleTimeout` | 정상 피어가 느린 것인지, 상한이 너무 짧은지. 기본 `IdleTimeout`은 `null`(opt-in) |
| `FlowControl` | 수신이 뒤처져 선언된 백프레셔 상한 초과(fail-closed) | `MessageQueueOptions.MaxPendingMessages`·`MaxPendingBytes` | 핸들러가 느린지, 상한이 작은지. `messages.dropped{reason=flow_control}`이 함께 오른다 |
| `RateLimit` | 수신 리밋 초과 + `ReceiveLimitPolicy.Disconnect` | `MessageQueueOptions.ReceiveRateLimit` | 기본 정책은 `Drop`이라 **기본 설정에서는 이 사유가 나오지 않는다**. 나왔다면 명시적으로 `Disconnect`를 고른 것 |

생성 지점(코드 확인용): `Local` `Session.cs:161,210` · `Remote` `MessagePipeline.cs:708` ·
`Error` `MessagePipeline.cs:98,464,680,725,738,791,815,844,868,878,1035,1226` ·
`Timeout` `MessagePipeline.cs:874` · `FlowControl` `MessagePipeline.cs:1102,1143,1156,1181` ·
`RateLimit` `MessagePipeline.cs:759,805,827,1050`(모두 `Source/Communication.Shared/Messages/`).

## 3. 증상별로 어디를 보나

| 증상 | 먼저 볼 것 | 흔한 원인 |
| --- | --- | --- |
| 연결은 되는데 상대가 **곧바로** 끊는다 | 리스너 로그의 `no Accepted subscriber` 경고(§4), `connect.rejected` | 리스너 `Start` 이후에 `Accepted`를 구독하지 않음 — 수락된 채널은 구독자가 없으면 폐기된다 |
| 대량 연결이 거절된다 | `connect.rejected{reason=...}` | 사유별 의미·조치는 아래 §3.1 표 — 상한(전역·주소별·핸드셰이크)이면 정상 동작이고, `key_mismatch`·`not_server`·`peer_credentials`면 설정 오류다 |
| 재연결이 계속 실패한다 | `ReconnectPhase.CircuitOpen.Reason`·`ReconnectState.Failures` | 브레이커가 쿨다운 중이면 `Reason`은 **쿨다운을 연 실패의 사유**(호출 경계를 넘어 유지된다). 기본 임계 5회·쿨다운 30초 |
| 메시지가 **조용히** 사라진다 | `messages.dropped{reason=...}` | `deserialize`(컨버터 거부) · `frame_too_large` · `budget`/`category_budget`(QoS 예산) · `stream_unexpected`/`stream_protocol` · `compression_unexpected`/`decompression_error`/`decompression_bomb` · `flow_control` |
| 세션만 끊기고 프로세스는 산다 | `DisconnectedEventArgs.Reason` | 정상이다 — 모든 방어는 **세션 단위** fail-closed다(`Timeout`은 슬로우로리스, `FlowControl`은 백프레셔, 폭탄은 해제 한도) |
| 스트림이 `StreamAbortedException` | `StreamAbortReason` | `TooLarge`(연결 총량 `MaxTotalBytes`·스트림당 한도), `RouteRejected`(라우트 길이 초과) 등 — [[../04-Guides/Streaming]] |
| 압축을 켠 뒤로 상대만 끊긴다 | 상대 로그의 `decompression_bomb` | 해제 한도 초과 프레임은 받는 쪽이 세션을 끊는다. **보낸 쪽은 사유를 받지 못하고 `Remote`만 본다**(실측) |

### 3.1 `connect.rejected` 사유 9종 — 어디서 왜 거절됐나

거절 순서는 `RudpNetHost.OnConnectionRequest`가 정한다 — `not_server`는 진입 즉시, `rate_limited_per_ip`는 주소 예약 **전**, `max_connections`·`max_connections_per_ip`는 예약·슬롯 계상 직후(둘 다 즉시 반환), `key_mismatch`는 `AcceptIfKey` 실패 직후(예약·슬롯 반환)다. TLS 설정에서만 나오는 두 사유(`handshake_limit`·`dtls_handshake`)는 수락된 피어의 핸드셰이크 단계에서 폐기로 이어진다.
모두 `connect.rejected{transport,reason}` 카운터로 나가고, `reason` 값은 코드에 있는 9종이 전부다.

| 사유 | 언제 | 코드 | 운영자가 할 일 |
| --- | --- | --- | --- |
| `max_connections` | 전역 동시 상한 초과 — TCP·IPC·UDS는 수락 직후 닫고, RUDP는 핸드셰이크 요청을 거절한다 | RUDP `RudpNetHost.cs:505-510`, IPC `IpcListener.cs:263-269`·`UdsListener.cs:280-286` | 정상 동작. 계속 차면 `MaxConnections` 상향 또는 누수 확인(`ActiveConnectionCount`) |
| `max_connections_per_ip` | **주소별 동시** 상한 초과(RUDP 전용). 전역 상한과 함께 평가되며, 둘 다 넘으면 `max_connections`로 계상된다 | `RudpNetHost.cs:505-510` | NAT·프록시 뒤에서 다중 클라이언트가 같은 주소로 보이면 `MaxConnectionsPerIp` 상향 |
| `rate_limited_per_ip` | **주소별 연결 시도 레이트** 초과(기본은 무제한 — 옵트인) | 게이트 `AttemptRateGate`, 호출부 `RudpNetHost.cs:493-500` | 정상 버스트를 오탐하면 `ConnectionAttemptsPerSecond` 상향. 재시도도 토큰을 쓴다 |
| `handshake_limit` | TLS 설정 시 **동시 핸드셰이크** 상한 초과 — 수락된 피어를 폐기한다(서버에서만 계상, `handshakes.failed{reason=handshake_limit}` 동반) | `RudpNetHost.cs:634-637`(`StartTlsHandshake`) | 정상 동작. 느린 핸드셰이크가 쌓이면 `MaxConcurrentHandshakes`(기본 `ProcessorCount × 2`) 상향 |
| `dtls_handshake` | TLS 설정 시 DTLS 핸드셰이크가 예외로 실패해 피어를 폐기(`handshakes.failed{reason=dtls_handshake}` 동반) | `RudpNetHost.cs:687-696` | 양단 인증서·핀닝·프로토콜 설정 확인 — DTLS는 **양단 같은 설정**이어야 한다 |
| `key_mismatch` | 연결 키가 리스너 키와 달라 `AcceptIfKey`가 거절(예약한 주소·슬롯은 즉시 반환) | `RudpNetHost.cs:526-532` | 양단 `ConnectionKey` 불일치 — 클라·서버 설정을 맞춘다 |
| `not_server` | 서버가 아닌 호스트가 연결 요청을 받음(클라이언트의 임시 포트 보호) | `RudpNetHost.cs:478-482` | 포트 오설정·스캔 트래픽. 서버에 붙으려던 클라가 서버 역할로 뜬 경우가 흔하다 |
| `peer_credentials` | UDS `RequiredPeerUserId`가 설정됐는데 피어 UID 조회 실패 또는 불일치 → 채널 폐기 | `UdsListener.cs:302-308` | 실행 계정 확인(데몬 사용자와 클라 사용자가 같아야 한다) |
| `insecure_plaintext` | **기동 시 1회**: TLS 없이 기본 연결 키로 서버를 열려 함 — `RudpListener.Start`가 `InvalidOperationException`으로 거부(연결 거절이 아니라 기동 거절) | `RudpListener.cs:76-83` | TLS를 켜거나, 사설망 테스트라면 `AllowInsecurePlaintextDefaults = true`를 명시 |

## 4. 로그 문구 → 의미

리스너가 수락한 연결을 **버릴 때** 남기는 경고. 1초에 한 줄로 스로틀되므로 로그 폭주는 없다.

```text
TCP accepted a connection but no Accepted subscriber is attached — the channel was disposed (throttled: at most one line per second).
RUDP accepted a connection but no Accepted subscriber is attached — the channel was disposed (throttled: at most one line per second).
IPC accepted a connection but no Accepted subscriber is attached — the channel was disposed (throttled: at most one line per second).
UDS accepted a connection but no Accepted subscriber is attached — the channel was disposed (throttled: at most one line per second).
```

출처: `Source/Communication.Network.TCP.Server/TcpListener.cs:644`,
`Source/Communication.Network.RUDP.Server/RudpListener.cs:133`,
`Source/Communication.IPC.Stream/IpcListener.cs:479`, `Source/Communication.IPC.Stream/UdsListener.cs:326`.

뜻: 리스너가 피어를 받아들였는데 그 순간 `Accepted` 구독자가 없어 채널을 닫았다. 고칠 곳은 앱이다 —
**`Start()` 전에 `Accepted += ...`를 붙인다**. 구독자는 수락마다 새로 읽히므로 나중에 붙여도 *다음* 피어부터는
받는다(늦은 구독이 곧 유실은 아니다). 다만 그 사이에 도착한 피어는 위 경고와 함께 사라진다.

## 5. 재현·확인 수단

- 전송별 스모크: `dotnet run --project Sandbox/Chat.TCP -c Release -- --selftest`(같은 형태로
  `--tls-selftest`·`--stream-selftest`·`--compression-selftest`), `Sandbox/Chat.RUDP -- --selftest|--tls-selftest`,
  `Sandbox/Chat.IPC -- --selftest|--uds-selftest`. 실패하면 문구를 남기고 **exit 1**로 끝난다.
- 옵션 기본값이 궁금하면 [[../03-Reference/Configuration|Configuration]], 보안 경계는
  [[../04-Guides/Security|Security & Production Checklist]].

## 관련 문서

- [[../03-Reference/Configuration|Configuration]] — 모든 옵션과 기본값
- [[../03-Reference/Observability|Observability]] — 메트릭 이름·단위·사유 태그 정본
- [[../04-Guides/Security|Security & Production Checklist]]
- [[../04-Guides/Streaming|Streaming]] — 스트림 중단 사유
- [[../02-Architecture/Pipeline|Pipeline]] — 수신 파이프라인과 끊김 순서 계약
