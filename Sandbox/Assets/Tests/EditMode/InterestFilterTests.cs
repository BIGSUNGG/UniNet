using System;
using DRPC;
using MessageProtocol.Serialize;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// F01 RPC interest filter — the broadcast send path must be byte-for-byte unchanged while the filter is off, and must
    /// drop only far / unspawned recipients (never the whole frame) while it is on. Verdict caching is per replication frame.
    /// </summary>
    public sealed class InterestFilterTests
    {
        [SetUp]
        public void RegisterGeneratedCode()
        {
            global::UniNet.Generated.__UniNetRegistration.Register();
            UniNetEnvironment.PendingInterestFilter.Enabled = false;   // every test starts from the shipped default (off)
        }

        [Test]
        public void 기본값은_꺼짐이고_판정_비용이_없다()
        {
            var options = new InterestFilterOptions();
            Assert.IsFalse(options.Enabled, "기본값 — 꺼짐");
            Assert.AreEqual(64f, options.CellSize, "기본 셀 크기");
            Assert.AreEqual(9, options.MaxCellsPerObject, "기본 관심 셀 수(자기 + 이웃)");
            Assert.IsFalse(options.IncludeUnspawnedObservers, "기본값 — 미스폰 연결 제외");

            var server = new NetworkServer();
            Assert.IsFalse(server.InterestFilter.Enabled, "새 서버의 필터도 꺼짐");
            Assert.IsNull(server.ReceiverFilter, "꺼져 있으면 어댑터 자체가 없다 (핫패스 분기 1회)");
            Assert.AreEqual(0, server.BroadcastSkippedCount, "꺼져 있으면 건너뛴 브로드캐스트 0");
        }

        [Test]
        public void 꺼져_있으면_수신자_수가_그대로이고_채널이_감싸지지_않는다()
        {
            var server = new NetworkServer();
            var target = SceneObject(server, "if-off-target", 0f);
            var a = Connect(server);
            var b = Connect(server);

            Assert.IsTrue(ReferenceEquals(server.SnapshotConnections()[0].Channel, a),
                "필터 off — 채널 원본 그대로(데코레이터 할당 0)");
            Broadcast(server, target.NetId);

            Assert.AreEqual(1, a.RpcSends.Count, "필터 off — 첫 연결 전송");
            Assert.AreEqual(1, b.RpcSends.Count, "필터 off — 둘째 연결 전송");
            Assert.AreEqual(0, server.BroadcastSkippedCount, "필터 off — 카운터 증가 없음");
        }

        [Test]
        public void 켜면_관심_셀_밖_연결은_제외된다()
        {
            var server = new NetworkServer();
            server.InterestFilter.Enabled = true;   // read on every send — attaching first would change nothing
            server.InterestFilter.CellSize = 64f;   // x=10 → cell 0, x=500 → cell 7
            server.InterestFilter.MaxCellsPerObject = 9;   // radius 1 cell

            var target = SceneObject(server, "if-on-target", 10f);
            var near = Connect(server);
            var far = Connect(server);
            var nearPlayer = SceneObject(server, "if-on-near-player", 0f);
            var farPlayer = SceneObject(server, "if-on-far-player", 500f);
            server.SetPlayerObject(near.UniNetConnId, nearPlayer.NetId);
            server.SetPlayerObject(far.UniNetConnId, farPlayer.NetId);

            Broadcast(server, target.NetId);

            Assert.AreEqual(1, near.RpcSends.Count, "관찰자가 대상과 같은 셀 — 전송");
            Assert.AreEqual(0, far.RpcSends.Count, "관찰자가 7셀 떨어짐(반경 1) — 제외");
            Assert.AreEqual(1, server.BroadcastSkippedCount, "제외된 대상 1건 — 진단 카운터");
        }

        [Test]
        public void 자기_오브젝트는_반경_0에서도_받는다()
        {
            var server = new NetworkServer();
            server.InterestFilter.Enabled = true;
            server.InterestFilter.CellSize = 1f;           // tight cells — x=10 → cell 10
            server.InterestFilter.MaxCellsPerObject = 1;   // radius 0 — only the object's own cell

            var player = SceneObject(server, "if-self-player", 10f);
            var ch = Connect(server);
            server.SetPlayerObject(ch.UniNetConnId, player.NetId);
            var other = SceneObject(server, "if-self-other", 100f);   // 90 cells away

            Broadcast(server, player.NetId);
            Broadcast(server, other.NetId);

            Assert.AreEqual(1, ch.RpcSends.Count, "자기 오브젝트 — 자기 자신은 항상 대상");
            Assert.AreEqual(1, server.BroadcastSkippedCount, "90셀 떨어진 오브젝트 1건만 제외");
        }

        [Test]
        public void 미스폰_연결은_기본_제외되고_옵션으로_포함된다()
        {
            // (a) 기본 — 대상이 그 연결에 스폰되지 않았으면(캐치업 이전) 보내지 않는다
            var excluded = new NetworkServer();
            excluded.InterestFilter.Enabled = true;
            var skipTarget = SceneObject(excluded, "if-skip-target", 0f);
            var skipChannel = Connect(excluded, catchUp: false);
            excluded.SetPlayerObject(skipChannel.UniNetConnId, skipTarget.NetId);

            Broadcast(excluded, skipTarget.NetId);

            Assert.AreEqual(0, skipChannel.RpcSends.Count, "미스폰 연결 — 기본 제외");
            Assert.AreEqual(1, excluded.BroadcastSkippedCount, "미스폰 연결 1건 — 카운터");

            // (b) 옵션 on — 스폰 여부와 무관하게 관심 판정만 한다
            var included = new NetworkServer();
            included.InterestFilter.Enabled = true;
            included.InterestFilter.IncludeUnspawnedObservers = true;
            var includeTarget = SceneObject(included, "if-include-target", 0f);
            var includeChannel = Connect(included, catchUp: false);
            included.SetPlayerObject(includeChannel.UniNetConnId, includeTarget.NetId);

            Broadcast(included, includeTarget.NetId);

            Assert.AreEqual(1, includeChannel.RpcSends.Count, "옵션 on — 미스폰 연결도 관심 안이면 전송");
            Assert.AreEqual(0, included.BroadcastSkippedCount, "옵션 on — 제외 없음");
        }

        [Test]
        public void 어댑터가_던지면_그_브로드캐스트만_전송하지_않는다()
        {
            var server = new NetworkServer();
            var target = SceneObject(server, "if-throw-target", 0f);
            server.ReceiverFilter = new ThrowingFilter();   // explicit adapter — active even with InterestFilter off

            // LogFault is a global sink (Unity logs it); a test must not fail on that log line.
            var previousFault = UniNetEnvironment.LogFault;
            UniNetEnvironment.LogFault = _ => { };
            try
            {
                var a = Connect(server);
                var b = Connect(server);
                Broadcast(server, target.NetId);
                Broadcast(server, target.NetId + 1);   // the frame keeps running — the next broadcast is still attempted

                Assert.AreEqual(0, a.RpcSends.Count, "예외 — 첫 연결 전송 0");
                Assert.AreEqual(0, b.RpcSends.Count, "예외 — 둘째 연결 전송 0");
                Assert.AreEqual(4, server.BroadcastSkippedCount, "예외 — 브로드캐스트 2회 × 연결 2 = 4건 카운터(프레임은 계속 진행)");
            }
            finally { UniNetEnvironment.LogFault = previousFault; }
        }

        [Test]
        public void 판정은_프레임_안에서_한_번만_평가된다()
        {
            var server = new NetworkServer();
            var counting = new CountingFilter();
            server.ReceiverFilter = counting;
            var target = SceneObject(server, "if-cache-target", 0f);
            var ch = Connect(server);

            Broadcast(server, target.NetId);
            Broadcast(server, target.NetId);
            Assert.AreEqual(1, counting.Calls, "같은 프레임의 같은 (연결,오브젝트) — 판정 1회");
            Assert.AreEqual(2, ch.RpcSends.Count, "캐시는 판정만 줄인다 — 전송은 2건");

            server.TickReplication(server.SnapshotObjects(), 1.0);   // frame boundary
            Broadcast(server, target.NetId);
            Assert.AreEqual(2, counting.Calls, "다음 프레임 — 다시 1회 판정");
            Assert.AreEqual(3, ch.RpcSends.Count, "전송 3건");
        }

        [Test]
        public void 시스템_와이어는_필터가_켜져도_그대로_통과한다()
        {
            var server = new NetworkServer();
            server.InterestFilter.Enabled = true;
            server.InterestFilter.CellSize = 1f;
            server.InterestFilter.MaxCellsPerObject = 1;   // 반경 0 — 이 연결로 가는 게임 RPC 였다면 드롭된다

            var target = SceneObject(server, "if-sys-target", 0f);
            var farPlayer = SceneObject(server, "if-sys-far", 100f);
            var ch = Connect(server);
            server.SetPlayerObject(ch.UniNetConnId, farPlayer.NetId);

            var writer = MessageBufferWriter.Create();
            byte[] payload;
            try
            {
                writer.WriteUInt64(target.NetId);   // 게임 RPC 모양의 본문 — 데코레이터는 파싱조차 하지 않아야 한다
                writer.WriteByte(0);
                payload = writer.ToArray();
            }
            finally { writer.Dispose(); }

            server.SnapshotConnections()[0].Channel.UniNetSend(UniNetWireIds.TimeSync, payload, RpcDeliveryMode.ReliableOrdered);

            Assert.AreEqual(1, ch.RpcSends.Count, "시스템 와이어(methodId < 64) — 필터 판정 없이 통과");
            Assert.AreEqual(UniNetWireIds.TimeSync, ch.RpcSends[0].methodId, "원래 methodId 그대로");
            Assert.AreEqual(0, server.BroadcastSkippedCount, "시스템 와이어 — 건너뜀 카운터 0");
        }

        [Test]
        public void 관심_반경_표는_옵션_값에서_문서대로_유도된다()
        {
            // side = floor(sqrt(MaxCellsPerObject)), 짝수면 1 감소, 최대 33 — radius = (side-1)/2
            Assert.AreEqual(0, RpcInterestFilter.RadiusCells(0), "0 — 자기 셀");
            Assert.AreEqual(0, RpcInterestFilter.RadiusCells(1), "1 — 자기 셀(반경 0)");
            Assert.AreEqual(0, RpcInterestFilter.RadiusCells(4), "4 — side 2 → 1(짝수 감소)");
            Assert.AreEqual(0, RpcInterestFilter.RadiusCells(8), "8 — side 2 → 1 → 반경 0");
            Assert.AreEqual(1, RpcInterestFilter.RadiusCells(9), "기본값 9 — 3×3");
            Assert.AreEqual(2, RpcInterestFilter.RadiusCells(25), "25 — 5×5");
            Assert.AreEqual(15, RpcInterestFilter.RadiusCells(1088), "1088 — side 32 → 31");
            Assert.AreEqual(16, RpcInterestFilter.RadiusCells(1089), "1089 — 33×33, 상한 도달");
            Assert.AreEqual(16, RpcInterestFilter.RadiusCells(4096), "상한 33셀 밖은 더 넓히지 않는다");
        }

        [Test]
        public void InterestFilter_null_대입은_송신_경로를_깨뜨리지_않는다()
        {
            var server = new NetworkServer();
            server.InterestFilter = null;   // round 3 SEC-004 — the setter still accepts it; the read path must not fault

            Assert.IsNull(server.ReceiverFilter, "null 옵션 = 옵션 없음 — 어댑터 미생성(레거시 경로)");
            Assert.DoesNotThrow(() => server.AllowsGameSend(1L, 7UL, GameMethodId), "판정 경로 NRE 0");
            Assert.IsTrue(server.AllowsGameSend(1L, 7UL, GameMethodId), "필터 없음 — 그대로 전송");

            var target = SceneObject(server, "if-null", 0f);
            var ch = Connect(server);
            Assert.IsTrue(ReferenceEquals(server.SnapshotConnections()[0].Channel, server.SnapshotConnections()[0].RawChannel),
                "null 옵션 — 채널 데코레이터 없음(필터 판정 진입 0)");

            Assert.DoesNotThrow(() => Broadcast(server, target.NetId), "브로드캐스트 경로에서도 NRE 0");
            Assert.AreEqual(1, ch.RpcSends.Count, "레거시 경로 — 그대로 전송");
        }

        private static SpawnablePlayer SceneObject(NetworkServer server, string name, float x)
        {
            var comp = ReplicationTestSupport.RegisterScene<SpawnablePlayer>(server, name);
            comp.transform.position = new Vector3(x, 0f, 0f);
            return comp;
        }

        private static RecordingChannel Connect(NetworkServer server, bool catchUp = true)
        {
            var channel = new RecordingChannel();
            server.AttachConnection(channel);
            server.OnClientVersionDeclared(channel.UniNetConnId, server.ExpectedProtocolVersion ?? "");   // CON-001 — fake channels declare too
            if (catchUp) UniNetEnvironment.PumpMain();   // seed _visible so the object counts as spawned to this connection
            return channel;
        }

        /// <summary>The generated ClientRpc broadcast loop, with this suite's method id (above the reserved system range).</summary>
        private static void Broadcast(NetworkServer server, ulong netId)
        {
            var writer = MessageBufferWriter.Create();
            byte[] payload;
            try
            {
                writer.WriteUInt64(netId);
                writer.WriteByte(0);
                payload = writer.ToArray();
            }
            finally { writer.Dispose(); }

            foreach (var conn in server.SnapshotConnections())
                conn.Channel.UniNetSend(GameMethodId, payload, RpcDeliveryMode.ReliableOrdered);
        }

        private const int GameMethodId = 120;   // >= UniNetWireIds.ReservedMethodIdBoundary — a generated game RPC

        private sealed class ThrowingFilter : IReceiverFilterAdapter
        {
            public bool ShouldSend(long connId, ulong netId, int methodId)
                => throw new InvalidOperationException("filter fault under test");
        }

        private sealed class CountingFilter : IReceiverFilterAdapter
        {
            internal int Calls;

            public bool ShouldSend(long connId, ulong netId, int methodId)
            {
                Calls++;
                return true;
            }
        }
    }
}
