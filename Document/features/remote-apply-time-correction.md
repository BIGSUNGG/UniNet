# 원격 적용 시각 보정 (F04)

- **상태**: 구현됨
- **최초 작성**: 2026-11-30
- **마지막 갱신**: 2026-11-30

## 개요

클라이언트의 `UniNetTime.Now` 는 서버 송신 시각을 편도 지연만큼 늦게 받으므로 서버 시계와 편도 지연 규모로 어긋난다(의도된 계약 — [[0053-서버-시간-동기화-계약-편도-바이어스-수용]]). F04는 **그 시계를 건드리지 않고**, 원격(비권한·비소유) 개체의 **상태 적용 시각**만 옵션으로 `now − RTT/2` 만큼 앞당긴다 — "지금 도착한 상태는 편도 지연 전에 생산됐다"를 버퍼 시각에 반영한다. 기본 **OFF**.

## 요구사항 / 목표

- 옵션 1개(기본 off)로 켜고 끈다. RTT 추정은 **기존 시간 동기화/핑 경로 재사용** — 새 계측을 만들지 않는다.
- 보정량 = `clamp(RTT/2, 0, 상한)`. **최소 0**, **최대 상한**을 코드와 문서에 명시한다.
- 보정된 적용 시각은 시계 원점(0) 아래로 내려가지 않는다.
- 권한(서버) 인스턴스와 예측 소유자 경로는 **보정 금지** — 자기 상태를 과거로 밀면 예측·ack 재조정이 진동한다.
- off 일 때 **바이트·타이밍·공개 API 불변**(테스트로 고정).

## 설계

| 요소 | 표면 | 책임 |
|---|---|---|
| 옵션 | `UniNetTime.CorrectRemoteApplyTime` (bool, 기본 `false`) | 전역 스위치. 클라 1개 값 — 개체별 설정 없음(진동 위험은 위치가 아니라 "누가 원격인가"가 결정) |
| 상한 | `UniNetTime.MaxRemoteApplyCorrectionSeconds` (기본 `0.25` = 500 ms RTT) | 낡거나 튄 RTT 샘플이 적용 시각을 밀 수 있는 최대치. `0`/음수 = 보정 끔 |
| RTT 소스 | `UniNetTime.RoundTripMilliseconds` (`Func<double>`, ms) | 기본값 `() => UniNetEnvironment.Client?.RoundTripTimeMs ?? -1.0` — [[network-statistics]] 의 ADR-0029 핑 EMA 그대로. 첫 왕복 전 `-1` |
| 계산 | `UniNetTime.RemoteApplyCorrectionSeconds` | `clamp(RTT/2, 0, 상한)`; off·미확인(-1)·NaN·∞·비양수 상한 → `0` |
| 적용 | `UniNetTime.RemoteApplyTime(double now)` | off → 입력 그대로(산술 없음), on → `max(0, now − 보정)` |
| 배선 | `Package/Runtime/UniNet.Unity/NetworkTransform.cs` `SnapshotTime()` | 도착 시각 축 **한 줄**. 스탬프 축은 손대지 않는다 |

`UniNetTime` 은 `Package/Runtime/UniNet.Core/Hosting/UniNetTime.cs`(엔진 무의존), 배선은 `Package/Runtime/UniNet.Unity/NetworkTransform.cs`. 와이어·직렬화·생성기 변경 **0** — 보정은 수신 후 버퍼 시각 계산에만 쓰이므로 서버·구버전 클라와의 호환 문제가 없다.

관련: [[snapshot-tick-interpolation]] (F05 축), [[replication-p4-hooks]] (`UniNetTime`·`SnapshotBuffer` 계약), [[movement-prediction]] (소유자 예측 경로), ADR-0053.

## 동작 상세

### 보정값 계산

```text
// 보정량 계산 (RttMs = UniNetTime.RoundTripMilliseconds())
if (!CorrectRemoteApplyTime) return 0;
if (RttMs is NaN or ±∞) return 0;
oneWay = RttMs / 2000.0;              // ms → s, 왕복의 절반
if (oneWay < 0) oneWay = 0;          // 최소 0 — -1 미확인 센티널
if (MaxRemoteApplyCorrectionSeconds <= 0) return 0;   // 상한 0 = 비활성
return min(oneWay, MaxRemoteApplyCorrectionSeconds);

// 적용 (NetworkTransform.SnapshotTime 의 도착 시각 축)
applyTime = max(0, UniNetTime.Now - RemoteApplyCorrectionSeconds());
```

RTT 100 ms → 0.05 s. 상한 기본 0.25 s 이므로 500 ms RTT 에서 포화되고, 그보다 큰 값(일시 스파이크·위성 링크)은 0.25 s 로 잘린다. 상한이 없으면 한 번의 튄 샘플이 원격 상태를 0.5 s 이상 과거로 밀어 보간 버퍼가 통째로 낡은 값으로 채워진다.

### 왜 권한·소유자는 제외하는가

