using NUnit.Framework;

namespace UniNet.Tests
{
    /// <summary>Regression pin for the PlayMode port allocator: a slot may never land on the transport's fixed
    /// discovery-multicast port band (34997 ± sub-uses). A collision there surfaced as a socket Bind failure and a
    /// "Welcome" receive timeout in unrelated real-session tests, so the invariant is pinned without opening a socket.</summary>
    public sealed class PortAllocatorTests
    {
        [Test]
        public void 포트_할당기는_전송계_고정_포트_대역을_회피한다()
        {
            for (int i = 0; i < 5000; i++)
            {
                int port = TestPortAllocator.Next();
                Assert.GreaterOrEqual(port, 31000, "할당 대역 하한");
                Assert.LessOrEqual(port + 2, 50999, "port+1/port+2 하위 사용이 유효 포트 범위를 벗어나지 않는다");
                Assert.IsFalse(TestPortAllocator.IsReserved(port),
                    $"전송계 고정 멀티캐스트 포트(34997) 대역을 할당했다: {port}");
            }
        }

        [Test]
        public void 포트_할당기는_같은_도메인에서_반복하지_않는다()
        {
            var seen = new System.Collections.Generic.HashSet<int>();
            for (int i = 0; i < 500; i++)
                Assert.IsTrue(seen.Add(TestPortAllocator.Next()), "할당 포트가 중복됐다");
        }
    }
}
