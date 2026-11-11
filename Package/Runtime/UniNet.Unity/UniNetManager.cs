using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using DRPC.Client.Network;
using DRPC.Server.Network;
using DRPC.Shared.Network;
using UniNet.Core;
using UniNet.Core.Hosting;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UniNet.Unity
{
    /// <summary>
    /// Connection lifecycle entry point — starts the server, client, or host. Transport and security come
    /// from the DRPC (RUDP + DTLS) stack as-is. Incoming RPCs and replication run on the driver's main-thread pump.
    /// </summary>
    public static class UniNetManager
    {
        static UniNetManager()
        {
            // Engine fault logger — Core stays UnityEngine-free; replication-tick serializer faults (ADR-0020)
            // surface as exceptions in the Console instead of silently vanishing into the no-op default.
            UniNetEnvironment.LogFault = ex => Debug.LogException(ex);
            // S1 (audit R1-F22) — non-fault warning sink for startup configuration advice (plaintext credential path etc.).
            // Core keeps a no-op default; the engine layer is what makes the advice visible.
            UniNetEnvironment.LogWarning = message => Debug.LogWarning(message);
        }

        private static RpcListenHandle _listenHandle;
        private static volatile bool _clientConnected;   // shared between the network thread (Disconnected handler) and the main thread — volatile for visibility

        /// <summary>
        /// Client session-ended event — raised on the main thread when the session ends remotely, with the
        /// application-level reason (ADR-0027): Kicked (server DisconnectClient), ServerShutdown (server stop),
        /// or ConnectionLost (no notice — network loss/timeout, or a best-effort notice lost with the connection).
        /// A voluntary <see cref="ClientStop"/> only clears <see cref="IsClientConnected"/> immediately and does NOT
        /// raise this event. Handle reconnect prompts, returning to the main menu, etc. here (connection lifecycle gateway).
        /// </summary>
        public static event Action<UniNetDisconnectReason> ClientDisconnected;

        /// <summary>True while the client is connected to the server with a live session (true after ClientAsync succeeds, false once the connection ends).</summary>
        public static bool IsClientConnected => _clientConnected;

        /// <summary>Starts a dedicated server and waits for client connections (server authority).</summary>
        public static Task ServerAsync(int port)
            => ServerAsync(port, null);

        /// <summary>Starts a server with explicit connection settings (pre-shared key, DTLS, timeouts, etc.).</summary>
        public static async Task ServerAsync(int port, UniNetEndpointOptions options)
        {
            var factory = RequireFactory();
            UniNetDriver.Ensure();
            var resolved = ResolveServerOptions(options);   // S1 — never null past this point: the safe defaults always apply
            WarnIfUnencryptedCredentialPath(resolved);   // S1 — one warning per start when credentials would travel in the clear
            var server = new NetworkServer();
            ApplyServerOptions(server, resolved);
            UniNetEnvironment.SetServer(server);
            NetworkBehaviour.RegisterAllToServer();

            // LIF-001 — the registrations above run before the socket binds: a failed listen (port already bound,
            // transport fault) must roll the environment back (detach the server) and rethrow, instead of leaving a
            // zombie server attached that IsServer and NetworkInstantiate treat as live. No flag un-registration is
            // needed — objects stamped under the failed instance's generation stop matching the next instance's
            // generation and are re-admitted automatically (NetworkServer.Generation comparison).
            try
            {
                // S1 (audit R1-F22) — ALWAYS the options overload. The old `options == null` fallback went through
                // RpcHost.ListenAsync(port, null), which silently bypassed every bound (MaxConnections included), so the
                // documented no-options quick-start came up with no connection cap. ResolveServerOptions turns a missing
                // option set into one carrying the secure defaults, and the listener now always receives the real values.
                var handle = await RpcHost.ListenWithOptionsAsync<HubBase>(port, resolved.ToRpcEndpointOptions(),
                    factory.CreateServerHub, OnConnected(server));

                _listenHandle = handle;
            }
            catch
            {
                UniNetEnvironment.SetServer(null);
                throw;
            }
        }

        /// <summary>
        /// S1 (audit R1-F22) — the endpoint options a server start actually runs with. Null (the no-options quick-start, and
        /// the HostAsync(port) path) becomes a fresh <see cref="UniNetEndpointOptions"/>, whose defaults are the secure ones
        /// (connection cap 256, game ServerRpc rate limit 256/s, game ServerRpc payload bound 65536 bytes). A caller-supplied
        /// instance is returned UNCHANGED — an explicit 0 stays 0, i.e. the documented unlimited escape hatch keeps working.
        /// </summary>
        internal static UniNetEndpointOptions ResolveServerOptions(UniNetEndpointOptions options)
            => options ?? new UniNetEndpointOptions();

        /// <summary>
        /// S1 (audit R1-F22) — pushes the resolved options onto the server runtime. Split out of <see cref="ServerAsync"/> so
        /// the option↔runtime mapping is observable without binding a socket (the EditMode suite asserts exactly this): every
        /// bound the options carry must reach the instance that enforces it, otherwise the secure defaults stop at the options
        /// object and an option-less start is still wide open.
        /// </summary>
        internal static void ApplyServerOptions(NetworkServer server, UniNetEndpointOptions resolved)
        {
            server.ExpectedProtocolVersion = resolved.ProtocolVersion ?? UniNet.Core.UniNetInfo.Version;   // ADR-0028 — handshake expectation
            server.VersionDeclareTimeoutMs = resolved.VersionDeclareTimeoutMs;   // CON-001 — undeclared-connection kick timeout (0 = hold indefinitely)
            server.ConnectionApprover = resolved.ConnectionApprover;   // CON-002 — game approval gate (null = CON-001 behavior)
            server.ServerRpcRateLimitPerSecond = resolved.ServerRpcRateLimitPerSecond;   // ADR-0032 / S1 — option default and runtime default agree (256)
            server.MaxServerRpcPayloadBytes = resolved.MaxServerRpcPayloadBytes;   // S1 — pre-parse game ServerRpc payload bound
        }

        /// <summary>
        /// S1 (audit R1-F22) — one warning per server start when the game-credential path (CON-002
        /// <see cref="UniNetEndpointOptions.ConnectionApprover"/>) runs over PLAINTEXT transport (no
        /// <see cref="UniNetEndpointOptions.ServerCertificate"/>, i.e. no DTLS). Not a fault — encryption is a deployment
        /// decision (ADR-0047) — but it is the combination that silently ships credentials in the clear, so it is reported
        /// through <see cref="UniNetEnvironment.LogWarning"/> once at start (never per connection, never per packet).
        /// </summary>
        internal static void WarnIfUnencryptedCredentialPath(UniNetEndpointOptions resolved)
        {
            if (resolved == null || resolved.ServerCertificate != null || resolved.ConnectionApprover == null) return;
            UniNetEnvironment.LogWarning(
                "[UniNet] 서버가 자격증명 승인 경로(ConnectionApprover)를 평문으로 시작합니다 — ServerCertificate(DTLS)를 설정하지 않으면 클라이언트 자격증명이 암호화되지 않습니다 (ADR-0047).");
        }

        /// <summary>
        /// Client-side scene transition handler (ADR-0035) — called by the generated hub (wire 11, main thread).
        /// Loads the Unity scene; ADR-0025 re-registration runs automatically on scene load.
        /// </summary>
        public static void OnSceneTransitionRequested(string sceneName)
        {
            Debug.Log($"[UniNet] 씬 전환 지시 — {sceneName}");
            SceneManager.LoadScene(sceneName);
        }

        /// <summary>
        /// ADR-0057 — additive scene load requested by the server (wire 11, mode 1). Async so the current world keeps
        /// rendering during the load; the sceneLoaded hook (ADR-0025) re-registers the new scene's objects and reports
        /// ready (wire 12) automatically.
        /// </summary>
        public static void OnSceneAdditiveRequested(string sceneName)
        {
            Debug.Log($"[UniNet] 씬 추가 적재 지시 — {sceneName}");
            var op = SceneManager.LoadSceneAsync(sceneName, LoadSceneMode.Additive);
            if (op == null)   // r1-3 — scene missing from Build Settings: LoadSceneAsync returns null and NOTHING reports — the server's SCN-002 hold would deadlock silently
            {
                Debug.LogError($"[UniNet] additive 씬 적재 실패 — 빌드 세팅에 없음: {sceneName} (즉시 준비 보고로 전환 게이트는 유지됨)");
                ReportSceneLoaded(sceneName);   // symmetric with the unload path — the gate survives, the game sees the error
            }
        }

        /// <summary>
        /// ADR-0057 — additive scene unload requested by the server (wire 11, mode 2). The server already destroyed
        /// that scene's registered objects (destroy messages precede this command on the same reliable stream), so the
        /// unload only removes the local scene; the sceneUnloaded hook (driver) reports ready (wire 12).
        /// </summary>
        public static void OnSceneUnloadRequested(string sceneName)
        {
            Debug.Log($"[UniNet] 씬 언로드 지시 — {sceneName}");
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (s.name != sceneName) continue;
                _ = SceneManager.UnloadSceneAsync(s);
                return;
            }
            Debug.LogWarning($"[UniNet] 언로드 지시 씬이 로드되어 있지 않음 — 즉시 준비 보고: {sceneName}");
            ReportSceneLoaded(sceneName);   // not loaded (already gone) — report so the server's gate does not wait forever
        }

        /// <summary>Sends the scene-loaded report to the server (ADR-0035, wire 12) — call after the scene and registration settle.</summary>
        public static void ReportSceneLoaded(string sceneName)
        {
            var sender = UniNetEnvironment.ClientSender;
            if (sender == null) return;
            var w = MessageProtocol.Serialize.MessageBufferWriter.Create();
            byte[] payload;
            try
            {
                w.WriteString(sceneName);
                payload = w.ToArray();
            }
            finally { w.Dispose(); }   // R1-F09 — the rented buffer returns on every path (ToArray already copied)
            sender.UniNetSend(global::UniNet.Core.Hosting.UniNetWireIds.SceneLoaded, payload, global::DRPC.RpcDeliveryMode.ReliableOrdered);
        }

        /// <summary>
        /// Reconnects to the server after a disconnect (ADR-0034) — preserves the session token so the server reattaches
        /// the grace-held session (objects + ownership). The generated client hub automatically sends the resume request.
        /// Returns whether a reconnect was ATTEMPTED AND the connection established — it is NOT the reattach outcome:
        /// observe <see cref="NetworkClient.ResumeResultReceived"/> (or <c>NetworkClient.LastResumeResult</c>) for the
        /// terminal result (REC-001 — Reattached, or the exact rejection reason; a SessionNotFound detach race retries
        /// automatically at 0.5 s intervals until the server's grace window closes).
        /// Returns false when there was no previous session to resume.
        /// </summary>
        public static async Task<bool> ReconnectAsync(string address, int port, UniNetEndpointOptions options = null)
        {
            var prevToken = UniNetEnvironment.Client?.SessionToken ?? string.Empty;
            if (prevToken.Length == 0) return false;   // no stored session — nothing to resume (inactive: empty token)
            await ClientAsync(address, port, options);
            return true;
        }

        /// <summary>Connects as a client to the server at the given address.</summary>
        public static Task ClientAsync(string address, int port)
            => ClientAsync(address, port, null);

        /// <summary>Connects with explicit connection settings.</summary>
        public static async Task ClientAsync(string address, int port, UniNetEndpointOptions options)
        {
            var factory = RequireFactory();
            UniNetDriver.Ensure();
            SweepClientDynamicSpawns();   // F06 — purge the PREVIOUS client generation's dynamic mirrors BEFORE the swap: a leftover mirror keeps its cached dynamic netId, is skipped by the fresh generation's scene registration, and a catch-up spawn of a recycled id would instantiate a second live instance beside the stale one
            var prevToken = UniNetEnvironment.Client?.SessionToken ?? string.Empty;
            UniNetEnvironment.SetClient(new NetworkClient());
            UniNetEnvironment.Client.SessionToken = prevToken;   // ADR-0034 — carry for reattach (empty = fresh session)
            UniNetEnvironment.SetClientSender(null);   // so a stale session hub's late Disconnected fails the hub identity filter
            UniNetEnvironment.LocalProtocolVersion = options?.ProtocolVersion ?? UniNet.Core.UniNetInfo.Version;   // ADR-0028 — declared on connect by the generated hub
            UniNetEnvironment.LocalCredential = options?.ConnectionCredential ?? string.Empty;   // CON-002 — rides the wire-7 declaration (empty = no credential presented)
            NetworkBehaviour.RegisterAllToClient();

            // Wrap client hub creation to observe session end (Disconnected) — mirrors the server-side OnConnected wiring
            Task connect = options != null
                ? RpcClient.ConnectWithOptionsAsync<HubBase>(address, port, options.ToRpcEndpointOptions(), CreateWatchedHub)
                : RpcClient.ConnectAsync<HubBase>(address, port, null, CreateWatchedHub);

            try
            {
                await connect;
            }
            catch
            {
                _clientConnected = false;   // no stuck "connected" state even if the failed hub never raised Disconnected
                throw;
            }

            return;

            // Attach a hub-specific end observer the moment the hub is created. The flag is confirmed right after subscribing,
            // so a Disconnected observed on the network thread before the await resumes is not swallowed by the guard.
            // volatile guarantees visibility between the main and network threads; the tiny window between the factory
            // returning and the assignment is covered by the connect-failure catch.
            HubBase CreateWatchedHub(IMessageChannel channel)
            {
                var hub = factory.CreateClientHub(channel);
                hub.Disconnected += () =>
                {
                    if (!ReferenceEquals(hub, UniNetEnvironment.ClientSender)) return;   // ignore late observation from a stale session hub
                    if (!_clientConnected) return;   // absorb duplicate fires and voluntary ClientStop — ClientStop clears the flag first
                    _clientConnected = false;
                    // ADR-0027 — the disconnect notice (if any) arrived before the transport close, so the stored reason is final here;
                    // no notice means an unexplained transport loss
                    var client = UniNetEnvironment.Client;
                    var reason = client != null && client.LastDisconnectReason != UniNetDisconnectReason.None
                        ? client.LastDisconnectReason
                        : UniNetDisconnectReason.ConnectionLost;
                    UniNetEnvironment.QueueOnMain(() => RaiseClientDisconnected(reason));   // may arrive on a network thread — marshal to the main queue
                };
                _clientConnected = true;
                return hub;
            }
        }

        private static void RaiseClientDisconnected(UniNetDisconnectReason reason)
        {
            var handlers = ClientDisconnected;
            if (handlers == null) return;
            foreach (Action<UniNetDisconnectReason> handler in handlers.GetInvocationList())
            {
                try { handler(reason); }
                catch (Exception e) { Debug.LogException(e); }   // isolate each subscriber — same pattern as the generated code's main-pump guard
            }
        }

        /// <summary>Starts as a listen server — server and client in one process (for development and testing — loopback RUDP round-trips).</summary>
        public static Task HostAsync(int port)
            => HostAsync(port, null, null);

        /// <summary>Starts a listen server with explicit connection settings (applied to the server and client sides separately).</summary>
        public static async Task HostAsync(int port, UniNetEndpointOptions serverOptions, UniNetEndpointOptions clientOptions)
        {
            await ServerAsync(port, serverOptions);
            await ClientAsync("127.0.0.1", port, clientOptions);
        }

        /// <summary>Stops the client — closes the hub connection (Disconnect + Dispose) and clears environment state. Idempotent: no-op when not connected. Synchronous — safe in pre-shutdown paths.
        /// Dynamically spawned mirrors are destroyed here — a stale dynamic object keeps its cached netId and
        /// aliases onto the NEXT session's recycled ids (double joins, wrong-owner reads). The sweep is client-role-aware
        /// (F06): in host mode the live server's authoritative dynamic originals and their registry entries are
        /// preserved — the still-listening server owns them until ServerStop.
        /// The voluntary stop is announced on the wire (REC-002, wire 15) so the server skips the grace save —
        /// this stop burns the resume token, so a preserved session could never be resumed and would only block
        /// orphan adoption. Synchronous with a bounded flush window: the notice's reliable send is awaited for at
        /// most 250 ms before the close (loopback completes in under a millisecond). A faulted or timed-out send
        /// keeps the server's legacy grace behavior (harmless degradation).</summary>
        public static void ClientStop()
        {
            var sender = UniNetEnvironment.ClientSender;
            _clientConnected = false;   // explicit stop — state clears immediately regardless of whether the session-end event fires
            UniNetEnvironment.SetClientSender(null);
            UniNetEnvironment.SetClient(null);
            SweepClientDynamicSpawns();   // F06 — client-role teardown: mirrors only; the host's live server originals survive until ServerStop
            if (sender is global::DRPC.Shared.Network.HubBase hub)
            {
                // REC-002 — announce BEFORE the close (payload empty: identity rides the channel). UniNetSend is
                // fire-and-forget and closing immediately raced the close, intermittently losing the notice (observed
                // on loopback), so the underlying HubBase.SendRPC is invoked for its task and awaited with a bound —
                // it is protected in DRPC, hence the reflective call (DRPC versions are pinned in update-dlls.sh; a
                // shape change degrades to the fire-and-forget path). A faulted or timed-out wait keeps the legacy
                // grace path (harmless degradation).
                var notice = TrySendNotice(hub);
                if (notice != null)
                {
                    try { notice.Wait(TimeSpan.FromMilliseconds(250)); }   // loopback completes well under a millisecond — the bound only caps pathological cases
                    catch { /* faulted send = the notice rides the close-race legacy path */ }
                    // Drain window (ADR-0027 precedent — ServerStopAsync's 150 ms client-dispatch grace): the send task completes
                    // at queue acceptance, and Disconnect+Dispose would tear the session down before the pipeline thread writes
                    // the queued notice — observed as intermittent loss on loopback even with the task wait alone.
                    System.Threading.Thread.Sleep(150);
                }
                else
                {
                    sender.UniNetSend(global::UniNet.Core.Hosting.UniNetWireIds.IntentionalLeave, Array.Empty<byte>(), global::DRPC.RpcDeliveryMode.ReliableOrdered);   // reflect path unavailable — best effort
                }
                hub.Disconnect();
                hub.Dispose();
            }
        }

        /// <summary>Send task lookup for the pinned DRPC shape (SendRPC is protected in HubBase) — cached once; null when the pinned shape changed, so callers degrade to the fire-and-forget send.</summary>
        private static readonly System.Reflection.MethodInfo SendNoticeRpc = typeof(global::DRPC.Shared.Network.HubBase)
            .GetMethod("SendRPC", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null, new[] { typeof(int), typeof(byte[]), typeof(global::DRPC.RpcDeliveryMode) }, null);

        /// <summary>Invokes the protected DRPC send for the voluntary-leave notice and returns its task (null when the reflective lookup is unavailable).</summary>
        private static System.Threading.Tasks.Task TrySendNotice(global::DRPC.Shared.Network.HubBase hub)
        {
            if (SendNoticeRpc == null) return null;
            try
            {
                return SendNoticeRpc.Invoke(hub, new object[] { 15, Array.Empty<byte>(), global::DRPC.RpcDeliveryMode.ReliableOrdered }) as System.Threading.Tasks.Task;
            }
            catch
            {
                return null;   // reflective invocation failed — caller falls back to the fire-and-forget send
            }
        }

        /// <summary>Stops the dedicated server — tells every client the shutdown is intentional (ADR-0027 notice, flushed to the wire), stops the listener (unbinding the socket), clears environment state, and destroys dynamically spawned objects (LIF-001 — same sweep as the synchronous ServerStop, so stale netIds cannot alias onto the next session). Idempotent: no-op when not listening.</summary>
        public static async Task ServerStopAsync()
        {
            var handle = _listenHandle;
            _listenHandle = null;
            var server = UniNetEnvironment.Server;
            if (server != null)
            {
                try { await server.BroadcastDisconnectNoticeAsync(UniNetDisconnectReason.ServerShutdown); }
                catch { /* best effort — stop proceeds regardless */ }
                await Task.Delay(150);   // grace — let clients dispatch the notices before the close datagrams arrive (same rationale as DisconnectClient)
            }
            UniNetEnvironment.SetServer(null);
            if (handle != null)
                await handle.DisposeAsync();
            // LIF-001 — sweep dynamic spawns exactly like the synchronous ServerStop does: a stopped server's
            // dynamic objects keep cached server-assigned netIds that would alias onto the next session's recycled
            // ids. Only the synchronous path swept before, so an async stop leaked ghosts across restarts.
            // Gated on "this call actually stopped something" (r26 I-1): a client-only process calling
            // ServerStopAsync must not have its mirrors destroyed by a server-lifecycle sweep.
            if (server != null || handle != null)
                SweepDynamicSpawns();
        }

        /// <summary>Stops the dedicated server synchronously — for paths that cannot await (e.g. right before application quit). Performs the same cleanup as ServerStopAsync via synchronous Dispose.</summary>
        public static void ServerStop()
        {
            var handle = _listenHandle;
            _listenHandle = null;
            UniNetEnvironment.Server?.BroadcastDisconnectNotice(UniNetDisconnectReason.ServerShutdown);
            UniNetEnvironment.SetServer(null);
            handle?.Dispose();
            SweepDynamicSpawns();   // 서버 쪽 동적 스폰 원본도 마찬가지 — 낡은 netId 재사용 충돌 방지
        }

        /// <summary>Stops the host (server + client) — ClientStop + ServerStopAsync. Use HostStop on synchronous paths.</summary>
        public static async Task HostStopAsync()
        {
            ClientStop();
            await ServerStopAsync();
        }

        /// <summary>Stops the host (server + client) synchronously — for paths right before application quit.</summary>
        public static void HostStop()
        {
            ClientStop();
            ServerStop();
        }

        /// <summary>
        /// Server-side dynamic spawn — clones a spawnable-marked prefab (NetworkSpawnable on the root, ADR-0024),
        /// registers it, and replicates the spawn. Returns the registered instance (the prefab asset stays put).
        /// Objects without a stamped marker — runtime-created templates, unmarked prefabs — are rejected with a warning
        /// (edit-time marking is the only path; a marker added at runtime has no stamped id either).
        /// The clone is a serialization copy, so only public and [SerializeField] fields carry over — initialize private
        /// [Replicated] state in the configure callback (runs right after the clone, before the spawn is replicated).
        /// ALL NetworkBehaviours on the object are registered as slots (multi-component support — slot order = GetComponents order).
        /// Both ends must ship the same prefab — the spawn message identifies it by the stamped prefab id and each
        /// client instantiates its copy from the baked prefab table. Server authority — valid on server/host only.
        /// </summary>
        public static GameObject NetworkInstantiate(GameObject original)
            => NetworkInstantiateCore(original, original.transform.position, original.transform.rotation, null, 0);

        /// <summary>Clones, registers, and replicates with an explicit position and rotation. Returns the registered instance.</summary>
        public static GameObject NetworkInstantiate(GameObject original, Vector3 position, Quaternion rotation)
            => NetworkInstantiateCore(original, position, rotation, null, 0);

        /// <summary>Clones, registers, and replicates with an explicit position, rotation, and configure callback. Returns the registered instance.</summary>
        public static GameObject NetworkInstantiate(GameObject original, Vector3 position, Quaternion rotation, Action<GameObject> configure)
            => NetworkInstantiateCore(original, position, rotation, configure, 0);

        /// <summary>Destroys every dynamically spawned network object — session teardown. Stale dynamic objects
        /// survive scene loads (DontDestroyOnLoad) and alias onto the next session's recycled netIds.</summary>
        static void SweepDynamicSpawns()
        {
            foreach (var nb in UnityEngine.Object.FindObjectsByType<NetworkBehaviour>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (!nb.IsDynamicSpawn) continue;
                if (Application.isPlaying) UnityEngine.Object.Destroy(nb.gameObject);
                else UnityEngine.Object.DestroyImmediate(nb.gameObject);   // edit mode (batch validation) — Destroy is not allowed there
            }
        }

        /// <summary>
        /// F06 — client-session dynamic sweep: destroys the local dynamic-spawn objects a CLIENT session owns (mirrors,
        /// client-only spawns) while preserving the live server's authoritative originals in host mode. Membership is
        /// decided by LIVE SERVER ENTRY IDENTITY — never by netId alone: a stale mirror can carry a recycled id that a
        /// NEW server original now holds (a different component/GameObject). An object whose GameObject still matches a
        /// live dynamic entry's instance component is an authoritative original and survives; every other dynamic object
        /// is swept. Registry integrity is NOT destroy-callback-driven (nothing unregisters by netId on destruction), so
        /// a play-mode deferred Destroy surviving past a generation swap cannot wipe the new registry's entries — the
        /// stale client registry is replaced wholesale on the swap and the new one only ever holds fresh instances.
        /// </summary>
        static void SweepClientDynamicSpawns()
        {
            var keep = new HashSet<GameObject>();
            var server = UniNetEnvironment.Server;
            if (server != null)
                foreach (var (_, entry) in server.SnapshotObjects())
                    if (entry.IsDynamic && entry.Instance is NetworkBehaviour nb && nb != null && nb.gameObject != null)
                        keep.Add(nb.gameObject);   // identity match: this exact GameObject is the live server original

            var doomed = new HashSet<GameObject>();
            foreach (var nb in UnityEngine.Object.FindObjectsByType<NetworkBehaviour>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (nb == null || nb.gameObject == null) continue;   // sibling component of a GameObject destroyed earlier in this sweep (multi-component) — already gone
                if (!nb.IsDynamicSpawn) continue;
                var go = nb.gameObject;
                if (keep.Contains(go)) continue;   // host original — identity-matched to a live server entry, kept until ServerStop
                if (!doomed.Add(go)) continue;   // multi-component object — destroy its GameObject exactly once
                if (Application.isPlaying) UnityEngine.Object.Destroy(go);
                else UnityEngine.Object.DestroyImmediate(go);   // edit mode (batch validation) — Destroy is not allowed there
            }
        }

        /// <summary>
        /// Server-side dynamic spawn with an explicit owning connection — the object belongs to that
        /// connection from the first message (ownership survives other clients joining/leaving/rejoining).
        /// </summary>
        public static GameObject NetworkInstantiate(GameObject original, long ownerConnId)
            => NetworkInstantiateCore(original, original.transform.position, original.transform.rotation, null, ownerConnId);

        public static GameObject NetworkInstantiate(GameObject original, Action<GameObject> configure)
            => NetworkInstantiateCore(original, original.transform.position, original.transform.rotation, configure, 0);

        private static GameObject NetworkInstantiateCore(GameObject original, Vector3 position, Quaternion rotation, Action<GameObject> configure, long ownerConnId)
        {
            var server = UniNetEnvironment.Server;
            var marker = original != null ? original.GetComponent<NetworkSpawnable>() : null;
            if (server == null || marker == null || marker.PrefabId == 0)
            {
                Debug.LogWarning($"[UniNet] NetworkInstantiate 는 NetworkSpawnable 이 각인된 프리팹만 스폰할 수 있다 (ADR-0024) — 런타임 생성 오브젝트·미마킹 프리팹은 거부된다: {(original != null ? original.name : "null")}");
                return null;
            }
            var comps = original.GetComponents<NetworkBehaviour>();
            if (comps.Length == 0)
            {
                Debug.LogWarning("[UniNet] spawnable 프리팹 루트에 NetworkBehaviour 가 없다 — 스폰 거부");
                return null;
            }

            var instance = UnityEngine.Object.Instantiate(original, position, rotation);
            configure?.Invoke(instance);
            var instComps = instance.GetComponents<NetworkBehaviour>();
            if (instComps.Length > byte.MaxValue)
            {
                Debug.LogError($"[UniNet] 오브젝트당 NetworkBehaviour는 최대 255개다 (SubId byte 상한) — 스폰 거부: {instance.name}");
                if (Application.isPlaying) UnityEngine.Object.Destroy(instance);
                else UnityEngine.Object.DestroyImmediate(instance);   // edit mode (batch validation) — Destroy is not allowed there
                return null;
            }

            var netId = server.RegisterDynamicObject(instComps, ownerConnId, marker.PrefabId);
            for (byte i = 0; i < instComps.Length; i++)
            {
                instComps[i].AssignNetId(netId);
                instComps[i].AssignSubId(i);
                instComps[i].MarkServerRegistered();
            }
            server.BroadcastSpawn(netId);
            return instance;
        }

        /// <summary>Destroys a dynamic object — replicates the destroy to all clients and destroys the local object. Use on objects spawned via NetworkInstantiate (whole object, all subs).</summary>
        public static void NetworkDestroy(GameObject instance)
        {
            var server = UniNetEnvironment.Server;
            var nb = instance != null ? instance.GetComponent<NetworkBehaviour>() : null;
            if (server == null || nb == null)
            {
                Debug.LogWarning("[UniNet] NetworkDestroy 는 서버에서 NetworkBehaviour 컴포넌트가 있는 오브젝트에만 유효하다");
                return;
            }

            server.DestroyObject(nb.NetId);
            UnityEngine.Object.Destroy(instance);
        }

        /// <summary>
        /// Departure cleanup (ADR-0031, main thread) — destroys every DYNAMIC object owned by the connection INCLUDING
        /// the local GameObjects: NetworkDestroy (deregistration + destroy wire + visibility cleanup) + Object.Destroy.
        /// Precise from server-side entries — no scene scans. Call from the ClientDisconnected handler (it fires before
        /// ownership reassignment, so the leaver's objects are identified exactly). Scene objects are untouched (their
        /// ownership falls to the reassignment policy). Returns the number destroyed.
        /// </summary>
        public static int DestroyObjectsOwnedBy(long connId)
        {
            var server = UniNetEnvironment.Server;
            if (server == null) return 0;
            int destroyed = 0;
            foreach (var (netId, entry) in server.SnapshotObjects())   // copy — NetworkDestroy mutates the registry mid-iteration
            {
                if (!entry.IsDynamic || entry.OwnerConnId != connId) continue;
                if (entry.Instance is NetworkBehaviour nb && nb != null)
                {
                    NetworkDestroy(nb.gameObject);
                    destroyed++;
                }
                else if (server.DestroyObject(netId))   // engine-less instance — network-side destroy only (Core companion behavior)
                    destroyed++;
            }
            return destroyed;
        }

        private static UniNetHubFactory RequireFactory()
            => UniNetEnvironment.HubFactory
               ?? throw new InvalidOperationException(
                   "UniNet 생성 허브가 등록되지 않았습니다. NetworkBehaviour 파생 타입이 있는 어셈블리에서만 네트워킹을 시작할 수 있습니다.");

        private static Func<HubBase, Task> OnConnected(NetworkServer server)
        {
            return hub =>
            {
                if (hub is IUniNetSystemChannel channel)
                {
                    server.AttachConnection(channel);
                    hub.Disconnected += () => server.DetachConnection(channel);
                }
                return Task.CompletedTask;
            };
        }
    }

    /// <summary>
    /// Hidden driver — drives the main-thread pump (executes incoming dispatches) and the server replication tick from Update.
    /// </summary>
    internal sealed class UniNetDriver : MonoBehaviour
    {
        private static UniNetDriver _instance;

        /// <summary>Creates the driver if missing (once, at first network start). Hidden with HideAndDontSave so it survives scene reloads and is excluded from saves.</summary>
        public static void Ensure()
        {
            if (_instance != null) return;
            UniNetTime.LocalClock = () => Time.unscaledTimeAsDouble;   // P4 — swap the core clock for Unity's unscaled clock (shared process-wide)
            SceneManager.sceneLoaded += OnSceneLoaded;   // ADR-0025 — process-lifetime subscription; the driver survives scene reloads
            SceneManager.sceneUnloaded += OnSceneUnloaded;   // ADR-0057 — unload readiness reporting (paired unsubscribe in OnDestroy, F08 pattern)
            var go = new GameObject("UniNetDriver") { hideFlags = HideFlags.HideAndDontSave };
            _instance = go.AddComponent<UniNetDriver>();
        }

        /// <summary>ADR-0057 — reports a scene UNLOAD as ready (wire 12) so the server's transition gate completes. Mirrors the
        /// sceneLoaded registration+report hook (ADR-0025) for the unload direction; queued to the main pump like its sibling.</summary>
        private static void OnSceneUnloaded(Scene scene)
        {
            string sceneName = scene.name;
            UniNetEnvironment.QueueOnMain(() => UniNetManager.ReportSceneLoaded(sceneName));
        }

        private void OnDestroy()
        {
            // F08 — pair the ADR-0025 sceneLoaded subscription with this driver's ACTUAL lifetime: Ensure re-subscribes
            // when a destroyed singleton is recreated, so without this mirrored unsubscription every destroy/recreate
            // cycle accumulated a duplicate delegate (double registration runs and double scene-ready reports).
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneUnloaded -= OnSceneUnloaded;   // ADR-0057 — F08 mirrored unsubscribe
            if (ReferenceEquals(_instance, this)) _instance = null;   // a stale reference must not block the next Ensure
        }

        /// <summary>Late-scene registration (ADR-0025) — re-runs scene-object registration on every scene load so
        /// NetworkBehaviours in scenes loaded AFTER connecting (lobby → gameplay flow) become reachable on both ends.
        /// Idempotent: objects already registered under the current session are skipped, so only the newly loaded
        /// scene's objects register. Unloaded scenes leave stale dictionary entries behind — harmless (scene ids are
        /// unique per scene asset and never targeted again; the server sweep drops destroyed instances).</summary>
        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            string sceneName = scene.name;
            // Deferred to the next main-thread pump drain: a load initiated INSIDE an RPC dispatch (game-side
            // LoadScene in a multicast implementation) would otherwise re-run registration on the pump's callstack,
            // contending with network threads — listen-server clients deadlocked at the loading gate in production
            // (ck-darkness 3-EXE verification, 2026-10-08). The queue drains from a clean driver Update next frame.
            UniNetEnvironment.QueueOnMain(() =>
            {
                int server = NetworkBehaviour.RegisterAllToServer();
                int client = NetworkBehaviour.RegisterAllToClient();
                if (server > 0 || client > 0)
                    Debug.Log($"[UniNet] 씬 로드 네트 등록 — {sceneName}: 서버 +{server}, 클라 +{client}");
                UniNetManager.ReportSceneLoaded(sceneName);   // ADR-0035 — auto-report after registration (server gate checks all connections ready)
            });
        }

        private static double _nextTimeSync;   // P4 — periodic TimeSync broadcast (assumes a single driver instance)
        private static double _nextPing;   // ADR-0029 — periodic client RTT probe (assumes a single driver instance)

        private void Update()
        {
            // An exception thrown by a game event handler (including lifecycle events) must not kill the pump — remaining
            // queued work resumes next frame (same pattern as the generated code's main-pump guard)
            try { UniNetEnvironment.PumpMain(); }
            catch (Exception e) { Debug.LogException(e); }
            var server = UniNetEnvironment.Server;
            if (server != null)
            {
                var objects = server.SnapshotObjects();   // once per frame — shared by the sweep and the tick (avoids a second copy)
                var alive = SweepDestroyed(server, objects);   // drop destroyed entries and tick only the living ones
                RecordRewindHistory(alive, Time.unscaledTimeAsDouble);   // P4 — record positions for rewind-tracked objects
                server.TickReplication(alive, Time.unscaledTimeAsDouble);
                server.SweepGraceSessions(Time.unscaledTimeAsDouble);   // ADR-0034 — expire grace sessions   // feed the real clock — activates P3 rate and starvation policies
                server.SweepUnapprovedConnections(Time.unscaledTimeAsDouble);   // CON-001 — kick undeclared connections at the same cadence
                BroadcastTimeSync(server, Time.unscaledTimeAsDouble);   // P4 — time sync (once per second)
            }

            // REC-001 — resume retry cadence: while a SessionNotFound retry window is armed (wire 14), re-send the
            // resume request at 0.5 s intervals until the window closes or a terminal result arrives
            UniNetEnvironment.Client?.TickResumeRetry();

            // ADR-0029 — client RTT probe: ping once per second while connected; the generated server hub echoes it
            // (wire 9) and the client handler EMA-smooths the round trip into NetworkClient.RoundTripTimeMs.
            // The probe piggybacks the current RTT so the server keeps a per-connection view (ServerConnection.RttMs).
            if (UniNetManager.IsClientConnected
                && Time.unscaledTimeAsDouble >= _nextPing
                && UniNetEnvironment.ClientSender != null)
            {
                _nextPing = Time.unscaledTimeAsDouble + 1.0;
                var w = MessageProtocol.Serialize.MessageBufferWriter.Create();
                byte[] probe;
                try
                {
                    w.WriteDouble(StopwatchElapsedSeconds());   // probe origin — Stopwatch domain: readable from any thread (the echo handler runs on the dispatch thread, where Unity clocks throw)
                    w.WriteDouble(UniNetEnvironment.Client.RoundTripTimeMs);
                    probe = w.ToArray();
                }
                finally { w.Dispose(); }   // R1-F09 — the rented buffer returns on every path (ToArray already copied)
                UniNetEnvironment.ClientSender.UniNetSend(global::UniNet.Core.Hosting.UniNetWireIds.RttPing, probe, global::DRPC.RpcDeliveryMode.ReliableOrdered);
            }
        }

        /// <summary>Monotonic thread-safe clock (ADR-0029 RTT probe domain) — Stopwatch-based, independent of Unity's main-thread-only clocks.</summary>
        private static double StopwatchElapsedSeconds()
            => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

        /// <summary>P4 time sync — periodically replicates the server-authoritative clock to every connection (UE ReplicatedWorldTimeSeconds equivalent).</summary>
        private static void BroadcastTimeSync(NetworkServer server, double serverTime)
        {
            if (serverTime < _nextTimeSync) return;
            _nextTimeSync = serverTime + 1.0;
            foreach (var conn in server.SnapshotConnections())
                if (!conn.Disconnected)
                    conn.Channel.SendTimeSync(serverTime);
        }

        /// <summary>P4 — records positions of rewind-tracked objects (NetworkRewindHistory) in server-domain time.</summary>
        private static void RecordRewindHistory(IReadOnlyList<(ulong NetId, NetworkServer.ServerObjectEntry Entry)> objects, double serverTime)
        {
            foreach (var (_, entry) in objects)
                if (entry.Instance is NetworkBehaviour nb && nb.NetworkRewindHistory)
                    nb.RecordRewindSample(serverTime);
        }

        private static readonly List<(ulong NetId, NetworkServer.ServerObjectEntry Entry)> AliveScratch = new();

        /// <summary>
        /// Detects network objects that vanished via a plain Destroy, replicates their destruction, and returns only the living entries.
        /// Prevents a same-frame tick from touching a destroyed component's transform and blowing up the whole tick with a MissingReferenceException.
        /// ponytail: full O(n) scan every frame — swap for destroyed-event hooks if object counts grow. Scratch list reused (single driver instance assumed).
        /// </summary>
        private static List<(ulong NetId, NetworkServer.ServerObjectEntry Entry)> SweepDestroyed(
            NetworkServer server, IReadOnlyList<(ulong NetId, NetworkServer.ServerObjectEntry Entry)> objects)
        {
            AliveScratch.Clear();
            foreach (var (netId, entry) in objects)
            {
                if (entry.Instance is UnityEngine.Object u && u == null)
                    server.DestroyObject(netId);
                else
                    AliveScratch.Add((netId, entry));
            }
            return AliveScratch;
        }
    }
}
