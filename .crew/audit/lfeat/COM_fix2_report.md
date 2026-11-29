# COM L 웨이브2 — 리뷰 BLOCK 해소 (F1·F2)

- 브랜치: `feature/l2` (웨이브2 커밋 `c7f211e`/`ddfc9cd`/`733de43` 위)
- 리뷰: `.crew/reviews/lwave2-COM.md` BLOCK 2건
- 좌표사 결정: **코드를 계약에 맞춘다**(문서가 주장하던 보장을 코드가 실제로 지키도록)
- 커밋 접두: `fix(COM)-review:`
- ADR: `Document/05-Decisions/0016-qos-and-payload-compression.md` (A4·B5·비용 절 갱신)

## 결과 요약

| 항목 | 결과 |
| ------ | ------ |
| F1 공개 표면 | 변화 없음 — `PriorityLevels`/`PriorityAntiStarvationBurst` 기본값·의미 유지, 새 옵션 0개 |
| F1 동작 | 2수준 순서 **종전과 동일**, 단일 수준 단일 FIFO 그대로, 3수준 이상에서 중간 수준 굶주림 해소 |
| F1 상한 | 임의 수준 최악 대기 `(PriorityLevels-1) × burst + 1`건 (2수준이면 종전 `burst+1`) |
| F2 공개 표면 | 변화 없음 — `MaxDecompressedFrameBytes` 판정 기준만 "대여 버킷" → **실제 해제 바이트 수** |
| F2 경계 | 한도 1000: 1000 수용, 1001·1024 거부(fail-closed) |
| 빌드 | 경고 **0** · 오류 **0** |
| 전체 테스트 | **343건 통과, 실패 0** (직전 333 + F1 4 + F2 6) |
| `--filter MessageQueue` | **42건 통과, 실패 0** × 3회 연속 |
| 되돌림 프로브 | 2건 실시 — F1 3케이스·F2 2케이스가 되돌린 코드에서 실제로 실패 |
| git status | clean (tracked tree) |

## F1 — 우선순위 수준 간 라운드로빈

### 문제(리뷰 재현)

종전 `SendQueue`는 "가장 높은 비어있지 않은 수준"과 "가장 낮은 비어있지 않은 수준" 두 곳만 골랐다.

```csharp
int chosen = highest > lowest && _burst > 0 && _higherStreak >= _burst ? lowest : highest;
```

`PriorityLevels = 3`에서 최고 수준이 포화되면 중간 수준은 차례가 오지 않는다. 프로브(high 40·low 40·mid 2, burst 2): 낮은 수준 첫 서비스 3번째, **중간 수준 첫 서비스 61번째**, 총 85건. 문서가 보장하던 "저우선 최악 지연 N+1건"은 2수준에서만 참이었다.

### 구현 (`Source/Communication.Shared/Messages/MessagePipeline.cs`)

수준 배열을 **커서가 도는 링**으로 바꿨다. 꺼내기는 현재 커서에서 **아래로** 내려가며 비어있지 않은 첫 수준을 고르고(감싸 올라감), 그 수준에서 `burst`건까지 연속 서비스한 뒤 커서를 한 칸 내린다. 수준 `0`의 차례는 1건으로 끝나 최고로 되감긴다(수준 내부는 종전대로 FIFO).

```csharp
int chosen = -1;
for (int step = 0; step < _levels.Length; step++) {
    int i = (_cursor - step + _levels.Length) % _levels.Length;
    if (_levels[i].TryPeek(out _) || _levels[i].Count > 0) { chosen = i; break; }
}
...
if (_burst > 0) {
    _served++;
    if (_served >= _burst || chosen == 0) {   // 수준 0의 차례는 1건으로 끝나 최고로 되감김
        _cursor = (chosen - 1 + _levels.Length) % _levels.Length;
        _served = 0;
    }
}
```

- **왜 이 상한인가**: 어느 수준이 서비스되기 전까지 다른 수준들은 각자 최대 `burst`건을 내보낼 수 있고, 한 바퀴에 해당 수준보다 높은 수준 `levels-1`개가 있으므로 대기 상한은 `(levels-1) × burst`(앞) + `1`(자기 차례) = `(levels-1) × burst + 1`건이다. 2수준이면 `burst+1`로 종전 문서값 그대로다.
- **2수준 순서 보존**: 종전 2수준 테스트 `["blocker","high1","high2","low","high3","high4"]`(burst 2)가 그대로 통과한다. 수준 0 차례를 1건으로 끊는 규칙이 이 동등성을 만든다 — 단독 저우선 `blocker`가 먼저 있던 경우 수준 0 쿼터를 소진하지 않아, 고우선이 뒤늦게 들어와도 종전과 같은 지점에서 저우선이 나간다.
- **`burst = 0`(opt-out)**: 라운드로빈 **대신** 엄격 우선순위(최고 비어있지 않은 수준이 항상 이김). 저우선 굶주림은 앱의 명시 선택이며, 이 규칙도 3수준에서 테스트로 고정했다(`BurstZero_IsStrictPriorityForIntermediateLevelsToo`).
- **단일 수준**: `_levels.Length == 1`이면 스캔 없이 `_levels[0].TryDequeue` 단일 FIFO — 기본 경로 분기 1개, 추가 할당 0.
- **비용**: 꺼내기마다 최대 `levels`회 `TryPeek`(기본 1회). 카운터는 `_cursor`/`_served` 두 `int`로, 종전 `_higherStreak`를 대체한다.

