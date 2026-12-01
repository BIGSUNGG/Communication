---
project: DS_Communication
type: overview
status: draft
tags: [meta, changelog]
updated: 2026-12-01
---

# Changelog

Document vault 변경 기록 (코드 릴리스 노트 아님).

## 2026-12-01 — 위험 스캔 R24 서술·근거 정정(리스너 종료는 이미 대칭)

R24는 "`TcpListener.Dispose()`는 수용 세션을 남기고 `RudpListener.Stop()`은 전부 끊는다"를 `[해결]`로 표시했지만, 현재 코드는 `TcpListener.Stop()`이 수용 채널을 `StopAcceptedConnection`으로 정리한다(`Source/Communication.Network.TCP.Server/TcpListener.cs:171-226`, "Symmetric with RUDP" 주석). 즉 행의 문제 서술이 이미 사라진 상태를 현재형으로 적고 있었고, 인용(`TcpListener.cs:57-92`, `RudpNetHost.cs:127-160`)도 `Start` 구간·무관 구간을 가리켰다. 서술을 "과거 문제 + 제거 방식"으로 바꾸고 실제 위치로 인용을 고쳤다. 같은 점검에서 `[해결]` 39행의 `파일:줄` 인용은 전수 확인(존재·범위 초과 0)했다.

## 2026-12-01 — 위험 스캔 R10 근거 정정(연결당 선할당은 16KB)

`Document/01-Overview/Commercial-Risk-Scan.md`의 R10은 "세션당 수신 버퍼 64KB 선할당"의 해결 근거로 `LengthPrefixFrameReader.DefaultBufferSize = 64*1024`를 인용했지만, 파이프라인은 항상 `MessageQueueOptions.InitialReceiveBufferSize`(기본 16KB, `MessageQueueOptions.cs:24`)를 넘기므로(`MessagePipeline.cs:86`) 실제 선할당은 16KB이고 64KB 상수는 인자 생략 시 폴백이다. 행의 해결 상태는 유지하고 근거만 실제 경로로 고쳤다. 표본 대조에서 R20(축소 히스테리시스 `:369`)·R21(수신 버퍼 ArrayPool 대여 `RudpTlsChannel.cs:258`)은 서술대로 구현돼 있었다.

## 2026-12-01 — 위험 스캔 R34 재정정 기록(해결 표기가 문서에 안 붙었다)

`Document/01-Overview/Commercial-Risk-Scan.md`의 R34는 "바이트 채널 경로가 `MaxPendingReceiveBytes`를 계수하지 않는데 문서는 전 경로 상한으로 서술"을 `[해결]`로 닫았지만, 그 정정이 `Configuration.md`·`Pipeline.md`에는 반영되지 않아 두 문서가 다시 잘못된 서술을 갖고 있었다(같은 날 두 문서를 고쳤다). R34 행에 재정정 사실과 실제 회계 경로(`Source/Communication.Shared/Messages/MessagePipeline.cs:1135-1155`)를 남겨, 다음 스캔이 같은 항목을 다시 열지 않게 했다.

## 2026-12-01 — Pipeline.md 수신 바이트 예산 표기에 적용 범위 명시

`Document/02-Architecture/Pipeline.md:47`이 `MaxPendingReceiveBytes`를 범위 없이 "수신 바이트 예산"으로만 나열해, 바이트 스트림(TCP·IPC) 경로에도 걸린다는 오해를 남겼다(실제로는 원시 프레임 큐 경로 한정 — `Source/Communication.Shared/Messages/MessagePipeline.cs:1135-1155`). 같은 날 정정한 `Configuration.md` 서술과 맞추어 적용 범위를 한정하고 링크를 걸었다.

## 2026-12-01 — `MaxPendingReceiveBytes` 적용 범위 서술 정정

`Document/03-Reference/Configuration.md`의 `MaxPendingReceiveBytes` 행이 "바이트 스트림 채널(TCP·IPC)은 수신 루프가 디스패치를 인라인 대기하므로 큐 깊이가 1을 넘지 않는다"고 적었으나, 이는 `InlineDispatch = true`일 때만 참이고 **기본값은 `false`**다. 코드 확인: 바이트 회계 `_pendingReceiveBytes`(`Source/Communication.Shared/Messages/MessagePipeline.cs:66`)는 원시 프레임 큐 경로(`:1135-1155`)에서만 갱신되고, 바이트 스트림 경로(`:1125`)는 개수 상한만 적용한다. 실제 적용 범위와 남은 한계(기본 설정 TCP/IPC는 최대 `MaxPendingMessages`건 보유, 메모리는 프레임 크기 비례)를 문서에 적고, 바이트 스트림 경로에 바이트 예산을 적용하는 것은 미결정 변경으로 표시했다.

## 2026-12-01 — Getting-Started에 설치 절 추가

진입 가이드인 `Document/04-Guides/Getting-Started.md`가 곧바로 코드 예시(§1 Converter·Handler)로 시작해, 무엇을 설치해야 하는지가 빠져 있었다. §0을 추가해 패키지 6종 `dotnet add package` 명령·대상 프레임워크(`netstandard2.1`, `Source/Directory.Build.props:3`)·전이 의존(`Server`/`Client`→`.Shared`)·버전 고정 방법을 적고, 현재 게시 버전은 [Packages] 표를 기준으로 삼았다(IPC.Stream 3.x 미게시 주의 포함). 같은 파일의 남은 위키링크 9건도 마크다운 링크로 바꿨다(타깃 누락 0).

## 2026-12-01 — Implementation-Roadmap: UDS "추후" 표기 정정

`Document/02-Architecture/Implementation-Roadmap.md:31`이 "UDS는 필요 시 추후 전송으로 추가"라고 적고 있었으나, 3.0.0에서 Unix 도메인 소켓이 구현됐다(`Source/Communication.IPC.Stream/UdsListener.cs:45`, ADR 0015). 해당 문장을 현재 상태로 정정하고 남은 위키링크 6건을 마크다운 링크로 바꿨다(코드 블록 안 3건은 링크가 렌더되지 않으므로 "ADR 0005/0007/0013" 텍스트로). frontmatter `updated`도 2026-12-01로.

## 2026-12-01 — Audit-Full-Scan 3건 정정(낡은 스캔 수치)

`Document/01-Overview/Audit-Full-Scan.md`는 2026-09-09 스캔 기준이라 세 곳이 현재 코드와 어긋났다. ①`MessagePipeline`을 "최대 클래스(~600줄)"로 적었으나 실제 **1,760줄**(`Source/Communication.Shared/Messages/MessagePipeline.cs`) — 다음이 `RudpNetHost.cs` 818줄. ②"인증·권한·메시지 레벨 속도 제한은 앱 책임"에 연결 **시도** 레이트는 전송 계층 옵트인(`RudpTransportOptions.ConnectionAttemptsPerSecond`, ADR 0020)이 담당한다는 정정 추가. ③"IPC 전송(로드맵 이후) 보류"는 3.0.0에서 이미 구현(`Source/Communication.IPC.Stream/IpcListener.cs:33`, `UdsListener.cs:45`, ADR 0013·0015, CI `--selftest`/`--uds-selftest`). 항목은 지우지 않고 정정 표시로 남겼다.

## 2026-12-01 — PENDING ③(프레이머 경계 CTS) 전제 소멸 기록

`Document/00-AI/PENDING.md` ③은 "프레임이 읽기 경계를 넘을 때마다 linked CTS+타이머를 할당한다"는 전제로 보류돼 있었으나, 재사용 설계(R30)가 이미 구현돼 있어 전제가 성립하지 않는다(`Source/Communication.Shared/Framing/LengthPrefixFrameReader.cs:77-80`, `:274-296`, 재무장은 마감 종류가 바뀔 때만 `:215`). 일회용 프로브(2,000프레임·프레임당 읽기 68회) 실측: 기본 597.0 B/프레임, `FrameTimeout=5s` 578.4 B/프레임 — 마감 장치가 프레임당 할당을 늘리지 않는다. 항목은 지우지 않고 "전제 소멸(2026-12-01 실측)"로 정정하고, 왜 낡았는지와 남은 비용(페이로드·디코더 경로 ~600 B/프레임)을 함께 남겼다.

## 2026-12-01 — NuGet 게시 잡에도 실행 상한(15분)

`.github/workflows/nuget-publish.yml`의 `publish-shared`·`publish-tcp`·`publish-rudp`·`publish-ipc` 잡에 `timeout-minutes: 15`를 걸었다. 이 잡들은 `verify`가 끝난 뒤 `dotnet pack`과 `dotnet nuget push`만 하므로 테스트 스위트가 없지만, 피드가 응답하지 않으면 기본 360분까지 러너를 잡는다. YAML 파싱으로 다섯 잡 모두 상한(verify 20, publish 15)이 걸린 것을 확인했고, 스텝 수는 그대로(각 5개)다.

## 2026-12-01 — CI 잡에 `timeout-minutes: 20` 추가

`.github/workflows/ci.yml`의 `build-test`(ubuntu·windows 두 레그)와 `.github/workflows/nuget-publish.yml`의 `verify` 잡에 `timeout-minutes: 20`을 걸었다. 이 두 잡은 전체 스위트와 소켓을 여는 셀프테스트 5종을 돌리는데, 상한이 없으면 멈춘 소켓 테스트가 GitHub 기본값(360분)까지 러너를 잡는다. 로컬 전체 스위트가 약 1분이고 셀프테스트까지 몇 초이므로 20분은 정지 감지용 여유이고, 정상 실행 시간을 제약하지 않는다. YAML 파싱으로 두 잡의 스텝 수(각 10개)가 그대로임을 확인했다.

## 2026-12-01 — 트러블슈팅 가이드에 `connect.rejected` 사유 9종 표 추가

`Document/04-Guides/Troubleshooting.md`의 §3은 "대량 거절" 한 줄에 사유 5개만 나열해, 모니터링에 뜨는 나머지 4개(`dtls_handshake`·`key_mismatch`·`not_server`·`peer_credentials`)를 설명하지 못했다. 코드의 `RecordConnectRejected` 호출을 전수 확인해 9종 표(사유·발생 조건·코드 위치·운영자 조치)를 §3.1로 추가했다. 거절 **순서**도 함께 적었다 — `not_server`(진입 즉시) → `rate_limited_per_ip`(주소 예약 전) → `max_connections`/`max_connections_per_ip`(예약·슬롯 계상 직후, 즉시 반환) → `key_mismatch`(`AcceptIfKey` 실패 후 예약·슬롯 반환), TLS에서만 나오는 `handshake_limit`·`dtls_handshake`는 수락된 피어를 폐기한다. §3 표의 해당 셀은 새 표를 가리키게 바꿨다.

## 2026-12-01 — 표 안 위키링크 별칭 14건을 마크다운 링크로

볼트 표 행 안의 `[[경로|별칭]]`은 셀 구분자로 파싱돼 열이 밀리고(MD056/MD060) 비-Obsidian 렌더러에서 별칭이 별도 열로 보인다. 7개 문서의 14건을 `[별칭](상대경로.md)`로 바꿨다 — `Document/00-AI/CONTEXT.md:50`(2), `Document/01-Overview/Feature-Spec.md:68,69,70(2),106,110`, `Document/02-Architecture/Components.md:63`, `Document/02-Architecture/Overview.md:66`, `Document/03-Reference/Configuration.md:151`, `Document/03-Reference/Observability.md:34`, `Document/04-Guides/Security.md:46(2),48`. 상대 경로는 각 파일 위치 기준으로 계산했고 해석 스크립트로 미해결 0건을 확인했다. 셀 안의 열거형 `\|`(예: `DisconnectReason` 값 목록)는 그대로 둔다 — 이스케이프된 파이프는 셀을 나누지 않는다.

## 2026-12-01 — 주소별 연결 시도 레이트 상한 (3.4.3)

`RudpTransportOptions.ConnectionAttemptsPerSecond`(기본 null = 무제한, 기존 동작)를 추가했다. 동시 연결 수 상한은 짧은 폭주로 슬롯을 점유·회수시키는 공격을 막지 못한다 — 시도 레이트 축이 그 앞에서 거절한다. 버킷 테이블은 4096 주소로 상한을 두고 초과 주소는 공용 버킷을 공유한다(비인증 출발지 주소로 메모리를 소진시키는 벡터 차단). 결정 기록: `Document/05-Decisions/0020-connection-attempt-rate-limit.md`.

## 2026-12-01 — 최종3 감사 3건: TLS Stop 경합의 평문 유출, 타이머 상한 미검증, 레이트 리밋 바이트 캐스트

`C:/Projects/DS/.crew/audit/final3/COM/findings.md` 3건을 **3.4.2**로 반영했다. 새 공개 정적 속성 `MessageQueueOptions.MaxTimeoutLimit` 하나 외 시그니처 변경이 없고, 거부 조건만 늘어 패치다.

**COM-SEC-005(L) — TLS 리스너가 `Stop()` 경합에서 평문 채널을 넘겼다.** `TcpListener`의 accept 루프는 `options.Tls`와 `_activeServerCertificate`를 **한 조건**으로 묶어 검사했다(`TcpListener.cs:406`). `Stop()`은 `_options`를 비운 뒤 인증서를 `null`로 발행하므로(`TcpListener.cs:184`), 그 사이 accept된 연결은 TLS 분기를 타지 않고 `CreateTrackedChannel` + `HandOff`로 흘러 **평문 `StreamByteChannel`이 `Accepted`에 전달**됐다. 수정: `options.Tls`가 있으면 인증서를 따로 읽고, 없으면 `_connectionCount`를 되돌리고 소켓을 닫은 뒤 계속한다 — TLS로 설정한 리스너는 인증서가 사라진 순간부터 연결을 **닫기만** 한다(평문 유출 0). 테스트 `Tls_ActiveCertificateMissing_ClosesInsteadOfPlaintextHandOff`가 Stop이 발행하는 바로 그 상태(리플렉션으로 인증서만 `null`)에서 평문 연결이 EOF로 닫히고 `Accepted`가 0건임을 고정한다. 프로브: 수정을 되돌리면 그 테스트가 5초 읽기 타임아웃으로 실패한다(평문 채널이 열린 채 남음).

**COM-ARCH-024(S2) — 프레임/유휴 타임아웃 상한 미검증.** `FrameTimeout`/`IdleTimeout` setter는 음수만 거부했다. `uint.MaxValue - 1`ms(≈49.7일)를 넘는 값은 `LengthPrefixFrameReader.cs:286`의 `CancelAfter(limit)`에서 `ArgumentOutOfRangeException`으로 터졌고, 이 예외는 수신 루프의 오류 경로로 가 **그 연결이 `Error`로 단절**됐다(설정 한 번으로 전 연결이 시간 폭탄). 수정: `ReconnectPolicy.MaxDelayLimit`과 같은 방식으로 `MessageQueueOptions.MaxTimeoutLimit`(=`uint.MaxValue - 1`ms)을 추가하고 두 setter가 초과 값을 `ArgumentOutOfRangeException`으로 거부한다 — 잘못된 설정은 기동 전에 드러난다. 테스트 `MessageQueueOptions_Timeouts_RejectAboveTheTimerLimit`이 경계값 수용과 +1ms 거부를 양쪽 속성에 고정. 프로브: 상한 검사를 지우면 `No exception was thrown`으로 실패.

**COM-ARCH-025(S2) — 레이트 리밋 바이트 예산의 무검사 `(int)` 캐스트.** `AvailableBytes`가 `(int)Math.Floor(_bytes.Available)`이었고, `ByteBurst`/`BytesPerSecond`가 `int.MaxValue`를 넘으면 음수가 될 수 있었다. `MessagePipeline`은 그 값으로 압축 해제 상한(`프레임 길이 + AvailableBytes`)을 계산해 `MaxDecompressedFrameBytes`보다 작아지면 프레임을 `reason=bytes`로 드롭하므로, **압축 프레임 전량이 조용히 버려지는** 경로였다. 수정: 버킷 용량을 `int.MaxValue`로 클램프하고 `AvailableBytes`도 `int.MaxValue`에서 포화한다. **발견**: .NET Core 3.0+의 float→int 변환은 **포화**하므로(이 호스트 .NET 10에서 `(int)9.22E18` = 2147483647) 이 결함은 .NET 10에서 재현되지 않는다 — 래핑 변환을 쓰는 Mono/.NET Framework(Unity 타깃)에서만 음수가 된다. 그래서 프로브는 동작 테스트가 아니라 **버킷 용량 고정**이다: `ByteBudget_SaturatesAtIntMaxValue`가 `_bytes.Available == int.MaxValue`를 요구하고, 수정을 되돌리면 `Expected: 2147483647 Actual: 9.2233720368547758E+18`로 실패한다(동작 테스트 `HugeByteBurst_StillDecompressesFrames`는 .NET 10에서 수정 전에도 통과 — 래핑 런타임용 회귀 가드다).

검증: 빌드 경고 0/오류 0, 전체 스위트 **423/423**(기존 419 + 신규 4), 되돌림 프로브 3/3 실패 재현. 문서·README·스킬 2종(Shared·TCP)을 같은 회차에 동기화했고 8개 패키지 버전을 3.4.2로 올렸다(미게시). 커밋은 `fix(COM)-audit:` 한 건이며 `.crew/`는 커밋하지 않는다.

## 2026-12-01 — 최종2 감사 2건: RUDP TLS 시작 검증 없음, IPC 이름 잠금이 Unix에서 공개

`C:/Projects/DS/.crew/audit/final2/COM/findings.md` 2건을 **3.4.1**로 반영했다. 공개 API 시그니처는 그대로이고 기동 거부 조건만 늘어 패치다.

**COM-ARCH-019(S2) — `RudpListener.Start`가 TLS 객체 존재만 확인했다.** 서버에 `Tls`만 설정하고 `ServerCertificate`를 비우면 포트가 열렸고, 실패는 연결마다 `RudpDtlsHandshake`의 null 검사(`RudpNetHost.cs`의 `if (_tls is not null)` 판정)에서야 났다. 평문 기동을 막던 R3 가드는 `Tls != null`이면 통과하므로 이 조합을 못 걸렀다. 수정: `RudpListener.Start`가 R3 가드 직후·`RudpNetHost` 생성 **전에** 인증서를 검증하고 `InvalidOperationException`으로 거부한다 — `null`(“ServerCertificate is null”), `HasPrivateKey == false`(“no private key”), `NotAfter <= DateTime.Now`(“expired at …”). 소켓·폴링 스레드가 생기기 전이므로 **포트가 점유되지 않고 같은 리스너로 재기동**할 수 있다(TCP `TcpListener.Start`의 fail-closed 패턴과 동일). `RudpNetHost`의 판정도 `_tls is not null && (!_isServer || ServerCertificate is not null)`로 좁혔다. 테스트 5건: null·개인 키 없음·만료·재기동(포트 미점유)·`ServerStart_WithExpiredCertificate_RefusesToStart`(기존 클라 만료 거부 테스트를 대체 — 이제 만료 서버는 기동 불가라 그 경로가 public API로 도달 불가). 프로브: 가드 블록을 지우자 **5건 모두** `Assert.Throws() Failure: No exception was thrown`로 실패(수정 전 동작 재현).

**COM-SEC-004(Low) — IPC 이름 잠금이 Unix에서 타 계정에 노출·선점 가능했다.** `IpcListener.ClaimPipeName`이 `%TEMP%/ds-communication-ipc/<user>` 디렉터리와 `<pipe>.lock` 파일을 umask 기본 모드(`0755`/`0644`)로 만들어, 같은 기계의 다른 계정이 잠금 파일을 읽거나 미리 점유해 서버 기동을 영구히 막을 수 있었다(로컬 DoS). 수정: Unix에서 디렉터리 `0700`·파일 `0600`(`UdsPath.SetMode` — 기존 chmod P/Invoke 경로 재사용), chmod가 실패하면 `Start`가 `InvalidOperationException`으로 거부(fail-closed)하고, 남의 계정이 소유한 디렉터리는 사용자 전용이 될 수 없으므로 기동하지 않는다. 잠금 경로는 `IpcListener.ClaimDirectory`/`ClaimPath(pipeName)` internal 접근자로 단일화했다. Windows 동작은 불변(`FileShare.None` 파일 잠금만). 테스트: 기존 `0755`/`0644` 디렉터리·파일을 미리 만든 뒤 `Start`가 `0700`/`0600`으로 조인다. **한계**: 이 테스트는 `OperatingSystem.IsWindows()`에서 즉시 반환하므로 Windows 호스트(이번 작업)에서는 런타임 검증이 없다 — Linux CI 레그가 잰다. 이 잠금은 가용성 장치이지 인증이 아니라는 점(파이프는 여전히 이름만으로 도달 가능)을 `Security.md`·`skills/communication-ipc-stream`에 명시했다.

검증: 빌드 경고 0/오류 0, 전체 스위트 **419/419**(기준 414 + 5). 첫 회차에서 `CircuitBreakerTests.DefaultOff_RetriesOnTheBackoffSchedule_WithoutCircuitStates`가 한 번 실패(`expected repeated retries, saw 0`)했고, 격리 3회 반복이 통과2/실패1 — 120ms 취소 창에서 재시도 3회를 기대하는 **기존 타이밍 flaky**이며 RUDP·IPC 코드와 무관하다(고치지 않음, 범위 밖). 문서·README·스킬 2종(RUDP·IPC.Stream)·`Packages.md`를 같은 회차에 동기화했다.

## 2026-12-01 — 최종 감사 6건: keep-alive가 Unix에서 무시되고 있었다 외 5건

`C:/Projects/DS/.crew/audit/final/COM/findings.md` 6건을 3.4.0으로 반영했다. 항목별 코드·테스트·되돌림 프로브가 있다.

**COM-PERF-006(P1) — Unix keep-alive 조정값이 조용히 무시됐다.** `KeepAliveApplicator`(`Source/Communication.Network.TCP.Shared/TcpTransportOptions.cs`)가 Unix에도 Windows 소켓 옵션 번호(`SIO_KEEPALIVE_VALS` 상수 4·5·16)를 raw로 넘기고 있었다. Unix `SOL_TCP`에서 4는 `TCP_KEEPIDLE`이 아니고 5·16도 다른 옵션이라 `setsockopt`가 실패했고, 그 예외는 삼켜져 `SO_KEEPALIVE`(유휴 120분 기본값)만 켜졌다. 수정: 관리 `SocketOptionName`(`TcpKeepAliveTime`/`Interval`/`RetryCount`)으로 전환해 플랫폼 매핑을 .NET 런타임에 넘긴다(.NET Unix PAL이 Linux `TCP_KEEPIDLE`/`TCP_KEEPINTVL`/`TCP_KEEPCNT`, macOS `TCP_KEEPALIVE`/… 로 번역, Windows는 `setsockopt`, 10 1709 이전은 `SIO_KEEPALIVE_VALS`). 기본값(60s/15s/4)은 그대로. 검증: `KeepAliveApplicatorTests`가 적용 후 `GetSocketOption`으로 60/15/4를 되읽고(Windows 11에서 실제 통과), 기본값 인스턴스도 고정한다. 프로브: 원시 상수로 되돌리자 `Expected: 60, Actual: 7200`으로 이 테스트가 실패. CI의 Linux 레그가 커널 경로로 같은 회귀를 잴다.

**COM-PERF-007(P2) — UDS 연결 성공 시 timeout delay가 취소되지 않았다.** `UdsConnector.ConnectAsync`가 `Task.Delay(timeout, ct)`를 `WhenAny`에 넣고 성공 경로에서는 버렸다. 수정: TCP와 같은 전용 `CancellationTokenSource` + `finally { connectTimeout.Cancel(); }`, `internal LastConnectTimeoutTask` 시임(IPC.Stream에 `InternalsVisibleTo Communication.Tests` 추가). 테스트: 성공·실패 두 경로 모두에서 `IsCanceled`를 확인. 프로브: `finally` 본문을 비우자 실패.

**COM-SEC-002(M) — 압축 프레임이 압축 길이로만 과금됐다.** 98B 브로틀리 프레임이 512KB로 풀리므로 레이트 리밋(=비용 제한)을 CPU 증폭으로 우회할 수 있었다. 수정: 수신 직후 압축 길이로 1차 확인 → 해제 후 차액을 추가 청구(총액 = `max(압축, 해제)`), 그리고 해제 상한을 `압축 길이 + 남은 바이트 토큰`으로 제한해 **예산을 넘는 출력은 해제 도중 중단**된다(사유는 `decompression_bomb`이 아니라 `reason=bytes` — 폭탄이 아니라 예산 초과). 실측(98B→512KB 프레임 200건, `ByteBurst`=1MB): 수정 전 CPU 391ms·해제 100MB·200건 전부 수용 → 수정 후 CPU 78ms·해제 1MB·2건만 수용/198건 드롭. 테스트 `RateLimit_BillsTheDecompressedSize_NotTheWireSize`. 프로브: 두 단계를 지우자 해당 테스트가 `System.TimeoutException`으로 실패. ADR 0018 결정 1을 개정(청구 단위가 바뀌었고, `ByteBurst`는 이제 해제 후 크기 기준으로 잡아야 한다).

**COM-SEC-003(L) — Windows UDS는 신뢰 경계가 없는데 문서가 그렇게 읽히지 않았다.** Windows AF_UNIX에는 파일 퍼미션 비트도 피어 UID도 없고, 실제 경계는 **소켓 경로 부모 디렉터리의 ACL**이다. `UdsListenerOptions.AllowAnyLocalUser`(기본 `false`)를 추가하고, Windows에서 옵트인 없이 `Start`하면 `bind` 전에 `PlatformNotSupportedException`(fail-closed). 문서에 플랫폼별 위협 모델 표를 추가했고 결정은 ADR 0019. Windows UDS 호출부(테스트 헬퍼·`--uds-selftest`)는 `AllowAnyLocalUser = true`를 명시한다. 테스트: 기본값 `false` 고정 + Windows에서 opt-in 없이 기동 거부·소켓 파일 미생성 확인. 프로브: 검사 블록을 지우자 실패.

**COM-ARCH-014(S2) — `Disconnected` 구독자 예외가 teardown을 막았다.** `MessagePipeline.RequestDisconnect`가 `Disconnected?.Invoke(...)`를 가드 없이 호출한 뒤 `FailAll`·`_stopped`·`_cts.Cancel`을 수행해서, 구독자 하나가 던지면 파이프라인이 "연결된 채로" 남고 이후 송신이 죽은 채널로 계속 큐잉됐다(예외는 수신 루프 태스크를 fault시킴). 수정: `try { NotifyDisconnected(...) } finally { teardown }` + 구독자별 try/catch(`Trace.TraceError`) — `StreamOpened`/`SendFailed`와 같은 격리 패턴. 테스트: 던지는 구독자 + 뒤 구독자가 **둘 다** 호출되고, 이어서 `SendAsync`가 "stopped"로 실패하는 것을 고정. 프로브: try/finally를 제거하자 5초 타임아웃으로 실패.

**COM-ARCH-015(S2) — `RudpSendOptions` 공용 인스턴스가 가변이었다.** `SendOptions.Priority`/`Category`가 `set`이라 `RudpSendOptions.ReliableOrdered.Priority = 3` 같은 한 줄이 **프로세스 전 세션**의 우선도를 바꿨다(문서는 "불변"이라 주장). 수정: 두 속성을 `init` 전용으로(`IsExternalInit` 폴리필은 이미 있었고, 저장소 어디에도 생성 후 대입이 없었다). 테스트 `RudpSendOptionsTests`가 접근자에 `IsExternalInit` modreq가 있는지와 공용 인스턴스가 기본값을 유지하는지 확인. 프로브: `set`으로 되돌리면 실패.

검증: 빌드 경고 0/오류 0, 전체 스위트 **414/414**, `Chat.IPC --uds-selftest` 3/3. 샌드박스·샌드박스 self-test·8개 패키지 버전(3.3.1 → **3.4.0**)·README·스킬 3종(TCP·Shared·IPC.Stream)을 같은 회차에 동기화했다. 버전 판단: 새 공개 멤버(`AllowAnyLocalUser`) + `init` 전용 전환(대입하던 소스가 컴파일 실패) + Windows UDS 동작 변경이므로 패치가 아니라 마이너.


## 2026-12-01 — 압축(3.1.0)이 실제 소켓 위에서 검증된 적이 없었다

`CompressionEnabled`·`CompressionThresholdBytes`·`MaxDecompressedFrameBytes`는 3.1.0 공개 기능이고 와이어 프레임 플래그(길이 접두사 최상위 비트)를 바꾸는데, 테스트는 전부 `FakeByteChannel` 유닛 수준이었다. 즉 "프레임 플래그 → 압축 → 전송 → 해제 → 역직렬화"가 **한 연결에서 함께** 도는지는 아무도 실행해 보지 않았다.

`Sandbox/Chat.TCP --compression-selftest`를 추가했다: 양쪽 파이프라인에 압축을 켜고 256KB 반복 텍스트를 보내 (a) 수신 텍스트가 바이트 단위로 동일한지, (b) `communication.compression.sent`/`received`가 각각 1 이상인지(압축이 실제로 돌았는지), (c) `payload.bytes_sent`가 절반 아래이고 `compression.bytes_saved`가 절반 위인지(전선이 실제로 줄었는지)를 확인한다. 실측: 262,144바이트 → 전선 121바이트, saved 262,066.

검증: 로컬 3회 exit 0. 탐지력 — 클라이언트 파이프라인만 압축을 끄는 변이에서 `compression did not run — compressedSent=0, compressedReceived=0` + **exit 1**, 원복 후 exit 0. CI(`ci.yml`·`nuget-publish.yml` verify)에 `Compression selftest (TCP)` 스텝, `README.md` 샌드박스 표, `Document/03-Reference/Configuration.md` 압축 절에 실행 명령을 추가했다.

## 2026-12-01 — 주소별 시도 레이트 표가 공유 버킷으로 새 피어를 전부 막을 수 있었다

`AttemptRateGate`(어제 추가한 `ConnectionAttemptsPerSecond`)는 주소 표를 4096개로 묶고 넘치면 **공유 버킷 하나**로 보냈다. 그런데 공유 버킷도 같은 rate로 소모되므로, 스푸핑한 4096개 출발지가 표를 채운 뒤 공유 버킷을 계속 쓰면 **그 뒤에 오는 새 주소 전부**가 거절된다 — 표 상한이 단일 병목으로 바뀌는 가용성 결함이다(공격자는 UDP 출발지를 위조할 수 있다).

수정: 표가 차면 **토큰이 가득 찬 유휴 항목을 먼저 제거**(`TryEvictIdle`)하고, 유휴 항목이 하나도 없을 때만 공유 버킷을 쓴다. 유휴 항목은 토큰이 이미 최대라 제거가 무손실이다.

검증: 신규 `AttemptRateGateTests.IdleAddresses_AreEvicted_SoTheSharedBucketCannotChokeEveryNewPeer`(가짜 시계 — 4096개 채움 → 1초 침묵으로 전부 리필 → 공격자가 공유 버킷 4토큰 소진 → 새 피어가 **자기 버킷**을 받아 수락). 탐지력: `!TryEvictIdle(now)` 호출을 빼는 변이에서 이 테스트가 `Assert.True() Failure`(line 121)로 실패, 원복 후 통과. 기존 `DistinctAddressFlood_KeepsTheTableBounded_AndStillRefuses`(유휴 없음)는 그대로 통과. 이 커밋 시점 전체 431/431(이후 테스트가 늘어 현재는 433). `Document/04-Guides/Security.md:71`·ADR 0020 결정 5와 트레이드오프 절에 규칙과 보정 이유를 남겼다.

## 2026-12-01 — 압축 폭탄 경로가 실소켓에서 검증된 적이 없었다

`MaxDecompressedFrameBytes`는 해제 폭탄을 막는 **보안 상한**인데(초과 시 부분 결과를 버리고 `reason=decompression_bomb` + `DisconnectReason.Error` 단절, fail-closed), 이 판정이 실제 전선에서 온 압축 프레임에 대해 도는지는 확인된 적이 없었다 — 유닛 테스트는 `FakeByteChannel`로 프레임을 직접 밀어 넣는다.

`Sandbox/Chat.TCP --compression-selftest`의 두 번째 단계로 넣었다: 상한을 8KB로 낮춘 서버에 256KB 프레임을 보내 (a) `communication.messages.dropped{reason=decompression_bomb}`가 1 이상 오르고 (b) 그 프레임이 애플리케이션 핸들러에 **한 건도** 도달하지 않는지 확인한다. 실패 시 exit 1.

검증: 로컬 3회 exit 0(왕복 단계 121바이트·saved 262,066, 폭탄 단계 거절 확인). 폭탄 단계는 **보낸 쪽이 끊김을 관측하는지**까지 본다(실측 사유 `Remote` — 상대는 사유를 받지 못하고 원격 종료만 본다). 그 대기가 없으면 '앱에 전달되지 않음'만으로는 연결이 그대로 살아 있는 경우를 놓친다. 탐지력 — 서버 상한을 기본값(4MB)으로 올리는 변이에서 `a frame over MaxDecompressedFrameBytes was not refused as a bomb` + **exit 1**, 원복 exit 0. `Configuration.md` 압축 절의 실행 명령 설명과 샌드박스 헤더 주석을 함께 갱신했다.

## 2026-12-01 — 포화된 시도 표가 방어를 CPU 증폭기로 바꿨다(COM-F5-01)

`AttemptRateGate`는 표가 4096으로 찬 뒤 **주소 미스마다** 유휴 제거를 위해 표 전체를 순회했다. 스푸핑한 4096개 출발지로 표를 채우고 각 버킷을 만충 미만으로 유지하면(초당 4096×rate 패킷), 새 출발지의 패킷 한 건마다 4096회 비교가 폴링 스레드에서 돌아 방어 자체가 증폭기가 된다 — 거절은 유지되므로 보안 우회는 아니고 가용성·비용 문제다.

수정: 요청 경로의 검사를 **최대 8개 버킷**으로 예산을 걸고(`ProbeBudget`), 만충 항목을 찾으면 그 자리에서 제거한다. 점 샘플링이 영영 닿지 못하는 항목은 포화 시도 **256회마다 1회** 전체 회수 패스(`FullSweepEvery`)가 걷어낸다. 요청 경로 비용이 표 크기와 무관해졌고, 회수 지연은 최대 수백 건의 시도로 한정된다.

검증: 신규 `SaturatedTable_CostsTheSameProbesPerAttempt_NoMatterHowFullItIs`(포화·전부 미만충 상태에서 200회 시도 → 검사 수 ≤ 200×8, 표 크기 4096 유지)와 `SaturatedTable_DoesOneFullSweepEvery256Misses`(256회 포화 미스에서 검사 수가 255×8 + 표 전체 — 전체 회수 패스 1회). 되돌림 프로브 2종: 검사 예산을 무제한으로 → 첫 테스트 실패(1/1), 전체 회수를 없애 `budget`을 항상 8로 → 두 번째 테스트 실패(`probes=2048 must contain one full sweep of 4096`). 이 커밋 시점 전체 **433/433** 통과, Release 경고 0/오류 0.

문서 정정(COM-F5-02/F5-03): ADR 0020의 검증 수치를 실제 파일과 맞추고(8건·프로브 3종), `Infinity`를 거부값 목록에 추가하고, "시도 1회 = 토큰 1개(재시도 포함)" 문장을 `Security.md`·`Configuration.md`·`RUDP.md`·`SKILL.md`에 넣었다.

## 2026-12-01 — 새 공개 옵션에 결정 기록(ADR)이 없었다

`ConnectionAttemptsPerSecond`를 추가하면서 형제 축(수신 레이트 리밋·서킷 브레이커, ADR 0018)과 달리 **결정 기록을 남기지 않았다**. 옵트인 기본값·슬롯 예약 전 거절·주소별 버킷·추적 주소 4096 상한 같은 판단이 Changelog 한 줄과 코드 주석에만 흩어져 있었다.

`Document/05-Decisions/0020-connection-attempt-rate-limit.md`를 0018과 같은 형식으로 추가했다: 배경(동시 연결만 세던 두 상한과 연결→즉시 끊기 폭주), 결정 8항(옵트인 기본값, 예약 전 거절, 토큰 버킷·버스트 `ceil(rate)`, 주소별 집계, 4096 상한과 오버플로 버킷, 기존 `connect.rejected` 사유 재사용, 재시도도 토큰 소모, 주입 가능한 시계), 대안 6종 기각 사유, 결과·검증. 진입 문서(`Home.md`·`CONTEXT.md`)의 ADR 목록에 0019(같은 날 다른 작업의 ADR, 목록에서 빠져 있었다)와 함께 연결했다.

## 2026-12-01 — RUDP 연결 시도 레이트 축이 없어 슬롯 예약·회수를 폭주시킬 수 있었다

`RudpTransportOptions`에는 동시 연결 상한(`MaxConnections`)과 주소별 동시 연결 상한(`MaxConnectionsPerIp`)만 있었고 **시도 레이트** 축은 없었다. 연결→즉시 끊기를 반복하면 슬롯 수는 상한 아래로 유지된 채 예약·회수만 계속 돌아, 주소별·전역 예산이 무의미해지는 구조였다(위험 스캔 R4의 남은 절반).

`ConnectionAttemptsPerSecond`(기본 `null` = 제한 없음, 기존 동작 불변)를 추가하고, 거절을 **슬롯 예약 전에** 수행하도록 `RudpNetHost.OnConnectionRequest`의 첫 단계에 두었다. 버스트 허용량은 수신 레이트 리밋과 같은 유도식(`ceil(rate)`)이고 토큰은 초당 rate로 연속 충전한다. 거절은 기존 경로·명명 규칙을 그대로 써서 `communication.connect.rejected` 사유 `rate_limited_per_ip`로 계상한다(문서 사유 집합 동시 갱신).

구현은 내부 `AttemptRateGate`(주소별 토큰 버킷)로 분리했다. 커넥트 요청의 출발 주소는 인증 전 값이라 **주소 폭주가 곧 메모리 폭주**이므로, 추적 주소 수를 4096개로 묶고 그 이상은 오버플로 버킷 하나를 공유해 상한을 유지하면서도 레이트 제한을 계속 건다. 시계는 주입 가능해 창 경과·회복을 잠 없이 결정적으로 검증한다.

