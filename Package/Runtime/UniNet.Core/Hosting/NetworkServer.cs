using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;
using MessageProtocol.Serialize;

namespace UniNet.Core.Hosting
{
    /// <summary>
    /// Server-side runtime — registers scene/dynamic objects (one netId per object plus a NetworkBehaviour sub
    /// table), keeps per-connection hubs, applies the minimal ownership policy, runs the replication tick,
    /// propagates spawns/destroys, and catches late joiners up.
    /// Calls can arrive on network threads, so state access is lock-protected. Broadcasts and catch-up run on
    /// the main thread.
    /// </summary>
                public sealed partial class NetworkServer
    {

        /// <summary>
        /// LIF-001 — generation of the most recently created NetworkServer instance (starts at 1). NetworkBehaviour
        /// compares its registration stamp against this to decide whether it is already registered with the CURRENT
        /// server. Deliberately public, not internal: UniNet.Core grants InternalsVisibleTo to the test assemblies
        /// only (AssemblyInfo.cs), and UniNet.Unity's NetworkBehaviour reads this across the assembly boundary — same
        /// precedent as NetworkClient.CountFaultedPayload.
        /// </summary>
        public static ulong Generation => (ulong)System.Threading.Interlocked.Read(ref _generationCounter);

        /// <summary>LIF-001 — stamps a fresh generation at instance creation (see <see cref="Generation"/>): a restart-created instance never shares a generation with its predecessor, making stale registration state self-invalidating.</summary>
        public NetworkServer()
        {
            System.Threading.Interlocked.Increment(ref _generationCounter);
            _wireGate = new WireGate(IsConnectionGone);
        }

        /// <summary>Global replication byte budget per tick — 0 = unlimited (default). Exceeding deltas are deferred to a queue and sent on the next tick.</summary>
        public int ReplicationBudgetPerTickBytes { get; set; }

        /// <summary>
        /// F05 — opt-in snapshot time stamping. When true every replication batch (wire 13, unreliable delta batches AND
        /// reliable baseline batches) carries one trailing 8-byte server time stamp (<see cref="UniNetTime.Now"/>), and a
        /// receiver's RepNotify callbacks for that batch see it through <see cref="UniNetSnapshotClock"/> — so
        /// <c>NetworkTransform</c> interpolates on the SERVER's send-time axis instead of its own arrival-time axis
        /// (no per-packet jitter, and <c>BroadcastTimeSync</c> keeps the two clocks aligned). Default false = the exact
        /// pre-F05 wire and behavior: no trailer is written, every receiver falls back to arrival time. Set from
        /// <see cref="UniNetEndpointOptions.StampSnapshotTime"/>.
        /// Cost: 8 bytes per batch (~0.3 kB/s at 30 Hz per connection) — NOT per entry. The trailer is append-only, so a
        /// pre-F05 peer reads the same prefix and ignores it, and this side accepts batches with or without it.
        /// </summary>
        public bool StampSnapshotTime { get; set; }

        /// <summary>Protocol version this server expects from clients (ADR-0028 handshake). Set from UniNetEndpointOptions.ProtocolVersion;
        /// defaults to UniNetInfo.Version — the WIRE FORMAT version, not the package version — so same-wire-generation ends always match. A client declaring a different version is rejected
        /// with a VersionMismatch kick. Empty string disables the check.</summary>
        public string ExpectedProtocolVersion { get; set; } = UniNetInfo.Version;

        /// <summary>
        /// CON-002 — game approval callback, injected from UniNetEndpointOptions.ConnectionApprover by UniNetManager.ServerAsync
        /// (same pattern as <see cref="ExpectedProtocolVersion"/>). When set, every connection additionally passes this gate after
        /// its wire-7 declaration: true approves (the held CON-001 attach work runs), false kicks with
        /// <see cref="UniNetDisconnectReason.ApprovalRejected"/>. Null (default) keeps the exact CON-001 behavior — no callback,
        /// no credential requirement. The callback runs on the main thread; its time budget is
        /// <see cref="VersionDeclareTimeoutMs"/> (a hung callback is swept like an undeclared connection — no indefinite holds).
        /// </summary>
        public UniNetConnectionApprover ConnectionApprover { get; set; }

