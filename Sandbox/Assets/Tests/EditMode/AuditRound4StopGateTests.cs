using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UniNet.Tests
{
    /// <summary>
    /// Round 4 audit — ARCH-010. The synchronous <c>UniNetManager.ServerStop()</c> swept dynamic spawns
    /// unconditionally while <c>ServerStopAsync()</c> gated the sweep on "this call actually stopped a server"
    /// (r26 I-1). A client-only process calling the sync stop therefore had its replicated mirrors destroyed,
    /// contradicting the documented stop contract (idempotent — nothing happens when not listening). These pin
    /// the gate on the synchronous path: a client-only stop keeps mirrors, a server stop still cleans up.
    /// </summary>
    public sealed class AuditRound4StopGateTests
    {
        [SetUp]
        public void IsolateEnvironment()
        {
            UniNetEnvironment.SetServer(null);
            UniNetEnvironment.SetClient(null);
        }

        [TearDown]
        public void Cleanup()
        {
            UniNetEnvironment.SetServer(null);
            UniNetEnvironment.SetClient(null);
        }

        [Test]
        public void 클라_전용_ServerStop은_동적_미러를_보존한다()
        {
            UniNetEnvironment.SetClient(new NetworkClient());   // client-only process: no server, no listen handle
            var mirror = new GameObject("r4-client-mirror");
            mirror.AddComponent<HealthTank>().AssignNetId(920001);

            try
            {
                Assert.DoesNotThrow(() => UniNetManager.ServerStop());

                Assert.IsFalse(mirror == null, "리슨 중이 아닌 ServerStop 은 클라 동적 미러를 파괴하지 않는다 (r26 I-1)");
                Assert.IsNull(UniNetEnvironment.Server, "정지 호출 자체는 환경 서버 참조를 해제한다");
            }
            finally
            {
                if (mirror != null) Object.DestroyImmediate(mirror);
            }
        }

        [Test]
        public void 서버_상태의_ServerStop은_동적_원본을_정리한다()
        {
            UniNetEnvironment.SetServer(new NetworkServer());
            var original = new GameObject("r4-server-original");
            original.AddComponent<HealthTank>().AssignNetId(920002);

            try
            {
                Assert.DoesNotThrow(() => UniNetManager.ServerStop());

                Assert.IsTrue(original == null, "서버를 실제로 정지한 호출은 동적 원본을 정리한다 (LIF-001)");
                Assert.IsNull(UniNetEnvironment.Server, "환경 서버 참조 해제");
            }
            finally
            {
                if (original != null) Object.DestroyImmediate(original);
            }
        }
    }
}
