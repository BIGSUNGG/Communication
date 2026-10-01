---
project: DS_Communication
type: decision
status: accepted
tags: [adr, ipc, transport, named-pipe]
updated: 2026-10-01
---

# ADR 0013 — IPC.Stream 스택: Named Pipe 채택, TCP_IOCP 대신 다음 단계로

- 날짜: 2026-10-01
- 상태: 승인(적용 완료)
- 관련: [[0010-harness-switch-to-pi|ADR 0010]], [[../02-Architecture/Channel|Channel]], [[../02-Architecture/Implementation-Roadmap|Implementation-Roadmap]], [[../03-Reference/Packages|Packages]]

## 배경

동일 머신 서버 간 통신(예: 게이트웨이↔게임 서버)에 쓸 IPC 전송이 필요하다. 로드맵 5단계는 TCP_IOCP였으나 2026-09-08 니즈 확인 전 보류 상태였고, 반대로 IPC에는 실사용 니즈가 확인됐다(2026-10-01 사용자 결정). `Document/03-Reference/Packages.md`에는 `Communication.IPC.Stream`(Named Pipe/UDS → `IByteChannel`)·`Communication.IPC.SharedMemory`가 후속으로 등록되어 있었다.

## 결정

1. **전송으로 Named Pipe(System.IO.Pipes) 채택** — .NET에서 크로스플랫폼(Windows 네이티브 named pipe, Unix는 소켓 기반 구현)이고 `PipeStream`이 `Stream`이라 `IByteChannel` 어댑터가 간단하며, Windows ACL 보안·인스턴스 관리가 내장돼 있다. **UDS는 필요 시 추후 전송으로 추가할 수 있다**(본 ADR이 그 확장 근거를 남긴다).
2. **단일 패키지 `Communication.IPC.Stream`** — Packages.md 「나머지 스택은 1 패키지」 규칙 준수. 네임스페이스 `Communication.IPC.Stream`, 의존 `Communication.Shared`만. 공개 타입: `NamedPipeByteChannel`(`IByteChannel`), `IpcConnector`(단일 비행·`Channel` 시도 시작 시 null), `IpcListener`(최신 구독자·`MaxConnections` 슬롯 회수), `IpcSession`(`Session` 파생, TCP 선례와 동일한 생성자), `IpcTransportOptions`(`ConnectTimeout`·`MaxConnections`만 — 파이프엔 Nagle/keep-alive 해당 없음, YAGNI).
3. **공개 계약은 TCP 선례를 그대로 따른다** — 연결 실패=`false`·취소=`OperationCanceledException`, `Disconnected` 1회·늦은 구독 재생, 끊긴 세션 송신=faulted Task, `MaxConnections` 초과 수락 즉시 닫기·`Accepted` 미노출.
4. **플랫폼 노트를 계약에 명시** — Windows는 인스턴스 다중 수락, Unix는 파이프명당 활성 서버 인스턴스 1개(플랫폼 제약)로 활성 연결 끊김 시까지 50ms 백오프 후 다음 인스턴스 생성 재시도. 다중 연결 Unix IPC가 필요해지면 UDS 후속 스택으로 한다.
5. **`IpcListener.Stop()`은 수락 루프 종료까지 bounded(2초) 대기 후 반환** — 파이프는 인스턴스별 핸들이라 제거가 비동기면 Stop→재시작 직후 연결이 "폐기 중 인스턴스"에 붙어 connect 성공 직후 단절·`Accepted` 미발생 창구가 생긴다(TCP는 단일 리스닝 소켓이라 이 창구가 없음). 재시작 직후 연결이 안정적으로 수락되는 것이 로드맵 샌드박스·테스트 관례에서 요구되는 동작이다.
6. **로드맵 순서 교체** — 5단계를 IPC.Stream으로 하고 TCP_IOCP는 6단계로 후순(보류 사유·재검토 조건 유지). 배포 태그 `ipc/v*`를 워크플로·Packages.md에 추가.

## 결과

- 신설: `Source/Communication.IPC.Stream/`(5 파일), `Test/Communication.Tests/IpcStreamTests.cs`(11건 — Windows 전용 다중 수락 테스트는 런타임 가드), `Sandbox/Chat.IPC`(채팅+`--selftest`).
- 갱신: `Communication.sln`(IPC 2프로젝트 등록), `.github/workflows/{ci,nuget-publish}.yml`(IPC 셀프테스트·`ipc/v*` 태그·publish-ipc 잡), Implementation-Roadmap·Scope·CONTEXT·Packages, `skills/communication-ipc-stream/` + AGENTS.md Skills 규칙.
- 무변경: 기존 스택(TCP·RUDP·Shared) 공개 계약·동작.
- 남는 간극(수용): Unix 파이프명당 동시 연결 1개, 파이프 ACL 커스터마이징(기본 same-user), IPC.SharedMemory·UDS 미구현.
