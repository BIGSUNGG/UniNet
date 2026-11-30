# 오브젝트 풀링 (F07)

- **상태**: 구현됨 (생성기 0.3.4, 패키지 0.29.0)
- **최초 작성**: 2026-11-30
- **마지막 갱신**: 2026-11-30

## 개요

동적 스폰/디스폰(프리팹 인스턴스) 경로가 `Instantiate`/`Destroy` 대신 **프리팹 단위 풀**을 쓸 수 있다. 기본값은 **off**이고, off 면 스폰·디스폰 경로가 0.28.0과 동일하게 인스턴스 생성/파괴를 그대로 수행하며 **와이어 바이트도 같다**.

목적은 탄막·미니언·아이템 드롭처럼 초당 수십 건이 스폰/디스폰되는 게임에서 GC 스파이크와 인스턴스화 비용을 없애는 것이다.

## 요구사항 / 목표

- 스폰/디스폰 경로(서버 `NetworkInstantiate`/`NetworkDestroy`, 클라 스폰 메시지 적용/디스폰 메시지 적용)에서 프리팹 인스턴스를 재사용하는 **옵션**(기본 off).
- 풀 키 = **프리팹**(`NetworkSpawnable.PrefabId`), 프리팹별 보관 상한, 도메인 리로드·씬 전환·서버 정지 시 정리.
- 디스폰 → 재스폰 시 **상태 초기화 계약**: 복제 값·소유권·관심 필터 가시성 집합·`NetworkBehaviour` 내부 캐시·참조(F06)가 이전 생애에서 새지 않는다.
- `OnNetworkSpawn` / `OnNetworkDespawn` 호출 규약은 **풀 사용 여부와 무관하게 동일**하다.
- off 일 때 기존 동작·바이트·성능 불변.

## 공개 표면

| 요소 | 표면 | 책임 |
|---|---|---|
| 정책 | `NetworkObjectPool.Enabled` (기본 `false`) | 풀 사용 여부. 꺼져 있으면 `Acquire`는 항상 새 인스턴스, `Release`는 항상 거부(호출자가 파괴) |
| 정책 | `NetworkObjectPool.CapacityPerPrefab` (기본 32) | 프리팹별 보관 상한. `0`/음수 = 보관 안 함 |
| 관측 | `NetworkObjectPool.Count(ulong prefabId)` · `PooledPrefabCount` | 보관 중 개수 / 키 종류 수 |
| 정리 | `NetworkObjectPool.Clear()` | 모든 보관 인스턴스 파괴 + 키 비움 (씬 전환·세션 정지 경로가 호출) |
| 콜백 | `NetworkBehaviour.OnNetworkSpawn()` · `OnNetworkDespawn()` (`protected virtual`) | 스폰 후 / 디스폰 직전. 두 번째부터는 **동일 인스턴스에서 재호출**된다 |
| 콜백 | `NetworkBehaviour.OnNetworkPoolReset()` (`protected virtual`) | 풀에서 꺼낼 때 1회. Awake가 한 번만 도는 컴포넌트가 자기 캐시·시드를 다시 세우는 지점 |
| 내부 | `NetworkObjectPool.Acquire/Release` · `NetworkBehaviour.ResetForPoolReuse` · 생성기 `__UniNetResetState` | 게임 코드가 직접 부를 일은 없다 |

`Acquire`/`Release`는 `internal`이다 — 풀은 스폰 경로가 소유한다.

## 콜백 호출 규약

| 경로 | `OnNetworkSpawn` | `OnNetworkDespawn` |
|---|---|---|
| 서버 `NetworkInstantiate` | 등록(`RegisterDynamicObject` + netId/slot 마크) 후, **`BroadcastSpawn` 직전** → 콜백이 세팅한 값이 스폰 기준선에 실린다 | `NetworkDestroy`에서 **등록 해제 전**(`DestroyObject` 호출 전) |
| 클라 스폰 메시지 적용 | 슬롯 등록 + 기준선(transform·full state) 적용 후 | — |
| 클라 디스폰 메시지 적용 | — | **`client.Unregister` 전** — `NetId`/`SubId`/`IsOwner`가 유효하다 |
| 호스트 | 서버 경로 1회만 (클라 등록은 서버 원본 재사용이므로 중복 발화 없음) | 서버 경로 1회만 |
| 씬 오브젝트 등록 | 발화하지 않는다 (동적 스폰 전용 계약) | 발화하지 않는다 |

