# 세션 미부착 파이프라인 송신 — 동기 throw 없이 예외 완료 Task 반환 (증적)

- 목표: `Session` 송신 경로에서 "파이프라인 미연결" 오류를 동기 throw 대신 **예외로 완료된 Task**로 반환해, 끊김 후 `SendAsync` 계약(예외 완료 Task, 동기 throw 아님)과 일치.
- 상태: 요구 동작은 이미 구현되어 있고 회귀 테스트도 존재한다(아래 근거). 이번 턴 추가 변경은 없다.

## 1) 코드 경로

`Source/Communication.Shared/Sessions/Session.cs`

```csharp
public Task SendAsync(object message, SendOptions? options)
{
    MessagePipeline? pipeline = GetLivePipeline();
    if (pipeline is null)
    {
        return Task.FromException(NoLivePipelineException());   // 113행: 동기 throw 아님
    }

    return pipeline.SendAsync(message, options);
}

public Task SendAndFlushAsync(object message, SendOptions? options = null, CancellationToken cancellationToken = default)
{
    MessagePipeline? pipeline = GetLivePipeline();
    if (pipeline is null)
    {
        return Task.FromException(NoLivePipelineException());   // 124행
    }

    return pipeline.SendAndFlushAsync(message, options, cancellationToken);
}
```

- `GetLivePipeline()`(216행)은 끊김이면 `null`, 아니면 `_pipeline`(미부착이면 `null`)을 돌려준다 — 예외를 던지지 않는다.
- `NoLivePipelineException()`(227행)은 끊김/미부착을 구분하는 `InvalidOperationException`을 **만들어 반환**할 뿐 던지지 않는다.
- `SendAsync(object)`(106행)는 옵션 없는 오버로드로 위임한다.
- 파생 전송 세션(TCP/IPC/RUDP)은 `SendAsync`를 재정의하지 않는다(`grep "override Task Send" Source/` 결과 0건) — 모든 전송이 같은 경로를 쓴다.

## 2) 계약이 요구한 테스트 (이미 존재)

`Test/Communication.Tests/SessionTests.cs`

```csharp
[Fact]
public async Task UnattachedSession_Send_FaultsTask_WithoutSynchronousThrow()
{
    var channel = new FakeByteChannel();
    using var session = new UnattachedTestSession(channel);

    // 호출 자체는 던지지 않고, 예외로 완료된 Task를 돌려준다.
    Task send = session.SendAsync("x");
    await Assert.ThrowsAsync<InvalidOperationException>(() => send);

    Task flush = session.SendAndFlushAsync("y");
    await Assert.ThrowsAsync<InvalidOperationException>(() => flush);

    Assert.False(session.IsConnected());
}
```

- 이 테스트는 **동기 throw를 실제로 검출한다**: `Task send = session.SendAsync("x");` 줄에서 예외가 나면 `Assert.ThrowsAsync`에 도달하지 못하고 테스트가 그 예외로 실패한다. 즉 구현이 동기 throw로 되돌아가면 이 테스트가 깨진다.
- 미부착 세션 더블: `Test/Communication.Tests/TestDoubles.cs`의 `UnattachedTestSession`(파이프라인을 붙이지 않은 채 생성).

## 3) 실행 증적 (원시 로그)

- `session-send.txt` — `dotnet test --filter "FullyQualifiedName~SessionTests"` → **통과 9 / 실패 0 / 전체 9**
- `sessiontests.xml` — 위 실행의 trx 원본. 해당 테스트 레코드:
  `testName="Communication.Tests.SessionTests.UnattachedSession_Send_FaultsTask_WithoutSynchronousThrow" ... outcome="Passed"`
- `full-suite.txt` — 전체 스위트 **196 통과 / 실패 0**

## 4) 이 동작이 들어온 커밋

- `2c9dc08` (2026-09-01) `fix(session): return faulted task instead of sync throw on unattached send`
  - `Source/Communication.Shared/Sessions/Session.cs`: `GetLivePipeline()`의 `?? throw new InvalidOperationException(...)` 제거, `NoLivePipelineException()` 도입(끊김/미부착 메시지 구분), 두 송신 경로 모두 `Task.FromException(...)` 반환 유지.
  - `Test/Communication.Tests/SessionTests.cs` + `TestDoubles.cs`: 위 테스트와 `UnattachedTestSession` 추가.
  - `Document/03-Reference/Public-API.md`, `Document/_meta/Changelog.md`: "끊김·Dispose·**파이프라인 미부착** 세션의 `SendAsync` / `SendAndFlushAsync`는 예외로 완료된 Task를 반환" 으로 런타임 의미 갱신.

## 5) 계약 대응 요약

| 계약 항목 | 근거 |
|---|---|
| 미부착 세션 송신이 동기 throw 하지 않음 | `Session.cs:113`, `:124` `Task.FromException`, `GetLivePipeline()`이 던지지 않음 |
| 예외로 완료된 Task 반환 | 위 두 경로 + 테스트가 `Assert.ThrowsAsync`로 확인 |
| `SessionTests.cs`에 해당 테스트 존재·통과 | `SessionTests.UnattachedSession_Send_FaultsTask_WithoutSynchronousThrow` → trx `outcome="Passed"`, 필터 실행 9/9 |
