# COM L 웨이브3 — COM-F08 스트리밍 채널 보고

- 브랜치: `feature/l3` (main v3.1.0 → **3.2.0**)
- 범위: 스트리밍 채널 하나. QoS·압축·IPC 설정은 건드리지 않았다.
- 커밋 접두: `feat(COM)-F08:` · 머지·태그·푸시 없음

## 결과 요약

| 게이트 | 결과 |
| --- | --- |
| build (`dotnet build Communication.sln -c Release`) | **경고 0 · 오류 0** |
| 전체 테스트 (`--no-build`) | **358 통과 / 0 실패 / 0 건너뜀** (직전 343 + 스트림 15) |
| 스트림 테스트 3회 연속 | **15/15 · 15/15 · 15/15** 실패 0 (429ms·412ms·437ms) |
| 되돌림 프로브 | 2건 모두 코드 경로가 실제로 일하고 있음을 확인(아래) |
| `git status` | 산출물 외 하네스 런타임 흔적 2건(`.crew/state/`, `.crew/audit/prune.jsonl`)만 미추적 — 저장소가 원래 추적하지 않던 경로다 |

## 공개 표면

```csharp
// MessagePipeline · Session
Task<IStreamHandle> OpenStreamAsync(string route, StreamOptions? options = null, CancellationToken ct = default);
event EventHandler<StreamOpenedEventArgs> StreamOpened;

public interface IStreamHandle : IDisposable
{
    int StreamId { get; } string Route { get; } bool IsOpen { get; }
    ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default);
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default);
    Task CompleteAsync();  void Abort();
}
```

새 타입: `StreamOptions`, `StreamAbortReason`(7사유), `StreamAbortedException`, `StreamOpenedEventArgs`, `LengthPrefixFramer.StreamFlag`/`FlagMask`, `LengthPrefixFrameReader.LastFrameIsStream`.

## 설계 요점

1. **새 프레이밍 없음** — 기존 길이 접두사 프레임의 길이 필드 비트 30이 스트림 표시(비트 31은 압축). 바디는 10바이트 헤더(`op`, 오프너 플래그, `int32` id, `int32` 인자, 선택 바디).
2. **id 공간은 방향별** — 오프너 플래그가 `_local`/`_remote` 사전을 고르므로 클라이언트/서버 역할·id 협상·충돌 해소가 필요 없다.
3. **크레딧 창 흐름 제어** — 수신 버퍼는 스트림당 `InitialWindowBytes` 상한, 소비분을 `Window` 프레임으로 반환. 창이 빈 송신자의 `WriteAsync`는 대기한다(백프레셔).
4. **와이어 게이트 공유** — 스트림 프레임 쓰기가 메시지 배치와 `SemaphoreSlim(1,1)`을 공유해 배치 중간에 끼지 않는다. 게이트는 스트림을 켤 때만 할당.
5. **기본 off · fail-closed** — `Streams=null`이면 와이어 바이트가 3.1.0과 동일하고 `OpenStreamAsync`는 `NotSupportedException`. 스트림을 끈 피어가 스트림 프레임을 받으면 `stream_unexpected` + `Error` 단절.
6. **상한·보안은 수신 측 강제** — `MaxStreamBytes`/`MaxTotalBytes`/`MaxConcurrentStreams`/`AllowedRoutes`, 없는 id로 온 `Data`는 `ProtocolError` 리셋(연결 유지).
7. **전송** — TCP·IPC 지원. `IMessageChannel`(RUDP)은 생성 시 `ArgumentException`(명시적 실패, 문서화).

## 스트림 테스트 15건 (`Test/Communication.Tests/StreamChannelTests.cs`)

