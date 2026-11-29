# COM L 웨이브2 — F05 QoS 정책 · F06 페이로드 압축

- 브랜치: `feature/l2` (base `main` v3.0.0)
- 버전: **3.1.0**(추가형)
- ADR: `Document/05-Decisions/0016-qos-and-payload-compression.md`
- 커밋: `feat(COM)-F05:` / `feat(COM)-F06:` / 문서·보고 커밋

## 결과 요약

| 항목 | 결과 |
| ------ | ------ |
| F05 공개 표면 | `SendOptions.Priority`/`Category` + `MessageQueueOptions.PriorityLevels`/`PriorityAntiStarvationBurst`/`CategoryByteBudgets` — **새 타입 0개** |
| F05 기본값 | `PriorityLevels=1`, `CategoryByteBudgets=null` → **3.0.0과 동일한 단일 FIFO·무제한 예산** |
| F06 공개 표면 | `CompressionEnabled`/`CompressionThresholdBytes`(512)/`MaxDecompressedFrameBytes`(4MB) + `LastFrameCompressed`, 알림 카운터 2개 |
| F06 와이어 | 압축 플래그 = 길이 접두사 최상위 비트 → **기본 off에서 프레임 바이트 불변**(테스트로 고정) |
| 빌드 | 경고 **0** · 오류 **0** |
| 전체 테스트 | **333건 통과, 실패 0**(기존 316 + F05 8 + F06 9) |
| `--filter MessageQueue` | **32건 통과, 실패 0** × 3회 연속 |
| git status | clean |

## F05 — QoS(우선순위·전달 보장)

### 구현

`MessagePipeline`의 큐를 내부 `SendQueue`(수준별 `ConcurrentQueue<PendingSend>[]`)로 교체했다. `PriorityLevels = 1`이면 배열 길이가 1이고 `TryDequeue`는 단일 FIFO 그대로다 — 기본 경로의 동작·할당·지연에 변화가 없다.

- **우선순위**: `SendOptions.Priority`(기본 0, 높을수록 급함). `PriorityLevels = N`이면 큐가 가장 높은 비어있지 않은 수준부터 꺼내고 **같은 수준 안에서는 FIFO**를 유지한다. `Priority`가 `0..N-1` 밖이면 `EnqueueAsync`가 `ArgumentOutOfRangeException`으로 즉시 거부한다(기본 1단계에서 `Priority = 1`도 거부) — 조용히 무시하면 앱이 우선순위를 걸었다고 오해하기 때문이다. `MaxPriorityLevels = 16`은 수준 배열 할당을 유계로 둔다.
- **역전 방지**: `PriorityAntiStarvationBurst`(기본 16). 가장 높은 비어있지 않은 수준에서 N건 연속 서비스하면 그다음 1건은 **가장 낮은 비어있지 않은 수준**에서 꺼내고 카운터를 리셋한다. 저우선 지연 상한은 `N+1`건. `0`은 엄격 우선순위(굶주림 허용 — 앱의 명시 선택).
- **범주 예산**: `CategoryByteBudgets`(`{범주: 바이트}`, `init` 전용). `MaxPendingBytes`(ADR 0014 R5)의 예약→격리→반납 회계를 재사용하고 범주별 인터락 카운터만 얹었다. 초과 송신은 **대기가 아니라 격리** — `SendAndFlushAsync`는 `SendRejectedException`, 발사-망각 `SendAsync`는 그 메시지만 드롭(`dropped{reason=category_budget}`), 세션 유지. 반납은 송신 완료·격리·직렬화 실패·취소·전송 실패·Dispose 모든 경로에서 정확히 1회다. 무범주 메시지는 어느 범주 예산에도 걸리지 않는다.
- **비용**: 범주 예산을 켜면 프레임 길이를 미리 알아야 하므로 직렬화가 호출자 스레드로 올라온다(`MaxPendingBytes`와 같은 트레이드오프). 두 예산이 한 회계 경로를 쓰는 이유는 반납 누락 버그를 두 벌 만들지 않기 위해서다.

### 검증 (F05)

| 테스트 | 고정하는 것 |
| -------- | ------------ |
| `DefaultsAreThePreQosBehavior` | 기본값이 1단계·버스트 16·범주 null |
| `DefaultSingleLevel_KeepsFifoOrder` | 기본에서 20건 FIFO 그대로 |
| `HigherPriority_LeavesFirst_AndSamePriorityStaysFifo` | 우선순위 순서 + 동일 우선순위 FIFO |
| `AntiStarvation_ServesTheLowestLevelAfterTheBurst` | 버스트 2에서 `고,고,저,고,고` — 역전 방지 |
| `AntiStarvationDisabled_IsStrictPriority` | `burst = 0`이면 엄격 우선순위 |
| `CategoryBudget_RefusesOnlyTheOversizedCategory_AndReleasesOnSend` | 한 범주만 거절, 드레인 후 예산 해제 |
| `PriorityAboveTheConfiguredLevels_IsRejected` | 기본 1단계에서 `Priority=1` 거부 |
| `InvalidPriorityOptions_AreRejected` | `PriorityLevels` 0·17, 버스트 음수, 빈 범주 이름, 0 이하 예산 |

