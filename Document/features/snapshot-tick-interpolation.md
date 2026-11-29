# snapshot-tick-interpolation — 스냅샷 틱 스탬프와 서버 시간축 보간

- **상태**: 구현됨
- **최초 작성**: 2026-11-29
- **마지막 갱신**: 2026-11-30

## 개요

복제 배치(와이어 13)에 서버 송신 시각 8바이트를 덧붙이는 옵트인 경로와, 클라이언트가 그 시각을 축으로 원격 오브젝트를 보간하는 경로. 도착 시각을 축으로 삼던 기존 보간은 네트워크 지터·유실 버스트에서 시간 간격이 들쭉날쭉해지는데, 서버 시각 축은 두 스냅샷의 **실제** 간격을 알기 때문에 이동·회전이 매끄럽고 예측 가능해진다. 기본값 OFF = 기존 동작(도착 시각 축) 그대로. 결정 배경: [[0060-스냅샷-틱-스탬프]].

## 요구사항 / 목표

- 서버가 스냅샷마다 틱 시각을 실어 보낼 수 있을 것 (옵트인)
- 클라이언트가 두 스냅샷 사이를 서버 시간축에서 `Vector3.Lerp` / `Quaternion.Slerp`로 보간할 것
- 보간 지연(interpolation delay) 옵션 유지·결합 (`NetworkTransform.InterpolationDelay`의 적응 축소는 그대로)
- 임계 이상 이동(텔레포트)·축 전환·스냅샷 유실에서 안전할 것
- 옵션 off 시 와이어 바이트와 렌더 결과가 기존과 동일할 것
- 시간 동기(`BroadcastTimeSync`, [[features/replication-p4-hooks]])와 같은 시간 영역을 쓸 것

## 설계

- **`UniNetSnapshotClock`** (`Package/Runtime/UniNet.Core/Hosting/UniNetSnapshotClock.cs`) — 와이어 13 적용 동안 유효한 앰비언트 서버 시각. `Current`(없으면 `NoStamp = NaN`), `IsPresent`, `Push`/`Pop`(중첩 안전), `Reset`. `UniNetTime`과 같은 메인 스레드 전용 계약이며 상태를 갖지 않는다(스택 복원만)
- **`NetworkServer.StampSnapshotTime`** (`Package/Runtime/UniNet.Core/Hosting/NetworkServer.cs`, 기본 `false`) + **`UniNetEndpointOptions.StampSnapshotTime`** — 켜면 `NetworkServer.Batches.cs`의 `FlushBatch`가 엔트리 뒤에 `double`(서버 `UniNetTime.Now`) 1개를 덧붙인다. 델타 배치·기준선 배치 모두, 신뢰·비신뢰 모두 1배치 = 1스탬프 (엔트리마다 아님)
- **수신자** (`CodeGenerator/Emitter.Hubs.cs` 생성 `__ReplicateBatch_Requested`) — 엔트리를 다 읽은 뒤 남은 8바이트가 있으면 스탬프로 읽고, 적용 루프 전체를 `UniNetSnapshotClock.Push/Pop`으로 감싼다. 즉 RepNotify(=리플리케이션 델타 적용) 시점에 `UniNetSnapshotClock.Current`가 서버 송신 시각이다
- **`NetworkTransform`** (`Package/Runtime/UniNet.Unity/NetworkTransform.cs`) — `SnapshotTime()` 헬퍼가 앰비언트 스탬프가 있으면 그 값, 없으면 `UniNetTime.Now`를 반환한다. 위치·회전 샘플은 이 축으로 `SnapshotBuffer`에 쌓이고, 렌더 시각은 지금처럼 `UniNetTime.Now - EffectiveInterpolationDelay`다. 축이 바뀌면(스탬프 없음 ↔ 있음) 이전 축 샘플을 버리고 스냅한다
- **시간 영역 일치** — 서버 스탬프는 `UniNetTime.Now`이고, 시간 동기 브로드캐스트도 같은 `Time.unscaledTimeAsDouble` 원점을 보내므로 클라가 동기된 뒤 두 값은 한 축에 있다(`Package/Runtime/UniNet.Unity/UniNetDriver.cs`의 브로드캐스트 경로)

