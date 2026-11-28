using System;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using UniNet.Core;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// Round-1 audit regressions (2026-11-28) — SEC-001 grace-session consumption, ARCH-001 ownership moved during the
    /// Validate await, and ARCH-002 scene-transition pinning when a load-scene send throws.
    /// </summary>
    public sealed class AuditRound1RegressionTests
    {
        private NetworkServer _prevServer;
        private NetworkClient _prevClient;
        private Action<Exception> _prevLogFault;

        [SetUp]
        public void SetUp()
        {
            _prevServer = UniNetEnvironment.Server;
            _prevClient = UniNetEnvironment.Client;
            _prevLogFault = UniNetEnvironment.LogFault;
            NetworkServer.ResetRejectionLogThrottleForTests();
            global::UniNet.Generated.__UniNetRegistration.Register();
            UniNetEnvironment.SetServer(null);
            UniNetEnvironment.SetClient(null);
        }

        [TearDown]
        public void TearDown()
        {
            UniNetEnvironment.SetServer(_prevServer);
            UniNetEnvironment.SetClient(_prevClient);
            UniNetEnvironment.LogFault = _prevLogFault;
        }

        private static NetworkServer NewServer() => new NetworkServer { SessionGraceSeconds = 30.0 };

        /// <summary>Attaches a channel and completes CON-001 approval, so the connection may touch game data.</summary>
        private static RecordingChannel AttachApproved(NetworkServer server)
        {
            var ch = new RecordingChannel();
            server.AttachConnection(ch);
            server.OnClientVersionDeclared(ch.UniNetConnId, server.ExpectedProtocolVersion ?? string.Empty);
            UniNetEnvironment.PumpMain();
            return ch;
        }

        // ── SEC-001 ────────────────────────────────────────────────────────────────────────────────────────────────
        // The resume request rides the hub constructor, so it arrives BEFORE CON-001 approval. Consuming the grace
        // session on that path let a half-open connection burn the victim's window and inherit its ownership.
        [Test]
        public void 승인_전_연결의_재개_요청은_세션을_소모하지_않는다()
        {
            var server = NewServer();
            UniNetEnvironment.SetServer(server);
            var chA = AttachApproved(server);
            string token = server.SnapshotConnections()[0].SessionToken;
            Assert.IsNotEmpty(token, "재개 토큰이 발급돼야 한다");

            server.DetachConnection(chA);
            UniNetEnvironment.PumpMain();

            var chB = new RecordingChannel();
            server.AttachConnection(chB);   // 아직 승인 전 — 선언도 하지 않았다

            var refused = server.ResumeSession(token, chB.UniNetConnId);
            Assert.AreEqual(GraceResumeResult.SessionNotFound, refused, "승인 전 재개는 재시도 가능한 거부여야 한다 (세션 보존)");

            server.OnClientVersionDeclared(chB.UniNetConnId, server.ExpectedProtocolVersion ?? string.Empty);
            UniNetEnvironment.PumpMain();
            Assert.AreEqual(GraceResumeResult.Reattached, server.ResumeSession(token, chB.UniNetConnId),
                "승인 후 정품 클라이언트는 같은 토큰으로 재개된다 (세션이 남아 있어야 한다)");
        }

        // ── ARCH-001 ──────────────────────────────────────────────────────────────────────────────────────────────
        // The arrival check only proves who owned the object when the frame landed; a transfer during the Validate await
        // must not let the previous owner run the implementation.
        [Test]
        public void 검증_대기_중_소유권이_바뀌면_구현이_실행되지_않는다()
        {
            var server = NewServer();
            UniNetEnvironment.SetServer(server);
            var ch1 = AttachApproved(server);
            var ch2 = AttachApproved(server);

            var player = ReplicationTestSupport.RegisterScene<AuditDeferPlayer>(server, "defer");
            try
            {
                Assert.IsTrue(server.SetOwner(player.NetId, ch1.UniNetConnId), "1번 연결을 소유자로 지정");
                player.Gate = new TaskCompletionSource<bool>();

                Task dispatch = AuditDeferPlayer.__UniNetServerDispatch_RpcPunch(player, ch1.UniNetConnId, 7);
                Assert.IsFalse(dispatch.IsCompleted, "Validate await 에서 멈춰 있어야 한다");

                Assert.IsTrue(server.SetOwner(player.NetId, ch2.UniNetConnId), "대기 중 소유권 이전");
                player.Gate.SetResult(true);
                dispatch.GetAwaiter().GetResult();

                Assert.AreEqual(0, player.PunchCalls, "이전 소유자의 구현 호출은 차단된다");
            }
            finally
            {
                player.Gate.TrySetResult(true);   // 실패 경로에서 대기 중인 태스크를 남기지 않는다
                UnityEngine.Object.DestroyImmediate(player.gameObject);
            }
        }

        // ── ARCH-002 ──────────────────────────────────────────────────────────────────────────────────────────────
        // A load-scene send that throws used to leave the awaited entry behind, so the pending scene never cleared and
        // every later transition threw "another transition is in flight".
        [Test]
        public void 씬_로드_송신_실패는_다음_전환을_막지_않는다()
        {
            var server = NewServer();
            UniNetEnvironment.SetServer(server);
            var ch = new ThrowingSceneChannel();
            server.AttachConnection(ch);
            server.OnClientVersionDeclared(ch.UniNetConnId, server.ExpectedProtocolVersion ?? string.Empty);
            UniNetEnvironment.PumpMain();

            Assert.DoesNotThrow(() => server.LoadScene("Round1GameA"), "송신 예외가 전환 호출자로 새지 않는다");
            Assert.DoesNotThrow(() => server.LoadScene("Round1GameB"), "실패한 전환이 다음 전환을 고착시키지 않는다");

            ch.ThrowOnLoadScene = false;
            Assert.DoesNotThrow(() => server.LoadScene("Round1GameC"));
            Assert.Contains("Round1GameC", ch.LoadScenes, "송신이 정상화되면 전환이 그대로 진행된다");
        }

        // ── ARCH-004 ──────────────────────────────────────────────────────────────────────────────────────────────
        // Lifecycle events rethrow the last subscriber fault by contract, and the sweep that kicks unapproved
        // connections is what raises ClientDisconnected. That throw used to leave Update() and abort the rest of the
        // frame's server work; the driver now contains the whole block.
        [Test]
        public void 구독자_예외는_드라이버_Update를_벗어나지_않는다()
        {
            var server = NewServer();
            UniNetEnvironment.SetServer(server);
            var ch = new RecordingChannel();
            server.AttachConnection(ch);          // 승인 전 — 스윕 대상
            UniNetEnvironment.PumpMain();         // Welcome 디스패치 → AttachedAtClock 스탬프
            var conn = server.SnapshotConnections()[0];
            conn.AttachedAtClock = -1e9;          // 스윕 창을 확실히 지나게 한다 (테스트 전용 스탬프)
            server.ClientDisconnected += _ => throw new InvalidOperationException("subscriber boom");

            var go = new GameObject("round1-driver");
            try
            {
                var driverType = typeof(NetworkBehaviour).Assembly.GetType("UniNet.Unity.UniNetDriver");
                Assert.IsNotNull(driverType, "UniNetDriver 타입을 찾지 못했다");
                var driver = go.AddComponent(driverType);
                var update = driverType.GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(update, "UniNetDriver.Update 를 찾지 못했다");

                Assert.DoesNotThrow(() => update.Invoke(driver, null), "구독자 예외가 Update 를 벗어나면 안 된다");
                Assert.IsTrue(conn.Disconnected, "스윕은 여전히 수행된다");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        /// <summary>Recording channel whose load-scene send can fail like a dead transport.</summary>
        private sealed class ThrowingSceneChannel : RecordingChannel, IUniNetSystemChannel
        {
            internal bool ThrowOnLoadScene = true;

            void IUniNetSystemChannel.SendLoadScene(string sceneName, SceneLoadMode mode)
            {
                if (ThrowOnLoadScene) throw new InvalidOperationException("transport down");
                SendLoadScene(sceneName, mode);
            }
        }
    }
}
