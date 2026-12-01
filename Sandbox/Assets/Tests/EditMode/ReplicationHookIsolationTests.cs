using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UniNet.Core;
using UniNet.Core.Hosting;

namespace UniNet.Tests
{
    /// <summary>
    /// UNI-PERF-013 — the hook isolation is a property of the WHOLE class of user hooks, not of the call sites that happened to
    /// be patched. Every member of the replication policy/spawn contract that the tick reads — <c>NetworkUpdateFrequencyHz</c>,
    /// <c>NetworkReplicationDelivery</c>, <c>NetworkPriority</c>, <c>IsNetworkRelevant</c>, <c>IsNetworkDormant</c>, and
    /// <c>GetSpawnTransform</c> — is read through one guarded access path (object pass, delivery pass, grid refresh), so each
    /// one throwing must: ① leave the tick running to its tail flush, ② still deliver the other objects' deltas in the same
    /// tick, ③ be observable through the skip counters, and ④ re-produce the skipped object's delta on the NEXT tick without
    /// another field change (the pre-compare snapshot comes back instead of vanishing with the advanced one).
    /// Parameterized so a future hook added to the contract fails here by addition, not by a forgotten call site.
    /// </summary>
    public sealed class ReplicationHookIsolationTests
    {
        private const ulong ArmedNetId = 0x5EED_0000_0013UL;
        private const ulong HealthyNetId = 0x5EED_0000_0023UL;

        private Action<Exception> _prevFault;
        private List<Exception> _faults;

        [SetUp]
        public void CaptureEnvironment()
        {
            _prevFault = UniNetEnvironment.LogFault;
            _faults = new List<Exception>();
            UniNetEnvironment.LogFault = _faults.Add;   // skipped hooks are reported, not fatal — collected so the log path is proven
            UniNetTypeRegistry.Register(typeof(HookThing), new HookThingHandler());
            LogThrottle.ResetForTests();
            UniNetEnvironment.PumpMain();
        }

        [TearDown]
        public void RestoreEnvironment()
        {
            UniNetEnvironment.LogFault = _prevFault;
            UniNetEnvironment.PumpMain();   // drain anything a failing assert left behind — no cross-test leakage
        }

        private static (NetworkServer Server, HookThing Armed, HookThing Healthy, ProbeChannel Ch) Setup()
        {
            UniNetEnvironment.PumpMain();
            var server = new NetworkServer { ExpectedProtocolVersion = string.Empty };
            var armed = new HookThing();
            var healthy = new HookThing();
            server.RegisterSceneObject(ArmedNetId, new object[] { armed });
            server.RegisterSceneObject(HealthyNetId, new object[] { healthy });
            var ch = new ProbeChannel();
            Assert.AreNotEqual(0, server.AttachConnection(ch), "정상 큐에서 입장은 수락된다");
            server.OnClientVersionDeclared(ch.UniNetConnId, server.ExpectedProtocolVersion);
            UniNetEnvironment.PumpMain();   // catch-up baseline runs while nothing is armed
            Clear(ch);
            return (server, armed, healthy, ch);
        }

        [TestCase(HookKind.UpdateFrequencyHz)]
        [TestCase(HookKind.Delivery)]
        [TestCase(HookKind.Priority)]
        [TestCase(HookKind.Relevant)]
        [TestCase(HookKind.Dormant)]
        [TestCase(HookKind.SpawnTransform)]
        public void 사용자_훅_6종이_각각_던져도_틱은_완주하고_스킵된_델타는_다음_틱에_재시도된다(HookKind hook)
        {
            var (server, armed, healthy, ch) = Setup();

            // GetSpawnTransform is only reachable through the cull test (grid disabled here) — give the object a cull radius and
            // the connection a viewer at the same spot, so the relevance pass really reads the hook.
            if (hook == HookKind.SpawnTransform)
            {
                armed.CullDistance = 50f;
                server.SetViewerPosition(ch.UniNetConnId, 0f, 0f, 0f);
            }

            armed.Value = 5;
            healthy.Value = 7;
            armed.Armed = hook;
            Clear(ch);

            // ① tick completes — the throw is a skip, never an abort. ② the other object's delta still goes out. ③ the skip is
            // counted (and reported through the throttled log).
            Assert.DoesNotThrow(() => server.TickReplication(server.SnapshotObjects(), 1.0),
                $"{hook}: 사용자 훅 예외는 복제 틱을 중단시키지 않는다");
            Assert.AreEqual(1, armed.HookAttempts, $"{hook}: 훅이 정확히 한 번 던져 격리 경로가 실행됐다");
            Assert.GreaterOrEqual(server.VisibilitySkippedCount + server.DeliverySkippedCount, 1,
                $"{hook}: 스킵이 카운터로 관측된다");
            Assert.GreaterOrEqual(CountNetId(ch, HealthyNetId), 1, $"{hook}: 같은 틱의 다른 객체 델타는 전송된다");
            Assert.GreaterOrEqual(ch.BatchMessages, 1, $"{hook}: 틱 꼬리의 배치 플러시도 완주한다");
            Assert.IsTrue(_faults.Any(x => x.Message.Contains("스킵")), $"{hook}: 스킵이 스로틀 로그로 보고된다");

            // ④ nothing changes except the arm flag: the skipped object's delta must still reach the wire.
            armed.Armed = null;
            Clear(ch);
            Assert.DoesNotThrow(() => server.TickReplication(server.SnapshotObjects(), 2.0),
                $"{hook}: 예외가 사라진 틱은 정상 완주한다");
            Assert.GreaterOrEqual(CountNetId(ch, ArmedNetId), 1,
                $"{hook}: 스킵된 객체의 델타는 다음 틱에 재시도된다 (필드 변경 없이)");
            Assert.AreEqual(5, LastValue(ch, ArmedNetId), $"{hook}: 재시도된 델타는 현재 값을 나른다");
        }

