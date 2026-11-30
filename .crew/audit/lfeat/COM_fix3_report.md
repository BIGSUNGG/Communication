# COM L Wave 3 — 리뷰 BLOCK 해소 보고 (F1·F2 + NOTE F3–F7)

- 대상 리뷰: `C:/Projects/DS/.crew/reviews/lwave3-COM.md` (VERDICT: BLOCK)
- 브랜치: `feature/l3` (기준 커밋 `804e892` feat(COM)-F08 스트리밍 채널 3.2.0)
- 결론: **BLOCK 2건은 코드로, NOTE 5건은 코드·문서로 닫았다.** 아래 게이트 전부 실측 통과.

## F1 — fail-closed 리셋이 상대에게 도착하지 않던 문제

**원인.** `StreamMultiplexer.OnData`가 받은 프레임의 오프너 플래그를 리셋에 그대로 되돌려 쓰고 있었다(`Source/Communication.Shared/Streaming/StreamMultiplexer.cs:305`, `:316`). 리셋의 플래그는 **그 리셋을 보낸 쪽**이 스트림을 열었는지인데, 되돌려 쓰면 상대는 자기 사전(`_local`) 대신 빈 사전(`_remote`)을 뒤져 리셋을 버린다. 그래서 수신 상한·화이트리스트 위반으로 수신 측이 스트림을 닫아도 **송신자의 `WriteAsync`는 예외 없이 매달렸다**(리뷰 PROBE_A2와 동일 형상).

**수정.**
- 좌표 오용 경로: `SendResetAsync(streamId, !opener, ProtocolError)` — 발신자 기준 플래그(`StreamMultiplexer.cs:305`).
- 상한 위반 경로: 핸들 기준 내부 오버로드 `SendResetAsync(handle, reason)`(`StreamMultiplexer.cs:316`, 정의 `:401`). `SendFrameAsync`가 `!handle.OpenedRemotely`로 플래그를 세우므로 `OnOpen` 거절 경로가 이미 쓰던 형태와 같다.
- `OnLocallyAborted`도 같은 오버로드로 통일(`:186`). 남은 `SendResetAsync(int, …)` 호출은 전부 거절된 `Open`(핸들 없음, `opener:false` 고정)이다.

**고정 테스트.**
- `ReceiverLimit_ResetsTheOpenerWriteFailClosed`(`Test/Communication.Tests/StreamChannelTests.cs:560`): 수신 측 `InitialWindowBytes=64`/`MaxStreamBytes=32`, 송신 측 `MaxChunkBytes=16`. 256바이트 write는 창(64)+읽기 크레딧(≤32)으로 절대 다 나갈 수 없으므로 상한이 반드시 먼저 걸린다 → 송신 측 `WriteAsync`가 `StreamAbortedException(TooLarge)`로 실패하고, 수신 측 스트림도 닫히며, **같은 연결로 메시지가 계속 오간다**(`SendAndFlushAsync("ping")` + `RecordingHandler`).
- `IdMisuse_DataForUnknownStreamIsReset`에 리셋 프레임의 플래그 바이트 검사 추가(`:420`) — 리셋 자체가 상대 사전에서 해석 가능한 형태인지 고정.

## F2 — 취소된 write가 크레딧을 태워 스트림이 영구 정지하던 문제

**원인.** `StreamHandle.WriteAsync`가 `AcquireCreditAsync` → `ReserveSend` 후 `SendDataAsync`를 부르는데, 스트림 프레임의 **와이어 게이트 대기**는 호출자 토큰을 쓴다(`StreamMultiplexer.SendFrameAsync`의 `_wireGate.WaitAsync(cancellationToken)`; 실제 채널 write만 `_transportToken`). 그 대기에서 취소되면 프레임은 와이어에 나가지 않았는데 크레딧·`_sentBytes`만 소모되어 창이 영구히 줄었다.

