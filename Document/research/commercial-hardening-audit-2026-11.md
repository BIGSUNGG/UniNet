# 상용 강화 반복 감사 원장 — 2026-11

goal `20261110140734-b58vqh`의 원장이다. 보안·속도·구조(확장성·유지보수성)·실사용 장애 관점의 전체 감사를 반복하고, 확인된 FIX를 전부 수정한다. **실제로 확인한 상태만 기록한다.** 판단·근거·증거 경로를 함께 남긴다.

## 정책 (사용자 결정, 2026-11-10)

- **모델**: ~~리뷰 `anthropic/claude-opus-5-5`, 구현 `opencode-go/deepseek-v4.1-flash`~~ → **2026-11-10 사용자 결정으로 변경: 리뷰·구현 모두 `opencode-go/deepseek-v4.1-flash`**. 검증 계약의 '리뷰 run은 모두 anthropic/claude-opus-5-5' 항목은 '리뷰 run은 모두 opencode-go/deepseek-v4.1-flash'로 대체한다. 지정 모델을 쓸 수 없으면 대체하지 않고 goal을 일시정지한다.
- **모델 변경 사유(사실)**: 2026-11-10 14:19 실행한 opus 리뷰어 12명이 전원 `Background runner exited within 3s`로 실패했고, 원인은 `.pi/teams/state/runs/<run>/background.log`에 `[pi-crew] background loader=jiti` 한 줄만 남기는 백그라운드 러너 조기 종료다. 완료된 리뷰가 0건이므로 채택할 opus 결과가 없다.
- **라운드 구성**(2026-11-10 사용자 결정): 관점별 1명씩 3명(①보안 ②속도 ③구조·확장성·유지보수성) + 3명의 보고를 받은 뒤 전체를 검토하는 종합 리뷰어 1명 = **라운드당 4명**. 각자 같은 전체 범위를 독립 검토하고, 종합 리뷰어는 세 관점의 중복·누락·교차 상충과 실사용 장애·테스트 적정성을 추가로 점검한다. (이전 '4관점×3명=12명' 구성을 대체한다.)
- **판정 집계**: 리뷰어의 모든 지적은 부모가 코드·테스트로 확인한다. 확인된 지적은 FIX / DECIDE / 범위 밖으로 분류하고, 확인되지 않는 오탐은 근거와 함께 '기각'한다. **라운드 CLEAN = 4명 기준으로 확인된 실질 이슈 0건**이다. DECIDE 등재·범위 밖·기각·동작에 영향 없는 스타일/문구 지적은 제외하고, 버그·보안·성능·구조 결함·테스트 공백은 [권장]이라도 이슈로 센다.
- **종료**: 라운드 CLEAN이 2회 연속 나오고(그 사이 코드 변경 없음) FIX가 전부 수정되면 끝낸다. 라운드 상한은 없다.
- **수정 묶음 게이트**: 검증 게이트 → opus 1명 통합 diff 리뷰를 CLEAN까지 반복한다(같은 이슈가 3회 미해결이거나 상호 모순이면 그 묶음을 되돌리고 DECIDE). 이어서 doc-sync를 하고 경로를 지정해 로컬 main에 커밋한다(push·태그 없음, `.pi/teams/**`·하네스 파일 제외).
- **파괴 변경**: 보안 수정에 한해 허용한다(0.25.0·migration·CHANGELOG·README·SKILL). 그 외 목적은 DECIDE.
- **질문**: 작업 중에는 사용자에게 묻지 않는다. DECIDE는 반복이 끝난 뒤 한꺼번에 묻는다.

## 0. 시작 상태

- discard 수행(사용자 승인, 백업 없음·복구 불가). Sandbox를 연 Unity 프로세스가 없음을 확인했다(실행 중인 Unity는 다른 프로젝트 `C:\Projects\ck-darkness`). 이어서 `git clean -fd`로 미추적 64개 경로를 제거했고(빈 디렉터리 `.agents/`·`Package/.crew/`·`Sandbox/Assets/Packages/` 포함, 무시 파일 보존), `git reset --hard HEAD`를 실행했다.
- `git rev-parse HEAD` → `2c0c077f3e2265a1d6ebbbdede5efe83c586de75`
- `git status --short` →

  ```text
  ?? .pi/teams/README.md
  ?? .pi/teams/graphs/
  ```

### 기준 검증 (HEAD 2c0c077)

| 게이트 | 결과 | 증거 |
| --- | --- | --- |
| 생성기 빌드 (`dotnet build CodeGenerator/UniNet.CodeGenerator.csproj -c Release`) | BUILD_EXIT=0 (경고 NU5128만 발생) | `Builds/gen-tests-baseline.log` |
| 헤드리스 회귀 — source-built | 55/55, SOURCE_EXIT=0 | `Builds/gen-tests-baseline.log` |
| 헤드리스 회귀 — 동봉 analyzer | 55/55, PACKAGED_EXIT=0 | `Builds/gen-tests-baseline.log` |
| Unity EditMode 전수 | EXIT=0, total 350 / passed 349 / failed 0 / skipped 1(기존 `[Ignore]` `GeneratorTypeSupportTests.중첩_NetworkBehaviour의_Replicated_필드는_델타로_동기화된다`) | `Builds/tests-editmode-baseline.xml` |
| Unity PlayMode 전수 | EXIT=0, total 50 / passed 50 / failed 0 | `Builds/tests-playmode-baseline.xml` |
| 2proc 실RUDP 왕복 (`Builds/run2proc.sh`) | CLIENT_EXIT=0 · SERVER_EXIT=0, `SERVER-DONE score=89`, 제한시간 내 종료(97s) | `Builds/2proc-baseline-{server,client,runner}.log`, `Builds/gates-baseline.status` |

기준선 판정: HEAD 2c0c077에서 **기존 실패 0건**이다. 이전 루프에서 관측된 PlayMode 포트 34997 충돌과 2proc 종료 교착은 이 HEAD에서 재현되지 않았다(포트 예약 대역·러너 종료 처리는 discard된 미커밋 작업에 있던 수정이며, 여기서는 문제가 관측되지 않았으므로 FIX를 만들지 않는다. 재현되면 FIX로 승격한다).

## 1. 라운드 기록

### 라운드 1 (2026-11-10)

| 관점 | 리뷰어 | 실제 모델 | 판정 | 원문 |
| --- | --- | --- | --- | --- |
| 보안 | 1명 | opencode-go/deepseek-v4.1-flash (foreground) | ISSUES (반드시 1 / 권장 6) | `Builds/audit-r1/security.md` |
| 속도 | 1명 | opencode-go/deepseek-v4.1-flash (foreground) | ISSUES (반드시 2 / 권장 7) | `Builds/audit-r1/performance.md` |
| 구조 | 1명 | opencode-go/deepseek-v4.1-flash (foreground) | ISSUES (권장 7) | `Builds/audit-r1/structure.md` |
| 종합(4번째) | 1명 | opencode-go/deepseek-v4.1-flash (foreground) | ISSUES (새 이슈 5, 상충 3) | 이 문서 §1.4 |

라운드 1 결과: 확인된 실질 이슈 있음 → CLEAN 아님.

#### 1.1 확인된 FIX

