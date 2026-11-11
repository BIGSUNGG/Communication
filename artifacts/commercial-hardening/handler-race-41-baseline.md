# MessageHandler 등록 경쟁 제거 — 계약 "기존 테스트 41개" 기준선 증적

- 기준 커밋: `e8830a0` (2026-09-01, `fix(handler): use ConcurrentDictionary to prevent registration race`)
- 생성 시점 HEAD: `1838b08`
- 기준선 산출: `git show e8830a0:<file>` 41개 `[Fact]/[Theory]` 속성 → 41개 테스트 메서드 (4개 클래스: FramingTests, MessagePipelineTests, SessionTests, TcpLoopbackTests)
- 실행: `dotnet test Test/Communication.Tests/Communication.Tests.csproj -c Release --filter "FullyQualifiedName~FramingTests|FullyQualifiedName~MessagePipelineTests|FullyQualifiedName~SessionTests|FullyQualifiedName~TcpLoopbackTests" --logger "trx;LogFileName=handler41.trx"`
- 결과(원시 trx 로그): 통과 81 / 실패 0 / 전체 81 — 위 41개 메서드가 전부 `outcome="Passed"` (아래 표의 trx 열: 매칭된 케이스 수, 판정)
- 원시 로그: `artifacts/commercial-hardening/handler41/handler41-results.xml` (dotnet test `--logger trx` 산출물 원본; `.trx` 확장자는 .gitignore 대상이라 동일 내용을 `.xml`로 보존)