### 검증 (F1)

| 테스트 | 고정하는 것 |
| -------- | ------------ |
| `MoreThanTwoLevels_ServeEveryLevelWithinTheRotationBound` (Theory: 3/2, 3/4, 4/1) | 3·4수준을 12건씩 포화시킨 뒤 **모든 수준의 첫 차례와 연속 차례 간격이 `(levels-1)×burst` 이내**임을 실측 |
| `BurstZero_IsStrictPriorityForIntermediateLevelsToo` | `burst = 0`이면 중간 수준도 최고 수준이 빌 때까지 나가지 않음(opt-out 규칙) |
| `AntiStarvation_ServesTheLowestLevelAfterTheBurst` (기존) | 2수준 순서 불변 — `["blocker","high1","high2","low","high3","high4"]` |
| `HigherPriority_LeavesFirst_AndSamePriorityStaysFifo` (기존) | 3수준에서 우선순위 순서 + 동일 우선순위 FIFO |
| `AntiStarvationDisabled_IsStrictPriority` (기존) | `burst = 0` 엄격 우선순위(2수준) |
| `DefaultSingleLevel_KeepsFifoOrder`, `DefaultsAreThePreQosBehavior` (기존) | 기본값·단일 FIFO 불변 |

## F2 — 해제 한도를 정확한 바이트 수로

### 문제(리뷰 재현)

종전 루프는 버퍼가 찼는지만 봤다.

```csharp
if (written == buffer.Length) { if (written >= limit) { /* bomb */ } ... }
```

`ArrayPool.Rent(1000)`은 **1024**짜리를 돌려주므로 한도 1000에서 1001~1024바이트 확장이 그대로 통과했고, 1025바이트부터 거부됐다. 경계가 "한도"가 아니라 "버킷 크기"였다.

### 구현

루프가 대여 배열 길이가 아니라 **한도로 자른 창**(`min(buffer.Length, limit)`)을 채우고, 창이 한도에 닿으면 1바이트 프로브로 "정확히 한도"와 "초과"를 구분한다. 버킷이 한도보다 작을 때는 종전대로 2배 성장하되, 성장 후 창을 다시 계산한다.

```csharp
int capacity = Math.Min(buffer.Length, limit);
...
if (written == capacity) {
    if (written >= limit) {            // 창이 한도에 닿음 → 정확히 한도인지 초과인지 프로브
        Span<byte> probe = stackalloc byte[1];
        if (brotli.Read(probe) > 0) { /* bomb: Reset + count */ }
        break;                          // 정확히 한도 — 부분 결과를 그대로 쓴다
    }
    int grown = (int)Math.Min((long)buffer.Length * 2, limit);
    ... rent/copy/return ...
    continue;                           // 새 버킷도 한도와 다시 비교
}
... brotli.Read(buffer.AsSpan(written, capacity - written))
```

판정 기준이 **실제 해제 바이트 수**가 됐다. 프로브는 `stackalloc` 1바이트로, 한도에 정확히 맞는 프레임(흔한 정상 경로)에 할당을 더하지 않는다.

### 검증 (F2)

| 테스트 | 고정하는 것 |
| -------- | ------------ |
| `DecompressedFrame_WithinTheLimit_IsAccepted` (1000/1000, 1024/1024, 4096/3000) | 한도와 정확히 같은 바이트 수 수용, 버킷 여러 개를 넘는 성장 경로 수용 |
| `DecompressionBomb_ClosesTheConnectionAndCountsTheDrop` (1000/1001, 1000/1024, 1000/64KB, 4096/4097) | 한도 초과 1바이트부터 fail-closed — `Error` 단절, `DecompressedReceiveCount = 0`, `DroppedCount = 1`, `ReceivedCount = 0` |

교체 전 테스트는 "한도 1024에 64KB" 하나뿐이라 버킷 정렬값만 봤다 — 리뷰가 지적한 구멍을 테스트가 그대로 비껴갔다.

## 문서 정정 — 최종 코드와 일치

