# architecture — 시스템 구조

> 초기 설계안. 구현이 진행되면 실제 구조로 갱신한다 (doc-sync).

## 계층 구조

```text
┌─────────────────────────────────────────────┐
│ 게임 코드 (MonoBehaviour, 스크립트)          │
├─────────────────────────────────────────────┤
│ UniNet — Unity 통합 계층                     │
│  · MonoBehaviour RPC (기능 1)                │
│  · 변수 리플리케이션 엔진 (기능 2)            │
│  · 네트워크 오브젝트 ID·역할·가시성 관리      │
├──────────────────────┬──────────────────────┤
│ DRPC                │ MessageProtocol      │
│  계약 기반 RPC 허브   │  이진 직렬화 (소스젠) │
├──────────────────────┴──────────────────────┤
│ Communication — RUDP 전송 + DTLS 1.2         │
└─────────────────────────────────────────────┘
```

## 구성 요소 (구현 — [[0008-구현-아키텍처]])

- **UniNet.CodeGenerator** (`CodeGenerator/`) — Roslyn 4.3 소스 제너레이터. NetworkBehaviour 파생의 RPC·리플리케이션 멤버를 스캔해 DRPC 런타임 수동 구성 API로 허브 배선·타입별 partial 구현·델타 핸들을 방출한다. DRPC/MP 제너레이터와는 체이닝하지 않는다.
- **UniNet.Core.Hosting** (`Package/Runtime/UniNet.Core/Hosting/`) — 순수 C# 런타임(엔진 무의존). 공개 타입 전수(파일 기준, R1-F19):
  - `NetworkServer` — 연결 수명주기·소유권·스폰/파괴·리플리케이션 틱(P3 가시성·우선순위·휴면·주기·채널 예산)·승인/레이트리밋/트래픽 집계. 중첩 `ServerObjectEntry`(오브젝트 엔트리)·`SubObjectEntry`(서브 슬롯)·`ServerConnection`(연결 상태)
  - `NetworkClient` — 클라 등록부·소유권 맵·Welcome 상태(connId·서버 버전·세션 토큰)·RTT·종료 사유·폴트 카운터
  - `UniNetEnvironment` — 메인 스레드 펌프·전역 서버/클라 슬롯·시스템 채널/발신자 슬롯·`LogFault`
  - `UniNetDispatch` — 전역 디스패치 테이블(다중 어셈블리 등록·GEN-001 정책, 중첩 `Entry`)
  - `UniNetWireIds` — 시스템 와이어 id 1~15와 예약 경계(`ReservedMethodIdBoundary`=64)의 **단일 정의** — 생성 코드가 리터럴 대신 참조한다
  - `Fnv1a` — 결정적 FNV-1a 해시(타입 키 `Hash64`·RPC 메서드 id `MethodId` — 후자는 예약 경계 이상으로 보정)
  - `UniNetHubFactory` — 생성 허브 쌍 팩토리 계약(생성 코드가 구현·등록)
  - `UniNetEndpointOptions` — 연결/보안/버전/승인/레이트리밋 옵션 래퍼
  - `IUniNetSystemChannel` — 서버 허브가 구현하는 시스템 메시지 발신 계약(Welcome·소유권·리플리케이션·스폰/파괴·시간·씬·재개 결과)
  - `IUniNetClientSender` — 클라 허브가 구현하는 C→S 발신 계약(어셈블리 무관 전송)
  - `UniNetReplicationHandler` — 타입별 복제 핸들러 계약(델타 비교/적용/RepNotify)
  - `UniNetTypeRegistry` — 타입→복제 핸들러 전역 등록소
  - `UniNetBatchRegistry` — 와이어 13 methodId→`UniNetDeltaApplier` 전역 라우팅 등록소
  - `UniNetDeltaApplier` — 복제 델타 적용자 델리게이트
  - `UniNetSpawnRegistry` — NetworkBehaviour 타입 키 등록소(스폰 프리팹 구성 검증 — ADR-0024)
  - `UniNetConnectionApprover` / `UniNetApprovalRequest` — 게임 접속 승인 콜백 계약과 전달 데이터(ADR-0047)
  - `IUniNetReplicationPolicy` — 오브젝트 단위 복제 정책 계약(가시성·우선순위·휴면·주기·전달 — [[0011-P3-리플리케이션-고급-정책]])
  - `RpcSender` — 비소유 ServerRpc 발신자 주입 값 타입([[0056-비소유-RPC-발신자-컨텍스트-RpcSender-주입]])
  - `SceneLoadMode` — 와이어 11 씬 전환 모드(Replace/Additive/Unload — ADR-0057)
  - `GraceResumeResult` — 재개 결과 열거형(None/Reattached/SessionNotFound/Expired/UnknownToken — REC-001)
  - `UniNetTime` — 서버 권위 단조 시계
  - `SnapshotBuffer<T>` — 인터폴레이션 스냅샷 버퍼
  - `PositionHistory` — 리와인드 위치 히스토리
  - `PoseHistory` — 리와인드 위치+회전(쿼터니언) 히스토리(이진탐색·위치 lerp·회전 slerp·끝값 홀드 — F03)
  - `HitboxHistoryOptions` / `UniNetHitboxHistory` — 히트박스 포즈 이력 옵션(기본 OFF·깊이·간격·최대 개체 수·최대 되감기 초 — F03)
  - `MoveInputCompressionOptions` / `UniNetMoveInputCompression` — 이동 입력 정지 압축 옵션(기본 OFF·`MaxHoldTicks` 1..8 — F10)
  - `INetworkMoveSimulation` / `MoveSimulation<TInput,TState>` — 고정 스텝 이동 시뮬레이션 계약과 표준 구현(예측·롤백·상태 조정·압축 시퀀스 재구성 — ADR-0038)
  - `IUniNetSpawnTransform` — 스폰 와이어용 트랜스폼 공급 계약
  - `UniNetTrafficCounters` — 스레드 안전 트래픽 카운터(페이로드 바이트 계약 — ADR-0029)
  - `InterestFilterOptions` — RPC 관심 필터 옵션(기본 OFF — 셀 크기·이웃 셀 상한·미스폰 연결 포함 — [[features/rpc-interest-filter]])
  - `IReceiverFilterAdapter` — RPC 수신자 판정 위임 계약(내장 판정 교체·DRPC 수신자 필터 연동 지점 — F01)
  - `NetworkProfilerOptions` / `NetworkProfiling` — 네트워크 프로파일러 옵션과 정적 파사드(프레임 링 버퍼·채널/오브젝트/RPC/연결 집계·CSV — 기본 OFF — [[features/network-profiler]])
  - `NetworkProfilerSnapshot`(+`NetworkProfilerFrame`·`NetworkProfilerChannelEntry`·`NetworkProfilerObjectEntry`·`NetworkProfilerRpcEntry`·`NetworkProfilerConnectionEntry`·`UniNetTrafficChannel`) — 읽기 전용 프로파일러 스냅샷(F09)
