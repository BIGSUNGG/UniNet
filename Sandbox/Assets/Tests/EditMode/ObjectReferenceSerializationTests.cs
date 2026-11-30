using MessageProtocol.Serialize;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// UNI-F06 — 오브젝트 참조 직렬화. [Replicated] 필드·RPC 인자의 <see cref="NetworkBehaviour"/> 참조는
    /// 정체성(NetId 8B + SubId 1B)으로만 와이어에 실리고, 수신측이 살아있는 오브젝트 표에서 해석한다.
    ///
    /// 되돌림 프로브: 생성기의 참조 분기(Emitter.ClassifyArg 의 ArgKind.NetworkBehaviour + EmitArgWrite/Read +
    /// Parser 의 IsNetworkBehaviourRef 게이트)를 제거하면 이 파일이 컴파일되지 않는다 (필드/인자가 UNINET002 로
    /// 거부되어 Fixtures 빌드 실패) — 즉 어떤 테스트도 조용히 통과하지 않는다. 런타임 와이어 계약은
    /// <see cref="참조_RPC_인자는_NetId와_SubId_9바이트로_직렬화되고_수신에서_해석된다"/>가 바이트 단위로 고정한다.
    /// </summary>
    public sealed class ObjectReferenceSerializationTests
    {
        private readonly System.Collections.Generic.List<GameObject> _created = new();
        private NetworkServer _prevServer;
        private NetworkClient _prevClient;

        private static int Id(string idKey) => Fnv1a.MethodId(idKey);

        [SetUp]
        public void SetUp()
        {
            global::UniNet.Generated.__UniNetRegistration.Register();
            _prevServer = UniNetEnvironment.Server;
            _prevClient = UniNetEnvironment.Client;
            UniNetEnvironment.SetServer(null);
            UniNetEnvironment.SetClient(null);
            UniNetReference.ResetDiagnostics();   // 카운터는 프로세스 전역 — 테스트 간 기준선을 고정한다
        }

        [TearDown]
        public void TearDown()
        {
            UniNetEnvironment.PumpMain();
            UniNetEnvironment.SetServer(_prevServer);
            UniNetEnvironment.SetClient(_prevClient);
            UniNetReference.ResetDiagnostics();
            foreach (var go in _created)
                if (go != null) Object.DestroyImmediate(go);
            _created.Clear();
        }

        private T New<T>(string name) where T : NetworkBehaviour
        {
            var go = new GameObject(name);
            _created.Add(go);
            return go.AddComponent<T>();
        }

        /// <summary>수신측 환경 — 순수 클라이언트(서버 없음 → IsServer false 라 적용 경로가 실제로 값을 쓴다) 표에 대상을 등록한다.</summary>
        private NetworkClient StartClientSide(params NetworkBehaviour[] registered)
        {
            var client = new NetworkClient();
            UniNetEnvironment.SetClient(client);
            foreach (var nb in registered)
                client.Register(nb.NetId, new object[] { nb });
            return client;
        }

        /// <summary>기준 스냅샷을 뜬 뒤 필드를 바꿔 델타를 만든다 — 서버 틱이 하는 일과 같은 순서.</summary>
        private static byte[] DeltaAfter(RefHolder source, System.Action mutate)
        {
            var handler = UniNetTypeRegistry.Find(typeof(RefHolder));
            Assert.IsNotNull(handler, "RefHolder 리플리케이션 핸들 등록(생성 코드)");
            var entry = new NetworkServer.SubObjectEntry(source);
            handler.InitSnapshot(entry);
            mutate();
            return handler.CompareAndWriteDelta(entry).Owner;
        }

        private static void Apply(RefHolder receiver, byte[] delta)
        {
            var handler = UniNetTypeRegistry.Find(typeof(RefHolder));
            var reader = new MessageBufferReader(delta);
            handler.ApplyDelta(receiver, ref reader);
        }

        private static byte[] ForgedDelta(uint mask, ulong netId, byte subId)
        {
            var w = MessageBufferWriter.Create();
            try
            {
                w.WriteUInt32(mask);
                w.WriteUInt64(netId);
                w.WriteByte(subId);
                return w.ToArray();
            }
            finally
            {
                w.Dispose();
            }
        }

        // T1 (되돌림 프로브) — RPC 인자 와이어 = netId 8 + subId 1 + (참조 9) + (null 8). 새 프레임이 아니라 기존 정체성 표현이다.
        [Test]
        public void 참조_RPC_인자는_NetId와_SubId_9바이트로_직렬화되고_수신에서_해석된다()
        {
            var holder = New<RefHolder>("f06-wire");
            var target = New<RefTarget>("f06-wire-target");

            byte[] wire = RefHolder.__UniNetEncode_RpcPair(holder.NetId, holder.SubId, target, null);
            Assert.AreEqual(8 + 1 + 9 + 8, wire.Length, "참조 = 9B(정체성), null = 8B(netId 0 센티널) — 참조마다");

            var expected = MessageBufferWriter.Create();
            try
            {
                expected.WriteUInt64(holder.NetId);
                expected.WriteByte(holder.SubId);
                expected.WriteUInt64(target.NetId);
                expected.WriteByte(target.SubId);
                expected.WriteUInt64(0);           // null 센티널
                CollectionAssert.AreEqual(expected.ToArray(), wire, "와이어 계약 — netId·subId 순서, null 은 netId 0");
            }
            finally
            {
                expected.Dispose();
            }
        }

        // T2 — 해석: 수신측 표에 있는 참조는 그 인스턴스로, 없는 참조는 null 로 복원되고 카운터는 miss 만 센다.
        [Test]
        public void 참조_RPC는_수신측_표에서_컴포넌트로_해석되고_미등록_참조는_null_이다()
        {
            var holder = StartServerFixture(out var channel);
            var target = New<RefTarget>("f06-rpc-target");
            UniNetEnvironment.Server.RegisterSceneObject(target.NetId, new NetworkBehaviour[] { target });
            var wire = RefHolder.__UniNetEncode_RpcPair(holder.NetId, holder.SubId, target, null);

            UniNetDispatch.ServerHandlers()[Id("UniNet.Tests.RefHolder.RpcPair")].Handler(channel.UniNetConnId, wire)
                .GetAwaiter().GetResult();
            UniNetEnvironment.PumpMain();

            Assert.AreEqual(1, holder.PairCalls, "수신 실행");
            Assert.AreSame(target, holder.LastA, "기반 타입(NetworkBehaviour) 인자 — 등록된 인스턴스로 해석");
            Assert.IsNull(holder.LastB, "null 센티널 — 미해석이 아니라 의도된 null");
            Assert.AreEqual(0, UniNetReference.UnresolvedCount, "null 센티널은 미해석으로 세지 않는다");
        }

        // T3 — [Replicated] 참조 필드: 변경 델타가 정체성 9B 를 싣고, 수신 복사본이 대상 인스턴스로 해석한다.
        // 파생 타입 필드(RefTarget)로 검증한다 — 선언 타입이 구체 컴포넌트여도 와이어는 기반 정체성이다.
        [Test]
        public void 리플리케이션_참조_필드는_델타로_동기화되고_수신에서_해석된다()
        {
            var target = New<RefTarget>("f06-repl-target");
            StartClientSide(target);
            var source = New<RefHolder>("f06-repl-source");
            var receiver = New<RefHolder>("f06-repl-receiver");

            byte[] delta = DeltaAfter(source, () => source.Target = target);
            Assert.AreEqual(4 + 9, delta.Length, "델타 = mask 4B + 정체성 9B");

            Apply(receiver, delta);
            Assert.AreSame(target, receiver.Target, "수신측 해석 — 등록된 대상 인스턴스");
            Assert.AreEqual(0, UniNetReference.UnresolvedCount);
        }

        // T4 — 자기 참조: 인코더는 그래프를 걷지 않으므로 재귀 없이 자기 정체성만 쓴다.
        [Test]
        public void 자기_참조_필드는_재귀_없이_자기_인스턴스로_해석된다()
        {
            var self = New<RefHolder>("f06-self");
            StartClientSide(self);
            var receiver = New<RefHolder>("f06-self-receiver");

            byte[] delta = DeltaAfter(self, () => self.Link = self);
            Assert.AreEqual(4 + 9, delta.Length, "자기 참조도 정체성 9B — 순환 없음");

            Apply(receiver, delta);
            Assert.AreSame(self, receiver.Link, "자기 정체성이 수신측에서 그 인스턴스로 해석된다");
        }

        // T5 — 순환 참조(A→B, B→A): 두 정체성 모두 해석되고 인코딩이 종료된다.
        [Test]
        public void 순환_참조는_양방향_모두_해석된다()
        {
            var a = New<RefHolder>("f06-cycle-a");
            var b = New<RefHolder>("f06-cycle-b");
            StartClientSide(a, b);
            var ra = New<RefHolder>("f06-cycle-recv-a");
            var rb = New<RefHolder>("f06-cycle-recv-b");

            byte[] da = DeltaAfter(a, () => a.Link = b);
            byte[] db = DeltaAfter(b, () => b.Link = a);
            Apply(ra, da);
            Apply(rb, db);

            Assert.AreSame(b, ra.Link, "A→B 간선");
            Assert.AreSame(a, rb.Link, "B→A 간선 — 순환이 와이어에 재귀를 만들지 않는다");
            Assert.AreEqual(0, UniNetReference.UnresolvedCount);
        }

        // T6 — 스폰 전(표에 없음)과 디스폰 후(표에서 제거): 둘 다 null + 미해석 카운터, 예외 없음.
        [Test]
        public void 미등록과_디스폰_후_참조는_null_로_해석되고_미해석_카운터가_증가한다()
        {
            var receiver = New<RefHolder>("f06-miss-receiver");
            StartClientSide();

            Apply(receiver, ForgedDelta(1, 987654321UL, 0));   // 한 번도 스폰된 적 없는 NetId (Link)
            Assert.IsNull(receiver.Link, "스폰 전 참조 — null");
            Assert.AreEqual(1, UniNetReference.UnresolvedCount, "미해석 1회");

            var target = New<RefTarget>("f06-despawn-target");
            var client = UniNetEnvironment.Client;
            client.Register(target.NetId, new object[] { target });
            Apply(receiver, ForgedDelta(2, target.NetId, target.SubId));   // Target 필드
            Assert.AreSame(target, receiver.Target, "등록 중에는 해석된다");
            Assert.AreEqual(1, UniNetReference.UnresolvedCount, "해석 성공은 카운터를 올리지 않는다");

            client.Unregister(target.NetId);   // 디스폰 — 표에서 사라진 뒤 같은 정체성은 해석 불가
            Apply(receiver, ForgedDelta(2, target.NetId, target.SubId));
            Assert.IsNull(receiver.Target, "디스폰 후 참조 — null");
            Assert.AreEqual(2, UniNetReference.UnresolvedCount, "디스폰 후 미해석 1회 추가");
        }

        // T7 — 바이트 불변 회귀: 참조를 쓰지 않는 기존 RPC 와이어는 참조 분기 추가 전후로 동일하다.
        [Test]
        public void 참조를_쓰지_않는_기존_RPC_와이어는_불변이다()
        {
            var slave = New<Gen002NestedHost.NestedRpcSlave>("f06-invariant");
            var pos = new Vector3(1.5f, -2.25f, 3.75f);

            byte[] wire = Gen002NestedHost.NestedRpcSlave.__UniNetEncode_RpcPing(slave.NetId, slave.SubId, pos);
            Assert.AreEqual(8 + 1 + 12, wire.Length, "Vector3 인자 와이어 — 참조 분기가 스칼라 경로를 건드리지 않는다");

            var expected = MessageBufferWriter.Create();
            try
            {
                expected.WriteUInt64(slave.NetId);
                expected.WriteByte(slave.SubId);
                expected.WriteSingle(pos.x);
                expected.WriteSingle(pos.y);
                expected.WriteSingle(pos.z);
                CollectionAssert.AreEqual(expected.ToArray(), wire, "기존 메시지 바이트 불변");
            }
            finally
            {
                expected.Dispose();
            }
        }

        /// <summary>Server RPC 수신을 위한 최소 서버 환경 — GeneratorTypeSupportTests.StartRpcFixture 와 같은 순서.</summary>
        private RefHolder StartServerFixture(out RecordingChannel channel)
        {
            System.Reflection.Assembly.Load("UniNet.Tests.Fixtures")
                .GetType("UniNet.Generated.__UniNetRegistration")
                ?.GetMethod("Register")?.Invoke(null, null);
            var server = new NetworkServer();
            UniNetEnvironment.SetServer(server);
            var holder = New<RefHolder>("f06-rpc");
            server.RegisterSceneObject(holder.NetId, new NetworkBehaviour[] { holder });
            channel = new RecordingChannel();
            server.AttachConnection(channel);
            server.OnClientVersionDeclared(channel.UniNetConnId, server.ExpectedProtocolVersion ?? "");
            UniNetEnvironment.PumpMain();
            return holder;
        }
    }
}
