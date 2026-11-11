# Chat.IPC — IPC.Stream 스택 수동 검증 샘플

`Communication.IPC.Stream`(Named Pipe)로 만든 최소 채팅. 연결·메시지·끊김 확인이 목적이다. 같은 머신 프로세스 간 통신이므로 서버·클라이언트를 서로 다른 터미널에서 띄운다.

## 실행

```bash
dotnet build Sandbox/Chat.IPC

# 터미널 1 — 서버 (기본 파이프명 ds-chat-ipc)
dotnet run --project Sandbox/Chat.IPC -- server

# 터미널 2 — 클라이언트
dotnet run --project Sandbox/Chat.IPC -- client ds-chat-ipc alice

# 자동 검증 (CI·스모크)
dotnet run --project Sandbox/Chat.IPC -- --selftest
```

## 플랫폼 노트

- Windows: 파이프 인스턴스 다중 수락 지원 — 여러 클라이언트 동시 접속.
- Unix: 파이프명당 활성 연결 1개(플랫폼 제약) — 다중 연결이 필요하면 연결마다 다른 파이프명을 쓰거나 향후 UDS 스택을 사용한다.

## 방송 증폭 제한 (샌드박스 항목 7)

채팅 서버는 수신 메시지를 **방의 모든 피어**에게 방송한다 — 한 클라이언트가 초당 R개를 보내면 서버는 초당 R × (방 크기 − 1)회 송신을 하게 되어, 클라이언트 하나로 서버 송신 예산을 방 크기만큼 증폭시킬 수 있다. 이 샘플은 `Sandbox/Chat.Shared`의 `BroadcastRateLimiter`(수신자별 토큰 버킷, 기본 20 msg/s·burst 20)로 **수신자당 송신 속도**를 제한하고, 한도를 넘는 방송은 그 수신자에게만 버린다(연결은 유지, `ChatHandler.DroppedBroadcasts`로 집계). 라이브러리 기능이 아니라 샘플의 방어 예시이며, 실제 앱은 인증 게이트·수신 레이트 제한과 함께 자체 정책을 세워야 한다 — `Document/04-Guides/Security` 참조.
