# 네트워크 프로파일러·오버레이

- **상태**: 구현됨 (기본 OFF)
- **최초 작성**: 2026-11-29
- **마지막 갱신**: 2026-11-29

## 개요

기존 집계(`UniNetTrafficCounters` — 송수신 바이트/메시지 누적)는 **총량**만 알려준다. F09 는 "그 바이트가 어디서 나왔는가"를 답한다: 프레임별 송수신량, 채널(스폰/상태/RPC/시스템)별 분해, 오브젝트별·RPC별·연결별 순위, 직렬화 시간, 그리고 화면 오버레이·CSV 출력.

**기본값은 꺼짐이고, 꺼져 있으면 수집 비용이 0 에 가깝다**(송신 경로의 bool 검사 1회 + 프레임 경계의 호출 1회). 켜도 와이어 포맷·전송 내용은 변하지 않는다 — 프로파일러는 채널을 감싸 **측정만 하고 그대로 흘려보낸다**.

## 사용법

```csharp
// 호스트/클라이언트 어느 쪽에서든, 세션 시작 전에 켠다
UniNetManager.NetworkProfiler.Enabled = true;
UniNetManager.NetworkProfiler.ShowOverlay = true;             // 화면 오버레이(Enabled 도 함께 켜져 있어야 함)
UniNetManager.NetworkProfiler.SampleWindowFrames = 120;       // 링 버퍼 = 최근 120프레임
UniNetManager.NetworkProfiler.CsvOutputPath = "uninet-profiler.csv";  // null = 파일 미기록

await UniNetManager.HostAsync(7777);

// 읽기 전용 스냅샷(호출마다 새 객체를 만든다 — 초당 몇 번만 갱신할 것)
var snapshot = UniNet.Core.Hosting.NetworkProfiling.GetSnapshot();
Debug.Log($"송신 {snapshot.TotalBytesSent}B, 이번 창 {snapshot.Frames.Length}프레임");

// 요청 시 CSV 즉시 기록(창이 가득 차면 자동으로도 기록된다)
UniNet.Core.Hosting.NetworkProfiling.WriteCsv();
```

`CsvOutputPath` 가 상대 경로면 `Application.persistentDataPath` 기준으로 해석한다(Core 는 엔진을 모르므로 `UniNetEnvironment.PersistentDataPath` 로 주입받는다 — `UniNetManager` 가 시작 시 채운다). 엔진 없이 `NetworkServer` 를 직접 쓰는 호스트도 `NetworkProfiling.Options` 로 같은 설정을 쓴다.

## 수집 항목

프레임 경계는 `UniNetDriver.Update()` 끝이다. 즉 한 프레임에 서버 복제 틱·RPC 전송이 모두 끝난 뒤 집계된다.

| 항목 | 출처 |
| --- | --- |
| 프레임별 송신 바이트·메시지 | 서버: 연결 채널 데코레이터(`ProfiledSystemChannel`), 클라이언트: `NetworkClient.TrafficStats` 델타 |
| 프레임별 수신 바이트·메시지 | `UniNetTrafficCounters` 델타(생성 허브가 이미 세는 값 — 중복 계측 없음) |
| 채널 분해 | 시스템(시간동기 등) / 스폰(스폰·소유권·디스트로이) / 상태(복제·배치) / RPC(게임 RPC) |
| 오브젝트별 송신 바이트 | RPC 페이로드 선두 netId, 스폰·디스트로이 netId, 복제 배치 엔트리별 페이로드 |
| RPC 별 호출·바이트 | `methodId` 별 집계(게임 RPC, 브로드캐스트·지향 모두) |
| 연결별 대역폭 | `connId` 별 송신 바이트·메시지(서버 역할) |
| 직렬화 시간 | `TryWriteFull`(스폰·캐치업 전체 상태) + 복제 틱의 `CompareAndWriteDelta` |

**측정하지 않는 것**(문서화된 경계): 환영·씬 로드·재개 결과·연결 해제 통지 같은 제어 메시지, DRPC/RUDP 프레이밍·ACK·DTLS 오버헤드, 사용자 `NetworkSerialize` 내부의 개별 필드 시간. 즉 수치는 **UniNet 페이로드 바이트**이며 소켓 바이트가 아니다(`UniNetTrafficCounters` 와 같은 계약, ADR-0029).

## 스냅샷 표면

`NetworkProfilerSnapshot` (읽기 전용, `GetSnapshot()` 이 새로 할당):

- `TotalBytesSent`, `TotalBytesReceived`, `TotalMessagesSent`, `TotalMessagesReceived`, `TotalSerializeMilliseconds`
- `Frame[] Frames` — 길이는 항상 `SampleWindowFrames`. 링 버퍼가 가득 차면 `[0]` 이 가장 오래된 프레임이고, 아직 차지 않았으면 채워진 슬롯 뒤는 0 값이다. **되감김(링이 한 바퀴 돈 뒤)에도 스냅샷은 저장 순서가 아니라 시간순(오래된 것부터)으로 회전해 돌려준다** — CSV 행 순서도 같다.
- `Channel[] Channels` — `UniNetTrafficChannel` 별 바이트·메시지
- `ObjectEntry[] Objects` — 송신량 내림차순 TopN(`TopObjectCount`, 기본 10, 0 이면 비움)
- `RpcEntry[] Rpcs` — 바이트 내림차순 전체
- `ConnectionEntry[] Connections` — 바이트 내림차순 전체

할당 정책: 스냅샷과 그 배열·엔트리는 **호출마다 새로 만든다**(문서화된 계약). 매 프레임 부르지 말고 오버레이처럼 4 Hz 정도로 갱신한다. 오버레이는 내부에서 0.25초마다 문자열을 재구성하고 그 사이에는 `GUI.Label` 만 그린다.