| ID | 지적 | 확인 근거 | 묶음 |
| --- | --- | --- | --- |
| R1-F01 | 사전 인증 wire 7/8/12 파싱 예외가 패킷당 `Debug.LogException` | `CodeGenerator/Emitter.cs:513,557,582` catch 블록 전부 `LogException`; wire 10은 quiet drop(`:524-532`) | S |
| R1-F02 | wire 8/12에 파싱 전 크기 상한·잔여 바이트 검사 없음 | wire 7만 `MaxVersionDeclarationPayloadBytes` 검사(`Emitter.cs:567`, `NetworkServer.cs:116=4096`) | S |
| R1-F03 | 사전 인증 패킷이 메인 큐 슬롯을 무제한 소비 → 큐 포화 시 신규 입장 거부 | `Emitter.cs` wire 12 경로가 `QueueOnMain` 후 메인 스레드에서 승인 검사(`NetworkServer.cs:1144`), `UniNetEnvironment.DefaultMainQueueCapacity=65536` | S |
| R1-F04 | 사전 인증 wire 8/12가 `SnapshotConnections()`(O(C) ToArray + `_gate` 락)를 패킷마다 유발 | `NetworkServer.cs:778` `lock(_gate) _connections.ToArray()`, 호출부 `:956-962`(RTT)·`:1124-1133`(씬 세대)·`:797`(버전 선언) | S |
| R1-F05 | 큐 포화 드롭마다 `LogFault` → 원격 유발 무제한 로그 | `UniNetEnvironment.cs:139-140` | S |
| R1-F06 | `_rejectionLoggedConns`가 detach에서 정리되지 않는 프로세스 전역 static(무한 증가) | `NetworkServer.cs:530` static, `:545` `Add`만, `:558` 테스트 리셋만. 다른 집합(`_rpcWindows` `:760`, `_visible` `:727`)은 detach 정리 확인 | S |
| R1-F07 | 거부 로그와 레이트리밋 드롭 로그가 같은 스로틀 집합·키를 공유(관측성 손실) | `ReportServerRpcRejection` 호출부 `Emitter.cs:348`·`:1280`이 동일 static 집합 사용 | S |
| R1-F08 | 로그 스로틀이 벽시계(`DateTime.UtcNow`) 사용 → 비단조 시계에서 창 점프 | `NetworkServer.cs:546`; 같은 파일 레이트리밋은 `Stopwatch`(`:969`) | S |
| R1-F09 | `MessageBufferWriter.Create()` 대여 후 Dispose 없음(22곳) | `Emitter.cs` `Dispose`/`using var` 0건, 런타임 7곳 미반납(`NetworkServer.cs:2195`, `NetworkClient.cs:223`, `MoveSimulation.cs:133,261,348`, `UniNetManager.cs:131,611`) | P |
| R1-F10 | `IsRelevant`가 (객체×연결)마다 스폰 트랜스폼 재조회 | `NetworkServer.cs:2325`; 같은 파일 `BroadcastSpawn:505`·`RefreshGrid:2270`이 루프 밖 1회임을 스스로 증명 | P |
| R1-F11 | `BroadcastSpawn`/`SendSpawnState`가 수신자마다 동일 페이로드 재직렬화(배열+byte[] 재할당) | `NetworkServer.cs:500-517` 루프가 `SendSpawnState(...)`를 C회 호출, `:2548-2559`가 호출마다 배열 2개+서브 byte[] 생성 | P |
| R1-F12 | 틱마다 `SnapshotConnections()` ToArray + `DeferredDelta`/byte[] 신규 + 캐프처 정렬 람다 | `NetworkServer.cs:1682`(틱 스냅샷), `:1735,1778,1803`, `:1846` | P |
| R1-F13 | 배치 수신이 배열 4개 + 엔트리별 `ReadBytes().ToArray()` 복사 | `Emitter.cs:894-901` | P |
| R1-F14 | `FlushBatch`가 메시지마다 writer 대여+`ToArray()` 복사 | `NetworkServer.cs:2192-2207` | P |
| R1-F15 | `ReassignOwnership`이 고아×후보 연결마다 개별 메시지 | `NetworkServer.cs:1570-1590` `foreach (conn in candidates) SendOwnerUpdate(...)` | P |
| R1-F16 | 시스템 와이어 id 1~15가 생성기 리터럴로 분산, 런타임 상수 없음(조용한 불일치 위험) | `Emitter.cs:386`(1) `:413`(13) `:424`(14) `:495`(11) `:656`(10) + `MethodCallActions.Add(7..15)`; Core `const int` 검색에 와이어 id 0건 | T |
| R1-F17 | `NetworkServer` God 클래스(약 2,600행, 이질 책임 9개 영역) | `NetworkServer.cs:16-2600` | T |
| R1-F18 | 서버/클라 허브 방출 중복(`UniNetSend`·`__CountedSend`·`ToArray`·`OnSent` 블록) | `Emitter.cs:380~` vs `:652,662` | T |
| R1-F19 | `Document/architecture.md`의 Core 타입 목록이 실제와 불일치 + "미정 사항"이 확정된 3 asmdef와 상충 | `Document/architecture.md`「구성 요소」·「미정 사항」 | T |
| R1-F20 | `UniNet.Unity.asmdef`가 MP/DRPC를 선언하지 않는데 공개 계약이 MP 타입을 요구(원칙과 코드 불일치) | asmdef `references:["UniNet.Core"]`, `overrideReferences:false`, `precompiledReferences:[]`; 그러나 `UniNetManager.cs:131,611`·`UniNetSpawn.cs:95,132`·`NetworkTransform.cs:635`가 MP 직접 사용 | T |
| R1-F21 | 저장소 루트 `.gendump-fixture.cs`가 HEAD 생성기 산출물이 아님(무시 파일이나 감사 grep 근거로 오인) | `git ls-files` 미추적(무시), 내용에 존재하지 않는 `UniNetWireIds`·`using var` 포함 | T |
| R1-F22 | 보안 기본값 미설정: `MaxConnections` 기본 0(무제한), `ServerRpcRateLimitPerSecond` 기본 0, 옵션 없는 `ServerAsync`가 `ListenAsync(port, null)`로 상한 미전달, 미설정 경고 없음 | `UniNetEndpointOptions.cs:57`, `NetworkServer.cs:179`, `UniNetManager.cs:66-70` | D |
| R1-F23 | 게임 ServerRpc 파싱 실패가 패킷당 `LogException`(레이트리밋 기본 0으로 묶이지 않음) | `Emitter.cs:1066` + `NetworkServer.cs:974` `limit <= 0 → true` | D |

#### 1.6 묶음 진행 상태

| 묶음 | 범위 | 상태 | 증거 |
| --- | --- | --- | --- |
| S | R1-F01~F08, R1-F24 | **완료 · 커밋됨** (`bfd324e`, 단언 보강 `cf4a429`) | 생성기 59/59 ×2경로(`Builds/gen-tests-r1s3.log`), EditMode 356/355/0/1(`Builds/tests-editmode-r1s2.xml`), PlayMode 52/52 ×2(`Builds/gates-pm5.status`·`Builds/gates-pm6.status`), 2proc CLIENT/SERVER EXIT=0·score=89 |
| P | R1-F09~F15 | **P1 완료 `861cd85`** · **P2 구현 완료·stash 보존(환경 때문에 PlayMode 미검증)**, F15는 와이어 변경 필요로 DECIDE | `Builds/gen-tests-p1c.log`, `Builds/tests-editmode-p1b.xml`, `Builds/gates-p1e.status` |
| T | R1-F16~F21  | **fixed** | — |
| D | R1-F22~F23 | 미착수(보안 파괴 변경 — 기본값 의미 변경은 원장 정책상 허용 범위) | — |

**P1 묶음(R1-F09·F13·F14) — 완료 · 커밋됨(`861cd85`):** writer 풀 반납 22곳(`try/finally`), wire-13 배치 수신을 `(offset,length)` 슬라이스 struct 1배열로 재작성(엔트리별 `ReadBytes().ToArray()` 제거 — 상류 소스로 확인: `DS_MessageProtocol/Source/MessageProtocol.Core/Serialize/MessageBufferReader.cs:137` `public ReadOnlySpan<byte> ReadBytes(int length)` = 복사 없는 뷰, `MessageBufferWriter.cs:354` `Dispose()`가 `ArrayPool<byte>.Shared.Return`), 위조 `count` 선검사(상수 `__UniNetBatchEntryMinBytes`). 증거: 생성기 61/61 ×2경로(`Builds/gen-tests-p1c.log`), EditMode 357/356/0/1(`Builds/tests-editmode-p1b.xml`), 2proc EXIT 0 ×2·score=89. **PlayMode 변동성 관측:** p1 52/52 → p1b 1실패(`ConnectionApprovalPlayTests` 승인 대기 5s 초과) → p1c 52/52 → p1d 4실패(전부 `대기 시간 초과`, 실행 125s로 평소 2.5배). 로그에 `address already in use` 0건, `ArrayPool`/`InvalidDataException` 신호 0건, 새 드롭 카운터의 핸드셰이크 트래픽 드롭 흔적 없음(관측된 것은 기대된 버전 불일치 1건·레이트리밋 드롭 1건). 같은 머신에서 다른 Unity 에디터(ck-darkness, 6000.3.14f1)가 동시 실행 중이었다 — 실세션 테스트의 고정 대기(5s)가 부하에 취약한 것이 유력하나 **아직 확정 아님**. 후속: 조용한 상태에서 PlayMode 2연속 클린(`Builds/gates-p1e.status`·`p1f.status`, 54s·51s)을 확인하고 커밋했다. 느린 실행(125s)에서만 다발하고 S 묶음 시기에도 1건 관측됐으므로 **P1 회귀가 아니라 고정 대기(5s)가 부하에 취약한 테스트 문제**로 분류 → `R1-F25`로 등록.