- **UniNet.Unity** (`Package/Runtime/UniNet.Unity/`) — MonoBehaviour 바인딩. NetworkBehaviour(netId=에디트 타임 각인 직렬화 아이디(GlobalObjectId 해시)·경로 해시 폴백 — ADR-0023·IsOwner)·NetworkSpawnable(프리팹 마킹 마커·ADR-0024)·UniNetPrefabTable(스폰 프리팹 런타임 해석 테이블)·UniNetManager(연결 수명주기)·NetworkTransform(원격 보간·예측·리와인드)·UniNetBootstrap(부트스트랩 컴포넌트)·UniNetBlobEnvelope(불투명 blob 봉투)·Net(정적 헬퍼)·UniNetSpawn(생성 코드 전용 스폰/파괴 적용 헬퍼)·NetworkObjectPool(동적 스폰 프리팹 인스턴스 풀 — 기본 OFF·F07) — 모두 공개 타입이며, 구동기 `UniNetDriver`와 입력 전송 게이트 `MoveInputSendGate`(F10)는 `internal`이다. 부가로 `UniNetManager`의 정적 진입점 `InterestFilter`(F01)·`NetworkProfiler`(F09)·`HitboxHistory`(F03)·`MoveInputCompression`(F10)가 Core 옵션 인스턴스를 직접 노출하고, 프레임 경계의 `NetworkProfiling.Sample()`과 `OnGUI` 오버레이도 `UniNetDriver`가 호출한다.
- **UniNet.Unity.Editor** (`Package/Runtime/UniNet.Unity.Editor/`) — 에디터 전용. 씬 저장 시 NetworkBehaviour에 안정 netId(GlobalObjectId 해시)를 각인하는 SceneNetIdPostprocessor(ADR-0023)·spawnable 프리팹 GUID 해시 각인+베이크 테이블(UniNetPrefabTable) 자동 생성하는 NetworkSpawnablePostprocessor(ADR-0024).
- **RPC 매핑** — 사용법 partial 메서드 → 생성 코드가 DRPC 허브 프로시저로 변환. 전달 모드는 `Delivery`(ReliableOrdered·Unreliable) → `RpcDeliveryMode` 매핑.
- **직렬화** — 모든 와이어 포맷은 MessageProtocol 런타임 프리미티브(`MessageBufferWriter/Reader`)로 생성 코드가 직접 방출 (`[netId][인자/델타]`).

