# MonoBehaviour RPC & 변수 Replicate

- **상태**: 구현됨 (P1 전체 + P2 전체 + 다중 컴포넌트 + spawnable 프리팹 스폰 — [[0008-구현-아키텍처]]·[[0009-동적-스폰-조건부-리플리케이션]]·[[0010-2층-식별자-다중-컴포넌트]]·[[0024-Fusion식-spawnable-프리팹-스폰-시스템]] 참조)
- **최초 작성**: 2026-09-14
- **마지막 갱신**: 2026-10-28 (AUDIT-F06/F07/F08/F17)

## 개요

`NetworkBehaviour` 파생 타입에 `[ServerRpc]`·`[ClientRpc(Delivery)]`·`[MulticastRpc]` 속성으로 partial 선언하고 본문을 `{Name}_Implementation`에, 검증 훅이 필요하면 `[ServerRpc(Validate = true)]`로 옵트인하고 `{Name}_Validate`에 쓰면 — UniNet 소스 제너레이터가 DRPC 허브 배선과 직렬화를 생성해 서버-클라 간 오브젝트 단위 RPC가 동작한다 (ADR-0018 — 자동 감지 없음). `[Replicated(Notify = nameof(...))]` 필드는 서버에서 변경 시 델타가 클라에 동기화되고 RepNotify(이전값) 콜백이 호출된다. 동적 오브젝트는 spawnable 마킹 프리팹을 `UniNetManager.NetworkInstantiate`/`NetworkDestroy`로 생애주기를 동기화하고 (ADR-0024), `[Replicated(ReplicateCondition.OwnerOnly)]` 등 조건으로 수신자를 제한할 수 있다.

## 요구사항 / 목표

- 사용은 간단하게: 속성 + partial 선언만 (사용법: `Sandbox/Assets/Scripts/Player.cs`)
- 서버 권위: ServerRpc/리플리케이션 주도권은 서버. MulticastRpc 클라 호출은 로컬 전용·비전파
- 기본형·string·[Message] 타입 매개변수·필드 지원(다형성 공식 계약), 잘못된 선언은 컴파일 타임 진단(UNINET0xx)

## 설계

- `CodeGenerator/` (UniNet.CodeGenerator) — Roslyn 4.3 소스 제너레이터. 허브·partial 구현·델타 핸들·진단 방출. **DRPC/MP 제너레이터와 체이닝하지 않고 각 런타임 공개 API로 직접 배선**
- `Package/Runtime/UniNet.Core/Hosting/` — NetworkServer·NetworkClient·UniNetEnvironment(메인 펌프)·UniNetDispatch(전역 디스패치)·UniNetReplicationHandler·UniNetEndpointOptions·Fnv1a
- `Package/Runtime/UniNet.Unity/` — NetworkBehaviour(netId·IsOwner)·UniNetManager(Host/Server/ClientAsync)·UniNetDriver
- netId: 씬 오브젝트는 **에디트 타임 각인 직렬화 아이디**(GlobalObjectId FNV-1a 64 해시 — 이름·순서·계층 변경·빌드 버전 차이에도 불변, ADR-0023). 미각인 오브젝트는 기존 씬 경로 FNV-1a 64 해시 폴백. 동적 스폰은 서버 증번. 소유권: 라운드로빈+KEEP(라이브러리 내부)
- 씬 오브젝트 등록: 접속 개시(ServerAsync·ClientAsync)와 **매 씬 로드**(드라이버 `sceneLoaded` 재등록 훅 — 멱등, 이미 등록 오브젝트 스킵) — 로비 접속 후 게임플레이 씬을 늦게 로드하는 흐름에서도 씬 NetworkBehaviour 가 양단에 등록된다 (ADR-0025). 소비 계약: 클라의 씬 로드 완료 전에 그 씬 오브젝트로 RPC 를 보내면 전달이 안 된다 — 씬레디 게이트 이후에 이벤트를 발화할 것. `SceneManager.CreateScene`(런타임 빈 씬 생성)은 `sceneLoaded` 를 발화하지 않으니 런타임 생성 씬은 동적 스폰으로
- 관련 ADR: [[0004-계약-자동-생성]]·[[0007-사용법-우선-api-확정]](변경 이력 — partial 재구조화)·[[0008-구현-아키텍처]]·[[0023-씬-netId-직렬화-안정-아이디]]·[[0025-접속-후-씬-로드-재등록]]

## 동작 상세

