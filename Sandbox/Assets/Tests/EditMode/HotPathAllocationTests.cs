using System;
using System.Collections.Generic;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// R1 speed-audit regressions (R1-F10/F11/F12). The hot-path changes must keep their observable contracts:
    /// connection-snapshot identity and publish points (F12), one spawn-transform read per object per relevance pass with
    /// the same per-connection verdict on the catch-up and tick paths (F10), and the owner/non-owner spawn variants (F11).
    /// </summary>
    public sealed class HotPathAllocationTests
    {
        private const ulong ProbeNetId = 0x5EED_0000_0001UL;   // arbitrary scene-shaped id, no collision with scene hashes

        private readonly List<GameObject> _created = new();   // only GameObjects THIS fixture created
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
            foreach (var go in _created)
                if (go != null) UnityEngine.Object.DestroyImmediate(go);
            _created.Clear();
        }

        private T Track<T>(T comp) where T : Component
        {
            _created.Add(comp.gameObject);
            return comp;
        }

        private static void AttachApproved(NetworkServer server, IUniNetSystemChannel ch)
        {
            server.AttachConnection(ch);
            server.OnClientVersionDeclared(ch.UniNetConnId, server.ExpectedProtocolVersion ?? "");   // CON-001 — real clients declare automatically; fake channels must too
        }

        private static int CountNetId(RecordingChannel ch, ulong netId)
        {
            int count = 0;
            foreach (var entry in ch.Replicates)
                if (entry.netId == netId) count++;
            return count;
        }

        // ── R1-F12 — the immutable connection snapshot ───────────────────────────────────────────

        [Test]
        public void 연결_스냅숏은_무변_시_같은_인스턴스를_재사용하고_attach_detach_에서만_새로_발행된다()
        {
            var server = new NetworkServer();
            var empty = server.SnapshotConnections();
            Assert.AreSame(empty, server.SnapshotConnections(), "레지스트리 무변 — 같은 스냅숏 인스턴스를 재사용한다");
            Assert.AreEqual(0, empty.Count, "빈 레지스트리");

            var ch = new RecordingChannel();
            server.AttachConnection(ch);
            var attached = server.SnapshotConnections();
            Assert.AreNotSame(empty, attached, "attach — 새 스냅숏을 발행한다");
            Assert.AreEqual(1, attached.Count, "attach 반영");
            Assert.AreEqual(0, empty.Count, "발행된 이전 스냅숏은 변이되지 않는다");
            Assert.AreSame(attached, server.SnapshotConnections(), "무변 — 다시 같은 인스턴스");

            server.DetachConnection(ch);
            var detached = server.SnapshotConnections();
            Assert.AreNotSame(attached, detached, "detach — 새 스냅숏을 발행한다");
            Assert.AreEqual(0, detached.Count, "detach 반영");
            Assert.AreEqual(1, attached.Count, "detach 이후에도 이전 스냅숏은 불변");
            UniNetEnvironment.PumpMain();   // drain the queued attach tail and disconnect cleanup
        }

        // ── R1-F10 — one spawn-transform read per object per relevance pass ──────────────────────

        [Test]
        public void 가시성_판정은_객체당_스폰_트랜스폼을_연결_수와_무관하게_한_번만_읽는다()
        {
            var server = new NetworkServer();
            var probe = new CountingCullProbe { NetworkCullDistance = 10f };
            server.RegisterSceneObject(ProbeNetId, new object[] { probe });

            var ch1 = new RecordingChannel();
            var ch2 = new RecordingChannel();
            AttachApproved(server, ch1);
            AttachApproved(server, ch2);
            UniNetEnvironment.PumpMain();   // catch-up with no viewer set — no cull test, no transform read

            server.SetViewerPosition(ch1.UniNetConnId, 100f, 0f, 0f);   // both outside the 10 m radius
            server.SetViewerPosition(ch2.UniNetConnId, 100f, 0f, 0f);
            probe.TransformReads = 0;
            server.TickReplication(server.SnapshotObjects(), 1.0);
            Assert.AreEqual(1, probe.TransformReads, "객체 1개 × 연결 2개 판정 — 트랜스폼 읽기는 객체당 1회");

            server.SetViewerPosition(ch1.UniNetConnId, 5f, 0f, 0f);   // ch1 inside — the shared pose still decides per connection
            probe.TransformReads = 0;
            server.TickReplication(server.SnapshotObjects(), 1.5);
            Assert.AreEqual(1, probe.TransformReads, "다음 판정 패스도 객체당 1회");
        }

        [Test]
        public void 가시성_판정은_캐치업_경로와_틱_경로에서_같은_결과를_낸다()
        {
            // The catch-up path uses the three-argument overload, the tick path the pose-carrying one. Same objects, same
            // viewers, same expectations on both paths.
            var server = new NetworkServer();
            var culled = Track(ReplicationTestSupport.RegisterScene<SpawnablePlayer>(server, "hot-eq-culled"));   // origin
            culled.NetworkCullDistance = 10f;
            var uncapped = Track(ReplicationTestSupport.RegisterScene<SpawnablePlayer>(server, "hot-eq-uncapped"));   // cull 0 — never distance-culled

            var inside = new RecordingChannel();
            server.AttachConnection(inside);
            server.SetViewerPosition(inside.UniNetConnId, 1f, 0f, 0f);   // 1 m — inside the cull radius
            server.OnClientVersionDeclared(inside.UniNetConnId, server.ExpectedProtocolVersion ?? "");
            UniNetEnvironment.PumpMain();   // catch-up of this connection (3-argument path)

            var outside = new RecordingChannel();
            server.AttachConnection(outside);
            server.SetViewerPosition(outside.UniNetConnId, 100f, 0f, 0f);   // 100 m — outside the cull radius
            server.OnClientVersionDeclared(outside.UniNetConnId, server.ExpectedProtocolVersion ?? "");
            UniNetEnvironment.PumpMain();

            Assert.GreaterOrEqual(CountNetId(inside, culled.NetId), 1, "캐치업 — 컬 내부 연결은 객체를 받는다");
            Assert.AreEqual(0, CountNetId(outside, culled.NetId), "캐치업 — 컬 외부 연결은 제외");
            Assert.GreaterOrEqual(CountNetId(outside, uncapped.NetId), 1, "캐치업 — cull 0 객체는 항상 관련");

            inside.Clear();
            outside.Clear();
            culled.Score = 9;
            uncapped.Score = 9;
            server.TickReplication(server.SnapshotObjects(), 1.0);   // tick path (pose-carrying overload)
            Assert.AreEqual(1, CountNetId(inside, culled.NetId), "틱 — 컬 내부 연결은 델타를 받는다");
            Assert.AreEqual(0, CountNetId(outside, culled.NetId), "틱 — 컬 외부 연결은 델타 제외 (캐치업과 같은 판정)");
            Assert.AreEqual(1, CountNetId(outside, uncapped.NetId), "틱 — cull 0 객체는 외부 연결에도 델타");
        }

        // ── R1-F11 — owner and non-owner spawn variants ──────────────────────────────────────────

        [Test]
        public void 스폰_브로드캐스트는_소유자_뷰와_비소유자_뷰를_수신자별로_올바르게_전달한다()
        {
            var server = new NetworkServer();
            var owner = new SpawnStateChannel();
            var other = new SpawnStateChannel();
            AttachApproved(server, owner);
            AttachApproved(server, other);
            UniNetEnvironment.PumpMain();

            var go = new GameObject("hot-spawn-variants");
            _created.Add(go);
            var player = go.AddComponent<SpawnablePlayer>();   // fields: 0=Score (all), 1=SecretHp (OwnerOnly), 2=TeamId (SkipOwner)
            ulong netId = server.RegisterDynamicObject(new object[] { player }, owner.UniNetConnId);   // explicit owner
            server.BroadcastSpawn(netId);

            Assert.AreEqual(1, owner.SpawnStates.Count, "소유자 연결 — 스폰 1회");
            Assert.AreEqual(1, other.SpawnStates.Count, "비소유자 연결 — 스폰 1회");
            byte[] ownerState = owner.SpawnStates[0][0];
            byte[] othersState = other.SpawnStates[0][0];
            Assert.IsNotNull(ownerState, "소유자 뷰 전체 상태");
            Assert.IsNotNull(othersState, "비소유자 뷰 전체 상태");

            uint ownerMask = BitConverter.ToUInt32(ownerState, 0);   // the full-state payload begins with its field mask
            uint othersMask = BitConverter.ToUInt32(othersState, 0);
            Assert.AreNotEqual(0u, ownerMask & (1u << 0), "Score — 소유자 뷰 포함");
            Assert.AreNotEqual(0u, othersMask & (1u << 0), "Score — 비소유자 뷰 포함");
            Assert.AreNotEqual(0u, ownerMask & (1u << 1), "OwnerOnly(SecretHp) — 소유자 뷰 포함");
            Assert.AreEqual(0u, othersMask & (1u << 1), "OwnerOnly(SecretHp) — 비소유자 뷰 제외");
            Assert.AreEqual(0u, ownerMask & (1u << 2), "SkipOwner(TeamId) — 소유자 뷰 제외");
            Assert.AreNotEqual(0u, othersMask & (1u << 2), "SkipOwner(TeamId) — 비소유자 뷰 포함");
        }

        // ── PERF-001 — the single-object replicate receiver must not copy the whole frame ───────────

        [Test]
        public void 단일_복제_수신기는_페이로드를_통째로_복사하지_않는다()
        {
            // PERF-001 removed `r.ReadBytes(r.Remaining).ToArray()` from the generated receiver: that call was the ONLY
            // payload-sized allocation on the receive path. Measure exactly that call — not the whole frame — so the
            // verdict is deterministic: pre-fix the copy allocates (payload − 9) bytes, post-fix only the queued apply
            // closure remains (hundreds of bytes), far below the copy it replaced.
            const int PayloadSize = 64 * 1024;   // large enough that the replaced copy dwarfs any incidental allocation
            const int HeaderBytes = 9;           // netId(8) + subId(1) before the delta slice — what ReadBytes(Remaining) copied

            UniNetEnvironment.SetServer(null);
            var client = new NetworkClient();
            UniNetEnvironment.SetClient(client);
            var player = Track(new GameObject("perf001-receiver").AddComponent<SpawnablePlayer>());
            client.Register(player.NetId, new object[] { player });   // subId 0 — the receiver's lookup target

            byte[] payload = new byte[PayloadSize];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(payload, player.NetId);
            payload[8] = 0;   // subId
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(HeaderBytes), 1u);   // field mask — Score
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(HeaderBytes + 4), 77);

            // warm-up: JIT + first main-queue segment, so the measured call pays only the steady-state cost
            global::UniNet.Generated.UniNetClientHub.__Replicate_UniNet_Tests_SpawnablePlayer_Requested(1, payload);
            UniNetEnvironment.PumpMain();

            long before = GC.GetAllocatedBytesForCurrentThread();
            global::UniNet.Generated.UniNetClientHub.__Replicate_UniNet_Tests_SpawnablePlayer_Requested(1, payload);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            UniNetEnvironment.PumpMain();   // the delta apply runs here — outside the measured region

            Assert.AreEqual(77, player.Score, "전제: 델타가 실제로 적용됐다 (수신기가 빈 통과가 아니다)");
            Assert.Less(allocated, (long)PayloadSize - HeaderBytes,
                $"수신기 구간 할당 {allocated}B — 전체 페이로드 복사({PayloadSize - HeaderBytes}B)가 남아 있으면 실패한다");
        }

        /// <summary>R1-F10 probe — a framework-free object with a cull policy and a COUNTING spawn-transform provider.</summary>
        private sealed class CountingCullProbe : IUniNetReplicationPolicy, IUniNetSpawnTransform
        {
            internal int TransformReads;

            public float NetworkPriority => 1f;
            public float NetworkUpdateFrequencyHz => 0f;
            public UniNet.Core.Delivery NetworkReplicationDelivery => UniNet.Core.Delivery.ReliableOrdered;
            public float NetworkCullDistance { get; set; }
            public bool IsNetworkDormant => false;
            public bool IsNetworkRelevant(long viewerConnId) => true;

            public void GetSpawnTransform(out float px, out float py, out float pz,
                out float qx, out float qy, out float qz, out float qw)
            {
                TransformReads++;   // the count under test
                px = py = pz = 0f;   // the origin
                qx = qy = qz = 0f;
                qw = 1f;
            }
        }

        /// <summary>Channel recording the spawn payload (per-sub full states) each recipient actually receives.</summary>
        private sealed class SpawnStateChannel : IUniNetSystemChannel
        {
            public long UniNetConnId { get; set; }
            internal readonly List<byte[][]> SpawnStates = new();

            public void SendWelcome(long connId, string serverVersion, string sessionToken) { }
            public void SendOwnerUpdate(ulong netId, long ownerConnId) { }
            public void SendReplicate(ulong netId, byte subId, int methodId, byte[] payload) { }
            public void SendReplicateBatch(byte[] blob, DRPC.RpcDeliveryMode mode)
            => global::UniNet.Tests.BatchReplay.Replay(blob, SendReplicate);
            public void SendSpawn(ulong netId, float px, float py, float pz, float qx, float qy, float qz, float qw,
                ulong prefabId, byte subCount, ulong[] typeKeys, byte[][] states) => SpawnStates.Add(states);
            public void SendDestroy(ulong netId) { }
            public void SendTimeSync(double serverTime) { }
            public System.Threading.Tasks.Task SendDisconnectNoticeAsync(UniNet.Core.UniNetDisconnectReason reason)
                => System.Threading.Tasks.Task.CompletedTask;
            public void SendLoadScene(string sceneName) { }
            public void UniNetSend(int methodId, byte[] payload, DRPC.RpcDeliveryMode mode) { }
        }
    }
}
