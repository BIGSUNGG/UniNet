using System;
using System.Collections.Generic;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// UNI-PERF-012 — the DELIVERY pass runs user code too: <c>IsNetworkDormant</c> directly, and <c>IsNetworkRelevant</c> /
    /// <c>NetworkCullDistance</c> / the spawn pose through <c>IsRelevant</c>. Before the fix both passes shared one try with no
    /// catch, so one throwing hook aborted the whole tick — the object pass's deltas never reached the wire and the tick finally
    /// retired every candidate. A deferral carried in from the previous tick reproduces the fault deterministically every tick,
    /// which is what makes this test stable rather than luck-of-the-order.
    /// </summary>
    public sealed class DeliveryFaultIsolationTests
    {
        private const ulong FaultNetId = 0x5EED_0000_0014UL;

        private readonly List<GameObject> _created = new();
        private NetworkServer _prevServer;

        [SetUp]
        public void SetUp()
        {
            global::UniNet.Generated.__UniNetRegistration.Register();
            _prevServer = UniNetEnvironment.Server;
        }

        [TearDown]
        public void TearDown()
        {
            UniNetEnvironment.SetServer(_prevServer);
            foreach (var go in _created)
                if (go != null) UnityEngine.Object.DestroyImmediate(go);
            _created.Clear();
        }

        [Test]
        public void 전달_패스_훅_예외는_해당_후보만_건너뛰고_같은_틱의_다른_델타와_플러시는_완주한다()
        {
            var server = new NetworkServer { ExpectedProtocolVersion = string.Empty, ReplicationBudgetPerTickBytes = 12 };

            var faultGo = new GameObject("perf012-fault");
            var faultDuo = faultGo.AddComponent<UnreliableDuo>();
            var probe = new FaultingDormancyProbe();
            _created.Add(faultGo);
            server.RegisterSceneObject(FaultNetId, new object[] { probe, faultDuo });

            var healthyGo = new GameObject("perf012-healthy");
            var healthy = healthyGo.AddComponent<UnreliableDuo>();
            healthy.NetworkUpdateFrequencyHz = 0f;   // produce a delta every tick — the budget, not the rate, decides
            healthy.NetworkPriority = 9f;            // tick 1: the healthy delta goes first, so the faulted one is deferred
            _created.Add(healthyGo);
            server.RegisterSceneObject(healthy.NetId, new object[] { healthy });

            var ch = new RecordingChannel();
            server.AttachConnection(ch);
            server.OnClientVersionDeclared(ch.UniNetConnId, server.ExpectedProtocolVersion);
            UniNetEnvironment.PumpMain();   // catch-up runs while the probe is still disarmed
            ch.Clear();

            // tick 1 — the faulted object's delta is produced and DEFERRED (budget 12 fits exactly one 8-byte delta).
            faultDuo.FieldA = 7; faultDuo.FieldB = 7;
            healthy.FieldA = 7; healthy.FieldB = 7;
            server.TickReplication(server.SnapshotObjects(), 1.0);
            Assert.AreEqual(1, server.DeferredSendCount, "전제: 예산을 넘긴 후보가 다음 틱으로 연기되어야 한다");
            Assert.AreEqual(0, CountNetId(ch, FaultNetId), "전제: 연기된 후보는 그 틱에 전송되지 않는다");

            // tick 2 — the hook now throws. The deferral re-enters the DELIVERY pass (starvation boost puts it first), so the
            // fault lands between the two candidates: everything after it must still be delivered and flushed.
            probe.Armed = true;
            healthy.FieldA = 9; healthy.FieldB = 9;
            ch.Clear();
            Assert.DoesNotThrow(() => server.TickReplication(server.SnapshotObjects(), 2.0),
                "전달 패스의 훅 예외는 후보 단위로 격리되어 틱 전체를 중단하지 않는다");
            Assert.AreEqual(2, probe.Attempts, "전제: 훅이 객체 패스와 전달 패스에서 각각 한 번 던졌다");
            Assert.AreEqual(1, server.VisibilitySkippedCount, "객체 패스의 같은 예외는 가시성 스킵으로 격리된다(대조군)");
            Assert.AreEqual(1, server.DeliverySkippedCount, "전달 패스에서 건너뛴 후보가 카운터에 기록된다");
            Assert.AreEqual(0, CountNetId(ch, FaultNetId), "던진 후보만 건너뛴다");
            Assert.GreaterOrEqual(CountNetId(ch, healthy.NetId), 1, "예외 후보 뒤의 정상 후보는 같은 틱에서 계속 전송된다");
            Assert.GreaterOrEqual(ch.Batches.Count, 1, "틱 꼬리의 배치 플러시도 완주한다");
            Assert.AreEqual(0, server.DeferredSendCount,
                "건너뛴 후보는 큐에 남지 않는다 — 재시도는 스냅샷 되돌림으로 수렴해 다음 틱에 같은 델타를 다시 만든다(PERF-013)");

            // tick 3 — the fault clears: the object resumes on its next change (deltas carry absolute values, not a replay).
            probe.Armed = false;
            faultDuo.FieldA = 11; faultDuo.FieldB = 11;
            ch.Clear();
            Assert.DoesNotThrow(() => server.TickReplication(server.SnapshotObjects(), 3.0));
            Assert.AreEqual(1, server.DeliverySkippedCount, "예외가 사라진 틱은 더 이상 스킵하지 않는다");
            Assert.GreaterOrEqual(CountNetId(ch, FaultNetId), 1, "예외 해소 후 다음 변경은 정상 전송된다");
        }

        private static int CountNetId(RecordingChannel ch, ulong netId)
        {
            int count = 0;
            foreach (var entry in ch.Replicates)
                if (entry.netId == netId) count++;
            return count;
        }

        /// <summary>Framework-free policy whose dormancy hook throws while armed — the delivery pass reads it per candidate.</summary>
        private sealed class FaultingDormancyProbe : IUniNetReplicationPolicy
        {
            internal bool Armed;
            internal int Attempts;

            public float NetworkPriority => 1f;
            public float NetworkUpdateFrequencyHz => 0f;
            public UniNet.Core.Delivery NetworkReplicationDelivery => UniNet.Core.Delivery.ReliableOrdered;
            public float NetworkCullDistance => 0f;

            public bool IsNetworkDormant
            {
                get
                {
                    if (!Armed) return false;
                    Attempts++;
                    throw new InvalidOperationException("PERF-012 probe fault (user dormancy hook)");
                }
            }

            public bool IsNetworkRelevant(long viewerConnId) => true;
        }
    }
}