        // R3-F08 — whether a UniNetEndpointOptions set was ever applied to this instance, and a one-shot latch for the
        // "game data is flowing without options" warning. Both are per-instance (no static state to leak across suites).
        
        

        /// <summary>
        /// R3-F08/R3-F09 (audit) — applies a whole <see cref="UniNetEndpointOptions"/> set to this runtime. This is the ONE
        /// option→runtime mapping and the dependency points this way only (server → options): the DTO no longer has to reach
        /// into a server to publish its own state, and every runtime field the option set carries is applied HERE — a new option
        /// needs a branch here and nowhere else. This method IS the public surface (the former options-side entry point is
        /// gone); <c>UniNetManager</c> calls it directly.
        /// <see cref="UniNetEndpointOptions.MaxConnections"/> is deliberately absent: the transport enforces it, and it receives
        /// it through <see cref="UniNetEndpointOptions.ToRpcEndpointOptions"/>. Applying a set also settles the
        /// "no options applied" signal — a host that does this is by definition configured.
        /// </summary>
        public void ApplyOptions(UniNetEndpointOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            ExpectedProtocolVersion = options.ProtocolVersion ?? UniNetInfo.Version;   // ADR-0028 — handshake expectation
            VersionDeclareTimeoutMs = options.VersionDeclareTimeoutMs;   // CON-001 — undeclared-connection kick timeout (0 = hold indefinitely)
            ConnectionApprover = options.ConnectionApprover;   // CON-002 — game approval gate (null = CON-001 behavior)
            ServerRpcRateLimitPerSecond = options.ServerRpcRateLimitPerSecond;   // ADR-0032 / S1 — option default and runtime default agree (256)
            MaxServerRpcPayloadBytes = options.MaxServerRpcPayloadBytes;   // S1 — pre-parse game ServerRpc payload bound
            StampSnapshotTime = options.StampSnapshotTime;   // F05 — opt-in per-batch server time stamp (default off = pre-F05 wire)
        }


        /// <summary>Server-side UniNet traffic counters (ADR-0029) — payload bytes/packets sent by this server. Per-connection view: <see cref="ServerConnection.RttMs"/>.</summary>
        public UniNetTrafficCounters TrafficStats { get; } = new();

        /// <summary>
        /// Per-connection ServerRpc rate limit in calls/second (ADR-0032) — default 256, 0 = unlimited (explicit escape
        /// hatch). Secure by default (audit R1-F22): the shipped default used to be unlimited, so a documented quick-start
        /// server accepted an unbounded ServerRpc flood. The value matches
        /// <see cref="UniNetEndpointOptions.ServerRpcRateLimitPerSecond" /> (R2-F01: both initializers read the ONE
        /// <see cref="UniNetEndpointOptions.DefaultServerRpcRateLimitPerSecond"/> constant, so they cannot drift) and is applied
        /// by <see cref="NetworkServer.ApplyOptions"/> from the resolved endpoint options, so an option-less start is rate
        /// limited too. Enforced in the generated dispatch before the handler runs; over-limit calls are dropped (empty
        /// response) and counted (<see cref="RateLimitedServerRpcDrops"/>). A generous normal-gameplay ceiling keeps floods
        /// (macros/cheats) out.
        /// </summary>
        public int ServerRpcRateLimitPerSecond { get; set; } = UniNetEndpointOptions.DefaultServerRpcRateLimitPerSecond;

        /// <summary>
        /// S1 (audit R1-F22) — upper bound in bytes of a game ServerRpc payload, checked by the generated server dispatch
        /// BEFORE parsing. Default 65536; 0 or negative = unlimited (explicit escape hatch). An oversized frame is dropped quietly and
        /// counted in <see cref="OversizedServerRpcDrops"/> / <see cref="GetOversizedServerRpcDrops"/>: the bound exists so
        /// one approved client cannot hand the receive path an arbitrarily large parse (the rate limit bounds the count, not
        /// the size, of the work). Set from UniNetEndpointOptions.MaxServerRpcPayloadBytes by
        /// <see cref="NetworkServer.ApplyOptions"/>; both initializers read the ONE
        /// <see cref="UniNetEndpointOptions.DefaultMaxServerRpcPayloadBytes"/> constant (R2-F01).
        /// </summary>
        public int MaxServerRpcPayloadBytes { get; set; } = UniNetEndpointOptions.DefaultMaxServerRpcPayloadBytes;

