# 이동 입력 정지 압축 (F10)

- **상태**: 구현됨
- **최초 작성**: 2026-11-30
- **마지막 갱신**: 2026-11-30

## 개요

소유자 클라이언트가 **동일한 입력을 연속으로 유지**할 때 매 고정 스텝마다 입력 메시지를 보내지 않고, "동일 유지 카운트"를 실은 하트비트로 압축하는 옵트인 기능이다. 서버는 카운트로 건너뛴 시퀀스 번호를 재구성해 비압축 스트림과 **같은 스텝 수**를 시뮬레이션한다. 기본값은 **OFF** 이며, OFF에서는 게이트 호출·바이트 비교·추가 바이트가 모두 없다(0.29.0과 동일 경로).

## 요구사항 / 목표

- 동일 입력이 연속되면 전송을 생략하고, 최대 유지 틱(`MaxHoldTicks`, 기본 8) 경계에서 하트비트를 보낸다.
- 하트비트는 "이 메시지가 대표하는 스텝 수"(`holdCount`)를 싣는다. 서버는 이를 이용해 건너뛴 시퀀스를 재구성한다.
- 입력이 바뀌면 즉시 전송한다(지연 0).
- 손실 복원: 서버가 이미 hold-last로 시뮬레이션한 스텝 수를 빼고 남은 스텝만 큐에 재구성한다. 서버가 더 앞서 있으면(`owed <= 0`) 즉시 채택하고 ack를 점프시킨다.
- 결정성: 같은 입력 시퀀스에 대해 압축/비압축이 같은 시뮬레이션 결과(상태 바이트·위치)를 낸다.
- 기본 OFF에서 와이어·타이밍·공개 API가 0.29.0과 동일하다.

## 설계

| 구성 | 위치 | 책임 |
|---|---|---|
| `MoveInputCompressionOptions` | `Package/Runtime/UniNet.Core/Hosting/MoveInputCompressionOptions.cs` | `Enabled`(기본 false)·`MaxHoldTicks`(1..8 클램프, 기본 8) |
| `UniNetMoveInputCompression` | 같은 파일 | 전역 `Options`, `MaxSupportedHoldTicks = 8` |
| `MoveInputSendGate` | `Package/Runtime/UniNet.Unity/MoveInputSendGate.cs` | 소유자 측 바이트 비교·유지 카운트·하트비트 경계 |
| `NetworkTransform.StepSimulation` | `Package/Runtime/UniNet.Unity/NetworkTransform.cs` | 전송 생략/압축 인코딩 |
| `INetworkMoveSimulation.AdoptInput(seq, span, holdCount)` | `Package/Runtime/UniNet.Core/Hosting/INetworkMoveSimulation.cs` | 커스텀 엔진용 기본 구현(2-arg로 위임) |
| `MoveSimulation.AdoptCore` | `Package/Runtime/UniNet.Core/Hosting/MoveSimulation.cs` | 서버 측 시퀀스 재구성·ack |

`MaxHoldTicks` 상한 8은 서버 입력 큐 용량(`MoveSimulation.ServerQueueCapacity = 8`)과 일치한다. 재구성 catch-up이 큐 하나를 넘지 않게 하기 위한 계약이다.

### 와이어

기존 이동 봉투는 `[uint epoch][int length][payload]` (8 + L 바이트)다. F10은 **하트비트에만** 끝에 1바이트 `holdCount` 를 덧붙인다.

| 메시지 | 레이아웃 | 크기 | 언제 |
|---|---|---|---|
| 기존/변경 입력 | `[epoch 4][length 4][payload L]` | 8 + L | 입력이 바뀐 스텝, `holdCount = 1` |
| 압축 하트비트 | `[epoch 4][length 4][payload L][holdCount 1]` | 9 + L | 동일 입력이 `MaxHoldTicks` 도달 |

- 수신 측은 `remaining == inputLength` 면 기존, `remaining == inputLength + 1` 이면 압축으로 판별한다. 그 외 길이는 malformed로 드롭·카운트된다.
- `holdCount` 는 1..255로 클램프해 인코딩하고, 0은 malformed로 거부한다.
- `RpcSubmitMove_Validate` 의 총 길이 상한은 `4 + 4 + InputCapacityBytes + 1` 로 완화된다(기존 메시지는 그대로 통과).
- **와이어 포맷 자체는 추가 전용**이다. 압축을 쓰지 않으면 바이트가 0.29.0과 동일하다.

### 대역폭

입력 페이로드 `L` 바이트, 60 Hz, `MaxHoldTicks = 8` 일 때:

| L | 비압축 | 압축(정지 유지) | 절감 |
|---|---|---|---|
| 3 | 660 B/s | 90 B/s | 약 86% |
| 8 | 960 B/s | 127.5 B/s | 약 87% |
| 20 | 1,680 B/s | 217.5 B/s | 약 87% |

