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

        [SetUp]
        public void CaptureOptions()
        {
            _previousServer = UniNetEnvironment.Server;
            _prevEnabled = UniNetHitboxHistory.Options.Enabled;
            _prevDepth = UniNetHitboxHistory.Options.Depth;
            _prevInterval = UniNetHitboxHistory.Options.SampleIntervalSeconds;
            _prevMaxObjects = UniNetHitboxHistory.Options.MaxObjects;
            _prevMaxRewind = UniNetHitboxHistory.Options.MaxRewindSeconds;
        }

        [TearDown]
        public void Restore()
        {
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
            Assert.AreEqual(0.25, options.MaxRewindSeconds, 1e-12);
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
            Assert.AreEqual(0, a.RewindSampleCount, "포즈 경로는 레거시 버퍼를 쓰지 않는다");
            Assert.AreEqual(0, b.RewindSampleCount, "포즈 경로는 레거시 버퍼를 쓰지 않는다");
        }
    }
}
