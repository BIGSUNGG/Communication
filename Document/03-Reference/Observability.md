---
project: DS_Communication
type: reference
status: draft
tags: [reference, observability, metrics]
updated: 2026-11-30
---

# Observability — Meter · ActivitySource

라이브러리는 `System.Diagnostics.Metrics`의 **`Meter("Communication")`** 한 개와 **`ActivitySource("Communication")`** 한 개를 정적 인스턴스로 노출한다(EventSource 아님 — 사용자 결정 2026-11-29). 계측 이름·태그는 계약이다: 이름을 바꾸면 대시보드·경보가 조용히 끊긴다.

- 비용: 계측은 **리스너가 구독할 때만** 값을 만든다. 모든 기록 지점은 `Instrument.Enabled`(태그를 만들기 전)를 먼저 검사하므로, 아무도 구독하지 않는 앱은 태그 문자열·`TagList` 할당도 하지 않는다.
- 기존 `Trace` 호출은 **그대로 둔다**(제거하지 않음). 계측은 추가 계층이지 대체가 아니다.
- 지표 무결성: `payload.bytes_*`는 **페이로드 바이트만** 센다(4바이트 길이 프리픽스 제외 — [[../02-Architecture/Pipeline|Pipeline]] 프레이밍 참조).

## 계측 목록

`Meter` 이름 `Communication`, 버전 없음(`Meter.Name`으로 구독).

| 이름 | 종류 | 단위 | 태그 | 의미 |
| --- | --- | --- | --- | --- |
| `communication.messages.sent` | Counter&lt;long&gt; | `{message}` | transport, session_id | 송신 완료(채널 write 성공 기준 — 큐 적재 아님) |
| `communication.messages.received` | Counter&lt;long&gt; | `{message}` | transport, session_id | 수신 디스패치 성공(역직렬화까지 성공) |
| `communication.messages.send_failed` | Counter&lt;long&gt; | `{message}` | transport, session_id | 송신 격리(직렬화 실패·프레임 위반·전송 거절·예산 거절) |
| `communication.messages.dropped` | Counter&lt;long&gt; | `{message}` | transport, session_id, reason | 수신/송신 드롭. `reason` 값: `frame_too_large`, `flow_control`, `deserialize`, `budget`, `category_budget`(2026-11-30, 범주 바이트 예산), `compression_unexpected`(압축을 끈 파이프라인이 플래그 프레임 수신), `decompression_bomb`(해제 한도 초과), `decompression_error`(손상된 압축 스트림), `stream_unexpected`(스트림을 끈 파이프라인이 스트림 프레임 수신), `stream_protocol`(스트림 헤더 위반 — 압축·스트림 플래그 동시 사용) |
| `communication.payload.bytes_sent` | Counter&lt;long&gt; | `By` | transport, session_id | 채널로 나간 페이로드 바이트(프리픽스 제외) |
| `communication.payload.bytes_received` | Counter&lt;long&gt; | `By` | transport, session_id | 채널에서 들어온 페이로드 바이트(프리픽스 제외) |
| `communication.connect.attempts` | Counter&lt;long&gt; | `{attempt}` | transport | `ConnectAsync` 호출 1건당 1회(성공·실패 무관) |
| `communication.connect.rejected` | Counter&lt;long&gt; | `{connection}` | transport, reason | 수락 거절. `reason`: `max_connections`, `max_connections_per_ip`, `rate_limited_per_ip`(주소별 **시도 레이트** 초과 — 슬롯 예약 전 거절), `key_mismatch`, `not_server`, `handshake_limit`, `tls_handshake`, `client_certificate`(서버 — `RequireClientCertificate`에서 **피어 인증서 때문에** 핸드셰이크 실패: 검증 콜백 거부·인증서 부재·OS 기본 검증 거부 모두), `timeout`(TLS 핸드셰이크 시간 초과), `dtls_handshake`, `insecure_plaintext`(리스너 **기동 시 1회** — 평문 기본키 fail-closed 거절은 연결별로 발생하지 않는다), `peer_credentials`(IPC/UDS 피어 UID 불일치) |
| `communication.handshakes.failed` | Counter&lt;long&gt; | `{handshake}` | transport, reason | 핸드셰이크 실패. `reason`: `timeout`, `tls_handshake`, `client_certificate`(서버측 − `RequireClientCertificate`에서 피어 인증서로 실패: 콜백 거부·인증서 부재·OS 기본 검증 거부), `server_certificate`(클라이언트측 − `RemoteCertificateValidation` 콜백 거부), `dtls_handshake`, `handshake_limit` |
| `communication.sessions.active` | UpDownCounter&lt;long&gt; | `{session}` | transport | 세션 생성(+1) / 종료(−1). 파이프라인 부착 시점에 +1, 마지막 단절 정리 시 −1 |
| `communication.queue.pending_messages` | UpDownCounter&lt;long&gt; | `{message}` | transport, session_id, direction | 큐 점유 건수. `direction` = `send` \| `receive` |
| `communication.queue.pending_bytes` | UpDownCounter&lt;long&gt; | `By` | transport, session_id, direction | 큐 점유 바이트. `direction=send`은 **예산 모드에서만**(`MaxPendingBytes` 설정 시) 값이 있다 — [[../03-Reference/Configuration|Configuration]] |
| `communication.handshake.duration` | Histogram&lt;double&gt; | `ms` | transport | TLS(TCP)·DTLS(RUDP) 핸드셰이크 소요(성공·실패 모두 기록) |
| `communication.send.duration` | Histogram&lt;double&gt; | `ms` | transport, session_id | 채널 write 1회(바이트 채널은 코얼레스 배치 1회) 소요 |
| `communication.compression.sent` | Counter&lt;long&gt; | `{message}` | transport, session_id | **신규(2026-11-30)** — 압축해서 내보낸 프레임 수(임계 미만·결과가 더 크면 압축하지 않으므로 미계상) |
| `communication.compression.received` | Counter&lt;long&gt; | `{message}` | transport, session_id | **신규(2026-11-30)** — 압축을 풀어 역직렬화까지 성공한 프레임 수 |
| `communication.compression.bytes_saved` | Counter&lt;long&gt; | `By` | transport, session_id | **신규(2026-11-30)** — 압축으로 줄어든 바이트(원본 − 압축 길이, 프레임당 1회) |
| `communication.rate_limit.rejected` | Counter&lt;long&gt; | `{message}` | transport, session_id, reason, action | **신규(2026-11-30, COM-F09)** — 수신 레이트 리밋이 거부한 프레임. `reason` = `messages` \| `bytes`(모자란 버킷), `action` = `drop`(연결 유지) \| `disconnect`(`DisconnectReason.RateLimit` 단절) |
| `communication.reconnect.blocked` | Counter&lt;long&gt; | `{attempt}` | transport | **신규(2026-11-30, COM-F09)** — 쿨다운에 들어가 **시작하지 못한** 재연결 시도 1건당 1회(열림 1회당 정확히 1회). `MaxAttempts`로 그 자리에서 `Stopped`가 된 열림은 세지 않으므로 `circuit_opened` 이하일 수 있다 |
| `communication.reconnect.circuit_opened` | Counter&lt;long&gt; | `{event}` | transport | **신규(2026-11-30, COM-F09)** — 회로가 열린 횟수(반개방 프로브 실패로 재개방된 경우 포함) |