계산: 비압축 `60 × (8 + L)`, 압축 `60/8 × (9 + L)`. 입력이 매 스텝 바뀌면 압축 이득은 0이고 바이트도 기존과 같다. `MaxHoldTicks = 1` 은 매 스텝 전송(사실상 OFF)이다.

### 소유자 전송 경로

```csharp
// NetworkTransform.StepSimulation — 소유자, 고정 스텝마다
uint seq = ++_clientSeq;
byte[] payload = sim.PredictStep(seq, ref _predX, ref _predY, ref _predZ);   // 시뮬은 항상 수행
int holdCount = 1;
if (UniNetMoveInputCompression.Options.Enabled
    && !_moveInputGate.ShouldSend(payload, UniNetMoveInputCompression.Options.MaxHoldTicks, out holdCount))
    continue;   // 동일 입력 유지 — 스텝은 시뮬했고 메시지만 생략

_env.Data = holdCount > 1
    ? EncodeMoveInputCompressed(_clientEpoch, payload, holdCount)
    : EncodeMoveInput(_clientEpoch, payload);
RpcSubmitMove(seq, _env);
```

- **시뮬레이션은 매 스텝 수행**한다. 예측 위치·상태·시퀀스는 압축과 무관하게 진행되므로, 압축이 예측 품질을 바꾸지 않는다.
- `MoveInputSendGate` 는 마지막으로 **실제 전송한** payload의 복사본과 바이트 비교한다. 커스텀 `PredictStep` 이 버퍼를 재사용할 수 있으므로 참조를 보관하지 않고, 입력이 바뀐 스텝에서만 1회 복사한다(유지 중에는 복사 없음).
- 입력이 바뀌면 `holdCount = 1` 로 즉시 전송하고 유지 카운트를 0으로 되돌린다.
- 동일 입력이면 `_heldSteps++`; `MaxHoldTicks` 에 도달한 스텝에서 `holdCount = _heldSteps` 로 하트비트를 보내고 0으로 리셋한다.
- 소유권 재바인딩(`ResetOwnerStream`)·풀 재사용(`OnNetworkPoolReset`)에서 게이트를 리셋한다. 새 테뉴어는 항상 `holdCount = 1` 로 시작한다.

### 서버 재구성

`MoveSimulation.AdoptCore(seq, payload, holdCount)`:

1. 기존 가드: `seq <= _lastSeenSeq` 기각, `payload.Length > InputCapacityBytes` 기각, payload 파싱 실패는 드롭·카운트.
2. `compressed = holdCount > 0 && Options.Enabled && _inputExpirySteps == 0`.
3. 비압축 경로(기존과 동일): 큐에 1개 enqueue, `_holdSteps = 0`, `_holdTracking = Options.Enabled && _inputExpirySteps == 0` (MOV-003 만료 정책이 켜져 있으면 압축 자체가 비활성이므로 추적도 켜지 않는다 — 아래 참고).
4. 압축 경로(`holdCount > 1`):
   - `owed = holdCount − _holdSteps`. `_holdSteps` 는 마지막 채택 이후 **빈 큐로 hold-last 시뮬레이션한 스텝 수**다.
   - `owed <= 0`: 서버가 이미 그 스텝들을 같은 입력으로 시뮬레이션했다. `_input = input`, `LastAdoptedSeq = seq` 로 즉시 채택하고 큐는 비워 둔다(ack 점프).
   - `owed > 0`: `seq − owed + 1 .. seq` 를 큐에 순서대로 넣는다. 이미 본 시퀀스(`_lastSeenSeq` 이하)는 재구성하지 않는다. 큐가 포화되면 비압축 스트림과 동일하게 최고령 입력이 폐기되고, 클라이언트의 ack 롤백이 수렴한다.
   - `_holdSteps = 0`, `_holdTracking = true`, `_lastSeenSeq = seq`.
5. `TickServer` 는 큐에서 1개를 꺼내 `LastAdoptedSeq` 를 전진시킨다. 큐가 비면 `_holdTracking` 일 때만 `_holdSteps++` 하고, MOV-003 입력 만료 정책이 켜져 있으면 기존 규칙대로 `default` 로 전환한다.

**fast path 는 하트비트에만**: `owed <= 0` 즉시 채택은 `holdCount > 1` 하트비트에만 적용한다. `holdCount = 1` 은 “입력이 바뀌었다”는 뜻이고, 직전 hold 런이 있었다면 `_holdSteps >= 1` 이라 `owed = 1 − _holdSteps` 가 0 이하가 되어 **첫 채택이 삼켜진다**. 서버 틱 사이에 입력이 두 번(~A~B) 바뀌면 A 의 스텝이 사라지고 B 부터 시뮬레이션되어 “같은 입력 시퀀스 ⇒ 같은 상태” 계약이 깨진다(F10 리뷰 N-1). 그래서 count-1 은 직전 실행 유무와 무관하게 항상 enqueue 다.

