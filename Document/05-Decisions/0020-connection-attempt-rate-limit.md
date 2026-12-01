---
project: DS_Communication
type: decision
status: accepted
tags: [decision, rate-limit, security, transport, rudp, com-r4]
updated: 2026-12-01
---

# 0020 — 연결 **시도** 레이트 상한을 별도 축으로 둔다 (COM-R4)

- 상태: **채택(accepted)**, 3.4.3
- 날짜: 2026-12-01
- 관련: [[../03-Reference/Configuration|Configuration]], [[../03-Reference/Observability|Observability]], [[../03-Reference/Public-API|Public-API]], [[../04-Guides/Security|Security]], [[../01-Overview/Commercial-Risk-Scan|Commercial-Risk-Scan]], [[0018-rate-limit-and-circuit-breaker|ADR 0018]], [[0007-rudp-three-way-split-and-polling|ADR 0007]]

## 배경

R4(인증 전 자원 소모)의 남은 절반이 "연결 **시도 레이트**"였다. 3.4.2까지 RUDP 리스너에는 두 개의 상한만 있었다: 전역 동시 연결 수 `MaxConnections`(`RudpNetHost`의 슬롯 예약)와 주소당 동시 연결 수 `MaxConnectionsPerIp`(주소 부킹). 둘 다 **동시에 살아 있는** 연결만 센다.

그래서 연결→즉시 끊기를 반복하면 두 상한 아래에 머문 채로 예약·회수 경로만 계속 돌릴 수 있다. 한 사이클은 슬롯 예약(`RudpNetHost.cs:500`), 주소 부킹(`BookAddress`), 커넥트 요청 검증, 채널 생성·폐기(`ReleaseChannel`), 예약 반환(`ReturnReservedSlot`)을 모두 실행한다 — 상한이 허용하는 만큼의 CPU·할당·스레드 깨우기를 **초당 몇 번이든** 되풀이할 수 있었다. 0018이 연결별 **수신** 속도를 묶었지만, 연결을 맺는 **비용**은 여전히 묶여 있지 않았다.

핵심 판단: 이 축은 앱이 만들 수 없다. 거절이 의미를 가지려면 **슬롯 예약 전에** 일어나야 하는데, 그 지점은 LiteNetLib 콜백(`OnConnectionRequest`) 안이고 공개 API가 아니다. 앱 레벨 방화벽·프록시는 라이브러리 밖에서 같은 일을 하려면 전송 자체를 감싸야 하고, Unity 클라이언트가 섞인 배포에서는 현실적이지 않다.

## 결정

