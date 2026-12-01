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

        /// <summary>Server-side state of one network object — per GameObject. The unit of ownership, destruction, and visibility.</summary>
        public sealed class ServerObjectEntry
        {
            /// <summary>Representative instance (the first NetworkBehaviour — used for ghost sweeps and transform lookup).</summary>
            public object Instance { get; }

            /// <summary>Owning client connection ID (0 = unassigned).</summary>
            public long OwnerConnId;

            /// <summary>Whether the object was dynamically spawned (resent as a spawn message during late-join catch-up).</summary>
            public bool IsDynamic;

            /// <summary>Spawnable prefab identity (stamped NetworkSpawnable GUID hash — ADR-0024) — carried on spawn messages so clients instantiate the same prefab.</summary>
            public ulong PrefabId;

            /// <summary>ADR-0057 — owning scene name ("" = dynamic/unknown). UnloadScene destroys exactly the registered
            /// scene objects of that scene; joiner replay never needs it (the pending-set sequence carries ordering).</summary>
            public string SceneName = "";

            /// <summary>Sub-object table in slot (SubId) order — holds each NetworkBehaviour's replication state.</summary>
            public SubObjectEntry[] Subs = Array.Empty<SubObjectEntry>();

            public ServerObjectEntry(object instance) => Instance = instance;
        }

        /// <summary>Server-side replication state of one sub-object (a NetworkBehaviour).</summary>
        public sealed class SubObjectEntry
        {
            /// <summary>The instance in this slot (a NetworkBehaviour).</summary>
            public object Instance { get; }

            /// <summary>This type's replication handler (only when it has Replicated fields).</summary>
            public UniNetReplicationHandler Replication;

            /// <summary>Type identifier for client-side creation (UniNetSpawnRegistry).</summary>
            public ulong TypeKey;

            /// <summary>Server-side last-sent snapshot (baseline for dirty comparison).</summary>
            public object[] Snapshot = Array.Empty<object>();

            /// <summary>Earliest time the next send is allowed (NetUpdateFrequency scheduling — on TickReplication's time axis).</summary>
            public double NextReplicateTime;

            /// <summary>Server time of the last tick this sub sent a delta (-1 = never). Quiescence resend measures quiet time from this.</summary>
            public double LastChangeTime = -1;

            /// <summary>Whether the one-shot quiescence resend already went out for the current quiet stretch (unreliable subs only).</summary>
            public bool QuiescenceResent;

            /// <summary>Forces the next delta onto the reliable batch (dormancy flush — a lost unreliable flush would strand stale state).</summary>
            public bool NextSendReliable;

            /// <summary>
            /// Server time of the last full-state baseline send on the tick clock (-1 = not armed yet; armed on the first tick
            /// evaluation — the spawn/catch-up/visibility baseline already carried full state). Unreliable subs re-baseline on a
            /// fixed interval so a LOST delta converges even while other fields keep changing (FR-02).
            /// </summary>
            public double LastBaselineTime = -1;

            public SubObjectEntry(object instance) => Instance = instance;
        }

        /// <summary>Per-connection server state — holds the hub together with its system send channel (implemented by the generated hub).</summary>
        public sealed class ServerConnection
        {
            /// <summary>Connection ID assigned by the server.</summary>
            public long ConnId { get; }

            /// <summary>Whether the connection has ended.</summary>
            public bool Disconnected { get; internal set; }

            /// <summary>
            /// REC-002 — the client announced a voluntary leave (wire 15) before its transport close: the detach path
            /// then discards the grace save for this departure (the leaving client burns its resume token — nobody
            /// can ever resume) and orphans are adopted immediately. Written on the dispatch thread, read by the
            /// detach lambda on the main queue — volatile like <see cref="RttMs"/>. Losing the race (detach first)
            /// downgrades to the legacy grace behavior — the notice is best effort by contract, no new failure mode.
            /// </summary>
            internal volatile bool IntentionalLeave;

            /// <summary>
            /// This connection's round-trip time in ms, as reported by the client's own probe (ADR-0029 ping wire 8 —
            /// the client measures client↔server RTT and piggybacks the EMA on each ping). -1 until the first report.
            /// Written on the DRPC dispatch thread, read on the main thread — volatile int-µs backing (same pattern as
            /// NetworkClient.RoundTripTimeMs: doubles can tear on 32-bit runtimes and an unfenced write may read stale).
            /// </summary>
            public double RttMs
            {
                get => System.Threading.Volatile.Read(ref _rttUs) / 1000.0;
                internal set => System.Threading.Volatile.Write(ref _rttUs, (int)(value * 1000.0));
            }
            private int _rttUs = -1000;   // microseconds backing store — the -1 ms sentinel encodes as -1000

            /// <summary>Whether the Welcome has been sent (guards LoadScene broadcast from racing attach).</summary>
            public bool WelcomeSent { get; internal set; }

            /// <summary>
            /// Whether this connection's protocol version was accepted (CON-001) — true immediately when version
            /// checking is inactive (empty ExpectedProtocolVersion), otherwise set when the client's wire-7 declaration
            /// matches. Until true the server holds ownership reassignment, catch-up, the ClientConnected event, and
            /// all game-data sends; system wires (7/8/10/12/15) stay live so the handshake itself can complete.
            /// Volatile-backed: written on the dispatch thread, read by the tick and dispatch filters.
            /// </summary>
            public bool VersionApproved
            {
                get => System.Threading.Volatile.Read(ref _versionApproved) != 0;
                internal set => System.Threading.Volatile.Write(ref _versionApproved, value ? 1 : 0);
            }
            private int _versionApproved;

            /// <summary>
            /// FR-01 — read-only send-eligibility gate for server-originated game RPCs (broadcast ClientRpc, To/ToOwner,
            /// Multicast): exactly <c>!Disconnected &amp;&amp; VersionApproved &amp;&amp; !AwaitingSceneReady</c> — the same triple the
            /// replication and catch-up paths already use (CON-001 undeclared connections receive no game data; SCN-002
            /// scene-held connections wait for the ready report). Deliberately NOT IsClientSceneReady: that set only tracks
            /// in-flight scene transitions, so an approved connection that never changed scenes is still eligible here.
            /// Generated send paths live in another assembly and cannot read the internal AwaitingSceneReady flag, so this
            /// property is the shared public boundary for them.
            /// </summary>
            public bool CanReceiveGameData => !Disconnected && VersionApproved && !AwaitingSceneReady;

            /// <summary>
            /// CON-002 — the approval callback has been dispatched for this connection (its declaration was accepted and the
            /// game gate is queued or pending). Guards against duplicate callback dispatch: a re-declaration while the
            /// callback awaits (or after it approved) is an idempotent no-op — the game's verdict must not be requested
            /// twice per connection. Volatile-backed: written on the dispatch thread (wire-7 handler), read on the main
            /// thread (re-declaration idempotency, same pattern as <see cref="VersionApproved"/>).
            /// </summary>
            public bool ApprovalRequested
            {
                get => System.Threading.Volatile.Read(ref _approvalRequested) != 0;
                internal set => System.Threading.Volatile.Write(ref _approvalRequested, value ? 1 : 0);
            }
            private int _approvalRequested;

            /// <summary>Clock reading stamped on the main queue when the Welcome is sent (UniNetTime.LocalClock domain — same as the grace sweep) — NaN until then; drives the undeclared-connection timeout (CON-001). Stamped off the attach thread on purpose: Unity's clock throws off the main thread.</summary>
            public double AttachedAtClock { get; internal set; } = double.NaN;

            /// <summary>The post-approval attach work already ran — makes approval idempotent under any main-queue ordering (CON-001).</summary>
            internal bool PostApprovalRun;

            /// <summary>SCN-002 — wire 11 was sent to this connection and the listed scenes' ready reports have not all
            /// arrived: game data (catch-up, replication, spawns, ownership notices) is held. Reports land after client
            /// registration (UniNetManager registers scene objects BEFORE reporting), so full-state baselines are never dropped.
            /// ADR-0057 — a list, not a flag: joiners replay the whole active set (Replace + additive scenes) and additive
            /// transitions add one more scene mid-session.</summary>
            /// <summary>One awaited scene — the name plus the connection's scene-load generation stamped at ITS wire-11 send
            /// (review r1-1: per-entry generation, not a per-connection scalar — a report answers the send it was dispatched
            /// after, so later sibling sends in a joiner sequence must not invalidate earlier scenes' reports).</summary>
            internal readonly struct PendingScene
            {
                public readonly string Scene;
                public readonly long Gen;
                public PendingScene(string scene, long gen) { Scene = scene; Gen = gen; }
            }

            internal readonly List<PendingScene> PendingScenes = new();

            /// <summary>Stamps the next scene-load generation and records the awaited scene against it — call AT the wire-11 send.</summary>
            internal void AddPendingScene(string scene)
            {
                long gen = System.Threading.Interlocked.Increment(ref SceneLoadGeneration);
                PendingScenes.Add(new PendingScene(scene, gen));
            }

            /// <summary>Index of the connection's awaited entry for a scene (-1 = not awaited).</summary>
            internal int IndexOfPendingScene(string scene)
            {
                for (int i = 0; i < PendingScenes.Count; i++)
                    if (PendingScenes[i].Scene == scene) return i;
                return -1;
            }

            /// <summary>Computed — the legacy SCN-002 gate. Every receive/send gate reads this; it stays false until the connection's PendingScenes drain.</summary>
            internal bool AwaitingSceneReady => PendingScenes.Count > 0;

            // Main-thread only, including detach cleanup: absent objects have no catch-up baseline to retire client survivors.
            internal HashSet<ulong> PendingSceneDestroys;

            /// <summary>SCN-003 — wire 11 was sent to this connection for the CURRENT transition (reset at LoadScene start):
            /// only reports arriving after this connection's wire 11 count — stale reports that predate the send are rejected.</summary>
            internal bool SceneLoadSent;

            // Invalidated at transition start and each wire-11 send. Dispatch reads atomically BEFORE queueing.
            internal long SceneLoadGeneration;

            /// <summary>SCN-002 — the attach tail (reassignment, catch-up, ClientConnected) is held behind the scene-ready report
            /// (set when RunPostApproval sends wire 11). CON-001 legacy behavior when no scene was ever loaded.</summary>
            internal bool CatchupHeld;

            /// <summary>Session token issued in the Welcome (ADR-0034/0041) — opaque Base64 string identifying the connection for
            /// grace-session reattach. Empty = not issued (inactive; grace saving treats it as no session).</summary>
            public string SessionToken { get; internal set; } = string.Empty;

            /// <summary>
            /// The connection's send channel — the generated server hub, wrapped by the active send-path decorators (F01
            /// receiver filter, F09 profiler). Everything that sends to this connection goes through here.
            /// </summary>
            public IUniNetSystemChannel Channel
            {
                get
                {
                    NetworkServer server = Server;
                    // Mask of active decors — a changed mask (filter/profiler toggled) rebuilds the chain instead of
                    // serving a stale wrapper. Assembled once per state, so the per-send property access stays allocation free.
                    int mask = (server.ReceiverFilter != null ? 1 : 0) | (NetworkProfiling.Enabled ? 2 : 0);
                    if (mask == 0) return RawChannel;
                    if (mask != _decoratorMask)
                    {
                        _decoratorMask = mask;
                        _decorated = server.DecorateChannel(RawChannel, ConnId);
                    }
                    return _decorated;
                }
            }

            /// <summary>
            /// The undecorated channel — identity and transport casts only (detach matching, HubBase disconnect). Sends must
            /// go through <see cref="Channel"/> so the decorators are never bypassed.
            /// </summary>
            internal IUniNetSystemChannel RawChannel { get; }

            private IUniNetSystemChannel _decorated;
            private int _decoratorMask = -1;

            /// <summary>The server that owns this connection (checks the live filter/profiler options on every send).</summary>
            internal NetworkServer Server { get; }

            internal ServerConnection(NetworkServer server, long connId, IUniNetSystemChannel channel)
            {
                Server = server;
                ConnId = connId;
                RawChannel = channel;
            }
        }

        /// <summary>Grace session state (ADR-0034). The token is the opaque Base64 session key (ADR-0041) — never logged.</summary>
        private sealed class GraceSession
        {
            public string Token = string.Empty;
            public long OldConnId;
            public double ExpiresAt;
            public List<ulong> OwnedNetIds = new();
            public ulong PlayerObjectNetId;
        }

        /// <summary>Viewer position (the reference point for cull-distance tests).</summary>
        private readonly struct ViewerPosition
        {
            public readonly float X, Y, Z;
            public ViewerPosition(float x, float y, float z) { X = x; Y = y; Z = z; }
        }

        /// <summary>
        /// R4/P1 — the per-connection inputs of the relevance test (viewer position and grid membership), resolved at most once
        /// per connection instead of once per (object × connection) pair. Resolution stays behind the cull&gt;0 gate, so an object
        /// that is never distance-culled still never touches the dictionaries. The lookup order is the one the inline code had:
        /// position first (its absence fails open before the grid is consulted), then the grid set.
        /// </summary>
        private struct VisibilityLink
        {
            public bool Resolved;
            public bool HasViewer;
            public ViewerPosition Viewer;
            public HashSet<ulong> GridSet;   // the connection's grid set, null when it has none (the GridContains semantics)

            public void Resolve(Dictionary<long, ViewerPosition> positions, Dictionary<long, HashSet<ulong>> grids, long connId)
            {
                Resolved = true;
                HasViewer = positions.TryGetValue(connId, out Viewer);
                GridSet = grids.TryGetValue(connId, out var set) ? set : null;
            }
        }

        /// <summary>
        /// R4/P1 — one connection's cached visibility state for the duration of a tick: its resolved relevance inputs plus the two
        /// per-connection visibility sets the pass adds to / prunes from. Indexed parallel to the tick's connection snapshot and
        /// cleared at tick start; every field is resolved lazily on the first object that reaches the connection.
        /// </summary>
        private struct VisibilityCell
        {
            public VisibilityLink Link;
            public HashSet<ulong> Seen;
            public HashSet<ulong> EverSeen;
        }

        /// <summary>
        /// R1-F10 — an object's spawn position captured once for a whole (object × connection) relevance pass. Captured lazily by
        /// the ref-taking IsRelevant overload on the first connection that needs the cull test: the cull test is the only
        /// consumer of the pose, so only the position is carried (the message paths keep reading the full seven values through
        /// GetSpawnTransform).
        /// </summary>
        private struct SpawnPose
        {
            public bool Captured;      // false = provider not read yet for this pass
            public bool HasTransform;  // false = no IUniNetSpawnTransform — the cull test cannot run (fail-open, as before)
            public float Px, Py, Pz;

            public static void Capture(ServerObjectEntry entry, ref SpawnPose pose)
            {
                pose.Captured = true;
                pose.Px = pose.Py = pose.Pz = 0f;
                pose.HasTransform = false;
                if (entry.Instance is IUniNetSpawnTransform provider)
                {
                    provider.GetSpawnTransform(out pose.Px, out pose.Py, out pose.Pz, out _, out _, out _, out _);
                    pose.HasTransform = true;
                }
            }
        }

        /// <summary>
        /// UNI-PERF-013 — the four policy members the replication tick schedules on, read ONCE per object (object pass) or once
        /// per candidate (delivery pass) through <c>TryReadPolicy</c>. <see cref="None"/> carries the same defaults the tick used
        /// when an object has no policy (<c>policy?.</c>-null-coalescing values), so call sites never branch on policy presence.
        /// </summary>
        private readonly struct ReplicationPolicyView
        {
            public static readonly ReplicationPolicyView None = new(null, 0f, Delivery.ReliableOrdered, 1f, false);

            public readonly IUniNetReplicationPolicy Policy;
            public readonly float UpdateFrequencyHz;
            public readonly Delivery Delivery;
            public readonly float Priority;
            public readonly bool Dormant;

            public ReplicationPolicyView(IUniNetReplicationPolicy policy, float updateFrequencyHz, Delivery delivery, float priority, bool dormant)
            {
                Policy = policy;
                UpdateFrequencyHz = updateFrequencyHz;
                Delivery = delivery;
                Priority = priority;
                Dormant = dormant;
            }
        }

        /// <summary>One delta candidate — EnqueuedAt anchors starvation; RelevantMask and SortScore are tick-local (the low 64 bits of visibility and the effective priority), Recipients survives deferral.</summary>
        private sealed class DeferredDelta
        {
            public ulong NetId;
            public byte SubId;
            public int MethodId;
            public byte[] Owner;
            public byte[] Others;
            public Type SenderType;
            public float Priority;
            public double EnqueuedAt;
            public ulong RelevantMask;
            public long[] Recipients;   // shared sorted connIds from the enqueue tick, never later connection indexes
            // R4/P3 — words above the inline 64 bits. While the candidate is FRESH this is the current tick's shared arena
            // (read-only, one capture per object — OverflowOffset names its slice); once it is retained past the tick it owns a
            // private pooled copy (OverflowPooled, offset 0). Only an owned copy is ever returned to the pool.
            public ulong[] RelevantOverflow;
            public int OverflowOffset;
            public bool OverflowPooled;
            public long Seq;
            public double SortScore;   // tick-local effective priority stamped before the sort (R1-F12)
            public bool ForceReliable;   // dormancy flush + quiescence resend — must not ride the lossy stream

            public bool IsRecipientIndex(int index)
                => index < 64 ? (RelevantMask & (1ul << index)) != 0
                    : (RelevantOverflow[OverflowOffset + index / 64 - 1] & (1ul << (index % 64))) != 0;

            public bool Queued;   // only retained queue entries may keep pooled words after a tick aborts

            // UNI-PERF-013 — the compare that produced this candidate as a (before, advanced) pair: the reference the sub held
            // immediately BEFORE the compare, and the fresh array the compare assigned (the generated compare never mutates in
            // place). A candidate whose hook faulted hands the pair back so the next tick re-produces the identical delta — but
            // only while `Advanced` is still the sub's current reference, so a fresher delta's baseline is never undone.
            public (object[] Before, object[] Advanced)? SnapshotRollback;

            public bool HasRecipients()
            {
                if (RelevantMask != 0) return true;
                int words = (Recipients.Length - 1) / 64;
                for (int i = 0; i < words; i++)
                    if (RelevantOverflow[OverflowOffset + i] != 0) return true;
                return false;
            }

            public void AddRecipient(int index)
            {
                if (index < 64) RelevantMask |= 1ul << index;
                else RelevantOverflow[OverflowOffset + index / 64 - 1] |= 1ul << (index % 64);
            }

            public void RemoveRecipient(long connId)
            {
                int index = Array.BinarySearch(Recipients, connId);
                if (index < 0) return;
                if (index < 64) RelevantMask &= ~(1ul << index);
                else RelevantOverflow[OverflowOffset + index / 64 - 1] &= ~(1ul << (index % 64));
            }

            public void ReleaseRecipients()
            {
                Recipients = null;
                // R4/P3 — only a candidate-OWNED copy goes back: the shared arena is never rented, so returning it would hand the
                // pool a live buffer (duplicate-return corruption) and zero every sibling's words.
                if (RelevantOverflow != null && OverflowPooled)
                {
                    ArrayPool<ulong>.Shared.Return(RelevantOverflow);
                    OverflowPooled = false;
                }
                RelevantOverflow = null;
                OverflowOffset = 0;
            }
        }

        /// <summary>
        /// UNI-PERF-007 — returns a candidate that left every list to the reuse pool. Payload views are dropped so the pool never
        /// pins state arrays; only the ~100 B candidate object is retained and its fields are overwritten on the next rent.
        /// </summary>
        private void RetireDelta(DeferredDelta item)
        {
            item.ReleaseRecipients();
            item.Owner = null;
            item.Others = null;
            item.SenderType = null;
            item.SnapshotRollback = null;
            item.Queued = false;
            _deltaPool.Push(item);
        }

        /// <summary>Per-connection accumulation buffer for one tick's replication batch (entries + running wire size).</summary>
        private sealed class BatchBuffer
        {
            public readonly List<ReplicateEntry> Entries = new();
            public int Bytes;

            public int Count => Entries.Count;

            public void Add(ReplicateEntry e)
            {
                Entries.Add(e);
                Bytes += e.WireBytes;
            }

            public void Clear()
            {
                Entries.Clear();
                Bytes = 0;
            }
        }

        /// <summary>
        /// R1-F11 — one encoded spawn payload variant (per-sub typeKeys + full states). Only isOwner varies between recipients, so a
        /// broadcast encodes at most two variants instead of re-running every sub serializer once per recipient; the wire bytes
        /// are unchanged (the channel copies the values into the message synchronously and never retains these arrays).
        /// </summary>
        private sealed class SpawnPayload
        {
            public ulong[] TypeKeys;
            public byte[][] States;
        }
    }
}