- **RPC 호출 분기** — 서버/호스트: 검증→`_Implementation` 즉시(메인 큐). 전용 클라: 페이로드=`[netId][인자...]` 직렬화→DRPC 전송. 오프라인: 로컬 실행
- **MulticastRpc** — 호출측에서 `_Implementation` 로컬 실행 + (서버면) 전 클라 전파. 호스트 동일 인스턴스 이중 실행 방지(`IsServer` 가드)
- **ClientRpc** — 서버 호출만 전파(클라 호출 무시). UE ClientRpc와 동일
- **대상 지정 ClientRpc (ADR-0051)** — 모든 `[ClientRpc]`에 생성기가 동반 2메서드를 emit한다(0.15.0, 생성기 0.2.14): `{Name}To(long connId, args)`(특정 연결 1회 송신 — FishNet TargetRpc 패리티)·`{Name}ToOwner(args)`(오브젝트 소유자 1회 송신 — UE owner ClientRpc 패리티). 기존 `{Name}(args)` 브로드캐스트는 완전 불변. methodId·payload·delivery는 브로드캐스트와 동일(와이어 무변경) — 수신자 필터링은 서버 송신 루프에서만 일어난다. `To`는 미발견 connId 무예외 무송신, `ToOwner`는 owner==0이면 경고 1줄+미송신. 클라에서 호출하면 기존과 동일하게 무시된다(서버 권위) — RPC-001
- **enum 매개변수·Replicated 필드 (GEN-003)** — enum이 지원되는 모든 위치(기본형)에서 허용된다: 생성기가 선언된 underlying 정수형(byte~ulong)으로 리졸브해 동일 codec에 명시 캐스트로 emit — 와이어 바이트가 underlying primitive와 동일하다(와이어 호환). 미정의 값은 검증 없이 통과(UE/Photon 패리티) — 서버 권위 범위 검증은 `[ServerRpc(Validate = true)]` 훅에서. Nullable enum 미지원. **주의: NetworkBehaviour 테스트 픽스처는 테스트 어셈블리에 선언하지 말 것** — 생성기가 그 어셈블리 전용 `__UniNetRegistration`을 emit해 CS0436-모호한 등록 호출이 소스 어셈블리로 바인딩되어 다른 어셈블리(Tests/Fixtures) 타입의 등록이 실행되지 않는다(픽스처는 Tests/Fixtures 어셈블리에 — GEN-003 검증에서 25개 테스트 일제 실패로 실증)
- **수신 파싱 방어 (RPC-002)** — 생성 OwnerUpdate·단일 Replicate 수신기가 잘린·위조 페이로드를 핸들러 경계에서 소멸시킨다(예외가 DRPC 디스패치로 새지 않음, 큐 등록 없음) — 정상 후속 메시지는 메시지 단위 격리로 적용된다. 폐기는 `NetworkClient.FaultedPayloadCount`(public 카운터 — 로그 설정과 무관)+`LogFault`로 관측된다
- **리플리케이션** — 서버 틱마다 스냅샷 폴링 비교→변경 필드만 `[mask][값...]` 델타→전 클라. 클라 적용 시 `__uninetSeen`(이전값) 기반으로 Notify(이전값) 호출
- **보안·속도 설정** — `UniNetEndpointOptions`(연결 키·타임아웃·연결 상한·CRC32c·DTLS 인증서/핀닝)가 DRPC 옵션으로 매핑. 게임 코드는 DRPC·MP 타입 노출 없음
- **스레딩** — DRPC 수신은 네트워크 스레드→메인 큐 적재→UniNetDriver.Update에서 실행 (Unity 스레드 안전)

## 메시지 타입 파라미터 (MP [Message] 지원)

RPC 매개변수와 [Replicated] 필드에 MessageProtocol 메시지 타입을 쓸 수 있다 — object 직렬화 경로(MessageId 헤더 디스패치)로 **다형성을 공식 지원**한다:

```csharp
[Message] public partial class DamageMsg { public int Amount { get; set; } }
[Message] public partial class CriticalHitMsg : DamageMsg { public float Multiplier { get; set; } = 2f; }

[ServerRpc]
private partial void RpcApplyDamage(DamageMsg damage);   // 부모 타입 선언

RpcApplyDamage(new CriticalHitMsg { Amount = 20 });       // 자식 인스턴스 전달

private void RpcApplyDamage_Implementation(DamageMsg damage)
{
    if (damage is CriticalHitMsg crit)   // ✅ 수신측에서 자식 캐스팅·자식 필드 온전
        ...
}
```

- 직렬화: 송신 `MessageSerializer.SerializeToWriter`(MessageId 헤더 포함) / 수신 `DeserializeFromReader`(헤더로 구체 타입 복원 후 선언 타입으로 캐스팅)
- 전달하는 **모든 구체 타입에 [Message] 마킹 필요** (MessageKind.NonId는 object 디스패치 불가 → 미지원)
- [Replicated] 메시지 필드의 dirty 비교는 `object.Equals`(참조 비교) — 값 동일성이 필요하면 Equals 오버라이드. RepNotify는 이전 인스턴스 참조를 받는다
- 검증: EditMode(MessageSupportTests — 다형성 보존·메시지 필드 델타) + PlayMode 호스트 왕복(네트워크 경로 전체)

## ServerRpc 소유자 강제 (RequireOwnership)

기본으로 **오브젝트 소유자의 발신만 실행**된다 — 서버 디스패치가 발신 연결(`senderConnId`)과 소유자(`NetworkServer.GetOwner`)를 대조하고, 비소유 발신은 구현을 실행하지 않고 경고 1줄을 남긴다 (ADR-0016). 악의적 클라가 타 오브젝트의 netId로 페이로드를 조립해도 ServerRpc를 실행시킬 수 없다:

```csharp
[ServerRpc]                                   // 기본 = RequireOwnership: true — 소유자 전용
private partial void RpcSubmitAim(float yaw);

[ServerRpc(RequireOwnership = false)]         // 옵트아웃 — 전 클라 보고 허용 (서버가 권위 검증)
internal partial void RpcHeal(int amount);
```