- **풀 사용 여부와 무관**: 첫 생애에서 콜백 횟수·시점이 같다. 풀 경로 재사용에서는 같은 인스턴스에 `OnNetworkPoolReset` → `OnNetworkSpawn`이 다시 불린다.
- **호스트 디스폰**: `NetworkDestroy`가 인스턴스를 풀에 반환한 뒤 호스트 로컬 클라가 같은 디스폰을 적용하지만, `UniNetSpawn.Remove`는 **서버 원본(`IsServer`)을 다시 반환·파괴하지 않고 등록만 해제**한다. `NetworkObjectPool.Release`도 이미 보관 중인(풀 루트 아래) 인스턴스를 다시 보관하지 않는다 — 중복 엔트리는 다음 `Acquire` 두 번이 한 GameObject를 두 netId에 주는 원인이었다.
- 스폰/디스폰 엣지 가드는 `NetworkBehaviour.NotifyNetworkSpawn/Despawn`의 내부 플래그가 담당한다 — 중복 호출 경로(핸드오프·중복 스폰 메시지)에서 콜백이 두 번 돌지 않는다.

## 상태 초기화 계약

풀에서 꺼낸 인스턴스는 `ResetForPoolReuse()`를 거친 뒤 새 생애를 시작한다. 순서는 아래와 같다.

1. **정체성·등록 상태**: 내부 `netId`·`SubId`·동적 플래그·세대 스탬프(서버/클라) 필드를 0으로 지운다. `_rewindHistory`(리와인드 이력)도 버린다. 주의: 보관 중(미등록) 인스턴스의 공개 `NetId` getter는 `_netIdComputed == false`라 계층 해시를 다시 계산해 0이 아닌 값을 돌려준다 — 어느 피어도 쓰지 않는 임시 값이므로 풀 인스턴스의 신원을 `NetId`로 판단하지 말 것(식별자는 새 생애의 등록이 부여한다).
2. **정책 값**: `NetworkPriority` · `NetworkUpdateFrequencyHz` · `NetworkReplicationDelivery` · `NetworkCullDistance` · `NetworkDormant` · `NetworkRewindHistory`를 **첫 스폰 시점의 값**으로 복원한다. 게임이 스폰 시점에 바꾼 정책이 재사용에서도 유지되고, Awake에서 프리팹에 박은 정책(예: `NetworkTransform`의 `Delivery.Unreliable`)이 기본값으로 되돌아가지 않는다.
3. **복제 필드**: 생성기가 방출한 `__UniNetResetState`가 모든 `[Replicated]` 필드를 기본값으로 되돌린다(배열 = `Array.Empty`, `List` = 새 리스트, 그 외 `default`). 이 단계가 **필수**인 이유는 스폰 기준선이 모든 필드를 싣지 않기 때문이다 — `OwnerOnly`는 비소유자에게, `SkipOwner`는 소유자에게 오지 않는다. 리셋이 없으면 이전 생애의 그 값이 새 생애에 그대로 남는다.
4. **컴포넌트 리셋**: `OnNetworkPoolReset()` — Awake에서 만든 시드·캐시를 다시 세운다. `NetworkTransform`(자세 시드·보간 버퍼·예측/소유권 스트림·`_ackState`)과 `NetworkParent`(해석된 부모·복제 로컬 회전 시드)가 구현한다. `NetworkTransform`은 정책(`NetworkReplicationDelivery`)을 건드리지 않는다 — 2단계가 복원한 첫 스폰 기준선이 그대로 유지된다.
5. **소유권·관심 필터**: 소유권은 클라 캐시(`client.Unregister`가 소유자 항목도 지운다)와 서버 항목(파괴 시 제거)에서 사라지고, 가시성 집합(`_visible`/`_everVisible`)은 `DestroyObject`가 정리한다. 새 생애의 소유권은 스폰 메시지의 `SendOwnerUpdate`가, 관심 필터는 서버의 관련성 판정이 다시 세운다.
6. **참조(F06)**: 참조 필드도 리셋 대상이라 `null`로 돌아간다. 새 생애 기준선이 실어 오는 참조만 유효하다.

