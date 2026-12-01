## 0.31.10

동봉 의존성을 최신 릴리스로 승격한다 — DRPC 3.11.4, Communication 3.4.4(포화된 연결 시도 표 비용 수정 포함), MessageProtocol 3.6.5. `Package/tools/update-dlls.sh` 로 17종 DLL 과 문서 버전 표기를 동기화했고, 검증기 기준(`validate-package.sh`)의 패키지 수는 그대로다. 코드 변경 없음.

## 0.31.9

**동봉 의존성 정합(DRPC 3.11.3 · Communication 3.4.3) — 코드·와이어 불변.**

### Changed

- **동봉 DLL 갱신** — DRPC 3.11.3, Communication 3.4.3(RUDP/TCP/Shared 7종), MessageProtocol 3.6.5. DRPC 3.11.3 은 Communication 3.4.3 의 주소별 연결 시도 레이트(`ConnectionAttemptsPerSecond`)를 포함한다.

- **검증** — EditMode 534(533 통과·0 실패·1 건너뜀), 2프로세스 8 PASS/0 FAIL, `validate-package.sh --tag v0.31.9` PASS.

## 0.31.8

**숨김 상태로 파괴된 인스턴스가 렌더러를 되살린 뒤 풀로 돌아간다(UNI-F8-01) — 와이어·기본 설정 동작 불변.**

### Fixed

- **숨김 상태 파괴 시 렌더러 미복원(UNI-F8-01, 감사)** — `UniNetSpawn.Remove` 가 `HiddenRenderers` 기록을 되살리지 않고 버려서, 관심 밖 숨김(`InterestExitPolicy.Hide`) + 오브젝트 풀(`NetworkObjectPool`, 기본 off) 조합에서 인스턴스가 **비활성 상태로 풀에 보관**됐다가 다음 `Acquire` 때 꺼진 렌더러 그대로 되살아났다(보이지 않는 오브젝트). 수정: 기록을 버리기 전에 숨김이 끈 렌더러를 복원한다(게임이 스스로 끈 렌더러는 F7-01 계약대로 건드리지 않는다). 서버 상태·복제·와이어 불변. 검증: `VisibilityRendererOwnershipTests` 2건(숨김해제 소유권 + 숨김 상태 파괴 복원·풀 보관), 되돌림 프로브 **1/2 실패** 확인.

## 0.31.7

**관심 이탈 숨김이 게임이 직접 끈 렌더러까지 켜던 문제(UNI-F7-01) — 와이어·공개 API 불변.**

### Fixed

- **숨김/표시가 렌더러 소유권을 넘본다(UNI-F7-01, 감사)** — `UniNetSpawn.ApplyVisibility` 의 숨김이 하위 트리의 **모든** `Renderer` 를 기록하고 껐기 때문에, 게임이 스스로 꺼 둔 렌더러까지 목록에 들어갔다. 이후 표시 신호가 그 렌더러를 **켜 버려** AOI 이탈/재진입 한 번으로 게임의 렌더링 결정이 조용히 뒤집혔다(서버 상태·복제는 정확, 시각 오류만). 수정: 숨김이 **실제로 자기가 끈** 렌더러만 기록한다 — 이미 꺼져 있던 렌더러는 그대로 두고, 표시도 기록된 것만 되살린다. 검증: `VisibilityRendererOwnershipTests` 1건(게임이 미리 꺼 둔 렌더러가 숨김/표시 왕복 뒤에도 꺼진 채), 되돌림 프로브 **1/1 실패** 확인(`Builds/probe-f7-01.xml`) — 기록 조건 제거 시 그 테스트가 실패한다. EditMode 전체 533(532/0/1).

## 0.31.6

**주기 기준선과 같은 틱의 컬렉션 op 델타를 더 보내지 않는다(UNI-PERF-014) — 와이어·공개 API 불변.**

### Fixed

- **기준선과 op 델타의 같은 틱 순서 충돌(UNI-PERF-014, 감사)** — `Unreliable` 서브는 1초마다 현재 풀 상태를 **신뢰** 배치로 재전송한다(FR-02). 같은 틱에 그 서브의 컬렉션이 바뀌면 op 델타도 `Sequenced` 배치로 만들어졌고, 배치 flush 순서가 신뢰 → 비신뢰라 클라이언트는 `tag-1` 전체 치환을 **먼저** 적용한 뒤 `tag-0` op 시퀀스(`Insert`/`RemoveAt`)를 그 결과 위에 재생했다 — 중복 원소·엉뚱한 원소 삭제. 적용기에는 버전·중복 방어가 없고 서버 스냅샷은 compare 시점에 이미 전진하므로 **자동 복구가 없었고**, 서브가 조용해지면 다음 기준선까지 잘못된 컬렉션이 유지됐다(FR-02 의 "컬렉션은 op 재생이 아닌 전체 치환으로만 수렴" 계약 위반). 이제 기준선 후보가 생긴 틱에는 그 **서브**의 델타를 보내지 않는다: `WriteFull` 이 서브 전체(모든 복제 필드, 컬렉션은 전체)를 담으므로 억제는 무손실이고, 스냅샷이 이미 전진해 다음 틱 compare 는 자연히 비어 있다. 기준선 자신의 직렬화가 어느 한 뷰라도 실패하면 후보를 만들지 않고 델타를 종전대로 보내(이중 적용도 억제로 인한 유실도 없음) 다음 간격에 재시도한다 — 이를 위해 내부 `TryWriteFull` 이 "조건부 빈 뷰"와 "직렬화 장애"를 구분하는 `out bool faulted` 오버로드를 얻었다(공개 API 추가 없음). 억제된 델타의 `(Before, Advanced)` 스냅샷 쌍은 기준선 후보로 옮겨 전달 패스 스킵 시 되돌림 계약(UNI-PERF-013)이 그대로 유지되고, 기준선이 직접 배달되지 못해도 다음 틱 델타가 재생성된다. flush 순서(신뢰 → 비신뢰)는 뒤집지 않는다. 검증: `ReplicationDeliveryBatchTests` 11종(신규 1종 — 기준선 틱에 `RemoveAt`+`Insert` 를 섞어 변경하고 flush 순서를 그대로 재생해도 클라이언트 컬렉션이 정확하며, 조용해진 다음 틱에도 추가 전송 없이 상태가 유지된다), 되돌림 프로브 **1/1 실패**(`Builds/tests-editmode-perf014-revertprobe.xml` — 억제 블록을 지우면 배치 2개, `Expected: 3 But was: 4`), EditMode 532(531 passed / 0 failed / 1 skipped), `error CS` 0.

## 0.31.5

**사용자 훅 격리를 부류 전체로 닫고 스킵된 델타를 재시도한다(UNI-PERF-013) — 와이어·공개 API 불변.**

### Fixed

- **사용자 훅 격리가 개별 호출부에만 적용(UNI-PERF-013, 감사)** — PERF-011(1차)·PERF-012(전달) 라운드가 같은 부류를 조금씩 남겼다: 1차 객체 루프의 `policy?.NetworkUpdateFrequencyHz`·`NetworkReplicationDelivery`·`NetworkPriority`(3곳), `ForceSendHeld` 의 `IsRelevant`, 그리고 틱 `try` **밖**에서 도는 `RefreshGrid` 의 `GetSpawnTransform`. 하나라도 던지면 그 틱이 중단되거나 같은 틱의 델타가 flush 되지 않았다. 이제 사용자 정책 접근은 **단일 안전 경로** `TryReadPolicy` 로 통일된다: 1차 패스는 객체당 네 스케줄 멤버(`NetworkUpdateFrequencyHz`·`NetworkReplicationDelivery`·`NetworkPriority`·`IsNetworkDormant`)를 델타 생산 **이전**에 한 번에 읽고, 전달 패스는 후보당 전달 모드·휴면을 다시 읽으며(연기는 생산 틱을 넘어 살아남는다), `IsRelevant` 계열은 항상 격리된 단위 안에서만 호출된다 — `ForceSendHeld` 의 수신자 루프는 수신자별로, `RefreshGrid` 는 스폰 훅 예외 시 격자 버킷 대신 `_gridAlwaysRelevant` 로 fail-open(격자 이전 판정과 동일)한다. 훅 6종이 어느 경로에서 던져도 틱은 완주하고 틱 꼬리 배치 flush 도 실행된다. 관측: `VisibilitySkippedCount`(1차·그리드 갱신)/`DeliverySkippedCount`(전달) + 객체·서브당 5초 스로틀 `LogFault` 1건 — 새 공개 API 는 없다. 채널 송신 예외는 종전대로 틱을 중단시킨다(사용자 콜백이 아닌 전송 실패).
- **스킵된 델타의 조용한 유실(UNI-PERF-013, 감사)** — 이전 계약은 스킵된 후보를 `RetireDelta`+`Clear` 로 버려, 필드가 다시 바뀔 때까지 수신자가 발산했다(스냅샷은 이미 전진). 이제 델타 후보가 compare 의 `(Before, Advanced)` 스냅샷 쌍을 들고 다니고(생성 compare 는 항상 새 배열을 할당하므로 참조 복원이 정확한 되돌림), 전달 패스가 아무 수신자에게도 보내지 않은 채(`spent == 0`) 스킵하면 스냅샷이 여전히 `Advanced` 인 경우 `Before` 로 되돌려 **다음 틱 compare 가 같은 델타를 다시 만든다**. 두 경계는 의도적이다: 같은 키의 보존 항목이 이미 있으면 그 항목이 재시도이고, 부분 전달(`spent > 0`)된 후보는 전진 스냅샷을 유지한다(되돌리면 수신자가 이미 적용한 컬렉션 op 델타가 재생된다). 1차 패스 스킵은 compare 이전에 끝나 스냅샷이 전진하지 않으므로 되돌림 없이 다음 틱에 재생성된다. 문서: `Document/features/replication-batching-delivery.md`·`Document/features/rpc-interest-filter.md`. 검증: `ReplicationHookIsolationTests` 8건(훅 6종 파라미터화 — 각 케이스에서 틱 완주·같은 틱 타 객체 델타/배치 flush·훅 시도 1회·스킵 카운터·다음 틱 재시도, 연기 후보 스냅샷 되돌림, 그리드 스폰 훅 격리), 되돌림 프로브 **8/8 실패**(`Builds/perf13-revert.xml` — 격리 catch 3곳을 `throw;` 로 치환), EditMode 531(530 passed / 0 failed / 1 skipped), `error CS` 0, 2proc 8/8, `validate-package.sh --tag v0.31.5` PASS.

## 0.31.4

**전달 패스 사용자 훅 예외 격리(UNI-PERF-012) — 와이어·기존 공개 동작 불변.**

### Fixed

- **전달 패스의 사용자 훅 예외가 복제 틱을 중단(UNI-PERF-012, 감사)** — 복제 틱 2차(전달) 패스가 후보마다 `IUniNetReplicationPolicy.IsNetworkDormant`·`NetworkReplicationDelivery`·`IsRelevant`(사용자 relevancy·cull distance·스폰 transform)를 격리 없이 호출했다. 1차에서 예산 초과로 연기된 후보는 다음 틱 전달 패스로 되돌아오므로 결정론적으로 던지는 훅 1개면 매 틱 재현되고, 중단되면 1차 델타는 flush 되지 않은 채 스냅샷만 전진해 해당 필드가 값이 다시 바뀔 때까지 수신자에서 발산했다(UNI-PERF-011 격리는 1차 객체 루프에만 적용된 비대칭). 사용자 콜백 호출만 후보 단위 try/catch 로 격리해 예외 후보 하나를 그 틱에서 버리고 나머지 후보·틱 꼬리 flush 는 완주시킨다. 관측: `NetworkServer.DeliverySkippedCount` + sub 당 5초 스로틀 `LogFault` 1건. 채널 송신 예외는 종전대로 틱을 중단시킨다(abort 시 pooled 소유권 반환 계약 유지 — `CoreInvariantRegressionTests`). 델타는 필드별 절대값이라 버려진 후보는 다음 변경에서 수렴하고, 이미 큐에 들어간 항목은 상태를 보존한다. 문서: `Document/features/replication-batching-delivery.md`·`Document/features/rpc-interest-filter.md`. 검증: `DeliveryFaultIsolationTests` 1건, 되돌림 프로브 **1/1 실패**(`Builds/fix6-revert.xml`), EditMode 523(522 passed / 0 failed / 1 skipped), 2proc 8/8, `validate-package.sh --tag v0.31.4` PASS.

## 0.31.3

**동봉 스택 승격 — DRPC 3.11.2 · Communication 3.4.2 · MessageProtocol 3.6.5.** 기능·와이어 변경 없음.

### Dependencies

- 위 버전의 라이브러리 DLL 17종을 갱신했다. 각 상류 릴리스는 감사 수정만 포함한다: DRPC 3.11.2(드레인이 스트림 서빙 완주를 기다림), Communication 3.4.2(TLS `Stop` 경합 평문 유출 차단·프레임/유휴 타임아웃 상한·레이트리밋 바이트 예산 포화), MessageProtocol 3.6.5(프레임 경계를 넘는 컬렉션 길이 거부). `Package/tools/update-dlls.sh` 핀 맵과 문서 버전 동기화가 함께 갱신되었다.

## 0.31.2

**사용자 훅 예외의 복제 틱 격리(UNI-PERF-011) · 소유권/가시성 기준선 배치 지역화(UNI-SEC-006) — 와이어·기존 공개 동작 불변.**

