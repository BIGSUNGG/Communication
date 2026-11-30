---
project: DS_Communication
type: decision
status: accepted
tags: [decision, rate-limit, circuit-breaker, transport, com-f09]
updated: 2026-11-30
---

# 0018 — 수신 레이트 리밋 · 재연결 서킷 브레이커 (COM-F09)

- 상태: **채택(accepted)**, 3.3.0
- 개정: **2026-12-01** (COM-SEC-002) — 압축 프레임 바이트 청구를 압축 길이 → **해제 후 길이**로 바꿈다(결정 1) — [[../_meta/Changelog|Changelog]]
- 날짜: 2026-11-30
- 관련: [[../03-Reference/Configuration|Configuration]], [[../03-Reference/Observability|Observability]], [[../03-Reference/Public-API|Public-API]], [[../04-Guides/Security|Security]], [[0007-rudp-three-way-split-and-polling|ADR 0007]]

## 배경

3.2.2까지 라이브러리에는 **연결별 수신 속도 제한이 없었다.** 있는 것은 RUDP 내부 로그 스로틀(`RudpNetHost`), RUDP의 `MaxConnectionsPerIp`·`MaxConcurrentHandshakes`, 그리고 TCP·IPC 리스너의 `MaxConnections`뿐이다. 즉 연결을 한 번 맺은 피어는 **큐 예산·프레임 상한**에만 걸릴 뿐, 초당 메시지 수나 바이트 수로는 제한되지 않는다. 버그 난 클라이언트 하나가 초당 수만 건을 보내면 그 연결의 디스패치 큐가 `MaxPendingMessages`/`MaxPendingReceiveBytes`까지 차고, 정상 피어의 지연이 함께 올라간다. 프레임 상한은 "한 건이 너무 큰" 경우를 막지만 "너무 잦은" 경우는 막지 못한다.

송신·재연결 쪽도 같은 구멍이 있다. `ReconnectPolicy`는 지수 백오프만 제공하므로, 이미 죽은 서버에 대해 앱이 `ConnectAsync`를 반복하면 `MaxAttempts`(기본 무제한)까지 계속 두드린다. 백오프는 간격을 늘릴 뿐 **아예 쉬게** 하지는 않는다.

요구(COM-F09)는 두 가지를 **기본 off**로 추가하라고 정했다: 연결별 수신 레이트 리밋(메시지/바이트 토큰 버킷, 드롭+계측 또는 단절 정책), 그리고 `ReconnectPolicy`와 조화를 이루는 서킷 브레이커(연속 실패 임계·쿨다운·반개방 프로브). 계측은 기존 `Meter("Communication")` 규약을 따르고, 보안 요구는 **fail-closed이되 정상 트래픽을 오탐하지 않는다**(버스트 허용)이다.

핵심 판단: 이 기능은 **라이브러리 소관**이다. 레이트 리밋을 앱이 직접 구현하려면 수신 경로(프레임 리더·압축·디스패치 큐) 안쪽에 손을 넣어야 하는데, 그 경로는 공개 API가 아니다. 반면 서킷 브레이커는 재연결 루프의 상태이므로 루프 소유자(라이브러리)가 들고 있어야 `ReconnectPolicy`와 모순되지 않는다.

## 결정

