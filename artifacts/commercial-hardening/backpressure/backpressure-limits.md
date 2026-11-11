# 수신/송신 백프레셔 한계 문서화 — 증적

- 목표: `IMessageChannel` 경로에서 핸들러가 밀릴 때 무엇이 상한이고 무엇이 상한 밖인지 기록. **코드 동작 변경 없음**.
- 계약: `MessageQueueOptions.cs`의 관련 XML 주석 + Document 볼트(`03-Reference/Public-API` 또는 `01-Overview/Feature-Spec`)에 한계 서술 존재.
- 상태: 문서만 변경(실행 코드 0줄). 소스 변경은 XML 문서 주석 7줄 추가.

## 1) 문서화한 내용 (사실 관계)

현재 구현을 먼저 확인하고 그대로 적었다:

| 축 | 실제 동작 | 근거 |
| --- | --- | --- |
| 송신 큐 점유 | `MaxPendingMessages`개까지 큐 적재, 그 이상은 `SendAsync`가 슬롯을 비동기 대기 | `MessagePipeline.cs:207` `_sendSlots.WaitAsync` |
| **송신 슬롯 대기자 수** | **상한 없음** — 세마포어는 점유만 제한하고 대기 호출자 수를 세지 않음. 대기 호출자도 자기 메시지를 보유하며 대기 자체에 타임아웃이 없음 — **호출자 토큰으로도 끝낼 수 없음**(`SendAsync`엔 토큰 인자가 없고, `SendAndFlushAsync`의 토큰은 큐 적재 이후 flush 단계만 취소). 대기는 슬롯 확보·파이프라인 정지·Dispose로만 끝남 | 같은 위치에 대기자 카운터 없음 |
| 메시지 채널 수신 (`IMessageChannel`/RUDP) | 슬롯 대기분까지 `_pendingReceives`로 세어 상한에 포함, 초과 시 `FlowControl` **실패 폐쇄 단절**. 슬롯 획득은 `Wait(0)` — 전송 콜백이 블록되지 않음 | `MessagePipeline.cs:503`, `:573` |
| 수신 바이트 | `MaxPendingReceiveBytes`(기본 32MB) 초과 시 `FlowControl` 단절 | `MessageQueueOptions.MaxPendingReceiveBytes` |
| 바이트 채널 수신 (TCP/IPC) | 수신 루프가 슬롯 대기를 인라인으로 수행 → 동시 대기 1건, 피어는 읽지 않음으로 느려짐 | `EnqueueForDispatchAsync` remarks |
| 끊김 시 메시지 처리 | 슬롯을 얻지 못한 **그 메시지 1건만** 버려지고 `DroppedCount`에 계수, 재전송 없음. **이미 디스패치 큐에 들어간 메시지는 종료 드레인에서 계속 전달** | `MessagePipeline.cs:573-587`(드롭+계수+단절), `:672-693`(`DispatchLoopAsync` finally 드레인) |

즉 목표 문장의 "슬롯 대기자가 무제한 누적"은 **수신측에서는 성립하지 않는다**(카운터로 상한, 초과 시 단절). 실제로 상한이 없는 축은 **송신 슬롯을 기다리는 호출자 수**이므로, 그 축을 명시적으로 기록하고 수신측은 "대기 대신 실패 폐쇄 + 슬롯 미획득 1건 드롭, 큐 잔여분은 드레인 전달"로 적었다.

## 2) 반영 위치 (계약 대응)

| 위치 | 내용 |
| --- | --- |
| `Source/Communication.Shared/Messages/MessageQueueOptions.cs:32` (`MaxPendingMessages` `<remarks>`의 `<para>`) | "What the cap does not bound: the number of callers waiting inside a send for a free slot… a waiting send has no deadline of its own: the wait ends only when a slot frees, the pipeline stops, or it is disposed. SendAsync takes no CancellationToken, and SendAndFlushAsync's token cancels only the flush phase after the message is queued… A receive-side flow-control overflow drops only the message that could not obtain a dispatch slot (counted in MessagePipeline.DroppedCount) and then disconnects; messages already accepted into the dispatch queue are still delivered during the teardown drain. Nothing is retransmitted by the library." |
| `Document/03-Reference/Public-API.md:90` | "**대기자 수는 상한 밖**이다: … 생산자 동시성은 앱 책임. **대기 자체엔 타임아웃이 없고 호출자 토큰으로 끝낼 수도 없다** … 마감이 필요하면 `Task.WhenAny`로 대기를 포기해야 하며(전송 취소 아님). 수신측 상한 초과로 끊길 때 버려지는 것은 **슬롯을 얻지 못한 그 메시지 하나**뿐이며(`MessagePipeline.DroppedCount`에 계수, 재전송 없음) — 이미 디스패치 큐에 들어간 메시지는 종료 드레인에서 핸들러로 계속 전달된다." |
| `Document/01-Overview/Feature-Spec.md:46` (F3-3) | 같은 한계 + 끊김 시 "슬롯 미획득 1건만 드롭(`DroppedCount`), 큐 잔여분은 종료 드레인 전달"을 기능 명세 표에 요약 |
| `skills/communication-shared/SKILL.md:81`, 표 `:121` | 에이전트용 사용서에 같은 한계(라이브러리 사용자가 밟는 지점) |
| `Document/_meta/Changelog.md` | 2026-11-11 항목 추가 |

