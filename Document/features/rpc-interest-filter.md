# RPC 관심 필터 (브로드캐스트 수신자 필터)

- **상태**: 구현됨 (기본 OFF)
- **최초 작성**: 2026-11-29
- **마지막 갱신**: 2026-12-01

## 개요

상태 복제는 관심도(관찰 거리·그리드)로 걸러지지만, **RPC 브로드캐스트(`ClientRpc`/`Multicast`)는 서버의 모든 연결로 나간다** — 대규모 세션에서 이벤트 부하가 연결 수에 선형으로 비례해 커진다. F01 은 브로드캐스트를 **그 오브젝트에 관심이 있는 연결에만** 보내는 옵션을 추가한다.

**기본값은 꺼짐이고, 꺼져 있으면 프레임·전송 경로가 이전과 완전히 동일하다**(생성 코드 변경 0, 와이어 포맷 불변). 켜는 순간부터 `ClientRpc`/`Multicast` 브로드캐스트의 수신자가 줄어든다.

## 사용법

```csharp
// 서버 시작 전에 설정 — UniNetManager 가 만든 서버가 이 인스턴스를 그대로 받는다
UniNetManager.InterestFilter.Enabled = true;
UniNetManager.InterestFilter.CellSize = 64f;            // 관심 반경 판정에 쓰는 격자 셀 크기(월드 단위)
UniNetManager.InterestFilter.MaxCellsPerObject = 9;     // 자기 셀 + 이웃 = 3×3
UniNetManager.InterestFilter.IncludeUnspawnedObservers = false;
UniNetManager.InterestFilter.ExitPolicy = InterestExitPolicy.Keep;   // 이탈 정책 — 기본 Keep(F02b)

await UniNetManager.ServerAsync(7777);

// 진단 — 필터가 건너뛴 브로드캐스트 수(연결 1건당 1)
Debug.Log($"RPC 브로드캐스트 건너뜀 {UniNetEnvironment.Server.BroadcastSkippedCount}");
```

엔진 없이 `NetworkServer` 를 직접 쓰는 호스트는 `server.InterestFilter` 로 같은 옵션을 설정한다. `server.ReceiverFilter = 나만의 IReceiverFilterAdapter` 로 판정 자체를 교체할 수도 있다(`null` = 기본 판정). `server.InterestFilter = null` 은 "옵션 없음"으로 읽혀 **기본 판정이** 꺼진다(커스텀 `ReceiverFilter` 는 그대로 동작한다) — 기본 판정이 사라질 뿐 송신 경로는 레거시 그대로다(판정 지점에서 예외가 나지 않는다, SEC-004).

## 판정 규칙

브로드캐스트 대상 연결은 아래를 **모두** 만족할 때만 전송한다.

1. **스폰 여부** — 대상 오브젝트가 그 연결에 스폰되어 있다(= `NetworkServer` 의 가시 집합에 있다). `IncludeUnspawnedObservers = true` 면 이 조건을 생략한다.
2. **관심 셀** — 연결의 관찰 위치(그 연결의 **플레이어 오브젝트** 위치, 없으면 `SetViewerPosition` 값)가 대상 오브젝트의 격자 셀에서 `MaxCellsPerObject` 가 허용하는 반경 안에 있다.

`MaxCellsPerObject` → 반경 변환: `side = floor(sqrt(MaxCellsPerObject))`, 짝수면 1 감소(최소 1), 최대 33 — `radius = (side-1)/2` 셀. 기본 9 는 side 3 = 3×3 = 반경 1 셀(`CellSize` 64 → 약 64 m 이내), 1~8 은 side 1 = 반경 0(자기 셀만), 25 는 5×5(반경 2), 1089 이상은 상한(반경 16). 표 경계값은 `InterestFilterTests` 가 고정한다.

자기 오브젝트 특례 분기는 두지 않는다: 연결의 관찰 위치가 곧 대상 오브젝트의 셀이므로(같은 `TryGetObjectCellXZ` 결과) delta 0 이고 반경 0 에서도 판정이 참이다. `자기_오브젝트는_반경_0에서도_받는다` 가 이 계약을 고정한다.

**fail-open 규칙**(필터가 조용히 트래픽을 없애지 않도록):

- 관찰 위치를 모르는 연결(플레이어 오브젝트 미설정 + 뷰어 위치 미설정) → **보낸다**
- 대상 오브젝트의 위치를 모르는 경우(`IUniNetSpawnTransform` 미구현) → **보낸다**
- `CellSize` 가 0 이하/무한 → 필터가 꺼진 것과 같다(**보낸다**)

## 동작 상세