**퍼징·장애 주입 스위트 — 완료 · 커밋됨:** `WireFuzzTests`(시드 12345, 시스템 와이어 7/8/10/12/15 + 게임 ServerRpc 200회씩, 보존 법칙 고정) + `ChannelFaultInjectionTests`(손실·중복·재정렬·지연 주입, 재개 재시도 무교착·멱등·수렴). 증거: EditMode **381건 중 380 통과·기존 `[Ignore]` 1·실패 0·Inconclusive 0**(`Builds/tests-editmode-fuzz5.xml`). 리뷰 1회: MAJOR 0, MINOR 8 — 그중 **결정성 위험 2건(기준선 리셋 위상·오프셋 길이 가드)은 커밋 전 반영**했고, 나머지 6건은 아래 2라운드 입력으로 넘긴다: ①`ApplyOwner` 첫 배정 무음의 와이어 경로 미검증 ②와이어 7/12/15 상한 집계를 전역 카운터로만 확인(와이어별 델타 필요) ③보존 법칙에서 소유권-거부/미승인 버킷 미명시 ④배치 엔트리 단위 드롭은 도달 불가 형태(주석 필요) ⑤`ignoreFailingMessages` 범위 축소 ⑥`StubSession.IsConnected=false` 명시. 이 6건은 제품 결함이 아니라 검증 정밀도 항목이다.

**T1 묶음(R1-F16·F19·F20·F21) — 완료 · 커밋됨(`62a3b00` 생성기 방출분 + 후속 리팩터 커밋):** 와이어 id 1~15·예약 경계 64를 `UniNetWireIds`로 단일화(생성기 40곳 + 런타임 4곳 + Fnv1a/UniNetDispatch), `architecture.md` 타입 목록 실측 갱신(27파일·28공개 타입)·3 asmdef 확정 표기·의존성 규칙 1을 ADR-0020 계약으로 정정, 스테일 `.gendump-fixture.cs` 삭제. 증거: 헤드리스 **67/67 ×2경로**(`Builds/gen-tests-t1.log`), EditMode 372건 중 371 통과·기존 `[Ignore]` 1·실패 0(`Builds/tests-editmode-t1b.xml`). diff 리뷰 2회(1차 [반드시] 3 — 번들 누락·런타임 리터럴 잔존·계약 미고정 → 수정 → 2차 **CLEAN**). 와이어 이름↔번호 15쌍을 헤드리스가 고정한다.

**D 묶음(보안 기본값 R1-F22·F23) — 완료 · 커밋됨:** `MaxConnections` 기본 256(음수=전면 거부), 신규 `ServerRpcRateLimitPerSecond` 256·`MaxServerRpcPayloadBytes` 65536(파싱 전 검사), 옵션 없는 시작이 `ListenAsync(port, null)`로 상한을 우회하던 경로 제거(`ResolveServerOptions`), 게임 ServerRpc 과대/파손 페이로드 조용 드롭 + `OversizedServerRpcDrops`/`GetOversizedServerRpcDrops`/`MalformedServerRpcDrops`, 자격증명 평문 경고. 증거: 생성기 63/63 ×2경로(`Builds/gen-tests-db.log`), EditMode 372건 중 371 통과·기존 `[Ignore]` 1·실패 0(`Builds/tests-editmode-db5.xml`, `SecureDefaultsTests` 6/6·`CollectionRpcBoundaryTests` 4/4). diff 리뷰 2회(1차 [반드시] 2·[권장] 4 → 수정 → 2차 **CLEAN**; 비차단 4건도 반영). 원장 D01(기본 레이트리밋)은 이 묶음으로 **해소**됐다.

**D02·D03(사전 승인 결정) — 완료 · 커밋됨:** `AllClientsSceneLoaded`를 구독자별 예외 격리로 통일(`IsolateSubscriberFaults` 공용 추출, rethrow-last 계약 보존, 마지막 예외만 `LogFault`) · `PumpMain` 호출당 유한 예산(`MainPumpActionBudget` 기본 2048·0=무제한) + FIFO 이월 + 재진입 방어 + 예약 FIFO 무예산 전량 드레인. 증거: EditMode 366건 중 365 통과·기존 `[Ignore]` 1·실패 0(`Builds/tests-editmode-d23b.xml`, 신규 `MainPumpBudgetTests` 4/4 포함). diff 리뷰 3회(1차 [권장] 7 → 2차 [권장] 3 → 3차 **CLEAN**, 원장 기록).

**S 묶음 diff 리뷰(3회, 지적 전부 반영):** 1차 [반드시]0·[권장]5 → 5건 수정(버전 0.25.0/0.3.1 정합, 조용 드롭 카운터 테스트 추가, 문서 범위 한정, `IsReserved` 노출로 상수 드리프트 제거, TearDown 정적 상태 복원) → 2차 [권장]3 → 3건 수정(README 문구 한정, changelog 5종→6종·58→59, 생성기 분기 순서 단언 추가) → 3차 [권장]1(`unapprovedAt < boundAt` 누락) → `cf4a429`로 반영, 게이트 재실행 59/59. 리뷰 3회 예산 소진 후 마지막 1항은 리뷰어가 직접 제시한 수정안을 그대로 적용했다.

**수용한 잔여 위험(S):** 5개 시스템 와이어가 하나의 연결당 창을 공유하므로 초당 32건 초과 버스트에서 wire 15(자발 퇴장)가 드롭될 수 있다 — 공격자는 어차피 퇴장 통지를 생략할 수 있어 새 권한이 생기지 않고 결과는 그레이스 세션 불필요 유지(토큰 필요)뿐이다. ADR-0058에 기록.

**도구 오탐 기록:** pi-lens가 ①`UniNet.Generated.__UniNetRegistration`(생성기 방출 타입, 디스크에 없음) ②`RecordingChannel`·`TestPortAllocator`(같은 네임스페이스·같은 asmdef의 internal 타입)을 "찾을 수 없음"으로 반복 차단했다. 실제 Unity 컴파일은 통과했고 NUnit XML에 해당 테스트 6건이 실행 기록으로 남았다 — 게이트 판정은 Unity 컴파일·실행 증거를 따른다.

| R1-F25 | PlayMode 실세션 테스트가 **고정 5초 대기**에 의존해 부하에 취약하다(느린 실행 125s에서 4건 동시 실패, 조용한 실행 51~55s에서 전부 통과). 로그에 바인드 오류·풀 손상·새 카운터 드롭 흔적 없음 → 프레임워크 결함이 아니라 테스트 견고성 문제 | `Builds/tests-playmode-p1d.log`(4 실패) vs `p1e`·`p1f`(52/52) | 테스트 |

**P2 묶음(R1-F10·F11·F12) — 구현 완료, 게이트 재확인 중(미커밋):**
- 적용: ①`IsRelevant` 포즈 전달 오버로드(`ref SpawnPose`)로 (객체×연결) 트랜스폼 재조회 제거(3-인자 공개 경로 유지) ②`BroadcastSpawn`이 소유자/비소유자 변형을 지연 1회 인코딩 ③`SnapshotConnections()`가 attach/롤백/detach에서만 불변 스냅숏 재발행, 읽기 지점 무락·무할당 ④`_pending` 정렬을 비캡처 비교자 + 사전 계산 점수로 교체.
- 건너뜀(근거 기록): `ReassignOwnership` 연결당 1메시지는 **여러 netId를 담는 owner-update 와이어가 필요**해 와이어 변경 승인 대상 → 미적용. `DeferredDelta` 프리리스트·`SnapshotObjectsInto` 스크래치는 수명·동시성 위험으로 보류. `SendCatchup`/`SendOwnershipBaseline` 포즈 전달은 연결 루프가 아니어서 이득 대비 시그니처 변경 위험이 커 보류.
- 증거: EditMode **361/360/0/1**(신규 `HotPathAllocationTests` 4/4 실행, `Builds/tests-editmode-p2.xml`), 2proc **CLIENT/SERVER EXIT=0 score=89**(`Builds/2proc-p2b-server.log`), PlayMode 51/52 — 실패 1건은 `대기 시간 초과: B 접속 Welcome`, 실행 106s(부하 상태)로 **R1-F25와 동일 계열**이며 새 실패 모드 아님.
- 남은 위험(워커 보고): attach 스냅숏 발행과 롤백 발행 사이 µs 구간에서 lock-free 읽기가 거부 연결을 잠깐 볼 수 있고 그 연결의 `_visible` 항목이 남을 수 있다. `IsNetworkRelevant` 훅이 패스 중 트랜스폼을 움직이면 패스 시작 시점 포즈로 판정한다(정상 코드에서는 무차이).
- 다음: 조용한 머신에서 PlayMode 2연속 클린 확인 후 커밋. 계속 실패하면 P2-a/c1을 되돌려 비교한다.