| 테스트 | 고정하는 것 |
| --- | --- |
| `Options_StreamingIsOffByDefault` | 기본 `Streams == null` |
| `Default_MessageFrameBytesAreUnchangedByTheFeature` | 기본 경로 와이어 바이트가 기능 이전과 동일 + `NotSupportedException` |
| `StreamingEnabled_MessageFramesCarryNoStreamFlag` | 켠 상태에서도 메시지 프레임에 스트림 비트 없음 |
| `StreamingOff_InboundStreamFrameDisconnects` | 끈 피어의 스트림 프레임 → `Error` 단절(fail-closed) |
| `RoundTrip_OpensReadsAndHalfCloses` | 열기→쓰기→half-close→수신 0 |
| `Backpressure_SenderBlocksUntilTheReaderDrains` | 창이 차면 `WriteAsync` 대기, 소비 후 재개 |
| `Abort_ResetsThePeerStream` | `Abort()` → 상대 `StreamAbortedException` |
| `ManyConcurrentStreams_AllRoundTrip` | 동시 8스트림 라운드트립 |
| `MaxStreamBytes_OverLimitResetsFailClosed` | 상한 초과 → `TooLarge`(부분 적용 없음) |
| `RouteWhitelist_RejectsUnlistedRoute` | 화이트리스트 밖 라우트 → `RouteRejected` |
| `IdMisuse_DataForUnknownStreamIsReset` | 없는 id로 `Data` → `ProtocolError` 리셋 |
| `TooManyInboundStreams_ResetsWithTooManyStreams` | 동시 수락 상한 초과 → `TooManyStreams` |
| `MessageChannelPipeline_RejectsStreamingConfig` | RUDP 파이프라인 + `Streams` → `ArgumentException` |
| `Session_ForwardsOpenStreamAndStreamOpened` | `Session` 전달 표면 |
| `TcpTransport_StreamsOneMegabyteWhileMessagesStillWork` | 실제 TCP로 1MB 스트림 + 같은 세션 메시지 왕복 |

## 되돌림 프로브

1. **수신 분기 제거** — `MessagePipeline`의 `if (_frameReader.LastFrameIsStream)`를 무력화하고 재빌드 → 스트림 테스트가 통과하지 못한다. 첫 240초 창에서 `Backpressure_SenderBlocksUntilTheReaderDrains`가 10초 대기 한도에서 명시적으로 실패했고 나머지는 프레임을 메시지로 디시리얼라이즈하려다 완료되지 못했다(전체 600초 실행도 끝나지 않았다). = 스트림 분기가 실제로 프레임을 가르고 있다.
2. **플래그 마스킹 되돌림** — `LengthPrefixFrameReader`의 `header & ~LengthPrefixFramer.FlagMask`를 `~CompressedFlag`로 되돌리면 스트림 프레임의 길이가 비트 30을 포함해 1GB대로 읽힌다. 240초 창에서 완료된 5건 중 4건 실패(`Backpressure…`, `TcpTransport_StreamsOneMegabyte…`, `MaxStreamBytes_OverLimitResetsFailClosed`, `TooManyInboundStreams_…`) — 길이 마스킹이 스트림 프레임 해석의 전제다.

두 프로브 모두 백업에서 원복 후 재빌드(경고 0·오류 0)하고 전체 스위트 358/358 및 스트림 3회 연속 15/15를 다시 확인했다.

## 문서

- ADR `Document/05-Decisions/0017-streaming-channel.md` (결정 6건, 기각 대안, 비용·제약, 되돌림 근거)
- 가이드 `Document/04-Guides/Streaming.md` (지원 전송표·3단계 사용법·규약표·리셋 사유표·기본 off)
- `Document/03-Reference/Configuration.md` — `Streams` 행 + `StreamOptions` 절(7행 기본값)
- `Document/03-Reference/Public-API.md` — 스트리밍 절(시그니처·와이어·계약 8행)
- `README.md` — Streaming channel(3.2.0, opt-in)
- `Document/_meta/Changelog.md` — 3.2.0 항목
- `skills/communication-shared`(옵션 행·프레이밍 플래그·스트리밍 절·예외표·한계), `skills/communication-tcp`·`communication-ipc-stream`(지원 예제), `skills/communication-rudp`(미지원 명시)
- 버전 `3.2.0` — 8개 `Source/*/*.csproj` 전부

## 남긴 것

- RUDP 스트리밍은 의도적으로 미지원(명시적 `ArgumentException`) — 메시지 지향 채널에는 길이 접두사 프레임 헤더가 없다.
- 스트림 바이트에는 압축을 적용하지 않는다(압축은 메시지 프레임 플래그).