### Fixed

- **사용자 훅 예외가 전체 복제 틱을 중단(UNI-PERF-011, 감사)** — 복제 틱의 객체 루프가 `UpdateVisibility`(사용자 `IUniNetReplicationPolicy.IsNetworkRelevant` 포함)·`IsNetworkDormant` 를 격리 없이 호출해, 훅 하나의 예외가 `TickReplication` 전체를 중단시키고 같은 틱의 모든 수신자 복제를 유실시켰다. 객체별 try/catch 로 격리해 예외 객체만 그 틱을 건너뛰고(다음 틱 재시도) 나머지 객체의 델타·배치는 계속 전송한다. 관측: `NetworkServer.VisibilitySkippedCount` + 객체당 5초 스로틀 `LogFault` 1건. 서브 직렬화 격리와 동형. 문서: `Document/features/replication-batching-delivery.md`·`Document/features/rpc-interest-filter.md`. 검증: `VisibilityFaultIsolationTests` 1건, 되돌림 프로브 **1/1 실패**(`Builds/fix5-revert-perf.xml`).
- **소유권·가시성 기준선 배치가 서버 전역 공유(UNI-SEC-006, 감사)** — `SendOwnershipBaseline`·`SendVisibilityState` 가 전역 `_baselineBatch` 를 공유해, 사용자 serializer 가 `SetOwner` 를 호출하는 중첩 경로(내부 소유권 기준선이 먼저 flush/clear)나 전송 예외에서 바깥 수신자의 초안 잔여가 다른 수신자에게 섞일 수 있었다. 두 메서드를 호출 단위 `BatchBuffer` 로 분리(SEC-005 캐치업과 동일 패턴)하고 `_baselineBatch` 필드를 제거했다. 중첩 호출에서도 수신자별 (NetId,SubId) 엔트리가 정확히 한 번씩만 들어간다. 문서: `Document/features/connection-lifecycle.md`·`Document/features/replication-batching-delivery.md`. 검증: `BaselineBufferIsolationTests` 2건(가시성 경로·소유권 경로), 되돌림 프로브 **2/2 실패**(`Builds/fix5-revert-sec.xml`).

## 0.31.1

**캐치업 기준선 원자성(UNI-SEC-005) · 복제 틱 할당 제거(UNI-PERF-007/008) — 와이어·기존 공개 동작 불변.**

### Fixed

- **캐치업 기준선 비원자성(UNI-SEC-005, 감사)** — `SendCatchup` 이 서버 공유 `_baselineBatch` 에 수신자 A용 기준선을 쌓다가 중간 예외(파괴된 동적 오브젝트의 transform provider, `SendOwnerUpdate`/`SendSpawn`, 사용자 relevancy hook)로 중단되면 잔여 엔트리가 **다음 수신자의 플러시에 섞여** 나갔고(소유자 전용 필드 교차 노출), 첫 수신자는 받지도 못한 객체가 `_visible`/`_everVisible` 에 기록돼 재진입 기준선이 영구 억제됐다(`ClientConnected` 도 미발화). 수정: catch-up 배치를 **호출 단위 로컬 `BatchBuffer`** 로 분리해 성공 시에만 flush 하고, `_visible`/`_everVisible` 커밋은 해당 객체 기준선이 배치에 들어간 뒤로 미루며 실패 시 되돌린다. 동적 transform 해석은 owner 통보 **전**에 수행하고 실패한 객체만 건너뛰어 나머지 catch-up 은 계속한다. `SendOwnershipBaseline`·`SendVisibilityState` 도 공유 배치를 try/finally 로 비우고, 가시성 재진입에서 기준선 전송이 실패하면 `Seen` 을 되돌려 다음 갱신이 재시도한다. 관측: `NetworkServer.BaselineSkippedCount`(건너뛴 객체 수, 객체당 `LogFault` 1건). `ClientConnected` 발화 시점(기준선·캐치업 이후)·캐치업 순서·와이어는 불변. 문서: `Document/features/connection-lifecycle.md`. 검증: `CatchupBaselineAtomicityTests` 2건(중간 예외 후 다음 수신자 무중복 기준선·첫 수신자 visible 롤백+재시도 완전 기준선), 되돌림 프로브 **2/2 실패** 확인(`Builds/sec005-revertprobe.xml` — 공유 배치+롤백 제거 시 두 테스트 모두 실패).

### Changed

- **복제 틱 후보 할당 제거(UNI-PERF-007, 감사)** — 예산 연기 후보(`DeferredDelta`)를 틱마다 새 객체로 만들지 않고 `Stack<DeferredDelta>` 풀에서 재사용한다. 해제 시 수신자 비트·참조를 정리해 반환하고, tick 밖(캐치업·무효화)에서 제거된 항목은 `_tickActive` 로 즉시/지연 반환을 구분해 이중 반환을 막는다. 변경 sub 1,000개 기준 **647,168 B → 462,848 B/틱**(−184,320 B, ≈−28%, `GC.GetTotalMemory(false)` 24틱 중 증가 틱 중앙값 — 이 런타임은 `GC.GetAllocatedBytesForCurrentThread()` 가 항상 0). 와이어·전달 계약·공개 API 불변.
- **프레임별 오브젝트 스냅샷 할당 제거(UNI-PERF-008, 감사)** — `NetworkServer.SnapshotObjects(List<(ulong NetId, ServerObjectEntry Entry)>)` 오버로드를 추가하고(기존 `IReadOnlyList` 반환형 유지 — 추가 전용), `UniNetDriver` 가 정적 리스트를 재사용하며 무인자 `TickReplication()` 도 내부 `_tickSnapshot` 을 재사용한다. 버퍼는 호출 간 보관하지 않는 계약이다. 등록 객체 1,000개 기준 **16,384 B → 0 B/호출**. 문서: `Document/features/replication-batching-delivery.md`.

### Dependencies

- **DRPC 3.11.1 · Communication 3.4.1 · MessageProtocol 3.6.4** 로 동봉 스택을 승격했다. DRPC 3.11 의 TCP 전송 선택(F09)이 Communication 의 TCP 어셈블리를 참조하므로 `Communication.Network.TCP.Shared/Client/Server` 세 DLL 을 캡슐에 추가했다(이전에는 RUDP 만 동봉되어 Unity 가 `Unable to resolve reference` 로 어셈블리를 로드하지 못했다). `Package/tools/update-dlls.sh` 의 버전 맵과 복사 목록, 문서 버전 동기화가 함께 갱신되었다. 검증: EditMode 519(518/0/1), 2proc PASS 8/FAIL 0.

## 0.31.0

**관심 이탈 정책 — 옵트인 `Hide`, 기본 `Keep`(무변경) · 와이어 16 추가 전용 (UNI-F02b).**

### Added

- **관심 이탈 정책(UNI-F02b)** — 관심 밖으로 나간 오브젝트의 클라이언트 인스턴스를 서버가 어떻게 다룰지 정하는 옵션. 공개 표면: `InterestExitPolicy { Keep, Hide }`·`InterestFilterOptions.ExitPolicy`(기본 `Keep`, 정의되지 않은 값은 `Keep` 으로 정규화). `Keep` 은 0.30.0 과 완전히 동일하다 — 숨김 신호를 보내지 않고, 와이어 16 을 쓰지 않으며, 클라이언트는 마지막 상태를 유지한다. `Hide` 는 이탈한 연결에만 와이어 16 `[netId:u64][visible=false]` 를 ReliableOrdered 로 1회 보내고, 재진입 시 `visible=true` 를 기존 스폰 기준선보다 먼저 보내 복구한다 — 파괴/재스폰이 아니며 클라이언트는 `Renderer`(비활성 자식 포함)만 끄므로 재진입 기준선이 기존 인스턴스에 그대로 적용된다. 소유 연결의 오브젝트는 이탈해도 숨기지 않고(소유권 예외), 소유권이 숨겨진 연결로 넘어오면 즉시 show 한다. 연결 해제·오브젝트 파괴 시 `_hidden` 장부를 정리한다. `IUniNetSystemChannel.SendVisibility` 기본 no-op + `SystemChannelDecorator`/`ProfiledSystemChannel` 전달·9바이트(System) 계상. 문서: `Document/features/rpc-interest-filter.md`·`README.md`·`skills/uninet/SKILL.md`. 검증: `InterestExitPolicyTests` 4건(기본 Keep 불변·Hide 1회 후 미전송·재진입 show→기준선→델타 복구·소유권 예외).

### Changed

- **패키지 0.30.0 → 0.31.0** — F02b 추가 전용 표면. `Keep`(기본)이면 기존 송신 경로·바이트·생성 코드 산출물이 0.30.0 과 동일하고, `Hide` 는 와이어 16 만 추가로 쓴다.

## 0.30.0

**히트박스 포즈 리와인드 — 옵트인, 기본 OFF·서버 로컬 (UNI-F03) · 이동 입력 정지 압축 — 옵트인, 기본 OFF·와이어 추가 전용 (UNI-F10).**

### Added

- **히트박스 포즈 리와인드(UNI-F03)** — 지연 보상 판정을 위치(XZ)에서 **위치+회전**으로 확장하는 옵션(기본 **OFF**). 공개 표면: `HitboxHistoryOptions`(`Enabled` 기본 `false`·`Depth` 기본 64·`SampleIntervalSeconds` 기본 1/60·`MaxObjects` 기본 64·`MaxRewindSeconds` 기본 0.25), `UniNetHitboxHistory.Options`, `UniNetManager.HitboxHistory`, `NetworkBehaviour.TryGetHistoricalPose(double serverTime, out Vector3 position, out Quaternion rotation)`. `NetworkRewindHistory = true` 인 서버 개체의 transform 에서 위치+회전을 샘플링하고(위치 lerp·회전 shortest-arc slerp·미래는 최신 홀드), 게임은 `클라 사격 시각 − RTT/2 − 보간 지연`을 계산해 질의한다. 반환 계약: 서버 아님·옵션 OFF·포즈 버퍼 없음·`MaxRewindSeconds` 초과·버퍼 창 이전이면 **false + 현재 자세**(판정 거부가 아닌 근사), 창 안이면 true. 기록은 `UniNetDriver` 틱에서 `MaxObjects` 예산으로 제한되고, OFF면 `PoseHistory` 미할당·기록 0으로 스폰/틱 비용이 0.29.0과 동일하다. 이력은 서버 로컬이라 **와이어 불변**. 메모리: 샘플 36B(정렬 약 40B), Depth 64 ≈ 2.5KiB/개체, MaxObjects 64 ≈ 160KiB. CPU: 64개체·60Hz ≈ 3,840 records/s, OFF 0. 문서: `Document/features/hitbox-pose-rewind.md`·`README.md`·`skills/uninet/SKILL.md`. 검증: `HitboxPoseRewindTests` 9건(보간·slerp·끝값 홀드·랩어라운드·기본값·과거 질의·상한/창 초과 fallback·OFF 미할당·MaxObjects 캡), 되돌림 프로브 1건(기록 줄을 빼면 1건 실패 — `TryGetHistoricalPose_과거_포즈를_반환한다`, `.crew/logs/f03-revertprobe.xml`), EditMode **501케이스 / 500통과 / 0실패 / 1건너뜀**, 2프로세스 PASS 8 / FAIL 0.
- **이동 입력 정지 압축(UNI-F10)** — 동일 입력이 연속될 때 매 고정 스텝 전송하지 않고, `MaxHoldTicks`(1..8, 기본 8 = 서버 입력 큐 용량) 경계에서 `holdCount` 1바이트를 덧붙인 하트비트로 압축하는 옵션(기본 **OFF**). 공개 표면: `MoveInputCompressionOptions`(`Enabled` 기본 `false`·`MaxHoldTicks`), `UniNetMoveInputCompression.Options`, `UniNetManager.MoveInputCompression`, `INetworkMoveSimulation.AdoptInput(uint, ReadOnlySpan<byte>, int holdCount)` 기본 구현(2-인자 위임 — 커스텀 엔진 무변경 컴파일). 소유자는 **매 스텝 시뮬레이션**하고 메시지만 생략하며, 입력 변경 시 즉시 전송·경계 도달 시 하트비트·`ResetOwnerStream`/풀 재사용 시 게이트 리셋. 서버는 마지막 채택 이후 빈 큐로 hold-last 시뮬레이션한 스텝 수를 빼고 남은 시퀀스만 큐에 재구성하며, 서버가 앞서 있으면(`owed <= 0`) 즉시 채택하고 ack를 점프시킨다. 첫 count1 메시지는 레거시 포맷이지만 옵션이 켜져 있으면 추적을 시작해 첫 하트비트의 중복 재구성을 막는다. MOV-003(`inputExpirySteps > 0`)과는 함께 쓰지 않도록 서버가 레거시 경로로 폴백한다. 와이어는 **추가 전용**(하트비트만 `8+L` → `9+L`, 비압축 스트림은 0.29.0과 바이트 동일). 대역폭(60Hz, L=8): 960 B/s → 127.5 B/s ≈ 87% 절감(정지 유지 시). 결정성: 같은 입력 시퀀스는 압축/비압축이 같은 상태 바이트·위치를 낸다. 문서: `Document/features/move-input-compression.md`·`README.md`·`skills/uninet/SKILL.md`. 검증: `MoveInputCompressionTests` 8건(경계 하트비트·변경 즉시·리셋·클램프·결정성·빠른 재구성·서버 앞섬 ack 점프·서버 OFF·malformed), 되돌림 프로브 1건(서버 재구성을 끄면 2건 실패 — `빠른_도착은_건너뛴_시퀀스를_재구성해_순서대로_채택한다`·`서버가_이미_더_시뮬레이션했으면_카운트는_즉시_채택되고_큐는_비어_있다`, `.crew/logs/f10-revertprobe.xml`), EditMode **501케이스 / 500통과 / 0실패 / 1건너뜀**, 2프로세스 PASS 8 / FAIL 0.