되돌림 프로브: F05 리팩터링은 기본 경로에서 큐 구현만 바꾸므로, 기존 `MaxPendingBytes` 테스트 15건(`MessageQueueBudgetTests` 등)이 **수정 없이 그대로 통과**한다 — 큐 교체가 예산 회계를 깨지 않았다는 증거다.

## F06 — 페이로드 압축(옵트인)

### 구현

압축은 **전송이 아니라 파이프라인 프레이밍**에 있다. 와이어는 여전히 `[int32 길이][바디]`이고, 압축 프레임은 그 길이의 **최상위 비트**(`LengthPrefixFramer.CompressedFlag = 0x8000_0000`)로 표시된다. 유효 길이는 최대 64MB이라 이 비트가 압축 안 한 프레임에 설 수 없다 — 그래서 기본 off에서 프레임 바이트가 3.0.0과 **완전히 같다**. 프레임 헤더 크기·매직·핸드셰이크 협상이 늘지 않는다.

- **알고리즘: BCL Brotli, `CompressionLevel.Fastest`.** `BrotliStream`은 `netstandard2.1`에 있고(`ZLibStream`은 2.1에 없다 — 이 라이브러리의 최소 TFM), 외부 의존이 0이다. `Fastest`는 게임 트래픽이 지연 민감이라 압축률보다 CPU·지연을 우선한 선택이다.
- **임계·선택 규칙**: `CompressionThresholdBytes`(기본 512) 미만은 압축을 **시도하지 않는다**(바이트·CPU 손해 0). 임계 이상이어도 결과가 원본보다 작지 않으면 원본을 쓴다(이미 압축된 바이너리가 커지는 것을 방지).
- **폭탄 방어**: 해제는 `MaxDecompressedFrameBytes`(기본 4MB = `DefaultMaxFrameLength`) 예산으로 `ArrayPool` 버퍼를 키우며 하고, 한도에 닿으면 1바이트 프로브로 "정확히 한도"와 "초과"를 구분한다. 초과는 부분 결과를 버리고 `reason=decompression_bomb` + `DisconnectReason.Error` **단절**(fail-closed) — 프레임만 드롭하고 세션을 살려두면 공격자가 반복 시도로 CPU를 태운다. 손상 스트림은 `decompression_error`로 같은 처리.
- **피어 계약**: 압축을 끈 파이프라인이 플래그 프레임을 받으면 바이트를 역직렬화하지 않고 `compression_unexpected` + `Error` 단절 — 조용한 데이터 손상을 만들지 않는다. `IMessageChannel`(RUDP) 경로는 파이프라인 프레임 헤더가 없어 생성 시 `ArgumentException`.
- **계측**: `communication.compression.sent|received|bytes_saved`, 파이프라인 `CompressedSendCount`/`DecompressedReceiveCount`, 리더 `LastFrameCompressed`.

### 벤치 (CPU·대역)

측정 환경: 이 머신, 저장소 밖 임시 콘솔(net10.0, `Communication.Shared` 참조), 합성 반복 JSON 페이로드, 와이어 바이트는 `IByteChannel` 구현(`CountingChannel`)으로 계수, 압축 µs는 `BrotliStream(Fastest)` 단독 왕복 중앙값(5회 × 표본).

| 페이로드 | 압축 off (B) | 압축 on (B) | 비율 | 압축 시도 | 압축 µs | 해제 µs |
| -------- | ----------: | ---------: | ---: | --------- | ------: | ------: |
| 64 B | 8,912,896 | 8,912,896 | 100.0% | 아니오 | — | — |
| 128 B | 8,650,752 | 8,650,752 | 100.0% | 아니오 | — | — |
| 256 B | 8,519,680 | 8,519,680 | 100.0% | 아니오 | — | — |
| 512 B | 8,454,144 | 1,835,008 | **21.7%** | 예 | 4.8 | 3.3 |
| 1 KB | 8,421,376 | 917,504 | **10.9%** | 예 | 5.7 | 4.6 |
| 4 KB | 8,396,800 | 233,472 | **2.8%** | 예 | 4.5 | 7.7 |
| 16 KB | 8,390,656 | 58,368 | **0.7%** | 예 | 7.5 | 23.6 |
| 64 KB | 32,770,000 | 56,500 | **0.2%** | 예 | 14.2 | 70.6 |

