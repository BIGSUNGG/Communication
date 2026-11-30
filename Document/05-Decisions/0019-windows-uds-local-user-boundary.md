---
project: DS_Communication
type: decision
status: accepted
tags: [decision, ipc, uds, security, windows, com-sec-003]
updated: 2026-12-01
---

# 0019 — Windows UDS의 신뢰 경계를 opt-in으로 명시한다 (COM-SEC-003)

- 상태: **채택(accepted)**, 3.4.0
- 날짜: 2026-12-01
- 관련: [[../03-Reference/Configuration|Configuration]], [[../03-Reference/Public-API|Public-API]], [[../04-Guides/Security|Security]], [[0013-ipc-stream-named-pipe|ADR 0013]], [[0015-uds-transport-and-mtls-rotation|ADR 0015]]

## 배경

UDS 전송은 Unix에서 두 가지 경계를 스스로 건다 — `Bind` 직후 소켓 파일 `chmod`(기본 0600), 그리고 `RequiredPeerUserId`(`SO_PEERCRED`/`getpeereid`). Windows AF_UNIX(10 1803+/Server 2019+)에는 **둘 다 없다**: 소켓 파일에 퍼미션 비트가 없고(파일시스템 재분석 지점), 커널이 피어 UID를 주지 않는다. 그런데 문서는 "Windows에서도 쓸 수 있다(인증은 앱 핸드셰이크)"고만 적고, **누가 소켓에 닿을 수 있는지**는 말하지 않았다.

실제 경계는 소켓 경로의 **부모 디렉터리 ACL**이다. `C:\ProgramData\...`처럼 `Users`에 탐색·쓰기를 허용하는 디렉터리에 소켓을 두면 같은 머신의 다른 계정이 접속할 수 있고, 경로 선점도 가능하다. 라이브러리는 이 사실을 드러내지 않은 채 "same-user"라는 인상을 주고 있었다 — Unix 기본값(0600)과 같은 문장으로 설명했기 때문이다.

## 결정

1. **fail-closed opt-in**: `UdsListenerOptions.AllowAnyLocalUser`(기본 `false`)를 추가한다. Windows에서 이 값이 `false`인 채 `Start`하면 **`bind` 전에** `PlatformNotSupportedException`을 던진다. Unix에서는 의미가 없다(파일 퍼미션이 경계).
2. **이름이 경계를 말한다**: `AllowAnyLocalUser`는 "부모 디렉터리 ACL이 허용하는 모든 로컬 계정이 접속할 수 있다"를 수용한다는 뜻이고, 기본값이 `false`이므로 수용은 항상 명시적이다. 같은 계열의 선례(`RudpListener.AllowInsecurePlaintextDefaults`)와 어휘를 맞췄다.
3. **문서에 위협 모델 표를 둔다**: 플랫폼별 "누가 접속할 수 있는가"와 "라이브러리가 강제하는 것"([[../03-Reference/Configuration|Configuration]] `UDS 위협 모델`). Windows에서 계정 전용 디렉터리(`%LOCALAPPDATA%` 등)를 쓰라는 처방과, 커널 강제 same-user가 계약의 일부라면 **Named Pipe**(`IpcListenerOptions.CurrentUserOnly`, 기본 `true`)를 쓰라는 안내를 함께 둔다.
4. **기존 Windows UDS 호출부는 opt-in을 명시해야 한다** — 이는 의도된 소스·동작 변경이다(3.4.0). 테스트·샌드박스는 헬퍼(`UdsTransportTests.NewListener`)와 `--uds-selftest`에서 명시한다.

## 기각한 대안

- **경고 로그만 남기고 기동**: 안전 기본값이 아니다. 경고는 로그를 보지 않는 배포에서 사라지고, 경계가 없는 채로 서비스가 뜬다. 이 저장소의 fail-closed 선례(`RudpListener` 평문 기본 키, `chmod` 실패 시 기동 거부, 기존 경로 삭제 거부)와도 어긋난다.
- **소켓 파일에 SDDL/DACL을 직접 설정**: AF_UNIX 소켓 파일은 파일시스템 재분석 지점이라 일반 파일 DACL 적용이 보장되지 않고, .NET BCL에 이식 가능한 API도 없다. 커널·런타임 동작에 의존하는 보안 경계는 버전업 한 번에 조용히 바뀔 수 있다.
- **Windows에서 UDS를 아예 거부**: 전송 자체는 동작하고(경로 기반, 동시 서버 다수) Named Pipe보다 나은 경우가 있다. 문제는 "경계가 무엇인지 말하지 않은 것"이지 전송의 존재가 아니다.
- **기본값 `true`(종전 동작 유지) + 문서만**: 조용한 구멍을 그대로 둔다. 이 라이브러리는 서버·게이트웨이에서 쓰이므로 기본이 안전해야 한다.

## 결과

- Windows UDS 사용자는 한 줄(`AllowAnyLocalUser = true`)을 추가해야 하며, 그 줄이 "경계는 부모 디렉터리 ACL"이라는 사실을 코드에 남긴다. Unix 사용자는 영향 없다.
- 서버 권위(누가 무엇을 할 수 있는가)는 여전히 앱 핸드셰이크의 몫이다 — 라이브러리는 **어느 계정이 소켓에 닿을 수 있는가**까지만 좁힌다.
- 회귀 장벽: `UdsTransportTests.Uds_Start_OnWindows_RequiresExplicitLocalUserOptIn`이 opt-in 없이 기동이 거부되고 소켓 파일이 만들어지지 않는 것을 확인하고, 옵션 기본값(`false`)도 함께 고정한다.
