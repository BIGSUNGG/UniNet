using System.Collections.Generic;
using UniNet.Core;
using UniNet.Core.Hosting;
using UnityEngine;

namespace UniNet.Unity
{
    /// <summary>
    /// Base class for networked objects — the MonoBehaviour that RPCs and replication target.
    /// A networked entity is a whole GameObject (one netId — scene objects hash their scene path, dynamic spawns get a server-assigned id).
    /// If a GameObject has multiple NetworkBehaviours, each gets its own SubId (slot) and replicates/RPCs independently (See ADR-0010).
    /// Slot order follows GetComponents order — never add or remove components at runtime (both ends must agree on slots).
    /// </summary>
    public abstract partial class NetworkBehaviour : MonoBehaviour, IUniNetSpawnTransform, IUniNetReplicationPolicy
    {
        // Stamped by SceneNetIdPostprocessor at scene save time — FNV-1a 64 hash of the object's GlobalObjectId
        // (scene GUID + local file id). Identity survives renames, sibling reorders, added/removed objects,
        // DontDestroyOnLoad moves and differing build versions; the hierarchy-path hash below is only a fallback
        // for objects whose scene has never been saved with the postprocessor (See ADR-0023).
        [SerializeField] private ulong _sceneNetId;
        private ulong _netId;
        private bool _netIdComputed;
        private bool _netIdIsDynamic;   // 서버가 부여한 동적 스폰 아이디 — 낡은 판의 잔재 재등록 방지용
        private byte _subId;
        // LIF-001 — registration STAMPS, not one-way flags: the generation of the server/client instance this
        // object registered under (0 = never registered). Comparing against the current NetworkServer.Generation /
        // NetworkClient.Generation makes a stop → start restart invalidate the old stamp on its own — the previous
        // booleans could only ever go true, so scene objects were silently never re-registered with a restarted
        // server (they became unreachable on the new session).
        private ulong _registeredServerGen;
        private ulong _registeredClientGen;

        /// <summary>Networked object ID — one per GameObject. Scene objects prefer the edit-time-stamped serialized ID (GlobalObjectId hash — stable across structure and build differences); unsaved/never-stamped objects fall back to the FNV-1a 64-bit hierarchy-path hash; dynamic spawns use a server-assigned value (AssignNetId preempts both).</summary>
        public ulong NetId
        {
            get
            {
                if (!_netIdComputed)
                {
                    _netId = _sceneNetId != 0 ? _sceneNetId : Fnv1a.Hash64(BuildHierarchyPath());
                    _netIdComputed = true;
                }
                return _netId;
            }
        }

        /// <summary>This component's sub-slot within its object — GetComponents order (assigned on registration).</summary>
        public byte SubId => _subId;

        /// <summary>True when running with server authority (on server or host). LIF-001 — requires a registration stamp from the CURRENT server generation, so a restarted server reports false until the object re-registers.</summary>
        public bool IsServer => UniNetEnvironment.Server != null && _registeredServerGen == NetworkServer.Generation;

        /// <summary>True when connected as a client (on client or host). LIF-001 — requires a registration stamp from the CURRENT client generation, matching the server-side restart semantics.</summary>
        public bool IsClient => UniNetEnvironment.Client != null && _registeredClientGen == NetworkClient.Generation;

        /// <summary>True when the local player's connection owns this object (gate input and authority decisions on this — object-wide).</summary>
        public bool IsOwner
        {
            get
            {
                var client = UniNetEnvironment.Client;
                return client != null && client.GetOwner(NetId) == client.LocalConnId && client.LocalConnId != 0;
            }
        }

        // ── P3 replication policy (relevancy, priority, dormancy, update rate) ──

        /// <summary>Replication priority (UE NetPriority equivalent, default 1). When the bandwidth budget runs out, higher values are sent first.</summary>
        public float NetworkPriority { get; set; } = 1f;

        /// <summary>
        /// Per-object send rate in Hz (UE NetUpdateFrequency equivalent). Default 30 — a sane streaming cadence that
        /// merges several sim steps into one delta (ADR-0040: an unlimited default made every object replicate at
        /// full tick rate, flooding message counts). Set 0 to opt back in to every-tick sends.
        /// </summary>
        public float NetworkUpdateFrequencyHz { get; set; } = 30f;

        /// <summary>
        /// Wire reliability for this object's replication deltas — ReliableOrdered (default) or Unreliable
        /// (ordered, loss-tolerant Sequenced on the wire). Unreliable suits movement streams: a lost mid-motion delta
        /// is superseded by the next one, and a lost final state is recovered by the server's quiescence resend
        /// (~0.25 s after the object stops changing). Set it on the component that owns the stream (e.g. NetworkTransform).
        /// </summary>
        public Delivery NetworkReplicationDelivery { get; set; } = Delivery.ReliableOrdered;