        /// <summary>
        /// Pre-auth system-wire rate limit in messages/second per connection (wires 7 version declaration, 8 RTT report,
        /// 10 resume request, 12 scene loaded, 15 intentional leave) — 0 = unlimited (explicit escape hatch). Default 32 is
        /// generous for the handshake/ping cadence and far below what a flood needs. Enforced in the generated system
        /// handlers on entry, AFTER the traffic counters and BEFORE any parsing (the CON-001 approval gate cannot cover the
        /// system wires — the handshake must survive it). Over-limit messages are dropped and counted in
        /// <see cref="SystemWireDrops"/> / <see cref="GetSystemWireDrops"/>.
        /// </summary>
        public int SystemWireRateLimitPerSecond { get; set; } = 32;

        /// <summary>
        /// Grace period for session preservation (ADR-0034) in seconds — how long a disconnected connection's
        /// objects and ownership survive before the reassignment policy adopts them. 0 disables (immediate).
        /// </summary>
        public double SessionGraceSeconds { get; set; }

        /// <summary>Fires on the main thread when every live connection has reported the pending scene loaded (ADR-0035). Parameter: the scene identifier.
        /// Subscriber faults follow the same isolation contract as the other lifecycle events (ClientConnected/ClientDisconnected):
        /// one throwing subscriber never silences the rest — but this event is raised from OnClientSceneLoaded's finally (and
        /// from the detach cleanup), so the fault is LOGGED via UniNetEnvironment.LogFault instead of rethrown (F13): a rethrow
        /// would replace the exception already unwinding from the scene-ready report.
        /// </summary>
        public event Action<string>? AllClientsSceneLoaded;

        /// <summary>
        /// Client connected event — fired on the main thread after Welcome, ownership assignment, and catch-up
        /// have completed. Spawn the player's avatar, update HUD, etc. here (connection lifecycle gateway).
        /// </summary>
        public event Action<long> ClientConnected;

        /// <summary>
        /// Client disconnected event — fired on the main thread BEFORE ownership is reassigned (objects owned by
        /// the leaving connection can still be identified by owner). Destroy the leaving player's objects here
        /// (otherwise they remain with the reassigned owner).
        /// </summary>
        public event Action<long> ClientDisconnected;

        // Rejection-log throttling lives in LogThrottle (see NetworkServer.Throttling.cs forwards) — state and window logic moved
        /// <summary>Enumerates all registered server-side objects (for the driver tick, copied inside the lock).</summary>
        public IReadOnlyList<(ulong NetId, ServerObjectEntry Entry)> SnapshotObjects()
        {
            lock (_gate)
            {
                var list = new (ulong, ServerObjectEntry)[_objects.Count];
                int i = 0;
                foreach (var kv in _objects) list[i++] = (kv.Key, kv.Value);
                return list;
            }
        }

        /// <summary>
        /// UNI-PERF-008 — the same snapshot into a caller-owned buffer (cleared first), so a per-frame caller can reuse one
        /// list instead of allocating a new array every tick. Read-only only for the call: do not retain it across ticks.
        /// </summary>
        public void SnapshotObjects(List<(ulong NetId, ServerObjectEntry Entry)> buffer)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            lock (_gate)
            {
                buffer.Clear();
                foreach (var kv in _objects) buffer.Add((kv.Key, kv.Value));
            }
        }