`communication.messages.dropped{reason=frame_too_large}`는 **프레임 길이 거절 전부**를 뜻한다 — 길이 접두가 0·음수인 경우와 `MaxFrameLength` 초과가 같은 값으로 계상된다(바이트 스트림·메시지 채널 경로 동일). 스트림 헤더 위반(압축·스트림 플래그 동시 사용)은 길이 거절이 아니라 `stream_protocol`로 계상된다(2026-11-30 정정 — 종전에는 위반 프레임이 `frame_too_large`로 잘못 집계됐다).

`client_certificate`는 서버가 `RequireClientCertificate`로 클라이언트 인증서를 요구한 상태에서 **피어 인증서 때문에** 핸드셰이크가 실패한 경우 전부다 — 검증 콜백(`ClientCertificateValidation`) 거부, 인증서 미제시, 콜백 없는 OS 기본 검증의 거부가 모두 같은 사유로 계상된다. 리스너가 콜백이 없을 때 플랫폼 기본 판정 규칙(플랫폼이 보고한 `SslPolicyErrors` 없음 = 수락)을 그대로 대신 물으므로, 사유는 Windows(Schannel)·Linux(OpenSSL)에서 같다. 반면 클라이언트측 `server_certificate`는 **`RemoteCertificateValidation` 콜백이 거부를 결정한 경우에만** 나오고 콜백 없는 OS 기본 검증 거부는 `tls_handshake`다(양 플랫폼 동일). 시간 초과는 어느 쪽이든 `timeout`이며, mTLS 실패는 `client_certificate`와 `tls_handshake`를 함께 보아 집계한다.

`ActivitySource`는 아직 span을 만들지 않는다(핸드셰이크 구간은 히스토그램으로만 기록). 이름·버전 계약만 고정해 두었으므로, 소비자는 `ActivityListener`로 `Communication` 소스를 미리 등록해도 안전하다.

## 태그 규칙

