---
project: DS_Communication
type: architecture
status: draft
tags: [architecture, pipeline]
updated: 2026-11-30
---

# Pipeline

`MessagePipeline` — 메시지 ↔ 와이어의 **공통 경로**. Legacy Sender+Receiver를 Shared 한 벌로 대체.

## 한 줄

큐 · coalesce · Converter · (Framer) · [[Channel]] · [[Handler]]. 하트비트 필터 없음(앱 메시지).

## 책임

| 한다 | 하지 않는다 |
| ------ | ------------- |
| enqueue, 백프레셔, Serialize(writer), Write/Send | Connect / Accept / Session 생성 |
| Read → Unframe → Deserialize(span) → Handler | 하트비트 제어 프레임 |
| `SendOptions`를 Channel까지 전달 | 재접속 Connect 루프 |
| 끊김 시 Session.`MarkDisconnected` | Handler 끊김 콜백 |
| `SendAndFlushAsync` 완료 신호 | |

## 송신

1. `SendAsync(message, options?)`
2. 큐 + 백프레셔
3. Serialize → `IBufferWriter` → (length-prefix + coalesce if byte channel) → Channel
4. 직렬화 결과가 빈 페이로드면 송신 거부(바이트 채널은 `MaxFrameLength` 상한도 검사) — 빈 프레임은 상대편 EOF와 구분이 안 됨. 직렬화·검증 실패는 **해당 항목만 격리**(플러시 예외 완료 + 부분 프레임 폐기, 슬롯 반환)하고 송신 루프는 계속 — 세션 끊김으로 격상하지 않는다. 성공 경로는 **계상(`SentCount`·`RecordSent`) → Flush 완료 → 슬롯 해제** 순서 — 호출자는 재개된 시점에 이미 계상을 보므로 카운터가 뒤처지지 않고, Flush 완료가 슬롯 해제보다 먼저라 Dispose가 그 사이에 슬롯을 정리해도 호출자 완료는 보장된다(COM-ARCH-003)
5. RUDP: `options as RudpSendOptions` → Delivery 매핑

## 수신

스트림: `LengthPrefixFrameReader` — **단일 누적 버퍼**(ArrayPool, 기본 ~64KB)에 부분 읽기를 모으고, 완성된 프레임은 내부 버퍼의 **제로카피 슬라이스**로 반환(다음 읽기 전까지 유효). 버퍼는 **선언된 프레임 길이가 아니라 실제 누적된 데이터 기준으로만 성장**(버퍼가 가득 찼을 때만 2배) — 헤더만으로 거대 버퍼를 선할당하는 메모리 증폭 공격 방지. **컴팩트는 읽기 창이 부족할 때만**(프레임마다 무조건 당기면 한 세그먼트에 묶인 N프레임이 O(N²) 복사가 된다 — 2.2.x). 슬라이스 → Deserialize → Handler.
메시지 채널: payload span → Deserialize → Handler.
EOF/오류 → Session.`MarkDisconnected` → `Disconnected` 이벤트. 길이 0 프레임은 프로토콜 위반(Error). **프레임 길이 상한**(`MaxFrameLength`, 기본 `4MB` — 절대 상한 64MB) 초과 프레임은 수신 거부(Error 단절). **프레임 완료 마감**(`FrameTimeout`, 기본 30초): 첫 바이트 도착 시 시작되어 마감 내 프레임 미완성 시 `TimeoutException` → `DisconnectReason.Timeout` 단절(슬로로리스 방어). 완전 유휴 연결은 대상 아님.

**순서 계약 (2026-11-30 고정)** — `Disconnected`는 리더 루프에서 **즉시** 통지되고 애플리케이션 핸들러 실행을 기다리지 않는다(느린 핸들러 하나가 연결 상실 통지를 가리면 안 된다). 그래서 이미 수용돼 수신 큐에 들어간 메시지는 통지 **뒤에** 디스패치될 수 있고, 디스패치 루프의 drain이 정확히 한 번씩 전달한다 — 앱 핸들러는 `Disconnected` 뒤에도 호출될 수 있다고 가정해야 한다(고정 테스트: `DisconnectPolicy_NotificationIsNotHeldBackByAHandler_AndTheAcceptedFrameIsStillDelivered`).

**수신 레이트 리밋 (2026-11-30 COM-F09, 기본 off)** — `MessageQueueOptions.ReceiveRateLimit`이 설정되면 프레임이 완성된 직후·압축 해제·역직렬화 이전에 메시지·바이트 토큰 버킷을 검사한다. 모자라는 축이 있으면 프레임 전체를 거부하고(부분 토큰 소모 없음) `dropped{reason=rate_limit}` + `rate_limit.rejected`를 남긴다. `Drop`(기본)은 연결 유지, `Disconnect`는 `DisconnectReason.RateLimit` 단절. 스트림 프레임은 스트림 윈도우가 이미 제한하므로 제외된다. 결정: [[../05-Decisions/0018-rate-limit-and-circuit-breaker|ADR 0018]].

## 옵션

`MessageQueueOptions` — MaxPendingMessages, coalesce 한도, InlineDispatch(Handler 쪽과 연동), FrameTimeout(수신 프레임 완료 마감), MaxFrameLength(프레임 길이 상한), MaxPendingBytes(송신 바이트 예산), MaxPendingReceiveBytes(수신 바이트 예산 — **원시 프레임 큐 경로 한정**, 바이트 스트림 경로는 개수 상한만: [Configuration](../03-Reference/Configuration.md)), InitialReceiveBufferSize, IdleTimeout, ReceiveRateLimit(수신 레이트 리밋, 기본 null = off).

**QoS (2026-11-30, [[../05-Decisions/0016-qos-and-payload-compression|ADR 0016]])** — `PriorityLevels`(기본 1 = 단일 FIFO), `PriorityAntiStarvationBurst`(기본 16), `CategoryByteBudgets`. 우선순위·범주는 `SendOptions.Priority`/`Category`로 온다. 2수준 이상에서는 비어있지 않은 수준을 **라운드로빈**으로 순환한다(최고 → … → 0 → 최고, 수준 내 FIFO, 한 차례 `burst`건·수준 `0`은 1건) — 어떤 수준도 `(PriorityLevels-1)×burst`건 넘게 기다리지 않고, 중간 수준도 굶주리지 않는다. `burst=0`이면 라운드로빈 대신 엄격 우선순위. 기본값에서는 큐 구현만 수준 배열 1개를 쓰고 동작·할당은 종전과 같다.

**페이로드 압축 (2026-11-30, ADR 0016)** — `CompressionEnabled`(기본 false), `CompressionThresholdBytes`(기본 512), `MaxDecompressedFrameBytes`(기본 4MB). 압축은 **전송 계층이 아니라 3단계(Serialize → frame)** 안에서 일어나고, 압축 프레임은 길이 접두사의 최상위 비트(`LengthPrefixFramer.CompressedFlag`)로 표시된다. 수신 3단은 플래그를 보고 4단으로 넘기기 전에 해제한다(실제 해제 바이트 수가 `MaxDecompressedFrameBytes` 초과 → Error 단절). 기본 off에서 프레임 바이트는 종전과 동일하다.

## Legacy 대비

스택별 Sender/Receiver 복제 → Pipeline 1 + Channel만 스택별. 공개 계층에 Sender/Receiver 이름 없음.

## 관련

- [[Session]] · [[Channel]] · [[Handler]] · [[../02-Architecture/Data-Flow|Data-Flow]] · [[0004-send-options-and-handler-api]]
