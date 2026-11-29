using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// Round 3 audit — ARCH-008. <c>UniNetManager.SweepDynamicSpawns()</c> walks a FindObjectsByType snapshot and calls
    /// <c>nb.gameObject</c> on every dynamic spawn. Two components on one GameObject occupy two snapshot entries; the
    /// first entry's DestroyImmediate takes the whole GameObject, so the second entry is a destroyed component and the
    /// read throws MissingReferenceException — the sweep dies mid-loop, every later dynamic object survives, and the
    /// exception escapes ServerStop()/ServerStopAsync() (EditMode: DestroyImmediate; the PlayMode evidence is the
    /// shutdown path, where a destroyed sibling component can still sit in the snapshot). The client twin already
    /// skipped destroyed components; this pins the same guard on the server sweep, with a third object after the
    /// destroyed pair proving the loop continues.
    /// </summary>
    public sealed class AuditRound3SweepTests
    {
        [SetUp]
        public void IsolateEnvironment() => UniNetEnvironment.SetServer(null);

        [TearDown]
        public void Cleanup() => UniNetEnvironment.SetServer(null);

        [Test]
        public void 동적_스윕은_이미_파괴된_컴포넌트를_건너뛰고_나머지를_정리한다()
        {
            // ARCH-010 — the stop sweep runs only when the call actually stopped a server (r26 I-1 gate),
            // so attach one before exercising the sweep itself.
            UniNetEnvironment.SetServer(new NetworkServer());

            // Snapshot-array order of the two components is not guaranteed, so the pair is built to fail either way:
            // whichever slot the loop reaches second is already destroyed by the first slot's GameObject destroy.
            var pair = new GameObject("r3-sweep-pair");
            pair.AddComponent<MovementBrain>().AssignNetId(910001);
            pair.AddComponent<HealthTank>().AssignNetId(910001);   // multi-component shares the parent's netId

            var leave = new GameObject("r3-sweep-leave");
            var after = leave.AddComponent<HealthTank>();
            after.AssignNetId(910002);                            // swept only if the loop survives the destroyed entry

            try
            {
                Assert.DoesNotThrow(() => UniNetManager.ServerStop(),
                    "파괴된 컴포넌트에서 MissingReferenceException 이 새면 안 된다");

                Assert.IsTrue(after == null, "파괴된 컴포넌트 뒤의 다음 동적 오브젝트까지 스윕됐다");
                Assert.IsTrue(pair == null, "다중 컴포넌트 오브젝트도 정리됐다");
            }
            finally
            {
                if (pair != null) Object.DestroyImmediate(pair);
                if (leave != null) Object.DestroyImmediate(leave);
            }
        }
    }
}