검증: `AttemptRateGateTests` 8건(버스트 통과·초과 거절·1초 창 회복·주소별 독립·주소 폭주 시 표 크기 상한)과 `RudpPerIpCapTests.AttemptRate_RefusesASecondAttemptFromTheSameAddress_WithoutBookingASlot`(rate 0.001/s → 같은 창의 두 번째 시도 거절, `rate_limited_per_ip` 계상, 거절이 슬롯을 잡지 않음 확인). 되돌림 프로브: `OnConnectionRequest`의 게이트 호출을 비활성화하면 통합 테스트가 198ms에 실패하고, 원복하면 이 시점 기준 전체 429/429가 통과한다(이후 테스트가 늘어 현재는 433). 게이트가 없으면 `MaxConnectionsPerIp` 회귀(`RudpPerIpCapTests`)와 이 테스트가 서로 다른 축을 재는지도 함께 확인했다. README의 "Bounded resources" 항목에도 이 축을 한 줄로 올렸다(패키지 README가 NuGet에 실리므로 소비자가 보는 목록). 실시간 창 회복은 `RudpPerIpCapTests.AttemptRate_AdmitsAgainAfterTheWindowElapses`가 고정한다(rate 1/s — 첫 시도가 버스트를 소진하고 1.2초 뒤 토큰이 다시 차면 수락; 토큰 리필을 0으로 만드는 변이에서 이 테스트만 실패해 거절 테스트와 중복이 아님을 확인).

## 2026-12-01 — RUDP 전송 가이드가 공개 옵션 11개 중 7개만 문서화하고 있었다

`RUDP.md`의 옵션 표는 실제 `RudpTransportOptions` 공개 프로퍼티 11개 중 7개만 다뤘고, 빠진 넷 중 셋이 자원·보안 상한이었다: 주소별 동시 연결 상한(`MaxConnectionsPerIp`), DTLS 동시 핸드셰이크 상한(`MaxConcurrentHandshakes`, 기본 `ProcessorCount × 2`), 신뢰성 큐 패킷 백프레셔(`MaxPendingReliablePackets`, 기본 2048), 그리고 평문 리스너가 공개 기본 키로 시작하는 것을 막는 fail-closed 스위치(`AllowInsecurePlaintextDefaults`). 넷 다 코드에 구현돼 있고 넷 중 셋은 위험 스캔이 "상한 없음"으로 잘못 계상했던 항목 계열이다.

표에 네 행을 추가하며 각 기본값·거절 경로·영향 범위를 코드 주석과 대조했다 — 주소별 거절은 `source=connect` 계측 사유 `max_connections_per_ip`(`Source/Communication.Network.RUDP.Shared/RudpNetHost.cs:492`), 핸드셰이크 기본값은 `RudpTlsOptions.DefaultHandshakeTimeoutMs = 15_000`(`RudpTlsOptions.cs:40`)·`DefaultMaxConcurrentHandshakes = ProcessorCount × 2`(`RudpTransportOptions.cs:55`), 패킷 상한 기본값은 `DefaultMaxPendingReliablePackets = 2048`(`RudpTransportOptions.cs`).

## 2026-12-01 — 스트리밍(3.2)이 유닛 테스트 밖에서는 한 번도 소켓 위에서 돌지 않았다

ADR 0017 스트리밍은 `StreamMultiplexer` 유닛 테스트(FakeByteChannel)로만 검증됐고, 실제 소켓을 지나는 엔드투엔드 경로(라우트 열기 → 청크·윈도 너머 전송 → 하프클로즈 → 에코)는 어디에서도 실행되지 않았다. TLS·UDS·DTLS 샌드박스 스모크를 CI에 넣은 뒤 남은 마지막 옵트인 기능이었다.

추가: `Sandbox/Chat.TCP --stream-selftest` — 서버는 `StreamOpened`에서 읽은 바이트를 그대로 되돌려 쓰고 EOF 뒤 `CompleteAsync`, 클라이언트는 256KB 난수를 쓰면서 **동시에** 읽어(두 방향 윈도가 독립이라 순차로 하면 서로를 막는다) 에코를 바이트 단위 비교한다. 실패는 exit 1. `ci.yml`·`nuget-publish.yml`의 `verify` 잡에 `Streaming selftest (TCP)` 스텝으로 연결.

탐지력 실측(격리 사본): 에코를 같은 길이의 0바이트로 바꾸는 변이에서 `stream-selftest: echo mismatch — sent 262144 bytes, got 262144, equal=False` + exit 1, 원복 후 3/3 통과. 전체 스위트 407/407, 빌드 경고 0/오류 0.

작업 중 관찰: 같은 시각 다른 프로세스가 `Source/Communication.Network.TCP.Shared/TcpTransportOptions.cs`를 편집 중이어서(빌드 오류 `CS0117 'SocketOptionName'에는 'TcpKeepAliveTime'에 대한 정의가 포함되어 있지 않습니다`) 메인 트리는 일시적으로 빌드되지 않았다. 그 변경은 건드리지 않고 `git archive HEAD` + 이번 파일만 담은 격리 사본에서 빌드·테스트·변이를 모두 수행했다.

## 2026-12-01 — 연결 폭주 테스트의 상한 확인이 1초 keepalive에 걸려 부하시 거짓 실패할 수 있었다

`ChurnSoakTests.Rudp_ConnectStorm_RejectionsAndChurn_SlotsRecover_PortRebinds`는 상한(`MaxConnections = 4`)을 증명하려고 살아 있는 연결 4개를 잡아 두고 다섯 번째를 거부받는다. 그 4개를 `DisconnectTimeout = 1000`으로 열어 두었는데, 이 테스트가 재는 것은 상한이지 연결 유지가 아니다 — 부하가 큰 호스트에서 poll 스레드가 1초 넘게 멈추면 LiteNetLib가 holder를 만료시켜 슬롯이 비고, 다섯 번째가 정상 수락되어 `Assert.False(overflowConnected)`가 거짓 실패한다.

수정: holder 4개만 `DisconnectTimeout = 60_000`으로(48회차의 `HostileStalledHandshake` 처방과 같은 이유), 주석으로 근거를 남겼다. 탐지력 실측 — 리스너의 `MaxConnections`를 `cap + 10`으로 올리는 변이에서 이 테스트가 실패(원복 후 4/4 통과), 즉 상한 회귀는 여전히 잡는다.

재현성에 대한 정직한 한계: 이 실패는 전체 스위트 반복에서 1회 관측됐고, 이후 전체 3회·`ChurnSoakTests` 단독 3회·CPU 6버너 부하 3회에서 재현되지 않았다. 따라서 위 수정은 관측된 원인이 아니라 **확인된 잔여 실패 모드 제거**다. 같은 반복에서 `RudpLoopbackTests.Server_ReclaimsSlot_WhenPeerVanishesBeforeChannel`도 1회 실패했고 원인은 아직 미확정이다.

## 2026-12-01 — 레이트 리밋 끊김 테스트가 계약(통지 먼저·전달 나중)을 거꾸로 가정해 간헐 실패했다

전체 스위트 반복 중 `ReceiveRateLimitTests.DisconnectPolicy_OverLimit_DisconnectsWithRateLimitReason`가 `Test/Communication.Tests/ReceiveRateLimitTests.cs:171` `Assert.Single() Failure: The collection was empty`로 1/4회 실패했다. 원인은 36회차에 확정한 수신 순서 계약과 같은 것 — `Disconnected`는 리더 루프에서 먼저 통지되고, 수용된 프레임은 `DispatchLoopAsync`의 `finally` drain(`Source/Communication.Shared/Messages/MessagePipeline.cs:1225-1237`)이 나중에 전달한다. 테스트는 통지 직후 핸들러 수신을 단정했다.

수정: 통지·드롭·사유 단정 뒤에 `await WaitUntilAsync(() => handler.Messages.Count == 1)`를 두고 그 다음 `Assert.Single`. 탐지력 실측 — drain의 `DispatchInline(message)`를 지우는 변이에서 이 테스트가 `System.TimeoutException`으로 실패(원복 후 통과), 즉 대기가 계약을 실제로 지킨다.

관찰(다음 회차 후보): 같은 4회 반복에서 다른 두 테스트도 1회씩 실패했다 — `ChurnSoakTests.Rudp_ConnectStorm_RejectionsAndChurn_SlotsRecover_PortRebinds`, `RudpLoopbackTests.Server_ReclaimsSlot_WhenPeerVanishesBeforeChannel`(둘 다 전체 스위트 부하에서만, 소규모 반복에서는 미재현). 원인 미확정 상태로 남긴다.

## 2026-12-01 — TCP TLS 경로도 엔드투엔드 스모크 없이 CI를 통과하고 있었다

`Sandbox/Chat.TCP`는 평문 왕복(`--selftest`)만 있었고, `TcpTlsOptions`로 서버 인증서를 걸었을 때 실제 SslStream 핸드셰이크가 성립하는지는 유닛 테스트 밖에서 한 번도 실행되지 않았다(RUDP는 `--tls-selftest`가 있고, UDS는 직전 회차에 채웠다).

추가: `--tls-selftest` — 자기서명 인증서를 만들고 클라이언트 `RemoteCertificateValidation`에서 **지문을 핀닝**해 TLS 왕복 3회, 검증 콜백이 0회면 "TLS was bypassed"로 exit 1. CI·릴리스 `verify` 스텝 추가.

검증: 로컬 Windows에서 3/3 왕복 + 검증 콜백 1회, exit 0. 탐지력 실측 — 핀닝을 다른 지문으로 바꾸면 `tls-selftest: connect failed` + **exit 1**, 원복 후 exit 0. 구현 중 발견한 플랫폼 함정: `CertificateRequest.CreateSelfSigned`의 메모리 키는 Windows SChannel이 서버 인증에 거부한다("the platform does not support ephemeral keys") — 기존 TLS 테스트와 같이 PKCS#12 재임포트(`UserKeySet|PersistKeySet|Exportable`)으로 해결했고, 이 이유를 코드 주석에 남겼다.

## 2026-12-01 — UDS는 엔드투엔드 스모크 없이 CI를 통과하고 있었다

`Sandbox/Chat.IPC`에는 네임드 파이프 왕복(`--selftest`)만 있었고, 3.0.0+ 전송인 UDS는 유닛 테스트로만 검증됐다 — `--tls-selftest`가 DTLS에 대해 메우던 것과 같은 구멍이 소켓 경로에 남아 있었다.

추가: `--uds-selftest`(임시 소켓 경로에 서버+클라이언트를 띄워 3회 왕복, 실패 시 exit 1)와 CI·릴리스 `verify` 스텝. 검증: 로컬 Windows AF_UNIX에서 3/3 왕복 exit 0, 파이프 `--selftest`도 여전히 exit 0. 탐지력 실측 — UDS 서버 핸들러가 다른 큐에 기록하도록 변이하자 `uds-selftest: uds-roundtrip-0 not received` + **exit 1**, 원복 후 exit 0. README 샌드박스 표·IPC 스킬·Home 명령 목록 동기화(테스트 수 407로 갱신).

## 2026-12-01 — UDS 수락만 남아 무음으로 폐기했다 (네 전송 비대칭 해소 완료)

같은 무구독 폐기 경로를 RUDP→TCP·네임드 파이프로 따라가 정리했는데, `UdsListener.HandOff`(`Source/Communication.IPC.Stream/UdsListener.cs:297-311`)가 네 번째 잔여였다 — 형제 경로(구독자 예외)는 여기서도 `Trace.TraceError`로 남기고 있었다. 이제 네 전송(RUDP·TCP·파이프·UDS)이 모두 같은 1초 스로틀 경고를 남긴다.

검증: `UdsTransportTests.NoSubscriber_DisposesTheConnection_AndTracesTheDrop`(커넥터 `ConnectAsync`가 true로 끝나도 서버가 곧 폐기하므로 스레드 안전 `TraceCapture`로 경고를 확인). 경고문만 지우는 변이에서 10초 타임아웃으로 실패([1회 실행, Windows AF_UNIX]), 원복 후 통과. 스킬의 IPC "Wrong usage → symptom → fix" 행에 UDS를 명시했다.

## 2026-12-01 — TCP·IPC 수락도 구독자 없이 연결을 무음 폐기하고 있었다

직전 회차에 RUDP의 `Accepted` 무구독 폐기 경로에 스로틀 경고를 넣었는데, 같은 형태의 코드가 `TcpListener.HandOff`와 `IpcListener.HandOff`에도 그대로 있었다 — 둘 다 `accepted is null`이면 `channel.Dispose()` 후 조용히 반환하고, 형제 경로(구독자 예외)는 둘 다 `Trace.TraceError`로 남긴다. 진단이 한 종류의 수락 루프에서만 가능한 비대칭이었다.

수정: 두 리스너에 같은 형태의 1초 스로틀 `Trace.TraceWarning`을 넣고(수락 루프가 단일 스레드라 평범한 필드), 회귀 테스트 `TcpLoopbackTests.NoSubscriber_DisposesTheConnection_AndTracesTheDrop`·`IpcStreamTests.NoSubscriber_DisposesTheConnection_AndTracesTheDrop`을 추가했다. TCP 경고만 지우는 변이에서 TCP 테스트만 `line 50` 타임아웃으로 실패하고 IPC 테스트는 통과(두 테스트의 독립성도 확인), 원복 후 2/2 통과. 두 스킬의 "Wrong usage → symptom → fix"에도 증상 행을 넣었다.

## 2026-12-01 — 구독자 없는 RUDP 수락이 로그 한 줄 없이 연결을 버렸다

`RudpListener`는 `Accepted` 구독자가 없으면 수락한 채널을 즉시 `Dispose()`해 연결이 새지 않게 한다(`RudpListener`의 `PeerAccepted` 콜백). 그런데 이 경로는 아무 흔적도 남기지 않았고, 형제 경로(구독자가 예외를 던짐)는 `RudpNetHost.cs:585`에서 `Trace.TraceError`로 남기고 있었다. 운영자가 보면 "클라이언트가 붙었다가 즉시 끊긴다"만 보이고 서버 로그는 비어 있어, 앱 배선 버그를 네트워크 장애로 오인하게 된다.

수정: 구독자 없음 분기에 1초당 1줄로 스롤틀된 `Trace.TraceWarning`을 추가했다(수락 콜백은 폴링 스레드 1개에서 돌아 평범한 필드로 충분). 회귀 테스트 `RudpAcceptedSubscriberTests.NoSubscriber_DisposesThePeer_AndTracesTheDrop` 추가 — 경고를 지우는 변이에서 10초 타임아웃으로 실패하고, 원복하면 2/2 통과. `skills/communication-rudp/SKILL.md`의 "Wrong usage → symptom → fix"에 증상 행을 추가했다.

## 2026-12-01 — 패키지 참조 페이지가 3.0.0에서 멈춰 있었다

`Document/03-Reference/Packages.md`의 상태 열은 8개 행 모두 "**3.0.0**(2.9.4까지 배포)"였고 열 이름은 "TFM (목표)"였다. 실제 `Source/*/*.csproj`의 `<Version>`은 8개 전부 **3.3.1**(2026-12-01 확인)이고, 저장소 태그도 `v3.3.1`·`tcp/v3.3.1`·`rudp/v3.3.1`까지 있다. IPC.Stream 행은 "3.0.0 · 게시 보류"라 적혀 있었으나 최신 `ipc/*` 태그는 `ipc/v2.8.0`이다. 이 페이지를 보는 사람은 3.1~3.3의 QoS·압축·스트리밍·레이트 리밋/브레이커가 게시됐는지 알 수 없었다.

정정: 열을 "버전 · 게시"로 바꿔 8행을 3.3.1로 맞추고, 게시 여부는 태그 근거로 적었다(`v3.3.1`/`tcp/v3.3.1`/`rudp/v3.3.1` 게시됨, IPC.Stream은 최신 태그가 `ipc/v2.8.0`이라 3.x 미게시). "TFM (목표)"를 "TFM"으로 고쳤다 — `Source/Directory.Build.props:3`이 실제 `netstandard2.1`이다. 표 아래에 버전·게시 열의 근거(8개 csproj·`git tag`)를 한 줄로 남겼다. 셀 안의 위키링크 별칭(`|`)이 표 열을 깨던 것도 링크 형식을 바꿔 정리했다.

## 2026-12-01 — 코드 구조 지도에 최근 한 달에 생긴 폴더가 없었다

`Document/02-Architecture/Code-Structure.md`의 "Shared 내부 (실제)" 트리는 `Sessions`·`Messages`·`Channels`·`Framing`·`Connection`·`Threading`까지만 나열하고 있었고(`updated: 2026-10-01`), 2026-11-29~30에 추가된 `Reconnect/`(`ReconnectPolicy`·`ReconnectingConnector`·`ReconnectState`·`CircuitBreakerPolicy`·`CircuitBreaker`)·`Streaming/`(`StreamOptions`·`StreamFrame`·`StreamMultiplexer`·`StreamHandle`·`IStreamHandle`·`StreamAbortReason`)·`Observability/`(`CommunicationMetrics`)와 `Messages/`의 신규 파일(`ReceiveRateLimitOptions`·`ReceiveRateLimiter`·`SendRejectedException`·`SendFailureEventArgs`)이 빠져 있었다. 코드를 처음 보는 사람·에이전트가 재접속·스트리밍·계측 구현의 위치를 이 지도에서 찾을 수 없는 상태였다.

정정: `ls`로 실제 폴더를 대조해 트리를 다시 적고, 네임스페이스 표의 `Communication.Shared` 포함 목록을 갱신하고, IPC 행의 "UDS는 추후 전송"을 3.0.0+ 구현 사실(ADR 0013·0015)로 바로잡고, "현재 활성" 줄에 3.1~3.3 옵트인 기능이 모두 Shared 안에 있음을 명시했다.

## 2026-12-01 — 볼트 진입 페이지(Home)가 6주 전 상태를 말하고 있었다

`Document/01-Overview/Home.md`는 `updated: 2026-10-01`인 채로 "테스트 **165** 통과, NuGet **2.7.1** 배포, ADR 0009까지"를 현재 상태로 서술했다. 실제는 테스트 403(2026-11-30 측정), 패키지 3.3.1(8개), ADR 0001–0018, 스트리밍·레이트 리밋·서킷 브레이커·QoS·압축·`IdleTimeout` 구현 완료, CI는 ubuntu+windows 매트릭스다. 진입 문서를 읽은 사람이 배포 버전을 2.7.1로, 기능 범위를 IPC.Stream까지만 알게 되는 상태였다.

정정: "지금 상태"의 보안·구현 줄을 실제 버전·테스트 수·CI 구성으로 갱신하고, 3.1~3.3 옵트인 기능(QoS·압축·스트리밍·리밋/브레이커·무음 회수)을 한 줄로 추가했으며, 읽기 맵의 ADR 목록을 0014–0018까지 이었다(`updated: 2026-12-01`). 수치에는 측정 날짜를 붙여 계약이 아니라 관측임을 표시했다.

## 2026-12-01

### 문서 — `DisconnectReason` 값 목록에서 `RateLimit` 누락 3면 정정

`DisconnectReason`을 **값 전부 나열**하는 참조면 세 곳이 `RateLimit`만 빠진 채 5개로 끝나 있었다.
앞선 두 커밋(`f9b2f0a`, `b3eb4e8`)이 XML 주석·Public-API·CONTEXT를 고친 뒤 남은 잔여다.

- `Document/00-AI/GLOSSARY.md:29` — 용어 사전 표(값 조회용).
- `Document/02-Architecture/Components.md:21` — 컴포넌트 계약 표.
- `Document/01-Overview/Feature-Spec.md:33` — 요구사항 F2-3. 값 목록에 더해 **예외 동반 사유**에도
  `RateLimit`(`InvalidOperationException`)을 추가했고, 기본 정책이 드롭이라 이 사유가 기본 설정에서는
  나오지 않는다는 단서를 붙였다.
- 검증: `Document/` 전체에서 사유를 5개 이상 나열하는 줄을 스크립트로 훑어 세 면 모두 6개가 된 것을 확인.
  남은 미포함 줄은 이력(Changelog 과거 항목)·부분 언급(LiteNetLib 매핑 등)이라 손대지 않았다.

### 문서 — `CONTEXT.md` 진입 문서의 끊김 예외 계약·테스트 수 정정

AGENTS.md가 모든 세션에 최우선으로 읽으라고 지정한 `Document/00-AI/CONTEXT.md:15`가 실제와 어긋나 있었다.

- **예외 계약**: `DisconnectedEventArgs.Exception`의 비-null 사유를 `Error`·TCP 경로 `Timeout`·`FlowControl`로만
  적고 **`RateLimit`이 빠져** 있었다(앞선 커밋 `f9b2f0a`가 XML 주석·Public-API는 고쳤지만 이 문서는 남았다).
  `RateLimit`은 `ReceiveLimitPolicy.Disconnect`에서 `InvalidOperationException`을 동반한다.
- **테스트 수**: `423`으로 적혀 있었으나 실측 **431**(`dotnet test Test/Communication.Tests -c Release`,
  2026-12-01, 실패 0·건너뜀 0). 수치는 계약이 아니라 측정값이므로 날짜와 함께 갱신한다.

### 문서 — `DisconnectedEventArgs.Exception` 계약 정정 (RateLimit 누락)

`Exception`이 언제 채워지는지가 패키지에 실리는 XML 주석
(`Source/Communication.Shared/Connection/DisconnectedEventArgs.cs`)과
`Document/03-Reference/Public-API.md:129`에서 **`RateLimit`을 빠뜨리고** 있었다.
"그 밖에는 null"이라고 적혀 있어, `ReceiveLimitPolicy.Disconnect`로 끊긴 세션에서 예외를 읽으면
문서와 다르게 동작한다고 오해할 수 있었다.

- 실측 근거: `RateLimit`을 만드는 네 지점(`MessagePipeline.cs:759,805,827,1050`)이 모두
  `InvalidOperationException`을 함께 넘기고, `Local`/`Remote`는 `null`(`Session.cs:161,210`, `:708`)이다.
- 정정: XML 주석과 Public-API 줄을 **비-null 사유(Error·TCP 경로 Timeout·FlowControl·RateLimit)** /
  **null 사유(Local·Remote)** 로 명시. 빌드 후 생성된 `Communication.Shared.xml`에 새 문구가 들어간 것을 확인
  (NuGet 패키지 IntelliSense에 그대로 실린다). 코드 동작 변화 없음.

### 운영 — 트러블슈팅 가이드 신설 (`Document/04-Guides/Troubleshooting.md`)

"세션이 왜 끊겼는지"를 운영자가 3분 안에 좁힐 수 있는 문서가 없었다. `DisconnectReason` 6종은
여러 문서에 흩어져 서술될 뿐, 사유 → 원인 → 확인할 옵션/메트릭을 한 표로 볼 곳이 없었고, 리스너의
`no Accepted subscriber` 경고 문구도 어디에도 설명이 없었다.

- 사유 6종 표(각 사유의 **생성 지점 file:line** 포함) + 증상별 표(즉시 끊김·대량 거절·재연결 실패·
  메시지 유실·스트림 중단·압축 폭탄) + 로그 문구 4종 원문과 고칠 곳 + 재현 수단.
- 실측 사실 반영: 압축 폭탄은 받는 쪽 지역 사유이고 **보낸 쪽은 `Remote`만 관측**한다(2026-11-30 폭탄
  스모크 실측). 기본 `ReceiveLimitPolicy`가 `Drop`이라 기본 설정에서는 `RateLimit` 사유가 나오지 않는다.
- `Home.md`·`CONTEXT.md` 문서 지도에 연결. 코드 변경 없음.

## 2026-11-30 — CI가 Windows에서 한 번도 돌지 않았다

`.github/workflows/ci.yml`의 `build-test` 잡은 `ubuntu-latest` 단일 레그였다. 이 라이브러리의 주 배포 대상은 Windows 서버이고 문서에도 플랫폼 의존 동작이 명시돼 있는데, 그 경로는 CI에서 실행된 적이 없었다:

- 명명 파이프 ACL — `PipeOptions.CurrentUserOnly`(`Source/Communication.IPC.Stream/IpcListener.cs:355-362`)
- keep-alive 세부 값 — `SIO_KEEPALIVE_VALS` + `TCP_KEEPCNT`(`Source/Communication.Network.TCP.Shared/TcpTransportOptions.cs:150-171`)
- `TCP_IOCP` 전송 어셈블리(Windows 전용 빌드 산출물)
- Windows 전용 테스트 — `IpcStreamTests.MaxInstances_OneConnectionAtATime_AndTheNextIsAcceptedAfterRelease`는 Linux에서 조기 반환하므로 ubuntu 레그에서는 검증되지 않는다

수정: `build-test`를 `strategy.matrix.os = [ubuntu-latest, windows-latest]`(fail-fast 해제)로 바꿔 같은 6단계(Build → Test → Sandbox `--selftest` 3건 → DTLS `--tls-selftest`)를 두 플랫폼에서 실행한다. 릴리스 게이트(`nuget-publish.yml`의 `verify`)는 CI가 이미 검증하므로 ubuntu 단일 레그로 둔다.

검증: YAML 파싱으로 matrix·runs-on·스텝 확인, 그리고 이 잡이 실제로 도는 플랫폼인 로컬 Windows에서 같은 단계를 직접 실행 — 빌드 경고 0/오류 0, 전체 **403/403**(62s), `Sandbox/Chat.TCP|RUDP|IPC --selftest` 각 exit 0, `Sandbox/Chat.RUDP --tls-selftest` exit 0.

## 2026-11-30 — Public-API 참조가 앱이 쓰는 공개 타입 4개를 빠뜨리고 있었다

`Public-API.md`가 옵션 프로퍼티 대조만으로는 안 잡히는 누락을 갖고 있었다(대조: `Source/**/*.cs`의 `public class|struct|enum` 53종을 문서 본문과 비교). 앱 코드가 직접 만나는데 문서에 이름조차 없던 것:

| 타입 | 쓰는 자리 | 문서에 없던 이유 |
|---|---|---|
| `TcpConnector` | TCP 클라이언트의 주 타입(`Source/Communication.Network.TCP.Client/TcpConnector.cs:24-42`) | 상단 "Connect / Listen" 절이 서명만 흩어 놓고 타입 블록이 없었다 |
| `SendRejectedException` | `SendAndFlushAsync`의 예산 거부(`Source/Communication.Shared/Messages/SendRejectedException.cs:9`) | `Configuration.md` 서술에만 있고 타입 참조에는 없었다 |
| `ReconnectPhase`·`ReconnectState` | `StateChanged` 통지(`Source/Communication.Shared/Reconnect/ReconnectState.cs:7-70`) | 단계 이름만 나열하고 타입·필드 계약이 없었다 |
| `SendFailureEventArgs` | `MessagePipeline.SendFailed`(`Source/Communication.Shared/Messages/MessagePipeline.cs:212`, `:1456-1478`) | `MessagePipeline` 블록에 카운터만 있고 이벤트가 없었다 |

네 곳을 실제 시그니처로 채우고, `Session`이 `SendFailed` 이벤트를 노출하지 않고 `SendFailedCount`만 준다는 사실(`Session.cs:25`·`:54`)과 구독자 예외 격리(`MessagePipeline.cs:1456-1478`)를 함께 적었다. 남은 미기재 타입 4종(`CommunicationMetrics`·`SignalGate`·`LengthPrefixFramer`·`StreamByteChannel`)은 앱이 직접 쓰지 않는 조립용/진단용이라 계약 참조에 넣지 않았다(코드 변경 없음).

## 2026-11-30 — Public-API 참조가 보안 관련 공개 옵션 4종을 빠뜨리고 있었다

`Document/03-Reference/Public-API.md`는 타입별 공개 계약 참조인데, 코드에 있는 다음 멤버가 어디에도 없었다(대조: `Source/**/*Options.cs`의 공개 `{ get; set; }` 프로퍼티를 문서 본문과 1:1로 비교).

| 멤버 | 의미·기본값 | 코드 |
|---|---|---|
| `SocketKeepAliveOptions.RetryCount` | 무응답 probe 횟수(TCP_KEEPCNT), 0 = 플랫폼 기본 | `Source/Communication.Network.TCP.Shared/TcpTransportOptions.cs:100-106`, 적용 `:171`·`:192-193` |
| `TcpTlsOptions.CheckCertificateRevocation` | 기본 false — true면 체인 검증에 CRL/OCSP 조회 포함(해지 거부·조회 불가 시 실패), 양쪽 적용 | `TcpTlsOptions.cs:52-62` |
| `RudpTransportOptions.AllowInsecurePlaintextDefaults` | 기본 false — 루프백/개발용 평문 기본값 수용 옵트인 | `Source/Communication.Network.RUDP.Shared/RudpTransportOptions.cs:28-36` |
| `IpcListenerOptions.CurrentUserOnly`·`MaxInstances` | true(생성 계정만 접속, Unix 무시)·-1(무제한, Unix는 이름당 1개) | `Source/Communication.IPC.Stream/IpcTransportOptions.cs:67-92`, `IpcListener.cs:82`·`:362` |

`skills/communication-{tcp,rudp,ipc-stream}`·`README.md`·`Document/04-Guides/Security.md`에는 이미 서술돼 있었고, 정작 타입 참조만 비어 있었다 — 보안 옵션을 API 참조에서 찾지 못하면 기본값(특히 `CheckCertificateRevocation = false`·`CurrentUserOnly = true`)을 오해하게 된다. 네 블록에 실제 시그니처·기본값·플랫폼 주의를 추가했고, IPC는 `IpcListenerOptions` 블록 자체가 없어 새로 넣었다(코드 변경 없음).

## 2026-11-30 — IPC 인스턴스 예산(`MaxInstances`)의 대기·재생성 계약을 테스트로 고정

`IpcListenerOptions.MaxInstances`(문서 `Source/Communication.IPC.Stream/IpcTransportOptions.cs:79-92`: "양수를 주면 리스너가 인스턴스가 반환될 때까지 기다린다, Unix는 이름당 1개로 고정")는 Doxygen 계약만 있고 `Test/`에 그 경로를 지나는 테스트가 없었다. 특히 인스턴스가 전부 반환된 뒤 **같은 이름으로 인스턴스를 다시 만드는** 경로(`IpcListener.CreateServerInstance`가 매번 `MaxInstances`를 `maxNumberOfServerInstances`로 넘긴다)는 회귀 시 조용히 수용이 멈출 수 있는 자리다.

테스트 `IpcStreamTests.MaxInstances_OneConnectionAtATime_AndTheNextIsAcceptedAfterRelease`(Windows 전용, Unix는 문서대로 1개 고정이라 early return): 상한 1로 첫 연결을 받고 → 두 번째 연결이 300ms 안에 완료되지 않는 것과 `Accepted`가 1건인 것을 확인 → 첫 연결(클라이언트+서버 채널)을 닫으면 대기하던 두 번째 연결이 성공하고 `Accepted`가 다시 1건이 된다.

변이 검출: `IpcListener.cs:82` `_windows ? _listenerOptions.MaxInstances : 1` → `IpcListenerOptions.UnboundedInstances`로 바꾸면 `Assert.False() Failure`로 실패(대기 없이 즉시 수용). 원복 후 전체 403/403, Release·Debug 경고 0/오류 0.

## 2026-11-30 — 피어 id 재사용 테스트가 300ms 침묵 창에 걸려 있었다

`Test/Communication.Tests/RudpLoopbackTests.cs`의 `LateDispose_AfterPeerIdReuse_DoesNotCorruptNewSession`이 8회 중 1회 `System.TimeoutException : The condition was not satisfied in time.`(line 880, `accepted.Count == 2` 대기)로 실패했다. 리스너는 `DisconnectTimeout = 300`으로 A의 침묵 피어를 빨리 만료시키는데, 그 값은 B에게도 적용된다. B의 슬롯은 `OnConnectionRequest`에서 예약되고 채널 통지는 `OnPeerConnected`에서 일어나 두 사건 사이에 폴링 간격이 있고, 그 사이 B는 아무것도 보내지 않는다 — 부하가 걸리면 그 창이 300ms를 넘겨 B가 인도되기 전에 만료됐다.

수정: keepalive 전송을 `accepted.Count == 2` 대기 **앞**으로 옮겨 B가 침묵하지 않게 했다. 단정(상한 1이 B에 유지되고 C가 거부된다)은 그대로다 — 시나리오의 결론은 바뀌지 않고 경쟁만 제거됐다.

검증: 단독 12회, `RudpLoopbackTests` 클래스 6회, 전체 402/402 2회 연속 통과.

## 2026-11-30 — 슬롯 회계 테스트가 자기 타임아웃과 경쟁하고 있었다

`Test/Communication.Tests/RudpLoopbackTests.cs`의 `HostileStalledHandshake_ReturnsSlotAfterTimeout`은 두 가지를 한 테스트로 재고 있었다: (1) 반쯤 열린 핸드셰이크가 마지막 슬롯을 쥐고 있는 동안 정상 클라이언트는 거절된다, (2) 그 슬롯이 `DisconnectTimeout` 뒤에 돌아온다. 그런데 (1)의 단정은 `DisconnectTimeout = 1000` 창 안에서만 참이었다 — 전체 스위트에서 CPU가 붐비면 거절된 클라이언트의 재시도가 1초를 넘겨 슬롯이 풀린 뒤 성공해 `Assert.False()`가 실패했다(관측: `[1 s]`, `Expected: False / Actual: True`).

두 행동을 각각의 타임아웃에 맞춰 분리했다:
- `HostileStalledHandshake_HoldsTheOnlySlot_AndRefusesANormalClient` — `DisconnectTimeout = 60000`으로 예약이 단정 도중 만료될 수 없게 하고, 거절되는 클라이언트는 `ConnectTimeout = 1000`으로 빨리 포기시킨다.
- `HostileStalledHandshake_ReturnsSlotAfterTimeout` — 기존 이름 그대로, `DisconnectTimeout = 1000` 뒤 슬롯 반환과 정상 왕복만 확인.

작성 중 드러난 함정: 수락 핸들러에서 공격자 채널을 즉시 `Dispose()`하면 슬롯이 곧바로 반납되어 상한 단정이 무의미해진다(요청이 수락되면 그 피어는 이미 채널이 된다 — 관측: `active-before=1`인데 두 번째 클라이언트가 붙고 `channel=True`). 채널은 모아 두었다가 테스트 끝에서 정리한다.

탐지력: `RudpNetHost.cs`의 `bool overConnections = _maxConnections is { } max && active > max;`를 `= false`로 바꾸면 상한 테스트만 `Assert.False() Failure`로 실패하고 슬롯 반환 테스트는 통과한다(정확히 두 행동이 분리됐다는 증거).

검증: 전체 402/402 ×3회 연속, 기존 flake 재현 없음.

## 2026-11-30 — R19 수정이 절반만 맞았다 — 라이브러리끼리의 이름 공유는 잠금 파일로 막고 있었다

