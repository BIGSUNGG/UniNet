# changelog — 변경 기록

의미 있는 모든 변경(기능 추가/수정/제거, 규약, 구조, 하네스)을 기록한다.
형식: 날짜 그룹 아래 `### Added / Changed / Removed / Fixed`. 최신 날짜가 위로 오게 관리한다.

## [2026-12-01]

### Fixed

- **UNI-PERF-014 — 기준선과 op 델타의 같은 틱 순서 충돌** — 한 틱에 같은 `Unreliable` 서브의 주기 전체 기준선(신뢰 배치)과 컬렉션 op 델타(Sequenced 델타)가 함께 만들어지면, flush 순서가 신뢰 → 비신뢰라 수신자가 tag-1 전체 치환을 먼저 적용하고 그 위에 tag-0 op 시퀀스(`Insert`/`RemoveAt`)를 재생해 **중복 원소·엉뚱한 원소 삭제**를 얻었다. 적용기에는 버전·중복 방어가 없고 서버 스냅샷은 compare 시점에 이미 전진하므로 다음 기준선까지 자동 복구가 없다 — v0.23.0 FR-02 의 "컬렉션은 op 델타 재생이 아닌 최신 전체(tag-1) 치환으로만 수렴" 계약 위반이다. 이제 기준선 후보가 생긴 틱에는 그 **서브**의 델타를 보내지 않는다(기준선 `WriteFull` 이 서브 전체를 담으므로 무손실, 스냅샷이 이미 전진해 다음 틱 compare 는 자연히 비어 있다). 기준선 자신의 직렬화가 실패하면(어느 한 뷰라도) 후보를 만들지 않고 델타를 종전대로 보내 이중 적용도 유실도 없다 — 이를 위해 `TryWriteFull` 이 "조건부 빈 뷰"와 "직렬화 장애"를 구분하는 `out bool faulted` 오버로드를 얻었다(내부 전용, 공개 API 불변). 억제된 델타의 `(Before, Advanced)` 스냅샷 쌍은 기준선 후보로 옮겨 PERF-013 되돌림 계약이 그대로 유지된다. flush 순서는 뒤집지 않는다. 문서: [[features/replication-batching-delivery]]. 검증: `ReplicationDeliveryBatchTests` 11종(신규 1종 — 기준선 틱에 `RemoveAt`+`Insert` 혼합, flush 순서 그대로 재생 시 클라이언트 컬렉션 `[1,7,8,3]`), 되돌림 프로브 1/1 실패(`Builds/tests-editmode-perf014-revertprobe.xml` — 배치 2개, `Expected: 3 But was: 4`), EditMode 532(531 passed·0 failed·1 skipped), `error CS` 0.
- **UNI-SEC-005 — 캐치업 기준선 비원자성** — `SendCatchup` 이 공유 `_baselineBatch` 를 쓰던 것을 호출 단위 `BatchBuffer` 로 바꿔, 중간 예외(파괴된 동적 오브젝트 transform provider·채널 송신·사용자 relevancy hook)로 중단된 수신자의 초안이 **다음 수신자의 플러시에 섞이지 않는다**(소유자 전용 필드 교차 노출 차단). `_visible`/`_everVisible` 는 해당 객체 기준선이 배치에 들어간 뒤에만 커밋하고 실패 시 롤백해, 받지 못한 객체가 재진입 기준선을 영구 억제하는 phantom 을 없앴다. 동적 transform 해석을 owner 통보 전으로 옮기고 실패 객체만 건너뛰며 나머지 catch-up 은 계속한다 — 관측 `NetworkServer.BaselineSkippedCount` + 객체당 `LogFault` 1건. `SendOwnershipBaseline`·`SendVisibilityState` 는 공유 배치를 try/finally 로 비우고, 가시성 재진입 기준선 실패 시 `Seen` 을 되돌려 재시도한다. `ClientConnected` 시점·캐치업 순서·와이어 불변. 문서: [[features/connection-lifecycle]]. 검증: `CatchupBaselineAtomicityTests` 2건, 되돌림 프로브 2/2 실패(`Builds/sec005-revertprobe.xml`).

- **UNI-SEC-006 — 소유권·가시성 기준선 배치 지역화** — `SendOwnershipBaseline`·`SendVisibilityState` 가 서버 전역 `_baselineBatch` 를 공유해, 사용자 serializer 가 `SetOwner` 를 호출하는 중첩 경로나 전송 예외에서 바깥 수신자의 초안 잔여가 다른 수신자에게 섞일 수 있었다. 두 메서드를 호출 단위 `BatchBuffer` 로 분리하고(SEC-005 캐치업과 동일 패턴) `_baselineBatch` 필드를 제거했다. 중첩 `SetOwner` 로 소유권 기준선이 먼저 flush/clear 되어도 수신자별 (NetId,SubId) 엔트리가 정확히 한 번씩만 들어간다. 와이어 불변. 문서: [[features/connection-lifecycle]]·[[features/replication-batching-delivery]]. 검증: `BaselineBufferIsolationTests` 2건(가시성 경로·소유권 경로), 되돌림 프로브 2/2 실패(`Builds/fix5-revert-sec.xml`).
- **UNI-PERF-011 — 사용자 훅 예외의 복제 틱 전파 차단** — 복제 틱의 객체 루프에서 `UpdateVisibility`(사용자 relevancy 훅 포함)·`IsNetworkDormant` 호출을 객체별 try/catch 로 격리했다. 예외 객체는 그 틱만 건너뛰고 나머지 객체의 델타·배치는 계속 전송되며, 예외 객체는 다음 틱에 재시도된다. 관측: `NetworkServer.VisibilitySkippedCount`(스킵 횟수) + 객체당 5초 스로틀 `LogFault` 1건. 이전에는 훅 하나의 예외가 `TickReplication` 전체를 중단시켜 같은 틱의 모든 수신자 복제가 유실될 수 있었다. 와이어·공개 동작 불변. 문서: [[features/replication-batching-delivery]]. 검증: `VisibilityFaultIsolationTests` 1건, 되돌림 프로브 1/1 실패(`Builds/fix5-revert-perf.xml`).
- **UNI-PERF-012 — 전달 패스 사용자 훅 예외의 틱 중단 차단** — 복제 틱의 2차(전달) 패스가 후보마다 `IUniNetReplicationPolicy.IsNetworkDormant`·`NetworkReplicationDelivery`·`IsRelevant`(사용자 relevancy·cull distance·스폰 transform)를 격리 없이 호출했다. 1차에서 예산 초과로 연기된 후보는 다음 틱 전달 패스로 되돌아오므로 결정론적으로 던지는 훅 1개면 매 틱 재현되고, 중단되면 1차 델타는 flush 되지 않은 채 스냅샷만 전진해 그 필드가 값이 다시 바뀔 때까지 수신자에서 발산했다(PERF-011 격리는 1차 객체 루프에만 적용된 비대칭). 사용자 콜백 호출만 후보 단위 try/catch 로 격리해 예외 후보 하나를 그 틱에서 버리고 나머지 후보·틱 꼬리 flush 는 완주시킨다. 관측: `NetworkServer.DeliverySkippedCount`(누적) + sub 당 5초 스로틀 `LogFault` 1건. 채널 송신 예외는 종전대로 틱을 중단시킨다(abort 시 pooled 소유권 반환 계약 유지). 델타는 필드별 절대값이라 버려진 후보는 다음 변경에서 수렴하고, 이미 큐에 들어간 항목은 상태를 보존한다. 와이어 불변. 문서: [[features/replication-batching-delivery]]·[[features/rpc-interest-filter]]. 검증: `DeliveryFaultIsolationTests` 1건, 되돌림 프로브 1/1 실패(`Builds/fix6-revert.xml`), EditMode 523(522 passed·1 skipped·failed 0).
- **UNI-PERF-013 — 사용자 훅 격리를 부류 전체로 닫기 + 스킵 델타 재시도 계약** — PERF-011(1차)·PERF-012(전달)가 남긴 개별 호출부(`policy?.NetworkUpdateFrequencyHz`/`NetworkReplicationDelivery`/`NetworkPriority`, `ForceSendHeld` 의 `IsRelevant`, 틱 `try` **밖**에서 도는 `RefreshGrid` 의 `GetSpawnTransform`)를 하나씩 봉합하지 않고 구조로 닫았다: 사용자 정책 접근을 **단일 안전 경로** `TryReadPolicy(netId, subId, instance, deliveryPass, out ReplicationPolicyView)` 로 통일해 1차 패스는 객체당 네 스케줄 멤버를 델타 생산 **이전**에 한 번에 읽고(스킵 시 스냅샷 미전진 → 다음 틱 같은 델타 재생성) 전달 패스는 후보당 전달 모드·휴면을 다시 읽으며, `RefreshGrid` 는 스폰 훅 예외 시 격자 버킷 대신 `_gridAlwaysRelevant` 로 fail-open, `ForceSendHeld` 는 수신자별 `IsRelevant` 만 격리한다(채널 송신 예외의 틱 중단 계약은 불변). 훅 6종이 어느 경로에서 던져도 틱은 완주하고 tail flush 도 실행되며 스킵은 `VisibilitySkippedCount`/`DeliverySkippedCount` + 5초 스로틀 `LogFault` 로 관측된다. **델타 유실 금지**: 후보는 compare 의 `(Before, Advanced)` 스냅샷 쌍을 들고 다니다가(생성 compare 는 새 배열 할당 — 참조 복원이 정확한 되돌림) 부분 전달 없이 스킵되고 스냅샷이 여전히 `Advanced` 이면 `Before` 로 되돌려 다음 틱에 같은 델타를 재생성한다(공개 API·와이어 불변). 문서: [[features/replication-batching-delivery]]·[[features/rpc-interest-filter]]. 검증: `ReplicationHookIsolationTests` 8건(훅 6종 파라미터화 — 틱 완주·같은 틱 타 객체 델타·스킵 카운터·다음 틱 재시도, 연기 후보 되돌림, 그리드 스폰 훅), 되돌림 프로브 **8/8 실패**(`Builds/perf13-revert.xml`), EditMode 531(530 passed/0 failed/1 skipped), `error CS` 0.

### Changed

- **UNI-PERF-007 — 복제 틱 후보 할당 제거** — `DeferredDelta` 를 `Stack<DeferredDelta>` 풀에서 재사용(해제 시 수신자 비트·참조 정리, tick 밖 제거는 `_tickActive` 로 반환 시점 구분). 변경 sub 1,000개 기준 틱당 **647,168 B → 462,848 B**(≈−28%, `GC.GetTotalMemory(false)` 증가 틱 중앙값). 와이어·전달 계약 불변.
- **UNI-PERF-008 — 프레임별 스냅샷 할당 제거** — `SnapshotObjects(List<(ulong, ServerObjectEntry)>)` 오버로드(추가 전용, 기존 반환형 유지), `UniNetDriver` 정적 리스트 재사용, 무인자 `TickReplication()` 의 `_tickSnapshot` 재사용. 객체 1,000개 기준 **16,384 B → 0 B/호출**. 문서: [[features/replication-batching-delivery]].

### Added

- **UNI-F02b — 관심 이탈 정책(기본 Keep)** — 관심 밖으로 나간 오브젝트의 클라이언트 인스턴스 처리 방식을 정하는 `InterestFilterOptions.ExitPolicy`(`InterestExitPolicy { Keep, Hide }`, 기본 `Keep`)를 추가했다. `Keep` 은 F02b 이전과 동일(숨김 신호 0·와이어 16 미사용·클라이언트는 마지막 상태 유지). `Hide` 는 이탈한 연결에만 와이어 16 `[netId][visible=false]` 를 ReliableOrdered 1회 보내고 재진입 시 `visible=true` → 기존 스폰 기준선 순서로 복구하며, 클라이언트는 `UniNetSpawn.ApplyVisibility` 로 `Renderer` 만 끈다(파괴/재스폰 없음). 소유 연결의 오브젝트는 숨기지 않고(소유권 예외) 숨겨진 연결로 소유권이 넘어오면 즉시 show, 연결 해제·파괴 시 `_hidden` 장부를 정리한다. 새 시스템 전송은 `IUniNetSystemChannel.SendVisibility` 기본 no-op + `SystemChannelDecorator`/`ProfiledSystemChannel` 전달·9바이트 계상. 문서: [[features/rpc-interest-filter]]·`README.md`·`skills/uninet/SKILL.md`·`Package/CHANGELOG.md` 0.31.0. 검증: `InterestExitPolicyTests` 4건(기본 Keep 불변·Hide 1회 후 미전송·재진입 show→기준선→델타 복구·소유권 예외).

## [2026-11-30]

### Added

- **UNI-F03 — 히트박스 포즈 리와인드(기본 OFF)** — 서버 권한 지연 보상 판정용으로 `NetworkRewindHistory = true` 개체의 **위치+회전** 이력을 옵트인 기록한다. 새 표면: `HitboxHistoryOptions`(`Enabled` 기본 false·`Depth` 기본 64·`SampleIntervalSeconds` 기본 1/60·`MaxObjects` 기본 64·`MaxRewindSeconds` 기본 0.25), `UniNetHitboxHistory.Options`, `UniNetManager.HitboxHistory`, `NetworkBehaviour.TryGetHistoricalPose(double serverTime, out Vector3 position, out Quaternion rotation)`. 판정 시점은 게임이 `클라 사격 시각 − RTT/2 − 보간 지연`으로 계산해 넘긴다. 반환 계약: 서버 아님·옵션 OFF·포즈 버퍼 없음·`MaxRewindSeconds` 초과·버퍼 창 이전이면 **false + 현재 자세**(판정 거부가 아니라 근사), 창 안이면 true(위치 lerp·회전 slerp, 미래는 최신 홀드). 기록은 `UniNetDriver` 틱에서 `MaxObjects` 예산 안에서만 일어나고, OFF면 `PoseHistory` 를 할당하지 않아 스폰/틱 비용이 0.29.0과 같다. 서버 로컬 샘플이라 **와이어 불변**. 메모리: 샘플 36B(정렬 약 40B), Depth 64 ≈ 2.5KiB/개체, MaxObjects 64 ≈ 160KiB. CPU: 64개체·60Hz ≈ 3,840 records/s(개체당 transform 읽기 1회+ring 쓰기 1회), OFF 0. 문서: [[features/hitbox-pose-rewind]]·`README.md`·`skills/uninet/SKILL.md`. 검증: `HitboxPoseRewindTests` 9건(보간·slerp·끝값 홀드·랩어라운드·기본값·과거 질의·상한/창 초과 fallback·OFF 미할당·MaxObjects 캡), 되돌림 프로브 1건(기록 줄 제거 → 1건 실패, `.crew/logs/f03-revertprobe.xml`), EditMode **501케이스 / 500통과 / 0실패 / 1건너뜀**(`.crew/logs/l3-editmode-final.xml`), 2프로세스 PASS 8 / FAIL 0.

- **UNI-F10 — 이동 입력 정지 압축(기본 OFF)** — 소유자가 같은 입력을 유지하면 매 고정 스텝 전송하지 않고, `MaxHoldTicks`(1..8, 기본 8 = 서버 입력 큐 용량) 경계에서 `holdCount` 1바이트를 덧붙인 하트비트로 압축한다. 새 표면: `MoveInputCompressionOptions`(`Enabled` 기본 false·`MaxHoldTicks`), `UniNetMoveInputCompression.Options`, `UniNetManager.MoveInputCompression`, `INetworkMoveSimulation.AdoptInput(uint, ReadOnlySpan<byte>, int holdCount)` 기본 구현(2-인자 위임 — 커스텀 엔진 무변경 컴파일). 소유자는 **매 스텝 시뮬레이션**하고 메시지만 생략하며, 입력 변경 시 즉시 전송·`MaxHoldTicks` 도달 시 하트비트·`ResetOwnerStream`/풀 재사용 시 게이트 리셋. 서버는 마지막 채택 이후 빈 큐로 hold-last 시뮬레이션한 스텝 수(`_holdSteps`)를 빼고 남은 시퀀스만 큐에 재구성하며, 서버가 더 앞서 있으면(`owed <= 0`) 즉시 채택하고 ack를 점프시킨다. 첫 count1 메시지는 레거시 포맷이지만 옵션이 켜져 있으면 추적을 시작해 첫 하트비트의 중복 재구성을 막는다. MOV-003(`inputExpirySteps > 0`)과는 함께 쓰지 않도록 서버가 레거시 경로로 폴백한다. 와이어는 **추가 전용**(하트비트만 `8+L` → `9+L`, 비압축 스트림은 0.29.0과 바이트 동일). 대역폭(60Hz, L=8): 960 B/s → 127.5 B/s ≈ 87% 절감(정지 유지 시). 결정성: 같은 입력 시퀀스는 압축/비압축이 같은 상태 바이트·위치를 낸다. 문서: [[features/move-input-compression]]·`README.md`·`skills/uninet/SKILL.md`. 검증: `MoveInputCompressionTests` 8건(경계 하트비트·변경 즉시·리셋·클램프·결정성·빠른 재구성·서버 앞섬 ack 점프·서버 OFF·malformed), 되돌림 프로브 1건(서버 재구성 제거 → 2건 실패, `.crew/logs/f10-revertprobe.xml`), EditMode **501케이스 / 500통과 / 0실패 / 1건너뜀**(`.crew/logs/l3-editmode-final.xml`), 2프로세스 PASS 8 / FAIL 0.

- **UNI-F07 — 오브젝트 풀링(생성기 0.3.4)** — 동적 스폰/디스폰이 프리팹 인스턴스를 재사용하는 옵션(기본 **OFF**). 풀 키는 프리팹(`NetworkSpawnable.PrefabId`), `NetworkObjectPool.CapacityPerPrefab`(기본 32)이 보관 상한이며 초과 반환은 파괴된다. 정리는 씬 전환(`UniNetDriver.OnSceneLoaded`)·`ClientStop`/`ClientAsync`·`ServerStop`/`ServerStopAsync`·도메인 리로드(`RuntimeInitializeOnLoadMethod(SubsystemRegistration)`). **재사용 상태 초기화 계약**을 문서+테스트로 고정했다: 정체성(netId·slot·세대 스탬프·리와인드 이력) → 0, 정책 값은 첫 스폰 시점 값으로 복원, 복제 필드는 생성기 방출 `__UniNetResetState`가 기본값으로, 컴포넌트 내부 캐시는 `OnNetworkPoolReset` — 소유권·관심 필터 가시성 집합은 파괴/등록 해제 경로가 이미 정리하므로 새 생애 기준선이 다시 세운다. 콜백 규약: `OnNetworkSpawn`/`OnNetworkDespawn`은 **동적 스폰 전용**이며 풀 사용 여부와 무관하게 횟수·시점이 같다(서버는 `BroadcastSpawn` 직전, 클라는 기준선 적용 후, 디스폰은 등록 해제 전). 리셋 없이는 `OwnerOnly`(비소유자)·`SkipOwner`(소유자) 필드가 기준선에 실리지 않아 이전 생애 값이 새 생애로 샌다. 문서: [[features/object-pooling]]·`README.md`·`skills/uninet/SKILL.md`. 검증: `ObjectPoolingTests` 8건(재사용 상태 누수·풀 상한·씬 전환 정리·호출 규약·기본 불변·서버 콜백 시점 + L Wave 2 리뷰로 추가된 호스트 이중 반환 가드·첫 스폰 정책 기준선), 되돌림 프로브 2건(리셋 사슬을 끊으면 2건 실패 — `Expected: 1 / But was: 0`, `.crew/logs/f07-revertprobe.xml`; 중복 반환 가드를 빼면 1건 실패 — `Expected: 1 / But was: 2`, `.crew/logs/uni-fix3-revertprobe.xml`), EditMode **484케이스 / 483통과 / 0실패 / 1건너뜀**(`.crew/logs/uni-fix3-editmode-final.xml`), 생성기 헤드리스 72/72, 2프로세스 PASS 8 / FAIL 0.

- **UNI-F06 — 오브젝트 참조 직렬화(생성기 0.3.3)** — `[Replicated]` 필드와 RPC 인자에 `NetworkBehaviour`(파생 컴포넌트 포함) 참조를 그대로 넣을 수 있다. 와이어에는 **정체성**만 싣는다 — `netId`(8B) + `SubId`(1B) = 참조당 **9바이트**, `null`은 `netId 0` 센티널 8바이트. 새 와이어 프레임·프로토콜 범프 없음(스폰·소유권·`NetworkParent`가 쓰는 표현의 재사용). 수신 측은 살아있는 표(`UniNetEnvironment.Client` → `.Server`)에서 해석하고, 미등록·디스폰·타입 불일치는 예외 대신 `null` + `UniNetReference.UnresolvedCount`(Unity null 오버로드라 표에 남은 파괴 인스턴스는 좀비가 아니라 `null` + 카운터). 참조 필드의 델타 마스크만 `ReferenceEquals`로 비교한다 — `UnityEngine.Object.Equals`는 파괴된 인스턴스와 `null`을 같다고 봐 "디스폰된 대상 지우기" 델타가 통째로 사라지기 때문이다. 자기 참조·순환 참조는 정체성이라 인코더에 재귀가 없고, 참조를 쓰지 않는 기존 메시지는 바이트 단위로 불변이다. 생성기 분기: `ArgKind.NetworkBehaviour`·`Emitter.IsNetworkBehaviourRef`·`FieldModel.IsNetworkBehaviourRef`(UNINET002 면제). 문서: [[features/object-reference-serialization]]·`README.md`·`skills/uninet/SKILL.md`. 검증: `ObjectReferenceSerializationTests` 7건(와이어 9B 계약·디스패치 해석·파생 타입 리플리케이션 델타·자기/순환 참조·미등록/디스폰 · 카운터·기존 와이어 불변), 되돌림 프로브 1건(생성기 참조 분기를 제거하면 픽스처가 UNINET002로 컴파일되지 않아 테스트 어셈블리가 빌드되지 않는다), EditMode **476케이스 / 475통과 / 0실패 / 1건너뜀**(`.crew/logs/f06-editmode.xml`), 2프로세스 PASS 8 / FAIL 0.

- **UNI-F04 — 원격 적용 시각 보정(기본 OFF)** — 클라 `UniNetTime.Now` 의 편도 바이어스는 계약 그대로 두고([[0053-서버-시간-동기화-계약-편도-바이어스-수용]]), **원격(비권한·비소유) 개체의 상태 적용 시각**만 옵션으로 `now − RTT/2` 만큼 앞당긴다. 새 표면은 `UniNetTime` 의 5개다: `CorrectRemoteApplyTime`(bool, 기본 `false`), `MaxRemoteApplyCorrectionSeconds`(기본 `0.25` = 500 ms RTT, `0`/음수 = 비활성), `RoundTripMilliseconds`(`Func<double>` ms — 기본값이 기존 ADR-0029 핑 EMA `UniNetEnvironment.Client.RoundTripTimeMs` 라 새 계측 0), `RemoteApplyCorrectionSeconds`(`clamp(RTT/2, 0, 상한)` — off·`-1` 센티널·음수·NaN·∞ → 0), `RemoteApplyTime(double now)`(off 면 입력 그대로, on 이면 `max(0, now − 보정)`). 배선은 `NetworkTransform.SnapshotTime()` 의 **도착 시각 축 한 줄**뿐이고, F05 스탬프 축(서버 송신 시각 = 생산 시각)은 **보정하지 않는다**(이중 차감 방지) — 두 옵션 동시 on 이 안전하다. 권한·예측 소유자는 기존 `IsServer || IsOwner` 가드 뒤라 보정 타임라인에 구조적으로 들어가지 않는다(자기 상태를 과거로 밀어 진동하는 경로 없음). 와이어·직렬화·생성기 변경 0 — 서버·구버전 클라 그대로 동작하고, off 면 타이밍·바이트·공개 API 가 0.28.0 과 동일(추가 전용). 상한 기본 0.25 s 의 근거: 상한이 없으면 한 번 튄 RTT 샘플이 원격 상태를 0.5 s 이상 과거로 밀어 보간 버퍼를 낡은 값으로 채운다. 문서: [[features/remote-apply-time-correction]]·ADR-0053 `## Phase B 구현`·`README.md`·`skills/uninet/SKILL.md`. 검증: `RemoteApplyTimeCorrectionTests` 10건(off 타이밍 불변·상한/최소 0 클램프·미확인 RTT·F05 축 미보정·권한/소유자 제외), 되돌림 프로브 1건(보정 줄을 빼면 on-렌더 테스트만 실패 — Expected 2.0 / But was 1.4, `.crew/logs/f04-revertprobe.xml`), EditMode **469케이스 / 468통과 / 0실패 / 1건너뜀**(`.crew/logs/f04-editmode-final.xml`), 2프로세스 PASS 8 / FAIL 0.

### Changed

- **소스 생성기 0.3.3 → 0.3.4** — F07 리셋 방출(`__UniNetResetState` + 핸들러 `ResetState(object)`). 풀을 쓰지 않는 타입의 생성 코드·와이어는 불변.
- **동봉 기반 스택 승격 — DRPC 3.9.0 · Communication 3.0.0 · MessageProtocol 3.4.0** — `Package/tools/update-dlls.sh` 핀을 3.8.3 / 2.9.4 / 3.3.3 → **3.9.0 / 3.0.0 / 3.4.0** 으로 올리고 스크립트를 실행해 `Package/Runtime/Dependencies`·`Package/Runtime/UniNet.Unity/Analyzers` 13파일을 교체했다(패밀리 lib DLL 10 + 소스젠 3 — `DRPC.CodeGenerator` 3.9.0 · `MessageProtocol.CodeGenerator` 3.4.0 · `UniNet.CodeGenerator` 0.3.2 재빌드, 크기 184 320 B 불변·바이트 차 143 = MVID/디버그 디렉터리). `.dll.meta` GUID 전건 불변, 새 파일 0. 실물 `ProductVersion` 실측: DRPC `3.9.0+015f5b0…` · Communication `3.0.0+9d5b29c…` · MessageProtocol `3.4.0+c0b0778…`. 서드파티·관측성 4종(LiteNetLib 2.1.4 · BouncyCastle 2.7.0 · DiagnosticSource 8.0.1 · Unsafe 6.0.0)은 새 nuspec 요구와 일치해 불변(불일치 0). 문서 드리프트 0 — `sync_doc_versions()` 가 [[architecture]]·[[deployment]]·[[plan]] 의 버전 표기를 새 핀으로 자동 동기화했고, `README.md`·`skills/uninet/SKILL.md` 는 애초에 버전 표기가 없어 변경 불필요(둘 다 재확인). 검증(승격 후 재실행): EditMode **459케이스 / 458통과 / 0실패 / 1건너뜀**, `error CS` 0 · `Unable to resolve reference` 0, 2프로세스 PASS 8 / FAIL 0, `validate-package.sh --tag v0.28.0` PASS.

### Fixed

- **L Wave 3 리뷰 F03 — 되감기 공식 이중 계산·포즈 창이 위치 히스토리를 가리던 결함** — 문서화된 요청 시점이 `클라 사격 시각 − RTT/2 − 보간 지연` 이었는데, 클라 `UniNetTime.Now` 는 이미 s→c 편도를 흡수하므로 서버가 보는 나이가 `1.5·RTT + 보간 지연` 으로 이중 계산됐고, 기본 상한 0.25 s 가 그 오차를 못 덮어 **RTT ≳ 130 ms 에서 전량 무증상 폴백**(매 샷이 현재 자세로 판정)이 됐다. `MaxRewindSeconds` 기본을 **0.4 s** 로 올려 문서화된 식(`Now + RTT/2 − 보간 지연`)의 나이 `RTT/2 + 보간 지연` 예산을 덮고(RTT 200 ms·보간 0.12 s → 0.22 s), `GetHistoryPosition` 이 포즈 창 밖 질의를 더 긴 위치 히스토리(128샘플 ≈ 2.1 s)로 내리도록 고쳤다(이전엔 포즈 끝값에 얼어 1.1~2.1 s 질의가 ≈1 s 어긋남). 새 표면: `UniNetEnvironment.HitboxRewindFallbacks`(전체 폴백)·`HitboxRewindAgeRejections`(나이 상한 거부, 5 s 스로틀 `LogFault`) + `ReportHitboxRewindFallback()`/`ReportHitboxRewindAgeRejection()` — 정상 폴백(OFF·신규 개체)과 예산 불일치를 지표로 구분한다. 드라이버 포즈 경로에서도 위치 히스토리를 계속 기록해 ON→OFF 전환이 고인 포즈를 돌려주지 않는다. `MaxObjects` XML 오류(“0 이면 기록 중지”) 정정 — 예산은 **신규 할당**만 제한하고 이미 가진 버퍼는 계속 기록한다. 문서: [[features/hitbox-pose-rewind]]·[[features/replication-p4-hooks]]·`Document/architecture.md`·`README.md`·`skills/uninet/SKILL.md`. 검증: `HitboxPoseRewindTests` **17건**(기본값·예산 표 RTT 40/80/130/200 ms·서버 전용 가드·OFF 버퍼 미할당·Depth 클램프·`MaxRewindSeconds ≤ 0` 무제한+미래 홀드·포즈 창 밖 위치 히스토리·ON 경로 위치 기록), 되돌림 프로브 **8종 전건 실패 확인**(서버 가드/포즈 창/OFF 할당/위치 기록/기본 상한/거부 계측 제거 등 — 각각 의도한 테스트만 실패).
- **L Wave 3 리뷰 F10 — 압축 스트림이 한 틱 도착한 count-1 입력을 삼키고, 클라 게이트가 서버와 비대심으로 남던 결함** — `owed <= 0` 즉시 채택 fast path 가 `holdCount = 1`(입력 변경)에까지 적용돼, 직전 hold 런(`_holdSteps >= 1`) 뒤 서버 틱 사이에 입력이 두 번 바뀌면 첫 스텝이 시뮬레이션되지 않아 “같은 입력 시퀀스 ⇒ 같은 상태 바이트” 계약이 깨졌다(자기 수렴에만 기대던 상태). fast path 를 **하트비트(`holdCount > 1`)에만** 적용하고 count-1 은 레거시대로 항상 enqueue. 클라 송신 게이트도 서버가 런을 끊는 지점과 대심으로 리셋한다 — `TryReAnchor` 의 텔레포트 분기(`sim.OnTeleport()` 직전)와 게이트 OFF 에지(`DropPendingHistory` 와 같은 자리). `_holdTracking` 초기화에 `_inputExpirySteps == 0` 조건을 명시(MOV-003 만료 정책이 켜지면 압축이 비활성이므로 추적도 무의미). 문서: [[features/move-input-compression]] §서버 재구성·§수명주기·리셋. 검증: `MoveInputCompressionTests` **10건**(한 틱 count-1 두 개·버스트 하트비트 결정성), `Mov002DeathGateTests` **+2건**(재앵커 텔레포트·게이트 OFF 에지 대심 리셋), 되돌림 프로브로 3종 수정 각각 실패 재현.

- **L Wave 2 리뷰 F1 — 호스트 디스폰이 한 인스턴스를 풀에 두 번 넣던 결함** — 리스닝 서버의 디스폰은 `NetworkDestroy` 가 인스턴스를 풀에 반환한 뒤 호스트 로컬 클라가 같은 디스폰을 다시 적용하는데, `UniNetSpawn.Remove` 가 등록만 해제하는 대신 **서버 원본을 한 번 더 반환**해 풀 스택에 같은 GameObject 가 두 번 들어갔다(`nb != null` 게이트는 `Destroy` 가 오브젝트를 지운다는 전제였고, 풀 경로는 `SetActive(false)` 만 한다). 다음 스폰 두 번이 그 인스턴스를 연달아 대여하면 살아있는 두 netId 가 한 GameObject 를 공유한다. 수정 두 겹: ① `Remove` 의 반환/파괴 블록을 `!nb.IsServer` 로 게이트해 서버 원본은 건드리지 않고(디스폰 콜백 스킵과 같은 술어 — `IsServer` = `UniNetEnvironment.Server != null && _registeredServerGen == NetworkServer.Generation`), ② `NetworkObjectPool.Release` 를 멱등으로 만들어 **풀 루트 아래에 이미 있는 인스턴스는 재보관하지 않는다**(소속 표식이 이미 유지되므로 새 상태 없이 `transform.parent == _root` 검사, `true` 반환으로 호출자가 파괴하지 않게 한다). 와이어·공개 API 불변.
- **L Wave 2 리뷰 F3 — `NetworkTransform` 풀 재사용이 첫 스폰 정책을 덮던 결함** — `OnNetworkPoolReset` 이 `NetworkReplicationDelivery` 를 `Unreliable`(Awake 기본값)로 다시 못박아, configure 콜백에서 `ReliableOrdered` 로 정한 정책이 재사용 생애에서 사라졌다(문서 계약 "정책은 첫 스폰 시점 값으로 복원"과 불일치). 하드코딩 한 줄을 제거해 `ResetForPoolReuse` 가 복원한 기준선만 남긴다 — 자세·보간·예측 버퍼·`_ackState` 재시드는 그대로. 와이어·공개 API 불변.
- **doc-guard가 untracked 작업 산출물을 코드 변경으로 오인하던 오탐** — `agent_settled`의 `git status --porcelain` 분류가 `.crew/`(오케스트레이션 로그·리포트·리뷰 산출물)를 "코드 변경"으로 세서, 문서를 이미 갱신·커밋한 세션에도 "Document/ 미갱신" 재촉을 띄웠다. `IGNORED_PREFIXES`에 `.crew`를 추가해 산출물 디렉터리를 판정에서 제외했다(ADR-0001의 문서 감시 구현 정정 — 새 결정 아님). Harness 표: [[harness]]
- **L Wave 2 리뷰 NOTE — 소비자 문서 정확도(F2·F4·F5·F6)** — [[features/object-pooling]]: 45줄의 러시아어 오타(`пути` → `경로`) 수정, 보관 중 인스턴스의 공개 `NetId` getter 는 `_netIdComputed == false` 라 계층 해시를 재계산하므로 **0이 아니다**(내부 필드만 지워진다)는 주의, 호스트 디스폰이 인스턴스를 두 번 반환하지 않는다는 항목 추가. `skills/uninet/SKILL.md`: 스폰/디스폰/풀 리셋 훅 이름이 예약되어 있고 같은 이름 메서드가 베이스에 있으면 라이브러리가 호출하지 않는다(`override` 필요)는 경고. [[features/object-reference-serialization]]: 수신 참조는 와이어의 `netId`/`SubId` 를 그대로 찾으므로 **소유권·가시성 검증은 핸들러 책임**, `UnresolvedCount` 는 프로세스 전역 누적이며 세션 경계에서 자동 초기화되지 않는다는 제약. 리뷰가 지적한 커밋 해시 `8ce8ac9` 는 계보에 없으므로 실제 해시(`4a6cc8e`)로 정정 보고(F7).

## [2026-11-29]

### Added

- **UNI-F05 — 스냅샷 틱 스탬프와 서버 시간축 보간(기본 OFF)** — 복제 배치(와이어 13) 끝에 서버 송신 시각 8바이트를 **추가 전용 트레일러**로 붙인다(`NetworkServer.StampSnapshotTime`·`UniNetEndpointOptions.StampSnapshotTime`, 기본 `false` = 바이트 단위로 기존과 동일). 생성된 수신기가 남은 바이트를 스탬프로 읽어 `UniNetSnapshotClock`(신규 공용 표면 — `Current`/`IsPresent`/`Push`/`Pop`)으로 배치 적용 구간 동안만 노출하고, `NetworkTransform` 은 `Notify` 시점에 그 스탬프를 축으로 스냅샷을 기록한다. 결과: 지터와 무관하게 두 스냅샷의 **실제 간격**으로 보간하고, 늦게 도착한 신뢰성 기준선이 축을 거꾸로 되감지 못한다(`SnapshotBuffer` 가 시간 역행을 버림). 축이 섞이는 순간(스탬프 유/무 전환)은 버퍼를 비워 도착시간 축으로 구간이 넘어가지 않게 했다. 기존 디코더는 `count` 이후 바이트를 읽지 않으므로 **프로토콜 범프 없이 구버전 피어와 공존**한다. 생성기 0.3.1 → **0.3.2**(트레일러 파싱 + 앰비언트 스코프). 문서: [[features/snapshot-tick-interpolation]]·[[0060-스냅샷-틱-스탬프]]. 검증: `SnapshotTickStampTests` 12건.
- **UNI-F08 — 네트워크 부모(계층 이동, 옵트인)** — `NetworkParent`(`[DisallowMultipleComponent]`)가 부모 **신원**(`_parentNetId`+`_parentSubId`)과 자식 로컬 자세(위치 3+회전 4 float)를 `[Replicated]` 상태로 복제한다 — 새 와이어 없이 델타 배치·기준선·캐치업·관심 필터가 그대로 적용되고, 놓친 변경은 다음 기준선이 복구한다. 공개 API: `TrySetParent(NetworkBehaviour)`·`TrySetParent(parent, Vector3, Quaternion)`·`ClearParent()`(서버 전용, 성공 여부 반환)·`HasParent`·`ParentNetId`·`CurrentParent`. 자기 자신과 **자손**은 거부(조상 64단계 상한)하므로 순환이 와이어에 들어가지 않는다. 클라이언트는 `NetworkClient.Get(netId, subId)`로 부모를 해석하므로 Transform 참조가 없고 씬 전환·늦은 등록·재스폰에도 링크가 유지된다(부모 미등록 시 제자리 유지 후 재시도). 승격 정책: 부모 **컴포넌트** 소멸 시 서버가 스스로 링크를 지우고 클라는 월드 자세를 유지한 채 루트로 승격하며, **부모 GameObject 파괴는 Unity가 자식 계층을 함께 파괴**하므로 자식을 살리려면 게임이 파괴 경로에서 `ClearParent()`를 먼저 불러야 한다(문서화된 한계). 문서: [[features/network-parent]]·[[0061-네트워크-부모]]. 검증: `NetworkParentTests` 13건.

