# 히트박스 포즈 리와인드 (F03)

- **상태**: 구현됨
- **최초 작성**: 2026-11-30
- **마지막 갱신**: 2026-11-30

## 개요

서버가 지연된 원격 사격 요청을 판정할 때, 요청 시점의 **위치 + 회전(포즈)** 으로 대상을 되돌려 히트박스를 판정하는 옵트인 기능이다. 기존 `NetworkRewindHistory`/`GetHistoryPosition` 은 위치(XYZ)만 기록해 회전한 히트박스(어깨·머리·측면)를 과거 자세로 판정할 수 없었다. 기본값은 **OFF** 이며, OFF에서는 포즈 버퍼를 할당하지 않고 서버 틱 비용도 0.29.0과 같다.

## 요구사항 / 목표

- 서버 권한: 판정은 서버에서만, 클라이언트는 요청 시각만 보낸다.
- 요청 시점 = **클라이언트 사격 시각 + RTT/2 − 보간 지연** (`UniNetTime.Now` 도메인). 이 계산은 게임이 수행해 `serverTime` 으로 전달한다(라이브러리는 RTT/보간 정책을 강제하지 않는다).
  - **왜 더하는가**: 클라이언트의 `UniNetTime.Now` 는 서버 `serverTime` 을 수신 시점에 맞춘 값이라 **이미 s→c 편도 지연만큼 뒤져 있다**(`UniNetTime.ApplyServerTime`). 사격 순간의 클라 `Now` 는 “서버가 그 시각보다 편도만큼 미래에 볼 시각”이다. 여기에 `RTT/2` 를 더하면 서버 수신 시점의 나이는 `RTT/2 + 보간 지연` 이 되고, 빼면 단방향 편향이 이중 계산되어 `1.5·RTT + 보간 지연` 이 된다(RTT 130 ms·보간 0.12 s면 0.315 s).
  - 로컬 시계(`Time.time`/`Time.unscaledTime`)를 그대로 보내는 게임이면 `Now − RTT/2 − 보간 지연` 이 맞는 식이다. 어느 쪽이든 서버는 받은 값을 신뢰 경계 밖 입력으로 클램프한다.
- 위치만이 아니라 회전까지 되돌린다. 스케일은 히트박스 형상에 포함되지 않으므로 기록하지 않는다.
- 깊이·샘플 간격·최대 개체 수·최대 되감기 시간을 옵션으로 제한한다.
- 최대 되감기 시간 초과, 버퍼 범위 밖, 옵션 OFF, 버퍼 없음 → **false + 현재 포즈 fallback**. 호출자는 항상 사용 가능한 포즈를 받는다.
- 서버 로컬 샘플만 사용한다 — 와이어·직렬화·생성기 출력 불변.
- OFF 기본에서 스폰/틱 비용 불변(포즈 버퍼 미할당, 틱당 추가 읽기 0).

## 설계

| 구성 | 위치 | 책임 |
|---|---|---|
| `PoseHistory` | `Package/Runtime/UniNet.Core/Hosting/PoseHistory.cs` | 서버 시간축 포즈 링 버퍼. 위치 선형 보간 + 회전 slerp, 끝값 홀드 |
| `HitboxHistoryOptions` | `Package/Runtime/UniNet.Core/Hosting/HitboxHistoryOptions.cs` | 깊이·간격·최대 개체 수·최대 되감기 시간 |
| `UniNetHitboxHistory` | 같은 파일 | 프로세스 전역 `Options` 파사드 |
| `NetworkBehaviour.RecordHitboxSample` | `Package/Runtime/UniNet.Unity/NetworkBehaviour.cs` | 개체별 지연 할당 + 포즈 기록 |
| `NetworkBehaviour.TryGetHistoricalPose` | 같은 파일 | 판정 API(서버 전용) |
| `UniNetDriver.RecordRewindHistory` | `Package/Runtime/UniNet.Unity/UniNetDriver.cs` | 서버 틱에서 추적 개체 예산 배분·기록 |
| `UniNetManager.HitboxHistory` | `Package/Runtime/UniNet.Unity/UniNetManager.cs` | 옵션 정적 파사드 |