- **로컬 권위 경로는 대조에서 제외**된다 — `senderConnId == 0`(서버·호스트 직접 호출·오프라인 실행)은 발신자 대조 없이 실행. 네트워크로 도달한 발신만 검사한다
- **레이트리밋 (ADR-0032)** — `NetworkServer.ServerRpcRateLimitPerSecond`로 커넥션별 호출/초 상한(**기본 256, 0=명시적 무제한** — secure-by-default, 2026-11-10). 같은 계열로 `MaxServerRpcPayloadBytes`(기본 65536, 0/음수=무제한)가 파싱 전에 페이로드를 검사하고, 과대분은 `OversizedServerRpcDrops`·파손분은 `MalformedServerRpcDrops`로 집계되고, 파손은 (발신자,원인) 최초 1회 + 전역 5초 1회로 억제된 경고만 남는다(패킷당 로그 없음). 생성 디스패치가 고정 1초 창 게이트 — 정당 소유자의 플러드(매크로)도 드롭·집계(`RateLimitedServerRpcDrops`)한다. 상한은 정상 플레이 피크의 여유 배수로 설정
- 거부는 조용히 막히지 않는다 — `"[UniNet] ServerRpc 거부 — 비소유 발신: <타입>.<메서드> netId=… sender=… owner=…"` 경고 로그로 식별된다 — 로그는 유량 제한된다(발신자별 최초 1회 + 전역 5초당 최대 1회, `NetworkServer.ReportServerRpcRejection` — 비소유 churn 시 로그 플러딩 방어)
- 호스트는 서버 권위 경로로 실행되므로 영향 없음. ClientRpc/MulticastRpc(서버→클라 방향)는 대상 아님
- **마이그레이션** — 기본값이 보안 우선으로 바뀌었다. 기존에 비소유 클라가 호출하던 크로스-클라 ServerRpc는 업그레이드 후 거부되므로 명시적 `RequireOwnership = false`가 필요하다

## 발신자 컨텍스트 주입 (RpcSender, 0.24.0 — ADR-0056)

`RequireOwnership = false` RPC(채팅·월드 상호작용·상점 등 전 클라 보고형)에서 서버이 **누가 호출했는지** 알아야 검증할 수 있다. `_Implementation`/`_Validate` 시그니처 끝에 `RpcSender`(값 타입, `UniNet.Core.Hosting`)를 선언하면 생성 디스패치가 전송 계층이 부여한 실제 발신자를 주입한다 — **RPC 선언부·호출부·와이어 프레임은 불변** (발신자는 직렬화되지 않는다):

```csharp
[ServerRpc(RequireOwnership = false, Validate = true)]
internal partial void RpcChat(string message);          // 호출부 시그니처 무변화

private Task<bool> RpcChat_Validate(string message, RpcSender sender)   // 발신자 필요하면 여기에
    => Task.FromResult(차단목록_검사(sender.ConnId));

private void RpcChat_Implementation(string message, RpcSender sender)   // 마지막 인자로 주입
    => Broadcast($"{sender.ConnId}: {message}");
```

- **위조 불가** — `sender.ConnId`는 전송 계층이 부여한다. 인자로 connId를 받는 기존 패턴(클라가 위조 가능)은 교체할 것
- **멤버** — `ConnId`(원격 발신 연결) · `IsLocal`(connId 0 — 서버/호스트 직접 호출) · `IsValid`(원격 여부) · `PlayerNetId`(`SetPlayerObject`로 선언된 발신자 플레이어 오브젝트, 0=없음 — 메인 스레드에서만)
- **ServerRpc 전용** — Client/Multicast 구현에 `RpcSender`가 있으면 컴파일 에러(UNINET018). RPC 선언부에 두어도 에러(UNINET017 — 구현/검증 마지막에 선언할 것)
- **소유권 강제와 직교** — `RequireOwnership = true`(기본)에도 주입 가능하다
- **선택적** — 발신자 없는 기존 시그니처의 생성 코드·동작은 불변

## ServerRpc 검증 훅 (Validate)

검증 훅은 **옵트인**이다 — `[ServerRpc(Validate = true)]`로 선언한 RPC에만 서버 디스패치가 소유자 강제(ADR-0016) 통과 직후 `<RPC>_Validate`를 `await`하고, `false`면 `_Implementation`을 실행하지 않는다 (ADR-0018). 훅은 RPC와 같은 매개변수 + `Task<bool>` 반환:

```csharp
[ServerRpc(Validate = true)]                 // 옵트인 — 서버 디스패치 전에 RpcFire_Validate 실행
private partial void RpcFire(float dirX, float dirY, double hitTime);

private Task<bool> RpcFire_Validate(float dirX, float dirY, double hitTime)
    => Task.FromResult(쿨다운_통과() && 탄약_있음());   // false면 구현 미실행

private void RpcFire_Implementation(float dirX, float dirY, double hitTime) { ... }
```