**첫 메시지 추적**: 압축 스트림의 첫 스텝은 `holdCount = 1` 이므로 **기존 8+L 포맷**으로 전송된다. 서버는 이 메시지를 비압축 경로로 채택하지만, 옵션이 켜져 있으면 `_holdTracking = true` 로 시작한다. 이 처리가 없으면 첫 하트비트가 서버가 이미 hold-last로 시뮬레이션한 스텝을 다시 재구성해 중복 시뮬레이션이 된다.

## 동작 상세

### 경계·정지 해제

- 동일 입력이 `MaxHoldTicks` 스텝 지속되면 하트비트를 보내고 유지 카운트를 리셋한다. 다음 스텝부터 다시 유지 카운트가 시작된다.
- 입력이 바뀌면 경계를 기다리지 않고 즉시 전송한다.
- `MaxHoldTicks` 는 1..8로 클램프된다. 1은 매 스텝 전송, 8은 최대 7스텝 생략 후 8스텝째 하트비트다.
- 하트비트 자체는 "이 메시지가 대표하는 스텝 수"이므로, `holdCount = 8` 은 직전 전송 이후 8스텝(현재 스텝 포함)을 의미한다.

### 서버가 앞서 있는 경우

서버가 클라이언트보다 먼저 빈 큐로 여러 스텝을 hold-last 시뮬레이션했다면 `_holdSteps > 0` 이다. 하트비트의 `holdCount` 에서 이 값을 빼고 남은 스텝만 재구성한다. 남은 스텝이 없으면(`owed <= 0`) 입력 값만 갱신하고 ack를 현재 시퀀스로 점프시킨다 — 이미 시뮬레이션한 스텝을 다시 돌리지 않는다.

### 서버 옵션 OFF / 혼합 버전

서버의 `Options.Enabled` 가 false면 압축 메시지를 **1회 채택**하고 hold-last로 중간 스텝을 채운다. 동일 입력 유지에서는 hold-last가 같은 값을 적용하므로 상태는 수렴하지만, ack가 점프해 클라이언트가 한 번 롤백한다. 대역폭 이득을 얻으려면 서버와 클라이언트 모두 옵션을 켜야 한다. 구버전 클라이언트(압축 없음)는 서버 옵션과 무관하게 기존 경로로 동작한다.

### MOV-003 입력 만료와의 관계

`MoveSimulation` 을 `inputExpirySteps > 0` 으로 생성했다면 서버는 압축을 **무시**하고 레거시 경로로 폴백한다. 입력 만료는 빈 큐에서 hold-last 입력을 `default` 로 바꾸므로, "유지된 스텝은 같은 입력"이라는 재구성 전제가 깨지기 때문이다. 이 조합에서는 클라이언트가 압축을 켜도 서버가 재구성하지 않으며, ack 롤백으로 수렴한다. 두 기능을 함께 쓰지 않는 것을 권장한다.

### 커스텀 시뮬레이션

`INetworkMoveSimulation` 에 3-인자 `AdoptInput(uint, ReadOnlySpan<byte>, int holdCount)` 가 **기본 구현**으로 추가되었다. 기본 구현은 2-인자 오버로드로 위임하므로 커스텀 엔진은 수정 없이 컴파일된다. 다만 `holdCount` 를 활용한 재구성을 하려면 3-인자를 재정의해야 한다. 재정의하지 않으면 서버는 압축 메시지를 1회 채택하고 hold-last로 중간 스텝을 채운다(수렴하지만 대역폭 이득은 유지).

### 결정성

압축/비압축은 **전송 빈도만** 바꾸고 스텝 함수 호출 횟수·순서·dt를 바꾸지 않는다. 서버가 큐 포화 없이 따라잡는 한, 같은 입력 시퀀스는 같은 상태 바이트와 같은 위치를 낸다. 큐 포화 시에는 비압축 스트림과 동일하게 최고령 입력이 폐기되며, ack 롤백이 서버 상태로 수렴한다(두 경우의 큐 내용이 같으므로 결과도 같다).

### 수명주기·리셋

