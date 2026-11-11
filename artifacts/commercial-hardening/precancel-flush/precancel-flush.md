# SendAndFlushAsync — 이미 취소된 토큰은 큐잉 없이 즉시 취소 완료

- 목표: `SendAndFlushAsync`가 **이미 취소된 토큰**으로 호출되면 메시지를 송신 큐에 넣지 않고 즉시 취소 완료 Task를 반환한다.
- 상태: 동작은 이미 구현되어 있었고(`MessagePipeline.cs:129-136`), 계약이 요구한 회귀 테스트는 **없었다** — 이번 턴에 새로 추가해 통과시켰다. 제품 소스 변경 없음.

## 1) 구현 근거

```csharp
// Source/Communication.Shared/Messages/MessagePipeline.cs:129
public Task SendAndFlushAsync(object message, SendOptions? options = null, CancellationToken cancellationToken = default)
{
    if (cancellationToken.IsCancellationRequested)
    {
        // Already canceled — return canceled immediately, without enqueueing.
        return Task.FromCanceled(cancellationToken);
    }

    return SendAndFlushCoreAsync(message, options, cancellationToken);
}
```

`Task.FromCanceled`는 반환 시점에 이미 완료된 취소 Task이고, 이 분기에서 `EnqueueAsync`를 호출하지 않으므로 **큐 슬롯도 쓰지 않고 전선에도 아무것도 쓰이지 않는다**.

큐 적재 이후 취소는 별개 경로다: `SendAndFlushCoreAsync`(`:139-153`)는 `EnqueueAsync`가 끝난 뒤에야 호출자 토큰을 flush TCS에 등록하므로, 취소 토큰은 **flush 대기만** 끝낼 수 있다. 이 경계는 `Document/03-Reference/Public-API.md`와 `skills/communication-shared`에 이미 서술되어 있다.

## 2) 계약이 요구한 테스트 (이번 턴 추가)

`Test/Communication.Tests/MessagePipelineTests.cs:56` — `SendAndFlush_PreCanceledToken_CanceledWithoutQueueing`

```csharp
using var cts = new CancellationTokenSource();
cts.Cancel();

Task canceled = pipeline.SendAndFlushAsync("dropped", cancellationToken: cts.Token);

Assert.True(canceled.IsCanceled); // canceled at return — nothing was awaited or enqueued
OperationCanceledException thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
Assert.Equal(cts.Token, thrown.CancellationToken);

// Deterministic queue proof: the next send is the first and only frame on the wire, so the
// pre-canceled message left no queued item behind (no write, no occupied slot).
await pipeline.SendAndFlushAsync("after").WaitAsync(TimeSpan.FromSeconds(5));
byte[] written = Assert.Single(channel.Writes);
Assert.Equal("after", Encoding.UTF8.GetString(written, 4, written.Length - 4));
```

계약의 두 조항을 각각 고정한다:

| 계약 조항 | 검증 방식 |
| --- | --- |
| "TaskCanceled로 끝남" | 반환 즉시 `IsCanceled == true`, `OperationCanceledException.CancellationToken`이 전달한 토큰과 동일 |
| "메시지가 송신 큐에 들어가지 않음" | 취소 호출 뒤 **첫 전송이 유일한 프레임**임을 확인 — 큐에 남아 있었다면 `"dropped"` 프레임이 먼저/추가로 기록된다(시간 창에 의존하지 않는 결정적 확인) |

기존 테스트 공백: `grep SendAndFlushAsync` 기준 기존 테스트는 정상 전송·병합·실패·Dispose 경합만 덮었고, 사전 취소 토큰 경로는 전혀 덮이지 않았다(Changelog 과거 항목이 "회귀 테스트 포함"이라 적었지만 실제 테스트는 없었다 — 이번에 그 구멍을 닫음).

## 3) 음성 대조 — 테스트가 가드 제거를 실제로 잡는가

일회성으로 `SendAndFlushAsync`의 사전 취소 가드를 제거하고(=취소 토큰이 큐 적재 단계를 통과) 같은 테스트를 실행:

- 결과: **실패** — 취소 대신 `"dropped"` 프레임이 먼저 기록되어 `Assert.Equal() Failure: Strings differ`(`control-guard-removed.xml`)
- 복원: `git checkout` → `git diff -- Source` 0줄, 원복 상태에서 다시 통과

## 4) 실행 증적

- `new-test-results.xml` — 신규 테스트 1/1 통과.
- `control-guard-removed.xml` — 음성 대조(가드 제거 시 실패).
- `full-suite-results.xml` — 전체 **199 통과 / 0 실패**(198 + 신규 1), `Counters total=199 passed=199 failed=0`.
- `dotnet build Communication.sln -c Release --no-incremental` → 경고 7 / **오류 0**(모두 기존 SYSLIB0057·CS8602).
- `receipts.txt` — 위 명령·수치 요약.