        /// <summary>
        /// ADR-0057 — the scene sequence a freshly-approved joiner must load (in order) with each entry's wire-11 mode.
        /// A pending Replace supersedes the old world (joiner loads only the new scene — the old set is dead state).
        /// A pending Additive appends after the active set. A pending Unload is EXCLUDED — the joiner never loads a
        /// scene the server is already destroying (it would register objects the registry no longer holds).
        /// Empty when no scene was ever loaded (fresh server) — attach proceeds without the gate.
        /// </summary>
        private List<(string Scene, SceneLoadMode Mode)> JoinerSceneSequence()
        {
            var list = new List<(string, SceneLoadMode)>();
            if (_pendingScene != null && _pendingSceneMode == SceneLoadMode.Replace)
            {
                list.Add((_pendingScene, SceneLoadMode.Replace));
                return list;
            }
            if (_currentScene != null)
                list.Add((_currentScene, SceneLoadMode.Replace));
            foreach (var additive in _additiveScenes)
                if (additive != _pendingScene)   // an in-flight Unload excludes its victim; an in-flight Additive is appended below
                    list.Add((additive, SceneLoadMode.Additive));
            if (_pendingScene != null && _pendingSceneMode == SceneLoadMode.Additive)
                list.Add((_pendingScene, SceneLoadMode.Additive));
            return list;
        }

        public long UnapprovedServerRpcDrops => _wireGate.UnapprovedServerRpcDrops;

        /// <summary>Total system-wire messages dropped as malformed/oversized (pre-auth hardening; all connections, since server start) — the only observable for those quiet drops.</summary>
        public long MalformedSystemWireDrops => _wireGate.MalformedSystemWireDrops;

        /// <summary>Total system-wire messages dropped at the pre-auth approval gate (all connections, since server start) — the only observable for those quiet drops.</summary>
        public long UnapprovedSystemWireDrops => _wireGate.UnapprovedSystemWireDrops;

        /// <summary>Total wire-15 intentional-leave notices applied to live connections (REC-002; all connections, since server start).</summary>
        public long IntentionalLeaves => System.Threading.Interlocked.Read(ref _intentionalLeaves);

        /// <summary>
        /// How long a connection may stay attached without an accepted declaration AND — with a
        /// <see cref="ConnectionApprover"/> — without the callback's approval (CON-001/CON-002: the total budget for the
        /// whole declaration+approval flow), in milliseconds. Default 10000; 0 disables the sweep (held connections stay —
        /// still no game data). Applies while version checking is active (non-empty ExpectedProtocolVersion) or an approver
        /// is set. Set from UniNetEndpointOptions.VersionDeclareTimeoutMs by <see cref="NetworkServer.ApplyOptions"/>
        /// (both initializers read the ONE <see cref="UniNetEndpointOptions.DefaultVersionDeclareTimeoutMs"/> constant, R2-F01).
        /// </summary>
        public int VersionDeclareTimeoutMs { get; set; } = UniNetEndpointOptions.DefaultVersionDeclareTimeoutMs;

        /// <summary>Total ServerRpc calls dropped by the rate limit (ADR-0032; all connections, since server start).</summary>
        public long RateLimitedServerRpcDrops => _wireGate.RateLimitedDrops;

        /// <summary>Total game ServerRpc calls dropped for exceeding <see cref="MaxServerRpcPayloadBytes"/> (all connections, since server start).</summary>
        public long OversizedServerRpcDrops => _wireGate.OversizedServerRpcDrops;

        /// <summary>Total game ServerRpc calls dropped as malformed/unparsable (all connections, since server start) — exact for every drop; the throttled log decision is the return value of <see cref="ReportMalformedServerRpc"/>.</summary>
        public long MalformedServerRpcDrops => _wireGate.MalformedServerRpcDrops;

        /// <summary>Total system-wire messages dropped by the pre-auth rate limit (wires 7/8/10/12/15; all connections, since server start).</summary>
        public long SystemWireDrops => _wireGate.SystemWireDrops;

        /// <summary>The pending scene identifier (null when no transition is in progress — ADR-0035/0057).</summary>
        public string? PendingScene => _pendingScene;

        /// <summary>The kind of the in-flight transition (meaningful only while <see cref="PendingScene"/> is non-null — ADR-0057).</summary>
        internal SceneLoadMode PendingSceneMode => _pendingSceneMode;

        /// <summary>Completed additive scenes in load order (ADR-0057) — read-only view.</summary>
        public IReadOnlyList<string> AdditiveScenes => _additiveScenes;

        /// <summary>Number of replication deltas deferred by the budget policy this tick (ADR-0029 queue-depth observability; main thread).</summary>
        public int DeferredSendCount => _queue.Count;

