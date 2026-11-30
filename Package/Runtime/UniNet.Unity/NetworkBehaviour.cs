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
        private PoseHistory _poseHistory;

        internal PositionHistory RewindHistory => _rewindHistory ??= new PositionHistory(128, 1.0 / 60.0);   // 60 Hz sampling — 128 samples ≈ 2.1 s window (frame-rate independent)

        /// <summary>Test observer — number of position samples recorded so far.</summary>
        internal int RewindSampleCount => _rewindHistory?.SampleCount ?? 0;

        /// <summary>Test observer — number of full-pose samples recorded so far (F03).</summary>
        internal int PoseSampleCount => _poseHistory?.SampleCount ?? 0;

        /// <summary>True once a pose buffer was allocated for this object (F03).</summary>
        internal bool HasPoseHistory => _poseHistory != null;

        /// <summary>Called from the driver's server tick — records a position sample in server-domain time (only when NetworkRewindHistory is true).</summary>
        internal void RecordRewindSample(double serverTime)
        {
            var p = transform.position;
            RewindHistory.Record(serverTime, p.x, p.y, p.z);
        }

        /// <summary>
        /// F03 — records a full pose (position + rotation) when <see cref="UniNetHitboxHistory.Options"/> is enabled.
        /// The buffer is allocated lazily on the first record; <paramref name="slots"/> is the remaining object budget
        /// (the driver pre-counts tracked objects and passes <c>MaxObjects − alreadyAllocated</c>). An object that already
        /// has a buffer keeps recording even when the budget is exhausted, so lowering the option mid-session never
        /// tears down a live buffer.
        /// </summary>
        internal void RecordHitboxSample(double serverTime, ref int slots)
        {
            if (_poseHistory == null)
            {
                if (slots <= 0) return;
                var o = UniNetHitboxHistory.Options;
                _poseHistory = new PoseHistory(System.Math.Min(512, System.Math.Max(2, o.Depth)), System.Math.Max(0.0, o.SampleIntervalSeconds));
                slots--;
            }
            var p = transform.position;
            var r = transform.rotation;
            _poseHistory.Record(serverTime, p.x, p.y, p.z, r.x, r.y, r.z, r.w);
        }

        /// <summary>
        /// Server-only — queries the position at a past serverTime (UniNetTime domain) for lag-compensation rewind.
        /// Objects without recorded history return the current transform position (not rewind-tracked — caller's contract).
        /// With F03 pose history enabled, the pose buffer answers only while the query is inside its own window; outside
        /// it the query falls through to the position history, which holds 128 samples (≈2.1 s) versus the pose buffer's
        /// <see cref="HitboxHistoryOptions.Depth"/> (≈1.07 s by default). The pose buffer clamps older-than-window queries
        /// to its oldest sample, so taking it unconditionally would answer a 2 s-old query with a ~1 s-old pose.
        /// </summary>
        public bool GetHistoryPosition(double serverTime, out float x, out float y, out float z)
        {
            if (IsServer && UniNetHitboxHistory.Options.Enabled && _poseHistory != null
                && _poseHistory.TryGetOldestTime(out double poseOldest) && serverTime >= poseOldest
                && _poseHistory.Sample(serverTime, out x, out y, out z, out _, out _, out _, out _))
                return true;
            if (IsServer && _rewindHistory != null && _rewindHistory.Sample(serverTime, out x, out y, out z))
                return true;
            var p = transform.position;
            x = p.x;
            y = p.y;
            z = p.z;
            return true;
        }

        /// <summary>
        /// F03 — server-only historical pose for hitbox rewind. <paramref name="serverTime"/> is the request instant the
        /// game computes and <b>it is an instant in the server domain</b> (<see cref="UniNetTime.Now"/> domain): with a
        /// client-side <c>UniNetTime.Now</c> clock — which already lags the server by the server→client one-way delay —
        /// the instant is <c>Now + RTT/2 − interpolation delay</c>. ADD the half round trip; subtracting it double-counts
        /// the bias, and the age the server sees becomes <c>1.5·RTT + interpolation delay</c> instead of
        /// <c>RTT/2 + interpolation delay</c>. The caller clamps the client-supplied value (it is untrusted input).
        /// Returns false and fills the CURRENT transform pose when: the option is off, no pose buffer exists, the query is
        /// older than <see cref="HitboxHistoryOptions.MaxRewindSeconds"/> (age cap), or the query predates the buffer
        /// window. The caller therefore always has a usable pose and can distinguish a real rewind by the return value.
        /// Future timestamps hold the latest sample (same end-value contract as <see cref="GetHistoryPosition"/>).
        /// A false is contractual — audit a suspected mis-rewind against <see cref="UniNetEnvironment.HitboxRewindFallbacks"/>
        /// (every fallback) and <see cref="UniNetEnvironment.HitboxRewindAgeRejections"/> (the age-cap subset, i.e. the
        /// request formula or budget does not match the measured latency); the age-cap path also logs once per window.
        /// </summary>
        public bool TryGetHistoricalPose(double serverTime, out Vector3 position, out Quaternion rotation)
        {
            position = transform.position;
            rotation = transform.rotation;
            if (!IsServer || !UniNetHitboxHistory.Options.Enabled || _poseHistory == null)
            {
                UniNetEnvironment.ReportHitboxRewindFallback();
                return false;
            }

            double maxRewind = UniNetHitboxHistory.Options.MaxRewindSeconds;
            if (maxRewind > 0.0 && serverTime < UniNetTime.Now - maxRewind)
            {
                if (UniNetEnvironment.ReportHitboxRewindAgeRejection())
                    UniNetEnvironment.LogFault(new System.InvalidOperationException(
                        "[UniNet] 히트박스 되감기 나이 상한 초과 — 요청 시점이 MaxRewindSeconds보다 오래됐습니다. " +
                        $"age={(UniNetTime.Now - serverTime):F3}s, MaxRewindSeconds={maxRewind:F3}s, " +
                        "공식은 '클라이언트 사격 시각 + RTT/2 − 보간 지연'(UniNetTime.Now 기준)이며 상한은 RTT/2 + 보간 지연을 덮어야 합니다 — " +
                        $"누적 {(UniNetEnvironment.HitboxRewindAgeRejections)}회. (F03)"));
                return false;
            }

            if (!_poseHistory.TryGetOldestTime(out double oldest) || serverTime < oldest)
            {
                UniNetEnvironment.ReportHitboxRewindFallback();
                return false;
            }

            if (!_poseHistory.Sample(serverTime, out float x, out float y, out float z,
                                     out float rx, out float ry, out float rz, out float rw))
            {
                UniNetEnvironment.ReportHitboxRewindFallback();
                return false;
            }

            position = new Vector3(x, y, z);
            rotation = new Quaternion(rx, ry, rz, rw);
            return true;
        }

        // ---- UNI-F07 — network lifecycle callbacks and pooled reuse ----

        private bool _networkSpawned;   // local spawn edge guard — one OnNetworkSpawn per life, OnNetworkDespawn only after it

        // Per-instance policy values observed at the FIRST spawn (Awake/configure/inspector already applied). A pooled reuse
        // restores these, so an object that changed its cull distance or priority during a previous life does not inherit it.
        private bool _policyBaselineCaptured;
        private float _basePriority = 1f;
        private float _baseFrequencyHz = 30f;
        private Delivery _baseDelivery = Delivery.ReliableOrdered;
        private float _baseCullDistance;
        private bool _baseDormant;
        private bool _baseRewindHistory;

        /// <summary>
        /// Called once when this component's object becomes a live networked object on this end — server: right after
        /// registration and BEFORE the spawn message goes out (state set here is in the spawn payload); client: after the
        /// spawn baseline was applied. The dynamic spawn/despawn path only (prefab instances); scene objects register
        /// without it. Fires identically whether or not <see cref="NetworkObjectPool"/> is enabled.
        /// </summary>
        protected virtual void OnNetworkSpawn() { }

        /// <summary>
        /// Called once when this object's network life ends on this end — still registered (NetId and ownership are valid),
        /// before the registration is torn down and the instance is destroyed or returned to the pool. Fires identically
        /// whether or not <see cref="NetworkObjectPool"/> is enabled, so reset game state here and not in OnDestroy.
        /// </summary>
        protected virtual void OnNetworkDespawn() { }

        /// <summary>
        /// Called during a pooled reuse, after every replicated field was reset to its default and before the new spawn
        /// state is applied/registered. Framework components re-seed the values a fresh <c>Instantiate</c> would have
        /// produced (NetworkTransform's pose seed, NetworkParent's local rotation); game components should reset anything
        /// that is NOT a [Replicated] field here or in <see cref="OnNetworkSpawn"/>.
        /// </summary>
        protected virtual void OnNetworkPoolReset() { }

        internal void NotifyNetworkSpawn()
        {
            if (_networkSpawned) return;
            _networkSpawned = true;
            OnNetworkSpawn();
        }

        internal void NotifyNetworkDespawn()
        {
            if (!_networkSpawned) return;
            _networkSpawned = false;
            OnNetworkDespawn();
        }

        /// <summary>
        /// Resets this component to "freshly instantiated" before a pooled instance is reused (UNI-F07 reset contract):
        /// identity/registration marks, per-instance replication policy, rewind history, and every [Replicated] field
        /// (default; collections empty) — so no value, ownership-conditional field or interned cache survives from the
        /// previous life. The new life's spawn baseline, ownership notices and registration fill them in again.
        /// </summary>
        internal void ResetForPoolReuse()
        {
            _netId = 0;
            _netIdComputed = false;
            _netIdIsDynamic = false;
            _subId = 0;
            _registeredServerGen = 0;
            _registeredClientGen = 0;
            _rewindHistory = null;
            _poseHistory = null;
            _networkSpawned = false;

            if (_policyBaselineCaptured)
            {
                NetworkPriority = _basePriority;
                NetworkUpdateFrequencyHz = _baseFrequencyHz;
                NetworkReplicationDelivery = _baseDelivery;
                NetworkCullDistance = _baseCullDistance;
                NetworkDormant = _baseDormant;
                NetworkRewindHistory = _baseRewindHistory;
            }

            UniNetTypeRegistry.Find(GetType())?.ResetState(this);
            OnNetworkPoolReset();
        }

        /// <summary>Dynamic spawn — injects the server-assigned netId (preempts path-hash computation).</summary>
        internal void AssignNetId(ulong netId)
        {
            if (!_policyBaselineCaptured)   // first spawn = after Awake/configure — the instance's own policy defaults
            {
                _policyBaselineCaptured = true;
                _basePriority = NetworkPriority;
                _baseFrequencyHz = NetworkUpdateFrequencyHz;
                _baseDelivery = NetworkReplicationDelivery;
                _baseCullDistance = NetworkCullDistance;
                _baseDormant = NetworkDormant;
                _baseRewindHistory = NetworkRewindHistory;
            }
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