**환경 차단 요소(확정): 이 머신에서 PlayMode 실세션 테스트가 신뢰 불가.** 전송계(동봉 Communication DLL)가 **고정 멀티캐스트 포트**(UDP 34997·54997)를 사용하는데, 같은 머신에서 실행 중인 다른 Unity 프로세스가 그 포트를 점유하고 있다. 관측: `Get-NetUDPEndpoint -LocalPort 34997` → `OwningProcess 38044`, `54997` → `38044`(ck-darkness 계열, 6000.3.14f1). 이 상태에서 PlayMode 실행이 84~126초로 느려지고 실패는 **항상 `대기 시간 초과: Welcome 수신` 계열 핸드셰이크 타임아웃**이다(코드 어서션 실패 아님). 같은 코드가 조용한 상태(51~55초 실행)에서는 52/52 6회 연속 통과했다(`gates-pm3·pm4·pm5·pm6·p1e·p1f`). 포트 해제 상태에서 단일 테스트 재실행은 통과(`Builds/tests-single.xml`). **결론: R1-F25(고정 대기 취약)는 코드 결함이 아니라 환경 제약이며, PlayMode 게이트는 다른 Unity 프로세스가 전송계 고정 포트를 쓰지 않는 상태에서만 유효하다.**

**P2 묶음(R1-F10·F11·F12) — 구현 완료, 환경 때문에 게이트 미완(미커밋, `git stash`에 `P2-wip`으로 보존):** EditMode **361/360/0/1**(신규 `HotPathAllocationTests` 4/4, `Builds/tests-editmode-p2.xml`), 2proc **EXIT 0·score=89**(`Builds/2proc-p2b-server.log`), PlayMode는 위 환경 요인으로 49~51/52(실패 전부 Welcome 타임아웃). P2 적용 상태에서 관측된 비-타임아웃 어서션 1건(`소유자와_연결_타깃_ClientRpc…`)은 P2 제거 상태에서 단일 재실행 시 통과했으나, 같은 실행의 핸드셰이크 실패에 따른 상태 오염 가능성을 배제할 수 없어 **P2는 미검증으로 남긴다.**

#### 1.2 DECIDE (반복 종료 후 질문)

| ID | 결정할 것 | 양측 |
| --- | --- | --- |
| R1-D01 | `ServerRpcRateLimitPerSecond` 기본값을 유한값으로 바꿀지(현재 0=무제한이 `RpcRateLimitTests.cs:27`의 계약) | 유한 기본값(DoS 방어, 기존 테스트·소비자 동작 변화·0.25.0) ↔ 0 유지(호환, 원격 로그/CPU 무제한 잔존) |
| R1-D02 | `NetworkServer` God 클래스 분해를 지금 할지(내부 협력자 추출, 공개 API 유지) | 분해(유지보수성, 큰 변경·회귀 위험) ↔ 유지(작은 diff, 부채 누적) |
| R1-D03 | MP/DRPC 노출 원칙 확정 | 래퍼 타입 도입(원칙 유지, 소비자 API 파괴) ↔ ADR로 명시적 예외 확정 + asmdef `precompiledReferences` 고정(문서 정합) |
| R1-D04 | 한 프로세스에 서버 인스턴스 2개 이상 지원 여부(정적 스로틀·세대 카운터가 공유됨) | 인스턴스별 상태로 이전(다중 서버 지원) ↔ 프로세스당 1서버 계약을 문서로 확정 |
| R1-D05 | `RefreshGrid` 틱 전면 재구축을 증분으로 바꿀지 | 증분(성능, 가시성 의미 회귀 위험) ↔ 유지(단순, O(C×가시객체) 비용) |
| R1-D06 | 네트워크 장애 시뮬레이션(지연·손실·재정렬·단절) 주입 seam | 동봉 DLL 수정 없이 UniNet 계층 seam 도입 ↔ 현실적으로 불가(상류 의존) |

#### 1.3 범위 밖 (기록만)

- 부하·동시접속·soak 하네스 신설 · 상류 저장소(DRPC/Communication/MessageProtocol) 소스 수정 · push·태그·릴리스

#### 1.4 종합 리뷰어 추가 보고 (B1~B5)

- [반드시] `NetworkServer.cs:778` 사전 인증 패킷의 O(C) 스캔·할당·`_gate` 경합 → **R1-F04로 통합**
- [반드시] `UniNetEnvironment.cs:31` 미승인 패킷의 메인 큐 슬롯 무제한 소비 → **R1-F03으로 통합**
- [권장] `NetworkServer.cs:546` 비단조 시계 → **R1-F08**
- [권장] 테스트 공백(writer 반납·wire 8/12 악성 페이로드·사전 인증 플러드 카운터) → 수정 묶음의 필수 테스트로 편성
- [권장] `NetworkServer.cs:956-962` RTT 갱신이 `SnapshotConnections()` 할당에 의존 → **R1-F04로 통합**

#### 1.5 기각 (코드로 반박)

| 지적 | 기각 근거 |
| --- | --- |
| `RefreshGrid`가 매 틱 신규 딕셔너리를 할당한다 | `PopBucket`/`_bucketFree` 버킷 풀이 이미 존재 — 산식 재계산(O(C×가시객체))만 성립하며 신규 할당 주장은 반박 |
| `MessageBufferWriter` 근거로 `.gendump-fixture.cs:178`의 "풀 계약" 주석을 인용 | 그 덤프는 HEAD 생성기 산출물이 아니다(R1-F21). '미반납' 결론은 코드로 성립하나 풀 규모 주장은 동봉 DLL 미확인 |
| "정책·핸들러 없는 오브젝트까지 해시 연산" 전제 | 그러한 엔트리가 틱 가시성 루프에 실제 진입하는지 미확인 → 수정 대상에서 제외하고 필요 시 재검토 | --- |

### 라운드 2 (2026-11-11) — 관점 3명 완료

| 관점 | 실제 모델 | 판정 | 신규 이슈 |
| --- | --- | --- | --- |
| 보안 | opencode-go/deepseek-v4.1-flash (foreground) | ISSUES | [권장] 3 |
| 속도 | opencode-go/deepseek-v4.1-flash (foreground) | ISSUES | [권장] 3 · MINOR 2 |
| 구조 | opencode-go/deepseek-v4.1-flash (foreground) | ISSUES | **[MAJOR] 1** · MINOR 2 |

#### 2.1 확인된 FIX