1. **수신 레이트 리밋은 파이프라인 입구에서 건다.** `MessageQueueOptions.ReceiveRateLimit`(기본 `null` = off)이 설정되면 `MessagePipeline`이 연결마다 토큰 버킷 두 개(메시지·바이트)를 갖고, **스트림 프레임 분기 이후·압축 해제/역직렬화 이전**에 검사한다. 바이트 비용은 **프레임 바디 길이**(4바이트 길이 접두 제외)다. 압축 프레임은 **해제 후 길이**로 청구한다(2026-12-01 개정, COM-SEC-002 — 아래).
   - **개정 사유:** 초기 결정은 압축 프레임을 압축 길이로 세고 "폭탄은 기존 해제 상한이 막는다"고 봤지만, 두 가지가 빠져 있었다. (a) `MaxDecompressedFrameBytes`는 **한 건**의 상한이라, 작은 프레임을 수천 번 보내면 합계 CPU는 무제한이다 — 레이트 리밋의 존재 이유(비용 제한)를 그대로 우회한다. 실측: 98B→512KB 브로틀리 프레임 200건이 압축 길이 기준으로는 버킷 안에 들어와 100MB를 해제했고 CPU 391ms를 썼다. (b) 청구서가 실제 비용(해제 바이트·CPU)과 다른 단위를 세면 한도를 정할 수 없다.
   - **개정 내용:** 수신 직후 압축 길이로 1차 확인하고(빠른 거부 유지), 해제 후 차액(`해제 길이 − 압축 길이`)을 추가 청구한다 → 한 프레임 청구액 = `max(압축, 해제)`. 해제 자체도 예산 안에서만 한다 — 해제 상한을 `압축 길이 + 남은 바이트 토큰`으로 잡으므로 예산을 넘는 출력은 해제 **도중** 중단되고 `reason=bytes`로 계상된다(`decompression_bomb`이 아니라 예산 초과 — 사유를 섞으면 계측이 거짓말한다). 같은 플러드의 수정 후: 2건만 해제(1MB, 78ms). **트레이드오프:** 압축이 잘 먹는 정상 피어는 이제 해제 후 크기로 과금되므로 `ByteBurst`를 해제 후 크기 기준으로 잡아야 한다 — 압축은 CPU·대역을 아끼는 수단이지 레이트 한도를 늘리는 수단이 아니다.
2. **버킷은 가득 찬 상태로 시작하고, 버스트가 곧 상한이다.** `MessageBurst`/`ByteBurst`가 0이면 초당 허용량에서 유도한다(`max(1, ceil(rate))`). 유휴 시간이 길어도 버킷은 상한을 넘지 않으므로, "오래 쉬었다가 몰아 보내기"가 무제한 버스트가 되지 않는다. 같은 이유로 **고정 창 카운터를 쓰지 않았다**(창 경계에서 2배 버스트가 가능하다).
3. **두 버킷 중 하나라도 모자라면 프레임 전체를 거부하고, 토큰은 하나도 소모하지 않는다.** 부분 소모는 거부된 프레임이 다른 버킷의 정상 트래픽을 잠식하는 결과를 낳는다.
4. **정책은 `Drop`(기본)과 `Disconnect`.** `Drop`은 그 프레임만 버리고 `communication.messages.dropped{reason=rate_limit}`로 계상하며 연결은 유지한다 — 정상 피어의 짧은 폭주를 세션 단절로 벌하지 않는다. `Disconnect`는 `DisconnectReason.RateLimit`으로 끊고(예외 포함), 같은 카운터에 `action=disconnect`를 붙인다. 단절은 **수신 루프를 멈추는 유일한 정책**이므로 앱이 명시적으로 고른다.
5. **스트림 프레임은 레이트 리밋에서 제외한다.** 스트림은 이미 수신 윈도우(크레딧)로 바이트가 제한되고, 메시지 레이트로 조각을 거부하면 `StreamHandle` 회계와 순서가 깨진다. 스트림을 켠 앱은 `StreamOptions`의 상한을 쓴다.
6. **`System.Threading.RateLimiting`은 쓰지 않고 토큰 버킷을 직접 구현했다.** 이 라이브러리의 `Communication.Shared`는 `netstandard2.1`이고 의존성이 `System.Diagnostics.DiagnosticSource` 하나뿐이다. 실측: `netstandard2.1` 프로젝트에서 `using System.Threading.RateLimiting;`은 `error CS0234: 'System.Threading' 네임스페이스에 'RateLimiting' 형식 또는 네임스페이스 이름이 없습니다`로 실패하고, `NETStandard.Library.Ref 2.1.0` 참조 어셈블리에도 해당 어셈블리가 없다. 즉 표준 라이브러리가 아니라 **NuGet 패키지**이며, 추가 의존성 금지 요구와 충돌한다. 필요한 것은 "초당 N개, 버스트 B" 두 개의 카운터뿐이므로 40줄짜리 버킷이 패키지·`RateLimitLease`·큐잉 추상화보다 작고 예측 가능하다.
7. **서킷 브레이커는 재연결 루프 안에 산다.** `ReconnectPolicy.CircuitBreaker`(기본 `null` = off)가 설정되면 `ReconnectingConnector`가 `FailureThreshold`(기본 5) 연속 실패 시 회로를 열고, `Cooldown`(기본 30초) 동안 **시도를 아예 시작하지 않는다**. 쿨다운이 끝나면 다음 루프가 **단 한 번의 반개방 프로브**를 보내고, 성공하면 회로를 닫아 `Reconnected`, 실패하면 다시 쿨다운을 시작한다. "동시 프로브 N개" 옵션은 두지 않았다 — 루프가 단일 비행이므로 프로브도 자연히 1건이다.
8. **브레이커는 `MaxAttempts`·백오프와 직교한다.** `Attempt`는 여전히 **실제로 시도한 횟수**만 센다(쿨다운 대기는 세지 않는다). 회로가 열려 있는 동안 루프는 `NextDelay` 대신 쿨다운을 기다리므로 두 대기가 겹치지 않고, `MaxAttempts`는 그대로 시도 횟수 상한으로 동작한다. 회로가 열린 상태는 `ReconnectPhase.CircuitOpen` + 남은 쿨다운(`ReconnectState.NextDelay`)으로 통지한다.
9. **계측은 기존 이름 규약(`communication.<영역>.<사건>`)을 따른다.**
   - `communication.rate_limit.rejected` — 태그 `reason`(`messages`\|`bytes`), `action`(`drop`\|`disconnect`), `transport`, `session_id`
   - `communication.reconnect.blocked` — 회로가 열려 **쿨다운에 들어간** 시도 1건당 1회(= 열림 1회당 1회), `transport`(커넥터에 전달된 경우). `MaxAttempts`로 그 자리에서 `Stopped`가 된 열림은 시작하지 못한 시도가 없으므로 계상하지 않는다 — 따라서 값은 `circuit_opened`와 같거나 작다.
   - `communication.reconnect.circuit_opened` — 회로가 열리거나 반개방 프로브 실패로 다시 열린 횟수
   기존 `communication.messages.dropped{reason=rate_limit}`도 함께 기록해 드롭 집계가 한 축으로 유지된다.