## 리플리케이션 틱 스크래치 소유 계약 (2026-11-11)

`NetworkServer.TickReplication`은 프레임마다 재사용하는 스크래치(가시성 셀, 관련성 overflow 아레나, 후보 목록)를 소유한다. 불변식:

- **틱은 비재진입**이다(2026-11-11 가드 적용). 훅(`IsNetworkRelevant`)·핸들러 콜백에서 `TickReplication`을 다시 호출하면 바깥 틱의 스크래치가 덮여 다른 연결의 수신자 집합을 읽을 수 있었으므로, 중첩 호출은 `InvalidOperationException`으로 거부한다. 가드는 `finally`에서 해제되어 실패한 틱 뒤에도 다음 틱은 정상 동작한다.
- **아레나는 대여 대상이 아니다.** 틱 아레나 워드는 그 틱 동안만 유효하고 반환(Return)하지 않는다. 큐에 남는 후보만 전용 풀 복사본을 1회 대여하고 해제 시 1회 반환한다(`RelevantOverflow` 소유권).
- **가시성 셀은 연결당 틱 1회 해석**한다. 패스 중 `SetViewerPosition` 갱신은 다음 틱에 반영된다(판정 결과 자체는 불변).
- 신규 후보 캡처는 **후보가 되는 시점**에만 일어나 아레나 고수위가 후보 수에 비례한다.

## 지연 보상·이동 입력 압축 (2026-11-30)

두 기능 모두 **기본 OFF** 이며, OFF 경로는 0.29.0과 동일하다.

- **F03 히트박스 포즈 리와인드** — `NetworkRewindHistory = true` 인 서버 개체에 `PoseHistory`(위치+회전)를 기록한다. `UniNetDriver` 가 틱마다 `HitboxHistoryOptions` 예산(최대 개체 수) 안에서 `NetworkBehaviour.RecordHitboxSample` 을 호출하고, 게임은 `TryGetHistoricalPose(serverTime, out position, out rotation)` 로 과거 자세를 질의한다. 이력은 **서버 로컬**이라 와이어가 불변이며, 요청 시점은 게임이 계산해 전달한다 — 문서화된 식은 `UniNetTime.Now + RTT/2 − 보간 지연`(클라 `Now` 가 이미 s→c 편도를 흡수하므로 반RTT 를 빼면 이중 계산된다). `MaxRewindSeconds`(기본 0.4) 초과·버퍼 창 이전·서버 아님·옵션 OFF 는 모두 false + 현재 자세 fallback이다(판정 거부가 아니라 근사 판정). `GetHistoryPosition` 은 포즈 창 밖 질의를 더 긴 위치 히스토리(128샘플)로 내린다.
- **F10 이동 입력 정지 압축** — 소유자가 같은 입력을 유지하면 `MoveInputSendGate` 가 전송을 생략하고 `MaxHoldTicks`(1..8, 서버 큐 용량과 동일) 경계에서 `holdCount` 1바이트를 덧붙인 하트비트를 보낸다. 서버 `MoveSimulation` 은 빈 큐로 이미 시뮬레이션한 스텝 수(`_holdSteps`)를 빼고 남은 시퀀스만 큐에 재구성하며, `owed <= 0` 이면 ack를 즉시 점프시킨다. 소유자 시뮬레이션은 매 스텝 수행되므로 예측 품질은 변하지 않고, 같은 입력 시퀀스는 압축 여부와 무관하게 같은 상태를 낸다. 압축 메시지는 추가 전용 포맷(`8+L` → `9+L`)이라 비압축 스트림은 바이트 동일하다.