- **자동 감지 없음** — 플래그 없이 `_Validate` 메서드만 두면 실행되지 않는다 (경고 UNINET012로 노출)
- **진단** — `Validate = true`인데 `_Validate` 누락 → 컴파일 에러(UNINET011) · 시그니처 불일치 → 컴파일 에러(UNINET005) · ServerRpc에 플래그 없이 `_Validate` 존재 → 경고(UNINET012)
- **ClientRpc/MulticastRpc 대상 아님** — 검증 훅은 서버 권위 경로에만 의미가 있다. 두 속성에는 `Validate`가 없고, 붙은 `_Validate`는 일반 메서드 취급 (진단 없음)
- 예제: `Sandbox/Assets/Scripts/Arena/ArenaPlayer.cs`(RpcSubmitAim·RpcFire) · `Package/Runtime/UniNet.Unity/NetworkTransform.cs`(RpcSubmitMove)

## 동적 스폰/파괴 (명시적 API)

서버에서 `NetworkInstantiate` 한 줄 — **spawnable 마킹 프리팹**(NetworkSpawnable 마커를 프리팹 루트에 부착하면 에디터 저장 시 프리팹 GUID 해시 ID가 각인된다 — ADR-0024)을 복제해 등록하고 전 클라에 스폰(netId·프리팹 ID·변환·전체 상태)이 전파된다. 미마킹 프리팹·런타임 생성 오브젝트는 서버 경고 후 null이다.

```csharp
var projectile = UniNetManager.NetworkInstantiate(_projectilePrefab, pos, rot);
projectile.GetComponent<Projectile>().Launch(speed);   // 비직렬화 초기화는 스폰 후 로컬에서
// ... 수명 만료 시
UniNetManager.NetworkDestroy(gameObject);         // 전 클라 파괴 전파 + 로컬 파괴
```

- **무한정자 호출** — 파일 상단에 `using static UniNet.Unity.Net;`를 두면 `NetworkInstantiate(...)`·`NetworkDestroy(...)`를 일반 Instantiate/Destroy처럼 한정자 없이 쓸 수 있다 (`Net` 정적 클래스 — UniNetManager 전달 전용. 사용례: ArenaBootstrap)
- **복제는 직렬화 복사** — `Object.Instantiate`는 public·[SerializeField] 필드만 복사한다. private [Replicated] 초기화(InitialOnly 기준선 등)는 **configure 콜백**으로 세팅한다 — 콜백은 복제 직후·전파 직전에 클론으로 실행된다 (ADR-0017): `NetworkInstantiate(original, clone => clone.GetComponent<Player>().InitServerState("Alpha", 123))`. `MoveSimulation` 주입(`Simulation`)·서버 동작 플래그(NetworkCullDistance 등 비전파 상태)는 스폰 후 클론에 주입해도 무관하다 (기준선에 실리지 않음)

- **각인·베이크 저장 범위(F07)** — import 중 메모리 테이블은 동기 갱신하되, 디스크 저장은 한 개의 지연 콜백으로 병합해 이 연산이 변경한 프리팹·테이블에만 `AssetDatabase.SaveAssetIfDirty`를 적용한다. 전역 `SaveAssets`를 호출하지 않아 무관한 dirty 자산은 미저장 상태를 유지한다. 대상 자산 자체는 전체 저장되며 삭제/파괴된 대상에는 전역 폴백하지 않는다.
- **자동 소유자(F17)** — 명시적 `ownerConnId`가 없으면 연결 목록에서 `CanReceiveGameData`(`!Disconnected && VersionApproved && !AwaitingSceneReady`)인 참가자만 라운드로빈으로 선택한다. 적격자가 없으면 owner=0으로 두고 이후 정상 재배정에서 입양한다. 씬 전환 이력이 없는 승인 참가자는 정상 후보다. 신뢰된 서버가 명시한 owner는 기존대로 존중한다.
- **클라 생성 = 동일 프리팹 인스턴스화** (ADR-0024): 스폰 메시지의 프리팹 ID를 베이크 테이블(`Assets/Resources/UniNet/UniNetPrefabTable.asset` — 포스트프로세서가 마킹 프리팹에서 자동 생성)로 해석해 클라가 자기 프리팹 사본을 Instantiate한다. **양단 프리팹 에셋 존재 필수**(Fusion과 동일 전제). 클라 프리팹의 컴포넌트 구성이 서버와 다르면 자동 복원 대신 **거부**(슬롯 불일치 에러). 한 타입에 프리팹 N개 허용(구 typeKey 1:1 카탈로그·RegisterPrefab·자동 복원 폐기)
- **변환(위치·회전)은 스폰 시 1회 전파** — 이후 이동은 [Replicated] 필드(예: 좌표 float)로 게임 코드가 동기화. NetworkTransform의 `SyncRotation`/`SyncScale`(기본 off)을 켜면 회전 쿼터니언(Slerp 보간+각변위 스냅)과 localScale(즉시)이 지속 동기화되고 `SetNetworkRotation`으로 서버 권위 텔레포트도 가능 — TRS-001(0.21.0)
- **후발 접속 캐치업** — 연결 확정 시 기존 동적 오브젝트(스폰+전체 상태)·씬 오브젝트(전체 상태) 일괄 합류. **객체별 소유권 기준선이 상태/스폰보다 먼저** 도착한다(기존 OwnerUpdate 와이어 재사용, 소유자 0도 명시적 기준선 — OWN-001): 후발 클라의 `IsOwner`·소유자 캐시가 캐치업 시점부터 정확하다. 초기 동적 스폰 브로드캐스트도 동일 순서(소유권 → 스폰 상태)로 전송한다
- **호스트** — 서버 인스턴스를 클라 등록으로 재사용(이중 생성 없음). 일반 `Destroy`로 사라진 등록 오브젝트도 드라이버가 감지해 파괴 전파(고스트 방지)
- **파괴 시 클라 소유자 캐시 정리** (OWN-003): 파괴 전파 수신 클라는 `Unregister`에서 오브젝트 등록과 **owner 캐시를 동시에** 정리한다 — 파괴된 netId의 `NetworkClient.GetOwner`는 0(미배정)을 반환하고 `IsOwner`가 잔존값으로 true를 유지하지 않는다(스테일 소유자 참조·세션 내 캐시 누적 방지). `OwnershipChanged`는 파괴 시 발화하지 않는다 — 이벤트는 살아있는 객체의 재배정 통보 전용이며, 파괴 후 늦게 도착하는 OwnerUpdate는 first baseline으로 조용히 적용된다