- **F09 — 네트워크 프로파일러·오버레이(기본 OFF)** — "이 바이트가 어디서 나왔는가"를 답한다. 공개 표면: `NetworkProfilerOptions`(`Enabled=false`·`ShowOverlay=false`·`SampleWindowFrames=120`·`CsvOutputPath=null`), `UniNetManager.NetworkProfiler`, `NetworkProfiling.GetSnapshot()`/`WriteCsv()`/`TopObjectCount`, `NetworkProfilerSnapshot`(+`NetworkProfilerFrame`/`ChannelEntry`/`ObjectEntry`/`RpcEntry`/`ConnectionEntry`, `UniNetTrafficChannel`), `UniNetEnvironment.PersistentDataPath`. 훅은 `ServerConnection.Channel` 의 두 번째 지연 데코레이터(`ProfiledSystemChannel` — 필터보다 **안쪽**이라 걸러진 전송은 세지 않음)이고, 수신·클라이언트 송신은 기존 `UniNetTrafficCounters` 델타로 합산한다(중복 계측 0). 배치 엔트리는 오브젝트 순위만 채운다(blob 은 한 번만 집계). 직렬화 시간은 `TryWriteFull`·`CompareAndWriteDelta` 구간. 꺼져 있으면 데코레이터 0·수집 0. 문서: [[features/network-profiler]]. 검증: EditMode `NetworkProfilerTests` 11/11.
- **F01 — RPC 관심 필터(기본 OFF)** — 브로드캐스트가 관심 셀·스폰 여부로 걸러진다. 공개 표면: `InterestFilterOptions`(`Enabled=false`·`CellSize=64`·`MaxCellsPerObject=9`·`IncludeUnspawnedObservers=false`), `UniNetManager.InterestFilter`/`NetworkServer.InterestFilter`, `NetworkServer.ReceiverFilter`(`IReceiverFilterAdapter` — DRPC RPC-F11 위임 지점), `NetworkServer.BroadcastSkippedCount`. 훅은 `ServerConnection.Channel` 의 지연 데코레이터(`FilteringSystemChannel`)이고 원본 채널은 `RawChannel` 로 분리 — 생성기 변경 0·와이어 불변. 판정은 `(연결,오브젝트)` 키로 매 복제 틱 캐시, 필터 예외는 그 브로드캐스트만 드롭 + 카운터 + 스로틀 로그. 문서: [[features/rpc-interest-filter]]. 검증: EditMode `InterestFilterTests` 9/9.

### Fixed

- **L 기능 Wave 1 리뷰 NOTE 전건 조치(F1~F7)** — ① **F1**: 소비자 문서가 존재하지 않는 `UniNetManager.Server` 를 안내했다 — `README.md`·`skills/uninet/SKILL.md`(402·524행)를 `UniNetEnvironment.Server.StampSnapshotTime`/`.BroadcastSkippedCount` 로, `features/network-profiler.md`·`features/rpc-interest-filter.md` 도 같은 표면으로 고쳤다. 새 `ConsumerDocumentationTests` 가 문서 스니펫을 실제 실행하고 README/SKILL 의 모든 `UniNetManager.*` 표기를 공개 정적 표면과 대조한다. ② **F2**: `network-parent.md` 의 `IsAttached` → `HasParent`, 승격 표에 **비활성 부모는 링크 유지(승격 없음)** 행 추가. ③ **F3**: 승격 표·테스트 목록을 실제 13건과 일치시키고, 부모 이동 시 로컬 자세 안정성·컴포넌트 없음(옵트인) 테스트를 추가했다. ④ **F4**: 스냅샷 스탬프 대역폭 1.7KB/hour → **1.7MB/hour**(480B/s) 정정. ⑤ **F5**: 축 전환 시 `NetworkTransform` 이 `_lastSampleAt`·`_arrivalGapEma` 를 리셋해 이전 축의 도착 간격이 새 축 지연을 0.12초 상한에 고정하지 않게 했고, `축이_바뀌면_이전_축의_도착_간격_EMA도_버린다` 로 고정했다. ⑥ **F6**: NetworkParent+NetworkTransform 동일 오브젝트의 로컬/월드 권위 충돌을 `알려진 제약` 절로 문서화. ⑦ **F7**: 64단계 상한 밖 자손을 순환으로 거부해 부분 적용 링크를 막았고(깊이 테스트 추가), wave1 보고서의 경고 수·md5 재빌드 증명·공유 테스트 지원 파일 수정 사실을 정정했다. 검증: EditMode **459케이스·458통과·0실패·1건너뜀**, 2프로세스 PASS 8 / FAIL 0, `validate-package.sh --tag v0.28.0` PASS.
- **감사 Round 5 — ARCH-013: 문서에 박힌 동봉 버전 드리프트 + 재발 방지 가드(S2)** — `Document/architecture.md`(핵심 값 2줄)·`Document/deployment.md`(동봉 DLL 표의 MessageProtocol·Communication·DRPC·관측성 전이 의존·소스젠 행)·`Document/plan.md`(버전 확정 행)·`Package/tools/update-dlls.sh`(29·49줄 주석)가 DRPC **3.8.0**·Communication **2.9.0**·MessageProtocol **3.3.0** 으로 남아 있었다. 실물 어셈블리 `ProductVersion` 과 핀은 0.27.1 범프(3.8.1·2.9.2·3.3.1)와 0.27.2 범프(3.8.2·2.9.3·3.3.2)를 거쳐 이미 **3.8.2/2.9.3/3.3.2** 였고, 두 범프 커밋은 `Package/CHANGELOG.md` 만 갱신해 문서 3종을 2릴리스 연속 뒤처지게 두었다 — 네 곳을 실제 값으로 맞췄다. **재발 방지**: `Package/tools/validate-package.sh` 에 `== 의존성 버전 동기 (핀·동봉 DLL·문서)` 단계를 넣었다. 버전이 박히는 곳을 한 목록(`SITES = [Document/architecture.md, Document/deployment.md, Document/plan.md, Package/tools/update-dlls.sh]`)으로 모아 ① `update-dlls.sh` 핀에서 계열별 버전을 하나씩 읽고(어긋나면 실패) ② `Runtime/Dependencies/*.dll`·`Analyzers/*.dll` 실물 바이트에 그 버전이 있는지 ③ 각 문서에 계열별 버전이 있는지 + 문서에서 `DRPC|Communication|MessageProtocol` 뒤에 붙은 모든 버전 표기가 핀과 같은지 대조한다(`changelog`·`00-INDEX` 는 이력이라 대상 아님). 현재 PASS(오탐 0), 되돌림 프로브: `plan.md` 를 3.3.0 으로 되돌리면 `FAIL: Document/plan.md: missing MessageProtocol 3.3.2 (pin mismatch)` + `FAIL: Document/plan.md: 'MessageProtocol 3.3.0' but pin is 3.3.2` 로 exit 1.
- **감사 Round 5 — ARCH-014: `LogThrottle` 테스트 훅이 receiver-filter fault 창을 건너뜀(S2)** — `Package/Runtime/UniNet.Core/Hosting/LogThrottle.cs` 의 다섯 창 중 라운드 2 F01 이 추가한 `_receiverFilterFaultLogged`/`_lastReceiverFilterFaultLogTicks` 만 `ResetForTests()` 에서 빠져 있었고(자기 XML 계약은 "every sender set and every window"), `AgeForTests()` 는 version-mismatch 창까지 두 개를 건너뛰었다. 결과: `InterestFilterTests` 처럼 필터 예외를 일으킨 스위트 **뒤에** 도는 스위트는 5초가 지나지 않은 한 자기 첫 fault 로그를 조용히 잃었다(`ResetForTests` 가 픽스처 `SetUp` 마다 불린다). 두 훅을 다섯 창 전반에 적용하고(receiver-filter 집합·시각 리셋 + version-mismatch·receiver-filter 시각 에이징), `ReportReceiverFilterFault` 문서에 "열린 창에서 처음 보는 (연결,오브젝트) 쌍은 기록되지만 로그되지 않는다(재시도 없음 — churn 상한이 우선)"를 명시했다. 회귀: `Sandbox/Assets/Tests/EditMode/AuditRound5ThrottleWindowTests.cs` 1건 — 다섯 창에 같은 순서(키 5001 주입 → 리셋 → 첫 판정 허용 → 같은 키·새 키 억제 → 10초 에이징 → 다시 허용)를 적용해 집합·창 양쪽을 고정한다. 되돌림 프로브: 추가한 4줄을 빼면 그 테스트 1건만 실패(`receiver-filter: 리셋 후 첫 판정은 허용이어야 한다` — Expected True / But was False, `.crew/logs/r5-revertprobe.xml`), 복원 후 431케이스·430통과·0실패·1스킵(`.crew/logs/r5-editmode.xml`).
- **감사 Round 4 — ARCH-010: 동기 `ServerStop()` 이 리슨 중이 아닐 때도 동적 미러를 파괴(S2)** — 동기 정지는 `ServerStopAsync()` 와 달리 r26 I-1 게이트 없이 `SweepDynamicSpawns()` 를 항상 실행했다. 클라 전용 프로세스(서버·리슨 핸들 없음)가 종료 경로에서 `ServerStop()`/`HostStop()` 을 부르면 그 클라의 동적 미러가 전부 파괴됐다 — 문서 계약("멱등 — 리슨 중이 아니면 아무것도 하지 않는다")과 충돌. 동기 경로도 `UniNetEnvironment.Server`/`_listenHandle` 을 먼저 붙잡아 두고 "이 호출이 실제로 서버를 정지했는가"로 스윕을 게이트한다(비동기와 같은 조건·같은 위치). 환경 정리·리스너 Dispose·종료 공지는 그대로다. 회귀: `Sandbox/Assets/Tests/EditMode/AuditRound4StopGateTests.cs` 2건 — ① 클라 전용 상태에서 `ServerStop()` 후 동적 미러 생존 ② 서버가 붙은 상태에서는 동적 원본 정리(LIF-001 유지). 기존 `AuditRound3SweepTests` 는 스윕 자체를 검증하므로 서버를 먼저 붙이도록 조정. 되돌림 프로브: 게이트를 제거하면 ①만 실패(`Assert.IsFalse(mirror == null)` — Expected False/But was True, `.crew/logs/r4-revertprobe.xml`, 430케이스 중 1실패·428통과·1스킵), 복원 후 430케이스·429통과·0실패·1스킵(`.crew/logs/r4-editmode.xml`), 2프로세스 PASS 8 / FAIL 0.

- **감사 Round 3 리뷰 NOTE 5건 — 문서·주석 정밀도 정정(동작·공개 API·와이어 불변)** — 판정서 `PASS_WITH_NOTES` 의 NOTE 전건을 반영했다. ① SEC-004 서술의 예외 타입 정정: `InterestFilterOptions` 는 순수 C# 클래스라 null 역참조는 `NullReferenceException` 이다(`MissingReferenceException` 은 ARCH-008 쪽 용어) — `changelog`·`features/rpc-interest-filter.md`·수정 보고서 3곳. ② `features/monobehaviour-rpc-replicate.md` 오타 "뒤 슬론" → "뒤 슬롯". ③ null 계약 문구 한정 — "필터가 꺼진다" → "**기본 판정이** 꺼진다(커스텀 `ReceiverFilter` 는 그대로 동작한다)" (`features/rpc-interest-filter.md` 본문 + `NetworkServer.InterestFilter` XML doc). ④ `AuditRound3SweepTests` 요약 주석의 PlayMode 근거를 실제 관측(종료 경로)으로 정밀화. ⑤ `UniNetManager.InterestFilter` 가 유휴 인스턴스를 가리킬 수 있는 조합은 **기존 표면**(이번 수정이 만든 것 아님)이라 코드·문서 계약 변경 없이 범위 밖으로 기록만 했다. 검증: EditMode **428케이스·427통과·0실패·1기존 Ignore**, 2프로세스 `CLIENT_EXIT=0`·`SERVER_EXIT=0`·PASS 8 / FAIL 0.

- **감사 Round 3 — SEC-004: `InterestFilter` null 대입이 다음 송신을 깨뜨림(Low)** — `NetworkServer.InterestFilter` 는 `null` 을 조용히 받아두고, `ReceiverFilter` getter 가 `InterestFilter.Enabled` 를 그대로 읽어 `NullReferenceException` 을 던졌다. 이 읽기는 `ServerConnection.Channel` 선택 경로(`NetworkServer.Types.cs:226`)라 필터 자체의 예외 격리(`AllowsGameSend` try/catch)보다 **바깥**이고, 따라서 한 번의 null 대입이 이후 모든 송신·브로드캐스트를 깨뜨렸다. getter 를 `InterestFilter?.Enabled == true` 로 바꿔 null 을 "옵션 없음"으로 읽는다 — 필터 off·데코레이터 미생성·레거시 경로. setter 예외로 계약을 깨는 대신 읽기 측에서 방어하는 쪽을 택했다(기본값 유지·공개 표면 불변). 회귀: `InterestFilterTests` 에 `null` 대입 후 `ReceiverFilter` null·`AllowsGameSend` 예외 0·채널 `ReferenceEquals(RawChannel)`·브로드캐스트가 손실 없이 그대로 전송되는지 고정(9→10종).

- **감사 Round 3 — ARCH-008: 동적 스윕이 파괴된 컴포넌트에서 중단(S1)** — `UniNetManager.SweepDynamicSpawns()` 는 `FindObjectsByType` 스냅샷을 돌며 `nb.gameObject` 를 읽는다. 다중 컴포넌트 오브젝트는 슬롯을 둘 차지하므로 앞 슬롯의 GameObject 파괴가 뒤 슬롯을 **파괴된 컴포넌트**로 남기고, 그 읽기가 `MissingReferenceException` 을 던져 루프가 도중에 끝났다 — 뒤쪽 동적 오브젝트는 잔존하고 예외는 `ServerStop()`/`ServerStopAsync()` 밖으로 샜다. 클라 미러 스윕에 이미 있던 가드를 서버 스윕에도 같은 위치(`Package/Runtime/UniNet.Unity/UniNetManager.cs:450`)에 넣었다: `if (nb == null || nb.gameObject == null) continue;` — 파괴된 슬롯은 이미 정리된 것으로 보고 루프를 계속한다(동작·와이어 불변). 회귀: `Sandbox/Assets/Tests/EditMode/AuditRound3SweepTests.cs` — 다중 컴포넌트 오브젝트 + 그 뒤에 놓인 단일 동적 오브젝트를 만들고 `ServerStop()` 이 예외 없이 둘 다 정리하는지 고정. 되돌림 프로브: 가드를 제거하면 그 테스트가 `UniNetManager.SweepDynamicSpawns` 의 `Component.get_gameObject` 에서 실패(428케이스 중 2실패·425통과, `.crew/logs/r3-red.xml`), 복원 후 427통과·0실패.

- **라운드 2 재리뷰 N1~N4 — 낡은 문구·문서 개수 정정 + 사본 프로브 2종 정식 승격** — ① `UniNetManager.ApplyServerOptions` 주석의 "데코레이터는 연결 attach 시점에 결정" 문구를 실제 계약(송신마다 옵션을 읽고 체인 재구성)으로 정정하고, `InterestFilterTests` 의 같은 취지 주석도 정정. ② `Document/features/rpc-interest-filter.md` 의 `InterestFilterTests` 개수를 실제 fixture 9건으로 정정(프로파일러 11건은 그대로). ③ 재리뷰 사본 프로브 2종을 `Sandbox/Assets/Tests/EditMode/AuditRound2ContractTests.cs` 로 승격 — OFF 판정 캐시 미할당(리플렉션 `_sendVerdicts`, 프로덕션 테스트 전용 API 0)과 링 2회 되감김 후 CSV 마지막 flush 3행 == `GetSnapshot().Frames` 시간순. ④ 이번 회차 2프로세스 종료코드 원본 `Builds/evidence-2proc-round2-fix3.txt`. EditMode **426케이스**·`Builds/tests-editmode-round2-fix3.xml`(425통과·0실패·기존 `[Ignore]` 1), 2프로세스 `CLIENT_EXIT=0`·`SERVER_EXIT=0`·PASS 8/FAIL 0.
- **라운드 2 리뷰 BLOCK 2건 — 오버레이 대역폭·프레임 순서(동작 정정, 와이어 불변)** — ① **B1 오버레이 KB/s** — `UniNetDriver.BuildOverlayText()` 가 표본 시각(`Stopwatch` 업타임)을 전부 더해 창 길이로 썼다. 업타임 600초·1초 창이면 1801초로 읽혀 0.0 KB/s 로 표시됐다. 창 집계를 `ComputeWindowRates(frames, out sentKB/s, out receivedKB/s, out messages)` 로 분리하고 **span = 최신 표본 시각 − 최초 표본 시각**(표본 0~1개면 1초)으로 계산한다. ② **B2 `GetSnapshot().Frames` 순서** — 문서 계약은 "oldest first"인데 구현이 링 저장 순서를 그대로 복사해 되감김 뒤 `[0]` 이 두 번째로 오래된 프레임이었다(CSV 행 순서도 동일). `CopyWindow`·`WindowFrameAt` 로 `_writeIndex` 회전해 스냅샷·CSV 를 시간순으로 돌려준다(배열 길이·미사용 0값 계약 불변). 되돌림 프로브: 두 수정을 되돌리면 새 테스트 2건이 실패(3.0 기대 vs 0.0017, `Frames[0]` = 3번째 표본)하고 복원 후 20/20 통과(`Builds/tests-editmode-round2-fix2-revertprobe.xml`).
- **라운드 2 리뷰 F01 정밀도 5건 — 주석·문서를 코드에 맞추고 OFF 할당 0 을 실제로 달성** — ① `InterestFilterOptions` 클래스 주석이 "연결 시점에 데코레이터 부착, 이후 변경은 새 연결만"이라 실제(채널 getter 가 **매 송신** 옵션을 읽음)와 반대여서 주석·문서를 정정. ② `MaxCellsPerObject` → 반경 문서가 "올림"이라 코드(floor 후 짝수면 1 감소, 상한 33)와 반대 → 정정. ③ 자기 오브젝트 특례 분기(`playerNetId == netId`)는 관찰 셀이 곧 대상 셀이라 delta 0 으로 이미 통과하므로 제거(동작 불변, 기존 반경 0 테스트가 고정). ④ 판정 캐시를 **첫 필터 판정 때 지연 할당**하고 `ResetSendVerdicts` 에 null 가드를 넣어 "OFF ⇒ 할당 0" 계약을 실제로 만족(이전엔 서버 생성 시 Dictionary 1개 + 매 복제 틱 `Count` 검사). ⑤ 캐시 스레드 계약(메인 스레드 전용·잠금 없음, 카운터만 `Volatile`/`Interlocked`)을 필드 주석과 문서에 명시.
- **라운드 2 리뷰 F09 문서·증거 정정** — 존재하지 않는 `Builds/editmode-f01.xml` 인용을 실제 경로로 바꾸고, 세션 누적 테이블(`Objects`/`Rpcs`/`Connections` 원본) 성장 경계(제거 경로 없음·세션 재시작이 초기화, 수집 off/on 으로는 비워지지 않음)와 off 비용(옵션 읽기 2회 + 마스크 비교, 할당 0)을 문서화. 재실행 증거 `Builds/tests-editmode-round2-fix2.xml`·`Builds/evidence-2proc-round2-fix2.txt` 동봉.
- **회귀 테스트 5종 추가** — `NetworkProfilerTests` 3종(되감김 후 프레임 순서: 링 3 에 5프레임 주입, 오버레이 KB/s 값: 업타임 600초·1초 창 = 3 KB/s, 표본 0/1 경계), `InterestFilterTests` 2종(시스템 와이어 `methodId < 64` 는 필터가 켜져도 판정 없이 통과, `MaxCellsPerObject` → 반경 표 1~8→0·9→1·25→2·1088→15·1089→16·4096→16) + off 채널 검사를 `IsInstanceOf` → `ReferenceEquals` 로 강화.
- **검증(수정 후)**: Unity 배치 EditMode **424케이스·423통과·0실패·1기존 `[Ignore]`**·종료코드 0·`error CS` 0, 2프로세스 `CLIENT_EXIT=0`·`SERVER_EXIT=0`·`[UNINET-2PROC] … PASS` 8 / FAIL 0. 와이어 포맷·공개 API·기본값 불변(기본 OFF 동작 동일).

### Changed

- **L 기능 Wave 1 릴리스 준비 — 패키지 0.28.0 · 생성기 0.3.2** — `Package/package.json` 0.27.3 → **0.28.0**, `Package/CHANGELOG.md` 에 `## 0.28.0` 섹션 신설, `CodeGenerator/UniNet.CodeGenerator.csproj` 0.3.1 → 0.3.2 + `Package/Runtime/UniNet.Unity/Analyzers/UniNet.CodeGenerator.dll` 재빌드·교체(`.meta` GUID 불변), `Document/deployment.md` 소스젠 행 동기화. 검증: EditMode **459케이스·458통과·0실패·1건너뜀**(`Builds/editmode.xml`, 종료코드 0, `error CS` 0, `Unable to resolve reference` 0), 2프로세스 `CLIENT_EXIT=0`·`SERVER_EXIT=0`·PASS **8** / FAIL **0**, `validate-package.sh --tag v0.28.0` **PASS**. ※ 게이트 지시서의 `--tag v0.27.3` 은 패키지 0.28.0 범프와 상호배타라 `--tag v0.28.0` 으로 실행했다(태그·푸시는 하지 않음).
- **벤더 형제 DLL 범프 v0.27.2(라운드 4 릴리스) — DRPC 3.8.2 · Communication 2.9.3 · MessageProtocol 3.3.2** — `chore(release): 0.27.2`(`7376a29`): DRPC 3.8.1→**3.8.2**, Communication 2.9.2→**2.9.3**(`Communication.Shared` 64 000→65 024 B), MessageProtocol 3.3.1→**3.3.2**(`MessageProtocol.CodeGenerator` 112 640→113 152 B). 동봉 14파일 교체·`.meta` GUID 불변, `update-dlls.sh` 핀·`package.json` 동기화. 관측성 전이 의존(`System.Diagnostics.DiagnosticSource` 8.0.1·`System.Runtime.CompilerServices.Unsafe` 6.0.0) 불변. 검증: EditMode 430·429통과·0실패·1스킵, 2프로세스 PASS 8 / FAIL 0. 상세는 `Package/CHANGELOG.md` 0.27.2.
- **벤더 형제 DLL 범프 v0.27.1(라운드 3 릴리스) — DRPC 3.8.1 · Communication 2.9.2 · MessageProtocol 3.3.1** — `chore(release): 0.27.1`(`1cc6f99`): DRPC 3.8.0→**3.8.1**(`DRPC.Shared` 79 360→81 408 B), Communication 2.9.0→**2.9.2**(`Communication.Shared` 63 488→64 000 B), MessageProtocol 3.3.0→**3.3.1**, 소스젠 `DRPC.CodeGenerator` 3.8.1·`MessageProtocol.CodeGenerator` 3.3.1. 동봉 14파일 교체·`.meta` GUID 불변. 관측성 전이 의존 2종 불변. 검증: EditMode 428·427통과·0실패·1스킵, 2프로세스 PASS 8 / FAIL 0. 상세는 `Package/CHANGELOG.md` 0.27.1. 범프 당시 이 문서 3종이 갱신되지 않아 Round 5 ARCH-013 으로 드리프트가 남았다(위 Fixed 항목).
- **벤더 형제 DLL 라운드 2 범프 — DRPC 3.8.0 · Communication 2.9.0 · MessageProtocol 3.3.0** — nuget.org 게시본 `lib/netstandard2.1` 로 교체: DRPC Attribute/Shared/Client/Server 3.7.0→**3.8.0**(`ProductVersion` `3.8.0+26a71ee…`), Communication.Shared·RUDP Shared/Client/Server 2.8.0→**2.9.0**(`+d2f583e…`), MessageProtocol·Core 3.2.2→**3.3.0**(`+ef69acf…`), 소스젠 DRPC.CodeGenerator 3.8.0(101 888 B)·MessageProtocol.CodeGenerator 3.3.0(112 640 B). 기존 12개 `.meta` GUID 불변. **새 동봉 2종** — `System.Diagnostics.DiagnosticSource` 8.0.1(netstandard2.0, 175 280 B)·`System.Runtime.CompilerServices.Unsafe` 6.0.0(netstandard2.0, 18 024 B): DRPC 3.8.0·Communication 2.9.0 이 `Activity`/`Meter` 를 **직접 참조**(옛 3.7.0/2.8.0 은 참조 0)하고 Unity 6000.0.83f1 Managed 에 없어 동봉 없이는 어셈블리가 로드되지 않는다. `update-dlls.sh` 핀·`validate-package.sh`(lib 14·소스젠 3) 동기화. 서드파티 LiteNetLib 2.1.4·BouncyCastle 2.7.0 불변(2.9.0 nuspec 요구와 일치·불일치 0).
- **게이트 판정 규칙 — `total 0` 은 통과가 아니다** — 어셈블리 로드가 실패하면 Unity 는 테스트를 하나도 실행하지 않고 `total="0" result="Passed"` XML 을 쓴다(이번 회차 첫 실행이 정확히 그 경우·로그에 `will not be loaded due to errors: Unable to resolve reference 'System.Diagnostics.DiagnosticSource'`). 통과 판정은 **총계 ≥ 기대치 + 실패 0 + `Unable to resolve reference` 0** 세 조건을 함께 본다.
- **검증(범프 후)**: Unity 배치 EditMode **426케이스·425통과·0실패·기존 `[Ignore]` 1**(`error CS` 0·어셈블리 로드 오류 0·종료코드 0, `.crew/logs/r2e-editmode.xml|.log`), 2프로세스 `CLIENT_EXIT=0`·`SERVER_EXIT=0`·`[UNINET-2PROC] … PASS` **8 / FAIL 0**, `validate-package.sh` PASS. 와이어·공개 API 계약 변경 없음(동봉 교체만).
- **벤더 형제 DLL 갱신(라운드 1 계약 6 — 드리프트 0)** — nuget.org nupkg의 `lib/netstandard2.1` 어셈블리로 교체: DRPC 3.6.1→**3.7.0**(Attribute·Shared·Client·Server), Communication.Shared·RUDP Shared/Client/Server 2.7.1→**2.8.0**, MessageProtocol·Core 3.2.1→**3.2.2**. 소스젠도 동일 계열로: DRPC.CodeGenerator 3.6.1→**3.7.0**·MessageProtocol.CodeGenerator 3.2.1→**3.2.2**. `.dll.meta` GUID 불변·새 파일 0(12개 파일 교체). 서드파티 LiteNetLib 2.1.4·BouncyCastle 2.7.0은 불변 — DRPC 3.7.0·Communication 2.8.0 nuspec 요구와 일치(불일치 0). `Package/tools/update-dlls.sh` 핀 동기화.
- **ADR-0033 부채 해소** — 로컬 전용이던 DRPC 3.6.1의 `RpcEndpointOptions.DisconnectTimeoutMs`·`CreateTransportOptions(disconnectTimeoutMs)` 경로가 nuget.org 게시본 **3.7.0에 포함**되어 로컬 피드 의존이 사라졌다. 3.7.0의 추가 공개 표면(`AllowInsecurePlaintextDefaults`, `MaxConnections` 매핑)은 UniNet이 아직 쓰지 않는다(라운드 2 후보). MP 3.2.2는 NonId 프레임 검증 강화 — UniNet 트래픽 영향 없음을 2프로세스 왕복으로 실증.
- **검증**: Unity 배치 EditMode **404케이스·403통과·0실패·1기존 `[Ignore]`**(직전 404와 동일·`error CS` 0·종료코드 0), 2프로세스 `CLIENT_EXIT=0`·`SERVER_EXIT=0`·`[UNINET-2PROC]` **PASS 8 / FAIL 0**. 와이어·공개 API 계약 변경 없음.

## [2026-11-28]

### Fixed

- **감사 Round 1 — SEC 3건 (보안)**: ① **승인 전 연결이 grace 세션을 소비하던 경로(SEC-001)** — `ResumeSession`의 소비 분기는 새 connId가 "살아 있기만" 하면 세션을 넘겼는데, 재개 요청은 허브 생성자에서 CON-001 승인 **이전**에 도착하므로 미승인 연결이 남의 유예 창을 태우고 소유권까지 가져갈 수 있었다. 이제 `IsApprovedConnection(newConnId)`를 추가로 요구하고, 미승인이면 세션을 보존한 채 재시도 가능한 `SessionNotFound`(+`retryableMs`)를 돌려준다 — 정품 클라이언트는 승인 직후 0.5 s 주기 재전송(REC-001)으로 같은 토큰을 다시 보내므로 정상 재접속은 그대로 수렴하고, 와이어 reason 집합은 불변이다. ② **컬렉션 델타의 신뢰되지 않는 인덱스(SEC-002)** — 배열/`List` 재생기(`Emitter.Collection.cs`)가 와이어 `idx`를 검증 없이 `buf[idx]`/`Insert`/`RemoveAt`에 썼다. 이제 Set/Insert는 `idx <= count`, RemoveAt은 `idx < count`를 요소 읽기 **전에** 검사해 `InvalidDataException`으로 거부하고, 기존 진입 단위 격리(카운터+스로틀)가 그대로 처리한다. ③ **`AttachConnection(null)` NRE(SEC-003)** — 공개 API 계약을 `ArgumentNullException(nameof(channel))`로 명시(부작용 0, 연결 수 변화 없음).
- **감사 Round 1 — ARCH 5건 (구조/동시성)**: ① **ServerRpc `Validate` await 이후 소유권 미검사(ARCH-001, TOCTOU)** — 프레임 도착 시점 검사만 있어 await 중 소유권 이전/해제 시 이전 소유자의 구현이 실행됐다. 생성 코드가 await 뒤에 같은 검사를 한 번 더 하고(동일 거부 카운터·로그 경로), `Validate`가 없는 ServerRpc는 기존 단일 검사 그대로다. ② **씬 로드 송신 실패가 `_pendingScene`을 고착(ARCH-002)** — 전송이 던지면 그 연결의 `PendingScenes` 항목이 남아 `CheckSceneGate`가 영원히 대기 → 이후 모든 전환이 "another transition is in flight"로 거부됐다. 송신을 `SendLoadSceneOrRollback`으로 감싸 실패한 연결만 되돌리고(`LogFault` 기록), 전환 루프 뒤 `CheckSceneGate()` 한 번으로 "기다릴 살아있는 승인 연결이 없는" 경우에 전환이 완료되게 했다. 승인 꼬리(`RunPostApproval`)의 같은 송신도 같은 경로를 쓴다. ③ **접속 실패 후 `IsClient` 잔존(ARCH-003)** — `UniNetManager.ClientAsync` 실패 시 게시했던 `NetworkClient`를 그대로 두어 `IsClient`와 `NetworkBehaviour` 재등록이 "연결된 적 없는 세션"을 살아 있는 것으로 취급했다. 실패 시 `RetireClientRegistrations()` 로 등록 세대를 무효화해 `IsClient` 를 false 로 만들고, 게시된 `NetworkClient` 는 세션 재개·진단을 위해 유지한다(기존 `ClientSessionPurgeTests` 계약). ④ **구독자 예외가 `Update()`를 벗어남(ARCH-004)** — 라이프사이클 이벤트는 계약상 마지막 구독자 예외를 다시 던지므로 스윕/틱 도중 예외가 프레임의 나머지 서버 작업을 건너뛰었다. 서버 갱신을 3단계(① 파괴 스윕 ② 복제 틱 ③ grace·미승인 스윕 + 시간 동기)로 나눠 각각 try/catch 로 격리하고, 실패한 **단계 이름**을 5초 스로틀 `Debug.LogException` 으로 남긴다 — 한 단계가 던져도 뒤 단계는 같은 프레임에 그대로 실행된다(코어의 재던지기 계약은 불변). ⑤ **`UniNetTypeRegistry` 스레드 계약 부재(ARCH-005)** — 정적 핸들러 맵의 계약(등록·조회 모두 메인 스레드, 형제 `UniNetSpawnRegistry`와 같은 무잠금 관례)을 타입 문서에 명시. 동작 변화 없음.
- **감사 Round 1 — PERF 3건 (P2, 와이어·공개 계약 불변)**: ① **단일 객체 복제 수신의 본문 전체 복사(PERF-001)** — 생성 허브의 `__Replicate_*_Requested`가 `r.ReadBytes(r.Remaining).ToArray()`로 페이로드를 한 번 더 복사했다. 프레임 슬라이스(offset/length)만 메인 큐로 넘기고 적용 시점에 `ReadOnlySpan<byte>` 뷰로 제자리 파싱한다(wire 13 배치 경로가 이미 쓰는 소유권 논리 재사용: DRPC는 디스패치마다 새 `ParameterData` 배열을 준다). 유효하지 않은 타입의 `__UniNetApplyDelta`는 계속 방출된다. ② **이동 입력 수신마다 배열 할당(PERF-002)** — `NetworkTransform.RpcSubmitMove`가 입력마다 배열을 만들었다. `INetworkMoveSimulation`에 `AdoptInput(uint, ReadOnlySpan<byte>)`를 **기본 구현**(배열로 복사 후 기존 과부하 호출)으로 추가해 서드파티 엔진은 수정 없이 호환되고, `MoveSimulation`은 span을 제자리 파싱한다(절단 길이는 기존 malformed 카운터 경로로 거부). ③ **배열 델타마다 O(n) 복사 2회(PERF-003)** — 배열 재생기가 매 델타마다 `List`를 새로 만들고 끝에 `ToArray()`를 했다. 길이를 바꾸지 않는 델타는 살아있는 배열을 제자리에서 갱신하고, Insert/RemoveAt/Clear가 나올 때만 `List`로 승격한다(`List` 필드 동작 불변). 길이 보존 배열 델타는 제자리 갱신이라 손상 델타 도중 예외 시 부분 반영될 수 있다(이전 `List` 경로도 비원자적).

### Added

- **`INetworkMoveSimulation.AdoptInput(uint seq, ReadOnlySpan<byte> payload)`** — 프레임 슬라이스를 그대로 넘기는 수신 과부하(기본 구현이 배열로 복사 후 기존 과부하로 위임하므로 기존 커스텀 엔진은 그대로 동작). `MoveSimulation<,>`은 이 경로에서 수신 할당 0.
- **회귀 테스트**: `Sandbox/Assets/Tests/EditMode/AuditRound1RegressionTests.cs`(SEC-001·ARCH-001·ARCH-002·ARCH-004, 픽스처 `Sandbox/Assets/Tests/Fixtures/AuditDeferPlayer.cs` — Validate를 테스트가 풀어 주는 게이트), `AuditRound1CollectionTests.cs`(SEC-002·PERF-003 배열/List 델타 인덱스·제자리 갱신), `MoveSimulationTests` 2종(span 기본 전달자·수신 할당 0), 생성기 호스트 체크 4종(SEC-002 가드 2개·PERF-003 제자리 갱신·PERF-001 슬라이스 수신·ARCH-001 await 이후 재검사 → 68→72).

## [2026-11-10]

### Added

- **구조 리팩터링(동작 무변경)** — `NetworkServer` 3,396→332줄(partial 9 + `LogThrottle`·`WireGate` 협력자·타입/상태 분리),
  `Emitter` 2,035줄→partial 7파일(최대 858줄, 방출 덤프 sha256 `3dd8720a…` 전후 동일).
  `UniNetManager`에서 `UniNetDriver`(MonoBehaviour) 분리(715→571줄). 공개 표면은 `ClearViewerPosition`·`PendingSceneMode` 2건만 internal화(나머지 후보 18개는 샘플·테스트가 실제 사용). ADR-0059.
- **감사 31라운드 — 기준선 전송 배치화**: 후발 접속 캐치업·소유권 재진입·관련성 재진입의 full-state 기준선이 sub-object마다 단건 메시지가 아니라 **wire 13 배치**(~1000B 상한, 조인 1회당 꼬리 플러시 1건)로 전달된다. 대형 월 조인 1회가 한 프레임에 수천 건 메시지·writer 대여·`ToArray` 복사·메인 큐 슬롯을 만들던 문제를 없앤다. **계약**: `IUniNetSystemChannel.SendReplicateBatch`가 이제 델타와 기준선을 모두 나르므로, 커스텀 채널도 wire 13을 반드시 디코드해야 한다(생성 허브는 자동). 테스트 더블 14종의 배치 스텁을 실제 디코더로 교체.
- `UniNetInfo.Version`은 패키지 버전이 아니라 **와이어 포맷 버전**(ADR-0028)임을 주석에 명시 — 0.25.0은 와이어 불변이라 0.24.0 유지(구버전 클라이언트 접속 가능).
- **결정적 시드 퍼징·네트워크 장애 주입 테스트 (감사 검증 계약)**: ① `WireFuzzTests` — 고정 시드(12345)로 시스템 와이어 7/8/10/12/15와 게임 ServerRpc에 무작위/절단 페이로드를 200회씩 주입한다(길이 0~600·0~400). 단언은 "예외 비전파 + 상태 불변 + 보존 법칙(malformed+드롭+구현호출 == 시도수)"이며 드롭도 정상 결과로 취급한다 — 조용한 소실을 잡는 것이 목적이다. ② `ChannelFaultInjectionTests` — 동봉 DLL을 건드리지 않고 기존 `IUniNetSystemChannel` 시임에 **손실(`DropEvery`)·중복(`DuplicateEvery`)·재정렬(`ReversePair`)·지연(`HoldThenFlush`)** 정책을 주입해, 유실된 재개 요청이 재시도 경로를 교착시키지 않는지·중복 소유권/파괴 통보가 멱등인지·재정렬/폐기/지연 뒤에 권위값 재전달로 수렴하는지를 고정한다. 모두 결정적(시드·카운터 기반, 수면·스레드 없음)이며 실패 시 입력 바이트를 hex로 남겨 재현 가능하다. 신규 9종, EditMode 총 381건 중 380 통과·기존 `[Ignore]` 1·실패 0.
- **사전 인증 시스템 와이어 자원 상한 — 감사 1라운드 R1-F01~F04 (ADR-0058)**: 시스템 와이어(7/8/10/12/15)는 CON-001 승인 게이트를 설계상 우회하므로 바깥 자원을 무제한 소비할 수 있던 결함을 네 축에서 봉쇄했다. ① **와이어별 rate cap** — `SystemWireRateLimitPerSecond`(기본 32/s, 0=무제한) 연결당 고정 창, 초과분 조용 드롭 + `SystemWireDrops`/`GetSystemWireDrops(connId)` 집계. ② **파싱 전 형식 상한·잔여 바이트 검사** — `MaxRttReportPayloadBytes`(64)·`MaxSceneLoadedPayloadBytes`(512) 신설, wire 8/12에 기존 wire 7(4096)과 비식한 사전 검사가 없었고 wire 8·12는 소비 후 잔여 바이트 검사도 없었다(게임 RPC의 FR-03 검사와 비식). ③ **사전 인증 로그 경로 제거** — wire 7/8/12의 `catch`가 패킷당 `Debug.LogException`(스택트레이스)을 찍어 미인증 피어가 콘솔을 무제한 유발할 수 있던 경로를 조용 드롭 + `MalformedSystemWireDrops` 카운터로 전환(wire 10의 기존 quiet-drop 선례와 통일). ④ **미승인 씬 보고 선차단** — wire 12가 승인 여부를 메인 스레드에서 사후 검사하지 않고 디스패치 스레드에서 먼저 드롭하고(`UnapprovedSystemWireDrops`), 메인 큐 슬롯을 무제한 소비해 신규 입장을 봉쇄할 수 있던 경로를 줄였다.
- **connId O(1) 인덱스(R1-F04)** — `_connById` 신설로 `OnClientRttReported`·`CaptureSceneLoadGeneration`·`OnClientVersionDeclared`·`FindConnection`이 패킷당 `SnapshotConnections()`(=`lock(_gate)` + `_connections.ToArray()`) 또는 `_gate` 선형 탐색을 하지 않는다. 사전 인증 패킷 한 건의 비용이 O(연결수) 할당·락 경합에서 O(1) 조회로 바뀌었다(반환 계약 동일: 미지·해제 connId는 기존과 같은 null/-1).
- **테스트** — EditMode `PreAuthWireHardeningTests` 6종(rate cap·창 롤오버·RTT 인덱스·큐 드롭 로그 스로틀·거부 로그 집합 상한·조용 드롭 카운터 독립 집계), PlayMode `PortAllocatorTests` 2종(예약 대역 회피·중복 없음), 생성기 헤드리스 방출 단언 4종(게이트 방출·조용 드롭·wire 12 선차단·분기 순서/카운터 도달성) — check 55에서 59로 증가.

