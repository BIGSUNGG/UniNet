using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;

namespace UniNet.Tests
{
    /// <summary>
    /// Secure-by-default hardening (audit R1-F22/F23). The shipped defaults used to be wide open — no connection cap
    /// (MaxConnections 0), no ServerRpc rate limit (0/s), no ServerRpc payload bound, and an option-less
    /// UniNetManager.ServerAsync that bypassed every bound by calling ListenAsync(port, null) — so the documented
    /// quick-start came up with no limits at all. These tests pin the NEW contract: the three bounds are active when the
    /// caller sets nothing, an explicit 0 stays the documented unlimited escape hatch, and the malformed/oversized drops
    /// are observed through counters instead of a per-packet log.
    /// The two generated-code halves (the pre-parse payload comparison in the server hub dispatch, and the quiet
    /// malformed catch in the game ServerRpc receive path) are pinned on the EMITTED source by the headless generator
    /// suite, not here — a hub cannot be constructed without a live DRPC channel.
    /// </summary>
    public sealed class SecureDefaultsTests
    {
        [SetUp]
        public void SetUp()
        {
            global::UniNet.Generated.__UniNetRegistration.Register();
        }

        [TearDown]
        public void TearDown()
        {
            UniNetEnvironment.PumpMain();
            UniNetEnvironment.SetServer(null);
            // The rejection-log throttle is process-wide static state; this suite proves the malformed path leaves it
            // alone, so restore it for the next suite instead of leaking a half-open window.
            NetworkServer.ResetRejectionLogThrottleForTests();
        }

        [Test]
        public void 코어_직접_호스트도_옵션을_런타임에_적용한다()
        {
            // R2-F01 (commercial audit) — the option→runtime mapping now lives in Core (NetworkServer.ApplyOptions), so an
            // engine-less host applies the SAME contract without going through UniNetManager/UniNet.Unity. Before R2-F01 this
            // mapping sat in the Unity assembly, so a Core-only host silently lost the approver, the declare timeout, and both
            // runtime bounds (the whole point of the finding). Asserted here on Core types only.
            UniNetConnectionApprover approver = _ => Task.FromResult(true);
            var options = new UniNetEndpointOptions
            {
                ConnectionApprover = approver,
                VersionDeclareTimeoutMs = 4321,   // 0 이 아닌 값 — 기본값과 구분되어야 매핑이 실제로 일어났음이 보인다
                ServerRpcRateLimitPerSecond = 17,
                MaxServerRpcPayloadBytes = 4096,
            };
            var server = new NetworkServer();
            server.ApplyOptions(options);   // Core 전용 호출 경로 — Unity 타입이 개입하지 않는다

            Assert.AreSame(approver, server.ConnectionApprover, "승인 콜백이 서버 런타임에 적용된다");
            Assert.AreEqual(4321, server.VersionDeclareTimeoutMs, "선언 타임아웃이 적용된다");
            Assert.AreEqual(17, server.ServerRpcRateLimitPerSecond, "게임 ServerRpc 레이트리밋이 적용된다");
            Assert.AreEqual(4096, server.MaxServerRpcPayloadBytes, "게임 ServerRpc 페이로드 상한이 적용된다");
            Assert.AreEqual(256, options.ToRpcEndpointOptions().MaxConnections, "연결 상한(세 번째 상한)은 전송 계층으로 그대로 전달된다");

            // 기본값도 Core가 소유한다 — 옵션 없는 호스트의 런타임 값이 안전 기본값과 일치해야 한다(중복 상수 없이 한 곳에서).
            var defaults = UniNetEndpointOptions.CreateSecureDefaults();
            var bare = new NetworkServer();
            bare.ApplyOptions(defaults);
            Assert.AreEqual(256, defaults.MaxConnections, "연결 상한 기본값 256");
            Assert.AreEqual(256, defaults.ToRpcEndpointOptions().MaxConnections, "전송 계층에도 256");
            Assert.AreEqual(256, bare.ServerRpcRateLimitPerSecond, "옵션 기본값이 런타임 기본값과 같다");
            Assert.AreEqual(65536, bare.MaxServerRpcPayloadBytes, "옵션 기본값이 런타임 기본값과 같다");
            Assert.AreEqual(10000, bare.VersionDeclareTimeoutMs, "선언 타임아웃 기본값 10000");
        }