        /// <summary>
        /// SEC-005 — cumulative baseline objects skipped because user code (IUniNetReplicationPolicy / IUniNetSpawnTransform)
        /// faulted while a recipient was being caught up or restored. The fault is fault-logged and the join continues for
        /// every other object; the skipped one keeps no visibility record, so its baseline is retried on the next pass.
        /// Observation counter (main thread).
        /// </summary>
        public long BaselineSkippedCount => _baselineSkipped;

        /// <summary>
        /// UNI-PERF-011 — cumulative objects skipped for one replication tick because a user visibility/dormancy hook
        /// (IUniNetReplicationPolicy.IsNetworkRelevant / IsNetworkDormant, or the spawn transform during the visibility
        /// pass) faulted. The fault is throttled-logged per object and the skipped object is retried on the next tick;
        /// every other object is still replicated in the same tick. Observation counter (main thread).
        /// </summary>
        public long VisibilitySkippedCount => _visibilitySkipped;

        /// <summary>
        /// UNI-PERF-012 — cumulative replication delta candidates skipped because a user callback threw on the DELIVERY pass
        /// (IUniNetReplicationPolicy.IsNetworkDormant, NetworkReplicationDelivery, or IsNetworkRelevant / NetworkCullDistance and the
        /// spawn transform through IsRelevant). Only that candidate is skipped: the remaining candidates and the tail flush still
        /// complete. Channel send faults are NOT counted — transporting failures still abort the tick. A skipped candidate is dropped
        /// (a retained queue entry keeps its state), and deltas carry absolute per-field state, so the object re-converges on its next
        /// change. Observation counter (main thread).
        /// </summary>
        public long DeliverySkippedCount => _deliverySkipped;

        /// <summary>
        /// FR-06 — cumulative deferrals coalesced into an already-queued entry for the same (NetId, SubId). The retained
        /// entry is rewritten to the LATEST full state (semantic-preserving replacement: any receiver converges from any
        /// prior state, collections included — a tag-1 full, never an op-delta replay). Observation counter (main thread).
        /// </summary>
        public long DeferredCoalescedCount => _deferredCoalesced;

        /// <summary>
        /// FR-06 — cumulative entries force-sent past the replication budget: entries pushed through when the deferred
        /// queue was at <see cref="MaxDeferredDeltas"/>, plus F11 merge-fallback evictions (a same-key merge that a
        /// faulted serializer view voided — the older entry is drained reliably so the queue stays bounded by the cap).
        /// An overload beyond the budget is EXPLICIT (counter + transmitted state), never a silent drop. Observation
        /// counter (main thread).
        /// </summary>
        public long DeferredForcedSendCount => _deferredForcedSends;

        /// <summary>R4/P3 — this object pass's shared relevance words (null when every bit fits the inline mask).</summary>
        private ulong[] ObjectOverflowWords => _objectOverflowWords == 0 ? null : _overflowArena;

        /// <summary>
        /// R4/P2 — appends one candidate's payload to one connection's batch (splitting on the fixed size cap) and returns the
        /// bytes queued. Shared by the tick send loop and the FR-06 merge-fallback drain so both keep one send shape.
        /// </summary>
        private int DeliverCandidate(DeferredDelta item, ServerObjectEntry entry, ServerConnection conn, int connectionIndex, bool unreliable)
        {
            var payload = conn.ConnId == entry.OwnerConnId ? item.Owner : item.Others;
            if (IsEmpty(payload)) return 0;
            var batch = unreliable ? _batchSeq[connectionIndex] : _batchRel[connectionIndex];
            var candidate = new ReplicateEntry(item.NetId, item.SubId, item.MethodId, payload);
            if (batch.Count > 0 && batch.Bytes + candidate.WireBytes > MaxReplicateBatchBytes)
                FlushBatch(batch, conn.Channel, unreliable);   // ponytail: fixed ~MTU cap (Sequenced cannot fragment); per-connection splitting if deltas ever grow
            batch.Add(candidate);
            return payload.Length;
        }

