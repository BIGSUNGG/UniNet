# 오브젝트 참조 직렬화 (F06)

- **상태**: 구현됨 (생성기 0.3.3, 패키지 0.29.0)
- **최초 작성**: 2026-11-30
- **마지막 갱신**: 2026-11-30

## 개요

`[Replicated]` 필드와 RPC 인자에 `NetworkBehaviour`(파생 컴포넌트 포함) 참조를 그대로 넣을 수 있다. 참조는 **정체성**으로만 와이어에 실린다 — `netId`(8바이트) + `SubId`(1바이트), 참조당 **9바이트**. 수신 측은 그 정체성을 살아있는 오브젝트 표(`NetworkClient.Get`/`NetworkServer.Get`)에서 해석하므로 Transform·컴포넌트 참조를 게임이 따로 들고 다닐 필요가 없다. 대상을 못 찾으면 `null` + 진단 카운터(`UniNetReference.UnresolvedCount`)다.

새 와이어·새 프레임은 없다 — 스폰·소유권·`NetworkParent`가 이미 쓰는 정체성 표현을 그대로 재사용한다. 따라서 프로토콜 버전 범프도 없다.

## 요구사항 / 목표

- `[Networked]`(이 프로젝트에서는 `[Replicated]`) 필드와 RPC 인자 모두에서 `NetworkBehaviour` 및 그 파생 타입 참조를 지원한다.
- 와이어는 기존 NetId/`SubId` 표현 재사용 — 참조당 9바이트, `null`은 `netId 0` 센티널 8바이트.
- 수신 해석 실패(미등록·디스폰·타입 불일치)는 예외가 아니라 `null`이고, 관측 가능한 카운터를 남긴다.
- 자기 참조·순환 참조는 와이어에 재귀를 만들지 않는다(참조는 값이 아니라 정체성이다).
- 참조를 쓰지 않는 기존 메시지는 **바이트 단위로 불변**.

## 설계

| 요소 | 표면 | 책임 |
|---|---|---|
| 와이어 | `UniNetReference.Write(ref MessageBufferWriter, NetworkBehaviour)` | `null`/파괴된 참조 → `netId 0`(8B), 아니면 `netId`(8B) + `SubId`(1B) |
| 해석 | `UniNetReference.Read<T>(ref MessageBufferReader)` | `T : NetworkBehaviour`. `netId 0` → `null`, 표에 없거나 `T`가 아니거나 파괴됐으면 `null` + 미해석 카운터 |
| 헬퍼 | `UniNetReference.Resolve(ulong, byte)` · `TryGet<T>(ulong, byte, out T)` | 직접 조회가 필요한 게임 코드용. `Read`와 같은 판정 |
| 진단 | `UniNetReference.UnresolvedCount` · `ResetDiagnostics()` | 프로세스 전역 누적(Interlocked). 성공 해석은 세지 않는다 |
| 생성기 타입 | `CodeGenerator/Emitter.Types.cs` `ArgKind.NetworkBehaviour` | `Emitter.IsNetworkBehaviourRef` — 베이스 체인을 올라가 `UniNet.Unity.NetworkBehaviour`를 찾는다 |
| 생성기 방출 | `CodeGenerator/Emitter.Args.cs` · `Emitter.Partial.cs` | RPC 인자·필드는 `UniNetReference.Write/Read<T>`로 위임. 델타 마스크는 `ReferenceEquals` |
| 진단 완화 | `CodeGenerator/UniNetCodeGenerator.cs` `FieldModel.IsNetworkBehaviourRef` | 참조 필드를 UNINET002(지원되지 않는 타입)에서 제외. 메시지 문구에 참조 허용 명시 |

조회 순서는 `UniNetEnvironment.Client` → `UniNetEnvironment.Server` — 호스트 모드처럼 같은 인스턴스를 공유하는 구성에서 한 표만 있어도 해석된다. Unity의 `== null` 오버로드를 쓰므로 **표에 남은 파괴(디스폰) 인스턴스는 해석 성공이 아니라 `null` + 카운터**다(좀비 참조 금지).

### 델타 마스크가 `ReferenceEquals`인 이유

리플리케이션 델타는 "값이 바뀌었는가"를 `object.Equals`로 판정한다. `UnityEngine.Object`는 파괴된 인스턴스와 `null`을 **같다**고 보고, 참조 필드에서 "대상이 디스폰돼 참조를 지웠다"는 변경이 정확히 그 모양이다 — `Equals`로는 델타가 통째로 사라져 클라가 파괴된 참조를 계속 들고 있게 된다. 그래서 참조 필드만 `ReferenceEquals`로 비교한다(다른 필드의 비교 규칙은 불변).

### 컬렉션 요소는 여전히 거부

`List<NetworkBehaviour>`·`NetworkBehaviour[]` 같은 컬렉션은 지원하지 않는다(UNINET002 유지). 원소 참조를 여러 개 보내려면 `[Message]` 타입으로 감싼다 — 기존 "중첩 컬렉션 금지" 규칙과 같은 이유(요소 인코딩이 옵션 플래그와 얽혀 있음).

## 동작 상세

