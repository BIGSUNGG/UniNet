using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using UniNet.Core;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// UNI-F07 — 오브젝트 풀링. 검증 축: (1) 풀 재사용이 이전 생애의 복제 값·컬렉션·참조·내부 캐시를 누수하지 않는다,
    /// (2) 프리팹별 풀 상한을 넘으면 파괴된다, (3) 씬 전환 정리가 풀을 비운다, (4) OnNetworkSpawn/OnNetworkDespawn
    /// 호출 규약이 풀 사용 여부와 무관하게 동일하다, (5) 기본값(off)에서는 동작·스폰 바이트가 불변이다,
    /// (6) 서버 스폰 콜백이 스폰 기준선 직전에 실행되어 콜백이 세팅한 값이 기준선에 실린다,
    /// (7) 호스트(서버+로컬 클라) 디스폰이 인스턴스를 두 번 보관하지 않아 두 netId 가 한 GameObject 를 공유하지 않는다,
    /// (8) 재사용이 컴포넌트 Awake 기본값으로 첫 스폰 정책을 덮지 않는다.
    /// </summary>
    public sealed class ObjectPoolingTests
    {
        // 테스트 전용 프리팹 아이디 — 표에 등록해서 스폰 메시지가 이 프리팹을 찾게 한다(에셋 무변경).
        private const ulong ProbePrefabId = 0xF07F07F07F000001UL;

        private readonly List<GameObject> _created = new();
        private NetworkServer _prevServer;
        private NetworkClient _prevClient;

        [SetUp]
        public void SetUp()
        {
            global::UniNet.Generated.__UniNetRegistration.Register();
            _prevServer = UniNetEnvironment.Server;
            _prevClient = UniNetEnvironment.Client;
            UniNetEnvironment.SetServer(null);
            UniNetEnvironment.SetClient(null);
            NetworkObjectPool.Enabled = false;
            NetworkObjectPool.CapacityPerPrefab = 32;
            NetworkObjectPool.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            NetworkObjectPool.Enabled = false;
            NetworkObjectPool.CapacityPerPrefab = 32;
            NetworkObjectPool.Clear();
            UniNetEnvironment.SetServer(_prevServer);
            UniNetEnvironment.SetClient(_prevClient);
            foreach (var go in _created)
                if (go != null) Object.DestroyImmediate(go);
            _created.Clear();
            UniNetPrefabTable.ResetCache();
        }

        /// <summary>풀 대상 프리팹(각인된 마커 + PoolProbe)을 런타임에 만들고 표에 등록한다.</summary>
        private PoolProbe CreatePrefab(ulong prefabId)
        {
            var prefab = Track(new GameObject("f07-pool-prefab"));
            prefab.AddComponent<NetworkSpawnable>().Stamp(prefabId);
            var probe = prefab.AddComponent<PoolProbe>();
            UniNetPrefabTable.RegisterForTest(prefabId, prefab);
            return probe;
        }

        private T Track<T>(T go) where T : Object
        {
            if (go is GameObject g) _created.Add(g);
            return go;
        }

        private static void ApplySpawn(SpawnRecorder ch, int index)
        {
            var s = ch.Spawns[index];
            UniNetSpawn.Apply(s.NetId, s.Px, s.Py, s.Pz, s.Qx, s.Qy, s.Qz, s.Qw, s.PrefabId, s.SubCount, s.TypeKeys, s.States);
        }

        private (NetworkServer Server, SpawnRecorder Ch) StartServer()
        {
            var server = new NetworkServer();
            var ch = new SpawnRecorder();
            server.AttachConnection(ch);
            server.OnClientVersionDeclared(ch.UniNetConnId, server.ExpectedProtocolVersion ?? "");
            UniNetEnvironment.PumpMain();
            return (server, ch);
        }

        [Test]
        public void 풀_재사용은_이전_생애_상태를_누수하지_않는다()
        {
            NetworkObjectPool.Enabled = true;
            NetworkObjectPool.CapacityPerPrefab = 4;
            var template = CreatePrefab(ProbePrefabId);
            var (server, ch) = StartServer();

            // 생애 1 — 소유자 기준선(OwnerOnly 포함). 이 값들이 클라 인스턴스에 남는다.
            var first = Track(new GameObject("f07-life1")).AddComponent<PoolProbe>();
            first.Secret = 7;
            first.Shout = 8;
            first.Shared = 9;
            first.Tally = new[] { 1, 2 };
            first.Buddy = first;
            ulong netId1 = server.RegisterDynamicObject(new object[] { first }, ch.UniNetConnId, ProbePrefabId);
            server.BroadcastSpawn(netId1);

            var client = new NetworkClient();
            UniNetEnvironment.SetServer(null);
            UniNetEnvironment.SetClient(client);
            ApplySpawn(ch, 0);

            var life1 = (PoolProbe)client.Get(netId1)[0];
            Assert.AreEqual(7, life1.Secret, "소유자 기준선 — OwnerOnly 값 도착");
            Assert.AreEqual(9, life1.Shared, "복제 값 도착");
            Assert.AreEqual(1, life1.SpawnCalls, "첫 생애 — OnNetworkSpawn 1회");
            life1.GameCache = 3;   // 게임이 만든 내부 캐시 — 재사용 시 사라져야 한다

            // 디스폰 → 풀 반환 (파괴 아님)
            UniNetSpawn.Remove(netId1);
            Assert.AreEqual(1, life1.DespawnCalls, "OnNetworkDespawn 1회");
            Assert.AreEqual(1, NetworkObjectPool.Count(ProbePrefabId), "풀에 1건 보관");
            Assert.IsFalse(life1.isActiveAndEnabled, "풀 보관 중 — 비활성");

            // 생애 2 — 소유자 없음 기준선 → OwnerOnly(Secret)를 싣지 않고 SkipOwner(Shout)를 싣는다.
            // 이전 생애 인스턴스가 그대로 재사용되면 Secret/Tally/Buddy/GameCache 가 새지 않아야 한다.
            var second = Track(new GameObject("f07-life2")).AddComponent<PoolProbe>();
            second.Shout = 55;
            second.Shared = 11;
            // 다른 커넥션이 소유자 — 이 레코더는 비소유자 기준선(OwnerOnly 없음, SkipOwner 있음)을 받는다.
            ulong netId2 = server.RegisterDynamicObject(new object[] { second }, ch.UniNetConnId + 999, ProbePrefabId);
            server.BroadcastSpawn(netId2);

            ApplySpawn(ch, 1);
            Assert.AreEqual(0, NetworkObjectPool.Count(ProbePrefabId), "재사용 — 풀이 비었다");
            var life2 = (PoolProbe)client.Get(netId2)[0];
            Assert.AreSame(life1, life2, "같은 인스턴스 재사용");
            Assert.AreEqual(1, life2.PoolResetCalls, "재사용 시 OnNetworkPoolReset 1회");
            Assert.AreEqual(0, life2.Secret, "이전 생애의 OwnerOnly 값이 새지 않는다");
            Assert.AreEqual(55, life2.Shout, "SkipOwner — 새 생애 값 도착");
            Assert.AreEqual(11, life2.Shared, "새 생애 복제 값 도착");
            Assert.IsNotNull(life2.Tally, "컬렉션 필드는 null 이 아니라 빈 컬렉션");
            Assert.AreEqual(0, life2.Tally.Length, "이전 생애 컬렉션 원소가 남지 않는다");
            Assert.IsNull(life2.Buddy, "이전 생애 참조(F06)가 남지 않는다");
            Assert.AreEqual(0, life2.GameCache, "게임 내부 캐시 초기화");
            Assert.AreEqual(2, life2.SpawnCalls, "재사용 인스턴스에서 OnNetworkSpawn 2회째");
            Assert.AreEqual(1, life2.DespawnCalls, "이전 생애의 디스폰 1회는 그대로");
        }

        [Test]
        public void 풀_상한을_넘으면_파괴된다()
        {
            NetworkObjectPool.Enabled = true;
            NetworkObjectPool.CapacityPerPrefab = 1;
            CreatePrefab(ProbePrefabId);

            var a = Track(new GameObject("f07-cap-a"));
            a.AddComponent<NetworkSpawnable>().Stamp(ProbePrefabId);
            a.AddComponent<PoolProbe>();
            var b = Track(new GameObject("f07-cap-b"));
            b.AddComponent<NetworkSpawnable>().Stamp(ProbePrefabId);
            b.AddComponent<PoolProbe>();

            Assert.IsTrue(NetworkObjectPool.Release(ProbePrefabId, a), "첫 반환 — 보관");
            Assert.AreEqual(1, NetworkObjectPool.Count(ProbePrefabId));
            Assert.IsFalse(NetworkObjectPool.Release(ProbePrefabId, b), "상한 초과 — 보관 거부(호출자가 파괴)");
            Assert.AreEqual(1, NetworkObjectPool.Count(ProbePrefabId), "상한 유지");
            Assert.AreEqual(0, NetworkObjectPool.Count(0UL), "미등록 프리팹 키는 비어 있다");
        }

        [Test]
        public void 씬_전환_정리_Clear_는_풀과_보관_인스턴스를_버린다()
        {
            NetworkObjectPool.Enabled = true;
            NetworkObjectPool.CapacityPerPrefab = 4;
            CreatePrefab(ProbePrefabId);

            var go = Track(new GameObject("f07-scene"));
            go.AddComponent<NetworkSpawnable>().Stamp(ProbePrefabId);
            go.AddComponent<PoolProbe>();
            Assert.IsTrue(NetworkObjectPool.Release(ProbePrefabId, go));
            Assert.AreEqual(1, NetworkObjectPool.PooledPrefabCount, "프리팹 1종 보관");

            NetworkObjectPool.Clear();   // UniNetDriver.OnSceneLoaded 가 씬 전환마다 호출하는 정리 경로

            Assert.AreEqual(0, NetworkObjectPool.Count(ProbePrefabId), "키 비움");
            Assert.AreEqual(0, NetworkObjectPool.PooledPrefabCount, "프리팹 종류 비움");
            Assert.IsTrue(go == null, "보관 인스턴스도 파괴(씬에 남지 않는다)");
        }

        [Test]
        public void 스폰_디스폰_콜백_규약은_풀_사용_여부와_무관하게_동일하다()
        {
            var template = CreatePrefab(ProbePrefabId);
            var (server, ch) = StartServer();
            var srv = Track(new GameObject("f07-cb-srv")).AddComponent<PoolProbe>();
            ulong netId1 = server.RegisterDynamicObject(new object[] { srv }, 0, ProbePrefabId);
            server.BroadcastSpawn(netId1);
            var client = new NetworkClient();
            UniNetEnvironment.SetServer(null);
            UniNetEnvironment.SetClient(client);

            // 풀 OFF
            ApplySpawn(ch, 0);
            var off = (PoolProbe)client.Get(netId1)[0];
            Assert.AreEqual(1, off.SpawnCalls, "풀 OFF — OnNetworkSpawn 1회");
            Assert.AreEqual(0, off.PoolResetCalls, "풀 OFF — 풀 리셋 없음");
            UniNetSpawn.Remove(netId1);
            Assert.AreEqual(1, off.DespawnCalls, "풀 OFF — OnNetworkDespawn 1회");
            Assert.AreEqual(0, NetworkObjectPool.Count(ProbePrefabId), "풀 OFF — 보관 없음");
            Assert.IsTrue(off == null, "풀 OFF — 기존과 동일하게 파괴");

            // 풀 ON — 같은 스폰/디스폰 순서에서 콜백 횟수는 동일하고, 풀 경유 재사용에서만 리셋이 추가된다.
            NetworkObjectPool.Enabled = true;
            ApplySpawn(ch, 0);
            var on = (PoolProbe)client.Get(netId1)[0];
            Assert.AreEqual(1, on.SpawnCalls, "풀 ON — OnNetworkSpawn 1회(동일)");
            Assert.AreEqual(0, on.PoolResetCalls, "풀 ON 첫 사용 — 리셋 없음(새 인스턴스)");
            UniNetSpawn.Remove(netId1);
            Assert.AreEqual(1, on.DespawnCalls, "풀 ON — OnNetworkDespawn 1회(동일)");
            Assert.AreEqual(1, NetworkObjectPool.Count(ProbePrefabId), "풀 ON — 보관 1건");

            ApplySpawn(ch, 0);
            var reused = (PoolProbe)client.Get(netId1)[0];
            Assert.AreSame(on, reused, "풀 ON — 재사용");
            Assert.AreEqual(2, reused.SpawnCalls, "재사용 — OnNetworkSpawn 누적 2회");
            Assert.AreEqual(1, reused.DespawnCalls, "이전 디스폰 1회 유지");
            Assert.AreEqual(1, reused.PoolResetCalls, "재사용에만 풀 리셋 1회 추가");
        }

        [Test]
        public void 기본값_off_는_스폰_바이트와_동작이_불변이다()
        {
            Assert.IsFalse(NetworkObjectPool.Enabled, "기본값 — 풀 비활성");

            var template = CreatePrefab(ProbePrefabId);
            var (server, ch) = StartServer();
            var srv = Track(new GameObject("f07-same")).AddComponent<PoolProbe>();
            srv.Shared = 9;
            srv.Secret = 7;
            ulong netId = server.RegisterDynamicObject(new object[] { srv }, ch.UniNetConnId, ProbePrefabId);
            server.BroadcastSpawn(netId);
            Assert.AreEqual(1, ch.Spawns.Count, "off — 스폰 메시지 1건");
            var offBytes = ch.Spawns[0].States[0];

            // 같은 값으로 한 번 더 (풀 ON 이지만 첫 스폰은 새 인스턴스) — 와이어 바이트가 같아야 한다.
            NetworkObjectPool.Enabled = true;
            var srv2 = Track(new GameObject("f07-same2")).AddComponent<PoolProbe>();
            srv2.Shared = 9;
            srv2.Secret = 7;
            ulong netId2 = server.RegisterDynamicObject(new object[] { srv2 }, ch.UniNetConnId, ProbePrefabId);
            server.BroadcastSpawn(netId2);
            Assert.AreEqual(2, ch.Spawns.Count, "on — 스폰 메시지 2건");
            CollectionAssert.AreEqual(offBytes, ch.Spawns[1].States[0], "풀 사용 여부는 스폰 기준선 바이트를 바꾸지 않는다");
        }

        [Test]
        public void 서버_스폰_콜백은_스폰_기준선_직전에_실행된다()
        {
            CreatePrefab(ProbePrefabId);
            var (server, ch) = StartServer();
            UniNetEnvironment.SetServer(server);

            var instance = UniNetManager.NetworkInstantiate(UniNetPrefabTable.Lookup(ProbePrefabId), Vector3.zero, Quaternion.identity);
            Assert.IsNotNull(instance, "서버 스폰 성공");
            _created.Add(instance);
            var srvProbe = instance.GetComponent<PoolProbe>();
            Assert.AreEqual(1, srvProbe.SpawnCalls, "서버 — OnNetworkSpawn 이 스폰 처리 중 1회");
            Assert.AreEqual(42, srvProbe.SpawnSeed, "콜백이 세팅한 값");
            Assert.AreEqual(1, ch.Spawns.Count, "스폰 메시지는 콜백 뒤 1건");

            var netId = srvProbe.NetId;
            var client = new NetworkClient();
            UniNetEnvironment.SetServer(null);
            UniNetEnvironment.SetClient(client);
            ApplySpawn(ch, 0);
            var clientProbe = (PoolProbe)client.Get(netId)[0];
            Assert.AreEqual(1, clientProbe.SpawnCalls, "클라 — OnNetworkSpawn 1회");
            Assert.AreEqual(42, clientProbe.SpawnSeed, "콜백 상태가 스폰 기준선에 실려 도착");

            UniNetEnvironment.SetServer(server);
            UniNetManager.NetworkDestroy(instance);
            Assert.AreEqual(1, srvProbe.DespawnCalls, "서버 — OnNetworkDespawn 1회");
            Assert.IsTrue(ch.Destroys.Contains(netId), "파괴 메시지 전송");
        }

        [Test]
        public void 호스트_경로는_디스폰한_인스턴스를_풀에_두_번_보관하지_않는다()
        {
            NetworkObjectPool.Enabled = true;
            CreatePrefab(ProbePrefabId);
            var (server, ch) = StartServer();
            UniNetEnvironment.SetServer(server);   // 호스트 — 서버와 로컬 클라가 한 프로세스에 있다
            var client = new NetworkClient();
            UniNetEnvironment.SetClient(client);
            var prefab = UniNetPrefabTable.Lookup(ProbePrefabId);

            var instance1 = UniNetManager.NetworkInstantiate(prefab, Vector3.zero, Quaternion.identity);
            Assert.IsNotNull(instance1, "호스트 1번째 스폰");
            _created.Add(instance1);
            ulong netId1 = instance1.GetComponent<PoolProbe>().NetId;
            ApplySpawn(ch, 0);
            Assert.AreSame(instance1.GetComponent<PoolProbe>(), client.Get(netId1)[0], "호스트 — 서버 원본이 클라 등록으로 재사용된다");

            // 디스폰 — 서버 경로가 먼저 인스턴스를 풀에 반환하고, 호스트 로컬 클라가 같은 디스폰을 다시 적용한다.
            UniNetManager.NetworkDestroy(instance1);
            UniNetSpawn.Remove(netId1);
            Assert.IsNull(client.Get(netId1), "호스트 클라 등록 해제");
            Assert.AreEqual(1, NetworkObjectPool.Count(ProbePrefabId), "한 인스턴스는 한 번만 보관된다");

            var instance2 = UniNetManager.NetworkInstantiate(prefab, Vector3.zero, Quaternion.identity);
            Assert.IsNotNull(instance2, "호스트 재스폰");
            _created.Add(instance2);
            ulong netId2 = instance2.GetComponent<PoolProbe>().NetId;
            ApplySpawn(ch, 1);
            Assert.AreNotEqual(netId1, netId2, "재스폰 — 새 netId");
            Assert.AreSame(instance1, instance2, "풀에서 같은 인스턴스 재사용");
            Assert.AreEqual(0, NetworkObjectPool.Count(ProbePrefabId), "재사용 — 풀 엔트리 0");

            // 2번째가 살아있는 동안의 3번째 스폰: 중복 보관됐다면 풀이 같은 GameObject 를 다시 대여해 두 netId 가 한 인스턴스를 공유한다.
            var instance3 = UniNetManager.NetworkInstantiate(prefab, Vector3.zero, Quaternion.identity);
            Assert.IsNotNull(instance3, "호스트 3번째 스폰");
            _created.Add(instance3);
            ulong netId3 = instance3.GetComponent<PoolProbe>().NetId;
            ApplySpawn(ch, 2);
            Assert.AreNotSame(instance2, instance3, "살아있는 인스턴스는 다시 대여되지 않는다");
            Assert.AreNotSame(client.Get(netId2)[0], client.Get(netId3)[0], "두 netId 가 한 GameObject 를 공유하지 않는다");
        }

        [Test]
        public void 풀_재사용은_첫_스폰에_정한_정책_기준선을_덮지_않는다()
        {
            NetworkObjectPool.Enabled = true;
            var template = Track(new GameObject("f07-policy-prefab"));
            template.AddComponent<NetworkSpawnable>().Stamp(ProbePrefabId);
            template.AddComponent<PoolProbe>();
            template.AddComponent<NetworkTransform>();   // Awake 에서 Unreliable 을 기본값으로 박는 컴포넌트
            UniNetPrefabTable.RegisterForTest(ProbePrefabId, template);

            var (server, _) = StartServer();
            UniNetEnvironment.SetServer(server);
            var prefab = UniNetPrefabTable.Lookup(ProbePrefabId);

            var first = UniNetManager.NetworkInstantiate(prefab, Vector3.zero, Quaternion.identity,
                go => go.GetComponent<NetworkTransform>().NetworkReplicationDelivery = Delivery.ReliableOrdered);
            Assert.IsNotNull(first, "1번째 스폰");
            _created.Add(first);
            Assert.AreEqual(Delivery.ReliableOrdered, first.GetComponent<NetworkTransform>().NetworkReplicationDelivery,
                "1번째 생애 — configure 가 세운 정책");

            UniNetManager.NetworkDestroy(first);

            var second = UniNetManager.NetworkInstantiate(prefab, Vector3.zero, Quaternion.identity);
            Assert.IsNotNull(second, "2번째 스폰");
            _created.Add(second);
            Assert.AreSame(first, second, "풀 재사용");
            Assert.AreEqual(Delivery.ReliableOrdered, second.GetComponent<NetworkTransform>().NetworkReplicationDelivery,
                "재사용 — 첫 스폰 정책으로 복원되고 Awake 기본값이 덮지 않는다");
        }

        /// <summary>스폰 메시지 인자 기록 — 실제 클라 적용 경로로 재생한다.</summary>
        // EditMode, no networking — recorded system messages are replayed through the real client apply path.
        private sealed class SpawnRecorder : IUniNetSystemChannel
        {
            public long UniNetConnId { get; set; }
            internal readonly List<(ulong NetId, float Px, float Py, float Pz, float Qx, float Qy, float Qz, float Qw, ulong PrefabId, byte SubCount, ulong[] TypeKeys, byte[][] States)> Spawns = new();
            internal readonly List<ulong> Destroys = new();

            public void SendWelcome(long connId, string serverVersion, string sessionToken) { }
            public void SendOwnerUpdate(ulong netId, long ownerConnId) { }
            public void SendReplicate(ulong netId, byte subId, int methodId, byte[] payload) { }
            public void SendReplicateBatch(byte[] blob, DRPC.RpcDeliveryMode mode)
            => global::UniNet.Tests.BatchReplay.Replay(blob, SendReplicate);
            public void SendSpawn(ulong netId, float px, float py, float pz, float qx, float qy, float qz, float qw,
                ulong prefabId, byte subCount, ulong[] typeKeys, byte[][] states)
                => Spawns.Add((netId, px, py, pz, qx, qy, qz, qw, prefabId, subCount, typeKeys, states));
            public void SendDestroy(ulong netId) => Destroys.Add(netId);
            public void SendTimeSync(double serverTime) { }
            public Task SendDisconnectNoticeAsync(UniNet.Core.UniNetDisconnectReason reason) => Task.CompletedTask;
            public void SendLoadScene(string sceneName) { }
            public void UniNetSend(int methodId, byte[] payload, DRPC.RpcDeliveryMode mode) { }
        }
    }
}