`NetworkBehaviour` 의 원격 경로(`OnNetXChanged`/`OnNetYChanged`/`OnNetZChanged`, 회전/스케일 대응 경로)는 이미 첫 줄에서 `if (IsServer || IsOwner) return;` 로 갈라진다. 서버는 자기 transform 을 샘플링해 송신하고, 소유자는 ack 기반 재조정(ADR-0038)으로 자기 상태를 확정한다 — 둘 다 **로컬 상태**라 "도착한 원격 상태"가 아니다. `SnapshotTime()` 은 그 가드 뒤에서만 불리므로 보정을 스위치 한 곳에 넣어도 권한·소유자 타임라인에는 절대 들어가지 않는다(자기 위치를 과거로 밀어 예측이 진동하는 경로가 구조적으로 없다).

### F05 스냅샷 틱 스탬프와의 조합

| 상황 | 버퍼 시각 | 보정 |
|---|---|---|
| 스탬프 없음(F05 off) | 도착 시각 `Now` | **적용** — `RemoteApplyTime(Now)` |
| 스탬프 있음(F05 on) | 서버 송신 시각 `UniNetSnapshotClock.Current` | **미적용** |

스탬프는 서버가 실제로 보낸 시각, 즉 **생산 시각 그 자체**다. 여기에 RTT/2 를 또 빼면 편도 지연을 두 번 빼는 셈이라 오히려 생산 시각보다 과거로 간다. 그래서 두 옵션을 동시에 켜도 안전하고(F05 가 이긴다), F04 는 스탬프가 없는 배포에서만 실제로 값을 낸다. 축 전환 시 버퍼를 비우는 F05 동작은 그대로다.

### 보정값이 도중에 변할 때

RTT EMA 는 상시 갱신되므로 한 버퍼 안에 서로 다른 보정량으로 기록된 샘플이 섞일 수 있다. 각 샘플은 **자기 도착 시점의 보정량**으로 한 번만 기록되고, 축 자체는 여전히 도착 시각의 평행 이동이라 간격(지터)은 변하지 않는다. 보정량이 급감해 새 샘플 시각이 직전 샘플보다 과거가 되면 `SnapshotBuffer` 가 그 역행 샘플을 버리고(기존 안전망), 다음 샘플이 정상 축으로 이어진다 — 축 오염이 아니라 드롭 1회다. 보정량 변화로 버퍼를 비우지는 않는다(그러면 RTT 갱신마다 화면이 튄다).

### 남는 한계

- **대칭 가정**: `RTT/2` 는 상행·하행 지연이 같다는 가정이다. 비대칭 경로에서는 보정이 그 차이만큼 과하거나 모자란다.
- **상수 이동이지 지터 제거가 아니다**: 보정은 버퍼 시각을 평행 이동할 뿐이라 패킷 간 도착 편차는 그대로 남는다 — 그 축은 F05 스탬프가 담당한다.
- **반응 지연**: RTT EMA 는 천천히 움직이므로 링크 품질이 급변하면 보정량이 몇 초 뒤처진다.

## 테스트 / 검증

`Sandbox/Assets/Tests/EditMode/RemoteApplyTimeCorrectionTests.cs` — 10건.

| 테스트 | 고정하는 계약 |
|---|---|
| `옵션이_꺼져_있으면_보정은_0이고_적용_시각은_도착_시각_그대로다` | 기본 off, off 경로는 산술 없이 입력 그대로(타이밍 불변) |
| `옵션을_켜면_적용_시각은_도착_시각_빼기_RTT_반값이다` | RTT 100 ms → 0.05 s, 소스는 호출 시점 조회 |
| `보정은_상한으로_클램프되고_상한_0_은_보정을_끈다` | 기본 상한 0.25 s, 500 ms 경계, 5000 ms 포화, 상한 0 = 비활성 |
| `RTT_미확인_음수_NaN_이면_보정은_0이다` | `-1` 센티널·음수·NaN·∞ → 보정 없음 |
| `보정된_적용_시각은_0_아래로_내려가지_않는다` | 최소 0 클램프 |
| `보정이_꺼지면_원격_샘플은_도착_시각_축_그대로_보간된다` | off 렌더 값이 F04 이전 수치와 동일(1.4) |
| `보정이_켜지면_원격_샘플은_RTT_반값_앞선_시각으로_보간된다` | 같은 입력에서 on 렌더 값 2.0 — 보정이 실제 버퍼 시각에 걸린다 |
| `F05_스탬프_축은_보정하지_않는다` | 두 옵션 동시 on 에서 스탬프 축 값 0.7(보정하면 1.2) — 이중 차감 금지 |
| `소유자_인스턴스는_보정_경로를_지나지_않는다` / `권한_인스턴스는_보정_경로를_지나지_않는다` | 버퍼 0·도착 페이싱 0 — 원격 전용 |

되돌림 프로브: `SnapshotTime()` 을 `return stamped ? stamp : UniNetTime.Now;` 로 되돌리면 **⑤번(보정이_켜지면_…) 1건이 실패**한다(`Expected: 2.0 / But was: 1.4` — 보정 미적용 값). F05 스탬프 테스트는 도착축을 지나지 않으므로 통과하고, 나머지도 그대로 통과한다(`total 10 / passed 9 / failed 1`, exit 2). 복원 후 전체 EditMode **469 / 468통과 / 0실패 / 1건너뜀**. 상세 수치·산출물은 `.crew/audit/lfeat/UNI_wave2a_report.md`.

## 변경 이력

- 2026-11-30 — 최초 작성 (F04, 패키지 0.29.0, 와이어 불변·기본 off)