기존 [[features/replication-p4-hooks]] 의 `PositionHistory`·`NetworkRewindHistory`·`GetHistoryPosition` 계약은 그대로 유지된다. 포즈 옵션이 켜지면 `GetHistoryPosition` 은 **포즈 창 안의 질의만** 포즈 버퍼로 답하고, 창 밖(또는 옵션 OFF)이면 기존 위치 버퍼로 내려간다. 두 버퍼는 동시에 기록된다 — 위치 버퍼는 128샘플(≈2.1 s)로 포즈 버퍼(`Depth`, 기본 64 ≈ 1.07 s)보다 길다. 포즈 버퍼는 창 이전 질의를 **가장 오래된 샘플로 클램프**하므로, 포즈 버퍼만 쓰면 1.1~2.1 s 질의가 약 1초 어긋난 포즈를 돌려받는다(F03 리뷰 P2).

### 옵션

```csharp
UniNetHitboxHistory.Options.Enabled = true;              // 기본 false
UniNetHitboxHistory.Options.Depth = 64;                  // 개체당 샘플 수, 생성 시 2..512 클램프
UniNetHitboxHistory.Options.SampleIntervalSeconds = 1.0 / 60.0;  // 최소 기록 간격(0 이상)
UniNetHitboxHistory.Options.MaxObjects = 64;             // 포즈 버퍼를 새로 만들 개체 상한(0 이상)
UniNetHitboxHistory.Options.MaxRewindSeconds = 0.4;      // 최대 되감기 나이, 0 이하 = 나이 상한 없음
// 또는 UniNetManager.HitboxHistory.*
```

`Depth=64`, `SampleIntervalSeconds=1/60` 이면 60 Hz에서 약 **1.07초** 창이다. `Depth` 를 키우면 창이 길어지고 메모리가 비례한다. 위치 히스토리(128샘플 ≈ 2.1 s)는 옵션과 무관하게 계속 기록되므로, 되감기 창의 실질 상한은 `Min(MaxRewindSeconds, 포즈 창)` 이다.

### 메모리

`PoseHistory` 샘플은 `double Time + float × 7` = **36바이트**(구조체 정렬 시 40바이트)다.

| Depth | 개체당 | MaxObjects=64일 때 상한 |
|---|---|---|
| 32 | 약 1.3 KiB | 약 80 KiB |
| 64 (기본) | 약 2.5 KiB | 약 160 KiB |
| 128 | 약 5.0 KiB | 약 320 KiB |
| 512 (최대) | 약 20 KiB | 약 1.25 MiB |

- 버퍼는 **첫 기록 시점에 지연 할당**된다. OFF이거나 `MaxObjects` 예산이 소진된 개체는 할당하지 않는다.
- 이미 버퍼가 있는 개체는 `MaxObjects` 를 세션 중간에 낮춰도 계속 기록한다(살아있는 버퍼를 찢지 않는다). 예산은 **새 할당**만 제한한다.
- 링은 고정 배열이라 기록 중 추가 할당이 없다.

### CPU

- ON: 서버 틱마다 추적 개체 수만큼 `transform.position`/`rotation` 읽기 + 링 쓰기 1회. 기본 64개체·60 Hz면 초당 약 3,840회 기록이다. 샘플 간격 미만의 틱은 `PoseHistory.Record` 가 버린다.
- OFF: `UniNetDriver.RecordRewindHistory` 가 `Options.Enabled` 를 한 번 확인하고 기존 위치 루프로 빠진다. 개체별 포즈 읽기·할당·링 연산이 없다.
- 질의: `TryGetHistoricalPose` 1회당 이진탐색 1회 + 보간(위치 lerp, 회전 slerp). 판정 대상 수에 비례한다.

## 동작 상세

### 기록

`NetworkRewindHistory = true` 인 개체만 추적 대상이다(기존 P4 옵트인 재사용). 서버 `UniNetDriver.Update` 가 살아있는 개체 목록을 순회하며:

