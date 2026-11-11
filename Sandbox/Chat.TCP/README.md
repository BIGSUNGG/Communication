# Chat.TCP — TCP 스택 수동 검증 샘플

`Communication.Network.TCP`로 만든 최소 채팅. 연결·메시지·끊김 확인이 목적이다.

## 실행

```bash
dotnet build Sandbox/Chat.TCP

# 터미널 1 — 서버 (기본 포트 32000)
dotnet Sandbox/Chat.TCP/bin/Debug/net10.0/Chat.TCP.dll server [port]

# 터미널 2 — 클라이언트
dotnet Sandbox/Chat.TCP/bin/Debug/net10.0/Chat.TCP.dll client [port] [이름]
```

입력한 줄은 서버 경유로 방 전체에 방송된다. `exit`로 종료.

## 확인 포인트

- 서버: `client accepted — total N` / `client left (Remote)`
- 클라이언트: 접속 후 `disconnected: Local` (exit 시) 또는 `Remote` (서버 종료 시)
- 직렬화는 샘플 로컬 `JsonChatConverter` — 라이브러리는 `IMessageConverter` 주입만 계약한다.

## 방송 증폭 제한 (샌드박스 항목 7)

채팅 서버는 수신 메시지를 **방의 모든 피어**에게 방송한다 — 한 클라이언트가 초당 R개를 보내면 서버는 초당 R × (방 크기 − 1)회 송신을 하게 되어, 클라이언트 하나로 서버 송신 예산을 방 크기만큼 증폭시킬 수 있다. 이 샘플은 `Sandbox/Chat.Shared`의 `BroadcastRateLimiter`(수신자별 토큰 버킷, 기본 20 msg/s·burst 20)로 **수신자당 송신 속도**를 제한하고, 한도를 넘는 방송은 그 수신자에게만 버린다(연결은 유지, `ChatHandler.DroppedBroadcasts`로 집계). 라이브러리 기능이 아니라 샘플의 방어 예시이며, 실제 앱은 인증 게이트·수신 레이트 제한과 함께 자체 정책을 세워야 한다 — `Document/04-Guides/Security` 참조.

