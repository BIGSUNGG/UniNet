using System.Collections.Generic;
using NUnit.Framework;
using UniNet.Core.Hosting;

namespace UniNet.Tests
{
    /// <summary>
    /// F13 — main-pump scheduling contract: a finite per-call budget (the remainder is carried to the next frame in FIFO
    /// order, and the depth counter stays exact), a reentrancy guard (a callback that pumps again returns immediately and
    /// never drains the queue nested), and reserved lifecycle cleanup that is never budgeted. Direct UniNetEnvironment
    /// use — no networking and no frames.
    /// </summary>
    public sealed class MainPumpBudgetTests
    {
        private int _previousBudget;

        [SetUp]
        public void SetUp()
        {
            _previousBudget = UniNetEnvironment.MainPumpActionBudget;
            UniNetEnvironment.MainPumpActionBudget = 0;   // unlimited — start every test from an empty queue, whatever a preceding test left behind
            UniNetEnvironment.PumpMain();
        }

        [TearDown]
        public void TearDown()
        {
            UniNetEnvironment.MainPumpActionBudget = 0;   // drain the carry-over even when the test left a saturating budget behind
            UniNetEnvironment.PumpMain();
            UniNetEnvironment.MainPumpActionBudget = _previousBudget;
            UniNetEnvironment.SetServer(null);
        }

        [Test]
        public void 메인_펌프는_호출당_예산만큼만_처리하고_잔여를_다음_프레임으로_이월한다()
        {
            UniNetEnvironment.MainPumpActionBudget = 2;
            var order = new List<int>();
            int depthBefore = UniNetEnvironment.PendingMainActions;
            for (int i = 0; i < 5; i++)
            {
                int captured = i;
                UniNetEnvironment.QueueOnMain(() => order.Add(captured));
            }
            Assert.AreEqual(depthBefore + 5, UniNetEnvironment.PendingMainActions, "적재 직후 깊이 +5");

            UniNetEnvironment.PumpMain();
            CollectionAssert.AreEqual(new[] { 0, 1 }, order, "1회째 — 예산 2건만 처리하고 적재 순서(FIFO)를 지킨다");
            Assert.AreEqual(depthBefore + 3, UniNetEnvironment.PendingMainActions, "잔여 3건은 다음 프레임으로 이월 — 깊이 카운터는 드레인한 만큼만 감소");

            UniNetEnvironment.PumpMain();
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, order, "2회째 — 다음 2건");
            Assert.AreEqual(depthBefore + 1, UniNetEnvironment.PendingMainActions, "잔여 1건");

            UniNetEnvironment.PumpMain();
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3, 4 }, order, "3회째 — 마지막 1건");
            Assert.AreEqual(depthBefore, UniNetEnvironment.PendingMainActions, "이월 소진 — 깊이 복원");
        }

        [Test]
        public void 메인_펌프_재진입은_중첩_드레인을_하지_않는다()
        {
            UniNetEnvironment.MainPumpActionBudget = 3;   // 이번 호출이 처리할 수 있는 최대 건수
            var order = new List<string>();
            int nestedReturns = 0;
            int depthBefore = UniNetEnvironment.PendingMainActions;

            UniNetEnvironment.QueueOnMain(() =>
            {
                order.Add("first");
                UniNetEnvironment.PumpMain();   // 재진입 — 즉시 반환해야 한다 (중첩 드레인 금지)
                nestedReturns++;
                order.Add("first-resumed");   // 중첩 호출이 큐를 가로챘다면 이 줄보다 "second"가 먼저 기록된다
                UniNetEnvironment.QueueOnMain(() =>
                {
                    order.Add("queued-by-callback");
                    UniNetEnvironment.QueueOnMain(() => order.Add("queued-after-budget"));   // 예산 소진 후 적재 — 다음 프레임으로 이월
                });
            });
            UniNetEnvironment.QueueOnMain(() => order.Add("second"));

            UniNetEnvironment.PumpMain();

            Assert.AreEqual(1, nestedReturns, "재진입 호출은 스택을 쌓지 않고 즉시 반환한다 (무한 루프 없음)");
            CollectionAssert.AreEqual(new[] { "first", "first-resumed", "second", "queued-by-callback" }, order,
                "재진입은 큐를 가로채지 않고, 콜백이 적재한 작업은 같은 호출의 남은 예산 범위 안에서만 처리된다");
            Assert.AreEqual(depthBefore + 1, UniNetEnvironment.PendingMainActions, "예산을 넘긴 적재분만 다음 프레임으로 이월");

            UniNetEnvironment.PumpMain();
            CollectionAssert.AreEqual(
                new[] { "first", "first-resumed", "second", "queued-by-callback", "queued-after-budget" }, order,
                "이월된 작업은 다음 호출에서 실행된다");
            Assert.AreEqual(depthBefore, UniNetEnvironment.PendingMainActions);
        }

        [Test]
        public void 예약_큐는_예산과_무관하게_전량_드레인된다()
        {
            UniNetEnvironment.MainPumpActionBudget = 1;
            var order = new List<string>();
            int depthBefore = UniNetEnvironment.PendingMainActions;

            UniNetEnvironment.QueueOnMain(() => order.Add("main-1"));
            UniNetEnvironment.QueueOnMain(() => order.Add("main-2"));   // 예산 1 — 이번 호출에서는 이월된다
            UniNetEnvironment.QueueReservedOnMain(() => order.Add("reserved-1"));
            UniNetEnvironment.QueueReservedOnMain(() => order.Add("reserved-2"));

            UniNetEnvironment.PumpMain();

            CollectionAssert.AreEqual(new[] { "main-1", "reserved-1", "reserved-2" }, order,
                "예약 큐(disconnect/ownership 정리)는 예산과 별개로 전량 드레인한다 — 이월시키면 수명주기 정리가 지연·유실된다 (정상 큐 먼저, 예약 큐 나중)");
            Assert.AreEqual(depthBefore + 1, UniNetEnvironment.PendingMainActions, "잔여 일반 작업만 이월 — 예약 큐는 비어 있다");

            UniNetEnvironment.PumpMain();
            CollectionAssert.AreEqual(new[] { "main-1", "reserved-1", "reserved-2", "main-2" }, order, "이월된 일반 작업은 다음 호출에서 실행된다");
            Assert.AreEqual(depthBefore, UniNetEnvironment.PendingMainActions);
        }

        [Test]
        public void 펌프_재진입_가드는_예외_후에도_해제된다()
        {
            UniNetEnvironment.MainPumpActionBudget = 4;
            var ran = new List<string>();

            UniNetEnvironment.QueueOnMain(() => throw new System.InvalidOperationException("pump action fault"));
            UniNetEnvironment.QueueOnMain(() => ran.Add("after-fault"));

            Assert.Throws<System.InvalidOperationException>(UniNetEnvironment.PumpMain,
                "작업 예외는 기존 계약대로 호출자에게 전파된다");

            // 가드가 finally에서 풀리지 않으면 이후 모든 PumpMain이 조용히 무동작이 된다 — 스위트가 알아채기 어려운 고착.
            UniNetEnvironment.MainPumpActionBudget = 0;
            UniNetEnvironment.PumpMain();
            CollectionAssert.Contains(ran, "after-fault", "예외 이후에도 펌프는 다시 동작한다 (재진입 가드 해제 증명)");
            Assert.AreEqual(0, UniNetEnvironment.PendingMainActions);
        }
    }
}