## 동작 상세

- **와이어 하위호환**: 스탬프는 배치 끝의 **추가** 바이트다. 기존 수신자는 `count`개 엔트리만 읽고 나머지를 무시하므로 구버전 클라도 옵션이 켜진 서버에 붙는다. 반대로 옛 서버(스탬프 없음)에 붙은 신버전 클라는 `Remaining < 8`이라 스탬프 없음으로 판정하고 도착 시각 축으로 폴백한다 — 협상 없이 양방향 공존
- **보간 지연**: `InterpolationDelay`(기본 0.12s)가 상한, 도착 간격 `EMA × 3`이 하한(0.03s 바닥). 스탬프 축에서 도착 간격 EMA는 스탬프 간격으로 계산되므로(같은 스탬프의 X/Y/Z는 간격 0으로 무시) 기존 적응 로직이 그대로 의미를 갖는다
- **텔레포트/끊김**: 변위가 `max(SnapThreshold, 3 × 변위 EMA)`를 넘으면 버퍼를 비우고 새 값으로 스냅한다(위치와 회전 동일 규칙, 회전은 각도 기준). 옵션과 무관하게 유지된다
- **축 전환**: 세션 중 서버가 옵션을 켜면 스탬프 축과 도착 축의 샘플이 섞여 비교 불가한 간격이 생긴다. 따라서 축이 바뀐 첫 샘플에서 버퍼를 비우고 그 값으로 스냅한다(보이지 않는 순간이동 방지 목적이 아니라 "가짜 구간을 보간하지 않는다"는 계약)
- **유실**: `SnapshotBuffer`가 이미 갖고 있는 성질(역행 타임스탬프 폐기·구간 내 선형 보간·구간 밖 끝값 유지)을 그대로 쓰므로 스탬프 축에서도 유실 구간은 유한값으로 유지된다. 스탬프는 신뢰·비신뢰 배치 모두에 실리지만 어느 배치도 순서가 뒤집혀 도착하면 `Add`가 역행을 버린다
- **비용**: 배치 1개당 8바이트(60Hz 기준 초당 480B = 분당 약 28.8KB, 시간당 약 1.7MB). 옵션 off면 바이트 변화 0

## 테스트 / 검증

- **EditMode** `SnapshotTickStampTests` 11종 — (1) 옵션 on이면 배치 길이가 정확히 +8이고 트레일러가 서버 시각이다, (2) 옵션 off면 바이트 길이가 기존과 정확히 같다, (3) 스탬프가 실린 배치 적용 중 앰비언트 시각이 서버 시각이고 적용 후 원복된다, (4) 트레일러 없는(구 서버) 배치는 앰비언트 없음·정상 적용, (5) Push/Pop 중첩 복원, (6) 스탬프 축 두 스냅샷 중간값 `1.0`(도착시간 축이면 `2.0`을 유지했을 반례), (7) 스탬프 축 텔레포트 스냅, (8) 중간 스냅샷 유실 시 유한값·범위 유지, (9) 스탬프 없으면 기존 도착시간 보간 그대로, (10) 축 전환 시 이전 축 폐기·스냅, (11) 회전 Slerp도 스탬프 축
- **회귀**: 기존 `NetworkTransformRemoteRenderTests`·`NetworkTransformRotationScaleTests`·`ReplicationDeliveryBatchTests` 전부 무수정 통과(옵션 off 경로 불변)
- 2프로세스 스모크·패키지 검증 결과는 `Document/changelog.md` 0.28.0 항목 참조

## 변경 이력

- 2026-11-29 — 최초 작성 (F05: `UniNetSnapshotClock`, 배치 트레일러, 생성 수신자 앰비언트 적용, `NetworkTransform` 서버 시간축 보간)
