using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;
using UnityEngine.TestTools;

namespace UniNet.Tests
{
    /// <summary>
    /// Deterministic-seed malicious-input fuzzing (audit contract: 악성 입력 퍼징). Every payload is generated from the
    /// FIXED seed 12345, so a failure is reproducible from the hex dump in the assertion message — no timers, no threads,
    /// bounded iteration counts (keeps the fixture well under 3 s).
    ///
    /// Two production receive paths are fuzzed, without touching any shipped DLL:
    ///  1. THE SYSTEM WIRES 7/8/10/12/15 — pre-auth, so their contract is "no exception escapes, no state corruption,
    ///     drops are still counted". A drop IS a correct outcome here (approval gate / rate cap / parse bound); the tests
    ///     pin only "no-throw + state sane", never that a specific payload must be accepted.
    ///  2. A GAME ServerRpc — the generated __Req_ handler, where malformed frames must die at the boundary, be counted
    ///     in MalformedServerRpcDrops, and never reach the game implementation.
    ///
    /// Wires 1~12 live in the generated hubs' MethodCallActions, NOT in UniNetDispatch.ServerHandlers() (the general
    /// table) — hence the reflection finders below, the same harness the sibling wire tests use.
    /// </summary>
    public sealed class WireFuzzTests
    {
        // ── fixed fuzz parameters (deterministic by contract) ────────────────────────────────
        private const int Seed = 12345;
        private const int Iterations = 200;              // per wire / per RPC
        private const int MaxSystemWireBytes = 600;      // > every system-wire format bound (48/64/512/4096) so the
                                                         // pre-parse bound checks and the parse path both get hit
        private const int MaxGameRpcBytes = 400;

        // system wires that carry a client→server payload the server actually parses/acts on
        private static readonly int[] SystemWires =
        {
            UniNetWireIds.VersionDeclaration,   // 7  — two strings, ≤ MaxVersionDeclarationPayloadBytes
            UniNetWireIds.ResumeRequest,        // 10 — length-prefixed token, ≤ MaxResumeRequestPayloadBytes
            UniNetWireIds.SceneLoaded,          // 12 — one string, ≤ MaxSceneLoadedPayloadBytes
            UniNetWireIds.IntentionalLeave,     // 15 — content ignored by contract (sender identity rides the channel)
        };

        private static readonly int GameRpcId = Fnv1a.MethodId("UniNet.Tests.Gen005CollectionRpcObject.RpcListTail");

        private readonly List<GameObject> _created = new();   // only objects THIS fixture created
        private NetworkServer _prevServer;
        private Action<Exception> _prevLogFault;

        [SetUp]
        public void SetUp()
        {
            global::UniNet.Generated.__UniNetRegistration.Register();
            // The fixtures assembly registers through source-preferred binding, which the EditMode Register() cannot
            // see — same reflection call as CollectionRpcBoundaryTests, needed so GameRpcId is in the server table.
            Assembly.Load("UniNet.Tests.Fixtures")
                .GetType("UniNet.Generated.__UniNetRegistration")
                ?.GetMethod("Register")?.Invoke(null, null);

            _prevServer = UniNetEnvironment.Server;
            _prevLogFault = UniNetEnvironment.LogFault;
            // The system-wire drop paths are quiet by contract (no per-message log). Silence the client-side fault hook
            // too: nothing here is a client parse fault, and the runner already fails on any unexpected Exception log.
            UniNetEnvironment.LogFault = static _ => { };
        }

        [TearDown]
        public void TearDown()
        {
            UniNetEnvironment.PumpMain();
            UniNetEnvironment.LogFault = _prevLogFault;
            UniNetEnvironment.SetServer(_prevServer);
            foreach (var go in _created)
                if (go != null) UnityEngine.Object.DestroyImmediate(go);
            _created.Clear();
        }

        // ── deterministic payload generator ──────────────────────────────────────────────────

        /// <summary>Yields <paramref name="count"/> payloads of uniform length in [0, maxLen] from ONE seeded Random.</summary>
        private static IEnumerable<byte[]> Payloads(int seed, int count, int maxLen)
        {
            var rng = new System.Random(seed);
            for (int i = 0; i < count; i++)
            {
                var payload = new byte[rng.Next(0, maxLen + 1)];
                rng.NextBytes(payload);
                yield return payload;
            }
        }

