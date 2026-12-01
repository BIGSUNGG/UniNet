using System;
using NUnit.Framework;
using UniNet.Core.Hosting;

namespace UniNet.Tests
{
    /// <summary>
    /// Round 5 audit — ARCH-014. <c>LogThrottle</c> keeps seven independent sender sets + 5-second windows (ownership,
    /// rate-limit, version-mismatch, malformed, receiver-filter fault, visibility fault, delivery fault). Both test hooks must cover all seven — the reset
    /// hook's own XML contract says "every sender set and every window". The receiver-filter fault window (F01) was missing
    /// from both hooks, so a suite that ran after <c>InterestFilterTests</c> could see its first fault log suppressed:
    /// exactly the cross-suite non-determinism the hook exists to remove.
    /// </summary>
    public sealed class AuditRound5ThrottleWindowTests
    {
        [Test]
        public void 로그_스로틀_리셋과_에이징은_일곱_창_전부에_적용된다()
        {
            var server = new NetworkServer();
            var windows = new (string Name, Func<long, bool> Report)[]
            {
                ("ownership", NetworkServer.ReportServerRpcRejection),
                ("rate-limit", NetworkServer.ReportRateLimitDrop),
                ("version-mismatch", NetworkServer.ShouldLogVersionMismatch),
                ("malformed", connId => server.ReportMalformedServerRpc(connId, "InvalidDataException")),
                ("receiver-filter", connId => LogThrottle.ReportReceiverFilterFault(connId, 1UL)),
                ("visibility-fault", connId => LogThrottle.ReportVisibilityFault((ulong)connId)),
                ("delivery-fault", connId => LogThrottle.ReportDeliveryFault((ulong)connId)),
            };

            // 1) 일곱 창에 키를 남긴다 — 창이 열려 있든 닫혀 있든 ShouldLog 는 키를 먼저 기록한다. 리셋은 이 집합과
            //    창을 함께 지워야 한다(집합만/창만 지우면 아래 첫 판정이 false 로 남는다).
            foreach (var window in windows) window.Report(5001);

            NetworkServer.ResetRejectionLogThrottleForTests();

            foreach (var window in windows)
                Assert.IsTrue(window.Report(5002), $"{window.Name}: 리셋 후 첫 판정은 허용이어야 한다(집합·창 동시 초기화)");

            // 2) 기존 계약 그대로 — 같은 키는 재로그 없음, 새 키도 전역 5초 창이 닫혀 있으면 억제(기록만).
            foreach (var window in windows)
            {
                Assert.IsFalse(window.Report(5002), $"{window.Name}: 같은 키 재로그 억제");
                Assert.IsFalse(window.Report(5003), $"{window.Name}: 창이 닫혀 있으면 새 키도 억제");
            }

            // 3) 에이징은 일곱 창을 모두 되감아야 한다 — 5초 롤오버를 잠 없이 시험할 수 있는 유일한 경로다.
            NetworkServer.AgeRejectionLogThrottleForTests(10);

            foreach (var window in windows)
                Assert.IsTrue(window.Report(5004), $"{window.Name}: 에이징 후 창이 다시 열려야 한다");
        }
    }
}
