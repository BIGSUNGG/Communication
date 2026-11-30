---
project: DS_Communication
type: guide
status: draft
tags: [guide, streaming]
updated: 2026-11-30
---

# 스트리밍 (Streaming) — 큰 페이로드 흘려보내기

메시지 큐를 거치지 않고 **바이트 스트림**을 흘려보내는 경로. 3.2.0(COM-F08)에서 추가. 결정 배경은 [[../05-Decisions/0017-streaming-channel|ADR 0017]].

## 언제 쓰나

- 파일·로그·대용량 버퍼처럼 **한 프레임 상한(기본 4MB)을 넘을 수 있는** 연속 데이터를 보낼 때.
- 생산자와 소비자 속도가 달라 **수신 측 메모리에 상한**을 두고 싶을 때(윈도우/백프레셔).
- 같은 연결에 일반 메시지도 계속 흐르게 두고 싶을 때(프레임 종류로 구분되므로 공존한다).

메시지 하나로 충분하면 **그냥 `SendAsync`를 쓴다.** 스트림은 그 위의 별도 계층이다.

## 지원 전송

| 전송 | 지원 | 비고 |
| --- | --- | --- |
| TCP (`TcpSession`) | ✅ | 바이트 스트림 + 길이 접두사 |
| IPC.Stream (Named Pipe · UDS) | ✅ | 동일 |
| RUDP (`RudpSession`) | ❌ | 메시지 지향 채널에는 프레임 헤더가 없다 — 옵션을 켜면 `MessagePipeline` 생성 시 `ArgumentException` (조용한 오염 없이 즉시 실패) |

## 1단계 — 양쪽에서 스트림을 켠다

```csharp
MessageQueueOptions options = new()
{
    Streams = new StreamOptions
    {
        // 라우트 화이트리스트를 두면 허용된 이름만 수락한다 (기본 null = 모두 허용)
        AllowedRoutes = new[] { "file", "logs" },
        MaxConcurrentStreams = 16,              // 이쪽이 동시에 수락하는 피어-발 스트림 수
        InitialWindowBytes = 256 * 1024,        // 스트림 1건의 수신 버퍼 상한(크레딧 창)
        MaxStreamBytes = 128L * 1024 * 1024,    // 스트림 1건 총 바이트 상한
        MaxTotalBytes = 64L * 1024 * 1024,      // 모든 스트림의 미소비 버퍼 합 상한
    },
};

listener.Accepted += channel => new TcpSession(channel, converter, session => handler, options);
using TcpSession client = new(connector.Channel!, converter, session => handler, options);
```

## 2단계 — 보내는 쪽

```csharp
using IStreamHandle stream = await client.OpenStreamAsync("file");

await stream.WriteAsync(header);                 // 조각 분할·크레딧 대기는 라이브러리가 한다
await stream.WriteAsync(largeBuffer);             // 창이 차면 여기서 자연히 감속한다
await stream.CompleteAsync();                     // 송신 방향만 닫는다(half-close)

// 상대가 보낸 응답을 계속 읽을 수 있다
int read = await stream.ReadAsync(response);
```

## 3단계 — 받는 쪽

```csharp
server.StreamOpened += async (_, e) =>
{
    // 수신 루프를 막지 않도록 즉시 Task로 넘긴다
    _ = Task.Run(async () =>
    {
        byte[] buffer = new byte[16 * 1024];
        while (true)
        {
            int read = await e.Stream.ReadAsync(buffer);   // 0 = 상대가 정상 종료

            if (read == 0) break;
            Consume(buffer.AsSpan(0, read));
        }

        await e.Stream.CompleteAsync();                    // 이쪽 송신 방향도 닫아 정리한다
    });
};
```

> `StreamOpened`는 **수신 루프에서** 호출된다. 핸들러에서 오래 블로킹하면 그 연결의 모든 메시지·스트림이 멈춘다. 읽기는 반드시 다른 태스크로 넘긴다.

