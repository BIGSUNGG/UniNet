using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// UNI-SEC-006 — visibility and ownership baselines must own a per-call batch. A user serializer can call
    /// <see cref="NetworkServer.SetOwner"/> while its object is being written; the nested ownership baseline used to share
    /// the server-wide browser, so the outer recipient's draft was flushed to the nested baseline's recipient (and then
    /// cleared), splitting or leaking the baseline across connections.
    /// </summary>
    public sealed class BaselineBufferIsolationTests
    {
        private const ulong TargetNetId = 0x5EED_0000_0021UL;
        private const ulong OuterNetId = 0x5EED_0000_0022UL;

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
            NestedOwnershipSerializer.Disarm();   // never leak an armed side effect into another test
            UniNetEnvironment.SetServer(_prevServer);
            foreach (var go in _created)
                if (go != null) UnityEngine.Object.DestroyImmediate(go);
            _created.Clear();
        }

        /// <summary>Target (nested transfer) + outer object with two sub-components, so the outer batch holds sub 0 when sub 1 nests.</summary>
        private (NetworkServer Server, RecordingChannel Second, RecordingChannel First) CreateTwoRecipients()
        {
            var server = new NetworkServer { ExpectedProtocolVersion = string.Empty };
            UniNetEnvironment.SetServer(server);

            var targetGo = new GameObject("sec006-target");
            var target = targetGo.AddComponent<SpawnablePlayer>();
            _created.Add(targetGo);
            server.RegisterSceneObject(TargetNetId, new object[] { target });

            var outerGo = new GameObject("sec006-outer");
            var outerPlayer = outerGo.AddComponent<SpawnablePlayer>();
            var probe = outerGo.AddComponent<BaselineNestingProbe>();
            _created.Add(outerGo);
            server.RegisterSceneObject(OuterNetId, new object[] { outerPlayer, probe });   // sub 0 = player, sub 1 = nesting probe

            var chSecond = new RecordingChannel();
            var chFirst = new RecordingChannel();
            server.AttachConnection(chSecond);   // connection order matters: the nested flush visits this one first
            server.AttachConnection(chFirst);
            UniNetEnvironment.PumpMain();

            server.SetOwner(TargetNetId, 0);
            server.SetOwner(OuterNetId, 0);   // release adoption ownership — each test sets exactly the owner it needs
            chSecond.Clear();
            chFirst.Clear();
            return (server, chSecond, chFirst);
        }

        [Test]
        public void 가시성_기준선_중_nested_소유권_기준선은_다른_수신자의_초안을_가져가지_않는다()
        {
            var (server, chSecond, chFirst) = CreateTwoRecipients();
            server.SetOwner(TargetNetId, chFirst.UniNetConnId);   // previous owner = first recipient
            chSecond.Clear();
            chFirst.Clear();

            RemoveVisible(server, chFirst.UniNetConnId, OuterNetId);
            NestedOwnershipSerializer.Arm(server, TargetNetId, chSecond.UniNetConnId);
            Assert.DoesNotThrow(() => server.TickReplication(server.SnapshotObjects(), 1.0));

            Assert.AreEqual(0, CountEntries(chSecond, OuterNetId),
                "가시성 기준선 초안이 중첩 소유권 기준선의 수신자에게 새면 안 된다");
            CollectionAssert.AreEquivalent(new byte[] { 0, 1 }, SubIdsOf(chFirst, OuterNetId),
                "원래 수신자는 두 sub-object 기준선을 모두 받아야 한다 (초안이 중간 flush 로 잘리지 않음)");
            Assert.AreEqual(2, CountEntries(chFirst, OuterNetId), "원래 수신자는 sub-object 당 정확히 한 번 받는다");
        }

        [Test]
        public void 소유권_기준선_중_nested_소유권_기준선은_다른_수신자의_초안을_가져가지_않는다()
        {
            var (server, chSecond, chFirst) = CreateTwoRecipients();

            NestedOwnershipSerializer.Arm(server, TargetNetId, chSecond.UniNetConnId);
            Assert.DoesNotThrow(() => server.SetOwner(OuterNetId, chFirst.UniNetConnId));

            Assert.AreEqual(0, CountEntries(chSecond, OuterNetId),
                "바깥 소유권 기준선 초안이 중첩 기준선의 수신자에게 새면 안 된다");
            CollectionAssert.AreEquivalent(new byte[] { 0, 1 }, SubIdsOf(chFirst, OuterNetId),
                "새 소유자는 두 sub-object 기준선을 모두 받아야 한다");
            Assert.AreEqual(2, CountEntries(chFirst, OuterNetId), "새 소유자는 sub-object 당 정확히 한 번 받는다");
        }

        private static int CountEntries(RecordingChannel ch, ulong netId)
            => ch.Batches.Sum(batch => batch.entries.Count(entry => entry.netId == netId));

        private static HashSet<byte> SubIdsOf(RecordingChannel ch, ulong netId)
            => new HashSet<byte>(ch.Batches.SelectMany(batch => batch.entries)
                .Where(entry => entry.netId == netId).Select(entry => entry.subId));

        /// <summary>Forces a relevance re-entry for one recipient: the ever-visible set stays intact, so the next tick re-sends the baseline.</summary>
        private static void RemoveVisible(NetworkServer server, long connId, ulong netId)
        {
            var visible = (Dictionary<long, HashSet<ulong>>)typeof(NetworkServer)
                .GetField("_visible", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(server);
            Assert.IsTrue(visible.TryGetValue(connId, out var seen), "전제: 수신자의 가시성 집합이 존재한다");
            Assert.IsTrue(seen.Remove(netId), "전제: 대상 객체가 보임 상태였다");
        }
    }
}