- 키는 소문자 스네이크(`transport`, `session_id`, `reason`, `direction`, `action`) — 값은 소문자 점/밑줄 표기.
- `action` ∈ `drop` | `disconnect` — 리밋 초과 시 라이브러리가 실제로 한 일(`communication.rate_limit.rejected`). `reason`에 `rate_limit`이 추가되어 `communication.messages.dropped`에서도 같은 드롭을 센다.
- `transport` ∈ `tcp` | `rudp` | `ipc`. 세션·파이프라인이 모르는 커스텀 채널은 값을 비워 둘 수 있다(태그 생략).
- `session_id`는 **활성 세션에만** 붙는다 — 프로세스 전역 단조 증가 정수(`Session.SessionId`)의 문자열이며, 세션 종료와 함께 지표에서 사라진다. 이 값으로 시계열을 만들면 카디널리티가 세션 수에 비례하므로, 대시보드는 `transport`·`reason` 축으로 집계하고 `session_id`는 **단기 추적용**으로만 쓴다.
- `reason`은 enum 이름이 아니라 계약 문자열이다(위 표의 값). 알 수 없는 값이 오면 무시하지 말고 알람으로 승격한다.

## 구독 예시

```csharp
using System.Diagnostics.Metrics;

// MeterListener — 외부 의존성 없이 프로세스 내부에서 집계
var listener = new MeterListener
{
    InstrumentPublished = (instrument, l) =>
    {
        if (instrument.Meter.Name == "Communication")
        {
            l.EnableMeasurementEvents(instrument);
        }
    },
};
listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
{
    foreach (var tag in tags) { /* tag.Key == "transport" / "reason" / "direction" / "session_id" */ }
    // instrument.Name, value 로 누적
});
listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => { /* histogram */ });
listener.Start();   // 이미 만들어진 계측도 이 시점에 게시된다
```

- OpenTelemetry(.NET)에서는 `builder.AddMeter("Communication").AddSource("Communication")`로 붙인다.
- Unity는 `Meter`/`ActivitySource`가 **.NET Standard 2.1 프로필**에서 동작하는 런타임(.NET 6+ 기반 또는 Mono 6.12+ 계열)에서만 계측된다. 구독자가 없으면 계측 비용은 0에 가깝다.
- 리스너를 `Dispose`하면 이후 `Instrument.Enabled`가 다시 false가 되어 계측이 스스로 꺼진다.

## 읽기 전용 집계 (리스너 없이)

계측을 구독하지 않아도 세션·파이프라인에서 같은 값을 읽을 수 있다.

```csharp
public interface ISession : IDisposable
{
    long SentCount { get; }         // 기본 구현(DIM)은 0 — 커스텀 구현은 그대로 컴파일된다
    long ReceivedCount { get; }
    long SendFailedCount { get; }
    long DroppedCount { get; }
    long PendingMessages { get; }
    long PendingBytes { get; }
}
```

라이브러리의 세션(`TcpSession`·`RudpSession`·`IpcSession`)은 파이프라인 값을 그대로 반환하고, 파이프라인이 없으면 0이다. `MessagePipeline`에도 동일 이름의 속성과 `Transport`/`SessionId` 라벨이 있다(커스텀 세션이 계측에 이름을 붙이려면 두 값을 설정).

## 한계

- **RUDP 송신 바이트**: LiteNetLib은 실제 와이어 바이트(재전송·헤더 포함)를 노출하지 않는다. `payload.bytes_sent`는 파이프라인이 넘긴 **페이로드 길이**이며, 신뢰성 재전송·DTLS 레코드 오버헤드는 포함하지 않는다. `queue.pending_bytes{direction=send}`도 같은 이유로 예산 계상값(파이프라인 기준)이다 — [[../05-Decisions/0014-commercial-hardening-batch|ADR 0014]] R5.
- **`connect.attempts`는 클라이언트 커넥터 기준**이다. 서버는 수락 루프가 성공/거절을 각각 세므로 "시도" 개념이 없다(거절은 `connect.rejected`).
- `handshake.duration`은 벽시계(`Stopwatch`) 값이며, 실패한 핸드셰이크도 포함한다(실패율과 지연을 같이 보려는 의도).
- 계측은 **프로세스 전역**이다. 테스트·호스트가 여러 세션을 동시에 돌리면 값은 합산된다 — 세션별 분리에는 `session_id` 태그를 쓴다.

## 관련

- [[../03-Reference/Public-API|Public-API]] · [[../03-Reference/Configuration|Configuration]] · [[../02-Architecture/Pipeline|Pipeline]]
- [[../04-Guides/Getting-Started|Getting-Started]] — 재연결·관측 사용 예
- [[../05-Decisions/0014-commercial-hardening-batch|ADR 0014]] — 상용화 하드닝 배치(R5 바이트 예산 포함)
