using System.Collections.Generic;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// UNI-F7-01 — an interest hide may only switch off what it switched off itself. Before the fix the hide recorded
    /// every renderer in the subtree, so a renderer the game had already disabled was switched back ON by the later
    /// show — one area-of-interest exit/enter cycle silently overrode the game's own rendering choice.
    /// </summary>
    public sealed class VisibilityRendererOwnershipTests
    {
        private const ulong NetId = 0x5EED_0000_00F1UL;

        private readonly List<GameObject> _created = new();
        private NetworkClient _client;
        private NetworkClient _prevClient;

        [SetUp]
        public void SetUp()
        {
            global::UniNet.Generated.__UniNetRegistration.Register();
            _prevClient = UniNetEnvironment.Client;
            _client = new NetworkClient();
            UniNetEnvironment.SetClient(_client);
        }

        [TearDown]
        public void TearDown()
        {
            UniNetEnvironment.SetClient(_prevClient);
            foreach (var go in _created)
                if (go != null) Object.DestroyImmediate(go);
            _created.Clear();
        }

        [Test]
        public void 숨김해제는_게임이_꺼둔_렌더러를_켜지_않는다()
        {
            var root = new GameObject("f7-01");
            _created.Add(root);
            var player = root.AddComponent<SpawnablePlayer>();

            var visibleGo = new GameObject("visible-child");
            visibleGo.transform.SetParent(root.transform);
            _created.Add(visibleGo);
            var visibleRenderer = visibleGo.AddComponent<MeshRenderer>();

            var gameDisabledGo = new GameObject("game-disabled-child");
            gameDisabledGo.transform.SetParent(root.transform);
            _created.Add(gameDisabledGo);
            var gameDisabledRenderer = gameDisabledGo.AddComponent<MeshRenderer>();
            gameDisabledRenderer.enabled = false;   // the game's own choice, made before the object ever left interest

            _client.Register(NetId, new object[] { player });

            UniNetSpawn.ApplyVisibility(NetId, false);   // hide
            Assert.IsFalse(visibleRenderer.enabled, "숨김 — 켜져 있던 렌더러는 꺼진다");
            Assert.IsFalse(gameDisabledRenderer.enabled, "숨김 — 이미 꺼져 있던 렌더러는 그대로");

            UniNetSpawn.ApplyVisibility(NetId, true);   // show
            Assert.IsTrue(visibleRenderer.enabled, "숨김 해제 — 숨김이 끈 렌더러는 되살아난다");
            Assert.IsFalse(gameDisabledRenderer.enabled, "숨김 해제 — 게임이 꺼 둔 렌더러는 켜지 않는다");
        }
    }
}