10. **기본값에서는 코드 경로·와이어·동작이 3.2.2와 동일하다.** `ReceiveRateLimit=null`, `CircuitBreaker=null`이면 버킷·브레이커 객체가 만들어지지 않고, 수신 루프는 `null` 검사 한 번만 한다.

## 대안과 기각 이유

| 대안 | 기각 이유 |
| --- | --- |
| `System.Threading.RateLimiting` 패키지 추가 | `netstandard2.1`에 인박스가 아니며(CS0234 실측), 추가 의존성 금지 요구에 위배. 필요한 기능(두 버킷, 버스트, 비대기 판정)은 40줄로 충분하고, 패키지의 큐·리스·파티션 추상화는 이 경로(수신 루프, 할당 최소화)에 맞지 않는다 |
| 고정 창(초당 카운터 리셋) | 창 경계에서 최대 2배 버스트가 가능해 "초당 상한"이 실제로는 지켜지지 않는다 |
| 누수 버킷(leaky bucket)만 | 버스트 허용을 표현하려면 결국 버킷 크기 파라미터가 필요하고, 토큰 버킷과 수학적으로 동등하다 |
| 소켓 수신 버퍼·`MaxConnections`로 대신 | 연결 수와 처리량은 다른 축이다. 한 연결의 폭주는 연결 수 제한으로 막을 수 없다 |
| 리스너 측 IP별 제한(TCP·IPC) | NAT·프록시 뒤 정상 클라이언트를 함께 벌하고, 이미 연결된 피어의 폭주는 막지 못한다. 연결별 제한이 계약 단위에 맞다 |
| 기본 `Disconnect` 정책 | 짧은 폭주(재연결 직후 재전송 등)로 정상 세션을 끊는다. 드롭+계측이 기본, 단절은 앱의 명시 선택 |
| 서킷 브레이커를 `Session`에 두기 | 세션은 끊김을 감지할 뿐 재시도 루프를 소유하지 않는다. 임계·쿨다운 상태는 재시도 주체(커넥터)에 있어야 한다 |
| 반개방 프로브 동시 N개 | 루프가 단일 비행이라 프로브도 1건이다. N개는 죽은 서버에 대한 부하만 늘린다 |
| 서킷 브레이커를 별도 옵션 트리로 | `ReconnectPolicy`가 이미 재시도 수열을 소유하므로 그 안에 두는 것이 조화의 최소 형태다(설정 한 곳) |

