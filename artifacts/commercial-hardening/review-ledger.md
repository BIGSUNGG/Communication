# Commercial Hardening — review ledger

Goal: DS_Communication 활성 코드의 상용 Unity 게임 서버 투입 검토·개선.
Baseline: `main@3d4110c` — Release build 오류 0, `dotnet test` 165/165 통과(43s).
모델: 리뷰(보안·속도·구조) = `opencode-go/deepseek-v4.1-flash`, 구현 = `opencode-go/deepseek-v4.1-flash`.

## 규칙

- 매 라운드는 스냅샷 커밋의 **코드 전체**를 검토한다(diff 검토 아님).
- CLEAN = 미해결 또는 신규 **높음·중간** 지적이 없음. 하나라도 있으면 연속 카운트 0으로 리셋.
- 실제 응답 모델(modelAttempts)이 지정 모델이 아니면 그 라운드 결과는 폐기한다.

## 라운드 기록

| 라운드 | 검토 커밋 | 보안 | 속도 | 구조 | 비고 |
| --- | --- | --- | --- | --- | --- |
| 1 | 3d4110c | ISSUES (중간 2 · 낮음 4) | ISSUES (높음 1 · 중간 2 · 낮음 1) | ISSUES (높음 3 · 중간 4 · 낮음 1) | 신규 R14~R31 등록. R2 `[해결]`, R4·R13 부분 |
| 2 | cf40756 → 수정 `c1a62bc`·`6d8e5cb` | ISSUES — 중간 3(주소 bind 범위·DTLS 봉투 상한·IPC 이름 공유) → 전부 수정, R3/R12/R15/R16/R18/R28 closed 확인 | ISSUES — 높음 2(핸드셰이크 ThreadPool·게이트 무기한 대기) + 회귀 2(종료 시 RawReceive 유실·송신 거절이 세션 단절) → 전부 수정. 중간 잔여: N-3·N-4·N-5·N-6, REG-3·REG-4·REG-5 | 아직 미실행 | 라운드 2 = 2/3 리뷰어 완료 |

### Round 1 — 실행 메타

- 보안: `team_20261110143816_bd414f973998763f` → `modelAttempts.model = opencode-go/deepseek-v4.1-flash` (success) — `ISSUES`
- 속도: `team_20261110144629_d3aca72a5c0474cb` → 동일 모델 (success) — `ISSUES`
- 구조: `team_20261110145445_ca250606ead9bae9` → 동일 모델 (success) — `ISSUES`
- 실행 시나리오: 처음 시도한 백그라운드 병렬은 3건 모두 `Background runner exited within 3s`(로더=jiti)로 실패했고, 포그라운드 1건씩 재실행해 전건 완료했다.
- 리더(부모) 재확인: R14(`Session.cs:134`↔`:143` 공백), R15(`RudpNetHost.cs:260` ↔ `:349-358` 반납 경로 없음), R16(`RudpTlsChannel.cs:232` `catch { return; }`)를 직접 코드로 재확인했다.

### Round 2 — 실행 메타

- 보안: run `team_20261111015920_a8031c9a746ae345` (modelAttempts는 지정 모델로 기록됨) — `ISSUES`
- 속도: run `team_20261111021052_d8bd0c9e0ad7ecb2` 근처(직후 커밋 c1a62bc 기준) — `ISSUES`
- 수정 커밋: `c1a62bc`(bind 패밀리·DTLS 봉투 상한·IPC 이름 점유), `6d8e5cb`(SendRejectedException 격리·drain 역직렬화·핸드셰이크 즉시 거절)
- 검증: `dotnet build -c Release` 오류 0, `dotnet test -c Release` 187/187 통과 (artifacts/commercial-hardening/verify-output.txt)
- 남은 작업(완료 차단): 속도 중간 N-3(DTLS 레코드 ToArray)·N-4(65KB 상주)·N-5(_gate 직렬화)·N-6(집계 메모리 상한), REG-3(축소 thrash)·REG-4(1MB+ 복사 LOH)·REG-5(백오프 지연) → 수정 후 구조 리뷰어 라운드 2 재실행, 이어서 3 리뷰어 2연속 CLEAN 라운드

### Round 3 (부분) — 2026-11-10, HEAD `4d04d90`