        /// <summary>
        /// R4/P1 — drops the previous tick's per-connection visibility cache. Cells are re-resolved lazily, so a connection no
        /// object reaches this tick still never creates its visibility sets (the previous lazy lifecycle is preserved).
        /// </summary>
        private void ResetVisibilityCells(int connectionCount)
        {
            if (_visibilityCells.Length < connectionCount) _visibilityCells = new VisibilityCell[connectionCount];
            Array.Clear(_visibilityCells, 0, connectionCount);
        }

        /// <summary>FR-06 — current deferred-queue cap (see <see cref="DefaultMaxDeferredDeltas"/>; main thread).</summary>
        internal int MaxDeferredDeltas { get; set; } = DefaultMaxDeferredDeltas;

        /// <summary>Sends a relevancy transition — the same entry baseline as catch-up (ownership notice first, then spawn/full state), outside the budget.</summary>
        private bool SendVisibilityState(ServerConnection conn, ulong netId, ServerObjectEntry entry)
        {
            // SEC-006 — per-call batch: a user serializer inside SendBaseline may call SetOwner, whose nested ownership
            // baseline must never flush this recipient's draft to another one.
            var batch = new BatchBuffer();
            if (!SendBaseline(conn, batch, netId, entry, invalidateDeferred: true)) return false;
            FlushBaseline(conn, batch);
            return true;
        }

        /// <summary>
        /// The one subscriber-isolation loop every lifecycle event raise goes through (the first exception never silences
        /// the rest). Returns the LAST subscriber exception — null when nobody threw — so each raise chooses its own end
        /// contract: <see cref="RaiseLifecycle"/> rethrows it, <see cref="RaiseAllClientsSceneLoaded"/> fault-logs it.
        /// </summary>
        private static Exception? IsolateSubscriberFaults<T>(Action<T>? handlers, T arg)
        {
            if (handlers == null) return null;
            Exception? last = null;
            foreach (Action<T> handler in handlers.GetInvocationList())
            {
                try { handler(arg); }
                catch (Exception e) { last = e; }
            }
            return last;
        }

        /// <summary>Builds the sub table — slot order = component order, including attaching replication handlers and initializing snapshots.</summary>
        private static void AttachSubs(ServerObjectEntry entry, IReadOnlyList<object> components)
        {
            if (components.Count > byte.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(components), "오브젝트당 NetworkBehaviour는 최대 255개다 (SubId byte 상한)");
            entry.Subs = new SubObjectEntry[components.Count];
            for (int i = 0; i < components.Count; i++)
            {
                var sub = new SubObjectEntry(components[i])
                {
                    TypeKey = UniNetSpawnRegistry.TypeKeyOf(components[i].GetType()),
                };
                sub.Replication = UniNetTypeRegistry.Find(components[i].GetType());
                sub.Replication?.InitSnapshot(sub);
                entry.Subs[i] = sub;
            }
        }

        /// <summary>
        /// WriteFull with per-sub-object fault isolation — a throwing user serializer (custom Write, see ADR-0020)
        /// skips that sub-object's state instead of aborting the spawn/catch-up/visibility pass. Returns null on fault
        /// (the wire treats it as a zero-length state).
        /// </summary>
        /// <summary>
        /// Delivery-pass tolerance for a user serializer: a throwing <see cref="UniNetReplicationHandler.WriteFull"/> must not abort the
        /// tick, so the fault is logged and the payload becomes null. Null is also what a legitimately empty receive group yields
        /// (a type whose fields are all OwnerOnly writes no Others payload), so a caller that must tell the two apart uses the
        /// overload below.
        /// </summary>
        private static byte[] TryWriteFull(UniNetReplicationHandler handler, object instance, bool isOwner)
            => TryWriteFull(handler, instance, isOwner, out _);

        private static byte[] TryWriteFull(UniNetReplicationHandler handler, object instance, bool isOwner, out bool faulted)
        {
            faulted = false;
            long started = NetworkProfiling.BeginSerialization();
            try
            {
                return handler.WriteFull(instance, isOwner);
            }
            catch (Exception ex)
            {
                faulted = true;
                UniNetEnvironment.LogFault(ex);
                return null;
            }
            finally
            {
                NetworkProfiling.EndSerialization(started);
            }
        }
    }
}