게임 컴포넌트는 게임 상태(체력·탄약·대상 등)를 **`OnNetworkPoolReset` 또는 `OnNetworkSpawn`**에서 초기화한다. 컴포넌트에 직접 만든 캐시가 있다면 `OnNetworkPoolReset`이 그 자리다.

### Message 필드는 스폰 훅에서 다시 시드한다

`[Replicated]` 필드의 타입이 `[Message]` 클래스라면 기본값이 `null`이고, MessageProtocol 직렬화는 `null`을 거부한다. 즉 리셋 후 그대로 스폰되는 경로(값을 세팅하지 않는 경우)는 서버에서 예외가 된다. `NetworkTransform._ackState`가 그 예이며, 그의 `OnNetworkPoolReset`이 빈 봉투를 다시 만든다:

```csharp
protected override void OnNetworkPoolReset()
{
    _ackState = new UniNetBlobEnvelope { Data = new byte[0] };   // Message 필드는 null 이 될 수 없다
}
```

## 정리 경로

| 시점 | 동작 |
|---|---|
| 씬 전환(`UniNetDriver.OnSceneLoaded`, ADR-0035 경로) | `NetworkObjectPool.Clear()` — 이전 씬의 보관 인스턴스를 모두 파괴한 뒤 씬 등록을 수행한다 |
| `ClientStop` / `ClientAsync`(새 클라 세대) | `Clear()` — 풀 인스턴스는 그 세션 소유다 |
| `ServerStop` / `ServerStopAsync` | `Clear()` — 서버 정지도 세션 종료다 |
| 도메인 리로드 | `[RuntimeInitializeOnLoadMethod(SubsystemRegistration)]`이 `Enabled=false`·상한 32·빈 풀로 되돌린다(스태틱 오염 방지) |

## 구현 메모

- **풀 루트**: `UniNetPool`(`HideFlags.HideAndDontSave`) 아래에 보관 인스턴스를 비활성으로 둔다. Play Mode에서는 씬 전환에도 살아남도록 `DontDestroyOnLoad`를 걸지만, 씬 전환 훅이 곧 `Clear()`하므로 실제로 남지 않는다.
- **씬 등록과의 관계**: `NetworkBehaviour.CollectSceneObjects`는 동적 스폰 인스턴스를 등록 대상에서 제외하므로, 풀에 잠든 인스턴스가 씬 오브젝트로 오등록되지 않는다.
- **프리팹 키**: 풀 키는 `NetworkSpawnable.PrefabId`(에디트 타임 각인 GUID 해시)다. 각인되지 않은 프리팹(마커 없음·id 0)은 풀링하지 않고 기존 경로로 처리한다.
- **바이트 불변**: 풀은 인스턴스 수명만 바꾼다 — 스폰 기준선·델타·배치 레이아웃·프로토콜 버전은 손대지 않는다(테스트로 고정).

## 제한

- 풀 대상은 **동적 스폰 프리팹 인스턴스**뿐이다. 씬 오브젝트·런타임 생성 오브젝트(ADR-0024로 스폰 거부되는 것)는 대상이 아니다.
- `[Message]` 필드는 리셋 후 `null`이므로, 스폰 훅에서 다시 시드하지 않으면 서버 직렬화가 예외를 낸다(위 계약).
- 인스턴스별 Unity 컴포넌트 상태(파티클·Animator·TrailRenderer 등)는 라이브러리가 리셋하지 않는다 — 게임이 `OnNetworkPoolReset`/`OnNetworkSpawn`에서 처리한다.
- 보관 상한을 넘긴 반환은 파괴된다(풀 확장 없음).

## 테스트