- **RPC**: 인코더 `__UniNetEncode_<Rpc>(netId, subId, …, 참조, …)`가 참조를 9바이트로 덧붙인다. 페이로드 레이아웃은 `netId(8) + subId(1) + 인자들` 그대로이고, 인자 자리만 늘어난다.
- **리플리케이션**: 필드 변경 시 델타에 `mask(4) + 정체성(9)`가 실린다. 초기 기준선·캐치업·관심 필터·조건부 정책은 기존 경로 그대로다.
- **`null` 센티널**: `netId 0`은 유효한 오브젝트 id가 아니다(동적 스폰은 0부터, 씬 오브젝트는 FNV 해시). 인코더는 Unity null(미할당·파괴)을 0으로 쓰고, 디코더는 0을 읽으면 해석을 시도하지 않고 곧바로 `null`을 쓴다 — 카운터도 올리지 않는다.
- **타입**: 수신 측에 등록된 인스턴스가 선언 타입의 인스턴스가 아니면 `null` + 카운터(정상 동작). 필드 선언 타입을 실제 스폰되는 컴포넌트에 맞춰라. 기반 타입(`NetworkBehaviour`)으로 선언하면 슬롯의 어떤 컴포넌트든 해석된다.
- **순서**: 참조는 대상이 그 피어에 등록된 **뒤에만** 유효하다. 스폰 브로드캐스트보다 먼저 도착하는 참조는 `null`이 된다(재시도·재전송 없음 — 게임이 순서를 지키거나 `Resolve`로 늦게 조회한다).

## 테스트

`Sandbox/Assets/Tests/EditMode/ObjectReferenceSerializationTests.cs` (7건)

| 테스트 | 고정하는 것 |
|---|---|
| `참조_RPC_인자는_NetId와_SubId_9바이트로_직렬화되고_수신에서_해석된다` | 와이어 계약(8+1+9+8=26B 수동 조립 대조) · **되돌림 프로브** |
| `참조_RPC는_수신측_표에서_컴포넌트로_해석되고_미등록_참조는_null_이다` | 디스패치 경로 해석 · 기반 타입 인자 · `null`은 카운터 0 |
| `리플리케이션_참조_필드는_델타로_동기화되고_수신에서_해석된다` | 파생 타입 필드 델타(4+9B) · 수신 인스턴스 동일성 |
| `자기_참조_필드는_재귀_없이_자기_인스턴스로_해석된다` | 자기 참조 |
| `순환_참조는_양방향_모두_해석된다` | A→B · B→A |
| `미등록과_디스폰_후_참조는_null_로_해석되고_미해석_카운터가_증가한다` | 스폰 전 · 디스폰 후 · 카운터 증가/비증가 |
| `참조를_쓰지_않는_기존_RPC_와이어는_불변이다` | 기존 메시지 바이트 불변 회귀 |

픽스처: `Sandbox/Assets/Tests/Fixtures/ObjectReferenceFixtures.cs` (`RefHolder`, `RefTarget`, `RpcPair(NetworkBehaviour, RefTarget)`).

**되돌림 프로브**: 생성기의 참조 분기(`ArgKind.NetworkBehaviour`·`EmitArgWrite/Read` 케이스·`Parser`의 `IsNetworkBehaviourRef` 게이트)를 제거하면 픽스처가 UNINET002로 컴파일되지 않아 테스트 어셈블리 자체가 빌드되지 않는다 — 어떤 테스트도 조용히 통과하지 않는다. 와이어 계약 테스트는 바이트를 수동 조립하므로 인코딩 순서가 바뀌어도 실패한다.

**검증 결과(2026-11-30)**: EditMode **476케이스 / 475통과 / 0실패 / 1건너뜀**, `error CS` 0 · `Unable to resolve reference` 0 (`.crew/logs/f06-editmode.xml`), 2프로세스 PASS 8 / FAIL 0 (`Builds/2proc-client.log`).

## 알려진 제약

- 컬렉션 요소 참조 미지원(`List<NetworkBehaviour>` 등) — `[Message]`로 감싼다.
- 참조는 등록 순서에 의존한다. 상호 참조(순환)는 **양쪽이 모두 등록된 뒤에** 적용되는 델타에서만 완전히 해석된다.
- 해석 실패는 조용하다(카운터만). 정상 게임 흐름에서 대량으로 올라가면 스폰 순서나 필드 선언 타입을 먼저 의심하라.
- 참조는 로컬 인스턴스를 가리키므로 씬 전환으로 파괴되면 다음 적용 전까지 `null`이 아니라 **파괴된 참조**로 남는다(`UnityEngine.Object == null`이 참이므로 게임 코드의 null 검사는 정상 동작).
- **수신 참조는 권한을 검증하지 않는다** — `Read`/`Resolve`는 와이어의 `netId`/`SubId`를 그대로 표에서 찾는다. 악의적 클라가 남의 `netId`를 보내면 수신 측에 존재하는 오브젝트가 해석되므로, 소유권·가시성·거리 검사는 **핸들러(서버 RPC 구현)의 책임**이다.
- **`UnresolvedCount`는 프로세스 전역 누적**이다 — 세션·씬 경계에서 자동 초기화되지 않는다(테스트만 `ResetDiagnostics()`를 부른다). 세션별 지표가 필요하면 시작 시점 값을 빼서 쓴다.

## 변경 이력

- 2026-11-30 — 최초 구현. 생성기 0.3.3, `UniNetReference`, 테스트 7건.