### Changed

- **패키지 0.29.0 → 0.30.0** — F03/F10 추가 전용 표면. 기존 이동·리와인드·직렬화·생성기 산출물의 바이트·동작은 불변(생성기 변경 없음).

### Fixed

- **압축 스트림 첫 하트비트의 중복 재구성** — 압축 스트림의 첫 `holdCount = 1` 메시지는 기존 8+L 포맷이라 서버가 비압축 경로로 채택하는데, `_holdTracking` 을 켜지 않으면 첫 하트비트가 서버가 이미 hold-last로 시뮬레이션한 스텝을 다시 큐에 넣어 중복 시뮬레이션했다. 옵션이 켜진 서버는 비압축 채택에서도 추적을 시작하고, 재구성은 `max(seq − owed + 1, _lastSeenSeq + 1)` 로 이미 본 시퀀스를 건너뛴다.

## 0.29.0

**원격 적용 시각 보정 — 옵트인, 기본 OFF·와이어 불변 (UNI-F04) · 오브젝트 참조 직렬화 (UNI-F06) · 오브젝트 풀링 (UNI-F07).**

### Added

- **오브젝트 풀링(생성기 0.3.4, UNI-F07)** — 동적 스폰/디스폰 경로가 프리팹 인스턴스를 재사용하는 옵션(기본 **OFF**). 공개 표면: `NetworkObjectPool.Enabled`(기본 `false`)·`CapacityPerPrefab`(기본 32, `0`/음수 = 보관 안 함)·`Count(prefabId)`·`PooledPrefabCount`·`Clear()`, `NetworkBehaviour.OnNetworkSpawn()`·`OnNetworkDespawn()`·`OnNetworkPoolReset()`(보호 가상 콜백 신규). 풀 키는 프리팹(`NetworkSpawnable.PrefabId`)이고, 정리는 씬 전환(`UniNetDriver.OnSceneLoaded`)·`ClientStop`/`ClientAsync`·`ServerStop`/`ServerStopAsync`·도메인 리로드(`RuntimeInitializeOnLoadMethod(SubsystemRegistration)`)에서 한다. **재사용 상태 초기화 계약**: netId·slot·세대 스탬프·리와인드 이력 → 0, 정책 값(`NetworkPriority`·`NetworkUpdateFrequencyHz`·`NetworkReplicationDelivery`·`NetworkCullDistance`·`NetworkDormant`·`NetworkRewindHistory`)은 **첫 스폰 시점 값**으로 복원, 복제 필드는 생성기 방출 `__UniNetResetState`가 기본값으로(배열 `Array.Empty`, `List` 새 리스트, 그 외 `default`), 컴포넌트 캐시는 `OnNetworkPoolReset`. 리셋이 필수인 이유: 스폰 기준선은 `OwnerOnly`를 비소유자에게, `SkipOwner`를 소유자에게 보내지 않으므로 그 값이 리셋 없이는 이전 생애에서 샌다. 콜백 규약은 풀 사용 여부와 무관하게 동일하다 — 서버는 등록 후 `BroadcastSpawn` **직전**(콜백이 세팅한 값이 기준선에 실린다), 클라는 기준선 적용 후, 디스폰은 등록 해제 **전**(`NetId`·`IsOwner` 유효), 씬 오브젝트 등록에는 발화하지 않는다. off 면 `Instantiate`/`Destroy` 경로·와이어 바이트·성능이 0.28.0과 동일하다(추가 전용). 문서: `Document/features/object-pooling.md`. 검증: `ObjectPoolingTests` 6건(재사용 상태 누수·풀 상한·씬 전환 정리·호출 규약·기본 불변·서버 콜백 시점), 되돌림 프로브 1건(리셋 사슬을 끊으면 2건 실패 — `Expected: 1 / But was: 0`), EditMode **482케이스 / 481통과 / 0실패 / 1건너뜀**, 2프로세스 PASS 8 / FAIL 0, 생성기 헤드리스 72/72.
- **오브젝트 참조 직렬화(생성기 0.3.3, UNI-F06)** — `[Replicated]` 필드와 RPC 인자에 `NetworkBehaviour` 및 그 파생 컴포넌트 참조를 그대로 넣을 수 있다. 참조는 **정체성**(`netId` 8B + `SubId` 1B = 9바이트)으로만 실리고, 수신 측이 살아있는 오브젝트 표(`UniNetEnvironment.Client` → `.Server`)에서 해석한다 — 스폰·소유권·`NetworkParent`가 이미 쓰는 표현의 재사용이라 새 와이어·프로토콜 범프가 없다. `null`은 `netId 0` 센티널 8바이트(카운터 미증가), 해석 실패(미등록·디스폰·타입 불일치)는 예외 대신 `null` + `UniNetReference.UnresolvedCount`. 공개 표면: `UniNetReference.Write`·`Read<T>`·`Resolve`·`TryGet<T>`·`UnresolvedCount`·`ResetDiagnostics`. 참조 필드의 델타 마스크만 `ReferenceEquals`로 비교한다 — `UnityEngine.Object`의 `Equals`는 파괴된 인스턴스와 `null`을 같다고 봐 "디스폰된 대상을 참조에서 지움" 델타가 통째로 사라지기 때문이다. 자기 참조·순환 참조는 정체성이라 와이어에 재귀를 만들지 않고, 참조를 쓰지 않는 기존 메시지는 바이트 단위로 불변이다. 문서: `Document/features/object-reference-serialization.md`. 검증: `ObjectReferenceSerializationTests` 7건(와이어 9B 계약·디스패치 해석·리플리케이션 델타·자기/순환·미등록/디스폰 · 카운터·기존 와이어 불변), 되돌림 프로브 1건(생성기 참조 분기를 제거하면 픽스처가 UNINET002로 컴파일되지 않는다), EditMode **476케이스 / 475통과 / 0실패 / 1건너뜀**, 2프로세스 PASS 8 / FAIL 0.
- **원격 적용 시각 보정(`UniNetTime.CorrectRemoteApplyTime`, UNI-F04)** — 클라 `UniNetTime.Now` 의 편도 바이어스는 [ADR-0053](decisions/0053-서버-시간-동기화-계약-편도-바이어스-수용.md) 계약 그대로 두고, **원격(비권한·비소유) 개체의 상태 적용 시각**만 옵션으로 `now − RTT/2` 만큼 앞당긴다 — "지금 도착한 상태는 편도 지연 전에 생산됐다"를 보간 버퍼 시각에 반영한다. 새 표면 5종: `CorrectRemoteApplyTime`(bool, 기본 `false`), `MaxRemoteApplyCorrectionSeconds`(기본 `0.25` = 500 ms RTT, `0`/음수는 비활성), `RoundTripMilliseconds`(`Func<double>` ms — 기본값이 기존 ADR-0029 핑 EMA `UniNetEnvironment.Client.RoundTripTimeMs` 라 **새 계측 0**), `RemoteApplyCorrectionSeconds`(`clamp(RTT/2, 0, 상한)` — off·`-1` 미확인 센티널·음수·NaN·∞ → 0), `RemoteApplyTime(double now)`(off 면 입력 그대로, on 이면 `max(0, now − 보정)`). 배선은 `NetworkTransform.SnapshotTime()` 의 **도착 시각 축 한 줄**이고, F05 스탬프 축(서버 송신 시각 = 생산 시각)은 **보정하지 않는다**(이중 차감 방지) — 두 옵션 동시 on 이 안전하다. 권한·예측 소유자는 기존 `IsServer || IsOwner` 가드 뒤라 보정 타임라인에 구조적으로 들어가지 않는다(자기 상태를 과거로 밀어 진동하는 경로 없음). 와이어·직렬화·생성기·`UniNetEndpointOptions` 변경 0 이고, off 면 타이밍·바이트·공개 API 가 0.28.0 과 동일하다 — 신규 멤버는 추가 전용이다. 클램프 상한의 근거: 상한이 없으면 한 번 튄 RTT 샘플이 원격 상태를 0.5 s 이상 과거로 밀어낸다. 문서: `Document/features/remote-apply-time-correction.md`·[ADR-0053](decisions/0053-서버-시간-동기화-계약-편도-바이어스-수용.md) `## Phase B 구현`. 검증: `RemoteApplyTimeCorrectionTests` 10건(off 타이밍 불변·상한/최소 0 클램프·미확인 RTT·F05 축 미보정·권한/소유자 제외), 되돌림 프로브 1건(보정 줄을 빼면 on-렌더 테스트만 실패, `Expected 2.0 / But was 1.4`), EditMode **469케이스 / 468통과 / 0실패 / 1건너뜀**, 2프로세스 PASS 8 / FAIL 0.

### Changed

- **소스 생성기 0.3.3 → 0.3.4** — 모든 `[Replicated]` 필드를 기본값으로 되돌리는 정적 partial `__UniNetResetState`와, 이를 부르는 핸들러 오버라이드 `ResetState(object)`를 방출한다(F07 풀 재사용 계약 — `OwnerOnly`/`SkipOwner` 필드는 기준선이 덮지 못하므로 리셋이 유일한 방어선이다). 리셋은 풀 경로에서만 호출되므로 풀을 쓰지 않는 타입의 생성 코드·와이어는 텍스트·바이트 동일하다.
- **소스 생성기 0.3.2 → 0.3.3** — `ArgKind.NetworkBehaviour` 참조 타입 분기, 참조 필드의 UNINET002 면제, 참조 필드 델타 마스크의 `ReferenceEquals` 비교. 참조를 쓰지 않는 타입의 생성 코드는 텍스트·바이트 동일하다.

### Fixed

