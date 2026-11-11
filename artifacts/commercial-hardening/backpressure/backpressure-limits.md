# 수신/송신 백프레셔 한계 문서화 — 증적

- 목표: `IMessageChannel` 경로에서 핸들러가 밀릴 때 무엇이 상한이고 무엇이 상한 밖인지 기록. **코드 동작 변경 없음**.
- 계약: `MessageQueueOptions.cs`의 관련 XML 주석 + Document 볼트(`03-Reference/Public-API` 또는 `01-Overview/Feature-Spec`)에 한계 서술 존재.
- 상태: 문서만 변경(실행 코드 0줄). 소스 변경은 XML 문서 주석 7줄 추가.

## 1) 문서화한 내용 (사실 관계)

현재 구현을 먼저 확인하고 그대로 적었다:

| 축 | 실제 동작 | 근거 |
| --- | --- | --- |
| 송신 큐 점유 | `MaxPendingMessages`개까지 큐 적재, 그 이상은 `SendAsync`가 슬롯을 비동기 대기 | `MessagePipeline.cs:207` `_sendSlots.WaitAsync` |
| **송신 슬롯 대기자 수** | **상한 없음** — 세마포어는 점유만 제한하고 대기 호출자 수를 세지 않음. 대기 호출자도 자기 메시지를 보유하며 대기 자체에 타임아웃이 없음(취소 토큰만 유효) | 같은 위치에 대기자 카운터 없음 |
| 메시지 채널 수신 (`IMessageChannel`/RUDP) | 슬롯 대기분까지 `_pendingReceives`로 세어 상한에 포함, 초과 시 `FlowControl` **실패 폐쇄 단절**. 슬롯 획득은 `Wait(0)` — 전송 콜백이 블록되지 않음 | `MessagePipeline.cs:503`, `:573` |
| 수신 바이트 | `MaxPendingReceiveBytes`(기본 32MB) 초과 시 `FlowControl` 단절 | `MessageQueueOptions.MaxPendingReceiveBytes` |
| 바이트 채널 수신 (TCP/IPC) | 수신 루프가 슬롯 대기를 인라인으로 수행 → 동시 대기 1건, 피어는 읽지 않음으로 느려짐 | `EnqueueForDispatchAsync` remarks |
| 단절 시 보유 메시지 | 버려지고 **재전송 없음** | `RequestDisconnect(FlowControl, ...)` 경로 |

즉 목표 문장의 "슬롯 대기자가 무제한 누적"은 **수신측에서는 성립하지 않는다**(카운터로 상한, 초과 시 단절). 실제로 상한이 없는 축은 **송신 슬롯을 기다리는 호출자 수**이므로, 그 축을 명시적으로 기록하고 수신측은 "대기 대신 실패 폐쇄 + 보유분 폐기"로 적었다.

## 2) 반영 위치 (계약 대응)

| 위치 | 내용 |
| --- | --- |
| `Source/Communication.Shared/Messages/MessageQueueOptions.cs:32` (`MaxPendingMessages` `<remarks>`의 `<para>`) | "What the cap does not bound: the number of callers waiting inside a send for a free slot… no deadline of its own… a receive-side flow-control disconnect drops the messages it was holding — never retried" |
| `Document/03-Reference/Public-API.md:90` | "**대기자 수는 상한 밖**이다: … 생산자를 무제한으로 몰아넣는 앱은 자체 동시성 상한이나 취소 토큰으로 막아야 한다(대기 자체엔 타임아웃 없음). 수신측 상한 초과로 끊길 때 보유 중이던 메시지는 버려지고 재전송되지 않는다." |
| `Document/01-Overview/Feature-Spec.md:46` (F3-3) | 같은 한계를 기능 명세 표에 요약 |
| `skills/communication-shared/SKILL.md:81`, 표 `:121` | 에이전트용 사용서에 같은 한계(라이브러리 사용자가 밟는 지점) |
| `Document/_meta/Changelog.md` | 2026-11-11 항목 추가 |

## 3) 무변경 증명

- `git show 2834edc -- Source/Communication.Shared/Messages/MessageQueueOptions.cs` → 추가된 줄은 전부 `///` 주석(7줄)이며 실행 코드 변경 0줄.
- 그 외 파일은 `Document/`·`skills/` 마크다운.

## 4) 게이트

- 빌드: `dotnet build Communication.sln -c Release` → **오류 0, 경고 7**(모두 기존 SYSLIB0057·CS8602, 테스트/예제 코드)
- 테스트: `dotnet test Communication.sln -c Release` → 5회 중 4회 **196/196**; 1회는 **195/196**(일시적 실패 1건, 테스트 이름 미기록). 이후 3회 연속 전부 통과, 최종 실행 trx 보존: `final-run-results.xml`.
  - 원인 추정: 문서/주석만 바뀐 리비전이므로 동작 회귀가 아니며, 같은 스위트가 오늘 여러 번 196/196으로 통과했다. 재현되지 않아 실패 테스트를 특정하지 못했다(정직한 한계).