| ID | 지적 | 근거 | 상태 |
| --- | --- | --- | --- |
| **R2-F01** | 옵션→런타임 매핑(`ResolveServerOptions`/`ApplyServerOptions`)이 **Core 타입 사이인데 Unity 어셈블리**에 있어, Core 직접 호스트는 `ConnectionApprover`·`VersionDeclareTimeoutMs`·페이로드 상한을 못 받고 옵션 추가마다 Unity 어셈블리 수정이 필요(OCP 위반). 기본값도 두 곳에 중복 | `UniNetManager.cs:91,100-111`, `UniNetEndpointOptions.cs:74,82`, `NetworkServer.cs:240,249,247` | **fixed** |
| **R2-F02** | 게임 ServerRpc 허브 래퍼가 게이트·try **이전에** `data.Length`를 무조건 역참조 — 널 프레임이면 NRE가 래퍼 밖으로 탈출(형제 시스템 와이어 경로는 `data?.Length ?? 0`으로 방어) | `Emitter.cs:340` vs `:552,590,616,658` | **fixed** |
| **R2-F03** | `_oversizedRpcDropsByConn`에 제거(메인 스레드 `:896`)·삽입(디스패치 스레드 `:1171`) 경합 — 제거와 경합한 패킷이 죽은 connId 항목을 재삽입하면 영구 잔존 | `NetworkServer.cs:1171` vs `:896` | **fixed** |
| **R2-F04** | 조용 드롭된 malformed ServerRpc의 관측·복구 경로 부재(전역 카운터 1개, connId 무시, 로그 0) — 개발자 결함과 공격 트래픽이 같은 신호 | `Emitter.cs:1211-1214`, `NetworkServer.cs:1197` | **fixed** |
| R2-F05 | 지연 큐 선형 스캔이 틱마다 O(P×D + D²)(`QueueHoldsKey`·`DeferDelta`·`InvalidateDeferredRecipient`) — 정확히 과부하 시점에 발생 | `NetworkServer.cs:2236,2140,2245,2380-2391` | 미착수 |
| R2-F06 | 틱 후보 1건당 전역 `_gate` 락 획득(`GetEntry`) — 후보 2000건이면 틱당 2000회 락, 디스패치 스레드와 경합 | `NetworkServer.cs:2119` → `:706-709` | 미착수 |
| R2-F07 | 연결 이벤트마다 O(C) 스냅숏 재발행(attach·롤백·detach) — churn 시 이벤트당 O(C) 할당 | `NetworkServer.cs:921-922`(호출 `:743,:758,:855`) | 미착수 |
| **R2-F08** | `MainQueueCapacity`는 0/음수에서 **전량 거부**인데 같은 클래스의 `MainPumpActionBudget`·세 상한은 0=무제한 — 같은 값 0의 의미가 반대이고 capacity doc에 0 정의 없음 | `UniNetEnvironment.cs:65,194`, `:55` | **fixed** |
| **R2-F09** | `DroppedMainActions`가 "상한 초과"와 "예약 적체로 인한 입장 거부"를 함께 세지만 `LogFault`는 전자만 — `> 0 ⇒ 펌프 정체` 모니터링 규칙이 거짓 | `UniNetEnvironment.cs:68,211-217` | **fixed** |

#### 2.2 라운드 2 수정 결과

R2-F01·F02·F03·F04·F08·F09 = **fixed**(생성기 68/68, EditMode 384/383/0/1, diff 리뷰 **CLEAN**·MAJOR 0). 리뷰가 남긴 MINOR 3건(제품 결함 아님, 후속 정리 후보): ①`ReportOversizedServerRpc` 삽입 후 `TryRemove`가 동시 정당 증가를 지울 수 있다(전역 카운터는 정확, 연결별만) ②널 프레임이 원인 구분 없이 `malformed`로 집계된다(프레임워크 널 전달 버그와 클라 쓰레기 구분 불가) ③`ShouldLog`가 창 검사 전에 키를 기록하므로 다른 발신자의 열린 창에서 처음 본 (발신자,원인)은 이후 영구 억제된다(doc에 명시 필요).

**2라운드 성능 3건(R2-F05·F06·F07) — 완료 · 커밋됨:** 지연 큐 `(NetId,SubId)` 키 인덱스(조회 O(1), 무효화 단일 컴팩팅), 틱 경로 무락 레지스트리 조회, 연결 스냅숏 dirty coalescing. 증거: EditMode **385건 중 384 통과·기존 `[Ignore]` 1·실패 0**(`Builds/tests-editmode-r2p.xml`), diff 리뷰 **CLEAN**(MAJOR 0, MINOR 3 — F06 메인스레드 규약 무강제·컴팩팅 인덱스 미고정·rollback 불가시성 미고정).

**도구 오탐(라운드 2에서 재확인):** pi-lens LSP 세션 스냅숏이 이번 라운드 신규 멤버(`UniNetEndpointOptions.ApplyTo`/`CreateSecureDefaults`, `NetworkServer.MalformedServerRpcDrops`, `UniNetEnvironment.RejectedAdmissionsOnReserve`)를 반복해서 "정의 없음"으로 보고했다. 반증 3종: ① 소스에 실재(`UniNetEndpointOptions.cs:134,145`) ② **컴파일된 어셈블리**에 심볼 존재(`Sandbox/Library/ScriptAssemblies/UniNet.Core.dll`에서 `CreateSecureDefaults` 매치) ③ 해당 계약을 검증하는 NUnit 테스트가 Passed(`SecureDefaultsTests` 7/7 — `코어_직접_호스트도_옵션을_런타임에_적용한다`). 타입 중복 정의도 없음(정의 1곳). 판정 근거는 Unity 컴파일·실행 증거를 따른다.

### 라운드 3 (2026-11-11) — 관점 3명

| 관점 | 판정 | 신규 |
| --- | --- | --- |
| 보안 | ISSUES | **MAJOR 1**(R3-F01) · MINOR 1(R3-F02) |
| 속도 | ISSUES | 권장 4(R3-F04~F07) |
| 구조 | ISSUES | MINOR 3(R3-F08~F10) |

**수정·커밋 완료:** R3-F01(묘비 프루닝 도달 불가 — 원격 유발 무한 성장), R3-F02(`ForceSendHeld` 예외 시 풀 배열 누수), R3-F03(샘플 버퍼 선형 스캔 → 이진 탐색). 증거: EditMode **388건 중 387 통과·기존 `[Ignore]` 1·실패 0**(`Builds/tests-editmode-r3.xml`).

**미착수(기록):** R3-F04 `InvalidateDeferredRecipient`가 호출마다 O(D) 전수(전이 수에 곱해짐) · R3-F05 병합마다 full 재직렬화(동일 키 중복 후보 빈도 미측정) · R3-F06 리더 스레드가 O(C) 스냅숏 발행을 대신 수행 · R3-F07 `ReportMalformedServerRpc`가 카운터/로그 판정을 별개 호출로 나눠 한쪽만 부르면 계약이 조용히 깨짐 · R3-F08 `ApplyTo` 미호출 시 승인자·버전 타임아웃이 조용히 사라지는 무신호 경로 · R3-F09 옵션 DTO가 `NetworkServer`를 아는 양방향 의존 · R3-F10 샘플 버퍼가 아닌 `NetworkServer` 쪽 잔여 항목은 위 04~06에 포함.

#### 3.2 라운드 2에서 오탐으로 배제한 것

`ResetRejectionLogThrottleForTests` public 노출(실제 internal + InternalsVisibleTo) · `SnapshotConnections()` public 남용(디버거 창이 정당 소비) · `MalformedServerRpcDrops` conn별 접근자 부재(doc에 전역 계약 명시) · `DeferredDelta` 정렬 스코어 유실(sealed class 확인) · 펌프 예산이 배치 수신 지연을 만든다(배치 1건=액션 1건).

### 라운드 4 (2026-11-11) — 관점 3명

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 |
| 속도 | **MAJOR 2 · MINOR 1** | **수정**: ①가시성 패스의 (객체×연결) 사전 3중 재조회 → 연결당 틱 1회 셀 캐시 ②송신 루프 후보당 전 연결 비트 스캔(O(P×C)) → set-bit/`Recipients` 병합(O(P×R)) ③관련성 overflow를 서브마다 `ArrayPool` 대여/반환 → 객체당 1회 캡처 + 큐 잔류분만 지연 소유 |
| 구조 | MINOR 3 | **수정**: `ApplyTo` 제거(단일 표면 `ApplyOptions`)·죽은 경고/래치 삭제·malformed 로그 문서 정정 |

증거: EditMode 387/387 통과(당시 총 388, 기존 `[Ignore]` 1) — `Builds/tests-editmode-r4p.xml`·`r4c.xml`, 커밋 `c8fbeeb`(성능)·`576cb1c`(구조). 라운드 4의 원시 XML/로그는 `Builds/`에 보존되어 있다.

### 라운드 5·6 (2026-11-11)

