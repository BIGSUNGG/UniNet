using System;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using UniNet.Core;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;
using UnityEngine.TestTools;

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

        // ── ARCH-003 ──────────────────────────────────────────────────────────────────────────────────────────────
        // The ClientAsync failure path keeps the published NetworkClient (session resume, diagnostics) and only retires
        // the registration generation. The observable contract is IsClient: false after the retire, true after re-register.
        // No transport is involved, so the old "needs a real connection rejection" exemption no longer applies.
        [Test]
        public void 실패_정리는_등록_세대를_무효화하고_재등록은_다시_각인된다()
        {
            var go = new GameObject("round1-retire");
            var player = go.AddComponent<SpawnablePlayer>();
            try
            {
                UniNetEnvironment.SetClient(new NetworkClient());
                Assert.GreaterOrEqual(NetworkBehaviour.RegisterAllToClient(), 1, "전제: 씬 오브젝트가 클라이언트에 등록됐다");
                Assert.IsTrue(player.IsClient, "전제: 등록된 컴포넌트는 클라이언트다");

                NetworkBehaviour.RetireClientRegistrations();   // the failure-path cleanup under test
                Assert.IsFalse(player.IsClient, "등록 세대 무효화 — 게시된 NetworkClient 는 남아 있어도 IsClient 는 false");

                Assert.GreaterOrEqual(NetworkBehaviour.RegisterAllToClient(), 1, "재등록 — 다음 세션의 씬 로드 경로");
                Assert.IsTrue(player.IsClient, "세대 재각인 — 재등록된 컴포넌트는 다시 클라이언트다");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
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

        // ARCH-002 residual — a joiner approved while a transition is in flight receives its join sequence from the
        // approval path. When that send fails, the entry is rolled back, so no ready report can ever arrive: the
        // ownership/catch-up/ClientConnected tail and the gate evaluation are stranded forever.
        [Test]
        public void 조인_씬_송신이_실패한_연결도_승인_꼬리가_실행된다()
        {
            var server = NewServer();
            UniNetEnvironment.SetServer(server);
            var player = ReplicationTestSupport.RegisterScene<SpawnablePlayer>(server, "round1-joiner");
            long connected = 0;
            string loadedScene = null;
            server.ClientConnected += id => connected = id;
            server.AllClientsSceneLoaded += scene => loadedScene = scene;
            try
            {
                Assert.DoesNotThrow(() => server.LoadScene("Round1JoinA"), "참가자 없는 전환은 정상적으로 대기한다");

                var ch = new ThrowingSceneChannel();
                server.AttachConnection(ch);
                server.OnClientVersionDeclared(ch.UniNetConnId, server.ExpectedProtocolVersion ?? string.Empty);
                UniNetEnvironment.PumpMain();   // approval replays the in-flight transition — its only send fails

                Assert.AreEqual(0, ch.LoadScenes.Count, "전제: 조인 씬 송신이 실패했다");
                Assert.AreEqual(ch.UniNetConnId, connected, "송신이 실패해도 ClientConnected 는 실행된다");
                Assert.GreaterOrEqual(ch.Replicates.Count + ch.Spawns.Count, 1, "승인 꼬리의 캐치업도 실행된다");
                Assert.AreEqual("Round1JoinA", loadedScene, "대기할 보고가 없는 연결은 게이트를 영구히 붙잡지 않는다");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(player.gameObject);
            }
        }

        // ── ARCH-004 ──────────────────────────────────────────────────────────────────────────────────────────────
        // The tick block runs three stages (sweep → replicate tick → session sweep + time sync). The contract is
        // "a fault in one stage must not cancel the following stages", so the injection point is the MIDDLE-stage
        // entry (a DestroyNotice send raised by the sweep) and the assertion is that the replicate tick still ran.
        // A single try/catch around the whole block skips both later stages and fails this test.
        [Test]
        public void 중간_단계_전송_예외가_뒤_단계를_막지_않는다()
        {
            var server = NewServer();
            UniNetEnvironment.SetServer(server);
            var doomed = ReplicationTestSupport.RegisterScene<SpawnablePlayer>(server, "round1-doomed");
            var living = ReplicationTestSupport.RegisterScene<SpawnablePlayer>(server, "round1-living");

            // conn 1's transport fails on the destroy notice, conn 2 is a healthy recorder
            var bomb = new ThrowingDestroyChannel();
            server.AttachConnection(bomb);
            server.OnClientVersionDeclared(bomb.UniNetConnId, server.ExpectedProtocolVersion ?? "");
            var observer = AttachApproved(server);
            UniNetEnvironment.PumpMain();
            Assert.IsTrue(server.SnapshotConnections()[0].VersionApproved, "전제: 승인된 연결");
            bomb.Clear();
            observer.Clear();

            // SweepDestroyed detects the vanished instance and broadcasts its destruction; the delta makes the tick observable
            UnityEngine.Object.DestroyImmediate(doomed.gameObject);
            living.Score = 42;

            var driverType = typeof(NetworkBehaviour).Assembly.GetType("UniNet.Unity.UniNetDriver");
            Assert.IsNotNull(driverType, "UniNetDriver 타입을 찾지 못했다");
            // the time-sync stage runs once per second and the fault log keeps a 5 s throttle — rewind both statics
            driverType.GetField("_nextTimeSync", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, 0.0);
            driverType.GetField("_nextFaultLog", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, 0.0);

            var go = new GameObject("round1-driver");
            try
            {
                var driver = go.AddComponent(driverType);
                var update = driverType.GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(update, "UniNetDriver.Update 를 찾지 못했다");

                // The fault is logged ONCE (5 s throttle). Unity's logMESSAGE carries the inner exception text; the
                // stage name we require for diagnostics lands in the logged stack chain, so collect and assert it there.
                var faults = new System.Collections.Generic.List<string>();
                Application.LogCallback collect = (_, stack, type) => { if (type == LogType.Exception) faults.Add(stack); };
                Application.logMessageReceived += collect;
                try
                {
                    LogAssert.Expect(LogType.Exception, new System.Text.RegularExpressions.Regex("destroy transport boom"));
                    Assert.DoesNotThrow(() => update.Invoke(driver, null), "전송 예외가 Update 를 벗어나면 안 된다");
                }
                finally
                {
                    Application.logMessageReceived -= collect;
                }

                Assert.AreEqual(1, bomb.DestroyAttempts, "예외는 실제 DestroyNotice 전송에서 났다 (가드가 삼킨 것이 아니다)");
                Assert.AreEqual(1, faults.Count, "스로틀 로그 1건 — 조용한 실패도, 중복 로그도 아니다");
                StringAssert.Contains("SweepDestroyed", faults[0], "스로틀 로그가 실패 단계 이름을 남긴다 (단계명 없는 로그는 진단 불가)");
                Assert.GreaterOrEqual(observer.Replicates.Count, 1,
                    "sweep 단계가 던져도 TickReplication 단계는 실행된다 — 전체 블록 단일 catch 로 되돌리면 0건");
                Assert.GreaterOrEqual(observer.TimeSyncs.Count, 1, "마지막 단계(세션 정리 + 시계 브로드캐스트)도 실행된다");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                if (living != null) UnityEngine.Object.DestroyImmediate(living.gameObject);
            }
        }

        /// <summary>Recording channel whose DestroyNotice send fails like a dead transport (ARCH-004 mid-stage injection).</summary>
        private sealed class ThrowingDestroyChannel : RecordingChannel
        {
            internal int DestroyAttempts;
            public override void SendDestroy(ulong netId)
            {
                DestroyAttempts++;
                throw new InvalidOperationException("destroy transport boom");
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