## 조건부 리플리케이션 (ReplicateCondition)

`[Replicated]` 생성자에 flags enum 인자로 수신 조건을 지정한다 (비트 조합 가능):

```csharp
[Replicated] private float _x;                                        // 전 클라 항상
[Replicated(ReplicateCondition.OwnerOnly, Notify = nameof(OnDamage))] private int _damage;  // 소유 클라만
[Replicated(ReplicateCondition.SkipOwner)] private int _teamId;        // 소유자 제외 전체
[Replicated(ReplicateCondition.InitialOnly)] private int _seed;        // 스폰 시 1회만
```

- **OwnerOnly/SkipOwner** — 서버 틱이 소유자용/비소유자용 페이로드를 분리해 전송. 캐치업 전체 상태에도 동일 적용
- **InitialOnly** — 스폰/캐치업 전체 상태에만 포함, 이후 값 변경은 전파 안 됨(스폰 시점 값 고정이 아닌 전송 제외)
- **OwnerOnly|SkipOwner 동시 지정** — 모순이라 컴파일 타임 진단(UNINET010)
- **스냅샷 계약** — 서버 스냅샷은 수신 그룹별로 분리하지 않는다: 소유자가 없는 상태에서 변경된 OwnerOnly 필드는 새 소유자에게 중간값이 유실될 수 있다 (ADR-0009)
- **호스트 RepNotify** — 호스트(서버=클라 동일 인스턴스)는 권위 원본이라 값 재기록 없이 Notify만 호출된다
- **소유권 이전 시 baseline 재전송(OWN-002/ADR-0048)** — `SetOwner`·`ResumeSession` 재부착·고아 입양으로 소유권이 바뀌면 새 owner(Owner 뷰)와 직전 owner(Others 뷰)에게 조건 필드(OwnerOnly/SkipOwner/InitialOnly 포함)의 현재값 baseline이 재전달되고 RepNotify가 발화한다(prev = 수신자 직전 뷰). 예산 연기 델타는 baseline이 대체(스테일 오버라이드 없음), 관련성 게이트 준수, 즉시 캐치업이 따르는 연결은 중복 baseline 억제(캐치업이 전체상태 전송)

## RPC 인자 이름 (0.2.19 생성기)

`netId`·`r`·`w`·`server`·`__n`·`__i` 및 `@event`처럼 유효한 C# 인자 이름은 생성 코드의 프로토콜 인자·local과 충돌하지 않는다. private 인코더/수신/디스패치는 결정적 서수 별칭을 사용하고, 원본 partial 구현과 공개 `To`/`ToOwner`의 페이로드 인자 이름은 유지한다(named argument 호환). `To`의 대상 연결 인자 기본 이름은 `connId`지만, 같은 이름의 페이로드 인자가 있으면 충돌이 없어질 때까지 `__` 접두를 붙인다. 대상 연결은 위치 인자로 전달하면 이름 충돌을 피할 수 있다. methodId·와이어·타입 코덱은 불변이다. 실제 생성기 컴파일·서버/클라이언트/멀티캐스트 디스패치·named argument 회귀는 `Tests/UniNet.CodeGenerator.Tests`에서 검증한다.

## 다중 NetworkBehaviour (2층 식별자)

한 게임오브젝트에 여러 NetworkBehaviour가 있으면 각자 `SubId`(슬롯 = GetComponents 순서)를 받아 **독립적으로 RPC·리플리케이션**된다 (ADR-0010 — UE Actor/Component 상당). 소유권·파괴는 오브젝트 단위:

```csharp
// 한 오브젝트에 이동·체력 서브오브젝트 — 각자 [Replicated]·[ServerRpc] 선언 가능
public sealed partial class MovementBrain : NetworkBehaviour { [Replicated] public int Speed; ... }
public sealed partial class HealthTank : NetworkBehaviour { [Replicated(ReplicateCondition.OwnerOnly)] public int Armor; ... }

// 스폰 — spawnable 프리팹을 복제·등록한다 (프리팹의 public 필드 값이 기준선에 실린다 — NetworkSpawnable 마킹 필수, ADR-0024)
// 프리팹의 컴포넌트 순서가 SubId 슬롯을 정의한다
var go = UniNetManager.NetworkInstantiate(_robotPrefab);   // 서브 구성은 스폰 메시지의 typeKeys로 슬롯 대조 — 불일치는 거부된다 (ADR-0024)
```

