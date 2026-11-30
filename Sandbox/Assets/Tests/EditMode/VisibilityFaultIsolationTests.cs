using System;
using System.Collections.Generic;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// UNI-PERF-011 — a user visibility/dormancy hook fault must skip only that object for the tick. Before the fix the
    /// exception escaped the object loop and aborted the WHOLE replication tick every frame, so one bad object silently
    /// froze replication for every other object.
    /// </summary>
    public sealed class VisibilityFaultIsolationTests
    {
        private const ulong FaultNetId = 0x5EED_0000_0012UL;
        private const ulong HealthyNetId = 0x5EED_0000_0013UL;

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
        public void 가시성_훅_예외는_해당_객체만_건너뛰고_같은_틱의_다른_객체_복제는_계속된다()
        {
            var server = new NetworkServer { ExpectedProtocolVersion = string.Empty };
            UniNetEnvironment.SetServer(server);

            var faultGo = new GameObject("perf011-fault");
            var faultPlayer = faultGo.AddComponent<SpawnablePlayer>();
            var probe = new FaultingRelevancyProbe();
            _created.Add(faultGo);
            server.RegisterSceneObject(FaultNetId, new object[] { probe, faultPlayer });

            var healthyGo = new GameObject("perf011-healthy");
            var healthy = healthyGo.AddComponent<SpawnablePlayer>();
            _created.Add(healthyGo);
            server.RegisterSceneObject(HealthyNetId, new object[] { healthy });

            var ch = new RecordingChannel();
            server.AttachConnection(ch);
            UniNetEnvironment.PumpMain();   // catch-up runs while the probe is disarmed

            probe.Armed = true;
            healthy.Score = 3;
            Assert.DoesNotThrow(() => server.TickReplication(server.SnapshotObjects(), 1.0),
                "훅 예외는 객체 단위로 격리되어 틱 전체를 중단하지 않는다");
            Assert.AreEqual(1, probe.Attempts, "전제: 문제 객체의 가시성 훅이 실제로 던졌다");
            Assert.AreEqual(1, server.VisibilitySkippedCount, "건너뛴 객체가 카운터에 기록된다");
            Assert.GreaterOrEqual(CountNetId(ch, HealthyNetId), 1,
                "예외 객체 뒤의 정상 객체는 같은 틱에서 계속 복제된다");

            probe.Armed = false;   // fault is transient — the next tick retries the object
            ch.Clear();
            healthy.Score = 4;
            Assert.DoesNotThrow(() => server.TickReplication(server.SnapshotObjects(), 2.0));
            Assert.GreaterOrEqual(CountNetId(ch, HealthyNetId), 1, "예외 해소 후 다음 틱도 정상 전송된다");
        }

        private static int CountNetId(RecordingChannel ch, ulong netId)
        {
            int count = 0;
            foreach (var entry in ch.Replicates)
                if (entry.netId == netId) count++;
            return count;
        }

        /// <summary>Framework-free policy whose relevancy hook throws while armed — the exact shape of a user hook fault.</summary>
        private sealed class FaultingRelevancyProbe : IUniNetReplicationPolicy
        {
            internal bool Armed;
            internal int Attempts;

            public float NetworkPriority => 1f;
            public float NetworkUpdateFrequencyHz => 0f;
            public UniNet.Core.Delivery NetworkReplicationDelivery => UniNet.Core.Delivery.ReliableOrdered;
            public float NetworkCullDistance => 0f;
            public bool IsNetworkDormant => false;

            public bool IsNetworkRelevant(long viewerConnId)
            {
                if (!Armed) return true;
                Attempts++;
                throw new InvalidOperationException("PERF-011 probe fault (user relevancy hook)");
            }
        }
    }
}