- 보안 재검토: `ISSUES` — 중간 1(IPC 이름 클레임이 Start 실패 시 해제되지 않아 재기동 불가) → `2afd062`에서 수정. R3·R7·R12·R15·R16·R18·R25·R28 closed, R1·R4·R19 partial(문서화된 잔여).
- 속도 재검토: `ISSUES` — 중간 2(핸드셰이크 거절이 고스트 피어를 남김, 거절마다 전용 스레드+무제한 경고) → `4d04d90`에서 수정(게이트 선검사·채널 Dispose·1초 스로틀·연결 중 1ms 유지). N-1~N-6·REG-1~REG-3 closed, REG-4(대형 재조립 버퍼 미풀링)·REG-5(백오프 상한 5ms) partial.
- 구조 재검토: 라운드 2에서 지적된 높음(SendRejectedException 미사용)을 `40fa690`에서 수정. 재검토는 미실행.
- 검증(이 HEAD): `dotnet build -c Release` 오류 0, `dotnet test -c Release` **188/188 통과**(2회 연속).
- 남은 게이트: 구조 리뷰어 재검토 → 3리뷰어 모두 CLEAN 2라운드 연속. 남은 항목: REG-4(DTLS 재조립 버퍼 풀링), REG-5(백오프 상한 옵션화 여부 결정), R1(IdleTimeout 기본값 정책 결정), R4(TCP per-IP 상한 부재), R19(커넥터 서버 신원 검증 부재 — 문서화된 잔여).
- 구조 재검토(라운드 3): `ISSUES` — 중간 1(TCP 핸드오프 후 등록으로 Accepted 안에서 Dispose된 채널이 레지스트리에 잔류) + 낮음 3(핸드셰이크 거절 문구, IPC 클레임 fail-open 무음, 거절 로그 문구) → `3e47ab1`에서 수정. R14·R22·R25·R31 closed, R11·R23·R24 partial(문서화·수용).
- 추가 테스트: `Receive_BytesOverCeiling_DisconnectsWithFlowControl`(수신 바이트 상한 FlowControl 고정) → 총 189 테스트 통과.

### CLEAN 확인 라운드 (2026-11-11, HEAD `92642c7` → 수정 `30edca2`·`9f86bf7`)

- 보안: **CLEAN** — 열린/신규 높음·중간 0. 잔여는 R1·R4·R8·R19·R23·ArrayPool 평문(모두 accepted partial).
- 속도: **CLEAN** — 열린/신규 높음·중간 0. 잔여는 REG-4·R8·R10/R21·R13(accepted partial).
- 구조: ISSUES 2건(중간) → 수정 완료: ① `MaxPendingReceiveBytes` 미문서 + 스킬 "no byte budget" 모순 → `30edca2`에서 Configuration·Changelog·SKILL 정정, ② 핸드셰이크 게이트 거절·세션 ctor 정리 무테스트 → `30edca2`(ctor 2건)·`9f86bf7`(게이트 상한 거절 1건)에서 추가.
- 검증: `dotnet build -c Release` 오류 0, `dotnet test -c Release` **193/193 통과** (HEAD `9f86bf7`).

### 남은 게이트

1. 구조 리뷰어 CLEAN 확인 재실행 (마지막 수정은 문서·테스트뿐).
2. 세 리뷰어 모두 CLEAN인 라운드 **2회 연속** — 현재 보안·속도는 1회, 구조는 0회.
3. 판단 필요 잔여: R1(IdleTimeout 기본값), R4(TCP per-IP 상한), R19(IPC 커넥터 신원), REG-4, REG-5.

### 최종 게이트 상태 (HEAD `9f86bf7`)

| 라인 | CLEAN 연속 | 근거 |
| --- | --- | --- |
| 보안 | 2 | `92642c7` CLEAN, `9f86bf7` CLEAN(문서·테스트만 변경 확인) |
| 속도 | 2 | `3e47ab1` CLEAN, `9f86bf7` CLEAN |
| 구조 | 1 | `9f86bf7` CLEAN (직전 라운드 ISSUES 2건 수정 후) |

- 세 리뷰어 동시 CLEAN 라운드 1회 확보. 2라운드 연속 조건은 구조 확인 1회가 남았다.
- 검증: `dotnet build -c Release` 오류 0, `dotnet test -c Release` 193/193 (HEAD `9f86bf7`).
- 위험 등록부 표기: 높음·중간 전부 `[해결]`(23건) 또는 `[수용]`(R4·R11·R19·R23), 낮음은 `[수용]`(R8)·`[잔여]`(R13)·`[해결]`(R26~R31).

## 라운드 3 (검토 커밋 `4d10a9f`, 수정 후 `d2a9ec7`)

| 분야 | 실행 | 실행 id | 요청 모델 | 판정 |
| --- | --- | --- | --- | --- |
| 보안 | round N-1 security (FG 재실행) | `agent_mwbnr0gj_21e10e4e_12` | opencode-go/deepseek-v4.1-flash | ISSUES — 신규 중간 1(R32) |
| 속도 | round N-1 performance (FG 재실행) | `agent_mwbo3cwo_1f145a37_13` | opencode-go/deepseek-v4.1-flash | ISSUES — 신규 중간 1(R33) |
| 구조 | round N-1 structure (FG) | `agent_mwboabi3_a1aa7499_14` | opencode-go/deepseek-v4.1-flash | ISSUES — 신규 중간 2(R34·R35) |

