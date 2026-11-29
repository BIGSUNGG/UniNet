using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// F1 — consumer documentation must compile against the public API. The snippet below executes the exact calls the
    /// README and skills/uninet/SKILL.md tell users to write, and the guard resolves every `UniNetManager.X` mention in
    /// those files against the real static surface, so a doc edit cannot reintroduce a non-existent member such as the
    /// removed `UniNetManager.Server`.
    /// </summary>
    public sealed class ConsumerDocumentationTests
    {
        private static string RepoRoot => Path.GetFullPath(Path.Combine(Application.dataPath, "..", ".."));

        [TearDown]
        public void TearDown() => UniNetEnvironment.SetServer(null);

        [Test]
        public void 소비자_문서의_스냅샷_스탬프_호출이_컴파일된다()
        {
            var server = new NetworkServer();
            UniNetEnvironment.SetServer(server);

            // Exact shapes documented in README.md and skills/uninet/SKILL.md (v0.28.0 snapshot tick stamps).
            UniNetEnvironment.Server.StampSnapshotTime = true;
            var endpoint = new UniNetEndpointOptions { StampSnapshotTime = true };

            Assert.IsTrue(server.StampSnapshotTime);
            Assert.IsTrue(endpoint.StampSnapshotTime);
        }

        [Test]
        public void 소비자_문서의_진단_카운터_호출이_컴파일된다()
        {
            var server = new NetworkServer();
            UniNetEnvironment.SetServer(server);

            // Document/features/network-profiler.md and rpc-interest-filter.md name these on the server instance.
            Assert.AreEqual(0, UniNetEnvironment.Server.BroadcastSkippedCount);
            Assert.IsNotNull(UniNetEnvironment.Server.TrafficStats);
        }

        [Test]
        public void 소비자_문서의_UniNetManager_멤버가_모두_존재한다()
        {
            foreach (var relative in new[] { "README.md", "skills/uninet/SKILL.md" })
            {
                var path = Path.Combine(RepoRoot, relative);
                Assert.IsTrue(File.Exists(path), $"{relative} not found under {RepoRoot}");

                var text = File.ReadAllText(path);
                foreach (Match match in Regex.Matches(text, @"UniNetManager\.([A-Za-z_][A-Za-z0-9_]*)"))
                {
                    var member = match.Groups[1].Value;
                    if (member == "cs") continue;   // file-name mention, not an API
                    Assert.IsNotNull(
                        typeof(UniNetManager).GetMember(member, BindingFlags.Public | BindingFlags.Static).FirstOrDefault(),
                        $"{relative}: documented UniNetManager.{member} does not exist on the public API");
                }
            }
        }
    }
}