        [Test]
        public void 전달_패스에서_건너뛴_후보는_스냅샷이_되돌아가_다음_틱에_같은_델타를_다시_만든다()
        {
            var (server, armed, healthy, ch) = Setup();
            server.ReplicationBudgetPerTickBytes = 4;   // fits exactly one 4-byte delta — the second candidate is deferred
            healthy.Priority = 9f;                      // tick 1: the healthy delta goes first, so the armed one is deferred
            armed.Value = 5;
            healthy.Value = 7;
            server.TickReplication(server.SnapshotObjects(), 1.0);
            Assert.AreEqual(1, server.DeferredSendCount, "전제: 예산을 넘긴 후보가 다음 틱으로 연기된다");
            Assert.AreEqual(0, CountNetId(ch, ArmedNetId), "전제: 연기된 후보는 그 틱에 전송되지 않는다");

            // Tick 2 — the hook throws in BOTH passes. The object pass costs the object (no new candidate is produced) and the
            // carried deferral is skipped on the delivery pass, where its pre-compare snapshot is handed back.
            armed.Armed = HookKind.Dormant;
            Clear(ch);
            Assert.DoesNotThrow(() => server.TickReplication(server.SnapshotObjects(), 2.0),
                "전달 패스의 훅 예외도 틱을 중단시키지 않는다");
            Assert.AreEqual(2, armed.HookAttempts, "전제: 객체 패스와 전달 패스에서 각각 한 번 던졌다");
            Assert.AreEqual(1, server.VisibilitySkippedCount, "객체 패스의 예외는 가시성 스킵으로 격리된다");
            Assert.AreEqual(1, server.DeliverySkippedCount, "후보 단위 스킵이 전달 스킵 카운터로 관측된다");
            Assert.AreEqual(0, server.DeferredSendCount, "전제: 건너뛴 후보는 큐에 남지 않는다 — 재시도는 스냅샷 되돌림으로 수렴한다");

            // Tick 3 — disarmed and NOTHING changed: only the rolled-back snapshot can make the compare re-produce the delta.
            armed.Armed = null;
            server.ReplicationBudgetPerTickBytes = 0;
            Clear(ch);
            Assert.DoesNotThrow(() => server.TickReplication(server.SnapshotObjects(), 3.0));
            Assert.GreaterOrEqual(CountNetId(ch, ArmedNetId), 1,
                "되돌린 스냅샷으로 같은 델타가 다음 틱에 다시 만들어져 전송된다 (조용한 유실 없음)");
            Assert.AreEqual(5, LastValue(ch, ArmedNetId), "재시도된 델타는 현재 값을 나른다");
        }

