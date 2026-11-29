using System;
using System.Reflection;
using MessageProtocol.Serialize;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// F05 — snapshot tick stamp: the server appends one 8-byte time stamp to every replication batch, the generated
    /// wire-13 decoder publishes it through <see cref="UniNetSnapshotClock"/> for the apply loop, and
    /// <see cref="NetworkTransform"/> buffers remote samples on that server axis instead of the arrival clock.
    /// Both halves are covered: the sender's byte-exact trailer, the decoder's ambient-scope contract (with and
    /// without the trailer), and the renderer's interpolation value — including the option-off path, which must stay
    /// numerically identical to the pre-F05 arrival-axis behavior.
    /// </summary>
    public sealed class SnapshotTickStampTests
    {
        private static readonly BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Instance;
        private static readonly Func<double> OriginalClock = UniNetTime.LocalClock;

        private double _clock;

        [SetUp]
        public void SetUp()
        {
            global::UniNet.Generated.__UniNetRegistration.Register();   // 델타 생산·적용 등록 (다른 회귀 테스트와 동일한 전제)
            _clock = 1000.0;   // arbitrary non-zero start — far from the monotonicity guard's initial state
            UniNetTime.Reset();
            UniNetSnapshotClock.Reset();
            UniNetTime.LocalClock = () => _clock;
        }

        [TearDown]
        public void TearDown()
        {
            UniNetTime.LocalClock = OriginalClock;
            UniNetTime.Reset();
            UniNetSnapshotClock.Reset();
            UniNetEnvironment.SetClient(null);
            foreach (var nt in UnityEngine.Object.FindObjectsByType<NetworkTransform>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                UnityEngine.Object.DestroyImmediate(nt.gameObject);
        }

        // ---- sender: the trailer itself ----

        private static RecordingChannel AttachedChannel(NetworkServer server)
        {
            var ch = new RecordingChannel();
            server.AttachConnection(ch);
            server.OnClientVersionDeclared(ch.UniNetConnId, server.ExpectedProtocolVersion ?? "");
            UniNetEnvironment.PumpMain();
            ch.Clear();
            return ch;
        }

        [Test]
        public void 스탬프_옵션을_켜면_배치마다_서버_시각_8바이트가_덧붙는다()
        {
            var server = new NetworkServer();
            var player = ReplicationTestSupport.RegisterScene<SpawnablePlayer>(server, "f05-stamp-on");
            var ch = AttachedChannel(server);

            player.Score = 2;   // SpawnablePlayer.Score 기본값이 1이다 — 같은 값 대입은 델타를 만들지 않는다
            server.TickReplication(server.SnapshotObjects(), 1.0);
            int plainLength = ch.BatchBlobs[0].Length;

            ch.Clear();
            server.StampSnapshotTime = true;
            player.Score = 3;
            _clock += 0.05;   // 서버 틱 간격 — 같은 시각(time)에 두 번 틱하면 갱신 주기 게이트(NetworkUpdateFrequencyHz)에 걸린다
            server.TickReplication(server.SnapshotObjects(), 1.1);

            var blob = ch.BatchBlobs[0];
            Assert.AreEqual(plainLength + 8, blob.Length, "스탬프는 배치당 8바이트다 (엔트리마다가 아니다 — 엔트리 1개짜리 배치로 확인)");
            var trailer = new MessageBufferReader(new ReadOnlySpan<byte>(blob, blob.Length - 8, 8));
            Assert.AreEqual(_clock, trailer.ReadDouble(), 1e-9, "트레일러 값은 서버 시각(UniNetTime.Now)이다");
        }

        [Test]
        public void 스탬프_옵션이_꺼져_있으면_배치에_트레일러가_없다()
        {
            var server = new NetworkServer { StampSnapshotTime = false };
            var player = ReplicationTestSupport.RegisterScene<SpawnablePlayer>(server, "f05-stamp-off");
            var ch = AttachedChannel(server);

            player.Score = 3;
            server.TickReplication(server.SnapshotObjects(), 1.0);

            var blob = ch.BatchBlobs[0];
            int expected = 2 + 8 + 1 + 4 + 4 + ch.Batches[0].entries[0].payload.Length;   // count + one entry header + payload — nothing else
            Assert.AreEqual(expected, blob.Length, "기본값(off)에서는 기존 와이어와 바이트 단위로 동일하다");
        }

        // ---- receiver: ambient scope around the apply loop ----

        private const int SyntheticMethodId = 987654321;
        private const int SyntheticMethodIdNoStamp = 987654322;

        private static byte[] Batch(ulong netId, int methodId, double stamp)
        {
            var w = MessageBufferWriter.Create();
            try
            {
                w.WriteUInt16(1);
                w.WriteUInt64(netId);
                w.WriteByte(0);
                w.WriteInt32(methodId);
                w.WriteInt32(1);
                w.WriteBytes(new byte[] { 7 });
                if (!double.IsNaN(stamp)) w.WriteDouble(stamp);   // F05 — optional trailer, exactly as NetworkServer.FlushBatch writes it
                return w.ToArray();
            }
            finally { w.Dispose(); }
        }

        private static ulong RegisteredClientObject()
        {
            var client = new NetworkClient();
            client.SetLocalConnId(1);
            UniNetEnvironment.SetClient(client);
            const ulong netId = 4242;
            client.Register(netId, new object[] { new object() });
            return netId;
        }

        [Test]
        public void 스탬프가_실린_배치_적용_중에는_서버_시각이_노출된다()
        {
            ulong netId = RegisteredClientObject();
            double seen = 0;
            bool present = false;
            int calls = 0;
            UniNetBatchRegistry.Register(SyntheticMethodId, (object o, ref MessageBufferReader r) =>
            {
                calls++;
                seen = UniNetSnapshotClock.Current;
                present = UniNetSnapshotClock.IsPresent;
            });

            global::UniNet.Generated.UniNetClientHub.__ReplicateBatch_Requested(1, Batch(netId, SyntheticMethodId, 1234.5));
            UniNetEnvironment.PumpMain();

            Assert.AreEqual(1, calls, "엔트리가 적용됐다");
            Assert.IsTrue(present, "적용 중에는 스탬프가 존재한다");
            Assert.AreEqual(1234.5, seen, 1e-9, "노티파이는 서버 송신 시각을 관찰한다 (도착 시간이 아니다)");
            Assert.IsFalse(UniNetSnapshotClock.IsPresent, "적용이 끝나면 앰비언트 시각은 원복된다 (누수 없음)");
        }

        [Test]
        public void 트레일러가_없는_배치는_앰비언트_시각이_없다()
        {
            ulong netId = RegisteredClientObject();
            int calls = 0;
            bool everPresent = false;
            UniNetBatchRegistry.Register(SyntheticMethodIdNoStamp, (object o, ref MessageBufferReader r) =>
            {
                calls++;
                everPresent |= UniNetSnapshotClock.IsPresent;
            });

            global::UniNet.Generated.UniNetClientHub.__ReplicateBatch_Requested(1, Batch(netId, SyntheticMethodIdNoStamp, double.NaN));
            UniNetEnvironment.PumpMain();

            Assert.AreEqual(1, calls, "옛 서버(트레일러 없음)의 배치도 그대로 적용된다");
            Assert.IsFalse(everPresent, "트레일러가 없으면 스탬프 없음 → 수신자는 도착시간 축으로 폴백한다");
        }

        [Test]
        public void 앰비언트_시각은_중첩_적용에서_바깥_값으로_복원된다()
        {
            double outer = UniNetSnapshotClock.Push(10.0);
            Assert.AreEqual(10.0, UniNetSnapshotClock.Current, 1e-9);
            double inner = UniNetSnapshotClock.Push(20.0);
            Assert.AreEqual(20.0, UniNetSnapshotClock.Current, 1e-9);
            UniNetSnapshotClock.Pop(inner);
            Assert.AreEqual(10.0, UniNetSnapshotClock.Current, 1e-9, "안쪽 적용이 끝나면 바깥 스탬프가 복원된다");
            UniNetSnapshotClock.Pop(outer);
            Assert.IsFalse(UniNetSnapshotClock.IsPresent, "바깥 적용이 끝나면 스탬프 없음으로 돌아간다");
        }

        // ---- renderer: the stamped axis ----

        private NetworkTransform NewRemote()
        {
            var go = new GameObject("f05-remote");
            var nt = go.AddComponent<NetworkTransform>();
            var client = new NetworkClient();
            client.SetLocalConnId(1);
            client.ApplyOwner(nt.NetId, 2);   // owner = conn 2 → this instance is a remote viewer
            UniNetEnvironment.SetClient(client);
            typeof(NetworkBehaviour).GetMethod("MarkClientRegistered", Flags).Invoke(nt, null);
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

        private static void Notify(NetworkTransform nt, string method)
            => typeof(NetworkTransform).GetMethod(method, Flags).Invoke(nt, new object[] { 0f });

        private static void Set(NetworkTransform nt, string field, float value)
            => typeof(NetworkTransform).GetField(field, Flags).SetValue(nt, value);

        private static void InvokeUpdate(NetworkTransform nt)
            => typeof(NetworkTransform).GetMethod("Update", Flags).Invoke(nt, null);

        [Test]
        public void 스탬프_축에서_두_스냅샷_사이_값을_보간한다()
        {
            var nt = NewRemote();
            nt.InterpolationDelay = 0.03f;   // pins EffectiveInterpolationDelay to its floor → the render time below is exact
            nt.SnapThreshold = 10f;          // this test measures the buffer's interpolation value, not the teleport rule

            // stamps 0.10s apart, arrivals only 0.02s apart: an arrival-axis renderer would already be past its newest
            // sample and hold 2.0, so the value below can only come from the stamped axis.
            Sample(nt, 0f, 0f, 0f, 1000.00, 0.0);
            Sample(nt, 2f, 2f, 2f, 1000.10, 0.02);

            _clock = 1000.08;   // renderTime = 1000.08 − 0.03 = 1000.05 = the middle of the stamped interval
            InvokeUpdate(nt);

            Assert.AreEqual(1.0f, nt.transform.position.x, 0.02f, "스탬프 축의 중간값 — 도착시간 축이었다면 최신값(2)을 유지했다");
            Assert.AreEqual(1.0f, nt.transform.position.y, 0.02f);
            Assert.AreEqual(1.0f, nt.transform.position.z, 0.02f);
        }

        [Test]
        public void 스탬프_축에서_임계_초과_이동은_보간없이_스냅한다()
        {
            var nt = NewRemote();
            nt.SnapThreshold = 0.5f;
            nt.InterpolationDelay = 0.03f;

            double stamp = 1000.0;
            for (int i = 0; i < 10; i++, stamp += 1.0 / 60.0)
                Sample(nt, i * 0.1f, 0.5f, 0f, stamp, 1.0 / 60.0);

            // teleport far — a 20u jump is far beyond max(SnapThreshold, 3× the displacement EMA)
            Sample(nt, 20f, 0.5f, 20f, stamp, 1.0 / 60.0);
            _clock = stamp + 0.03;
            InvokeUpdate(nt);

            Assert.AreEqual(20f, nt.transform.position.x, 0.01f, "텔레포트는 스탬프 축에서도 스냅한다");
            Assert.AreEqual(20f, nt.transform.position.z, 0.01f);
        }

        [Test]
        public void 스냅샷이_유실되어도_보간은_유한값을_유지한다()
        {
            var nt = NewRemote();
            nt.InterpolationDelay = 0.03f;
            nt.SnapThreshold = 10f;   // the 0→1→3 walk is not a teleport; loss safety is what this test measures
            Sample(nt, 0f, 0f, 0f, 1000.00, 0.0);
            Sample(nt, 1f, 0f, 0f, 1000.10, 0.10);
            // 1000.20 never arrives (loss) — the buffer holds a gap, not a hole
            Sample(nt, 3f, 0f, 0f, 1000.30, 0.10);

            _clock = 1000.25;   // renderTime = 1000.22 → inside the 0.10–0.30 gap
            InvokeUpdate(nt);

            float x = nt.transform.position.x;
            Assert.IsTrue(float.IsFinite(x), "유실 구간에서도 렌더 값은 유한하다");
            Assert.Greater(x, 1f, "이전 샘플보다 앞으로 진행한다");
            Assert.Less(x, 3f, "최신 샘플을 넘어서지 않는다");
        }

        [Test]
        public void 스탬프가_없으면_도착시간_축_보간이_그대로다()
        {
            var nt = NewRemote();
            nt.InterpolationDelay = 0.03f;   // pins the effective delay to its floor → renderTime = Now − 0.03
            nt.SnapThreshold = 10f;          // option-off path check — keep the buffer from clearing on the test's own step size

            // arrivals 1000.00 / 1000.10, clock stays 1000.10, renderTime 1000.07 → α = 0.7 between the two ARRIVAL times
            Sample(nt, 0f, 0f, 0f, double.NaN, 0.10);
            Sample(nt, 2f, 2f, 2f, double.NaN, 0.0);

            InvokeUpdate(nt);

            Assert.AreEqual(1.4f, nt.transform.position.x, 0.02f, "옵션 off — 기존 도착시간 보간 그대로 (동작 불변)");
        }

        [Test]
        public void 축이_바뀌면_이전_축_샘플을_버리고_스냅한다()
        {
            var nt = NewRemote();
            nt.InterpolationDelay = 0.03f;

            Sample(nt, 0f, 0f, 0f, double.NaN, 0.0);
            Sample(nt, 2f, 2f, 2f, double.NaN, 0.10);

            // the server turns stamping on mid-session: the new samples live on a different axis, so the mixed buffer
            // must be dropped instead of lerping across a bogus interval.
            Sample(nt, 5f, 5f, 5f, 5.0, 0.02);

            _clock = 1000.12;
            InvokeUpdate(nt);

            Assert.AreEqual(5f, nt.transform.position.x, 0.01f, "축 전환 = 스냅 (이전 축 샘플과 섞어 보간하지 않는다)");
        }

        [Test]
        public void 축이_바뀌면_이전_축의_도착_간격_EMA도_버린다()
        {
            var nt = NewRemote();

            // Sparse arrival-axis samples push the adaptive gap EMA to the 0.12 s cap.
            for (int i = 0; i < 20; i++) Sample(nt, i, 0f, 0f, double.NaN, 0.12);
            Assert.Greater(nt.EffectiveInterpolationDelay, 0.10f, "전제: 도착 축 간격이 지연 상한까지 올라갔다");

            Sample(nt, 20f, 0f, 0f, 1.0, 0.02);   // the server turns stamping on mid-session

            Assert.Less(nt.EffectiveInterpolationDelay, 0.05f,
                "새 축의 첫 샘플은 이전 축의 도착 간격을 물려받지 않는다 (0.03 s 바닥에서 다시 측정)");
        }

        [Test]
        public void 원격_회전_보간도_스탬프_축을_쓴다()
        {
            var nt = NewRemote();
            nt.SyncRotation = true;
            nt.InterpolationDelay = 0.03f;

            PushRotation(nt, Quaternion.identity, 1000.00);
            PushRotation(nt, Quaternion.Euler(0f, 90f, 0f), 1000.10);

            _clock = 1000.08;   // renderTime 1000.05 → halfway between the two quaternions
            InvokeUpdate(nt);

            float yaw = nt.transform.rotation.eulerAngles.y;
            Assert.Greater(yaw, 30f, "두 사분면 사이를 Slerp한다 (도착시간 축이면 90°까지 튀었다)");
            Assert.Less(yaw, 60f);
        }

        /// <summary>Delivers one rotation delta the way the generated apply path does, then consumes it in Update.</summary>
        private void PushRotation(NetworkTransform nt, Quaternion value, double stamp)
        {
            Set(nt, "_rx", value.x);
            Set(nt, "_ry", value.y);
            Set(nt, "_rz", value.z);
            Set(nt, "_rw", value.w);
            double previous = UniNetSnapshotClock.Push(stamp);
            try
            {
                Notify(nt, "OnNetRotComponentChanged");
                InvokeUpdate(nt);   // BufferPendingRotation runs at the head of Update, inside this scope
            }
            finally { UniNetSnapshotClock.Pop(previous); }
        }
    }
}