- **Host despawn pooled one instance twice (UNI-F07, review F1)** — a listening server's despawn returns the instance to the pool in `NetworkDestroy`, then the host-local client applies the same despawn and `UniNetSpawn.Remove` returned the **server original** again: the `nb != null` gate assumed `Destroy` had removed the object, but the pooled path only deactivates it. Two entries for one GameObject meant two later spawns could hand the same instance to two netIds at once. Fixed in two layers: `Remove` now gates its release/destroy block on `!nb.IsServer` (same predicate as the despawn-callback skip, so the server original is only unregistered), and `NetworkObjectPool.Release` is idempotent — an instance already under the pool root (the pool's own marker) is reported as released instead of stored again. Wire and public API unchanged.
- **`NetworkTransform` pool reuse dropped the first-spawn policy (review F3)** — `OnNetworkPoolReset` re-hardcoded `NetworkReplicationDelivery = Delivery.Unreliable` (the `Awake` default) after `ResetForPoolReuse` had restored the first-spawn baseline, so a `ReliableOrdered` policy set in the configure callback vanished on reuse. The line is removed; pose, interpolation, prediction and `_ackState` reseeding are unchanged. Wire and public API unchanged.
- **Consumer-document accuracy (review F2, F4, F5, F6)** — `Document/features/object-pooling.md`: fixed a stray Russian word, documented that a retained instance's public `NetId` getter recomputes a hierarchy hash while uncomputed (it is **not** 0), and stated that host despawn never returns an instance twice. `skills/uninet/SKILL.md`: the spawn/despawn/pool-reset hook names are reserved — a same-name method in a base type hides them and the library never calls it without `override`. `Document/features/object-reference-serialization.md`: received references are resolved by the wire's `netId`/`SubId` with no authorization check (ownership/visibility is the handler's), and `UnresolvedCount` is process-global, never reset at session boundaries.

## 0.28.0

**L 기능 Wave 1 — snapshot tick interpolation and network parenting, both opt-in and off by default (generator 0.3.2).**

### Added

- **Snapshot tick stamp (`NetworkServer.StampSnapshotTime`, UNI-F05)** — when enabled, every replication batch carries the server send time as an 8-byte trailer after the last entry (`UniNetTime.Now`, the same domain the client clock is synced to by `BroadcastTimeSync`). The generated decoder reads it into `UniNetSnapshotClock` for the duration of the apply loop, so `NetworkTransform` samples its snapshot buffers on a **server-time axis** instead of arrival time: two snapshots 100 ms apart interpolate on a stable axis regardless of jitter, and a late reliable baseline cannot poison it (`SnapshotBuffer` already drops time reversals). Default `false` — the wire stays byte-identical to 0.27.x. The trailer is append-only and every existing decoder stops after `count` entries, so an updated server and an old client coexist with no protocol bump ([ADR-0060](decisions/0060-스냅샷-틱-스탬프.md)).
- **`NetworkParent` hierarchy replication (UNI-F08)** — new opt-in component that replicates a parent **identity** (`netId` + slot) plus the child's local pose as ordinary `[Replicated]` state, so delta batching, baselines, catch-up and interest filtering all apply and no new wire is needed. Server-authoritative `TrySetParent`/`ClearParent` reject self and descendant targets (cycle protection, 64-step depth cap); clients resolve the parent through `NetworkClient.Get(netId, subId)` rather than caching a `Transform`, so the link survives scene transitions, late registration and re-spawning. Promotion policy on parent destruction is documented ([ADR-0061](decisions/0061-네트워크-부모.md)).

### Changed

- **Source generator 0.3.1 → 0.3.2** — the batch receiver reads the optional snapshot-stamp trailer and scopes `UniNetSnapshotClock` around the apply loop. Wire formats unchanged when `StampSnapshotTime` is off.
- **Vendored dependency refresh — DRPC 3.9.0 · Communication 3.0.0 · MessageProtocol 3.4.0** — `Package/Runtime/Dependencies` and `Package/Runtime/UniNet.Unity/Analyzers` move from DRPC 3.8.3 / Communication 2.9.4 / MessageProtocol 3.3.3 to **3.9.0 / 3.0.0 / 3.4.0**. 13 files replaced: the 10 family DLLs (DRPC Attribute·Shared·Client·Server, Communication Shared + RUDP Shared·Client·Server, MessageProtocol + Core) plus the 3 source generators (`DRPC.CodeGenerator` 3.9.0, `MessageProtocol.CodeGenerator` 3.4.0, `UniNet.CodeGenerator` 0.3.2 rebuilt); every `.dll.meta` GUID is unchanged, so consumers keep their plugin settings on upgrade. Shipped `ProductVersion`s: `3.9.0+015f5b0…`, `3.0.0+9d5b29c…`, `3.4.0+c0b0778…`. The 4 remaining bundled files do **not** move — LiteNetLib 2.1.4, BouncyCastle.Cryptography 2.7.0, `System.Diagnostics.DiagnosticSource` 8.0.1 and `System.Runtime.CompilerServices.Unsafe` 6.0.0 are exactly what the new nuspecs require (mismatch 0). No UniNet public API, generator output or wire format changes: the package's own sources are untouched by this bump. `Package/tools/update-dlls.sh` pins the new versions and re-syncs the version figures in `Document/architecture.md` · `deployment.md` · `plan.md`.

### Fixed

- **Consumer documents named a non-existent API** — README and `skills/uninet/SKILL.md` now use `UniNetEnvironment.Server.StampSnapshotTime` / `.BroadcastSkippedCount` / `.TrafficStats` instead of the removed `UniNetManager.Server`; a test executes the documented snippet and reflection-checks every `UniNetManager.*` mention in both files.
- **`NetworkTransform` axis switch now resets arrival pacing** — turning snapshot stamps on (or off) mid-session no longer lets one gap from the old axis pin the adaptive interpolation delay at its 0.12 s cap for ~2 s.
- **`NetworkParent` rejects targets deeper than the 64-step ancestor cap** — a cycle beyond the cap is no longer accepted with a half-applied link that disagrees on the wire.
- **Doc accuracy and coverage** — corrected the snapshot-stamp bandwidth figure (≈1.7 MB/hour, not 1.7 KB/hour), the parent promotion table (disabled parents keep the link), and `IsAttached` → `HasParent`; added the `NetworkParent` + `NetworkTransform` same-object limitation, local-pose stability and opt-in tests, and a 64-step depth test.

### 검증

- EditMode 459 / 통과 458 / 실패 0 / 건너뜀 1 (기준선 431 + 신규 28), `error CS` 0, `Unable to resolve reference` 0 — 값은 의존성 승격 **후** 재실행 실측이며 승격 전과 같다(테스트 수·케이스 결과 불변).
- 2프로세스 스모크 PASS 8 · FAIL 0. `validate-package.sh --tag v0.28.0` PASS — 핀·동봉 실물 바이트·문서 표기 3중 대조 포함, 승격 후 재실행.

## 0.27.3

Round 5 수렴 수정(패치).

- **수정**: `UNI-ARCH-014` — `LogThrottle` 테스트 훅(`ResetForTests`/`AgeForTests`)이 라운드 2 에 추가된 receiver-filter fault 창까지 리셋·에이징하도록 맞추고 계약 테스트를 추가.
- **문서 정합**: `UNI-ARCH-013` — 의존성 버전이 박힌 4곳을 핀과 동기화하고, 재발 방지로 `Package/tools/update-dlls.sh` 가 문서 버전을 자동 동기화하며 `validate-package.sh` 가 핀·실물·문서를 대조한다.
- **의존성 갱신**: DRPC 3.8.3 · Communication 2.9.4 · MessageProtocol 3.3.3 동봉.
- **검증**: EditMode 431 / 통과 430 / 실패 0 / 건너뜀 1, 어셈블리 로드 오류 0, 2프로세스 스모크 PASS 8 · FAIL 0.

## 0.27.2

Round 4 수렴 수정(패치).

- **수정**: `UNI-ARCH-010` — 동기 `ServerStop()` 이 `ServerStopAsync` 와 같은 게이트를 쓰도록 맞춰, 리슨 중이 아닐 때 동적 미러를 건드리지 않는다(공개 문서 계약과 일치).
- **의존성 갱신**: DRPC 3.8.2 · Communication 2.9.3 · MessageProtocol 3.3.2 동봉.
- **검증**: EditMode 430 / 통과 429 / 실패 0 / 건너뜀 1, 어셈블리 로드 오류 0, 2프로세스 스모크 PASS 8 · FAIL 0.

## 0.27.1

Round 3 수렴 수정(패치).

- **수정**: `UNI-ARCH-008`(동적 스윕이 같은 오브젝트의 두 번째 컴포넌트에서 `MissingReferenceException` 으로 중단되어 뒤쪽 동적 오브젝트가 남던 문제), `UNI-SEC-004`(관심 필터 입력 검증).
- **의존성 갱신**: DRPC 3.8.1 · Communication 2.9.2 · MessageProtocol 3.3.1 동봉, `System.Diagnostics.DiagnosticSource` 8.0.1 · `System.Runtime.CompilerServices.Unsafe` 6.0.0 유지.
- **검증**: EditMode 428 / 통과 427 / 실패 0 / 건너뜀 1, 어셈블리 로드 오류 0, 2프로세스 스모크 PASS 8 · FAIL 0.

## 0.27.0

**Round 2 — RPC interest filter and network profiler, both opt-in and off by default, plus the DRPC 3.8.0 / Communication 2.9.0 / MessageProtocol 3.3.0 dependency refresh.**

### Added

- **RPC interest filter (`RpcInterestFilter`, UNI-F01)** — opt-in (`InterestFilterOptions.Enabled`, default `false`) broadcast pruning by observer cell (`CellSize` 64, `MaxCellsPerObject` 9 → radius from 0 to 16, documented floor/even-1/max-33 rule) and spawn state, wired to DRPC 3.8.0's `RpcEndpointOptions.ReceiverFilter` hook. Options are read on every send, the verdict cache is allocated lazily (off = no allocation), and `IReceiverFilterAdapter` lets a project supply its own predicate.
- **Network profiler and overlay (`NetworkProfiling`, UNI-F09)** — opt-in (`NetworkProfilerOptions.Enabled`, default `false`) per-frame/channel/object/RPC/connection send breakdown with a fixed ring buffer (`SampleWindowFrames` 120), CSV export that stays time-ordered across ring wrap, and an opt-in `OnGUI` overlay whose KB/s uses the span between the oldest and newest samples.
- **Vendored dependency refresh** — `Package/Runtime/Dependencies` now carries DRPC 3.8.0, Communication 2.9.0 and MessageProtocol 3.3.0, plus `System.Diagnostics.DiagnosticSource` 8.0.1 and `System.Runtime.CompilerServices.Unsafe` 6.0.0 (hard dependencies of DRPC 3.8.0 instrumentation). `Package/tools/update-dlls.sh` pins all 14 files.

### Fixed

- Interest filter option comments and docs now describe the real contract (read on every send, not fixed at attach time); test and document counts corrected.
- Two previously untested contracts are now pinned by EditMode tests: no verdict-cache allocation while the filter is off, and CSV rows remain time-ordered after the ring wraps.

### Verification

- Unity 6000.0.83f1 batchmode EditMode: **426 total / 425 passed / 0 failed / 1 pre-existing skip**, no assembly load errors.
- Two-process smoke (`Builds/run2proc.sh`): **PASS 8 / FAIL 0**, `CLIENT_EXIT=0`, `SERVER_EXIT=0`.

## 0.26.0

**Round 1 audit — security, performance, structure hardening plus sibling-package refresh (wire formats unchanged; no client migration).**

### Fixed

- **Reconnect after an unapproved connect attempt (SEC-001)** — an unapproved connection no longer consumes the grace/retry window, so the client can retry and rejoin. Regression test plus a live `RECONNECT` pass in the two-process smoke.
- **Collection delta index validation (SEC-002)** — generated `Set`/`Insert`/`RemoveAt` readers now bounds-check the wire index before touching the target collection and throw `InvalidDataException` instead of corrupting state or throwing `ArgumentOutOfRangeException` from an attacker-controlled index.
- **`AttachConnection(null)` (SEC-003)** — throws `ArgumentNullException` immediately instead of an NRE later on a background thread.
- **Ownership TOCTOU in generated validation RPCs (ARCH-001)** — ownership is re-checked after `await Validate(...)`, so an ownership transfer during validation prevents the implementation from running.
- **Scene transition stuck after a failed send (ARCH-002)** — the pending scene is released only for the failed connection, and a failed join now still runs the approval tail instead of being stranded.
- **`IsClient` stayed true after a failed connect (ARCH-003)** — registration generation is invalidated on failure, so `IsClient` reports false; the published `NetworkClient` is kept for resume/diagnostics.
- **One faulty stage aborted the whole server frame (ARCH-004)** — the server update block is split into `SweepDestroyed`, `TickReplication` and `SessionSweep+TimeSync` stages, each with its own throttled guard that logs the failing stage name.

### Performance

- **Receive path no longer copies the payload (PERF-001)** — `ReadBytes(...).ToArray()` replaced by an offset/length slice; the receiver interval is allocation-free (measured with `GC.GetAllocatedBytesForCurrentThread`).
- **`NetworkTransform` reads received state from the frame slice (PERF-002)** — new `INetworkMoveSimulation.AdoptInput(uint, ReadOnlySpan<byte>)` with a default implementation, so third-party simulations keep working.
- **Collection deltas apply in place (PERF-003)** — length-preserving array deltas update the existing array; only `Insert`/`RemoveAt`/`Clear` promote to a `List`.

### Changed

- **Sibling packages refreshed** — vendored DLLs now match `MessageProtocol` 3.2.2, `Communication.*` 2.8.0 and `DRPC.*` 3.7.0 (assembly `ProductVersion` carries each release commit).
- **Documented thread contract (ARCH-005)** — `UniNetTypeRegistry` states its cross-thread usage; behaviour unchanged.

## 0.25.0

**Pre-auth system-wire hardening (generator 0.3.1; wire formats unchanged — no client update required).**

### Added

- **Per-connection cap for the handshake wires** — `NetworkServer.SystemWireRateLimitPerSecond` (default 32/s, `0` = unlimited). Wires 7 (version), 8 (RTT), 10 (resume), 12 (scene report) and 15 (leave) must bypass the connection-approval gate to survive it, so they previously had no per-connection bound at all. Excess messages are dropped quietly and counted in `SystemWireDrops` / `GetSystemWireDrops(connId)`.
- **Payload bounds checked before parsing** — `MaxRttReportPayloadBytes` (64) and `MaxSceneLoadedPayloadBytes` (512), alongside the existing `MaxVersionDeclarationPayloadBytes` (4096), plus a trailing-byte check so a well-formed prefix with garbage tail is refused instead of decoded loosely.
- **Quiet-drop counters** — `MalformedSystemWireDrops` and `UnapprovedSystemWireDrops`. Malformed/oversized handshake payloads and scene reports from unapproved senders are refused without a per-message log; the counters are the observable.
- **`UnapprovedSystemWireDrops` gate on wire 12** — a scene report from an unapproved connection is dropped on the dispatch thread instead of consuming a main-queue slot.

### Added

- **Secure-by-default server limits** — `UniNetEndpointOptions.MaxConnections` now defaults to **256** (`0` = unlimited, negative = reject all), and two new options default to **`ServerRpcRateLimitPerSecond` = 256** (`0` = unlimited) and **`MaxServerRpcPayloadBytes` = 65536** (`0` = unlimited, checked before parsing). A server started **without** options now composes these same defaults instead of calling `ListenAsync(port, null)` and running unbounded.
- **`OversizedServerRpcDrops` / `GetOversizedServerRpcDrops(connId)` and `MalformedServerRpcDrops`** — quiet-drop counters for game ServerRpcs whose payload exceeds the bound or cannot be decoded.
- **`UniNetEnvironment.LogWarning`** — engine-agnostic warning sink (Core default no-op, wired to `Debug.LogWarning` in the Unity layer). The server emits one warning at startup when a credential path (`ConnectionApprover`) runs without `ServerCertificate`.

- **`UniNetEnvironment.MainPumpActionBudget` / `DefaultMainPumpActionBudget`** — per-call cap on the normal main-queue drain (default 2048, `0` = unlimited). Engine-less hosts must set `UniNetEnvironment.LogFault` to observe isolated subscriber faults: the Core default is a no-op, so a gate subscriber exception is only observable through that hook (the Unity layer wires it to `Debug.LogException`).

### Changed

- **Game ServerRpc defaults are now finite** — servers previously started with no per-connection ServerRpc limit and no payload ceiling. Raise the values (or set `0`) if a game legitimately sends larger arguments or higher bursts; the generated dispatch now refuses oversized payloads before parsing and counts them.
- **No per-packet stack trace for malformed game ServerRpcs** — the receive catch reports `MalformedServerRpcDrops` instead of `Debug.LogException` per packet (the system-wire precedent). User-code faults raised on the main thread still log normally.
- **Lifecycle events isolate subscribers (D02)** — `AllClientsSceneLoaded` now follows the same contract as `ClientConnected`/`ClientDisconnected`: one throwing subscriber no longer prevents the rest from running, and the fault is reported through `LogFault` instead of propagating. Because the gate is evaluated from a `finally`, a subscriber fault can no longer mask the exception that triggered it.
- **`PumpMain` drains a finite number of actions per call (D03)** — `UniNetEnvironment.MainPumpActionBudget` (default 2048, `0` = unlimited) caps the normal queue per call and carries the remainder to the next frame in FIFO order, so a callback that re-queues work cannot stretch a single frame without bound. A nested `PumpMain` call from inside a pumped action returns immediately. The reserved cleanup FIFO stays unbudgeted and always drains, so disconnect/ownership cleanup is never deferred or lost.
- **No per-packet stack traces on the handshake path** — a malformed wire 7/8/12 payload used to write `Debug.LogException` (a full stack trace) per packet, letting an unauthenticated peer flood the console with no approval and no rate limit. The handlers now drop quietly and count. Two deliberate logs remain: a protocol-version mismatch (a real contract violation, one per declaration) and a kicked sender re-declaring.
- **Main-queue overflow logging is throttled** — first drop plus one per 5 seconds (`DroppedMainActions` stays exact), so a flood that saturates the queue can no longer emit tens of thousands of lines per frame.
- **Rejection-log throttles are split per purpose and bounded** — ownership/gate rejections and rate-limit drops keep separate sender sets (one kind of attack can no longer silence the other), each set is capped at 8192 senders, and the window uses a monotonic clock instead of `DateTime.UtcNow`.
- **connId lookups are O(1)** — `OnClientRttReported`, `CaptureSceneLoadGeneration`, `OnClientVersionDeclared` and `FindConnection` use a connection index instead of allocating a registry snapshot (registry lock + array copy) per packet.

## 0.24.0

**Sender context + additive scenes (generator 0.3.0; wire 11 format changed — update both ends together, the version handshake rejects mixed versions).**

### Added

- **Verified sender context — `RpcSender` (ADR-0056)** — append a trailing `RpcSender` parameter to `{Name}_Implementation`/`{Name}_Validate` on a ServerRpc and the generated dispatch injects the transport-assigned caller: `ConnId` (unforgeable — never serialized, never a client-supplied argument), `IsLocal` (server/host direct call), `PlayerNetId` (the connection's declared player object). The RPC declaration and every call site stay unchanged. ServerRpc-only: UNINET018 rejects it on Client/Multicast implementations, UNINET017 rejects it on the RPC declaration. Wire format unchanged — existing RPCs regenerate identically.
- **Additive scene synchronization (ADR-0057)** — `server.LoadSceneAdditive(name)` / `server.UnloadScene(name)` extend scene management beyond Replace: the active set is base + additive scenes, one transition at a time (a second start throws until `AllClientsSceneLoaded`), joiners replay the whole active set in order with per-scene modes, and unload destroys that scene's registered objects BEFORE the unload command on the same reliable stream. Clients report unload readiness automatically (sceneUnloaded hook). Wire 11 now carries `[mode][sceneName]` — clients ≤0.23 are rejected by the version handshake, so update both ends together.

## 0.23.0

**Stabilization release — FR-01..07 plus audit hardening (generator 0.2.19; wire formats unchanged, default handshake version bumps as usual).**

### Added

- **Game-RPC send gate (FR-01)** — broadcast `[ClientRpc]`, the `To`/`ToOwner` companions, and `[MulticastRpc]` network sends now go only to connections that are approved and not scene-held (`ServerConnection.CanReceiveGameData`: `!Disconnected && VersionApproved && !AwaitingSceneReady`). Calls before approval or during a scene transition are dropped immediately — no queue, no replay. The system handshake (Welcome etc.), multicast local execution, and approved connections that never changed scenes are unaffected.
- **Periodic in-motion baseline (FR-02)** — an `Unreliable`-delivery sub-object that keeps producing deltas now re-sends its full state on the reliable batch every 1.0 s (`UnreliableBaselineIntervalSeconds`), so a lost delta converges to the latest authoritative state within one interval even while other fields keep changing (collections re-baseline wholesale — a tag-1 full, never an op replay). Idle subs are still healed once by the existing 0.25 s quiescence resend; batching/budget contracts unchanged.
- **AOI re-entry refresh (FR-04)** — re-entering a dynamic object's relevance no longer silently ignores the re-sent spawn baseline when the client still holds the instance: transform + per-slot full state are refreshed in place (no re-instantiation, SubId slots and typeKeys verification kept, RepNotify raised like the first spawn). Host duplicates keep the server originals untouched.
- **State-only ack reconciliation (FR-05)** — `INetworkMoveSimulation.ReconcileState(…)`: when an ack's predicted position already matches, the state snapshot recorded for that sequence is byte-compared against the server echo and, on divergence only, restored and re-simulated with `Rollback`'s exact replay semantics. An agreeing ack costs one comparison (no replay). Default interface method — custom `INetworkMoveSimulation` implementations keep the legacy discard-only behavior. Wire fields, death gate, ownership epoch, teleport re-anchor unchanged. Note: the comparison is exact on `WriteState` bytes, so a lossy (quantized) state codec can encode distinct states identically — sub-wire-precision divergence is skipped (the same limit the rollback restore has).
- **Finite semantic-preserving backlog + explicit overflow (FR-06)** — deferred replication entries coalesce per `(NetId, SubId)` into the LATEST full state (senders may never interleave a stale-index op delta past a queued full — index continuity for collections is preserved end to end); the deferred queue is capped at `MaxDeferredDeltas` (1024) with overflow force-sent (`DeferredForcedSendCount`, counted on actual deliveries). The main-thread queue is capped (`UniNetEnvironment.MainQueueCapacity`, 65536); overflow drops are explicit (`LogFault` + `DroppedMainActions`). Client-side apply drops are observable via `UniNetEnvironment.DroppedReplicateEntries`. New counters: `DeferredCoalescedCount`, `DeferredForcedSendCount`, `DroppedMainActions`, `DroppedReplicateEntries`.
- **Headless generator regression host + CI gate (FR-07)** — `Tests/UniNet.CodeGenerator.Tests` runs the real generator (source-built or the packaged analyzer DLL) through `RunGeneratorsAndUpdateCompilation` and executes the generated send/codec paths on the real Core runtime; wired as a required `validate` job step in CI alongside the generator build.

### Fixed

- **Generator source build restored** — a merge remnant in `UniNetCodeGenerator.cs` (CS1010/CS1002) made the generator source uncompilable; the shipped analyzer DLL was a stale artifact. The source pipeline is whole again and the packaged DLL is rebuilt from it (0.2.18).
- **RPC collection codec (FR-03)** — receiving a `List<T>` RPC argument pre-allocated capacity instead of adding elements (empty list + every following argument corrupted); arrays/collections longer than 65,535 elements now throw `ArgumentException` before serialization instead of wrapping the UInt16 count; a fully-decoded but misaligned payload (trailing bytes) never reaches the game implementation. Wire format unchanged for existing payloads.
- **Parser crash on unsupported RPC args** — an unsupported parameter (e.g. `List<List<int>>`) reported UNINET002 but kept emitting, crashing the generator (CS8785) and swallowing the diagnostic; it now reports and skips only that RPC (matching the Replicated-field path).
- **Malformed array receive hardening (generator 0.2.19)** — the generated array receiver no longer pre-allocates from the wire's `UInt16` count alone: a forged 12-byte header with count 65,535 used to allocate ~263 KB before failing. The count is rejected before allocation if it exceeds the remaining payload bytes (every supported element consumes at least one byte). Malformed lengths are never clamped into empty or shorter arrays: terminal-array and truncated-byte-array regressions assert that the implementation is not invoked. Wire format, null/empty/max-size receive unchanged. The headless regression host now dispatches a header-only forged 65,535-count frame (implementation not invoked, no count-sized allocation) plus array/null/empty/65,535 round-trips through the real generated handler.
- **RPC identifier hygiene (F13)** — legal payload names such as `netId`, `r`, `w`, `server`, `__n`, and `__i`, plus escaped keywords, no longer collide with generated protocol fields or locals. Private wire helpers use ordinal aliases; public payload names and working named-argument calls are preserved. A `To` recipient parameter gains `__` prefixes only if its usual `connId` name conflicts with a payload name. Method IDs and wire bytes are unchanged. Real compile, dispatch, targeting, and named-argument regressions cover all three RPC kinds.
- **verify-install.sh exit handling** — `set -e` aborted the script on Unity's non-zero exit before the FAIL summary, the compiler-error scan, and the detailed-log path could run; the capture is now guarded (`|| EXIT=$?`). A hermetic regression (`Tests/PackageTools/run-tests.sh`) executes the real script's judgment block against a fake Unity — exit 23 → FAIL + log path + exit 1, exit 0 → PASS, exit 0 + `error CS` → FAIL, missing package trace → FAIL — and is wired into the CI `validate` job. No real Unity, clone, or network involved.
- **Arena PlayMode jump wait** — the 1000-frame guard fired before the physically accurate 3 s simulation cap under batch-mode headless FPS (a pre-existing harness budget bug); raised to the file-wide 6000 convention.
- **Deferred merge cap bypass + partial-success wipe (F11)** — when a deferred-entry merge was impossible (a faulted serializer view or an all-empty full rewrite), the fallback kept BOTH same-key entries, appending one per tick and growing the deferred queue past `MaxDeferredDeltas` without bound; and a merge whose owner view faulted while the others view succeeded was treated as success, discarding the fresh owner delta and stranding that receive group on a stale payload. Now: a fault on EITHER view voids the merge atomically, and the merge-impossible fallback force-drains the OLDER entry (by Seq) on the reliable batch past the budget (existing force-send precedent) while retaining the newer one on the same reliable lane — the queue holds exactly one entry per key, the per-key wire stream stays seq-monotonic, and every receive group converges after recovery without a new value change.
- **Saturated-main-queue detach cleanup loss (F12)** — when the main queue was at capacity, `DetachConnection` removed the connection but dropped its cleanup lambda, permanently skipping ownership reassignment (dead owners), the player-object mapping, and the `ClientDisconnected` event. New: `UniNetEnvironment.TryQueueOnMain` (explicit accept/reject) carries general work; a rejected one-shot detach cleanup falls back to a reserved FIFO retained for `PumpMain` after normal work (no inline callbacks, no retry loop, no blocking); `AttachConnection` refuses admission both at normal capacity and while reserved cleanup remains, even if normal work has made room (returns 0, rolls the registration back, disconnects the hub), bounding the reserve by the already-admitted cohort rather than historical connection churn. A throwing action still aborts the current pump call; no throughput/reentrancy contract change is included. Approval-release enqueues rejected by a saturated queue revert to unapproved (the declare-timeout sweep owns them) and approval dispatch/verdict rejections are fault-logged. New observability: `ReservedCleanupCount` / `ReservedCleanupDrainedCount` (enqueue/dequeue totals); `PendingMainActions` includes both queues.
- **Same-key backlog ordering on priority changes (F15)** — a runtime priority increase could send a fresh reliable delta before its older queued delta, permanently reverting the receiver. Queued keys now share the group's maximum effective priority and use Seq ordering; the reusable scratch dictionary is limited to queued keys and fresh candidates need no extra pass when the queue is empty. `CoreInvariantRegressionTests` passed 15/15 in isolated Unity EditMode, including actual generated FastArray replay, >64 recipients, send-fault pool ownership, queue-backpressure churn, and priority increase/decrease controls. This does not promise replay after channel failures.
- **Role-aware client dynamic-mirror lifecycle (F06)** — `ClientAsync` (and `ReconnectAsync` through it) now purges the previous client generation's dynamic mirrors immediately BEFORE swapping in the new client registry: a leftover mirror kept its cached dynamic netId, was skipped by the fresh generation's scene registration, and a catch-up spawn of a recycled id instantiated a second live instance beside the stale ghost. `ClientStop` is now client-role-aware too — in host mode the live server's authoritative dynamic originals and their registry entries survive (the still-listening server owns them until `ServerStop`); previously the indiscriminate sweep destroyed them. Authoritative-original detection compares LIVE SERVER ENTRY component/GameObject identity, never netId alone (a recycled id may name a different component). Multi-component objects are destroyed exactly once, and no destroy callback unregisters by netId, so a play-mode deferred destroy surviving a generation swap cannot wipe the new registry. `ServerStop`/`ServerStopAsync` still remove server dynamics.
- **Targeted editor persistence (F07)** — the spawnable postprocessor's prefab stamping and table baking no longer call the global `AssetDatabase.SaveAssets` (which flushed unrelated dirty user assets to disk). Persistence stays deferred off the import callback but now saves ONLY the exact prefab/table assets this operation changed, via Unity 6's targeted `AssetDatabase.SaveAssetIfDirty`, coalesced into one delay call. The in-memory table remains synchronously usable; destroyed/deleted targets are skipped safely with no global fallback.
- **Driver scene-subscription symmetry (F08)** — the hidden `UniNetDriver`'s `SceneManager.sceneLoaded` subscription is now paired with the driver's actual lifetime (`OnDestroy` unsubscribes and clears the stale instance reference): every destroy/recreate cycle used to accumulate a duplicate delegate (double registration runs and double scene-ready reports). `Ensure` stays idempotent.

- **Automatic dynamic ownership admission (F17)** — round-robin owner selection now excludes disconnected, unapproved and scene-held connections, using the existing `CanReceiveGameData` predicate; approved clients with no scene-transition history still qualify. No eligible receiver leaves owner 0 for normal reassignment. Trusted explicit `ownerConnId` assignments are unchanged.
- **Consumer event example (F16)** — the `ServerChanged` subscription example now accepts its actual `NetworkServer` argument (`runtime => …`) instead of failing CS1593. No event API change.

## 0.22.0

**Generator type support expansion (GEN-002/GEN-004, generator 0.2.17 — no runtime change).**

### Added

- Nested NetworkBehaviour support: the generated partial now wraps in the ContainingType chain (`partial class Outer { partial class Inner { ... } }`), enabling RPC/replication on nested classes.
- Generic NetworkBehaviour definitions emit error UNINET016 (Unity cannot attach generic MonoBehaviour components).
- RPC parameters accept Vector2/3/4, Quaternion (uncompressed float decomposition), and 1-D `T[]`/`List<T>` (null flag + UInt16 length prefix + sequential elements).

## 0.21.0

**Persistent rotation/scale sync on NetworkTransform, opt-in (TRS-001, ADR-0054 — generator unchanged; new [Replicated] fields ride the existing generic codec).** NetworkTransform only ever replicated position — rotation was spawn-time-only (frozen after join) and scale was not on the wire at all.

### Added

- `SyncRotation` (default off): `[Replicated(Notify)]` quaternion components sampled by the server, Slerp-interpolated on remotes (same adaptive delay and arrival pacing as position), with angular-displacement snap (turn-rate EMA gated — warmup-safe). Owner and remote apply; the server ignores (rotation is server-driven, not predicted).
- `SyncScale` (default off): replicated localScale applied immediately on receipt (discrete — un-interpolated).
- `SetNetworkRotation(Quaternion)` — server-only rotation teleport, independent of `SetNetworkPosition` (position untouched).
- Late joiners get the current pose in the full-state spawn/catch-up automatically. Awake seeds all replicated fields from the spawn pose unconditionally ((0,0,0,0) quaternions impossible; zero bandwidth with flags off).
- Tests T1-T9 (EditMode): Slerp follow, angular snap, immediate scale, spawn-pose seeding, opt-out invariance, owner-apply/server-ignore, late-join convergence, SetNetworkRotation contract (incl. position-untouched), server scale sampling.

## 0.20.0

**Server-time synchronization contract documented + measurement tests (TIM-001 — zero logic change).** The time-sync behavior (offset EMA, monotonic clamp, no half-RTT compensation) was undocumented; the audit could not tell a real defect from a bounded nuisance.

### Added

- `UniNetTime` XML now states the contract: forward progress is always 1 (the offset is frozen between syncs); an offset decrease stalls progress for at most 0.25·|Δoffset| (one EMA step, bounded); client `Now` carries a constant bias of at most the s2c one-way delay (no RTT/2 compensation — UE-style push, deliberate); monotonic via the `_lastNow` clamp; not thread-safe (QueueOnMain precondition). Execution code is byte-identical.
- Tests T1-T5 (deterministic fake clocks): decrease monotonicity + stall bound, repeated-decrease Σ bound, EMA convergence, server-ignore, and a hit-bias measurement (`bias=50ms -> rewind error 50ms`) that gates any future half-RTT compensation work.

## 0.19.0

**Symmetric stop/fail/restart lifecycle cleanup (LIF-001, ADR-0052 — no wire/protocol change).** Three coupled lifecycle defects: `ServerStopAsync` skipped the dynamic-spawn sweep that the synchronous `ServerStop` performed (ghost netIds aliasing onto the next session after a restart); a failed `ServerAsync` listen left a zombie server attached to the scene (no rollback); and `NetworkBehaviour`'s registration flags had no reset path, so after a stop/restart cycle scene objects were silently never re-registered to the new server instance.

### Changed

- `ServerStopAsync` now sweeps dynamically spawned objects exactly like the synchronous stop (main-thread contract unchanged).
- `ServerAsync` wraps the listen in try/catch — a failure (e.g. port already in use) detaches the environment (`SetServer(null)`) before rethrowing, leaving a clean slate for a retry on another port.
- Registration tracking replaced with generation stamps: `NetworkServer.Generation` / `NetworkClient.Generation` (public static counters) and per-behaviour `_registeredServerGen/_registeredClientGen`. Registration skips and `IsServer`/`IsClient` compare against the current instance's generation — every new server/client instance re-registers all scene objects automatically, and same-generation re-calls stay idempotent. User-visible improvement: scene objects now re-register automatically after a stop/restart cycle (previously silently dropped). Generation values never leave the process (wire/protocol unchanged).
- Tests: PlayMode `ServerRestartSweepPlayTests` — async-stop sweep, same-port restart with non-aliasing netIds, scene re-registration after restart, listen-failure rollback, host restart loopback. RED evidence: disabling the sweep fails T1/T2.

## 0.18.0

**Enum RPC parameters and replicated fields (GEN-003 — no wire change; generator 0.2.16).** `[ServerRpc]`/`[ClientRpc]`/`[MulticastRpc]` parameters and `[Replicated]` fields rejected enums with UNINET002 — users had to wrap every enum in a [Message].

### Added

- Enums are now accepted everywhere primitives are: the generator resolves an enum to its declared underlying integer (byte..ulong) and emits the same codec with an explicit cast — the wire bytes are identical to the backing primitive (wire-compatible). Covers RPC parameters, replicated fields (delta/full/array element paths), and collection element types. Nullable enums are not supported.
- Out-of-range values pass through unvalidated by design (UE/Photon parity) — server-authoritative range checks belong in the user's `[ServerRpc(Validate = true)]` hook.
- UNINET002's message now states that enums are supported through their underlying integer.
- Tests: EditMode `EnumRpcWireTests` — int/byte/ulong-backed roundtrips, byte-for-byte payload equality with the raw primitive, out-of-range pass-through, replicated enum scalar + enum array sync. Fixtures live in `Tests/Fixtures` (see the note in Gen003EnumFixtures.cs about why NetworkBehaviour fixtures must not live in test assemblies).

## 0.17.0

**Dispatch registration-collision guard (GEN-001 — no wire/generator change).** The dispatch table silently overwrote an existing handler on any re-registration (a lone `Debug.WriteLine` was the only trace) — a cross-assembly FNV-1a method-ID clash would hijack the dispatch invisibly.

### Changed

- User-range method IDs (>= 64): re-registration is idempotent when the handler is the SAME method (delegate method identity, not instance identity — method-group arguments produce fresh delegates per registration pass); a DIFFERENT handler on a taken ID (cross-assembly clash, which compile-time UNINET007 cannot see) is rejected first-wins and surfaced through `LogFault` with both method names. Same handler with a different delivery mode is also a conflict (strict).
- Reserved wire IDs (< 64, wires 13/14) keep the silent overwrite — every assembly registers its own internal handler under the same ID by design ("idempotent across assemblies").
- Tests: EditMode `UniNetDispatchRegistrationTests` — idempotent re-registration, cross-handler rejection (first-wins pinned), reserved-range overwrite, delivery-mode mismatch.

## 0.16.0

**Receive-path payload guards (RPC-002 — no wire/protocol change; generator 0.2.15).** The generated OwnerUpdate receiver (wire 2) had no try/catch — unlike its seven sibling system handlers — and the single-Replicate receiver parsed before its queue registration unguarded: a truncated or forged payload threw out of the handler into DRPC dispatch.

### Fixed

- The generated `__OwnerUpdate_Requested` and `__Replicate_{Name}_Requested` handlers now wrap parsing in an outer try/catch (mirroring the batch wire-13 pattern): a malformed payload dies at the handler boundary — no exception escapes into DRPC dispatch, no queue entry is registered, and the next well-formed message applies normally (per-message isolation).
- The drop is observable without relying on log settings: `NetworkClient.FaultedPayloadCount` (public, Interlocked) increments on every guarded payload drop, plus `LogFault` fires. Intentionally NOT logged-and-hidden.
- Tests: EditMode `OwnerUpdateWireTests` — truncation at every parse boundary (counter + ownership invariance), malformed→valid isolation, empty-delta and forged length-prefix cases, batch-path regression pin.

## 0.15.0

**Targeted ClientRpc companions (RPC-001, ADR-0051 — no wire/protocol change; generator 0.2.14).** `[ClientRpc]` methods were broadcast-only: there was no generated API to send a server-authoritative RPC to the object's owner or to one specific connection.

### Added

- The generator now emits two companions for every `[ClientRpc]`: `{Name}To(long connId, args)` (single-connection send — FishNet TargetRpc parity) and `{Name}ToOwner(args)` (owner-only send — UE owner ClientRpc parity). Accessibility mirrors the declaration; methodId/payload/delivery are identical to the broadcast (wire unchanged — receiver side untouched; filtering happens in the server send loop only).
- The existing `{Name}(args)` broadcast is byte-identical. `To` with an unknown/disconnected connId: no exception, no send. `ToOwner` with owner==0: one warning line, no send. Called on a client: silently ignored (server-authoritative, same as the broadcast).
- Companions are emitted as regular methods (not partials) — no user declaration pairs with them; a name collision with existing game code surfaces as CS0111 at compile time.
- Tests: EditMode `TargetedRpcTests` (broadcast invariance, ToOwner single-receiver, To targeting + payload identity, owner==0 warning, dead connId, client guard) + PlayMode `TargetedRpcPlayTests` (real-loopback 2-connection non-owner non-receipt).

## 0.14.0

**Opt-in server input expiry (MOV-003, ADR-0050 — no wire/generator change; additive constructor option only).** `MoveSimulation.TickServer` re-applied the last input indefinitely while the input queue is starved (hold-last): a connection stall or a grace-session owner kept the server simulating the final forward input forever.

### Added

- `MoveSimulation` constructor option `inputExpirySteps` (default 0 = disabled — existing behavior byte-identical). When input supply stops for that many server steps, `_input` is swapped to `default(TInput)` exactly once and applied until a new input is adopted (idempotent). The expiry timer resets on `OnTeleport`, `ResetOwnershipStream`, `DropPendingHistory`, and every `SetInput` refresh (a live listen-server host feed never expires).
- The hold-last default stays the documented contract; `decay-to-zero` was rejected (the meaning of `TInput` fields belongs to the game; step purity/determinism must not be mutated by the framework).
- Tests: EditMode `MoveSimulationTests` extensions — default contract pin (600 ticks hold-last), expiry cutoff, re-supply reset, 10,000-tick idempotence, boundary resets.

## 0.13.0

**Death-gate pending prediction cleanup (MOV-002, ADR-0049 — no wire/generator/public-surface change beyond one DIM).** The `NetworkTransform.SimulationEnabled` gate paused prediction but never cleared the unacknowledged history: a death -> remote respawn -> re-enable rendered the pre-death predicted position and the first ack replayed dead-era inputs (rollback artifact).

### Fixed

- New `INetworkMoveSimulation.DropPendingHistory()` (default-interface member; default = `OnTeleport()`, i.e. clear everything). The engine's `MoveSimulation` override clears the input queue + history ring only — authoritative `TState` and the latest input survive (cutscene pause keeps velocity; position converges via re-anchor/ack).
- `NetworkTransform` drops the pending history once on the gate-entry edge (edge-triggered — a game legitimately predicting inside the gate is not perpetually cleared). Death-window acks hard-snap onto the authoritative position; the revive edge re-anchors BEFORE that frame's first step (so even a frame that runs a prediction step starts from the respawn position), via the unchanged teleport re-anchor.
- Tests: EditMode `Mov002DeathGateTests` (unit contract, edge guard, revive re-anchor, dead-window ack hard-snap, pending==0 voice contrast) + PlayMode `DeathGatePlayTests` (host-loopback death->respawn->revive integration). RED evidence: dropping the call fails the regression at the defect point.

## 0.12.0

**Destroy-time owner-cache cleanup (OWN-003 — no wire/generator/public-API change).** `NetworkClient.Unregister` removed the object from the registry but left its entry in the client's owner cache, so `GetOwner` kept returning the last owner for a destroyed `netId` (violating the documented "0 = unassigned" contract) and the cache grew unboundedly across spawn/destroy cycles within a session.

### Fixed

- `Unregister` now clears the `netId`'s cached owner inside the same lock, so `GetOwner` returns 0 ("unassigned") after a network destroy and `IsOwner` cannot stay stale-true on destroyed objects. The return value contract ("was it registered?") is unchanged.
- `OwnershipChanged` deliberately does **not** fire for destroys — the event signals live reassignments only; a late OwnerUpdate for a destroyed id is silently adopted as a first baseline (consistent with existing ApplyOwner semantics).

## 0.11.0

**Ownership-transfer condition-field baselines (OWN-002, ADR-0048 — no wire/generator/public-API change).** Ownership transfers (`SetOwner`, `ResumeSession` reattach, orphan adoption) propagated only the OwnerUpdate — unchanged `[Replicated(OwnerOnly/InitialOnly)]` fields never reached the new owner (stuck at defaults), the previous owner kept viewing SkipOwner fields as defaults, and RepNotify never fired for the delivered values.

### Fixed

- Ownership-transfer paths now re-deliver the condition-field baselines to the new owner (owner view) and the previous owner (others view) via a state-only full-state send (no spawn re-sent; budget-deferred deltas for the transferred object are superseded first; relevancy gates apply; connections with an immediate catch-up skip the redundant baseline). RepNotify fires on the delivered baselines with the receiver’s prior value as prev.
- Test fixes: the deferred-budget queue lifecycle test is decoupled from ownership-reassignment baselines (ownership parked on the surviving peer); real-loopback re-adoption test made deterministic.

## 0.10.0

**Game connection approval (CON-002, ADR-0047 — additive only, no breaking change).** The server could only validate the protocol version — games had no way to admit or reject a connection from their own credential checks. Set `options.ConnectionApprover` on the server (an async `Task<bool>` callback receiving `UniNetApprovalRequest{ConnId, ProtocolVersion, Credential}`; runs on the main thread with zero game data flowing until the verdict) and `options.ConnectionCredential` on the client. `false`/throw closes the connection and the client observes `ClientDisconnected(UniNetDisconnectReason.ApprovalRejected)`.

### Changed

- **Wire 7 payload extended** to `[version string][credential string]` — clients always write both strings (legacy clients never sent the second; servers read it conditionally on remaining bytes, so legacy servers ignore it). Declarations over 4096 bytes are discarded before parsing (ADR-0041 precedent). Generator 0.2.13.
- **Callback-pending connections reuse the CON-001 hold** — no ownership, catch-up, replication, spawns, ClientConnected, or game ServerRpcs until the verdict. `ApprovalRequested` guarantees one callback per connection (redeclarations are idempotent; an already-approved connection is never re-validated).
- **`VersionDeclareTimeoutMs` is the total budget** for declaration + callback completion — the sweep kicks a hung validator with VersionMismatch (no indefinite hold). Raise it for slow auth backends.

### Added

- `UniNetDisconnectReason.ApprovalRejected = 6` (explicit value, no renumbering — legacy clients that receive the new value fall through their default kick handling).

## 0.9.0

**Voluntary-leave session cleanup (REC-002, ADR-0046 — additive only, no breaking change).** A voluntary `ClientStop` burns the resume token by contract, yet the server unconditionally kept a grace session for it — an un-resumable session lingered for the whole grace window and blocked fresh-client adoption of orphaned ownership. ClientStop now announces system wire 15 (`IntentionalLeave`, C→S, empty payload) right before the transport close; the server skips the grace save for that departure, tombstones the burned token (`UnknownToken` for the grace window — a stale resume attempt terminates immediately instead of arming a retry), and reassigns ownership at once, so a fresh client joining within the window adopts right away.

### Changed

- **`ClientStop` delivery contract** — the notice rides the reliable channel with a bounded flush window (send-task wait ≤ 250 ms plus a 150 ms drain window, the ADR-0027 `ServerStopAsync` precedent; loopback hands off well under a millisecond). A faulted or timed-out send degrades to the legacy grace behavior — no new failure mode. `ClientStop` remains synchronous with a worst-case block of ~400 ms.
- **Compatibility** — legacy clients that never send wire 15 keep the exact legacy grace behavior (flag stays false). The mixed-version case is gated by the default package-version handshake. Generator 0.2.12 (wire-15 registration + handler emitted alongside 7/8/10/12).

## 0.8.0

**Scene transition remainders (SCN-001/002/003, ADR-0045 — wire unchanged; bundled generator bumped to 0.2.11).** A joiner after a transition completed never received the current network scene (permanent — scene-object baselines were silently dropped on the unregistered client), catch-up full state raced the client's scene registration (dropped, never resent — permanent initial-value drift), and a stale same-name report could complete the gate early.

### Changed

- **Current-scene tracking (SCN-001)** — completing a transition records `_currentScene`; every joining connection now receives wire 11 for it (`PendingScene ?? CurrentScene`). Servers that never transitioned keep the exact legacy behavior (no wire 11, immediate catch-up).
- **Scene-ready catch-up hold (SCN-002)** — a connection that received wire 11 gets no game data (catch-up, replication tick, spawn/destroy broadcasts, ownership notices) until its ready report. The report is sent after client registration (`UniNetManager.OnSceneLoaded` registers, then reports), so full-state baselines always land on registered objects. Every valid report reruns ownership reassignment and full-state catch-up (owner before state), including for existing participants; only a held initial attach raises `ClientConnected`, and subscriber faults cannot skip gate evaluation; CON-001 approval + scene-ready compose as two ordered stages. Ownership KEEP is unaffected by the hold — a re-transition never steals an approved owner's objects (only orphan adoption waits for ready connections).
- **Stale-report guard (SCN-003)** — per-connection `SceneLoadSent` plus a per-connection scene-generation counter, reset/incremented at every `LoadScene` start and at each wire 11 send: only reports arriving after that connection's wire 11 for the current transition count. The generated wire-12 handler captures the connection's generation at dispatch receipt (`CaptureSceneLoadGeneration`) and only reports whose captured generation matches the current one are accepted — closing the main-queue gap where a stale report could land after a newer send. Reports arriving before the send (bogus or stale) are rejected; no broader freshness guarantee is claimed. Accepted limitation: an already-sent old same-scene report arriving after the new wire 11 is indistinguishable without transition tokens and can release the hold/complete the gate early. Token, wire 11/12, and public system-channel signature changes are out of scope (ADR-0045).
- Budget-deferred replication intersects stable enqueue-time connection-ID membership with current relevancy at send time, including >64 clients. New full baselines (catch-up, relevancy re-entry, or spawn) supersede only that object's stale queued deliveries to that recipient; peers retain their changes. Shared ID snapshots plus inline/pooled visibility bits replace per-candidate recipient HashSets.
- Pending post-approval attach work alone sends the scene instruction, avoiding duplicate loads when `LoadScene` races accepted approval. Pooled recipient overflow words are released on hook/channel aborts unless still owned by a retained queue entry. Deferred sends merge sorted stable IDs linearly; disconnect/irrelevance pruning releases empty entries even under ongoing budget pressure without dropping peers' changes.
- Destroy IDs for approved scene-held connections are retained and delivered once on valid ready, after client registration but before ownership/catch-up baselines, only if still absent on the server. Same-netId re-registration suppresses the stale destroy in favor of current catch-up; disconnect retires pending IDs. Ready recipients still receive destroys immediately, and unapproved clients receive none.
- A client that never reports (scene asset failure) stays held — kick/retry remains game responsibility (ADR-0035 contract).

### Migration

- Wire payloads are unchanged. The bundled generator is bumped to 0.2.11 — its wire-12 handler now captures the scene generation at dispatch receipt and calls the new three-argument `OnClientSceneLoaded` overload; no consumer action is required (the generator ships inside the package), and legacy two-argument generated code still compiles. New public APIs: `NetworkServer.CaptureSceneLoadGeneration(connId)` and `OnClientSceneLoaded(connId, scene, generation)` — only needed when reporting scenes manually. The behavior is a contract tightening transparent to game code (reports are automatic).

## 0.7.0

**Resume result reporting + auto-retry (breaking — REC-001, ADR-0044).** `ReconnectAsync` returning true only ever meant "the connection established" — the server's reattach outcome was discarded, rejections were complete silence, and the fast-reconnect race (reconnecting before the server noticed the old connection died) silently spawned a fresh player every time.

### Changed (breaking)

- **`NetworkServer.ResumeSession` returns `GraceResumeResult` instead of `bool`** — `Reattached`, `SessionNotFound` (detach race — retryable window included), `Expired`, `UnknownToken` (guessed/consumed token, invalid connection). Direct callers: `false` → the exact reason, `true` → `GraceResumeResult.Reattached`. Every failure still consumes nothing (SEC-001 intact).

### Added

- **Wire 14 — resume result to the requesting connection**: `{ok, reason, retryableRemainingMs}`. Consumed and swept-expired tokens are tombstoned (bounded by the grace window) so a double-consume loser learns `UnknownToken` and a swept session reports `Expired` — neither masquerades as a retryable `SessionNotFound`. Generator 0.2.10 (server hub send + client receiver registration).
- **Client observability**: `NetworkClient.LastResumeResult` + `NetworkClient.ResumeResultReceived` event (dispatch thread — marshal via `QueueOnMain`). Fresh connections without a token receive no wire 14.
- **Auto-retry**: while a `SessionNotFound` retry window is armed, `NetworkClient.TickResumeRetry` (driver Update cadence) re-sends the resume request every 0.5 s until the window closes or a terminal result arrives — the detach race converges to `Reattached` instead of a silently fresh player.
- `IUniNetSystemChannel.SendResumeResult` — default no-op (test channels unaffected); the generated server hub implements the wire send.

### Migration

- Update direct `ResumeSession` calls from `bool` to the enum. Game code observing reconnects should subscribe to `ResumeResultReceived` — `ReconnectAsync`'s return value is (and remains) only the connection attempt.
- No change for standard clients; both ends should update together (default version handshake rejects mixed 0.6.x/0.7.x).

## 0.6.0

**Connection approval lifecycle: game data is held until an accepted version declaration (CON-001, ADR-0043).** ADR-0028 rejected *mismatched* versions but a connection that never declared wire 7 at all was accepted unconditionally — it received ownership, catch-up, replication, and could invoke game ServerRpcs without ever proving a compatible protocol.

### Changed

- **Undeclared connections are held.** While version checking is active (non-empty `ProtocolVersion`, the default), a connection receives nothing but the Welcome until its wire-7 declaration is accepted: no ownership reassignment (neither as candidate nor receiver), no catch-up, no replication/spawn/destroy sends, no `LoadScene` broadcast, no scene-gate participation, no `ClientConnected` event, and no game ServerRpc execution. System wires (7/8/10/12) stay live so the handshake itself completes. A disconnect before approval raises no `ClientDisconnected` and saves no grace session (the game never saw the connection).
- **Accepting a declaration releases the held work in the legacy order** (pending scene join → reassignment → catch-up → `ClientConnected`), exactly once per connection under any queue ordering; a redeclaration is idempotent. A mismatch still kicks with `VersionMismatch`.
- **Generator 0.2.9** — the generated server hub's game-ServerRpc dispatch checks `NetworkServer.IsVersionApproved(sender)` before the rate limit and quietly drops unapproved calls (`NetworkServer.UnapprovedServerRpcDrops` is the only observable).
- **Empty `ProtocolVersion` keeps the exact legacy behavior** (immediate synchronous approval at attach).

### Added

- **`UniNetEndpointOptions.VersionDeclareTimeoutMs` / `NetworkServer.VersionDeclareTimeoutMs`** (server-only, default 10000, 0 = hold indefinitely without kicking) — undeclared connections are swept at the driver tick cadence and kicked with `VersionMismatch` (the existing kick path). Set from `UniNetManager.ServerAsync`.
- **`NetworkServer.IsVersionApproved(connId)` / `UnapprovedServerRpcDrops`** — approval query and the quiet-drop counter.

### Migration

- Real clients need nothing — generated client hubs have declared automatically since 0.2.3 (ADR-0028).
- Custom channels / test doubles that expect game data must model the declaration (`server.OnClientVersionDeclared(ch.UniNetConnId, server.ExpectedProtocolVersion)`), exactly what a real client does.
- No wire-format change; the generator bump only adds the dispatch gate.

## 0.5.0

**Movement ownership transfer: stream reset + epoch (breaking — MOV-001, ADR-0042).** An ownership transfer (SetOwner, reassignment adoption, session resume) used to leave the movement engine's sequence guard stuck on the previous owner's stream — the new owner's first inputs were rejected until they climbed past the old tenure's last sequence, and a stale in-flight packet from the previous owner re-poisoned a reset stream.

### Changed (breaking)

- **`INetworkMoveSimulation` gains `ResetOwnershipStream()`** — implementers of the interface (fully custom movement engines) must add it. It clears the server input queue, the owner-client history, and the sequence guards while PRESERVING the authoritative game state and the latest input — the deliberate contract difference from `OnTeleport`, which also resets state (a jump arc must not resume after a teleport; an ownership handoff keeps velocity/cooldowns so authority continues seamlessly). Users of `MoveSimulation<TInput,TState>` + `NetworkTransform` need no code change.
- **Movement input envelope layout gains an epoch prefix** — `UniNetBlobEnvelope.Data` for movement inputs is now `[uint epoch][int length][byte[] input]` (MessageProtocol standard codecs). The `RpcSubmitMove` signature, the envelope message type, and all system messages are unchanged, so no generator rebuild is needed; code that hand-builds/parses the movement envelope must add the prefix (+8 bytes per input). With the default `ProtocolVersion` the handshake compares the wire-format version (ADR-0028; described as the package version at the time) — update both ends together (0.4.x ↔ 0.5.0 mismatch rejects the client).

### Added

- **`NetworkClient.OwnershipChanged(netId, prev, next)`** — Core event raised only when an object's owner value actually changes (first assignment is a baseline and does not fire; repeated same-owner notices are silent). Raised on the DRPC dispatch thread: Unity subscribers must marshal via `UniNetEnvironment.QueueOnMain` and null-guard their local netId lookup (notices arrive for unregistered objects too).
- **Movement ownership epoch** — `NetworkTransform` now replicates a server-authoritative `[Replicated(OwnerOnly)] uint` movement epoch, bumped on every tenure→tenure owner change (direct transfer, or release) and paired with the stream reset; adoption from unowned (0 → conn) is a timing-independent baseline — no bump, no reset (a virgin initial stream, or a release whose bump already cut the boundary while the ownership gate blocks senders). The owner stamps the epoch onto every input; the server quietly drops epoch-mismatched inputs (`NetworkTransform.MoveEpochMismatches` counter is the observable) so a stale in-flight packet from a previous tenure cannot poison the new stream even when it passes the current-owner gate. The owner client rebinds its session (sequence restart, accumulator/history clear, authoritative re-anchor) on BOTH the ownership event and the epoch replication — the epoch delta (unreliable + quiescence resend, ADR-0039) is the self-healing backstop for a missed event. Predicted state converges on the first ack rollback. Host (authority) instances skip the client-side reset (double-reset guard).

### Migration

- Direct `INetworkMoveSimulation` implementers: add `ResetOwnershipStream()` (clear queues/history/sequence guards, keep state; see `MoveSimulation<TInput,TState>` for reference).
- Custom code touching the movement envelope layout: write `[epoch][length][bytes]` and verify the epoch server-side before adoption.
- Everyone else: no action; both ends of the connection must be 0.5.0 (default version handshake).

## 0.4.1

**Late-joiners learn existing ownership (OWN-001 — no wire change).** Late-join catch-up and scene-object relevancy re-entry omitted ownership notices (dynamic re-entry already sent them, but after spawn and only for nonzero owners) — a late-joining client's owner cache stayed 0 (0 = unassigned), so `IsOwner` and owner-only behavior were wrong until some later ownership change happened to broadcast.

### Fixed

- **Ownership baseline on every entry path.** Late-join catch-up and relevancy re-entry (scene and dynamic) now send `OwnerUpdate(netId, owner)` for each object **before** its full state/spawn baseline, reusing the existing wire 2. Owner 0 is an explicit baseline too — it overwrites stale client metadata. Relevancy filtering is unchanged: irrelevant objects are excluded from the baseline (no broadcast to all connections).
- **Safe receiver ordering.** The generated `OwnerUpdate` receiver updates the `NetworkClient` owner cache synchronously on the dispatch thread, while replication/spawn payloads apply on the main queue — a notice sent before the state is already visible when full state applies and `Notify` callbacks check `IsOwner`.
- **Dynamic visibility re-entry** previously sent the ownership notice only for a non-zero owner and after the spawn; it now rides the same baseline (owner first, spawn second), matching catch-up exactly. The initial dynamic spawn broadcast (`BroadcastSpawn`) follows the same order too (owner notice, 0 included, immediately before the spawn state).
- Note: with the **default** `ProtocolVersion` the package-version handshake compares versions (ADR-0028) — update both ends together (0.4.0 ↔ 0.4.1 mismatch rejects the client). Custom `ProtocolVersion` games are unaffected. No generator change is required for this release.

## 0.4.0

**Session tokens are cryptographically random (breaking — wire 1/10 change).** Predictable seed+1 tokens let a malicious client guess a neighbor's token and steal their grace-session ownership (SEC-001).

### Changed (breaking)

- **`IssueSessionToken` / `ServerConnection.SessionToken` / `NetworkClient.SessionToken` — `ulong` → `string`.** The token is now 32 bytes of `RandomNumberGenerator` entropy as an opaque Base64 string (44 chars, `NetworkServer.SessionTokenBytes`/`MaxSessionTokenChars`). Empty string = no session (inactive/fresh connection). Tokens are unique across live connections and pending grace sessions; issuance is thread-safe.
- **Wire 1 (Welcome) / wire 10 (ResumeRequest) carry the token as a string.** Breaking for the wire: with the **default** `ProtocolVersion` a package-version difference now rejects the client (a 0.3.x client against a 0.4.0 server — ADR-0028 handshake). If your game sets a **custom** `ProtocolVersion`, the handshake compares YOUR identifier — bump it on **both ends** in this release (the Arena demo does: `arena-1` → `arena-2-uninet-0.4`), otherwise pre-0.4.0 clients keep passing the handshake against an incompatible wire. Generator 0.2.8 required.

### Fixed (security)

- **SEC-001 — session-token forgery.** `ResumeSession` rejects wrong, guessed, expired, or unissued tokens AND invalid/dead new-connection IDs **without consuming the grace session** — a probing attacker can no longer burn a victim's grace window or take their ownership. Expired sessions are released by the sweep (which also reassigns orphans).
- The generated resume handler rejects wire-10 payloads over the format bound **before** parsing — int32 UTF8 length prefix + token = at most `NetworkServer.MaxResumeRequestPayloadBytes` (48 bytes) — and drops malformed input (truncated payload / forged length prefix; the reader throws before allocating the declared length) quietly, so a flooding client can neither force a large allocation nor spam the console. Rejections consume nothing: a later genuine request still resumes.
- Session tokens are never written to logs or exceptions; the editor debugger shows presence (`issued (44 ch)`), not the value.

### Migration

- If your code stored `SessionToken` as `ulong`, switch to `string` (empty = none). `ReconnectAsync`/`ClientAsync` token carry and the automatic resume request are unchanged from the game side.

## 0.3.0

**Unreleased development version — never published.** At the time of the 0.4.0 release preparation, public package tags stopped at 0.2.2; 0.3.0 existed only as the repository's development state between 0.2.2 and 0.4.0. Recorded here so the consumer changelog is continuous.

### Changed (breaking — development state)

- **State-based movement prediction (ADR-0038)** — `MoveSimulation<TInput,TState>` engine: game-defined input/state structs + pure step rule, fixed-step simulation (default 60 Hz), server input queue, owner history ring (128), rollback with server-state blob restoration. Replaced the stateless contract destructively: `NetworkTransform.MovementStep`/`MovementRule`/`SubmitMove`/`PredictOwner`/`SoftRate`/`FullReconciliation` removed. Jump/dash/teleport implemented in the Arena example.
- **Batched replication + per-object delivery reliability (ADR-0039, wire 13)** — per-connection, per-tick reliable and unreliable batches (≤2 messages/tick, 1000 B cap); `NetworkBehaviour.NetworkReplicationDelivery` (`ReliableOrdered` default / `Unreliable` = Sequenced); still-object reliable re-send after 0.25 s silence; dormancy-flush forces reliable.
- **Default replication rate 30 Hz (ADR-0040)** — `NetworkUpdateFrequencyHz` default 0 → 30 (step merging); 0 opts back into every-tick sending.
- Remote rendering improvements: teleport discontinuity snap (axis-wise buffer clear instead of interpolating through), adaptive interpolation delay (arrival-interval EMA), replication-only remote interpolation fix.

## 0.2.2

**Late-scene registration no longer deadlocks listen servers.**

### Fixed

- **Deferred scene-load registration (ADR-0025 revision)** — the v0.2.1 hook registered synchronously inside the `sceneLoaded` callback. When the load itself was initiated from inside an RPC dispatch (game-side `LoadScene` in a multicast implementation), registration re-entered the main pump's callstack and deadlocked listen-server clients (reproduced deterministically in the consumer's 3-instance verification). Registration now runs on the next main-pump drain — a clean driver `Update` callstack — via `UniNetEnvironment.QueueOnMain`.
- Consumers keeping the documented scene-ready gate see no behavioral change: late-scene registration completes on the frame after the load, well before any scene-targeted events under the gate.

# UniNet Changelog

Detailed internal history: `Document/changelog.md` in the repository root (Korean).

## 0.2.1

**Scene objects in scenes loaded after connecting now register automatically.**

### Fixed

- **Late-scene registration (ADR-0025)** — scene-object registration previously ran once at `ServerAsync`/`ClientAsync` time, so `NetworkBehaviour`s in scenes loaded **after** connecting (lobby → gameplay flow) stayed unregistered on both ends: `IsServer`/`IsClient` stayed false and their RPC sends were silent no-ops. A `sceneLoaded` hook (driver, process-lifetime) now re-runs registration on every scene load.
- Re-registration is **idempotent** — objects already registered under the current session are skipped (no duplicate slots, no snapshot re-init over live state). `RegisterAllToServer`/`RegisterAllToClient` now return the number of newly registered objects (internal API).
- New runtime log (fires only when a scene load registers something): `[UniNet] 씬 로드 네트 등록 — {scene}: 서버 +N, 클라 +M`.

### Notes

- The server must not send RPCs targeting a late scene's objects before clients finish loading it — keep your scene-ready gate (consumer-side ordering contract, documented in the manual).
- Unloaded scenes leave stale dictionary entries behind — harmless (scene ids are unique per scene asset, destroyed instances are swept by the server's per-frame destroy sweep).
- `SceneManager.CreateScene` (runtime empty-scene creation) does **not** fire `sceneLoaded` — the hook covers **loads** only. Use dynamic spawns for runtime-created scenes.

## 0.2.0

**Spawnable prefab spawning — a rework of dynamic spawns. Breaking.**

### Highlights

- **Mark prefabs as spawnable in the editor** — add a `NetworkSpawnable` marker to a prefab root and save once. The editor stamps a stable id (prefab GUID hash) and bakes a runtime lookup table (`Assets/Resources/UniNet/UniNetPrefabTable.asset`) — fully automatic, nothing to configure.
- **`NetworkInstantiate` now spawns prefabs, and only prefabs** — unmarked prefabs and runtime-created `new GameObject(...)` templates are rejected with a warning. The server decides what can exist on the network, at edit time.
- **Every client instantiates the same prefab** — the spawn message carries the prefab id; each client resolves it through its own baked table and instantiates **its own copy of that exact prefab** (renderer, model, and presets included — no more empty shells). Both ends must ship the same prefab assets.
- **Multiple prefabs per component type** — the old one-prefab-per-type catalog limit is gone. Two prefabs with the same `NetworkBehaviour` spawn side by side.

### Breaking changes & migration

- `UniNetManager.RegisterPrefab<T>(...)` **removed** — delete the calls; the baked table replaces the runtime catalog.
- Runtime template spawning (`new GameObject(...)` + `NetworkInstantiate(template)`) **removed** — mark a prefab instead (edit-time marking is the only path; a marker added at runtime has no stamped id and is rejected).
- Client-side sub auto-restore **removed** — a client prefab whose `NetworkBehaviour` composition differs from the server's is now **rejected** ("spawn slot mismatch" error) instead of silently re-assembled. Keep prefabs identical on both ends.
- Spawn message wire format changed (prefab id added) — update server and clients together.

### Added

- `NetworkInstantiate(original, position, rotation, configure)` overload.
- Ghost catch-up guard — destroyed registered instances no longer throw during late-join catch-up.

### Also included since v0.1.1 (unreleased as 0.1.2)

- **Stable scene-object netIds** — scene `NetworkBehaviour`s get their `netId` stamped into the scene asset at save time (hash of the object's `GlobalObjectId`). Both ends agree even when hierarchies differ at runtime (renames, sibling reorders, added/removed objects, `DontDestroyOnLoad`) or across different build versions. Save each scene once to stamp; unstamped objects keep the legacy hierarchy-path hash behavior.

## 0.1.2

- **씬 오브젝트 netId 안정화** — 씬 저장 시 `NetworkBehaviour`에 GameObject GlobalObjectId 해시를 직렬화 각인 (신규 에디터 어셈블리 `UniNet.Unity.Editor`). 이름 변경·형제 재배치·오브젝트 추가/삭제·DontDestroyOnLoad·빌드 버전 차이에서도 서버-클라 netId 일치. 미각인 오브젝트는 기존 계층 경로 해시로 동작 — 씬을 한 번 저장하면 각인된다 (ADR-0023)

## 0.1.1

- `NetworkInstantiate(original, ownerConnId)` — 명시적 소유자 동적 스폰 (접속 순간 그 접속 소유 토큰 발급). `RegisterDynamicObject(components, ownerConnId)` 선택 인자 동반
- `ReassignOwnership` — 살아 있는 소유자는 유지, 고아(소유자 0·단절)만 라운드로빈 재배정. 재접속·재시작 시 소유권 도용 방지
- `UniNetEnvironment.ServerChanged` — 서버 인스턴스 설정 순간(접속 수락 전, 메인 스레드) 이벤트. 폴링 경쟁 없는 라이프사이클 후크
- 스테일 동적 스폰 잔재 방지 — `IsDynamicSpawn` 마커, 씬 등록 스킵, `ClientStop`/`ServerStop` 시 `SweepDynamicSpawns()` (낡은 netId 재활용 충돌·이중 조인·오소유 읽기 방지)

## 0.1.0

- 초기 패키지 구성 — UniNet.Core / UniNet.Unity 어셈블리
- 기반 스택(DRPC 3.5.0 · MessageProtocol 3.2.0 · Communication 2.7.0 · LiteNetLib 2.1.4 · BouncyCastle 2.7.0) netstandard2.1 DLL 패키지 동봉 (ADR-0021)
- 소스 생성기 3종(DRPC · MessageProtocol · UniNet.CodeGenerator 0.2.1) RoslynAnalyzer 라벨 동봉
- P1~P4 기능: RPC(4종) · [Replicated] 변수 복제(델타) · 동적 스폰/파괴 · 고급 리플리케이션 정책 · NetworkTransform · P4 훅
