---
project: DS_Communication
type: decision
status: accepted
tags: [adr, harness, skills, ai-collaboration]
updated: 2026-09-30
---

# ADR 0011 — 기능 변경 시 에이전트용 Skills 갱신 규칙 (AGENTS.md 원칙 1 확장)

- 날짜: 2026-09-30
- 상태: 승인(적용 완료)
- 관련: [[0010-harness-switch-to-pi|ADR 0010]], [[../00-AI/HARNESS|HARNESS]], [[../03-Reference/Public-API|Public-API]]

## 배경

에이전트용 사용서 스킬 `skills/communication/SKILL.md`(2026-09-30 신규)는 이 라이브러리를 다른 프로젝트에서 사용하는 에이전트를 위한 단일 진실 공급원이다. 그런데 하네스의 문서 동기화 규칙(AGENTS.md 핵심 원칙 1)과 감시 훅(doc-guard)은 `Document/` Vault만 대상으로 한다 — `Source/`의 공개 계약이 바뀌어도 스킬 파일이 갱신되지 않아도 경고가 없고, 규칙 문서 어디에도 스킬 갱신 의무가 없었다. 스킬이 낡으면 스킬을 읽고 코딩하는 에이전트가 잘못된 API를 사용하게 된다.

## 결정

1. **AGENTS.md 핵심 원칙 1 "문서 우선"에 Skills 갱신 규칙 추가** — 공개 계약(공개 API 시그니처, 동작·예외 계약, 옵션 기본값)이 바뀌는 기능 변경 시 `skills/communication/SKILL.md`를 같은 세션에서 반영한다. 외부에서 관찰되지 않는 내부 리팩토링은 갱신 불필요하며, 생략 시 이유를 보고한다(기존 문서 갱신 예외 보고 관행과 동일).
2. **수정 대상은 AGENTS.md 단일 파일로 한정** (사용자 결정) — doc-guard 훅(`.pi/extensions/doc-guard.ts`)은 수정하지 않는다. 훅은 `Document/` 미갱신 감시라는 기존 역할을 유지하고, Skills 반영은 자동 로드되는 원칙 문서의 규칙으로 유도한다. doc-sync 스킬·HARNESS.md도 이번에는 건드리지 않는다 — 필요해지면 후속 변경으로 훅 감시·절차 표를 확장할 수 있다(본 ADR은 그 선례를 기록한다).

## 결과

- 수정: `AGENTS.md`(원칙 1에 Skills 갱신 불릿 1건 추가).
- 무변경: `Source/`, `.pi/`(훅·스킬), `Document/00-AI/HARNESS.md`, `skills/communication/SKILL.md` 본문.
- 남는 간극(수용): doc-guard가 Skills 미갱신을 자동 감시하지 않음 — 규칙 위반 시 훅 경고가 아니라 리뷰·사용자에 의존한다. 감시 자동화가 필요해지면 doc-guard 확장을 후속 ADR로 검토한다.