- **작은 페이로드 손해 없음(수치)**: 64·128·256B는 압축을 시도하지 않아 바이트가 **정확히 동일**하고 추가 CPU도 0이다. 이것이 임계 512B의 근거다.
- 512B에서 대역 **4.6배**, 4KB **36배**, 64KB **580배** 절감. 비용은 512B에서 ~4.8µs/메시지로, 지연 예산(수 ms)에 비해 무시할 수준이다.
- 64KB 행의 절대 바이트가 큰 것은 송신 건수를 500건으로 고정했기 때문이다 — 행 간 비교는 **비율**로 한다.
- 재현 절차: 임시 콘솔 프로젝트를 저장소 밖에서 `Source/Communication.Shared/Communication.Shared.csproj` 참조로 만들고, `IByteChannel` 구현으로 write 바이트를 계수하며 `MessagePipeline`에 `CompressionEnabled` off/on으로 같은 건수를 보낸 뒤, `BrotliStream(Fastest)` 단독 왕복 시간을 중앙값으로 잰다. (저장소에 벤치 프로젝트를 넣지 않았다 — 최소 변경.)

### 검증 (F06)

| 테스트 | 고정하는 것 |
| -------- | ------------ |
| `Defaults_AreOffWithTheDocumentedThresholds` | off·512·4MB 기본값 |
| `DefaultOff_WritesTheUncompressedFrameBytesUnchanged` | **되돌림 프로브**: off 프레임이 `{5,0,0,0,"hello"}` 바이트 그대로 |
| `AboveThreshold_RoundTripsCompressed` | 4KB 왕복 + 와이어 축소 + 플래그 세팅 + 양쪽 카운터 |
| `BelowThreshold_IsSentUncompressed` | 100B는 임계 미만 → 압축 안 함, 바이트 그대로 |
| `BudgetMode_StillCompressesPreSerializedPayloads` | 예산 모드(직렬화 선행) 경로도 압축 왕복 |
| `DecompressionBomb_ClosesTheConnectionAndCountsTheDrop` | 64KB→1KB 폭탄: `Error` 단절, 드롭 1, 수신 0 |
| `CompressedFlagWithCompressionOff_IsRejectedInsteadOfMisread` | 압축 off 피어가 플래그 프레임을 거부(역직렬화 시도 없음) |
| `MessageChannel_CannotEnableCompression` | `FakeMessageChannel` + 옵션 → `ArgumentException` |
| `ThresholdAndLimit_AreValidated` | 0·64MB 초과 검증 |

## 문서·패키지

- ADR `0016-qos-and-payload-compression.md` (결정·근거·벤치·비용/한계).
- `Document/03-Reference/Configuration.md` — 새 옵션 6행 + **3.1.0 마이그레이션·기본값 표**(호환성 계약 3항).
- `Document/03-Reference/Public-API.md` — `SendOptions` 필드, 파이프라인 카운터, `LastFrameCompressed`.
- `Document/03-Reference/Observability.md` — 압축 계기 3개, `dropped` 사유 3개 추가.
- `Document/02-Architecture/Pipeline.md` — 옵션 목록 + QoS/압축 단락(압축이 3단계 안에서 일어난다는 위치 명시).
- `Document/00-AI/CONTEXT.md` — 한 줄 요약에 3.1.0 QoS·압축, 테스트 수 333.
- `Document/_meta/Changelog.md` — 2026-11-30 항목.
- `README.md` — QoS 절·압축 절, 벤치 수치.
- `skills/communication-shared` — 옵션 표 6행, Known Limits 갱신; `skills/communication-rudp` — RUDP에서 압축 불가 명시.
- 버전: `Source/*/*.csproj` 8개 3.0.0 → **3.1.0**.

## 게이트

```text
dotnet build Communication.sln -c Release
  → 경고 0개, 오류 0개

dotnet test Communication.sln -c Release --no-build
  → 통과 333, 실패 0, 건너뜀 0

dotnet test Communication.sln -c Release --no-build --filter MessageQueue   (3회)
  → 통과 32, 실패 0  (× 3)

git status --short
  → (clean)
```

## 남긴 한계·후속 후보

- 역전 방지는 **버스트 상한**이지 가중 공정 스케줄링이 아니다(저우선 최악 지연 `burst+1`건). 가중 공정 큐가 필요하면 별도 ADR.
- 압축은 메시지 1건 단위다(프레임 경계 유지). 배치 전체 압축은 더 줄지만 수신 측 부분 처리·폭탄 한도 계산이 복잡해져 요구 범위 밖으로 두었다.
- `IMessageChannel`(RUDP) 경로는 압축 미지원 — 전송(LiteNetLib)이 자체 프레이밍을 한다.
- 임계·해제 한도는 파이프라인 생성 시 고정(런타임 변경 없음).