        /// <summary>Relevancy cull distance (world-unit radius, UE NetCullDistance equivalent). 0 = disabled (default). Requires viewer positions supplied via the server's SetViewerPosition.</summary>
        public float NetworkCullDistance { get; set; }

        /// <summary>Dormancy — while true, the server stops delta-checking and sending this object (simplified UE NetDormancy). Call FlushNetworkDormancy to wake it.</summary>
        public bool NetworkDormant { get; set; }

        /// <summary>Wakes the object — changes accumulated while dormant are sent on subsequent ticks (UE FlushNetDormancy equivalent). The wake delta is forced onto the reliable batch.</summary>
        public void FlushNetworkDormancy()
        {
            NetworkDormant = false;
            UniNetEnvironment.Server?.MarkNextSendReliable(NetId);   // unreliable subs only — a lost wake delta would strand stale state until the quiescence resend
        }

        /// <summary>Per-connection custom relevancy (UE IsNetRelevantFor equivalent) — default: always relevant. ANDed with the distance cull.</summary>
        public virtual bool IsNetworkRelevant(long viewerConnId) => true;

        float IUniNetReplicationPolicy.NetworkPriority => NetworkPriority;
        float IUniNetReplicationPolicy.NetworkUpdateFrequencyHz => NetworkUpdateFrequencyHz;
        Delivery IUniNetReplicationPolicy.NetworkReplicationDelivery => NetworkReplicationDelivery;
        float IUniNetReplicationPolicy.NetworkCullDistance => NetworkCullDistance;
        bool IUniNetReplicationPolicy.IsNetworkDormant => NetworkDormant;
        bool IUniNetReplicationPolicy.IsNetworkRelevant(long viewerConnId) => IsNetworkRelevant(viewerConnId);

        // ── P4 lag compensation hooks (position history, rewind) ──

        /// <summary>Have the server record this object's position history (enables lag-compensation rewind — default false, server-side only).</summary>
        public bool NetworkRewindHistory { get; set; }

        private PositionHistory _rewindHistory;

        internal PositionHistory RewindHistory => _rewindHistory ??= new PositionHistory(128, 1.0 / 60.0);   // 60 Hz sampling — 128 samples ≈ 2.1 s window (frame-rate independent)

        /// <summary>Test observer — number of position samples recorded so far.</summary>
        internal int RewindSampleCount => _rewindHistory?.SampleCount ?? 0;

        /// <summary>Called from the driver's server tick — records a position sample in server-domain time (only when NetworkRewindHistory is true).</summary>
        internal void RecordRewindSample(double serverTime)
        {
            var p = transform.position;
            RewindHistory.Record(serverTime, p.x, p.y, p.z);
        }

        /// <summary>
        /// Server-only — queries the position at a past serverTime (UniNetTime domain) for lag-compensation rewind.
        /// Objects without recorded history return the current transform position (not rewind-tracked — caller's contract).
        /// </summary>
        public bool GetHistoryPosition(double serverTime, out float x, out float y, out float z)
        {
            if (IsServer && _rewindHistory != null && _rewindHistory.Sample(serverTime, out x, out y, out z))
                return true;
            var p = transform.position;
            x = p.x;
            y = p.y;
            z = p.z;
            return true;
        }

        /// <summary>Dynamic spawn — injects the server-assigned netId (preempts path-hash computation).</summary>
        internal void AssignNetId(ulong netId)
        {
            _netId = netId;
            _netIdComputed = true;
            _netIdIsDynamic = true;
        }

        /// <summary>Injects the sub-slot within the object at registration time.</summary>
        internal void AssignSubId(byte subId) => _subId = subId;

        /// <summary>Whether this object was dynamically spawned (server-assigned netId) — leftover sweeps and
        /// scene-registration skips key off this. Stale dynamic objects alias onto a new session's recycled
        /// netIds, so both must ignore them.</summary>
        internal bool IsDynamicSpawn => _netIdIsDynamic;

        /// <summary>Marks server registration complete (activates IsServer). LIF-001 — stamped with the CURRENT server generation, so the mark dies with the server instance that granted it and cannot leak into a restarted session.</summary>
        internal void MarkServerRegistered() => _registeredServerGen = NetworkServer.Generation;

        /// <summary>Marks client registration complete (activates IsClient). LIF-001 — stamped with the CURRENT client generation (restart parity with the server stamp).</summary>
        internal void MarkClientRegistered() => _registeredClientGen = NetworkClient.Generation;

        /// <summary>Writes the current transform in spawn wire format (the server attaches this to spawn messages).</summary>
        void IUniNetSpawnTransform.GetSpawnTransform(
            out float px, out float py, out float pz, out float qx, out float qy, out float qz, out float qw)
        {
            if (this == null)   // destroyed ghost — Unity's null overload; the driver's sweep propagates the destroy next frame.
            {                    // Default identity keeps catch-up from throwing on a dead instance (test teardown ordering).
                px = py = pz = 0f; qx = qy = qz = 0f; qw = 1f;
                return;
            }
            var p = transform.position;
            var r = transform.rotation;
            px = p.x; py = p.y; pz = p.z;
            qx = r.x; qy = r.y; qz = r.z; qw = r.w;
        }

