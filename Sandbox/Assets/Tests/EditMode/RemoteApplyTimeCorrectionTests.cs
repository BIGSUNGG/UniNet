using System;
using System.Reflection;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// F04 — opt-in remote apply-time correction. A state that arrives now was produced one-way delay ago, so with
    /// <see cref="UniNetTime.CorrectRemoteApplyTime"/> on, a remote sample is buffered at
    /// <c>now − clamp(RTT/2, 0, cap)</c> instead of the arrival reading. Covered: the clamp policy (min 0, default max
    /// 0.25 s, disabled cap, unknown/NaN RTT), the exact option-off invariance (the apply time is the arrival reading,
    /// bit for bit — the pre-F04 behavior), the renderer value on both sides of the switch, that the F05 stamped axis is
    /// never corrected (double subtraction), and that authority/owner instances never enter a corrected timeline.
    /// </summary>
    public sealed class RemoteApplyTimeCorrectionTests
    {
        private static readonly BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Instance;
        private static readonly Func<double> OriginalClock = UniNetTime.LocalClock;
        private static readonly Func<double> OriginalRtt = UniNetTime.RoundTripMilliseconds;

        private double _clock;
        private double _rttMs;

        [SetUp]
        public void SetUp()
        {
            global::UniNet.Generated.__UniNetRegistration.Register();   // delta production/apply registration (same premise as the other regression tests)
            _clock = 1000.0;   // arbitrary non-zero start — far from the monotonicity guard's initial state
            _rttMs = 100.0;    // 100 ms RTT → a 0.05 s one-way correction
            UniNetTime.Reset();
            UniNetSnapshotClock.Reset();
            UniNetTime.LocalClock = () => _clock;
            UniNetTime.RoundTripMilliseconds = () => _rttMs;
            UniNetTime.CorrectRemoteApplyTime = false;
            UniNetTime.MaxRemoteApplyCorrectionSeconds = UniNetTime.DefaultMaxRemoteApplyCorrectionSeconds;
        }

        [TearDown]
        public void TearDown()
        {
            UniNetTime.CorrectRemoteApplyTime = false;
            UniNetTime.MaxRemoteApplyCorrectionSeconds = UniNetTime.DefaultMaxRemoteApplyCorrectionSeconds;
            UniNetTime.RoundTripMilliseconds = OriginalRtt;   // the options live outside Reset() — restore them here
            UniNetTime.LocalClock = OriginalClock;
            UniNetTime.Reset();
            UniNetSnapshotClock.Reset();
            UniNetEnvironment.SetClient(null);
            UniNetEnvironment.SetServer(null);
            foreach (var nt in UnityEngine.Object.FindObjectsByType<NetworkTransform>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                UnityEngine.Object.DestroyImmediate(nt.gameObject);
        }

        // ---- clamp policy: the pure function ----

        [Test]
        public void 옵션이_꺼져_있으면_보정은_0이고_적용_시각은_도착_시각_그대로다()
        {
            Assert.IsFalse(UniNetTime.CorrectRemoteApplyTime, "F04 는 기본 off 여야 한다 (와이어·타이밍 불변의 전제)");
            Assert.AreEqual(0.0, UniNetTime.RemoteApplyCorrectionSeconds, "off 인데 보정이 계산됐다");
            Assert.AreEqual(_clock, UniNetTime.RemoteApplyTime(_clock), "off 경로는 산술 없이 입력을 그대로 돌려줘야 한다");
        }

        [Test]
        public void 옵션을_켜면_적용_시각은_도착_시각_빼기_RTT_반값이다()
        {
            UniNetTime.CorrectRemoteApplyTime = true;

            Assert.AreEqual(0.05, UniNetTime.RemoteApplyCorrectionSeconds, 1e-12);
            Assert.AreEqual(999.95, UniNetTime.RemoteApplyTime(1000.0), 1e-12);

            _rttMs = 20.0;   // the source is read per call, not cached at toggle time
            Assert.AreEqual(0.01, UniNetTime.RemoteApplyCorrectionSeconds, 1e-12);
        }

        [Test]
        public void 보정은_상한으로_클램프되고_상한_0_은_보정을_끈다()
        {
            UniNetTime.CorrectRemoteApplyTime = true;

            _rttMs = 500.0;    // exactly the default cap (0.25 s one-way = 500 ms RTT)
            Assert.AreEqual(0.25, UniNetTime.RemoteApplyCorrectionSeconds, 1e-12);

            _rttMs = 5000.0;   // a stale/bogus sample can shift an apply time by the cap only
            Assert.AreEqual(0.25, UniNetTime.RemoteApplyCorrectionSeconds, 1e-12);

            UniNetTime.MaxRemoteApplyCorrectionSeconds = 0.1;
            Assert.AreEqual(0.1, UniNetTime.RemoteApplyCorrectionSeconds, 1e-12);

            UniNetTime.MaxRemoteApplyCorrectionSeconds = 0.0;   // 0 = disabled, min clamp wins
            Assert.AreEqual(0.0, UniNetTime.RemoteApplyCorrectionSeconds, "상한 0 은 보정을 꺼야 한다");
        }

        [Test]
        public void RTT_미확인_음수_NaN_이면_보정은_0이다()
        {
            UniNetTime.CorrectRemoteApplyTime = true;

            _rttMs = -1.0;   // NetworkClient.RoundTripTimeMs 의 첫 왕복 전 센티널
            Assert.AreEqual(0.0, UniNetTime.RemoteApplyCorrectionSeconds, "음수 RTT 는 최소 0 으로 클램프돼야 한다");

            _rttMs = -30.0;
            Assert.AreEqual(0.0, UniNetTime.RemoteApplyCorrectionSeconds);

            _rttMs = double.NaN;
            Assert.AreEqual(0.0, UniNetTime.RemoteApplyCorrectionSeconds, "NaN RTT 는 보정 없음이어야 한다");

            _rttMs = double.PositiveInfinity;
            Assert.AreEqual(0.0, UniNetTime.RemoteApplyCorrectionSeconds);
        }

        [Test]
        public void 보정된_적용_시각은_0_아래로_내려가지_않는다()
        {
            UniNetTime.CorrectRemoteApplyTime = true;

            Assert.AreEqual(0.0, UniNetTime.RemoteApplyTime(0.02), 1e-12, "시계 원점 이전 시각을 만들면 안 된다");
            Assert.AreEqual(0.0, UniNetTime.RemoteApplyTime(0.0), 1e-12);
            Assert.AreEqual(0.03, UniNetTime.RemoteApplyTime(0.08), 1e-12);
        }

        // ---- renderer: the two sides of the switch, numerically ----

        [Test]
        public void 보정이_꺼지면_원격_샘플은_도착_시각_축_그대로_보간된다()
        {
            var nt = NewRemote();
            nt.InterpolationDelay = 0.03f;   // pins EffectiveInterpolationDelay to its floor → the render time below is exact
            nt.SnapThreshold = 10f;          // this test measures the interpolation value, not the teleport rule

            Sample(nt, 0f, 0f, 0f, double.NaN, 0.10);   // arrival axis: buffered at 1000.00, clock → 1000.10
            Sample(nt, 2f, 2f, 2f, double.NaN, 0.00);   // buffered at 1000.10

            InvokeUpdate(nt);   // render at 1000.10 − 0.03 = 1000.07 → 70 % of the way → 1.4

            Assert.AreEqual(1.4f, nt.transform.position.x, 0.02f, "off 경로는 F04 이전 도착시간축 값과 같아야 한다");
        }

        [Test]
        public void 보정이_켜지면_원격_샘플은_RTT_반값_앞선_시각으로_보간된다()
        {
            var nt = NewRemote();
            nt.InterpolationDelay = 0.03f;
            nt.SnapThreshold = 10f;
            UniNetTime.CorrectRemoteApplyTime = true;   // RTT 100 ms → 0.05 s

            Sample(nt, 0f, 0f, 0f, double.NaN, 0.10);   // buffered at 999.95, clock → 1000.10
            Sample(nt, 2f, 2f, 2f, double.NaN, 0.00);   // buffered at 1000.05

            InvokeUpdate(nt);   // render at 1000.07 — past the newest sample (1000.05) → holds 2.0

            Assert.AreEqual(2.0f, nt.transform.position.x, 0.02f,
                "보정이 걸리면 최신 샘플이 한 왕복 반만큼 과거로 밀려 렌더 시각이 그 뒤에 있다");
        }

        [Test]
        public void F05_스탬프_축은_보정하지_않는다()
        {
            var nt = NewRemote();
            nt.InterpolationDelay = 0.03f;
            nt.SnapThreshold = 10f;
            UniNetTime.CorrectRemoteApplyTime = true;   // would subtract 0.05 — a stamped sample must ignore it

            Sample(nt, 0f, 0f, 0f, 1000.00, 0.10);   // server stamp axis: buffered at 1000.00, clock → 1000.10
            Sample(nt, 2f, 2f, 2f, 1000.20, 0.00);   // buffered at 1000.20

            InvokeUpdate(nt);   // render at 1000.07 → 35 % of the stamp interval → 0.7 (a corrected axis would give 1.2)

            Assert.AreEqual(0.7f, nt.transform.position.x, 0.02f,
                "스탬프는 이미 송신 시각이다 — 보정하면 편도 지연을 두 번 빼게 된다");
        }

        // ---- authority / predicting owner are excluded ----

        [Test]
        public void 소유자_인스턴스는_보정_경로를_지나지_않는다()
        {
            UniNetTime.CorrectRemoteApplyTime = true;
            var nt = NewOwner();   // local conn 1 owns this object → the predicting owner

            Sample(nt, 5f, 5f, 5f, double.NaN, 0.10);

            Assert.AreEqual(0, BufferedCount(nt), "소유자 상태는 ack 재조정 경로다 — 보정 타임라인에 들어가면 안 된다 (ADR-0038)");
            Assert.AreEqual(0.0, LastSampleAt(nt), "소유자는 원격 도착 페이싱을 시작하지 않는다");
        }

        [Test]
        public void 권한_인스턴스는_보정_경로를_지나지_않는다()
        {
            UniNetTime.CorrectRemoteApplyTime = true;
            var nt = NewAuthority();

            Sample(nt, 5f, 5f, 5f, double.NaN, 0.10);

            Assert.AreEqual(0, BufferedCount(nt), "서버 권한은 자기 transform 을 샘플링한다 — 원격 버퍼를 만들지 않는다");
            Assert.AreEqual(0.0, LastSampleAt(nt));
        }

        // ---- helpers ----

        private NetworkTransform NewRemote()
        {
            var go = new GameObject("f04-remote");
            var nt = go.AddComponent<NetworkTransform>();
            var client = new NetworkClient();
            client.SetLocalConnId(1);
            client.ApplyOwner(nt.NetId, 2);   // owner = conn 2 → this instance is a remote viewer
            UniNetEnvironment.SetClient(client);
            typeof(NetworkBehaviour).GetMethod("MarkClientRegistered", Flags).Invoke(nt, null);
            return nt;
        }

        private NetworkTransform NewOwner()
        {
            var go = new GameObject("f04-owner");
            var nt = go.AddComponent<NetworkTransform>();
            var client = new NetworkClient();
            client.SetLocalConnId(1);
            client.ApplyOwner(nt.NetId, 1);   // owner = this connection → the predicting owner
            UniNetEnvironment.SetClient(client);
            typeof(NetworkBehaviour).GetMethod("MarkClientRegistered", Flags).Invoke(nt, null);
            return nt;
        }

        private NetworkTransform NewAuthority()
        {
            var go = new GameObject("f04-authority");
            var nt = go.AddComponent<NetworkTransform>();
            UniNetEnvironment.SetServer(new NetworkServer());
            typeof(NetworkBehaviour).GetField("_registeredServerGen", Flags).SetValue(nt, NetworkServer.Generation);
            return nt;
        }

        private void Sample(NetworkTransform nt, float x, float y, float z, double stamp, double arrivalAdvance)
        {
            Set(nt, "_px", x);
            Set(nt, "_py", y);
            Set(nt, "_pz", z);
            double previous = double.IsNaN(stamp)
                ? UniNetSnapshotClock.NoStamp
                : UniNetSnapshotClock.Push(stamp);
            try
            {
                Notify(nt, "OnNetXChanged");
                Notify(nt, "OnNetYChanged");
                Notify(nt, "OnNetZChanged");
            }
            finally { UniNetSnapshotClock.Pop(previous); }
            _clock += arrivalAdvance;
        }

        private static double LastSampleAt(NetworkTransform nt)
            => (double)typeof(NetworkTransform).GetField("_lastSampleAt", Flags).GetValue(nt);

        private static int BufferedCount(NetworkTransform nt)
            => ((SnapshotBuffer<float>)typeof(NetworkTransform).GetField("_bufX", Flags).GetValue(nt)).SampleCount;

        private static void Notify(NetworkTransform nt, string method)
            => typeof(NetworkTransform).GetMethod(method, Flags).Invoke(nt, new object[] { 0f });

        private static void Set(NetworkTransform nt, string field, float value)
            => typeof(NetworkTransform).GetField(field, Flags).SetValue(nt, value);

        private static void InvokeUpdate(NetworkTransform nt)
            => typeof(NetworkTransform).GetMethod("Update", Flags).Invoke(nt, null);
    }
}
