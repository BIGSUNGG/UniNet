using System;
using System.Collections.Generic;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;

namespace UniNet.Tests
{
    /// <summary>
    /// R5 — the replication tick is not re-entrant. A hook raised DURING the tick (here the per-connection relevancy hook, the
    /// same place a user callback would run) that calls back into <c>TickReplication</c> is rejected with
    /// <see cref="InvalidOperationException"/> instead of silently rebuilding the tick's scratch and arena slices: the OUTER
    /// tick still completes its send pass, and the guard is released afterwards so later ticks keep working.
    /// </summary>
    public sealed class TickReentrancyGuardTests
    {
        private const ulong ProbeNetId = 0x5EED_0000_0011UL;   // arbitrary scene-shaped id, no collision with scene hashes

        private readonly List<UnityEngine.GameObject> _created = new();   // only GameObjects THIS fixture created
        private NetworkServer _prevServer;
        private NetworkClient _prevClient;

        [SetUp]
        public void SetUp()
        {
            global::UniNet.Generated.__UniNetRegistration.Register();
            _prevServer = UniNetEnvironment.Server;   // preserve ambient globals
            _prevClient = UniNetEnvironment.Client;
        }

        [TearDown]
        public void TearDown()
        {
            UniNetEnvironment.SetServer(_prevServer);
            UniNetEnvironment.SetClient(_prevClient);
            ReenteringRelevancyProbe.Armed = null;   // never leak an armed server into another test
            foreach (var go in _created)
                if (go != null) UnityEngine.Object.DestroyImmediate(go);
            _created.Clear();
        }

        [Test]
        public void 틱_도중_재진입_호출은_예외로_거부되고_바깥_틱은_정상_완료된다()
        {
            var server = new NetworkServer();
            var player = ReplicationTestSupport.RegisterScene<SpawnablePlayer>(server, "r5-tick-reentry-payload");
            _created.Add(player.gameObject);   // its delta is the proof that the outer tick ran to completion
            var probe = new ReenteringRelevancyProbe();
            server.RegisterSceneObject(ProbeNetId, new object[] { probe });

            var ch = new RecordingChannel();
            server.AttachConnection(ch);
            server.OnClientVersionDeclared(ch.UniNetConnId, server.ExpectedProtocolVersion ?? "");   // CON-001 — real clients declare automatically; fake channels must too
            UniNetEnvironment.PumpMain();   // catch-up reaches the probe hook while it is still disarmed
            Assert.AreEqual(0, probe.Attempts, "틱 이전 경로(캐치업)는 재진입을 시도하지 않는다 (가드와 무관)");
            ch.Clear();

            probe.Arm(server);   // the hook now re-enters the very tick it is running inside
            player.Score = 3;
            Assert.DoesNotThrow(() => server.TickReplication(server.SnapshotObjects(), 1.0),
                "재진입 거부 예외는 훅 안에서 처리되고 바깥 틱은 끝까지 실행된다");
            Assert.AreEqual(1, probe.Attempts, "틱 도중 재진입 시도 1회");
            Assert.IsInstanceOf<InvalidOperationException>(probe.LastThrown,
                "재진입은 무예외로 진행되지 않고 InvalidOperationException으로 거부된다");
            Assert.GreaterOrEqual(CountNetId(ch, player.NetId), 1, "바깥 틱은 후보를 정상 전송하며 종료된다");

            probe.Disarm();   // 이후 틱에서는 재진입을 시도하지 않는다
            ch.Clear();
            player.Score = 4;
            Assert.DoesNotThrow(() => server.TickReplication(server.SnapshotObjects(), 2.0),
                "가드가 finally로 해제되어 다음 틱이 동작한다");
            Assert.GreaterOrEqual(CountNetId(ch, player.NetId), 1, "이후 틱도 델타를 전달한다 (가드 해제 증명)");
        }

        private static int CountNetId(RecordingChannel ch, ulong netId)
        {
            int count = 0;
            foreach (var entry in ch.Replicates)
                if (entry.netId == netId) count++;
            return count;
        }

        /// <summary>
        /// R5 probe — a framework-free policy object whose relevancy hook calls back into the tick once, so the guard is
        /// exercised exactly where user code would hit it.
        /// </summary>
        private sealed class ReenteringRelevancyProbe : IUniNetReplicationPolicy
        {
            /// <summary>The server this probe re-enters — null while disarmed (the hook must be inert for catch-up runs).</summary>
            internal static NetworkServer Armed;

            private bool _attempted;   // one attempt only: a missing guard then fails the assertion instead of recursing forever

            internal int Attempts;
            internal Exception LastThrown;

            internal void Arm(NetworkServer server)
            {
                Armed = server;
                Attempts = 0;
                LastThrown = null;
            }

            internal void Disarm() => Armed = null;

            public float NetworkPriority => 1f;
            public float NetworkUpdateFrequencyHz => 0f;
            public UniNet.Core.Delivery NetworkReplicationDelivery => UniNet.Core.Delivery.ReliableOrdered;
            public float NetworkCullDistance => 0f;   // never distance-culled — the hook below is the only decision that matters here
            public bool IsNetworkDormant => false;

            public bool IsNetworkRelevant(long viewerConnId)
            {
                var server = Armed;
                if (server == null || _attempted) return true;
                _attempted = true;
                Attempts++;
                try
                {
                    server.TickReplication(server.SnapshotObjects(), 1.0);   // must be rejected — the outer tick owns the scratch
                }
                catch (Exception e)
                {
                    LastThrown = e;
                }
                return true;
            }
        }
    }
}
