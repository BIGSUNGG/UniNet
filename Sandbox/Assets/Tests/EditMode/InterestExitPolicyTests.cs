using System.Collections.Generic;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// F02b — interest exit policy. Keep (default) leaves the pre-F02b behavior untouched: the client keeps the frozen
    /// instance and the server sends nothing extra on exit. Hide sends a hide signal (wire 16) to that connection only,
    /// stops replication, and restores the object on re-entry (show before the relevance baseline). The connection's
    /// own object is never hidden (ownership exception).
    /// </summary>
    public sealed class InterestExitPolicyTests
    {
        private readonly List<GameObject> _created = new();

        [SetUp]
        public void RegisterGeneratedCode()
        {
            global::UniNet.Generated.__UniNetRegistration.Register();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var go in _created)
                if (go != null) Object.DestroyImmediate(go);
            _created.Clear();
        }

        private (NetworkServer Server, RecordingChannel Channel, SpawnablePlayer Player, ulong NetId) Create(
            InterestExitPolicy policy)
        {
            var server = new NetworkServer();
            server.InterestFilter.ExitPolicy = policy;

            var go = new GameObject("f02b-exit");
            _created.Add(go);
            var player = go.AddComponent<SpawnablePlayer>();
            player.transform.position = Vector3.zero;
            player.NetworkCullDistance = 10f;   // distance cull — the viewer's SetViewerPosition drives relevance
            // Register BEFORE attaching (no connection yet ⇒ owner 0), then release again after approval in case the
            // approval tail adopted the orphan — the ownership exception must not mask the exit path.
            ulong netId = server.RegisterDynamicObject(new object[] { player });

            var ch = new RecordingChannel();
            server.AttachConnection(ch);
            server.OnClientVersionDeclared(ch.UniNetConnId, server.ExpectedProtocolVersion ?? "");
            UniNetEnvironment.PumpMain();
            server.SetOwner(netId, 0);

            server.SetViewerPosition(ch.UniNetConnId, 0f, 0f, 0f);
            server.TickReplication(server.SnapshotObjects(), 0.9);   // entry: dynamic first evaluation sends the spawn baseline
            UniNetEnvironment.PumpMain();
            ch.Clear();
            return (server, ch, player, netId);
        }

        [Test]
        public void 기본_Keep은_이탈해도_숨김신호와_추가전송이_없다()
        {
            var (server, ch, player, netId) = Create(InterestExitPolicy.Keep);

            server.SetViewerPosition(ch.UniNetConnId, 100f, 0f, 0f);
            player.Score = 2;   // a delta that must NOT reach an out-of-interest connection
            server.TickReplication(server.SnapshotObjects(), 1.0);

            Assert.IsFalse(server.IsObjectSpawnedTo(ch.UniNetConnId, netId));
            Assert.AreEqual(0, ch.Visibilities.Count, "Keep — 이탈 시 숨김 신호 없음");
            Assert.AreEqual(0, ch.Destroys.Count, "Keep — 스폰 상태 유지(파괴 없음)");
            Assert.AreEqual(0, ch.Replicates.Count, "Keep — 이탈 후 델타 미전송(기존 동작 불변)");
            Assert.AreEqual(0, ch.Spawns.Count, "Keep — 추가 기준선 없음");
        }

        [Test]
        public void Hide_이탈은_숨김을_한번만_보내고_이후_전송을_멈춘다()
        {
            var (server, ch, player, netId) = Create(InterestExitPolicy.Hide);

            server.SetViewerPosition(ch.UniNetConnId, 100f, 0f, 0f);
            player.Score = 2;
            server.TickReplication(server.SnapshotObjects(), 1.0);

            Assert.AreEqual(1, ch.Visibilities.Count, "Hide — 이탈 시 숨김 1회");
            Assert.AreEqual(netId, ch.Visibilities[0].netId);
            Assert.IsFalse(ch.Visibilities[0].visible);
            Assert.AreEqual(0, ch.Destroys.Count, "Hide — 파괴가 아니라 숨김(스폰 상태 유지)");
            Assert.AreEqual(0, ch.Replicates.Count, "Hide — 이탈 후 델타 미전송");

            player.Score = 3;
            server.TickReplication(server.SnapshotObjects(), 1.1);
            Assert.AreEqual(1, ch.Visibilities.Count, "Hide — 반복 틱에도 숨김 재전송 없음");
            Assert.AreEqual(0, ch.Replicates.Count, "Hide — 계속 미전송");
        }

        [Test]
        public void 재진입은_숨김을_풀고_기준선과_델타를_복구한다()
        {
            var (server, ch, player, netId) = Create(InterestExitPolicy.Hide);

            server.SetViewerPosition(ch.UniNetConnId, 100f, 0f, 0f);
            server.TickReplication(server.SnapshotObjects(), 1.0);
            Assert.AreEqual(1, ch.Visibilities.Count, "전제 — 이탈 숨김 1회");

            server.SetViewerPosition(ch.UniNetConnId, 0f, 0f, 0f);
            player.Score = 7;
            server.TickReplication(server.SnapshotObjects(), 1.1);

            Assert.AreEqual(2, ch.Visibilities.Count, "재진입 — 숨김 해제 신호");
            Assert.IsFalse(ch.Visibilities[0].visible);
            Assert.IsTrue(ch.Visibilities[1].visible);
            Assert.AreEqual(1, ch.Spawns.Count, "재진입 — 기준선 1회 재전송");
            Assert.Greater(ch.Order.IndexOf($"spawn:{netId}"),
                ch.Order.IndexOf($"visibility:{netId}:True"),
                "숨김 해제가 기준선보다 먼저(클라가 보이는 상태로 기준선 적용)");
            Assert.GreaterOrEqual(ch.Replicates.Count, 1, "재진입 후 델타 재개");
        }

        [Test]
        public void 소유_중_오브젝트는_이탈해도_Hide하지_않는다()
        {
            var (server, ch, player, netId) = Create(InterestExitPolicy.Hide);

            Assert.IsTrue(server.SetOwner(netId, ch.UniNetConnId), "전제 — 소유권 부여");
            ch.Clear();

            server.SetViewerPosition(ch.UniNetConnId, 100f, 0f, 0f);
            player.Score = 4;
            server.TickReplication(server.SnapshotObjects(), 1.0);

            Assert.AreEqual(0, ch.Visibilities.Count, "소유 중 — Hide 금지");
            Assert.AreEqual(0, ch.Destroys.Count, "소유 중 — 파괴 없음");
        }
    }
}
