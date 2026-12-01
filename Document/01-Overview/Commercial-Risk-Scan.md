---
project: DS_Communication
type: overview
status: stable
tags: [review, risk, production, security, performance]
updated: 2026-11-30
---

# Commercial Risk Scan — 상용 유니티 서버 엔진 투입 시 문제점 스캔 (2026-09-13)

> 질문: "이 프로젝트를 실제 상용 유니티 서버 네트워크 엔진 라이브러리로 사용했을 때 보안·속도 등에서 생길 수 있는 문제는?"
> 방법: `Source/` 전 파일(8패키지, ~4.3k줄) 재열독 — [[Production-Readiness-Review|2026-09-09 투입 검토]] 이후 코드 기준으로 위협을 다시 분류. 문서 주장이 아닌 코드에서 직접 확인한 것만 기재.

## 독립 재검증 (2026-09-13, 별도 세션)

위 R1–R13을 같은 코드 기준으로 재대조 — **전 항목 코드에서 재확인됨**, 주장과 코드 불일치 0건. 추가 확인: Release 빌드 오류 0, 테스트 **154/154 통과**(net10.0, 26초). R2는 `RudpDtlsHandshake.RudpDtlsAuthentication`에서 옵트인 거부·유효기간 강제 코드로 폐쇄 확인, R7은 `RudpNetHost`가 `MaxFragmentsCount`를 튜닝하지 않음(≈90MB 유지) + `RudpTlsChannel.MaxMessageLength` 64MB로 확인.

## 결론 요약

코어(프레이밍·세션 수명·송신 격리·수용 강건성)는 견고하나, **기본값 그대로 공개망에 내놓으면 안 되는 항목**과 **확장 시 병목이 예측 가능한 항목**이 있다. 아래 표 기준으로 상용 배포 체크리스트로 쓴다.