| # | 클래스(e8830a0) | 메서드 | 현재 소스 위치 | trx 케이스 | 판정 |
|---|---|---|---|---|---|
| 1 | FramingTests | `FrameRoundTrip_WithOneByteReads` | Test\Communication.Tests\FramingTests.cs:20 | 1 | Passed |
| 2 | FramingTests | `TwoFramesInBuffer_SlicedConsecutively` | Test\Communication.Tests\FramingTests.cs:32 | 1 | Passed |
| 3 | FramingTests | `FrameLargerThanBuffer_GrowsAndRoundTrips` | Test\Communication.Tests\FramingTests.cs:46 | 1 | Passed |
| 4 | FramingTests | `ReadFrame_AtCleanEof_ReturnsEmpty` | Test\Communication.Tests\FramingTests.cs:59 | 1 | Passed |
| 5 | FramingTests | `EofMidHeader_Throws` | Test\Communication.Tests\FramingTests.cs:69 | 1 | Passed |
| 6 | FramingTests | `EofMidBody_Throws` | Test\Communication.Tests\FramingTests.cs:80 | 1 | Passed |
| 7 | FramingTests | `ZeroLengthFrame_Throws` | Test\Communication.Tests\FramingTests.cs:94 | 1 | Passed |
| 8 | FramingTests | `NegativeLength_Throws` | Test\Communication.Tests\FramingTests.cs:104 | 1 | Passed |
| 9 | FramingTests | `OverLimitLength_Throws` | Test\Communication.Tests\FramingTests.cs:116 | 1 | Passed |
| 10 | FramingTests | `WriteFrame_ProducesLittleEndianLengthPrefix` | Test\Communication.Tests\FramingTests.cs:325 | 1 | Passed |
| 11 | FramingTests | `WriteFrame_OverLimit_Throws` | Test\Communication.Tests\FramingTests.cs:338 | 1 | Passed |
| 12 | MessagePipelineTests | `Send_WritesLengthPrefixedFrames` | Test\Communication.Tests\MessagePipelineTests.cs:37 | 1 | Passed |
| 13 | MessagePipelineTests | `Send_CoalescesBatchIntoSingleWrite` | Test\Communication.Tests\MessagePipelineTests.cs:52 | 1 | Passed |
| 14 | MessagePipelineTests | `Backpressure_WaitsUntilSpaceFrees` | Test\Communication.Tests\MessagePipelineTests.cs:71 | 1 | Passed |
| 15 | MessagePipelineTests | `SendAfterDispose_Faults` | Test\Communication.Tests\MessagePipelineTests.cs:92 | 1 | Passed |
| 16 | MessagePipelineTests | `Receive_DispatchesMessages` | Test\Communication.Tests\MessagePipelineTests.cs:104 | 1 | Passed |
| 17 | MessagePipelineTests | `Receive_Eof_RaisesRemoteDisconnect` | Test\Communication.Tests\MessagePipelineTests.cs:119 | 1 | Passed |
| 18 | MessagePipelineTests | `Receive_CorruptFrame_RaisesErrorDisconnect` | Test\Communication.Tests\MessagePipelineTests.cs:138 | 1 | Passed |
| 19 | MessagePipelineTests | `HandlerException_IsIsolated_LoopContinues` | Test\Communication.Tests\MessagePipelineTests.cs:210 | 2 | Passed |
| 20 | MessagePipelineTests | `Start_Twice_Throws` | Test\Communication.Tests\MessagePipelineTests.cs:278 | 1 | Passed |
| 21 | MessagePipelineTests | `SerializeFailure_FaultsFlushOnly_PipelineStaysConnected` | Test\Communication.Tests\MessagePipelineTests.cs:288 | 1 | Passed |
| 22 | MessagePipelineTests | `Send_EmptyPayload_FaultsFlushOnly_PipelineStaysConnected` | Test\Communication.Tests\MessagePipelineTests.cs:394 | 1 | Passed |
| 23 | MessagePipelineTests | `SerializeFailure_ReleasesSlot_BackPressureNotShrunk` | Test\Communication.Tests\MessagePipelineTests.cs:415 | 1 | Passed |
| 24 | MessagePipelineTests | `MessageChannel_SerializeFailure_FaultsFlushOnly_PipelineStaysConnected` | Test\Communication.Tests\MessagePipelineTests.cs:430 | 1 | Passed |
| 25 | MessagePipelineTests | `MessageChannel_SendEmptyPayload_FaultsFlushOnly_PipelineStaysConnected` | Test\Communication.Tests\MessagePipelineTests.cs:454 | 1 | Passed |
| 26 | MessagePipelineTests | `Dispose_WhileWriteGated_FaultsPendingFlush` | Test\Communication.Tests\MessagePipelineTests.cs:473 | 1 | Passed |
| 27 | MessagePipelineTests | `SendAndFlush_HonorsCancellationToken` | Test\Communication.Tests\MessagePipelineTests.cs:489 | 1 | Passed |
| 28 | MessagePipelineTests | `Receive_ZeroLengthFrame_RaisesErrorDisconnect` | Test\Communication.Tests\MessagePipelineTests.cs:529 | 1 | Passed |
| 29 | MessagePipelineTests | `Disconnect_StopsStandalonePipeline_FurtherSendsFault` | Test\Communication.Tests\MessagePipelineTests.cs:552 | 1 | Passed |
| 30 | MessagePipelineTests | `MessageChannel_SendAndFlush_RoundTripsWithOptions` | Test\Communication.Tests\MessagePipelineTests.cs:569 | 1 | Passed |
| 31 | MessagePipelineTests | `MessageChannel_SendFailure_RaisesErrorDisconnect` | Test\Communication.Tests\MessagePipelineTests.cs:585 | 1 | Passed |
| 32 | MessagePipelineTests | `MessageChannel_Receive_Dispatches` | Test\Communication.Tests\MessagePipelineTests.cs:605 | 2 | Passed |
| 33 | SessionTests | `NewSession_IsConnected` | Test\Communication.Tests\SessionTests.cs:24 | 1 | Passed |
| 34 | SessionTests | `Disconnect_RaisesLocalOnce_AndFaultsFurtherSends` | Test\Communication.Tests\SessionTests.cs:73 | 1 | Passed |
| 35 | SessionTests | `RemoteEof_RaisesRemoteDisconnect` | Test\Communication.Tests\SessionTests.cs:98 | 1 | Passed |
| 36 | SessionTests | `Dispose_CountsAsLocalDisconnect` | Test\Communication.Tests\SessionTests.cs:115 | 1 | Passed |
| 37 | SessionTests | `ThrowingDisconnectedSubscriber_DoesNotBlockOthers` | Test\Communication.Tests\SessionTests.cs:146 | 1 | Passed |
| 38 | TcpLoopbackTests | `Connect_SendEcho_Disconnect_RaisesReasons` | Test\Communication.Tests\IpcStreamTests.cs:82 | 1 | Passed |
| 39 | TcpLoopbackTests | `Connect_WithKeepAliveOptions_RoundTrips` | Test\Communication.Tests\TcpLoopbackTests.cs:124 | 1 | Passed |
| 40 | TcpLoopbackTests | `Connect_ToClosedPort_ReturnsFalse` | Test\Communication.Tests\TcpLoopbackTests.cs:226 | 1 | Passed |
| 41 | TcpLoopbackTests | `Connect_Cancelled_ThrowsOperationCanceled` | Test\Communication.Tests\IpcStreamTests.cs:195 | 1 | Passed |

- 현재 소스에 없는 메서드: 0 []
- 통과하지 못한 메서드: 0 []
- 계약 문구의 "41개"는 e8830a0 시점 `[Fact]/[Theory]` 개수이며, 당시 MessageHandler 전용 테스트 파일은 없었다(핸들러 회귀 테스트 3건은 같은 계열 후속 커밋에서 추가). 현재 스위트 전체는 196케이스.

## 41의 의미 (속성 수 vs 실행 케이스 수)
- `e8830a0` 시점 4개 파일의 `[Fact]` 39개 + `[Theory]` 2개 = **41개 속성 = 41개 테스트 메서드**.
- 그중 2개 `[Theory]`는 여러 케이스로 확장되므로, 위 필터 실행에서 위 41개 메서드에 매칭된 케이스는 41개보다 많다(아래 합계 43개, 전부 Passed).
- 따라서 "기존 테스트 41개 전부 통과"는 **41개 메서드 전부 Passed**로 읽는 것이 맞고, 41은 케이스 수가 아니라 메서드/속성 수다.
