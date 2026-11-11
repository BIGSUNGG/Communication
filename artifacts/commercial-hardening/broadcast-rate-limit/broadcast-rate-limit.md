# 샌드박스 방송 증폭 제한 (항목 7)

- 목표: Chat 샌드박스 서버의 방송 경로에 **세션(수신자)당 송신 속도 제한**을 추가한다.
- 결과: `Sandbox/Chat.Shared`의 `BroadcastRateLimiter`를 만들어 **TCP·RUDP·IPC 세 서버 전부**의 `ChatHandler.Broadcast`에 배선했다. 초과분은 해당 수신자에게만 드롭되고 카운트된다.

## 1) 위험 모델

채팅 서버는 수신 메시지를 방의 모든 피어에게 방송한다. 한 클라이언트가 초당 R개를 보내면 서버 송신은 초당 R × (방 크기 − 1)회가 된다 — 클라이언트 하나가 서버의 송신 예산을 **방 크기만큼 증폭**시킨다. `MaxPendingMessages`는 큐 길이 상한일 뿐 속도 상한이 아니므로 이 증폭을 막지 못한다(라이브러리는 정책을 제공하지 않는다 — `Document/04-Guides/Security.md`).

## 2) 설계와 구현

| 요소 | 내용 |
| --- | --- |
| 제한기 | `Sandbox/Chat.Shared/BroadcastRateLimiter.cs` — **수신자별 토큰 버킷**. 기본 20 permits/s, burst 20(1초분). 리필은 `Stopwatch` 단조 시각. 락 하나로 직렬화(방송은 세션별 디스패치 스레드에서 동시에 들어온다) |
| 드롭 정책 | 한도 초과 방송은 **그 수신자에게만 버린다**. 연결 유지(절단 아님), `DroppedCount`로 집계 — 큐에 이미 들어간 메시지를 밀어내지 않는다 |
| 수명 정리 | `ChatHandler.Leave`가 `Forget(session)`으로 버킷을 해제 — 세션 객체를 제한기가 계속 붙들지 않는다 |
| 배선 | 세 샌드박스의 `ChatHandler.Broadcast`가 `BroadcastLimit.TryAcquire(peer)` 통과 시에만 `SendAsync` — `Broadcast`는 실제 송신 수를 반환하고 `DroppedBroadcasts`를 노출 |
| 설정 | `ChatHandler.BroadcastLimit`을 교체하면 요율·burst 변경(샌드박스 구성/부하 테스트). `Chat.Shared`는 **샌드박스 전용**이며 NuGet 패키징 대상이 아니다 |

공용 라이브러리를 `Source/`가 아니라 `Sandbox/Chat.Shared`에 둔 이유: 방송 정책은 전송 라이브러리의 계약이 아니라 샘플 앱의 정책이다. 세 샌드박스에 같은 코드를 복제하지 않으려고 작은 공용 프로젝트 하나로 모았다(SOLID — 제한기 단일 책임, 세 앱이 그것을 사용).

## 3) 계약: 속도 제한 동작 테스트

`Test/Communication.Tests/SandboxBroadcastRateLimitTests.cs` — 10건 통과

| 테스트 | 고정하는 동작 |
| --- | --- |
| `TryAcquire_AllowsBurst_ThenDropsUntilRefill` | burst 소진 시 드롭, 2/s에서 500ms 뒤 1건 허용 |
| `Refill_IsCappedAtBurst_...` | 30초 유휴로도 burst 이상 쌓이지 않는다(버스트 폭주 방지) |
| `TryAcquire_BucketsArePerRecipient` | 한 수신자의 포화가 다른 수신자를 막지 않는다 |
| `Forget_ReleasesTheRecipientBucket` | 떠난 세션 버킷 해제 후 재합류는 새 burst |
| `Constructor_Rejects...` (5건) | 0/음수/NaN/∞ 요율, burst < 1 거부 |
| `Broadcast_AppliesThePerRecipientLimitInTheSendLoop` | **배선 증명**: 얼린 시계 + burst 1에서 첫 방송은 두 피어 모두 수신, 두 번째 방송은 0명, 드롭 2건, 송신자 미수신 |

마지막 테스트가 중요한 이유: 제한기 단위 테스트만으로는 "방송 경로에 실제로 걸렸는가"를 증명하지 못한다. 이 테스트는 샌드박스 `ChatHandler.Broadcast`를 직접 호출해 송신 루프가 한도를 적용하는지 확인한다.

## 4) 문서 반영 (증폭 위험 노트)

- `Document/04-Guides/Security.md` — 앱 책임 표와 앱 체크리스트 2항(메시지 레이트 제한)에 샌드박스 구현 예시(`BroadcastRateLimiter`, 기본값) 명시. 라이브러리 기능이 아님을 함께 적었다.
- `Sandbox/Chat.TCP/README.md`, `Sandbox/Chat.IPC/README.md` — "방송 증폭 제한" 절 추가(위험 계산식·드롭 정책·집계 지표).
- `Document/02-Architecture/Code-Structure.md`, `Document/03-Reference/Packages.md` — 새 `Sandbox/Chat.Shared` 프로젝트 등재, 패키징 제외 목록 갱신.

## 5) 실행 증적

- `new-tests.xml` — 신규 10건 통과.
- `full-suite.xml` — 전체 **209 통과 / 0 실패**(기존 199 + 신규 10), `Counters total=209 passed=209 failed=0`.
- `dotnet build Communication.sln -c Release --no-incremental` → 경고 7 / **오류 0**(전부 기존 SYSLIB0057·CS8602).
- 샌드박스 자체 검증(변경된 세 Program 실행 확인): `Chat.TCP --selftest` 3/3 OK, `Chat.RUDP --selftest` 5/5 OK, `Chat.IPC --selftest` 3/3 OK.
- `receipts.txt` — 위 명령·수치 요약.
