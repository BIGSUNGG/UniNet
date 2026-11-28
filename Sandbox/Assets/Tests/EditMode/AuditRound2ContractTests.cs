using System;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using UniNet.Core.Hosting;

namespace UniNet.Tests
{
    /// <summary>
    /// Round 2 re-review contracts (N3) — the two probes that used to live only in a copy, promoted so the committed
    /// suite guards them: (a) with the interest filter off the per-frame verdict cache is never allocated, and (b) the
    /// CSV dump stays time-ordered after the profiler ring wraps instead of following ring storage order.
    /// </summary>
    public sealed class AuditRound2ContractTests
    {
        [SetUp]
        public void Reset()
        {
            global::UniNet.Generated.__UniNetRegistration.Register();
            NetworkProfiling.ResetForTests();
        }

        [TearDown]
        public void Cleanup() => NetworkProfiling.ResetForTests();

        [Test]
        public void OFF_상태에서는_판정_캐시가_할당되지_않는다()
        {
            // The cache is a private field, so reflection is the check — no test-only surface on the production type.
            FieldInfo cache = typeof(NetworkServer).GetField("_sendVerdicts", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(cache, Is.Not.Null, "_sendVerdicts 필드명이 바뀌면 이 계약 테스트도 함께 옮긴다");

            var server = new NetworkServer();
            Assert.That(server.InterestFilter.Enabled, Is.False, "기본 OFF");
            Assert.That(cache.GetValue(server), Is.Null, "생성 직후 — 캐시 없음");

            Assert.That(server.AllowsGameSend(1L, 7UL, 120), Is.True, "OFF — 필터 없이 그대로 통과");
            Assert.That(cache.GetValue(server), Is.Null, "OFF 판정 후에도 캐시 없음(할당 0)");

            server.ResetSendVerdicts();   // null 가드 — 예외 없이 지나가야 한다
            Assert.That(cache.GetValue(server), Is.Null, "OFF 리셋 후에도 캐시 없음");

            server.InterestFilter.Enabled = true;
            Assert.That(server.AllowsGameSend(1L, 7UL, 120), Is.False, "ON + 미스폰 옵저버 — 차단");
            Assert.That(cache.GetValue(server), Is.Not.Null, "첫 필터 판정에서 지연 할당");
        }

        [Test]
        public void CSV_행은_링_되감김_후에도_Frames_와_같은_시간순이다()
        {
            string path = Path.Combine(Path.GetTempPath(), $"uninet-contract-csv-{Guid.NewGuid():N}.csv");
            try
            {
                NetworkProfiling.Options.Enabled = true;
                NetworkProfiling.Options.SampleWindowFrames = 3;
                NetworkProfiling.Options.CsvOutputPath = path;

                for (int i = 0; i < 5; i++) NetworkProfiling.Sample();   // 3칸 창에 5표본 — 두 번 되감김

                NetworkProfilerSnapshot snapshot = NetworkProfiling.GetSnapshot();
                Assert.That(snapshot.Frames.Length, Is.EqualTo(3));
                NetworkProfiling.WriteCsv();   // 명시 flush — 창이 찬 시점의 자동 기록에 현재 창을 덧붙인다
                Assert.That(File.Exists(path), Is.True);

                string[] lines = File.ReadAllLines(path);
                Assert.That(lines.Length, Is.GreaterThanOrEqualTo(4), "헤더 + 최소 한 번의 창");
                int first = lines.Length - 3;   // 마지막 flush 는 현재 창 3프레임
                double previous = double.MinValue;
                for (int i = 0; i < 3; i++)
                {
                    double seconds = double.Parse(lines[first + i].Split(',')[0],
                        System.Globalization.CultureInfo.InvariantCulture);
                    Assert.That(seconds, Is.EqualTo(snapshot.Frames[i].Seconds).Within(1e-3),
                        $"마지막 flush {i}행 시각 == Frames[{i}].Seconds (CSV 는 3자리 반올림)");
                    Assert.That(seconds, Is.GreaterThanOrEqualTo(previous), $"CSV {i}행 시각 단조 증가");
                    previous = seconds;
                }
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }
}