| # | 분류 | 심각도 | 한 줄 | 코드 근거 |
| --- | --- | --- | --- | --- |
| R1 | 보안 | 높음 | TCP 침묵 연결이 슬롯을 **영구 점유** (기본값 배포 시) | `FrameTimeout`은 부분 프레임 도착 후에만 개시(`LengthPrefixFrameReader.ReadFrameAsync`의 `_end-_offset>0` 조건), `KeepAlive` 기본 null, idle 타임아웃 부재 [해결] |
| R2 | 보안 | 높음 → **[해결]** 2.7.0 | RUDP TLS `TargetHost` 검증은 **이름만 비교** — 체인·유효기간 미검사 → 자체서명 인증서로 MITM 가능. **→ 2.7.0: 옵트인제+만료검사로 폐쇄(핀닝 권장은 유지)** | `RudpDtlsHandshake.MatchesHost` (SAN/CN 일치 검사만 존재) |
| R3 | 보안 | 높음 | RUDP 기본 평문 + **공개 기본 연결 키** — 키는 연결 요청에 평문 송신 | `RudpTransportOptions.DefaultConnectionKey = "DS_Communication.RUDP"`(공개 상수), LiteNetLib 와이어 프로토콜 [해결] |
| R4 | 보안 | 높음 | **인증 전 자원 소모** — 클라이언트 인증 전 ECDHE 핸드셰이크 CPU·역직렬화 CPU, 연결 **시도 레이트**(초당)는 2026-12-01 옵션(`ConnectionAttemptsPerSecond`, 기본 null = 제한 없음)으로 구현, 전역 `MaxConnections`·주소별 `MaxConnectionsPerIp` 모두 기본 null(상한 자체는 구현) | TCP `clientCertificateRequired:false`, DTLS `GetClientCredentials()=>null!`, 상한 초과는 `RudpNetHost.cs:483-500`에서 `max_connections_per_ip`·`max_connections` 사유로 거부 [수용] 앱 가이드: [Security 가이드](../04-Guides/Security.md) |
| R5 | 속도 | 높음 | RUDP 송신 **바이트 기반 백프레셔 부재** — 느린 피어에 GB급 누적 가능 | `SendLoopMessageAsync`가 `_peer.Send`(LiteNetLib 내부 큐 즉시 삽입) 후 슬롯 반환; LiteNetLib 내부 송신 큐는 바이트 상한 없음 [해결] |
| R6 | 속도 | 높음 | 평문 RUDP **역직렬화가 공유 폴링 스레드에서 실행** — 단일 코어 수신 한계, 전 세션 지연 전파 | `MessagePipeline.OnMessageChannelReceived`(폴링 스레드에서 `_converter.Deserialize`) [해결] |
| R7 | 보안 | 중간 | RUDP 수신 **메모리 증폭이 파이프라인 검사 아래 계층**에서 이미 발생 | LiteNetLib 재조립 상한(≈90MB, `MaxFragmentsCount` 미튜닝·미노출) > `MaxFrameLength` 4MB; DTLS 봉투 재조립도 64MB(`RudpTlsChannel.MaxMessageLength`) 1차 조립 후 4MB 검사 [해결] |
| R8 | 속도 | 중간 | DTLS 송신 동기 암호화(BC 순수 C#) — 대형 메시지 = 세션 송신 루프 장기 점유, Mono에서 심화 | `RudpTlsChannel.SendAsync`의 `lock(_gate)` 안 16KB 레코드 청킹 + `_dtls.Send` 동기 [수용] 앱 가이드: [RUDP 스킬](../../skills/communication-rudp/SKILL.md) |
| R9 | 속도 | 중간 | 1ms 고정 폴링 루프 — 접속 중 상시 1000 wakeup/s/호스트, Windows 타이머 해상도 의존 | `RudpNetHost.PollLoop`/`NextPollIntervalMs` [해결] — 접속 중 100사이클 연속 무이벤트면 5ms 상한으로 감속(200 wakeup/s), 리스너 이벤트 시 즉시 1ms 복귀(REG-5 유지: 이벤트 부하 중 지연 불변 — 송신은 LiteNetLib 자체 스레드가 처리하므로 폴링 주기의 영향을 받지 않는다). 사다리·경계는 `RudpPollBackoffTests` 4건이 고정, `ponytail ceiling` 주석에 상향 조건 명시 |
| R10 | 속도 | 중간 | 세션당 수신 버퍼 64KB 선할당 — 대규모 CCU 메모리 배수 | `LengthPrefixFrameReader.DefaultBufferSize = 64*1024` [해결] — **2026-12-01 근거 정정**: 연결당 실제 선할당은 파이프라인이 넘기는 `MessageQueueOptions.InitialReceiveBufferSize`(기본 `16 * 1024`, `Source/Communication.Shared/Messages/MessageQueueOptions.cs:24`, 전달 지점 `MessagePipeline.cs:86`)이므로 **16KB**다. 리더의 64KB 상수는 인자를 생략했을 때의 폴백일 뿐 기본 경로에서 쓰이지 않는다 |
| R11 | 운영 | 중간 | 관측성 = **Meter 20종·태그 계약 도입**(`Observability.md`), 잔여는 앱 측 수집·대시보드 미배선과 Unity 서버 기본 무출력 | `Source/Communication.Shared/Observability/CommunicationMetrics.cs`(60662f8) [부분] 앱 가이드: [Shared 스킬](../../skills/communication-shared/SKILL.md) |
| R12 | 보안 | 낮음 | TCP 클라이언트 `checkCertificateRevocation:false` — 폐기 검사 생략(핀닝 쓰면 무관) | `TcpConnector.ConnectAsync`의 `AuthenticateAsClientAsync(..., false)` [해결] |
| R13 | 속도 | 낮음 | DTLS 핸드셰이크 연결마다 개인키 내보내기·`SecureRandom` 재생성(캐싱 없음), 수신 레코드당 `ToArray()` 할당 (송신 측 복사·할당은 제거됨 — `RudpTlsChannel.SendAsync`가 호출당 1회 pooled chunk 버퍼를 대여하고, `RudpDtlsTransport.Send`는 레코드마다 `RudpSendOptions`를 새로 만들지 않고 공유 인스턴스를 쓴다: 측정 632B→608B/전송, 512B 페이로드 기준) | `RudpDtlsServer` ctor, `RudpDtlsTransport` 수신 큐 [해결 — 2026-11-30 코드 재확인]. 개인키는 인증서별 1회만 로드해 캐시(`RudpDtlsHandshake.cs:47,102` `ServerKeyCache`, fade2b9). 수신 레코드는 풀에서 대여한 버퍼로 큐에 넣고 소비 후 반환하므로(`RudpDtlsTransport.cs:31,96,106`, 43f8565) pps 비례 힙 할당이 없다. `Source/Communication.Network.RUDP.Shared`에서 `ToArray(` 문자열은 주석 1건(`RudpDtlsTransport.cs:134`)뿐이고 **호출 0건**이다. 남는 비용은 연결마다 `BcTlsCrypto(new SecureRandom())` 생성 1회뿐이며 프레임 경로가 아니다 |
| R14 | 구조 | 높음 | **`Disconnected` 늦은 구독 재생 레이스** — 통지가 예외·로그 없이 영구 유실 | `Session.cs:134`(`Interlocked.Exchange` 먼저) vs `:143`(`_finalDisconnectArgs` 대입이 그 뒤) → 그 창에 구독하면 재생 인자 null [해결] |
| R15 | 보안 | 높음 | **RUDP 서버 `MaxConnections` 슬롯 누수** — `OnPeerConnected` 이전에 사라진 피어의 예약 슬롯이 반납되지 않음 → 기본 키(R3)로 cap 고갈 후 프로세스 재시작 전 복구 불가 | `RudpNetHost.cs:260`(증가) vs `:349-358`(채널 없는 피어는 `PeerFailed`만 호출, 감소 없음) [해결] |
| R16 | 구조 | 높음 | **DTLS 수신 pump가 치명 예외에서 조용히 종료** — `IsConnected()==true` 인 채 수신만 영구 정지, `Disconnected` 미발생 | `RudpTlsChannel.cs:232` `catch (Exception) { return; }`, `_disposed`는 0 유지 [해결] |
| R17 | 속도 | 높음 | **DTLS 핸드셰이크가 ThreadPool 스레드를 블로킹 점유** — 동시 수 상한 없음(기본 `MaxConnections=null`), 최대 15초 → 폭주·지연 피어로 풀 고갈 시 전 세션 지연 | `RudpDtlsTransport.cs:78` 동기 `_available.Wait`, `RudpDtlsHandshake.cs:26` `Task.Run`, `RudpNetHost.cs:322` 연결당 실행 [해결] |
| R18 | 보안 | 중간 | **DTLS 수신 중간 큐 무제한** — 폴링 스레드가 레코드 사본을 무한 `ConcurrentQueue`에 적재(다른 큐는 모두 상한) → 원격 메모리 소진 | `RudpDtlsTransport.cs:28,177`, 소비자 `RudpTlsChannel.cs:195-207` [해결] |
| R19 | 보안 | 중간 | **Named Pipe 서버 신원 미검증(이름 신뢰)** — 접근제어 옵션은 도입됐으나(`CurrentUserOnly` 기본 true·Windows 전용, `MaxInstances` 기본 무제한) ACL 훅 부재·이름 공유는 잠금 파일로만 막고 구현 밖 스쿼터는 미탐지·커넥터의 이름 신뢰(스쿼팅·스푸핑)가 남는다 | `IpcTransportOptions.cs:70-75,92`, `IpcListener.cs:179,357-362`, `IpcConnector.cs:36` [부분] 2026-11-30 — 앱 핸드셰이크가 경계: [IPC 스킬](../../skills/communication-ipc-stream/SKILL.md) |
| R20 | 속도 | 중간 | **프레임 리더 버퍼가 최대 2배(≤8MB)로 확장된 뒤 축소되지 않음** — 1MB 초과는 LOH 직행, 연결 수명 동안 유지 | `LengthPrefixFrameReader.cs:118,192`(배증), `:170` 축소 없음, `:217` Dispose가 풀 반환 안 함 [해결] |
| R21 | 속도 | 중간 | **DTLS 세션당 65,507B 비풀 버퍼를 수립 직후 즉시 할당** — 1만 CCU면 ~640MB | `RudpTlsChannel.cs:197` `new byte[MaxRecordSize]` [해결] |
| R22 | 구조 | 중간 | **세션 ctor 예외 시 channel/host 누수** — `handlerFactory`가 `AttachPipeline`보다 먼저 평가되어 throw 시 채널 미정리(RUDP는 폴링 스레드+소켓 잔류) | `TcpSession.cs:28`, `RudpSession.cs:44`, `IpcSession.cs:28` [해결] |
| R23 | 구조 | 중간 | **`Disconnected` 통지·teardown이 전송 스레드에서 인라인 실행** — RUDP는 호스트당 공유 폴링 스레드라 앱 구독자가 전 세션 수신을 정지시킬 수 있음 | `Session.cs:171`, `RudpNetHost.cs:349-358`, `RudpMessageChannel.cs:128-170` [수용] 앱 가이드: [Shared 스킬](../../skills/communication-shared/SKILL.md) |
| R24 | 구조 | 중간 | **리스너 종료 계약 비대칭(과거)** — `TcpListener.Dispose()`가 수용 세션을 남기고 `RudpListener.Stop()`은 전부 끊던 문제 | **2026-12-01 근거·서술 정정**: 비대칭은 제거됐다 — `TcpListener.Stop()`이 수용 채널 목록을 모아 `StopAcceptedConnection`으로 정리하고(`Source/Communication.Network.TCP.Server/TcpListener.cs:171-226`, 주석 "Symmetric with RUDP"), `Dispose()`는 `Stop()` 위임(`:229`). RUDP 쪽은 `RudpListener.Stop()` → `RudpNetHost.Dispose()`(`Source/Communication.Network.RUDP.Server/RudpListener.cs:162-169`, `RudpNetHost.cs:249`). 이전 인용(`TcpListener.cs:57-92`, `RudpNetHost.cs:127-160`)은 `Start` 구간과 무관한 줄을 가리키고 있었다 |
| R25 | 운영 | 중간 | **`SendAsync` 격리된 송신 실패를 관측할 신호 없음** — 4MB 초과·직렬화 실패 항목이 Trace 한 줄 외에 사라짐 | `MessagePipeline.cs:264-290,626-631` [해결] |
| R26 | 보안 | 낮음 | IPC 커넥터 기본 타임아웃이 무한 + `Task.Run` 블로킹 → 재접속 루프에서 스레드풀 고갈 | `IpcConnector.cs:53-54` [해결] |
| R27 | 보안 | 낮음 | DTLS 송신 청크 버퍼의 평문이 `ArrayPool`에 잔류(clearArray 없이 반납) | `RudpTlsChannel.cs:127,140` [해결] |
| R28 | 보안 | 낮음 | TLS 프로토콜 하한을 지정할 수단 없음(`SslProtocols.None` 하드코딩) | `TcpListener.cs:222`, `TcpConnector.cs:103` [해결] |
| R29 | 보안 | 낮음 | 미등록 메시지 타입마다 무제한 `TraceWarning`(다른 로그 경로는 1초 스로틀) | `MessageHandler.cs:88` [해결] |
| R30 | 속도 | 낮음 | 소켓 read마다 linked `CancellationTokenSource` + `CancelAfter` 타이머 생성/폐기 | `LengthPrefixFrameReader.cs:140-148` [해결] |
| R31 | 구조 | 낮음 | 내부 유틸 `SignalGate`가 public 표면에 노출 | `SignalGate.cs:16` [수용] — 공개 API 삭제 금지 경계를 지켜 public 유지. 커스텀 전송 저자용 공개 유틸로 문서화([Shared 가이드](../../skills/communication-shared/SKILL.md)) 앱 가이드: [Shared 스킬](../../skills/communication-shared/SKILL.md) |
| R32 | 보안 | 중간 | **TCP TLS fail-open** — `Tls` 설정 + `ServerCertificate` null이면 경고 없이 평문 수락 | `TcpListener.cs:60` [해결] — `Start`가 `InvalidOperationException`으로 기동 거부 |
| R33 | 속도 | 중간 | DTLS 송신마다 대여 버킷 16KB 전체 소거(100B 메시지 = 160배 memset) | `RudpTlsChannel.cs:158` [해결] — 기록 구간(high-water)만 `Array.Clear` 후 반납 |
| R34 | 구조 | 중간 | 바이트 채널 경로가 `MaxPendingReceiveBytes`를 계수하지 않는데 주석·문서는 전 경로 상한으로 서술 | `MessagePipeline.cs:488` [해결] — 적용 범위(메시지 지향 채널) 명시 + 주석 정정. **2026-12-01 재정정**: 그때의 범위 표기가 `Document/03-Reference/Configuration.md:18`·`Document/02-Architecture/Pipeline.md:47`에는 반영되지 않아 두 문서가 다시 "전 경로 상한"으로 서술하고 있었다 — 두 곳을 실제 회계 경로(`MessagePipeline.cs:1135-1155`)와 맞추고 미결정 사항(바이트 스트림 경로에 예산 적용)을 명시 |
| R35 | 구조 | 중간 | 디스패치 루프와 종료 드레인이 45줄 중복(round-2 회귀 원인), 드레인 무테스트 | `MessagePipeline.cs:576` [해결] — `TryDeserializeReceived`/`DispatchInline` 단일화 + 드레인 테스트 |
| R36 | 구조 | 중간 | 종료 드레인이 `Disconnected` 통지와 경합 — 통지 후에도 핸들러가 실행될 수 있었다 | `MessagePipeline.cs:186` [해결] — 계약을 "teardown은 드레인을 기다리지 않는다"로 확정하고 회귀 테스트 `MessagePipelineTests.Dispose_DoesNotBlockOnAnInFlightHandler`로 고정(공유 폴링 스레드 정지 방지, R39와 동일 수정) |
| R37 | 구조 | 중간 | 주석이 실제 동작과 반대(RUDP pump 버퍼 "ciphertext", 폴링 스레드 "deserializes here") — 평문 소거 제거·스레드 계약 오해 유발 | `RudpTlsChannel.cs:230`, `RudpNetHost.cs:707` [해결] — 평문 복호 위치·디스패치 워커 변환을 주석에 정정 |
| R38 | 보안 | 중간 | DTLS 서버 개인키를 핸드셰이크마다 export·파싱해 관리 힙에 사본 축적(제로화 없음) | `RudpDtlsHandshake.cs:41` [해결] — 인증서별 1회 캐시(`ConditionalWeakTable`) + 중간 PKCS#8 배열 `ZeroMemory` |
| R39 | 보안 | 중간 | 세션 teardown이 공유 RUDP 폴링 스레드에서 디스패치 드레인을 최대 5초 대기 → 단일 피어의 교차 세션 DoS | `MessagePipeline.cs:186` [해결] — teardown이 워커를 기다리지 않는다(앱 핸들러는 짧게·재진입 가능 계약). 회귀 테스트 `MessagePipelineTests.Dispose_DoesNotBlockOnAnInFlightHandler` |
| R40 | 구조 | 중간 | `TryConsumeLatchedDisconnect`가 flag 확인 전에 reason을 읽어 생성 창 경합에서 `Local` 오귀속 | `RudpMessageChannel.cs:186` [해결] — flag를 먼저 소비한 뒤 reason 읽기 |
| R41 | 구조 | 중간 | XML doc이 백프레셔 거절 예외를 `InvalidOperationException`으로 오기(실제는 `SendRejectedException`) — `catch (InvalidOperationException)`이 놓침 | `RudpMessageChannel.cs:67`, `RudpTransportOptions.cs:104` [해결] — doc 정정 + RUDP 스킬 예외 표에 행 추가 |
| R42 | 구조 | 중간 | 커넥트 스톰 테스트가 타이밍 의존(`burst`가 `cap`과 겹쳐야만 거절) — 전체 스위트에서 간헐 실패 | `ChurnSoakTests.cs:284` [해결] — `cap` 세션을 유지한 상태에서 1회 초과 연결을 시도해 거절을 결정적으로 검증 |
| R43 | 구조 | 중간 | 원격/호스트 주도 종료에서 DTLS pump가 재대기 후 세마포어 Dispose로 고아가 되어 32KB 평문 풀 버퍼 미반환 | `RudpDtlsTransport.cs:151` [해결] — `Close()`가 항상 `_closing` 토큰을 취소(2차 호출 포함), `WaitDataAsync`가 취소 가능, `RudpTlsChannel.Dispose`가 펌프를 바운드 대기 후 반납 |
| R44 | 구조 | 높음 | DTLS teardown이 pump를 깨우기 전에 join → 유휴 세션도 매번 타임아웃 대기(원격 끊김·fail-closed가 공유 폴링 스레드에서 발생 → 호스트 전체 정지) | `RudpTlsChannel.cs:189` [해결] — `_transport.Close()`로 먼저 깨운 뒤 1초 바운드 join, 펌프 자기 스레드에서는 join 생략 |
| R45 | 구조 | 중간 | R44 수정 부작용 — join 전 `_transport.Close()`가 close_notify를 못 보내게 만들고, `Task.CurrentId`로는 async 펌프 자기-join을 못 거른다 | `RudpTlsChannel.cs:189` [해결] — 취소 전용 `Wake()`(전송 유지) 후 바운드 join, 펌프 판별은 `AsyncLocal` 플래그 + null 안전 |
| R46 | 구조 | 중간 | `RudpDtlsTransport.Dispose()`는 `_available` 세마포어를 해제하지만 ① `Close()`의 `Release()`가 해제 이후 경합(호스트 teardown vs 이벤트 구동 Close)에서 `ObjectDisposedException`을 호출자로 흘릴 수 있고 ② 펌프 자기-dispose와 호스트 teardown이 겹치면 반쯤 해제된 자원 쌍을 두 번 건드릴 수 있으며 ③ 이 해제를 지키는 테스트가 없었다 | `RudpDtlsTransport.cs:169,194` [해결] — `Release()`를 `ObjectDisposedException` 무시로 감싸(publish 경로와 동일 규약), `Dispose()`에 `Interlocked.Exchange(ref _disposed, 1)` 멱등 가드 추가(취소 → 해제 순서 유지 — 대기 중인 `SemaphoreSlim`을 먼저 Dispose하면 대기자가 고아가 되므로 순서가 계약), `RudpTlsTests.Dispose_DisposesWaitSemaphore_AndRepeatTeardownIsHarmless`로 고정(세마포어 실제 해제 + 2차 Dispose/Close/채널 Dispose 무해) |

**최종 판정(2026-11-11, 라운드 10 기준 — R11·R13·R19는 2026-11-30 정정)**: 높음 항목 R1·R3·R5~R7·R9·R10·R12·R14~R18·R20~R22·R24·R25·R32~R35·R40~R45 = `[해결]`, 높음·중간 `[수용]` = R4·R8·R23(각 행에 앱 책임 근거·가이드 링크), `[부분]` = R11(메트릭 계약은 도입, 앱 수집·대시보드·Unity 배선이 잔여)·R19(접근제어 옵션은 도입, ACL 훅·이름 선점·서버 신원 검증이 잔여), 낮음 `[수용]` = R31, 낮음 `[해결]` = R13·R26~R30.

리뷰 게이트: **충족** — 라운드 9(`7600641`)·라운드 10(`8733865`)에서 보안·속도·구조 3분야가 모두 CLEAN(2라운드 연속). 실행 id·요청 모델은 `artifacts/commercial-hardening/review-ledger.md`에 라운드별로 기록했고, 두 커밋 사이에는 `Source/`·`Test/` 변경이 없다.

> **[대체됨 · superseded]** 위 문단은 라운드 2 시점(HEAD `9f86bf7`, 193/193)의 기록이며, 라운드 3~10에서 구조 확인이 완료되어 **더 이상 현재 게이트 상태가 아니다**. 현재 상태는 위 `리뷰 게이트: 충족` 문단이다.

### `[해결]` 항목의 회귀 테스트 색인

| R | 회귀 테스트 (Test/Communication.Tests) |
| --- | --- |
| R1 | `FramingTests.IdleConnection_IsNotSubjectToFrameTimeout`, `KeepAliveApplicatorTests.Enabled_WithValues_SetsKeepAlive_WithoutThrowing`, `Connect_WithKeepAliveOptions_RoundTrips` |
| R2 | `RudpTlsTests.TargetHost_WithoutOptIn_RejectsByNameOnlyDefault`, `TargetHost_OptIn_ValidCertificate_Connects`, `TargetHost_OptIn_ExpiredCertificate_RejectsConnection`, `TargetHost_Mismatch_RejectsConnection` |
| R3 | `RudpLoopbackTests.Listener_PlaintextDefaultKey_Start_Throws`, `DefaultConnectionKey_WarnsAtListenerStart_WithoutLeakingKey` |
| R5 | `MessagePipelineTests.SendAsync_TransportRefusal_IsolatesMessage_KeepsSessionAlive` |
| R6 | `MessagePipelineTests.Receive_BytesOverCeiling_DisconnectsWithFlowControl` |
| R7 | `OptionsValidationTests`(기본값·검증), `CustomMaxFrameLength_OverLimitFrame_IsRejected` |
| R9 | `RudpPollBackoffTests` 4건(무접속 15ms·이벤트 1ms·100사이클 경계 5ms 상한·복귀), `RudpLoopbackTests.FourConcurrentClients_OnSingleListener_AllRoundTrip`(이벤트 부하에서 1ms 유지) |
| R10 | `FramingTests.LargeFrame_ShrinksBufferAfterConsumption`, `Dispose_ReturnsRentedBuffer` |
| R12 | `TcpTlsTests.MinimumTlsVersion_Default_AllowsTls12AndTls13`, `MinimumTlsVersion_Default_AdmitsTls13Client`, `MinimumTlsVersion_AppliedToHandshake_Tls12OnlyConnect` |
| R14 | `SessionTests.Disconnected_ConcurrentSubscribe_DuringDisconnect_IsNeverLost` |
| R15 | `RudpLoopbackTests.Server_ReclaimsSlot_WhenPeerVanishesBeforeChannel` |
| R16 | `RudpTlsTests.FaultedTransport_ReportsDisconnected_AndStopsReceiving` |
| R17 | `RudpTlsTests.HandshakeGate_AtCap_RejectsWithoutAccept_AndFreesTheSlot`, `DisconnectDuringHandshake_SlotRecovered` |
| R18 | `RudpTlsTests.InboundQueueOverflow_FailsClosed` |
| R20 | `FramingTests.LargeFrame_ShrinksBufferAfterConsumption`, `Dispose_ReturnsRentedBuffer` |
| R21 | `RudpTlsTests.MixedDeliveryMethods_AllRoundTripThroughTls`, `OptionsValidationTests.RudpTlsOptions_MaxReassembledMessageLength_Defaults_And_Validates` |
| R22 | `SessionTests.TcpSession_HandlerFactoryThrows_DisposesChannel`, `IpcSession_HandlerFactoryThrows_DisposesChannel` |
| R24 | `TcpLoopbackTests.ListenerDispose_StopsAcceptedSessions`, `RudpListenerStopTests.ListenerStop_NotifiesLiveServerSessions_WithLocalReason` |
| R25 | `MessagePipelineTests.SendAsync_TransportRefusal_IsolatesMessage_KeepsSessionAlive`, `SerializeFailure_ReleasesSlot_BackPressureNotShrunk` |
| R32 | `TcpTlsTests.Start_TlsWithoutCertificate_Throws_AndNeverAcceptsPlaintext` |
| R33 | `RudpTlsTests.MixedDeliveryMethods_AllRoundTripThroughTls`, `LargeReliablePayload_FragmentsThroughTlsRecords` |
| R34 | `MessagePipelineTests.Receive_BytesOverCeiling_DisconnectsWithFlowControl` — 주석·문서 정정분은 동작 변경이 없어 별도 회귀 테스트가 없다(수신 상한 자체는 위 테스트가 고정) |
| R35 | `MessagePipelineTests.ShutdownDrain_NeverHandsTheRawWrapperToTheHandler` |
| R36 | `MessagePipelineTests.Dispose_DoesNotBlockOnAnInFlightHandler` |
| R37 | 회귀 테스트 없음 — 주석 정정만이고 실행 코드가 바뀌지 않았다. 계약 유지 근거는 `SessionTests.Disconnected_LateSubscriber_ReceivesOneTimeReplay`(주석이 서술한 동작과 일치) |
| R38 | `RudpTlsTests.PinnedConnection_RsaCertificate_EchoRoundTrip`, `PinnedConnection_EcdsaCertificate_EchoRoundTrip` |
| R39 | `MessagePipelineTests.Dispose_DoesNotBlockOnAnInFlightHandler` |
| R40 | `RudpLoopbackTests.TransportDisconnectBeforeSessionCreation_LatchedAndReplayed`, `Connect_SendBothDirections_Disconnect_RaisesReasons` |
| R41 | 회귀 테스트 없음 — XML 주석·스킬 문서 정정만이고 예외 타입(`SendRejectedException`)은 이미 그 타입이었다. 근거: `MessagePipelineTests.SendAsync_TransportRefusal_IsolatesMessage_KeepsSessionAlive` |
| R42 | `ChurnSoakTests.Rudp_ConnectStorm_RejectionsAndChurn_SlotsRecover_PortRebinds` |
| R43 | `RudpTlsTests.FaultedTransport_ReportsDisconnected_AndStopsReceiving`, `ChurnSoakTests.Rudp_Churn_SlotsRecoverEveryRound_AndTagsStayIntact` |
| R44 | `RudpTlsTests.OversizePayload_NonFragmentableMethod_Rejected`, `Tls_StopDuringPendingHandshake_NoLateAccepted` |
| R45 | `RudpTlsTests.InboundQueueOverflow_FailsClosed`, `MixedDeliveryMethods_AllRoundTripThroughTls` |
| R46 | `RudpTlsTests.Dispose_DisposesWaitSemaphore_AndRepeatTeardownIsHarmless` (음성 대조: `_available.Dispose()` 제거 시 실패) — 대기자 기상 자체는 R43/R44 테스트(`FaultedTransport_ReportsDisconnected_AndStopsReceiving`, `Tls_StopDuringPendingHandshake_NoLateAccepted`)가 덮는다 |
| R26 | `IpcStreamTests.Connect_AbsentPipe_FailsWithinTimeout`, `ConnectTimeout_Set_DoesNotBreakFastLocalConnect` |
| R27 | `FramingTests.Dispose_ReturnsRentedBuffer` |
| R28 | `IpcStreamTests.MaxConnections_OverLimitConnection_IsRejectedImmediately` |
| R29 | `MessageHandlerTests.HandleMessage_UnregisteredType_SkipsWithoutThrowing`, `HandlerException_IsIsolated_LoopContinues` |
| R30 | `FramingTests.PipelinedFrames_DoNotCompactPerFrame` |
| R31 | `SignalGateTests.RepeatedSignal_CollapsesToSinglePermit`, `Signal_BeforeWait_PermitLatches` |

## 리뷰 라운드 1 (2026-11-10) — 신규 R14~R31

모델: 리뷰 3역할(보안·속도·구조) = `opencode-go/deepseek-v4.1-flash` (pi-crew `modelAttempts`로 확인). 검토 커밋 `3d4110c` 코드 전체(전송별 diff 아님).

- 보안 리뷰: `ISSUES` — 신규 중간 2건(R18, R19), 낮음 4건(R26~R29). R2는 코드로 폐쇄 확인.
- 속도 리뷰: `ISSUES` — 신규 높음 1건(R17), 중간 2건(R20, R21), 낮음 1건(R30).
- 구조 리뷰: `ISSUES` — 신규 높음 3건(R14, R15, R16), 중간 4건(R22~R25), 낮음 1건(R31).

기존 항목 상태 갱신: R2 `[해결]`(2.7.0 폐쇄, 코드·테스트 3종 확인), R4 **부분**(슬롯 예약·회수·주소별 동시 연결 상한은 구현·테스트됨(`RudpTransportOptions.cs:84`, `RudpNetHost.cs:483-500`, 회귀 `RudpPerIpCapTests`, 2026-11-30 확인) — 연결 시도 레이트는 2026-12-01 `ConnectionAttemptsPerSecond`로 구현(기본 null = 기존 동작, 앱이 켜야 함) — 남은 것은 기본값 정책·인증 전 역직렬화), R13 **해결**(2026-11-30 코드 재확인 — 키 캐시 `ServerKeyCache`·수신 풀 버퍼 반환·`ToArray(` 호출 0건(주석 1건), R11 **부분**(2026-11-30 정정 — Meter 20종·태그 계약 도입 `60662f8`, 잔여는 앱 수집·대시보드·Unity 배선), R25 `[해결]`(개별 송신 실패는 `messages.send_failed`로 계측).

설계·수정 계획: [[../05-Decisions/0014-commercial-hardening-batch|ADR 0014]]. 라운드 기록: `artifacts/commercial-hardening/review-ledger.md`.

**구현 상태(2026-11-10, 라운드 2 진행 중)**: R1·R3·R4·R5·R6·R9·R10·R12·R14~R31 구현 완료. 보안 리뷰어가 R3·R12·R15·R16·R18·R28 closed, R4·R7·R19·R25 partial 판정 → 라운드 2 지적 3건(주소 bind 범위·DTLS 봉투 상한·IPC 이름 공유) 수정 완료. R7은 재조립 기본 상한을 4MB 프레임 예산에서 유도해 폐쇄. `[해결]` 표기는 3리뷰어 2연속 CLEAN 이후에만 한다.

**라운드 3 결과(HEAD `4d04d90`)**: 보안 재검토에서 R3·R7·R12·R15·R16·R18·R25·R28 closed 확인, IPC 이름 클레임 회귀(NEW 중간) 수정. 속도 재검토에서 N-1~N-6·REG-1~REG-3 closed, 핸드셰이크 거절 고스트 피어·스레드/로그 증폭(중간 2건) 수정. `dotnet build -c Release` 오류 0, `dotnet test -c Release` 188/188 통과(2회 연속).

**남은 작업**: 구조 리뷰어 라운드 2 재검토 → 3리뷰어 연속 CLEAN 2라운드 게이트. 잔여 판단 필요 항목: REG-4(DTLS 재조립 버퍼 풀링), REG-5(폴링 백오프 상한), R1(`IdleTimeout` 기본값 정책), R4(TCP per-IP 상한 부재), R19(IPC 커넥터 서버 신원 검증 — 문서화된 잔여).

## 높음 상세

### R1 — TCP 침묵 연결 영구 점유

`FrameTimeout`(기본 30초)은 "프레임의 첫 바이트가 도착한 순간"부터만 측정한다 — 바이트가 전혀 없는 유휴 연결은 마감 대상이 아니다(하트비트는 앱 책임으로 설계·문서화됨). OS keep-alive도 `TcpTransportOptions.KeepAlive` 기본 `null`로 미적용. 따라서 **아무것도 안 보내는 연결은 라이브러리 수준에서 절대 끊기지 않는다.** `MaxConnections`(기본 `null`=무제한)를 설정해도 침묵 연결 쌓기만으로 상한을 채워 정상 플레이어의 접속을 막을 수 있다(슬롯 점유 DoS).

- 완화: 배포 시 `KeepAlive.Enabled=true` + 앱 하트비트 응답 타임아웃 필수. 또는 라이브러리 차기 후보로 "유휴 연결 절대 타임아웃" 옵션.
- 근거: `LengthPrefixFrameReader.ReadFrameAsync`(`_frameTimeout.HasValue && _end - _offset > 0`), `TcpTransportOptions.KeepAlive` 문서.

### R2 - RUDP TLS TargetHost 검증 격차 — **2.7.0 완료**

`RudpDtlsAuthentication.NotifyServerCertificate`은 (1) 핀닝 콜백 → (2) `TargetHost` SAN/CN 일치 → (3) 기본 거부 순서다. 문제는 (2): **이름 일치만 검사하고 신뢰 체인·유효기간을 전혀 보지 않는다.** 공격자는 CN만 같은 이름으로 맞춘 자체서명 인증서를 제시하면 통과한다(DNS 스푸핑/MITM 조건에서). TCP 클라이언트는 OS 기본 검증(체인+만료+이름)을 거치므로 RUDP `TargetHost` 단독 사용이 상대적으로 약하다.

- 완화: 프로덕션 클라이언트는 `RemoteCertificateValidation`(SHA-256 핀닝) 필수 — 가이드는 이미 그 방향이나 코드가 이름 일치를 통과시키는 것이 위험. 차기 후보로 `TargetHost` 경로에 만료 검사 추가·경고.
- **→ 2.7.0 완료**: `AllowNameOnlyCertificateMatch` 옵트인(기본 거부, fail-closed) + 유효기간(NotBefore/NotAfter) 검사 추가 — 이름일치 단독 MITM 경로 폐쇄. 회귀 테스트 3종(옵트인 미설정 거부·옵트인+만료 거부·옵트인+유효 성공).
- 근거: `RudpDtlsHandshake.MatchesHost`.

### R3 — RUDP 평문 기본·공개 키

DTLS 미설정(기본)은 평문 UDP + 키 없는 CRC32c(`Crc32cEnabled`는 손상 검출용). 연결 키는 LiteNetLib 연결 요청 패킷에 **평문**으로 실려 가며 기본값은 공개 상수 — 스니핑 가능한 위치의 공격자는 키를 얻어 주입·세션 가로채기가 가능하다. 시작 시 기본 키 경고(`RudpListener.Start`)는 있으나 강제는 아니다.

- 완화: 공개망 RUDP는 DTLS 필수 + `ConnectionKey` 교체. 신뢰망/VPN 전제만 평문 허용.

### R4 — 인증 전 자원 소모 (CPU DoS 표면)

전송 계층에 클라이언트 인증이 없다(설계상 앱 책임). 그러나 인증 완료 **이전에** 서버가 이미 치르는 비용이 있다:

1. TLS/DTLS 핸드셰이크 ECDHE 연산 — 연결당. per-IP 접속 제한·핸드셰이크 레이트 제한 없음. `MaxConnections` 기본 `null`이면 동시 핸드셰이크도 무제한(TCP는 연결별 태스크, RUDP는 연결별 `Task.Run`).
2. 메시지 역직렬화 — 인증 여부와 무관하게 파이프라인이 역직렬화 후 디스패치. 메시지 레벨 속도 제한은 앱 책임으로 문서화됨. 4MB 프레임을 라인레이트로 밀면 파서 CPU가 먼저 고갈된다.

- 완화: 배포 시 `MaxConnections` 명시 + 초당 접속 수 상한(앱/방화벽) + 최대한 빠른 앱 인증 게이트(인증 실패 즉시 단절) + 인증 전 허용 메시지 수 제한.

## 속도 상세

### R5 — RUDP 송신 바이트 백프레셔 부재

`MessagePipeline`의 `MaxPendingMessages`(기본 10,000)는 **개수** 상한이다. 그런데 RUDP 경로는 `SendLoopMessageAsync`에서 `_messageChannel.SendAsync` → `NetPeer.Send`(LiteNetLib 내부 큐 동기 삽입)가 즉시 완료되므로 슬롯은 곧바로 반환된다. 실제 무제한 버퍼는 **LiteNetLib 내부 송신 큐(바이트 상한 없음)**다 — 느린 클라이언트에 대량 송신하면 개수 상한과 무관하게 GB급 누적이 가능하다(프레임 상한 4MB × 다수). TCP는 `WriteAsync`가 OS 송신 버퍼 포화 시 블록되어 자연 백프레셔가 성립한다 — **이 격차는 RUDP에만 있다.**

- 완화: 앱에서 피어별 송신 예산(미확인 바이트 상한) 구현, 또는 차기 후보로 파이프라인에 직렬화 바이트 기반 상한. `SendAndFlushAsync` 완료 = "와이어 기록"이 아니라 "큐 삽입"임도 인지할 것.

### R6 — 평문 RUDP 역직렬화가 폴링 스레드에 집중

폴링 스레드(호스트당 1개)는 모든 세션의 수신 이벤트를 드레인한다. 평문 RUDP 경로는 `OnMessageChannelReceived`에서 `_converter.Deserialize`가 **그 스레드 위에서** 실행된다(핸들러만 세션별 큐로 분리됨). 역직렬화가 비싼 컨버터(JSON 등)라면 한 세션의 무거운 페이로드가 **모든 세션의 수신·수용·타임아웃 판정**을 지연시킨다. 흥미로운 점: DTLS 경로는 복호화·봉투 해체가 세션별 펌프 태스크에서 일어나 역직렬화도 세션별로 병렬화된다 — **평문 경로가 오히려 확장성이 나쁘다.**

- 완화: RUDP 고CCU 서비스는 (a) 가벼운 컨버터, (b) DTLS 경로(세션별 펌프), 또는 (c) 차기 후보로 원시 payload 복사 후 세션별 역직렬화.

### R9 — 1ms 폴링

**2026-11-11 기준 주기**: 리스너 이벤트가 있으면 1ms, 접속이 있는 채로 100사이클(≈100ms) 연속 무이벤트면 5ms 상한(200 wakeup/s), 접속이 하나도 없으면 15ms. 어떤 이벤트든 즉시 1ms로 복귀하고, **송신은 이 주기의 영향을 받지 않는다**(LiteNetLib 자체 update/send 경로). 이전의 '접속 중 감속'은 도달 불가능한 분기여서 실제로는 접속 중 항상 1ms였다(2026-11-11 배선). 남는 리스크: (a) Windows에서는 타이머 해상도 미조정 시 실제 간격이 커질 수 있음, (b) 이벤트 드레인이 직렬화되어 있어 대규모 CCU에서 폴링 스레드가 처짐(하나의 코어가 RUDP 전체 수신 상한) — 감속은 (b)를 늘리지 않고 유휴 wakeup만 줄인다.

## 기타 확인된 중간·낮음

- **R7**: RUDP 수신 거부(4MB)는 파이프라인 계층에서 일어나지만, LiteNetLib 재조립 계층은 그 위에서 이미 ≈90MB까지 버퍼링 가능(`MaxFragmentsCount` 미노출·미튜닝). DTLS 봉투 재조립도 64MB 상한이 4MB 검사보다 앞선다. 완화: `MaxFragmentsCount` 옵션 노출.
- **R8**: DTLS 송신은 채널 락 안에서 16KB 레코드로 청킹되며 각 레코드를 BC(순수 C#) AES-GCM으로 동기 암호화한다. 4MB 메시지 = 레코드 256개 — Mono에서 세션 송신 루프 장기 점유. 대형 메시지 자체를 제한하는 앱 규칙 권장.
- **R10**: `LengthPrefixFrameReader`가 연결당 64KB 버퍼를 풀에서 빌린다 — 1만 접속 시 수신 버퍼만 ~640MB. 고CCU TCP에서 초기 버퍼 축소 옵션이 필요할 수 있다.
- **R11**: **2026-11-30 정정 — 메트릭은 있다.** `Meter("Communication")`이 계측 20종(접속·세션 활성 수, 큐 점유 건수/바이트, `messages.dropped{reason}`, `rate_limit.rejected`, `connect.rejected{reason}`, `reconnect.blocked`/`circuit_opened`, `handshake.duration`·`send.duration` 히스토그램)을 노출하고 계측 이름·태그가 계약이다(`Document/03-Reference/Observability.md`, 도입 `60662f8 feat(COM)-F01`). 리스너가 없으면 태그·`TagList` 할당도 없다(`Instrument.Enabled` 선검사). 잔여(부분): ①앱이 OpenTelemetry/`MeterListener`로 수집·대시보드·경보를 배선해야 하고 ②Unity 전용 서버는 리스너 등록 전까지 무출력 ③`ActivitySource`는 아직 span을 만들지 않는다. 코드 레벨 집계(`ActiveConnectionCount`·`Session.ReceivedCount`/`DroppedCount`/`PendingMessages`/`PendingBytes`)도 그대로 쓸 수 있다.
- **R13**: DTLS 서버가 연결마다 `ExportPkcs8PrivateKey`·`new SecureRandom()`을 재수행(핸드셰이크당 비용), 수신 레코드마다 `record.ToArray()`(pps 비례 GC). Unity Boehm GC 서버에서 고부하 시 관찰 필요. — **2026-11-30 재확인으로 종결**: 키 내보내기는 인증서별 캐시(`RudpDtlsHandshake.cs:47,102`, `fade2b9`), 수신 레코드는 풀 대여 버퍼를 소비 후 반환하며(`RudpDtlsTransport.cs:31,96,106`, `43f8565`) `Source/Communication.Network.RUDP.Shared`에 `ToArray(` 호출이 없다(주석 1건). 연결마다 남는 것은 `BcTlsCrypto(new SecureRandom())` 1회(핸드셰이크당, 프레임 경로 아님)뿐이다.
- **R19**: **2026-11-30 정정 — 접근제어 옵션은 있다.** 지적 당시(`IpcListener.cs:111,115` — 이름만 받는 생성자)에는 옵션이 없었지만 ADR 0014에서 `IpcListenerOptions`가 도입됐다: `CurrentUserOnly`(기본 `true`)는 Windows에서 인스턴스를 `PipeOptions.CurrentUserOnly`로 생성해(`IpcListener.cs:357-362`) **다른 계정의 접속을 기본 차단**하고, Unix에서는 플랫폼이 소켓 파일·디렉터리 권한으로 통제하므로 무시된다. `MaxInstances`(기본 `UnboundedInstances = -1` = 무제한)는 양수일 때 예산을 넘는 연결을 조용히 대기시킨 뒤 회수되면 다음 인스턴스를 만든다(`IpcListener.cs:82,179,362`). 남는 잔여: ①그룹/SID 스코프 `PipeSecurity` 같은 ACL 훅은 없다(앱 책임으로 XML·`Security` 가이드에 명시) ②OS 원자적 이름 선점(`PipeOptions.FirstPipeInstance`)은 netstandard2.1에 없으므로 **라이브러리끼리의 이름 공유만** 잠금 파일로 막는다(`ClaimPipeName` — 사용자별 임시 디렉터리의 `<pipe>.lock`을 `FileShare.None`으로 열고, 이미 열려 있으면 `Start`가 `InvalidOperationException`, `Stop`이 해제; 회귀 테스트 `IpcStreamTests.SecondListener_OnTheSamePipeName_FailsToStart_AndTheNameIsFreeAfterStop`) — **라이브러리 밖 스쿼터가 이름을 먼저 만들어도 서버 인스턴스 생성은 성공하므로 탐지하지 못한다** ③`IpcConnector`는 여전히 이름만 신뢰해 서버 신원을 검증하지 않는다 ④이 옵션들을 지나는 테스트는 아직 없다(크로스유저 ACL은 CI에서 검증 불가하나 `MaxInstances` 예산 경로는 검증 가능). 회귀 방지의 실제 경계가 앱 핸드셰이크라는 결론은 그대로 유효하다.
- **부하·런타임 실측 부재**(기존 검토 지적 유지): 152 테스트는 정합성 중심. CCU·처리량 스펙, 24시간 소크, Unity(Mono) 전용 서버 빌드 실측 없음. `TcpListener.Start()` 백로그 인자 미지정 — Mono 구현의 기본 백로그 차이 확인 필요.

## 앱이 반드시 이행할 것 (이전 검토와 동일, 유효)

인증·세션 관리(가급적 빠른 게이트), 하트비트·재접속(+응답 타임아웃), 메시지 속도 제한, 안전한 `IMessageConverter`(RCE 유발 직렬화기 금지), 공개망 `ConnectionKey` 교체, RUDP `Accepted`에서 세션 동기 생성(지연 시 유실).

## 배포 권고 (이 문서 기준 갱신)

1. TCP + TLS + `MaxConnections` 명시 + `KeepAlive.Enabled=true`(또는 앱 하트비트) — **R1·R4 봉쇄**.
2. RUDP는 DTLS + 핀닝 클라이언트(`TargetHost` 단독 금지) + 키 교체 — **R2·R3 봉쇄**.
3. 피어별 송신 바이트 예산·수신 레이트 제한은 앱 계층에서 — **R4·R5 봉쇄**.
4. 스테이징 24시간 소크 + Unity 서버 빌드 실측 후 투입.

## 관련

- [[Production-Readiness-Review]] · [[Audit-Full-Scan]] · [[../04-Guides/Security|Security]] · [[../05-Decisions/0008-tcp-tls-sslstream|ADR 0008]] · [[../05-Decisions/0009-rudp-tls-dtls|ADR 0009]]