        [Test]
        public void 옵션_없는_서버_시작도_안전_기본값을_적용한다()
        {
            // S1 — the option-less quick-start resolves to options carrying the secure defaults…
            var resolved = UniNetManager.ResolveServerOptions(null);
            Assert.IsNotNull(resolved, "null 옵션은 안전 기본값 옵션으로 해석된다");
            Assert.AreEqual(256, resolved.MaxConnections, "연결 상한 기본값 256");
            Assert.AreEqual(256, resolved.ServerRpcRateLimitPerSecond, "게임 ServerRpc 레이트리밋 기본값 256");
            Assert.AreEqual(65536, resolved.MaxServerRpcPayloadBytes, "게임 ServerRpc 페이로드 상한 기본값 65536");

            // …and every bound reaches the runtime instance that enforces it (a resolution that stopped at the options
            // object would leave an option-less server as open as before).
            var server = new NetworkServer();
            UniNetManager.ApplyServerOptions(server, resolved);
            Assert.AreEqual(256, server.ServerRpcRateLimitPerSecond, "해석된 레이트리밋이 서버 인스턴스에 적용된다");
            Assert.AreEqual(65536, server.MaxServerRpcPayloadBytes, "해석된 페이로드 상한이 서버 인스턴스에 적용된다");

            // A caller-supplied set is used as-is — the explicit unlimited escapes stay escapes (no silent rewriting).
            var escapes = new UniNetEndpointOptions
            {
                MaxConnections = 0,
                ServerRpcRateLimitPerSecond = 0,
                MaxServerRpcPayloadBytes = 0,
            };
            Assert.AreSame(escapes, UniNetManager.ResolveServerOptions(escapes), "명시한 옵션 인스턴스는 변형되지 않는다");
            var escapeServer = new NetworkServer();
            UniNetManager.ApplyServerOptions(escapeServer, escapes);
            Assert.AreEqual(0, escapeServer.ServerRpcRateLimitPerSecond, "명시적 0 = 무제한 이스케이프 유지");
            Assert.AreEqual(0, escapeServer.MaxServerRpcPayloadBytes, "명시적 0 = 무제한 이스케이프 유지");
        }

        [Test]
        public void 기본_레이트리밋은_유한하고_0은_무제한_이스케이프다()
        {
            var server = new NetworkServer();   // defaults only — nothing configured
            UniNetEnvironment.SetServer(server);
            var ch = new RecordingChannel();
            long connId = server.AttachConnection(ch);
            server.OnClientVersionDeclared(connId, server.ExpectedProtocolVersion ?? "");
            UniNetEnvironment.PumpMain();

            Assert.AreEqual(256, server.ServerRpcRateLimitPerSecond, "기본값 256 (이전 0 = 무제한)");

            // 창 메커니즘(고정 1초·초과 드롭·연결별 집계)은 명시적 상한을 쓰는 RpcRateLimitTests가 고정한다.
            // 여기서는 "기본값이 유한하다"와 "0이 이스케이프"라는 계약만 벽시계에 의존하지 않고 확인한다.
            Assert.IsTrue(server.AllowsServerRpc(connId), "기본 상한에서 정상 호출은 허용된다");

            server.ServerRpcRateLimitPerSecond = 0;   // explicit escape hatch
            for (int i = 0; i < 2000; i++)
                Assert.IsTrue(server.AllowsServerRpc(connId), "0 = 무제한 — 2000연속 허용");
            Assert.AreEqual(0, server.RateLimitedServerRpcDrops, "무제한 모드에서는 드롭이 없다");
        }

        [Test]
        public void 최대_연결_기본값은_256이고_음수는_전면_거부다()
        {
            var defaults = new UniNetEndpointOptions();
            Assert.AreEqual(256, defaults.MaxConnections, "기본 연결 상한 256 (이전 0 = 무제한)");
            Assert.AreEqual(256, defaults.ToRpcEndpointOptions().MaxConnections, "전송 옵션으로 값이 그대로 전달된다");

            Assert.AreEqual(0, new UniNetEndpointOptions { MaxConnections = 0 }.ToRpcEndpointOptions().MaxConnections,
                "0 = 명시적 무제한 이스케이프 유지");
            Assert.AreEqual(-1, new UniNetEndpointOptions { MaxConnections = -1 }.ToRpcEndpointOptions().MaxConnections,
                "음수 = 전면 거부(전송 계약) — UniNet은 값을 변형하지 않고 전달한다");
        }