- **훅 위치**: `ServerConnection.Channel` 이 지연 데코레이터(`FilteringSystemChannel`)를 돌려준다. 생성 코드의 브로드캐스트 루프는 `conn.Channel.UniNetSend(...)` 를 호출하므로 생성기 변경 0 으로 가로챌 수 있다. 원본 채널은 `ServerConnection.RawChannel`(internal)로 남아 있고, **연결 해제·강제 종료 경로는 원본을 쓴다**(`HubBase` 캐스팅이 필요하므로 데코레이터를 넘기면 안 된다).
- **판정 단위**: 게임 RPC 만 대상(`methodId >= UniNetWireIds.ReservedMethodIdBoundary` = 64). 시스템 와이어(7/8/10/12/15 등)는 그대로 통과한다. 페이로드 앞 8바이트가 netId(생성기 인코딩 계약)이므로 본문 파싱 없이 읽는다.
- **프레임 내 캐시**: 판정 결과를 `(연결, 오브젝트)` 키로 캐시하고 **매 복제 틱 시작**(`TickReplicationCore`)에 비운다. 한 프레임에 같은 오브젝트로 브로드캐스트가 여러 번 나가도 판정은 1회다. 캐시 상한 32K 항목, 넘으면 전체 비움. 캐시는 **첫 필터 판정 때 할당**되므로 꺼져 있으면 존재하지 않고, **송신 경로와 같은 메인 스레드에서만** 읽고 쓴다(판정을 지우는 복제 틱과 같은 스레드 → 잠금 없음). 다른 스레드가 읽는 건 `BroadcastSkippedCount` 뿐이며 `Volatile`/`Interlocked` 로 발행한다.
- **필터 예외**: 그 브로드캐스트는 **그 연결로 전송하지 않고** `BroadcastSkippedCount` 를 증가시키고 `(연결,오브젝트)` 최초 1회 + 전역 5초 1회로 스로틀 로그를 남긴다. 예외가 프레임을 중단시키지 않는다(다음 연결·다음 브로드캐스트는 계속 진행).
- **가시성·휴면 훅 예외는 객체 단위로 격리된다(UNI-PERF-011, 0.31.2)**: 복제 틱이 `UpdateVisibility`(그 안의 `IUniNetReplicationPolicy.IsNetworkRelevant`)·`IsNetworkDormant` 를 객체별 try/catch 로 호출한다. 예외 객체는 그 틱만 건너뛰고(`VisibilitySkippedCount` + 객체당 5초 스로틀 `LogFault` 1건) 나머지 객체의 델타·배치는 계속 전송된다. 이전에는 훅 하나의 예외가 `TickReplication` 전체를 중단시켰다.
- **전달 패스의 같은 훅도 후보 단위로 격리된다(UNI-PERF-012, 0.31.4)**: 복제 틱 2차(전달) 패스도 후보마다 `IsNetworkDormant`·`NetworkReplicationDelivery`·`IsRelevant`(`IsNetworkRelevant`·`NetworkCullDistance`·스폰 transform)를 호출하므로 같은 규약을 적용한다. 예외 후보만 그 틱을 건너뛰고(`DeliverySkippedCount` + sub 당 5초 스로틀 `LogFault` 1건) 나머지 후보·틱 꼬리 flush 는 계속된다. 채널 송신 예외는 계속 틱을 중단한다.
- **훅 격리는 부류 전체로 닫힌다(UNI-PERF-013, 0.31.5)**: 정책 접근을 `TryReadPolicy` 단일 경로로 모으고 `ForceSendHeld` 의 `IsRelevant` 와 틱 `try` 밖의 `RefreshGrid`(`GetSpawnTransform`)까지 격리해, `IsNetworkRelevant`·`IsNetworkDormant`·`NetworkReplicationDelivery`·`NetworkPriority`·`NetworkUpdateFrequencyHz`·`GetSpawnTransform` 6종이 어느 경로에서 던져도 복제 틱이 완주한다. 스킵은 `VisibilitySkippedCount`(1차·그리드 갱신)/`DeliverySkippedCount`(전달)로 관측되고, 스킵된 후보는 스냅샷 되돌림으로 다음 틱에 재시도된다(아래 재시도 계약 — `replication-batching-delivery.md`).
- **비용**: 켜져 있을 때 연결·오브젝트당 프레임 1회 `transform.position` 읽기 + 셀 정수 변환. 꺼져 있으면 `ServerConnection.Channel` 이 옵션 두 개(`ReceiverFilter` null-coalescing 검사, `NetworkProfiling.Enabled`)를 읽고 마스크를 비교한 뒤 `RawChannel` 을 그대로 돌려준다 — 데코레이터 생성·판정 캐시 할당 0.
- **옵션 변경 시점**: 옵션은 **매 송신 시** 읽는다(채널 getter 가 마스크 변화를 보고 데코레이터 체인을 재구성). 세션 도중 `Enabled` 를 바꿔도 다음 송신부터 적용되며, 이전에 연결된 커넥션이 옛 체인에 묶이지 않는다.
- **DRPC 위임 지점**: 판정 인터페이스는 `IReceiverFilterAdapter` 하나이고, DRPC 가 RPC-F11(수신자 필터) API 를 동봉하면 `NetworkServer` 내부 판정 대신 그 API 로 위임하는 어댑터 1개를 끼우면 된다(브로드캐스트 경로의 나머지는 불변).