## 결과

- **얻은 것**: 연결별 수신 상한(메시지·바이트)과 그 정책 선택, 재연결 폭주에 대한 실제 휴지(쿨다운)와 반개방 프로브, 세 가지 신규 카운터, 그리고 **기본 off에서 와이어·동작 불변**. 공격적 피어는 자기 연결의 예산만 소모하고, 드롭은 계측으로 관측 가능하다.
- **비용**: 리밋을 켜면 프레임마다 `lock` 1회와 `Stopwatch.GetTimestamp()` 1회, 버킷 두 개의 실수 연산이 추가된다(프레임당 나노초 수준). 파이프라인마다 버킷 두 개(수십 바이트)를 잡는다. 브레이커를 켜면 루프가 쿨다운 대기를 한 번 더 갖는다.
- **제약**: (1) 리밋은 **프레임 단위**다 — 한 프레임이 부분적으로 수용되지 않는다. (2) 스트림 프레임은 제외되므로 스트림 트래픽 상한은 `StreamOptions`가 담당한다. (3) `transport` 태그는 커넥터 생성자에 전달했을 때만 브레이커 지표에 붙는다(커넥터는 전송을 모른다). (4) 회로는 **프로세스·커넥터 인스턴스 단위**이며 여러 커넥터가 상태를 공유하지 않는다. (5) 쿨다운 중에는 `NextDelay` 백오프가 진행되지 않는다 — 회로가 닫힌 뒤 첫 재시도는 다시 `NextDelay(0)`부터다.
- **롤백 프로브**: 기본 옵션에서 (1) 200건 폭주(리밋이 기본 on이면 파생 버스트 100에서 드롭이 시작되므로 그 두 배)가 전부 수용되고 `communication.rate_limit.rejected`가 0건이며 파이프라인의 리미터 필드가 `null`인지(`ReceiveRateLimitTests.DefaultOff_FloodIsAccepted_WithoutRateLimitInstrumentation` — 리밋을 기본 on으로 되돌리면 100건째부터 드롭되고 리플렉션 단언이 실패한다), (2) `ReconnectPolicy.Default`/새 정책의 `CircuitBreaker`가 `null`이고(`ReconnectPolicyTests.Default_IsTheDocumentedPolicy`) 브레이커 없이 백오프 일정대로 재시도하며 `CircuitOpen` 상태·재연결 지표가 0건인지(`CircuitBreakerTests.DefaultOff_RetriesOnTheBackoffSchedule_WithoutCircuitStates`) 테스트가 고정한다.

## 리뷰 후속 (2026-11-30)

Wave 4 리뷰(`.crew/reviews/lwave4-COM.md`)의 NOTE를 닫으면서 **계약 문언을 실측에 맞췄다**(결정·기본값·와이어는 불변):

- `communication.reconnect.blocked`는 "회로 때문에 시작하지 못한 시도"가 아니라 위 9항의 정의(쿨다운 진입 1회당 1회, `MaxAttempts` 종료 열림 제외)로 고정했다. 종전 문언은 값이 항상 `circuit_opened`와 같다는 오해를 낳았다 — 실제로는 `MaxAttempts`로 루프가 끝난 열림이 빠져 작을 수 있다(`MaxAttempts_StopsOnTheOpeningFailure_WithoutCountingABlockedAttempt`).
- `ReconnectPhase.CircuitOpen`의 `ReconnectState.Reason`은 종전 항상 `Error`였으나 이제 쿨다운을 연 실패의 사유(`TimeoutException` → `Timeout`)를 담는다(`CircuitOpenState_ReportsTheFailureThatOpenedIt`).
- 바이트 버킷보다 큰 정상 프레임은 `Drop` 정책에서 영원히 거부된다는 함정을 Configuration·옵션 XML 문서에 명시했다.
- 커넥터 생성자 `(ReconnectPolicy? policy = null, string? transport = null)`는 **소스 호환·바이너리 비호환**이다 — 3.2.2로 컴파일한 어셈블리는 재컴파일해야 한다(Public-API·Changelog).
- 파생 버스트는 메시지·바이트 모두 `max(1, ceil(rate))`임을 테스트로 고정했다(두 축 동시 부분 소모 금지 포함).