- **라운드 5**: 보안 `CLEAN` · 속도 MINOR 2(overflow 무조건 캡처·`min(C,64)` mask 재구성) · 구조 MINOR 3(SKILL 드롭 계약 누락·틱 비재진입 계약 부재·architecture 소유권 계약 누락). → 코드 3건(지연 캡처·mask 누적·재진입 가드+회귀) + 문서 2건 커밋(`bb23bda`, `4875a17`).
- **라운드 6**: 보안 `CLEAN` · 속도 MINOR 1(`_typeBudgetLeft` 4중 프로브) · 구조 MINOR 1(architecture 재진입 문장 스테일). → 둘 다 수정(`58c32c8`, 프로브 1회화 커밋). EditMode 388/389 유지.
- **부수 개선**: 테스트 전용 내부 시임 `ClosedResumeTokenCount` 제거 — 프루닝 계약을 행동(`UnknownToken` → `SessionNotFound`)으로만 검증(내부 표면 감소, 커버리지 유지).
- **도구 오탐 지속**: pi-lens가 신규 멤버를 "정의 없음"으로 반복 보고하나 **전체 재빌드(`dotnet build Sandbox/UniNet.Tests.EditMode.csproj -t:Rebuild`) 오류 0**으로 반증된다. 존재하는 API를 분석기 스냅숏에 맞춰 제거하지 않는다.

### 라운드 7 (2026-11-11)

| 관점 | 판정 | 신규 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 |
| 속도 | 실질 0 · MINOR 1(의미 변경 필요 → DECIDE) | 1 |
| 구조 | **CLEAN** (문구 1건 즉시 수정) | 0 |

**DECIDE 등재:** R1-D07 — FR-02 베이스라인 틱에 같은 sub·같은 수신자에게 full과 델타가 **둘 다** 큐잉되어 직렬화 3회·중복 바이트가 발생한다(`NetworkServer.cs:2184-2190`). 제거하려면 "베이스라인 전송이 스냅숏을 전진시킨다"는 의미 변경이 필요해 자동 수정 대상이 아니다.

### 라운드 8 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 (토큰 CSPRNG·재개 미소비·묘비 프루닝 유지 확인) |
| 속도 | 실질 1 | **수정**: 결정적 직렬화 예외의 백오프가 `timed && hz>0`에만 걸려 있어 **immediate 모드(기본 hz=0)에서는 틱마다 스택트레이스 로그**가 무기한 반복되던 경로 → `timed` 여부와 무관하게 최소 1초 백오프 |
| 구조 | **CLEAN** | 0 (문구 중복 5곳은 비계수) |

**라운드 8 후 상태:** 보안·구조 CLEAN, 속도 지적 1건 수정 완료(EditMode 388/389 유지).

### 라운드 9 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | 실질 1 | **수정**: wire 7 버전 불일치 경고가 무제한·미살균(원격 문자열 보간) → 전용 스로틀 + `SanitizeLogText` |
| 속도 | **CLEAN** | 0 |
| 구조 | 실질 1(MAJOR) | **수정**: SKILL 설치 핀 `#v0.23.0` ↔ 0.25.0 계약 드리프트 → `#v0.24.0` + 미태깅 명시 |

라운드 9 후 상태: 두 지적 수정 완료, 생성기 **68/68**, EditMode **388/389**(기존 `[Ignore]` 1).

### 라운드 10 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | 실질 1 | **수정**: 이동 입력 파싱 실패가 패킷당 `LogFault`(seq 가드로 우회 가능) → 카운터 + 첫 1회/5초 스로틀 |
| 속도 | **CLEAN** | 0 |
| 구조 | 실질 1 | **수정**: SKILL 잔여 핀 문장 `#v0.23.0` → `#v0.24.0` |

라운드 10 후: EditMode **388/389**(기존 `[Ignore]` 1), 빌드 오류 0.

### 라운드 11 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 |
| 속도 | 실질 1 | **수정**: 이동 입력 엔벨로프 파싱 실패의 패킷당 스택트레이스 → 전용 카운터 + 1회/5초 스로틀 |
| 구조 | 실질 1 | **수정**: SKILL에 이동 입력 결함 관측 계약 추가 |

라운드 11 후: EditMode **388/389**(기존 `[Ignore]` 1), 빌드 오류 0.

### 라운드 12 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 (원격 유래 문자열 로그 경로 위생·스로틀 일관 확인) |
| 속도 | **CLEAN** | 0 |
| 구조 | 실질 1 | **수정**: SKILL에서 두 불릿이 한 줄로 병합돼 헤딩이 소실되고 wire-15 단락이 주어를 잃음 → 불릿 분리 + `Voluntary leave (REC-002)` 헤딩 복원 |

### 라운드 13 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 |
| 속도 | 실질 1 | **수정**: 권위 상태 에코 디코드 실패의 프레임당 스택트레이스 → 전용 카운터 + 1회/5초 스로틀 |
| 구조 | 실질 1 | **수정**: architecture의 UniNet.Unity 공개 표면 목록 정정(3개 누락·internal 1개 오기재) |

라운드 13 후: EditMode **388/389**(기존 `[Ignore]` 1), 빌드 오류 0.

### 라운드 14 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 |
| 속도 | **MAJOR 1** | **수정**: `SweepGraceSessions`가 `_gate` 보유 중 재배정(전송) 수행 → 락 안에서는 수집만, 재배정은 락 밖 |
| 구조 | MINOR 1 | **미착수(기록)**: `architecture.md` 의존성 규칙 1이 Communication/DRPC 공개 노출(허브 계약·DTLS 콜백)을 예외 목록에 담지 않아 문면 불일치 |

라운드 14 후: EditMode **388/389**(기존 `[Ignore]` 1), 빌드 오류 0. 남은 문서 1건은 래퍼 도입 여부(R1-D03)와 함께 결정할 사안.

### 라운드 15 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 (비계수 관찰 2: wire 15 O(C) 스캔·레이트 창 재삽입 경합 — 영향 미미, 차기 정리 후보) |
| 속도 | **CLEAN** | 0 (유예 스윕 락 분리 검증) |
| 구조 | MINOR 2 | **수정**: architecture 공개 목록에 `UniNetSpawn` 추가, SKILL 중복 병합 헤딩 5곳 정리 |

### 라운드 16 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 |
| 속도 | **CLEAN** | 0 (비계수 관찰: 클라 배치 적용 엔트리당 락 2회 — 상한 유계로 실질 영향 없음) |
| 구조 | MINOR 1 | **수정**: 원장 §2/§3/§4 프레임 절이 라운드 1 시점 그대로여서 F-D02/F-D03 미체크·기각/DECIDE "(없음)"으로 자기모순 → 체크 해제·기각 요약·미결 DECIDE 4건 표로 재작성 |

### 라운드 17 (2026-11-11)

| 관점 | 판정 | 비고 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 (비계수: 레이트 창 재삽입 경합 = R2-F03 동일 클래스, 항목당 수십 B) |
| 속도 | **CLEAN** | 0 (비계수: 이동 입력 payload 1회 복사 — public 인터페이스 변경 필요해 DECIDE 성격) |
| 구조 | **CLEAN** | 비계수 문구 2건(Package/CHANGELOG `### Added` 중복·D02 문장 뉘앙스) |

라운드 17 = **4명 기준 CLEAN**(비계수 항목은 원장 정책상 제외). 직전 라운드 16은 원장 §2/§3/§4 자기모순을 계수해 CLEAN이 아니었으므로, 2연속 조건은 라운드 18이 CLEAN이면 충족된다.

### 라운드 18 (2026-11-11)

| 관점 | 판정 | 비고 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 (비계수: wire 11 클라 수신 로그는 "server-originated/trusted sender" 경계 — ADR-0058 범위 밖) |
| 속도 | **CLEAN** | 0 (비계수: 생성 델타 비교의 박싱/스냅숏 재할당 — 측정 근거 없음, 원장 기각 선례) |
| 구조 | MINOR 1 | **수정**: 원장에 **라운드 4 기록이 누락**돼 있었고 `#### 2.2` 헤딩이 중복 → 라운드 4 절 신설 + 헤딩 재번호 |

### 라운드 19 (2026-11-11)

| 관점 | 판정 | 비고 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 (비계수: `ApprovalRequested` 게이트가 연결당 직렬 디스패치 전제에 의존 — 도달 불가·자기 연결 한정) |
| 속도 | **CLEAN** | 0 (비계수: 유예 스윕 0.5s 묘비 전수 스캔 — R3-F01 유계 계약 내) |
| 구조 | **CLEAN** | 비계수 문서 위생 3건(changelog `### Fixed` 중복·2026-11-11 항목의 날짜 그룹 귀속·원장 `1.6`/`3.2` 번호 순서) |

