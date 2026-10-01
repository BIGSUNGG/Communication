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
