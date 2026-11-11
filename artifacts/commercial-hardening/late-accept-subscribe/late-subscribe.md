# TcpListener.Accepted — 수락 루프가 최신 구독자를 읽는지 검증

- 목표: 수락 루프가 `Accepted`를 **최신 이벤트로** 읽어, `Start()` 이후에 구독한 앱도 수락 채널을 받는다.
- 상태: **요구 동작이 이미 구현되어 있고**, 계약이 요구한 회귀 테스트도 존재해 통과한다. 이번 턴 제품 소스 변경 없음. 추가로 그 테스트가 **실제로 그 회귀를 검출하는지** 음성 대조로 확인했다.

## 1) 구현 근거

| 항목 | 근거 |
| --- | --- |
| 수락마다 최신 구독자 읽기 | `Source/Communication.Network.TCP.Server/TcpListener.cs:427` — `HandOff`의 첫 줄 `Action<IByteChannel>? accepted = Accepted;` (주석: "Read the latest subscriber on every accept — subscribers added after Start still receive channels.") |
| 읽는 위치가 루프 안/수락 경로 | `HandOff`는 평문 경로(`:348`)와 TLS 경로(`:416`) 모두에서 수락 직후 호출되므로, 캡처는 `Start` 시점이 아니라 **수락 시점**이다 |
| 구독자 없음/핸들러 예외 처리 | 구독자가 `null`이면 채널을 즉시 Dispose(누수 없음)하고 수락 계속, 핸들러 예외는 해당 채널만 Dispose 후 계속(`:428-441`) |
| 슬롯 회수 | `TryTrack` 등록은 핸드오프 **이후**(`:445`) — 핸들러 안에서 만든 세션을 Stop 정리가 볼 수 있게 |

## 2) 계약이 요구한 테스트

`Test/Communication.Tests/TcpLoopbackTests.cs:206` `SubscribeAfterStart_ReceivesAcceptedChannels`

```csharp
listener.Start();
int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

// Subscribe after Start — reading the latest subscriber is what delivers the channel.
IByteChannel? acceptedChannel = null;
listener.Accepted += channel => acceptedChannel = channel;

Assert.True(await connector.ConnectAsync("127.0.0.1", port));
await WaitUntilAsync(() => acceptedChannel != null); // a stale-snapshot implementation would time out here
```

형제 스택 동일 계약: `Test/Communication.Tests/IpcStreamTests.cs:128` `SubscribeAfterStart_ReceivesAcceptedChannels`.

## 3) 음성 대조 — 테스트가 회귀를 실제로 잡는가

테스트가 통과한다는 것만으로는 "시작 시점 스냅샷" 회귀를 잡는지 알 수 없어, **일회성으로** 회귀를 주입해 확인했다(커밋하지 않고 `git checkout`으로 즉시 되돌림):

- 주입: `Start()`에서 `_startupSubscriber = Accepted;`로 캡처하고 `HandOff`가 그 값을 읽게 변경(= 목표가 금지하는 stale 스냅샷 구현).
- 결과: `TcpLoopbackTests.SubscribeAfterStart_ReceivesAcceptedChannels` → **Failed** / `System.TimeoutException : The condition was not satisfied in time.` (같은 실행에서 IPC 테스트는 무관하게 Passed)
- 되돌린 뒤: `git diff -- Source` 0줄, 기준선에서 다시 **Passed**.

원시 결과: `baseline-pass.xml`(정상 소스 2/2 통과), `control-stale-snapshot.xml`(주입 시 TCP 1건 실패).

## 4) 문서 기록

- `Document/03-Reference/Public-API.md:31` — "`Accepted`는 수락 루프가 수락마다 최신 구독자를 읽는다 - `Start` 이후 구독자도 채널을 받는다."
- `Document/03-Reference/Public-API.md:218` — 이벤트 선언 주석 "최신 구독자".
- `skills/communication-tcp/SKILL.md:127` — 에이전트용 사용서: "The **latest** subscriber is read on every accept — subscribing after `Start` still receives channels. An accepted connection with no subscriber is disposed immediately (no leak) and accepting continues."

## 5) 실행 증적

`receipts.txt` 기준:

- `dotnet test --filter "FullyQualifiedName~SubscribeAfterStart"` → 통과 2 / 실패 0
- 음성 대조 실행 → 실패 1 / 통과 1 (TCP만 실패)
- `dotnet test Communication.sln -c Release` → **196 통과 / 0 실패**
- `dotnet build Communication.sln -c Release --no-incremental` → 경고 7 / **오류 0** (모두 기존 SYSLIB0057·CS8602)