### 알려진 한계 — 지향(targeted) 전송도 함께 걸린다

생성 코드에서 `ClientRpc`/`Multicast` 브로드캐스트와 `To(connId)`/`ToOwner()` 는 **같은 `conn.Channel.UniNetSend` 호출**을 쓰고 둘 다 `SnapshotConnections()` 를 순회한다. 런타임에 둘을 구분할 신호가 없으므로(생성기 변경 없이는 불가능), 필터를 켜면 지향 전송도 같은 판정을 받는다.

따라서 **필터는 서버 측 관심 컬링(그리드 가시성 등)과 함께 켜는 것을 전제**한다: 클라이언트가 그 오브젝트를 관찰하지 않는다면 그 오브젝트의 RPC 를 받을 이유도 없다는 계약이다. 그리드 없이 필터만 켜면, 클라이언트에 여전히 스폰되어 있는 원거리 오브젝트로의 지향 RPC 가 드롭될 수 있다. DRPC RPC-F11 이 동봉되면 이 제약은 사라진다.

## 관심 이탈 정책 (F02b)

F01 의 격자 가시성은 관심 밖으로 나간 오브젝트를 **그 연결의 가시 집합에서 제거**한다(파괴 신호는 보내지 않는다). 클라이언트에는 마지막 상태의 인스턴스가 남고 이후 델타·복제는 오지 않는다. F02b 는 이 남은 인스턴스를 서버가 어떻게 다룰지 정한다.

```csharp
UniNetManager.InterestFilter.ExitPolicy = InterestExitPolicy.Hide;   // 기본 Keep
```

| 값 | 동작 |
|---|---|
| `Keep` (기본) | F02b 이전과 동일. 숨김 신호 없음 · 클라이언트는 마지막 상태를 유지한다. 와이어 16 미사용. |
| `Hide` | 이탈한 연결에만 `[netId:u64][visible=false]`(와이어 16)를 1회 보낸다. 재진입 시 `visible=true` → 기존 가시성 기준선(스폰) 순서로 복구한다. |

규칙:

- **연결 한정**: 숨김/해제 신호는 그 연결에만 간다(브로드캐스트 아님). 반복 틱에도 재전송하지 않는다(`_hidden` 집합이 1회를 보장).
- **`Keep` 은 무변경**: `ExitPolicy != Hide` 면 숨김 장부를 만들지도, 와이어 16 을 쓰지도 않는다.
- **소유권 예외**: `entry.OwnerConnId` 인 연결의 오브젝트는 이탈해도 숨기지 않는다(자기 캐릭터가 사라지면 조작 불가). 소유권이 숨겨진 연결로 넘어오면 `SetOwner`/`ReassignOwnership` 이 즉시 `visible=true` 를 보낸다.
- **정리**: 연결 해제 시 `_hidden` 의 그 연결 항목, 오브젝트 파괴 시 모든 연결의 숨김 집합에서 netId 를 제거한다(파괴 신호 뒤 재사용 netId 로 Hide 가 새지 않게).
- **전송 경로**: 와이어 16 은 ReliableOrdered 시스템 메시지다. `Show` 는 재진입 기준선보다 **먼저** 같은 레인에 들어가므로 클라이언트는 보이는 상태에서 기준선을 적용한다. `IUniNetSystemChannel.SendVisibility` 는 기본 no-op 이고, `SystemChannelDecorator`/`ProfiledSystemChannel` 이 전달·계상(9바이트, System 채널)한다 — 새 시스템 와이어를 추가할 때 데코레이터 전달을 빠뜨리면 조용히 사라진다.
- **클라이언트 표현**: `UniNetSpawn.ApplyVisibility` 가 인스턴스의 `Renderer`(비활성 자식 포함)를 끄고/켠다. 콜라이더·로직·인스턴스는 그대로 두므로 재진입 기준선이 기존 인스턴스에 적용된다(재인스턴스화 없음).
- **비용**: `Keep` 은 옵션 비교 1회 외 0(와이어·장부 없음). `Hide` 는 이탈/재진입 전이에서만 집합 연산 1회 + 9바이트 1건.