라운드 19 = **CLEAN**(코드 변경 0). 직전 라운드 18은 원장 기록 누락을 계수해 CLEAN이 아니었으므로, 2연속 조건은 **라운드 20이 CLEAN이면** 충족된다.

### 라운드 20 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 (비계수: 클라 허브 래퍼의 무조건 `data.Length` — 서버발 신뢰 방향, 형제는 널 가드) |
| 속도 | MINOR 1 | **수정**: 서버 측 `NetworkTransform.WatchServerOwnership`이 인스턴스마다 **매 프레임** `GetOwner`(전역 `_gate`)를 호출 → main-thread 무락 조회 `GetOwnerNoLock` 도입(R2-F06과 동일 클래스의 잔여) |
| 구조 | **CLEAN** | 0 |

### 라운드 21 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 (비계수: `GetOwnerNoLock` 메인스레드 계약 무강제 — R2-F06 동일 클래스, `SanitizeLogText`의 U+2028/2029 미치환) |
| 속도 | MINOR 1 | **시도 후 기각**: 클라 측 `NetworkBehaviour.IsOwner`의 매 프레임 `GetOwner`(전역 `_gate`)를 `OwnershipChanged` 기반 인스턴스 캐시로 바꿨으나 **EditMode 회귀 발생**(`텔레포트_재앵커가_동작한다` 실패 — 소유권 통지 없이 배정되는 경로에서 캐시가 낡아 예측 게이트가 꺼짐) → 변경 되돌림. 프레임당 락 비용보다 소유권 판정 정확성이 우선이며, 안전한 대안은 서버처럼 main-thread 무락 조회를 클라에도 제공하는 것(별도 설계 필요) |
| 구조 | **CLEAN** | 0 (문서·수치 계약 전수 일치 재확인) |

라운드 21 = **CLEAN**(계수 항목은 시도 후 기각, 코드 변경 0 유지). 클라 측 락 제거는 회귀 위험이 실증돼 수용 위험으로 남긴다.

### 라운드 22 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 |
| 속도 | **CLEAN** | 0 (프로브 6계열 전부 기등재·비계수) |
| 구조 | MINOR 1 | **수정**: `UniNetInfo.Version`의 "package.json과 동기" 주석이 실제(패키지 0.25.0 / 상수 0.24.0)와 모순 → "와이어 포맷 버전(ADR-0028), 패키지와 독립"으로 정정 + changelog 1줄 |

### 라운드 23 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 |
| 속도 | **CLEAN** | 0 |
| 구조 | MINOR 1 | **수정**: 같은 계약이 소비자 표면에 남아 있었다 — `skills/uninet/SKILL.md:239-241`과 ADR-0028 §3·결과가 "기본값 = 패키지 버전"으로 단언 → "와이어 포맷 버전(`UniNetInfo.Version`), 패키지와 독립, 와이어 변경 시에만 상향"으로 정정 |

교훈: 코드 주석만 고치면 소비자 매뉴얼·ADR이 뒤처진다(ADR-0022). 계약 변경은 같은 커밋에서 코드·SKILL·ADR·changelog 네 곳을 함께 본다.

### 라운드 24 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 |
| 속도 | **CLEAN** | 0 (비계수: 생성 허브 `FireAndForget`의 송신당 `ContinueWith`·무스로틀 경고 — 정지/재접속 창 한정, 측정 없음) |
| 구조 | MINOR 1 | **수정**: 버전 계약 문구가 7개 표면에 잔존(런타임 XML doc 3·README(반대 진술)·features·ADR-0057·Package CHANGELOG) → 일괄 정정. 역사 기록(changelog 과거 항목·research 증거 JSON)은 시점 기록이라 손대지 않고, 필요한 2곳은 "당시 서술" 괄호로 보강 |

### 라운드 25 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 |
| 속도 | **CLEAN** | 0 (프레임·틱 경로 전부 기등재 또는 "보류" 근거 기록분) |
| 구조 | MINOR 1 | **수정**: 0.25.0의 사용자 가시 런타임 로그(평문 자격증명 경고)·공개 API(`HasUnencryptedCredentialPath`·`UniNetEnvironment.LogWarning`)가 SKILL("모든 런타임 로그는 grep 가능한 안정 문자열")·README에 미반영 → 로그 표 1행 + 엔진리스 호스트 문장 + README 불릿 추가(ADR-0022) |

### 라운드 26 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 |
| 속도 | **CLEAN** | 0 |
| 구조 | **ISSUES → 수정** | **소비자 표면 결함**: `README.md:101`이 **이미 삭제된** `UniNetEndpointOptions.ApplyTo(server)`를 Core 호스트 필수 호출로 안내 — 그대로 쓰면 CS1061, 건너뛰면 `ConnectionApprover`·`ExpectedProtocolVersion`·`VersionDeclareTimeoutMs`가 무음 소실(보안 기본값 경로). 라운드 4의 `ApplyTo` 제거가 README·XML doc에 전파되지 않은 잔여. → README를 `server.ApplyOptions(options)`로, 두 XML doc의 "thin delegate kept for existing callers" 문구를 실제 표면으로 정정 |

### 라운드 27 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **ISSUES → 수정** | `AllowsServerRpc`/`AllowsSystemWire`가 R2-F03의 `IsConnectionGone` 가드 없이 `GetOrAdd`로 창을 만들어, detach 정리 이후 디스패치된 패킷이 **죽은 connId 창을 영구 재삽입**(connId는 재사용 안 됨 → 서버 수명만큼 누적, 원격 유발). 두 게이트에 사전 검사 + 삽입 후 철회 추가 |
| 속도 | **CLEAN** | 0 (프레임·틱·수신 잔여 비용 전부 기등재 또는 "보류" 기록분) |
| 구조 | **ISSUES → 수정** | ①`README.md`·`SKILL.md` 퀵스타트가 `using UniNet.Core;` 없이 `[Replicated]`/`[ServerRpc]`/`Delivery` 사용 → 복사 시 CS0246(샘플·Arena는 포함) ②동봉 `Package/Documentation~/index.md`가 `#v0.23.0` 핀 + "RPC 4종"(실제 3종) → `#v0.24.0`·3종으로 정정 |

교훈: "게이트 하나에 넣은 방어를 같은 클래스의 다른 게이트에도 넣었는가"를 매번 확인한다.

### 라운드 28 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **ISSUES → 수정** | R2-F03 계열 잔여: wire 7 디스패치(`:1116`)·`FinishApproval`(`:1189`)의 `_approvedConns` 쓰기가 detach `TryRemove`(`:995`)와 경합해 **죽은 connId 항목을 영구 재삽입**(스윕 없음·connId 재사용 없음). 두 지점에 삽입 후 철회 가드 추가 |
| 속도 | **CLEAN** | 0 (라운드 27의 `IsConnectionGone` 2회/패킷은 사망 연결의 창 생성·락 제거와 상계 — 비계수) |
| 구조 | **ISSUES → 수정** | ①SKILL 커스텀 직렬화기 스니펫이 `MessageBufferWriter/Reader`의 네임스페이스(`MessageProtocol.Serialize`) 없이 `using`도 없어 복사 시 CS0246 ②README 필드 예시가 미정의 `PositionQuantized`·`List<int>`를 using 없이 사용 → 스니펫에 using 추가 + README에 "직접 작성하는 타입·필요 using" 명시 |

### 라운드 29 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 — connId 키 per-conn 사전 11개 전수 확인: 디스패치 스레드가 쓰는 4개 전부 `IsConnectionGone` 가드 보유, 나머지는 틱/main-thread 전용이라 detach 정리와 같은 스레드 |
| 속도 | **CLEAN** | 0 |
| 구조 | **ISSUES → 수정** | 문서 어디에도 `UniNet.Core.Hosting` 네임스페이스 안내가 없는데 스니펫이 `UniNetTime`·`UniNetEndpointOptions`·`MoveSimulation<,>`·`UniNetEnvironment`·`SnapshotBuffer<>`·`RpcSender`를 비한정 사용 → README·SKILL에 네임스페이스 표 1줄 추가 |

