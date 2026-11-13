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
        private readonly object _gate = new();
        private readonly Dictionary<ulong, ServerObjectEntry> _objects = new();
        private readonly List<ServerConnection> _connections = new();

        // R1-F12 — the published read-only view of _connections. Rebuilt (never mutated in place) when the registry changed —
        // attach, admission rollback, detach — all under _gate. A reader therefore gets the set as of the moment it read the
        // field without a copy of the list, and a caller holding an older snapshot keeps seeing the set it captured (the same
        // point-in-time contract the previous per-call copy had). volatile: the array and the wrapper are fully built before the
        // reference is published, so a lock-free reader never observes a partial list.
        private volatile ReadOnlyCollection<ServerConnection> _connectionsSnapshot
            = Array.AsReadOnly(Array.Empty<ServerConnection>());

        // R2-F07 — every registry change marks the published view stale (under _gate) instead of rebuilding it on the spot:
        // an attach / admission-rollback / detach burst inside one gate section then costs ONE O(C) array build instead of one
        // per event. The new view is stored BEFORE this flag clears, so a reader that observes it clear also observes that
        // view (the previous array is never mutated — the "immutable after publish" contract is intact).
        // R3-F06 — the rebuild is now done by the WRITER (once, at the end of its gate section), not by the first reader: the
        // dispatch thread is routinely a reader, and making it hold _gate for an O(C) build put publish cost on whichever
        // thread happened to read first. Readers are lock-free and never publish (see SnapshotConnections).
        private volatile bool _connectionsSnapshotStale;
        private long _nextConnId = 1;
        private ulong _nextDynamicNetId = 1;
        private int _rrCursor;

        // P3 — visibility, priority, and budget scheduling state. Tick, broadcast, catch-up, and viewer setup
        // all touch it on the main thread only (lock-free).
        private readonly Dictionary<long, ViewerPosition> _viewerPositions = new();
        private readonly Dictionary<long, HashSet<ulong>> _visible = new();
        private readonly Dictionary<long, HashSet<ulong>> _everVisible = new();
        private readonly Dictionary<Type, int> _channelBudgets = new();
        private readonly Dictionary<Type, int> _typeBudgetLeft = new();
        private readonly List<DeferredDelta> _queue = new();
        private readonly List<DeferredDelta> _pending = new();
        private readonly Dictionary<(ulong NetId, byte SubId), double> _queuedPriorities = new();

        // R2-F05 — (NetId, SubId) → the ONE queued entry for that key. Maintained in exact lock-step with _queue on
        // every add / in-place replace / removal, so the FR-06 ordering check and the coalescing lookup are O(1) instead
        // of a scan over the (≤ MaxDeferredDeltas) queue per candidate — the old scans ran once per _pending item on every
        // tick and once per deferral, i.e. precisely under the overload they were meant to survive. LOOKUP ONLY: _queue
        // alone still owns FIFO position, Seq/priority drain order, the per-key coalescing invariant, and the cap.
        private readonly Dictionary<(ulong NetId, byte SubId), DeferredDelta> _queueByKey = new();

        // R1-F12 — the tick's send order (higher effective priority first, oldest Seq first on a tie) as a NON-capturing
        // comparison over fields stamped on the candidate itself: the previous inline lambda allocated a closure every tick
        // and redid the score math plus two dictionary probes per comparison. SortScore is restamped for every candidate each
        // tick and Seq is unique, so this produces the exact order the lambda produced.
        private static readonly Comparison<DeferredDelta> ByEffectivePriority = (a, b) =>
        {
            int cmp = b.SortScore.CompareTo(a.SortScore);
            return cmp != 0 ? cmp : a.Seq.CompareTo(b.Seq);
        };
        // R5 — the bits above the inline 64 of one visibility pass. The inline word itself is returned directly by
        // UpdateVisibility (it accumulates it while it already decides each connection), so no scratch/rescan exists for it.
        private ulong[] _relevanceOverflowScratch = Array.Empty<ulong>();

        // R4/P1 — per-connection loop invariants of ONE visibility pass, indexed parallel to the tick's connection snapshot and
        // resolved lazily on the first object that reaches that connection (a connection every object skips therefore still
        // never creates its visibility sets). Before this the pass re-resolved the connId's visible/ever-visible sets, viewer
        // position and grid membership for EVERY (object × connection) pair — 200k dictionary probes on a 1000×200 tick.
        private VisibilityCell[] _visibilityCells = Array.Empty<VisibilityCell>();

        // R4/P3 — per-tick arena for the relevance words above the inline 64 bits. ONE capture per object, shared read-only by
        // every sub candidate of that object; a candidate that outlives the tick copies its slice into a private pooled array
        // (OwnOverflowWords) before the arena is reused, so the pool never sees a shared instance and nothing owns a slice.
        private ulong[] _overflowArena = Array.Empty<ulong>();
        private int _overflowArenaCursor;
        private int _objectOverflowOffset;
        private int _objectOverflowWords;

        // R5 — re-entrancy guard of the replication tick (main thread only). The tick resets per-tick scratch and a fresh candidate
        // reads the arena slice captured in the object pass, so a nested call from a hook/callback would silently build a wrong
        // recipient set instead of failing. Cleared in finally, so a faulting tick never leaves the server permanently un-tickable.
        private bool _tickActive;

        private long _seq;
        private long _deferredCoalesced;   // FR-06 — deferrals merged into a retained latest-full-state entry
        private long _deferredForcedSends;   // FR-06 — entries force-sent past the budget because the queue hit the cap

        // Batched replication — per-connection accumulation buffers (parallel to the tick's connection snapshot;
        // index-stable for the duration of one TickReplication call). Cleared and reused every tick.
        private BatchBuffer[] _batchRel = Array.Empty<BatchBuffer>();
        private BatchBuffer[] _batchSeq = Array.Empty<BatchBuffer>();

        // P4 — grid spatial-partition visibility (RepGraph style) state. Main thread only.
        private bool _gridEnabled;
        private float _gridCellSize = 32f;
        private float _gridRadius = 48f;
        private readonly Dictionary<(int X, int Z), List<ulong>> _gridBuckets = new();
        private readonly List<ulong> _gridAlwaysRelevant = new();
        private readonly Dictionary<long, HashSet<ulong>> _gridRelevant = new();
        private readonly List<List<ulong>> _bucketFree = new();   // pooled empty cell buckets available for reuse
        private readonly List<List<ulong>> _bucketUsed = new();   // cell buckets assigned during this tick

        // ADR-0031 — declared connection↔player-object mapping (game-owned; ownership transfers do not move it). Main thread.
        private readonly Dictionary<long, ulong> _playerObjects = new();

        // ADR-0032 — per-connection ServerRpc fixed-window rate state. Keyed separately from _connections so the
        // dispatch-thread check never contends with the connection registry lock; per-window lock is per-connection.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, RpcRateWindow> _rpcWindows = new();
        private long _rateLimitedDrops;

        // S1/S2 (audit R1-F22/F23) — quiet drop accounting for the GAME ServerRpc path (the system wires have their own
        // counters below). Both gates run on the dispatch thread before/around parsing, so a per-message log would hand an
        // approved-but-malicious client an unlimited console-flooding lever; these counters are the only observable.
        // Per-connection state exists only for the oversized bound (the rate-limit window shape is not needed — there is no
        // per-window decision) and is keyed separately from _connections for the same lock-contention reason as _rpcWindows.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, RpcDropCounter> _oversizedRpcDropsByConn = new();
        private long _oversizedServerRpcDrops;
        private long _malformedServerRpcDrops;

        // Pre-auth hardening — per-connection fixed-window cap for the SYSTEM wires (7/8/10/12/15). Those wires bypass the
        // CON-001 approval gate by design (the handshake must survive it), so without their own cap an unauthenticated peer
        // can drive unbounded parse/dispatch work. Exactly the ServerRpc gate's shape (same window type, monotonic clock).
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, RpcRateWindow> _systemWireWindows = new();
        private long _systemWireDrops;
        private long _malformedSystemWireDrops;
        private long _unapprovedSystemWireDrops;

        // Pre-auth hardening — O(1) connId → connection index for the dispatch hot paths (wire 8 RTT report, wire 12
        // generation capture, wire 7 declaration). SnapshotConnections copies the whole registry under _gate, which a
        // packet-rate attacker would force once per packet. Registered at attach (and removed at detach/rollback); a stale
        // entry would be harmless anyway because every reader also checks Disconnected.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, ServerConnection> _connById = new();

        // CON-001 — O(1) approval index for the game-ServerRpc dispatch hot path (no lock/copy per call, unlike
        // SnapshotConnections). Added on approval (inactive-checking attach, accepted declaration), removed on
        // detach — detached/unknown connIds report unapproved, matching the old snapshot-based lookup.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _approvedConns = new();

        // ADR-0034 — grace sessions: disconnected connections whose objects+ownership are preserved for reattach.
        // Keyed by opaque session token (issued in Welcome, ADR-0041). Guarded by _gate: issuance runs on the transport
        // accept thread (AttachConnection) while save/resume/sweep run on the main queue — the registry lock arbitrates both
        // (Monitor is reentrant, so nested Snapshot* calls under the same gate stay safe).
        private readonly Dictionary<string, GraceSession> _graceSessions = new();
        private double _nextGraceSweep;

        // REC-001 — closed-token tombstones (token → (reason, expiry)): consumed and swept-expired tokens report
        // UnknownToken / Expired exactly instead of masquerading as SessionNotFound (a retryable detach race), so a
        // double-consume loser stops retrying immediately. Pruned at the original expiry in the grace sweep — bounded
        // by the grace window, never grows unboundedly. Guarded by _gate.
        private readonly Dictionary<string, (byte Reason, double ExpiresAt)> _closedResumeTokens = new();

        // LIF-001 — process-wide server-generation counter. Every NetworkServer instance creation stamps the next
        // generation (1-based; 0 = "no instance yet"). A stop → start restart always creates a new instance, so
        // per-object registration stamps taken under the previous server stop matching — that is what lets scene
        // objects re-register after a restart without any caller-side flag reset (the one-way booleans this replaces
        // silently skipped re-registration forever). Interlocked because instances are created from arbitrary threads;
        // the value is process-local identity only — never a session token, never on the wire.
        private static long _generationCounter;

        /// <summary>
        /// LIF-001 — generation of the most recently created NetworkServer instance (starts at 1). NetworkBehaviour
        /// compares its registration stamp against this to decide whether it is already registered with the CURRENT
        /// server. Deliberately public, not internal: UniNet.Core grants InternalsVisibleTo to the test assemblies
        /// only (AssemblyInfo.cs), and UniNet.Unity's NetworkBehaviour reads this across the assembly boundary — same
        /// precedent as NetworkClient.CountFaultedPayload.
        /// </summary>
        public static ulong Generation => (ulong)System.Threading.Interlocked.Read(ref _generationCounter);

        /// <summary>LIF-001 — stamps a fresh generation at instance creation (see <see cref="Generation"/>): a restart-created instance never shares a generation with its predecessor, making stale registration state self-invalidating.</summary>
        public NetworkServer() => System.Threading.Interlocked.Increment(ref _generationCounter);

        /// <summary>Global replication byte budget per tick — 0 = unlimited (default). Exceeding deltas are deferred to a queue and sent on the next tick.</summary>
        public int ReplicationBudgetPerTickBytes { get; set; }

        /// <summary>Protocol version this server expects from clients (ADR-0028 handshake). Set from UniNetEndpointOptions.ProtocolVersion;
        /// defaults to UniNetInfo.Version — the WIRE FORMAT version, not the package version — so same-wire-generation ends always match. A client declaring a different version is rejected
        /// with a VersionMismatch kick. Empty string disables the check.</summary>
        public string ExpectedProtocolVersion { get; set; } = UniNetInfo.Version;

        /// <summary>
        /// CON-002 — upper bound of a well-formed wire-7 (version declaration) payload: int32 length prefixes plus the version and
        /// credential strings. The generated server handler rejects anything larger BEFORE parsing (quiet drop — unauthenticated
        /// path, ADR-0041 precedent), so a forged length prefix can never drive allocation (MessageProtocol strings are
        /// int32-length-prefixed UTF8 and the reader validates the declared length against the buffer before allocating).
        /// </summary>
        public const int MaxVersionDeclarationPayloadBytes = 4096;

        /// <summary>
        /// Upper bound of a well-formed wire-8 (client RTT report) payload — two doubles (client clock + client RTT) = 16
        /// bytes, with headroom. The generated server handler rejects anything larger BEFORE parsing (pre-auth path, quiet
        /// drop — ADR-0041 precedent), so a flood of oversized frames can never reach the reader.
        /// </summary>
        public const int MaxRttReportPayloadBytes = 64;

        /// <summary>
        /// Upper bound of a well-formed wire-12 (scene loaded) payload — int32 UTF-8 length prefix plus the scene name. A
        /// Unity scene path is far below this, so the bound is generous; the generated server handler rejects anything
        /// larger BEFORE parsing (pre-auth path, quiet drop — ADR-0041 precedent) so a forged length prefix can never drive
        /// allocation.
        /// </summary>
        public const int MaxSceneLoadedPayloadBytes = 512;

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
        }


        /// <summary>Server-side UniNet traffic counters (ADR-0029) — payload bytes/packets sent by this server. Per-connection view: <see cref="ServerConnection.RttMs"/>.</summary>
        public UniNetTrafficCounters TrafficStats { get; } = new();

        /// <summary>Session token entropy in bytes (ADR-0041) — 256-bit: guessing a live token is computationally infeasible.</summary>
        public const int SessionTokenBytes = 32;

        /// <summary>
        /// Session token length in characters (ADR-0041) — Base64 of <see cref="SessionTokenBytes"/> bytes. The generated resume
        /// handler bounds the wire-10 payload BEFORE parsing (see <see cref="MaxResumeRequestPayloadBytes"/>), so a forged length
        /// prefix can never drive a large string allocation (MessageProtocol strings are int32-length-prefixed UTF8 — the reader
        /// also validates the declared length against the buffer before allocating, so truncation/forgery throws, not allocates).
        /// </summary>
        public const int MaxSessionTokenChars = 44;

        /// <summary>
        /// Upper bound of a well-formed wire-10 (ResumeRequest) payload (ADR-0041) — int32 UTF8 length prefix (4 bytes) + token
        /// characters. The generated server handler rejects anything larger before parsing.
        /// </summary>
        public const int MaxResumeRequestPayloadBytes = sizeof(int) + MaxSessionTokenChars;   // 48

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

        // ADR-0035 — scene transition tracking
        private string? _pendingScene;
        private SceneLoadMode _pendingSceneMode;   // ADR-0057 — kind of the in-flight transition
        private string? _currentScene;   // SCN-001 — the last COMPLETED Replace scene: post-completion joiners receive it (previously unrecoverable)
        private readonly List<string> _additiveScenes = new();   // ADR-0057 — COMPLETED additive scenes in load order (joiner replay + unload validation)
        private const int MaxPendingSceneDestroys = 4096;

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

            /// <summary>The connection's send channel (the generated server hub — generated code type-casts it for sends).</summary>
            public IUniNetSystemChannel Channel { get; }

            internal ServerConnection(long connId, IUniNetSystemChannel channel)
            {
                ConnId = connId;
                Channel = channel;
            }
        }

        // Rejection-log throttling (ADR-0016) — process-wide, deliberately static (the generated dispatch is static). One
        // SEPARATE sender set per signal (ownership/gate rejections, rate-limit drops, malformed ServerRpc drops) so a flood of
        // one kind cannot silence the log of another. All are bounded: connIds are monotonically increasing per server, so an
        // unbounded set would grow for the life of the process.
        private static readonly HashSet<long> _ownershipRejectionLoggedConns = new();
        private static readonly HashSet<long> _rateLimitLoggedConns = new();
        private static readonly HashSet<(long ConnId, string Reason)> _malformedServerRpcLoggedSenders = new();
        private static long _lastRejectionLogTicks;   // monotonic Stopwatch ticks — wall-clock jumps must not re-arm or suppress the window
        private static long _lastRateLimitLogTicks;
        private static long _lastMalformedServerRpcLogTicks;
        private static readonly object _rejectionGate = new();   // lock for the static throttle state only — separate from the instance _gate

        /// <summary>Bound on each logged-sender set (see <see cref="ReportServerRpcRejection"/>). Reaching it clears the set — memory stays bounded, logging degrades to "first per sender again".</summary>
        private const int RejectionLogSenderCap = 8192;

        /// <summary>
        /// Shared throttle core (ADR-0016): bounded sender set, first hit per key, then at most one log per 5-second window.
        /// Generic over the key so each signal keeps its OWN set/window (ownership rejection, rate-limit drop, malformed
        /// ServerRpc) and none of them can silence another — the audit history: a shared set made one kind of attack hide
        /// the other's log.
        /// </summary>
        private static readonly HashSet<long> _versionMismatchLoggedConns = new();
        private static long _lastVersionMismatchLogTicks;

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

        private long _unapprovedRpcDrops;

        /// <summary>Total game ServerRpc calls dropped because the sender never declared an accepted protocol version (CON-001; all connections, since server start).</summary>
        public long UnapprovedServerRpcDrops => System.Threading.Interlocked.Read(ref _unapprovedRpcDrops);

        /// <summary>Total system-wire messages dropped as malformed/oversized (pre-auth hardening; all connections, since server start) — the only observable for those quiet drops.</summary>
        public long MalformedSystemWireDrops => System.Threading.Interlocked.Read(ref _malformedSystemWireDrops);

        /// <summary>Total system-wire messages dropped at the pre-auth approval gate (all connections, since server start) — the only observable for those quiet drops.</summary>
        public long UnapprovedSystemWireDrops => System.Threading.Interlocked.Read(ref _unapprovedSystemWireDrops);

        // REC-002 — voluntary-leave notices (wire 15) applied to live connections. Quiet observability like
        // _unapprovedRpcDrops: a notice that loses the detach race is counted only by its absence here.
        private long _intentionalLeaves;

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
        public long RateLimitedServerRpcDrops => System.Threading.Interlocked.Read(ref _rateLimitedDrops);

        /// <summary>Total game ServerRpc calls dropped for exceeding <see cref="MaxServerRpcPayloadBytes"/> (all connections, since server start).</summary>
        public long OversizedServerRpcDrops => System.Threading.Interlocked.Read(ref _oversizedServerRpcDrops);

        /// <summary>Total game ServerRpc calls dropped as malformed/unparsable (all connections, since server start) — exact for every drop; the throttled log decision is the return value of <see cref="ReportMalformedServerRpc"/>.</summary>
        public long MalformedServerRpcDrops => System.Threading.Interlocked.Read(ref _malformedServerRpcDrops);

        /// <summary>Total system-wire messages dropped by the pre-auth rate limit (wires 7/8/10/12/15; all connections, since server start).</summary>
        public long SystemWireDrops => System.Threading.Interlocked.Read(ref _systemWireDrops);

        /// <summary>Fixed-window rate state for one connection (ADR-0032).</summary>
        private sealed class RpcRateWindow
        {
            public int Count;
            public double WindowStart;
            public long Drops;
        }

        /// <summary>Per-connection drop counter with no window (S1 oversized game ServerRpc bound — the decision needs no time state).</summary>
        private sealed class RpcDropCounter
        {
            public long Drops;
        }

        /// <summary>The pending scene identifier (null when no transition is in progress — ADR-0035/0057).</summary>
        public string? PendingScene => _pendingScene;

        /// <summary>The kind of the in-flight transition (meaningful only while <see cref="PendingScene"/> is non-null — ADR-0057).</summary>
        public SceneLoadMode PendingSceneMode => _pendingSceneMode;

        /// <summary>Completed additive scenes in load order (ADR-0057) — read-only view.</summary>
        public IReadOnlyList<string> AdditiveScenes => _additiveScenes;

        /// <summary>Grace session state (ADR-0034). The token is the opaque Base64 session key (ADR-0041) — never logged.</summary>
        private sealed class GraceSession
        {
            public string Token = string.Empty;
            public long OldConnId;
            public double ExpiresAt;
            public List<ulong> OwnedNetIds = new();
            public ulong PlayerObjectNetId;
        }

        /// <summary>Number of replication deltas deferred by the budget policy this tick (ADR-0029 queue-depth observability; main thread).</summary>
        public int DeferredSendCount => _queue.Count;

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

        // R31 — baseline full-state sends (catch-up, ownership re-entry, relevance re-entry) ride the SAME wire-13 batch the
        // replication tick uses instead of one reliable message per sub-object. A join in a large world used to push thousands
        // of messages (one writer rent + ToArray copy + main-queue slot each) into a single frame. The batch is on the same
        // ReliableOrdered lane as the single entry it replaced and is always sent after that object's OwnerUpdate/spawn, so
        // per-object ordering is preserved. Main-thread only; flushed by the enclosing operation (or at the byte cap).
        // CONTRACT: every IUniNetSystemChannel implementation must decode wire 13 (SendReplicateBatch) — it already carries the
        // tick's deltas, and it now also carries baselines, so a stubbed batch sender loses join state.
        private const int BaselineBatchBytes = 1000;   // same per-message cap as the tick batch
        private readonly BatchBuffer _baselineBatch = new();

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

        /// <summary>Wire size cap per batch message — stays well under a single UDP datagram (Sequenced delivery cannot fragment; batched deltas are tiny, so this bound is never hit in practice).</summary>
        internal const int MaxReplicateBatchBytes = 1000;

        /// <summary>How long an unreliable sub must stay quiet after its last delta before the one-shot full-state resend fires (seconds).</summary>
        internal const double QuiescenceResendDelaySeconds = 0.25;

        /// <summary>
        /// FR-02 — full-state baseline interval for unreliable subs that keep producing deltas (seconds). A lost delta's bits never
        /// reappear in later deltas (the snapshot advances on production), so while the sub stays in motion the periodic reliable
        /// full state is what converges dropped fields. Cost bound: one full-state entry per interval per visible sub per connection.
        /// </summary>
        internal const double UnreliableBaselineIntervalSeconds = 1.0;

        /// <summary>
        /// FR-06 — hard cap on the deferred replication queue (entries). After (NetId, SubId) coalescing the queue holds at
        /// most one entry per distinct overloaded sub-object, so 1024 simultaneously-starving subs (≈ an entire large
        /// server's visible set) is already deep pathology; with full-state payloads averaging well under 1 KB this bounds
        /// the backlog to single-digit MB. Entries beyond the cap are FORCE-SENT (explicit, never dropped) — see
        /// DeferredForcedSendCount. Dormant-held deferrals are exempt (dormancy halts production, so holds are bounded
        /// by the object count). Internal + settable so regressions can exercise the boundary cheaply.
        /// </summary>
        internal const int DefaultMaxDeferredDeltas = 1024;

        /// <summary>FR-06 — current deferred-queue cap (see <see cref="DefaultMaxDeferredDeltas"/>; main thread).</summary>
        internal int MaxDeferredDeltas { get; set; } = DefaultMaxDeferredDeltas;

        /// <summary>Sends a relevancy transition — the same entry baseline as catch-up (ownership notice first, then spawn/full state), outside the budget.</summary>
        private void SendVisibilityState(ServerConnection conn, ulong netId, ServerObjectEntry entry)
            => SendBaseline(conn, netId, entry, invalidateDeferred: true);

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
        private static byte[] TryWriteFull(UniNetReplicationHandler handler, object instance, bool isOwner)
        {
            try
            {
                return handler.WriteFull(instance, isOwner);
            }
            catch (Exception ex)
            {
                UniNetEnvironment.LogFault(ex);
                return null;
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