**수정.** 취소 예외에서 그 조각을 반납한다 — `Source/Communication.Shared/Streaming/StreamHandle.cs:96`(`RefundSend(chunk)`), 정의 `:406`(`_sendCredit += bytes; _sentBytes -= bytes;` + `_creditChanged.Signal()`). 실제 채널 write는 전송 토큰 전용이므로 호출자 취소는 "대기만 깬" 상태이고, 반납이 불변식("크레딧 = 실제 와이어에 나간 바이트")을 복원한다. 취소는 종전처럼 즉시 끝난다(전송 토큰을 기다리게 만들지 않는다).

**고정 테스트.** `CancelledWrite_KeepsTheCreditAndStaysWritable`(`StreamChannelTests.cs:612`): `InitialWindowBytes=16`에서 메시지 배치가 와이어 게이트를 잡게 하고(`BlockWrites()` + `BlockedWriteEntered` 신호) 16바이트 write를 취소 → `OperationCanceledException` → 게이트 해제 후 **같은 스트림의 재시도 write가 완료**되고 수신 측이 그 바이트를 그대로 읽는다. 테스트 더블에 게이트 점유 신호를 추가했다(`Test/Communication.Tests/TestDoubles.cs:47` `BlockedWriteEntered` — 기존 `WriteEntered`는 최초 write에서만 완료되어 재사용 불가).

## NOTE 처리

- **F3 (스트림별 옵션 무시)** — 계약을 새로 만들지 않고 **문서화**로 닫았다. 스트림별로 실제 적용되는 값은 `MaxStreamBytes`·`InitialWindowBytes`·`MaxChunkBytes` 셋이며, `MaxTotalBytes`·`MaxConcurrentStreams`·`AllowedRoutes`·`MaxRouteLength`는 수신 측·파이프라인 전역 정책이라 여는 쪽이 넘겨도 무시된다 — `Document/03-Reference/Configuration.md`(스트림별 재정의 절), `Document/03-Reference/Public-API.md`, `skills/communication-shared/SKILL.md`. 예외를 던지도록 바꾸지 않은 이유: 리뷰가 문서화 경로를 허용했고, 새 `ArgumentException` 계약은 이번 승인 범위 밖이다.
- **F4 (드롭 사유 오계상)** — `MessagePipeline.cs:797`: 판독기가 압축+스트림 플래그 충돌로 던진 `InvalidDataException`은 이제 `stream_protocol`로 계상된다(그 외 길이 거절은 종전대로 `frame_too_large`). 테스트 `ByteChannel_FlagsConflictFrame_RecordsStreamProtocolReason`(`Test/Communication.Tests/CommunicationMetricsTests.cs:253`) 추가. `Document/03-Reference/Observability.md` 사유 목록에 `stream_unexpected`·`stream_protocol`을 채우고 `frame_too_large` 설명을 정정했다.
- **F5 (Changelog 수치·서술)** — `Document/_meta/Changelog.md` 3.2.0 항목을 실측으로 정정: 357→**358**(343+15), 되돌림 (1)은 **11/15 탐지**(8 실패 + 3 교착, 890초 중단)이고 `MessageChannelPipeline_RejectsStreamingConfig`는 이 되돌림에서도 **통과**하므로 실패 목록에서 제거, 되돌림 (2)는 **10/15 탐지**(8 실패 + 2 교착) — "전 케이스 단절" 과장 삭제. 이번 수정 웨이브 항목을 새 섹션으로 추가했다.
- **F6 (죽은 코드)** — `StreamFrame.MaxBodyBytes` 삭제(정의 외 사용처 0 확인).
- **F7 (미독 버퍼 회계)** — `StreamMultiplexer.OnHalfClosed`에 주석 2줄(항목은 제거되지만 앱이 `Dispose`할 때까지 그 핸들의 미독 바이트가 `MaxTotalBytes`에 계상된다). 코드 변경 없음.

## 게이트 (실측)