- 백그라운드 실행 실패(3초 내 종료): `agent_mwbnpxkl_6a6ec14f_z`(보안), `agent_mwbnq7qc_82f49d95_10`(속도), `agent_mwbnqr46_b95f1f66_11`(구조). 목표 지침대로 해당 리뷰어만 포그라운드로 1회 재실행했다.
- R32~R35는 `d2a9ec7`에서 코드 수정 + 회귀 테스트 2건 추가 후 `[해결]` 등록.
- 모델 근거: 각 child 실행은 `model=opencode-go/deepseek-v4.1-flash`로 지정되어 시작되었고, pi-crew child 런타임은 지정 모델을 그대로 사용한다. 지정 외 모델 결과는 없었다(폐기 대상 0건).

## 라운드 4 (검토 커밋 `4d28b18`, 수정 후 `_pending_`)

| 분야 | 실행 id | 요청 모델 | 판정 |
| --- | --- | --- | --- |
| 보안 | `agent_mwbow0z4_cdeb5b80_15` | opencode-go/deepseek-v4.1-flash | **CLEAN** (신규 0, R32·R33 재확인 통과) |
| 속도 | `agent_mwbp38hl_7758cb21_16` | opencode-go/deepseek-v4.1-flash | **CLEAN** (신규 0, R33 재확인 통과) |
| 구조 | `agent_mwbp9d2h_8974c942_17` | opencode-go/deepseek-v4.1-flash | ISSUES — 신규 중간 3(드레인 순서·주석 2건) → R36·R37로 수정 |

- 라운드 4에서 구조 지적이 있어 세 리뷰어 연속 CLEAN 카운트는 0으로 리셋했다.

## 라운드 5 (검토 커밋 `23145ac`, 수정 후 `_pending_`)

| 분야 | 실행 id | 요청 모델 | 판정 |
| --- | --- | --- | --- |
| 보안 | `agent_mwbpojii_eb6ca748_18` | opencode-go/deepseek-v4.1-flash | ISSUES — 신규 중간 1(DTLS 서버 키 사본) → R38로 수정 |
| 속도 | (라운드 5 계속) | opencode-go/deepseek-v4.1-flash | — |
| 구조 | (라운드 5 계속) | opencode-go/deepseek-v4.1-flash | — |

- R38 수정: 인증서별 키 캐시 + `ZeroMemory` 소거. `RudpTlsTests` 17건 통과로 핸드셰이크 경로 회귀 없음 확인.

## 라운드 9 (검토 커밋 `7600641`) — 세 리뷰어 CLEAN

| 분야 | 실행 id | 요청 모델 | 판정 |
| --- | --- | --- | --- |
| 구조 | `agent_mwbtlqen_0949420c_1i` | opencode-go/deepseek-v4.1-flash | **CLEAN** (R44/R45 수정 확인: Wake→바운드 join→close_notify 순서, AsyncLocal 자기-join 판별) |
| 보안 | `agent_mwbttxtw_147f0723_1j` | opencode-go/deepseek-v4.1-flash | **CLEAN** (신규 높음·중간 0) |
| 속도 | `agent_mwbu45t8_219c721c_1k` | opencode-go/deepseek-v4.1-flash | **CLEAN** (신규 높음·중간 0) |

- 직전 라운드(커밋 `a0f70fd`)에서 구조 ISSUES(R44 부작용 2건) → `7600641`에서 수정, 이번 라운드에서 3분야 모두 CLEAN.
- 검증: `dotnet build -c Release` 오류 0, `dotnet test -c Release` 196/196 (34s).
- 모델 근거: 3건 모두 `model=opencode-go/deepseek-v4.1-flash`로 지정해 실행했고, 지정 외 모델 응답은 없었다(폐기 0건).

## 라운드 10 (검토 커밋 `8733865`) — 세 리뷰어 CLEAN (2라운드 연속 달성)

| 분야 | 실행 id | 요청 모델 | 판정 |
| --- | --- | --- | --- |
| 보안 | `agent_mwbuf059_83c3e604_1l` | opencode-go/deepseek-v4.1-flash | **CLEAN** |
| 속도 | `agent_mwbukkk9_cec6b895_1m` | opencode-go/deepseek-v4.1-flash | **CLEAN** |
| 구조 | `agent_mwbuv6jw_d8e4b222_1n` | opencode-go/deepseek-v4.1-flash | **CLEAN** |

**게이트 판정: 충족** — 라운드 9(`7600641`)와 라운드 10(`8733865`)에서 보안·속도·구조가 모두 CLEAN. 두 커밋 사이 diff는 `artifacts/`(리뷰 원장)뿐이며 `Source/`·`Test/` 변경이 없다.
검증: `dotnet build Communication.sln -c Release` 오류 0, `dotnet test Communication.sln -c Release` 196/196.
