using System.Reflection;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// F08 — network parent: server-authoritative hierarchy links replicated by network identity, so a child survives
    /// scene transitions and late registration, cycles are rejected on the authority, and a child whose parent is gone
    /// is promoted to the scene root with its world pose intact.
    /// Runs without a live session: registration stamps are invoked directly, exactly like the movement tests do.
    /// </summary>
    public sealed class NetworkParentTests
    {
        private static readonly BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Instance;

        [TearDown]
        public void TearDown()
        {
            UniNetEnvironment.SetServer(null);
            UniNetEnvironment.SetClient(null);
            foreach (var c in Object.FindObjectsByType<NetworkParent>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (c != null && c.gameObject != null) Object.DestroyImmediate(c.gameObject);
        }

        // ---- helpers ----

        private static NetworkParent NewParentComponent(string name)
        {
            var go = new GameObject(name);
            return go.AddComponent<NetworkParent>();
        }

        private static NetworkParent RegisteredServer(NetworkServer server, string name)
        {
            UniNetEnvironment.SetServer(server);   // IsServer은 환경 서버 + 등록 세대가 모두 맞아야 true다
            var comp = NewParentComponent(name);
            server.RegisterSceneObject(comp.NetId, new object[] { comp });
            typeof(NetworkBehaviour).GetMethod("MarkServerRegistered", Flags).Invoke(comp, null);   // RegisterAllToServer 가 하는 일과 동일
            return comp;
        }

        /// <summary>씬 저장 시 박히는 scene stamp 를 흉내낸다 — 인스턴스가 바뀌어도 같은 신원을 갖는다.</summary>
        private static void StampSceneNetId(NetworkParent comp, ulong netId)
        {
            var b = typeof(NetworkBehaviour);
            b.GetField("_sceneNetId", Flags).SetValue(comp, netId);
            b.GetField("_netId", Flags).SetValue(comp, netId);
            b.GetField("_netIdComputed", Flags).SetValue(comp, true);
        }

        private static NetworkParent RegisteredClient(NetworkClient client, NetworkParent comp)
        {
            client.Register(comp.NetId, new object[] { comp });
            typeof(NetworkBehaviour).GetMethod("MarkClientRegistered", Flags).Invoke(comp, null);
            return comp;
        }

        private static void InvokeUpdate(NetworkParent comp)
            => typeof(NetworkParent).GetMethod("Update", Flags).Invoke(comp, null);

        private static object GetField(object o, string name)
            => typeof(NetworkParent).GetField(name, Flags).GetValue(o);

        private static void SetField(object o, string name, object value)
            => typeof(NetworkParent).GetField(name, Flags).SetValue(o, value);

        // ---- authority: attach / detach / rejection ----

        [Test]
        public void 서버에서_부모를_설정하고_해제한다()
        {
            var server = new NetworkServer();
            var parent = RegisteredServer(server, "f08-parent");
            var child = RegisteredServer(server, "f08-child");

            Assert.IsTrue(child.TrySetParent(parent), "서버는 부모를 설정할 수 있다");
            Assert.AreEqual(parent.transform, child.transform.parent, "계층이 실제로 연결된다");
            Assert.AreEqual(parent.NetId, (ulong)GetField(child, "_parentNetId"), "부모 신원이 복제 필드에 실린다");
            Assert.AreEqual(parent.SubId, (byte)GetField(child, "_parentSubId"));
            Assert.IsTrue(child.HasParent);

            child.ClearParent();
            Assert.IsNull(child.transform.parent, "해제하면 씬 루트로 돌아간다");
            Assert.AreEqual(0UL, (ulong)GetField(child, "_parentNetId"), "복제 필드도 0으로 지워진다 (클라이언트에 전파)");
            Assert.IsFalse(child.HasParent);
        }

        [Test]
        public void 자기_자신을_부모로_지정하면_거부한다()
        {
            var server = new NetworkServer();
            var child = RegisteredServer(server, "f08-self");

            Assert.IsFalse(child.TrySetParent(child), "자기 참조는 거부한다");
            Assert.IsNull(child.transform.parent, "계층은 그대로다");
            Assert.IsFalse(child.HasParent, "복제 상태도 바뀌지 않는다 (와이어 오염 없음)");
        }

        [Test]
        public void 자손을_부모로_지정하면_순환이라_거부한다()
        {
            var server = new NetworkServer();
            var root = RegisteredServer(server, "f08-cycle-root");
            var mid = RegisteredServer(server, "f08-cycle-mid");
            var leaf = RegisteredServer(server, "f08-cycle-leaf");

            Assert.IsTrue(mid.TrySetParent(root));
            Assert.IsTrue(leaf.TrySetParent(mid));

            Assert.IsFalse(root.TrySetParent(leaf), "손자를 부모로 삼으면 순환이다 — 거부");
            Assert.AreEqual(0UL, (ulong)GetField(root, "_parentNetId"), "거부된 시도는 복제 상태를 남기지 않는다");
            Assert.IsNull(root.transform.parent);
        }

        [Test]
        public void 조상_탐색_상한보다_깊은_자손은_순환으로_거부한다()
        {
            var server = new NetworkServer();
            var root = RegisteredServer(server, "f08-deep-root");
            NetworkParent deepest = null;
            var parentTransform = root.transform;
            for (int i = 0; i < NetworkParent.MaxParentDepth + 2; i++)
            {
                var go = new GameObject($"f08-deep-{i}");
                go.transform.SetParent(parentTransform);
                deepest = go.AddComponent<NetworkParent>();
                parentTransform = go.transform;
            }

            Assert.IsFalse(root.TrySetParent(deepest), "상한보다 깊은 후보는 순환으로 간주해 거부한다 (부분 적용 없음)");
            Assert.IsFalse(root.HasParent);
            Assert.IsNull(root.transform.parent);
            Assert.AreEqual(0UL, (ulong)GetField(root, "_parentNetId"), "거부된 시도는 복제 상태를 남기지 않는다");
        }

        [Test]
        public void 클라이언트에서는_부모_설정이_거부된다()
        {
            var client = new NetworkClient();
            client.SetLocalConnId(1);
            UniNetEnvironment.SetClient(client);
            var parent = NewParentComponent("f08-client-parent");
            var child = NewParentComponent("f08-client-child");
            RegisteredClient(client, parent);
            RegisteredClient(client, child);

            Assert.IsFalse(child.TrySetParent(parent), "부모 링크는 서버 권위 — 클라이언트는 설정할 수 없다");
            Assert.IsNull(child.transform.parent);
        }

        [Test]
        public void 부모의_로컬_포즈가_복제_필드로_샘플된다()
        {
            var server = new NetworkServer();
            var parent = RegisteredServer(server, "f08-pose-parent");
            var child = RegisteredServer(server, "f08-pose-child");
            parent.transform.position = new Vector3(10f, 0f, 0f);

            Assert.IsTrue(child.TrySetParent(parent, new Vector3(1.5f, 2f, -3f), Quaternion.identity));
            InvokeUpdate(child);

            Assert.AreEqual(1.5f, (float)GetField(child, "_lpx"), 1e-4f, "부모 기준 로컬 좌표가 그대로 복제된다");
            Assert.AreEqual(2f, (float)GetField(child, "_lpy"), 1e-4f);
            Assert.AreEqual(-3f, (float)GetField(child, "_lpz"), 1e-4f);
        }

        // ---- client: apply / promotion / scene transition ----

        private static NetworkClient ClientWith(NetworkParent child, NetworkParent parent)
        {
            var client = new NetworkClient();
            client.SetLocalConnId(1);
            UniNetEnvironment.SetClient(client);
            RegisteredClient(client, parent);
            RegisteredClient(client, child);
            return client;
        }

        [Test]
        public void 클라이언트가_복제된_부모_링크를_적용한다()
        {
            var parent = NewParentComponent("f08-apply-parent");
            var child = NewParentComponent("f08-apply-child");
            ClientWith(child, parent);

            SetField(child, "_parentNetId", parent.NetId);
            SetField(child, "_parentSubId", parent.SubId);
            SetField(child, "_lpx", 2f);
            InvokeUpdate(child);

            Assert.AreEqual(parent.transform, child.transform.parent, "netId로 부모를 찾아 계층에 연결한다");
            Assert.AreEqual(2f, child.transform.localPosition.x, 1e-4f, "복제된 로컬 좌표를 적용한다");
            Assert.AreSame(parent, child.CurrentParent);
        }

        [Test]
        public void 부모가_사라지면_자식은_월드_자세를_지키며_루트로_승격된다()
        {
            var parent = NewParentComponent("f08-promote-parent");
            var child = NewParentComponent("f08-promote-child");
            ClientWith(child, parent);

            SetField(child, "_parentNetId", parent.NetId);
            SetField(child, "_parentSubId", parent.SubId);
            InvokeUpdate(child);
            Assert.AreEqual(parent.transform, child.transform.parent);
            child.transform.position = new Vector3(3f, 4f, 5f);

            // 서버가 부모를 지운 뒤 링크를 0으로 복제한 상태 — 클라이언트는 루트로 승격하되 월드 자세를 보존한다.
            SetField(child, "_parentNetId", 0UL);
            InvokeUpdate(child);

            Assert.IsNull(child.transform.parent, "죽은 부모 밑에 남지 않는다 (승격)");
            Assert.AreEqual(new Vector3(3f, 4f, 5f), child.transform.position, "월드 자세는 보존된다");
        }

        [Test]
        public void 서버는_부모_컴포넌트가_사라지면_링크를_스스로_지운다()
        {
            var server = new NetworkServer();
            var parent = RegisteredServer(server, "f08-dead-parent");
            var child = RegisteredServer(server, "f08-dead-child");
            Assert.IsTrue(child.TrySetParent(parent));

            Object.DestroyImmediate(parent);   // 부모 컴포넌트만 소멸 (게임이 자식을 먼저 떼어낸 경우)
            InvokeUpdate(child);

            Assert.AreEqual(0UL, (ulong)GetField(child, "_parentNetId"), "죽은 부모 링크는 서버가 스스로 지운다 (클라이언트에 승격으로 전파)");
            Assert.IsNull(child.transform.parent);
        }

        [Test]
        public void 부모가_아직_등록되지_않았으면_자식을_움직이지_않는다()
        {
            var child = NewParentComponent("f08-late-child");
            var parent = NewParentComponent("f08-late-parent");
            var client = new NetworkClient();
            client.SetLocalConnId(1);
            UniNetEnvironment.SetClient(client);
            RegisteredClient(client, child);   // 부모는 미등록 — 늦은 도착
            child.transform.position = new Vector3(7f, 0f, 0f);

            SetField(child, "_parentNetId", parent.NetId);
            SetField(child, "_parentSubId", parent.SubId);
            InvokeUpdate(child);

            Assert.IsNull(child.transform.parent, "미등록 부모는 아직 연결하지 않는다");
            Assert.AreEqual(new Vector3(7f, 0f, 0f), child.transform.position, "자식은 제자리에 남는다 (사라지지 않는다)");

            RegisteredClient(client, parent);   // 부모가 나중에 등록됨
            InvokeUpdate(child);
            Assert.AreEqual(parent.transform, child.transform.parent, "등록되면 다음 프레임에 연결된다");
        }

        [Test]
        public void 씬_전환으로_인스턴스가_새로_생겨도_부모_링크가_유지된다()
        {
            var parent = NewParentComponent("f08-scene-parent");
            var child = NewParentComponent("f08-scene-child");
            ulong parentId = parent.NetId;
            ulong childId = child.NetId;
            var client = new NetworkClient();
            client.SetLocalConnId(1);
            UniNetEnvironment.SetClient(client);
            RegisteredClient(client, parent);
            RegisteredClient(client, child);

            SetField(child, "_parentNetId", parentId);
            SetField(child, "_parentSubId", parent.SubId);
            SetField(child, "_lpx", 1.5f);
            SetField(child, "_lpy", 2f);
            SetField(child, "_lpz", -3f);
            var localRotation = Quaternion.Euler(0f, 30f, 0f);
            SetField(child, "_lrx", localRotation.x);
            SetField(child, "_lry", localRotation.y);
            SetField(child, "_lrz", localRotation.z);
            SetField(child, "_lrw", localRotation.w);
            InvokeUpdate(child);
            Assert.AreEqual(parent.transform, child.transform.parent);
            Assert.AreEqual(new Vector3(1.5f, 2f, -3f), child.transform.localPosition);

            // 씬 언로드는 부모 GameObject 와 그 자식들을 함께 파괴한다 → 같은 scene stamp 로 새 인스턴스가 다시 등록된다.
            Object.DestroyImmediate(parent.gameObject);
            var client2 = new NetworkClient();
            client2.SetLocalConnId(1);
            UniNetEnvironment.SetClient(client2);
            var reloadedParent = NewParentComponent("f08-scene-parent-2");
            StampSceneNetId(reloadedParent, parentId);
            RegisteredClient(client2, reloadedParent);
            var reloadedChild = NewParentComponent("f08-scene-child-2");
            StampSceneNetId(reloadedChild, childId);
            RegisteredClient(client2, reloadedChild);
            SetField(reloadedChild, "_parentNetId", parentId);   // 복제된 링크는 그대로 살아 돌아온다
            SetField(reloadedChild, "_parentSubId", parent.SubId);
            SetField(reloadedChild, "_lpx", 1.5f);
            SetField(reloadedChild, "_lpy", 2f);
            SetField(reloadedChild, "_lpz", -3f);
            SetField(reloadedChild, "_lrx", localRotation.x);
            SetField(reloadedChild, "_lry", localRotation.y);
            SetField(reloadedChild, "_lrz", localRotation.z);
            SetField(reloadedChild, "_lrw", localRotation.w);

            InvokeUpdate(reloadedChild);

            Assert.AreEqual(reloadedParent.transform, reloadedChild.transform.parent, "같은 netId 의 새 인스턴스에 다시 붙는다 (참조가 아니라 신원으로 해석)");
            Assert.AreEqual(new Vector3(1.5f, 2f, -3f), reloadedChild.transform.localPosition, "복제된 로컬 자세도 새 인스턴스에 적용된다");
            Assert.That(Quaternion.Angle(localRotation, reloadedChild.transform.localRotation), Is.LessThan(0.01f));
            Assert.AreSame(reloadedParent, reloadedChild.CurrentParent);
        }

        [Test]
        public void 부모가_움직여도_자식의_로컬_자세는_안정적이다()
        {
            var server = new NetworkServer();
            var parent = RegisteredServer(server, "f08-move-parent");
            var child = RegisteredServer(server, "f08-move-child");
            var localPosition = new Vector3(1f, 2f, 3f);
            var localRotation = Quaternion.Euler(0f, 45f, 0f);

            Assert.IsTrue(child.TrySetParent(parent, localPosition, localRotation));
            parent.transform.position = new Vector3(20f, 5f, -7f);
            InvokeUpdate(child);

            Assert.AreEqual(localPosition, child.transform.localPosition, "부모가 움직여도 자식의 로컬 좌표는 그대로다");
            Assert.That(Quaternion.Angle(localRotation, child.transform.localRotation), Is.LessThan(0.01f));
            Assert.AreEqual(localPosition.x, (float)GetField(child, "_lpx"), 1e-4f, "복제 필드도 부모 이동에 흔들리지 않는다");
        }

        [Test]
        public void NetworkParent가_없으면_계층에_관여하지_않는다()
        {
            var server = new NetworkServer();
            var watched = RegisteredServer(server, "f08-optin-watched");
            var plainParent = new GameObject("f08-optin-plain-parent");
            plainParent.transform.SetParent(watched.transform);
            var plain = new GameObject("f08-optin-plain");
            plain.transform.SetParent(plainParent.transform, true);

            InvokeUpdate(watched);   // another NetworkParent's frame must not touch a hierarchy it does not own

            Assert.IsNull(plain.GetComponent<NetworkParent>());
            Assert.AreEqual(plainParent.transform, plain.transform.parent, "NetworkParent가 없는 오브젝트의 계층은 그대로다");
        }
    }
}
