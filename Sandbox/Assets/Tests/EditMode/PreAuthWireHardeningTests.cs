using NUnit.Framework;
using UniNet.Core.Hosting;

namespace UniNet.Tests
{
    /// <summary>
    /// Pre-auth wire hardening — the system wires (7/8/10/12/15) bypass the CON-001 approval gate by design, so they
    /// carry their own per-connection rate cap, quiet-drop counters, and an O(1) connId index instead of a registry
    /// snapshot per packet. Also pins the two log throttles (main-queue drops, rejection logs) whose windows are
    /// exercised through the internal test seams rather than by sleeping or asserting on log output.
    /// </summary>
    public sealed class PreAuthWireHardeningTests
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
            // This class exercises the two log throttles; their windows and sender sets are process-wide statics, so a
            // stale window would silence (or duplicate) another suite's assertions. Restore them here instead of relying
            // on the consumer's SetUp.
            NetworkServer.ResetRejectionLogThrottleForTests();
            UniNetEnvironment.AgeMainQueueDropLogThrottleForTests(60);
        }

        [Test]
        public void 조용_드롭_카운터는_상태를_구분해_집계한다()
        {
            var server = new NetworkServer();   // counters are per instance — never a process-wide total
            var other = new NetworkServer();

            Assert.AreEqual(0, server.MalformedSystemWireDrops, "초기 malformed 카운터");
            Assert.AreEqual(0, server.UnapprovedSystemWireDrops, "초기 unapproved 카운터");

            server.ReportMalformedSystemWire();
            server.ReportMalformedSystemWire();
            server.ReportUnapprovedSystemWire();

            Assert.AreEqual(2, server.MalformedSystemWireDrops, "malformed 드롭만 누적");
            Assert.AreEqual(1, server.UnapprovedSystemWireDrops, "unapproved 드롭만 누적");
            Assert.AreEqual(0, other.MalformedSystemWireDrops, "다른 서버 인스턴스에는 짐계되지 않는다");
        }

        [Test]
        public void 미승인_시스템_와이어_상한_초과는_드롭되고_집계된다()
        {
            var server = new NetworkServer { SystemWireRateLimitPerSecond = 2 };
            UniNetEnvironment.SetServer(server);
            var ch = new RecordingChannel();
            server.AttachConnection(ch);
            UniNetEnvironment.PumpMain();

            Assert.IsTrue(server.AllowsSystemWire(ch.UniNetConnId), "1번째 허용");
            Assert.IsTrue(server.AllowsSystemWire(ch.UniNetConnId), "2번째 허용");
            Assert.IsFalse(server.AllowsSystemWire(ch.UniNetConnId), "1초 창 한도 초과 — 드롭");
            Assert.AreEqual(1, server.SystemWireDrops, "전체 드롭 집계");
            Assert.AreEqual(1, server.GetSystemWireDrops(ch.UniNetConnId), "연결별 드롭 집계");

            server.SystemWireRateLimitPerSecond = 0;   // 명시적 이스케이프
            for (int i = 0; i < 100; i++)
                Assert.IsTrue(server.AllowsSystemWire(ch.UniNetConnId), "0 = 무제한 — 100연속 허용");
            Assert.AreEqual(1, server.SystemWireDrops, "무제한 모드에서는 추가 드롭 없음");
        }

        [Test]
        public void 시스템_와이어_창은_1초_뒤_재오픈된다()
        {
            var server = new NetworkServer { SystemWireRateLimitPerSecond = 1 };
            UniNetEnvironment.SetServer(server);
            var ch = new RecordingChannel();
            server.AttachConnection(ch);
            UniNetEnvironment.PumpMain();

            Assert.IsTrue(server.AllowsSystemWire(ch.UniNetConnId), "1번째 허용");
            Assert.IsFalse(server.AllowsSystemWire(ch.UniNetConnId), "같은 창 — 드롭");

            server.AgeSystemWireWindowForTests(ch.UniNetConnId, 1.1);   // 고정 1초 창 롤오버(수면 없이 결정적)
            Assert.IsTrue(server.AllowsSystemWire(ch.UniNetConnId), "새 창 — 다시 허용");
        }

        [Test]
        public void RTT_보고는_연결_인덱스로_적용되고_미지_연결은_무시된다()
        {
            var server = new NetworkServer();
            UniNetEnvironment.SetServer(server);
            var ch = new RecordingChannel();
            long connId = server.AttachConnection(ch);
            UniNetEnvironment.PumpMain();

            server.OnClientRttReported(connId, 42.5);
            Assert.AreEqual(42.5, FindConnection(server, connId).RttMs, 1e-6, "연결 인덱스 조회로 RTT가 적용된다");

            server.OnClientRttReported(connId, double.NaN);   // 신뢰 경계 클램프 — NaN/음수/1e6 이상은 무시
            server.OnClientRttReported(connId, -1.0);
            server.OnClientRttReported(connId, 1e6);
            Assert.AreEqual(42.5, FindConnection(server, connId).RttMs, 1e-6, "NaN/음수/1e6 이상은 반영되지 않는다");

            server.OnClientRttReported(connId + 9999, 77.0);   // 미지 연결 — 조용히 무시
            Assert.AreEqual(42.5, FindConnection(server, connId).RttMs, 1e-6, "미지 연결 보고는 기존 값을 건드리지 않는다");

            server.DetachConnection(ch);
            UniNetEnvironment.PumpMain();
            Assert.AreEqual(0, server.SnapshotConnections().Count, "해제된 연결은 레지스트리에 없다");
            Assert.AreEqual(-1, server.CaptureSceneLoadGeneration(connId), "해제 시 connId 인덱스에서도 제거된다");
        }

        [Test]
        public void 큐_드롭_로그_스로틀은_창_롤오버_후_재오픈된다()
        {
            UniNetEnvironment.AgeMainQueueDropLogThrottleForTests(10);   // 다른 테스트가 남긴 창을 밀어낸다(로그 이력이 없으면 무동작)

            Assert.IsTrue(UniNetEnvironment.ShouldLogMainQueueDrop(), "창이 비어 있으면 로그 허용(첫 드롭)");
            Assert.IsFalse(UniNetEnvironment.ShouldLogMainQueueDrop(), "같은 5초 창 안에서는 억제");

            UniNetEnvironment.AgeMainQueueDropLogThrottleForTests(10);
            Assert.IsTrue(UniNetEnvironment.ShouldLogMainQueueDrop(), "창 롤오버 후 재허용");
        }

        [Test]
        public void 거부_로그_집합은_상한에서_초기화된다()
        {
            NetworkServer.ResetRejectionLogThrottleForTests();

            // 발신자 집합과 전역 5초 창은 별개다 — 새 발신자도 창이 닫혀 있으면 기록만 되고 로그는 억제된다.
            Assert.IsTrue(NetworkServer.ReportServerRpcRejection(7), "첫 발신자 로그 허용(창 열림)");
            Assert.IsFalse(NetworkServer.ReportServerRpcRejection(8), "같은 창 — 새 발신자도 전역 창이 닫혀 있으면 억제");
            Assert.IsFalse(NetworkServer.ReportServerRpcRejection(7), "이미 로그한 발신자 — 재로그 없음");

            // 창이 닫힌 채로 서로 다른 발신자를 상한(8192) 너머까지 채운다 — 집합이 초기화(7·8의 기록 포함 폐기)된다.
            for (int i = 0; i < 8192; i++)
                NetworkServer.ReportServerRpcRejection(1000 + i);

            NetworkServer.AgeRejectionLogThrottleForTests(10);
            Assert.IsTrue(NetworkServer.ReportServerRpcRejection(7),
                "상한 도달 시 집합이 초기화되어 이미 기록된 발신자도 다시 로그된다(메모리 무한 증가 차단)");
            Assert.IsFalse(NetworkServer.ReportServerRpcRejection(7), "초기화 이후 같은 발신자는 다시 억제");

            Assert.IsTrue(NetworkServer.ReportRateLimitDrop(7),
                "레이트리밋 드롭은 별도 집합/별도 창 — 소유권 거부 기록에 영향받지 않는다");
        }

        // R3-F07 계약 고정 — 카운터와 로그 판정은 2인자 한 호출이어야 한다. 시그니처를 여기서 직접 확인하므로,
        // 이름·매개변수가 바뀌면 컴파일 오류가 아니라 명확한 테스트 실패로 드러난다.
        private static readonly System.Reflection.MethodInfo ReportMalformed =
            typeof(NetworkServer).GetMethod("ReportMalformedServerRpc", new[] { typeof(long), typeof(string) })
            ?? throw new System.InvalidOperationException("ReportMalformedServerRpc(long, string) 계약이 사라졌다");

        private static bool ReportMalformedFor(NetworkServer server, long connId, string reason)
            => (bool)ReportMalformed.Invoke(server, new object[] { connId, reason })!;

        [Test]
        public void malformed_ServerRpc_로그는_발신자와_원인별로_스로틀되고_창_롤오버_후_다시_허용된다()
        {
            // R2-F04 / R3-F07 — 말폼 드롭의 관측 경로: 전역 카운터만 있던 시절에는 개발자 결함(직렬화 불일치)과 공격 트래픽이 같은
            // 신호였다. 스로틀 판정은 기존 거부/레이트리밋 로그와 같은 모양이되 전용 집합·전용 창을 쓴다(패킷당 로그 금지).
            // R3-F07 — 카운터 증가와 로그 판정은 하나의 호출이다(ReportMalformedServerRpc(connId, reason) → bool):
            // 한쪽만 부르는 새 경로가 계약을 조용히 깨뜨릴 수 없다.
            NetworkServer.ResetRejectionLogThrottleForTests();

            var server = new NetworkServer();
            Assert.IsTrue(ReportMalformedFor(server, 7, "InvalidDataException"), "첫 말폼 드롭은 로그된다(창 열림)");
            Assert.IsFalse(ReportMalformedFor(server, 7, "InvalidDataException"), "같은 발신자·같은 원인은 재로그 없음");
            Assert.IsFalse(ReportMalformedFor(server, 8, "IndexOutOfRangeException"), "창이 닫혀 있으면 새 발신자도 억제(기록만)");

            // 원인은 키의 일부 — 창이 열리면 개발자 결함과 공격 트래픽이 각자 첫 건을 남긴다(서로의 로그를 삼키지 않는다).
            NetworkServer.AgeRejectionLogThrottleForTests(10);
            Assert.IsTrue(ReportMalformedFor(server, 9, "InvalidDataException"), "창 롤오버 후 다시 허용");
            Assert.IsFalse(ReportMalformedFor(server, 9, "InvalidDataException"), "롤오버 뒤에도 같은 발신자·원인은 억제");

            // 전용 집합/전용 창 — 다른 드롭 로그의 상태를 소모하지 않고, 자기도 소모되지 않는다.
            NetworkServer.AgeRejectionLogThrottleForTests(10);
            Assert.IsTrue(NetworkServer.ReportRateLimitDrop(9), "레이트리밋 드롭 로그는 자기 스로틀을 그대로 쓴다");
            Assert.IsFalse(NetworkServer.ReportRateLimitDrop(9), "레이트리밋 드롭 재로그도 기존 규칙대로 억제");

            // 로그 판정과 무관하게 카운터는 드롭마다 전량 집계된다(기존 계약 불변) — 위 5회의 드롭이 모두 카운트됐다.
            Assert.AreEqual(5, server.MalformedServerRpcDrops, "로그가 억제돼도 카운터는 드롭마다 전량 집계된다");
            var fresh = new NetworkServer();
            ReportMalformedFor(fresh, 9, "InvalidDataException");
            ReportMalformedFor(fresh, 9, "InvalidDataException");
            Assert.AreEqual(2, fresh.MalformedServerRpcDrops, "새 인스턴스도 드롭마다 전량 집계한다");
        }

        private static NetworkServer.ServerConnection FindConnection(NetworkServer server, long connId)
        {
            foreach (var conn in server.SnapshotConnections())
                if (conn.ConnId == connId) return conn;
            Assert.Fail($"연결 {connId} 를 스냅샷에서 찾지 못했습니다");
            return null!;
        }
    }
}