| 문서 | 정정 내용 |
| ------ | --------- |
| `Document/05-Decisions/0016-...md` | A4 = 수준 간 라운드로빈(사이클 = 수준 0 1건 + 각 상위 수준 `burst`건, 상한 `(PriorityLevels-1)×burst+1`, 폐기한 "두 극단" 규칙과 61번째 서비스 실측), B5 = 실제 해제 바이트 수 기준(1000거부 1001~1024·수용 1000), 비용 절 = 가중 공정 큐 아님 |
| `Document/03-Reference/Configuration.md` | `PriorityLevels`, `PriorityAntiStarvationBurst`, `MaxDecompressedFrameBytes` 3행 + 마이그레이션 표 2행 |
| `README.md` | QoS 우선순위·역전 방지 불릿, 해제 폭탄 불릿 |
| `skills/communication-shared/SKILL.md` | 같은 3행(에이전트용 사용서) |
| `Document/02-Architecture/Pipeline.md` | QoS 요약·수신 압축 단계 문구 |
| `Document/00-AI/CONTEXT.md` | "역전 방지 버스트" → "수준 간 라운드로빈", 테스트 수 333 → 343 |
| `Document/_meta/Changelog.md` | 신규 절 "COM L 웨이브2 리뷰 BLOCK 해소 (F1·F2)", 기존 3.1.0 절의 F05 문단을 라운드로빈으로 정정 |

문서의 "저우선 최악 지연 N+1건"은 **2수준의 특수값**으로 남기고, 일반 상한 `(PriorityLevels-1)×N + 1`을 명시했다. "라운드로빈 대신 쓰는 규칙"으로 `burst = 0`(엄격 우선순위, 앱의 명시 선택)을 ADR·Configuration·SKILL에 문서화했다.

## 게이트

| 게이트 | 명령 | 결과 |
| -------- | ------ | ------ |
| 빌드 | `dotnet build Communication.sln -c Release` | 경고 0 · 오류 0 |
| 전체 테스트 | `dotnet test Communication.sln -c Release` | **343 통과 / 0 실패** (3회 연속, 47~67s) |
| 대상 테스트 ×3 | `dotnet test Test/Communication.Tests/Communication.Tests.csproj -c Release --no-build --filter MessageQueue` | **42 통과 / 0 실패** × 3회 |
| 되돌림 프로브 F1 | `MessagePipeline.cs`만 `git stash` 후 Theory 재실행 | 3케이스 실패 — 중간 수준 첫 서비스 18·25·15건(상한 4·3·8) |
| 되돌림 프로브 F2 | 같은 상태에서 `DecompressionBomb` Theory 재실행 | (1000/1001)·(1000/1024) 실패 — 단절이 일어나지 않음 |
| 복원 확인 | `git stash pop` 후 재빌드·재테스트 | 전부 재통과, `git status` tracked clean |

되돌림 프로브는 프로브 스크립트가 아니라 **실제 커밋 대상 코드**를 되돌려 확인했다(테스트는 그대로 둔 채 `MessagePipeline.cs`만 stash).

## 곁다리 수정 — 기존 테스트 레이스(게이트를 결정적으로 만들기 위해)

전체 테스트를 반복해 돌리면서 **이번 변경과 무관한 기존 테스트**가 간헐적으로 실패하는 것을 발견했다.

- 증상: `MessagePipelineSendRejectionTests.SendAsync_TransportRefusal_IsolatesMessage_KeepsSessionAlive` — 전체 스위트 8회 중 1회 실패(`Assert.IsType: Value is null, Expected: SendRejectedException`). 고립 실행 10회는 모두 통과 → 부하가 걸릴 때만 창이 열린다.
- 원인: 테스트 이벤트 핸들러가 `Interlocked.Increment(ref failures)` 를 `observed = e.Error` **앞에** 썼고, 대기 루프는 `failures` 만 보고 빠져나와 `observed` 를 읽었다 — 두 명령 사이 창에서 null 을 읽는다. 제품 코드가 아니라 테스트의 순서 버그다.
- 수정: 두 문장의 순서를 바꿔 `observed` 를 먼저 쓰고 카운터를 올린다(카운터의 `Interlocked` 가 release, 대기 루프의 `Interlocked.CompareExchange` 가 acquire 역할을 해 가시성이 성립). `Test/Communication.Tests/MessagePipelineTests.cs` 1줄.
- 사후: 전체 스위트 3회 연속 343/0 실패.
- **내 변경과 무관하다는 근거**: 이 파일은 이번 커밋에서 수정 전까지 손대지 않았고(`git stash` 로 HEAD 버전을 쓴 채 검증), 이 테스트는 기본 단일 수준 큐 경로(`_levels[0].TryDequeue`)를 지나가며, 실패 지점은 `SendFailed` 이벤트 순서다 — F1·F2 가 건드린 곳이 아니다.

## 남긴 것

- `DS_Communication/.crew/audit/lfeat/COM_wave2_report.md`(웨이브2 보고, `733de43`에 커밋됨)는 당시 산출물이라 "N+1·중간 수준"·버킷 기준 서술이 남아 있다. 이력 문서로 두고 고치지 않았다 — 현재 진실 공급원은 ADR 0016·Configuration·README·SKILL이며 모두 정정됐다.
- `.crew/audit/prune.jsonl`, `.crew/state/`는 코디네이터 런타임 산출물(이 작업 이전부터 untracked)로 손대지 않았다.
- 웨이브2 잔여 항목(RUDP/TCP/IPC QoS 노출, 가중 공정 큐 등)은 이번 BLOCK 해소 범위 밖이다 — ADR 0016 "비용" 절에 "가중 공정 큐 아님"으로 명시했다.