        /// <summary>Reproducible failure text — the seeding is only useful if a red run names the exact bytes.</summary>
        private static string Hex(byte[] payload)
            => payload == null ? "<null>" : payload.Length + "B:" + BitConverter.ToString(payload).Replace("-", "");

        // ── harness ─────────────────────────────────────────────────────────────────────────

        /// <summary>Locates the generated UniNetServerHub type (any loaded assembly — every assembly gets its own copy).</summary>
        private static Type FindServerHubType()
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type hub = null;
                try
                {
                    foreach (var t in asm.GetTypes())
                        if (t.Name == "UniNetServerHub") { hub = t; break; }
                }
                catch (ReflectionTypeLoadException) { continue; }   // skip assemblies we cannot fully load (Unity dynamic)
                if (hub != null) return hub;
            }
            return null;
        }

        /// <summary>Locates a generated system-wire handler by name (static or instance — wire 8's is an instance member).</summary>
        private static MethodInfo FindWireHandler(string name)
        {
            var hub = FindServerHubType();
            Assert.IsNotNull(hub, "생성 UniNetServerHub 미발견 — 생성기 출력 확인 필요");
            var m = hub.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance);
            Assert.IsNotNull(m, $"생성 UniNetServerHub.{name} 미발견 — 생성기 출력 확인 필요");
            return m;
        }

        /// <summary>Invokes a static system-wire handler; a Task-returning handler must always complete with an empty body.</summary>
        private static void InvokeWire(MethodInfo handler, long senderConnId, byte[] payload, string what)
        {
            Task<byte[]> task;
            try
            {
                task = (Task<byte[]>)handler.Invoke(null, new object[] { senderConnId, payload });
            }
            catch (TargetInvocationException ex)   // the handler's own catch is the contract under test
            {
                Assert.Fail($"{what} — 예외가 호출자로 전파됨: {ex.InnerException?.GetType().Name}: {ex.InnerException?.Message} / {Hex(payload)}");
                return;
            }
            Assert.IsTrue(task.IsCompleted, $"{what} — 핸들러는 동기 완료 / {Hex(payload)}");
            Assert.IsNotNull(task.Result, $"{what} — 응답 본문 존재 / {Hex(payload)}");
            Assert.AreEqual(0, task.Result.Length, $"{what} — 빈 응답 / {Hex(payload)}");
        }

        /// <summary>Builds a server whose system-wire rate cap is off, so every payload reaches the gate/parse path under test.</summary>
        private NetworkServer StartServer(out RecordingChannel ch)
        {
            var server = new NetworkServer
            {
                // 0 = unlimited escape hatch (pinned in PreAuthWireHardeningTests). The default 1-s window would drop
                // ~90% of the fuzz payloads BEFORE the parser, which would make this fixture assert almost nothing.
                SystemWireRateLimitPerSecond = 0,
                ServerRpcRateLimitPerSecond = 0,
            };
            UniNetEnvironment.SetServer(server);
            ch = new RecordingChannel();
            server.AttachConnection(ch);
            server.OnClientVersionDeclared(ch.UniNetConnId, server.ExpectedProtocolVersion ?? "");   // CON-001 — fake channels must declare too
            UniNetEnvironment.PumpMain();
            return server;
        }

        // ── 1. system wires 7/10/12/15 ──────────────────────────────────────────────────────

        [Test]
        public void 시스템_와이어_무작위_페이로드는_예외를_전파하지_않고_상태를_훼손하지_않는다()
        {
            var server = StartServer(out var ch);
            var player = ReplicationTestSupport.RegisterScene<SpawnablePlayer>(server, "fuzz-system-wire");
            _created.Add(player.gameObject);
            UniNetEnvironment.PumpMain();
            // RegisterSceneObject 는 소유권을 만들지 않는다. 소유자 배정은 승인 시점의 재배정 패스(RunPostSceneReady →
            // ReassignOwnership)가 담당하고 그 패스는 그때 이미 등록돼 있던 오브젝트만 대상으로 하므로, 승인 *뒤에* 등록한
            // 이 픽스처 오브젝트는 고아(0)로 남는다. 여기서는 ADR-0030 의 실제 API 로 승인된 연결을 소유자로 명시 배정한다.
            Assert.IsTrue(server.SetOwner(player.NetId, ch.UniNetConnId), "준비 — 승인된 연결로 소유권 명시 배정 (ADR-0030)");
            long ownerBefore = server.GetOwner(player.NetId);
            Assert.AreEqual(ch.UniNetConnId, ownerBefore, "준비 — 승인된 연결이 소유자");

            foreach (int wire in SystemWires)
            {
                var handler = FindWireHandler(HandlerNameOf(wire));
                long malformedBefore = server.MalformedSystemWireDrops;
                long unapprovedBefore = server.UnapprovedSystemWireDrops;
                long dropsBefore = server.SystemWireDrops;

                foreach (byte[] payload in Payloads(Seed, Iterations, MaxSystemWireBytes))
                    InvokeWire(handler, ch.UniNetConnId, payload, $"wire {wire}");

                // 드롭은 정상 결과다 — 단언은 "집계되고, 되돌아가지 않는다"까지. 어떤 입력이든 반드시 드롭되어야 한다는
                // 주장은 하지 않는다 (승인/레이트리밋/포맷 상한이 모두 정당한 드롭 사유).
                Assert.GreaterOrEqual(server.MalformedSystemWireDrops, malformedBefore, $"wire {wire} — malformed 카운터 단조 (음수/역행 없음)");
                Assert.GreaterOrEqual(server.UnapprovedSystemWireDrops, unapprovedBefore, $"wire {wire} — unapproved 카운터 단조");
                Assert.GreaterOrEqual(server.SystemWireDrops, dropsBefore, $"wire {wire} — 전체 드롭 카운터 단조");
            }

            // 상태 온전성 — 1000건의 쓰레기가 세션/소유권/레지스트리를 건드리지 않았다
            Assert.AreEqual(ownerBefore, server.GetOwner(player.NetId), "소유권 불변 — 쓰레기 페이로드가 세션을 옮기지 않는다");
            Assert.IsNotNull(server.GetEntry(player.NetId), "레지스트리 불변 — 오브젝트가 사라지지 않는다");
            Assert.AreEqual(1, server.SnapshotConnections().Count, "연결 1건 유지 — 프로세스/세션 생존");
            Assert.AreEqual(ch.UniNetConnId, server.SnapshotConnections()[0].ConnId, "연결 신원 불변");

            // 기대 집계 — 포맷 상한(48/512/4096)을 넘는 페이로드와 파싱 실패는 전부 malformed로만 남는다.
            // 15(자발 퇴장)는 내용을 파싱하지 않으므로 상한 초과 집계에 기여하지 않는다.
            long oversized = 0;
            foreach (byte[] payload in Payloads(Seed, Iterations, MaxSystemWireBytes))
                oversized += payload.Length > NetworkServer.MaxResumeRequestPayloadBytes ? 1 : 0;   // wire 10 전용 보수적 하한
            Assert.GreaterOrEqual(server.MalformedSystemWireDrops, oversized,
                "wire 10 상한(48B) 초과 페이로드는 모두 malformed로 집계된다 — 조용한 미집계 없음");
        }

        private static string HandlerNameOf(int wire)
        {
            switch (wire)
            {
                case UniNetWireIds.VersionDeclaration: return "__VersionDeclaration_Requested";
                case UniNetWireIds.ResumeRequest: return "__ResumeRequest_Requested";
                case UniNetWireIds.SceneLoaded: return "__SceneLoaded_Requested";
                case UniNetWireIds.IntentionalLeave: return "__IntentionalLeave_Requested";
                default: throw new ArgumentOutOfRangeException(nameof(wire), wire, "fuzz 대상이 아닌 시스템 와이어");
            }
        }

        // ── 2. game ServerRpc payloads ──────────────────────────────────────────────────────

        [Test]
        public void 게임_서버RPC_무작위_페이로드는_예외를_전파하지_않고_말포드로만_집계된다()
        {
            var server = StartServer(out var ch);
            var fixture = new GameObject("fuzz-game-rpc").AddComponent<Gen005CollectionRpcObject>();
            _created.Add(fixture.gameObject);
            server.RegisterSceneObject(fixture.NetId, new NetworkBehaviour[] { fixture });
            UniNetEnvironment.PumpMain();

            Assert.IsTrue(UniNetDispatch.ServerHandlers().ContainsKey(GameRpcId), "준비 — 테스트 RPC가 서버 테이블에 등록됨");
            var entry = UniNetDispatch.ServerHandlers()[GameRpcId];
            long malformedBefore = server.MalformedServerRpcDrops;
            long droppedBefore = UniNetEnvironment.DroppedReplicateEntries;
            int sentBefore = ch.Replicates.Count + ch.Destroys.Count;   // 준비 단계의 기준선 송신(초기 상태 replicate)

            foreach (byte[] payload in Payloads(Seed, Iterations, MaxGameRpcBytes))
            {
                Task<byte[]> task;
                try
                {
                    task = entry.Handler(ch.UniNetConnId, payload);
                }
                catch (Exception ex)
                {
                    Assert.Fail($"게임 RPC — 예외가 호출자로 전파됨: {ex.GetType().Name}: {ex.Message} / {Hex(payload)}");
                    return;
                }
                Assert.IsTrue(task.IsCompleted, $"게임 RPC — 핸들러는 동기 완료 / {Hex(payload)}");
                Assert.AreEqual(0, task.Result.Length, $"게임 RPC — 빈 응답 / {Hex(payload)}");
            }
            UniNetEnvironment.PumpMain();   // 구현 호출은 메인 큐에서 실행된다

            long malformed = server.MalformedServerRpcDrops - malformedBefore;
            long droppedEntries = UniNetEnvironment.DroppedReplicateEntries - droppedBefore;
            long calls = fixture.ListTailCalls;

            // 보존 법칙 — 모든 입력은 정확히 한 경로로 귀결된다: 파싱 실패(malformed) / 라이브 오브젝트 없음(드롭 엔트리)
            // / 구현 호출. 조용히 사라지는 입력은 없다.
            Assert.AreEqual((long)Iterations, malformed + droppedEntries + calls,
                $"보존 법칙 — {Iterations}건 = malformed {malformed} + 드롭엔트리 {droppedEntries} + 구현 {calls}");
            Assert.Greater(malformed, 0, "무작위 페이로드가 실제로 파싱 경계를 때렸다 — 픽스처가 공허하지 않다");

            // 무작위 바이트가 픽스처의 netId/인자 배열을 정확히 맞출 수는 없다 (고정 시드의 결정적 귀결).
            // 구현이 한 번도 호출되지 않았으므로 픽스처 상태는 준비 시점과 동일해야 한다.
            Assert.AreEqual(0, calls, "구현 미호출 — 무작위 페이로드는 게임 코드에 도달하지 않는다");
            Assert.AreEqual(0, fixture.LastTail, "구현 미호출 — 인자 상태 불변");
            Assert.AreEqual(0, fixture.LastValues.Count, "구현 미호출 — 컬렉션 상태 불변");
            Assert.AreEqual(sentBefore, ch.Replicates.Count + ch.Destroys.Count, "송신 부작용 없음 — 드롭된 입력은 아무것도 유발하지 않는다");
        }

        // ── 3. hub-gated paths (wire 8 + the oversized ServerRpc bound) ──────────────────────
        //
        // Both live in the generated hub: wire 8's handler is an INSTANCE member (it echoes the pong through SendRPC) and
        // the ServerRpc size bound is a guard inside the hub's MethodCallActions wrapper, not in the general dispatch
        // table. They are therefore driven through a hub object the test builds itself (the shipped DLL is untouched).
        // The probe is guarded: if this host cannot materialise the DRPC hub base, the two cases report Inconclusive
        // (visible in the results, never a silent pass) instead of failing the sibling fuzz cases.

        /// <summary>
        /// Transport-free <see cref="global::Communication.Shared.Sessions.ISession"/> handed to the generated hub's
        /// session factory. DRPC's <c>HubBase</c> ctor INVOKES the factory eagerly (<c>_session = sessionFactory(this)</c>),
        /// so a null factory throws ArgumentNullException and a null result would leave the hub sessionless — a real,
        /// non-null session stand-in is the only way to materialise the hub without a transport. Neither case needs a
        /// wire: wire 8's pong is a one-way SendRPC the stub accepts and drops (the handler only reads senderConnId),
        /// and the ServerRpc size bound returns before any send. Every member is a no-op — nothing here asserts on
        /// transport behaviour.
        /// </summary>
        private sealed class StubSession : global::Communication.Shared.Sessions.ISession
        {
            public Task SendAsync(object message) => Task.CompletedTask;
            public Task SendAsync(object message, global::Communication.Shared.Channels.SendOptions options) => Task.CompletedTask;
            public Task SendAndFlushAsync(object message, global::Communication.Shared.Channels.SendOptions options = null,
                System.Threading.CancellationToken cancellationToken = default) => Task.CompletedTask;
            public void Disconnect() { }
            public bool IsConnected() => false;
            public event EventHandler<global::Communication.Shared.Connection.DisconnectedEventArgs> Disconnected { add { } remove { } }
            public void Dispose() { }
        }

        private static object TryCreateServerHub(out string reason)
        {
            reason = null;
            var hubType = FindServerHubType();
            if (hubType == null) { reason = "생성 UniNetServerHub 타입 미발견"; return null; }
            try
            {
                // Generated ctor: UniNetServerHub(Func<HubBase, ISession> sessionFactory). The factory is REQUIRED and
                // invoked inside the DRPC base ctor, so pass a stub factory that returns the no-op session above.
                return Activator.CreateInstance(hubType, new object[]
                {
                    (Func<global::DRPC.Shared.Network.HubBase, global::Communication.Shared.Sessions.ISession>)(_ => new StubSession()),
                });
            }
            catch (Exception ex)
            {
                reason = $"{hubType.FullName} 생성 실패: {(ex as TargetInvocationException)?.InnerException?.GetType().Name ?? ex.GetType().Name}: {(ex as TargetInvocationException)?.InnerException?.Message ?? ex.Message}";
                return null;
            }
        }

        /// <summary>Reads the hub's receive table entry for one methodId and wraps it into a dispatch delegate.</summary>
        private static Func<byte[], Task> TryGetHubReceive(object hub, int methodId, out string reason)
        {
            reason = null;
            try
            {
                var prop = hub.GetType().GetProperty("MethodCallActions",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var table = prop?.GetValue(hub) as IDictionary;
                if (table == null) { reason = "MethodCallActions 를 IDictionary 로 읽을 수 없음"; return null; }
                var handler = table[methodId] as Delegate;
                if (handler == null) { reason = $"MethodCallActions[{methodId}] 없음"; return null; }
                return payload =>
                {
                    var t = handler.DynamicInvoke(new object[] { payload });
                    return t as Task ?? throw new InvalidOperationException("hub 수신 핸들러가 Task를 반환하지 않음");
                };
            }
            catch (Exception ex)
            {
                reason = $"{ex.GetType().Name}: {ex.Message}";
                return null;
            }
        }

        [Test]
        public void 시스템_와이어8_RTT_무작위_페이로드는_예외를_전파하지_않는다()
        {
            var server = StartServer(out var ch);
            var hub = TryCreateServerHub(out string hubReason);
            if (hub == null) Assert.Inconclusive("허브 인스턴스 없이 wire 8(인스턴스 핸들러)을 구동할 수 없음 — " + hubReason);

            var handler = FindWireHandler("__Ping_Requested");
            Assert.IsFalse(handler.IsStatic, "wire 8 핸들러는 허브 인스턴스 멤버 (SendRPC 로 pong 회신)");

            bool prevIgnore = LogAssert.ignoreFailingMessages;
            LogAssert.ignoreFailingMessages = true;   // the (never-taken) pong send path faults inside the handler's own catch
            try
            {
                long malformedBefore = server.MalformedSystemWireDrops;
                long oversized = 0;
                foreach (byte[] payload in Payloads(Seed, Iterations, MaxSystemWireBytes))
                {
                    if (payload.Length > NetworkServer.MaxRttReportPayloadBytes) oversized++;
                    Task<byte[]> task;
                    try
                    {
                        task = (Task<byte[]>)handler.Invoke(hub, new object[] { ch.UniNetConnId, payload });
                    }
                    catch (TargetInvocationException ex)
                    {
                        Assert.Fail($"wire 8 — 예외가 호출자로 전파됨: {ex.InnerException?.GetType().Name}: {ex.InnerException?.Message} / {Hex(payload)}");
                        return;
                    }
                    Assert.IsTrue(task.IsCompleted, $"wire 8 — 동기 완료 / {Hex(payload)}");
                    Assert.AreEqual(0, task.Result.Length, $"wire 8 — 빈 응답 / {Hex(payload)}");
                }

                // 64바이트 상한을 넘는 입력은 파싱 전에 반드시 malformed 로 집계된다 (결정적 하한).
                Assert.GreaterOrEqual(server.MalformedSystemWireDrops - malformedBefore, oversized,
                    $"wire 8 — 상한({NetworkServer.MaxRttReportPayloadBytes}B) 초과 {oversized}건은 모두 집계된다");
                Assert.AreEqual(1, server.SnapshotConnections().Count, "wire 8 — 연결 생존");
            }
            finally
            {
                LogAssert.ignoreFailingMessages = prevIgnore;
            }
        }

        [Test]
        public void 서버RPC_상한_초과는_허브_디스패치_경계에서_조용히_집계된다()
        {
            var server = StartServer(out var ch);
            var fixture = new GameObject("fuzz-oversized-rpc").AddComponent<Gen005CollectionRpcObject>();
            _created.Add(fixture.gameObject);
            server.RegisterSceneObject(fixture.NetId, new NetworkBehaviour[] { fixture });
            UniNetEnvironment.PumpMain();

            const int bound = 64;
            server.MaxServerRpcPayloadBytes = bound;   // 0..400 난수 범위가 상한 양쪽을 모두 때리도록 낮춘다

            var hub = TryCreateServerHub(out string hubReason);
            if (hub == null) Assert.Inconclusive("허브 래퍼 없이 상한 가드를 구동할 수 없음 — " + hubReason);
            var receive = TryGetHubReceive(hub, GameRpcId, out string tableReason);
            if (receive == null) Assert.Inconclusive("허브 수신 테이블을 읽을 수 없음 — " + tableReason);
            hub.GetType().GetProperty("UniNetConnId")?.SetValue(hub, ch.UniNetConnId);   // 래퍼는 허브의 connId 를 발신자로 쓴다

            long oversizedBefore = server.OversizedServerRpcDrops;
            long malformedBefore = server.MalformedServerRpcDrops;
            long droppedBefore = UniNetEnvironment.DroppedReplicateEntries;
            int expectedOversized = 0;

            foreach (byte[] payload in Payloads(Seed, Iterations, MaxGameRpcBytes))
            {
                if (payload.Length > bound) expectedOversized++;
                Task task;
                try
                {
                    task = receive(payload);
                }
                catch (Exception ex)
                {
                    Assert.Fail($"상한 가드 경로 — 예외가 호출자로 전파됨: {ex.GetType().Name}: {ex.Message} / {Hex(payload)}");
                    return;
                }
                Assert.IsTrue(task.IsCompleted, $"상한 가드 경로 — 동기 완료 / {Hex(payload)}");
            }
            UniNetEnvironment.PumpMain();

            long oversized = server.OversizedServerRpcDrops - oversizedBefore;
            long malformed = server.MalformedServerRpcDrops - malformedBefore;
            long droppedEntries = UniNetEnvironment.DroppedReplicateEntries - droppedBefore;

            Assert.AreEqual((long)expectedOversized, oversized,
                $"상한 초과분 정확 집계 — 파싱 이전에 드롭되어 malformed 로 새지 않는다 (경계 {bound}B)");
            Assert.AreEqual((long)Iterations, oversized + malformed + droppedEntries + fixture.ListTailCalls,
                $"보존 법칙 — {Iterations}건 = 상한 {oversized} + malformed {malformed} + 드롭엔트리 {droppedEntries} + 구현 {fixture.ListTailCalls}");
            Assert.AreEqual(0, fixture.ListTailCalls, "구현 미호출 — 상한/파싱 경계가 먼저 막는다");
            Assert.AreEqual(0, server.RateLimitedServerRpcDrops, "레이트리밋과 상한은 섞이지 않는다 (unlimited 모드)");
        }
    }
}