- **슬롯 불변식**: 슬롯 순서는 GetComponents 순서 — 런타임 AddComponent/Destroy로 NetworkBehaviour를 증감하면 안 된다 (양단 같은 프리팩/씬이 전제). 클라는 스폰 메시지의 서브 구성과 생성 오브젝트를 슬롯·타입별 대조해 불일치 시 거부(진단)
- **같은 타입 중복 허용** — 슬롯이 구분한다
- 예제: `Scripts/GadgetCarrier.cs`(Weapon과 같은 오브젝트)

## 알려진 한계 (신뢰 경계 포함)

- **ServerRpc 발신자 미검증** — 해소됨 (ADR-0016, 2026-09-21): 서버 디스패치가 발신자-소유자를 대조해 비소유 발신을 거부한다 (위 "ServerRpc 소유자 강제" 섹션). 네트워크로 도달한 발신만 검사하고, 정상 크로스-클라 RPC는 `RequireOwnership = false`로 옵트아웃한다. `_Validate`는 계속 인자 검증용 — 발신자 검증은 강제 계층이 담당한다
- **접속 직후 첫 전송 레이스** — 접속 완료 직후(Welcome/소유권 수신 전) 즉발 one-way RPC가 유실될 수 있음 (ADR-0008 알려진 한계 — 상류 조사 후보). 연결 확정 후 전송하는 자연 패턴은 무영향.
- **연결 종료 수명주기** — 해소됨: 아래 "수명주기 종료 (Stop API)" 섹션 참조 (2026-09-17 — 명시적 Stop API 구현)
- **소유권은 라운드로빈 최소 정책**, dirty 검출은 틱마다 폴링 비교 (ADR-0008 — 위빙 배제의 대가). **명시적 이전**: `NetworkServer.SetOwner(netId, connId)`로 살아있는 오브젝트의 소유자를 서버가 넘긴다(전 연결에 OwnerUpdate 전파·connId 0 = 방치 후 재배정 입양 — [[0030-명시적-소유권-이전-API]]). 아이템 줍기·탈것 등 상용 패턴용.
- **RPC 매개변수·리플리케이션 필드의 기본형 한계 해소** — MessageProtocol `[Message]` 타입(class·struct, MessageKind.NonId 제외)을 지원한다 (위 "메시지 타입 파라미터" 섹션 참조). 1차원 컬렉션(`T[]`/`List<T>`, 지원 요소 타입)도 직접 RPC 파라미터로 지원한다 — null 플래그 + `UInt16` 개수 + 요소 순차 코덱, 상한 65,535(초과 시 직렬화 전 `ArgumentException`). 중첩 컬렉션은 미지원(UNINET002/UNINET015) — 내부 컬렉션을 메시지 필드로 감싸 전달. 수신측은 배열 개수가 남은 페이로드 바이트보다 크면 선할당 전에 거부한다(지원 요소마다 와이어 ≥1바이트, 생성기 0.2.19). 잘린 입력을 빈/짧은 배열로 바꿔 받아들이지 않는다. 32필드 상한(UNINET008) 유지.
- **동적 스폰 제약** — 스폰은 `NetworkSpawnable` 마킹 프리팹만(ADR-0024 — 미마킹·런타임 생성 거부, 구성 불일치 거부), 스폰 후 이동은 [Replicated] 필드로 동기화(변환은 스폰 시 1회), parenting(계층 구조) 미지원, OwnerOnly 필드의 소유자 부재 시 변경 유실 (ADR-0009)
- **슬롯 불변식** — 런타임 AddComponent/Destroy로 NetworkBehaviour를 증감하면 안 된다(ADR-0010). 씬 오브젝트의 증감은 감지 창구가 없어 계약으로만 방어, 동적 스폰은 구성 대조로 거부. 오브젝트당 NetworkBehaviour 상한 **255개**(SubId byte — 초과 시 등록·스폰 거부)
- **같은 프로세스 재시작** — 해소됨: Stop으로 정리 후 동일 포트 재리슨 검증 (`LifecycleStopTests.호스트_정지후_재시작_성공`)

## 수명주기 종료 (Stop API)

서버/클라/호스트는 시작만큼 명시적으로 정지해야 한다 — 정지하지 않으면 리스너 스레드·소켓이 살아 있어
동일 포트 재리슨이 "RUDP 리스너 바인딩 실패"로 거부된다. `UniNetManager`는 핸들(“RpcListenHandle”)을
저장만 하던 이력이 있어, 2026-09-17에 명시적 종료 API를 추가했다:

```csharp
await UniNetManager.ServerStopAsync();   // 리스너 정지(DisposeAsync) + 환경 상태 정리
UniNetManager.ServerStop();              // 동기 버전 — 애플리케이션 종료 직전 경로용
UniNetManager.ClientStop();              // 허브 Disconnect/Dispose + 환경 상태 정리 (동기)
await UniNetManager.HostStopAsync();     // ClientStop + ServerStopAsync
UniNetManager.HostStop();                // 동기 조합 — 종료 직전 경로용
```