- `ResetOwnerStream`(소유권 재바인딩)·`OnNetworkPoolReset`(풀 재사용)에서 게이트를 리셋한다.
- `OnTeleport`/`ResetOwnershipStream`/`DropPendingHistory` 는 서버의 `_holdSteps`/`_holdTracking` 을 0/false로 되돌린다. 텔레포트 후 첫 입력은 새 런으로 취급된다.
- **클라 게이트도 같은 지점에서 리셋한다**(F10 리뷰 N-2). 서버가 런을 끊는 모든 사건에서 클라도 대칭으로 되돌린다:
  - 재앵커 텔레포트 분기: `TryReAnchor` 가 스냅 임계를 넘어 `sim.OnTeleport()` 를 부를 때 `_moveInputGate.Reset()`.
  - 게이트 OFF 에지(`SimulationEnabled` true→false): 서버는 `DropPendingHistory` 로 런을 끊으므로 클라도 같이 리셋. 이게 없으면 재활성화 후 같은 입력이 이전 억제 슬롯에 묶여 서버가 새 런으로 보고 바로 채택하면서 클라 ack 카운트가 틀어진다.
- epoch 불일치 입력은 기존과 동일하게 조용히 기각되고 `MoveEpochMismatches` 에 계수된다. 압축 메시지도 같은 epoch 접두를 갖는다.

### 기본 OFF 비용

- `Options.Enabled` 가 false면 `StepSimulation` 은 게이트를 호출하지 않고, 바이트 비교·추가 바이트·추가 분기가 없다.
- 컴포넌트당 `MoveInputSendGate` 객체 1개는 생성 시 존재하지만(작은 참조+int), 틱마다 하는 일은 없다. 스폰/틱 경로의 추가 비용은 사실상 0이다.
- 와이어는 0.29.0과 바이트 동일하다.

## 테스트 / 검증

`Sandbox/Assets/Tests/EditMode/MoveInputCompressionTests.cs` — 10건:

- 게이트: 동일 입력 8스텝 → 1회 전송 + `holdCount=8` 경계 하트비트, 입력 변경 즉시 전송
- 게이트 `Reset` 후 첫 스텝은 값과 무관하게 전송
- `MaxHoldTicks` 1..8 클램프
- 결정성: 같은 입력 시퀀스 40스텝을 압축/비압축으로 보내 상태 바이트·위치 동일
- **결정성(재구성 바른)**: 한 `TickServer` 사이에 하트비트 버스트가 와도 압축 스트림이 비압축과 **같은 ack 순서·큐 길이·상태 바이트**를 낸다(재구성만 되돌리면 실패)
- **한 틱에 바뀐 입력 두 개**(count-1 연속): 첫 채택이 삼켜지지 않고 두 스텝 모두 시뮬레이션된다(N-1)
- 빠른 도착: seq 2..9 하트비트가 8개 시퀀스를 재구성하고 순서대로 ack
- 서버가 이미 더 시뮬레이션한 경우(`owed <= 0`): 즉시 ack, 큐 비움
- 서버 옵션 OFF: 유지 카운트를 무시하고 1회만 채택
- 압축 경로의 malformed(빈 payload·holdCount 0·잘린 확장)는 예외 없이 드롭되고 다음 정상 입력이 계속됨

`Sandbox/Assets/Tests/EditMode/Mov002DeathGateTests.cs` — 클라 송신 게이트가 서버 런 끊기와 대심적으로 리셋되는지 2건(N-2): 재앵커 텔레포트 분기, 게이트 OFF 에지.

`Sandbox/Assets/Tests/EditMode/MoveSimulationTests.cs` 의 기존 24건은 압축 OFF 경로·큐 규율·malformed 관측 계약을 그대로 검증한다(회귀 0).

되돌림 프로브(`C:\Projects\DS\.crew\probe3.sh`, 각 뮤테이션은 `cp` 백업 후 복원):

| 뮤테이션 | 실패한 테스트 |
|---|---|
| `AdoptCore` 의 `compressed` 분기를 `false` 로 고정(재구성 제거) | 빠른 도착 / owed≤0 / 하트비트 버스트 결정성 (3건) |
| fast path 조건 `owed <= 0 && holdCount > 1` → `owed <= 0` | `한_틱에_바뀐_입력_두_개가_도착해도_둘_다_시뮬레이션된다` |
| `TryReAnchor`/게이트 OFF 에지의 `_moveInputGate.Reset()` 두 줄 제거 | `게이트_off_에지는_송신_게이트를_서버와_대칭적으로_리셋한다`, `재앵커_텔레포트_분기는_송신_게이트를_서버와_대칭적으로_리셋한다` |

## 변경 이력

- 2026-11-30 — 최초 작성. F10 구현(v0.30.0), EditMode 8건, 기본 OFF.
- 2026-11-30 — F10 리뷰 NOTE 해소. fast path 를 하트비트(`holdCount > 1`)에만 적용해 count-1 입력 손실을 막고(N-1), 클라 송신 게이트를 서버 런 끊기 지점(재앵커 텔레포트·게이트 OFF 에지)에서 대심 리셋(N-2), 재구성을 되돌리면 실패하는 결정성 테스트 추가(N-3), `_holdTracking` 조건 명시(N-4). EditMode 10건 + MOV-002 2건.