| 게이트 | 명령 | 결과 |
| --- | --- | --- |
| 빌드 | `dotnet build Test/Communication.Tests/Communication.Tests.csproj -c Release` | 경고 **0**, 오류 **0** |
| 전체 테스트 | `dotnet test Test/Communication.Tests/Communication.Tests.csproj -c Release --no-build` | **361 통과 / 0 실패 / 0 건너뜀** (44s) — 최종 트리에서 2회 연속, 수정 과정 포함 총 5회 동일 |
| 스트림 필터 3회 | `--filter "FullyQualifiedName~StreamChannelTests"` | **17/17 통과** ×3회 (681ms / 651ms / 686ms) |
| 작업 트리 | `git status --porcelain` | 커밋 대상만 남김(이전부터 untracked였던 `.crew/audit/prune.jsonl`·`.crew/state/` 제외) |

테스트 수 증가: 358 → **361** (F1 1 + F2 1 + F4 1).

관측된 1회 이상: 빌드 직후 이어진 전체 실행 1회가 `통과 269 / 전체 269 / 실패 0`으로 집계됐다(테스트 검색이 덜 된 형태). 같은 바이너리로 즉시 재실행한 뒤로는 줄곧 361이며 실패는 한 번도 없었다 — 빌드 산출물 교체 시점과 VSTest 검색이 겹친 것으로 보이나 원인을 확정하지 못했다. CI에서 총 건수도 함께 확인할 것을 권한다.

## 되돌림 프로브 (본 세션 실측, 수정 후 소스로 재확인)

| 되돌림 | 결과 |
| --- | --- |
| **F1**: `!opener` → `opener`, 상한 경로를 `SendResetAsync(streamId, opener, reason)`로 | **2/17 탐지** — `ReceiverLimit_ResetsTheOpenerWriteFailClosed`가 `TimeoutException`(write가 매달림), `IdMisuse_DataForUnknownStreamIsReset`가 리셋 플래그 검사에서 실패 |
| **F2**: `RefundSend(chunk)` 한 줄 삭제 | **1/17 탐지** — `CancelledWrite_KeepsTheCreditAndStaysWritable`가 재시도 write 타임아웃으로 실패(영구 정지) |

두 경우 모두 복원 후 17/17 재통과.

## 변경 파일

- `Source/Communication.Shared/Streaming/StreamMultiplexer.cs`, `StreamHandle.cs`, `StreamFrame.cs`
- `Source/Communication.Shared/Messages/MessagePipeline.cs`
- `Test/Communication.Tests/StreamChannelTests.cs`, `TestDoubles.cs`, `CommunicationMetricsTests.cs`
- 문서: `Document/_meta/Changelog.md`, `Document/04-Guides/Streaming.md`, `Document/03-Reference/Observability.md`, `Document/03-Reference/Public-API.md`, `Document/03-Reference/Configuration.md`, `Document/05-Decisions/0017-streaming-channel.md`, `README.md`, `skills/communication-shared/SKILL.md`

## 남은 위험 · 손대지 않은 것

1. **reviewer 서브에이전트 게이트를 돌리지 않았다.** 이 작업은 Orca 워커로 파견되어 "서브에이전트·헬퍼 워커 금지" 지침을 받았고, `AGENTS.md`의 리뷰 루프는 서브에이전트 호출을 전제한다. **코디네이터가 리뷰어 라운드를 돌려야 한다.**
2. F3은 계약 확장(예외) 대신 문서화로 닫았다 — "스트림별 옵션이 조용히 무시된다"는 동작 자체는 남아 있다(문서화된 동작).
3. `SendFrameAsync`의 게이트 획득 후 `_disposed` 조기 반환 경로는 예약된 크레딧을 반납하지 않는다(기존 동작, teardown 중에만 발생하며 그 스트림은 어차피 실패한다). 이번 범위에서 손대지 않았다.
4. 되돌림 프로브는 스트림 필터 기준이다. R1/R2 같은 프레이밍 전체 되돌림은 3.2.0 항목에 리뷰 실측치로 기록만 했다.
