using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DRPC;
using NUnit.Framework;
using UniNet.Core;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// SEC-005 — catch-up baselines are recipient-atomic. A fault in the middle of one recipient's catch-up must not leave
    /// draft entries behind for the next recipient's tail flush, and must not publish visibility for objects that never
    /// received a baseline (a phantom visible entry suppresses the relevance re-entry baseline forever).
    /// </summary>
    public sealed class CatchupBaselineAtomicityTests
    {
        private readonly List<GameObject> _created = new();
        private NetworkServer _prevServer;

        private static readonly MethodInfo SendCatchupMethod =
            typeof(NetworkServer).GetMethod("SendCatchup", BindingFlags.Instance | BindingFlags.NonPublic);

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

        private SpawnablePlayer Track(SpawnablePlayer player)
        {
            _created.Add(player.gameObject);
            return player;
        }

        /// <summary>A scene object, registered first so its baseline is queued before the dynamic spawn faults.</summary>
        private SpawnablePlayer NewScenePlayer(NetworkServer server, string name)
        {
            var go = new GameObject(name);
            var player = go.AddComponent<SpawnablePlayer>();
            _created.Add(go);
            player.Score = 11;
            player.SecretHp = 99;   // owner-only — a leaked A-view entry is observable in B's frame
            server.RegisterSceneObject(player.NetId, new object[] { player });
            return player;
        }

        /// <summary>A dynamic object: its spawn send is the fault point in the middle of the loop.</summary>
        private SpawnablePlayer NewDynamicPlayer(NetworkServer server, string name)
        {
            var go = new GameObject(name);
            var player = go.AddComponent<SpawnablePlayer>();
            _created.Add(go);
            player.Score = 22;
            server.RegisterDynamicObject(new object[] { player });
            return player;
        }

        private static List<NetworkServer.ServerConnection> ConnectionsOf(NetworkServer server)
            => (List<NetworkServer.ServerConnection>)typeof(NetworkServer)
                .GetField("_connections", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(server);

        private static HashSet<ulong> VisibleOf(NetworkServer server, long connId)
        {
            var visible = (Dictionary<long, HashSet<ulong>>)typeof(NetworkServer)
                .GetField("_visible", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(server);
            return visible.TryGetValue(connId, out var set) ? set : new HashSet<ulong>();
        }

        private static HashSet<ulong> EverVisibleOf(NetworkServer server, long connId)
        {
            var ever = (Dictionary<long, HashSet<ulong>>)typeof(NetworkServer)
                .GetField("_everVisible", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(server);
            return ever.TryGetValue(connId, out var set) ? set : new HashSet<ulong>();
        }

        private static void AssertNoDuplicateEntry(
            (RpcDeliveryMode mode, List<(ulong netId, byte subId, int methodId, byte[] payload)> entries) batch)
        {
            var keys = new HashSet<(ulong, byte)>();
            foreach (var entry in batch.entries)
                Assert.IsTrue(keys.Add((entry.netId, entry.subId)),
                    $"수신자 프레임에 ({entry.netId},{entry.subId}) 중복 — 이전 수신자의 잔여 baseline 이 섞였다");
        }

        [Test]
        public void 중간예외_후_다음_수신자는_이전_수신자의_잔여_baseline_없이_자기_기준선만_받는다()
        {
            var server = new NetworkServer { ExpectedProtocolVersion = string.Empty };
            UniNetEnvironment.SetServer(server);
            var scene = NewScenePlayer(server, "sec005-scene");
            NewDynamicPlayer(server, "sec005-dynamic");   // spawn send faults → mid-catch-up abort

            var chA = new SpawnFaultChannel();
            server.AttachConnection(chA);
            Assert.Throws<InvalidOperationException>(() => UniNetEnvironment.PumpMain(), "전제: 첫 수신자 catch-up 이 중간에 실패했다");

            var chB = new RecordingChannel();
            server.AttachConnection(chB);
            UniNetEnvironment.PumpMain();

            Assert.IsTrue(chB.Batches.Count > 0, "전제: 둘째 수신자 catch-up 이 실제로 전송됐다");
            bool sawScene = false;
            foreach (var batch in chB.Batches)
            {
                AssertNoDuplicateEntry(batch);
                sawScene |= batch.entries.Any(e => e.netId == scene.NetId && e.subId == 0);
            }
            Assert.IsTrue(sawScene, "둘째 수신자는 자기 장면 기준선을 받는다");
        }

        [Test]
        public void 첫수신자_실패는_visible_집합을_오염시키지_않고_재시도는_완전_기준선을_보낸다()
        {
            var server = new NetworkServer { ExpectedProtocolVersion = string.Empty };
            UniNetEnvironment.SetServer(server);
            var scene = NewScenePlayer(server, "sec005-retry-scene");
            NewDynamicPlayer(server, "sec005-retry-dynamic");

            var chA = new SpawnFaultChannel();
            server.AttachConnection(chA);
            Assert.Throws<InvalidOperationException>(() => UniNetEnvironment.PumpMain(), "전제: catch-up 실패");

            Assert.IsFalse(VisibleOf(server, chA.UniNetConnId).Contains(scene.NetId),
                "실패한 catch-up 이 받지도 못한 객체를 visible 로 남기면 안 된다 (phantom — 재진입 기준선 영구 억제)");
            Assert.IsFalse(EverVisibleOf(server, chA.UniNetConnId).Contains(scene.NetId),
                "everVisible 도 롤백돼야 재시도가 기준선을 다시 보낸다");

            // Retry with the channel healthy — the complete baseline (every scene object) must be delivered.
            chA.ThrowOnSpawn = false;
            chA.Clear();
            var conn = ConnectionsOf(server).Single(c => c.ConnId == chA.UniNetConnId);
            SendCatchupMethod.Invoke(server, new object[] { conn });

            Assert.IsTrue(chA.Batches.SelectMany(b => b.entries).Any(e => e.netId == scene.NetId && e.subId == 0),
                "재시도는 첫 객체의 완전 baseline 을 다시 보낸다");
            Assert.IsTrue(VisibleOf(server, chA.UniNetConnId).Contains(scene.NetId),
                "재시도 성공 후에만 visible 로 커밋된다");
        }

        /// <summary>Recording channel whose spawn send throws — the mid-catch-up fault point.</summary>
        private sealed class SpawnFaultChannel : IUniNetSystemChannel
        {
            internal readonly RecordingChannel Inner = new();
            internal bool ThrowOnSpawn = true;

            public long UniNetConnId
            {
                get => Inner.UniNetConnId;
                set => Inner.UniNetConnId = value;
            }

            internal void Clear() => Inner.Clear();
            internal List<(RpcDeliveryMode mode, List<(ulong netId, byte subId, int methodId, byte[] payload)> entries)> Batches
                => Inner.Batches;

            public void SendWelcome(long connId, string serverVersion, string sessionToken)
                => Inner.SendWelcome(connId, serverVersion, sessionToken);

            public void SendOwnerUpdate(ulong netId, long ownerConnId) => Inner.SendOwnerUpdate(netId, ownerConnId);
            public void SendReplicate(ulong netId, byte subId, int methodId, byte[] payload)
                => Inner.SendReplicate(netId, subId, methodId, payload);
            public void SendReplicateBatch(byte[] blob, RpcDeliveryMode mode) => Inner.SendReplicateBatch(blob, mode);

            public void SendSpawn(ulong netId, float px, float py, float pz, float qx, float qy, float qz, float qw,
                ulong prefabId, byte subCount, ulong[] typeKeys, byte[][] states)
            {
                if (ThrowOnSpawn) throw new InvalidOperationException("sec005 fault — spawn send failed mid-catch-up");
                Inner.SendSpawn(netId, px, py, pz, qx, qy, qz, qw, prefabId, subCount, typeKeys, states);
            }

            public void SendDestroy(ulong netId) => Inner.SendDestroy(netId);
            public void SendVisibility(ulong netId, bool visible) => Inner.SendVisibility(netId, visible);
            public void SendTimeSync(double serverTime) => Inner.SendTimeSync(serverTime);

            public System.Threading.Tasks.Task SendDisconnectNoticeAsync(UniNetDisconnectReason reason)
                => Inner.SendDisconnectNoticeAsync(reason);

            public void SendLoadScene(string sceneName) => Inner.SendLoadScene(sceneName);
            public void SendLoadScene(string sceneName, SceneLoadMode mode) => Inner.SendLoadScene(sceneName, mode);
            public void UniNetSend(int methodId, byte[] payload, RpcDeliveryMode mode) => Inner.UniNetSend(methodId, payload, mode);
        }
    }
}
