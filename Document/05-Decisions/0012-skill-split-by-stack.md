---
project: DS_Communication
type: decision
status: accepted
tags: [adr, skills, ai-collaboration]
updated: 2026-09-30
---

# ADR 0012 — 에이전트용 스킬을 스택별로 분할 (Shared·TCP·RUDP)

- 날짜: 2026-09-30
- 상태: 승인(적용 완료)
- 관련: [[0011-agents-skill-sync-rule|ADR 0011]], [[../00-AI/HARNESS|HARNESS]]

## 배경

`skills/communication/SKILL.md`(ADR 0011에서 갱신 규칙 대상이 된 통합 사용서, 389줄)는 세 스택의 내용을 한 파일에 담는다. 통합 구조의 한계: ① RUDP만 쓰는 에이전트에게 TCP/TLS 내용이 노이즈가 되고, ② "각 파트를 더 자세히" 쓸수록 단일 파일이 하네스 로드 시 컨텍스트 비용으로 돌아오며, ③ 스택별 기여가 한 파일에서 충돌한다. Agent Skills는 스킬 단위 트리거·로드가 표준이므로, 사용 에이전트가 필요한 스택의 매뉴얼만 로드하는 구조가 자연스럽다.

## 결정

1. **3스킬 분할** — `skills/communication-shared/`(Shared 레이어: 세션·파이프라인·컨버터·핸들러·프레이밍·큐 튜닝·커스텀 채널), `skills/communication-tcp/`(TCP 스택 전체: 커넥터·리스너·세션·옵션·SslStream TLS), `skills/communication-rudp/`(RUDP 스택 전체: 배달 방식·DTLS·CRC32c·폴링 모델·MTU 가드). 각 스킬은 필수 섹션 Overview / Exception & Error / Advanced를 포함하고 해당 스택 공개 멤버를 전수 다루는 완결 매뉴얼(250줄 이상)로 쓴다. 스택 스킬은 공통 개념을 `communication-shared`로 상호 참조한다.
2. **통합 스킬 삭제** — `skills/communication/SKILL.md`는 제거한다. 3스킬과 공존하면 중복·모순 유지보수 비용이 크고, 개요 전용으로 남기면 트리거 시 낡기 쉬운 4번째 문서가 된다. 이용 흐름(공통 개념 → 스택 매뉴얼)은 스킬 간 상호 참조로 대체한다.
3. **AGENTS.md 갱신 규칙 경로 교체** — 핵심 원칙 1의 Skills 갱신 대상을 "변경 계층에 따라 communication-shared / communication-tcp / communication-rudp 중 해당 스킬(여러 계층이면 전부)"로 수정한다. ADR 0011이 정한 규칙(공개 계약 변경 시 같은 세션 반영) 자체는 유지되며, 본 ADR은 0011의 대상 경로 표기를 대체한다.
4. **내용 기준** — 기존 통합본을 초안으로 하되 Document/ 문서와 Source/ 공개 코드를 재대조해 보강한다(스택별 전수 멤버 커버리지, 옵션 필드별 표, 예외 관측 경로, 코드 예제).

## 결과

- 신설: `skills/communication-shared/SKILL.md`(291줄), `skills/communication-tcp/SKILL.md`(298줄), `skills/communication-rudp/SKILL.md`(265줄).
- 삭제: `skills/communication/SKILL.md`.
- 수정: `AGENTS.md`(원칙 1 Skills 갱신 불릿의 대상 경로).
- 하네스 훅(doc-guard)은 여전히 `Document/`만 감시한다 — ADR 0011의 수용 간극(스킬 자동 감시 없음)은 본 변경으로도 유지된다.