        [Test]
        public void 과대_게임_ServerRpc_페이로드는_파싱_전_드롭되고_집계된다()
        {
            var server = new NetworkServer();
            Assert.AreEqual(65536, server.MaxServerRpcPayloadBytes, "기본 상한 65536");
            Assert.AreEqual(65536, new UniNetEndpointOptions().MaxServerRpcPayloadBytes, "옵션 기본값도 65536");

            // The generated server dispatch calls this exactly on the oversized branch (before any parsing); the
            // pre-parse comparison itself (strict >, so an equal-length payload still parses) is pinned on the emitted
            // source by the headless generator suite.
            server.ReportOversizedServerRpc(7);
            server.ReportOversizedServerRpc(7);
            server.ReportOversizedServerRpc(8);

            Assert.AreEqual(3, server.OversizedServerRpcDrops, "전체 드롭 집계");
            Assert.AreEqual(2, server.GetOversizedServerRpcDrops(7), "연결별 드롭 집계");
            Assert.AreEqual(1, server.GetOversizedServerRpcDrops(8), "연결별 드롭 집계");
            Assert.AreEqual(0, server.GetOversizedServerRpcDrops(999), "미지 연결 = 0");
            Assert.AreEqual(0, new NetworkServer().OversizedServerRpcDrops, "인스턴스 카운터 — 프로세스 전역이 아니다");

            // 연결별 상태는 연결과 함께 사라져야 한다 — 승인된 클라가 재접속을 반복해 서버 수명 동안 사전을 키우면 안 된다.
            UniNetEnvironment.SetServer(server);
            var ch = new RecordingChannel();
            server.AttachConnection(ch);
            UniNetEnvironment.PumpMain();
            server.ReportOversizedServerRpc(ch.UniNetConnId);
            Assert.AreEqual(1, server.GetOversizedServerRpcDrops(ch.UniNetConnId), "연결별 집계");
            server.DetachConnection(ch);
            UniNetEnvironment.PumpMain();
            Assert.AreEqual(0, server.GetOversizedServerRpcDrops(ch.UniNetConnId), "연결 해제 시 연결별 카운터가 정리된다");
            UniNetEnvironment.SetServer(null);

            // 0(또는 음수) = 무제한 이스케이프 — 실제 분기(`> 0` 가드)는 헤드리스 방출 단언이 고정한다.
            server.MaxServerRpcPayloadBytes = 0;
            Assert.AreEqual(2, server.GetOversizedServerRpcDrops(7), "이스케이프 설정은 기존 카운터를 건드리지 않는다");
        }

        [Test]
        public void malformed_게임_ServerRpc_로그_없이_카운터로만_집계된다()
        {
            var server = new NetworkServer();
            var other = new NetworkServer();
            Assert.AreEqual(0, server.MalformedServerRpcDrops, "초기 malformed 카운터");

            for (int i = 0; i < 50; i++)
                server.ReportMalformedServerRpc(42, "InvalidDataException");   // 패킷당 스택트레이스 로그 없이 카운터로 집계된다(R3-F07 — 판정과 집계는 한 호출)
            server.ReportMalformedServerRpc(43, "NullFrame");

            Assert.AreEqual(51, server.MalformedServerRpcDrops, "malformed 드롭 누적");
            Assert.AreEqual(0, other.MalformedServerRpcDrops, "다른 서버 인스턴스에는 집계되지 않는다");

            // Purpose separation — the malformed path keeps its OWN sender+cause set and its OWN time window, and must never
            // consume the ownership-rejection throttle (a shared set made one kind of attack silence the other's log).
            NetworkServer.ResetRejectionLogThrottleForTests();
            for (int i = 0; i < 10; i++)
                server.ReportMalformedServerRpc(42, "InvalidDataException");
            Assert.IsTrue(NetworkServer.ReportServerRpcRejection(42),
                "malformed 드롭은 소유권 거부 로그 스로틀(집합/창)을 소모하지 않는다 — 첫 거부는 여전히 로그된다");
            Assert.IsFalse(NetworkServer.ReportServerRpcRejection(42), "같은 발신자의 재거부는 기존 창 규칙대로 억제된다");
        }

        
        [Test]
        public void 자격증명_평문_경로는_서버_시작_시_경고를_한_번_남긴다()
        {
            _ = UniNetManager.ResolveServerOptions(null);   // static ctor wires the engine sinks first — capture after it
            var previous = UniNetEnvironment.LogWarning;
            var messages = new List<string>();
            UniNetEnvironment.LogWarning = messages.Add;
            try
            {
                UniNetManager.WarnIfUnencryptedCredentialPath(new UniNetEndpointOptions
                {
                    ConnectionApprover = _ => Task.FromResult(true),   // CON-002 credential path, no DTLS certificate
                });
                Assert.AreEqual(1, messages.Count, "평문 자격증명 경로 — 서버 시작 시 경고 1회");

                UniNetManager.WarnIfUnencryptedCredentialPath(new UniNetEndpointOptions
                {
                    ConnectionApprover = _ => Task.FromResult(true),
                    ServerCertificate = new X509Certificate2(),   // DTLS configured — nothing to warn about
                });
                Assert.AreEqual(1, messages.Count, "인증서가 설정된 경로는 경고하지 않는다");

                UniNetManager.WarnIfUnencryptedCredentialPath(new UniNetEndpointOptions());   // no approver = no credentials
                Assert.AreEqual(1, messages.Count, "승인 콜백이 없는 경로는 경고하지 않는다");
            }
            finally
            {
                UniNetEnvironment.LogWarning = previous;
            }
        }
    }
}
