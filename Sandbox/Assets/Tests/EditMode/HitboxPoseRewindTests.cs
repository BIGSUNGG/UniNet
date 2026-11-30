using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// F03 — hitbox pose rewind. PoseHistory interpolates position + rotation; the NetworkBehaviour query returns a
    /// historical pose only while the option is on, the object is server-side, and the request is inside the age and
    /// buffer bounds. Every rejection fills the current pose and returns false (the documented fallback policy).
    /// The driver test pins the off cost: no pose buffer is allocated when the option is off.
    /// </summary>
    public sealed class HitboxPoseRewindTests
    {
        private readonly List<GameObject> _objects = new();
        private NetworkServer _previousServer;
        private bool _prevEnabled;
        private int _prevDepth;
        private double _prevInterval;
        private int _prevMaxObjects;
        private double _prevMaxRewind;
        private System.Func<double> _prevLocalClock;
        private double _clock;

        [SetUp]
        public void CaptureOptions()
        {
            _previousServer = UniNetEnvironment.Server;
            _prevEnabled = UniNetHitboxHistory.Options.Enabled;
            _prevDepth = UniNetHitboxHistory.Options.Depth;
            _prevInterval = UniNetHitboxHistory.Options.SampleIntervalSeconds;
            _prevMaxObjects = UniNetHitboxHistory.Options.MaxObjects;
            _prevMaxRewind = UniNetHitboxHistory.Options.MaxRewindSeconds;
            _prevLocalClock = UniNetTime.LocalClock;
            UniNetTime.Reset();
        }

        [TearDown]
        public void Restore()
        {
            UniNetTime.LocalClock = _prevLocalClock;
            UniNetTime.Reset();
            UniNetEnvironment.SetServer(_previousServer);
            UniNetHitboxHistory.Options.Enabled = _prevEnabled;
            UniNetHitboxHistory.Options.Depth = _prevDepth;
            UniNetHitboxHistory.Options.SampleIntervalSeconds = _prevInterval;
            UniNetHitboxHistory.Options.MaxObjects = _prevMaxObjects;
            UniNetHitboxHistory.Options.MaxRewindSeconds = _prevMaxRewind;
            foreach (var go in _objects)
                if (go != null) Object.DestroyImmediate(go);
            _objects.Clear();
        }

        private SpawnablePlayer NewBehaviour(string name = "probe")
        {
            var go = new GameObject(name);
            _objects.Add(go);
            var nb = go.AddComponent<SpawnablePlayer>();
            nb.NetworkRewindHistory = true;
            return nb;
        }

        private void MakeServer(SpawnablePlayer nb)
        {
            var server = new NetworkServer();
            UniNetEnvironment.SetServer(server);
            typeof(NetworkBehaviour).GetMethod("MarkServerRegistered", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(nb, null);
        }

        /// <summary>Server-domain clock the fixture drives deterministically (UniNetTime.Now follows it).</summary>
        private void UseClock(double now)
        {
            _clock = now;
            UniNetTime.LocalClock = () => _clock;
        }

        private static void InvokeDriverRecord(params SpawnablePlayer[] behaviours)
        {
            var list = new List<(ulong, NetworkServer.ServerObjectEntry)>();
            for (int i = 0; i < behaviours.Length; i++)
                list.Add(((ulong)(i + 1), new NetworkServer.ServerObjectEntry(behaviours[i])));
            typeof(UniNetDriver).GetMethod("RecordRewindHistory", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, new object[] { list, UniNetTime.Now });
        }

        [Test]
        public void PoseHistory_위치와_회전을_보간한다()
        {
            var history = new PoseHistory(8, 0.0);
            history.Record(0.0, 0f, 0f, 0f, 0f, 0f, 0f, 1f);
            var q = Quaternion.Euler(0f, 90f, 0f);
            history.Record(1.0, 10f, 0f, 0f, q.x, q.y, q.z, q.w);

            Assert.IsTrue(history.Sample(0.5, out float x, out float y, out float z,
                                         out float rx, out float ry, out float rz, out float rw), "중간 시점 샘플");
            Assert.AreEqual(5f, x, 1e-4f, "위치 선형 보간");
            Assert.AreEqual(0f, y, 1e-4f);
            Assert.AreEqual(0f, z, 1e-4f);
            var mid = new Quaternion(rx, ry, rz, rw);
            Assert.AreEqual(45f, Quaternion.Angle(Quaternion.identity, mid), 1e-3f, "회전 slerp");
        }

        [Test]
        public void PoseHistory_미래는_최신을_홀드하고_역행_기록은_폐기한다()
        {
            var history = new PoseHistory(8, 0.0);
            Assert.IsFalse(history.Sample(0.0, out _, out _, out _, out _, out _, out _, out _), "빈 히스토리");
            history.Record(2.0, 4f, 0f, 0f, 0f, 0f, 0f, 1f);
            history.Record(1.0, 9f, 0f, 0f, 0f, 0f, 0f, 1f);   // time went backwards — dropped

            Assert.AreEqual(1, history.SampleCount, "역행 기록 폐기");
            Assert.IsTrue(history.Sample(10.0, out float x, out _, out _, out _, out _, out _, out _), "미래 질의");
            Assert.AreEqual(4f, x, 1e-4f, "최신 샘플 홀드");
        }

        [Test]
        public void PoseHistory_랩어라운드는_최신_창을_유지한다()
        {
            var history = new PoseHistory(4, 0.0);
            for (int i = 0; i < 6; i++)
                history.Record(i, i, 0f, 0f, 0f, 0f, 0f, 1f);

            Assert.AreEqual(4, history.SampleCount, "용량 유지");
            Assert.IsTrue(history.TryGetOldestTime(out double oldest));
            Assert.IsTrue(history.TryGetLatestTime(out double latest));
            Assert.AreEqual(2.0, oldest, 1e-9, "가장 오래된 샘플은 2");
            Assert.AreEqual(5.0, latest, 1e-9, "최신 샘플은 5");
            Assert.IsTrue(history.Sample(4.5, out float x, out _, out _, out _, out _, out _, out _));
            Assert.AreEqual(4.5f, x, 1e-4f, "창 안 보간");
        }

        [Test]
        public void 옵션_기본값은_off이고_문서화된_깊이와_상한을_쓴다()
        {
            var options = new HitboxHistoryOptions();
            Assert.IsFalse(options.Enabled, "기본 off");
            Assert.AreEqual(64, options.Depth);
            Assert.AreEqual(1.0 / 60.0, options.SampleIntervalSeconds, 1e-12);
            Assert.AreEqual(64, options.MaxObjects);
            Assert.AreEqual(0.4, options.MaxRewindSeconds, 1e-12);
        }

        [Test]
        public void TryGetHistoricalPose_과거_포즈를_반환한다()
        {
            UniNetHitboxHistory.Options.Enabled = true;
            UniNetHitboxHistory.Options.Depth = 8;
            UniNetHitboxHistory.Options.SampleIntervalSeconds = 0.0;
            UniNetHitboxHistory.Options.MaxRewindSeconds = 10.0;
            var nb = NewBehaviour();
            MakeServer(nb);
            double now = UniNetTime.Now;
            int slots = 8;

            nb.transform.position = Vector3.zero;
            nb.transform.rotation = Quaternion.identity;
            nb.RecordHitboxSample(now - 0.1, ref slots);
            nb.transform.position = new Vector3(10f, 0f, 0f);
            nb.transform.rotation = Quaternion.Euler(0f, 90f, 0f);
            nb.RecordHitboxSample(now, ref slots);

            Assert.IsTrue(nb.TryGetHistoricalPose(now - 0.05, out Vector3 p, out Quaternion r), "창 안 질의");
            Assert.AreEqual(5f, p.x, 1e-3f, "과거 위치");
            Assert.AreEqual(45f, Quaternion.Angle(Quaternion.identity, r), 1e-2f, "과거 회전");
        }

        [Test]
        public void TryGetHistoricalPose_상한_초과와_버퍼_이전은_false_현재_포즈_폴백이다()
        {
            UniNetHitboxHistory.Options.Enabled = true;
            UniNetHitboxHistory.Options.Depth = 8;
            UniNetHitboxHistory.Options.SampleIntervalSeconds = 0.0;
            UniNetHitboxHistory.Options.MaxRewindSeconds = 0.05;
            var nb = NewBehaviour();
            MakeServer(nb);
            double now = UniNetTime.Now;
            int slots = 8;
            nb.transform.position = new Vector3(3f, 0f, 0f);
            nb.RecordHitboxSample(now - 0.5, ref slots);
            nb.transform.position = new Vector3(7f, 0f, 0f);
            nb.RecordHitboxSample(now, ref slots);

            Assert.IsFalse(nb.TryGetHistoricalPose(now - 0.4, out Vector3 p, out _), "최대 되감기 초과");
            Assert.AreEqual(7f, p.x, 1e-4f, "초과 시 현재 포즈");

            UniNetHitboxHistory.Options.MaxRewindSeconds = 10.0;
            Assert.IsFalse(nb.TryGetHistoricalPose(now - 0.6, out p, out _), "버퍼 이전");
            Assert.AreEqual(7f, p.x, 1e-4f, "버퍼 이전도 현재 포즈");
        }

        [Test]
        public void TryGetHistoricalPose_옵션_off면_버퍼가_있어도_false다()
        {
            UniNetHitboxHistory.Options.Enabled = false;
            var nb = NewBehaviour();
            MakeServer(nb);
            int slots = 8;
            nb.RecordHitboxSample(UniNetTime.Now, ref slots);   // direct call can allocate, but the query must still refuse

            Assert.IsTrue(nb.HasPoseHistory, "off 여도 버퍼는 존재한다 — 거부 이유가 옵션이어야 한다");
            Assert.IsFalse(nb.TryGetHistoricalPose(UniNetTime.Now, out Vector3 p, out _), "off — 질의 거부");
            Assert.AreEqual(nb.transform.position, p, "현재 포즈 폴백");
        }

        [Test]
        public void 드라이버_기록은_옵션_off에서_포즈_버퍼를_할당하지_않는다()
        {
            UniNetHitboxHistory.Options.Enabled = false;
            var nb = NewBehaviour();
            InvokeDriverRecord(nb);

            Assert.IsFalse(nb.HasPoseHistory, "off — 포즈 버퍼 없음");
            Assert.AreEqual(0, nb.PoseSampleCount, "off — 포즈 샘플 0");
            Assert.AreEqual(1, nb.RewindSampleCount, "off — 기존 위치 히스토리만 기록");
        }

        [Test]
        public void 드라이버_기록은_MaxObjects_예산을_지킨다()
        {
            UniNetHitboxHistory.Options.Enabled = true;
            UniNetHitboxHistory.Options.Depth = 8;
            UniNetHitboxHistory.Options.MaxObjects = 1;
            var a = NewBehaviour("a");
            var b = NewBehaviour("b");
            InvokeDriverRecord(a, b);

            int allocated = (a.HasPoseHistory ? 1 : 0) + (b.HasPoseHistory ? 1 : 0);
            Assert.AreEqual(1, allocated, "MaxObjects=1 — 한 개체만 포즈 버퍼");
            // 포즈 경로도 위치 히스토리를 함께 기록한다(F03 P5) — 더 깊은 창(128 샘플)의 소스가 살아 있어야 한다.
            Assert.AreEqual(1, a.RewindSampleCount, "포즈 경로도 위치 히스토리를 갱신한다");
            Assert.AreEqual(1, b.RewindSampleCount, "예산 밖 개체도 위치 히스토리는 기록한다");
        }

        // ── P6 — 서버 전용 가드 · 옵션 경계 (뮤테이션으로 미검증이던 경로) ──────────

        [Test]
        public void TryGetHistoricalPose_서버가_아니면_false_현재_포즈_폴백이다()
        {
            UniNetHitboxHistory.Options.Enabled = true;
            UniNetHitboxHistory.Options.Depth = 8;
            UniNetHitboxHistory.Options.SampleIntervalSeconds = 0.0;
            UniNetHitboxHistory.Options.MaxRewindSeconds = 10.0;
            var nb = NewBehaviour();   // MakeServer 없음 — 클라이언트 측
            int slots = 8;
            nb.transform.position = new Vector3(5f, 0f, 0f);
            nb.RecordHitboxSample(UniNetTime.Now - 0.1, ref slots);
            nb.transform.position = new Vector3(9f, 0f, 0f);

            Assert.IsTrue(nb.HasPoseHistory, "버퍼는 존재 — 거부 이유가 서버 권한이어야 한다");
            Assert.IsFalse(nb.TryGetHistoricalPose(UniNetTime.Now - 0.1, out Vector3 p, out _), "클라 — 되감기 거부");
            Assert.AreEqual(new Vector3(9f, 0f, 0f), p, "클라도 현재 포즈는 받는다");
        }

        [Test]
        public void RecordHitboxSample_깊이는_2와_512로_클램프된다()
        {
            UniNetHitboxHistory.Options.Enabled = true;
            UniNetHitboxHistory.Options.Depth = 1;
            UniNetHitboxHistory.Options.SampleIntervalSeconds = 0.0;
            var small = NewBehaviour("small");
            int slots = 64;
            for (int i = 0; i < 5; i++)
                small.RecordHitboxSample(1000.0 + i, ref slots);
            Assert.AreEqual(2, small.PoseSampleCount, "Depth<2 — 최소 2 샘플");

            UniNetHitboxHistory.Options.Depth = 100000;
            var big = NewBehaviour("big");
            for (int i = 0; i < 600; i++)
                big.RecordHitboxSample(2000.0 + i, ref slots);
            Assert.AreEqual(512, big.PoseSampleCount, "Depth 상한 512");
        }

        [Test]
        public void 드라이버_기록은_MaxObjects_0이면_새_버퍼를_할당하지_않는다()
        {
            UniNetHitboxHistory.Options.Enabled = true;
            UniNetHitboxHistory.Options.MaxObjects = 0;
            var nb = NewBehaviour();
            InvokeDriverRecord(nb);

            Assert.IsFalse(nb.HasPoseHistory, "MaxObjects=0 — 포즈 버퍼 미할당");
            Assert.AreEqual(1, nb.RewindSampleCount, "0 은 신규 할당만 막는다 — 위치 히스토리는 계속 기록(F03 P4)");
        }

        [Test]
        public void TryGetHistoricalPose_상한이_0이하면_나이_제한이_없다()
        {
            UniNetHitboxHistory.Options.Enabled = true;
            UniNetHitboxHistory.Options.Depth = 64;
            UniNetHitboxHistory.Options.SampleIntervalSeconds = 1.0 / 60.0;
            var nb = NewBehaviour();
            MakeServer(nb);
            double now = UniNetTime.Now;
            int slots = 64;
            for (int i = 0; i <= 30; i++)
                nb.RecordHitboxSample(now - 0.5 + i / 60.0, ref slots);

            UniNetHitboxHistory.Options.MaxRewindSeconds = 0.25;
            Assert.IsFalse(nb.TryGetHistoricalPose(now - 0.4, out _, out _), "0.25 — 0.4 s 나이 거절");

            UniNetHitboxHistory.Options.MaxRewindSeconds = 0.0;
            Assert.IsTrue(nb.TryGetHistoricalPose(now - 0.4, out _, out _), "0 — 나이 제한 없음(창 안)");

            UniNetHitboxHistory.Options.MaxRewindSeconds = -1.0;
            Assert.IsTrue(nb.TryGetHistoricalPose(now - 0.4, out _, out _), "음수 — 나이 제한 없음");
        }

        [Test]
        public void TryGetHistoricalPose_미래_시각은_최신_포즈를_홀드한다()
        {
            UniNetHitboxHistory.Options.Enabled = true;
            UniNetHitboxHistory.Options.Depth = 8;
            UniNetHitboxHistory.Options.SampleIntervalSeconds = 0.0;
            UniNetHitboxHistory.Options.MaxRewindSeconds = 10.0;
            var nb = NewBehaviour();
            MakeServer(nb);
            double now = UniNetTime.Now;
            int slots = 8;
            nb.transform.position = new Vector3(1f, 0f, 0f);
            nb.RecordHitboxSample(now - 0.1, ref slots);
            nb.transform.position = new Vector3(2f, 0f, 0f);
            nb.RecordHitboxSample(now, ref slots);

            Assert.IsTrue(nb.TryGetHistoricalPose(now + 0.5, out Vector3 p, out _), "미래 시각도 true");
            Assert.AreEqual(2f, p.x, 1e-4f, "미래 — 최신 샘플 홀드(끝값 계약)");
        }

        // ── P1 — 되감기 공식 · 기본 상한 (지연 예산) ───────────────────────────────

        [Test]
        public void 되감기_공식과_기본_상한은_지연_예산_표대로_동작한다()
        {
            UniNetHitboxHistory.Options.Enabled = true;
            UniNetHitboxHistory.Options.Depth = 64;
            UniNetHitboxHistory.Options.SampleIntervalSeconds = 0.0;
            const double interp = 0.12;   // NetworkTransform.InterpolationDelay 기본값
            const double fire = 500.0;    // 사격 시점(서버 도메인)
            var nb = NewBehaviour();
            MakeServer(nb);
            UseClock(fire);
            int slots = 64;

            // 표: 옛 공식(−RTT/2)·옛 상한 0.25 는 130 ms 부터 무증상 폴백이었고,
            //     게시된 공식(+RTT/2)·기본 상한 0.4 는 네 구간 모두 되감는다.
            (int RttMs, bool LegacyRewinds, bool FixedRewinds)[] table =
            {
                (40, true, true),
                (80, true, true),
                (130, false, true),
                (200, false, true),
            };

            long rejectionsBefore = UniNetEnvironment.HitboxRewindAgeRejections;
            int expectedRejections = 0;

            // 전 구간을 덮는 샘플을 한 번에 기록한다(시각 단조 증가) — 표의 모든 요청 시점이 버퍼 창 안에 있어야
            // 나이 상한만 변수로 남는다(창을 벗어나면 나이와 무관하게 false 가 되어 표가 오염된다).
            for (int i = 0; i <= 40; i++)
                nb.RecordHitboxSample(fire - 0.4 + i * 0.01, ref slots);

            foreach (var row in table)
            {
                double rtt = row.RttMs / 1000.0;
                UseClock(fire + rtt * 0.5);            // 서버 수신 시각 = 사격 + c→s 편도
                double clientNow = fire - rtt * 0.5;   // 클라 Now 는 s→c 편도만큼 뒤진다
                double fixedRequest = clientNow + rtt * 0.5 - interp;
                double legacyRequest = clientNow - rtt * 0.5 - interp;

                UniNetHitboxHistory.Options.MaxRewindSeconds = 0.4;
                Assert.AreEqual(row.FixedRewinds,
                    nb.TryGetHistoricalPose(fixedRequest, out _, out _),
                    $"RTT {row.RttMs} ms — 게시 공식(+RTT/2) · 기본 상한 0.4");

                UniNetHitboxHistory.Options.MaxRewindSeconds = 0.25;
                bool legacy = nb.TryGetHistoricalPose(legacyRequest, out _, out _);
                Assert.AreEqual(row.LegacyRewinds, legacy,
                    $"RTT {row.RttMs} ms — 옛 공식(−RTT/2) · 옛 상한 0.25 (리뷰 실측: 130 ms 부터 폴백)");
                if (!row.LegacyRewinds) expectedRejections++;
            }

            Assert.AreEqual(expectedRejections,
                UniNetEnvironment.HitboxRewindAgeRejections - rejectionsBefore,
                "나이 상한 초과는 조용한 false 가 아니라 카운터로 구분된다");
        }

        // ── P2 — 포즈 창 밖 질의는 더 긴 위치 히스토리가 답한다 ─────────────────────

        [Test]
        public void GetHistoryPosition_포즈_창_밖이면_더_긴_위치_히스토리로_내려간다()
        {
            UniNetHitboxHistory.Options.Enabled = true;
            UniNetHitboxHistory.Options.Depth = 3;              // 포즈 창 ≈ 3 샘플 ≈ 0.05 s
            UniNetHitboxHistory.Options.SampleIntervalSeconds = 0.0;
            UniNetHitboxHistory.Options.MaxRewindSeconds = 10.0;
            var nb = NewBehaviour();
            MakeServer(nb);
            double now = UniNetTime.Now;
            int slots = 3;

            // 위치 히스토리: 12 샘플(≈0.11 s) — x 에 시각 오프셋을 그대로 기록
            for (int i = 0; i < 12; i++)
            {
                double t = now - 0.11 + i * 0.01;
                nb.transform.position = new Vector3((float)(t - now), 0f, 0f);
                nb.RecordRewindSample(t);
            }
            // 포즈 버퍼: 마지막 3 샘플만 남김 — x 에 +100 을 더해 소스를 구분한다
            for (int i = 9; i < 12; i++)
            {
                double t = now - 0.11 + i * 0.01;
                nb.transform.position = new Vector3(100f + (float)(t - now), 0f, 0f);
                nb.RecordHitboxSample(t, ref slots);
            }
            nb.transform.position = new Vector3(777f, 0f, 0f);   // 폴백이면 777 이 나와야 한다

            Assert.IsTrue(nb.GetHistoryPosition(now - 0.01, out float px, out _, out _), "포즈 창 안 — 항상 true");
            Assert.Greater(px, 90f, "창 안 질의는 포즈 버퍼가 답한다(소스 우선순위 유지)");

            Assert.IsTrue(nb.GetHistoryPosition(now - 0.09, out float deep, out _, out _), "포즈 창 밖 — 위치 히스토리");
            Assert.AreEqual(-0.09f, deep, 0.006f, "포즈 창 밖은 위치 히스토리 보간(가장 오래된 포즈 홀드가 아니다)");
        }

        // ── P5 — 포즈 ON 에서도 위치 히스토리는 계속 갱신된다 ──────────────────────

        [Test]
        public void 드라이버_기록은_포즈_on에서도_위치_히스토리를_계속_갱신한다()
        {
            UniNetHitboxHistory.Options.Enabled = true;
            UniNetHitboxHistory.Options.Depth = 8;
            UniNetHitboxHistory.Options.SampleIntervalSeconds = 0.0;
            var nb = NewBehaviour();
            UseClock(900.0);
            InvokeDriverRecord(nb);
            _clock += 1.0;
            InvokeDriverRecord(nb);

            Assert.IsTrue(nb.HasPoseHistory, "포즈 버퍼 생성");
            Assert.AreEqual(2, nb.PoseSampleCount, "포즈 2 샘플");
            Assert.AreEqual(2, nb.RewindSampleCount, "위치 히스토리도 2 샘플 — ON 에서 얼지 않는다");
        }
    }
}