전 회차에 R19 잔여를 "이름 선점(anti-squat) 불가"로 적었는데, ADR 0014의 `PipeOptions.FirstPipeInstance` 이야기를 코드보다 먼저 믿은 탓이다. 실제로는 `IpcListener.ClaimPipeName`(`IpcListener.cs:99` 호출)이 사용자별 임시 디렉터리(`%TEMP%/ds-communication-ipc/<user>`)의 `<pipe>.lock`을 `FileShare.None`으로 열어 **크로스프로세스 배타**를 걸고, 이미 열려 있으면 `Start`가 `InvalidOperationException`("already served by another listener")을 던지며 `Stop`이 놓아준다. Named Mutex가 아닌 이유는 스레드 친화성 때문에 시작/정지 스레드가 다를 때 해제가 불가능하기 때문이다(라운드 2 NEW#4).

진짜 잔여는 다르다: **라이브러리 밖 스쿼터가 이름을 먼저 만들어도 서버 인스턴스 생성은 성공**하므로 탐지하지 못한다 — 그 위협의 경계는 여전히 앱 핸드셰이크다.

추가: `Test/Communication.Tests/IpcStreamTests.SecondListener_OnTheSamePipeName_FailsToStart_AndTheNameIsFreeAfterStop` — 같은 이름의 두 번째 리스너가 거부되고, `Stop` 후에는 그 이름을 다시 쓸 수 있는지 고정(134ms). 잠금 파일 기반이라 Unix CI에서도 동작한다(`CurrentUserOnly`·`MaxInstances`와 달리). 변이: `ClaimPipeName()` 호출 삭제 → `Assert.Throws() Failure: No exception was thrown`, `claim?.Dispose()` 생략 → 재사용 절반이 같은 예외로 실패.

검증: 전체 401/401(2회), `IpcStreamTests` 14/14 ×5. 같은 회에 전체 스위트 1회가 1건 실패를 보고했으나 내 출력 절단 때문에 테스트 이름을 잃어버렸고 이후 3회에서 재현되지 않았다 — 설명하지 않고 미해결로 남긴다.

## 2026-11-30 — R19(Named Pipe 접근제어)도 구현돼 있었다 — 위험 스캔만 "옵션 없음"이었다

`Document/01-Overview/Commercial-Risk-Scan.md`의 R19 행은 "`PipeSecurity`/`CurrentUserOnly`/인스턴스 상한 옵션 없음, 커넥터는 이름만 신뢰"라며 `IpcListener.cs:111,115`를 근거로 들었는데, 그 줄들은 **ADR 0014 이전의 이름만 받는 생성자**다. 실제로는 `Source/Communication.IPC.Stream/IpcTransportOptions.cs:70-75`의 `CurrentUserOnly`(기본 `true`)가 Windows에서 인스턴스를 `PipeOptions.CurrentUserOnly`로 생성해 다른 계정 접속을 기본 차단하고(`IpcListener.cs:357-362`), `MaxInstances`(`:92`, 기본 `UnboundedInstances = -1`)가 예산 초과 연결을 조용히 대기시킨다(`IpcListener.cs:82,179,362`). 상용 투입 판단 문서가 **이미 기본값으로 켜진 보안 제어를 미구현으로** 계상하고 있던 셈이다.

정정: R19 행을 `[수용]`→`[부분]`으로, 최종 판정 요약의 그룹을 옮기고, 상세 항목을 추가해 실제 잔여만 남겼다 — ①그룹/SID 스코프 `PipeSecurity` ACL 훅 없음(앱 책임으로 XML·`Security` 가이드에 명시) ②netstandard2.1에 `PipeOptions.FirstPipeInstance`가 없어 **이름 선점 불가**(같은 계정 프로세스가 이름을 먼저 만들면 거절하지 않는다) ③`IpcConnector`는 이름만 신뢰 ④이 옵션들을 지나는 테스트 없음(크로스유저 ACL은 CI 검증 불가이지만 `MaxInstances` 예산 경로는 가능).

검증: 전체 400/400(문서 전용 — 코드 회귀 없음 확인). 같은 패턴(R11·R13·R19)이 세 번 나왔다: 위험 스캔은 개별 행이 코드보다 낡기 쉬우므로 나머지 행의 코드 대조가 남았다.

## 2026-11-30 — `RudpListener.Accepted`의 "늦은 구독자" 계약이 테스트 없이 코드에만 있었다

`RudpListener.Accepted`는 수락마다 최신 구독자를 읽고(`RudpListener.cs:86-96`), 구독자가 없으면 그 채널을 즉시 `Dispose()`한 뒤 계속 수락한다. 그래서 `Start` **이후**에 구독해도 다음 피어는 정상 전달된다 — `Document/03-Reference/Public-API.md:31`이 그렇게 약속한다. 그런데 이 문장을 지나는 테스트가 `Test/`에 0건이었다: 구독 시점이 생성자나 첫 연결로 굳어도 어떤 테스트도 실패하지 않고, 앱은 "연결은 되는데 곧바로 끊긴다"는 증상만 본다.

추가: `Test/Communication.Tests/RudpAcceptedSubscriberTests.cs` — `Start` 이후에 `Accepted`를 구독하고, 그 다음에 연결한 피어가 그 구독자에게 전달되는지 고정. 변이(`Action<IMessageChannel>? accepted = Accepted;` → `= null`)에서 단정이 `accepted=0, listenerActive=0, clientConnected=True`로 실패하는 것을 확인했다.

폐기한 설계: "구독자 없는 수락이 연결 슬롯을 잡지 않는다"를 `ActiveConnectionCount == 0`으로 재려던 첫 테스트는 채널 dispose를 지우는 변이에서도 통과했다 — 보호하려는 동작이 아니라 부수 현상(다른 경로로 곧 끊김)을 재고 있었으므로 버리고, 실제 계약만 남겼다. 구독자 없는 수락의 즉시 폐기 자체는 코드 근거(위 두 줄)이며 별도 변이로 측정하지는 않았다.

두 번째로 폐기한 설계: "구독 전에 도착한 피어"를 먼저 만들어 두고 구독 후 다음 피어만 받는지 보려 했으나, 클라이언트의 `ConnectAsync`는 리스너의 accept 콜백(`RudpListener.cs:86-96`)보다 **먼저** 반환한다 — 서버가 그 피어를 처리하는 시점을 테스트가 정할 수 없어 선행 피어가 늦게 구독한 핸들러로 전달됐고, 전체 스위트에서 `accepted=2`로 간헐 실패했다. 외부에서 관측 가능한 계약만 남기고 선행 피어 단계를 제거했다.

검증: 전체 401/401(3회 중 2회 연속, 나머지 1회는 무관한 기존 테스트 `RudpLoopbackTests.HostileStalledHandshake_ReturnsSlotAfterTimeout` 실패), 새 테스트 228ms, 변이 1종 검출.

## 2026-11-30 — 주소별 연결 상한(R4)이 무방비였다 — 문서도 "없다"고 적혀 있었다

`RudpTransportOptions.MaxConnectionsPerIp`(R4의 주소별 동시 연결 상한)는 `RudpNetHost.cs:483-500`에서 실제로 강제되고 초과분은 `max_connections_per_ip` 사유로 거부되는데, **`Test/`에 이 경로를 지나는 테스트가 0건**이었다. 회귀가 나면 한 호스트가 전역 연결 예산을 다 먹는 보안 상한이 조용히 사라진다.

게다가 `Document/01-Overview/Commercial-Risk-Scan.md`의 R4 행은 "per-IP/레이트 제한 없음"이라고 적혀 있어, 같은 문서 아래 상태 갱신 줄("슬롯 예약·회수는 구현·테스트됨")과 서로 모순이었다 — 상용 투입 판단 문서가 **이미 구현된 상한을 미구현으로** 계상하고 있었다.

추가: `Test/Communication.Tests/RudpPerIpCapTests.cs` — 같은 주소에서 두 번째 피어가 거부되고(`communication.connect.rejected`의 사유가 `max_connections_per_ip`인지까지 확인 — 전역 상한과 구분), 첫 피어가 끊기면 그 주소가 다시 쓸 수 있는지(예약 회수)를 한 테스트로 고정. 상한을 꺼도, 예약을 회수하지 않아도 각각 실패하는 것을 변이로 확인했다.

정정: 위험 스캔 R4 행·상태 갱신 줄을 코드 근거(`RudpTransportOptions.cs:84`, `RudpNetHost.cs:483-500`)와 새 회귀 테스트로 맞추고, 남은 잔여를 "기본값·**연결 시도 레이트**(초당)·인증 전 역직렬화"로 정확히 구분(`[수용]` 유지 — 상한 존재와 기본 정책은 별개).

검증: 전체 398/398, 새 테스트 359ms, 변이 2종(상한 비활성·예약 미회수) 각각 실패.

## 2026-11-30 — CONTEXT(진입 문서)가 3.2/3.3 기능을 빠뜨리고 있었다

`Document/00-AI/CONTEXT.md`는 AGENTS.md가 모든 세션에 "가장 먼저 읽는다"고 지정한 진입 문서인데, 최근 추가된 **스트리밍(ADR 0017)**·**수신 레이트 리밋·서킷 브레이커(ADR 0018)**·`IdleTimeout`이 요약에서 빠져 있었다 — 이 문서만 읽고 시작하면 최신 공개 계약을 모른 채 작업하게 된다.

정정 내용: ①요약에 3.2.0/3.3.0 절 추가(스트리밍 옵트인 `MessageQueueOptions.Streams`·`OpenStreamAsync`/`IStreamHandle`/`StreamOpened`·`StreamOptions` 상한 6종·`StreamAbortedException`/`StreamAbortReason`·바이트 스트림 전용, `ReceiveRateLimit`와 `ReceiveLimitPolicy.Drop` 기본, `ReconnectPolicy.CircuitBreaker`/`CircuitBreakerPolicy`(임계 5·쿨다운 30s 기본)·`ReconnectPhase.CircuitOpen`+`Reason`, `IdleTimeout`, 해제 폭탄 상한 옵션명 `MaxDecompressedFrameBytes`) ②테스트 수 363→**397**(실측) ③패키지 표의 4행 `2.7.1 배포`→`3.3.0 배포`(csproj 8개 전부 3.3.0) ④읽을 순서 ADR 목록이 0013에서 끊겨 있던 것을 0014~0018까지 연결.

검증: 전체 테스트 397/397, ADR 파일 0014·0017·0018 실제 존재 확인, `CircuitBreakerPolicy.DefaultFailureThreshold = 5`·`DefaultCooldown = 30s`, `LengthPrefixFramer.StreamFlag = 0x4000_0000`, `ReceiveRateLimitOptions._policy = ReceiveLimitPolicy.Drop` 대조. 코드 변경 없음.

## 2026-11-30 — CI가 DTLS 셀프테스트를 돌린다

`Sandbox/Chat.RUDP --tls-selftest`(핀닝 연결·5개 전송 방식 왕복·청킹, 실패 시 exit 1)는 `Document/04-Guides/Getting-Started.md:196`에 검증 절차로 적혀 있었지만, 워크플로는 `--selftest` 3건만 돌리고 있었다 — 가장 위험한 전송 경로(DTLS)의 실검증이 손으로만 실행되는 상태였다.

`.github/workflows/ci.yml`과 `.github/workflows/nuget-publish.yml`의 `verify` 잡에 `DTLS selftest` 스텝을 추가했다(루프백 전용·자체 서명 인증서 생성이라 외부 의존 없음, 실패는 별도 스텝으로 표시).

검증: 두 워크플로를 YAML로 파싱해 스텝 이름 확인, 네 가지 샌드박스 명령(TCP·RUDP·IPC `--selftest`, RUDP `--tls-selftest`)을 실제 실행해 모두 exit 0. 탐지력 실측 — 이산 스냅샷에서 샌드박스의 `RemoteCertificateValidation`을 `der => false`로 뒤집자 `tls-selftest: 연결 실패`와 함께 **exit 1**(복원 확인). 코드 변경 없음.

## 2026-11-30 — 스트림 상한 2건 계약 고정 (`MaxTotalBytes`·`MaxRouteLength`)

공개 옵션을 테스트 참조와 대조한 결과, `StreamOptions.MaxTotalBytes`와 `MaxRouteLength`가 **참조 0건**이었다. 둘 다 XML 문서에서 보안 경계로 명시된 값이다 — `MaxTotalBytes`는 "피어가 윈도와 무관하게 넘을 수 없는 프로세스 메모리 상한"(`StreamOptions.cs:110-113`), `MaxRouteLength`는 라우트 길이 상한(`:124-128`). 실제로는 `StreamMultiplexer.TryReserveTotal`(`:211-222`)과 인바운드 `Open` 검사(`:243-247`)가 강제하고 있었지만, 그 강제가 사라져도 스위트는 조용했다.

추가한 테스트 2건(`Test/Communication.Tests/StreamChannelTests.cs`): ①`MaxTotalBytes_UnreadBytesAcrossStreams_TripTheAggregateCeiling` — 스트림당 8KB·연결 전체 4KB 설정에서 3KB를 읽지 않은 채 다른 스트림에 2KB를 보내면 `TooLarge`로 리셋되고(형제 스트림은 생존) ②`MaxRouteLength_OverLongInboundRoute_IsResetWithoutReachingTheApplication` — 8바이트 상한에 9바이트 라우트 `Open`을 밀어 넣으면 `RouteRejected` 리셋·`StreamOpened` 미발생·연결은 계속 동작.

탐지력 실측(이산 스냅샷 변이): 인바운드 길이 검사를 지우면 ②만 `TimeoutException`, `TryReserveTotal`이 항상 true면 ①만 `TimeoutException`. 게이트: build 경고 0/오류 0, 전체 **397/397**. 코드 변경 없음(테스트만).

## 2026-11-30 — COM-F09 재검토 잔여(F5) `ceil` 계약 고정 (3.3.1)

Wave 4 재검토(`.crew/reviews/lwave4-COM-rr2.md`)가 `edcfaa8` 기준으로 남긴 F5 "소수 rate의 `ceil` 미고정"은 이미 `a5f3f3e`가 2.5/s 테스트로 닫았다. 이번에 그 사실을 재측정하고, 정수 바로 위 rate까지 고정해 반올림 구현도 탐지하게 보강했다.

추가 테스트 `DerivedMessageBurst_OfARateJustOverAnInteger_IsRoundedUp` — `MessagesPerSecond = 3.0001`(ceil = 4)에서 5건 중 4건 수용·1건 드롭. 기존 2.5/s 테스트는 `Math.Floor`는 잡지만 반올림(`Math.Round`/`+0.5` 절단)은 ceil과 값이 같아 구분하지 못한다. 두 테스트 합동으로 `Math.Ceiling`→`Math.Floor` **2건 실패**, `Math.Ceiling`→`Math.Round(AwayFromZero)` **1건 실패**(신규 테스트만)를 실측하고 각각 원복 후 통과를 확인했다.

나머지 재검토 NOTE: F7 교차 호출 사유(§4-1)는 `57e7759`가 `_lastFailureReason`을 커넥터 필드로 올려 이미 닫았고, 이번에 `DisconnectReason.Error` 상수화 변이로 재확인했다(동일 호출·교차 호출 **2건 실패**). README의 "100-message flood"를 실제 기본-off 프로브(200건)에 맞췄다(§4-3). `Configuration.md`의 버스트 유도(`max(1, ceil(rate))`)·`ByteBurst` 유도·정책·스트림 면제·계측 문언은 코드와 일치함을 재확인했다(변경 없음).

**게이트 실측.** Release build 경고 0 / 오류 0 · 전체 `396/396` 통과(직전 395 + 1) · 신규 테스트 3회 `3/3` · `git status` clean. 버전 3.3.1(8개 Source 패키지). 공개 계약·기본값·와이어 불변이라 `skills/`는 그대로다(테스트·문서만).


## 2026-11-30 — IdleTimeout 계약 테스트 (문서화된 옵션의 공백 폐쇄)

`MessageQueueOptions.IdleTimeout`(2026-11-10 도입, `Document/03-Reference/Configuration.md:24`)은 문서상 "절대 침묵 마감"이며 `DisconnectReason.Timeout`으로 단절하는 옵트인 기능인데, 저장소 어디에도 이 이름을 참조하는 테스트가 없었다 — 두 마감(`FrameTimeout`/`IdleTimeout`) 전환 로직은 회귀가 나도 스위트가 조용했다.

추가한 테스트 3건: ①`FramingTests.IdleTimeout_SilentConnection_ThrowsTimeout` — 무음 연결이 `TimeoutException`으로 끝난다 ②`FramingTests.IdleTimeout_PartialFrame_KeepsTheFrameDeadline` — 프레임 진행 중에는 엄격한 유휴 마감이 물러나고 프레임 예산이 적용된다(정당하게 느린 송신자를 잘못된 마감으로 끊지 않는다) ③`MessagePipelineTests.IdleTimeout_SilentConnection_DisconnectsWithTimeoutReason` — 앱이 보는 계약은 `Disconnected(Timeout)` + non-null 예외이며 메시지는 전달되지 않는다.

탐지력 실측(이산 스냅샷 변이): 마감 선택을 `_idleTimeout ?? _frameTimeout`로 뒤집으면 ②만 `Assert.False` 실패, 파이프라인의 `TimeoutException` 매핑을 `Error`로 바꾸면 ③만 값 불일치 실패. 게이트: build 경고 0/오류 0, 전체 `395/395`, `IdleTimeout` 필터 3/3, 실측 `--tls-selftest`(DTLS·핀닝·전 방식 왕복) 통과. 코드 변경 없음(테스트만).

## 2026-11-30 — 상용 투입 판단 문서의 관측성 잔여 정정 (R11 부분)

R11("관측성 Trace뿐 — 메트릭·카운터 없음")은 사실과 다르다. `Source/Communication.Shared/Observability/CommunicationMetrics.cs`가 `Meter("Communication")`으로 계측 20종(`CreateCounter|CreateUpDownCounter|CreateHistogram` 20곳)을 노출하고, 이름·태그가 계약으로 문서화돼 있다([[../03-Reference/Observability|Observability]], 도입 `60662f8 feat(COM)-F01`). 미구독이면 태그·`TagList` 할당도 없고(`Instrument.Enabled` 선검사), 코드 레벨 집계도 있다(`Session.SentCount`/`ReceivedCount`/`DroppedCount`/`PendingMessages`/`PendingBytes` → `MessagePipeline`, `Source/Communication.Shared/Sessions/Session.cs:48-63`).

정정 범위: [[../01-Overview/Commercial-Risk-Scan|Commercial-Risk-Scan]] R11 행·최종 판정 줄·상태 갱신 줄·상세, [[../01-Overview/Production-Readiness-Review|Production-Readiness-Review]] 갭 #3과 앱 책임 줄. R11은 `[수용]` → `[부분]`(잔여: 앱의 OpenTelemetry/`MeterListener` 배선·대시보드·경보, Unity 서버 리스너 등록, `ActivitySource`는 아직 span 없음). 같은 파일의 깨진 단어("청urn" → "청크")도 고쳤다. 코드 변경 없음.

## 2026-11-30 — 끊김 통지·수신 큐 전달 순서 고정

리뷰 검증 중 `MessageChannelPath_DisconnectPolicy_DisconnectsWithRateLimitReason`가 1회 실패했다(재검토에서는 재현 불가로 기록). 원인을 코드로 확정: `Disconnected`는 리더 루프에서 즉시 통지되고(`Source/Communication.Shared/Messages/MessagePipeline.cs:1261`), 수용된 프레임의 디스패치는 별도 `DispatchLoopAsync`에서 일어나므로 핸들러가 바쁘면 **통지가 먼저 도착**한다. 블로킹 핸들러로 결정적으로 재현(통지 시점 `Delivered == 0`)했고, 기존 테스트는 보장되지 않는 순서를 단정하고 있었다. 테스트는 전달을 기다리도록 고쳤고(단정 유지), 순서 계약을 고정하는 테스트 `DisconnectPolicy_NotificationIsNotHeldBackByAHandler_AndTheAcceptedFrameIsStillDelivered`를 추가했다 — 통지는 핸들러 작업에 지연되지 않으며, 수용된 프레임은 통지 뒤 drain에서 정확히 1회 전달된다. 탐지력: drain의 `DispatchInline` 제거 변이에서 두 테스트 모두 `TimeoutException`으로 실패. [[../02-Architecture/Pipeline|Pipeline]]에 순서 계약을 명시했다. 게이트: build 경고 0/오류 0, 전체 `392/392`, `DisconnectPolicy` 3/3 ×3회.

## 2026-11-30 — 상용 리스크 R13 종결 (문서 정정)

[[../01-Overview/Commercial-Risk-Scan|Commercial-Risk-Scan]]의 R13(DTLS 핸드셰이크 키 내보내기·수신 레코드 할당)이 코드와 어긋나 있었다. 실측: 서버 개인키는 인증서별 1회 로드로 캐시되고(`Source/Communication.Network.RUDP.Shared/RudpDtlsHandshake.cs:47,102`, `fade2b9`), 수신 레코드는 풀 대여 버퍼를 소비 후 반환하며(`Source/Communication.Network.RUDP.Shared/RudpDtlsTransport.cs:31,96,106`, `43f8565`), `Source/Communication.Network.RUDP.Shared`의 `ToArray(` 호출은 0건(주석 1건)이다. 표 상태 셀·최종 판정 요약·상태 갱신 줄·상세 R13 항목을 `[해결]`로 정정했다. 남는 비용은 연결마다 `BcTlsCrypto(new SecureRandom())` 1회(프레임 경로 아님)뿐이다. 코드·테스트·공개 API 변경 없음.

## 2026-11-30 — COM-F09 재검토 잔여(F7) 보강

`ReconnectPhase.CircuitOpen`의 `Reason`이 **호출 경계를 넘어** 유지된다. 종전에는 실패 사유가 `RunAsync` 지역 변수라, 회로가 쿨다운 중일 때 새 `ConnectAsync`가 시작되면 그 호출에는 시도가 없으므로 사유가 `Error`로 되돌아갔다 — 문서화된 계약(`Configuration`·`Public-API`: "쿨다운을 연 실패의 사유")과 어긋났다. 사유를 커넥터 필드(`_lastFailureReason`)로 올려, 쿨다운을 연 실패가 어느 호출에서 났든 `CircuitOpen`이 그 사유(`Timeout` 등)를 보고한다. 공개 API·기본값·와이어 불변.

**탐지.** `CircuitOpenState_ReportsTheOpeningFailure_FromAnEarlierCall` — 임계 1·쿨다운 3초·`MaxAttempts` 1로 첫 호출에서 `TimeoutException` 열림 → 100ms 취소로 두 번째 호출(시도 없음). 수정 전 코드에서 `Expected: Timeout / Actual: Error`로 실패함을 일회용 스냅샷에서 실측했고, 수정 후 통과한다.

**게이트 실측.** Release build 경고 0 / 오류 0 · 전체 `391/391` 통과(직전 390 + 1) · `CircuitBreakerTests` 9/9 ×3회 · `git status` clean. 동작이 기존 문언과 일치하게 된 변경이라 Configuration·Public-API·Observability·ADR·`skills/`는 손대지 않았다.

## 2026-11-30 — COM-F09 재검토 잔여(F5) 보강

Wave 4 재검토(`.crew/reviews/lwave4-COM-rereview.md`, PASS_WITH_NOTES)가 남긴 F5 잔여를 닫았다. 파생 메시지 버스트가 **소수** rate에서 `ceil`로 올림되는지 고정하는 테스트(`DerivedMessageBurst_OfAFractionalRate_IsRoundedUp`, `MessagesPerSecond = 2.5` → 3건 수용·1건 드롭)를 추가했다. `Math.Ceiling`→`Math.Floor` 변이에서 이 테스트가 `Expected: 3 / Actual: 2`로 실패함을 실측했고(보강 전 변이는 0건 검출), `Max(1, …)` 절은 rate > 0이면 `ceil ≥ 1`이라 테스트로 관측할 수 없어 그대로 둔다. F7의 교차 호출 사유 잔여(새 `ConnectAsync` 시작 시 `Reason`이 `Error`로 초기화)는 이번 범위 밖으로 남긴다.

**게이트 실측.** Release build 경고 0 / 오류 0 · 전체 `390/390` 통과(직전 389 + 1) · 신규 필터 3회 통과 · `git status` clean. 공개 계약·기본값·와이어 불변이라 README·`skills/`는 그대로다(외부에서 관측되지 않는 테스트 보강).

## 2026-11-30 — COM-F09 리뷰 NOTE 해소 (3.3.0 후속)

Wave 4 리뷰(`.crew/reviews/lwave4-COM.md`)의 NOTE 9건을 닫았다. **계약·기본값·와이어는 불변**이고, 테스트 탐지력과 문언만 실측에 맞췄다. 결정 문언 정정은 [[../05-Decisions/0018-rate-limit-and-circuit-breaker|ADR 0018]] "리뷰 후속"에 남겼다.

**탐지력 복구(F1·F2).** 기본 off 폭주 테스트는 100건이 곧 파생 버스트 100이라 리밋을 "항상 on"으로 되돌려도 통과했다 — 200건으로 늘리고 파이프라인의 리미터 필드가 `null`이라는 리플렉션 단언을 넣어, 기본 on 되돌림이 즉시 실패한다. `ReconnectPolicy.Default`/새 정책의 `CircuitBreaker`가 `null`이라는 단언을 `Default_IsTheDocumentedPolicy`에 넣어 브레이커 기본 on 되돌림이 실패한다. 메시지 채널 생성자 경로의 기본 off도 별도 테스트로 고정했다.

**커버리지(F3·F6·F9).** 두 축을 동시에 켠 부분 소모 테스트(바이트 거부가 메시지 토큰을 쓰면 실패), 파생 버스트 테스트(3/s → 3건, 0.4/s → 1건; 바이트 축 3B/s → 3건), 바이트 버스트 30 용량의 정확 소진, 메시지 채널 `Disconnect` 정책(사유·예외·`action=disconnect`), 정책별 `action`/`reason` 태그 단언(Framed Drop/Disconnect·바이트 축 포함), 리미터 동시 호출 400건이 버스트 100을 넘지 않는지, 스트림 프레임이 메시지 예산을 쓰지 않는지(스트림 개설·데이터 뒤 메시지 2건 중 1건만 수용), 반개방 동시 프로브(동시 `ConnectAsync` 8건 → 시도 3회·열림 1·blocked 1), `MaxAttempts`+브레이커 조합(열림 1·blocked 0·`Stopped`).

**문언·동작 정정(F4·F7).** `communication.reconnect.blocked`는 "회로 때문에 시작하지 못한 시도"가 아니라 **쿨다운에 들어간 횟수**(열림 1회당 1회)이며 `MaxAttempts`로 즉시 종료된 열림은 세지 않는다 — Configuration·Observability·ADR 문언을 그렇게 고치고 `MaxAttempts` 조합 테스트로 고정했다(값이 `circuit_opened`와 항상 같지는 않다). `ReconnectPhase.CircuitOpen`의 `Reason`은 종전 항상 `Error`였으나 이제 쿨다운을 연 실패의 사유(`Timeout` 등)를 담는다.

**문서(F8·F9).** 커넥터 생성자 `(policy = null, transport = null)`는 **소스 호환·바이너리 비호환**임을 Public-API·Changelog에 명시했다(3.2.2로 컴파일한 어셈블리는 재컴파일). `ByteBurst`보다 큰 정상 프레임이 바이트 리밋 중 `Drop`에서 영구 거부되는 함정을 [[../03-Reference/Configuration|Configuration]]에 경고로 추가했다.

**탐지 근거(기능 제거 → 테스트 실패).** 리밋 기본 on → 기본 off 테스트, 브레이커 기본 on → 정책 기본값 테스트, 바이트 거부에서 메시지 토큰 소모 → 두 축 테스트, 파생 버스트 2배 → 파생 버스트 테스트, 바이트 축 `Has` 제거 → 바이트 테스트, framed `Disconnect`→`Drop` → Disconnect 테스트, 메시지 채널 `Disconnect`→`Drop` → 메시지 채널 Disconnect 테스트, `CircuitOpen` 사유 상수화 → 사유 테스트, blocked를 `MaxAttempts` 검사 앞으로 이동 → MaxAttempts 테스트, 스트림 분기를 리밋 뒤로 이동 → 스트림 예산 테스트가 각각 실패함을 실측했다.

**게이트 실측.** Release build 경고 0 / 오류 0 · 전체 `389/389` 통과(직전 377 + 12) · 신규/수정 필터 3회 `41/41` 통과 · `git status` clean. 문서 동기화: [[../03-Reference/Configuration|Configuration]](blocked 문언·바이트 버스트 경고·기본 off 문장), [[../03-Reference/Observability|Observability]](blocked 행), [[../05-Decisions/0018-rate-limit-and-circuit-breaker|ADR 0018]], [[../03-Reference/Public-API|Public-API]](`CircuitOpen.Reason`·바이너리 호환), `skills/communication-shared`, 이 Changelog. README는 공개 기능 변화가 없어 그대로다.

## 2026-11-30 — COM-F09 수신 레이트 리밋·서킷 브레이커 (3.3.0)

레이트 리밋도 서킷 브레이커도 없던 3.2.2에 두 보호를 **옵트인**으로 넣었다. `MessageQueueOptions.ReceiveRateLimit`과 `ReconnectPolicy.CircuitBreaker`가 둘 다 `null`(기본)이면 리밋 객체·브레이커 객체가 만들어지지 않고 수신 루프는 null 검사 한 번만 하므로 **와이어 바이트와 동작이 3.2.2와 동일**하다. 결정과 기각 대안은 [[../05-Decisions/0018-rate-limit-and-circuit-breaker|ADR 0018]].

**수신 레이트 리밋.** 연결마다 메시지·바이트 토큰 버킷 두 개를 두고, 프레임이 완성된 직후·압축 해제·역직렬화 이전에 검사한다. 바이트 비용은 프레임 바디 길이(4바이트 길이 접두 제외; 압축 프레임은 압축된 길이)다. 버킷은 **가득 찬 상태로 시작**하고 유휴가 길어도 용량을 넘지 않으므로 `MessageBurst`/`ByteBurst`가 곧 허용 버스트다 — 재연결 직후 재전송 같은 정상 폭주를 오탐하지 않는다. 두 축 중 하나라도 모자라면 **프레임 전체를 거부하고 토큰을 하나도 소모하지 않는다**(부분 소모는 거부된 프레임이 다른 축의 정상 트래픽을 잠식한다). `Drop`(기본)은 그 프레임만 버리고 세션을 유지하며 `dropped{reason=rate_limit}` + `rate_limit.rejected{reason=messages|bytes, action=drop}`를 남긴다. `Disconnect`는 `DisconnectReason.RateLimit` + `InvalidOperationException`으로 끊는다(fail-closed, 기존 사유·예외 계약 유지). 두 축 모두 0인 옵션은 파이프라인 생성 시 `ArgumentException`이다 — "켰다"와 "아무 축도 정하지 않았다"를 조용히 같은 뜻으로 만들지 않는다. 스트림 프레임은 제외한다(스트림 윈도우가 이미 바이트를 제한하고, 조각 거부는 스트림 회계·순서를 깬다). 메시지 채널(RUDP) 경로는 풀 버퍼를 빌리기 **전에** 같은 검사를 한다.

**표준 API 검토.** `System.Threading.RateLimiting`은 `netstandard2.1` 인박스가 아니다 — 실측 프로브 결과 `P.cs(1,24): error CS0234: 'System.Threading' 네임스페이스에 'RateLimiting' 형식 또는 네임스페이스 이름이 없습니다. 어셈블리 참조가 있는지 확인하세요.`였고 `NETStandard.Library.Ref 2.1.0` 참조 어셈블리에도 해당 어셈블리가 없다. NuGet 패키지를 더하면 "추가 의존성 금지" 요구와 충돌하므로 필요한 두 카운터만 담은 토큰 버킷을 직접 구현했다(패키지의 큐·리스 추상화는 수신 루프에 맞지 않는다).

**서킷 브레이커.** `ReconnectPolicy.CircuitBreaker`(`CircuitBreakerPolicy.FailureThreshold` 기본 5, `Cooldown` 기본 30초)를 켜면 `ReconnectingConnector`가 임계 연속 실패에서 회로를 열고 쿨다운 동안 **시도를 시작하지 않는다** — 지수 백오프는 간격을 늘릴 뿐 쉬게 하지는 않는다. 쿨다운 만료 뒤 **반개방 프로브 1건**이 나가고, 성공하면 회로를 닫아 `Reconnected`(`Attempt` 0), 실패하면 재쿨다운한다. 열린 상태는 `ReconnectPhase.CircuitOpen` + 남은 쿨다운(`ReconnectState.NextDelay`)으로 통지한다. `Attempt`는 실제 시도만 세고, `MaxAttempts`는 그대로 시도 상한이며, 쿨다운은 `NextDelay` 대기를 **대체**한다(겹치지 않는다). 커넥터 생성자의 `transport` 인자는 선택이라 기존 **소스** 호출부는 그대로지만, 생성자 시그니처가 바뀌어 3.2.2로 컴파일한 어셈블리는 재컴파일해야 한다(2026-11-30 리뷰 후속).

**계측.** `communication.rate_limit.rejected`(`reason`, `action`), `communication.reconnect.blocked`, `communication.reconnect.circuit_opened`를 추가하고 드롭 집계는 기존 `communication.messages.dropped{reason=rate_limit}`로 유지했다. `communication.<영역>.<사건>` 이름 규약, `Instrument.Enabled` 게이트, 소문자 스네이크 태그를 그대로 따르며 `DocumentedInstruments` 테스트에 세 이름을 추가했다.

**회귀 14건.** `ReceiveRateLimitTests` 9건 — 메시지 한도, 바이트 한도, 버스트 허용, `Disconnect` 정책(`RateLimit` + 예외), 기본 off 폭주 100건 수용, 메시지 채널 경로 드롭, 옵션 검증, 축 없는 옵션 거부, 버킷 리필·상한. `CircuitBreakerTests` 5건 — 정책 검증, 임계 도달·쿨다운 중 시도 차단, 반개방 성공으로 닫힘, 프로브 실패 재개방, 기본 off 백오프 불변. 되돌림 프로브 2건이 기본값 불변을 고정한다: `DefaultOff_FloodIsAccepted_WithoutRateLimitInstrumentation`, `DefaultOff_RetriesOnTheBackoffSchedule_WithoutCircuitStates` — 2026-11-30 리뷰 후속에서 200건 폭주·리미터 null 단언·정책 기본값 단언으로 탐지력을 강화했다(위 항목).

**게이트 실측.** Release build 경고 0 / 오류 0 · 전체 `377/377` 통과(직전 363 + 14) · 신규 필터 3회 `14/14` 통과 · `git status` clean. 문서 동기화: ADR 0018, Configuration(옵션 행 + 레이트 리밋 절 + 서킷 브레이커 절), Observability(3 인스트루먼트 + `action` 태그), Public-API(옵션·정책·`DisconnectReason.RateLimit`·`ReconnectPhase.CircuitOpen`·ctor), Security(가드 표·남은 구멍·체크리스트), Pipeline·Data-Flow, README, `skills/communication-shared`, 이 Changelog. 버전 3.3.0(8개 Source 패키지).

## 2026-11-30 — RUDP 전송 기원 FlowControl 단절의 예외 전파 (CI 플레이크 근본 수정)

Linux CI `Publish NuGet` run 46364773749의 verify에서 `RudpLoopbackTests.ReceiveOverflow_OnMessageChannel_DisconnectsFailClosed`가 `RudpLoopbackTests.cs:599` `Assert.NotNull(serverError)`에서 실패했는데 `serverReason == FlowControl`은 통과했다. round-1 감사에서도 13회 중 1회 같은 실패가 관측된 상태다. **테스트를 늦추거나 단언을 빼지 않고** 계약과 구현을 확인해 닫았다.

**원인 1 — 전송 기원 단절은 예외를 구조적으로 잃었다(결정적 결함).** 단절 사유는 예외와 함께 `Session.MarkDisconnected(reason, exception)`에 도달하지만, 전송 계층이 스스로 단절을 알리는 경로는 `RudpDtlsTransport.FailClosed` → `RudpMessageChannel.NotifyTransportDisconnected(reason)` → `RudpTlsChannel.OnInnerDisconnected(reason)` → `RudpSession.OnTransportDisconnected(reason) => MarkDisconnected(reason, null)`로 **예외 매개가 아예 없었다**. `Session`은 `_disconnectGate`로 exactly-once 래치하므로 파이프라인의 흐름 제어 경로(`InvalidOperationException` 포함)와 전송 경로(`null`)가 같은 세션에서 경쟁하면 **먼저 래치한 쪽이 계약을 결정**했다. 계측 실험(로컬 임시 로깅, `Session.cs` 원복) 근거: 수정 전 Release 전체 스위트 2병렬 16회에서 `FlowControl` 래치 16건이 전부 `exc=NULL`(스택: `FailClosed` ← `OnRecordReceived` ← `InjectRecord`), 파이프라인 경로 16건은 전부 `InvalidOperationException`이었다 — TLS 경로에서 예외 손실은 확률이 아니라 **100% 재현**이었다.

**원인 2 — 테스트가 두 필드를 따로 게시해 관측 창을 만들었다.** 이 테스트는 `serverReason`과 `serverError`를 각각 다른 시점에 쓰고 폴링 스레드가 따로 읽어, 사유는 보이는데 예외는 아직 보이지 않는 순간이 이론적으로 가능하다. CI 실패가 `Reason` 통과 + `Exception` null로 나타난 정확한 증상이다. 이제 단절 인자를 **한 스냅숏(`DisconnectedEventArgs`)으로 `Volatile.Write`/`Volatile.Read`** 해 사유와 예외를 항상 함께 관측한다(단언은 그대로: `FlowControl` + 비null + `"flow control"` 포함).

**수정 (8 파일).** ①`IRudpTransportEvents`: `AddTransportDisconnectedHandler(Action<DisconnectReason, Exception?>)`, `TryConsumeLatchedDisconnect(out DisconnectReason, out Exception?)` — 내부 인터페이스라 공개 표면 불변. ②`RudpMessageChannel`: `_latchedException` 필드, `TransportDisconnected` 이벤트 2-인자화, `NotifyTransportDisconnected(reason, exception = null)` 기본 인자로 기존 호출부 호환. ③`RudpTlsChannel`: 프록시·`OnInnerDisconnected`·`FailReceivePump`가 예외 전달. ④`RudpDtlsTransport.FailClosed`: `InvalidOperationException("RUDP DTLS inbound queue exceeded its cap ({records} records / {bytes} bytes, next record {n} bytes); disconnecting (flow control, fail-closed).")`을 만들어 추적 로그·래치에 함께 전달 — **상한 초과 시 원인 메시지 포함** 요구 충족. ⑤`RudpNetHost.ReleaseChannel(reason, exception = null)`: 정상 종료(Stop·피어 종료)는 종전대로 null. ⑥`RudpSession`: 래치 소비 시 예외도 함께 `MarkDisconnected`.

**회귀.** 신규 `RudpTlsTests.InboundQueueOverflow_DisconnectedEventCarriesTransportCause` — DTLS 수신 큐 상한을 넘기면 `FlowControl` + `InvalidOperationException` + 상한·레코드 크기 문구를 단일 스냅숏으로 단언한다. 되돌림 프로브: 소스 6파일만 `git stash`로 되돌린 빌드에서 이 테스트가 `Assert.NotNull() Failure: Value is null`로 실패(CI와 동일 증상)했고, 복원 후 통과. 계측 재실행(3회 전체 스위트)에서는 `FlowControl` 래치 9건 **전부 예외 포함, null 0건**.

**게이트 실측**: Release build 0경고/0오류 · 전체 363/363 통과(3회 반복) · `--filter ReceiveOverflow` 20회 0실패 · `--filter RudpLoopback` 3회 각 23/23 통과. 문서 동기화: `DisconnectedEventArgs` XML, [[../03-Reference/Public-API|Public-API]], [[../01-Overview/Feature-Spec|Feature-Spec]] F2-3, [[../02-Architecture/Data-Flow|Data-Flow]], [[../03-Reference/Configuration|Configuration]], [[../04-Guides/Security|Security]], `README.md`, `skills/communication-shared`·`skills/communication-rudp`. 이로써 2026-11-30 이전 항목 「RUDP 전송 끊김 통지는 null」 서술은 **폐기**(그 항목은 당시 사실 기록으로 남긴다).

## 2026-11-30 — mTLS 실패 사유 정규화 (Linux CI 거부 사유 회귀)

Linux 러너의 `TcpMtlsRotationTests.MutualTls_ClientCertificateRejectedByValidation_FailsClosedAndRecordsReason` 실패를 원인부터 확인해 **계약을 느슨하게 만들지 않고 코드를 계약에 맞췄다**. 두 가지가 섞여 있었다.

**원인 1 — 관측 타이밍(CI 플레이크).** `communication.handshakes.failed`는 공용 헬퍼(`TlsHandshake.AuthenticateAsync`)가 던지기 직전에 기록하고, `communication.connect.rejected`는 리스너 catch가 **async 홉을 건넌 뒤** 기록한다. 테스트는 전자만 10 ms 폴링으로 기다린 뒤 후자를 즉시 단정해 그 한 번의 스케줄링 지연에 걸렸다. 같은 커밋(v3.2.0=11c6c2b)에서 동일한 ubuntu verify 잡이 3회 돌았고 `tcp/v3.2.0`·`rudp/v3.2.0`는 통과, `v3.2.0`만 실패했다 — 플랫폼 결정론이 아니라 비결정적이라는 증거다(Docker Ubuntu 24.04에서 단독 60회·전체 7회 재현 실패). 테스트는 이제 두 인스트루먼트를 **모두** 기다린다(같은 성질, 전달 지연만 허용).

**원인 2 — 사유가 콜백에만 붙던 결함(계약 구멍).** `RequireClientCertificate=true`에서도 거부 사유는 앱 콜백(`ClientCertificateValidation`)이 결정한 경우에만 `client_certificate`였고, 콜백 없는 OS 기본 검증 거부와 **인증서 미제시**는 두 플랫폼 모두 `tls_handshake`였다. 이제 리스너는 `RequireClientCertificate`면 콜백 유무와 무관하게 관측 래퍼를 설치한다 — 콜백이 없으면 플랫폼 기본 판정 규칙(`SslPolicyErrors == None` = 수락)을 그대로 대신 물어 **피어 인증서 때문에 실패한 핸드셰이크를 전부 `client_certificate`로 계상**하고, 지문·`SslPolicyErrors`는 로그에 남긴다(주체 미노출). 수락/거부 결과 자체는 종전 플랫폼 판정과 같다(Windows Schannel·Ubuntu OpenSSL 양쪽 실측). 클라이언트측 `server_certificate`는 범위 밖이라 종전대로 `RemoteCertificateValidation` 콜백 거부에만 붙는다.

**회귀 고정** — 새 테스트 `MutualTls_DefaultValidationRejectsClientCertificate_FailsClosedAndRecordsReason`(콜백 없이 기본 검증 거부), `MutualTls_RequiredButClientPresentsNone_NeverCarriesTraffic`에 사유 단정 추가. 정규화 매핑을 제거하면 두 테스트가 실패함을 확인했다(되돌림 프로브). Windows·Linux 모두 362 통과.

## 2026-11-30 — COM L 웨이브3 리뷰 BLOCK 해소 (F1·F2) + NOTE 정정

리뷰 `.crew/reviews/lwave3-COM.md`가 3.2.0 스트리밍 채널에서 잡은 BLOCK 2건을 **코드를 ADR 계약에 맞추는 방식**으로 닫았다. 둘 다 "문서·ADR이 약속한 fail-closed·회계가 코드에서는 조용히 실패하던" 경우다.

**F1 — fail-closed 리셋이 상대에게 도착하지 않았다.** `StreamMultiplexer.OnData`가 받은 프레임의 오프너 플래그를 그대로 리셋에 되돌려 쓰고 있었다. 리셋의 플래그는 **그 리셋을 보낸 쪽**이 스트림을 열었는지를 뜻하므로, 되돌려 쓰면 상대는 자기 사전(`_local`)이 아니라 빈 사전(`_remote`)을 뒤져 리셋을 버린다. 결과: 수신 상한(`MaxStreamBytes`)·화이트리스트 위반처럼 수신 측이 리셋을 보낸 경우 수신 스트림만 닫히고, **송신자의 `WriteAsync`는 예외 없이 매달렸다**(프로브: 2KB write, 완료 안 됨·오류 없음·수신 측 스트림은 닫힘). 좌표 오용(`ProtocolError`) 리셋도 같은 이유로 도달하지 못했다. 이제 `OnData`는 **발신자 기준 플래그**(`!opener`)로, 상한 위반 경로는 핸들 기준 내부 오버로드(`SendResetAsync(handle, reason)`)로 보낸다 — `OnOpen` 거절 경로가 이미 쓰던 형태다. `OnLocallyAborted`도 같은 오버로드로 합쳤다.

**F2 — 취소된 write가 크레딧을 태웠다.** `WriteAsync`는 크레딧을 예약하고 `_sentBytes`를 올린 뒤 전송을 시작하는데, 스트림 프레임의 **와이어 게이트 대기**는 호출자 토큰으로 한다. 그 대기에서 취소되면 프레임은 와이어에 나가지 않았는데 크레딧과 누적 바이트만 소모되어 **창이 영구히 줄고** 같은 스트림의 다음 write가 영원히 대기했다(프로브: 취소 후 재시도 write 미완료, 스트림 재사용 불가). 이제 취소 예외에서 그 조각의 크레딧·누적 바이트를 반납한다(`StreamHandle.RefundSend`) — 실제 채널 write는 전송 토큰으로만 일어나므로 호출자 취소는 "대기만 깬" 상태이고, 반납이 회계 불변식("크레딧 = 실제 와이어에 나간 바이트")을 복원한다. 취소는 종전처럼 즉시 끝난다.

**NOTE 정정.** (F3) 스트림별 재정의로 실제 적용되는 값은 `MaxStreamBytes`·`InitialWindowBytes`·`MaxChunkBytes` 셋뿐임을 Configuration·Public-API·스킬에 명시했다 — `MaxTotalBytes`·`MaxConcurrentStreams`·`AllowedRoutes`·`MaxRouteLength`는 **수신 측·파이프라인 전역 정책**이라 여는 쪽이 넘겨도 무시된다. 계약을 새로 만들지 않으려고 예외를 던지도록 바꾸지는 않았다(리뷰가 허용한 문서화 경로). (F4) 압축+스트림 플래그를 동시에 세운 프레임이 `frame_too_large`로 잘못 계상되던 것을 `stream_protocol`로 바로잡고, Observability 드롭 사유 목록에 `stream_unexpected`·`stream_protocol`을 채웠다. (F5) 이 문서 3.2.0 항목의 검증 수치와 되돌림 서술을 실제 측정으로 정정했다(아래 3.2.0 항목). (F6) 쓰이지 않던 `StreamFrame.MaxBodyBytes`를 지웠다. (F7) half-close 직후 항목 제거와 `_totalBuffered` 회계의 관계를 주석으로 남겼다. `04-Guides/Streaming.md`의 `ProtocolError`·취소·백프레셔 서술, ADR 0017 결정 3·6, README 스트리밍 절도 코드와 맞췄다.

**검증.** build 경고 0·오류 0, 전체 `dotnet test` **361건 실패 0**(직전 358 + F1 1 + F2 1 + F4 1), `--filter StreamChannelTests` **17건 3회 연속 실패 0**, `git status` clean. 되돌림 프로브 2건: (1) F1을 되돌리면 `ReceiverLimit_ResetsTheOpenerWriteFailClosed`가 `TimeoutException`(매달림)으로, `IdMisuse_DataForUnknownStreamIsReset`가 리셋 플래그 검사에서 실패한다 — 2건이 잡는다. (2) F2의 반납을 지우면 `CancelledWrite_KeepsTheCreditAndStaysWritable`이 재시도 write 타임아웃으로 실패한다 — 1건이 잡는다. 복원 후 전부 재통과.

## 2026-11-30 — COM-F08 스트리밍 채널 (3.2.0)

COM L 웨이브3 요구를 **옵트인**으로 넣었다. `MessageQueueOptions.Streams`가 `null`(기본)이면 스트림 코드 경로·와이어 게이트·버퍼가 아예 없고 **와이어 바이트가 3.1.0과 동일**하며 `OpenStreamAsync`가 `NotSupportedException`을 낸다 — 켠 앱만 동작이 바뀐다. 결정·기각 대안·되돌림 근거: [[../05-Decisions/0017-streaming-channel|ADR 0017]].

**새 프레이밍을 만들지 않았다.** 스트림 프레임은 기존 길이 접두사 프레임 그대로이고, 길이 필드의 **비트 30**(`LengthPrefixFramer.StreamFlag`)이 스트림 표시다(비트 31은 COM-F06 압축). 바디는 10바이트 헤더(`op`, 오프너 플래그, `int32` 스트림 id, `int32` 인자, 선택 바디)이고 opcode는 `Open=1`/`Data=2`/`Complete=3`/`Reset=4`/`Window=5`. 그래서 메시지와 스트림이 **한 연결을 공유**하고, 두 비트를 같이 세운 프레임은 프로토콜 위반으로 `DisconnectReason.Error` 단절이다. 압축을 끈 파이프라인이 스트림 프레임을 받으면 `stream_unexpected`, 스트림을 끈 피어가 받으면 `Reason` 그대로 `Error` — 어느 쪽도 바이트를 메시지로 오독하지 않는다(fail-closed).

**id 공간은 방향별로 갈랐다.** 스트림 id는 `int32`이고, 프레임의 **오프너 플래그**(이 프레임을 보낸 쪽이 스트림을 열었는가)가 그 id를 어느 사전(`_local`/`_remote`)에서 찾을지 정한다. 클라이언트/서버 역할도, id 협상도, 충돌 해소도 필요 없고 두 쪽이 같은 번호를 동시에 써도 서로 다른 스트림이다. 없는 id로 온 `Data`는 좌표 오용으로 보고 `ProtocolError` 리셋을 돌려보낸다(연결은 유지 — 악의적 피어가 남의 스트림을 건드리지 못한다).

**흐름 제어는 크레딧 창이다.** 수신 버퍼는 스트림당 `InitialWindowBytes`(기본 256KB)를 넘을 수 없고, 소비한 만큼 `Window` 프레임으로 되돌려 준다(반 창 이상 모였을 때, 또는 버퍼가 비면 즉시). 창이 빈 송신자의 `WriteAsync`는 **대기**한다 — 느린 소비자가 메모리를 무제한으로 먹지 못하고, 큰 write는 `MaxChunkBytes`(기본 64KB)로 쪼개져 조각마다 크레딧을 기다린다. 크레딧·데이터 깨우기는 기존 `SignalGate`를 재사용하되 **단발성 게이트**라 대기 후 `ResetPendingAndResignalIf`로 조건을 재확인한다(두 번째 신호가 유실되면 영원히 잠들던 교착을 테스트가 잡아냈다).

**상한·취소·반쪽 닫힘.** `MaxStreamBytes`(스트림당 128MB)·`MaxTotalBytes`(전체 미소비 버퍼 64MB)·`MaxConcurrentStreams`(수락 16) 초과는 **잘라내지 않고** `TooLarge`/`TooManyStreams`로 리셋한다. `CompleteAsync()`는 송신 방향만 닫는 half-close(상대 `ReadAsync`가 0을 돌려주는 것은 정상 종료+소진), `Abort()`는 양방향 리셋, 끊김은 모든 스트림을 `Disconnected` 사유로 실패시킨다. 방향별 대기 1건 제한(`InvalidOperationException`)으로 바이트 순서를 조용히 섞지 않는다.

**전송.** TCP·IPC(바이트 채널)에서 동작하고, 스스로 프레이밍하는 `IMessageChannel`(RUDP) 파이프라인은 옵션을 켜면 생성 시 `ArgumentException`으로 **명시적으로 거부**한다. 스트림 프레임 쓰기는 메시지 배치와 **같은 와이어 게이트**(`SemaphoreSlim(1,1)`)를 공유해 배치 중간에 끼어들지 않으며, 게이트는 스트림을 켤 때만 할당된다.

**검증.** build 경고 0·오류 0, `dotnet test Communication.sln -c Release --no-build` **358건 전부 통과**(직전 343 + 스트림 15, 3회 연속 스트림 필터 15/15), `git status` clean. 되돌림 프로브 2건(스트림 15건 기준, 2026-11-30 리뷰에서 실측 정정): (1) `MessagePipeline`의 스트림 분기를 지우면 **11건**이 잡는다 — 8건 실패, 3건은 스트림 프레임이 메시지로 디시리얼라이즈되며 교착해 스위트가 끝나지 않았다(890초 중단). `MessageChannelPipeline_RejectsStreamingConfig`는 이 되돌림에서도 통과한다(옵션 거부는 프레임 수신 경로와 무관). (2) `LengthPrefixFrameReader`의 플래그 마스킹을 `~CompressedFlag`로 되돌리면 **10건**이 잡는다 — 8건 실패, 2건 교착(스트림 프레임 길이가 1GB대로 읽힌다). 복원 후 전부 재통과. 문서: ADR 0017, `04-Guides/Streaming.md`, Configuration(`Streams` 행 + `StreamOptions` 절), Public-API(스트리밍 절), README, `skills/communication-shared`·`communication-tcp`·`communication-ipc-stream`, 버전 3.2.0.

## 2026-11-30 — COM L 웨이브2 리뷰 BLOCK 해소 (F1·F2)

리뷰 `.crew/reviews/lwave2-COM.md`의 BLOCK 2건을 **코드를 계약에 맞추는 방식**으로 닫았다. 두 건 모두 문서가 이미 주장하던 보장을 코드가 실제로는 지키지 못하던 경우다.

**F1 — 우선순위 수준 간 라운드로빈.** 종전 `SendQueue`는 "가장 높은 비어있지 않은 수준"과 "가장 낮은 비어있지 않은 수준" 두 곳만 골랐다. 그래서 `PriorityLevels = 3`에서 중간 수준은 최고 수준이 포화된 동안 사실상 무한정 대기했고(프로브: high 40·low 40·mid 2, burst 2 → 중간 수준 첫 서비스가 61번째), 문서의 "저우선 최악 지연 N+1건"은 2수준에서만 참이었다. 큐를 **수준 간 라운드로빈**으로 바꿨다: 최고 수준부터 아래로 내려가며 수준마다 `PriorityAntiStarvationBurst`건까지 서비스하고, 수준 `0`의 차례는 1건으로 끝나 최고로 되감긴다(수준 내부는 FIFO). 따라서 다른 수준이 앞서 나갈 수 있는 양은 최대 `(PriorityLevels-1) × burst`건이고 저우선 메시지는 최악 `(PriorityLevels-1) × burst + 1`번째에 나간다 — 2수준이면 종전 `burst+1`과 **완전히 같은 순서**이고(기존 2수준 테스트가 그대로 통과), 3수준 이상에서도 같은 상한이 성립한다. `burst = 0`은 라운드로빈 **대신** 엄격 우선순위(최고 비어있지 않은 수준이 항상 이김, 저우선 굶주림은 앱의 명시 선택)이며 이것도 3수준에서 테스트로 고정했다. 단일 수준 경로는 종전 그대로 단일 FIFO(분기 1개, 할당 변화 0)이고 기본값은 불변이다. 새 테스트 `MoreThanTwoLevels_ServeEveryLevelWithinTheRotationBound`(3·4수준 Theory)는 수준마다 12건을 포화시킨 뒤 **모든 수준의 연속 서비스 간격이 `(levels-1)×burst` 이내**임을 실측하고, `BurstZero_IsStrictPriorityForIntermediateLevelsToo`는 opt-out 규칙을 고정한다.

**F2 — 해제 한도를 정확한 바이트 수로.** 종전 해제 루프는 `written == buffer.Length`로 버퍼가 찼는지만 봤는데 `ArrayPool.Rent(1000)`은 1024짜리를 돌려주므로, 한도 1000에서 1001~1024바이트 확장이 그대로 통과했다(1025바이트부터 거부). 이제 루프는 대여 배열 길이가 아니라 **`min(buffer.Length, MaxDecompressedFrameBytes)` 창**을 채우고, 그 창이 한도에 닿으면 1바이트 프로브로 "정확히 한도"와 "초과"를 구분한다 — 판정 기준이 실제 해제 바이트 수다. 테스트는 `DecompressedFrame_WithinTheLimit_IsAccepted`(한도 1000에 정확히 1000, 한도 1024에 1024, 한도 4096에 3000 — 버킷 여러 개를 넘는 성장 경로)와 `DecompressionBomb_ClosesTheConnectionAndCountsTheDrop` Theory(한도 1000에 1001·1024·64KB, 한도 4096에 4097)로 교체·확장했다.

**문서.** ADR 0016 A4·B5·비용, Configuration 2행 + 마이그레이션 표, README QoS·압축 절, `Document/02-Architecture/Pipeline.md`, CONTEXT, `skills/communication-shared`를 최종 코드에 맞췄다 — "N+1"은 2수준의 특수값으로 남기고 일반 상한 `(PriorityLevels-1)×N + 1`을 명시했으며, 라운드로빈 대신 쓰는 규칙으로 `burst = 0`(엄격 우선순위)을 문서화했다.

**검증.** build 경고 0·오류 0, `dotnet test Communication.sln -c Release` **343건 전부 통과**(직전 333 + F1 4 + F2 6, 3회 연속), `--filter MessageQueue` 3회 연속 42건 실패 0, `git status` clean. 되돌림 프로브 2건: `MessagePipeline.cs`만 되돌리면 F1 Theory가 중간 수준 첫 서비스 18·25·15건(상한 4·3·8)으로 3케이스 실패하고, F2 Theory의 한도 1000·1001/1024 케이스가 단절 없이 통과해 버려 실패한다 — 복원 후 전부 재통과. 이번 변경과 무관한 기존 테스트 레이스(`MessagePipelineSendRejectionTests`가 대기 조건 `failures`를 먼저 읽고 `observed`를 나중에 읽던 것) 1건도 함께 바로잡아 전체 스위트를 결정적으로 만들었다.

## 2026-11-30 — COM-F05 QoS 정책 · COM-F06 페이로드 압축 (3.1.0)

COM L 웨이브2 요구 두 건을 **옵트인**으로 넣었다. 두 기능 모두 기본값이 3.0.0 동작 그대로이고(단일 FIFO·무제한 예산·압축 off), 와이어 바이트까지 불변임을 테스트로 고정했다 — 켠 앱만 동작이 바뀐다. 결정 근거·벤치: [[../05-Decisions/0016-qos-and-payload-compression|ADR 0016]].

**COM-F05 — QoS(우선순위·전달 보장).** `SendOptions`에 `Priority`(기본 0, 높을수록 급함)·`Category`(기본 null)를 추가하고 `MessageQueueOptions`에 `PriorityLevels`(기본 1 = 단일 FIFO, 최대 16)·`PriorityAntiStarvationBurst`(기본 16, 0 = 엄격 우선순위)·`CategoryByteBudgets`(`init` 전용)를 확장했다. 새 공개 타입은 없다 — 우선순위·범주는 모든 송신에 이미 흐르는 `SendOptions`에 붙고, 큐 정책은 기존 옵션 타입에 붙었다. 파이프라인 큐는 수준별 `ConcurrentQueue`를 감싼 내부 `SendQueue`로 바뀌어 비어있지 않은 수준을 라운드로빈으로 순환하고(최고 → … → 0 → 최고, 수준 내 FIFO, 한 차례 N건·수준 `0`은 1건), 어떤 수준도 `(PriorityLevels-1)×N`건 넘게 기다리지 않는다(2수준이면 `N+1` — 2026-11-30 리뷰 BLOCK 해소에서 중간 수준 굶주림을 고치며 라운드로빈으로 교체, 아래 항목). `Priority`가 `0..PriorityLevels-1` 밖이면 `EnqueueAsync`가 `ArgumentOutOfRangeException`으로 즉시 거부한다(기본 1단계에서 `Priority=1`도 예외 — 무시하면 앱이 우선순위를 걸었다고 오해한다). 범주 예산은 `MaxPendingBytes`(ADR 0014 R5)의 예약→격리→반납 회계를 그대로 재사용해 범주별 카운터만 더했다: 초과 송신은 대기가 아니라 격리(`SendRejectedException`, `dropped{reason=category_budget}`)이고 예약·반납은 모든 경로에서 정확히 1회다.

**COM-F06 — 페이로드 압축.** 압축을 전송이 아니라 **파이프라인 프레이밍**에 넣었다 — 와이어는 여전히 `[int32 길이][바디]`이고, 압축 프레임은 그 길이의 **최상위 비트**(`LengthPrefixFramer.CompressedFlag`)로 표시된다(유효 길이 ≤ 64MB이라 압축 안 한 프레임에는 이 비트가 설 수 없다). 그래서 기본 off에서 기존 프레임 바이트가 3.0.0과 완전히 같고, 프레임 헤더 크기·매직·핸드셰이크 협상이 늘지 않는다. 알고리즘은 BCL 내장 Brotli(`CompressionLevel.Fastest`) — `netstandard2.1`에 `ZLibStream`이 없고 외부 의존을 늘리지 않기 위함이며, `Fastest`는 지연 민감 게임 트래픽에서 압축률보다 CPU·지연을 우선한 선택이다. `CompressionThresholdBytes`(기본 512) 미만은 **압축을 시도조차 하지 않고**, 임계 이상이어도 결과가 원본보다 작지 않으면 원본을 쓴다. 해제 폭탄은 `MaxDecompressedFrameBytes`(기본 4MB) 예산으로 방어하고 초과 시 부분 결과를 버린 뒤 `reason=decompression_bomb` + `DisconnectReason.Error` 단절(fail-closed) — 손상 스트림 `decompression_error`, 압축을 끈 피어가 플래그 프레임을 받으면 `compression_unexpected`로 같은 처리다. `IMessageChannel`(RUDP) 경로는 파이프라인 프레임 헤더가 없어 옵션을 켜면 생성 시 `ArgumentException`. 계측: `communication.compression.sent|received|bytes_saved`, 파이프라인 카운터 `CompressedSendCount`/`DecompressedReceiveCount`, 리더 `LastFrameCompressed`.

**벤치(ADR 0016 §벤치).** 합성 JSON 페이로드, 와이어 바이트는 `IByteChannel` 계수, 압축 µs는 Brotli 단독 중앙값. 512B에서 대역 **21.7%**, 4KB **2.8%**, 64KB **0.2%**로 줄고 압축 비용은 4.8~14.2µs/메시지다. 64·128·256B는 압축을 시도하지 않아 바이트·CPU 모두 **손해 0** — 임계 512B의 근거다.

**검증.** build 경고 0·오류 0, `dotnet test Communication.sln -c Release --no-build` **333건 전부 통과**(기존 316 + F05 8 + F06 9), `--filter MessageQueue` 3회 연속 32건 실패 0, `git status` clean. 되돌림 프로브: `DefaultOff_WritesTheUncompressedFrameBytesUnchanged`가 압축 off 프레임을 `{5,0,0,0,"hello"}` 바이트로 고정하고, F05 리팩터링 후에도 기존 예산 테스트 15건이 그대로 통과한다. 문서: ADR 0016, Configuration(옵션 6행 + 마이그레이션 표), README, Public-API, Observability, Pipeline, CONTEXT, `skills/communication-shared`·`communication-rudp`, 버전 3.1.0.

## 2026-11-29 — COM L 웨이브1 리뷰 BLOCK 해소 (F1·F2·F3)

리뷰 `.crew/reviews/lwave1-COM.md`의 BLOCK 3건을 코드·문서 계약 기준으로 닫았다. 동작 변경은 없다 — 코드는 이미 좌표사 결정대로 동작하고(Windows UDS 경로 지원, 피어 UID 옵션은 fail-closed 거부), 문서가 코드와 어긋나던 서술과 검증 공백을 고쳤다.

**F1 — Windows UDS 정책.** 좌표사 결정은 "Windows에서 UDS 경로는 지원하되 피어 UID 옵션은 미지원, 요청 시 fail-closed 거부"다. `UdsListener.Start`는 이미 `RequiredPeerUserId`가 설정된 Windows에서 `bind` 전에 `PlatformNotSupportedException`을 던지지만, ADR 0015·Feature-Spec·Configuration·Public-API·CONTEXT·README·Changelog·`skills/communication-ipc-stream`이 "Windows UDS 미지원"으로 서술해 코드와 반대였다. 해당 서술을 경로 지원·피어 UID/퍼미션 미지원·옵션 설정 시 fail-closed로 정정했다. `UdsTransportTests.Uds_PeerCredentials_OnWindows_StartFailsClosed`는 Windows에서 거부 이유·연결 수 0을 확인하고, **거부가 bind 전에 일어나 같은 경로를 옵션 없이 기동할 수 있음**까지 고정한다(Unix 전용 스킵 테스트를 근거로 쓰지 않는다).

**F2 — 인증서 거부 사유 계약.** 코드가 내는 사유 집합과 문서를 일치시켰다. `client_certificate`/`server_certificate`는 **검증 콜백이 거부를 결정한 경우에만** 나오고, 콜백 없는 OS 기본 검증 거부는 `tls_handshake`(시간 초과 `timeout`)다. Observability·Configuration·Public-API·Feature-Spec·README·ADR 0015·Changelog·`skills/communication-tcp`에 이 조건을 명시하고, `TcpMtlsRotationTests.Tls_DefaultOsValidationRejection_RecordsTlsHandshakeNotServerCertificate`로 기본 경로가 `tls_handshake`이고 `server_certificate`가 아님을 고정했다(기존 콜백 경로 테스트가 두 인증서 사유를 고정한다).

**F3 — `transport=ipc` 계측 검증.** 주장을 삭제하지 않고 실제 계측 합류를 검증하는 테스트를 추가했다. `UdsTransportTests.Uds_Metrics_JoinTheIpcTransportTag`는 `MeterListener`로 `communication.connect.attempts`·`sessions.active`·`messages.sent`·`messages.received`가 모두 `transport=ipc`로 기록됨을 확인한다(새 계기 이름 없음).

**검증.** build 경고 0·오류 0, `dotnet test Communication.sln -c Release --no-build` **316건 전부 통과**(기존 314 + 신규 2), `--filter Uds` 3회 연속 13건 실패 0. 문서: 이 Changelog·Feature-Spec 테스트 수(12→13).

## 2026-11-29 — COM-F04 UDS IPC 전송 · COM-F07 TCP 상호 TLS·인증서 회전 (3.0.0)

L 기능 감사 COM-F04·COM-F07을 함께 넣었다. 두 요구 모두 공개 표면 추가이고 IPC 패키지는 아직 미배포이므로 버전을 **2.9.4 → 3.0.0**으로 올렸다(IPC 패키지 게시는 이번에도 하지 않는다 — nuget.org 키 스코프 이슈). 근거·정책·마이그레이션은 [[../05-Decisions/0015-uds-transport-and-mtls-rotation|ADR 0015]]에 정리했다.

**COM-F04 — Unix domain socket 전송(신규 파일 6개).** ADR 0013이 "필요 시 추후 전송"으로 남긴 간극이자 Unix Named Pipe의 이름당 활성 서버 1개 제약의 대안이다. `UdsConnector`/`UdsListener`가 `IByteChannel`(`UdsSocketByteChannel`)을 넘기므로 세션·파이프라인·재연결·계측 계약이 Named Pipe·TCP와 동일하고, 옵션은 이미 있는 `IpcTransportOptions`(`ConnectTimeout`·`MaxConnections`)를 그대로 쓴다(옵션 타입 복제 없음). 서버 보안 노브는 성격이 달라 `UdsListenerOptions`로 분리했다: 소켓 퍼미션(기본 `0x180`=0600, `chmod` 실패 시 기동 중단)과 `RequiredPeerUserId`(Linux `SO_PEERCRED`·macOS `getpeereid`, 불일치 연결은 `Accepted` 전에 닫고 `reason=peer_credentials`로 계상, Windows는 UID가 없어 `PlatformNotSupportedException`). 경로는 fail-closed다 — NUL·제어문자·빈 문자열 거부, 인코딩 길이 상한(Linux 107·Windows 103·macOS 103바이트), **기존 소켓 파일 자동 삭제 금지**(이미 있으면 `Start`가 `InvalidOperationException`, 정상 `Stop`만 자기가 만든 파일 삭제). 계측은 새 계기 이름을 만들지 않고 기존 `Communication` Meter의 `transport=ipc` 태그에 합류한다. Windows 10 1803+/Server 2019+도 AF_UNIX 경로 기반 UDS를 지원하므로 이 전송은 Windows에서도 동작하지만, 피어 UID·파일 퍼미션 보안 노브는 Windows에 없다(`RequiredPeerUserId` 설정 시 `Start`가 `PlatformNotSupportedException`으로 거부 — fail-closed). 다중 연결 Unix 서버가 필요할 때 Named Pipe 대신 쓴다. XML 문서 요약("Named-pipe transport options")도 두 전송을 함께 설명하도록 고쳤다.

**COM-F07 — TCP 상호 TLS·인증서 회전.** 지금까지 서버는 `clientCertificateRequired: false`를 하드코딩해 클라이언트 인증서를 아예 요청하지 않았고, 인증서를 바꾸려면 리스너를 재기동해야 했다. 새 표면은 **전부 옵트인**이라 기본 동작은 그대로다(상호 TLS `RequireClientCertificate = false`, 클라이언트 인증서 `null`, 만료 훅 `null`). `RequireClientCertificate=true`면 인증서 없는 핸드셰이크가 실패(fail-closed)하고 검증은 `ClientCertificateValidation` 또는 OS 신뢰 저장소·체인이 한다. 클라이언트는 `ClientCertificates`로 제시하며, 커넥터가 호출마다 옵션을 읽으므로 교체가 곧 회전이다. 서버는 `TcpListener.RotateCertificate(cert)`로 실행 중 교체한다 — **정책: 신규 연결부터 적용, 기존 연결 유지**(`SslStream`은 핸드셰이크한 인증서를 계속 쓰므로 살아 있는 세션이 끊기지 않고, 구 인증서를 고정한 클라이언트만 다음 연결부터 거부된다). 회전은 개인 키 없음·만료 인증서·미기동·TLS 미설정을 거부하고, `Start`에 넘긴 옵션 객체의 `ServerCertificate`도 함께 갱신한다. 만료 임박은 `CertificateExpiryWarningWindow`+`CertificateExpiringSoon`(지문·만료 시각·남은 시간만 — 주체 미노출)로 알리며, 훅 예외는 Trace 후 무시해 핸드셰이크를 실패시키지 않는다(감지·알림용, 검증 수단 아님). 검증 콜백 거부는 `communication.handshakes.failed`·`communication.connect.rejected`에 `reason=client_certificate`(서버)·`server_certificate`(클라이언트)로 계상하고 로그도 지문·`X509ChainStatus`만 남긴다(콜백 없는 OS 기본 검증의 거부는 `tls_handshake`, 시간 초과는 `timeout`). RUDP DTLS는 범위 밖으로 남긴다(ADR 0009의 v1 서버 인증 전용 결정).

**검증.** `Test/Communication.Tests` 신규 22건(`UdsTransportTests` 12: 루프백 왕복·1MiB 프레임·경로 충돌/기존 파일 보존/권한 0 거부/미존재 경로/경로·옵션 검증/MaxConnections 슬롯/피어 UID/Windows 미지원, `TcpMtlsRotationTests` 10: 상호 인증 성공·인증서 미제시 실패·검증 거부 사유 계상·만료 인증서 거부·서버 인증서 거부 사유·회전 후 신규 연결 신 인증서/기존 세션 유지·회전 거부 3종·만료 훅). 게이트: `dotnet build Communication.sln -c Release` 경고 0·오류 0, `dotnet test Communication.sln -c Release --no-build` **314건 전부 통과**(기존 292 + 신규 22). 문서: Public-API·Configuration·Observability·Packages·Feature-Spec·README·이 Changelog·ADR 0015, 에이전트 스킬 `skills/communication-ipc-stream/`·`skills/communication-tcp/`. 남은 리스크: Windows UDS는 경로 전송은 지원하지만 피어 UID·파일 퍼미션 보안 노브가 없고(옵션 설정 시 fail-closed 거부), DTLS 클라이언트 인증서·회전 미지원, IPC 패키지 미게시, 회전 시 구 인증서 핀닝 클라이언트는 다음 연결부터 거부(의도된 마이그레이션 창).

## 2026-11-29 — 재연결 지연 상한을 타이머 한계로 제한 (COM-ARCH-009)

라운드 5 감사 S2: `ReconnectPolicy.Validate()`는 `InitialDelay > 0`·`MaxDelay >= InitialDelay`·`Multiplier`·`JitterFactor`만 검사하고 **지연 상한의 절대값은 보지 않았다**. `NextDelay`가 돌려준 값이 런타임 타이머 한계를 넘으면 `Task.Delay`가 `ArgumentOutOfRangeException`을 던지는데, `RunAsync`의 대기 try는 `OperationCanceledException`만 잡아 그 예외가 루프 Task를 fault시켰다 — 클래스 remarks의 계약("실패는 `StateChanged`로, Task로는 아니다")과 라운드 4 `COM-ARCH-007`이 세운 원칙("잘못된 설정은 `Stopped`로 보고")을 정책 검증을 통과한 값에서 어긴다. 감사 프로브 A1–A3(`InitialDelay = MaxDelay = 60일`, `TimeSpan.MaxValue` 등)에서 `ConnectAsync`가 AOORE를 호출자에게 던지고 `Stopped`가 오지 않음을 재현했다.

정책 결정: **검증에서 막고, 런타임에서도 클램프**. ① `ReconnectPolicy.MaxDelayLimit`을 추가했다 — `uint.MaxValue - 1` ms(≈49.7일)로, `Task.Delay`/`Timer`가 `uint` 밀리초를 받는 CLR 자체 한계다(플랫폼 추측 아님). `Validate()`가 `MaxDelay > MaxDelayLimit`을 `ArgumentOutOfRangeException`으로 거부하므로 `MaxDelay >= InitialDelay`와 함께 `InitialDelay`도 자동으로 유계가 된다. 공개 API에는 **추가만** 있고(정적 읽기 전용 속성) 기존 시그니처·기본값 변화는 0이다. ② `RunAsync`는 `NextDelay` 결과를 `MaxDelayLimit`으로 한 번 더 클램프하고(방어적 이중화 — 검증이 1차 게이트), `Task.Delay`의 `ArgumentOutOfRangeException`도 잡아 `Stopped`(`DisconnectReason.Error`, 그 예외)를 통지하고 `null`로 완료한다 — 타이머 한계가 더 작은 런타임에서도 Task는 fault하지 않는다. `Reconnecting` 이벤트의 `NextDelay`는 클램프 후 값이므로 실제 대기와 일치한다.

회귀: `ReconnectPolicyTests.NextDelay_MaxDelayAboveTheTimerLimit_Throws`(상한 +1ms → `MaxDelay` 파라미터의 AOORE), `ReconnectPolicyTests.MaxDelayLimit_IsTheTimerCeiling_AndIsAcceptedItself`(값이 `uint.MaxValue - 1` ms이고 경계값 자체는 통과), `ReconnectingConnectorTests.ConnectAsync_DelayAboveTheTimerLimit_StopsInsteadOfFaultingTheTask`(60일 정책 → 결과 `null`, 마지막 상태 `Stopped`/`Error`/AOORE, Task fault 없음). 수정 전 코드로 되돌리면 앞 테스트는 "No exception was thrown", 뒤 테스트는 `ConnectAsync`가 `System.ArgumentOutOfRangeException`을 던져 결정적으로 실패한다(되돌림 프로브 확인). 게이트: build 0/0, 전체 `dotnet test` 실패 0, `--filter Reconnect` 20회 연속 0 실패. `Document/03-Reference/Public-API.md` § 재연결, `Document/03-Reference/Configuration.md`의 `MaxDelay` 행, `README.md` § Reconnect policy, `skills/communication-shared/SKILL.md`의 정책 행에 상한을 적었다.

## 2026-11-29 — 재연결 커넥터: 합류 취소 계약 명시·정책 오류의 루프 크래시 제거 (COM-ARCH-006·007)

라운드 4 감사 S3 2건을 같은 파일 `ReconnectingConnector.cs`에서 정리했다.

**COM-ARCH-006(합류 호출의 토큰 무시) — 코드 변경 없음, 문서로 계약 확정.** `ConnectAsync` XML과 `Public-API.md:312`가 이미 "진행 중 루프가 있으면 **같은 Task**를 돌려준다"를 공개 계약으로 선언한다. 호출자별 취소를 보장하려면 호출자마다 다른 Task(래퍼)가 필요하므로(`Task.WaitAsync` 부재 — netstandard2.1) 그 계약을 깨야 한다. 그래서 문서가 이미 정한 동작을 유지하고, 문서가 침묵하는 부분(합류 호출의 토큰 효력)만 명시했다: 루프는 시작한 호출자의 것이며 합류 호출의 토큰은 그 루프를 멈추지 않는다 — 대기를 끝내려면 `DisposeAsync`. 코드·공개 API 변화 0. 남은 위험: 무한 재시도(`MaxAttempts = null`) 루프에 합류한 호출자는 자기 토큰으로 빠져나올 수 없고 `DisposeAsync`가 유일한 탈출구다(문서화됨).

**COM-ARCH-007(잘못된 정책이 Task를 fault시킴) — 루프 안에서 `Stopped`로 보고.** 실패 경로의 `_policy.NextDelay(failedAttempts - 1)` 호출이 try 밖이라 `MaxDelay < InitialDelay` 같은 잘못된 정책이 `ArgumentOutOfRangeException`을 던져 루프 Task를 fault시켰고 `Stopped` 통지도 없었다. 문서가 "실패는 Task가 아니라 `StateChanged`로 보고한다"를 이미 계약으로 정하므로(문서가 정한 동작 우선), 생성자 검증(새 동기 예외 표면 추가) 대신 `NextDelay` 호출만 감싸 `Stopped`(`DisconnectReason.Error`, 그 예외)를 통지하고 `null`로 완료한다. 공개 시그니처·생성자 예외 표면 변화 0.

회귀: `ConnectAsync_InvalidPolicy_ReportsStoppedInsteadOfFaultingTheTask`(잘못된 정책 → 결과 `null`, 마지막 상태 `Stopped`/`Error`/`ArgumentOutOfRangeException`, Task fault 없음). 006은 코드가 없어 되돌림 프로브 대상이 없다(테스트로 고정할 동작 변화가 없다). `Document/03-Reference/Public-API.md` § 재연결, `README.md` § Reconnect policy, `skills/communication-shared/SKILL.md` 계약 행에 두 계약을 함께 적었다.

## 2026-11-29 — 재연결 취소가 성공과의 경합에서 이긴다 (COM-ARCH-005)

라운드 4 감사 S2: `ReconnectingConnector<T>`의 XML 계약은 "취소된 토큰은 루프를 끝내고 Task를 `null`로 완료한다"였는데, 성공 분기(`ReconnectingConnector.cs:180-186`)에는 토큰 재확인이 없었다. 루프 상단(`:158-162`)과 취소 예외 경로(`:170-174`)만 토큰을 보므로, `connect` 델리게이트가 진행 중일 때 취소가 들어오고 그 시도가 **성공**하면 취소한 호출자가 `null`이 아니라 **살아 있는 연결**을 받고 `IsConnected`도 `true`로 남았다(감사 프로브 P1 재현). 호출자는 연결 실패로 판단해 다른 경로를 시도하는데 소켓은 커넥터가 소유하는 상태가 되고, 앱이 반환값을 버리고 자체 재시도하면 같은 대상에 연결이 2개 생길 수 있었다.

정책 결정: **취소가 이긴다** — 루프가 연결을 인계받기 전에 취소가 관측되면 송신(인계)하지 않고 호출자에게 취소를 반환한다. 이미 인계·`Reconnected` 통지가 끝난 뒤의 취소는 성공으로 확정한다(기존 동작). 구현은 성공 분기 진입 직후의 토큰 확인 한 곳이다: 취소가 관측되면 그 시도가 만든 연결을 `DisposeQuietlyAsync`로 즉시 Dispose(루프가 아직 소유권을 갖기 전이라 안전·이중 Dispose 없음)하고 `Stopped`(`DisconnectReason.Local`)를 통지한 뒤 `null`을 반환한다. 실패 계수·`Attempt`는 건드리지 않고(취소는 실패가 아니다), `_connection`·`IsConnected`도 커밋하지 않는다. 공개 API·시그니처·와이어 변화 0, 새 예외 표면 0(teardown 예외는 `DisposeAsync`와 같은 규칙으로 삼킨다).

회귀: `ReconnectingConnectorTests.ConnectAsync_CancelWhileAttemptIsInFlight_CancellationWinsAndDisposesTheConnection`(게이트로 델리게이트를 붙잡고 취소 → 성공 반환: 결과 `null`·`IsConnected=false`·연결 `Disposed=true`·마지막 상태 `Stopped`/`Local`)와 `…_CancelAfterTheConnectionIsHandedOver_DoesNotUndoTheSuccess`(`Reconnected` 통지 시점에 취소해도 결과는 연결·미Dispose — 늦은 취소가 성공을 뒤집지 않음). 수정 전 코드로 되돌리면 첫 테스트가 결정적으로 실패한다(되돌림 프로브). `Document/03-Reference/Public-API.md` § 재연결, `README.md` § Reconnect policy, `skills/communication-shared/SKILL.md`의 계약 행을 같은 취지로 맞췄다.

## 2026-11-29 — flush 완료 ↔ SentCount 계상 순서 (COM-ARCH-003)

CI·main(`v2.9.1`) 실패: `MessageQueueBudgetTests.RejectedSendDoesNotPoisonLaterSends`가 `Expected: 2, Actual: 1`로 간헐 실패(run 46223972582, 로컬 재현 안 됨). 원인은 `MessagePipeline`의 **두 송신 경로 모두 flush 완료를 계상보다 먼저** 한 것 — 바이트 경로는 배치의 `TrySetResult(true)`·`FinishSendItem` 루프를 `Interlocked.Add(ref _sentCount, …)`·`RecordSent` 앞에서 돌리고, 메시지 경로는 `item.Flush?.TrySetResult(true)`를 `Interlocked.Increment`·`RecordSent` 앞에서 불렀다. `TaskCompletionSource`가 `RunContinuationsAsynchronously`라 호출자 continuation은 큐로 가지만, CI 부하에서 그 continuation이 송신 루프의 계상보다 **먼저** 실행될 수 있었고 그러면 `await SendAndFlushAsync(...)`가 반환된 직후의 `SentCount`가 아직 그 메시지를 포함하지 않는다 — 공개 계약(“flush = 전송 완료”)과 관측 순서가 어긋났다. 이제 계상(`SentCount` + `RecordSent`)이 flush 통지보다 **먼저**이고, Dispose 경합 안전을 위한 `FinishSendItem`·`_sendSlots.Release` 순서는 flush 뒤에 그대로 남겼다(해제는 계상과 무관하므로 관측 순서에 영향 없음). 두 경로의 flush 완료를 `CompleteFlush(PendingSend)` 한 지점으로 모아 순서를 코드 한 곳에 고정했고, 공개 API·와이어 형식 변화는 없다(테스트용 `internal Action? BeforeFlushCompletes` seam만 추가 — `Communication.Shared`는 이미 `InternalsVisibleTo Communication.Tests`를 갖는다). 회귀: `MessagePipelineTests.SendAndFlush_ByteChannel_AccountsBeforeCompletingFlush`·`…_MessageChannel_AccountsBeforeCompletingFlush`가 seam에서 flush 완료 **시점**의 `SentCount`를 확인한다(스레드 경합 없음 — 우선순위·코어 부하로 창을 훔쳐보던 방식은 되돌림 프로브에서 10–30%만 잡혀 폐기). 두 테스트는 계상 순서를 되돌리면 **결정적으로** `Expected: 1, Actual: 0`으로 실패한다(되돌림 프로브 확인, 두 경로 모두). `RejectedSendDoesNotPoisonLaterSends`는 무수정 통과. 게이트: build 0/0, 전체 286/286, `--filter MessageQueueBudget` 20회 연속 0 실패. `Document/03-Reference/Public-API.md`의 § 런타임 의미와 `Document/02-Architecture/Pipeline.md`의 송신 순서에 계상을 명시하고, `skills/communication-shared/SKILL.md`의 `SendAndFlushAsync` 행을 같은 취지로 맞췄다(README는 flush 순서를 주장하지 않아 그대로).

## 2026-11-29 — 바이트 채널 드롭 계상 누락 (COM-ARCH-002)

라운드 3 감사 S2: `DroppedCount`의 공개 계약("Received messages rejected before dispatch — over limit, flow control, deserialize failure")을 메시지 채널(RUDP) 경로만 지키고 있었다. TCP/IPC 바이트 스트림 경로에서는 (1) 길이 접두가 0·음수이거나 `MaxFrameLength`를 넘어 `LengthPrefixFrameReader`가 `InvalidDataException`을 던진 프레임, (2) `IMessageConverter.Deserialize`가 예외를 던진 프레임이 포괄 catch로 곧장 `Error` 단선만 되고 `_droppedCount`를 건드리지 않았다 — 세션은 끊기지만 `communication.messages.dropped{reason=...}`·`session.DroppedCount`에는 손실이 보이지 않았다. 이제 `ReceiveLoopByteAsync`가 변환만 좁은 try로 감싸 실패 시 `RecordDroppedMessage("deserialize")` + `Trace.TraceError` + `RequestDisconnect(Error)`를 수행하고(메시지 채널 `TryDeserializeReceived`와 같은 이름·순서), 프레임 판독기의 `InvalidDataException`은 `TimeoutException`보다 앞의 전용 catch에서 `RecordDroppedMessage("frame_too_large")`로 계상한다. 공개 API·와이어 형식·`reason` 문자열 집합은 불변(기존 값 재사용). 같은 변경으로 변환기가 `OperationCanceledException`/`ObjectDisposedException`을 던진 경우의 동작도 바뀌었다 — 종전에는 수신 루프 상위 catch가 조용히 삼켜 `Disconnected` 통지 없이 수신이 멈췄으나, 이제 다른 변환 실패와 동일하게 드롭 계상 후 `Error` 단선으로 보고된다(메시지 채널 경로와 동일). 회귀: `MessagePipelineTests.Receive_ZeroLengthFrame_RaisesErrorDisconnect`·`Receive_DeserializeFailure_RaisesErrorDisconnect`에 `DroppedCount == 1` 단언 추가 — 수정 전 코드로 되돌리면 두 테스트가 `Actual: 0`으로 실패한다(되돌림 프로브 확인).

## 2026-11-29 — 라운드 3 리뷰 NOTE 해소 (COM-ARCH-002 후속)

라운드 3 판정서(PASS_WITH_NOTES)의 NOTE 4건 정리(N2·N3·N4 반영, N1은 범위 밖 기록). N2(커버리지): `MessagePipelineTests.Receive_OverCustomMaxFrameLength_Disconnects`에 `DroppedCount == 1` 단언을 추가하고, `CommunicationMetricsTests.ByteChannel_OverLimitFrame_RecordsFrameTooLargeReason`·`ByteChannel_ConverterFailure_RecordsDeserializeReason`가 바이트 경로의 `frame_too_large`(한도 초과)·`deserialize`(변환 실패) reason 문자열을 고정한다 — 수정 소스를 되돌리면 두 테스트가 `Actual: 0`·`TimeoutException`(샘플 없음)으로 각각 실패한다(되돌림 프로브 확인). N3(의미): `frame_too_large`가 0·음수 길이 거절도 포함함을 [[../03-Reference/Observability|Observability]]에 명시했다(계약 문자열 신설 없음, `reason` 값 집합 불변). N4(기록): 위 COM-ARCH-002 항목에 변환기 취소·해제 예외의 동작 변화를 추가했다. N1(`MessagePipelineSendRejectionTests`의 기존 폴링 경합)은 이번 수정이 만든 회귀가 아니므로 코드를 바꾸지 않고 **범위 밖(기존)** 으로 기록만 한다.

## 2026-11-29 — 송신 회계 반납 단일화: 메시지 채널 실패·취소 누수 (COM-BUDGET-002)

라운드 2 리뷰 F03.4: 메시지 단위 채널(RUDP·IPC)의 송신 루프가 **큐를 떠난 뒤** 전송 실패·취소 예외를 만나면 `FinishSendItem` 없이 재던져 `PendingMessages`가 영구히 +1, 예산 모드에서는 `PendingBytes`도 함께 잔류했다(재현: 10바이트 2건 중 첫 송신 채널 실패 → messages=1·bytes=10). 바이트 스트림 경로는 배치 실패 시 이미 반납했으므로 해당 없음. 이제 반납 지점은 **하나**다: 송신 루프가 큐에서 꺼낸 항목을 `try/finally`로 감싸 `RetireSendItem`(= `FinishSendItem` + 슬롯 반납)을 정확히 1회 호출하고, 격리(`IsolateFailedSend`)는 플러시 예외·진단만 담당한다. 바이트 스트림 경로의 격리·배치 실패도 같은 단일 지점을 쓰므로 성공·격리·직렬화 실패·전송 실패·발신 취소(파이프라인 취소·Dispose — 호출자 플러시 토큰 취소는 큐에 남아 이후 반납)·Dispose 모든 경로에서 중복 반납(음수) 없이 잔량이 0으로 복구된다. `MaxPendingBytes`는 스펙대로 `init` 전용으로 좁혔다(설정 후 변경 불가, 검증은 초기화 시점). 회귀: `MessageSendAccountingTests` 4종 — 메시지 채널 전송 실패(무예산) 후 queues 0·`SendFailedCount` 0, 예산 모드에서 전송 중 `Dispose` 취소 후 `PendingBytes` 0, `SendRejectedException` 격리가 정확히 1회 반납하고 이후 송신이 계속됨(음수 가드), 호출자 플러시 취소 후 재송신 정상. 수정 전 코드로 되돌리면 앞 2종이 `messages=1`·`bytes=10`으로 실패한다(되돌림 프로브 확인). `README.md`·`Configuration`·`skills/communication-shared/SKILL.md`의 `MaxPendingBytes` 서술을 "송신 완료·격리·취소·전송 실패·Dispose 모두 반납"으로 코드와 일치시켰다.

## 2026-11-29 — 리뷰 LOW 정리 (COM-LOW-002)

라운드 2 리뷰 §3의 LOW 5건: `TcpTlsOptions.AuthenticateAsync`의 중복 `<summary>`(옛 파라미터/반환 블록과 새 요약이 겹침) 병합, `communication.handshake.duration` 설명을 "성공한 핸드셰이크"에서 "성공·실패 모두"로 정정(코드가 실패도 기록), 송신 배치 주석 "one release per batch" → "one release per item", TCP 리스너 TLS 핸드셰이크 실패의 `connect.rejected{reason}`을 타임아웃이면 `timeout`. 그 밖에 `insecure_plaintext`는 기동 시 1회만 기록됨을 `Observability`에 명시했다.

## 2026-11-29 — 관측성: `Meter("Communication")`/`ActivitySource` (COM-OBS-001)

사용자가 **EventSource가 아닌 `System.Diagnostics.Metrics`** 를 선택함에 따라, 라이브러리 전체가 정적 인스턴스 **1개씩**만 쓰는 `Meter("Communication")`·`ActivitySource("Communication")`(`Source/Communication.Shared/Observability/CommunicationMetrics.cs`, 신설)로 계측을 노출한다. 모든 기록 지점은 태그를 만들기 전에 `Instrument.Enabled`를 검사하므로 리스너가 없으면 할당도 거의 없다. 계측 이름은 테스트·문서가 검사하는 계약: Counter `communication.messages.sent`/`.received`/`.send_failed`/`.dropped`(reason)/`.payload.bytes_sent`/`.payload.bytes_received`/`.connect.attempts`/`.connect.rejected`(reason)/`.handshakes.failed`(reason), UpDownCounter `communication.sessions.active`/`.queue.pending_messages`(direction)/`.queue.pending_bytes`(direction), Histogram `communication.handshake.duration`/`.send.duration`(ms). `MessagePipeline`의 기존 카운터(`SentCount`/`SendFailedCount`/`DroppedCount`, `MessagePipeline.cs:83-89`)를 그대로 계측에 연결하고 `ISession`/`Session`에 읽기 전용 집계 6종(기본 구현 DIM — 기존 구현체 비파괴)을 추가했다. 거절 계수는 `TcpListener`(MaxConnections·TLS 핸드셰이크), `IpcListener`, `RudpListener`(평문 기본키 fail-closed), `RudpNetHost`(not_server·max_connections·max_connections_per_ip·key_mismatch·handshake_limit·dtls_handshake)에 넣었고, 핸드셰이크 소요는 `TcpTlsOptions.AuthenticateAsync` 래퍼와 `RudpNetHost`가 기록한다(기존 `AuthenticateAsync` 본체는 `AuthenticateCoreAsync`로 이름만 바꿔 로직 불변). 부수적으로 netstandard2.1에 없는 `IsExternalInit`을 `Source/Communication.Shared/Compatibility/IsExternalInit.cs`(internal)로 보충하고 `System.Diagnostics.DiagnosticSource` 8.0.1을 Shared에 참조했다. 기존 `Trace` 호출은 **제거하지 않았다**. 회귀: `CommunicationMetricsTests` 10종 — 목록 고정(`MeterAndActivitySource_AreTheDocumentedSingleton`·`EveryDocumentedInstrument_IsPublished`)과 송신/수신 바이트(프레임 프리픽스 제외)·격리·드롭 사유·세션 게이지·송신 큐 게이지·거절 태그·히스토그램 활성화를 각각 검증한다(계측명을 바꾸면 실패). `Document/03-Reference/Observability.md`(신설)·`Public-API`·`Configuration`·`Getting-Started`·`README.md`·`skills/communication-shared/SKILL.md` 갱신.

## 2026-11-29 — 재연결 정책·루프를 전송 계층으로 (COM-RECONN-001)

"재접속은 앱 몫"이던 계약을 계층 결정에 따라 바꿨다: 재시도 **정책·루프는 `Communication.Shared.Reconnect`가 소유**하고 앱(DS_RPC/UniNet)은 소비만 한다(세션 재수립·앱 상태 재전송은 여전히 범위 밖). `ReconnectPolicy`(sealed record: `InitialDelay` 250ms·`MaxDelay` 30s·`Multiplier` 2.0·`JitterFactor` 0.2·`MaxAttempts` null)의 `NextDelay(attempt, random)`은 순수 계산으로, 지연을 상한으로 클램프한 뒤 지터를 적용하고 **다시 클램프**해 상한이 절대 넘지 않는다(잘못된 설정은 `ArgumentOutOfRangeException`). `ReconnectingConnector<T>`는 실패마다 취소 가능한 대기 후 재시도하고 성공 시 attempt를 0으로 리셋하며, `StateChanged`(`Reconnecting`/`Reconnected`/`AttemptFailed`(끊김 사유 `DisconnectReason` 포함)/`Stopped`)로 상태를 알리고, 동시 `ConnectAsync` 호출을 하나의 루프로 합치고(단일 비행), `DisposeAsync`는 30초 대기 중이라도 즉시 반환하며 예외를 흘리지 않는다(관측자 예외도 격리). `T`는 `IAsyncDisposable`이어야 하므로 `Sandbox/Chat.RUDP --client`는 세션을 `ClientConnection` 어댑터로 감싸 재연결 데모로 바꿨다(채팅 UX 불변). 회귀: `ReconnectPolicyTests` 13종(수열·상한·지터 경계·검증·결정적 난수) + `ReconnectingConnectorTests` 12종(MaxAttempts·취소·성공 후 리셋·동시 호출 1루프·Dispose 중 대기·관측자 격리) = 25. `Document/03-Reference/Configuration.md` §재접속 재작성·`Getting-Started` §4 재작성·`00-AI/CONTEXT.md`의 "재접속은 앱" 문장 정정.

## 2026-11-29 — 송신 바이트 예산 `MessageQueueOptions.MaxPendingBytes` (COM-BUDGET-001)

ADR 0014 구현 편차 4로 미뤄두었던 **R5 바이트 상한**을 구현했다. `MaxPendingBytes`(기본 **`null`** = 무제한 → 기본 동작 불변, `0`·음수 거부)를 설정하면 파이프라인이 송신 큐에 넣기 **전에** 직렬화 후 프레임 본문 길이를 예약(`Interlocked.Add`)하고, 예산을 넘기는 송신은 대기하지 않고 **격리**된다 — `SendAndFlushAsync`는 기존 거절 경로의 `SendRejectedException`으로 실패하고, 발사-망각 `SendAsync`는 그 메시지만 드롭되며 세션은 유지된다(`communication.messages.dropped{reason=budget}`·`communication.queue.pending_bytes{direction=send}` 갱신). 예약 반납은 송신 완료·격리·취소·전송 실패·Dispose 경로 모두에서 정확히 1회 일어나 잔량이 음수가 되지 않는다(동시 송신 50건 경합 테스트, 전송 실패·취소 회계는 `MessageSendAccountingTests`). 예산 모드에서는 프레임 길이를 미리 알아야 하므로 직렬화가 호출자 스레드에서 일어난다(기본 모드는 종전대로 송신 루프 직렬화 — 동작 불변). RUDP는 LiteNetLib이 와이어 바이트를 노출하지 않으므로 **파이프라인 계상만** 한다(ADR 0014:89의 근거 유지, 문서에 한계 명시). 회귀: `MessageQueueBudgetTests` 8종 — 무제한 기본 불변·초과 거절+잔량 복구·직렬화 실패 예약 반납·동시 경합 잔량 정확·Dispose 시 전액 반납·거절이 후속 송신을 오염시키지 않음. `ADR 0014` 구현 편차 4에 완료 표기, `Configuration`·`Observability`·`skills/communication-shared/SKILL.md`에 옵션·한계 반영.

## 2026-11-28 — TLS 1.3 미지원 OS에서 기본 집합 자동 강등 (COM-SEC-001)

`MinimumTlsVersion`의 기본 집합(`Tls12 | Tls13`)은 그대로 두되, 런타임이 1.3 플래그를 알면서 OS TLS 공급자(Schannel 등)가 지원하지 않는 호스트에서 기본 설정의 모든 연결이 실패하던 문제를 런타임 강등으로 막았다 — 기본 집합의 핸드셰이크가 플랫폼 거부(`PlatformNotSupportedException`/`NotSupportedException`/`AuthenticationException`)로 실패하면 같은 연결에서 `Tls12` 단독으로 **1회만** 재시도하고(경고 추적 1줄), 성공하면 프로세스가 그 사실을 기억해 이후 연결은 처음부터 `Tls12`로 시작하며, 사용자가 고정한 집합은 강등하지 않는다. 재시도는 "플랫폼이 피어를 만지기 전에 거부한 경우"로 한정한다(`TlsHandshake.AttemptStream`) — 평문 클라이언트처럼 이미 바이트를 주고받은 실패를 재시도하면 핸드셰이크 타임아웃까지 슬롯이 묶인다. 회귀: `TcpTlsTests.PlatformRejectingTls13_RetriesOnceWithTls12_ThenRemembersTheDowngrade`·`PlatformRejectingTls13_AndTls12_FailsWithThePlatformException_AfterOneRetry`·`PinnedProtocolSet_IsNeverDowngraded`(+ 채널 생성 후 실패 분기 `TlsPostCreateFailure_ReclaimsSlot_SoTheNextConnectionIsAccepted`). `Document/03-Reference/Configuration.md`·`Document/04-Guides/Security.md`·`README.md`·`skills/communication-tcp/SKILL.md`에 강등 동작을 명시했다.

## 2026-11-28 — TLS 채널 전달 실패 시 슬롯 회수 (COM-ARCH-001)

`TcpListener.HandshakeTlsAsync`의 마지막 줄 `HandOff(CreateTrackedChannel(ssl, client.Client))`가 try 밖에 있어, 핸드셰이크 성공 직후 채널 생성/전달이 실패하면(예: 소켓이 먼저 닫혀 `TcpClient.Client`가 던지는 경우) `MaxConnections` 슬롯이 영구히 누수되고 예외는 fire-and-forget 태스크에 미관측으로 남았다. 이제 전달을 try로 감싸 실패를 Trace로 남기고, 채널이 만들어졌으면 그 Dispose 훅(슬롯 1회 회수)을, 만들어지지 않았으면 `SslStream`을 정리한 뒤 슬롯을 직접 되돌린다(이중 회수 없음). 회귀: `TcpTlsTests.TlsHandOffFailure_ReclaimsSlot_SoTheNextConnectionIsAccepted` — `MaxConnections=1` + `InjectHandOffFault` 시임으로 전달 실패를 주입하고 `ActiveConnectionCount`가 0으로 돌아온 뒤 다음 연결이 수락되는지 확인한다. 가드를 제거하면 이 테스트가 타임아웃으로 실패한다. `Document/03-Reference/Configuration.md`의 MaxConnections 절에 전달 실패도 슬롯을 반환한다는 계약을 명시했다.

## 2026-11-28 — DTLS 핸드셰이크가 OS 스레드 1개만 쓰도록 축소 (COM-PERF-003)

`RudpNetHost.StartTlsHandshake`가 `Task.Factory.StartNew(..., LongRunning)`으로 핸드셰이크를 전용 스레드에 넘기고, 그 안의 `RudpDtlsHandshake.RunAsync`가 다시 LongRunning 스레드를 띄워 **핸드셰이크 1건당 OS 스레드 2개**가 생성됐다(바깥 스레드는 첫 `await`에서 곧바로 반환). 이제 `RunTlsHandshakeAsync`를 직접 호출한다 — 그 첫 문장이 BouncyCastle 블로킹 핸드셰이크를 `RudpDtlsHandshake`의 전용 스레드로 넘기므로 스레드 1개다. `MaxConcurrentHandshakes` 상한·타임아웃·실패 시 정리 경로는 그대로다. 회귀: `RudpTlsTests.Handshake_StartsOnDispatchThread_NotOnAnExtraDedicatedThread` — 연결별 트랜스포트에 dispatch 스레드 id와 핸드셰이크 시작 스레드 id를 기록해 "같은 스레드"임을 요구한다(정적 필드 없음 → 병렬·서버/클라이언트 인터리브에 안전). 바깥 `StartNew`를 되돌리면 이 테스트가 실패한다.

## 2026-11-28 — DTLS 종료 시 인바운드 풀 버퍼 반환 (COM-PERF-002)

`RudpDtlsTransport`는 수신 레코드를 `ArrayPool<byte>.Shared`에서 빌려 큐에 넣지만, `Close`/`Dispose`가 큐를 비우지 않아 종료 시점에 남은 레코드의 버퍼가 영구히 회수되지 않았다(상한 `MaxPendingRecords`=256 / `MaxPendingBytes`=1MB → 최대 256건·1MB 정체). `Close()`가 `_closed = true`로 신규 적재를 막은 뒤 `_inboundGate` 안에서 큐를 모두 비우고, `_pendingRecords`/`_pendingBytes`를 함께 되돌리며 각 버퍼를 풀에 반환한다. 풀 참조는 `_bufferPool` 필드로 모아 테스트 시임(카운팅 풀 주입)에서 계측한다. 회귀: `RudpDtlsTransportTests.Dispose_ReturnsQueuedRecordBuffers_AndClearsPendingAccounting`(3건 적재 → `Dispose` → 대기 카운트 0, Rent 3 == Return 3) — 소켓·펌프가 없는 단위 테스트라 결정적이다. 반환 라인을 빼는 음성 대조에서 실패.

## 2026-11-28 — 핸드셰이크·연결 타임아웃 타이머 취소 (COM-PERF-001)

성공한 핸드셰이크·연결이 타임아웃 타이머를 취소하지 않았다: `Task.Delay(고정시간, CancellationToken.None)`은 경주가 끝나도 정해진 시간만큼 계속 살아있어 연결마다 최대 15초(TCP TLS·DTLS 핸드셰이크) 또는 `ConnectTimeout`만큼 타이머가 쌓였다. 세 경로(`TlsHandshake.AwaitAsync`, `TcpConnector.ConnectAsync`의 connect 타임아웃, `RudpDtlsHandshake.RunAsync`)를 취소 가능한 지연(`CancellationTokenSource(timeout)` + `Task.Delay(Timeout.Infinite, token)`)으로 바꾸고 경주가 결정되는 즉시(`finally`) 취소한다. 타임아웃·취소·실패 경로의 동작과 예외 계약은 그대로다(성공 경로만 타이머를 조기 해제). 회귀는 타이밍 추론 없이 **타이머 태스크 자체를 계측**한다(`TcpTlsTests.SuccessfulHandshake_CancelsTimeoutTimer`, `TcpLoopbackTests.ConnectTimeout_Set_DoesNotBreakFastLocalConnect` 강화, `RudpTlsTests.SuccessfulHandshake_CancelsTimeoutTimer` — 정적 필드를 공유하므로 stale 태스크가 아닌 **새로 장전된** 태스크만 인정). 취소 호출을 빼는 음성 대조에서 3건 모두 실패(복원). `TcpConnector.LastConnectTimeoutTask`·`TlsHandshake.LastTimeoutTask`·`RudpDtlsHandshake.LastTimeoutTask`는 internal 테스트 시임이며 공개 API 변화는 없다(TCP.Client csproj에 `InternalsVisibleTo` 1줄 추가).

## 2026-11-28 — TLS 기본 허용 집합에 TLS 1.3 포함 (COM-SEC-001)

`TcpTlsOptions.MinimumTlsVersion`은 이름·문서와 달리 **하한이 아니라 `SslStream`에 그대로 넘기는 허용 집합**이다(핸드셰이크 인자 `enabledSslProtocols`). 기본값이 맨 `Tls12`였으므로 기본 설정에서는 TLS 1.3이 **조용히 협상 불가**였고, 1.3 전용 피어는 기본 설정 서버에 붙지 못했다. 기본을 TLS 1.2 + TLS 1.3으로 올렸고, 이름은 파괴적 변경을 피하려 유지했다 — XML 주석·문서가 "허용 집합(이름은 역사적)"임을 명시하고, `Tls12` 단독은 1.2 고정(1.3 거부), `Tls13` 단독은 1.3 고정으로 서술한다. 구현 주의: `SslProtocols.Tls13`은 .NET Standard 2.1 참조 어셈블리에 없어 숫자 플래그(`0x3000`)로 넣고, **런타임의 열거형이 그 멤버를 정의할 때만** 기본 집합에 넣는다(구 런타임이 모르는 플래그를 받아 TLS 자체가 깨지는 것을 막는다). `DefaultMinimumTlsVersion` 상수는 `Tls12`(절대 내려가지 않는 하한)로 유지해 const 사용처를 깨지 않는다. 회귀: `TcpTlsTests.MinimumTlsVersion_Default_AllowsTls12AndTls13`(허용 집합 계약 — 1.2·1.3 포함, 그 아래 없음) + `MinimumTlsVersion_Default_AdmitsTls13Client`(1.3 전용 클라이언트가 **기본 설정** 서버와 TLS 1.3 협상; 1.3 미지원 플랫폼은 1.3/1.3 프로브로 감지해 협상 단언만 생략). 기본 집합에서 1.3을 빼는 음성 대조에서 두 테스트가 실패함을 확인(복원·커밋). 문서: [[../03-Reference/Configuration|Configuration]]·[[../04-Guides/Security|Security]]·[[../03-Reference/Public-API|Public-API]]·[[../01-Overview/Commercial-Risk-Scan|Commercial-Risk-Scan]](R12 테스트 목록)·README·`skills/communication-tcp`.

## 2026-11-11 — RUDP 폴링 유휴 감속(적응형 백오프) (R9)

`PollLoop`은 주석·상수(`PollBackoffIntervalsMs = { 1, 5 }`)와 달리 실제로는 접속이 있으면 항상 1ms로 돌았다 — 백오프 분기가 `_channels.IsEmpty` 분기와 겹쳐 도달 불가능한 죽은 코드였고, 5ms 백오프는 REG-5(지연) 이유로 한 번 되돌려진 상태였다. 사다리를 실제로 배선했다: **이벤트가 있으면 항상 1ms**, 접속이 있는 채로 100사이클(≈100ms) 연속 무이벤트면 5ms(상한), 무접속이면 기존 15ms. 어떤 이벤트든 `_quietPollCycles`를 0으로 되돌리므로 부하 중에는 감속이 보이지 않고, 진짜 유휴일 때만 wakeup이 1000/s → 200/s로 줄어든다. 판정은 순수 함수 `NextPollIntervalMs`로 분리해 벽시계 없이 고정: `RudpPollBackoffTests` 4건(무접속·이벤트 우선·경계·복귀), 고정 1ms로 되돌리는 음성 대조에서 1건 실패 확인(복원·미커밋). RUDP 루프백·컨넥트 스톰 포함 전체 224/224 통과.

## 2026-11-11 — DTLS 송신 경로 레코드당 옵션 할당 제거 (R13 송신 측)

`RudpDtlsTransport.Send`의 두 오버로드가 레코드마다 `new RudpSendOptions(...)`를 만들어 청크당 24B의 가비지를 생성하고 있었다 — `RudpSendOptions`는 이미 배달 방식별 공유 인스턴스를 제공하는데(`ReliableOrdered` 등) DTLS 경로만 이를 쓰지 않았다. 배달 방식 → 공유 인스턴스 해석기(`SharedOptions`)를 두어 송신 steady-state에서 우리 계층의 할당을 없앴다. 측정(512B 페이로드, 트랜스포트 `Send` 500회, `GC.GetAllocatedBytesForCurrentThread`): 레코드당 생성 시 632B/전송 → 공유 인스턴스 사용 시 608B/전송(차이 24B = 옵션 객체 1개). 남은 608B는 LiteNetLib 내부 비용이며 우리 계층 밖이다. 청크 버퍼는 이미 호출당 1회 pooled 대여(`RudpTlsChannel.SendAsync`)이고, 수신 측 `ToArray()`(R13 잔여)는 이번 범위 밖. 회귀 고정: `RudpTlsTests.DtlsSendOptions_ResolveToSharedInstances`(5개 배달 방식) + `_UnknownMethod_FallsBackToReliableOrdered` — 레코드당 생성으로 되돌리면 6건 모두 실패함을 확인(복원·미커밋). DTLS 23/23·전체 220/220 통과.

## 2026-11-11 — DTLS 전송 세마포어 해제 경합 정리 (R46)

`RudpDtlsTransport`는 teardown(`Dispose`)에서 대기 세마포어 `_available`을 해제하는데(펌프를 먼저 깨우는 `Close` → 토큰 취소 → 해제 순서), `Close()`의 `_available.Release()`만 해제 이후 경합에 노출돼 있었다 — 호스트 teardown이 이벤트 구동 `Close()`와 겹치면 `ObjectDisposedException`이 `TransportDisconnected` 핸들러 밖으로 샐 수 있었다. 같은 파일의 publish 경로(`OnRecordReceived`)가 이미 쓰던 `ObjectDisposedException` 무시 규약을 `Close()`에도 적용해 경합 창을 닫았다. `Dispose()`에는 `Interlocked.Exchange(ref _disposed, 1)` 멱등 가드를 넣어 펌프 자기-dispose와 호스트 teardown이 겹쳐도 반쯤 해제된 자원 쌍을 두 번 건드리지 않게 했다(취소 → 해제 순서는 그대로 — 대기 중인 `SemaphoreSlim`을 먼저 Dispose하면 대기자가 고아가 되므로 이 순서가 계약이다). 회귀 고정: `RudpTlsTests.Dispose_DisposesWaitSemaphore_AndRepeatTeardownIsHarmless` — 세마포어가 실제로 해제됐는지(`_available.Dispose()`를 일회성으로 제거하면 실패, 복원·미커밋)와 2차 Dispose/Close/채널 Dispose가 예외를 내지 않는지를 확인한다. 대기자 기상은 벽시계 의존이라 별도 테스트를 두지 않았고 R43/R44 테스트가 덮는다. DTLS 21/21(ChurnSoak 동시 실행 포함)·전체 215/215 통과.

## 2026-11-11 — 커넥터 null-host 검증 패리티 테스트

TCP·RUDP 커넥터는 둘 다 메서드 진입에서 취소 토큰을 먼저 보고 `host is null`이면 `ArgumentNullException("host")`를 던진다(2026-09-13 통일, 그 전까지 TCP는 `false` 반환). 스택별 throw 테스트는 이미 있었지만 **두 스택의 검증이 같은 순서로 동작하는지**를 고정하는 테스트는 없었다 — `ConnectorValidationParityTests`가 두 스택에 대해 (a) `ParamName == "host"`, (b) 이미 취소된 토큰 + `null` host에서 `OperationCanceledException`이 이김을 확인한다. 순서를 뒤집는 일회성 주입으로 (b)가 실제로 실패함을 확인(복원·미커밋). 전체 213/213 통과. [[../03-Reference/Public-API]]의 인자 검증 문단에 검사 순서를 명시.

## 2026-11-11 — 샌드박스 방송 증폭 제한 (항목 7)

채팅 샌드박스의 방송 경로에 **수신자별 송신 속도 제한**을 넣었다. 한 클라이언트가 초당 R개를 보내면 서버 송신이 R × (방 크기 − 1)로 증폭되는 구조를 막기 위해서다. `Sandbox/Chat.Shared/BroadcastRateLimiter`(수신자별 토큰 버킷, 기본 20 msg/s·burst 20, `Stopwatch` 단조 시각)를 TCP·RUDP·IPC 세 샌드박스의 `ChatHandler.Broadcast`에 배선했고, 초과분은 그 수신자에게만 드롭하며 `DroppedBroadcasts`로 집계한다(연결 유지). 세션 이탈 시 버킷은 `Forget`으로 해제된다. 테스트 10건 추가 — burst/리필 상한/수신자별 격리/Forget/인자 검증 + **배선 증명**(얼린 시계에서 첫 방송 2명·두 번째 0명·드롭 2건). 전체 209/209 통과, 세 샌드박스 `--selftest` 정상. 증폭 위험과 샘플 구현 위치를 [[../04-Guides/Security]](앱 책임 표·체크리스트)·샌드박스 README에 기록했고, 라이브러리 기능이 아님을 명시했다. 구조 문서([[../02-Architecture/Code-Structure]])에 `Sandbox/Chat.Shared` 등재.

## 2026-11-11 — `SendAndFlushAsync` 사전 취소 토큰 회귀 테스트 추가

과거 항목이 "회귀 테스트 포함"이라 적었지만 실제 테스트가 없던 구멍을 닫았다. `MessagePipelineTests.SendAndFlush_PreCanceledToken_CanceledWithoutQueueing`이 (a) 반환 즉시 `IsCanceled`와 전달 토큰 일치, (b) 취소 호출 이후 첫 전송이 전선의 유일한 프레임임(큐 미적재)을 함께 고정한다. 가드를 일회성으로 제거해 테스트가 실제로 실패함을 확인했고(복원·미커밋), 전체 스위트 199/199 통과. 동작 서술은 [[../03-Reference/Public-API]]·`skills/communication-shared`가 이미 담고 있어 문서 변경 없음.

## 2026-11-11 — `TcpListener.Accepted` 최신 구독자 회귀 테스트 추가

기존 `SubscribeAfterStart_ReceivesAcceptedChannels`는 단일 수락만 덮어 "첫 수락에서 델리게이트를 캐시"하는 회귀를 잡지 못했다. 새 테스트 2건을 추가해 그 구멍을 닫았다 — `TcpLoopbackTests.SubscribeBetweenAccepts_NextAccept_ReachesLateSubscriber`(첫 수락 이후 구독해도 다음 수락이 전달됨)와 `TcpTlsTests.Tls_SubscribeAfterStart_ReceivesAcceptedChannel`(TLS 수락 경로). 일회성 음성 대조로 두 테스트가 각각 해당 회귀를 검출함을 확인했고(주입은 복원·미커밋), 전체 스위트 198/198 통과. 동작 문서는 [[../03-Reference/Public-API]]·[[../03-Reference/Configuration]]·`skills/communication-tcp`가 이미 서술하고 있어 변경 없음.

## 2026-11-11 (문서)

- **백프레셔 한계 명시(코드 변경 없음)** — `MessageQueueOptions.MaxPendingMessages`는 큐 점유만 상한하고 **`SendAsync` 슬롯 대기자 수는 상한하지 않는다**(대기자도 메시지 보유, 대기 타임아웃 없음 — `SendAsync`엔 토큰 인자가 없고 `SendAndFlushAsync`의 토큰은 큐 적재 후 flush만 취소하므로 **호출자 토큰으로 슬롯 대기를 끝낼 수 없다** → 생산자 동시성은 앱 책임, 마감은 `Task.WhenAny`로 대기 포기). 수신측 상한 초과 시 `FlowControl` 단절이 **슬롯을 얻지 못한 그 메시지 하나만** 버리고(`DroppedCount` 계수, 재전송 없음) 이미 큐에 들어간 메시지는 종료 드레인에서 전달됨을 함께 기록 → XML 주석 + [[../03-Reference/Public-API|Public-API]]·[[../01-Overview/Feature-Spec|Feature-Spec]] F3-3·`skills/communication-shared` 동기화.

## 2026-11-10 (상용 하드닝 배치 1)

- **R11 관측성(부분 수용)** — 메트릭은 `MessagePipeline.SentCount`/`SendFailedCount`/`DroppedCount`와 리스너 `ActiveConnectionCount`만 노출하고, 큐 깊이·끊김 사유별 카운터는 앱 책임으로 남긴다. **R23(수용)** — RUDP `Disconnected`는 폴링 스레드에서 인라인 통지되며, 구독자를 가볍게 유지하는 것은 앱 책임이다(문서화).

- **신규 옵션** — `MessageQueueOptions.MaxPendingReceiveBytes`(기본 32MB, 수신 디스패치 큐 바이트 상한, 초과 시 `FlowControl` 단절), `MessageQueueOptions.IdleTimeout`(기본 null, 절대 침묵 타임아웃).

- **기본값 변경** — RUDP 재조립 상한(`MaxFragmentsCount` 기본값)이 LiteNetLib ≒90MB에서 **프레임 예산(4MB)에서 유도한 ≈3503분할(≈4.2MB)**로 내려갔다. `MessageQueueOptions.MaxFrameLength`를 4MB 넘게 올리는 앱은 `MaxFragmentsCount`·`RudpTlsOptions.MaxReassembledMessageLength`도 함께 올려야 한다(올리지 않으면 재조립 단계에서 대형 메시지가 버려진다).

[[../05-Decisions/0014-commercial-hardening-batch|ADR 0014]]의 위험 봉쇄 배치 구현·문서화. 호환 정책은 **공개 API 삭제·이름 변경 금지, 추가형 API와 더 안전한 기본값 변경 허용** — 아래 `기본값 변경` 항목은 업그레이드 시 관측 가능한 동작 변화다. 검증: Release 빌드 오류 0, `dotnet test -c Release` **187 통과**.

### Shared (R1·R5·R6·R10·R14·R20·R22·R25·R29·R30·R31)

- **R14 [해결] 끊김 상태 전이 경합** — `Session`의 끊김 플래그·재생 인자·구독자 스냅샷을 모두 `_disconnectGate` 안에서 바꾸게 직렬화했다. 이전에는 플래그 설정이 인자 대입보다 먼저라 그 창에 구독한 앱이 재생 인자를 null로 받을 수 있었다. 공개 표면 불변, 동작 계약만 수정
- **R1 [해결] 침묵 연결 점유** — `MessageQueueOptions.IdleTimeout`(`TimeSpan?`, 기본 `null`) 신설: 바이트가 전혀 오지 않는 절대 침묵 마감(`Timeout` 단절). `FrameTimeout`은 이미 시작된 프레임만 재므로 보완 관계다. **기본 옵트인인 이유**: 정당하게 유휴한 세션을 라이브러리가 끊지 않기 위해서 — 켤 때는 앱 하트비트와 함께 켜라는 가이드를 `Security`에 명시. TCP 측은 `KeepAlive` 기본 활성(아래)
- **R5 [해결 — 패킷 수 기준] 느린 피어 송신 누적** — `RudpTransportOptions.MaxPendingReliablePackets`(기본 `2048`)로 피어별 LiteNetLib 신뢰 큐 깊이를 상한, 초과 송신은 그 메시지만 로컬 실패(세션 유지) + `SendFailed` 통지. LiteNetLib이 노출하는 것은 바이트가 아니라 패킷 수이므로 이것이 강제 가능한 경계다. **잔여**: ADR 0014가 설계한 `MessageQueueOptions.MaxPendingBytes`(직렬화 바이트 상한)는 이 배치에 없다
- **R6 [해결] 폴링 스레드 역직렬화 집중** — 메시지 단위 채널 수신 콜백은 payload를 풀 버퍼로 **복사만** 하고, 역직렬화는 세션별 디스패치 워커에서 수행한다. 느린 컨버터가 호스트 공유 폴링 스레드를 막아 전 세션 수신을 지연시키던 경로 폐쇄. 공개 API 불변(스레드 계약만 변화)
- **R10·R20 [해결] 프레임 버퍼 선할당·미축소** — `MessageQueueOptions.InitialReceiveBufferSize`(`int`, 기본 `16384`) 신설(이전 사실상 연결당 64KB). 버퍼는 `MaxFrameLength`까지 성장하고 큰 프레임 처리 후 다시 축소되며 Dispose 시 `ArrayPool`로 반납된다
- **R22 [해결] 세션 생성자 누수** — `handlerFactory`/파이프라인 부착이 실패하면 채널을 Dispose하고 rethrow — 예외 시 소켓·폴링 스레드 잔류 없음. 동작 계약(문서) 변경, 시그니처 불변
- **R25 [해결] 격리된 송신 실패 관측 불가** — `MessagePipeline.SendFailed`(`EventHandler<SendFailureEventArgs>`, `args.Error`) + 카운터 `SentCount`·`SendFailedCount`·`DroppedCount` 신설. 직렬화 실패·빈/초과 payload·전송 거부로 **한 메시지가 격리**될 때마다 올라온다(`SendFailureEventArgs` 신규 공개 타입)
- **R29 [해결] 미등록 타입 경고 폭주** — `MessageHandler`가 미등록 메시지 타입당 `TraceWarning` **1회만** 남긴다(타입별 중복 제거). 이전에는 메시지마다 경고해 피어가 로그·IO를 무한 증폭시킬 수 있었다
- **R30 [해결] read별 CTS 생성** — 프레임 리더가 `CancellationTokenSource` 1개를 재사용하고 `Stopwatch`로 만료를 판정한다(linked CTS + `CancelAfter` 타이머 제거). 내부 변경
- **R31 [수용] `SignalGate` 공개 유지** — 공개 API 삭제 금지 경계에 따라 `public`을 유지한다. 내부 유틸이지만 커스텀 전송 저자가 루프를 깨우는 표준 수단이므로 Shared 스킬에 사용법을 명시했다(중복 `Signal()`도 예외 없음).

### TCP (R4·R12·R24·R28)

- **R1 보조 [기본값 변경] `TcpTransportOptions.KeepAlive` 활성화** — 기본 `null` → `Enabled=true, IdleTime=60초, Interval=15초, RetryCount=4`. 죽은 피어를 OS가 회수하고, 살아 있는 유휴 연결은 영향받지 않는다(트래픽이 있으면 probe가 나가지 않는다). 명시 `null` 대입으로 이전 동작 유지 가능
- **R4 [기본값 변경] `TcpTransportOptions.MaxConnections` 기본 `null` → `1000`** — 상한 없는 서버가 기본이던 상태 제거. 무제한은 명시적으로 `null`
- **R28 [해결] TLS 하한 부재** — `TcpTlsOptions.MinimumTlsVersion` 신설, 기본 `SslProtocols.Tls12`. 핸드셰이크가 더 이상 `SslProtocols.None`을 넘기지 않는다
- **R12 [해결] 폐기 검사 하드코딩** — `TcpTlsOptions.CheckCertificateRevocation`(기본 `false`)로 노출 — 이전에는 코드에 `false` 고정
- **R24 [해결] 리스너 종료 계약 비대칭** — `TcpListener.Stop()`/`Dispose()`가 수용 세션까지 끊고 `Disconnected(Local)`을 발행한다(RUDP와 대칭). 기존 문서는 "기존 세션 영향 없음"이었으므로 **동작 계약 변경** — 앱이 세션을 재사용하던 코드가 있으면 갱신 필요

### RUDP (R3·R4·R7·R8·R9·R13·R15·R16·R17·R18·R21·R27)

- **R3 [해결 — 기본 fail-closed] 평문 + 공개 기본 키** — `RudpListener.Start()`가 `Tls == null` + 기본 `ConnectionKey` + `AllowInsecurePlaintextDefaults == false`일 때 `InvalidOperationException`을 던진다(메시지에 탈출구 3종 명시). `AllowInsecurePlaintextDefaults`(bool, 기본 `false`) 신설. **기본값 변경(공개 동작 변화)** — 기본 키로 시작하던 기존 서버는 업그레이드 즉시 실패한다(의도)
- **R4 [수용 — 앱 책임, 기본 상한은 강화] 인증 전 자원 소모** — `MaxConnections` 기본 `null` → `1000`, `MaxConnectionsPerIp`(`int?`, 기본 `null`) 신설(IPv4-mapped IPv6 정규화 후 IP당 집계), `MaxConcurrentHandshakes`(기본 `ProcessorCount*2`)로 DTLS 핸드셰이크 동시성 상한. 핸드셰이크는 스레드풀 대신 전용 long-running 스레드에서 돌아 풀 고갈을 차단
- **R7 [해결] 파이프라인 아래 재조립 메모리** — 상한을 옵션으로 노출하고 기본 프레임 상한(4MB)과 함께 이중 방어한다. — `MaxFragmentsCount`(`int?`, 기본 `null` = LiteNetLib 기본)를 `NetManager.MaxFragmentsCount`에 적용 가능하게 노출 — LiteNetLib 기본(≈90MB)이 `MaxFrameLength`(4MB)보다 훨씬 크던 격차를 앱이 줄일 수 있다. **잔여**: DTLS 봉투 재조립 상한은 내부 64MB 상수이고 `RudpTlsOptions.MaxMessageLength`는 없다
- **R8 [수용 — 앱 정책] 대형 메시지 동기 암호화** — 구조 변경 없음. BouncyCastle 암호화는 동기이므로 메시지를 적당한 크기로 유지하고 큰 payload는 앱이 분할한다(`Security`·스킬 명시)
- **R9 [해결] 고정 1ms 폴링** — 이벤트가 없는 사이클에서 1ms → 5ms → 15ms 백오프, 이벤트가 보이면 즉시 1ms 복귀. *(사후 정정 2026-11-11: 이 사다리는 접속 중에는 도달 불가능한 분기였고 실제 동작은 접속 중 1ms 고정이었다 — 2026-11-11 항목 참조.)* 접속 중 게임 트래픽 지연은 그대로
- **R13 [잔여 — 부분] DTLS `SecureRandom` 연결당 생성** — 공유하지 못한 이유를 코드에 기록: BouncyCastle이 `SecureRandom`의 스레드 안전성을 보장하지 않고, 인스턴스가 핸드셰이크 이후까지 TLS crypto 객체 안에서 살아남아 공유하려면 전송 계층 차원의 대여·반납 훅이 필요하다. 핸드셰이크율이 높은 서버에서는 접속당 비용으로 남는다
- **R15 [해결] 슬롯 누수** — 채널이 되기 전에 사라진 피어의 예약 슬롯을 반납한다. 이전에는 누수가 누적되면 상한 고갈 후 프로세스 재시작 전까지 복구 불가
- **R16 [해결] DTLS 수신 펌프 무음 종료** — 예외에서 조용히 `return`하지 않고 `Disconnected(Error)` 1회 + `Close()`로 fail-closed(이전: `IsConnected()==true`인 채 수신만 영구 정지)
- **R17 [해결] 핸드셰이크 스레드 점유** — 전용 long-running 스레드 + `MaxConcurrentHandshakes` 상한(위 R4 항목과 동일 구현)
- **R18 [해결] DTLS 수신 큐 무제한** — `RudpTlsOptions.MaxPendingRecords`(기본 `256`)·`MaxPendingBytes`(기본 `1048576`)로 상한, 초과 시 `DisconnectReason.FlowControl` 단절(fail-closed)
- **R21 [해결] 세션당 65,507B 비풀 버퍼** — `ArrayPool` 대여로 교체(수신 버퍼는 암호문이라 clear 불필요)
- **R27 [해결] 송신 평문 풀 잔류** — 청크 버퍼 반납 시 `clearArray: true` — 평문이 `ArrayPool`에 남지 않는다
- 동작 변경(공개 API 불변): 서버가 채널화 전에 죽은 피어의 슬롯 반납(R15), 폴링 백오프(R9), DTLS 펌프 fail-closed(R16)

### 리뷰 라운드 3 (R32~R35)
- **R32 [해결] TCP TLS fail-open 차단** — `TcpTransportOptions.Tls`가 설정됐는데 `ServerCertificate`가 null이면 `TcpListener.Start`가 `InvalidOperationException`으로 기동을 거부한다(평문 수락 방지, RUDP R3 가드와 대칭). 회귀 테스트 `TcpTlsTests.Start_TlsWithoutCertificate_Throws_AndNeverAcceptsPlaintext`.
- **R33 [해결] DTLS 송신 평문 소거 범위 축소** — 레코드 풀 반납 시 16KB 버킷 전체가 아니라 실제로 기록한 구간(high-water mark)만 `Array.Clear`한다. R27(풀에 평문 미잔류)은 유지되고 100B 메시지 기준 160배 memset이 사라진다.
- **R34 [해결] 수신 바이트 상한 적용 범위 명확화** — `MaxPendingReceiveBytes`는 메시지 지향 채널(RUDP) 전용임을 XML·Configuration·Shared 스킬에 명시하고, 바이트 채널 경로가 인라인 대기한다는 주석의 반대 서술을 정정했다.
- **R35 [해결] 디스패치/드레인 경로 단일화** — 두 경로가 45줄 중복(round-2 회귀의 원인)이던 역직렬화·렌트 반납·handler 호출을 `TryDeserializeReceived`/`DispatchInline`으로 통합. 회귀 테스트 `MessagePipelineTests.ShutdownDrain_NeverHandsTheRawWrapperToTheHandler`.

### 리뷰 라운드 4 (R36·R37)
- **R36 [해결]·R39 [해결] teardown 계약 확정** — `MessagePipeline.Dispose`는 디스패치 워커를 **기다리지 않는다**(RUDP는 폴링 스레드 공유 → 대기하면 단일 피어가 전 세션을 정지시킬 수 있다). 대신 계약을 문서화했다: 파이프라인 정리 후 잔여 메시지는 워커가 자기 스레드에서 소화하므로 **핸들러는 짧게 유지하고 재진입을 가정**한다. 회귀 테스트 `MessagePipelineTests.Dispose_DoesNotBlockOnAnInFlightHandler`(느린 핸들러가 물려 있어도 Dispose가 1초 내 복귀).
- **R37 [해결] 계약 주석 정정** — RUDP pump 수신 버퍼가 복호된 평문임(반납 전 소거 필수)을 명시하고, 폴링 스레드가 복사만 하고 역직렬화는 디스패치 워커가 수행한다는 사실을 주석에 반영했다.

### 리뷰 라운드 5 (R38)
- **R38 [해결] DTLS 서버 키 취급 강화** — 인증서별로 파싱한 개인키를 1회만 만들어 `ConditionalWeakTable`로 캐시하고(연결마다 export·파싱 제거), export한 PKCS#8 중간 배열은 `try/finally`에서 `CryptographicOperations.ZeroMemory`로 소거한다. 크래시 덤프·힙 노출 시 서버 키 복원 가능성을 줄인다.

### 리뷰 라운드 6 (R40·R41·R42)
- **R40 [해결] 래치 끊김 사유 귀속 순서** — `RudpMessageChannel`이 끊김 플래그를 먼저 소비한 뒤 사유를 읽는다(생성 창 경합에서 기본값 `Local`이 보고되던 문제).
- **R41 [해결] 백프레셔 거절 예외 문서 정정** — XML doc과 RUDP 스킬 예외 표가 `SendRejectedException`을 가리키도록 수정(앱이 `catch (InvalidOperationException)`으로 백프레셔를 놓치던 계약 드리프트).
- **R42 [해결] 커넥트 스톰 테스트 결정화** — 상한 세션을 유지한 상태에서 초과 연결 1건을 시도해 거절을 결정적으로 검증(간헐 실패 제거). 전체 스위트 2회 연속 196/196.

### 리뷰 라운드 7 (R43)
- **R43 [해결] DTLS pump 종료 신호** — `RudpDtlsTransport.Close()`가 반복 호출에서도 `_closing` 토큰을 취소하고 `WaitDataAsync`가 이를 관찰한다. `RudpTlsChannel.Dispose`는 펌프를 바운드 대기한 뒤 세마포어를 정리하므로, 원격/호스트 주도 종료에서도 32KB 평문 풀 버퍼가 반환·소거된다.

### 리뷰 라운드 8 (R44)
- **R44 [해결] DTLS teardown 지연 제거** — pump를 깨우는 `_transport.Close()`를 join **앞**으로 옮기고 join을 1초로 줄였으며 펌프 자기 스레드에서는 생략한다. 이전 순서는 유휴 세션에서도 매번 타임아웃을 소모해, 원격 끊김이 공유 폴링 스레드에서 처리되는 RUDP에서 호스트 전체를 최대 5초 멈출 수 있었다.

### 리뷰 라운드 9 (R45)
- **R45 [해결] pump wake와 close_notify 분리** — 종료 시 `RudpDtlsTransport.Wake()`(취소 전용)로 pump만 깨우고, close_notify 전송 후 전송을 닫는다. 펌프 자기-join 판별은 `AsyncLocal` 플래그로 바꿔 async continuation에서도 동작하고 `_pump` null 경합도 막는다. 전체 스위트 196/196, 소요 68s→34s.

### IPC.Stream (R19·R26)

- **R19 [해결 — 부분] 파이프 접근제어·서버 신원** — `IpcListenerOptions` 신규 타입: `CurrentUserOnly`(bool, 기본 `true` — Windows 전용, Unix 무시), `MaxInstances`(int, 기본 `-1` = 무제한, 양수면 동시성 상한). `new IpcListener(pipeName, IpcListenerOptions)` 오버로드 추가. **`MaxInstances` 기본이 1이 아닌 이유**: netstandard2.1에 `PipeOptions.FirstPipeInstance`가 없어 이름 선점을 원자적으로 할 수 없고, 기본 1이면 다중 클라이언트 IPC 서버가 직렬화된다 — 남는 공백은 앱 핸드셰이크(공유 비밀·피어 계정)로 메운다는 전제를 `Security`에 명시
- **R26 [기본값 변경] `IpcTransportOptions.ConnectTimeout` 무한 → `5000`ms** — 블로킹 연결 호출이 재접속 루프에서 스레드풀 스레드를 무한 점유하던 경로 차단. 무한 대기는 명시 `null`

### 문서·스킬·결정

- [[../03-Reference/Configuration|Configuration]] — Shared·TCP·RUDP·IPC 옵션 표에 신규 옵션과 **변경된 기본값** 반영, `RudpTlsOptions`·`IpcListenerOptions` 표 신설
- [[../04-Guides/Security|Security]] — "라이브러리가 강제하는 안전장치 (2026-11-10)"·"앱이 반드시 이행할 것 (2026-11-10)"·"남아 있는 구멍" 섹션 추가(잔여를 과장 없이 명시), 기존 체크리스트의 낡은 `ConnectionKey` 서술 현행화
- `README.md` — 기본값·`SendFailed` 관측 훅·IPC 리스너 옵션을 기능·보안 절에 반영(구조 재편 없음)
- `skills/communication-{shared,tcp,rudp,ipc-stream}/SKILL.md` — 공개 계약 변경분(옵션·기본값, `RudpListener.Start` fail-closed 규칙, `IpcListenerOptions`, `SendFailed`, `SignalGate` 공개 제거)
- [[../05-Decisions/0014-commercial-hardening-batch|ADR 0014]] `status: draft` → `stable` + `## 구현 편차` 추가(IPC anti-squat 불가·`MaxInstances` 기본 무제한, R13 이연, DTLS 봉투 상수 유지)
- **미해결**: `R8`(대형 메시지 동기 암호화)은 코드로 봉쇄하지 않고 앱 정책으로 수용 — 리스크 표(`Commercial-Risk-Scan`)는 리뷰 담당이 갱신

## 2026-10-01 (IPC.Stream 스택 신규 — Named Pipe, TCP_IOCP 대신 5단계)

- `Source/Communication.IPC.Stream/` 신규 (단일 패키지, netstandard2.1, Shared만 의존) — `NamedPipeByteChannel`(PipeStream→`IByteChannel`), `IpcConnector`(단일 비행·ConnectTimeout), `IpcListener`(Windows 다중 인스턴스 / Unix 단일 인스턴스 자동 백오프, `MaxConnections` 슬롯 회수, **Stop이 수락 루프 종료까지 bounded 대기 후 반환** — 파이프 인스턴스 제거 경합 차단), `IpcSession`, `IpcTransportOptions`(ConnectTimeout·MaxConnections). 공개 계약은 TCP 선례 준수(연결 실패=false·취소=예외, 끊긴 세션 송신=faulted Task) → [[../05-Decisions/0013-ipc-stream-named-pipe|0013-ipc-stream-named-pipe]] (Named Pipe 선택·UDS 추후 추가 명시)
- `Test/Communication.Tests/IpcStreamTests.cs` 신규 11건(왕복·끊김 사유·재시작·옵션 검증·Windows 전용 다중 수락), `Sandbox/Chat.IPC` 신규(채팅+`--selftest`) — 둘 다 sln 등록
- CI·배포: `ci.yml`·`nuget-publish.yml`에 Chat.IPC 셀프테스트·`ipc/v*` 태그·publish-ipc 잡 추가
- 문서·스킬: README(전송 3종·패키지 표·설치·Sandbox·Release)·Implementation-Roadmap(5단계 IPC.Stream·TCP_IOCP 6단계 후순)·Scope·CONTEXT·Packages(역할·배포 태그)·Public-API(IPC 섹션)·Configuration(IPC 섹션)·Code-Structure·Channel·Overview·Components·Home·Feature-Spec(F4-6) 갱신, `skills/communication-ipc-stream/` 신규 + AGENTS.md Skills 규칙에 IPC 경로 추가
- 기존 스택(TCP·RUDP·Shared) 공개 계약·동작 무변경

## 2026-09-30 (스킬 스택별 분할 — Shared·TCP·RUDP)

- 통합 사용서 스킬 `skills/communication/SKILL.md`를 삭제하고 3개 완결 매뉴얼로 분할 — `skills/communication-shared/`(세션·파이프라인·컨버터/핸들러·프레이밍·큐 튜닝·커스텀 채널, 291줄), `skills/communication-tcp/`(TCP 전체: 옵션 필드별 표·SslStream TLS·완전 예제, 298줄), `skills/communication-rudp/`(배달 방식·DTLS·CRC32c·폴링 모델·MTU 가드·잘못된 사용, 265줄). 각 250줄 이상, 스택별 공개 멤버 전수 커버, 스킬 간 상호 참조. Source/ 코드 재대조 검증 포함
- `AGENTS.md` 원칙 1의 Skills 갱신 대상 경로를 분할 스킬로 교체(계층별 매핑) → ADR [[../05-Decisions/0012-skill-split-by-stack|0012-skill-split-by-stack]] (ADR 0011의 규칙은 유지, 대상 경로만 대체)

## 2026-09-30 (Skills 동기화 규칙 — AGENTS.md)

- `AGENTS.md` 핵심 원칙 1 "문서 우선"에 Skills 갱신 규칙 추가 — 공개 계약(API 시그니처·동작·예외 계약·옵션 기본값)이 바뀌는 기능 변경 시 `skills/communication/SKILL.md`를 같은 세션에서 반영(외부 관찰 불가 변경은 생략 가능, 사유 보고). 수정 대상은 AGENTS.md 단일 파일로 한정 — doc-guard 훅·doc-sync 스킬·HARNESS.md 무변경 (사용자 결정) → ADR [[../05-Decisions/0011-agents-skill-sync-rule|0011-agents-skill-sync-rule]]

## 2026-09-30 (에이전트용 사용서 스킬 신규)

- `skills/communication/SKILL.md` 신규 — 이 라이브러리를 다른 프로젝트에서 쓰는 **에이전트 사용자 관점**의 사용서를 Agent Skills 표준(pi·Claude Code·Codex 공통 frontmatter) 단일 파일(영어)로 작성. 필수 3섹션(Overview·Exception & Error·Advanced) + Quick Start·Sending and Receiving·Security & Production Checklist·Known Limits. 전 공개 타입(30종) 커버, 동기 throw vs faulted Task/단절 분류표, 잘못된 사용→증상→수정표, 튜닝 옵션 전반. 내용은 `Document/` 문서 기반 + `Source/` 코드 대조 검증
- reviewer 서브에이전트 4라운드 검토 — 1~3라운드 [권장] 이슈 8건(예외 관측 경로 분류 오류: MTU 가드·DTLS 청킹·핸드셰이크 실패·IOE는 동기 throw가 아닌 faulted send/단절로 귀결, `NotSupportedException` 트리거 정정, `InvalidOperationException` 트리거 누락분, 직접 파이프라인 생성 시 `Start()` 1회 호출 누락, `ConnectionKey`/`TargetHost` 예외 유형 분류)을 모두 수용·수정, 4라운드 CLEAN
- 라이브러리 코드·문서 본문 무변경 (신규 스킬 파일 1개만 추가)

## 2026-09-22 (코드 주석·예외 메시지 전면 영어화)

- Source/(35개 파일)·Test/(14개 파일)의 한글 주석(/// XML 문서 + // 인라인)과 한글 문자열 리터럴(예외·Trace 메시지)을 영어로 재작성 — 라이브러리 소비자 관점의 계약형 주석(동작 보장·스레드 안전성·예외·단위) 기준으로 번역+보강. 식별자·로직·API 시그니처 무변경(주석·문자열만 수정 — 주석·문자열 제거 후 골격 비교 스캔으로 49개 파일 전수 검증), Legacy/ 제외
- 예외·Trace 메시지 영어화는 런타임 관측 동작 변경에 해당 — 테스트 단언(Assert.Contains 문구) 5건도 영어 문구로 동기 갱신. 빌드 0오류·테스트 154/154
- reviewer 서브에이전트 2라운드 검토 — 1라운드 [권장] 2건(TcpTlsOptions·PooledBufferWriter 주석 영어 가독성) 수용 수정 + 형제 문서 RudpTlsOptions 일관 수정, 2라운드 CLEAN
- **2.7.1 배포** — 전 패키지 통일 버전(주석·메시지 영어화 릴리스), 태그 `v2.7.1`·`tcp/v2.7.1`·`rudp/v2.7.1`

## 2026-09-14 (하네스 전환 — UniNet PI 하네스 도입)

- 기존 하네스 제거 — `.cursor/`(에이전트·훅·ds-document-vault 스킬), `.pi-glla/`, `.pi-subagents/` 삭제, 구 워크플로 기반 `AGENTS.md` 전면 교체. 결정 배경·내용: [[../05-Decisions/0010-harness-switch-to-pi|ADR 0010]]
- UniNet과 동일한 PI 하네스 구축 — `.pi/`(reviewer 에이전트, doc-guard 훅, doc-sync·review-until-clean·review-structure·review-security·review-performance 스킬)
- 하네스 구성표 [[../00-AI/HARNESS|HARNESS]] 신설, doc-sync 스킬·AGENTS.md는 기존 Vault 구조(00-AI·_meta·05-Decisions)를 읽고 쓰도록 적응. 코드·테스트·기존 문서 구조 불변

## 2026-09-13 (상용 투입 재검토 — 독립 검증)

- [[../01-Overview/Commercial-Risk-Scan|Commercial-Risk-Scan]]에 독립 재검증 섹션 추가 — 별도 세션에서 R1–R13 전 항목을 소스 재대조, 주장·코드 불일치 0건. Release 빌드 오류 0·테스트 154/154(net10.0, 26초) 재확인. 결론(조건부 사용 가능·배포 체크리스트) 유지

## 2026-09-13 (2.7.0 릴리스 — R2 보안 강화)

- **RUDP TLS TargetHost 옵트인(공개 동작 변화 → 마이너)** — 이름 일치(SAN/CN) 단독 수용을 `RudpTlsOptions.AllowNameOnlyCertificateMatch=true` 옵트인제로 전환(기본 거부, fail-closed). 같은 이름의 자체서명 인증서로 중간자가 통과하던 구멍([[../01-Overview/Commercial-Risk-Scan|Commercial-Risk-Scan]] R2) 폐쇄. 옵트인 경로에 인증서 유효기간(NotBefore/NotAfter) 검사 추가(만료 인증서 거부). 전 패키지 2.7.0 통일 버전, 태그 `v2.7.0`. 테스트 152 → 154(옵트인 미설정 거부·옵트인+만료 거부·옵트인+유효 성공 — 기존 일치/불일치 테스트는 옵트인 경로로 갱신) — [[../05-Decisions/0009-rudp-tls-dtls|ADR 0009]] 결정 3 갱신, Security·Configuration·Public-API·Packages·Feature-Spec(F4-10)·CONTEXT·Commercial-Risk-Scan(R2 완화)·README·RUDP.md 동기화

## 2026-09-13 (상용화 리스크 재스캔)

- [[../01-Overview/Commercial-Risk-Scan|Commercial-Risk-Scan]] 신규 — Source 전수 재열독 기반 리스크 13건 분류(높음 6·중간 5·낮음 2): TCP 침묵 연결 영구 점유(R1), RUDP TargetHost 이름만 검사(R2), RUDP 평문 기본·공개 키(R3), 인증 전 자원 소모(R4), RUDP 송신 바이트 백프레셔 부재(R5), 평문 RUDP 역직렬화 폴링 스레드 집중(R6) + 배포 권고 갱신. CONTEXT 관련 노트 연결

## 2026-09-13 (2.6.0 릴리스 — 이연 항목 5건)

- **마이너 릴리스 2.6.0** — TCP null-host 검증 통일(`false` → `ArgumentNullException`, 공개 동작 변화로 마이너 버전)을 비롯한 이연 5건(단일 비행 문서화·DTLS 송신 풀링·세마포어 폐기·폴링 백오프 — 직전 섹션 참조)을 전 패키지 7종 통일 버전으로 게시. 게시 관문(CI verify: build+test+sandbox selftest)을 거쳐 태그 `v2.6.0`·`tcp/v2.6.0`·`rudp/v2.6.0`로 게시 — [[../03-Reference/Packages|Packages]]·[[../00-AI/CONTEXT|CONTEXT]] 버전 표기·README 현재 버전 동기화. 테스트 152/152

## 2026-09-13 (이연 항목 5건 구현 — 단일 비행 문서화·null-host 통일·DTLS 최적화·세마포어 폐기·폴링 백오프)

- **커넥터 단일 비행 문서화** — 인스턴스당 동시 `ConnectAsync` 1개 제약을 XML 문서·[[../03-Reference/Public-API|Public-API]]·루트 `TCP.md`·`RUDP.md`에 명시(동시 호출 비보호 — 재시도는 순차 진행 또는 인스턴스 신규 생성)
- **null-host 검증 통일(공개 동작 변화)** — `TcpConnector.ConnectAsync(null)`이 `false`가 아니라 `ArgumentNullException`(RUDP와 통일). 회귀 테스트 2종 추가(TCP·RUDP)
- **DTLS 송신 할당 제거** — `RudpTlsChannel.SendAsync` 청크 버퍼 ArrayPool화(청크당 할당 제거, 16,384B 정확한 풀 버킷), `RudpDtlsTransport.Send`의 `record.ToArray()` 이중 복사 제거(BC 내부 버퍼를 Memory로 직통 — 채널 송신 동기 완료 의존 주석). net6 BC Span 경로도 풀 대여로 할당 0
- **`RudpDtlsTransport._available` 결정적 폐기** — `IDisposable` 구현(닫힘 + 세마포어 폐기), 랩 채널 Dispose·핸드셰이크 실패 경로 연결. 폐기 후 남은 펌프 대기는 즉시 실패로 종료(매달림 창 제거), 폐쇄 후 늦은 레코드는 신호 없이 폐기
- **RUDP 폴링 무접속 백오프** — 접속 중 1ms 유지(게임 트래픽 지연 불변), 무접속 15ms(빈 서버 idle CPU 저감 *(사후 정정 2026-11-11: 접속 중 감속은 그 시점에 동작하지 않았다 — 2026-11-11 항목 참조.)* — 연결 요청 수뜽 지연 ≤15ms는 핸드셰이크 RTT 대비 무시). [[../00-AI/GLOSSARY|GLOSSARY]]·[[../03-Reference/Configuration|Configuration]]·[[../01-Overview/Feature-Spec|Feature-Spec]]·[[../01-Overview/Audit-Full-Scan|Audit-Full-Scan]]·[[../05-Decisions/0007-rudp-three-way-split-and-polling|ADR 0007]]·루트 `RUDP.md` 동기화 + `ponytail:` 천장 주석 갱신
- 테스트 150→152(null-host 2종). TLS 20종·전체 스위트 통과

## 2026-09-13 (2.5.2 릴리스 — 커넥터 Channel 재시도 계약 수정)

- **패치 릴리스 2.5.2** — 공개 API 서명 변화 없음(문서화된 "실패 시 `Channel` = null" 계약을 코드에 이행). 커넥터 재시도 계약 수정(`TcpConnector`·`RudpConnector` 시도 시작 시점 `Channel = null` — 실패한 재시도 후 오래된 채널 노출 차단, RUDP 성공 재시도 시 `PeerAccepted` 가드의 새 채널 폐기·무한 대기 방지)과 회귀 테스트 2건(red/green 검증)을 전 패키지 7종 통일 버전으로 게시. 게시 관문(CI verify: build+test+sandbox selftest)을 거쳐 태그 `v2.5.2`·`tcp/v2.5.2`·`rudp/v2.5.2`로 게시 — [[../03-Reference/Packages|Packages]]·[[../00-AI/CONTEXT|CONTEXT]] 버전 표기·README 현재 버전 동기화

## 2026-09-13 (리뷰 라운드 1 후속 — RUDP 회귀테스트 강화)

- **`Connect_FailedRetry_ClearsStaleChannel` 강화(red/green 검증 완료)** — 리뷰 지적: 기존 블랙홀(PeerFailed) 실패 경로는 수정 전에도 `Channel`을 비웠으므로 회귀 검증력이 없었다. 성공 직후 살아 있는 서버로 재시도하는 단계를 추가했다 — 시작 시점 비움이 없으면 `PeerAccepted` 가드가 오래된 채널을 보고 **새 채널을 폐기**해 재시도가 완료되지 않는다(실제 재접속 루프 결함). 수정 라인 주석화 시 타임아웃 실패(RED, exit 1), 복원 후 통과(GREEN)로 검증력 입증 — 전체 스위트 150건 통과 유지(net10.0, 32초)
- **해석 불가 호스트(`.invalid`) 재시도 경로 제외** — 이 환경에서 DNS 해석 실패 확정이 8초 상한을 초과해 환경 의존적 경로로 확인 — 결정적 루프백 재시도로 계약 위반을 입증하는 것으로 대체
- **문서 정확화** — [[../00-AI/CONTEXT|CONTEXT]] 낡은 테스트 수(148→150) 갱신, 이번 라운드에서 편집된 노트 4종 frontmatter `updated` 갱신(2026-09-13), 선행 항목의 링크 수정 건수 정정(1건→2건)

## 2026-09-09 (상용 하드닝 감사 — 커넥터 Channel 재시도 계약 고정)

- **전수 재감사(34파일)**: 상용 Unity 전용 서버 관점(예외 안전·해제·경쟁·자원 봉쇄·와이어 방어)으로 Source 전 파일 재열독 — 기존 결함 대부분은 선행 루프에서 이미 수정된 상태로 확인. 신규 실결함 1건 수정:
- **`TcpConnector`·`RudpConnector` `Channel` 재시도 계약 위반 수정** — 이전 연결 성공 후 실패하는 재시도에서 `Channel`이 오래된(이미 정리된) 채널을 가리킨 채 남았다(문서 계약 "실패 시 null" 위반). 재접속 루프가 `Channel != null`을 근거로 죽은 연결을 재사용할 수 있어 상용 재접속 시나리오에서 실질 결함. 시도 시작 시점에 `Channel`을 비워 계약을 전 경로에 강제. 회귀 테스트 2건(TCP: 성공 후 TEST-NET 실패 재시도, RUDP: 성공 후 블랙홀 실패 재시도) 추가 — 테스트 150건 통과 → [[../03-Reference/Public-API|Public-API]](Connect 계약)·루트 `TCP.md`·`RUDP.md` 동기화
- 모호 링크 2건(`Configuration`·`Scope`) 상대 경로+별칭으로 교체(링크 규칙 준수)

## 2026-09-09 (NuGet 패키지 Description 영어화)

- **배포 패키지 7종 csproj `<Description>` 한국어 → 영어 교체** — Shared·TCP 3종·RUDP 3종. 주요 타입, 설계 철학(채널만 개방·세션 앱 소유), 옵션 TLS/DTLS·CRC32C, 폴링 스레드 모델, netstandard2.1/Unity 호환 명시. NuGet 검색 노출 글로벌화 목적. 코드 무변경 — 메타데이터만 변경. 다음 배포 태그부터 반영

## 2026-09-09 (루트 문서 영어화 — README·TCP·RUDP)

- **루트 문서 3종 영어 (재)작성** — `README.md`(소개·Quick Start·전 기능 사용법·보안 요약), `TCP.md`·`RUDP.md`(전송별 사용법 신설, 루트). 서브에이전트 writer/reviewer 루프로 Source 대조 검증. 코드 무변경 — 문서만 변경

## 2026-09-09 (2.5.1 릴리스 — 상용 하드닝)

- **패치 릴리스 2.5.1** — 공개 API 변화 없음. 하기 같은 날 섹션의 상용 하드닝(수용 루프 생존성·TLS/plain 경로 스트림 생성 가드·`TcpConnector` 정리·`OnNetworkError` 로그 제한·폭풍 청urn 소크·문서 동기화)을 전 패키지 7종 통일 버전으로 게시. 게시 관문(CI verify: build+test+sandbox selftest) 통과 확인 후 태그 `v2.5.1`·`tcp/v2.5.1`·`rudp/v2.5.1`

## 2026-09-09 (상용 하드닝 — 수용 루프 생존성·폭풍 청urn)

- **TCP 수용 루프 생존성 결함 수정** — `TcpListener.AcceptLoopAsync`에서 소켓 옵션 적용(`NoDelay`)이 try 밖에 있어, 수용 직후 상대가 RST로 끊는 경합에서 예외가 나면 수용 루프가 조용히 죽어 **서버 전체가 연결을 받지 못하는 전면 장애**가 됐었다. 옵션 적용 실패는 해당 연결만 버리고 수용 계속으로 격리. 같은 클래스의 `HandshakeTlsAsync`는 `SslStream` 생성(GetStream 포함)이 try 밖이라 스트림 확보 실패 시 **상한 슬롯 미회수 + 클라이언트 누수 + 미관찰 태스크 예외**로 새었다 — 생성까지 실패 범위에 넣고 null 안전 정리
- **`TcpConnector` 동일 계열 수정** — TLS 스트림 생성 try 진입·소켓 옵션 적용 가드(실패는 연결 실패 `false` 확정, 예외 방출·리소스 누수 없음)
- **폭풍 청urn 소크 회귀 2건 추가(146 → 148)** — `ChurnSoakTests`: TCP 16동시×3 wave(절반 RST·절반 FIN 즉시 이탈 + 절반 왕복), RUDP 10동시×상한 4(수용·거부·즉시 이탈 혼합). 검증: 매 wave `ActiveConnectionCount` 0 회복(슬롯 누수 없음)·태그 정합성·폭풍 뒤 서버 생존·포트 재바인딩(RUDP는 즉시 — UDP엔 TIME_WAIT 없음. TCP는 리스너 정지 후 같은 포트 — 서버 선행 종료 소켓이 TIME_WAIT에 남으면 일시 거부되어 15초 한도 재시기). 동시 RST 청urn은 수용 직후 끊김 경합을 확률적 노출
- **RUDP 세션 생성 창구 계약 문서화** — 메시지 단위 채널은 구독 전 도착 메시지를 버퍼링하지 않는다: `RudpListener.Accepted` 통지 시점에 세션을 **동기 생성**해야 하고, 채널을 다른 스레드로 넘겨 생성을 미루면 그 사이 메시지가 유실된다(TCP는 스트림 버퍼링으로 동일 창구 없음) → [[../03-Reference/Public-API|Public-API]]·`RudpListener.Accepted` XML 문서
- **볼트 동기화** — [[../01-Overview/Production-Readiness-Review|Production-Readiness-Review]]·[[../01-Overview/Audit-Full-Scan|Audit-Full-Scan]]의 2.5.0 이전 잔여 주장("RUDP 기밀성 없음") 현행화(DTLS 옵션 존재, 기본은 평문 유지), 소크 갭 표기 갱신(자동 청urn 소크 추가, 24시간+ 실서비스 소크는 여전히 부재)
- **리뷰 후속 정밀화(같은 날)** — ① TCP 폭풍 테스트가 주장만 하고 수행하지 않던 포트 재바인딩을 실제로 수행(TCP 꼬리 신설 — 리스너 정지 후 같은 포트 15초 한도 재시기, TIME_WAIT 정직 서술) ② plain TCP 경로의 `StreamByteChannel` 생성(GetStream)이 가드 밖이던 사각 제거 — `TcpListener`·`TcpConnector` 비TLS 경로, Mono 계열 런타임의 관측 단절 소켓 throw에도 루프 생존·정리·슬롯 회수(훅 미등록 시 catch에서 회수 — exactly-once 유지) ③ `RudpNetHost.OnNetworkError` 초당 1회 로그 제한(ICMP unreachable 폭풍 도배 방지 — 폴링 예외와 동일 관례) ④ 문서 정확화: [[../00-AI/CONTEXT|CONTEXT]] 낡은 테스트 수(135→148)·ADR 읽기 목록에 0009 추가, Public-API 오탈자

## 2026-09-08 (RUDP TLS 구현 — 2.5.0)

- **ADR [[0009-rudp-tls-dtls]] — RUDP 옵션 TLS(DTLS 1.2, BouncyCastle.Cryptography 2.7.0) 구현** — 검토([[../01-Overview/Rudp-Tls-Feasibility|Rudp-Tls-Feasibility]])를 ADR로 격상하고 구현 완료. `RudpTransportOptions.Tls`(`RudpTlsOptions`) — 연결 확립 후 신뢰 채널 위 핸드셰이크 선행 완료(폴링 스레드 밖, 상한 15초, 실패·초과 폐기+슬롯 회수), 클라 검증 핀닝/`TargetHost` 필수(미설정 기본 거부), BC 타입 공개면 비노출(ADR 0007 패턴), 메시지 경계 보존은 내부 3바이트 봉투+청킹(16,381B 초과 `ReliableOrdered`만, 64MB 상한, 위반 fail-closed). 구현 함정 2건 해결 기록 — BC 이중 빌드(netstandard2.0에 Span 오버로드 없음 → virtual 발행), 빈 큐 BC 수신 무기한 블록(펌프 `HasPendingData` 가드)
- **테스트 135 → 146** — `RudpTlsTests` 11건: 핀닝 왕복(RSA·ECDSA)·TargetHost 일치/불일치·핀닝 불일치 거부·기본 거부·상한 슬롯 회수·중 끊김 슬롯 회수·전 방식 혼합·200KB 청킹·비분할 상한 거체
- **Sandbox** — `Chat.RUDP --tls-selftest`(핀닝·전 방식·청킹)·`--bench [--tls]` 성능 게이트 추가. **벤치마크(512B 에코 왕복): 평문 1,790 msg/s vs TLS 1,703 msg/s ≈ 5% 오버헤드** — 게임 메시지 크기에서 BC 관리형 암호 비용은 전송 지연 대비 미미(4KB: 1.33 MB/s)
- **볼트 동기화** — [[../04-Guides/Security|Security]] ❌→✅(RUDP 기밀성), [[../01-Overview/Feature-Spec|Feature-Spec]] F4-10, [[../03-Reference/Public-API|Public-API]](`RudpTlsOptions`·TLS 런타임 의미), [[../03-Reference/Configuration|Configuration]](`Tls` 행), [[../03-Reference/Packages|Packages]](BC 의존 규칙), [[../04-Guides/Getting-Started|Getting-Started]] §6 RUDP TLS 예시, [[../00-AI/CONTEXT|CONTEXT]] 갱신, 패키지 7종 **2.4.1 → 2.5.0**(미태그·미배포 — 릴리스는 별도 확인 후)
- **2.5.0 배포 완료(후일 같은 날)** — 커밋 `aff1d3e` → 태그 ×3(`v2.5.0`·`tcp/v2.5.0`·`rudp/v2.5.0`) → Actions 4건 전부 성공(검증 ubuntu: Release 빌드 + 테스트 146 전수 + Sandbox 셀프테스트, 게시 3건 — "Your package was pushed"). NuGet 7종 2.5.0 업로드 확인

## 2026-09-08 (RUDP TLS 검토)

- **[[../01-Overview/Rudp-Tls-Feasibility|Rudp-Tls-Feasibility]] 신설** — "RUDP에 TLS 지원 가능한가" 검토. 결론: **가능** — SslStream은 UDP 불가, 표준 해법 DTLS, BCL 부재 → BouncyCastle.Cryptography(netstandard2.0, DTLS 클래스 확인) 도입 전제. 권장 설계: LiteNetLib 연결 확립 후 reliable 채널 위 핸드셰이크(ADR 0008 패턴 미러) + 채널 랩 레코드 암호화. 주의점 7건(폴링 스레드 블로킹 금지·MTU·와이어 비호환·BC 성능 등)과 경량 대안(PSK 우선) 기록. 승인 시 ADR 0009로 격상 예정
- **동 노트에 상용화(Unity 서버) 구현 권장안 추가** — BC DTLS 확정 권장(AOT 안전·OS 스토어 불필요·BC 프리미티브로 플랫폼 편차 회피), DTLS 1.2 기준(BC C# 1.3 미확인), 클라 검증은 핀닝 기본, PSK는 인프라 링크 한정, 성능 게이트(Sandbox 벤치마크 선행), TCP SslStream 실패 시 BC TLS 교체 가능성 기록

## 2026-09-09 (상용 투입 검토)

- **[[../01-Overview/Production-Readiness-Review|Production-Readiness-Review]] 신설** — Source 전 30파일 열독 + 테스트 135/135 실행 + netstandard2.1 Release 빌드 검증. 결론: 조건부 사용 가능(TCP+TLS 상용 투입 가능, RUDP는 신뢰망 한정). 갭: 소크·벤치마크·관측성·송신 타임아웃·Unity 런타임 실측. [[../00-AI/CONTEXT|CONTEXT]] 관련 노트 링크 추가

## 2026-09-09 (릴리스 2.4.1)

- **패키지 2.4.1 배포(patch)** — 정지 후 완료된 TLS 핸드셰이크 늦은 `Accepted` 차단(`1fe96aa`, 테스트 135). 커밋 `e018fbf` → 태그 ×3 → Actions 4건 전부 성공. 표기 갱신 — 세션 8번째 릴리스(2.0.1→2.4.1)

## 2026-09-09 (사이클 26 — 정지 중 TLS 핸드셰이크 늦은 콜백 차단)

- **PENDING P3 ② 해소** — `TcpListener` 정지 이후 완료된 TLS 핸드셰이크가 `Accepted`를 늦게 발화하던 타이밍 결함 차단: 핸드셰이크 완료→전달 사이에 수락 루프 토큰(Stop이 취소)을 검사해 폐기+슬롯 회수. 보류 사유(테스트 불가·등록부 위험)가 재분석으로 무너짐 — 늦은 ClientHello 클라이언트로 결정적 재현. 테스트 +1(134→135). 루프 종료 시점 종결 단위 — 미출시(다음 릴리스 단위 후보)

## 2026-09-09 (사이클 22 — 잔여 노트 동기화)

- **[[../00-AI/GLOSSARY|GLOSSARY]]·[[../01-Overview/Feature-Spec|Feature-Spec]] 최신화** — 세션 중 반영이 누락됐던 마지막 두 노트. Feature-Spec: F4-7 TCP TLS·F4-8 RUDP CRC32c·F4-9 기본 키 경고 신규 행, F2-3 늦은 구독 재생 서술. GLOSSARY: `TcpTransportOptions`·`TcpTlsOptions`·끊김 재생 보장 신규, `RudpTransportOptions` 행에 `ConnectTimeout`·`Crc32cEnabled` 추가. 06-Troubleshooting은 미생성 — 실제 문제 발생 전 생성은 억지스러운 작업이라 판단·기록만

## 2026-09-09 (사이클 21 — 홈 노트 동기화)

- **[[../01-Overview/Home|Home]](사람용 진입점) 최신화** — 2.4.0 현행 반영: 테스트 110→134, 전송 보안 옵션 행(TLS·CRC32c·기본 키 경고) 추가, TCP_IOCP "미착수"→보류(2026-09-08 결정 서술), ADR 목록 0008 포함, 감사·상위 제안 노트 링크, 재생 보장 서술. YAML 갱신

## 2026-09-09 (사이클 20 — 테스트 스위트 강화)

- **신규 컨텍스트 리뷰어의 테스트 스위트 감사(124테스트 전수) → VACUOUS 1·WEAK 6 전량 강화**
  - **[VACUOUS] `Tls_Server_RejectsPlaintextClient`** — Accepted 즉시 폐기 구독자가 count→0을 만드는 경로와 거부가 구분 안 됐다 → `acceptedCount==0` 단언 추가(평문 수용 회귀 탐지 가능)
  - **[WEAK×6]** — TCP 에코 완복 내용 미검증(`ping`/`pong` 서술 추가), keep-alive **배선** 미검증(소켓 옵션==1 직접 단언 — Apply 호출 누락 회귀 탐지), 클라이언트 TLS 상한의 시간 증거 부재(Stopwatch 범위 200–2000ms + WaitAsync 상한), coalesce 테스트의 샘플링 경쟁(SendAndFlush 완료 후 세는 결정적 구조로), 청urn 태그 `Contains`→정확 시퀀스(혼입·중복 탐지) ×2
  - 감사 요약: 124중 117 SOUND — 이벤트 핸들러 내 단언·정적 상태 누출·예외 타입 모호성 등 나머지 사냥 축은 청정 확인

## 2026-09-09 (릴리스 2.4.0)

- **패키지 2.4.0 배포(minor)** — 2.3.1 이후 단위: ①RUDP 리스너 정지 무통지 방치 수정(살아있는 세션에 `Local` 통지 + 죽은 피어 송신 즉시 실패) ②끊김 통지 전달 보장(채널 래치 + `Session.Disconnected` 늦은 구독자 즉시 재생 — 공개 이벤트 보장 강화 → minor). 커밋 `dd968a6` → 태그 ×3 → Actions 4건 전부 성공(**경화된 게시 워크플로 첫 태그 실행** — env 간접화 pack·persist-credentials 없음 실증). [[../00-AI/CONTEXT|CONTEXT]]·[[../03-Reference/Packages|Packages]] 표기 갱신

## 2026-09-09 (사이클 18 — 끊김 통지 전달 보장)

- **늦은 구독자 끊김 통지 보장(보류 P3 ① 완전 폐쇄)** — ①`RudpMessageChannel` 래치: 구독자 없이 발생한 전송 단절을 원인과 함께 기록, `RudpSession` 생성자가 구독 직후 회수(이벤트·래치 양쪽 경로 정확히 1회) ②`Session.Disconnected` 커스텀 접근자 — 이미 끊긴 세션에 늦게 구독해도 즉시 1회 재생(구독당 1회·표준 이벤트 의미론, 락으로 구독·발화 경쟁 폐쇄, 구독자 예외 격리 유지). 테스트 +3(131→134): 늦은 구독 재생·구독당 1회·수용 창구 시뮬. 도중 내 테스트 기대 오류(재구독 중복 가정) 1건 — 표준 의미론으로 정정. [[../02-Architecture/Session|Session]]·[[../03-Reference/Public-API|Public-API]] 동기화. DS_RPC 회귀 77/77

## 2026-09-09 (사이클 17 — 독립 리뷰 기반 RUDP 정지 통지 결함 수정)

- **신규 컨텍스트 reviewer 서브에이전트 적대적 결함 리뷰(전 Source 30파일) → P2 1건·P3 4건**
  - **[P2 수정] `RudpNetHost.Stop` 무통지 세션 방치** — 폴링 스레드 정지로 NetManager 끊김 이벤트가 드레인되지 않아 리스너 Stop/Dispose 시 서버 세션이 끊김을 영원히 모르고(UDP엔 EOF 없음) 송신도 죽은 피어로 조용히 유실됐다. `Stop`이 살아있는 채널에 `ReleaseChannel(Local)`로 직접 통지(채널 Dispose의 소유자 확인으로 중복 없음). `RudpMessageChannel.SendAsync`에 피어 `ConnectionState` 가드 추가 — 침묵 유실 대신 즉시 실패. 테스트 +1(130→131): Stop→서버 세션 `Disconnected(Local)`
  - **[P3 수정] `EnqueueAsync` flush 경쟁의 비휘발성 읽기** — 스토퍼의 `Volatile.Write`와 짝이 안 맞아 이론적 flush 무한 대기 가능성 → `Volatile.Read`로 폐쇄
  - **[P3 보류 3건 → PENDING]** — 수용 경칭 래치 설계, Stop 후 TLS 핸드셰이크 최대 15초 지연 콜백, 프레이머 경계 CTS 재사용(재실장 시 위험 설계 노트)
  - 리뷰가 청정 확인한 축: 슬롯 회수 전 경로·MaxFrameLength 양측·FrameTimeout 무력화 없음·SignalGate 무손실 웨이크업·핫패스 무할당

## 2026-09-09 (사이클 16 — 배포 파이프라인 보안 경화)

- **워크플로 시크릿 처리 경화(zizmor 전수 스캔 기반)** — 전 기계 스캔(lens full: jscpd·madge·gitleaks 무결정, zizmor 실결과)에서 나온 배포 파이프라인 소급: ①`persist-credentials: false` 전 5 checkout(nuget-publish 4·ci 1) — 잡이 git 자격증명을 쓰지 않으므로 지속 금지 ②`template-injection` 3곳(pack 단계 `${{ }}` run 확장 → env 경유로 간접화). YAML 유효성·게이트(130/130) 통과. **[보류]** `use-trusted-publishing`(OIDC)은 NuGet.org 측 신뢰 게시 설정 필요 → [[../00-AI/PENDING|PENDING]] — 제품 코드·패키지 무변경(다음 태그부터 적용)

## 2026-09-09 (릴리스 2.3.1 — 패키지 랜딩 페이지 보안 동기화)

- **README 전송 보안 절 추가 + 2.3.1 배포(patch)** — 루트 README는 `Source/Directory.Build.props`가 모든 nupkg에 링크하는 **패키지 랜딩 페이지**인데 TLS·CRC32c 언급이 전혀 없었다(소비자 도달성 공백 — 문서-코드 불일치). TCP TLS·RUDP CRC32c·기본 키 경고 요약 절 추가 후 패키지 내 README 반영(nupkg 압축 확인)·커밋 `f44cfb4` → 태그 ×3 → Actions 4건 전부 성공. 직전 반복의 “출시 불가” 판정 정정: Source/ 불변이어도 패키지 콘텐츠(README) 변경은 소비자 가시 단위다

## 2026-09-09 (사이클 14 — 청urn 소크 회귀)

- **연결 청urn 소크 테스트 2건 추가(128→130)** — 감사 노트의 잔여 리스크 “소크 부재” 중 자동화 가능한 축을 매움: TCP 60라운드·RUDP 40라운드 반복 접속→라운드 태그 왕복→단결, **매 라운드 ActiveConnectionCount 0 회복 단언**(슬롯 카운터=내장 누수 탐지기) + 태그 정합성(세션 간 메시지 혼입 탐지). 촘촘한 MaxConnections(TCP 8·RUDP 4)로 누수 시 조기 실패. 전체 소요 12초→19초. 도중 테스트 코드 오류(`HandlerTarget` 미존재 멤버) 1건 발견·기존 팩터리 캡처 패턴으로 수정

## 2026-09-09 (사이클 13 — 전수 스캔 감사)

- **[[../01-Overview/Audit-Full-Scan|Audit-Full-Scan]] 신규** — 스펙 종료 조건의 전제 산출물: 5개 영역별 처리 상태(완료 항목·근거), 잔여 사유 명시 항목(RUDP 기밀성=범위 밖, TCP_IOCP=사용자 보류, 벤치마크=선택, 소크=운영 데이터 필요), 정직 잔여 리스크 4건. 결론: 처리 가능한 실질 항목 소진 상태 — 신규 단위는 니즈·상위 피드백·실측 데이터 발현 조건. [[../00-AI/CONTEXT|CONTEXT]] 관련 노트에 링크

## 2026-09-09 (사이클 12 — SignalGate 직접 계약 핀)

- **[[../00-AI/CONTEXT|CONTEXT]] 테스트 수 122→128** — `SignalGate`(공개 동시성 기반, 송션·디스패치 루프 웨이크업)이 간접 커버뿐이던 테스트 공백을 직접 핀 6건으로 마감: 신호 웨이크업·퍼밋 래치(선행 신호)·연속 신호 단일 퍼밋 붕괴·조건부 재신호(참/거짓)·Dispose 해제(대기자 완료→이후 ODE). 도중 테스트 어설션 방향 오류(NotEqual) 1건 발견·수정 — 게이트 동작 자체는 정상 확인

## 2026-09-09 (사이클 11 — 상위 제안 노트)

- **[[../01-Overview/Proposals-Upstream|Proposals-Upstream]] 신규** — 스펙 개선 영역 5 의무 절차(상위 활용 제안 기록, 상위 저장소는 미수정): P1 TCP TLS 옵션 통과(TLS 1.3 `Accepted` 주의 포함), P2 RUDP CRC32c 양단 일괄 설정, P3 연결·프레임 타임아웃 정책 통일, P4 `ActiveConnectionCount`·`DisconnectReason.FlowControl` 운영 신호 소비. [[../00-AI/CONTEXT|CONTEXT]] 관련 노트에 링크

## 2026-09-09 (릴리스 2.3.0)

- **패키지 2.3.0 배포(minor)** — 2.2.1 이후 단위: RUDP 기본 연결 키 시작 경고(운영자 가시 진단 — 키 값 미노출) + 송션 경로 검증·격리 통합(동작 보존 구조). 커밋 `cec704b` → 태그 `v2.3.0`·`tcp/v2.3.0`·`rudp/v2.3.0` → Actions 4건 전부 성공. [[../00-AI/CONTEXT|CONTEXT]]·[[../03-Reference/Packages|Packages]] 표기 갱신

## 2026-09-09 (사이클 10 — 송션 루프 중복 제거)

- **`MessagePipeline` 송션 양측 경로(바이트·메시지) 중복 통합** — 페이로드 검증(`ValidatePayloadLength`)과 항목 격리(`IsolateFailedSend`)를 단일 헬퍼로 추출, 두 경로가 같은 검증·격리 계약을 공유한다(기존 갈라짐: 메시지 경로 문구·분기가 별도 유지). 예외 타입·격리 순서·슬롯 반환 불변 — 테스트는 타입 수준 핀이므로 문구 통합만 반영(`OversizeSend` 서브스트링 갱신). DS_RPC 회귀 77/77 통과 — 동작 보존 구조 개선(스펙 영역 4)

## 2026-09-09 (사이클 9 — 보안 옵션 안내)

- **[[../04-Guides/Getting-Started|Getting-Started]] 신규 절 6 “전송 보안 옵션”** — 출시됐으나 가이드에 안내가 없던 두 기능의 사용법 추가: TCP TLS(서버 인증서·클라이언트 검증·핸드셰이크 상한·TLS 1.3 `Accepted` 주의) · RUDP CRC32c(양단 설정·프로토콜 처리 전 폐기·검출 전용 한계). 기존 하트비트 절은 7로 이동. 문서 전용 — 코드 무변경

## 2026-09-09 (사이클 8 — 기본 키 시작 경고)

- **RUDP 기본 연결 키 시작 경고** — `RudpListener.Start`가 공개 상수 기본 키로 시작되면 Trace 경고를 남긴다(문서 전용이던 ⚠️ 위험을 운영자 가시 신호로 전환). 키 값 자체는 미노출(시크릿 처리). 테스트 +1(121→122, `TraceCapture` 더블): 기본 키 경고 발생·커스텀 키 무경고·키 값 미노출. [[../04-Guides/Security|Security]]·[[../03-Reference/Configuration|Configuration]] ConnectionKey 행 갱신

## 2026-09-09 (릴리스 2.2.1)

- **패키지 2.2.1 배포(patch)** — 2.2.0 이후 내부 수정 2단위: 프레이머 지연 컴팩트(핫패스 O(N²) 복사 제거) + 네트워크 테스트 순차 실행(결정성). 사용법·기능 무변화. 7개 패키지 통일 bump → 커밋 `b91af87` → 태그 `v2.2.1`·`tcp/v2.2.1`·`rudp/v2.2.1` → Actions 4건 전부 성공. [[../00-AI/CONTEXT|CONTEXT]]·[[../03-Reference/Packages|Packages]] 표기 갱신

## 2026-09-09 (사이클 7 — 테스트 결정성)

- **네트워크 루프백 테스트 순차 실행** — TCP·RUDP·TLS 루프백 3클래스를 `[Collection("network-loopback")]`로 묶어 xUnit 기본 클래스 병렬 실행 간섭(CPU 경합 → 타이밍 마감 드문 누락)을 제거했다. 순수 로직 클래스는 병렬 유지, 전체 8초→12초로 안정 통과(121/121). 반복 재보고됐던 검증기 타임아웃 보고의 원인 판정·조치는 [[../00-AI/PENDING|PENDING]] 해결 항목에 기록 — 제품 코드 무변경

## 2026-09-09 (사이클 6 — 프레이머 핫패스)

- **`LengthPrefixFrameReader` 지연 컴팩트** — 기존엔 `ReadFrameAsync`마다 미처리 데이터를 무조건 앞으로 당겨 한 세그먼트에 묶인 N프레임이 O(N²) 복사였다. 파싱을 `_offset` 기준으로 바꾸고 **읽기 창(4KB 하한)이 부족할 때만** 컴팩트→그래도 부족하면 성장. 동작 계약(제로카피 슬라이스·EOF·마감·성장 상한) 불변. 테스트 +1(120→121): 파이프라인 50프레임 컴팩트 ≤1회 회귀 핀(`CompactionCount` 내부 노출). DS_RPC 회귀(빌드+테스트 77건) 통과 — [[../02-Architecture/Pipeline|Pipeline]] 수신 절 갱신

## 2026-09-09 (릴리스 2.2.0)

- **패키지 2.2.0 배포** — RUDP CRC32c 무결성 옵션(minor) 단위. 7개 패키지 버전 통일 bump → 커밋 `d73d67b` → 태그 `v2.2.0`·`tcp/v2.2.0`·`rudp/v2.2.0` push → Actions 4건(verify+publish×3·CI) 전부 성공. [[../00-AI/CONTEXT|CONTEXT]]·[[../03-Reference/Packages|Packages]] 버전 표기 갱신

## 2026-09-09 (사이클 5 — RUDP 무결성)

- **RUDP 패킷 무결성 검사(CRC32c) 옵션 추가** — `RudpTransportOptions.Crc32cEnabled`(기본 `false`, 양단 같은 설정 필요·와이어 비호환): 송신마다 체크섬(4바이트) 부여, 수신은 **체크섬 위반 패킷을 프로토콜 처리 전 폐기** — IPv4 UDP 체크섬이 0일 수 있어 손상 패킷이 앱까지 스며드는 것을 전송 가장자리에서 차단(위조 접속 요청은 슬롯 예약 전 폐기). 검출 전용(키 없는 CRC — 능동 공격자 재계산 가능), 기밀성·인증 없음. 테스트 2건 추가(118→120): CRC 켠 양단 왕복, 체크섬 없는 위조 접속 요청의 슬롯 예약 차단
- [[../04-Guides/Security|Security]] RUDP 행 분리(✅ 무결성 옵션 / ❌ 기밀성 미제공), [[../03-Reference/Configuration|Configuration]]·[[../03-Reference/Public-API|Public-API]] 옵션 동기화, [[../05-Decisions/0008-tcp-tls-sslstream|ADR 0008]] 결정 6 보강(암호화 거부 유지·무결성 추가)

## 2026-09-09 (릴리스 2.1.0)

- **패키지 2.1.0 배포** — TCP TLS 옵션 기능(minor) 단위. 7개 패키지 버전 통일 bump → 커밋 `3c841c1` → 태그 `v2.1.0`(Shared)·`tcp/v2.1.0`(TCP 3종)·`rudp/v2.1.0`(RUDP 3종) push → Actions 4건(verify+publish×3·CI) 전부 성공. [[../00-AI/CONTEXT|CONTEXT]]·[[../03-Reference/Packages|Packages]] 버전 표기 갱신

## 2026-09-09 (사이클 4 — TCP TLS)

- **TCP 전송 TLS(SslStream) 옵션 추가** — [[../05-Decisions/0008-tcp-tls-sslstream|ADR 0008]]: `TcpTlsOptions`(`ServerCertificate`·`TargetHost`·`RemoteCertificateValidation`·`HandshakeTimeout` 15초 기본), `TcpTransportOptions.Tls`, `StreamByteChannel` 확립 스트림 생성자. 서버는 수락 연결마다 연결별 태스크로 핸드셰이크 선행(상한 슬롯 예약→성공 시 채널 Dispose·실패 시 태스크가 회수, 정확히 1회), 실패·상한 초과는 조용히 폐기 후 수락 계속. 클라이언트는 핸드셰이크 실패 시 연결 실패(`false`) 확정. TLS 1.3 노트(클라이언트 검증 실패 후에도 서버 `Accepted` 가능 — 채널 소유 계약 재확인)·테스트 인증서 플랫폼 주의(Windows ephemeral 키 불가→PFX 재수입, Linux serverAuth EKU 필요) 문서화. 테스트 8건 추가(110→118)
- [[../04-Guides/Security|Security]] ❌유일 항목(평문 전송) 해소 — TCP ✅옵션 전환, RUDP 평문 고지(XorEncryptLayer는 난독화일 뿐 미제공 유지). [[../03-Reference/Configuration|Configuration]] `TcpTlsOptions` 항·[[../03-Reference/Public-API|Public-API]] 옵션 블록·[[../02-Architecture/Components|Components]] TCP 행 동기화

## 2026-09-08 (사이클 3 — TCP_IOCP 착수 보류)

- **로드맵 5단계 TCP_IOCP 보류 결정 기록** (2026-09-08 사용자 결정, 코드 불변경) — 기존 TCP 스택도 .NET 비동기 소켓(IOCP 기반) 위에서 동작해 순수 이점이 불명확하므로 실측 니즈·벤치마크 근거 확보 전까지 착수 보류. [[../02-Architecture/Implementation-Roadmap|Implementation-Roadmap]] 5단계 항목·현재 상태 줄과 [[../00-AI/CONTEXT|CONTEXT]] 요약 서술 갱신

## 2026-09-08 (사이클 2 — 테스트 인프라 품질)

- **감사 원장 잔여 테스트 인프라 3건 해소(제품 코드 무변경, 110건 동일 통과)**
  - `FakeByteChannel` **EOF 래치** — `Complete()`가 EOF를 걸고 이후 `Feed`는 폐기, 드레인된 EOF는 `ReadAsync`가 즉시 0 재전달(실제 스트림 반복 EOF와 일치). 기존 테스트는 모두 Feed-then-Complete 순서라 무영향 확인
  - 「끊김 부재」 증명의 **결정적 강건화** — 4개 테스트의 `Task.Delay(50)+Assert.Null`을 제거: 격리 결정은 fault 관측 전 동기 확정, 후속 송신 완료 자체가 파이프라인 생존 증명(정지 시 fault), 잠자는 수신 루프 외 비동기 끊김원 없음을 근거로 즉시 단언
  - `Connect_ToClosedPort_ReturnsFalse` **경쟁 완화** — placeholder 포트 선점 시(이론상) 새 포트로 최대 5회 재시도해 false 판정을 항상 검증된 빈 포트에 대해서만 내리고, Dispose 직후 connect로 창 최소화

## 2026-09-08

- **감사 원장 잔여 문서-코드 불일치 정리** — [[../02-Architecture/Components|Components]]가 존재하지 않는 `IConnector`/`IListener` 인터페이스를 계약 타입으로 나열한 것을 실제 공개 API(스택별 구체 `TcpConnector`·`TcpListener`·`RudpConnector`·`RudpListener`)로 수정하고 TCP_IOCP 절에 「후속 — 미구현」 표기. ADR [[0001-transport-channel-abstraction|0001]] Decision 3·[[0002-tcp-backend-selection|0002]] Decision 5에 3분할 출하(TCP 2.0.0, RUDP)에 따른 **amended 각주** 추가(근거 [[0007-rudp-three-way-split-and-polling|ADR 0007]]), [[0003-connection-lifecycle-options|ADR 0003]] `DisconnectReason` 목록에 `Timeout`·`FlowControl` 보강
- **`DisconnectedEventArgs.Exception` XML 문서 사실 보정** — TCP 바이트 채널 경로는 `Timeout`(`TimeoutException`)·`FlowControl`(`InvalidOperationException`)도 예외를 실으나 RUDP 전송 끊김 통지는 `null`임을 명시 (동작 변경 없음, `MessagePipeline`·`RudpSession` 코드 확인) → [[../03-Reference/Public-API|Public-API]]·[[../01-Overview/Feature-Spec|Feature-Spec]](F2-3) 동기화
- **테스트 수 통일** — Roadmap 107 → **110**(실측), Feature-Spec 구현 상태 71 → 110, F3 범위 F3-1~F3-10으로 갱신 → [[../02-Architecture/Data-Flow|Data-Flow]] 상태 다이어그램·종료 표에 `Timeout`·`FlowControl` 반영, [[../00-AI/GLOSSARY|GLOSSARY]] `DisconnectReason` 행 보강
- **v2.0.1 패치 릴리스** — v2.0.0 이후 적체된 내부 수정(tcp listener CTS release 6e7d914, accept-loop trace e09613d, rudp poll trace throttle c6641a8, sandbox fix 146b23d, CI release 게이트 강화 58819a4)·이번 문서 정리를 반영. 사용법 변화 없음. `Source/*` csproj `<Version>` 2.0.1 통일, 태그 `v2.0.1`·`tcp/v2.0.1`·`rudp/v2.0.1`로 Actions 검증·배포 → NuGet 7종 2.0.1 확인 → [[../00-AI/CONTEXT|CONTEXT]]·[[../03-Reference/Packages|Packages]] 버전 표기 갱신

## 2026-09-05 (후반 31)

- **배포 게이트에 샌드박스 셀프테스트 추가** — `nuget-publish.yml`의 `verify` 잡(실제 **배포를 차단**하는 게이트)이 개발 CI(12차 신설·13차 확장)보다 느슨했다 — 빌드+테스트만 돌리고 두 샘플의 왕복 스모크는 빠져 있었다. `ci.yml`의 셀프테스트 단계와 동일한 명령(양 스택 exit 0 요구)을 `verify`에도 추가 — 출시 게이트가 개발 게이트 이상으로 엄격해짐

## 2026-09-05 (후반 30)

- **`TcpListener` CTS 수명 주기 정리** — `Stop()`이 `_cts`를 Cancel만 하고 **dispose·해제하지 않아**, 중지 후 리스너가 취소된 CTS를 계속 보유했다(재시작 시 이전 CTS는 새 객체로 교체되지만, 최종 중지 후엔 보유가 남음). Cancel이 토큰 상태를 고정하므로 수락 루프의 모든 탈출 경로가 취소 토큰으로 끝나고 — 취소 후 새 등록 경로가 없어 — dispose+null은 모든 인터리빙에서 안전하다. 17차의 재시작 핀 테스트가 수명 주기를 보호(재시작 경로 10/10·스위트 110/110·빌드 0/0 확인)

## 2026-09-05 (후반 27)

- **`KeepAliveApplicator` 직접 커버리지 신설 (마지막 무테스트 소스 단위)** — 소스 전체에서 직접 테스트가 없던 유일한 단위였다. 계약 3건 고정: ①`null`·`Enabled=false`는 소켓을 건드리지 않음, ②`Enabled=true`+값 지정은 keep-alive 플래그를 세우고 예외 없음, ③값 0(기본)은 '켜기만' — 플랫폼별 세부 값(IOCTL·raw option)은 CI 영향 없이 계약만 검증(크로스 플랫폼 안전). **테스트 107 → 110건 통과**

## 2026-09-05 (후반 26)

- **Public-API.md 마지막 드리프트 2건 정리** — ①`DisconnectReason` 목록에 `FlowControl`(10차 추가) 누락 → `{ Local, Remote, Error, Timeout, FlowControl }` + 예외 보존 표기도 갱신, ②백프레셔 절의 「메시지 채널 수신은 무제한 누적 가능」 한계 문구(3차 이전 기준, MessageQueueOptions·F3-3·Configuration에서는 이미 수정됐지만 Public-API만 남아 있던 마지막 잔재) → 슬롯 대기 포함 상한 + `FlowControl` 실패 폐쇄 계약으로 교체. 이로써 **vault 전체에서 3차 이전의 구(舊) 한계 문구가 소멸**

## 2026-09-05 (후반 25)

- **RUDP 폴링 루프 예외 로그 플러드 방지(스로틀)** — 1ms 재시도 루프가 예외마다 Trace를 남겨, 지속 폴링 실패 시 **초당 ~1000줄** 로그를 쏟는 구조였다(23차의 TCP 수락 루프 진단 추가와 대칭 — 쪽은 50ms 백오프가 있어 20줄/초 상한, 이쪽은 무방비). `_lastPollErrorTick` + `Interlocked`로 **초당 1회** 기록으로 제한(동일 오류 플러드 방지, 격리·계속 동작 불변). netstandard2.1 호환(`DateTime.UtcNow.Ticks` — `Environment.TickCount64`는 미존재). **xUnit2013 경고 1건 정리** — `LateDispose` 테스트의 `Assert.Equal(1, accepted.Count)` → `Assert.Single`

## 2026-09-05 (후반 24)

- **Chat.RUDP 참조 서버 세션 목록 메모리 누수 수정** — `RunServerAsync`의 `sessions` 리스트가 접속마다 `Add`만 하고 끊김 시 제거하지 않아, 장기 구동 서버가 **종료된 세션(+채널·호스트 그래프)을 무제한 보유**했다(샘플을 복사한 앱이 같은 누수를 배우는 결함). `Disconnected` 구독에서 `sessions.Remove(session)` 추가 — 리스트는 살아있는 세션 추적용으로만 유지. 빌드·셀프테스트 exit 0·스위트 107/107 확인

## 2026-09-05 (후반 23)

- **TCP 수락 루프 예외 진단 추가** — 비취소 수락 예외가 50ms 재시도와 함께 **조용히** 삼켜져, 수락이 지속 실패하면 죽은 리스너가 로그 없이 방치되는 상태였다(RUDP 폴링 루프는 예외를 기록하는데 TCP 수락 루프만 침묵). `Trace.TraceError`로 진단 추가 — RUDP 폴링 루프와 동일한 관례, 동작 변경 없음(기존 취소·재시도 경로 유지)

## 2026-09-05 (후반 21)

- **Implementation-Roadmap 테스트 수 동기화** — 「현재 상황」 줄이 **71**에서 멈춰 있었다(16차 이전 기준에서 갱신 누락, 실제 107). 단계 목록(1~4 ✅·5 TCP_IOCP)은 정확했고 행의 수치만 스위트 규모와 모순 — 폐기된 구성 내역(「Shared 66 + RUDP loopback 5」)은 제거하고 현행 수로 갱신. 이로써 vault 전체에서 코드와 모순되는 수치·주장이 남지 않았다

## 2026-09-05 (후반 20)

- **옵션 검증 계약 회귀 테스트 17건 신설** (`OptionsValidationTests.cs`) — 공개 설정 표면(`TcpTransportOptions`·`RudpTransportOptions`·`MessageQueueOptions`)의 검증 가드(≤0·빈 키·상한 초과 거부)가 단 한 건도 직접 검증돼 있지 않았다. 이론 10종으로 전 가드 고정 — 전부 통과(누락된 검증이 있었다면 실패했을 것). 커버리지 스윕도 함께 완료: `Session.md`·`Channel.md`·`Overview.md`·`Code-Structure.md`·`GLOSSARY.md` 전부 드리프트 없음 확인. **테스트 90 → 107건 통과**

## 2026-09-05 (후반 19)

- **메시지 채널 송신 오류 → flush 원예외 + `Error` 단절 계약 회귀 테스트** — ADR 0007의 잔존 계약(채널 오류는 직렬화 실패와 달리 항목 격리 대상이 아님)이 미검증이었다. `FakeMessageChannel.FailSend`로 와이어 실패를 주입해 flush가 **원래 예외**로 끝나고, 파이프라인이 `DisconnectReason.Error`로 단절하며 예외 객체가 보존되는지 검증. 단절 호출을 제거하면 테스트가 실패하는 것 확인(판별 검증). **테스트 89 → 90건 통과**

## 2026-09-05 (후반 18)

- **Feature-Spec에 F4-6(연결 시도 상한) 신설** — 6차(RUDP `ConnectTimeout`)·9차(TCP `ConnectTimeout`) 구현이 스펙 계약 문서에 누락돼 있었다(11차의 F3-10과 같은 계열 갭). 양 전송의 기본값·의미론(초과 시 `false`, 취소와 독립)을 스펙 행으로 고정. 마무리 스윕: ADR 0001/0002/0005·Data-Flow.md 전부 드리프트 없음 확인

## 2026-09-05 (후반 17)

- **리스너 재시작 생명주기 회귀 테스트 2건 추가** — `Stop()` 후 `Start()`(재구성용 재시작)가 새 바인딩으로 수락을 재개하는 경로가 양쪽 모두 미검증이었다. ①`TcpListener`: 중지 → 재시작 → 새 포트 접속·수락, ②`RudpListener`: 중지(`_host` 교체) → 재시작 → 새 호스트·바인딩으로 수락 + `ActiveConnectionCount` 갱신 — 두 경로 모두 통과(재시작은 정상 동작, 계약으로 고정). **테스트 87 → 89건 통과**

## 2026-09-05 (후반 16)

- **수신 역직렬화 실패 → Error 단절 계약 회귀 테스트 2건 추가** — 보안 가이드의 「역직렬화 실패는 예외 → 파이프라인이 `Error` 단절로 격리(손상 세션 유지 금지)」가 스위트에 고정돼 있지 않았다. 테스트 더블에 `SelectiveThrowingDeserializer`(지정 본문에서만 역직렬화 예외) 추가, 두 경로 모두 검증 — ①바이트 경로(`ReceiveLoopByteAsync` catch), ②메시지 채널 경로(`OnMessageChannelReceived` catch): `Error` 단절 + 예외 보존 + 실패 프레임은 핸들러에 미도달. 메시지 경로의 단절 호출을 제거하면 해당 테스트만 실패하는 것을 확인(판별 검증). **테스트 85 → 87건 통과**

## 2026-09-05 (후반 15)

- **ADR 설계 기록 드리프트 동기화 (2건)** — ADR은 설계 결정의 사실 기록인데 ①0007의 Negative에 「송신 실패 격리는 직렬화 실패에만 적용」이 남아 5차(MaxFrameLength 양 경로 사전 검사) 이후의 계약과 모순(초대형 송신은 채널 도달 전 항목 격리로 세션 생존 — 채널 예외 경로=MTU 가드에만 세션 단절 잔존), ②0004의 「`InlineDispatch`로 즉시/큐 선택」이 2차의 메시지 채널 큐 강제를 미반영. 두 ADR 모두 후속 수정 표기로 갱신

## 2026-09-05 (후반 14)

- **README 드리프트 동기화 (NuGet 패키지에 실리는 사용자 문서)** — README는 전 패키지에 팩되는 문서인데, ① 패키지 표에 **RUDP 3종 누락**(Shared·TCP 3종만 표시 — 배포 문단의 `rudp/v*` 태그와 모순), ② 저장소 구조의 샌드박스 행이 「수동 검증」으로 남아 13차의 `--selftest` 미반영. RUDP 3종 행(의존 관계 포함)·설치 스니펫 추가, 양 샘플 행을 `--selftest` 표기로 갱신, 설치 코드 블록에 `console` 언어 태그

## 2026-09-05 (후반 13)

- **Chat.TCP `--selftest` 신설 + CI에 샌드박스 스모크 연결** — RUDP 샘플에만 있던 스크립트형 자가 검증(프로세스 내 루프백 서버+클라이언트 왕복, exit 0/1)을 TCP 샘플에도 추가(왕복 3회, 서버 측 수신 검증 — RUDP와 동일 패턴). 12차에 신설한 `.github/workflows/ci.yml`에 **샌드박스 셀프테스트 단계 추가** — `Chat.TCP`·`Chat.RUDP` 순서로 실행, 한쪽이라도 exit≠0이면 CI 실패. 로컬에서 양쪽 셀프테스트 exit 0 확인(전송 스택의 실제 왕복이 CI에 묶임 — 「샘플 실행 검증」이 수동 절차에서 자동 게이트로). 샘플 주석도 `--selftest` 사용법 갱신

## 2026-09-05 (후반 12)

- **CI 워크플로 신설 — 모든 브랜치 push·PR에서 빌드+테스트** — 기존에 검증이 실행되는 곳은 릴리스 태그 push(`nuget-publish.yml`의 `verify` 잡)뿐이라, 일반 push·PR은 **자동 검증 없이** 지나갔다(회귀가 릴리스 시점에만 드러남). `.github/workflows/ci.yml` 신설: push(전 브랜치) + pull_request 트리거, `verify` 잡과 동일한 단계(동일 SHA 핀 액션, dotnet 10.0.x, Release 빌드 + `--no-build` 테스트). 비밀 정보 없음 — secrets 미접촉. 로컬에서 동일 명령으로 Release 빌드·테스트 85건 통과 확인

## 2026-09-05 (후반 11)

- **Feature-Spec(스펙 계약 문서) 드리프트 동기화** — F3-3(백프레셔)·F3-4(핸들러 디스패치)·F3-5(디스패치 모드) 세 행이 실행 코드와 모순된 상태였다(2차 InlineDispatch 강제·3차 흐름 제어·8차 베이스 폴백이 스펙에 미반영). 각 행을 실제 계약으로 갱신 — ①F3-3: 「한계: 무제한 누적」 → 슬롯 대기 포함 상한 + `FlowControl` 실패 폐쇄, ②F3-4: 정확 타입 미등록 시 가장 구체적 베이스 폴백 후에만 skip, ③F3-5: 메시지 채널 경로는 `InlineDispatch` 무시·항상 큐 강제. **F3-10(프레임 길이 상한) 신설** — `MaxFrameLength`의 양 경로 동일 계약(바이트: 프레이머 거부·송신 격리 / 메시지: 송신 사전 격리·수신 역직렬화 전 거부)을 스펙에 명시(4·5차 구현 누락분)

## 2026-09-05 (후반 10)

- **`DisconnectReason.FlowControl` 신설 — 흐름 제어 단절을 일급 원인으로** — 3차 때 만든 수신 백프레셔 단절(선언된 `MaxPendingMessages` 상한 초과)이 `Error` + 예외 메시지 파싱으로만 구분 가능했다. 이제 열거형 멤버로 노출되어 앱이 메시지 파싱 없이 흐름 제어 단절을 감지할 수 있다. 파이프라인의 나머지 오류 경로(송신 루프·수신 역직렬화)는 `Error` 유지. 회귀 테스트 단언을 `FlowControl`로 갱신(콜백이 `Error`로 돌아가면 실패 — 확인). **닥트 드리프트 복구**: 3차 검증 과정의 `git checkout`이 되돌린 `MessageQueueOptions.MaxPendingMessages` 리마크(「무제한 누적」 한계 문구)를 실제 구현(상한 강제 + 흐름 제어 단절)과 일치하도록 복원 — 배포된 코드와 문서가 모순되던 상태 수정. Components의 `DisconnectReason` 표·Configuration의 `MaxPendingMessages` 행 동기화

## 2026-09-05 (후반 9)

- **TCP `ConnectTimeout` 옵션 신설 — 반개방 호스트 연결 실패 상한** — 호스트가 응답하지 않으면 OS SYN 재시도가 수십 초(Windows ≈21초)까지 끌었다(조정 수단 없음, RUDP의 5초 고정보다 더 악화된 UX). `TcpTransportOptions.ConnectTimeout`(ms, 기본 `null`=OS 기본)을 `TcpConnector.ConnectAsync`에 연결 — `Task.WhenAny` 경쟁으로 상한이 먼저 걸리면 `false`를 확정하고 진행 중 연결의 최종 예외는 관찰만 한다(미관찰 방지). 사용자 취소는 기존대로 `OperationCanceledException`. 회귀 테스트 2건 — ①TEST-NET-1(192.0.2.1) 블랙홀: 상한 1000ms 설정 시 2.5초 이내 false 확정(배선 제거 시 OS 기본 수십 초 — 실패 확인), ②상한을 설정해도 빠른 로컬 연결은 영향 없음. **Public-API 문서 동기화**: `TcpTransportOptions` 스니펫에 `MaxConnections`·`ConnectTimeout` 보강, 누락돼 있던 RUDP 옵션 표(`RudpTransportOptions` 5항목, 직전 단계 `ConnectTimeout` 포함) 신설(8차에서 만든 문서 드리프트 수정). **테스트 83 → 85건 통과** → [[../03-Reference/Configuration|Configuration]]·[[../03-Reference/Public-API|Public-API]]

## 2026-09-05 (후반 8)

- **`MessageHandler` 상속 기반 디스패치 폴백** — 정확 타입 미등록 메시지를 조용히 skip하던 동작이 조용한 메시지 유실의 근원이었다(컨버터가 다형 직렬화를 쓰면 파생 타입이 도착하는데 베이스만 등록한 앱은 도착을 못 본다). 이제 정확 타입이 없으면 **등록된 베이스 타입(상속·인터페이스) 중 가장 구체적인 것**으로 분배하고, 맞는 핸들러가 전혀 없을 때만 Trace 후 skip한다(기존 경고 계약 유지). 동률 후보(인터페이스·클래스 교차)는 먼저 발견된 쪽 — 등록 수가 작다고 보고 miss마다 선형 스캔. 회귀 테스트 4건 — 파생→베이스 폴백, 가장 구체적 베이스 우선, 정확 타입이 폴백보다 우선, 상속 관계 없는 타입은 여전히 skip(픽스 없이 폴백 2건 실패 — 확인). **테스트 79 → 83건 통과**

## 2026-09-05 (후반 7)

- **RUDP 채널 등록부 소유자 확인 회수 — peer id 재사용 교차 제거 버그 수정** — LiteNetLib은 peer id를 회수 후 풀에서 재사용한다. 기존 `ReleaseChannel`은 id만으로 `TryRemove`해서, **끊긴 세션의 늦은 Dispose**(앱이 정리를 미룬 경우)가 같은 id를 물려받은 새 세션의 등록부 항목을 잘못 걷어낼 수 있었다 — 새 세션의 슬롯이 조기 반환돼 `MaxConnections` 상한 강제가 무너지고(초과 수락), 채널이 고아화돼 이후 끊김 통지가 끊긴다. `TryGetValue` + `ReferenceEquals`로 현재 소유자가 이 채널일 때만 회수하도록 수정. 회귀 테스트 `LateDispose_AfterPeerIdReuse_DoesNotCorruptNewSession` — A 타임아웃 → id 풀 반환 → B가 같은 id 수락 → A의 늦은 Dispose(서버 쪽 채널) → B가 슬롯을 계속 점유하므로 (MaxConnections=1) C는 거부되어야 한다(픽스 없으면 C 수락 — 실패 확인). 테스트 작성 중 리스너 `DisconnectTimeout`이 B까지 죽이는 타이밍 함정(B 키핑얼라이브)과 슬롯 예약 vs Accepted 통지의 폴링 간격 경쟁도 함께 해소. **테스트 78 → 79건 통과**

## 2026-09-05 (후반 6)

- **RUDP `ConnectTimeout` 옵션 신설 — 침묵 호스트 연결 실패 상한** — 호스트가 응답하지 않으면(패킷 유실·블랙홀) 연결 실패는 LiteNetLib 재전송 소진으로만 결정되는데 기본값이 약 5초(500ms × 10회) 고정이라 조정 수단이 없었다. `RudpTransportOptions.ConnectTimeout`(ms, 기본 `null`=LiteNetLib 기본 유지)을 설정하면 재전송 간격 100ms × 시도 횟수 상한으로 환산해 그 이내에 연결 실패를 확정한다(`RudpNetHost` ctor). 회귀 테스트 `ConnectTimeout_SilentHost_FailsFastWithinBound` — **로컬 UDP 블랙홀**(수신 즉시 폐기, 응답 없음) 대상 연결이 상한 400ms 설정 시 2.5초 이내 false로 끝나는지 검증(배선 제거 시 기본 ≈5초로 실패 — 확인). **테스트 77 → 78건 통과** → [[../03-Reference/Configuration|Configuration]]

## 2026-09-05 (후반 5)

- **메시지 채널(RUDP) 송신에도 `MaxFrameLength` 사전 검사 — 송신 실패 항목 격리 계약 완성** — 직전 단계(수신 거부)와 대칭: 수신 측이 동일 상한으로 세션을 끊으므로 초과 메시지를 와이어에 내보내면 상대방 세션을 죽이는 결과가 됐다(로컬 과실이 원격 단절로). `SendLoopMessageAsync`가 직렬화 직후 상한 검사를 추가해 초과 항목은 flush `ArgumentException`으로 격리하고 세션은 유지한다 — 바이트 경로의 기존 계약(「송신 격리·수신 거부」)이 양 경로에서 동일하게 성립. 회귀 테스트 `OversizeSend_OnMessageChannel_Isolated_SessionStaysConnected` — 상한 256에 1KB 송신 → flush 예외 + 세션 생존 + 서버 미수신 + 이후 정상 왕복 검증(픽스 없으면 예외 없이 나가 서버 단절 — 실패 확인). **테스트 76 → 77건 통과** → [[../03-Reference/Configuration|Configuration]]

## 2026-09-05 (후반 4)

- **메시지 단위 채널(RUDP) 수신에도 `MaxFrameLength` 강제 — 수신 메모리 증폭 방어 완성** — 기존엔 상한이 바이트 경로(TCP 프레이머)에만 적용됐고, RUDP는 LiteNetLib 재조립이 자체 상한을 갖지 않아(MaxFragmentsCount 65535 × MTU ≒ **90MB**) 사실상 무제한 재조립·역직렬화가 가능했다(보안 가이드의 「수신 메모리 증폭 방어」가 RUDP에선 성립하지 않음). `MessagePipeline.OnMessageChannelReceived`가 역직렬화 전 상한 검사를 추가해 초과 payload를 `InvalidDataException` → `Error` 단절로 실패 폐쇄한다. 재조립 자체는 LiteNetLib 내부 풀에서 순간적으로 일어나므로 전달 지점에서의 상한으로 충분하다. 회귀 테스트 `OversizeMessage_OnMessageChannel_DisconnectsFailClosed` — 상한 256 설정에 1KB payload 분할 전송 → 단절 + 핸들러 미도달 검증(픽스 없이는 단절 없음 — 10초 타임아웃). **테스트 75 → 76건 통과** → [[../03-Reference/Configuration|Configuration]]·[[../04-Guides/Security|Security]]

## 2026-09-05 (후반 3)

- **메시지 단위 채널(RUDP) 수신 백프레셔 공백 해소 — 흐름 제어 단절** — `MaxPendingMessages` 상한을 **슬롯 대기(메시지 보유)까지 포함**해 강제한다(`MessagePipeline.EnqueueForDispatchAsync`의 `_pendingReceives` 카운터). 기존엔 핸들러가 밀리면 대기자가 상한을 넘어 **무제한 누적**(문서화된 한계)되어 느린 핸들러 + 빠른 peer 조합이 메모리 압박 경로였다. UDP는 상대방을 늦출 수 없으므로 초과 시 `DisconnectReason.Error`(메시지에 「흐름 제어」 기재)로 실패 폐쇄한다. 바이트 채널(TCP) 경로는 수신 루프의 순차 대기(동시 대기 ≤ 1)라 기존 백프레셔(추가 읽기 중단)가 그대로 유지된다. 이전 단계(InlineDispatch 강제 무시)와 합쳐져 수신 누적이 선언된 상한 안에 완전히 묶인다. 회귀 테스트 `ReceiveOverflow_OnMessageChannel_DisconnectsFailClosed` — 원시 채널 200건 폭주 + 메시지당 100ms 핸들러로 상한 8을 초과시켜 단절을 검증(픽스 없이는 단절 없음 — 10초 타임아웃). **테스트 74 → 75건 통과** → [[../03-Reference/Configuration|Configuration]]

## 2026-09-05 (후반 2)

- **메시지 단위 채널(RUDP) 경로에서 `InlineDispatch` 강제 무시** — `MessageQueueOptions.InlineDispatch=true`를 요청해도 `IMessageChannel` 경로는 항상 큐 디스패치를 강제한다(`MessagePipeline.Start`의 디스패치 루프 기동 조건도 함께 변경). 수신 콜백이 **세션 간 공유 폴링 스레드**에서 실행되므로, 핸들러를 그 자리에서 돌리면 느린 핸들러 하나가 다른 세션의 수신·수락·`MaxConnections` 상한 강제까지 막는 구조적 취약점이었다(호스트의 설계 계약 「앱 핸들러는 폴링 스레드에서 실행되지 않는다」를 공개 옵션으로 우회 가능). 바이트 채널(TCP) 경로는 기존 인라인 동작 유지. 회귀 테스트 `InlineDispatchOnRUDP_ForcesQueuedDispatch_OtherSessionsUnstalled` — 세션 A 핸들러 3초 점유 중 세션 B 왕복이 1.5초 안에 완료되는지 검증(픽스 없이는 실패 확인). **테스트 73 → 74건 통과** → [[../03-Reference/Configuration|Configuration]]

## 2026-09-05 (후반)

- **RUDP `MaxConnections` 고갈 공격 회귀 테스트 2건 추가** (`Test/Communication.Tests/RudpLoopbackTests.cs`) — ① `HostileStalledHandshake_ReturnsSlotAfterTimeout`: LiteNetLib 2.1.4 **와이어 형식을 직접 구성한 접속 요청 패킷**(프로토콜 ID 13, ConnectRequest=6, IPv4 SocketAddress + 키 문자열)으로 검증 키 수락 후 **침묵하는 공격자**가 슬롯을 잡아도 상한 초과 거부가 유지되고 `DisconnectTimeout` 후 슬롯이 반환되며 정상 클라이언트가 재수락되는지 4단계로 검증. ② `WrongKeyFlood_LeavesNoSlotResidue`: 틀린 키 접속 폭주(전파 거절)가 `ActiveConnectionCount`에 파편을 남기지 않고 이후 올바른 키 수락이 가능한지 검증. **테스트 71 → 73건 통과** → [[../04-Guides/Security|Security]]

## 2026-09-05

- **로드맵 4단계 RUDP 구현 완료** — `Communication.Network.RUDP.Shared`(RudpSession·RudpMessageChannel·RudpSendOptions/RudpDeliveryMethod·RudpTransportOptions·내부 RudpNetHost)·`.Server`(RudpListener)·`.Client`(RudpConnector) 신설. 네임스페이스는 셋 다 `Communication.Network.RUDP`, Server·Client는 RUDP.Shared의 `InternalsVisibleTo`로 내부 `RudpNetHost` 공유. **LiteNetLib 2.1.4** 고정, `PackageReference`는 RUDP.Shared에만 — LiteNetLib 타입은 `RudpNetHost`·`RudpMessageChannel` 두 파일에만 등장하고 공개 API에는 노출되지 않는다. 버전 1.0.0, **NuGet 배포 트리거는 이번 범위 밖** → [[../02-Architecture/Code-Structure|Code-Structure]]·[[../03-Reference/Packages|Packages]]·[[../00-AI/CONTEXT|CONTEXT]]
- ADR [[0007-rudp-three-way-split-and-polling]] 신규 — RUDP 3분할, **호스트당 전용 폴링 스레드 1개**(접속 수와 무관한 스레드 수 + 세션별 디스패치 큐로 멀티클라이언트 병목 차단), `RudpDeliveryMethod` 5값(LiteNetLib `DeliveryMethod`와 같은 이름·값) + `RudpSendOptions` 불변·공용 인스턴스 5개, 분할 불가 방식 MTU 초과 `ArgumentException`, 수락 전 슬롯 예약 `MaxConnections`, 클라이언트 채널의 호스트 소유, `NetManager.Stop(true)` graceful 정지, `AutoRecycle=false` → 수신마다 `Recycle()`. 대안 기각: `UnsyncedEvents=true`·peer당 스레드·1 패키지·`DeliveryMethod` 직접 노출
- **메시지 채널 경로 끊김 관측 해결** — `IMessageChannel`에는 수신 루프가 없어 원격 끊김을 스스로 감지하지 못한다. `RudpMessageChannel`의 internal `TransportDisconnected`를 `RudpSession`이 구독해 `Session.MarkDisconnected`로 이어 붙여 **`Communication.Shared` 무수정**으로 `Disconnected(Remote)` 계약을 지킴. LiteNetLib → Shared `DisconnectReason` 매핑(Timeout→Timeout, RemoteConnectionClose→Remote, DisconnectPeerCalled→Local, 나머지→Error) → [[../03-Reference/Public-API|Public-API]]·[[../02-Architecture/Data-Flow|Data-Flow]]·[[../02-Architecture/Channel|Channel]]
- **알려진 한계 기록**: 분할 불가 방식의 MTU 초과 `ArgumentException`은 `MessagePipeline`이 채널 오류로 취급해 해당 항목 flush 예외 완료 + **세션 `Disconnected(Error)`**로 끊는다(예외는 `DisconnectedEventArgs.Exception` 보존). 「송신 실패 항목 격리」는 직렬화 실패에만 적용 — 항목 격리로 내리려면 Shared 수정이 필요해 범위 밖으로 둠 → [[../05-Decisions/0007-rudp-three-way-split-and-polling|ADR 0007]]·[[../03-Reference/Public-API|Public-API]]
- **RUDP 테스트 5건 추가** (`Test/Communication.Tests/RudpLoopbackTests.cs`) — 양방향 왕복·끊김 원인(Local/Remote), 리스너 1대에 동시 클라이언트 4개 + 접속 수 회수, 전송 방식 5종 메시지별 왕복, 분할 불가 방식 3종 MTU 초과 `ArgumentException` + `ReliableOrdered` 8KB 분할·재조립, `MaxConnections` 초과 거부·슬롯 회수 후 재수락. **테스트 66 → 71건 통과**
- **`Sandbox/Chat.RUDP` 신설** — Chat.TCP와 동일한 server/client 채팅 샘플에 `--selftest` 모드 추가(프로세스 내 서버+클라이언트로 전송 방식 5종 1회씩 왕복 후 exit 0). 대화형 모드에서 `'!'` 접두 줄은 Unreliable로 전송해 메시지별 옵션을 수동 검증할 수 있다 → [[../02-Architecture/Implementation-Roadmap|Implementation-Roadmap]]·[[../04-Guides/Getting-Started|Getting-Started]]
- **`RudpTransportOptions` 신규** — `MaxConnections`(기본 무제한)·`DisconnectTimeout`(기본 5000ms, UDP half-open 감지의 유일한 신호)·`ConnectionKey`(기본 `"DS_Communication.RUDP"`)·`IPv6`(기본 false) 네 항목만 노출. poll 간격·`UnsyncedEvents`는 의도적으로 비노출 → [[../03-Reference/Configuration|Configuration]]
- **「스택당 1 패키지·3분할 금지」 규칙 폐기** — TCP(2.0.0)에 이어 RUDP도 3분할. 남은 스택(TCP_IOCP·IPC)만 1 패키지 → [[../00-AI/CONVENTIONS|CONVENTIONS]]·[[../03-Reference/Packages|Packages]]·[[../02-Architecture/Overview|Overview]]
- 기존 노트 동기화 — [[../01-Overview/Feature-Spec|Feature-Spec]](F1-4·F1-5·F4-2~F4-5 구현, F4-5 MTU 가드 신규, F5-2 패키지 구성, 구현 상태 2026-09-05), [[../02-Architecture/Components|Components]](`Network.RUDP` 실제 타입 표 + 내부 `RudpNetHost`), [[../01-Overview/Home|Home]](테스트 53 → 71, RUDP 완료), `DisconnectReason` 표에 누락됐던 `Timeout` 보강(Components·Data-Flow), vault 내 모호한 `[[WikiLink]]`(Legacy 동명 파일과 충돌) 12곳을 상대 경로 링크로 수정
- **RUDP 3종 NuGet 2.0.0 배포** — `nuget-publish.yml`에 `rudp/v*` 태그 잡(`publish-rudp`) 추가: `rudp/v2.0.0` → RUDP 3종 팩·푸시. `publish-shared`의 실행 조건을 `${{ !contains(github.ref_name, '/') }}`로 단순화해 `tcp/`·`rudp/` 태그에서 Shared 재배포 시도를 원천 차단(기존엔 `--skip-duplicate`로 회피). 액션 버전 주석(`# v5.4.0` 등)을 80자 린트 때문에 `uses:` 위 줄로 이동, RUDP 3종 csproj `Version` 1.0.0 → **2.0.0**(Shared·TCP 2.0.0 통합 릴리스 정렬) → [[../03-Reference/Packages|Packages]]·`README.md`

## 2026-09-04

- **TCP 3분할 + NuGet 2.0.0 배포** — `Communication.Network.TCP` 단일 프로젝트를 `Communication.Network.TCP.Shared`(TcpSession·StreamByteChannel·TcpTransportOptions)·`.Server`(TcpListener)·`.Client`(TcpConnector)로 분할, 네임스페이스는 `Communication.Network.TCP` 유지. Server·Client는 TCP.Shared의 `InternalsVisibleTo`로 내부 API 공유. `Communication.sln`·`Test`·`Sandbox/Chat.TCP` 참조 이전, 기존 프로젝트 삭제. 「스택당 1 패키지」 규칙은 TCP에 한해 폐기 → [[../03-Reference/Packages|Packages]]·[[../02-Architecture/Code-Structure|Code-Structure]]·[[../00-AI/CONTEXT|CONTEXT]]
- **GitHub Actions TCP 배포 트리거** — `nuget-publish.yml`에 `tcp/v*` 태그 잡 추가: `tcp/v2.0.0` → TCP 3종 팩·푸시, 기존 `v*` → Communication.Shared 경로 유지
- **CONTEXT 테스트 수 동기화** — 「테스트 53 통과」를 실제 스위트 규모인 「테스트 66 통과」로 갱신 (2026-09-01 프레임 상한 회귀 6건 추가 이후 미반영분)

## 2026-09-01

- **[[../04-Guides/Security|Security & Production Checklist]] 노트 신규** — 컨버터 안전 제약(금지 직렬화기·다형 타입 `$type` 위험·고정 타입 역직렬화 권장 패턴)과 프로덕션 투입 체크리스트(암호화·인증 미제공, 타임아웃·상한·연결 수 하드닝 현황, 앱 책임 목록). [[../01-Overview/Home|Home]]·[[../00-AI/CONTEXT|CONTEXT]] 읽기 맵에 연결
- **프레임 길이 상한 옵션화** — 고정 상수 64MB를 `MessageQueueOptions.MaxFrameLength`로 이동하고 기본값 **4MB**로 하향(메모리 증폭 표면 축소). 64MB는 `LengthPrefixFramer.MaxFrameLength` 절대 상한으로 잔류(초과 설정은 거부); 수신 초과 프레임은 `Error` 단절, 송신 초과 항목은 격리. 기본 상한 적용·커스텀 상한 거부(수신 단절·송신 격리)·경계값 회귀 테스트 6건 추가(테스트 66건 통과) → [[../03-Reference/Configuration|Configuration]]·[[../02-Architecture/Pipeline|Pipeline]]
- **`MaxConnections` 수락 상한 추가** — 연결 고갈 공격 방어. `TcpTransportOptions.MaxConnections`(기본 `null` 무제한) 상한 도달 시 수락된 연결을 즉시 닫고 수락 계속(거부 연결은 `Accepted` 통지 없음); 채널 Dispose 시 슬롯 회수(`StreamByteChannel` 내부 Dispose 훅), `TcpListener.ActiveConnectionCount`로 현황 노출. 상한 초과 거부·슬롯 회수 후 재수락 회귀 테스트 추가(테스트 60건 통과) → [[../02-Architecture/Components|Components]]·[[../03-Reference/Configuration|Configuration]]
- **읽기 유휴 타임아웃(`FrameTimeout`) 추가** — 슬로로리스(부분 프레임 끌어안기) 방어. 프레임 첫 바이트 도착 시 마감 시작(기본 30초, `null`/`0` 비활성화), 미완성 시 `TimeoutException` → `DisconnectReason.Timeout`(신규 열거 멤버) 단절; 완전 유휴 연결은 대상 아님(하트비트는 앱 책임). 드립 공급 단절·유휴 무영향·비활성 회귀 테스트 4건 추가(테스트 59건 통과) → [[../03-Reference/Configuration|Configuration]]·[[../03-Reference/Public-API|Public-API]]·[[../02-Architecture/Pipeline|Pipeline]]·[[../01-Overview/Feature-Spec|Feature-Spec]](F3-9)
- `LengthPrefixFrameReader` **메모리 증폭 공격 차단** — 버퍼 성장을 선언된 프레임 길이 기준 사전 할당에서 **실제 누적 데이터 기준**(버퍼 가득 찰 때만 2배 성장)으로 변경. 헤더 4바이트만으로 67MB 선할당 불가; 선언 64MB·부분 도착 시 버퍼 상한 + 성장 경로 정상 재조립 회귀 테스트 2건 추가(테스트 55건 통과) → [[../02-Architecture/Pipeline|Pipeline]](수신)
- `MessagePipeline` Dispose 경쟁 수정 — 송신 성공 경로의 순서를 뒤집어 **Flush 완료가 슬롯 해제보다 먼저**(바이트 코얼리스 배치·메시지 경로 각 1곳). Dispose가 쓰기 완료와 슬롯 해제 사이에 끼어 슬롯이 정리돼도 `SendAndFlushAsync` 호출자가 hang하지 않음; 채널별 훅으로 경쟁 창을 결정적으로 재현하는 회귀 테스트 2건 추가, 테스트 수 표기 53건 통과로 동기화 → [[../02-Architecture/Pipeline|Pipeline]](송신)
- 회귀 커버리지 보강 — `MessageHandler`(`ConcurrentDictionary` 교체 후 테스트 부재)에 미등록 타입 skip·지연 등록·동시 등록+디스패치 무유실 3건, `MessagePipeline` 코얼리스 배치 중간 직렬화 실패 부분 되감기(`RewindTo(frameStart > 0)`) 핀 1건 추가; `MessageQueueOptions` XML 문서 오타(`수진은`→`수신은`) 수정, 테스트 수 표기 51건 통과로 동기화 → [[../00-AI/CONTEXT|CONTEXT]]·[[../01-Overview/Home|Home]]·[[../01-Overview/Feature-Spec|Feature-Spec]](F6)
- `SendAndFlushAsync` 사전 취소 토큰 처리 — 토큰이 이미 취소됐으면 큐잉하지 않고 즉시 취소 완료 Task 반환(메시지 미송신), 회귀 테스트 포함 47건 통과 → [[../03-Reference/Public-API|Public-API]] 런타임 의미 갱신
- `TcpListener.Accepted` 최신 구독 반영 — 수락 루프가 수락마다 최신 구독자를 읽어 `Start` 이후 구독자도 채널을 받음(옛 스냅샷 방식은 구독 전 수락 채널을 폐기), 회귀 테스트 포함 46건 통과 → [[../03-Reference/Public-API|Public-API]] 노트 추가
- `TcpTransportOptions.NoDelay` 추가(기본 `true`) — `TcpConnector`·`TcpListener`가 연결·수락 소켓에 적용; 라이브러리 coalesce와 중복되는 Nagle 지연 제거, 회귀 테스트 포함 45건 통과 → [[../03-Reference/Configuration|Configuration]](NoDelay 섹션)·[[../03-Reference/Public-API|Public-API]] 동기화
- 메시지 채널 수신 백프레셔 한계 문서화 — `IMessageChannel` 경로는 콜백 차단 방지를 위해 슬롯 대기를 비동기로 넘기므로 핸들러가 밀리면 대기자가 상한 넘어 무제한 누적 가능(바이트 채널은 상한 유지); 동작 변경 없음 → `MessageQueueOptions` XML 문서·[[../03-Reference/Public-API|Public-API]]·[[../01-Overview/Feature-Spec|Feature-Spec]](F3-3) 기록
- 세션 미부착 파이프라인 송신의 동기 throw 제거 — 끊김과 동일하게 **예외 완료 Task** 반환 (메시지는 구분), `SessionTests` 회귀 테스트 추가 → [[../03-Reference/Public-API|Public-API]] 런타임 의미 갱신
- `MessageHandler` 등록 테이블을 `ConcurrentDictionary`로 교체 — 세션 시작 후 지연 등록 시 디스패치 스레드와의 읽기/쓰기 경쟁 제거 → [[../02-Architecture/Handler|Handler]] 동기화
- 송신 직렬화 실패 **항목 격리**: 실패한 메시지의 `flush`만 예외 완료하고 송신 루프는 계속 — 세션 끊김(`Disconnected(Error)`)으로 격상하지 않음(수신 핸들러 예외 격리와 대칭). 바이트 배치 경로는 부분 프레임을 되감아 폐기, 격리된 항목의 백프레셔 슬롯은 반환 → [[../02-Architecture/Pipeline|Pipeline]]·[[../03-Reference/Public-API|Public-API]] 동기화, 회귀 테스트 포함 43건 통과

## 2026-08-31

- [[Feature-Spec]] 신규 — 레거시에서 이어받을 기능 명세: F1 연결·수락, F2 세션 수명·송신, F3 메시지 파이프라인, F4 전송별 기능, F5 플랫폼·패키지, F6 검증, 이어받지 않음(레거시와 차이)
- [[../00-AI/CONTEXT|CONTEXT]] 관련 노트 · [[../01-Overview/Home|Home]] 읽기 맵에 연결
- 런타임 계약 확정: 끊김·Dispose 후 송신은 **예외로 완료된 Task**, 백프레셔 상한 시 **비동기 대기**, `InlineDispatch` 기본 `false`, 핸들러 `Action` 예외는 **Trace 후 수신 루프 계속** → [[../01-Overview/Feature-Spec|Feature-Spec]]·[[../03-Reference/Public-API|Public-API]]·[[../03-Reference/Configuration|Configuration]] 동기화; [[../05-Decisions/0004-send-options-and-handler-api|ADR 0004]] `SendOptions` 마커 클래스 확정
- 로드맵 1~3단계 구현 완료: `Communication.Shared` 전체 + `Communication.Network.TCP` + `Test/Communication.Tests` (xUnit 23건) + `Sandbox/Chat.TCP` 실행 검증; [[../02-Architecture/Code-Structure|Code-Structure]]·[[../03-Reference/Packages|Packages]]·[[../04-Guides/Getting-Started|Getting-Started]]·[[../01-Overview/Home|Home]]·[[../00-AI/CONTEXT|CONTEXT]] 실제 구현과 동기화, [[../01-Overview/Feature-Spec|Feature-Spec]] 구현 상태 표 추가, keep-alive 플랫폼 적용 방식(Windows IOControl / Unix 원시 옵션) 문서화
- 리뷰 수정 동기화: 수신 경로를 `LengthPrefixFrameReader` **단일 누적 버퍼 + 제로카피 슬라이스**로 재작성, 송신 프레임 검증(빈 페이로드 거부·상한)·끊김 시 파이프라인 정지·`Disconnected` 구독자 격리 문서화 → [[../02-Architecture/Pipeline|Pipeline]]·[[../02-Architecture/Session|Session]]·[[../03-Reference/Configuration|Configuration]](`CoalesceLimitBytes` 추가)·[[../01-Overview/Feature-Spec|Feature-Spec]](F3-8 재서술, 테스트 41건) 갱신

## 2026-07-11 (후반)

- ADR [[0003-connection-lifecycle-options]]: **재접속·하트비트 앱 책임**, `DisconnectReason`, TCP **`SocketKeepAliveOptions`**
- 라이브러리에서 `ReconnectOptions`·재접속 이벤트·Channel 재바인딩 제거
- [[../04-Guides/Getting-Started|Getting-Started]] § 앱 재접속·keep-alive 예시; [[../03-Reference/Configuration|Configuration]]·[[../03-Reference/Public-API|Public-API]]·Components·Overview·Roadmap·Packages 동기화

## 2026-07-11

- ADR [[0006-session-ownership-and-converter]]: 앱이 Session 생성, 끊김은 Session만, Converter `IBufferWriter`/`Span`
- [[../03-Reference/Public-API|Public-API]]·[[../04-Guides/Getting-Started|Getting-Started]]·Handler/Session/Pipeline 동기화
- [[../04-Guides/Getting-Started|Getting-Started]] 사용 예시; ADR 0003–0005; [[../02-Architecture/Implementation-Roadmap|Implementation-Roadmap]]; 핵심 개념·Packages