### Fixed

- **감사 14라운드 수정**: **전역 레지스트리 락을 쥔 채 전송하던 유예 스윕** — `SweepGraceSessions`가 `_gate` 보유 중 `ReassignOwnership()`을 호출해, 만료된 세션이 많을 때 고아×(승인 연결)만큼의 `SendOwnerUpdate`/`SendOwnershipBaseline` 직렬화·전송이 락 안에서 일어났다. 같은 락을 쓰는 `IsOwner`/`GetOwner`/DRPC 디스패치가 그동안 멈추고, 채널 내부 락과의 상호 대기 위험도 있었다. 스윕은 락 안에서 만료 수집만 하고 재배정은 **락 밖에서** 실행하도록 분리(동작 동일, 락 보유 구간에서 전송 제거).
- **감사 13라운드 수정**: ① **권위 상태 에코 디코드 실패의 무제한 로그** — `Rollback`→`RestoreStateCore`의 catch가 정정 프레임마다 `LogFault`(스택트레이스)를 남겼다. 서버 버전 스큐나 전송 손상이 지속되면 매 정정마다 무기한 반복되므로, 이동 입력 경로와 같은 계약(`MalformedMoveEchoDrops` 카운터 + 첫 1회·5초 스로틀)으로 통일(상태 리셋 동작은 유지). ② `Document/architecture.md`의 `UniNet.Unity` 공개 표면 목록이 실측과 달랐다 — 공개 타입 `NetworkTransform`·`UniNetBootstrap`·`UniNetBlobEnvelope`·`Net`을 추가하고, `internal`인 `UniNetDriver`를 공개 목록에서 제거.
- **감사 11라운드 수정**: 이동 입력 **엔벨로프** 파싱 실패(`NetworkTransform.RpcSubmitMove`)가 패킷당 `LogFault`(스택트레이스)를 남기던 경로를 정리 — `Validate`는 총 길이만 검사하므로 승인된 클라가 내부 길이 프리픽스를 위조해 레이트리밋 상한까지 예외 로그를 유발할 수 있었다. 라운드 10의 payload 경로와 같은 모양으로 `MalformedMoveEnvelopeDrops` 카운터 + 첫 1회·5초 스로틀(`ReportMalformedMoveEnvelope`)을 두되, 엔벨로프 결함과 payload 직렬화 결함이 서로 다른 카운터로 구분되게 유지. SKILL에 이동 입력 결함 관측 계약(카운터 2종·스로틀) 1줄 추가.
- **감사 10라운드 수정**: ① **이동 입력 파싱 실패의 원격 유발 로그** — `MoveSimulation.AdoptInput`의 catch가 패킷마다 `LogFault`(스택트레이스)를 남겼다. seq 가드가 실패 시 `_lastSeenSeq`를 전진시키지 않으므로 악성 클라가 seq만 올려 계속 통과시킬 수 있었고, 게임 ServerRpc 레이트리밋(기본 256/s)이 곧 로그 상한이 되어 다수 연결에서 초당 수만 건의 스택트레이스가 가능했다. `UniNetEnvironment.ReportMalformedMoveInput()`(카운터 `MalformedMoveInputDrops` + 첫 1회·5초 1회 스로틀, 단조 시계)로 대체 — 같은 클래스의 다른 세 경로(사전 인증 와이어·게임 ServerRpc·wire 7 버전 경고)와 계약을 통일. ② SKILL 설치 안내의 잔여 핀 문장을 `#v0.24.0`으로 정정.
- **감사 9라운드 수정**: ① **버전 불일치 경고의 원격 유발 로그 경로** — 핸드셰이크 wire 7의 버전 불일치 경고가 선언마다 무조건 1줄 나가고, 클라이언트가 보낸 버전 문자열을 **살균 없이** 보간해 최대 4096바이트(개행·제어문자 포함)로 로그 위조·플러드가 가능했다. 전용 스로틀(`ShouldLogVersionMismatch`, 발신자당 첫 1회 + 전역 5초 1회, 자체 집합·창)과 `SanitizeLogText`(제어·포맷 문자 치환 + 64자 상한)를 도입하고 생성 코드가 그 경로로만 경고한다. ② **SKILL 설치 핀 드리프트** — 소비자 매뉴얼의 핀이 `#v0.23.0`인데 본문은 0.25.0 계약(ADR-0058 사전 인증 강화)을 서술해, 핀 소비자가 문서가 약속한 보호를 받지 못했다. 핀을 최신 태그 `#v0.24.0`으로 올리고 "0.25.0 항목은 미태깅 개발 상태"임을 명시(태그·푸시는 범위 밖).
- **감사 5라운드 수정 (동작·와이어 불변)**: ① 관련성 overflow 마스크를 **후보가 되는 시점에만** 캡처하도록 지연 — 변경 없는 오브젝트가 매 틱 `Array.Copy`로 아레나를 점유해 고수위가 '관련 오브젝트 수'에 비례하던 것을 '후보 수' 비례로 되돌렸다. ② 하위 64비트 수신자 마스크를 판정 루프에서 **누적**하도록 바꿔 64회 재구성 루프를 삭제(비트 동일, write-only가 된 스크래치 필드도 제거). ③ **`TickReplication` 비재진입 계약**: 훅이나 RPC 핸들러에서 틱을 다시 호출하면 바깥 틱의 아레나 슬라이스가 덮여 예외 없이 다른 연결의 수신자 집합을 읽을 수 있었다 — 이제 `InvalidOperationException`으로 거부하고 `finally`에서 가드를 해제한다(실패 틱 뒤 다음 틱은 정상). 회귀 1건.
- **감사 4라운드 성능 수정 (동작·와이어 불변)**: ① 가시성 패스가 (객체×연결)마다 `_visible`/뷰어 위치/그리드 집합을 3중 재조회하던 것을 **연결당 틱 1회 해석하는 셀 캐시**로 바꿨다(1000객체×200연결이면 20만 회 사전 조회 → 200회). 패스 중 `SetViewerPosition` 갱신은 다음 틱에 반영된다(주석으로 계약화). ② 송신 루프가 후보마다 **전 연결을 순회하며 비트 1개**만 읽던 O(P×C)를, fresh는 마스크 set-bit 열거(인라인+overflow 워드), 지연 항목은 오름차순 `Recipients` 병합 워크로 바꿔 **O(P×R)** 로 줄였다 — 방문 순서가 양쪽 모두 연결 인덱스 오름차순이라 수신자 집합·와이어 순서·배치 분할 지점이 동일하다. ③ 관련성 overflow 마스크를 후보(서브)마다 `ArrayPool` 대여/복사/반환하던 것을 **객체당 1회 캡처 + 큐 잔류분만 지연 소유(전용 복사본 1대여/1반환)** 로 바꿨다 — 공유 아레나는 풀 대상이 아니라 중복 반납 위험이 없고, 큐 항목은 자기 워드를 소유해 무효화 프루닝에서 형제 오염도 사라졌다. 틱 경로 신규 할당 0(스크래치/아레나 재사용).
- **감사 3라운드 잔여(R3-F06·F07·F09)**: ① 연결 스냅숏 발행을 **쓰기 스레드**(attach/롤백/detach 구간 끝)로 옮기고 `SnapshotConnections()`는 발행을 트리거하지 않는 순수 무락 읽기로 만들었다 — 이전에는 coalescing 때문에 '먼저 읽는 스레드'(디스패치 스레드일 수 있음)가 `_gate`를 잡고 O(C) 배열·뷰를 만들었다. ② malformed 게임 ServerRpc 보고를 `ReportMalformedServerRpc(connId, reason)` 하나로 합쳐 카운터 증가와 로그 판정이 **한 호출**에서 일어나게 했다(이전엔 카운터와 로그 판정이 별개 공개 호출이라 한쪽만 부르는 새 경로에서 계약이 조용히 깨질 수 있었다). 널 프레임 드롭도 같은 경로를 타 이제 스로틀 로그 대상이 된다. ③ 옵션→런타임 매핑을 `NetworkServer.ApplyOptions(options)`(서버→옵션 단방향)로 옮기고 `UniNetEndpointOptions.ApplyTo`는 위임만 — 옵션 DTO가 서버 타입을 알던 양방향 의존을 해소. **미적용 신호는 런타임 경고 대신 문서 계약으로 처리**했다: 옵션 없는 서버에서의 1회 경고는 이 저장소의 '테스트는 예상 밖 로그 0' 규약과 충돌해 다수 스위트를 오염시켰으므로, 경고를 제거하고 SKILL/README/changelog에 "Core 호스트는 `ApplyOptions`를 호출해야 한다"를 명시하는 쪽을 택했다(트레이드오프 기록). `InvalidateDeferredRecipient`의 O(D) 전수 프루닝(R3-F04)은 **이연 불가**로 판정: 그 호출들은 살아있는 수신자를 최신 baseline/spawn 으로 대체하며 큐에서 즉시 제거하는 의미라, 드레인 시점으로 미루면 낡은 델타가 새 전체 상태 뒤에 도착해 FR-06 인덱스 연속성이 깨진다.
- **감사 3라운드 수정 (R3-F01·F02·F03)**: ① **유예 세션 묘비 프루닝 도달 불가(원격 유발 무한 성장)** — `SweepGraceSessions`가 `_graceSessions.Count == 0`으로 조기 반환해 바로 아래의 `_closedResumeTokens` 프루닝을 영구히 건너뛰었다. 자발 퇴장은 유예 세션을 만들지 않고 묘비만 추가하므로, 유예를 켠 상용 설정(`SessionGraceSeconds > 0`)에서 접속→퇴장→재접속 반복만으로 세션 토큰 묘비가 회차당 1개씩 누적됐다. 프루닝을 조기 반환 위로 옮겨 규칙은 그대로 두고 도달성만 고쳤으며, `internal` 관측 시임(`ClosedResumeTokenCount`)으로 회귀를 고정했다. ② `ForceSendHeld`가 `IsRelevant` 훅·채널 예외 시 풀 배열(`ReleaseRecipients`)을 반납하지 않던 경로를 `try/finally`로 닫았다. ③ `SnapshotBuffer.TrySample`·`PositionHistory.Sample`이 가장 오래된 샘플부터 선형 스캔하던 것을 이진 탐색으로 교체(단조 시간축 보장 이용, 빈/1샘플/범위 밖/NaN 홀드와 보간 입력 동일). 원격 오브젝트×프레임마다 반복되는 경로라 호출 수가 샘플 수에 비례해 줄었다. 회귀: 묘비 프루닝·두 버퍼 경계+링 랩어라운드 각 1건.
- **감사 2라운드 성능 수정 (R2-F05·F06·F07, 동작 불변)**: ① 지연 큐의 선형 스캔을 제거 — `(NetId, SubId)` 키 인덱스로 `QueueHoldsKey`·`DeferDelta` 조회가 해시 프로브가 되고(과부하 시 틱당 O(P×D) 비교 → O(P)), `InvalidateDeferredRecipient`는 `RemoveAt` 시프트 대신 단일 컴팩팅 패스로 바뀌었다. `_queue`가 FIFO·Seq 정렬·예산 배출·상한을 계속 소유해 병합/강제전송/프루닝 계약은 그대로다. ② 틱 후보 1건당 전역 `_gate` 락(`GetEntry`)을 메인 스레드 전용 무락 조회로 대체 — 후보 수만큼의 락 진입과 DRPC 스레드 경합이 사라진다(공개 `GetEntry`는 락 유지, 후보별 재조회로 틱 중 파괴 드롭 의미 불변). 이 경로는 "등록·파괴는 메인 스레드"라는 기존 계약에 의존한다. ③ 연결 스냅숏 발행을 dirty 플래그로 coalescing — attach·롤백·detach마다 O(C) 배열/뷰를 만들던 것을 다음 읽기 시 1회 발행으로 모았다(불변 배열 계약·어드미션 순서 계약 유지, add→rollback 중간 상태는 오히려 관측 불가). 회귀: 같은 키 3연속 병합·서로 다른 키 Seq 순서 1건.
- **감사 2라운드 수정 — 옵션 매핑 Core 이동·관측 보강**: ① 옵션→런타임 매핑(`ResolveServerOptions`/`ApplyServerOptions`)이 Core 타입 사이인데 Unity 어셈블리에 있던 구조 결함을 해소 — `UniNetEndpointOptions.ApplyTo(NetworkServer)`·`CreateSecureDefaults()`·`HasUnencryptedCredentialPath`를 Core로 옮기고 `UniNetManager`는 위임만 한다. 이제 **엔진 없이 Core만 쓰는 호스트도** 승인자·버전 타임아웃·레이트리밋·페이로드 상한을 옵션에서 그대로 받고, 옵션 추가가 Unity 어셈블리 수정을 강제하지 않는다(기본값은 `Default*` 상수 한 곳에서 두 초기화가 공유). ② 게임 ServerRpc 허브 래퍼가 게이트·try 이전에 `data.Length`를 무조건 역참조하던 것을 형제 시스템 와이어 경로와 통일(`data?.Length ?? 0` + 널 프레임 조용 드롭). ③ `_oversizedRpcDropsByConn`의 삽입(디스패치 스레드)·제거(메인 스레드) 경합으로 죽은 connId 항목이 재삽입되던 경로를 발신 범위 재확인으로 차단. ④ malformed 게임 ServerRpc의 관측 경로 추가 — `ShouldLogMalformedServerRpc(connId, reason)`(발신자·원인별 첫 1회 + 5초 1회, 자체 집합·단조 시계)로 개발자 결함과 공격 트래픽을 구분하고, 생성 catch가 예외 타입을 넘겨 그 판정일 때만 경고를 남긴다(패킷당 로그 금지). ⑤ `MainQueueCapacity`의 0/음수 의미를 문서화(모든 적재 거부 — `MainPumpActionBudget`의 0=무제한과 반대임을 명시, 동작 불변). ⑥ `DroppedMainActions`가 두 원인을 합산하던 것을 문서화하고 **예약 적체 거부 전용 `RejectedAdmissionsOnReserve`** 를 분리. 회귀: Core 직접 호스트 옵션 적용·malformed 로그 스로틀·예약 거부 카운터 분리·방출 래퍼 널 드롭 각 1건.
- **시스템 와이어 id 단일화 + 문서 정합 (R1-F16·F19·F20·F21)**: ① 와이어 id 1~15와 예약 경계 64를 `UniNet.Core.Hosting.UniNetWireIds` 한 곳에 정의하고, 생성기 문자열 템플릿의 40개 리터럴(`SendRPC`·`MethodCallActions.Add`·`MethodDeliveryModes`·`RegisterClient`)과 **런타임 클라이언트 송신 4곳**(`UniNetManager`의 wire 8/12/15, `NetworkClient`의 wire 10) 및 `Fnv1a.MethodId`·`UniNetDispatch`의 경계 비교를 그 상수 참조로 바꿨다 — 한쪽만 바뀌면 컴파일 오류 없이 디스패치가 조용히 어긋나던 드리프트를 제거(와이어 바이트·생성 id 불변). ② `Document/architecture.md`의 Hosting 타입 목록을 실제 파일 기준(27파일·28공개 타입)으로 갱신하고, 「미정 사항」의 어셈블리 구조 문구를 확정(3 asmdef)으로 정정했다. ③ 의존성 규칙 1의 "DRPC/MP를 게임 코드에 노출하지 않는다"를 실제 계약으로 정정 — 공개 API는 MP를 요구하지 않지만 커스텀 직렬화기는 MP의 reader/writer를 직접 쓰며(ADR-0020), Unity 어셈블리는 동봉 DLL을 자동 참조한다. ④ 저장소 루트의 스테일 생성 덤프(`.gendump-fixture.cs`)를 삭제하고, 덤프가 필요할 때의 비커밋 절차를 생성기 테스트 호스트 주석에 남겼다. `UniNetWireIds`는 생성기·런타임 내부용 상수이며 소비자 API가 아니다(ADR-0022 대상 아님 — SKILL 미반영). 회귀: 헤드리스 단언 3종 추가(맨숫자 와이어 패턴 부재 + 상수 참조 15종 이상, 1~15 이름↔번호 표 고정, 런타임 `UniNetSend(<n>,` 리터럴 부재·wire 6 상수 사용, 경계 상수 단일 선언·소비).
- **보안 기본값(secure-by-default) — 감사 1라운드 R1-F22·F23**: ① `MaxConnections` 기본값 0(무제한) → **256**, 신규 `ServerRpcRateLimitPerSecond` 기본 **256**, 신규 `MaxServerRpcPayloadBytes` 기본 **65536**(파싱 전 검사). 전부 `0` = 명시적 무제한 이스케이프를 유지한다. ② **옵션 없는 시작 경로가 상한을 통째로 우회하던 결함** — `ServerAsync`/`HostAsync`의 `options == null` 폴백이 `ListenAsync(port, null)`로 들어가 연결 상한·레이트리밋이 전달되지 않던 것을 안전 기본값 옵션 구성(`ResolveServerOptions`)으로 바꿔 항상 `ListenWithOptionsAsync` 경로를 타게 했다. ③ 게임 ServerRpc의 **과대/파손 페이로드 조용 드롭 + 카운터**(`OversizedServerRpcDrops`·`GetOversizedServerRpcDrops(connId)`·`MalformedServerRpcDrops`) — 이전에는 파싱 실패마다 `Debug.LogException`(스택트레이스)을 남겨 승인된 악성 클라가 콘솔을 무제한 유발할 수 있었다. ④ 자격증명 경로(`ConnectionApprover`)를 쓰면서 `ServerCertificate`가 없으면 서버 시작 시 평문 경고 1회(신규 `UniNetEnvironment.LogWarning` 싱크, Unity 층이 `Debug.LogWarning`으로 배선). 회귀: `SecureDefaultsTests` 6종(옵션 없는 시작 기본값·유한 기본 레이트리밋과 0 이스케이프·연결 상한·과대 페이로드 드롭·malformed 카운터·평문 경고) + 기존 `RpcRateLimitTests` 계약 갱신.
- **수명주기 이벤트 격리 통일(D02)·메인 펌프 유한 예산(D03) — 사용자 승인 결정 이행**: ① `NetworkServer.AllClientsSceneLoaded`를 다른 수명주기 이벤트와 같은 **구독자별 예외 격리** 계약으로 통일했다(`IsolateSubscriberFaults` 공용 헬퍼 추출, `ClientConnected`/`ClientDisconnected`는 기존 rethrow-last 계약 유지). 첫 구독자가 throw해도 뒤 구독자를 실행하고, 마지막 예외만 `LogFault`로 남긴다. 이 이벤트는 `OnClientSceneLoaded`의 `finally`에서 게이트를 평가하므로 **예외가 밖으로 새지 않아** 진행 중이던 `RunPostSceneReady`/`ClientConnected` 예외를 가리지 않는다. ② `UniNetEnvironment.PumpMain`의 전량 드레인 계약을 **호출당 유한 예산**(`MainPumpActionBudget`, 기본 2048, `0`=무제한)으로 바꿨다 — 잔여 작업은 FIFO로 다음 프레임에 이월되고, 펌프 실행 중 콜백의 재호출은 즉시 반환(중첩 드레인 금지)하며, 예약 FIFO는 예산과 무관하게 전량 드레인되어 disconnect·소유권 정리가 지연·유실되지 않는다. `_mainQueueDepth`는 처리한 개수만큼만 감소한다. 회귀: `MainPumpBudgetTests` 4종(예산·FIFO 이월, 재진입 무중첩, 예산 1에서도 예약 전량 드레인, 예외 후 재진입 가드 해제) + `SceneTransitionTests`에 게이트 격리 1종.
- **복제 hot path의 중복 계산·할당 제거 (R1-F10·F11·F12, 동작 불변)**: ① `IsRelevant`가 (객체×연결)마다 스폰 트랜스폼을 다시 읽던 것을 이미 계산된 포즈를 넘기는 오버로드로 바꿨다(3-인자 공개 경로는 그대로 — `BroadcastSpawn`·`RefreshGrid`가 스스로 증명하던 "루프 불변" 성질을 판정 경로에도 적용). ② `BroadcastSpawn`이 수신자마다 동일 스폰 페이로드를 재직렬화하던 것을 소유자/비소유자 **두 변형 1회 인코딩**으로 바꿨다(와이어 바이트 동일). ③ `SnapshotConnections()`가 매 틱 `lock(_gate)` + `_connections.ToArray()`로 새 배열을 만들던 것을 attach/롤백/detach에서만 **불변 스냅숏 재발행**으로 바꿔 읽기 지점을 무락·무할당으로 만들었다(호출 시점 집합 관측 계약·반환 타입 불변). ④ `_pending` 정렬의 캡처 람다를 비캡처 비교자 + 사전 계산 점수로 교체했다. 회귀: `HotPathAllocationTests` 4종(스냅숏 재사용/재발행·포즈 1회 판독·캐치업↔틱 판정 동일·스폰 변형 비트 분리).
- **패키지 0.25.0 · 생성기 0.3.1** — 공개 API 추가이므로 마이너 범위 상향. 와이어 포맷 변경은 없다(기존 클라이언트 업데이트 불필요).
- **로그 스로틀 경화(R1-F05~F08)** — ① 메인 큐 포화 드롭의 `LogFault`를 드롭마다에서 첫 드롭 + 5초 1회로 제한(`ShouldLogMainQueueDrop` internal 시임, `DroppedMainActions` 카운터는 전량 유지) — 원격 플러드가 큐를 포화시키면 프레임당 수만 줄 로그가 나가던 경로를 막았다. ② 거부 로그 스로틀을 용도별로 분리(`ReportServerRpcRejection` = 소유권/게이트, 신설 `ReportRateLimitDrop` = 레이트리밋)해 발신자당 첫 이벤트 하나가 다른 종류의 공격 신호를 가리지 않게 했다. ③ 발신자 집합에 상한(8192)을 두어 프로세스 수명 동안 무한 성장하던 정적 집합을 상한 도달 시 초기화한다. ④ 스로틀 시계를 `DateTime.UtcNow`(비단조)에서 `Stopwatch` 단조 시계로 통일했다(레이트리밋과 같은 기준). API는 추가만 했고 `ResetRejectionLogThrottleForTests` 시그니처는 유지했다.

### Fixed

- **풀 writer 반납 누락 — 송신 경로당 할당 2배 (R1-F09)**: `MessageProtocol`의 `MessageBufferWriter`는 풀 객체이고 `Dispose()`가 대여 버퍼를 반납하는 계약인데, 생성기 방출 15곳(RPC·델타·시스템 와이어·스폰·배치 전부)과 런타임 7곳(`FlushBatch`·`MoveSimulation` 3·`NetworkClient` 재시도·`UniNetManager` 2)이 **한 곳도 반납하지 않았다**. `Create()`+`ToArray()`가 겹쳐 송신 1회당 할당이 2배가 되고 풀이 사실상 무력화되던 것을, 모든 대여를 `try/finally { w.Dispose(); }`로 전환(생성기 템플릿 포함)해 예외 경로에서도 반납하도록 고쳤다 — 대여 22 = 반납 22. 헤드리스 생성기 회귀가 방출된 멤버마다 대여/반납 균형을 단언한다.
- **배치 수신의 배열 4개·엔트리별 복사 제거 (R1-F13)**: 생성 `__ReplicateBatch_Requested`가 엔트리 수만큼 `netIds`·`subIds`·`methodIds`·`payloads` 배열 4개를 할당하고 엔트리마다 `ReadBytes(len).ToArray()`로 복사한 뒤 메인 큐 클로저로 캡처했다(배치 캡 1000B·30Hz에서 연결당 초당 ~1000개 배열). 원본 프레임에 대한 `(offset,length)` 슬라이스 struct 배열 1개 + 원본 참조 캡처로 바꾸고 디코드를 제자리에서 수행한다(프레임 소유권은 DRPC `HubBase`/`ProcedureCallRequestMessage`가 메시지마다 새 배열을 소유 — 재사용 없음 확인). 위조 `count`가 큰 배열을 대여하던 경로도 엔트리 최소 크기(17B) 선검사로 할당 전에 차단한다. 드롭 카운터·엔트리 순서·예외 격리 계약은 그대로이며 EditMode 회귀 1건을 추가했다.
- **`FlushBatch` 반납 (R1-F14)**: 배치 메시지마다 대여한 writer를 `ToArray()` 후 반납한다. writer 재사용은 `MessageBufferWriter`에 공개 `Reset/Clear`가 없어 불가함을 코드 주석으로 남겼다(공개 API 변경 없이 가능한 범위).
- **PlayMode 포트 할당 충돌(사전 존재 결함, R1-F24)** — `TestPortAllocator`가 전송계 고정 멀티캐스트 포트(225.0.0.222:34997) 대역을 할당 공간에 포함하고 테스트들이 port+1/port+2 오프셋으로 바인드해, 해당 슬롯을 받은 테스트가 `SocketException (address already in use)`로 리스닝에 실패했다. 그 결과 무관한 실세션 테스트가 `Welcome 수신` 타임아웃으로 실패했다(관측: 수정 전 3회 연속 각 1건 실패 — `ResumeResultPlayTests`·`NetworkStatsPlayTests`; 로그에 `Bind exception`). 예약 대역(34992/35000/35008)을 인덱스 공간에서 제거하는 전단사 매핑으로 수정하고 회귀 2종을 고정했다. 수정 후 PlayMode 52/52가 2회 연속 통과했다.

## [2026-11-02]

### Added

- **비소유 ServerRpc 발신자 컨텍스트 — RpcSender 주입 (ADR-0056, 0.24.0)**: 상용화 검토 블로커 3번 해소. `RequireOwnership = false` RPC(채팅·상호작용·상점)의 `_Implementation`/`_Validate` 시그니치 끝에 `RpcSender`를 선언하면 생성 dispatch가 전송 계층이 부여한 실제 발신자(connId·IsLocal·PlayerNetId)를 주입한다. 위조 불가 — 와이어 프레임 불변(헤드리스 회귀가 바이트로 고정), 호출부 시그니처 무변경, 선택적 도입(기존 RPC 생성 코드 동일). 진단 UNINET017(선언부에 RpcSender)·UNINET018(Client/Multicast 구현의 RpcSender). 검증: 헤드리스 55/55(주입 4종·진단 2종·와이어 프레임) + Unity EditMode `SenderContextTests` 6종(주입·PlayerNetId·검증 거부·로컬 경로·소유권 직교·무발신자 호환).- **additive 씬 동기화 (ADR-0057, 0.24.0)**: 상용화 검토 블로커 5번(단계 A) 해소. `NetworkServer.LoadSceneAdditive(name)`·`UnloadScene(name)` — 활성 씬 집합(base+additive)·한 번에 한 전환(진행 중 throw)·조인 시퀀스 재생(활성 집합 전체를 모드와 순서대로 전달, 전 보고 전 게임 데이터 유보)·언로드 시 해당 씬 등록 객체 파괴 선행 전파(씬 태그 `RegisterSceneObject(..., sceneName)`)·클라 sceneUnloaded 보고 훅. 와이어 11 `[mode][sceneName]` 확장 — 구버전(≤0.23) 클라는 핸드셰이크 버전 불일치로 거부(마이그레이션 참조). `AwaitingSceneReady` bool → 연결별 `PendingScenes` 집합(계산 속성으로 게이트 14곳 무변경). 리뷰 r1 수정 3건 반영: 항목별 세대 대조(그 씬 송신 이전 캡처 보고만 기각 — 조인 중 새 전환이 세대를 올려도 유효 보고 소진, 스칼라 가드의 영구 교찰 제거)·Replace 수신 시 연결 잔여 대기 항목 소거·해제 알림 예외가 보고를 되살리지 않음(기존 불변식)·additive 씬 빌드 세팅 누락 시 오류 로그+즉시 보고(무침묵 교찰 방지). 검증: 헤드리스 55/55(Replace 경로 전수 포함) + Unity EditMode `SceneAdditiveTests` 13종(모드 방송·동시 전환 거부·언로드 파괴 순서·조인 재생·진행 중 조인·무효 보고 무시·Replace 소거·세대 인터리브 r1-1·SCN-003 유지·Replace 선행 소거·알림 예외 소진 r1-2).

### Changed

- **배치 모델 확정 — 프로세스당 매치 1개 (상용화 검토 문제 4번, 옵션 A)**: `Document/deployment.md`에 매치/오케스트레이션 가이드 추가. 코드 불변 — 다중 인스턴스(스코프)는 실측 요구 확정 시 #5-C(연결별 씬)와 통합 설계로 연기.
- 패키지 0.24.0 · 생성기 0.3.0 ( RpcSender 진단·주입 방출 + 와이어 11 모드 방출 ).

## [2026-10-29]

### Changed

