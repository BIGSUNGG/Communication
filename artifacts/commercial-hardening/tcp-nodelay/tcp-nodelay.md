# TcpTransportOptions.NoDelay — 요구 동작 검증 증적

- 목표: `TcpTransportOptions.NoDelay`(기본 `true`) 옵션을 추가하고 `TcpConnector`·`TcpListener`가 연결·수락 소켓에 적용.
- 상태: **요구 동작이 이미 구현되어 있고 회귀 테스트도 존재**한다. 이번 턴 소스 변경은 없다(검증·증적만 수행).

## 1) 옵션과 적용 지점

| 항목 | 근거 |
| --- | --- |
| 옵션 정의, 기본값 `true` | `Source/Communication.Network.TCP.Shared/TcpTransportOptions.cs:29` — `public bool NoDelay { get; set; } = true;` (XML 주석: "Whether to disable Nagle's algorithm (TCP_NODELAY). Default true — the library already batches sends via coalescing…") |
| 연결 소켓 적용 | `Source/Communication.Network.TCP.Client/TcpConnector.cs:162` — `channel.Socket.NoDelay = effective.NoDelay;` (try 안에서 적용, 실패 시 연결만 실패 처리) |
| 수락 소켓 적용 | `Source/Communication.Network.TCP.Server/TcpListener.cs:277` — `client.NoDelay = options.NoDelay;` (apply 실패는 해당 연결만 닫고 수용 계속) |

## 2) 계약이 요구한 테스트 (이미 존재·통과)

`Test/Communication.Tests/TcpLoopbackTests.cs:163` `Connect_NoDelay_DefaultTrue_AndHonorsExplicitFalse`

```csharp
// No options → the default NoDelay (true) applies to both the connecting and accepted sockets.
var connector = new TcpConnector();
Assert.True(await connector.ConnectAsync("127.0.0.1", port));
await WaitUntilAsync(() => accepted.Count == 1);

Assert.True(((StreamByteChannel)connector.Channel!).Socket.NoDelay);
lock (accepted)
{
    Assert.True(((StreamByteChannel)accepted[0]).Socket.NoDelay);
}

// Explicit false → Nagle stays (OS setting).
var nagleConnector = new TcpConnector();
Assert.True(await nagleConnector.ConnectAsync("127.0.0.1", port, new TcpTransportOptions { NoDelay = false }));
Assert.False(((StreamByteChannel)nagleConnector.Channel!).Socket.NoDelay);
```

- 옵션 미지정 연결에서 **연결 소켓과 수락 소켓 모두** `Socket.NoDelay == true`를 실제 소켓에서 읽어 확인한다(계약 문구 그대로).
- 명시적 `false`가 OS 기본(Nagle 유지)으로 남는지도 함께 고정한다.

## 3) 옵션 문서 기록

| 위치 | 내용 |
| --- | --- |
| `Document/03-Reference/Configuration.md:26-32` | `## NoDelay (TCP)` 섹션 — 표(`NoDelay` · 기본 `true` · "라이브러리가 이미 coalesce로 송신을 묶으므로 Nagle은 중복 지연만 추가") + "`TcpTransportOptions.NoDelay`에 설정 — `TcpConnector`/`TcpListener`가 연결·수락 소켓에 적용. `false`면 OS 설정을 유지한다." |
| `Document/03-Reference/Public-API.md:50` | 옵션 블록에 `bool NoDelay; // TCP_NODELAY, 기본 true` |
| `Document/02-Architecture/Components.md:65` | `TcpTransportOptions` 항목에 `NoDelay`·`KeepAlive`·`MaxConnections` |
| `skills/communication-tcp/SKILL.md:165`, `:280` | 에이전트용 사용서 표/설명에 `NoDelay` 기본값과 coalesce 조합 근거 |
| `Document/_meta/Changelog.md:489` | `TcpTransportOptions.NoDelay` 추가(기본 `true`) 이력 |

## 4) 실행 증적

`receipts.txt` 기준(같은 디렉터리):

- `dotnet build Communication.sln -c Release --no-incremental` → 경고 7 / 오류 0 (모두 기존 SYSLIB0057·CS8602)
- `dotnet test --filter "FullyQualifiedName~TcpLoopbackTests"` → **통과 13 / 실패 0**, 그중 `Connect_NoDelay_DefaultTrue_AndHonorsExplicitFalse` `outcome="Passed"` (원시 trx: `tcpnodelay-results.xml`)
- `dotnet test Communication.sln -c Release` → **196 통과 / 0 실패**