1. **새 옵션 하나만 추가한다: `RudpTransportOptions.ConnectionAttemptsPerSecond`(기본 `null` = 무제한).** 상한이 아니라 **빈도**다. 기본값을 낮게 잡지 않은 이유는 0018과 같다 — 3.4.2까지 이 제한이 없었으므로 기본 on은 기존 앱의 정상 재시도(짧은 간격의 재연결 루프)를 오탐한다. 0·음수·`NaN`·`Infinity`는 설정 시 거부한다.
2. **거절은 슬롯 예약·주소 부킹·핸드셰이크 **이전**에 한다.** `OnConnectionRequest`에서 주소를 정규화한 직후 게이트를 통과하지 못하면 `request.Reject()`하고 끝낸다. 거절된 시도는 슬롯을 잡지도, 주소 예산을 쓰지도, DTLS 핸드셰이크 스레드를 깨우지도 않는다 — "거절이 공격자에게 자원을 쓰게 하는" 형태를 피한다.
3. **토큰 버킷, 버스트 = `ceil(rate)`, 연속 충전.** 0018 결정 2와 같은 유도식이라 하위 1/s 미만 rate에서도 시도 1건은 통과한다. **고정 창 카운터를 쓰지 않았다** — 창 경계에서 2배 버스트가 가능해 상한의 의미가 흐려진다(0018과 같은 이유).
4. **주소별로 센다.** 전역 단일 버킷이면 한 호스트가 전체 시도 예산을 먹어 다른 피어의 재연결을 막는다. 주소 정규화는 `MaxConnectionsPerIp`와 같은 규칙(IPv4-mapped IPv6 → IPv4)을 쓴다.
5. **추적 주소 수를 4096으로 묶고, 넘으면 오버플로 버킷 하나를 공유한다.** 커넥트 요청의 출발 주소는 **인증 전 값**이라 신뢰할 수 없다. 주소마다 버킷을 만들면 스푸핑된 출발지 폭주가 그대로 메모리 고갈 벡터가 된다(0018이 표를 두지 않은 이유와 대칭). 표가 차면 새 주소는 공유 버킷으로 가서 **여전히 rate를 적용받는다** — 전면 차단(가용성 손실)도, 무제한 통과(상한 무력화)도 아니다.
6. **계측은 기존 사유 집합을 재사용한다.** `communication.connect.rejected{reason=rate_limited_per_ip, transport=rudp}`. 새 계측 이름·새 카운터를 만들지 않았다 — 소비자는 이미 `connect.rejected`로 거절을 세고 있고, 사유 문자열은 `Document/03-Reference/Observability.md`의 집합에 추가했다.
7. **클라이언트 재시도도 토큰을 쓴다.** 시도 1회 = 토큰 1개다(재시도 포함). 낮은 rate를 잡은 앱은 자기 재시도 루프로 스스로 잠길 수 있으므로, 기본값을 둔 것과 같은 이유로 이 상호작용을 문서(`Security.md`, `Configuration.md`)에 명시했다.
8. **시계는 주입 가능한 seam으로 둔다.** 게이트는 `Func<long>`(기본 `Stopwatch.GetTimestamp`)을 받아, 창 경과·회복을 가짜 시계로 결정적으로 검증한다. 실시간 회복은 통합 테스트 1건이 `Task.Delay`만으로 확인한다(가정: `Task.Delay`는 일찍 돌아오지 않는다).

## 대안 검토

- **고정 창(초당 카운터 리셋):** 경계에서 2배 버스트. 0018과 같은 이유로 기각.
- **전역 단일 버킷:** 구현은 더 작지만 한 호스트가 예산을 독점한다. 주소별이 같은 코드 크기(사전 하나)로 더 정확하다.
- **슬롯 예약 후 거절:** 예약·회수 경로를 이미 지난 뒤라 이 기능이 막으려는 비용을 그대로 쓴다. 기각.
- **기본값을 낮게(예: 10/s) 설정:** 기존 앱의 재연결 루프를 오탐하고 3.4.x 패치에서 동작을 바꾼다. 기각 — 기본 `null`, 앱이 켠다.
- **앱 레벨 방화벽/프록시:** 거절 지점이 라이브러리 내부 콜백이라 동등한 위치를 만들 수 없다. 기각.
- **`System.Threading.RateLimiting`:** `netstandard2.1` + 단일 의존성 제약(0018 결정 6과 같은 근거). 기각.

## 결과

- 보호는 **옵트인**이다. 켜지 않은 앱은 3.4.2와 동일하게 동작하고, R4는 여전히 앱 책임 항목으로 남는다(위험 스캔 R4 행에 그대로 표기).
- 주소 표 상한(4096)은 정밀도와 메모리의 교환이다. 4096개를 넘는 동시 출발지가 있는 환경에서는 새 주소들이 버킷 하나를 공유해 개별 rate가 아니라 합산 rate로 제한된다 — 상한은 유지되지만 공정성은 낮아진다.
- 검증: `AttemptRateGateTests` 5건(가짜 시계 — 버스트·초과 거절·1초 창 회복·주소별 독립·주소 폭주 시 표 상한) + `RudpPerIpCapTests` 2건(거절이 슬롯을 잡지 않음·실시간 창 회복). 되돌림 프로브 2종: 게이트 호출 비활성화 → 통합 테스트 198ms 실패, 토큰 리필 0 → 회복 테스트만 실패(거절 테스트는 통과).
- 계측·문서 동기화: `Configuration.md`(옵션 행), `Security.md`(상한 목록), `Observability.md`(사유 집합), `RUDP.md`·`skills/communication-rudp`(전송 가이드), `README.md`(자원 상한 목록), `Document/_meta/Changelog.md`.