`Sandbox/Assets/Tests/EditMode/ObjectPoolingTests.cs` (8건) · 픽스처 `Sandbox/Assets/Tests/Fixtures/ObjectPoolFixtures.cs` (`PoolProbe`)

| 테스트 | 고정하는 것 |
|---|---|
| `풀_재사용은_이전_생애_상태를_누수하지_않는다` | 같은 인스턴스 재사용 · OwnerOnly(비소유자 기준선) 미누수 · 컬렉션·참조·내부 캐시·정책 리셋 · 콜백 누적 횟수 |
| `풀_상한을_넘으면_파괴된다` | 프리팹별 상한 · 초과 반환 거부 · 미등록 키 |
| `씬_전환_정리_Clear_는_풀과_보관_인스턴스를_버린다` | `Clear()`가 보관 인스턴스를 파괴하고 키를 비운다 |
| `스폰_디스폰_콜백_규약은_풀_사용_여부와_무관하게_동일하다` | off/on에서 첫 생애 콜백 횟수 동일 · 재사용에만 풀 리셋 추가 |
| `기본값_off_는_스폰_바이트와_동작이_불변이다` | 기본값 off · 스폰 기준선 바이트가 풀 사용 여부와 무관 |
| `서버_스폰_콜백은_스폰_기준선_직전에_실행된다` | 콜백이 세팅한 값이 스폰 기준선에 실려 클라 도착 · 서버 디스폰 콜백 1회 |
| `호스트_경로는_디스폰한_인스턴스를_풀에_두_번_보관하지_않는다` | 호스트(`NetworkDestroy` + 클라 `Remove`) 후 풀 엔트리 1건 · 재사용 후 0건 · 살아있는 인스턴스 재대여 금지 — 두 netId 가 다른 GameObject |
| `풀_재사용은_첫_스폰에_정한_정책_기준선을_덮지_않는다` | configure 가 세운 `NetworkReplicationDelivery` 가 재사용에서 유지(Awake 기본값이 덮지 않음) |

**되돌림 프로브**: `ResetForPoolReuse`에서 `ResetState`·`OnNetworkPoolReset` 호출을 주석 처리하면 위 8건 중 2건(`풀_재사용은_이전_생애_상태를_누수하지_않는다`, `스폰_디스폰_콜백_규약은_풀_사용_여부와_무관하게_동일하다`)이 실패한다(`Expected: 1 / But was: 0`, `.crew/logs/f07-revertprobe.xml`). **중복 반환 가드 프로브**(L Wave 2 리뷰 F1): `UniNetSpawn.Remove`의 `!nb.IsServer` 게이트와 `NetworkObjectPool.Release`의 중복 보관 검사를 제거하면 `호스트_경로는_…`이 `Expected: 1 / But was: 2`로 실패한다(`.crew/logs/uni-fix3-revertprobe.xml`, 8건 중 1실패).

**검증 결과(2026-11-30)**: EditMode **484케이스 / 483통과 / 0실패 / 1건너뜀**, `error CS` 0 · `Unable to resolve reference` 0 (`.crew/logs/uni-fix3-editmode-final.log`), 2프로세스 PASS 8 / FAIL 0 (`Builds/2proc-client.log`), 생성기 헤드리스 72/72. 상세 실행 기록은 `.crew/audit/lfeat/UNI_fix3_report.md`(게이트 표·프로브 증거).

## 관련 문서

- [[architecture]] — `UniNet.Unity` 레이어의 `NetworkObjectPool` 위치
- [[0024-Fusion식-spawnable-프리팹-스폰-시스템|ADR-0024]] — 프리팹 마커·`PrefabId` 각인(풀 키의 출처)
- [[features/object-reference-serialization]] — 참조 필드의 리셋 대상
- [[features/network-parent]] · [[features/snapshot-tick-interpolation]] — `OnNetworkPoolReset`을 구현한 컴포넌트(부모 링크 캐시·보간 버퍼)
- [[changelog]] — 2026-11-30 Added · Fixed(L Wave 2 리뷰 F1·F3·NOTE)
- `Package/CHANGELOG.md` 0.29.0 · `README.md` · `skills/uninet/SKILL.md` — 소비자 문서