1. 포즈 옵션이 OFF면 기존 `RecordRewindSample` 으로 위치만 기록한다(0.29.0과 동일 경로).
2. ON이면 먼저 이미 포즈 버퍼를 가진 추적 개체 수를 세고, `slots = MaxObjects − allocated` 를 계산한다.
3. 다시 순회하며 `RecordHitboxSample(serverTime, ref slots)` 를 호출한다. 버퍼가 없고 `slots > 0` 이면 `new PoseHistory(clamp(Depth,2,512), max(0, interval))` 를 만들고 `slots--` 한다.
4. `transform.position` 과 `transform.rotation` 을 서버 시간(`UniNetTime.Now`)으로 기록한다.

`PoseHistory.Record` 는 시간 역행·중복·`SampleIntervalSeconds` 미만 간격의 샘플을 버린다. 따라서 프레임이 여러 번 돌아도 틱당 1샘플로 제한된다.

### 판정

```csharp
private partial void RpcFire(float dirX, float dirY, double hitTime);
private void RpcFire_Implementation(float dirX, float dirY, double hitTime)
{
    // 게임이 요청 시점을 계산한다: 클라 사격 시각(UniNetTime.Now) + RTT/2 − 보간 지연.
    // 예: double t = UniNetTime.Now + RTT/2 − interpolationDelay  (§요구사항 참조)
    // 클라 제공 시각은 신뢰 경계 밖 입력이므로 서버에서 반드시 클램프한다.
    double t = Math.Clamp(hitTime, UniNetTime.Now - UniNetHitboxHistory.Options.MaxRewindSeconds, UniNetTime.Now);

    foreach (var target in FindTargets())
    {
        // false = 되감기 실패(옵션 OFF·버퍼 없음·나이 상한 초과·창 이전).
        // 이때 position/rotation 은 현재 포즈로 채워져 있으므로 그대로 판정에 쓸 수 있다.
        target.TryGetHistoricalPose(t, out Vector3 pos, out Quaternion rot);
        if (HitTest(dirX, dirY, pos, rot)) { target.ApplyDamage(); break; }
    }
}
```

`TryGetHistoricalPose` 의 반환 계약:

| 상황 | 반환 | 출력 |
|---|---|---|
| 옵션 OFF / 서버 아님 / 버퍼 없음 | `false` | 현재 `transform` 포즈 |
| `serverTime < UniNetTime.Now − MaxRewindSeconds` (상한 > 0) | `false` | 현재 포즈 |
| `serverTime < 버퍼의 가장 오래된 샘플` | `false` | 현재 포즈 |
| 버퍼 범위 안 | `true` | 보간된 과거 포즈 |
| `serverTime` 이 미래 | `true` | 가장 최신 샘플(끝값 홀드) |

- **시간 상한 정책**: `MaxRewindSeconds` 는 서버가 받아들이는 최대 되감기 나이다. **기본 0.4초**. 클라이언트가 더 오래된 시각을 보내면 서버는 과거 포즈를 주지 않고 현재 포즈로 판정한다 — 오래된 되감기는 히트박스와 현재 화면의 괴리를 키우고, 지연 스파이크를 악용한 판정을 막는다. `0` 이하는 나이 상한을 끄지만 버퍼 창(`Depth × SampleIntervalSeconds`)은 여전히 적용된다.
  - 예산 근거: 문서화된 요청 시점(`Now + RTT/2 − 보간 지연`)에서 서버가 보는 나이는 **`RTT/2 + 보간 지연`** 이다(클라 `Now` 가 이미 s→c 편도를 흡수한다). 보간 지연 기본 0.12 s 기준 실측/산술:

    | RTT | 서버가 보는 나이(`RTT/2 + 0.12`) | 0.4 상한 | 이전 0.25 상한 | 빼기 공식(`1.5·RTT + 0.12`) |
    |---|---|---|---|---|
    | 40 ms | 0.14 s | 통과 | 통과 | 0.18 s (통과) |
    | 80 ms | 0.16 s | 통과 | 통과 | 0.24 s (통과) |
    | 130 ms | 0.185 s | 통과 | **거부(무증상 폴백)** | 0.315 s (**거부**) |
    | 200 ms | 0.22 s | 통과 | **거부** | 0.42 s (**거부**) |

    0.25 였을 때 RTT ≳ 130 ms 부터 전량 무증상 폴백이 되는 이유다. 다만 상한을 늘리기만 하면 빼기 공식(1.5·RTT)의 오차가 200 ms 에서도 0.4 를 넘지 않아 **오검출이 가려진다** — 그래서 나이 거부는 계측으로 분리한다(§계측).