- v0.23.0 배포 준비 재검증 — 제품 기준 `7272d73`의 기존 A/B/C/D CLEAN 원문·실행 metadata·동결 diff/커밋 정합을 확인(사용자 선택: 추가 reviewer 없음). 새 실행 EditMode 330통과/0실패/1기존 Ignore(도구 `uncertain` 그대로), PlayMode 50/50, 생성기 양 경로 각49/49·설치 판정 허미틱4/4·패키지 정적 검사·로컬 Git 신규 설치와 샘플 컴파일 PASS. 증거 `.pi-glla/releases/v0.23.0-20261029/`. README·패키지 문서·소비자 SKILL·[[deployment]] 설치 URL을 `#v0.23.0`으로 통일했다. 제품 코드·동봉 DLL 무변경, 사용자 미커밋 2개 경로는 제외. 원격 게시/공개 URL 설치 결과는 아래에 기록하며, D02/D03 후속 과제는 이번 배포에 포함하지 않는다.
- **v0.23.0 UPM 배포 완료** — 태그 `v0.23.0` → `1d124ec0d639e4e44dabba0b924e146dd8583ac1`, [Release](https://github.com/BIGSUNGG/UniNet/releases/tag/v0.23.0) 게시, [main CI](https://github.com/BIGSUNGG/UniNet/actions/runs/40840129785)·[tag CI](https://github.com/BIGSUNGG/UniNet/actions/runs/40840133181) success. `verify-install-public.sh v0.23.0`으로 실제 공개 Git URL 신규 설치·배포 샘플 컴파일 PASS, lock의 source/URL/commit hash와 설치된 package.json `0.23.0` 일치 확인. 보존 대상 334경로 SHA256 동일. 태그 재지정 없이 후행 docs-only 영수증을 main에 남긴다. 상세 [[deployment]].

## [2026-10-28]

### Fixed

- AUDIT-20261028-F17(P2) — `RegisterDynamicObject`의 자동 소유자 선택이 미승인 transport까지 라운드로빈으로 선택해 승인 참가자에게 스폰한 아바타를 무음 연결이 선점하던 경로를 수정했다. 실제 Core 음성 probe는 미승인만 있을 때 owner1, 승인 conn2 추가 뒤에도 자동 owner1로 실패했다(`evidence/dynamic-owner-before.log`). 이제 `CanReceiveGameData` 후보만 순환하고 적격자가 없으면 0을 유지한다. 명시적 ownerConnId는 신뢰된 서버의 기존 계약대로 존중한다. 동일 probe 0실패 + 실제 Unity 신규 1건(미승인 제외·두 승인자 순환·씬 유보 제외·ready 재개·명시 owner 보존) PASS.
- AUDIT-20261027-F16(P2) — 소비자 SKILL의 `ServerChanged` 구독 예시를 실제 `Action<NetworkServer>`와 맞는 `runtime => …`로 정정했다. 기존 인자 0개 예시는 실제 Core와 컴파일 시 CS1593, 수정 예시는 컴파일/실행 PASS(`evidence/doc-event-before.log`·`doc-event-after.log`). 이벤트 API나 구독자 격리 계약은 변경하지 않았다.

- AUDIT-20261028-F18(P2) — 전체 PlayMode 49/50 실패를 검사해 호스트 파괴 회귀의 잘못된 선행 조건을 확인했다. `IsOwner`는 즉시 적용되는 OwnerUpdate 캐시만 읽으므로, Spawn의 메인 큐 등록 전에 true일 수 있다. 실제 Core 반례에서 파괴 전부터 IsOwnerGate=true·Get=null·owner1이 동시에 성립했다(`evidence/owner-registration-barrier.log`). 테스트가 먼저 실제 클라 등록을 기다린 뒤 파괴하도록 장벽을 추가했다. 기존 파괴 후 GetOwner==0 단언·타임아웃은 완화하지 않았고 제품 코드는 바꾸지 않았다. 이전 안정화의 유사 플레이크 전체가 같은 원인이라는 주장은 하지 않는다. 소비자 API/동작 변화가 없는 테스트 수정이라 README/SKILL 추가 변경은 불필요하다. 수정 후 실제 해당 클래스 **4/4**, 전체 PlayMode **50/50**(`audit-d-play-r1.xml`·`audit-final-play-r2.xml`). 최종 EditMode는 **330통과/0실패/1기존 Ignore**(`audit-final-edit.xml`): 도구의 uncertain 요약을 전체 통과로 바꾸지 않았고, Ignore는 기존 nested 타입 등록 회귀 1건으로 별도 표시한다. 최신 소스/동봉 생성기 각49/49·설치 스크립트 허미틱4/4·패키지 정적 검증 PASS이며, A 커밋의 독립 추출본도 자체 Core/생성기/동봉 DLL로 각49/49를 재확인했다. 원격 설치·CI·2프로세스·인터넷/장기 부하·DTLS 검증은 이번에 수행하지 않았다.

### Changed

- 감사 Unity 집중 검증: `ClientSessionPurgeTests` 3 + `TargetedPersistenceTests` 1 + `CoreInvariantRegressionTests` 16 = EditMode **20/20**, 실제 runtime 드라이버 파괴·Arena 권위 사거리/승인 인구 = PlayMode **3/3**(`Sandbox/Logs/audit-c-edit-r3.xml`·`audit-c-play-r1.xml`, 각 로그 동명). EditMode에서 runtime-only 드라이버의 OnDestroy가 실행되지 않은 초기 실패는 보존하고, 검사를 PlayMode로 이동했다. 저장 회귀는 다른 Editor delay 콜백 전체가 아닌 패키지가 실제 등록한 coalesced 콜백만 실행한다. 전수 스위트·독립 CLEAN·커밋은 별도 게이트다.

## [2026-10-27]

### Fixed

- AUDIT-20261027-F05(P1) — 생성 RPC 배열 수신기가 공격자 지정 `UInt16` 길이만으로 `new T[65535]`를 선할당하던 신뢰 경계를 수정한다(실제 생성 핸들러의 12바이트 위조 헤더 → 263,136바이트 할당 후 실패, `evidence/array-allocation-before.log`). 생성 허브의 private 길이 판독기가 개수를 먼저 읽고 남은 바이트보다 크면 **할당 전에 거부**한다. 최소 요소 크기는 1바이트 이상이다(참조형 null 플래그·기본형·vector·ID 메시지 헤더). 단순 길이 클램프는 금지: 마지막 배열 인자에서는 잘린 입력을 빈/짧은 배열로 받아들이는 새 결함이 생기며, 부모가 실제 드라이버·핸들러의 음성 회귀 2건으로 확인했다(`evidence/array-clamp-rejected.log`, 31/33 예상 실패). 길이 local은 private 판독기 안에 두어 사용자 인자와 충돌시키지 않는다. 정상 와이어·null·empty·65,535 수신은 유지한다. 생성기 0.2.19, 실제 드라이버/핸들러 실행 회귀는 `Tests/UniNet.CodeGenerator.Tests`에 남긴다. 새 보안 회귀·source/bundled 실행 결과는 최종 감사 보고에서 실제 실행본별로 구분한다.
- AUDIT-20261027-F13(P2) — 합법 RPC 인자명과 프로토콜 매개변수·local의 충돌을 제거한다. 실제 driver의 `netId/r/w/server/__n/__i` 재현이 컴파일에 실패했으며, private 인코더·수신기·dispatch는 서수 별칭, 공개 래퍼는 원래 인자명+충돌 시 안전 local을 사용한다. 키워드 인자는 escape를 복원한다. `To`의 연결 인자명은 payload `connId`와 겹칠 때만 `__` 접두로 분리한다. source helper의 interpolation 누락과 소유자 fixture 전제를 부모가 추가 수정했고, 실제 컴파일·named argument·송수신/targeting **45/45**를 확인했다(`evidence/packet-a-hygiene-source-r2.log`). source/bundled 최종 재검증은 별도 기록한다.
- AUDIT-20261027-F14(P3) — README RPC 종류 첫 항목의 ‘per-client targeting 미구현’ 잔재를 실제 `To`/`ToOwner` 지원 계약과 일치시킨다.
- AUDIT-20261027-F04(P2) — `Package/tools/verify-install.sh`가 `set -e` 때문에 Unity 비정상 종료 시 종료코드 수집(`EXIT=$?`)·FAIL 요약·상세 로그 경로 안내에 도달하지 못하던 결함 수정(`EXIT=0` 초기화 + `|| EXIT=$?` 가드). 신규 hermetic 회귀 `Tests/PackageTools/run-tests.sh` — 실제 스크립트의 Unity 호출+결과 판정 블록을 앵커로 그대로 추출해 `set -euo pipefail` 하에서 구동(재모델링 아님): fake Unity exit 23→FAIL+상세로그+exit 1, exit 0 정상→PASS, exit 0+컴파일 에러→FAIL, com.ds.uninet 흔적 없음→FAIL. 실제 Unity·git clone·네트워크·기존 자산 미사용, 임시 경로만 사용. `.github/workflows/upm.yml` validate에 무Unity 회귀로 필수 연결. 실제 public install 검증은 미실행(부모 담당).
- AUDIT-20261027-F01(P3) — `AGENTS.md` '프로젝트 사실'의 구현 상태 오술(기능 코드 미착수·어셈블리/참조 방식 미정)을 현재 사실로 정정: Package/Runtime 하위 UniNet.Core(엔진 무의존)·UniNet.Unity·UniNet.Unity.Editor 3 asmdef + `Package/Runtime/Dependencies` 동봉 의존 DLL + `CodeGenerator/` UniNet.CodeGenerator analyzer(패키지에 DLL 동봉), 검증 상태는 [[overview]]·[[architecture]] 참조. 원칙·질문·리뷰 규칙은 불변 — 하네스 규칙 변경이 아닌 상태 사실 정정임을 [[harness]] 제약/비고에 기록. 과거 ADR은 수정하지 않음.
- AUDIT-20261027-F11(P1) — deferred full 병합의 두 결함을 수정한다(실제 Core probe 재현 `.pi-glla/audit-loop/evidence/core-invariants-before-validated.log`). (1) 병합 불가(직렬화 장애·양뷰 정상 빈 재작성) 시 구 keep-BOTH 폴백이 매 틱 같은 키 항목을 추가해 `MaxDeferredDeltas` 상한을 우회했다(양측 실패 12틱 cap2에서 큐 12). 이제 Seq가 오래된 원본을 예산 무시 신뢰 배치로 실제 강제 배출하고 최신 원본만 큐에 보존 — 큐는 항상 키당 1항목, 키별 와이어 순서는 seq 단조, 드롭 없음. (2) `CoalesceIntoHeld`가 부분 성공을 성공으로 치부했다(owner `WriteFull` 실패/others 성공 시 낡은 owner 페이로드 유지 + 새 owner 델타 폐기 → owner 수신 그룹이 권위값 12에서 1에 갇힘). 이제 어느 한 뷰라도 장애면 병합 전체 무효(원자적 치환), 정상 조건상 빈 뷰는 실패 아님. 배출 수신자 의미는 현재 송신 루프와 동일(안정 ID·비트·relevancy/owner/승인/씬준비·64명 초과 pooled). 회귀: `CoreInvariantRegressionTests`(EditMode, 감사 probe 동일 픽스처 — 실제 `TickReplication`·제어 `WriteFull` 장애).
- AUDIT-20261027-F12(P1) — 메인 큐 포화 시 `DetachConnection` cleanup 유실(dead owner·플레이어 매핑·연기 수신자·씬 준비·`ClientDisconnected` 콜백 영구 누락)을 수정한다. `UniNetEnvironment.TryQueueOnMain`(신규 공개, 명시적 수락/거부)을 도입하고, 수락된 연결의 일회성 detach cleanup은 일반 큐 거부 시에만 예약 FIFO(`QueueReservedOnMain` internal + `ReservedCleanupCount`/`ReservedCleanupDrainedCount` 관측)로 보장·`PumpMain`이 일반 큐 후 전량 드레인. 일반 큐 포화 OR 예약 정리 적체 중 `AttachConnection`은 0 반환 + 등록 완전 롤백(승인 인덱스·채널 ID·실제 hub disconnect)으로 신규 입장을 실제 거부 — 총 상한 = 일반 cap + 적체 시작 시 이미 수락된 집단의 일회성 cleanup. 초안의 ‘일반 큐만 확인’은 정상 작업 예외+접속 반복에서 예약 12개 증가 반례를 남겼으므로, 일반 큐에 빈자리가 나도 예약이 남으면 입장을 막는다. 승인 해제/콜백 디스패치/판정의 예약 실패도 가시화(해제 경로는 승인 원복 후 선언 타임아웃 스윕 소관). 인라인 콜백·무한 재시도·블로킹·용량 무조건 확대 없음. 와이어·버전 불변. 실제 Unity `CoreInvariantRegressionTests` 15/15 PASS(2026-10-27T070203283Z): 66연결/수신자 변화·원본 reliable 레인·실제 생성 FastArray 재생·중간 flush 예외의 풀 소유권·메인 스레드/FIFO/유예 재부착·반복 churn. 앞선 70/70에는 invalid 33자리 GUID로 새 클래스가 누락됐으므로 그 결과를 새 회귀 통과로 세지 않는다.
- AUDIT-20261027-F15(P1) — 예산 연기 뒤 우선순위 상승으로 새 delta2가 이전 delta1보다 먼저 전송돼 정상 ReliableOrdered에서도 값1로 영구 역행하는 실제 Core 반례를 수정했다(`evidence/core-priority-before.log`). 같은 키의 연기/새 후보에 그룹 최대 유효 우선순위를 적용한 뒤 Seq로 정렬한다(키 쌍에만 Seq를 특례 적용하는 비추이적 비교 금지). scratch 사전은 연기 키 수에 제한·재사용, 연기 없는 정상 틱은 추가 순회 없음. 증가/감소+다른 키 혼합 2개 회귀가 위15/15에 포함된다.
- AUDIT-20261027-F06(P1) — 클라 세대 교체·정지의 동적 미러 처리를 역할 인식으로 수정한다(`Package/Runtime/UniNet.Unity/UniNetManager.cs`). `ClientAsync`(및 `ReconnectAsync` 내부 경로)는 신규 클라 세대로 스왑하기 **직전** 이전 세대의 클라 전용 동적 미러를 제거한다 — 잔존 미러가 캐시한 동적 netId 때문에 새 세대 씬 등록에서 건너뛰어지고, 재활용 netId 캐치업 스폰이 옆에 유령 인스턴스를 하나 더 만들던 것(이중 조인·오소유 읽기)을 차단. `ClientStop`은 이제 서버 원본은 살리고 미러만 파괴한다 — 서버가 살아있는 호스트에서 무차별 스윕이 권위 원본·등록 엔트리까지 파괴하던 것을 수정. 원본 판정은 netId 단독 금지(재활용 ID가 다른 컴포넌트/GameObject를 가리킬 수 있음): **살아있는 서버 엔트리의 인스턴스 컴포넌트/GameObject 정체성 대조**로만 보존을 결정한다. 다중 컴포넌트 동일 GameObject는 1회만 파괴, 지연 Destroy의 파괴 콜백은 등록 해제에 관여하지 않으므로(어떤 파괴 경로도 netId로 Unregister하지 않음) 세대 교체 뒤 늦은 파괴가 새 레지스트리를 지우지 않는다. `ServerStop`/`ServerStopAsync`의 서버 동적 제거는 불변. 회귀: `ClientSessionPurgeTests`(EditMode) — 실제 public `ClientAsync`/`ReconnectAsync` 경계(유한 접속 실패 셋업), 실제 스폰 후 세대 교체에서 라이브 인스턴스 1개, 호스트 ClientStop 원본·엔트리 보존·ServerStop 제거, 재활용 netId·다중 컴포넌트 통제. 실제 드라이버 수명은 별도 PlayMode 회귀(F08)다.
- AUDIT-20261027-F07(P1) — spawnable 프리팹 자동 각인(`StampPrefabs`)·베이크 테이블(`BakeTable`)이 전역 `AssetDatabase.SaveAssets`로 무관한 사용자 dirty 자산까지 저장하던 것을 수정한다(`Package/Runtime/UniNet.Unity.Editor/NetworkSpawnablePostprocessor.cs`). import 콜백 밖 1틱 지연은 유지하되 저장은 **이 연산이 소유한 자산만** — Unity 6 표적 저장 `AssetDatabase.SaveAssetIfDirty(자산)`로 스탬프 프리팹·테이블별 지속하고 지연 저장들은 하나의 delayCall로 병합(coalesced)한다. 테이블 동기 in-memory 사용(Lookup 즉시)은 불변, 파괴/삭제된 대상은 안전 스킵(전역 폴백 없음). 회귀: `TargetedPersistenceTests`(EditMode) — 별도 생성한 센티널 자산 초기 저장 후 dirty 수정 → 실제 stamp/bake → delay 실행 → 센티널 여전히 dirty·디스크 바이트 불변 + 자기 자산(프리팹·테이블) 지속 확인, 정리 후 기존 베이크 테이블 바이트 복원 단언. 테스트 자체는 SaveAssets를 호출하지 않는다.
- AUDIT-20261027-F08(P2) — 숨은 드라이버 `UniNetDriver` 재생성 시 `SceneManager.sceneLoaded` 중복 구독을 수정한다. `Ensure`의 구독을 실제 드라이버 수명과 짝지어 `OnDestroy`에서 대칭 해제(+ 스테일 `_instance` 정리) — 파괴→재생성 주기마다 위임이 누적되어 등록 실행·씬 레디 보고가 중복되던 것을 차단. `Ensure` 멱등성은 불변. 회귀: `DriverLifetimePlayTests.실제_driver_파괴와_재생성은_sceneLoaded_구독을_누적하지_않는다`(PlayMode의 실제 GO 파괴/재생성 + SceneManager 이벤트 백킹 필드 위임 수 대조·테스트 후 원상 복구; EnterPlayMode/전역 설정 미변경).
- AUDIT-20261027-F09(P2) — Arena 발사 권위 결함을 수정한다(사용자 승인 예외 파일 `Sandbox/Assets/Scripts/Arena/ArenaPlayer.cs`). 검증은 성분별 유효성(≤1·유한)만 검사했고 서버 히트 계산은 단위 벡터를 가정해, (1,1) 입력이 설정 사거리의 sqrt(2) 배(≈56.6 유닛) 위치까지 명중할 수 있었다. 서버 구현부가 0이 아닌 방향을 **정규화**해 클라가 보낸 크기로 권위 사거리를 확장할 수 없게 하고, 검증에서는 0벡터·비유한값을 거부한다(0벡터는 탄약·쿨다운 미소모). 회귀: `ArenaFireAuthorityTests`(PlayMode) — 실제 `TryFire`→생성 ServerRpc 경로로 대각선 사거리 밖 HP 불변·사거리 내 명중(양성 대조)·0벡터 거부·쿨다운 중 탄약 보존. 표적은 원거리(±18 아레나 밖) 좌표 + 시뮬레이션 비활성로 트랜스폼과 시뮬 좌표를 일치시켜 주변 충돌을 차단했다.
- AUDIT-20261027-F10(P2) — Arena 인구 관리 폴링이 미승인 연결까지 세던 것을 수정한다(사용자 승인 예외 파일 `Sandbox/Assets/Scripts/Arena/ArenaBootstrap.cs`). `ManagePlayers`가 라우 트랜스포트 연결 수 대신 **승인된 참가자 수**(`!Disconnected && VersionApproved` — 승인 인구 기준; 씬 준비 전 발화가 유보되는 `ClientConnected`와 발화 시점까지 동일하다는 뜻은 아님)로 아바타 수를 맞춘다 — 인증/버전 선언 전 무음 연결이 아바타 생성·기존 플레이어 잉여 파괴를 유발하던 게이트 우회를 제거. 승인됐지만 씬 홀드 중(AwaitingSceneReady)인 연결은 기존 아바타를 유지(씬 전환 중 중복 생성/파괴 없음 — 이유 없이 씬레디를 요구하지 않는다). 회귀: `ArenaApprovalPopulationTests`(PlayMode) — 실제 `ManagePlayers` 호출로 무음 미승인 연결 아바타 증감 0, 실제 버전/게임 승인 경로 통과 후 생성+`SetPlayerObject` 매핑, 추가 미승인 연결에서도 아바타 1 유지. 테스트 프리팹은 기존 in-memory 경로만 사용.

### Changed

- AUDIT-20261027-F02/F03(P2/P3) — 소비자 매뉴얼 `skills/uninet/SKILL.md`의 컬렉션 RPC 미지원 오술 2곳(잘못된 사용 패턴 목록·Known Limitations)을 현행 계약(1차원 `T[]`/`List<T>` 지원·65,535 상한·중첩 미지원)에 맞게 정정하고, 컴파일 타임 진단 표에 UNINET016(제네릭 NetworkBehaviour 미지원 — 유니티 컴포넌트로 부착 불가, 닫힌 비제네릭 파생 타입 선언으로 해결) 정의·대응 추가. 소비자 문서는 영문 유지.
- 문서 동기화 — README(컬렉션 RPC 수신 선할당 경계 문장)·`Package/CHANGELOG.md`(0.23.0 Fixed에 0.2.19 수신 경계·설치 검증 스크립트 수정)·[[features/monobehaviour-rpc-replicate]](컬렉션 파라미터 계약 정정·수신 경계)·[[migration-v0-23]](생성기 행 0.2.19·동작 변경 2항 수신 경계)을 필요한 만큼만 갱신. 패키지 버전 0.23.0·태그 불변, 과거 0.2.18 수행 증거는 새 버전으로 일괄 치환하지 않음.

## [2026-10-26]

### Added

- v0.23.0 버전 전환·검증 — `Package/package.json` 0.23.0·`UniNetInfo.Version` 0.23.0(핸드셰이크 기본 버전 상승 — ADR-0028 관례)·생성기 0.2.18(동봉 analyzer 재빌드 sha 3ba4a4f3…). [[migration-v0-23]] 신규(와이어 불변·동작 변경 6건·관측 지점·배포 순서). 통합 검증: EditMode 연속 2회 310/0/1·PlayMode 47/47·headless 양경로 19/19·기존 사용자 자산 61파일 무변경 대조. 기존 결함 2건 판별 — 점프 착지 프레임 상한(기준점 HEAD에서 재현되는 사전 존재 하네스 예산 결함, 6000 상향 수리), 파괴 정리 1회 실패(기준점·재실행 통과 — 타이밍 플레이크, 근본 원인 미특정 기록). 원시 증거 `.pi-subagents/artifacts/v0-23-stabilization/`.

- v0.23.0 FR-06 — 의미 보존형 유한 복제 적체 + 명시적 초과 처리: 지속 과부하(생성량>예산)에서 예산 초과 델타가 `DeferDelta` 큐에 시간에 비례해 무한 축적되던 것(연구 재현: 120틱 → DeferredSendCount=120)을, 같은 (NetId, SubId)의 기존 연기 항목을 **최신 권위 전체 상태(TryWriteFull 재사용)**로 대체 병합해 큐를 키 수에 묶는다. 전체 상태 페이로드는 수신 적용기가 임의 이전 상태에서 수렴시키므로 의미가 보존되며(FastArray op(tag-0)도 최신 full(tag-1) 치환 — FR-02와 동일 원칙), Seq·EnqueuedAt·수신자 비트는 유지돼 공정 순서·기아 부스트·무손실이 그대로다. 병합 실패(직렬화 장애·전 필드 조건 은닉) 시 둘 다 유지(무손실 폴백). 큐 상한 `MaxDeferredDeltas`(기본 1024 — 병합 후 큐는 고유 서브 키 수에 비례하므로 1024 동시 기아 서브는 이미 병리 상태, 풀 상태 평균 <1KB로 수 MB 미만 메모리 상한) 도달 시 초과 후보는 **강제 송신**(예산 초과 단일 델타 반전송 선례 재사용)되고 `DeferredForcedSendCount`로 관측된다 — 드롭이 아니므로 조용한 누락이 없고 버스트 후 큐는 상한 이하로 드레인된다. 연결 종료를 택하지 않은 이유: 큐는 서버 전역(다수신자 공유)이라 '해당 연결'이 정의되지 않는다. 휴면 보류 항목은 기존 계약 그대로 유지(휴면 중 생산 중단으로 객체 수에 유한). 메인 큐 `UniNetEnvironment.MainQueue`에 유한 상한 `MainQueueCapacity`(기본 65536) 추가 — 초과 적재는 드롭되지만 `LogFault` 예외 노출+`DroppedMainActions` 카운터로 명시적(예외 throw는 네트워크 디스패치 스레드를 죽이므로 최소 파괴 명시 실패 선택), `PumpMain` 전량 드레인 계약은 불변. 수신 측 생성 디스패치(배치 per-entry, 개별 RPC)의 슬롯 부재/미등록 methodId 조용 skip을 `DroppedReplicateEntries` 카운터로 관측(생성기 변경 — 동봉 analyzer DLL 재빌드 필요). 신규 관측: `NetworkServer.DeferredCoalescedCount`·`DeferredForcedSendCount`, `UniNetEnvironment.DroppedMainActions`·`DroppedReplicateEntries`. 회귀: `DeferredBacklogTests` 4종(120틱 과부하 큐 상한·최신 수렴, FastArray 최신 전체 수렴, 상한 초과 강제 송신 명시성, 메인 큐 상한 초과 관측) — **검증 완료**: EditMode 전수(연속 2회 310/0/1)·집중 ReplicationDeliveryBatchTests 10/10.

- v0.23.0 FR-05 — 위치 일치 ack의 권위 TState 리컨사일: ack 수신 시 예측 위치가 `RollbackThresholdSq` 이내면 `DiscardThrough`만 하고 반환해, 위치가 같아도 게임 상태(쿨다운·속도·이동 모드)가 서버와 어긋난 채 남던 경로(연구 문서 FR-05 반례: 클라 쿨다운 0.983 vs 서버 0.000)를 수정했다. 신규 인터페이스 진입점 `INetworkMoveSimulation.ReconcileState(ackSeq, serverState, …)`(DIM 기본 no-op false — 커스텀 구현 게임 무변경, `DropPendingHistory` 선례)가 히스토리 링에 기록된 해당 seq의 상태 스냅샷(링에 TState 열 추가, 재생·Compaction 시 갱신)을 서버 echo와 바이트 비교해, 다를 때만 상태 복원+미확인 입력 재생(기존 `Rollback` 재생 의미 그대로: oldest-first·스냅샷 갱신·Compact)을 수행한다. 일치 ack의 비용은 스냅샷 직렬화 1회+비교(재생 0)이고, 링 밖 ack는 무행동(하드스냅 경로 소관). 와이어·복제 필드(`_ackState`/`_ackSeq` 순서·OwnerOnly)·사망 게이트(TrackGateEdge)·소유권 epoch·텔레포트 재앵커 계약 불변. 회귀: `MoveSimulationTests` 4종(엔진: 권위 상태 복원·일치 시 무비용·미확인 입력 재생 후 정정 궤적·링 밖 무시) + `NetworkTransformComponentTests` 신규 2종(실제 컴포넌트: 재현 보정·무재시뮬 대조) — **검증 완료**: EditMode 전수(연속 2회 310/0/1)·집중 ReplicationDeliveryBatchTests 10/10.
- v0.23.0 FR-02 — 비신뢰(Unreliable) 스트림 이동 중 유실 수렴: 스냅샷이 델타 생산 즉시 전진하므로 유실된 필드의 비트는 이후 델타에 재등장하지 않고, 기존 정지 재전송(0.25s 퀴에센스)은 서브 전체가 조용해질 때만 발동했다. 이제 Unreliable 서브가 델타를 계속 생산하는 동안에도 `UnreliableBaselineIntervalSeconds`(1.0s)마다 현재 풀 상태를 신뢰 배치로 재전송한다(NGO axial-frame 방향, 수신 ack·와이어 변경 없음). 수신자는 어떤 델타를 잃어도 한 간격 내 최신 권위 상태로 수렴하며, FastArray 컬렉션은 op 델타(tag-0) 재생이 아닌 최신 전체(tag-1) 치환으로만 수렴한다. 정지 재전송·배칭·채널 예산 계약은 불변(기준선도 일반 후보처럼 예산 소비·분할·연기 대상, 연기 시 기아 부스트로 순차 전달). 회귀: `ReplicationDeliveryBatchTests` 유실 수렴 2종(유실 필드+60Hz 지속 변경, FastArray op 유실 전체 치환) — **검증 완료**: EditMode 전수(연속 2회 310/0/1)·집중 ReplicationDeliveryBatchTests 10/10.
- v0.23.0 FR-04 — AOI 재진입 스폰 형식 기준선의 기존 인스턴스 적용: 동적 객체 재진입 시 서버가 재전송하는 스폰 메시지가 클라에 이미 인스턴스가 있으면 무시되던 것을, `UniNetSpawn.Apply`가 ‘신규 인스턴스 생성’과 ‘기존 인스턴스 기준선 갱신’을 분기하도록 수정. 순수 클라는 기존 인스턴스의 트랜스폼+서브별 전체 상태(InitialOnly·RepNotify 포함, 첫 스폰과 동일 계약)를 갱신하고, 호스트(서버 엔트리 존재) 중복은 기존대로 서버 원본 불변. 슬롯 구성·typeKeys 불일치 시 거부(로그)·기존 값 보존, SubId 슬롯·owner-before-state·이탈 시 클라 객체 유지 정책·씬 객체(스폰 메시지 경로 아님) 무영향 유지. 회귀: `AoiReentryBaselineTests` 3종(갱신·무재생성·슬롯 유지, 호스트 무간섭, 불일치 거부) — **검증 완료**: EditMode 전수(연속 2회 310/0/1)·집중 ReplicationDeliveryBatchTests 10/10.
- v0.23.0 FR-01/03 Unity 회귀 — `CollectionRpcBoundaryTests`(nonempty List+후속인자 와이어/왕복, 잘림·미소비 bytes 구현 미호출, 배열·List 65535/65536), `ServerSendGateTests`(승인대기/씬대기 방송·To·멀티캐스트 송신 0·리플레이 없음·Welcome 정상, no-scene 승인 양성, ready 후 복귀), 픽스처 `Gen005CollectionRpcObject`. 기존 `GeneratorTypeSupportTests` T4(List<Vector3> 왕복)의 Ignore를 제거해 실제 등록 경로로 복구(실패 원인은 FR-03 수신 List 버그였다). **검증 완료**: EditMode 전수 310 통과/0 실패/1 스킵(연속 2회)·PlayMode 전수 47/47·집중 ServerSendGateTests 3/3.
- v0.23.0 FR-07 — 생성기 headless 회귀 호스트 `Tests/UniNet.CodeGenerator.Tests`(net10.0, 테스트 프레임워크 없음): 실제 UniNet.Core 소스·MessageProtocol DLL·최소 UnityEngine/UniNet.Unity shim 컴파일에 `RunGeneratorsAndUpdateCompilation`로 생성 코드 진단·컴파일을 검증하고, 생성된 어셈블리를 적재해 실제 생성 송신/코덱을 실행 단언한다(FR-03 컬렉션 왕복·65535/65536·잘림/미소비 bytes, FR-01 송신 게이트). 생성기 DLL을 인자로 받아 source-built/동봉 analyzer 두 경로를 별도 프로세스로 검증한다. `upm.yml` validate에 setup-dotnet + 소스 빌드 + 두 경로 headless 회귀를 필수 검사로 연결(update-dlls.sh는 로컬 전용 유지). **검증 완료**: 동일 명령(소스 빌드 + 두 경로 headless 회귀) 로컬 통과 — 생성기 0.2.18 DLL(sha 3ba4a4f3…)로 재확인.

### Fixed

- FR-07 — `UniNetCodeGenerator.cs` 병합 잔재(빈 문자열 리터럴 잔존으로 CS1010/CS1002) 제거. source-output pipeline 복구(파일 dump/절대경로 부수효과 없음, Roslyn 4.3/netstandard2.0 유지).
- FR-01 — 생성 방송 ClientRpc·To/ToOwner·Multicast 3개 송신 경로가 `!Disconnected && VersionApproved && !AwaitingSceneReady`에서만 송신한다. 생성 코드가 internal 필드에 직접 접근할 수 없으므로 `NetworkServer.ServerConnection.CanReceiveGameData` 공개 읽기전용 판정을 공통 경계로 추가하고, `IsClientSceneReady`(진행 중 씬 전환 보고 집합)를 게이트에 사용하지 않는다(씬 전환 이력 없는 승인 연결은 정상 송신). 승인/ready 전 즉시 드롭·큐/리플레이 금지, 멀티캐스트 로컬 실행·시스템 핸드셰이크는 기존 계약 유지.
- FR-03 — RPC 인자 List 수신이 `new List<T>(UInt16 접두어)` capacity를 Count로 오인해 0개만 소비·후속 인자 어긋나던 버그를 길이만큼 Add하도록 수정. 배열/List 송신 65536 초과 시 직렬화 전 `ArgumentException` 명시 거부(자른 직렬화 금지). 생성 디코드는 프레임이 [netId][subId][인자]와 정확히 일치하는지 남은 bytes로 검증해 잘린/부정확한 페이로드가 game implementation을 호출하지 못하게 했다(리더 오버리드는 기존 핸들러 경계 예외 격리 유지). null/empty·스칼라 와이어·FastArray 복제 코덱은 불변.
- 파서(생성기) — 지원 불가 RPC 인자(예: `List<List<int>>`)를 UNINET002로 보고만 하고 계속 emit하다가 `EmitArgRead`에서 예외로 생성기가 크래시(CS8785)하고 진단까지 삼키던 결함을, Replicated 필드 경로와 같은 Report 후 해당 RPC만 skip으로 수정. 이제 사용자에게 UNINET002가 다시 보이고 나머지 타입의 생성은 계속된다(부모가 headless 음성 프로브로 확인 — `Tests/UniNet.CodeGenerator.Tests` negative pass).

### Changed

- 하네스: Unity 에디터 연동 도구 제거 — Sandbox·Builds 2Proc 세 프로젝트의 패키지 매니페스트·잠금 파일·패키지 캐시와 pi 하네스의 에디터 연동 서버 등록을 정리했다. Unity 관련 작업(테스트·빌드·자동화)은 Unity CLI(배치 모드)로 일원화하고 [[harness]] "Unity 작업 수단" 절과 `AGENTS.md` 프로젝트 사실에 규칙을 신실했다. ADR-0055.

## [2026-10-23]

### Added

- [[research/unity-server-functional-review]] — v0.22.0 내부 기능 검토 후 Mirror·FishNet·NGO 2.4.4·Fusion 2 공식 본문 17개로 재검토. 승인 전 서버발 게임 RPC·비신뢰 필드 유실 복구·RPC List/길이 경계·예산 적체의 격리 반례, 동적 재진입/상태 전용 리컨사일 정적 경로, 생성기 소스 CS1010/CS1002와 Ignore 테스트 공백을 구분해 기록. 장르별 선택 기능과 상위 서비스 영역을 분리. **검토 결과이며 구현·해결·배포 완료 아님**.

### Changed

- INDEX·overview·기존 감사/비교 문서에 최신 검토 진입점을 추가. 기존 감사의 CLOSED는 과거 계약 마감으로 보존하고 2026-09 비교표의 낡은 미구현/기본 암호화 주장을 현재 판정에서 제외.
- 제품 코드·기존 테스트·공개 API·게임 자산·패키지 버전·README·소비자 SKILL은 변경하지 않음. 회귀 수정은 별도 승인/구현 작업이며, 이번 실행은 무시되는 하네스 산출물의 제한된 반례 재현이다.
- 하네스 자동 포맷이 기존 감사 대장의 Release URL을 Markdown 자동링크로 정리했다. 표의 의미·CLOSED 상태·커밋/태그/URL 값은 불변이다.

## [2026-10-22]

### Added (TRS-001 — NetworkTransform 지속 회전·스케일 동기화, v0.21.0)

- NetworkTransform의 지속 복제 필드가 위치 XYZ뿐 — 회전은 스폰 1회 후 동결(포탑·차량 미지원), 스케일은 와이어 부재, 후발 합류도 동결(decisions/0013이 예고한 확장 트리거 충족). 추가: `SyncRotation`/`SyncScale` 옵트인 플래그(기본 false — 기존 게임 무변경), [Replicated(Notify)] 필드 7개(쿼터니언 4 비압축+스케일 3 즉시), 서버 샘플링, 리모트 SnapshotBuffer+SlerpQ 보간(각변위 스냅 — EMA 웜업 게이트, 계획식의 각도 바닥 재사용 오판 방지), `SetNetworkRotation` 신설(위치 무접촉). 오너·리모트 적용+서버 무시(회전은 예측 대상 아님). 후발 합류는 스폰 상태가 현시점 회전을 전파해 자동 연결. Awake 무조건 스폰 변환 시드. 생성기 무변경([Replicated] 범용 순회). 검증: EditMode 282/282(job `f7a8a607`)·PlayMode 47/47(job `5911c0bc`) — 신규 NetworkTransformRotationScaleTests T1~T9. ADR-0054. 리뷰 r33 ISSUES(테스트 보강 4건)→r34 잔존 1건 해소. 계획 `.pi-subagents/artifacts/commercial-netcode/trs001-plan.md`.

### Added (TIM-001 — 서버 시간 동기화 계약 정립, v0.20.0)

- 감사 TIM-001의 "편도 보정 부재+클램프로 시간 진행 정지" 추정을 분석: **영구 정지는 기각**(오프셋은 읽기 사이 조각상수 — 진행률 항상 1, 클램프 개입은 감소폭>경과시간 순간 한정으로 정지 ≤ EMA 스텝), **상시 편도 바이어스는 확정**(RTT/2 보정 없음 — 클라 Now 오차 ≤ s2c). 계약을 `UniNetTime` XML에 명시하고 결정론적 계약/측정 테스트 T1~T5 추가(가짜 클럭 주입 — 감소 단조·Σ 유계·EMA 수렴·서버 무시·히트 바이어스 측정 `[TIM-001] bias=50ms→오차 50ms`). **코드 로직 무변경** — Phase B(RTT/2 보정)는 T5 측정으로 게이트하는 별도 항목. ADR-0053. 리뷰 r32 CLEAN. 계획 `.pi-subagents/artifacts/commercial-netcode/tim001-plan.md`.

### Added (INSTALL-001 — 공개 UPM 태그 설치·컴파일 게이트, 도구 전용)

- `Package/tools/verify-install-public.sh` 신설 — 푸시된 공개 태그를 신규 Unity 프로젝트에 소비자 URL(`github.com/BIGSUNGG/UniNet.git?path=/Package#TAG`)로 설치·임포트·샘플 컴파일까지 검증하는 반복 가능한 게이트(기존 verify-install.sh는 로컬 clone/file URL만 검증). 판정 강화: packages-lock.json에 git 소스 기록 단언(file:// 폴백 오판 차단), 실행 전 `git ls-remote` 원격 태그 확인, PackageCache에서 샘플 추출(태그가 배포한 내용 그대로 검증). 태그 기본값은 package.json 버전에 `v` 접두 자동 부여. 실측: v0.19.0 양성 PASS(설치·샘플·lock 단언), v0.0.0 음성 FAIL. CI 연계는 Unity 라이선스 부재로 보류(문서화). deployment.md에 태그 푸시→Release 후 실행 절차 추가.

### Fixed (ARENA-001 — Arena 데모 빌드 프리팹 로드, 패키지 0.19.0 유지)

- `ArenaBootstrap.LoadPlayerPrefab`이 `#if UNITY_EDITOR` AssetDatabase 분기 외 빌드에서 null을 반환해 플레이어 빌드 스폰이 실패했다. 수정: 프리팹을 `Assets/Resources/Arena/`으로 GUID 보존 이동(git mv — 베이크 테이블 참조 무결)하고 `ArenaPrefabs.LoadPlayer()`(Resources.Load 단일 경로, null 시 LogError)로 교체 — ArenaTwoProcessRunner도 동일. ArenaPrefabBaker에 `#if UNITY_EDITOR` 감쌈(Arena.asmdef가 all-platforms라 플레이어 빌드 컴파일 실패 해소). **검증 인프라 신설**: `ArenaPlayerBuilder`(BuildServer=Windows64+Server 서브타입/BuildClient), `--arena-role=server|client` CLI 역할, `--arena-smoke` 스모크 드라이버(아바타 스폰+이름·탄약 OwnerOnly 왕복·피해→킬피드/FX 왕복 관측). **실측**: Windows 전용 서버(headless)+별도 클라 2프로세스 — 양측 `[ARENA-BUILD-2PROC] PASS`, 서버 RTT 16-27ms. 테스트 인프라: Fixtures asmdef defineConstraints UNITY_INCLUDE_TESTS(플레이어 빌드 테스트 픽스처 배제), 테스트 asmdef DRPC.Client/Server·Communication.Shared 참조 보강. 리뷰 r28 CLEAN. 계획 `.pi-subagents/artifacts/commercial-netcode/arena001-plan.md`. Package 런타임 무변경 — 0.19.0 유지.

### Fixed (LIF-001 — 종료·실패·재시작 경로 대칭 정리, v0.19.0)

- 세 개의 결합된 생명주기 결함 수정: ① `ServerStopAsync`가 동기 `ServerStop`의 `SweepDynamicSpawns()`를 누락 — 정지된 서버의 동적 객체가 캐시 netId를 유지한 채 잔존해 재시작 시 재활용 ID와 충돌(RED job `bff7128f` — 스윕 비활성 시 T1/T2 실패) ② `ServerAsync` listen 실패 시 좀비 서버 잔존(롤백 부재) ③ `NetworkBehaviour` 등록 플래그의 리셋 경로 전무 — 정지→재시작 후 씬 객체가 새 서버에 조용히 미재등록. 수정: ① 스윕 추가(동기와 동일 위치·메인 스레드 계약) ② listen try/catch → 실패 시 `SetServer(null)` 후 재던짐 ③ 등록 추적을 세대 스탬프로 교체(`NetworkServer.Generation`/`NetworkClient.Generation` public static — IVT 제약으로 public, CountFaultedPayload 선례 — + Behaviour별 세대 필드, 현재 세대 일치 스킵/스탬프, IsServer/IsClient 갱신). **사용자 가시 개선**: 재시작 후 씬 객체 자동 재등록(기존 조용한 누락 수정). 세대 값은 와이어 미전송(프로토콜 불변). 검증: RED job `bff7128f`, EditMode 268/268(job `6f37c024`)·PlayMode 47/47 ×3(job `8af1ec74`·`015c7ab0`·`60ea66b5`) — 신규 ServerRestartSweepPlayTests T1~T5. ADR-0052, 계획 `.pi-subagents/artifacts/commercial-netcode/lif001-plan.md`.

### Added (GEN-003 — enum RPC 매개변수·Replicated 필드 지원, v0.18.0)

- RPC 직접 매개변수와 [Replicated] 필드가 enum을 UNINET002로 거부해 모든 enum을 [Message]로 감싸야 했다. 추가: 생성기가 enum을 선언된 underlying 정수형(byte~ulong)으로 리졸브해 동일 codec에 명시 캐스트로 emit — 와이어 바이트가 underlying primitive와 동일(와이어 호환). RPC 매개변수·Replicated 필드(델타/전체/배열 원소)·컬렉션 원소 타입 전부 커버. Nullable enum 미지원. 미정의 값은 검증 없이 통과(UE/Photon 패리티 — 서버 권위 범위 검증은 Validate 훅 사용자 역할, D3). UNINET002 메시지에 enum 지원 문구 추가. 생성기 0.2.16. **검증 중 발견·수정**: 테스트 픽스처 NetworkBehaviour를 테스트 어셈블리에 선언하면 생성기가 그 어셈블리 전용 `__UniNetRegistration`을 emit해 CS0436-모호한 기존 등록 호출이 소스 어셈블리로 바인딩되어 Fixtures 어셈블리 타입의 등록이 실행되지 않는 함정(25개 테스트 일제 실패로 실증) — 픽스처를 Tests/Fixtures 어셈블리로 이동해 해결(Gen003EnumFixtures.cs에 함정 문서화). 검증: EditMode 268/268 ×2(job `d28f24f3`·`6ab1a436`)·PlayMode 42/42(job `632e65d5`) — 신규 EnumRpcWireTests T1~T6. 리뷰 r24 진행 중. 계획 `.pi-subagents/artifacts/commercial-netcode/gen003-plan.md`.

### Fixed (GEN-001 — Dispatch 등록 충돌 구분, v0.17.0)

- `UniNetDispatch.Add`가 충돌 시 기존 핸들러를 Debug.WriteLine 뒤 무음 덮어써, 크로스 어셈블리 FNV-1a method-ID 충돌이 디스패치를 조용히 탈취할 수 있었다(생성기의 충돌 검사는 어셈블리 내부 한정). 수정: 사용자 구간(ID ≥ 64)은 델리게이트 **메서드 동일성**으로 멱등 재등록(메서드 그룹의 새 델리게이트 인스턴스 오탐 방지)과 실충돌을 구분 — 실충돌은 `LogFault(InvalidOperationException: 테이블·ID·기존/신규 메서드)`로 관측 후 **거부**(first-wins), same-handler+다른 delivery mode도 엄격 충돌 처리. 예약 구간(ID < 64 — 와이어 13/14 다중 어셈블리 "idempotent across assemblies")은 무음 덮어쓰기 유지. `Debug.WriteLine` 제거. 검증: EditMode 262/262 ×2(job `4217fc99`·`c2e9dc7d`)·PlayMode 42/42(job `4ec14995`)+킥 테스트 단독 통과 — 신규 `UniNetDispatchRegistrationTests` T1~T4. 리뷰 r23 CLEAN. 계획 `.pi-subagents/artifacts/commercial-netcode/gen001-plan.md`.

### Fixed (RPC-002 — 수신 파싱 방어, v0.16.0)

- 생성 OwnerUpdate 수신기(와이어 2)에 try/catch가 없어(형제 시스템 핸들러 7종은 모두 보유) 잘린 페이로드의 예외가 DRPC 디스패치로 전파됐고, 단일 Replicate 수신기도 큐 등록 전 파싱이 무방비했다. 수정: 두 핸들러에 outer try/catch(배치 와이어 13 패턴 복제, 기존 QueueOnMain 내부 가드 유지) — 잘린·위조 페이로드는 핸들러 경계에서 소멸하고 정상 후속 메시지는 메시지 단위 격리로 적용된다(T2·T3 실증). 폐기는 `NetworkClient.FaultedPayloadCount`(public, Interlocked — 로그 설정과 무관한 관측)+`LogFault`로 관측된다(단순 로그 숨김 금지 충족). 워커가 중괄호 불균형 emission(CS1520/CS0501/CS0535로 발현)을 남겨 리더가 수정 후 로컬 생성 프로브로 균형 검증. 생성기 0.2.15. 검증: EditMode 258/258 ×2(job `a56fbc90`·`9b54eb41`)·PlayMode 42/42 ×2(job `4c6983d2`·`3a18e703`) — 신규 `OwnerUpdateWireTests` T1~T4. 리뷰 r22 CLEAN. 계획 `.pi-subagents/artifacts/commercial-netcode/rpc002-plan.md`.

### Added (RPC-001 — 대상 지정 ClientRpc, v0.15.0)

- `[ClientRpc]`가 브로드캐스트만 가능해 소유자 전용 알림·특정 연결 응답을 서버 권위로 표현할 수 없었다. 추가: 생성기가 모든 `[ClientRpc]`에 동반 2메서드를 emit — `{Name}To(long connId, args)`(특정 연결 1회 송신 — FishNet TargetRpc 패리티)·`{Name}ToOwner(args)`(소유자 1회 송신 — UE owner ClientRpc 패리티, 네이밍은 사용자 승인). 기존 `{Name}(args)` 브로드캐스트 바이트 동일, methodId·payload·delivery 불변(**와이어 무변경** — 필터링은 서버 송신 루프 전용). `To` 미발견 connId 무예외 무송신, `ToOwner` owner==0 경고 1줄+미송신, 클라 호출 무시(기존 동일). 동반 메서드는 정규 메서드로 emit(사용자 선언 부재 — partial 구현부로 emit 시 CS0759, 리더 수정; 이름 충돌은 CS0111로 조기 발견). 생성기 0.2.14(분석기 DLL+로컬 피드 재배포). 검증: EditMode 254/254(job `fe312da4`)·PlayMode 42/42 ×2(job `fa6dd906`·`06f32ce5`) — 신규 `TargetedRpcTests` T1~T6+`TargetedRpcPlayTests` T7. ADR-0051, 계획 `.pi-subagents/artifacts/commercial-netcode/rpc001-plan.md`.

### Added (MOV-003 — 서버 입력 만료 옵트인, v0.14.0)

- `MoveSimulation.TickServer`는 입력 큐가 비면 마지막 입력을 무기한 재적용(hold-last — 기존 문서 계약)이라, 클라 전송 중단·ADR-0034 유예 세션(유예 소유자는 재배정에서 건너뛰므로 오브젝트가 소유자 있음으로 계속 시뮬)에서 마지막 전진 입력이 유예/단절 내내 재적용됐다(의도치 않은 무한 주동). 추가: `MoveSimulation` 생성자 옵션 `inputExpirySteps`(기본 0=비활성 — 기존 동작 바이트 동일, ADR-0034 `SessionGraceSeconds` 패턴). 입력 공급이 그 스텝 수만큼 끊기면 `_input`을 `default(TInput)`으로 정확히 1회 스왑 후 새 입력 채택까지 적용(멱등); `OnTeleport`·`ResetOwnershipStream`·`DropPendingHistory` 경계에서 타이머 0화. hold-last 기본 유지(파괴적 변경 없음), decay-to-zero 기각(TInput 의미는 게임 소유·결정론 계약 — ADR-0038). 리뷰 r19에서 SetInput 갱신이 만료 카운터를 리셋하지 않아 리슨서버 호스트의 살아있는 입력이 만료되는 문제(Medium)가 지적돼 `SetInput`도 타이머를 0화하도록 보강 + 핀 테스트 T6·T7(음수 거부) 추가. 인터페이스·NetworkTransform·와이어·생성기(0.2.13) 무변경. 검증: EditMode 248/248(job `91e29bbd` — T6·T7 포함)·PlayMode 41/41(job `31770d29` — r19 수정 포함) PASS — T1(기본 600틱 hold-last 고정)·T2(만료 컷오프)·T3(재공급 리셋)·T4(10,000틱 멱등)·T5(경계 리셋). ADR-0050, 계획 `.pi-subagents/artifacts/commercial-netcode/mov003-plan.md`.

### Fixed (MOV-002 — 사망 게이트 pending 예측 정리, v0.13.0)

- `NetworkTransform.SimulationEnabled` 게이트가 예측 스텝만 멈췄다 재개할 뿐 게이트 진입 시 미승인(pending) 예측 히스토리를 정리하지 않아, 사망→원격 리스폰→재활성화에서 사망 직전 예측 좌표가 렌더되고 첫 ack 롤백이 죽은 시대 입력을 재시뮬했다(되감기 아티팩트; 링 128 초과 시에야 수렴). 수정: `INetworkMoveSimulation.DropPendingHistory()` DIM 추가(기본=`OnTeleport()` 전체 소거; `MoveSimulation`은 큐+링만 비우고 권위 TState·최신 입력 보존), 게이트 진입 에지에서 1회 호출 — 사망 중 ack는 하드 스냅으로 자기정렬, 재활성화 시 기존(무변경) 텔레포트 재앵커가 리스폰 좌표 채택. 에지 트리거라 게이트 중 재소거 없음(게이트 내 예측하는 게임 보호). 리뷰 r17에서 재활성화 프레임의 스텝→재앵커 순서로 재앵커가 우회될 수 있는 문제(Medium)가 지적돼 `TrackGateEdge`를 스텝 블록 앞으로 이동하고 퇴장 에지에서 재앵커를 선실행하도록 보강(RED job `0bbdb4dd`의 T2c → GREEN). 재앵커·롤백·ADR-0042 임기 계약 무변경, 와이어·생성기(0.2.13) 무변경. 검증: RED job `b0d852be`(drop 중화 시 T2/T3 결함 실패·T5 통과), EditMode 240/240(job `3d35f74c`)·PlayMode 41/41(job `7c564c88`) PASS — 신규 `Mov002DeathGateTests` 5종+`DeathGatePlayTests` 1종. ADR-0049, 계획 `.pi-subagents/artifacts/commercial-netcode/mov002-plan.md`. 잔여: NetworkStatsPlayTests RTT 세션-에이징 플레이크(기존 문서화된 것 — diff 무관 확인).

## [2026-10-21]

### Fixed (OWN-003 — 파괴 시 owner 캐시 정리, v0.12.0)

- `NetworkClient.Unregister`가 객체 사전(`_objects`)만 정리하고 owner 캐시(`_owners`)를 남겨, 파괴된 netId에 대해 `GetOwner`가 마지막 소유자를 계속 반환했다(문서 계약 "0 = unassigned" 위반). `NetworkBehaviour.IsOwner`도 파괴 직후 잔존값으로 true를 유지할 수 있었고, 캐시는 세션 내 스폰/파괴 반복마다 무한 증가했다(느린 누수; 세션 간은 연결 시작 시 `new NetworkClient()`로 폐기돼 영향 없음). 수정: Unregister가 동일 lock 안에서 `_owners.Remove(netId)`를 수행해 파괴 후 `GetOwner`가 0을 반환하고 잔존 엔트리가 누적되지 않는다. 반환값 계약("등록되어 있었는지")은 불변. **동작 변화**(이전 결함 상태에 의존한 코드는 영향): 파괴된 netId의 `GetOwner`가 스테일 값 → 0. `OwnershipChanged`는 파괴 시 발화하지 않는다 — 이벤트는 살아있는 객체의 재배정 통보 전용이며, 파괴 후 늦게 도착하는 OwnerUpdate는 기존 ApplyOwner 시맨틱대로 first baseline으로 조용히 적용된다(와이어 2/3/4 동일 ReliableOrdered 채널 순서 보장 + 파괴 netId 재통보 서버 경로 부재로 재삽입 위험은 낮음). 공개 API·와이어·생성기(0.2.13) 무변경, 파괴적 변경 없음. 검증: 플래너 계획 `.pi-subagents/artifacts/commercial-netcode/own003-plan.md`, EditMode T1~T4(OwnerBaselineTests — 100회 스폰/파괴 후 `_owners` 0엔트리 반사 단정 포함)·PlayMode T5~T8(신규 DestroyOwnershipPlayTests — 실RUDP 파괴 왕복, 10사이클, 호스트 모드, Arena식 퇴장 `DestroyObjectsOwnedBy` 후 생존 관찰자 캐시 정리+씬 객체 생존) 추가, EditMode 234/234(job `34a0e2d3…`, `5d52fe8b…`)·PlayMode 40/40(job `fe631b90…`, `bfaefb5c…`) PASS, 리뷰 r15 ISSUES(T3 누적 단정 보강)→r16 CLEAN.

### Fixed (SCN 검증 후속 — 배포 전)

- 리뷰 5: 승인된 씬 유보 연결의 `DestroyObject` 통보 누락을 연결별 지연 파괴 ID 집합으로 복구. 유효 ready 보고(클라 등록 후)에서 서버에 여전히 없는 ID만 소유권/캐치업 기준선 전에 1회 전달하며, 같은 netId 재등록은 낡은 파괴 없이 현재 캐치업으로 대체한다. 준비된 연결 즉시 송신·미승인 무통보를 유지하고 disconnect는 메인 큐에서 상태를 폐기한다. EditMode 3케이스 추가(총 34), 순차 Core/EditMode/PlayMode dotnet 빌드·패키지 검증 PASS, headless 5/5+기존 22/22 PASS, 수정 전 소스는 누락 파괴 단언으로 예상 실패. 이후 부모가 최신 코드에서 `SceneTransitionTests` 34/34 EditMode(job `ece5ab18f3f34cccb3cc7813ad733e98`)·`CurrentSceneJoinPlayTests` 1/1 PlayMode(job `6c7c7a306ca94ef0826f0d90d68c0860`) PASS를 실행했다. 증거 `.pi-subagents/artifacts/commercial-netcode/scn-r5/`. 필수 독립 reviewer CLEAN·배포 대기. README/소비자 스킬 동기화, 오타 수정. 공개 API·와이어·생성기·버전 무변경, 커밋/릴리스/스테이징 없음.

- 리뷰 4: `PostApprovalRun` 대기 연결의 wire 11은 승인 꼬리만 전달(LoadScene 중복 송신 차단). 초과 비트셋은 tick의 예외 정리에서 큐가 보유한 항목만 남기고 반환하며, 지연 송신은 공유 정렬 ID/현재 연결의 선형 cursor 병합으로 변경했다. 비관련/해제 수신자 제거 후 빈 항목은 예산 압박 중에도 즉시 삭제·풀 반환하고 peers의 큐는 유지한다. EditMode 경합 1+마지막 수신자 정리 4케이스 추가, 순차 dotnet 빌드·패키지 검증·headless 22/22 및 이전 소스 음성 대조 3종 PASS. 동일 합성 benchmark: 127.36→112.14ms, 할당 양쪽 22,933,216 bytes(단일 headless 관측, Unity 성능 주장 아님). 이후 부모가 변경 후 Unity `SceneTransitionTests` 31/31 EditMode·`CurrentSceneJoinPlayTests` 1/1 PlayMode PASS를 확인했다. 증거 `.pi-subagents/artifacts/commercial-netcode/scn-r4/`. 필수 독립 reviewer CLEAN·배포 대기, 커밋/릴리스 없음.

- ready 캐치업 큐 성능 보정: 첫 기준선 전에 보고 연결의 낡은 연기 전달을 전체 큐에서 1회 무효화한 뒤 객체별 중복 순회를 생략한다(기존 큐×객체 검사 제거). 단일 객체 가시성 재진입의 netId/connId별 무효화·다른 수신자의 큐·공개 API·와이어·릴리스 범위는 변경하지 않는다.

- 리뷰 3라운드: 연기 당시 connId 멤버십과 송신 시 현재 relevancy의 교집합을 강제(64명 초과 포함). 공통 캐치업/가시성 재진입 기준선과 동적 `BroadcastSpawn`은 해당 netId/connId의 이전 큐 전달을 무효화해 전체상태 뒤 과거 델타 재생을 차단한다. 공유 정렬 ID 배열(tick당 1개)+inline 64비트/초과 pooled 비트셋으로 후보별 HashSet 할당·연결 재스캔 제거(O(log N) 조회와 현재 hook 재검사의 CPU 절충). EditMode 2/66/130연결 × 비관련 배출/재진입 6케이스 추가, 기존 3케이스 유지. Core/EditMode/PlayMode dotnet 빌드·패키지 정적 검증·headless Core 9/9 통과, 수정 전 비관련 누출 실패 확인. 제한된 66연결·32객체·100회 압박/배출 합성 probe는 할당 33,342,816→22,933,216 bytes(약 -31%), 시간 110.54→130.39ms(비 Unity, 속도 개선 주장 아님). 상세 절충·재현 산출물은 [[features/connection-lifecycle]] 참조.
- **최신 실행 이력 정정**: 리뷰 3 보정 뒤 부모 Unity `SceneTransitionTests` 26/26 EditMode·`CurrentSceneJoinPlayTests` 1/1 PlayMode, 리뷰 4 코드 뒤 31/31·1/1 PASS를 각각 확인했다. 리뷰 5 파괴 유보/재등록 회귀를 포함한 현재 코드에서도 부모가 다시 실행해 **34/34 EditMode PASS**(job `ece5ab18f3f34cccb3cc7813ad733e98`) 및 **1/1 PlayMode PASS**(job `6c7c7a306ca94ef0826f0d90d68c0860`)를 확인했다. 17/17·20/20·26/26·31/31 및 worker의 Unity 도구 부재 문장은 과거 이력이다. 이는 targeted SCN suite이며 전체 Sandbox suite 완료를 뜻하지 않는다. 독립 CLEAN·배포는 별도 게이트다(커밋/릴리스 없음).

- 리뷰 2라운드의 예산 연기 큐 역행 수정: 실제 연기 항목만 안정적인 connId 수신 집합을 캡처하고, ready 캐치업 직전에 보고한 연결의 기존 큐 전달만 제거한다. 다른 준비된 연결의 연기 변경은 보존하며 전체 큐를 비우지 않는다. 연결 인덱스 이동·64명 초과 포함 3케이스 EditMode 회귀 추가(현재값 42 캐치업 후 과거 10으로 역행 없음·다른 수신자의 연기 42 적용). 이번 변경은 Unity 도구 없는 worker가 수행했으므로 이전 17/17 EditMode·1/1 PlayMode 통과를 재실행 결과로 주장하지 않는다. SCN-003 tokenless ADR·와이어·공개 API·버전·릴리스 범위 무변경.

- 독립 리뷰 지적 수정: 기존 참여자도 유효 ready 보고마다 재배정·소유자 우선 전체상태 캐치업(접속 이벤트 중복 없음), 후보가 없던 고아 입양 재시도. 마지막 보고의 `ClientConnected` 구독자 예외에도 `finally`로 게이트를 평가하며 격리·원 예외 전파 유지. EditMode 회귀 3종 추가. PlayMode는 baseline Notify를 기다린 뒤 신호를 초기화하고 실제 후속 RepNotify·이전값 100을 단언(로컬 대입을 수신 증거로 쓰지 않음).
- SCN-003 문구를 해당 연결의 wire 11 송신 **전 도착** 보고 거부로 한정. 새 wire 11 이후 도착한 이전 동명 씬 보고는 ADR-0045의 수용된 tokenless 잔여로 감사 대장에서 분리했다. 와이어·생성 메시지·공개 시스템 채널 시그니처 무변경. Unity 실행·독립 재리뷰·배포는 미완료이며 성공 처리하지 않는다.

- `UpdateVisibility`에서 해제·미승인·씬 유보 연결을 가시성 기록 전에 제외해 `SendBaseline`의 owner+spawn 누출과 미수신 상태의 허위 가시성 기록을 차단했다. 무송신 단언을 유지하고 배치 차단·ready 후 동적 기준선 복구 및 차단 연결 3종의 기록 없음 회귀를 보강했다.
- 씬 게이트 회귀는 A와 B 모두 유효 보고하도록 전제를 바로잡고, 생성 수신기 재생 회귀는 메인 큐 적용 후 Score를 단언하도록 수정했다. Unity 재실행·독립 리뷰·릴리스는 아직 별도 검증 대상이다.

### Fixed (소유권 이전 시 조건 필드 baseline 재전송 — OWN-002, 패키지 0.11.0)

- **소유권 이전 3경로(SetOwner/ResumeSession/ReassignOwnership)의 조건 필드 누락** ([[0048-소유권-이전-조건-필드-baseline-재전송]]·[[features/monobehaviour-rpc-replicate|monobehaviour-rpc-replicate]]) — OwnerUpdate만 전파해 신규 owner는 비변경 OwnerOnly/InitialOnly 현재값을 영구 수신 못 하고, 이전 owner도 SkipOwner 필드를 기본값으로 고착(감사 항목이 가정하지 않은 추가 피해), RepNotify 미발화·prev 오염. ResumeSession 무씬 경로는 캐치업이 구 owner 뷰를 먼저 보내 누락이 확정적
- **해결** — `SendOwnershipBaseline`(상태 전용 baseline: 지연 델타 무효화 선행·스폰 재전송 없음·fault 격리)을 3경로에 적용 — 신규 owner isOwner=true·직전 owner isOwner=false, 관련성 게이트 준수, 즉시 캐치업 연결은 억제(이중 전송 제거). 와이어·생성기·클라 무변경(비파괴)
- **테스트** — EditMode +9(OwnerOnly 미변경값+Notify·SkipOwner 이전 owner·InitialOnly·예산 연기 큐 무효화·ResumeSession 재부착·입양 경계(타 연결 미누출 — 감사 오탐 메모 확인)·마스크 역할 경계·동적 스폰 미재전송·서버 스냅샷 불변), PlayMode +1(실루프백 재입양 baseline 왕복)

### Added (게임 접속 승인 콜백 — CON-002, 패키지 0.10.0)

- **게임 접속 승인 콜백 확장점** ([[0047-게임-접속-승인-콜백-와이어7-자격증명]]·[[features/connection-lifecycle|connection-lifecycle]]) — 서버가 버전만 검사하고 게임 자격 증명을 검사할 방법이 없었다. 클라 옵션 `ConnectionCredential`이 와이어 7 선언에 자격 증명을 동봉(페이로드 `[version][credential]` 확장 — 구 클라 잔여 0으로 호환), 서버 옵션 `ConnectionApprover`(`Task<bool>` 콜백)이 승인/거부를 게임에 위임
- **거부 사유 `ApprovalRejected = 6`** — 기존 킥 경로(공지 플러시→150ms 유예→폐쇄) 재사용, 클라 `ClientDisconnected` 관측. 열거값 명시 지정(재번호 없음 — 비파괴)
- **콜백 대기 중 = CON-001 유예 상태 재사용** — 게임 데이터 전면 유보·게임 ServerRpc 게이트 자동 적용. `ApprovalRequested` 플래그로 콜백 연결당 1회(재선언 멱등). `VersionDeclareTimeoutMs`는 선언+콜백 완료 총예산 — 스윕이 hang 콜백도 VersionMismatch 킥으로 마감
- **전달 신뢰성·호환** — 와이어 7 페이로드 상한 4096바이트(파싱 전 조용 폐기 — ADR-0041 선례), 잔여 바이트 조건부 읽기로 구 클라 호환. 생성기 0.2.13. 콜백 미설정 서버는 CON-001 동작과 완전 동일
- **테스트** — EditMode +11(승인 순서 유지·거부 킥+유예 없음·미설정 불변·검사 비활성+approver 조합·콜백 인자 단언·비동기 대기 중 유보·예외 LogFault+거부·재선언 멱등·대기 중 RPC 게이트·총예산 초과 킥·페이로드 상한 계약), PlayMode +3(실RUDP credential 승인 왕복·ApprovalRejected 수신·초과 페이로드 조용 폐기+연결 유지)

### Added (자발 퇴장 통보 — REC-002, 패키지 0.9.0)

- **자발 퇴장 시 유예 세션 즉시 폐기** ([[0046-자발-퇴장-통보-와이어15-IntentionalLeave-유예-세션-즉시-폐기]]·[[features/connection-lifecycle|connection-lifecycle]]) — 자발적 `ClientStop`은 재개 토큰을 소각하므로 유예 저장은 재개 불가능한 고아 세션을 유예 창 동안 만들어 신규 입양을 막았다. 이제 ClientStop이 close 직전 시스템 **와이어 15 `IntentionalLeave`(C→S)**를 발사하고 서버는 유예 저장을 생략, 토큰 툼스톤(`UnknownToken`)과 소유권 즉시 재배정으로 후발 클라의 즉시 입양을 허용한다
- **전달 신뢰성** — 전송 Task 250ms 유계 대기 + 150ms 드레인 창(ADR-0027 선례). 미적용 시 실루프백에서 간헐 유실(1/2), 적용 후 3/3 연속 PASS. close 레이스 유실 시 기존 유예 동작 강등(무해)
- **하위 호환** — 구 클라(미통보)는 기존 유예 동작 유지. 낡은 wire 10 재제시는 `UnknownToken` 즉시 종결. 생성기 0.2.12
- **테스트** — EditMode +8(통보 후 유예 미저장·즉시 입양·툼스톤 정확 종결·무통보 회귀 방어·비활성 무해·와이어 페이로드 3종 — 빈/과대/미지 연결 무시), PlayMode 실RUDP 1종(자발 ClientStop → 유예 없음 → 후발 즉시 입양), Arena 진단 1종(`[UNINET-VERIFY] REC-002 DIAG PASS`). 음성 대조로 신규 테스트 3건이 구현 분기 반전 시 RED 확인

### Added (씬 전환 잔여 — SCN-001/002/003, 패키지 0.8.0)

**배포 영수증 (2026-10-21)**: 커밋 `1de0a40` → [v0.8.0 Release](https://github.com/BIGSUNGG/UniNet/releases/tag/v0.8.0), CI 성공(tag `39598549289`/main `39598544339`), 신규 프로젝트 설치·컴파일 PASS(로컬 Git URL, 샘플 포함). 독립 리뷰 r6~r8 CLEAN(zai/glm-5.3-flash). SCN-001/002/003 CLOSED.

- **현재 씬 전달·레디 보고 전 캐치업 유보·낡은 보고 차단** (SCN-001~003 ·[[0045-씬-전환-잔여-현재-씬-전달-레디-보고-전-캐치업-유보-낡은-보고-차단]]·[[features/connection-lifecycle|connection-lifecycle]]) — 게이트 완료 후 후발 접속자는 현재 씬을 영구히 못 받았고(SCN-001), wire 11 직후 즉시 캐치업이 씬 로드/등록 전 도착해 전체상태가 무음 폐기·초기값 영구 불일치(SCN-002), 동명 재전환의 낡은 보고가 조기 게이트 완성(SCN-003)
- **근본 수정 (와이어 불변 — 생성기 0.2.11·신규 API 2종)** — ① `_currentScene` 추적: 게이트 완료 시 기록, `RunPostApproval`이 `_pendingScene ?? _currentScene` 전송 ② `AwaitingSceneReady` per-connection 유보: wire 11 수신 연결은 ready 보고까지 게임 데이터(캐치업·복제·스폰/파괴·통보) 유보(CON-001 승인 유보 패턴 확장), 보고 시 `RunPostSceneReady`로 유보된 attach 꼬리(재배정·캐치업·ClientConnected) 실행 — 승인+레디 2단계 순서 보장. 재배정 KEEP은 승인 연결 기준(재전환 소유권 강탈 방지), 고아 수령만 ready 제한 ③ per-connection `SceneLoadSent`+전환 세대 카운터: `LoadScene` 시작 시 리셋·세대 증분, 송신 시 설정·세대 증분, **현 전환에서 wire 11을 보낸 이후의 보고만 수용** — 송신 전 도착한 낡은/위조 보고의 조기 게이트 반영만 차단(새 wire 11 이후 도착한 이전 동명 씬 보고는 수용된 한계). 진행 중 전환 없으면 보고는 `_currentScene` 귀속 ④(리뷰 보강) 생성 wire-12 핸들러가 디스패치 수신 시점 `CaptureSceneLoadGeneration`으로 세대를 캡처해 메인 큐로 전달하고 세대 일치 보고만 수용 — 플래그만으로 못 막는 "송신 직후~메인 큐 처리 사이" 낡은 보고 창 차단. 생성기 0.2.11(구 생성 코드용 2인자 오버로드 호환 유지)
- **테스트** — EditMode `SceneTransitionTests` +7종(완료 전환 후발 wire 11+보고 후 캐치업 — 실제 생성 수신기 재생으로 값 적용 단언·진행 중 참여자 보고 후 실행·보고 전 유보(스폰/통보/복제)·송신 전 보고 거부·동명 재전환 조기 게이트 차단·전환 이력 없는 서버 현행 불변·승인+레디 2단계). PlayMode `CurrentSceneJoinPlayTests` 실RUDP(완료된 전환에 재접속 클라가 wire 11 수신·재로드·자동 보고→유보된 ClientConnected 해제→baseline 후 신호 초기화→실제 후속 RepNotify·이전값 100 단언 — 별도 인스턴스 값 적용은 EditMode 재생 담당; Unity 실행 결과는 별도)
- **패키지 0.8.0** — 와이어 불변, 생성기 0.2.11(생성 핸들러 세대 캡처 — 패키지 동봉이라 소비자 조치 없음·구 생성 코드 호환), 신규 공개 API 2종(`NetworkServer.CaptureSceneLoadGeneration`·3인자 `OnClientSceneLoaded`; 수동 보고·구 생성 코드용 2인자 오버로드 유지). Arena 데모는 씬 전환 미사용 무영향
- **테스트 인프라 — PlayMode 스위트 포트 플레이키 근본 해결** (독립 리뷰 r6~r8): 20개 픽스처의 `static readonly` 포트(도메인당 1회 평가)가 이전 실행의 잔존 RUDP 소켓(수 분 잔존)과 재충돌하던 것을 `TestPortAllocator`(Interlocked·스트라이드 8·TickCount 시드 — 호출마다 신규 포트)로 교체해 크로스런 재사용 제거. 씬 전환 테스트 간 LateScene 누수도 정리 — `CurrentSceneJoinPlayTests` TearDown이 비활성 LateScene을 언로드하고, `SceneLoadRegistrationTests` `[UnitySetUp]` 가드가 잔존(애디티브·활성 씬 케이스 모두 — 활성은 `CreateScene` 앵커 후 언로드)을 자가 치유. 검증: 클린 세션 PlayMode 31/31 **2회 연속** PASS + EditMode 202/202 (jobs `bd52731bde084b489cbac929779dc2e2`·`bd2c38fff936414b8e9a5aa04eea609b`·`93c300840c164d69af45354621316c21`). 사용자 API·와이어 무관(테스트 인프라)

### Added (재개 결과 통보와 자동 재시도 — REC-001, 패키지 0.7.0)

- **재부착 결과의 양방향 관측** (REC-001 ·[[0044-재개-결과-통보와-자동-재시도]]·[[features/connection-lifecycle|connection-lifecycle]]) — `ReconnectAsync` true는 연결 수립일 뿐이었고 서버 `ResumeSession` bool은 생성 허브에서 폐기·거절은 완전 침묵·빠른 재접속 경합(디태치 전 재접속)은 무조건 신규 플레이어로 강등됐다
- **근본 수정** — ① `ResumeSession`이 `GraceResumeResult`(Reattached/SessionNotFound/Expired/UnknownToken) 반환(파괴 교체, 모든 실패는 세션 미소진 — SEC-001 유지) ② wire 14 `ResumeResult{ok, reason, retryableRemainingMs}` — 모든 종결 사유가 요청 연결에 통보, SessionNotFound엔 재시도 창(유예 시간) 동반. 생성 서버 허브 송신+클라 `RegisterClient(14)` 수신기(제너레이터 0.2.10) ③ 소비/스윕만료 토큰 툼스톤(reason, expiry — 원 만료까지 보관): 이중 소비 패자 UnknownToken·스윕 만료 Expired로 정확 종결(NotFound 재시도 오인 방지) ④ `NetworkClient.LastResumeResult`+`ResumeResultReceived` 이벤트(디스패치 스레드→QueueOnMain) ⑤ 자동 재시도: SessionNotFound 창이 살아있는 한 `TickResumeRetry`(드라이버 Update 캐던스)가 wire 10을 0.5초 간격 재전송 — 디태치 경합이 재부착으로 수렴. 재시도 데드라인은 메인 스레드 첫 틱에 계산(CON-001 Unity 시계 교훈)
- **테스트** — EditMode `ResumeResultTests` 4종(종결 사유별 wire 14 전달·경합 재시도 수렴(스텁 송신기로 0.5s 간격·종결 후 중단 단언)·이중 소비 패자 UnknownToken·실제 생성 wire 14 수신기 경유 클라 적용+이벤트) + 기존 `ReconnectGraceTests` 9곳 bool→열거형 정확 갱신(완화 아님). PlayMode `ResumeResultPlayTests` 실RUDP(진짜 토큰 재부착 이벤트·위조 토큰 SessionNotFound 거절 관측 — 토큰 보존은 SEC-001 진단과 동일한 테스트 주입 절차)
- **패키지 0.7.0** — 와이어 14 신규·제너레이터 0.2.10. 마이그레이션: `ResumeSession` 직접 호출자 bool→enum, 재접속 관측은 `ResumeResultReceived` 구독

### Changed (REC-001 개별 배포 확인)

- **v0.7.0 게시 완료** — 구현 `206fecf`·[GitHub Release](https://github.com/BIGSUNGG/UniNet/releases/tag/v0.7.0), main/tag CI success·원격 태그와 패키지 0.7.0 일치 확인. 회귀 4종·타깝 12/12·EditMode 167/167·PlayMode 30/30·실RUDP(진짜 토큰 재부착·위조 거절 결과 관측)·신규 로컬 Git 설치/샘플 컴파일 PASS, Flash r1 CLEAN(잔여 리스크로 지목된 ResumeSession 스레드 안전성은 생성 핸들러 QueueOnMain 래핑 실증으로 해소). 검증 중 발견 결함 4건 — 툼스톤 분기 순서(소진/폐기 토큰이 SessionNotFound로 오인)·스윕 툼스톤 수명 0(같은 스윕의 정리가 즉시 삭제)·DIM override 불가·PlayMode 이벤트 구독 인스턴스 교체 — 모두 수정·원시 이력 보존. REC-001 CLOSED, 사용자 자산 해시 보존·커밋 제외 확인.

### Changed (CON-001 개별 배포 확인)

- **v0.6.0 게시 완료** — 구현 `c2d4c8e`·[GitHub Release](https://github.com/BIGSUNGG/UniNet/releases/tag/v0.6.0), main/tag CI success·원격 태그와 패키지 0.6.0 일치 확인. 회귀 8종·타깝 8/8·EditMode 163/163·PlayMode 29/29·실경로 최소 재현·Arena 실RUDP·신규 로컬 Git 설치/샘플 컴파일 PASS, Flash r1 권장(핫패스 할당) 수용 후 r2 CLEAN. 검증 중 발견된 치명 회귀 2건 — attach 스레드에서 Unity Time API 호출로 실제 클라 attach 전면 중단(22/29 실패, 백그라운드 스레드 LocalClock throw 실증으로 규명)·생성기 0.2.9 DLL 미배포(UTF-16 문자열 grep 오검증) — 모두 수정·원시 이력 보존 후 전수 재검증. CON-001 CLOSED, 사용자 자산 해시 보존·커밋 제외 확인.

### Added (연결 승인 수명주기 — CON-001, 패키지 0.6.0)

- **미선언 연결의 게임 데이터 유보·타임아웃 킥** (CON-001 ·[[0043-연결-승인-수명주기-버전-선언-전-게임-데이터-유보]]·[[features/connection-lifecycle|connection-lifecycle]]) — ADR-0028은 불일치만 거부했고 '선언 자체를 안 함' 경로가 맹점이었다(미검증 연결이 소유권·캐치업·복제·게임 RPC 전체 사용)
- **근본 수정 5계층** — ① `ServerConnection.VersionApproved`(빈 기대버전=즉시 동기 승인, 현행 완전 호환) ② 승인 전 보류: 재배정 후보·수신·캐치업·복제 틱·스폰/파괴·LoadScene·씬 게이트·ClientConnected에서 미승인 제외(Welcome·시스템 와이어 7/8/10/12는 생존), 미승인 해제는 이벤트·유예 생략 ③ 승인 시 보류 작업 기존 순서 1회 실행(`RunPostApproval` 멱등, 재선언 무연산, 불일치 기존 킥 유지) ④ 생성 허브 게임 ServerRpc 디스패치에 `IsVersionApproved` 게이트 — 조용 기각 + `UnapprovedServerRpcDrops` 카운터(제너레이터 0.2.9, 레이트리밋 앞) ⑤ `UniNetEndpointOptions.VersionDeclareTimeoutMs`(기본 10000·0=비활성) → 드라이버 틱 `SweepGraceSessions` 동일 캐던스 `SweepUnapprovedConnections` → 기존 VersionMismatch 킥 경로
- **테스트** — EditMode `ConnectionApprovalTests` 7종(빈 기대버전 즉시 승인·미선언 보류(소유권/캐치업/이벤트/통보/복제)·승인 시 순서 실행(소유권→상태 기준선 순서 계약 포함)·재선언 멱등·RPC 게이트 카운터·타임아웃 킥·타임아웃 0 비활성) + 기존 attach 100개 지점에 실제 클라와 동일한 선언 호출 추가(계약 정합화 — 실제 클라는 자동 선언). PlayMode `ConnectionApprovalPlayTests`(실RUDP 서버·실제 클라 자동 선언 승인 왕복·미선언 SilentChannel 유보·드라이버 캐던스 타임아웃 킥 — 원시 소켓 미선언 클라는 세션 팩토리 한계로 채널 대체, 정직 범위 표기)
- **패키지 0.6.0** — 와이어 무변경, 제너레이터 0.2.9(디스패치 게이트만 추가). 마이그레이션 불필요(실제 클라 자동 선언·새 옵션 기본값) — 커스텀 채널/테스트 더블만 선언 모델링 필요

### Added (이동 소유권 전이 스트림 리셋·epoch — MOV-001, 패키지 0.5.0)

- **소유권 전이 후 새 소유자의 이동 입력 스트림 즉시 채택** (MOV-001 ·[[0042-이동-소유권-전이-스트림-리셋-에포크]]·[[features/movement-prediction|movement-prediction]]) — `MoveSimulation.AdoptInput`의 시퀀스 가드가 임기를 몰라 소유권 이전 시 새 소유자 seq 1이 구 seq 아래로 기각(probe-1), 이상적 리셋 후에도 이전 임기 지연 패킷 seq 900이 재오염(probe-2)했다. 부모 2회 실기 반례(`.pi-subagents/artifacts/commercial-netcode/mov001-pre-fix-probe{,-2}.json`)
- **근본 수정 3계층** — ① `NetworkClient.OwnershipChanged(netId, prev, next)` Core 이벤트: 값이 실제로 바뀔 때만 발화(첫 배정·동일값 재전파 무시), 디스패치 스레드 발화 — 구독자 `QueueOnMain` 마셜·미등록 netId 널가드 계약 ② `INetworkMoveSimulation.ResetOwnershipStream()`: 큐·히스토리·`_lastSeenSeq`·`LastAdoptedSeq` 클리어, **권위 TState·최신 입력 보존**(`OnTeleport`와 계약 차이 — 텔레포트는 상태 리셋, 전이는 이어받기) ③ 이동 소유권 epoch: `NetworkTransform`에 `[Replicated(OwnerOnly, Notify)] uint _moveEpoch`, 서버는 임기→임기 이전 시에만 범프+리셋 짝(0→비0 입양은 타이밍 독립 베이스라인 — 무범프·무리셋), 봉투 `UniNetBlobEnvelope.Data`에 `[uint epoch][int len][byte[] 입력]` 접두 — **RPC 시그니처·시스템 메시지 불변·생성기 재빌드 불필요**. 서버 epoch 불일치 조용 기각 + `MoveEpochMismatches` 카운터. 클라는 소유권 획득 이벤트·OwnerOnly epoch 수신 양경로에서 세션 재바인딩(`_clientSeq=0`·accumulator·히스토리 클리어·권위 좌표 재앵커, 예측 상태는 첫 ack 롤백 수렴). 호스트 권위 인스턴스는 이벤트 재설정 스킵(이중 리셋 가드). epoch 델타는 놓친 이벤트의 자가치유 백스톱
- **테스트** — EditMode `MoveSimulationTests` 3종(리셋 후 seq1 채택·`OnTeleport` 대용 불가(probe-1)·권위 TState 보존)·`NetworkTransformComponentTests` 5종(probe-2 재현 — 실제 `SetOwner` A→B→A + 프레임 분리로 구 epoch 기각·새 스트림 채택, 값 불변 무범프, wire-2 실제 생성 수신기 재생 재바인딩, 호스트 이중 리셋 방지, 다중 객체 무간섭)·`OwnerBaselineTests` 1종(이벤트 값변경 전용·미등록 안전). PlayMode `MovementOwnershipPlayTests`(사이드 포트 +9·HostAsync 실RUDP·소유권 사이클: 해제→재배정 입양 재획득→구 epoch 기각→새 스트림 채택·ack 재개 실API 단언)
- **파괴 변경 (마이그레이션)** — `INetworkMoveSimulation` 직접 구현자는 `ResetOwnershipStream` 추가 필수. 이동 봉투를 직접 인/디코딩하는 커스텀 경로는 epoch 접두 반영(입장당 +8바이트). `MoveSimulation<TInput,TState>`·`NetworkTransform` 조합 사용자는 무변경. 기본 ProtocolVersion 핸드셰이크로 0.4.x↔0.5.0 불일치 거부 — 양단 함께 업데이트

### Fixed (후발 접속 소유권 기준선 — OWN-001, 패키지 0.4.1)

- **캐치업·가시성 진입 경로의 객체별 소유권 기준선** (OWN-001 ·[[research/commercial-netcode-audit|commercial-netcode-audit]]·[[features/monobehaviour-rpc-replicate|monobehaviour-rpc-replicate]]·[[features/replication-p3-policy|replication-p3-policy]]) — `SendCatchup`은 상태/스폰만 보내 소유권 통보가 없었고, `ReassignOwnership`은 살아 있는 기존 소유자를 KEEP하므로 후발 클라의 소유자 캐시가 0으로 남아 `IsOwner`·소유자 분기가 왜곡됐다. 씬 가시성 재진입 경로에도 통보가 없었다(동적 재진입은 0이 아닐 때만 스폰 뒤 전송)
- **근본 수정** — 두 진입 경로가 동일한 `SendBaseline`(소유권 통보 → 스폰/전체 상태 순서)을 공유. 초기 `BroadcastSpawn`도 동일 순서로 정렬(상태→통보 2순회를 단일 순회의 통보→스폰으로 — 상태 적용과 owner 수신 사이 프레임이 끼면 초기 스폰 Notify의 owner 관측이 틀어지는 형제 경로). 기존 OwnerUpdate 와이어(2번)·`NetworkClient.ApplyOwner` 캐시 재사용으로 **와이어/생성기 무변경**. 소유자 0도 명시적 기준선으로 스테일 메타데이터를 덮는다. 관련성 필터는 그대로 — 비관련 객체는 기준선에서 제외되고 전 연결 브로드캐스트 없음. 수신 순서 검증: OwnerUpdate 수신기는 디스패치 스레드에서 즉시 캐시 갱신, 스폰/리플리케이션 적용은 메인 큐이므로 상태 적용·RepNotify 시점에 소유자가 이미 정확
- **테스트** — `OwnerBaselineTests` 8종 신규(초기 스폰 순서·씬/동적 후발 KEEP·가시성 재진입 씬+동적·소유자 0 스테일 덮기·다중 서브 객체별 기준선·실제 생성 수신기 재생으로 캐시/IsOwner/RepNotify 순서). `RecordingChannel`에 교차 메시지 순서 로그 추가. Arena 진단 `Diag/OWN-001 후발 소유권 기준선`(실서버/클라 RUDP·사이드 포트·단일 프로세스 마커 기반 — 유예 KEEP 경로 재현, 다중 프로세스는 별도 단계. 재진입 관측은 타임드 틱 + 진단용 스테일 캐시 주입 → 실제 와이어 복원). 수정 전 실패 확인: 부모 사전 재현(`.pi-subagents/artifacts/commercial-netcode/own001-pre-fix-probe.json` — 후발 `Owners.Count=0`)
- **패키지 0.4.1** — wire 무변경으로 생성기 재빌드 불필요. 기본 ProtocolVersion 핸드셰이크는 패키지 버전 비교이므로 양단 함께 업데이트(0.4.0↔0.4.1 불일치 거부). 감사 OWN-001은 부모 실기·CLEAN·배포 전까지 OPEN 유지

### Changed (MOV-001 개별 배포 확인)

- **v0.5.0 게시 완료** — 구현 `3c3b4df`·[GitHub Release](https://github.com/BIGSUNGG/UniNet/releases/tag/v0.5.0), main/tag CI success·원격 태그와 패키지 0.5.0 일치 확인. 회귀 9종·타깃 28/28·EditMode 155/155·PlayMode 28/28·Arena 실제 RUDP 소유권 사이클·신규 로컬 Git 설치/샘플 컴파일 PASS, Flash r1 권장(할당) 수용 후 r2 CLEAN. 컴파일 오류 3종·봉투 길이접두 누락 4실패·attach 경합 재현 1실패 등 수정 이력도 원시 보존후 전부 교정했다. MOV-001 CLOSED, 사용자 자산 해시 보존·커밋 제외 확인. `INetworkMoveSimulation` 커스텀 구현자 마이그레이션(ResetOwnershipStream 추가 의무)·봉투 레이아웃 변경은 Package/CHANGELOG 0.5.0 참조.

### Changed (OWN-001 개별 배포 확인)

- **v0.4.1 게시 완료** — 구현 `380b2b4`·[GitHub Release](https://github.com/BIGSUNGG/UniNet/releases/tag/v0.4.1), main/tag CI success·원격 태그와 패키지 버전 0.4.1 일치 확인. 회귀 8/8·EditMode 146/146·PlayMode 27/27·Arena RUDP 진단·최종 Flash r3 CLEAN·커밋된 로컬 Git URL 신규 Unity 설치/샘플 컴파일 PASS. 초기 0/0 수집·테스트 helper 2실패·기존 통보 횟수 1실패도 원시 이력에 보존하고 모두 교정·전수 재실행했다. OWN-001 CLOSED, 사용자 자산 3개 해시 보존·커밋 제외 확인. 최종 전용 서버+클라 2개·공개 태그 설치는 아직 별도 미완이다.

### Changed (Windows 전용 서버 빌드 모듈 설치)

- 사용자 승인 후 공식 Unity Hub CLI로 현재 Unity 6000.0.83f1의 `windows-server` 모듈 설치. Hub 선택 상태·서버 variation 12개·Win64 Mono 실행 파일/DLL 실체와 해시 확인, 지정 GLM-5.3-Flash 환경 리뷰 CLEAN. 에디터 종료·씬 저장 없이 기존 Arena/BlackMaterial 자산 해시 보존. 설치 원시 로그/전후 상태/리뷰는 증거대장의 `environmentChanges` 참조. 모듈 설치는 전용 서버 빌드·다중 프로세스 통신 검증 완료를 뜻하지 않는다.

### Changed (SEC-001 개별 배포 확인)

- **v0.4.0 게시 완료** — 구현 `ca13ee7`, [GitHub Release](https://github.com/BIGSUNGG/UniNet/releases/tag/v0.4.0), main/tag CI success·원격 태그와 패키지 0.4.0 일치 확인. 지정 모델 소스/추가 문서 리뷰 CLEAN, 회귀 10/10·EditMode 138/138·PlayMode 27/27·Arena 실제 RUDP 마커 진단·정적 검증에 더해 커밋된 로컬 Git URL의 신규 Unity 설치/샘플 컴파일 PASS. SEC-001 CLOSED로 전환하고 증거대장에 커밋·릴리스·CI·설치 원시 로그 연결. 최종 공개 태그 설치와 전용 서버+별도 클라 2개 검증은 아직 미완이다. 기존 Arena/BlackMaterial 사용자 자산은 커밋에서 제외하고 바이트 해시 보존 확인.

## [2026-10-19]

### Added (세션 토큰 암호학적 난수 전환 — SEC-001, 패키지 0.4.0)

- **세션 토큰을 256비트 암호학적 난수 opaque Base64로 전환** ([[0041-세션-토큰-암호학적-난수-전환]]·[[features/connection-lifecycle|connection-lifecycle]]) — 기존 시드+1 `ulong` 발급은 인접 토큰 예측으로 타인 유예 세션 소유권 탈취 가능(SEC-001 실기 확인). `RandomNumberGenerator` 32바이트 → Base64 44자(`SessionTokenBytes`/`MaxSessionTokenChars`). 비활성 = 빈 문자열. 발급은 활성/유예 토큰과 무충돌·스레드 안전(`_gate` 통일)
- **`ResumeSession` 강화** — 토큰 일치·만료 전·새 연결 활성 3조건 통과 시에만 세션 소비. 잘못된/추측/만료/미발급 토큰·잘못된 connId는 거부만 하고 세션 미소진. 만료 제거·고아 재배정은 `SweepGraceSessions` 담당
- **와이어 1(Welcome)·10(ResumeRequest) 토큰 `string`화 + 재개 파싱 전 페이로드 상한** — 위조 길이 접두의 대형 문자열 할당 차단. 토큰 원문은 로그·예외 금지, 에디터 디버거는 존재 표시(`issued (44 ch)`)로 마스킹
- **타입 전파** — `IssueSessionToken`/`ServerConnection.SessionToken`/`NetworkClient.SessionToken`/`IUniNetSystemChannel.SendWelcome` → `string`. 생성기 0.2.8(Emitter Welcome/Resume 직렬화·조건). 테스트 채널 8곳 시그니처 동반
- **테스트** — `ReconnectGraceTests` 8종(기존 4종 갱신 + 토큰 형식/유일성·추측 거부·connId 오류 미소진·중복 재개 거부 신규 4종). Arena 진단 `Diag/SEC-001 위조 토큰 재개 거부`(실서버/클라 API·토큰 미출력)
- **문서·검증** — features/connection-lifecycle·ADR-0041·overview·README·skills/uninet/SKILL.md·00-INDEX·arena-shooter·deployment·audit·evidence.json 동기화. 회귀 **10/10**, EditMode **138/138**, PlayMode **27/27**, Arena 실제 RUDP 마커 진단 **DIAG PASS**, 소스 리뷰 **CLEAN**·패키지 정적 검증 PASS. 개별 게시 확인 전 SEC-001은 OPEN 유지. `ulong`→`string` 마이그레이션은 Package/CHANGELOG.md 0.4.0 참조. 설치 pin `#v0.4.0`, Arena 앱 식별자 `arena-2-uninet-0.4`; 커스텀 ProtocolVersion은 SDK/wire 변경 시 양단 함께 올려야 함. 0.3.0은 미배포 개발 이력으로 기록하고, 개요의 이미 해소된 상류 차단 과제·과거 테스트 수를 현재 점검 상태와 구분

### Added (상용 넷코드 내부 점검 — 진행 중)

- **상용 셀프호스팅 넷코드 점검 대장** — [[research/commercial-netcode-audit]]에 런타임 C# 44개 파일의 조사 대응표, 코드로 확인된 문제와 추가 재현 후보, 기준 테스트 결과, 최초 내부 완료 후 타사 비교라는 순서를 기록. `research/commercial-netcode-evidence.json`에 지정 모델의 실제 실행 메타데이터·테스트 원시 결과·기능별 배포를 연결하는 증거대장 신설. 아직 기능 미해결 항목이 남아 있으며 완료 또는 배포를 주장하지 않음

### Fixed (SEC-001 검토 r1 수정 — 미커밋 구현에 대한 fix pass)

- **와이어 10 재개 상한 정정** — MessageProtocol 문자열은 int32 4바이트 길이 접두 + UTF8이다(부모 실측 48바이트/44자). 기존 `1+44=45` 상한은 정상 재개 요청 전면 거절 버그. `MaxResumeRequestPayloadBytes=48`로 정정·상한 초과·불량 입력(잘림·위조 접두 — 리더가 선언 길이를 버퍼 대조 후 슬라이스하므로 위조 접두는 할당이 아닌 예외)은 **조용히 폐기**(미인증 경로의 메시지마다 예외 기록 = 공격자 제어 콘솔 폭격). ADR-0041·Package/CHANGELOG 1바이트 서술 동시 정정
- **디버거 클라 token 표시줄 괄호 누락 컴파일 오류 수리** + 전체 파일 괄호 균형 대조
- **Arena 진단 재설계** — 기존 데모 런타임을 명시적 정상 정지(고아 7777 리스너 방지)·재진입 가드 추가, 소유 대상을 비동적 마커(실제 서버 레지스트리 등록)로 전환 — ClientStop 동적 스폰 소거가 아바타를 파괴해 유예 단언이 깨지는 기존 LIF/REC 갭 회피. "마커 기반이지 아바타 복구 검증 아님" 명시
- **`ResumeRequestWireTests` 2종 신설** — 실제 MessageBufferWriter 페이로드를 생성 허브 `__ResumeRequest_Requested`(reflection)로 투입·PumpMain까지: 정상 48바이트 재개 성립·잘림/초과(49B)/위조 접두(100만 자 선언) 무소진·이후 정상 재개 성공 (core-direct 8종이 못 잡던 와이어 계층 회귀 방지)
- **Package/CHANGELOG 0.3.0 미배포 개발 이력 보충** (공개 태그는 0.2.2까지 — 0.3.0 Release로 오기 금지)·evidence.json 검토 r1 fix-pass 기록·audit 진행 근거 갱신

### Fixed (테스트 격리 보수 — 런타임 무변경)

- **EditMode `MoveSimulationTests.잘못된_페이로드는_버려지고_예외가_새지_않는다` 전수 실행 실패 수리** — 불량 페이로드 격리 계약(입력 폐기·예외 격리·오류 관측)은 엔진이 예외를 `UniNetEnvironment.LogFault`로 관측시키는 설계인데, `LogFault`는 프로세스 전역이라 이전 테스트가 `UniNetManager` 정적 초기화자(= `Debug.LogException` 배선)를 실행한 뒤면 테스트 러너가 그 예외 로그 자체를 실패로 처리(`Unhandled log message: '[Exception] EndOfStreamException...'`). 테스트가 이전 `LogFault` delegate를 보존→임시 capture로 교체→`finally` 복원하고, 잘린 입력에서 `EndOfStreamException` 관측 1건·null 페이로드 무관측·`LastAdoptedSeq==0`을 명시 단언하도록 수정 — 동작 계약을 숨기지 않고 검증. 런타임·공개 API·기능 문서 무변경 (테스트만 변경)

## [2026-10-13]

### Added (복제 주기 기본값 30Hz — /goal 후속, ADR-0040)

- **`NetworkUpdateFrequencyHz` 기본값 0 → 30** ([[0040-복제-주기-기본값-30Hz]]) — 정책을 설정하지 않는 프로젝트도 틱 레이트 전체 복제 대신 30Hz 스트리밍(스텝 병합)을 기본으로. `0` 설정으로 매 틱 전송 옵트인. 즉시 모드(P2 호환 경로)는 주기 무시 계약 유지. Arena의 명시적 30Hz는 기본값과 일치(데모 문서화 목적 유지)
- **테스트** — `UpdateFrequencyTests`에 기본값 30Hz 검증 추가(미도달 틱 보류·도달 틱 최신값), 주기 0 옵트인 테스트 명시적 설정으로 전환. EditMode 132/132
- **문서** — ADR-0040·features/replication-p3-policy·README·skills/uninet/SKILL.md

### Added (복제 배칭과 오브젝트별 전송 신뢰성 분리 — /goal "1~3까지 진행")

- **오브젝트별 복제 신뢰성 정책** ([[0039-복제-배칭과-신뢰성-분리]]·[[features/replication-batching-delivery]]) — `NetworkBehaviour.NetworkReplicationDelivery` (`Delivery.ReliableOrdered` 기본 / `Unreliable`). `Unreliable`은 와이어에서 Sequenced(유실 허용·순서 보장)로 전송 — `NetworkTransform`이 기본 적용
- **복제 틱 배칭 (wire 13)** — 커넥션별·틱별 신뢰/비신뢰 각 1개 배치(최대 2메시지). 생성 허브에 `SendReplicateBatch`·배치 수신자 추가, `UniNetBatchRegistry`(methodId→applier)로 어떤 어셈블리가 수신해도 전체 타입 적용. 배치 상한 1000B (Sequenced 단편화 불가 보호)
- **정지 시 신뢰 재전송** — Unreliable 오브젝트가 0.25s 이상 조용해지면 풀 상태를 신뢰 배치로 1회 재전송 (마지막 델타 유실로 클라가 영구 정지하는 구멍 봉합). **휴면 플러시 신뢰 강제** — `FlushNetworkDormancy` 깨어난 첫 델타는 신뢰로
- **Arena** — 플레이어 복제 주기 30Hz (NetworkTransform·ArenaPlayer 슬롯 모두) — 60Hz 시뮬 스텝 2개가 델타 1개로 병합. 서버→클라 메시지 수 이동 시 ~240/s → 커넥션당 틱당 최대 2개로 절감
- **테스트** — EditMode `ReplicationDeliveryBatchTests` 7종 (배치 묶음·신뢰성 라우팅·정지 재전송·플러시 강제·배치 상한 분할). 기존 테스트 채널에 배치 언팩 추가. EditMode 131/131·PlayMode 27/27
- **문서** — ADR-0039·features/replication-batching-delivery·README·skills/uninet/SKILL.md·00-INDEX·arena-shooter

### Changed (파괴적 — 와이어 포맷)

- **`UniNetInfo.Version` 0.3.0** — 와이어 포맷 변경(배치 메시지 + 신뢰성 라우팅). 구버전 혼속은 ADR-0028 핸드셰이크가 VersionMismatch로 거부. `package.json` 동기
- 복제 틱 전송 경로가 개별 `SendReplicate`에서 신뢰성별 배치(`SendReplicateBatch`)로 전환 — `IUniNetSystemChannel` 구현체 7곳(테스트 채널) 동반 갱신. 스폰·캐치업·OwnerUpdate 등 이벤트 경로는 기존 신뢰 개별 전송 유지

### Added (상태 기반 이동 예측 일반화 — /goal "이동 동기화 확장성")

- **`MoveSimulation<TInput, TState>` 엔진** ([[0038-상태-기반-이동-예측-일반화]]·[[features/movement-prediction|movement-prediction]]) — 게임 정의 입력·상태 구조체 + 순수 스텝 규칙(ADR-0020 코덱 계약) 기반 고정 스텝(기본 60Hz) 시뮬레이션. 서버 입력 큐(용량 8·단조 검증·불량 페이로드 기각)·소유 클라 히스토리 링(128)·롤백(서버 상태 blob 복원 → 미승인 입력 재생)
- **점프·대시·구르기·텔레포트 지원** — 속도·쿨다운 같은 이동 상태가 롤백에서 정확 복원(무상태 재생 반례 단언 테스트). 텔레포트는 `SetNetworkPosition` 상태 리셋+재앵커
- **와이어** — 입력 blob `[Message] UniNetBlobEnvelope`(UniNet.Unity 소속 — MP 소스젠 애널라이저 스코프)로 `RpcSubmitMove(seq, envelope)` 스트림·상태 blob은 OwnerOnly 복제(인스턴스 교체=전체 치환). 제너레이터 무변경
- **Arena** — 점프(Space)·대시(Shift, 쿨다운)·텔레포트(T) 실구현. 이동 입력 스트림 전환(기존 변경시 전송→고정 스텝 스트림)
- **테스트** — EditMode `MoveSimulationTests` 7종 + `NetworkTransformComponentTests` 재작성 4종, PlayMode Arena `호스트_점프_대시_텔레포트_상태_시뮬레이션` + `NetworkTransformPlayTests` 재작성 3종. EditMode 118/118·PlayMode 27/27
- **문서** — ADR-0038·features/movement-prediction(ADR-0013·0037 문서 갭 해소)·README·skills/uninet/SKILL.md·00-INDEX·arena-shooter

### Removed (파괴적 — 무상태 이동 계약 철회)

- `NetworkTransform.MovementStep`/`MovementRule`/`SubmitMove`/`PredictOwner`/`SoftRate`/`FullReconciliation` — `MoveSimulation` 주입 계약으로 대체(소비자 Arena·테스트 전부 동반 마이그레이션). 재시뮬 dt `Time.deltaTime` 근사도 고정 스텝으로 해소(ADR-0037 부담 사항 종결)
- 구 테스트 `FullReconciliationTests`·`FullReconciliationRollbackTests` — 엔진 테스트로 계승·삭제

### Fixed (리모트 렌더링 — 텔레포트 슬라이드·한 박자 지연)

- **원인 ① 텔레포트가 미끄러짐** — SnapshotBuffer.TrySample이 인접 두 샘플을 선형 보간하므로 텔레포트 샘플이 들어오면 이전 위치↔목적지를 샘플 간격(~16ms)에 걸쳐 통과하며 렌더 → 수정: 축별 마지막 샘플 대비 점프가 max(SnapThreshold, 3×변위EMA) 초과면 해당 축 버퍼 클리어 후 새 샘플 단독 홀드(불연속은 스냅으로 렌더, 보간 통과 없음). 변위 EMA 항은 고속 이동의 병합 샘플(한 델타에 2스텝 분) 오판 방지 — 리뷰 라운드 1
- **원인 ② 한 박자 느림** — 리모트 렌더가 Now − InterpolationDelay(0.12s 고정)로 그려져 밀집 스트림에서도 항상 최대 지연 적용 → 수정: InterpolationDelay를 최대치로 재정의하고 도착 간격 EMA 기반 적응 지연(3×갭, 하한 0.03s, 상한=InterpolationDelay) — 60Hz 스트림에서 유효 지연 ~0.05s로 수축. 도착 추적은 3축 전체 노티파이가 박자(수직 전용 이동 포함), 동일 델타 내 중복 발화는 억제 — 리뷰 라운드 1
- **원인 ③(추가 발견) 복제전용 리모트 미인터폴레이션** — Simulation==null 리모트가 원시 권위 좌표를 렌더(구 코드는 항상 인터폴레이션) → Update 분기 재구성으로 리모트는 항상 인터폴레이션
- **테스트** — EditMode `NetworkTransformRemoteRenderTests` 6종(텔레포트 스냅+재개·적응 지연 수축/최대치 유지·복제전용 리모트 보간·고속 병합 샘플 비오판·수직 전용 지연 수축). EditMode 124/124·PlayMode 27/27

## [2026-10-12]

### Added (예측 full CSP&R 내장 — /list 항목 12)

- **NetworkTransform.FullReconciliation** ([[0037-예측-full-CSPnR-내장]]) — 옵트인(true 시) 소유 클라 리컨사일이 소프트/스냅 대신 롤백+재시뮬레이션: 입력 시퀀싱(seq++)·서버 에코(_ackSeq OwnerOnly Replicated)·입력 히스토리 링버퍼(128)·불일치 시 서버 위치로 롤백 후 미승인 입력 재시뮬·승인분 히스토리 폐기. 기존 소프트/스냅은 기본값(false) 유지
- **테스트** — EditMode `FullReconciliationTests` 2종(리컨사일 축 스냅/소프트 경계·롤백 임계 제곱 거리 판정) + `FullReconciliationRollbackTests` 2종(리플렉션 OnAckSeqChanged 롤백 경로·텔레포트 재앵커). e2e는 Arena PlayMode(FullReconciliation=true 전환)
- **Arena 전환** — ArenaPlayer._nt.FullReconciliation = true 설정 (롤백+재시뮬로 이동 예측 전환)
- **문서** — ADR-0037·README·skills/uninet/SKILL.md·00-INDEX

### Added (에디터 디버깅 툴 — /list 항목 11)

- **UniNetDebuggerWindow** ([[0036-에디터-디버깅-툴]]) — Window → UniNet → Network Debugger. Play Mode 세션 실시간 표시: 연결 목록(connId·RTT·플레이어·씬 준비·레이트 드롭·세션 토큰)·트래픽 통계(ADR-0029)·등록 오브젝트(netId·타입·소유자·동적)·서버 설정·클라 상태. 읽기 전용·자동 리프레시
- **문서** — ADR-0036·README·skills/uninet/SKILL.md·00-INDEX

### Added (씬 전환 동기화 — /list 항목 10)

- **서버 주도 씬 전환** ([[0035-씬-전환-동기화]]) — `NetworkServer.LoadScene(sceneName)` 전 연결 브로드캐스트(와이어 11)·클라 보고(와이어 12) 시 준비 표시·전원 준비 시 `AllClientsSceneLoaded` 이벤트 발화. 연결 해제 시 게이트 재판정(마지막 연결 퇴장으로 게이트 완성 가능). 후발 접속자도 진행 중 전환에 참여(캐치업 시 SendLoadScene 재발송). 제너레이터 0.2.7
- **클라 자동 흐름** — 와이어 11 수신 → `UniNetManager.OnSceneTransitionRequested` → SceneManager.LoadScene → ADR-0025 재등록 → 드라이버 sceneLoaded 콜백에서 `ReportSceneLoaded` 자동 전송
- **테스트** — EditMode `SceneTransitionTests` 4종(브로드캐스트·전원 보고 게이트 발화·이씬 보고 무시·후발 접속자 재발송)
- **문서** — ADR-0035·README·skills/uninet·00-INDEX

### Added (재접속 세션 보존+재부착 — /list 항목 9)

- **유예 세션·재부착** ([[0034-재접속-세션-보존-재부착]]) — `NetworkServer.SessionGraceSeconds`(기본 0=비활성) 설정 시 연결 해제 후 소유 오브젝트+플레이어 매핑을 토큰 키 유예 세션으로 보존(ReassignOwnership이 유예 소유자 스킵·드라이버 Update가 SweepGraceSessions 만료 정리). Welcome에 세션 토큰(증가 ulong) 탑재·클라는 SessionToken 보관
- **재부착 와이어 10** — 클라 재접속 시 생성 허브가 자동 ResumeRequest(토큰) 전송 → 서버 `ResumeSession(token, newConnId)`이 소유 오브젝트를 새 connId로 이전·OwnerUpdate 전파·매핑 복원 (제너레이터 0.2.6)
- **클라 API** — `UniNetManager.ReconnectAsync(address, port, options)` — 이전 토큰 계승 ClientAsync. ClientAsync 자체도 토큰 계승하므로 일반 재호출도 자동 재개
- **테스트** — EditMode `ReconnectGraceTests` 4종(유예 보존·재부착 이전·만료 후 입양·유예 비활성 즉시 재배정)
- **문서** — ADR-0034·README·skills/uninet/SKILL.md·00-INDEX

### Added (하트비트 타임아웃 튜닝 노출 — /list 항목 8)

- **`UniNetEndpointOptions.DisconnectTimeoutMs`** ([[0033-하트비트-타임아웃-튜닝-노출]]) — 유지(하프오픈) 타임아웃 튜닝(0=전송 기본 5000ms·양수=적용). **상류 릴리스 경로(사용자 선택 A)**: DRPC 공개 API에 전달 경로가 없어 DS_RPC 3.6.1에 `RpcEndpointOptions.DisconnectTimeoutMs`·`CreateTransportOptions(disconnectTimeoutMs)` 전달 추가(로컬 피드 패킹 — nuget.org 3.6.0에는 없는 기능)
- **기반 스택 동반 갱신** — DRPC 3.5.0→3.6.1·Communication 2.7.0→2.7.1·MessageProtocol 3.2.0→3.2.1(형제 nupkg nuget.org→로컬 피드 확보)·update-dlls.sh 핀 갱신·DLL 재추출
- **테스트** — EditMode `HeartbeatOptionsTests` 2종(전달 계약 UniNet→DRPC→RUDP 전송 옵션 12345 왕복·기본 0=전송 기본 5000ms 유지). 전체: EditMode 102/102·PlayMode 25/25 — 기반 스택 갱신 후 전 스위트 회귀 없음
- **문서** — ADR-0033·README·skills/uninet/SKILL.md 설정 예시·00-INDEX. DS_RPC 저장소 문서(changelog·README·skills/drpc) 동기

### Added (RPC 레이트리밋 — /list 항목 7)

- **커넥션별 ServerRpc 레이트리밋** ([[0032-커넥션별-ServerRpc-레이트리밋]]) — `NetworkServer.ServerRpcRateLimitPerSecond`(호출/초, 0=무제한 기본). 생성 디스패치 람다가 핸들러 실행 전 고정 1초 창 게이트(제너레이터 0.2.5) — 초과 드롭(빈 응답)·경고 로그는 ADR-0016 정적 스로틀 재사용. 상태는 연결 레지스트리와 분리된 ConcurrentDictionary(디스패치 스레드 무경합·Stopwatch 시계)로 연결 분리 시 해제
- **통계 노출** — `RateLimitedServerRpcDrops`(전체)·`GetRateLimitedServerRpcDrops(connId)`
- **테스트** — EditMode `RpcRateLimitTests` 3종(무제한 기본·플러드 드롭 집계(13발/한도3 → 드롭10)·창 갱신)·PlayMode `RpcRateLimitPlayTests` 1종(동시 프레임 40발 플러드 → 실행 ≤한도·드롭 30+ 집계 — 생성 디스패치 경로 e2e)
- **Sandbox 예시** — Arena가 `ArenaConfig.ServerRpcRateLimitPerSecond`(120 — 정상 피크 약 20/s의 여유 상한) 설정
- **문서** — ADR-0032·monobehaviour-rpc-replicate·README·skills/uninet/SKILL.md·00-INDEX

### Added (플레이어 오브젝트·연결 매핑 — /list 항목 6)

- **connId↔플레이어 오브젝트 매핑 API** ([[0031-플레이어-오브젝트-연결-매핑]]) — `NetworkServer.SetPlayerObject(connId, netId)`(0=해제)·`ClearPlayerObject`·`GetPlayerObject`·`GetPlayerConnection`(역조회). 아바타 스폰 시 등록, 연결 분리 시 자동 해제. 선언적 계약 — SetOwner 소유권 이전이 매핑을 이동시키지 않음
- **퇴장 일괄 정리 헬퍼 2층** — Core `NetworkServer.DestroyObjectsOwnedBy`(네트워크 파괴만 — 등록 해제·와이어·가시성) + Unity `UniNetManager.DestroyObjectsOwnedBy`(로컬 GO 파괴 포함 — 게임 호출 대상). 서버 측 엔트리 기반으로 해당 연결 소유 동적 오브젝트만 정확히 파괴(씬 스캔 제거·씬 오브젝트 제외). 매핑은 ClientDisconnected 발화 후 해제(핸들러 내 GetPlayerObject 읽기 가능 — 순서 계약)
- **테스트** — EditMode `PlayerMappingTests` 4종(등록/조회/역조회·분리 자동 해제·명시 해제 2경로·소유 동적만 선택 파괴+전파)
- **Sandbox 전환** — Arena가 아바타 스폰 시 매핑 등록·퇴장 정리를 `DestroyObjectsOwnedBy`로 전환(FindObjectsByType 스캔 제거)
- **문서** — ADR-0031·connection-lifecycle 갱신·README·skills/uninet/SKILL.md·00-INDEX

### Added (명시적 소유권 이전 API — /list 항목 5)

- **`NetworkServer.SetOwner(netId, connId)`** ([[0030-명시적-소유권-이전-API]]) — 살아있는 오브젝트의 소유권을 서버가 다른 연결로 이전(아이템 줍기·탈것·점령 등 상용 패턴). 기존 OwnerUpdate 와이어(시스템 메시지 2)로 전 연결 전파 — 신규 와이어·제너레이터 변경 없음. connId 0 = 방치(다음 재배정 패스가 고아 입양), 명시 소유권은 조인/리브 관계없이 유지(기존 KEEP 정책 승계). 미지 netId → false
- **테스트** — EditMode `OwnershipTransferTests` 3종(이전+전파·미지 false·방치→재배정 입양)·PlayMode `OwnershipTransferPlayTests` 1종(실세션 IsOwner 해제/재취득 왕복)·2-프로세스 `OWNERSHIP-TRANSFER PASS`(세션 중 해제·재부여 전파 관찰 — 클라 샘플링이 춤 관찰까지 대기하도록 수정)
- **Sandbox 예시** — Arena K키 소유권 순환 데모(첫 아바타 소유자를 다음 연결로 이전 + HUD 안내)·2Proc 러너 소유권 춤 단계
- **문서** — ADR-0030·monobehaviour-rpc-replicate 소유권 서술 갱신·README·skills/uninet/SKILL.md·00-INDEX

### Added (네트워크 통계 API — /list 항목 4)

- **트래픽 카운터·RTT·큐 깊이 조회 API** ([[0029-네트워크-통계-API]]) — `UniNetTrafficCounters`(송수신 페이로드 바이트·패킷, Interlocked)를 생성 허브 전 송수신 경로에 계측(제너레이터 0.2.4). `NetworkServer.TrafficStats`·`NetworkClient.TrafficStats`. 측정 계약: RPC 파라미터 페이로드 바이트(와이어 프레이밍·전송 오버헤드 제외 — 애플리케이션 대역폭 관점)
- **자체 RTT 프로브(와이어 8/9)** — 클라 1초 주기 핑 → 서버 에코 + `ServerConnection.RttMs`(클라 보고 피기백). 클라 `NetworkClient.RoundTripTimeMs` EMA(α=0.25). Stopwatch 도메인 채택 — 디스패치 스레드에서 Unity 시계 예외 발생 실증 후 교체(메인 스레드 전용 제약 회피)
- **큐 깊이 관측** — `NetworkServer.DeferredSendCount`(P3 예산 지연 큐)·`UniNetEnvironment.PendingMainActions`(메인 펌프 대기열)
- **테스트** — EditMode `NetworkStatsTests` 3종(카운터 누적·예산 지연(2델타/8B — 기아 방지 강제전송 규칙 반영)·큐 깊이)·PlayMode `NetworkStatsPlayTests` 1종(실세션 양단 카운터 증가·RTT 측정·서버 커넥션 RTT 보고)
- **Sandbox 예시** — Arena 5초 주기 통계 라인(ArenaHud.LastNetStats HUD 표시 + 서버 로그 — 송수신 KB/pkt·지연큐·RTT)
- **문서** — ADR-0029·기능 문서 network-statistics.md 신규·README·skills/uninet/SKILL.md·00-INDEX

### Added (프로토콜/빌드 버전 핸드셰이크 — /list 항목 3)

- **버전 선언-비교 핸드셰이크** ([[0028-프로토콜-빌드-버전-핸드셰이크]]) — `UniNetEndpointOptions.ProtocolVersion`(기본 = 패키지 버전, 게임 빌드 버전 오버라이드)을 클라가 접속 직후 자동 선언(와이어 시스템 메시지 7)하고 서버가 `NetworkServer.ExpectedProtocolVersion`과 비교. 불일치 클라는 `VersionMismatch` 사유 킥으로 거부(ADR-0027 인프라 재사용 — 거부 사유가 클라에 전달돼 강제 업데이트 UX 분기 가능). Welcome에 서버 버전 필드 추가(`NetworkClient.ServerProtocolVersion`). 제너레이터 0.2.3
- **테스트** — EditMode `VersionHandshakeTests` 3종(불일치 거부·일치 수용·검사 비활성)·PlayMode `VersionMismatchPlayTests` 2종(실세션 불일치 거부·커스텀 일치 접속+서버 버전 수신)·2-프로세스 `VERSION-MISMATCH PASS`(킥 후 잘못된 버전 재접속 거부 — 기존 전 단계 PASS 유지)
- **Sandbox 예시** — Arena가 `ArenaConfig.ProtocolVersion`("arena-1")을 양단 옵션으로 선언(빌드 버전 사용 예시)·2Proc 러너 버전 불일치 단계·2Proc 프로젝트 동기화
- **문서** — ADR-0028 신규·connection-lifecycle 갱신·README·skills/uninet/SKILL.md 갱신·`UniNetInfo.Version` 0.2.2로 정합(package.json 동기, 핸드셰이크 기본값으로 기능적 의미 부여)

### Added (킥·연결 종료 사유 — /list 항목 2)

- **서버 강제 퇴장 API·와이어 종료사유 전달** ([[0027-킥-연결-종료-사유]]) — `NetworkServer.DisconnectClient(connId, reason)` (사유 공지를 와이어에 플러시한 뒤 150ms 유예 후 전송 폐쇄 — SendAsync는 큐 등록만이라 유실됨을 실증해 SendAndFlush+유예로 해결). `UniNetDisconnectReason` enum(None/ClientStopped/ServerShutdown/Kicked/ConnectionLost)·와이어 시스템 메시지 6 신설(제너레이터 0.2.2)
- **클라 종료 사유 노출(파괴적 변경)** — `UniNetManager.ClientDisconnected`가 `Action<UniNetDisconnectReason>`로 서명 변경. 서버 종료/네트워크 유실/킥 구분. `ServerStopAsync`는 전 연결에 ServerShutdown 공지 후 리스너 폐기. 자발 `ClientStop` 미발화 계약 유지
- **테스트** — EditMode `DisconnectNoticeTests` 3종·PlayMode `DisconnectReasonPlayTests` 2종·LifecycleEventPlayTests 서버 정지 사유 검증 추가·2-프로세스 `KICK-REASON PASS`(킥 왕복 — 기존 3종 PASS 유지, 양단 score=89)
- **Sandbox 예시** — Arena 클라 HUD에 퇴장 사유 표시(킥/서버종료/유실 구분 안내)·2Proc 프로젝트 Fixtures 동기화
- **문서** — ADR-0027 신규·connection-lifecycle 기능 문서 갱신·README·skills/uninet/SKILL.md 갱신(마이그레이션: 구독자 서명 변경 필수)

### Fixed (그리드 가시성 cull=0 계약 정합 — /list 항목 1)

- **클라→서버→다른 클라 이동 동기화 단절 근본 해소** ([[0026-그리드-가시성-cull0-계약-정합]]) — 그리드 가시성 활성 시 컬 거리 미설정(cull=0) 오브젝트도 그리드 반경 밖이면 연결별로 컬되던 것(P3 계약 "cull 0 = 항상 관련" 위반)을 복원. `IsRelevant` 그리드 분기가 cull>0 오브젝트에만 멤버십 판정을 적용(자체 컬 거리와 AND)하고, cull=0은 전 모드에서 항상 관련
- **Arena 예제 정리** — ArenaBootstrap의 뷰어 위치 주입 제거(소규모 아레나는 컬 거리 설정 오브젝트가 없어 데드 웨이트였음). SetVisibilityGrid 호출은 선행 세션에서 이미 제거된 상태. P4 전환으로 총알이 제거된 뒤 사용처가 없던 고아 상수 4종(BulletSpeed·BulletLifetime·BulletUpdateFrequencyHz·BulletCullDistance)도 정리
- **테스트 결정성 수리(사전 존재 결함)** — 에디터에서 Enter Play Mode 도메인 리로드 비활성 시 EditMode와 PlayMode 스위트가 한 도메인을 공유해 ADR-0016 정적 로그 스로틀 상태가 스위트 간 유출되고, 소유권 거부 로그 예측 테스트가 재현성 있게 실패하던 것을 확인 후 수리. `ResetRejectionLogThrottleForTests()` internal 훅(제품 동작 무변경)을 추가하고 양 테스트 SetUp에서 호출. 배치 모드(별도 프로세스)는 본래 무관
- **회귀 테스트 신규** — `그리드_활성_시_cull_미설정_오브젝트는_반경_밖이어도_항상_관련이다`. 기존 그리드 컬 테스트는 cull>0 픽스처로 갱신(그리드 판정 대상 계약 반영)

## [2026-10-08]

### Fixed (씬 로드 재등록 지연 실행 — v0.2.2)

- **0.2.1 훅의 리슨서버 교착 수리** ([[0025-접속-후-씬-로드-재등록]] 개정) — `sceneLoaded` 콜백 안의 즉시 등록이 «펌프 → 디스패치 → LoadScene → sceneLoaded → 등록(락·스냅샷)» 재진입을 만들어 클라이언트 메인 스레드를 동결시키던 것(ck-darkness 3-EXE 결정적 재현)을, `QueueOnMain` 지연 실행(다음 프레임 펌프 배수)으로 수리. 소비자 체감 변화 없음(씬레디 게이트 계약 유지)

### Fixed (접속 후 씬 로드 재등록)

- **접속 후 로드되는 씬의 오브젝트 자동 재등록** (ADR [[0025-접속-후-씬-로드-재등록]]) — 씬 오브젝트 등록이 `ServerAsync`/`ClientAsync` 시점 1회만 돼, 로비 접속 → 전투 씬 로드 흐름에서 늦게 로드된 씬의 NetworkBehaviour 가 양단 미등록(→ `IsServer=false` → RPC 송신 조용한 no-op)으로 남던 것을 수리. 드라이버에 `sceneLoaded` 재등록 훅(프로세스 수명 1회 구독), 재등록은 등록 플래그로 멱등 스킵(스냅샷 초기화 재실행 차단). 소비 사고: ck-darkness 씬 귀속 연출(구역·고치·낙석) 전체 미전달 회귀
- **내부 API**: `RegisterAllToServer/Client` 반환값 신규(신규 등록 수) · 신규 로그 `[UniNet] 씬 로드 네트 등록 — {씬}: 서버 +N, 클라 +M`

### Added (테스트)

- **`SceneLoadRegistrationTests`** (PlayMode) — 호스트 접속 후 LateScene 애디티브 로드 → 양단 등록·멀티캐스트 왕복·재등록 스킵 검증. 테스트 씬 자산 `LateScene.unity` + 빌드세팅 등록은 배치 베이커 `LateSceneBaker`(`-executeMethod UniNet.Tests.LateSceneBaker.Bake`) 로 생성

### 검증

- PlayMode 18/18 (`Builds/tests-playmode-a25b.xml`) · EditMode 80/80 (`Builds/tests-editmode-a25.xml`) — 배치 모드

## [2026-10-06]

### Deployed (v0.2.0)

- **v0.2.0 태그 배포** — 커밋 1e2c697·태그 푸시 → CI 2종 success → GitHub Release [UniNet v0.2.0](https://github.com/BIGSUNGG/UniNet/releases/tag/v0.2.0) 자동 생성. 릴리스 노트는 `Package/CHANGELOG.md` 0.2.0 섹션을 **영어·소비자 관점으로 재작성**(Highlights·Breaking changes & migration·0.1.2 미배포분 포함). README·deployment.md 설치 태그 v0.2.0 갱신

### Changed (스폰 시스템 전면 교체 — 파괴적)

- **Fusion식 spawnable 프리팹 스폰 시스템** (ADR [[0024-Fusion식-spawnable-프리팹-스폰-시스템]]) — `NetworkInstantiate`가 `NetworkSpawnable` 마커(프리팹 루트 부착, 에디터 저장 시 프리팹 GUID 해시 ID 각인)가 붙은 프리팹만 스폰. 스폰 메시지에 프리팹 ID 추가, 클라는 베이크 테이블(`UniNetPrefabTable`, Resources 자동 생성)로 자기 프리팹 사본을 인스턴스화 — **양단 프리팹 에셋 존재 필수**. 한 타입 프리팹 N개 허용
- **폐기**: `RegisterPrefab<T>` 공개 API·소스젱 기본 팩토리·ADR-0014 서브 자동 복원 (구성 불일치는 자동 복원 대신 거부)·런타임 템플릿 스폰 경로. 제너레이터 팩토리 방출 제거(0.2.0)
- **신규**: `NetworkInstantiate(original, position, rotation, configure)` 4인자 오버로드·고스트 catch-up 방어(파괴 인스턴스 transform 접근 방어)
- 호출처 전수 재작성: Arena(프리팹 에셋 베이커 포함)·TwoProcessRunner·PlayMode/EditMode 테스트 — 테스트 프리팹 5종 배치 베이커로 생성·커밋

### 검증

- EditMode 80/80 (신규 SpawnablePrefabTests 4종 — 게이트 거부·프리팹 2종 동시 스폰·테이블 해석) · PlayMode 17/17 · 2-proc 왕복 PASS 3종(DYNAMIC-SPAWN-DESTROY·MULTI-COMPONENT·SERIALIZATION, 양단 score=89 일치)

## [2026-10-01]

### Changed (씬 netId 정체성)

- **씬 오브젝트 netId 직렬화 안정 아이디로 교체** (ADR [[0023-씬-netId-직렬화-안정-아이디]]) — 에디터 씬 저장 시 NetworkBehaviour에 GameObject GlobalObjectId(씬 GUID+localId)의 FNV-1a 64 해시를 직렬화 각인. 기존 경로 해시는 미각인 오브젝트 폴백으로 강등. 이름 변경·형제 재배치·오브젝트 추가/삭제·DontDestroyOnLoad 이동·신구 빌드 버전 혼재에서도 양단 netId 일치. 와이어 포맷 불변(무합의 유지). 신규 에디터 어셈블리 `UniNet.Unity.Editor`(SceneNetIdPostprocessor) + `NetworkBehaviour._sceneNetId` 직렬화 필드
- **소유권 라운드로빈 테스트 기대값 갱신** — `소유권_라운드로빈_정책이_연결순서대로_배정된다`가 KEEP 소유권 정책 도입 때 미갱신된 기대값(8)을 현재 계약(4 — 재배정 2건×2연결, 생존 소유자 미재배정)으로 수정. 사전 존재 실패(base선 검증 — 본 변경 무관)

### Added (테스트)

- `SceneNetIdTests` 4종 — 직렬화 아이디 우선·폴백 해시·동적 선점·첫-읽기 고정 계약 (EditMode 80/80·PlayMode 17/17)

### 발견 (사전 존재 이슈 — 해소)

- **2-프로세스 검증 프로젝트 고장 → 복구·왕복 재검증 PASS** — `Builds/2ProcServer`·`2ProcClient`의 소스젠 출력 중복(CS0101×144) 근본 원인: ADR-0021 이전 NuGetForUnity 캐시의 제너레이터 DLL 3종(UniNet.CodeGenerator 0.2.1·DRPC.CodeGenerator 3.5.0·MessageProtocol.CodeGenerator 3.2.0)이 잔존해 패키지 동봉분과 **이중 로드** → 출력 2벌 생성. 중복 analyzer 3종 삭제로 복구, 왕복 재확보 (양단 score=89 일치·클라 PASS 3종). 재발 방지: 제너레이터는 패키지 동봉분 단일 공급원만 로드
- **소유권 라운드로빈 테스트 기대값 갱신** (위 Changed에서 처리)과 PlayMode `SubmitMove...` 파괴 타이밍 flaky — 단독/전체 재실행 통과, 재현 불규칙 (안정화 후속 과제 — ADR-0023)

## [2026-09-30]

### Changed (하네스 — Skills 동기화 규칙)

- **AGENTS.md 핵심 원칙 1에 Skills 갱신 bullet 추가** (ADR [[0022-사용자-가시-변경-skills-동기화-규칙]]) — 사용자 가시 변경(공개 API·동작 계약·UNINET0xx 진단·런타임 로그·설치 방법) 시 `skills/uninet/SKILL.md`를 같은 세션에서 반영하도록 의무화. 내부 리팩토링·테스트 등 스킬 무관 변경은 제외. [[harness]] 핵심 원칙에도 반영. doc-sync·reviewer·doc-guard 훅은 미변경 (사용자 결정 — AGENTS.md 한 곳만)

### Added (에이전트용 사용자 매뉴얼 스킬)

- **`skills/uninet/SKILL.md` 에이전트 스킬 신설** — 라이브러리 소비자(다른 프로젝트에서 UniNet을 쓰는 개발자·AI 에이전트) 관점의 영어 사용 매뉴얼. 표준 agent-skill 형식(YAML frontmatter `name: uninet` + 트리거 description)으로 pi·Claude Code·Codex 호환. 구성: Overview(정체성·설치·멘탈 모델·퀵스타트) / Core Usage(RPC 3종·Replicated/RepNotify/조건부·동적 스폰·소유권·수명주기) / Wrong Usage, Exceptions & Errors(UNINET001~015 진단 전수표 + 런타임 경고/오류 11종 + 조용히 틀어지는 오용 패턴 9종) / Advanced(대역폭 제어·커스텀 직렬화·FastArray·예측/리와인드·보안/전송 튜닝·스레딩/격리 모델) / Known Limitations. 원천: README·features 6종·제너레이터 진단 정의(UNINET001~015)·런타임 로그 원문(`[UniNet]` 접두어 한국어 메시지 그대로 수록 — grep 가능)
- **README.md에 스킬 안내 추가** — Documentation 표에 `skills/uninet/SKILL.md` 행 신설 (소비자 저장소 설치 안내 포함)

## [2026-09-29]

### Changed (README·Description 영어 재작성)

- **README.md 전면 영어 재작성** — `Features`·`Quick Start` 필수 목차 신설 + Requirements·Usage·Sample·Repository layout·Documentation·Release 구성(DS_Communication·DS_MessageProtocol·DS_RPC README 문체 기준). 구현 기능 전수 명시 — features 6건·roadmap 구현 완료 항목(P1~P4)·v0.1.1 소유권 API(명시적 소유자 스폰·ReassignOwnership·ServerChanged)까지 대응, 임베디드 누락 0건. 배포 소비자 관점 재구성, 상대 링크 전건 유효성 검증
- **Package/package.json 사용자 가시 텍스트 영어화** — `description`(서버 권위 프레임워크 소개+기능 요약)·`samples[].description` 재작성. displayName·버전 등 나머지 필드 무변경, 유효 JSON 유지

### Added (v0.1.1 — 명시적 소유권 스폰)

- **명시적 소유자 동적 스폰** — `NetworkInstantiate(original, ownerConnId)` · `NetworkServer.RegisterDynamicObject(components, ownerConnId=0)`. 소비자(ck-darkness)의 토큰 소유권 게이트(스푸핑 방지 불변식) 지원 — 접속 순간 그 접속 소유 스폰, 재접속·재시작에도 소유권 유지
- **`UniNetEnvironment.ServerChanged`** — 서버 인스턴스 설정 시점(접속 수락 전) 메인 스레드 이벤트. `NetSession` 같은 씬 컴포넌트의 폴링 없는 라이프사이클 후크

### Fixed (v0.1.1 — 소유권·세션 잔재)

- **`ReassignOwnership` 고아 정책** — 살아 있는 소유자는 그대로 유지, 고아(소유자 0·단절 접속)만 라운드로빈 재배정. 기존 전체 재배정은 재접속 시 살아 있는 토큰 소유권을 훔쳤다
- **스테일 동적 스폰 잔재** — `NetworkBehaviour.IsDynamicSpawn` 마커로 씬 등록 스킵(낡은 판 잔재가 새 세션 동적 netId와 충돌), `ClientStop`/`ServerStop`에서 `SweepDynamicSpawns()` 파괴 (이중 조인·오소유 읽기 방지)
- 코드는 ck-darkness 프로젝트에서 실전 검증된 임베디드 패키지 작업분을 역이식해 패키지 배포 채널로 통합

## [2026-09-28]

### Changed (UPM Git URL 배포 준비 — ADR-0021)

- **기반 스택 DLL 캡슐 UPM 전환** (ADR [[0021-DLL-캡슐-UPM-전환]] — 배포 채널 Git URL 확정)
  - **DLL 동봉** — `Package/Runtime/Dependencies/` lib DLL 12종 (DRPC 3.5.0 · MessageProtocol 3.2.0 · Communication 2.7.0 · LiteNetLib 2.1.4 · BouncyCastle 2.7.0), `Package/Runtime/UniNet.Unity/Analyzers/` 소스젠 3종 (DRPC·MessageProtocol·UniNet.CodeGenerator 0.2.1) RoslynAnalyzer 라벨·전 플랫폼 비활성. 소비자 git URL 한 줄 설치 — 추가 설정·피드 불필요
  - **NuGetForUnity 철거** — Sandbox manifest·packages.config·Assets/NuGet.config·Assets/Packages·Packages/NuGet·`.locked` 아티팩트 제거. 개발 형태 = 배포 형태 통일 (루트 `Sandbox/NuGet.config`는 제너레이터 빌드용 유지)
  - **UPM 표준 구조** — `Samples~/Basics`(최소 동작 샘플), `Documentation~/index.md`(퀵스타트), `LICENSE.md`, `CHANGELOG.md`, package.json samples 등록. README 설치 섹션·개발 환경 갱신
  - **도구** — `Package/tools/update-dlls.sh`(기반 스택 버전 갱신: nupkg 추출+제너레이터 빌드), `Package/tools/verify-install.sh`(신규 프로젝트 임포트·컴파일·샘플 검증), `Package/tools/validate-package.sh`(패키지 정적 검증 — CI 공용). 절차 문서 [[deployment]] 신규

### Added (GitHub Actions CI/CD + v0.1.0 배포)

- **`.github/workflows/upm.yml`** — CI( push/PR→main 정적 검증: package.json·DLL 15종+메타·RoslynAnalyzer 라벨·UPM 표준 구조·NuGetForUnity 부재·플레이스홀더 부재) + CD(`v*` 태그 시 버전 정합 검사 통과면 GitHub Release 자동 생성 — CHANGELOG 해당 섹션이 릴리스 노트). Unity 라이선스 불필요(정적 검증만, 사용자 확정), Unity 테스트는 로컬 배치 게이트 유지
- **배포 저장소 확정·공개** — [BIGSUNGG/UniNet](https://github.com/BIGSUNGG/UniNet) (ADR-0021 배경 갱신: 사설→공개). 저장소 주소 플레이스홀더 전부 치환 (README·Document·Documentation~)
- **`Package/CHANGELOG.md` `## 0.1.0` 섹션** — 태그 정합 검사용 버전 섹션 추가
- **검증**: validate-package.sh 태그 모드 PASS + 음성(불일치 태그 감지) · CI/CD v0.1.0 실행·Release 생성 실측 · **실제 소비자 URL(GitHub https + #v0.1.0) 신규 프로젝트 설치·컴파일 PASS** · 첫 CI 적발 이슈: .gitignore `*~` 규칙이 `Samples~`/`Documentation~` 추적 제외 → 예외 규칙 추가 수정
  - **검증**: Unity 컴파일 에러 0 · **EditMode 76/76** · **PlayMode 17/17** · 신규 프로젝트 임포트 PASS

## [2026-09-24]

### Added (직렬화 사용 예시 — Sandbox)

- **`Sandbox/Assets/Scripts/Usage/SerializationUsage.cs` 신규** — ADR-0020 양 기능 사용법 예제 2종: `QuantizedWeapon`(양자화 Vector3 조준점 + 선택 Equals 억제 + float→byte 충전량) · `InventoryRig`(List 요소 델타 — Loot/Drop/Swap/DropAll 뮤테이터가 각각 Insert/RemoveAt/Set/Clear 오페 되는 것을 서버 측 코드로 시연 + T[] 커스텀 요소 직렬화)
- **`Sandbox/Assets/Editor/SerializationUsageDemo.cs` 신규** — 에디터 메뉴 `UniNet ▸ Usage ▸ 직렬화 사용 예시 (호스트 루프백)` — 에디트 모드에서 호스트 루프백을 띠우고 6초간 양 기능 동기화를 콘솔에 관찰 (에디트 모드 허브 등록은 리플렉션 일괄 등록 — CS0433 다중 어셈블리 충돌 회피)
- **검증**: Unity 컴파일 에러 0 · 메뉴 실행 실측 — 양자화 델타(12.34 동기 + 같은 버킷 12.349 억제로 노티 무증가)·`[101,202,303]→[999,303]` 오프 리플레이·prev 얕은 복사·slots T[] 복원 콘솔 확인 · **EditMode 76/76 회귀 없음**

### Added (FastArray 구현 — ADR-0020 기능 2/2, 목표 완결)

- **`T[]`/`List<T>` [Replicated] 필드의 요소 단위 델타 동기화 구현** (ADR [[0020-직렬화-배열-델타-유니넷-단독-구현]] 기능 2 — 기능 문서 [[features/fastarray-delta|fastarray-delta]])
  - **와이어** — 델터: `[tag=0][opCount:u16]{[op:u8][idx:u16][elem]}*` (옵: Set/Insert/RemoveAt/Clear) · 전체(스폰/캐치업): `[tag=1][count:u32][elem]*`. 요소 직렬화 규칙은 스칼라 필드와 동일(기본형·string·[Message]·Serializer 지정 — 컬렉션에서 Serializer는 요소 단위 적용). 참조형 요소는 null 플래그로 왕복
  - **diff** — 공통 prefix/suffix 제외 후 중간 구간: 동일 길이면 Set 배치, 다르면 Remove+Insert (append는 순수 Insert) · Clear 단일 옵 · ReliableOrdered 전제 단순 리플레이(시퀀싱 불필요) · 요소 65,535 상한 초과 시 예외(틱 격리로 서브오브젝트만 스킵)
  - **제너레이터 0.1.9 → 0.2.1** — Parser 컬렉션 감지·요소 검증(진단 UNINET014/015 신설) + Emitter 필드별 생성 헬퍼 5종(dirty/write/writeFull/apply/copy) · `FieldDisplay` 수정(`global::string[]` CS1001 방지). nupkg 재배포 + Sandbox 스왑
  - **검증**: dotnet 빌드 녹색 · GenDump 진단 0 + UNINET014/015 음성 케이스 발화 확인 · 생성 코드 독립 컴파일 구문 검증 · Unity 컴파일 에러 0 · **EditMode 76/76** (기존 68 + 신규 8 — 서버/클라 인스턴스 분리 패턴) · **PlayMode 17/17** (기존 16 + 신규 1) · **2-프로세스 실기 PASS** (양자화 위치+요소 델타 동시 — `Sandbox-2proc-*.log` `[UNINET-2PROC] SERIALIZATION PASS`, 기존 검증 4종 회귀 없음)
- **ADR-0020 승인됨 전환** — roadmap 잔여 2행 → 구현 ✅ 갱신, upstream-blockers MP 2건 폐기 표기, 연구 문서 갱신 노트 정합 — 목표 계약의 doc-sync 항목 전부 완료

### Added (커스텀 NetSerialize 구현 — ADR-0020 기능 1/2)

- **`[Replicated(Serializer = typeof(T))]` 사용자 정의 필드 직렬화 구현** (ADR [[0020-직렬화-배열-델타-유니넷-단독-구현]] 기능 1 — 기능 문서 [[features/custom-netserialize|custom-netserialize]])
  - **속성** — `ReplicatedAttribute.Serializer` (Type, 선택). 정적 `Write(ref MessageBufferWriter, in T)` + `static T Read(ref MessageBufferReader)` 계약(선택 `Equals(in T, in T)` — 양자화 동일값 재전송 억제). 커스텀 직렬화기 지정 필드는 기본형·[Message] 외 타입(예: `Vector3`)도 허용 — Unity 타입 리플리케이션 해금
  - **제너레이터 0.1.5 → 0.1.9** — 서명 검증(오버로드·베이스 체인 전수 스캔, 진단 UNINET013 신설) + 생성 코드 분기 3곳(델타 비교·쓰기, 전체 쓰기, 읽기). 필드별 고유 변수(`__s{index}`)로 커스텀 Equals 필드 N개 공존 지원. nupkg 재배포 (Sandbox `Assets/Packages` + 로컬 피드 `C:/Projects/DS/unity-nuget`)
  - **서버 가용성 격리** — `UniNetEnvironment.LogFault` 훅 신설(Core는 UnityEngine 무참조 유지 — Unity 계층이 부트스트랩에서 연결). 리플리케이션 틱·WriteFull 경로(스폰/캐치업/가시성)에서 직렬화기 예외 시 해당 서브오브젝트만 건너뛴다(스냅샷 미갱신 → 다음 틱 재시도)
  - **검증**: dotnet 빌드 녹색 · GenDump 분기·음성케이스(UNINET013) 확인 · Unity 컴파일 에러 0 · **EditMode 68/68** (기존 60 + 신규 8: 왕복·양자화 델타·버킷 생략·Equals 기본 경로·WriteFull·RepNotify prev·듀얼 Equals 필드·operator== 없는 구조체 CS0019 회귀) · **PlayMode 16/16** (기존 15 + 신규 1: 루프백 RUDP 양자화 왕복·버킷 억제) · reviewer 4라운드 총 16건 이슈 수정 반영 (반드시 5·권장 11)
- **테스트 픽스처** — `Sandbox/Assets/Tests/Fixtures/QuantizedTank.cs` (커스텀 Equals 직렬화기 2종 공존 + 오버로드 허브(미끼 오버로드·상속 Read) — 검증기 오탐 회귀 방지)

### Added (직렬화 2종 UniNet 단독 구현 — 설계 문서)

- **커스텀 NetSerialize·FastArray의 MP 무수정 구현 전환 설계** (ADR [[0020-직렬화-배열-델타-유니넷-단독-구현]] 제안됨 — 승인 대기)
  - **기존 판정 철회 근거**: [[upstream-blockers]]의 "MP 코덱 계층 수정 전제"는 현 구조와 불일치 — 제너레이터가 필드별 직렬화 배선을 직접 생성(Emitter 3개 생성 지점), MP/DRPC는 `WriteBytes` 순수 바이트 전송층, `MessageBufferWriter`/`Reader` 프리미티브는 public으로 사용자 직렬화기 접근 가능. 기존 판정은 MP 네이티브 코덱 등록 방식에만 성립하는 전제였음
  - **[[features/custom-netserialize|features/custom-netserialize]] 신규** (설계중) — `[Replicated(Serializer = typeof(T))]` 정적 `Write(ref writer, in T)`/`Read(ref reader)` 쌍 계약·양자화·Unity 타입 해금·진단 UNINET013
  - **[[features/fastarray-delta|features/fastarray-delta]] 신규** (설계중) — `T[]`/`List<T>` 요소 단위 옵 인코딩(Set/Insert/RemoveAt/Clear)·섀도 diff·ReliableOrdered 전제 리플레이·진단 UNINET014/015
  - **미확정 사항 4건** 문서화 (선택 Equals 계약·RepNotify prev 방식·인덱스-옵 vs 안정 ID·RPC 파라미터 확장 순서) — 목표 계약 체결 시 권고안 전부 확정 (Equals 포함·얕은 복사·인덱스-옵·RPC v1 제외)
  - 문서 변경 — 설계 확정 단계 기록 (구현은 위 Added 항목 참조)

## [2026-09-22]

### Added (네트워크 프레임워크 비교 연구 문서)

- **주요 네트워킹 프레임워크 비교 보고서 신설** — `Document/research/network-framework-comparison.md`
  - **비교 대상 9계열**: UE Network Framework(패리티 목표)·Photon Fusion 2·Unity NGO 2.x·Netcode for Entities·FishNet·Mirror·Nakama/Colyseus/DarkRift·트랜스포트 계층(LiteNetLib 등)
  - **기능 매트릭스 3표**: 리플리케이션·RPC 핵심 17항목 / 예측·래그컴펜세이션·시간 4항목 / 배포·운영·생태계 10항목 (공식 문서 기준, 2026-09)
  - **UniNet에만 있는 것 5종** — UE급 P3 정책 세트(가시성·우선순위+기아 보정·휴면·주기·채널 예산)의 무료 셀프호스팅 탑재·단일 Unity 스택·보안 기본값(DTLS·소유자 강제)·계약 소스젠·공개 패리티 로드맵
  - **없는 것 7종** — 내장 Full CSP&R(훅만 제공)·커스텀 직렬화/배열 델타(상류 대기)·릴레이/매치메이킹 인프라·씬 관리/재접속·플랫폼 실증·생태계·DOTS급 스케일
  - **시사점**: FastArray 상류 해소 최우선 → 풀 CSP&R 컴포넌트화 검토 → 포지셔닝 문서화
  - 코드 무변경 — 문서만 추가 (리뷰 게이트 대상 아님)
- **00-INDEX에 research/ 영역 신설**

### Changed (코드 주석 전체 영어화 — 사용자 관점 규약 확립)

- **저장소 전체 코드 주석을 영어로 전환 + 라이브러리 사용자 관점 재작성** (ADR [[0019-코드-주석-영어화-사용자-관점-규약]] · 규약 [[conventions]])
  - **대상 78개 파일** — Package(UniNet.Core·UniNet.Unity 공개 API XML doc) · CodeGenerator(생성기 주석 + 생성 코드에 방출되는 주석 템플릿 `Emitter.cs`) · Sandbox(Arena 예제·Tests·에디터 툴). XML doc은 첫 문장 what + 사용자 계약(실행 주체·기본값·제약·호출 시점), 인라인은 why 중심으로 재작성
  - **경계** — 코드 로직·식별자·문자열 리터럴 무변경 (로그·예외 메시지의 한국어는 주석이 아니므로 유지). 생성물(obj/·.gendump-fixture.cs)은 제외 — 제너레이터 재실행 시 영어로 재생성
  - **검증**: 주석 제거 정규화 비교로 코드 무변경 입증(HEAD 대비 77파일 일치, Emitter는 생성-주석 템플릿 문자열만 변경) · dotnet 빌드 녹색 · Unity 컴파일 에러 0 · EditMode 60/60 · **reviewer 판정 CLEAN** — 주석-코드 대조 전수 확인(틀린 주석 0·정보 손실 0), 문자열 리터럴 집합 불변 확인
- **주석 규약 확립** — conventions에 주석 언어(영어)·관점(공개 API는 사용자 계약, 인라인은 why) 규약 추가 (ADR-0019)

### Changed (ServerRpc 검증 훅 — 자동 감지 제거, Validate 옵트인)

- **`_Validate` 자동 감지 제거 → `[ServerRpc(Validate = true)]` 옵트인** (ADR [[0018-ServerRpc-Validate-옵트인]])
  - **속성** — `ServerRpcAttribute.Validate` 신설 (기본 `false`). 훅 계약 현행 유지: `<RPC>_Validate`는 RPC와 같은 매개변수 + `Task<bool>` 반환, 서버 디스패치에서 소유자 강제(ADR-0016) 통과 직후 `await` — `false`면 `_Implementation` 미실행
  - **진단** — `Validate = true` + `_Validate` 누락 → 컴파일 에러(UNINET011 신설) · 시그니처 불일치 → 컴파일 에러(UNINET005 유지) · ServerRpc에 플래그 없이 `_Validate` 존재 → 경고(UNINET012 신설 — 옵트인 누락 실수 노출)
  - **ClientRpc/MulticastRpc 대상 아님** — 두 속성에 `Validate` 없음, 검증 훅은 서버 권위 경로에만 의미. 붙은 `_Validate`는 일반 메서드 취급(진단 없음)
  - **제너레이터 0.1.4 → 0.1.5** — nupkg 재배포 (Sandbox `Assets/Packages` + 로컬 피드 `C:/Projects/DS/unity-nuget`)
  - **마이그레이션** — in-repo `_Validate` 5곳 전부 옵트인: NetworkTransform.RpcSubmitMove · Arena.RpcSubmitAim · Arena.RpcFire · VerifyPlayer.RpcPing · VerifyPlayer.RpcDeliver
- **검증**: dotnet 빌드 녹색 · Unity 리프레시 컴파일 에러 0 (UNINET 진단 0 — 옵트인 5곳 훅 정상 연결) · **EditMode 60/60** · **PlayMode 15/15** (HostRoundtripTests `_Validate` 거부 경로 포함)

### Added (Net 정적 파사드 — 무한정자 스폰/파괴 호출)

- **`UniNet.Unity.Net` 정적 클래스** — `NetworkInstantiate`(3종 오버로드)·`NetworkDestroy`의 전달 전용 진입점. 파일 상단 `using static UniNet.Unity.Net;` 한 줄로 일반 `Instantiate`/`Destroy`처럼 한정자 없이 호출한다 (구현은 UniNetManager에 그대로 — 전달만). 사용례: ArenaBootstrap(라이브 에디터 루프백 검증)
- **검증**: 에디터 리프레시 컴파일 에러 0 · **EditMode 60/60** · **PlayMode 15/15** (라이브 에디터 Test Runner)

### Changed (동적 스폰 API — Spawn 제거, NetworkInstantiate 통합)

- **`UniNetManager.Spawn(instance)` 제거 → `NetworkInstantiate` 3종 오버로드로 통합** (ADR [[0017-동적-스폰-NetworkInstantiate-통합]] — ADR-0009의 Spawn 계약 대체)
  - `NetworkInstantiate(GameObject original)` / `(original, position, rotation)` / `(original, Action<GameObject> configure)` — 원본(프리팹·템플릿) 복제 + netId·소유권 배정 + 전 클라 스폰 전파까지 한 호출, **반환값이 등록된 인스턴스** (원본은 호출측 소유로 남는다)
  - **configure 콜백** — 복제 직후·전파 직전에 클론으로 실행. `Object.Instantiate`가 직렬화 필드(public·[SerializeField])만 복사하므로 private [Replicated] 초기화(InitialOnly 기준선)는 이 콜백에서 세팅한다 ([SerializeField] 강제·실수 시 조용한 상태 유실 방지)
  - `NetworkDestroy`는 유지(파괴 겸 convenience — 등록 해제+전파+로컬 파괴, 클라 고스트 파괴)
  - 가드 — 서버 미실행·NetworkBehaviour 부재 시 경고 후 null 반환. 255 상한 초과 시 인스턴스 폐기(플레이 Destroy/에디트 DestroyImmediate 분기) 후 null 반환
  - **마이그레이션** — 기존 "생성 후 Spawn(instance)" 흐름은 "원본을 만들어 NetworkInstantiate(원본[, configure]) 전달, 반환값 사용, 원본은 호출측 정리"로. 비전파 상태(MovementRule·NetworkCullDistance·NetworkRewindHistory 등)는 스폰 후 클론에 주입해도 무관(기준선 아님). 등록 전용 흐름(풀링 등)은 표현 불가 — 필요시 재추가
  - 콜사이트 전수 마이그레이션 15곳 — ArenaBootstrap·ArenaTwoProcessRunner·TwoProcessRunner·EditMode/PlayMode 테스트 (캐치업 대상 A는 서버 시작 후 스폰으로 순서 조정, MultiTemplate 등 카탈로그 원본은 RegisterPrefab 팩토리 참조로 파괴 금지)
- **검증**: dotnet 빌드 녹색 · **EditMode 60/60** · **PlayMode 15/15** · Unity 6000.0.83f1 배치 EXIT=0

### Added (ServerRpc 소유자 자동 강제 — RequireOwnership 옵트아웃)

- **ServerRpc 소유자 자동 강제 — netId 위조로 타 오브젝트 RPC 실행 불가화** (ADR [[0016-ServerRpc-소유자-자동-강제]] · P1 때부터의 알려진 한계 해소 — [[features/monobehaviour-rpc-replicate]] "알려진 한계" 갱신)
  - **속성** — `ServerRpcAttribute.RequireOwnership` 신설 (기본 `true`). 옵트아웃: `[ServerRpc(RequireOwnership = false)]` (NGO RequireOwnership 기본값 true 관례 — ADR-0007 API 스타일)
  - **제너레이터** — 서버 디스패치(`__UniNetServerDispatch_*`) 머리에 발신자-소유자 대조 삽입: `senderConnId != NetworkServer.GetOwner(netId)`이면 구현 미실행 + 경고 1줄(`"[UniNet] ServerRpc 거부 — 비소유 발신: <타입>.<메서드> netId sender owner"`). **로컬 권위 경로(senderConnId 0 — 서버·호스트 직접·오프라인)는 대조 제외**. ClientRpc/MulticastRpc는 대상 아님. ClientRpc 경유의 정상 크로스-클라 ServerRpc는 옵트아웃 속성으로 유지
  - **Core** — `NetworkServer.GetOwner(netId)` 신설 (0 = 미할당). 소유자 미배정 오브젝트로의 네트워크 발신은 거부(안전 기본값 — 등록 직후 창은 메인 큐 FIFO로 실질 노출 없음)
  - **UniNet.CodeGenerator 0.1.4** — nupkg 재배포 (Sandbox Assets/Packages + 로컬 피드. 0.1.3 강제 삽입 + 0.1.4 거부 경고 유량 제한 — 발신자별 최초 1회 + 전역 5초당 1회, 비소유 churn의 로그 플러딩 방어)
  - **in-repo RPC 영향 조사** — Arena(RpcSubmitAim·RpcFire)·NetworkTransform(SubmitMove)은 전부 소유자 전용 의미론이라 무변경 자동 보호. 옵트아웃 시연은 HealthTank.RpcHeal 픽스처 + 기능 문서 예제
  - **마이그레이션 노트** — 기본값 변경으로 기존 비소유 발신 크로스-클라 ServerRpc는 업그레이드 후 거부된다(경고 로그로 식별) — 명시적 `RequireOwnership = false` 필요
- **검증**: dotnet 빌드 5 프로젝트 녹색 · **EditMode 60/60**(`ServerRpcOwnershipTests` 4종 신규 — 소유자 실행·비소유 거부+경고·옵트아웃 실행·로컬 권위 경로) · **PlayMode 15/15**(`ServerRpcOwnershipPlayTests` 신규 — 실제 루프백 왕복 소유자 실행 + 게스트 연결 비소유 발신 거부) · Unity 6000.0.83f1 배치 EXIT=0

## [2026-09-21]

### Added (연결 수명주기 이벤트 — 게임 콜백 위임)

- **연결 수명주기 게이트웨이 API** (ADR [[0015-연결-수명주기-이벤트-게이트웨이]] · 기능 문서 [[features/connection-lifecycle]])
  - **서버** — `NetworkServer.ClientConnected`(환영·소유권 배정·캐치업 이후 발화) / `ClientDisconnected`(**소유권 재배정 이전** 발화 — 게임이 퇴장 연결 소유 오브젝트를 소유자로 식별해 파괴 가능). 전부 메인 스레드
  - **클라** — `UniNetManager.ClientDisconnected`(클라 허브 세션 종료 관측 → 메인 스레드 발화) + `UniNetManager.IsClientConnected` 상태 조회
  - **격리 계약** — 구독자별 try/catch로 첫 예외가 나머지 구독자를 묻지 않고, 마지막 예외 재던짐을 드라이버 메인 펌프 보호가 로그 — 펌프 잔여 작업은 다음 프레임 재개
  - 배경 결함: 해제 알림 부재로 퇴장 플레이어 아바타가 좀비로 잔존(소유권만 재배정) — Arena의 0.5초 폴링 잉여 정리로도 연결-오브젝트 정밀 대응 불가
- **Arena 예제에 수명주기 처리 추가** — ClientDisconnected에서 퇴장 연결 소유 아바타를 `NetworkDestroy`(좀비 소멸 — 폴링 잉여 정리는 백업으로 유지), ClientConnected에서 HUD 표시 + 관리 주기 즉시 실행(스폰 지연 제거). ArenaHud에 수명주기 표시 추가
- **상류 의존 잔여 과제 문서 신설** — [[upstream-blockers]]: 커스텀 NetSerialize·FastArray 2종의 MP 수정 필요 사유·변경 요지·UniNet 측 준비 상태 정리 (roadmap 잔여 행에서 링크. 상류 저장소는 수정하지 않음 — ADR-0003 원칙)
- **검증**: EditMode 55/55(LifecycleEventTests 3종 신규 — 발화 순서·재배정 전 발화·예외 격리) · PlayMode 14/14(LifecycleEventPlayTests 2종 신규 — 실제 세션 이벤트·퇴장 아바타 파괴 전파) · dotnet 빌드 3 프로젝트 녹색

### Fixed (리뷰 라운드 1 — 수명주기 이벤트 결함 7건)

- **[블로커] 해제 경로 구독자 예외가 소유권 재배정을 영구 생략** — `DetachConnection` 메인 큐 람다에서 `ClientDisconnected` 구독자가 예외를 던지면 재던짐이 같은 람다의 잔여 문장인 `ReassignOwnership()`을 건너뛰어 죽은 연결이 소유자로 고착(OwnerOnly 델타 수신자 상실) → 발화부를 `try/finally`로 감싸 재던짐·펌프 로깅 계약은 유지하면서 재배정은 예외와 무관하게 항상 실행. 해제 경로 예외 테스트 추가(`해제_경로에서도_구독자_예외가_소유권_재배정을_막지_않는다`)
- **클라 플래그 레이스 제거** — `await connect` 재개 전 네트워크 스레드에서 허브 `Disconnected`가 관측되면 가드가 이벤트를 삼키고 `IsClientConnected`가 true로 고착 가능 → 플래그 확정을 허브 구독 직후로 이동(스레딩 가정 무관 안전), connect 실패 경로에서 플래그 리셋 후 재던짐. 추가로 `ClientAsync` 시작 시 `SetClientSender(null)`로 이전 세션 허브의 지연 관측분이 새 세션 wiring에서 통과하지 못게 차단
- **거짓 ClientDisconnected 방지** — 이전 세션 허브의 지연 `Disconnected`가 재접속된 새 세션을 건드릴 수 있어 허브 동일성 필터(`ReferenceEquals(허브, ClientSender)`) 도입. 허브 래핑 람다 2분기 중복도 로컬 함수 1개로 정리
- **XML 문서 정정** — `UniNetManager.ClientDisconnected` 주석의 “(자발 ClientStop 포함)”은 사실이 아님(ClientStop이 먼저 플래그를 끊어 가드가 발화를 흡수) → “자발 ClientStop은 상태만 즉시 해제하고 이벤트는 발화하지 않는다”로 정정, 기능 문서도 정렬
- **구독자 예외 디버깅성 개선** — `RaiseLifecycle`의 `throw last` → `ExceptionDispatchInfo.Capture(last).Throw()`로 원본 스택 트레이스 보존(어떤 구독자가 던졌는지 추적 가능)
- **이벤트 스톰 가이드 문서화** — 접속·해제는 연결당 1회씩 메인 스레드 발화 — 대량 churn 시 콜백 비용 비례, 콜백에서 전 씬 스캔 대신 connId→오브젝트 맵 유지 권장 ([[features/connection-lifecycle]])
- **검증 (수정 후)**: dotnet 빌드 5 프로젝트 녹색 · EditMode 56/56 (해제 예외 테스트 1종 추가) · PlayMode 14/14 (Unity 6000.0.83f1 배치)

## [2026-09-20]

### Added (P4 훅 — 시간 동기화·인터폴레이션·리와인드·그리드 가시성)

- **P4 훅 구현 — UniNet 저장소만 수정해서 가능한 항목 완결** (ADR [[0012-P4-훅-시간동기화-인터폴레이션-리와인드-그리드]] · 기능 문서 [[features/replication-p4-hooks]])
  - **UniNetTime** — 서버 권위 단조 시계 (UE ReplicatedWorldTimeSeconds 상응). 서버=로컬 시계, 클라=로컬+EMA(α=0.25) 오프셋, 단조 보장(역행 클램프). 서버·호스트는 ApplyServerTime 무시 — 기록·질의 시계 불일치 결함 방어
  - **TimeSync 와이어** — 시스템 메시지 methodId 5 (`[serverTime: double]`): IUniNetSystemChannel.SendTimeSync + 생성 클라 허브 수신 핸들 + 드라이버 1초 주기 브로드캐스트. 수신은 메인 큐 우회(Unity 시계 메인 전용). UniNet.CodeGenerator 0.1.2
  - **SnapshotBuffer<T>** — 클라 인터폴레이션 버퍼: 시간 역전 스냅샷 폐기·범위 밖 끝 값 홀드·선형 보간 (틱 스케줄링 "적용 시점 제어" 훅)
  - **PositionHistory + NetworkRewindHistory/GetHistoryPosition** — 래그컴펜세이션 훅: 서버 옵트인 위치 히스토리(링 128) + 과거 시점 질의(선형 보간·끝 홀드)
  - **SetVisibilityGrid(cellSize, visibleRadius)** — RepGraph 스타일 그리드 공간 분할 가시성: 셀 멤버십 양자화 판정, P3 계약(관련성 훅 AND·페일오픈·재진입 기준선 복구) 유지
- **검증**: EditMode 52/52(UniNetSpawnApplyTests 4종 신규 — 2서브 복원·역방향 순서·미등록 거부·단일 회귀 + NetworkTransformComponent 3종 관찰자 실사용)·PlayMode 12/12(리모트 버퍼 적재 회귀 테스트 포함)
- **스폰 서브 자동 복원 — 멀티 컴포넌트 스폰 슬롯 불일치 런타임 에러 근본 해결** (ADR [[0014-스폰-서브-자동-복원]] · NetworkTransform 도입 후 발견)
  - **원인**: 클라 스폰이 첫 서브 타입의 기본 팩토리(단일 컴포넌트)로만 생성 — RequireComponent로 결합된 멀티 컴포넌트 오브젝트(ArenaPlayer + NetworkTransform)가 서버 2서브/클라 1서브로 어긋남
  - **수정**: UniNetSpawn.Apply가 스폰 메시지의 typeKeys 순서대로 누락 NetworkBehaviour 서브를 자동 복원(AddComponent) — UniNetSpawnRegistry에 typeKey→Type 역조회 추가, 미등록 타입 키는 스폰 거부+부분 생성 폐기
  - **계약 완화**: 멀티 컴포넌트 오브젝트의 RegisterPrefab 필수 → 선택 (커스텀 비주얼/구성용)

### Fixed (라이브 재현 — 클라→다른 클라 이동 동기화 단절)

- **NetworkTransform의 [Replicated] 위치 3필드에 RepNotify(OnNetX/Y/ZChanged) 미연결** — 필드 갱신은 되지만 Notify 미호출로 리모트 인터폴레이션 버퍼가 영구 비어 다른 클라 화면에 이동이 반영되지 않음 → 3필드 Notify 연결로 해소. 아울러 NetworkTransform.SubmitMove가 클라에서 로컬 예측 입력(_inX)을 갱신하지 않던 누락도 수정(예측 즉시 반영 복원)
  - **검증**: EditMode 52/52(UniNetSpawnApplyTests 4종 신규 — 2서브 복원·역방향 순서·미등록 거부·단일 회귀 + MultiComponentTests 자동 복원 계약 갱신)·PlayMode 12/12
- **리뷰 라운드 2 반영 (권장 1건 → 수용 + 플레이모드 안정화)**: RefreshGrid의 "연결별 집합 재사용"이 실제로는 작동하지 않았음(`_gridRelevant.Clear()`로 딕셔너리째 비워 매 틱 재할당) → 딕셔너리 유지 + Clear 후 재기입으로 수정, 끊긴 연결 키는 DetachConnection에서 제거. 리와인드 테스트도 프레임 타이밍 무관한 결정론 시점 단언으로 강화(before=이동 전 0 / after+여유=최신 10 — 홀드 계약 활용)
- **리뷰 라운드 3 반영 (권장 3건 → 전부 수용)**: ① 누락됐던 ADR-0013(NetworkTransform 컴포넌트) 문서 신규 작성 + 00-INDEX decisions 목록 보강 ② UniNetSpawnApplyTests의 미사용 헬퍼(SpawnAndRegisterServerSide) 제거 ③ 슬롯 불일치 에러 메시지의 부정확한 원인 예시(비네트워크 컴포넌트)를 실제 잔여 원인(프리팹 초과 서브·컴포넌트 순서 어긋남)으로 정정
- **리뷰 라운드 1 반영 (권장 5건 → 전부 수용)**: ① TimeSync 와이어 도달 관찰자(ReceiveCount) 추가 + 호스트 모드 테스트를 와이어 도달 단언으로 강화 ② RefreshGrid 버킷 리스트·연결 집합 재사용 풀링(틱당 GC 압력 제거) ③ PositionHistory.Record 시간 역전·중복 폐기로 SnapshotBuffer와 계약 정렬 ④ 미사용 HasRewindHistory 제거 + RewindSampleCount를 리와인드 테스트에서 실사용 ⑤ BulletChannelBudgetPerTickBytes → PlayerChannelBudgetPerTickBytes 개명(실제 대상 정렬)

### Changed (Sandbox 아레나 — P4 게임플레이 전환)

- **클라 이동 예측** — 이동 규칙을 ArenaMovement.Step 단일 공급원으로 추출(서버·예측 공유), 소유 클라 입력 즉시 적용 + 서버 상태 수신 시 ReconcileAxis(스냅/소프트) 조정, 리모트는 SnapshotBuffer로 InterpolationDelay(0.12s) 뒤 렌더
- **발사를 히트스캔+래그컴펜세이션으로 전환** — RpcFire에 발신자 조준 시각(hitTime) 추가, 서버가 대상을 리와인드(클램프 [Now−1s, Now])해 선분-원 판정, 트레이서 MulticastRpc 신설(ArenaFx.Tracer), ArenaBullet 제거(동적 스폰/파괴 커버리지는 플레이어 스폰·파괴가 담당)
- **기존 테스트 갱신** — ArenaRoundtripTests(트레이서 단언·TryFire 시그니처)·ArenaTwoProcessRunner(동일) — PlayMode 10/10 그린
- **README·roadmap·plan·00-INDEX·architecture·examples 문서 갱신**

### Removed (Sandbox 아레나 정리)

- **ArenaBullet 제거** — 히트스캔 전환으로 투사체 클래스 삭제 (총알 전용 P3 상수는 ArenaConfig에 유지 — 채널 예산 대상은 ArenaPlayer로 변경)

## [2026-09-18]

### Added (P3 완결 — 리플리케이션 고급 정책)

- **P3 리플리케이션 고급 5종 구현 — UniNet 저장소만 수정해서 완결** (ADR [[0011-P3-리플리케이션-고급-정책]] · 기능 문서 [[features/replication-p3-policy]])
  - **정책 인터페이스 `IUniNetReplicationPolicy`** (UniNet.Core) — NetworkBehaviour가 구현. UE 대응: NetworkPriority(NetPriority)·NetworkUpdateFrequencyHz(NetUpdateFrequency)·NetworkCullDistance(NetCullDistance)·NetworkDormant+FlushNetworkDormancy(NetDormancy 2상태 단순화)·IsNetworkRelevant(IsNetRelevantFor 훅). 제너레이터·와이어 포맷 무변경
  - **틱 이중 모드** — 1-arg 즉시 모드(P2 호환 100% 보존·batchmode 검증기 경로) / 2-arg 시간 모드(드라이버가 Time.unscaledTimeAsDouble 제공)
  - **가시성(Relevancy)** — 거리 컬(NetworkCullDistance + SetViewerPosition 뷰어 위치, 미설정 연결은 페일오픈) + 관련성 훅. 씬 오브젝트 첫 평가는 조용한 시드(P2 후발 등록 계약 유지), 재진입·동적 첫 평가는 스폰/전체 상태 기준선 복구, 어느 연결에도 비관련이면 비교 생략. 비관련 전환 시 델타만 중단(전파 파괴 미지원 — 명시적 계약)
  - **우선순위·스타베이션 방지** — 전역 예산 ReplicationBudgetPerTickBytes(0=무제한) + 병합 큐 + 기아 보정(UE GetNetPriority 공식 `priority × (1 + 대기초/0.1)`) + 예산 초과 대델타 강제 전송. PriorityTests 6종(이전 세션 스펙) 구현 완료
  - **채널 우선순위 큐(유형별 대역폭 관리)** — SetReplicationChannelBudget(Type, bytes) — 유형 초과분만 연기, 타 유형은 계속 흐름
  - **휴면(Dormancy)** — NetworkDormant 중 델타 비교 생략(스냅샷 동결), FlushNetworkDormancy 시 누적 변경분 일괄 전송
  - **전송 주기(NetUpdateFrequency)** — NetworkUpdateFrequencyHz 미도달 틱 비교 생략, 도달 틱에 최신 변경분(최신값 승)
- **검증**: EditMode 38/38(P3 신규 12종 — Relevancy 4·Dormancy 3·UpdateFrequency 3·ChannelBudget 2 + Priority 6)·PlayMode 8/8(드라이버 시간 모드 전환 회귀 + 파괴 엔트리 틱 방어 신규 1종)
- **리뷰 라운드 1 반영 (ISSUES 5건 → 전부 수용)**: ① 파괴된 엔트리가 같은 프레임 틱 스냅샷에 남아 IsRelevant의 transform 접근으로 MissingReferenceException → 드라이버 스윕이 살아있는 엔트리만 틱에 전달 ② DetachConnection의 `_everVisible` 정리 누락(재접속마다 HashSet 누수 — 리소스 소진) → 정리 블록에 Remove 추가 ③ 전송 루프의 항목×연결 IsRelevant 재평가 제거 — 인큐 시점 관련 비트마스크 스냅샷(하위 64 연결, 초과분은 전송 시점 폴백) ④ 즉시 모드 문서-코드 불일치(예산이 적용되던 것) → 예산·유형 예산을 timed 게이팅으로 문서 계약과 일치 ⑤ 휴면 진입 직전 연기된 델타가 휴면 중에도 전송되던 것 → 휴면 중 연기분 보류(드롭 시 스냅샷 갱신으로 유실 — 깨우면 전송)
- **리뷰 라운드 2 반영 (권장 1건 → 수용)**: `DestroyObject`가 연결별 가시성 맵(`_visible`·`_everVisible`)에서 파괴 netId를 제거하지 않아 동적 스폰/파괴 churn마다 잔여물이 누적 → 제거 추가. 씬 리로드 재등록 시 신선한 기준선 보장 부수 효과. DetachConnection 블록 들여쓰기 정정

### Changed (Sandbox 아레나 예시 — P3 사용 예시 통합)

- **아레나에 P3 정책 사용 예시 추가** — 총알(NetworkUpdateFrequencyHz 30·NetworkCullDistance 24)·플레이어(NetworkPriority 2·사망 시 휴면 진입→리스폰 FlushNetworkDormancy 일괄 전파)·부트스트랩(연결별 SetViewerPosition 소유 플레이어 좌표 주입·총알 SetReplicationChannelBudget 512B/tick) — 상수는 ArenaConfig 단일 진실 공급원
- **README** — P3 사용법 섹션 추가. 기능 문서·roadmap·plan·00-INDEX 갱신

### Removed (Sandbox 정리)

- **아레나와 무관한 Usage 예시 7종 제거** — Player·Projectile·Weapon·GadgetCarrier·UsageBootstrap·CriticalHitMsg·DamageMsg (씬 참조 없음 확인 후 삭제 — API 사용법은 README 코드 예시로 대체)

## [2026-09-17]

### Fixed (수명주기 종료 API — RUDP 포트 잔존 바인딩 실패 근본 해소)

- **ServerAsync가 RpcListenHandle을 저장만 하고 Dispose하지 않는 결함 해소** — Play 모드 종료·재진입 시 “RUDP 리스너 바인딩 실패 (0.0.0.0:포트)”가 발생하던 문제
  - **명시적 종료 API 추가** (`UniNetManager`): `ServerStopAsync`(DisposeAsync 기반 리스너 정지 + 환경 정리)·`ServerStop`(동기 — 종료 직전 경로용)·`ClientStop`(HubBase Disconnect/Dispose + 환경 정리)·`HostStopAsync`·`HostStop`. 멱등 — 리슨 중이 아니면 무작동
  - **Sandbox 아레나 부트스트랩 연결** — `OnApplicationQuit`에서 역할별 동기 Stop 호출 → 서버 재시작 시 동일 포트(7777) 재리슨 성공
  - **UniNet.CodeGenerator 0.1.1** — FireAndForget continuation에서 정지·재접속 경로의 잔여 송신 실패(InvalidOperationException “세션이 끊겨…”)를 예외 대신 경고 로그로 처리(정상 종료 노이즈 — 삼키지 않고 수준 낮춤)
  - **테스트**: PlayMode `LifecycleStopTests` 3종 신규(리슨→Stop→동일 포트 재리슨·클라 정지/재접속·호스트 재시작) — PlayMode 7/7×2회·EditMode 20/20 통과. 기존 테스트들도 TearDown에서 Stop 정리해 테스트 간 잔존 리스너 소멸
- **Sandbox 아레나 예시 게임 테스트 강건화** — 치명타 무작위성에 따른 확률적 실패 제거(사망까지 연사), 게임 시간(dt 합산) 기반 대기(에디터 스로틀링 환경의 deltaTime 왜곡 무관), 씬 부트스트랩 간섭 방지(SetUp 비활성화)

### Added (Sandbox 아레나 슈팅 예시 게임 — 구현 기능 전부 활용)

- **Sandbox에 UniNet 구현 기능(P1 전체 + P2 전체)을 활용하는 탑다운 2~4인 슈팅 아레나 예시 게임 구현** (`Sandbox/Assets/Scripts/Arena/` · 씬 `Sandbox/Assets/Scenes/Arena.unity` · 문서 [[examples/arena-shooter]])
  - **MPPM 도입**: `com.unity.multiplayer.playmode` 1.6.3 설치. 토폴로지 — 메인 에디터=서버 / MPPM 가상 플레이어 2=클라이언트, 태그(UniNetServer/UniNetClient/UniNetHost)·인스펙터 강제값 오버라이드 (`ArenaRoleResolver`)
  - **게임 구성**: 에셋 없이 기본 도형·파티클만 — 기둥 4개 아레나, 동적 스폰 플레이어(WASD·마우스 조준·좌클릭 발사·탄약 재생·리스폰), 총알(치명타), 로컬 FX, OnGUI HUD(네임플레이트·킬피드), 탑다운 추적 카메라. 규격은 `ArenaConfig` 단일 진실 공급원
  - **기능 커버리지**: ServerRpc 3종+검증 후크 / ClientRpc(킬피드) / MulticastRpc(FX — 비신뢰·신뢰 혼용) / [Replicated] 조건 4종(None·OwnerOnly 탄약·SkipOwner 조준각·InitialOnly 이름·색·시드) / RepNotify 3종 / 동적 스폰·파괴 / 소유권(IsOwner)·역할(IsServer·IsClient) 게이트
  - **서버 관리**: 접속 수 ↔ 동적 플레이어 수 동기화(스폰·잉여 파괴) — 소유권은 라이브러리 라운드로빈 정책에 위임, 게임은 IsOwner 탐색만 사용. 다른 런타임이 환경을 점유하면 관리에서 물러나는 가드
  - **검증**: PlayMode `ArenaRoundtripTests` (스폰→RPC→리플리케이션→킬플로우→리스폰 단언, 프레임 기반 대기로 스로틀링 환경 강건) — PlayMode 4/4·EditMode 20/20 통과. 2-프로세스 검증기 `ArenaTwoProcessRunner`(사본 2개·batchmode) — 클라 2 접속에서 InitialOnly 전파·SkipOwner 조각(B만 수신)·OwnerOnly 비전파·동적 스폰/파괴·피해 리플리케이션+RepNotify·ClientRpc 킬피드·MulticastRpc FX 전부 관찰 (`[ARENA-2PROC]` HOST-DONE + CLIENT-DONE)
  - **발견·해소**: ① 소유 클라 로컬 입력 핸들러가 프로그램 입력(테스트·검증기)을 덮어쓰는 문제 → `LocalInputEnabled` 게이트 ② 서버 Update가 스폰 트랜스폼을 흡수하지 않아 플레이어가 원점으로 복귀하는 결함 → `InitServerState`에서 복제 좌표 초기화 ③ 프레임 스파이크(dt 클램프)에서 점 거리 명중 판정이 대상을 터널링으로 통과하는 결함 → 이동 선분 스윕 판정으로 교체 ④ batchmode에서 생성 등록(RuntimeInitializeOnLoadMethod) 미실행 → 러너가 명시 등록
  - **알려진 한계 문서화**: 생성된 `_Implementation`에 발신 연결 ID 미전달 — 서버가 RPC 발신자-소유자 일치를 검증할 수 없음(값 범위 검증만). 라이브러리 P1 후속 과제로 examples 문서에 기록

## [2026-09-16]

### Added (2층 식별자 — 다중 NetworkBehaviour 지원)

- **한 게임오브젝트에 여러 NetworkBehaviour가 각자 네트워킹되는 2층 식별자 구현** (ADR-0010 — UE Actor/Component·Mirror componentId 선례 채택)
  - **식별 모델**: 네트워크 엔티티=GameObject 단위 netId 1개(할당 규칙 유지) + NetworkBehaviour별 `SubId`(슬롯 byte). 소유권·파괴·가시성(P3)은 오브젝트 단위, RPC·리플리케이션은 서브 단위. 컴포넌트별 독립 netId는 P3 단위 붕괴로 기각
  - **와이어**: RPC/리플리케이션에 `[subId]` 추가, 스폰 메시지가 `[subCount][{typeKey, stateLen, state}×N]`로 서브 구성 나열(순서 암시·명시 길이 프레이밍) — 포맷 변경 수용(0.x)
  - **등록**: 씬 등록 오브젝트당 1회+컴포넌트 배열(경로 해시 충돌 소멸), `Spawn` 전 컴포넌트 등록(“첫 것만” 제약·경고 삭제), 클라 스폰 시 서브 구성·타입 슬롯별 대조(불일치 진단 후 거부). 다중 컴포넌트 동적 스폰은 RegisterPrefab 필수(기본 팩토리 단일 컴포넌트)
  - **Core**: ServerObjectEntry 서브 테이블(SubObjectEntry — instance·핸들러·typeKey·스냅샷), NetworkClient `object[]` 등록, `Get(netId, subId)` 조회, 캐치업 서브별 전체 상태
  - **Sandbox 예제**: `GadgetCarrier.cs`(Weapon과 같은 오브젝트에 붙는 장비 서브오브젝트 — OwnerOnly 잔량) + Weapon 다중 컴포넌트 프리팩 등록 안내
  - **검증**: 배치 컴파일 녹색(run160) · EditMode 20/20(MultiComponentTests 7종 — subId RPC 라우팅·서브별 델타·슬롯 대조·상한 가드 등) · PlayMode 3/3(MultiComponent 왕복 신규, [UNINET-VERIFY] 3종) · 2-프로세스 [UNINET-2PROC] MULTI-COMPONENT PASS(다중 서브 스폰·서브별 델타 무조건+OwnerOnly·슬롯·파괴)
  - 테스트 함정 2건 발견·해소(ADR-0010 기록): 카탈로그 템플릿의 씬 등록 섞임(접속 후 생성), 검증 대상 파괴 타이밍 경합(파괴 단계 분리)
  - **리뷰 라운드 1 반영 (ISSUES 1건 → 수용)**: SubId byte 상한 255 미검증 — 256+ 컴포넌트에서 byte 루프 랩어라운드 무한 행업·스폰 subCount 무음 절단 위험 → 3층 방어(Spawn 가드·씬 등록 가드×2·AttachSubs 최종 방어 예외) + ADR-0010 결정 5·feature 문서 계약화 + 회귀 테스트(256개 거부·예외) · 재검증 run170-172

### Added (P2 완결 — 동적 스폰/파괴·조건부·InitialOnly)

- **P2 잔여 기능 전부 구현으로 P2 완결** (ADR-0009, 기능 문서 갱신)
  - **동적 스폰/파괴 — 명시적 API**: `UniNetManager.Spawn(instance)`(netId 할당·소유권 배정·전 클라 스폰 전파) / `UniNetManager.NetworkDestroy(instance)`(파괴 전파+로컬 파괴). 서버 netId 증번(씬 해시와 공간 분리), 클라 생성은 `RegisterPrefab<T>` 타입 카탈로그 → 소스젠 팩토리(GameObject+AddComponent) 폴백. 스폰 메시지=[netId][typeKey][변환 7값][전체 상태]. **후발 접속 캐치업** — Welcome→소유권 재배정→기존 오브젝트 일괄 합류(동적=스폰, 씬=전체 상태). 호스트는 서버 인스턴스 클라 등록 재사용(이중 생성 방지)
  - **조건부 리플리케이션 + InitialOnly**: `[Replicated(ReplicateCondition.OwnerOnly, Notify=...)]` — flags enum(OwnerOnly/SkipOwner/InitialOnly 조합). 수신 그룹별(소유자/비소유자) 페이로드 분리 — 조건 필드 없는 타입은 단일 페이로드 재사용(핫패스 불변). InitialOnly는 델타 추적 제외·스폰/캐치업 전체 상태에만 포함. OwnerOnly|SkipOwner 모순 진단 **UNINET010** 신규
  - **호스트 권위 원본 보존**(버그 수정 동반): 리플리케이션 적용 시 IsServer 인스턴스는 값 재기록 스킵(Notify 유지) — [Message] 참조 필드가 역직렬화 사본으로 교체되며 스냅샷 dirty가 매 틱 재발하던 무한 churn 발견·해소(캐치업 전체 상태 적용에서 재현, PlayMode로 검증)
  - **고스트 등록 방어**: 드라이버가 일반 Destroy로 사라진 등록 오브젝트를 감지해 파괴 전파(리소스 소진 방어)
  - **API 정리**: `NetworkClient.RegisterSceneObject` → `Register`/`Unregister` 통일. 시스템 채널에 SendSpawn/SendDestroy 확장. 생성 코드: 조건 마스크 상수·그룹별 델타·WriteFull·스폰 팩토리 등록 방출, `_Validate` 없는 RPC의 async 무경고 제거(CS1998)
  - **Sandbox 예제**: `Scripts/Weapon.cs`·`Projectile.cs` — ServerRpc 발사→Instantiate+Spawn·조건 3종(무조건/OwnerOnly/InitialOnly)·수명 만료 NetworkDestroy·RegisterPrefab 사용법
  - **검증**: 배치 컴파일 녹색(run140) · EditMode 13/13(SpawnConditionTests 7종 신규) · PlayMode 2/2(DynamicSpawnDestroy 신규, [UNINET-VERIFY] 2종) · 2-프로세스 DYNAMIC-SPAWN-DESTROY PASS — 캐치업/브로드캐스트/OwnerOnly 전파·SkipOwner·InitialOnly 미전파/파괴
  - **리뷰 라운드 1 반영 (ISSUES 6건 → 전부 수용)**: 캐치업 씬 전체 상태 WriteFull null NRE 방지(전 필드 조건 제외 타입) · Spawn 무효 호출 시 인스턴스 파괴 제거(ADR 계약과 일치 — 경고 후 무동작) · 프레임당 오브젝트 스냅샷 1회 공유(고스트 스윕×틱 복사 2회 → 1회) · __Destroy_Requested 악성 페이로드 try/catch 격리(Spawn 핸들과 대칭) · 다중 NetworkBehaviour 프리팹 제약 경고+문서화 · 스크래치 정리(.tmp-p*/·GenDump 산출물 gitignore) — 재검증 전량 통과(run140-142 + 2proc)

## [2026-09-15]

### Added (MP 메시지 타입 지원)

- **RPC 매개변수·[Replicated] 필드에 MessageProtocol [Message] 타입 지원** — object 직렬화 경로(MessageId 헤더 디스패치: `MessageSerializer.SerializeToWriter`/`DeserializeFromReader`)로 **Parent/Child 다형성 공식 지원**(부모 선언 파라미터에 자식 인스턴스 전달 → 수신측 자식 캐스팅·자식 필드 온전). MessageKind.NonId는 object 디스패치 불가로 미지원(UNINET002 안내 갱신)
  - 제너레이터: [Message] 타입 감지(파서) + 인코더/디스패치/델타 방출에 object 경로 분기(이미터) — MP 제너레이터와 체이닝 없음(메시지 DTO는 사용자가 직접 작성해 MP 제너레이터가 처리 — 기존 아키텍처 원칙 유지)
  - 사용법 예제: `Assets/Scripts/DamageMsg`·`CriticalHitMsg`(부모/자식) + Player.RpcApplyDamage(K 키 시연)
  - [Replicated] 메시지 필드: dirty 비교는 object.Equals(참조 비교) — 값 동일성 필요 시 Equals 오버라이드, RepNotify는 이전 인스턴스 참조 전달
  - 검증: EditMode 6/6(신규 MessageSupportTests — 다형성 보존·메시지 필드 델타/이전 참조) + PlayMode 호스트 왕복(네트워크 전 경로 — [UNINET-VERIFY] 마커 갱신) + 배치 컴파일 녹색(run53 — 해시 검증 배포 빌드)
  - 상류 무수정(MP 런타임 공개 API로 해결)

### Changed (개발 환경 — sln 브라우징)

- **사용법 예제 폴더 이동** — `Sandbox/Assets/Usage/` → `Sandbox/Assets/Scripts/` (IDE 솔루션에서 브라우징하기 좋은 관례명으로. 어셈블리·netId·동작 무변경 — Assembly-CSharp 소속 그대로). ADR-0007 변경 이력·README·features·plan 경로 동기 갱신
- **IDE 통합 패키지 추가** — com.unity.ide.visualstudio 2.0.22 · com.unity.ide.rider 3.0.31 (기본 스크립트 에디터 Rider 2025.3.3 연동)
- **sln 재생성 진입점 신설** — `Sandbox/Assets/Editor/UniNetSolutionGenerator.cs`: 배치 `-executeMethod UniNet.Editor.UniNetSolutionGenerator.Generate`로 등록 에디터(VS/Rider 공히)의 SyncAll을 호출해 `Sandbox/*.sln`+csproj 7종 생성. sln/csproj는 gitignore 유지(자동 생성물 — ADR-0005 원칙), 로컬 브라우징용
  - 검증: 생성된 csproj에 `Scripts\Player.cs`·`UsageBootstrap.cs` 포함 + UniNet.CodeGenerator가 Analyzer로 등록(Rider/VS에서 생성 코드 인텔리센스 동작), 배치 컴파일 녹색(run41, CS 0건)

## [2026-09-14]

### Added (P1 RPC + Replicate 기본 구현 완료)

- **UniNet 첫 구현 — 사용법 API 전부 실동작** (ADR-0008: 설계·검증 증거 포함, 기능 문서 [[features/monobehaviour-rpc-replicate|monobehaviour-rpc-replicate]])
  - **사용법 재구조화(사용자 승인)**: 소스젠은 메서드 본문 진입을 못 가로채므로 RPC를 `partial` 선언 + `{Name}_Implementation` + 선택 `{Name}_Validate`(Task<bool>, DRPC Validation 패리티) 패턴으로 변경 — ADR-0007 변경 이력 기록
  - **UniNet.CodeGenerator** (`CodeGenerator/`, Roslyn 4.3·netstandard2.0): NetworkBehaviour 스캔 → DRPC 런타임 수동 구성 API로 허브 배선·타입별 partial 구현·리플리케이션 델타 핸들·UNINET0xx 진단 방출. DRPC/MP 제너레이터와 체이닝하지 않음(동일 패스 출력 불가 문제 원천 회피) — 직렬화는 MP `MessageBufferWriter/Reader` 프리미티브 직접 방출. nupkg → `unity-nuget/` → NuGetForUnity(RoslynAnalyzer 라벨)로 Sandbox 설치
  - **런타임**: `UniNet.Core.Hosting`(NetworkServer·NetworkClient·UniNetEnvironment 메인 펌프·UniNetDispatch 전역 디스패치 — 다중 어셈블리 지원·UniNetEndpointOptions — DRPC 옵션 래핑·Fnv1a) + `UniNet.Unity`(NetworkBehaviour netId·IsOwner·UniNetManager Host/Server/ClientAsync·UniNetDriver). netId=씬 경로 해시 무합의 일치, 소유권=라운드로빈 최소 정책, dirty=폴링 비교, 메인 스레드 펌프(Unity 스레드 안전)
  - **상류 무수정**: DRPC 3.5.0 런타임 공개 API로 전부 해결 — DS_RPC·DS_MessageProtocol 수정 불필요 (Orca 오케스트레이션 경로 미발동)
  - **보안·속도**: 연결 키·타임아웃·연결 상한·CRC32c·DTLS 1.2(인증서/핀닝)를 UniNetEndpointOptions로 노출 — 게임 코드의 DRPC·MP 타입 직접 노출 없음 (architecture 의존성 규칙으로 문서화)
  - **검증**: 배치 컴파일 녹색(Sandbox-impl-run9) · EditMode 유닛 4/4(tests-editmode.xml — FNV·옵션 매핑·소유권·델타/RepNotify 이전값) · PlayMode 호스트 왕복 PASS + [UNINET-VERIFY](Sandbox-impl-run21) · **2-프로세스(전용 서버+클라 별도 프로세스) 실제 RUDP 왕복 PASS** [UNINET-2PROC](Sandbox-2proc-*.log) — RPC 3종·검증 후크·소유권·리플리케이션 전 경로
  - 부수: `.pi-lens.json` 신규(CodeGenerator dotnet 프로젝트 분석 제외 — LSP 오판), Sandbox manifest에 com.unity.test-framework 1.4.5 추가
  - **리뷰 라운드 1 반영 (ISSUES 10건 → 전부 수용)**: 생성 심볼명 FullName 살균(`__Req_<Type>_<Method>` — 타입 간 동일 메서드명 충돌 방지 + UNINET009 진단) · ServerRpc 발신자 식별 플러밍(연결별 허브 connId 주입 → `senderConnId` 디스패치 전달) + 신뢰 경계 한계 문서화 · UniNetDispatch doc 정합·충돌 덮어쓰기 추적 · [Replicated] 32필드 상한 진단(UNINET008 — 마스크 uint) · 수신 핸들 try/catch(악성 페이로드 연결 단위 격리) · 틱당 연결 스냅샷 1회 캡처 · 리플리케이션 핸들 기반 타입 체인 탐색 · IUniNetClientSender 파일 분리(타입 1개/파일) · 픽스처 공용 필드 PascalCase · 수명주기 한계 문서화
  - **검증 (최종 코드)**: 컴파일 녹색(run33) · EditMode 4/4(run31) · PlayMode 호스트 왕복(run32) · 2-프로세스 왕복 PASS(ServerRpc/소유권/ClientRpc/Multicast/리플리케이션·RepNotify 이전값) · 접속 직후 첫 전송 레이스 발견·기록(ADR-0008 알려진 한계)

### Added (API 확장 — RepNotify·MulticastRpc)

- **공개 API 2종 확장** (ADR-0007 변경 이력) — 사용법·스텁 확장 후 batch 컴파일 녹색 (error/warning CS 0건)
  - **RepNotify** — `[Replicated(Notify = nameof(OnHpChanged))]`. 클라에서 값이 네트워크로 변경될 때 콜백이 **이전값 1개**를 인자로 호출되고, 현재값은 필드에서 직접 읽음 (사용자 결정). 스텁: `ReplicatedAttribute.Notify` 추가
  - **MulticastRpc** — `[MulticastRpc(Delivery)]`. 서버 → 서버+전 클라 (UE NetMulticastRpc 패리티). 스텁: `MulticastRpcAttribute` 신설
  - 사용법 예제 갱신: `Player.cs` — RepNotify 콜백(`OnHpChanged(int prevHp)`)·서버 권위 흐름(클라 요청 → 서버 판정 → Multicast 전파) 반영

### Added (사용법 우선 API 확정)

- **사용법 우선 개발 + 공개 API 스타일 확정** — 실제 구현 전에 Sandbox에서 사용법 코드를 먼저 확정하고, 이에 맞춰 Package에 컴파일 가능한 API 스텁(시그니처 + `NotImplementedException`)을 두었다. 스파이크 1(소스젠) 블로커와 무관하게 API 계약을 조기 고정. 결정 기록: [[decisions/0007-사용법-우선-api-확정|0007-사용법-우선-api-확정]]
  - **공개 API 스타일 (Mirror/Netcode류)** — `[ServerRpc]` · `[ClientRpc(Delivery)]` · `[Replicated]` · `NetworkBehaviour.IsOwner` · `UniNetManager.HostAsync/ServerAsync/ClientAsync`(정적, Task 반환)
  - **사용법 예제** — `Sandbox/Assets/Usage/` (`Player.cs`: ServerRpc·ClientRpc·Replicated 최소 수직 슬라이스, `UsageBootstrap.cs`: 연결 수명주기)
  - **API 스텁** — `Package/Runtime/UniNet.Core/` 계약 4종(`Delivery` enum: ReliableOrdered·Unreliable 우선 정의, DRPC 5종 매핑은 구현 시 확정 / `ServerRpcAttribute` / `ClientRpcAttribute` / `ReplicatedAttribute`), `Package/Runtime/UniNet.Unity/` 바인딩 2종(`NetworkBehaviour`, `UniNetManager`)
  - 검증: Unity 6000.0.83f1 batchmode 컴파일 녹색 (`error CS` 0건)

### Changed (기반 패키지 최신화)

- **DRPC 3.5.0 라인 업그레이드** — Sandbox 기반 패키지를 전부 최신으로 상향 후 배치 컴파일 녹색 확인 (ADR-0005 변경 이력 기록)
  - DRPC 3.2.0 → **3.5.0** / MessageProtocol 3.0.0 → **3.2.0** / Communication(RUDP) 2.5.1 → **2.7.0**
  - 로컬 feed `unity-nuget/`에 없던 nupkg 보강: DS_RPC에서 런타임 4종(Attribute·Shared·Client·Server) 3.5.0 pack, DS_Communication에서 4종(Shared·RUDP.Shared·Client·Server) 2.7.0 pack — 각 저장소는 이미 릴리스 커밋 상태
  - DRPC.CodeGenerator 3.5.0은 Roslyn 4.3 메인라인으로 `-unity` 재빌드 불필요 (기존 nupkg 사용), MessageProtocol.CodeGenerator 3.2.0은 전이 의존으로 자동 설치
  - 문서 동기화: [[architecture]]·[[plan]] 버전 표기 갱신
  - 부수 정리: 전이 의존(BouncyCastle·LiteNetLib)의 `manuallyInstalled` 플래그 제거로 config 기준 통일, 루트 `.obsidian/`(머신 종속 볼트 상태) gitignore 추가

### Changed

- **리뷰어 품질 게이트 범위 확대** — `AGENTS.md` 품질 게이트 문구를 "의미 있는 코드 변경 후 검토"에서 "**코드나 개발 환경이 수정되었을 때(기능 추가/수정/제거, 리팩토링, 버그 수정, 빌드·설정 변경 등) 구조·보안·속도 측면을 검토**"로 변경
- **README 갱신 규칙 추가** — `AGENTS.md` 문서 우선 원칙에 "기능 추가·수정 시 `README.md`에도 반영(없으면 최초 변경 시 생성)" 규칙 추가

### Added (리뷰 차원 스킬)

- **차원별 리뷰 스킬 3개 신설** — reviewer가 구조·보안·속도를 차원별로 검토할 때 참조하는 기준 문서
  - `.pi/skills/review-structure/` — 레이어링·의존성·SOLID·과잉 추상화(YAGNI)
  - `.pi/skills/review-security/` — 서버 권위·신뢰 경계·RPC/직렬화 안전성·리소스 소진(DoS)
  - `.pi/skills/review-performance/` — hot path GC 압력·할당·잠금·알고리즘 복잡도 (측정 근거 없는 최적화 요구 금지)
- **reviewer 에이전트 검토 기준 확대** — `.pi/agents/reviewer.md` 기준을 정확성 + 구조·보안·속도(스킬 참조, 필수 적용) + 규약 + 문서 동기화(README 포함) + 요청 적합성으로 재구성
- **review-until-clean 스킬 동기화** — 트리거를 "코드·개발 환경 수정"으로 확대, 검토 기준 목록을 차원 3개 + README 반영으로 갱신
- **doc-sync 스킬 동기화** — 갱신 표의 기능 추가·수정 행에 `README.md` 반영(추가 시 신규 생성 포함)을 갱신 대상으로 명시
- **하네스 문서 동기화** — [[harness]] 구성 요소 표에 차원 스킬 3개 행 추가, 리뷰 루프 트리거 문구를 신규 규칙과 일치시킴; 결정 기록: [[decisions/0006-리뷰-품질-게이트-확대|0006-리뷰-품질-게이트-확대]]

### Added

- **개발 환경 구축 완료** (ADR-0005 구조, Phase 0 스캐폴드)
  - Unity **6000.0.83f1**(6.0 LTS) 샌드박스 `/Sandbox` + UniNet 패키지 `Package/`를 `file:../../Package`로 참조 — sln은 Unity 자동 생성
  - asmdef 2종 착수: `UniNet.Core`(no engine references) · `UniNet.Unity`(바인딩) + 배선 확인용 플레이스홀더. batchmode 컴파일 녹색 (UniNet.Core/Unity.dll 생성 확인)
  - NuGetForUnity 4.5.0(OpenUPM 고정) + 로컬 소스 `unity-nuget/`로 기반 패키지 로드: DRPC 3.2.0 전체 세트 · MessageProtocol 3.0.0(+Core) · Communication RUDP 2.5.1 · 전이(BouncyCastle 2.7.0, LiteNetLib 2.1.4)
  - 소스젠 2종(DRPC.CodeGenerator·MessageProtocol.CodeGenerator) RoslynAnalyzer 라벨로 설치 — 스파이크 1 착수 준비 완료
  - 구조 정정: 패키지를 저장소 루트가 아닌 `Package/` 하위로 분리 (Unity가 패키지 폴더 전체를 임포트 — 재귀 오염 실측, ADR-0005 변경 이력)
  - 배치 운영 노하우: `-disable-assembly-updater -nographics`, 전이 의존성 packages.config 명시, slimRestore=false
  - 버전관리 정책: `Sandbox/Assets/Packages` DLL·전체 Unity `.meta`는 커밋(로컬 소스 절대경로 대신 DLL 커밋으로 재복원 최소화), `Library/`·`Temp/` 등 산출물은 배제 (기존 `**/[Pp]ackages/*`·`*.meta` 무시 패턴은 Sandbox 예외로 해소)
  - 참조 버전 확정: DRPC 3.2.0 / MessageProtocol 3.0.0 / Communication(RUDP) 2.5.1 ([[plan]]·[[architecture]] 반영)
- **개발 환경 구조 확정** — Unity 샌드박스 + UPM 로컬 참조
  - UniNet 저장소 자체를 UPM 패키지로 구성(`package.json` + asmdef), 저장소 내 `/Sandbox` Unity 6 프로젝트가 `file:` 경로로 참조
  - sln은 Unity가 자동 생성, 코어 테스트는 Unity Test Framework EditMode로 시작 — dotnet 이중 파이프라인은 필요 시 재검토
  - 결정 기록: [[decisions/0005-개발-환경-샌드박스-upm|0005-개발-환경-샌드박스-upm]]

## [2026-09-13]

### Added

- **프로젝트 정의·스코프 확정** — 상용 유니티 게임 서버용 네트워크 프레임워크 라이브러리로 정의. 원칙 “사용은 간단하게, 기능은 강력하게”
  - 기능 목표: MonoBehaviour 기준 RPC / 변수 자동 Replicate / UE Network Framework 패리티
  - 기반 스택: MessageProtocol + DRPC(Communication 간접) 적극 재사용, 최소 Unity 6, Unity 서버 빌드(서버 권위)
  - 신규 문서: [[overview]] 전면 갱신, [[architecture]] 초기 설계안, [[roadmap]] UE 패리티 매트릭스(P1~P4)
  - 결정 기록: [[decisions/0002-기반-스택과-스코프-확정|0002-기반-스택과-스코프-확정]]

### Added (하네스)

- **하네스 엔지니어링 도입** — AI 협업 규칙(문서 우선, 능동 질문, OOP/SOLID, 요청 비판적 검토)을 pi 하네스에 구성
  - `Document/` Obsidian Vault (사람+AI 공동 참조, 변경 시 갱신 의무)
  - `AGENTS.md` — 핵심 4원칙과 워크플로 (모든 세션에 자동 로드)
  - `.pi/skills/doc-sync` — 문서 갱신 절차 스킬
  - `.pi/skills/review-until-clean` — 리뷰어 Clean-판정 루프 스킬
  - `.pi/extensions/doc-guard.ts` — 코드 변경 시 문서 미갱신 감지·재촉 훅
  - `.pi/agents/reviewer.md` — ISSUES/CLEAN 판정 리뷰어 (프로젝트 스코프)
  - 자세한 내용: [[harness]], [[decisions/0001-하네스-엔지니어링-도입|0001-하네스-엔지니어링-도입]]

### Added (구현 플랜)

- **구현 진행 플랜 확정** — 얇은 수직 슬라이스 원칙, Phase 0(스파이크)→P1(RPC)→P2(Replicate) 순서, 완료 정의, 설계 난점 3건. [[plan]]
  - ADR-0003: 기반 스택 **패키지 참조 고정** (NuGet + UPM)
  - ADR-0004: MonoBehaviour RPC 계약 **자동 생성** (UniNet 자체 소스젠, 수동 폴백 유지)