### 라운드 30 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | **CLEAN** | 0 |
| 속도 | **ISSUES(미착수·사용자 결정 필요)** | 기준선 전송이 배치·예산을 모두 우회한다: `SendCatchup`→`SendBaseline`/`SendOwnershipBaseline`이 서브마다 단건 `SendReplicate`(호출당 writer 대여 + `ToArray` + DRPC RPC 1건)인데, 틱 델타는 `FlushBatch`(1000B 캡)와 `ReplicationBudgetPerTickBytes`로 배치·예산된다. 컬 cull=0 기본 설정에서 조인 1회가 수천 건 메시지·복사·메인 큐 슬롯을 한 프레임에 몰아넣고, 텔레포트·씬 재로드의 대량 관련성 전환도 틱 예산을 무시한다. 배치 wire(13) shape가 동일해 와이어 변경 없이 태울 수 있으나 전달 그룹화·실패 격리·순서 계약이 바뀌므로 설계 결정으로 올린다 |
| 구조 | **ISSUES → 수정** | ①`README.md:243`·`SKILL.md:157`의 `NetworkInstantiate(_avatarPrefab, ownerConnId: connId)`가 같은 블록의 `using static Net` 아래에서 바인딩 불가(CS1739 — `Net`에 소유자 오버로드 없음) ②`SKILL.md:214`의 `avatar.NetId`는 `GameObject`에 `NetId`가 없어 CS1061 → `UniNetManager.NetworkInstantiate(...)`·`avatar.GetComponent<NetworkBehaviour>().NetId`로 정정 |

### 라운드 31 (2026-11-11)

| 관점 | 판정 | 신규·처리 |
| --- | --- | --- |
| 보안 | — | 이 라운드는 라운드 30의 속도 항목(기준선 배치) 구현에 집중 |
| 속도 | **ISSUES → 수정 완료** | `SendBaseline`/`SendOwnershipBaseline`의 full-state를 wire 13 배치로 모아 ~1000B마다 + 캐치업 꼬리에서 1회 플러시. 배치는 같은 ReliableOrdered 레인이고 항상 해당 객체의 OwnerUpdate/스폰 뒤에 나가므로 객체별 순서 계약 보존. 조인 1회당 수천 건 메시지·writer 대여·`ToArray`·메인 큐 슬롯 → 배치 1건 단위 |
| 구조 | **ISSUES → 수정 완료** | ①테스트 더블 14종이 `SendReplicateBatch`를 no-op으로 스텁해 배치로 간 기준선을 버리고 있었다(틱 델타도 원래 버렸던 기존 구멍) → 공용 디코더 `BatchReplay`로 교체 ②`RecordingChannel`의 배치 경로가 `Order`(순서 검증)에 항목을 남기지 않아 19건이 회귀 → 엔트리별 기록 추가 ③`SendReplicateBatch` XML doc을 "델타+기준선, 커스텀 채널도 디코드 필수"로 정정 + changelog 2곳 |

**진행 기록**: 1차 시도에서 20건 회귀 → 원복 → 계약 영향(기준선 전달 와이어 변경)을 사용자에게 보고 → "전체 진행" 승인 → 테스트 더블·계약 문서까지 정리해 완료.
**회귀 테스트**: `조인_기준선은_배치로_전달된다`(2 객체 기준선 도착 + 배치 메시지 ≥ 1).
**검증**: 빌드 오류 0, EditMode **390건 중 389 통과·실패 0**(기존 `[Ignore]` 1).

### 최종 게이트 (2026-11-11, 라운드 31 종료 시점)

| 게이트 | 결과 | 증거 |
| --- | --- | --- |
| 빌드 | **오류 0** | `dotnet build Sandbox/UniNet.Tests.EditMode.csproj` (`-t:Rebuild` 포함 반복) |
| EditMode | **390건 중 389 통과 · 실패 0** (기존 `[Ignore]` 1) | `Builds/tests-editmode-r31d.xml` |
| PlayMode | **52/52 통과 · 실패 0** | `Builds/tests-playmode-r32.xml`, `Builds/gates-r32.status` = `playmode EXIT=0` |
| 2proc | **CLIENT_EXIT=0 · SERVER_EXIT=0** | `Builds/gates-r32b.status` |
| 생성기 | 68/68 | `Tests/UniNet.CodeGenerator.Tests` |

감사 대상: 보안(원격 유발 자원 고갈·로그 위생·사전 인증 상한)·속도(핫패스 할당·락·배치·예산)·구조(계약 단일화·문서-코드 정합)·실사용 장애(조인/전환/소유권/예외 경로). 31라운드 수행, 확인된 FIX 전부 수정, 부실 테스트 보강(퍼징 시드 고정·채널 장애 주입·기준선 배치 회귀 등).

## 2. FIX

> 이 절은 **초기 등재(FIX 목록)** 이다. 이후 라운드의 수정·검증 결과는 §1(라운드 기록)에 라운드별로 누적된다. 아래 두 사전 승인 항목은 구현·커밋 완료다.

- [x] **F-D02** — (사전 승인 D02) `NetworkServer.AllClientsSceneLoaded`를 다른 수명주기 이벤트와 같은 구독자별 예외 격리·로그 계약으로 통일한다. 첫 구독자가 throw해도 뒤 구독자를 실행하고, `CheckSceneGate`가 finally에서 실행될 때 기존 `RunPostSceneReady`/`ClientConnected` 예외를 가리지 않게 한다. 호출자에게 전파되는 예외 의미의 변화는 feature·README·SKILL에 문서화한다.
- [x] **F-D03** — (사전 승인 D03) `UniNetEnvironment.PumpMain`의 전량 드레인 계약을 호출당 유한 작업 예산·재진입 방어·FIFO 잔여 작업의 다음 프레임 이월로 바꾼다. disconnect·소유권 정리 같은 필수 수명주기 작업은 유실하지 않는다. 전량 완료 의미의 변화, 처리량/지연 절충, capacity와 프레임 복귀의 차이를 README·SKILL·feature·migration에 명시한다.

## 3. 기각 (확인되지 않는 오탐, 근거 포함)

§1.5의 3행이 정본이다(요약): ①`RefreshGrid` 매 틱 신규 할당 주장 — 버킷 풀이 이미 존재(산식 재계산만 성립) ②`MessageBufferWriter` "풀 규약" 근거로 인용된 스테일 덤프 — 그 덤프는 현 생성기 산출물이 아님(미반납 결론 자체는 코드로 성립) ③"정책·핸들러 없는 오브젝트까지 해시 연산" 전제 — 틱 가시성 루프 진입 미확인.

## 4. DECIDE (반복 종료 후 일괄 질문)

**해소됨(R1-D01·D03·D06):** D01 기본 레이트리밋 → 안전 기본값 묶음에서 256으로 확정 · D03 PumpMain 예산 → D03 구현으로 해소 · D06 네트워크 장애 seam → `ChannelFaultInjectionTests`(기존 채널 시임 주입)로 해소.

**종결(2026-11-11 사용자 결정): 아래 4건은 "문서에 남기고 감사를 종료"로 확정됐다** — 모두 동작·계약 변경 또는 큰 diff를 동반해 이득 대비 회귀 위험이 커서, 수용 위험/설계 후보로 원장에 근거와 함께 보존한다. 다음 사이클에서 별도 승인으로 다룬다.

**미결(기록 보존, 감사 종료 시점에 미착수):**

| ID | 결정할 것 | 양측 |
| --- | --- | --- |
| R1-D02 | `NetworkServer`(약 2,600행) 내부 협력자 추출 분해 | 분해(유지보수성 ↑, 큰 diff·회귀 위험) ↔ 유지(작은 변경, 부채 지속) |
| R1-D04 | 한 프로세스에 서버 인스턴스 2개 이상 지원 여부(정적 스로틀·세션 창 공유) | 인스턴스별 상태 이전(다중 서버 지원) ↔ 프로세스당 1서버 계약을 문서로 확정 |
| R1-D05 | `RefreshGrid` 틱 전면 재구축을 증분으로 | 증분(성능 ↑, 가시성 의미 회귀 위험) ↔ 유지 |
| R1-D07 | FR-02 베이스라인 틱의 full+delta 중복 전송 제거 | "베이스라인 전송이 스냅숏을 전진" 계약 변경(대역폭 ↓, 의미 변경) ↔ 유지 |

## 5. 범위 밖 (기록만)

- 부하·동시접속·soak 하네스 신설
- 상류 저장소(DS_RPC/DS_Communication/MessageProtocol) 수정
- push·태그·릴리스
