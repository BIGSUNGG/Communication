# TcpListener.Accepted — 수락 루프가 최신 구독자를 읽는지 검증

- 목표: 수락 루프가 `Accepted`를 **최신 이벤트로** 읽어, `Start()` 이후에 구독한 앱도 수락 채널을 받는다.
- 상태: 요구 동작은 이미 구현되어 있었고(`HandOff`가 수락마다 이벤트를 새로 읽음), 이번 턴에 **계약의 "추가" 항목을 채우는 새 회귀 테스트 2건**을 추가해 통과시켰다. 제품 소스 변경은 없다(두 테스트 모두 기존 구현 위에서 통과).

## 1) 구현 근거

| 항목 | 근거 |
| --- | --- |
| 수락마다 최신 구독자 읽기 | `Source/Communication.Network.TCP.Server/TcpListener.cs:427` — `HandOff`의 첫 줄 `Action<IByteChannel>? accepted = Accepted;` (주석: "Read the latest subscriber on every accept — subscribers added after Start still receive channels.") |
| 읽는 위치가 수락 시점 | `HandOff`는 평문 경로(`:348`)와 TLS 경로(`:416`) 모두에서 수락 직후 호출되므로 캡처는 `Start` 시점이 아니라 **수락 시점**이다 |
| 구독자 없음/핸들러 예외 | 구독자가 `null`이면 채널을 즉시 Dispose(누수 없음)하고 수락 계속, 핸들러 예외는 해당 채널만 Dispose 후 계속(`:428-441`) |
| 슬롯 등록 시점 | `TryTrack` 호출은 핸드오프 **이후** `:448`(앞선 444-447줄은 설명 주석) — 핸들러 안에서 만든 세션을 Stop 정리가 볼 수 있게 |

## 2) 테스트

기존(선행 구현 당시 추가된 것):

- `Test/Communication.Tests/TcpLoopbackTests.cs:206` `SubscribeAfterStart_ReceivesAcceptedChannels` — 평문 경로, 단일 수락.
- `Test/Communication.Tests/IpcStreamTests.cs:128` — IPC 형제 스택의 동일 계약.

**이번 턴 추가분(새 커버리지 2건):**

1. `TcpLoopbackTests.SubscribeBetweenAccepts_NextAccept_ReachesLateSubscriber` (`TcpLoopbackTests.cs:231`)
   - 첫 수락이 **이미 일어난 뒤** 새 구독자를 등록하고 두 번째 연결을 받는다 → 두 번째 수락도 최신 구독자에게 전달되는지 고정한다. "첫 수락에서 델리게이트를 캐시"하는 구현은 이 테스트에서만 실패한다(기존 테스트는 단일 수락이라 잡지 못함).
2. `TcpTlsTests.Tls_SubscribeAfterStart_ReceivesAcceptedChannel` (`TcpTlsTests.cs:156`)
   - `Start(ServerOptions(certificate))` 뒤에 구독하고 TLS 연결을 맺는다 → `HandOff`의 **TLS 경로(`:416`)** 도 최신 구독자를 읽는지 고정한다(기존 테스트는 평문 경로만 덮음).

## 3) 음성 대조 — 새 테스트가 실제로 회귀를 잡는가

일회성으로 회귀를 주입해 확인하고, 각 주입은 `git checkout`으로 즉시 되돌렸다(커밋하지 않음, `git diff -- Source` 0줄).

| 주입한 회귀 | 실행한 테스트 | 결과 |
| --- | --- | --- |
| `Start` 시점 스냅샷을 `HandOff`가 읽음(`_startupSubscriber`) | `SubscribeAfterStart` 필터(TCP·IPC 2건) | TCP **Failed** / `System.TimeoutException` (IPC Passed) — `control-stale-snapshot.xml` |
| 첫 수락에서 델리게이트 캐시(`_cachedAccepted ??= Accepted`) | `SubscribeBetweenAccepts` + `Tls_SubscribeAfterStart` | 새 between-accepts 테스트 **Failed**(10초 타임아웃), TLS 테스트 Passed — `control2-cached-delegate.xml` |

두 번째 대조가 핵심이다: 기존 테스트로는 잡히지 않던 "첫 수락 캐시" 회귀를 새 테스트가 검출하고, 단일 수락 TLS 테스트는 그 회귀와 무관하므로 통과한다 — 즉 새 테스트는 기존 테스트의 복제가 아니라 서로 다른 결함을 덮는다.

## 4) 문서 기록

- `Document/03-Reference/Public-API.md:31` — "`Accepted`는 수락 루프가 수락마다 최신 구독자를 읽는다 - `Start` 이후 구독자도 채널을 받는다."
- `Document/03-Reference/Public-API.md:218` — 이벤트 선언 주석 "최신 구독자".
- `skills/communication-tcp/SKILL.md:127` — "The **latest** subscriber is read on every accept — subscribing after `Start` still receives channels. An accepted connection with no subscriber is disposed immediately (no leak) and accepting continues."

## 5) 실행 증적

- `new-tests-results.xml` — `FullyQualifiedName~Subscribe` 필터 7/7 통과, 그중 이번 추가 2건 `outcome="Passed"`.
- `control-stale-snapshot.xml`, `control2-cached-delegate.xml` — 위 음성 대조 원시 결과.
- `full-suite-results.xml` — 전체 스위트 **198 통과 / 0 실패**(기존 196 + 신규 2).
- `dotnet build Communication.sln -c Release --no-incremental` → 경고 7 / **오류 0**(모두 기존 SYSLIB0057·CS8602).
- `receipts.txt` — 위 명령·수치 요약.
