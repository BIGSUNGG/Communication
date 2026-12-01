---
project: DS_Communication
type: overview
status: draft
tags: [overview, moc]
updated: 2026-12-01
---

# Home — DS_Communication

연결형 통신 라이브러리 재작성 설계 문서의 시작점.

## 지금 상태

- **설계**: 앱이 Session 생성, Session-only 끊김(늦은 구독자 즉시 재생 보장), Converter IBufferWriter/Span, TCP/RUDP, **재접속·하트비트는 앱**, TCP keep-alive 기본 활성(60s/15s/4회)
- **전송 보안(옵션)**: TCP TLS(SslStream, 2.1.0+) · RUDP DTLS 1.2(BouncyCastle, 2.5.0+, 핀닝 권장) · CRC32c 무결성(2.2.0+) · **상호 TLS·런타임 인증서 회전**(3.0.0+) · UDS 소켓 파일 권한·피어 UID · **Windows UDS는 부모 디렉터리 ACL이 경계(opt-in 필수, 3.4.0)** · 스트림·레이트 리밋 상한(`StreamOptions`·`ReceiveRateLimitOptions`) — [[../04-Guides/Security|Security]] · [[../04-Guides/Getting-Started|Getting-Started]] §6
- **구현 순서**: Shared → Test → TCP(+Sandbox) → RUDP(+Sandbox) → IPC.Stream(+Sandbox) → TCP_IOCP(보류) — [[Implementation-Roadmap]]
- **구현**: Shared + TCP + RUDP + IPC.Stream(Named Pipe + UDS, ADR [[../05-Decisions/0013-ipc-stream-named-pipe|0013]]·[[../05-Decisions/0015-uds-transport-and-mtls-rotation|0015]]) 완료 — 테스트 **423** 통과(2026-12-01 측정), NuGet **3.4.2**(8 패키지, csproj 반영·미게시), `Sandbox/Chat.TCP`·`Chat.RUDP`·`Chat.IPC`(`--selftest`, IPC는 `--uds-selftest`도)와 `Chat.RUDP --tls-selftest` 실행 검증, CI는 **ubuntu + windows** 매트릭스(2026-11-30). TCP_IOCP는 **니즈·벤치마크 근거 확보 전 보류**(2026-09-08)
- **3.1~3.3 기능(모두 옵트인, 기본값이면 와이어·동작 불변)**: QoS 우선순위·범주 예산([[../05-Decisions/0016-qos-and-payload-compression|ADR 0016]]) · 페이로드 압축 · 스트리밍 채널([[../05-Decisions/0017-streaming-channel|0017]] — [[../04-Guides/Streaming|Streaming]]) · 수신 레이트 리밋·재접속 서킷 브레이커([[../05-Decisions/0018-rate-limit-and-circuit-breaker|0018]]) · 무음 연결 회수(`IdleTimeout`)
- **3.4.0 감사 수정(2026-12-01)**: Unix keep-alive 조정값 적용(관리 `SocketOptionName`) · 압축 프레임을 해제 후 크기로 레이트 리밋 청구 · Windows UDS opt-in(`AllowAnyLocalUser`, [[../05-Decisions/0019-windows-uds-local-user-boundary|ADR 0019]]) · `Disconnected` 구독자 예외 격리 · `SendOptions` `init` 전용
- **3.4.1 감사 수정(2026-12-01)**: `RudpListener.Start`의 서버 인증서 검증(null·개인 키 없음·만료 거부, 소켓 전) · Unix IPC 이름 잠금 0700/0600(실패 시 기동 거부)
- **3.4.2 감사 수정(2026-12-01)**: TLS 리스너 `Stop()` 경합에서 평문 채널 유출 차단(인증서 없으면 연결 폐기) · `FrameTimeout`/`IdleTimeout`에 `MaxTimeoutLimit`(≈49.7일) 상한 검증 · 수신 레이트 리밋 바이트 예산을 `int.MaxValue`로 포화해 압축 해제 한도 음수 붕괴 방지
- **감사·인계**: [[Audit-Full-Scan|5개 영역 전수 감사]] · [[Proposals-Upstream|DS_RPC 활용 제안]]
- **아카이브**: `Legacy/`

## 읽기 맵

1. [[../01-Overview/Scope|Scope]] · [[Feature-Spec]]
2. [[../02-Architecture/Overview|Overview]]
3. [[Code-Structure]]
4. [[../02-Architecture/Data-Flow|Data-Flow]]
5. [[../02-Architecture/Components|Components]]
6. [[Session]] · [[Pipeline]] · [[Channel]] · [[Handler]]
7. [[../03-Reference/Public-API|Public-API]] · [[../04-Guides/Getting-Started|Getting-Started]] · [[Implementation-Roadmap]] · [[../03-Reference/Packages|Packages]]
8. [[../04-Guides/Security|Security & Production Checklist]] · [[../04-Guides/Troubleshooting|Troubleshooting]] — 단절 사유 진단
9. ADR [[0001-transport-channel-abstraction]] … [[0007-rudp-three-way-split-and-polling]] · [[0008-tcp-tls-sslstream|0008 TCP TLS]] · [[0009-rudp-tls-dtls|0009 RUDP TLS]] · [[0013-ipc-stream-named-pipe|0013 IPC.Stream]] · [[0014-commercial-hardening-batch|0014 경화]] · [[0015-uds-transport-and-mtls-rotation|0015 UDS·mTLS 회전]] · [[0016-qos-and-payload-compression|0016 QoS·압축]] · [[0017-streaming-channel|0017 스트리밍]] · [[0018-rate-limit-and-circuit-breaker|0018 리밋·브레이커]] · [[0019-windows-uds-local-user-boundary|0019 Windows UDS 경계]] · [[0020-connection-attempt-rate-limit|0020 시도 레이트]]

AI·에이전트: [[../00-AI/CONTEXT|CONTEXT]]부터.

## 형제 스택

DS_RPC → DS_MessageProtocol + DS_Communication