## 규약 (알아야 하는 것)

| 항목 | 동작 |
| --- | --- |
| 순서 | 스트림 하나 안에서는 보낸 순서대로 도착한다 |
| 반쪽 닫힘 | `CompleteAsync()`는 송신 방향만 닫는다. `ReadAsync`가 0을 돌려주는 것은 **상대가 정상 종료**했고 버퍼도 다 읽었다는 뜻 |
| 중단 | `Abort()`(=`Dispose()` 중 미완료 스트림)는 양방향 리셋. 양쪽 대기·이후 호출이 `StreamAbortedException` |
| 정리 | `CompleteAsync` 후의 `Dispose()`는 프레임을 보내지 않는 로컬 정리다(상대는 이미 앎) |
| 동시성 | 방향별로 대기 1건 — 동시에 두 번 호출하면 `InvalidOperationException`(바이트 순서를 조용히 섞지 않는다) |
| 백프레셔 | 상대 창이 비면 `WriteAsync`가 기다린다. 취소 토큰으로 깨면 이번 호출은 **아무 바이트도 내보내지 않고** 그 조각의 크레딧도 그대로 남는다(스트림은 계속 쓸 수 있다) |
| 취소 | `Reset` 프레임의 사유를 `StreamAbortedException.Reason`으로 받는다 |

### 리셋 사유

| Reason | 의미 |
| --- | --- |
| `Aborted` | 상대(또는 내가) `Abort()` 했다 |
| `TooLarge` | 스트림 총 바이트 또는 미소비 버퍼 합 상한 초과 — **부분 적용 없이** 끊고, 그 리셋이 **송신자에게 도착해** `WriteAsync`가 `StreamAbortedException`으로 즉시 실패한다(조용히 매달리지 않는다) |
| `RouteRejected` | 라우트 화이트리스트에 없거나 라우트가 너무 길다 |
| `TooManyStreams` | 수신 측 동시 수락 상한 초과 |
| `ProtocolError` | 좌표 오용 — 없는 스트림 id로 온 `Data`. 헤더 불일치·압축+스트림 플래그 동시 사용은 리셋이 아니라 **단절**(`stream_protocol`)이다 |
| `WindowExceeded` | 창을 넘겨 보냈다(수신 버퍼 상한 위반) |
| `Disconnected` | 연결이 끊겨 모든 스트림이 실패했다 |

리셋 프레임의 **오프너 플래그는 그 프레임을 보낸 쪽**이 스트림을 열었는지를 뜻한다(내가 연 스트림에 대한 리셋은 `opener=false`). 그래서 상한 초과·화이트리스트 거절 같은 fail-closed 리셋도 상대가 자기 사전에서 스트림을 찾아 `Reason`을 읽을 수 있다.

## 스트림을 켜지 않으면

- `MessageQueueOptions.Streams`가 `null`(기본)이면 **와이어 바이트·동작이 3.1.0과 동일**하고 `OpenStreamAsync`는 `NotSupportedException`을 던진다.
- 스트림을 끈 파이프라인이 스트림 프레임을 받으면 `stream_unexpected` + `DisconnectReason.Error`로 단절한다(바이트를 메시지로 오독하지 않는다).

## 실행 가능한 검증

`dotnet run --project Sandbox/Chat.TCP -c Release -- --stream-selftest`는 라우트를 열어 256KB를 청크·윈도 경계 너머로 보내고, 하프클로즈한 뒤 에코를 바이트 단위로 비교한다(CI 실행). 메시지 경로만 재는 `--selftest`와 별개다.

## 관련

- [[../03-Reference/Public-API|Public-API]] — `OpenStreamAsync` / `IStreamHandle`
- [[../03-Reference/Configuration|Configuration]] — `StreamOptions` 기본값
- [[../04-Guides/Security|Security]] — 라우트 화이트리스트·크기 상한
- [[../05-Decisions/0017-streaming-channel|ADR 0017]]