- 멱등 — 리슨 중이 아니면 아무것도 하지 않는다
- 환경 정리 — `UniNetEnvironment`의 Server/Client/ClientSender 참조를 해제해 `IsServer`·`IsClient`가 즉시 false
- **클라 세대 경계(F06)** — `ClientAsync`/`ReconnectAsync`는 새 클라 레지스트리 교체 전에 이전 세대 동적 미러를 정리한다. `ClientStop`도 클라 미러만 제거하며, 살아있는 호스트 서버 엔트리의 컴포넌트/GameObject와 실제로 같은 권위 원본은 보존한다(netId만 같다는 이유로 보존하지 않음). 서버 정지는 서버 동적 객체를 제거한다. PlayMode의 `Destroy`는 프레임 말까지 지연되며, 지연 파괴는 새 세대 레지스트리를 netId로 해제하지 않는다.
- **동적 스윕의 다중 컴포넌트 안전성(ARCH-008)** — 스윕은 `NetworkBehaviour` 스냅샷을 순회하며 GameObject를 파괴하므로, 한 오브젝트의 두 컴포넌트가 두 슬롯을 차지하면 먼저 처리된 슬롯의 파괴가 뒤 슬롯을 파괴된 컴포넌트로 만든다. 두 스윕(서버 정지·클라 미러 정리)은 파괴된 컴포넌트를 만나면 `continue` 로 건너뛰고 루프를 계속한다 — 예외가 `ServerStop`/`ServerStopAsync` 밖으로 새어 남은 동적 오브젝트가 사라지지 않는 일이 없다.
- **정지 스윕 게이트(ARCH-010)** — 서버 동적 스윕은 "이 호출이 실제로 서버를 정지했는가"(`UniNetEnvironment.Server` 또는 리슨 핸들이 있었는가)로 게이트된다. `ServerStopAsync`와 `ServerStop`이 같은 조건을 쓰므로, 클라 전용 프로세스의 동기 정지는 클라 동적 미러를 건드리지 않고 환경 정리만 한다.
- **드라이버 수명(F08)** — `Ensure`의 `sceneLoaded` 구독은 실제 드라이버 `OnDestroy`에서 해제된다. 반복 Ensure는 멱등, 파괴/재생성은 구독을 누적하지 않는다.
- 게임은 `OnApplicationQuit`(또는 컴포넌트 비활성)에서 동기 버전을 호출한다 — 예: Sandbox `ArenaBootstrap`
- 정지 경로에서는 이미 닫힌 세션으로의 잔여 송신이 InvalidOperationException(“세션이 끊겨…”)로 실패할 수 있다 —
  생성 코드(FireAndForget)는 이 경우를 예외 대신 경고 로그로 처리한다 (UniNet.CodeGenerator 0.1.1)

## 테스트 / 검증

- **2026-10-28 감사 집중 회귀** — `ClientSessionPurgeTests` 3건(실제 public 접속/재접속 세대 경계·호스트 원본·재사용 ID), `TargetedPersistenceTests` 1건(실제 stamp/bake·패키지 저장 콜백·별도 dirty 센티널 디스크 불변), `CoreInvariantRegressionTests` 16건(F17 자동 소유권 포함)을 격리 Unity CLI EditMode로 **20/20** 실행했다(`Sandbox/Logs/audit-c-edit-r3.xml`). 실제 runtime 파괴를 검사하는 `DriverLifetimePlayTests`와 Arena 발사/승인 인구 회귀는 PlayMode **3/3**이다(`audit-c-play-r1.xml`). 이전 EditMode 드라이버 검사는 runtime-only MonoBehaviour의 실제 `OnDestroy`를 실행하지 않아 실패했으며, 이를 수동 호출 통과로 위장하지 않고 PlayMode로 이동했다. 전수 검증·독립 리뷰는 별도 게이트다.

- **2026-10-20 OWN-001 검증** — `OwnerBaselineTests` 8/8(후발·씬/동적 재진입·초기 스폰의 owner-before-state·0 기준선·다중 서브·실제 생성 수신기/Notify), EditMode 전수 146/146·PlayMode 전수 27/27·Arena 실제 RUDP 진단 PASS. Arena는 유예 소유자 KEEP 후 fresh 합류와 스테일 캐시 fault injection 후 재진입 와이어 복원을 확인한 단일 프로세스 마커 진단이며, 최종 3프로세스 검증은 아니다. 원시 증거·배포 상태는 `Document/research/commercial-netcode-evidence.json` 참조.
- 아래 항목은 각 기능 도입 당시 세부 검증 기록이다.