        [Test]
        public void 그리드_갱신의_스폰훅_예외는_해당_객체만_격리하고_틱을_중단시키지_않는다()
        {
            var (server, armed, healthy, ch) = Setup();
            server.SetVisibilityGrid(10f, 50f);   // grid refresh runs BEFORE the tick's try/finally — the worst case for a hook throw
            armed.Value = 5;
            healthy.Value = 7;
            armed.Armed = HookKind.SpawnTransform;
            Clear(ch);

            Assert.DoesNotThrow(() => server.TickReplication(server.SnapshotObjects(), 1.0),
                "그리드 갱신의 스폰 훅 예외도 복제 틱을 중단시키지 않는다");
            Assert.AreEqual(1, armed.HookAttempts, "전제: 그리드 갱신이 스폰 훅을 실제로 읽었다");
            Assert.AreEqual(1, server.VisibilitySkippedCount, "그리드 스폰 훅 스킵이 가시성 스킵으로 관측된다");
            Assert.GreaterOrEqual(CountNetId(ch, HealthyNetId), 1, "같은 틱의 정상 객체 델타는 전송된다");
            Assert.GreaterOrEqual(CountNetId(ch, ArmedNetId), 1, "스폰 훅이 던진 객체는 격자 밖으로 사라지지 않고 계속 복제된다");
        }

        private static void Clear(ProbeChannel ch)
        {
            ch.Values.Clear();
            ch.Entries.Clear();
            ch.BatchMessages = 0;
        }

        private static int CountNetId(ProbeChannel ch, ulong netId)
        {
            int count = 0;
            foreach (var entry in ch.Entries)
                if (entry.Id == netId) count++;
            return count;
        }

        private static int LastValue(ProbeChannel ch, ulong netId)
            => ch.Values.LastOrDefault(x => x.Id == netId).Value;
    }

    /// <summary>Which user hook is armed to throw — one case per member of the replication policy/spawn contract.</summary>
    public enum HookKind
    {
        UpdateFrequencyHz,
        Delivery,
        Priority,
        Relevant,
        Dormant,
        SpawnTransform,
    }

    /// <summary>
    /// Engine-free replicated object whose hooks each throw on demand. Only the armed member throws, so a case can attribute the
    /// skip to exactly one contract member (<see cref="HookAttempts"/> counts the throws).
    /// </summary>
    internal sealed class HookThing : IUniNetReplicationPolicy, IUniNetSpawnTransform
    {
        public int Value;
        public HookKind? Armed;   // null = no hook throws
        public int HookAttempts;
        public float Priority = 1f;
        public float CullDistance;

        private void Tick(HookKind hook)
        {
            if (Armed != hook) return;
            HookAttempts++;
            throw new InvalidOperationException($"PERF-013 probe fault (user {hook} hook)");
        }

        public float NetworkPriority { get { Tick(HookKind.Priority); return Priority; } }
        public float NetworkUpdateFrequencyHz { get { Tick(HookKind.UpdateFrequencyHz); return 0f; } }
        public Delivery NetworkReplicationDelivery { get { Tick(HookKind.Delivery); return Delivery.ReliableOrdered; } }
        public float NetworkCullDistance => CullDistance;
        public bool IsNetworkDormant { get { Tick(HookKind.Dormant); return false; } }
        public bool IsNetworkRelevant(long viewerConnId) { Tick(HookKind.Relevant); return true; }

        public void GetSpawnTransform(out float px, out float py, out float pz,
            out float qx, out float qy, out float qz, out float qw)
        {
            Tick(HookKind.SpawnTransform);
            px = py = pz = 0f;
            qx = qy = qz = 0f;
            qw = 1f;
        }
    }

    /// <summary>
    /// Hand-written handler that replaces the snapshot array exactly like the generated compare does — that is the contract the
    /// rollback relies on (restoring the reference is an exact undo, no in-place mutation to unwind).
    /// </summary>
    internal sealed class HookThingHandler : UniNetReplicationHandler
    {
        public HookThingHandler()
        {
            HasFields = true;
            MethodId = 91013;
        }

        public override void InitSnapshot(NetworkServer.SubObjectEntry sub)
            => sub.Snapshot = new object[] { ((HookThing)sub.Instance).Value };

        public override void InitClientSnapshot(object instance) { }

        public override (byte[] Owner, byte[] Others) CompareAndWriteDelta(NetworkServer.SubObjectEntry sub)
        {
            int value = ((HookThing)sub.Instance).Value;
            if ((int)sub.Snapshot[0] == value) return (null, null);
            sub.Snapshot = new object[] { value };   // fresh array — the generated compare's shape
            byte[] payload = Encode(value);
            return (payload, payload);
        }

        public override byte[] WriteFull(object instance, bool isOwner) => Encode(((HookThing)instance).Value);

        public override void ApplyDelta(object instance, ref MessageProtocol.Serialize.MessageBufferReader reader)
            => ((HookThing)instance).Value = reader.ReadInt32();

        private static byte[] Encode(int value)
        {
            var payload = new byte[4];
            BitConverter.GetBytes(value).CopyTo(payload, 0);
            return payload;
        }
    }
}