## 오버레이

`ShowOverlay = true`(그리고 `Enabled = true`)면 `OnGUI` 에서 좌상단에 요약 박스를 그린다: FPS, 송수신 KB/s(창 평균), 창 내 메시지 수, 전체 송수신 메시지, 활성 오브젝트·RPC·연결 수. KB/s 는 **창 바이트 합 ÷ (최신 표본 시각 − 최초 표본 시각)** 이고, 표본이 1개 이하면 1초 창으로 나눈다 — 표본 시각은 `Stopwatch` 업타임이므로 더하면 안 된다(업타임 600초에서 1초 창이 1801초로 읽혀 0.0 KB/s 로 보이던 버그). 에디터 전용 가드가 없어 플레이어 빌드에서도 동작하고, 꺼져 있으면 `OnGUI` 첫 줄에서 반환한다(IMGUI 자체 비용만 남는다). 스크린샷 대신 위 항목이 표시 내용 전부다.

## CSV

`CsvOutputPath` 지정 시 **창이 가득 찰 때마다** 헤더 1줄 + 프레임 1줄씩 append 한다. 파일이 없거나 비어 있으면 헤더를 먼저 쓴다. `WriteCsv()` 로 아무 때나 같은 창을 기록할 수도 있다(중복 기록에 주의).

```
seconds,bytesSent,bytesReceived,messagesSent,messagesReceived,serializeMs
1234.567,1832,640,14,9,0.412
```

`seconds` 는 `Stopwatch` 도메인의 샘플 시각, 실수는 InvariantCulture 소수 3자리다. 기록 실패는 `UniNetEnvironment.LogFault` 로 보고되고 수집은 계속된다(예외가 프레임을 중단시키지 않는다).

## 기존 집계와의 관계

- `UniNetTrafficCounters`(ADR-0029)는 그대로 유일한 총량 출처다. 프로파일러는 **수신**을 그 델타로 얻고, **송신**은 채널 훅에서 직접 센다(같은 send 호출을 두 번 세지 않도록 서버 송신은 델타를 쓰지 않는다).
- 채널 분해·오브젝트 순위·RPC 순위·직렬화 시간은 기존에 없던 계측이므로 새로 둔다 — 기존 집계를 복제하지 않는다.
- `UniNetManager` 통계 접근(`UniNetEnvironment.Server.TrafficStats` 등)은 그대로 동작한다.

## 비용

- **꺼짐**: 송신 채널을 감싸지 않고(`ServerConnection.Channel` 이 옵션 두 개(`ReceiverFilter`·`Enabled`)를 읽고 마스크를 비교해 원본을 반환), 프레임마다 `Sample()` 이 즉시 반환한다. F01 과 같은 getter 를 공유하므로 옵션을 둘 다 끄면 추가 읽기는 마스크 계산뿐이고 할당은 0 이다.
- **켜짐**: 연결당 데코레이터 1개(1회 할당), 송신마다 사전 갱신 1~3회, 프레임마다 링 버퍼 1칸, 창이 찰 때 CSV 1회, 오버레이 4 Hz 문자열 1개. 측정 자체는 `Stopwatch.GetTimestamp()` 2회(직렬화 구간)다.
- **F01 관심 필터와 함께 켜면**: 필터가 가장 바깥이므로 **걸러진 전송은 "보낸 것"으로 세지 않는다**(실제로 나간 트래픽만 집계).

### 테이블 성장

`Objects`·`Rpcs`·`Connections` 의 원본 테이블은 **세션 누적**이며 제거 경로가 없다(netId·connId 재사용을 전제). 초기화 지점은 세션 재시작 또는 테스트의 `NetworkProfiling.ResetForTests()` 뿐이다 — 수집을 꺼다 켜도 테이블은 비워지지 않는다. 장수 세션에서 상한이 필요하면 이 계약을 먼저 바꿔야 한다(현재는 프로파일러를 세션 단위 진단 도구로 본다).

## 테스트 / 검증

`Sandbox/Assets/Tests/EditMode/NetworkProfilerTests.cs` 11종 — 기본값 계약(off·overlay off·`UniNetManager.NetworkProfiler` 동일 인스턴스), off 일 때 수집 0 + 채널 미포장, on 일 때 송신 바이트/메시지가 채널·RPC·연결·오브젝트에 잡힘, 스냅샷 프레임 길이 = 창 크기, 오브젝트 TopN 내림차순 정렬, 창이 차면 CSV 헤더+행 기록, 수신·클라이언트 송신 델타 합산, 오버레이 표시 조건, **되감김 이후 프레임 순서(링 크기 3 에 5프레임 주입)**, **오버레이 KB/s 가 표본 시각 차로 계산되는 값 테스트**, **표본 0/1개 경계**.

2026-11-29: 위 11종 통과(Unity 배치 EditMode 전체 424케이스·`Builds/tests-editmode-round2-fix2.xml`; 되돌림 프로브 `Builds/tests-editmode-round2-fix2-revertprobe.xml` — 수정을 되돌리면 2건 실패; 최초 구현 증거는 `Builds/tests-editmode-round2-f09.xml`).

## 변경 이력

- 2026-11-29 — 최초 구현 (F09, 기본 OFF, 와이어 불변)
- 2026-11-29 — 라운드 2 리뷰 반영: 오버레이 KB/s 를 표본 시각 차(업타임 합산 아님)로 계산하도록 수정하고 값 테스트를 추가, 되감김 후에도 `Frames`/CSV 를 시간순으로 회전(계약 유지), off 비용 문구를 실제 옵션 읽기로 정정, 세션 누적 테이블 성장 경계 문서화