- **버퍼 창 경계**: 상한보다 짧은 버퍼(예: `Depth=32`, 60 Hz ≈ 0.53초)에서 0.4초 전을 질의하면 창 경계가 먼저 걸러 false가 된다. 상한과 창은 독립이며, 더 짧은 쪽이 유효 범위다.
- **미래 시각**: 끝값 홀드. 시계 오차로 약간 미래인 요청이 최신 포즈를 받는다(기존 `GetHistoryPosition` 과 동일 계약).

### 계측 — 폴백을 무증상으로 두지 않는다

`false` 는 정상 계약값이라, 공식이나 상한이 틀려도 판정은 조용히 "현재 포즈로 맞음"으로 굴러간다. 그래서 폴백을 두 계측으로 나른다(`UniNetEnvironment`):

| 계측 | 증가 시점 |
|---|---|
| `UniNetEnvironment.HitboxRewindFallbacks` | `TryGetHistoricalPose` 가 어떤 이유로든 `false` 를 반환할 때마다(전체) |
| `UniNetEnvironment.HitboxRewindAgeRejections` | 그중 **나이 상한**에 걸린 경우(옵션 OFF·버퍼 없음·창 이전과 구분됨) |

나이 거부는 5초 스로틀로 `LogFault` 를 남긴다(`Hitbox rewind age rejection …`). 정상 폴백(옵션 OFF·개체가 풀에서 갓 나옴)과 비정상 폴백(공식/상한 불일치)을 지표로 분리해 읽을 수 있다.

### 풀 재사용·수명주기

- `NetworkObjectPool` 재사용 시 `ResetForPoolReuse` 가 `_poseHistory` 를 `null` 로 만든다. 이전 생애의 포즈가 새 생애로 새지 않는다.
- 옵션은 세션 시작 전에 설정하는 것을 권장한다. 옵션을 세션 중간에 켜면 이미 추적 중인 개체가 다음 틱부터 포즈 버퍼를 만들고, 끄면 `TryGetHistoricalPose` 는 즉시 false(현재 포즈)를 반환한다. 끈 뒤에도 `GetHistoryPosition` 은 위치 히스토리로 내려가므로 **온 뒤를 틀어막지 않는다**: 위치 히스토리는 포즈 옵션과 무관하게 계속 기록된다(F03 리뷰 P5).

### 한계

- **컴포넌트 트랜스폼 포즈만 기록한다.** 자식 히트박스(예: 머리 콜라이더)의 로컬 오프셋은 기록하지 않는다. 자식이 부모에 대해 고정이면 부모 포즈로 자식 콜라이더를 변환해 판정하면 되고, 자식이 독립적으로 애니메이션되면 그 자식에 별도 `NetworkBehaviour` + `NetworkRewindHistory` 를 두어야 한다.
- **콜라이더 형상 자체는 기록하지 않는다.** 캡슐 반경·높이 변경(자세 전환)은 게임이 현재 형상으로 판정하거나, 형상별로 개체를 분리해야 한다.
- **서버 로컬 버퍼다.** 클라이언트 예측·표시용이 아니며, 와이어로 전송되지 않는다.
- **스케일은 기록하지 않는다.** 히트박스 크기가 스케일로 바뀌는 게임은 현재 스케일을 별도로 적용해야 한다.
- 옵션은 프로세스 전역이다. 서버 인스턴스별로 다른 정책이 필요하면 현재 API로는 불가능하다(기본값 OFF 유지).

## 테스트 / 검증

`Sandbox/Assets/Tests/EditMode/HitboxPoseRewindTests.cs` — 17건:

- `PoseHistory` 위치 보간 + 회전 slerp(45° 중간값)
- 미래 시각 끝값 홀드 / 시간 역행 샘플 폐기
- 링 랩어라운드에서 가장 오래된 창 유지
- 옵션 기본값(OFF, Depth 64, 간격 1/60, MaxObjects 64, **MaxRewind 0.4**)
- `TryGetHistoricalPose` 과거 포즈 반환
- 나이 상한 초과·버퍼 이전 질의 → false + 현재 포즈
- 옵션 OFF → false + 현재 포즈(**버퍼는 실제로 존재한다는 것까지 단언**)
- 서버가 아니면 → false + 현재 포즈(서버 권한 가드)
- `MaxRewindSeconds ≤ 0` 이면 나이 제한 없음 + 미래 시각은 끝값 홀드
- `Depth` 클램프(2..512)와 `SampleIntervalSeconds` 하한(0)
- `GetHistoryPosition` — 포즈 창 밖 질의는 더 긴 위치 히스토리로 내려간다(포즈 끝값에 얼지 않는다)
- 드라이버 OFF 경로: 포즈 버퍼 미할당, 기존 위치 히스토리만 1샘플
- `MaxObjects=1` 예산: 두 개체 중 하나만 포즈 버퍼 / `MaxObjects=0` 이면 새 버퍼 미할당(이미 가진 버퍼는 계속 기록)
- 드라이버 포즈 ON 경로도 위치 히스토리를 계속 갱신한다(옵션 ON→OFF 스위치 안전)
- **되감기 공식·예산 표**: RTT 40/80/130/200 ms 에서 문서화된 요청 시점의 나이가 기본 상한 안에 들어옴 + 빼기 공식이면 130 ms 부터 상한 기각되고 `HitboxRewindAgeRejections` 가 증가함(폴백이 계측으로 구분된다)

되돌림 프로브(모든 뮤테이션은 `cp` 백업 후 복원, `C:\Projects\DS\.crew\probe3.sh`):

| 뮤테이션 | 실패한 테스트 |
|---|---|
| `RecordHitboxSample` 의 `Record` 줄 제거 | `TryGetHistoricalPose_과거_포즈를_반환한다` |
| `TryGetHistoricalPose` 의 나이 상한 줄 제거 | `TryGetHistoricalPose_상한_초과와_버퍼_이전은_false_현재_포즈_폴백이다` |
| `!IsServer ||` 제거 | `TryGetHistoricalPose_서버가_아니면_false_현재_포즈_폴백이다` |
| `RecordHitboxSample` 앞에 `if (!Enabled) return;` 삽입 | `TryGetHistoricalPose_옵션_off면_버퍼가_있어도_false다` |
| 포즈 창 게이트 줄(`&& _poseHistory.TryGetOldestTime(...) && serverTime >= poseOldest`) 제거 | `GetHistoryPosition_포즈_창_밖이면_더_긴_위치_히스토리로_내려간다` |
| 드라이버 포즈 분기의 `RecordRewindSample` 제거 | `드라이버_기록은_포즈_on에서도_위치_히스토리를_계속_갱신한다` (+`MaxObjects` 예산 2건) |
| 기본 상한 0.4 → 0.25 | `옵션_기본값은_off이고_문서화된_깊이와_상한을_쓴다` |
| 나이 거부 계측 제거(`if (true) return false;`) | `되감기_공식과_기본_상한은_지연_예산_표대로_동작한다` |

## 변경 이력

- 2026-11-30 — 최초 작성. F03 구현(v0.30.0), EditMode 9건, 기본 OFF.
- 2026-11-30 — F03 리뷰 NOTE 해소(필수 3건, 나머지 LOW 전부). 요청 시점 공식을 `+ RTT/2 − 보간 지연` 으로 정정하고 기본 상한을 0.4 로 올려 RTT 예산표로 문서화, 나이 거부 계측(`HitboxRewindFallbacks`/`HitboxRewindAgeRejections`) 추가, `GetHistoryPosition` 이 포즈 창 밖에서 위치 히스토리로 내려가도록 수정(P2), 서버 전용 가드·OFF 할당·클램프·0 설정을 테스트로 고정(P6), 드라이버 포즈 경로에서 위치 히스토리 유지(P5), `MaxObjects` 설명 정정(P4). EditMode 17건, 되돌림 프로브 8종 전건 실패 확인.
