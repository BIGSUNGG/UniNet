# 네트워크 부모 (계층 이동)

- **상태**: 구현 완료 (v0.28.0)
- **최초 작성**: 2026-11-29
- **마지막 갱신**: 2026-11-29
- **관련**: [[0061-네트워크-부모]]

## 개요

`NetworkParent` 컴포넌트는 오브젝트의 **부모-자식 관계를 서버 권위로 동기화**한다(탑승·들기·부착). 서버가 부모를 바꾸면 그 사실이 복제되고, 클라이언트는 같은 계층을 재구성한다. 부모는 **Transform 참조가 아니라 netId(신원)** 로 전달되므로 씬 전환·늦은 등록·재스폰에서도 링크가 살아남는다.

옵트인이다 — 이 컴포넌트를 붙이지 않은 오브젝트는 동작도 바이트도 변하지 않는다.

## 요구사항

1. 서버가 `SetParent`/`ClearParent`를 호출하면 클라이언트 계층에도 같은 부모-자식 관계가 만들어진다.
2. 자기 자신·순환(자손을 부모로 지정) 시도는 서버에서 거부되고 와이어에 남지 않는다.
3. 부모 파괴 시 자식 처리(승격) 정책이 명시되어야 한다.
4. 씬 전환 중에도 링크가 유지된다.
5. 옵트인 — 컴포넌트가 없으면 기존과 동일하다.

## 설계

### 컴포넌트

`Package/Runtime/UniNet.Unity/NetworkParent.cs` (`NetworkBehaviour` 파생, `[DisallowMultipleComponent]`).

복제 상태:

| 필드 | 형식 | 의미 |
|---|---|---|
| `_parentNetId` | `ulong` | 부모 netId (0 = 부모 없음) |
| `_parentSubId` | `byte` | 부모 슬롯(한 GameObject에 컴포넌트가 여럿일 때) |
| `_lpx/_lpy/_lpz` | `float` | 로컬 위치 |
| `_lrx/_lry/_lrz/_lrw` | `float` | 로컬 회전 |

모든 필드가 `[Replicated]` 델타이므로 새 와이어가 없다. 델타 배치·기준선·캐치업·관심 필터·전송 신뢰성이 그대로 적용되고, 놓친 변경은 다음 기준선이 복구한다.

### 서버 API

```csharp
public bool TrySetParent(NetworkBehaviour parent);                         // 월드 자세 유지
public bool TrySetParent(NetworkBehaviour parent, Vector3 localPosition, Quaternion localRotation);
public bool ClearParent();
public bool HasParent { get; }
public ulong ParentNetId { get; }
public NetworkBehaviour CurrentParent { get; }   // 클라는 해석된 컴포넌트, 미등록/소멸 시 null
```

- `TrySetParent`는 서버 전용이다. 자기 자신·자손(`IsDescendantOfMe`, 조상 64단계 상한)을 부모로 주면 `false`를 반환하고 상태를 건드리지 않는다.
- 성공하면 서버 Transform 계층도 함께 바뀐다(자식 로컬 자세로 지정).

### 클라이언트 적용

- `_parentNetId`가 0이 아니고 `NetworkClient.Get(netId, subId)`로 부모를 찾으면 `transform.SetParent(parent.transform, true)` 후 복제된 로컬 자세를 적용한다.
- 부모가 **아직 등록되지 않았으면 제자리에 남아** 다음 프레임에 재시도한다(오브젝트가 사라지거나 엉뚱한 자세로 점프하지 않는다).
- 링크가 0으로 복제되면 월드 자세를 보존한 채 씬 루트로 승격한다.

## 동작 상세 — 승격 정책

| 상황 | 결과 |
|---|---|
| 서버: 부모 컴포넌트가 사라짐(파괴/비활성) | 컴포넌트가 스스로 `ClearParent()` → 0이 복제됨 |
| 서버: 부모 GameObject 파괴 | **Unity가 자식 계층을 함께 파괴한다.** 자식을 살리려면 게임이 파괴 경로에서 `ClearParent()`를 먼저 호출해야 한다 (프레임워크는 자동 승격하지 않는다) |
| 클라이언트: 부모 링크 0 복제 | 월드 자세 유지, 씬 루트로 승격 |
| 클라이언트: 부모 오브젝트 미등록/소멸 | 제자리 유지 + 매 프레임 재시도 (사라지지 않음) |
| 순환 시도 | 서버에서 `false`, 와이어 변화 없음 |

## 테스트 검증

`Sandbox/Assets/Tests/EditMode/NetworkParentTests.cs` (10건):

- 서버에서 부모를 설정하고 해제한다 (링크 + 로컬 자세 + `IsAttached`)
- 자손을 부모로 지정하면 순환이라 거부한다 (자기 자신 포함, 상태 불변)
- 부모의 로컬 포즈가 복제 필드로 샘플된다
- 서버는 부모 컴포넌트가 사라지면 링크를 스스로 지운다
- 씬 전환(파괴 후 같은 netId로 재등록)에도 링크와 로컬 자세가 유지된다
- 클라이언트가 복제 링크로 계층을 재구성한다 (SetParent + 복제 로컬 자세 + `CurrentParent`)
- 클라이언트에서 부모를 못 찾으면 제자리(월드 좌표 불변)에 남는다
- 링크가 0이면 월드 자세를 유지한 채 씬 루트로 승격한다
- 출발지/부모가 움직여도 자식의 로컬 자세는 안정적이다 (2회차 기록)
- 컴포넌트가 없으면 계층이 그대로다 (옵트인)

## 변경 이력

- 2026-11-29: 최초 구현 (v0.28.0). [[0061-네트워크-부모]]