### 알려진 한계 — Hide 는 렌더만 끈다

숨김은 클라이언트 표현(렌더러)만 끄므로, 그 오브젝트로 향하는 **지향 RPC**(`To(connId)`/`ToOwner()`)는 계속 도착해 핸들러가 실행될 수 있다. F01 브로드캐스트 필터와 함께 켜면 브로드캐스트는 이미 걸러지고, 지향 전송의 차단은 DRPC RPC-F11(수신자 필터)의 몫이다.

## 테스트 / 검증

`Sandbox/Assets/Tests/EditMode/InterestFilterTests.cs` 10종 — 기본값 계약, off 일 때 수신자 수 불변·`ReferenceEquals` 로 채널 원본 동일(데코레이터 할당 0), on 일 때 관심 셀 밖 연결 제외, 자기 오브젝트 반경 0 포함, 미스폰 연결 기본 제외 + `IncludeUnspawnedObservers` 포함, 어댑터 예외 시 전송 0 + 카운터(프레임 계속), 프레임 내 캐시로 판정 1회, 시스템 와이어(`methodId < 64`)는 필터가 켜져도 판정 없이 통과, `MaxCellsPerObject` → 반경 표(1~8→0·9→1·25→2·1089→16·상한), `InterestFilter = null` 대입 후 판정·브로드캐스트·채널 선택이 모두 예외 없이 레거시 경로로 통과(SEC-004).

2026-11-29: 위 9종 통과(Unity 배치 EditMode 전체 424케이스·`Builds/tests-editmode-round2-fix2.xml`; 최초 구현 증거는 `Builds/tests-editmode-round2-f01.xml`). OFF 판정 캐시 할당 0 계약은 `AuditRound2ContractTests` 가 리플렉션으로 따로 고정한다.

`Sandbox/Assets/Tests/EditMode/InterestExitPolicyTests.cs` 4종 — 기본 `Keep` 이 숨김·파괴·추가 기준선을 만들지 않음, `Hide` 가 이탈 시 숨김 1회 후 델타 미전송, 재진입 시 show → 기준선 → 델타 순서 복구, 소유 중 오브젝트의 Hide 금지.

## 변경 이력

- 2026-12-01 — UNI-PERF-012: 전달(2차) 패스의 사용자 훅 예외도 후보 단위로 격리해 `DeliverySkippedCount` 로 관측한다. 0.31.4
- 2026-12-01 — UNI-PERF-013: 훅 접근을 `TryReadPolicy` 단일 경로로 통일하고 `ForceSendHeld`·`RefreshGrid` 까지 격리해 훅 6종 예외가 복제 틱을 중단시키지 않는다. 스킵된 후보는 스냅샷 되돌림으로 다음 틱에 재시도된다. 0.31.5
- 2026-12-01 — UNI-PERF-011: 가시성·휴면 훅 예외를 객체 단위로 격리해 복제 틱 전체 중단을 막고 `VisibilitySkippedCount` 로 관측한다. 0.31.2
- 2026-11-29 — 최초 구현 (F01, 기본 OFF, 와이어·생성 코드 불변)
- 2026-11-29 — 라운드 2 리뷰 반영: 옵션 주석·문서 비용 문구를 실제(매 송신 옵션 재읽기)에 맞추고, 반경 유도 문구를 코드(floor·짝수 1 감소·상한 33)로 정정, 자기 오브젝트 특례 분기 제거(동작 불변 — 반경 0 테스트가 고정), 판정 캐시 지연 할당(OFF 할당 0), 테스트 3종 추가(시스템 와이어 통과·반경 표·off 채널 `ReferenceEquals`)
- 2026-11-29 — 라운드 3 SEC-004: `server.InterestFilter` 에 `null` 을 대입하면 `ReceiverFilter` getter 가 `InterestFilter.Enabled` 를 그대로 읽어 `NullReferenceException` 을 던졌다 — `InterestFilterOptions` 는 순수 C# 클래스라 유니티 파괴 예외가 아니다(필터 예외 격리 밖 — 다음 송신이 깨지고 연결이 끊겼다). getter 를 `InterestFilter?.Enabled == true` 로 바꿔 null 을 "옵션 없음"으로 읽는다 — 필터 off, 데코레이터 미생성, 레거시 경로. setter 예외(계약 파괴) 대신 읽기 측 방어를 택했다. 회귀 1종 추가.