## 의존성 규칙

1. 게임 코드는 **UniNet API만** 사용한다. UniNet 공개 API는 DRPC·MessageProtocol 타입을 요구하지 않는다 — 보안(연결 키·DTLS)·속도(전달 모드) 설정은 `UniNetEndpointOptions`처럼 UniNet 타입으로 래핑해 제공한다. (ADR-0008) 단 **커스텀 직렬화기는 예외**다: `[NetSerialize]` 타입의 정적 `Write/Read`(이동 시뮬레이션의 입력/상태 serializer 포함)는 MP의 `MessageBufferWriter/Reader`를 직접 사용해 작성한다(ADR-0020 — 유니넷 단독 구현). Unity 어셈블리는 동봉 DLL(`Package/Runtime/Dependencies`)을 asmdef `precompiledReferences`가 아닌 **자동 참조**로 사용하므로(`overrideReferences: false`), 게임 어셈블리도 이 타입들을 그대로 볼 수 있다. (R1-F20)
2. UniNet은 기존 스택(DRPC·MessageProtocol·Communication)을 **우선 재사용**하고, 부족한 기능만 자체 구현한다. 우회·중복 구현이 필요해지면 ADR로 기록한다.
3. 기존 스택 수정이 필요하면 각 저장소에서 처리하고 버전으로 참조한다 (참조 방식은 패키지 고정 — ADR-0003).

## 데이터 흐름 (개념)

- **RPC 호출**: 게임 코드 메서드 호출 → UniNet이 오브젝트 ID·메서드를 DRPC 계약 호출로 변환 → 상대측에서 해당 오브젝트의 메서드 실행
- **리플리케이션**: 서버에서 변수 변경 감지 → 델타 메시지 생성(MessageProtocol) → 대상 연결 선별(가시성·소유권) → 클라이언트 적용·변경 콜백

## 외부 의존성

- Unity **6000.0.83f1** (6.0 LTS, 샌드박스 고정)
- DRPC 3.11.3·MessageProtocol 3.6.5·Communication(RUDP) 3.4.3 — **패키지 참조 고정** (ADR-0003), **netstandard2.1 DLL·소스젠 3종을 패키지에 동봉**해 Unity에 공급 (ADR-0021 — DLL 캡슐 UPM, Git URL 배포)
- **관측성 전이 의존 2종 동봉** — DRPC 3.11.3·Communication 3.4.3 은 `System.Diagnostics.DiagnosticSource`(Activity/Meter)를 직접 참조하고 그 netstandard2.0 빌드가 `System.Runtime.CompilerServices.Unsafe` 를 요구한다. Unity 6000.0 Managed 에 두 어셈블리가 없어 동봉하지 않으면 플러그인 로드가 실패한다(2026-11-29)
- 그 외 라이브러리는 필요 시 추가 (ADR로 기록)

## 미정 사항

- ~~어셈블리 구조(asmdef 분할) — [[plan]] Phase 0 스파이크 후 확정~~ → **확정**: `Package/Runtime` 하위 `UniNet.Core`(엔진 무의존·순수 C#)·`UniNet.Unity`·`UniNet.Unity.Editor`(에디터 전용 — ADR-0023) **3 asmdef** (AGENTS.md 「프로젝트 사실」과 일치 — R1-F19)
- 클라이언트-서버 간 공유 계약 코드 배치 방식