## 3) 무변경 증명

- `git show 22a0b02 -- Source/Communication.Shared/Messages/MessageQueueOptions.cs` → 변경된 줄은 전부 `///` XML 주석(교체·추가분)이며 실행 코드(선언·문장) 변경 0줄. `git show --numstat`으로 확인한 실행 코드 변경 수: 0.
- 그 외 파일은 `Document/`·`skills/` 마크다운.

## 4) 게이트

- 빌드: `dotnet build Communication.sln -c Release` → **오류 0, 경고 7**(모두 기존 SYSLIB0057·CS8602, 테스트/예제 코드)
- 테스트: `dotnet test Communication.sln -c Release` → 5회 중 4회 **196/196**; 1회는 **195/196**(일시적 실패 1건, 테스트 이름 미기록). 이후 3회 연속 전부 통과, 3차 정정 이후 재실행 trx 보존: `postfix-run-results.xml`(creation 2026-11-11T22:54:15+09:00, total 196 / passed 196 / failed 0).
  - 원인 추정: 문서/주석만 바뀐 리비전이므로 동작 회귀가 아니며, 같은 스위트가 오늘 여러 번 196/196으로 통과했다. 재현되지 않아 실패 테스트를 특정하지 못했다(정직한 한계).

## 5) 감사 정정 (2026-11-11, 2차)

초판은 "수신측 흐름제어 단절이 보유한 메시지를 버린다"고 적었는데 **틀렸다**. 코드 확인 결과:

- `DispatchLoopAsync`의 `finally`가 종료 시점에 `_receiveQueue`를 계속 꺼내 `DispatchInline`으로 전달한다(`MessagePipeline.cs:672-693`, 주석 "Messages that arrived just before the disconnect/stop are still delivered before the loop exits"). `MessagePipelineTests.ShutdownDrain_NeverHandsTheRawWrapperToTheHandler`가 `Assert.NotEmpty(handler.Messages)`로 이 동작을 고정한다.
- 실제로 버려지는 것은 **슬롯을 얻지 못한 그 메시지 하나**다 — 수신 raw 경로가 `ArrayPool` 반환 + `Interlocked.Increment(ref _droppedCount)` 후 `FlowControl` 단절(`MessagePipeline.cs:573-587`), 재전송 경로 없음.
- `DroppedCount`의 공개 의미도 "dispatch 전에 거부된 수신 메시지(over-limit·flow control·deserialize failure)"로 이미 문서화되어 있다(`skills/communication-shared/SKILL.md:100`).

따라서 6개 위치(XML 주석·Public-API·Feature-Spec F3-3·SKILL.md·Changelog·이 문서)를 모두 "슬롯 미획득 1건 드롭 + 큐 잔여분은 드레인 전달"로 정정했다.

## 6) 감사 정정 (2026-11-11, 3차 — 취소 토큰 주장)

2차 정정문이 "호출자 취소 토큰으로 대기를 끝낼 수 있다"고 적었으나 **공개 API와 모순**이었다(감사 지적, 코드로 재확인):

- `MessagePipeline.cs:126` `public Task SendAsync(object message, SendOptions? options = null)` — **토큰 인자 없음**, `Session.cs:106/108` 동일.
- `SendAndFlushAsync`는 `await EnqueueAsync(...)`(`:143`, 슬롯 대기 포함)가 **끝난 뒤** `:145-147`에서 호출자 토큰을 `flush` TCS에 등록한다 → 토큰은 flush 단계만 취소하고 슬롯 대기는 건드리지 못한다.
- 슬롯 대기 토큰은 파이프라인 내부 `_cts.Token`(`:207`)뿐 → 대기는 **슬롯 확보·파이프라인 정지·Dispose**로만 끝난다.

따라서 4개 위치(XML 주석·Public-API:90·SKILL.md:81·이 문서 §1)에서 "취소 토큰" 우회로를 지우고, 마감이 필요하면 `Task.WhenAny`로 **대기를 포기**하고 전송은 취소되지 않는다는 지침으로 바꿨다.