- EditMode 유닛 20종: `Sandbox/Assets/Tests/EditMode/` — FNV 안정성·옵션 매핑·소유권 정책·델타/RepNotify 이전값 + MessageSupportTests(다형성 보존·메시지 필드 델타/이전 참조) + SpawnConditionTests 7종(그룹별 마스크·수신자 적용·InitialOnly·동적 netId·스폰 브로드캐스트·파괴·후발 캐치업)
- PlayMode 호스트 왕복 3종: `Sandbox/Assets/Tests/PlayMode/HostRoundtripTests.cs` — 루프백 RUDP 전 경로 + 동적 스폰/파괴·조건부 + 다중 컴포넌트 (`[UNINET-VERIFY]` 마커 3종)
- PlayMode 수명주기 3종: `Sandbox/Assets/Tests/PlayMode/LifecycleStopTests.cs` — 리슨→Stop→동일 포트 재리슨·클라 정지/재접속·호스트 재시작 (Stop API 회귀 방지)
- 2-프로세스 왕복: `Sandbox/Assets/Tests/Fixtures/TwoProcessRunner.cs` (`--uninet-role=server|client`) — 프로세스 간 RUDP — RPC·리플리케이션 + `[UNINET-2PROC] DYNAMIC-SPAWN-DESTROY PASS`(캐치업·브로드캐스트·조건 3종·파괴) + `[UNINET-2PROC] MULTI-COMPONENT PASS`(다중 서브 스폰·서브별 델타·슬롯·파괴) (로그: `Sandbox-2proc-*.log`)
- 사용법 예제: `Sandbox/Assets/Scripts/Arena/` — ArenaBootstrap(관리 스폰 NetworkInstantiate+configure)·ArenaPlayer(RPC 3종·조건부 리플리케이션 전종·RepNotify)

- 2026-10-28 — AUDIT-F06/F07/F08/F17: 클라 동적 미러의 역할별 세대 정리, 프리팹/테이블 표적 지연 저장, 드라이버 실제 수명 구독 대칭, 승인·비유보 연결만 자동 동적 소유자 선택.
- 2026-10-22 — LIF-001(ADR-0052) — 정지→재시작 후 씬 객체 자동 재등록(등록 세대 스탬프)·ServerStopAsync 스윕·listen 실패 롤백(0.19.0)

- 2026-10-22 — GEN-003 — enum RPC 매개변수·Replicated 필드 지원(0.18.0, 생성기 0.2.16)

- 2026-10-21 — RPC-002 — OwnerUpdate·단일 Replicate 수신 파싱 방어+FaultedPayloadCount(0.16.0, 생성기 0.2.15)

- 2026-10-21 — RPC-001(ADR-0051) — 대상 지정 ClientRpc 동반 메서드 `{Name}To`/`{Name}ToOwner`(0.15.0, 생성기 0.2.14)

- 2026-10-21 — OWN-002/ADR-0048: 소유권 이전 시 조건 필드 baseline 재전송 — 신규 owner(Owner 뷰)·직전 owner(Others 뷰)에 현재값 재전달+RepNotify(prev = 수신자 직전 뷰), InitialOnly 포함, 예산 연기 델타 대체, 관련성 게이트·즉시 캐치업 억제. 와이어/생성기 무변경. 0.11.0. 회귀 9+1종·전수 230/36 2회 연속
- 2026-10-20 — OWN-001: 후발 캐치업·씬/동적 가시성 재진입·초기 동적 스폰에서 객체 소유권(0 포함)을 상태/스폰보다 먼저 전달. 기존 와이어 2와 동기 캐시 재사용, 조건부 필드 reseed·이동 예측 재설정은 별도 문제로 유지. 회귀 8종·전수 146/27·Arena RUDP 진단 검증.
- 2026-09-14 — 최초 작성 (구현 완료와 함께)
- 2026-09-15 — [Message] 타입 매개변수·필드 지원 추가 (다형성 공식 계약 — MessageSupportTests·호스트 왕복 검증)
- 2026-09-16 — P2 완결 — 동적 스폰/파괴(Spawn/NetworkDestroy)·조건부(ReplicateCondition 3종)·후발 접속 캐치업 추가 (ADR-0009)
- 2026-09-16 — 다중 NetworkBehaviour 지원 — 2층 식별자(netId+SubId)·다중 서브 스폰/델타·슬롯 대조 (ADR-0010 — MultiComponentTests·PlayMode·2-프로세스 검증)
- 2026-09-17 — 수명주기 종료 API 추가 — ServerStopAsync/ServerStop/ClientStop/HostStopAsync/HostStop (포트 잔존 바인딩 실패 근본 해소 — LifecycleStopTests 3종·동일 포트 재리슨 검증) + UniNet.CodeGenerator 0.1.1 (정지 경로 잔여 송신 예외를 경고 수준으로)
- 2026-09-22 — 동적 스폰 API 교체 — `Spawn(instance)` 제거, `NetworkInstantiate`(복제 겸함·3종 오버로드·configure 콜백)로 통합 (ADR-0017)
- 2026-09-22 — ServerRpc 검증 훅 옵트인화 — `_Validate` 자동 감지 제거, `[ServerRpc(Validate = true)]`로 연결 (진단 UNINET011 에러·UNINET012 경고 신설 — ADR-0018)
- 2026-10-01 — 씬 netId 안정화 — 에디터 씬 저장 시 GlobalObjectId 해시를 직렬화 각인. 이름·순서·계층 변경·DontDestroyOnLoad·빌드 버전 차이에서도 양단 일치 (ADR-0023 — SceneNetIdTests 4종·전체 회귀)
- 2026-10-06 — 스폰 시스템 전면 교체 — spawnable 프리팹 마킹(NetworkSpawnable·GUID 해시 각인)·프리팹 ID 와이어·클라 동일 프리팹 인스턴스화·RegisterPrefab/기본 팩토리/자동 복원 폐기 (ADR-0024 — SpawnablePrefabTests 4종·호출처 전수 재작성·2-proc PASS)