        /// <summary>Registers all scene objects — at startup (called once by UniNetManager) and again on every scene load
        /// (called by the driver's scene-load hook, ADR-0025) so scenes loaded AFTER connecting register too.
        /// Idempotent per object: groups already registered under the current session are skipped (no duplicate slots,
        /// no snapshot re-init). Returns the number of newly registered objects.</summary>
        internal static int RegisterAllToServer()
        {
            var server = UniNetEnvironment.Server;
            if (server == null) return 0;

            int registered = 0;
            foreach (var comps in CollectSceneObjects())
            {
                if (comps[0]._registeredServerGen == NetworkServer.Generation) continue;   // already registered with THIS server generation — scene-load re-runs skip (LIF-001: a restarted server's new generation re-admits the object)
                if (comps.Length > byte.MaxValue)
                {
                    Debug.LogError($"[UniNet] 오브젝트당 NetworkBehaviour는 최대 255개다 (SubId byte 상한) — 등록 건너뜀: {comps[0].gameObject.name}");
                    continue;
                }
                server.RegisterSceneObject(comps[0].NetId, comps, comps[0].gameObject.scene.name);   // ADR-0057 — scene tag for UnloadScene's object sweep
                for (byte i = 0; i < comps.Length; i++)
                {
                    comps[i].AssignSubId(i);
                    comps[i]._registeredServerGen = NetworkServer.Generation;
                }
                registered++;
            }
            return registered;
        }

        /// <summary>Registers all objects on the client — same composition (slot order) as the server. Startup and
        /// scene-load re-runs (ADR-0025); idempotent per object. Returns the number of newly registered objects.</summary>
        internal static int RegisterAllToClient()
        {
            var client = UniNetEnvironment.Client;
            if (client == null) return 0;

            int registered = 0;
            foreach (var comps in CollectSceneObjects())
            {
                if (comps[0]._registeredClientGen == NetworkClient.Generation) continue;   // already registered with THIS client generation — snapshot init must not re-run over live state (LIF-001: a restarted client's new generation re-admits the object)
                if (comps.Length > byte.MaxValue)
                {
                    Debug.LogError($"[UniNet] 오브젝트당 NetworkBehaviour는 최대 255개다 (SubId byte 상한) — 등록 건너뜀: {comps[0].gameObject.name}");
                    continue;
                }
                client.Register(comps[0].NetId, comps);
                for (byte i = 0; i < comps.Length; i++)
                {
                    comps[i].AssignSubId(i);
                    comps[i]._registeredClientGen = NetworkClient.Generation;
                    UniNetTypeRegistry.Find(comps[i].GetType())?.InitClientSnapshot(comps[i]);
                }
                registered++;
            }
            return registered;
        }

        /// <summary>ARCH-003 — retires every object's client registration without detaching the published client: a
        /// connect that failed keeps its <see cref="NetworkClient"/> (the next attempt resumes with its session token and
        /// the generation swap purges its dynamic mirrors), but <see cref="IsClient"/> must not report a session that
        /// never connected. Stamp generation 0 so no live generation can match until the next register pass.</summary>
        internal static void RetireClientRegistrations()
        {
            foreach (var comps in CollectSceneObjects())
                for (int i = 0; i < comps.Length; i++)
                    comps[i]._registeredClientGen = 0;
        }

        /// <summary>Groups the scene's NetworkBehaviours by GameObject (GetComponents order = slot order).
        /// Objects carrying a dynamic netId are leftovers of a previous server session — registering them as
        /// scene objects would collide with the new session's dynamic id space and let stale tokens pass gates.</summary>
        private static List<NetworkBehaviour[]> CollectSceneObjects()
        {
            var result = new List<NetworkBehaviour[]>();
            var seen = new HashSet<GameObject>();
            foreach (var nb in FindObjectsByType<NetworkBehaviour>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (seen.Add(nb.gameObject))
                {
                    var comps = nb.gameObject.GetComponents<NetworkBehaviour>();
                    if (comps[0]._netIdIsDynamic) continue;   // 낡은 판의 동적 스폰 잔재 — 씬 물체가 아니다
                    result.Add(comps);
                }
            return result;
        }

        private string BuildHierarchyPath()
        {
            var parts = new List<string>();
            var current = transform;
            while (current != null)
            {
                parts.Add(current.name + ":" + current.GetSiblingIndex());
                current = current.parent;
            }
            parts.Reverse();
            return gameObject.scene.name + "/" + string.Join("/", parts);
        }
    }
}
