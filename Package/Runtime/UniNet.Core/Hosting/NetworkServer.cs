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
    public sealed class NetworkServer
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
        /// Issues a new session token (ADR-0034/0041) — <see cref="SessionTokenBytes"/> bytes of cryptographic randomness as an
        /// opaque Base64 string, sent in the Welcome and presented back on reconnect. Never empty and never equal to another
        /// live connection's token or a pending grace-session token (collision odds are ~2^-256; the check is belt and braces).
        /// Uses <see cref="System.Security.Cryptography.RandomNumberGenerator"/> — never time, Random, Guid, or counters,
        /// because predictable sequences let an attacker guess a neighbor's token and steal their grace session.
        /// Thread-safe: callable from the transport accept thread (takes the registry gate).
        /// </summary>
        public string IssueSessionToken()
        {
            lock (_gate)
            {
                while (true)
                {
                    var bytes = new byte[SessionTokenBytes];
                    System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
                    string token = Convert.ToBase64String(bytes);
                    if (_graceSessions.ContainsKey(token)) continue;
                    bool clash = false;
                    for (int i = 0; i < _connections.Count; i++)
                        if (_connections[i].SessionToken == token) { clash = true; break; }
                    if (!clash) return token;
                }
            }
        }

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

        /// <summary>Registers a scene object — once per object, with all components in slot order. Both ends read the same edit-time-stamped serialized id (GlobalObjectId hash — ADR-0023); unstamped objects fall back to the hierarchy-path hash.</summary>
        public void RegisterSceneObject(ulong netId, IReadOnlyList<object> components, string sceneName = "")
        {
            lock (_gate)
            {
                var entry = new ServerObjectEntry(components[0]) { SceneName = sceneName ?? "" };   // ADR-0057 — unload targets a scene's registered objects
                AttachSubs(entry, components);
                _objects[netId] = entry;
            }
        }

        /// <summary>
        /// Registers a dynamic object and returns its server-assigned netId. Accepts all components in slot
        /// order plus the spawnable prefab identity (stamped NetworkSpawnable GUID hash — ADR-0024).
        /// The owning connection is assigned immediately: ownerConnId when given (explicit trusted-server ownership —
        /// NetSession spawns each joiner's token for that joiner), otherwise round-robin among approved, non-scene-held
        /// receivers only. With no eligible receiver the object stays unowned until normal reassignment. Afterwards call
        /// BroadcastSpawn(netId) to propagate it to all clients (main thread).
        /// </summary>
        public ulong RegisterDynamicObject(IReadOnlyList<object> components, long ownerConnId = 0, ulong prefabId = 0)
        {
            lock (_gate)
            {
                ulong netId = _nextDynamicNetId;
                while (_objects.ContainsKey(netId)) netId++;   // skip collisions with scene hashes — keeps the registration invariant
                _nextDynamicNetId = netId + 1;

                var entry = new ServerObjectEntry(components[0]) { IsDynamic = true, PrefabId = prefabId };
                AttachSubs(entry, components);
                if (ownerConnId != 0)
                    entry.OwnerConnId = ownerConnId;
                else if (_connections.Count > 0)
                {
                    int start = _rrCursor % _connections.Count;
                    for (int offset = 0; offset < _connections.Count; offset++)
                    {
                        int index = (start + offset) % _connections.Count;
                        var candidate = _connections[index];
                        if (!candidate.CanReceiveGameData) continue;
                        entry.OwnerConnId = candidate.ConnId;
                        _rrCursor = (index + 1) % _connections.Count;
                        break;
                    }
                }
                _objects[netId] = entry;
                return netId;
            }
        }

        /// <summary>Removes a registered object and propagates its destroy. Approved connections waiting for scene readiness receive the destroy after their valid ready report; other ready connections receive it immediately. Returns false if the object was not registered (main thread).</summary>
        public bool DestroyObject(ulong netId)
        {
            lock (_gate)
            {
                if (!_objects.Remove(netId)) return false;
            }

            // P3 visibility cleanup — prevents destroyed netIds from lingering (a slow leak under spawn/destroy churn).
            // Also guarantees a fresh baseline on scene-reload re-registration (first evaluation silently seeds). Same main thread as P3 state.
            foreach (var set in _visible.Values) set.Remove(netId);
            foreach (var set in _everVisible.Values) set.Remove(netId);

            foreach (var conn in SnapshotConnections())
            {
                if (conn.Disconnected || !conn.VersionApproved) continue;
                if (conn.AwaitingSceneReady)
                {
                    var pending = conn.PendingSceneDestroys ??= new HashSet<ulong>();
                    if (pending.Contains(netId)) continue;
                    if (pending.Count == MaxPendingSceneDestroys)
                    {
                        conn.PendingSceneDestroys = null;
                        DisconnectClient(conn.ConnId, UniNetDisconnectReason.Kicked);
                        // Revoke acceptance immediately; the notice/transport close still uses the normal kick path.
                        DetachConnection(conn.Channel);
                        continue;
                    }
                    pending.Add(netId);
                }
                else
                    conn.Channel.SendDestroy(netId);
            }
            return true;
        }

        /// <summary>Propagates a dynamic spawn to all connections — the ownership notice (owner 0 included) BEFORE the spawn message (transform, sub types, full state), the same baseline order as catch-up/re-entry (OWN-001).</summary>
        public void BroadcastSpawn(ulong netId)
        {
            var entry = GetEntry(netId);
            if (entry == null) return;

            GetSpawnTransform(entry, out float px, out float py, out float pz, out float qx, out float qy, out float qz, out float qw);
            // R1-F10 — the position is already in hand, so the relevance pass reuses it instead of re-reading the provider per connection.
            var pose = new SpawnPose { Captured = true, HasTransform = entry.Instance is IUniNetSpawnTransform, Px = px, Py = py, Pz = pz };
            SpawnPayload ownerPayload = null, othersPayload = null;   // R1-F11 — at most two encoded variants (only isOwner differs per recipient), built on first use
            foreach (var conn in SnapshotConnections())
            {
                if (conn.Disconnected || !conn.VersionApproved || conn.AwaitingSceneReady) continue;   // CON-001 — undeclared connections receive no game data; SCN-002 — scene-held connections wait for the ready report
                if (!IsRelevant(entry, conn, netId, ref pose)) continue;   // irrelevant connection — skip the spawn (sent when it becomes relevant)
                GetVisibleSet(conn.ConnId).Add(netId);
                GetEverVisibleSet(conn.ConnId).Add(netId);
                InvalidateDeferredRecipient(netId, conn.ConnId);
                conn.Channel.SendOwnerUpdate(netId, entry.OwnerConnId);   // owner baseline before the state — a frame between state and notice would twist the initial spawn's Notify owner view (OWN-001)
                SpawnPayload payload;
                if (conn.ConnId == entry.OwnerConnId) payload = ownerPayload ??= EncodeSpawnState(entry, isOwner: true);
                else payload = othersPayload ??= EncodeSpawnState(entry, isOwner: false);
                conn.Channel.SendSpawn(netId, px, py, pz, qx, qy, qz, qw, entry.PrefabId, (byte)entry.Subs.Length, payload.TypeKeys, payload.States);
            }
        }

        /// <summary>Returns the representative instance of a registered object by netId (object-level lookup, e.g. for ghost sweeps).</summary>
        public object Get(ulong netId)
        {
            lock (_gate) return _objects.TryGetValue(netId, out var e) ? e.Instance : null;
        }

        /// <summary>Returns an object's owner (0 = unassigned). Used by the generated ServerRpc dispatch to enforce ownership (ADR-0016).</summary>
        public long GetOwner(ulong netId)
        {
            lock (_gate) return _objects.TryGetValue(netId, out var e) ? e.OwnerConnId : 0;
        }

        /// <summary>
        /// Owner lookup for MAIN-THREAD callers that run every frame (NetworkTransform's ownership watch): same result as
        /// <see cref="GetOwner"/> without acquiring the registry gate, which the replication tick and the dispatch thread
        /// contend for. Safe under the "registration/destruction happen on the main thread" contract — the same one
        /// <see cref="TryGetEntryNoLock"/> relies on (R2-F06/R20). Public because UniNet.Core grants InternalsVisibleTo to
        /// the test assemblies only; call it from the main thread (Unity layer does), not from network threads.
        /// </summary>
        public long GetOwnerNoLock(ulong netId)
        {
            return _objects.TryGetValue(netId, out var e) ? e.OwnerConnId : 0;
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
        /// Should a ServerRpc OWNERSHIP/gate rejection be logged (ADR-0016 log throttling — defends against log-flooding
        /// DoS). First rejection per sender, plus at most one global log per 5 seconds. Core keeps its no-logging
        /// contract — this only decides.
        /// A sender first rejected inside an open 5-second window is recorded but not logged (and not retried —
        /// churn cap takes priority).
        /// </summary>
        public static bool ReportServerRpcRejection(long senderConnId)
            => ShouldLog(_ownershipRejectionLoggedConns, ref _lastRejectionLogTicks, senderConnId);

        /// <summary>
        /// Should a RATE-LIMIT drop be logged (ADR-0032/ADR-0041 flood defence) — same throttle shape as
        /// <see cref="ReportServerRpcRejection"/> (first drop per sender, then at most one global log per 5 seconds) but on a
        /// SEPARATE sender set, so rate-limit noise never silences an ownership-rejection log and vice versa.
        /// Core keeps its no-logging contract — this only decides.
        /// </summary>
        public static bool ReportRateLimitDrop(long senderConnId)
            => ShouldLog(_rateLimitLoggedConns, ref _lastRateLimitLogTicks, senderConnId);

        /// <summary>
        /// Shared throttle core (ADR-0016): bounded sender set, first hit per key, then at most one log per 5-second window.
        /// Generic over the key so each signal keeps its OWN set/window (ownership rejection, rate-limit drop, malformed
        /// ServerRpc) and none of them can silence another — the audit history: a shared set made one kind of attack hide
        /// the other's log.
        /// </summary>
        private static readonly HashSet<long> _versionMismatchLoggedConns = new();
        private static long _lastVersionMismatchLogTicks;

        /// <summary>
        /// Whether the protocol version-mismatch warning should be logged for this sender right now — first per sender plus
        /// one per 5 s globally, on its OWN sender set and window (R4/5 audit): a peer that re-declares a mismatching version
        /// used to emit one line per declaration and could spend the handshake wire budget on console output.
        /// </summary>
        public static bool ShouldLogVersionMismatch(long connId)
            => ShouldLog(_versionMismatchLoggedConns, ref _lastVersionMismatchLogTicks, connId);

        /// <summary>
        /// Sanitized, length-capped form of a client-supplied string for log output — control and format characters are
        /// replaced so a remote peer cannot forge log lines (newline/terminal escape) or flood a line with 4 KB of text.
        /// </summary>
        public static string SanitizeLogText(string? value, int maxLength)
        {
            if (string.IsNullOrEmpty(value) || maxLength <= 0) return string.Empty;
            var sb = new System.Text.StringBuilder(System.Math.Min(value!.Length, maxLength));
            for (int i = 0; i < value.Length && sb.Length < maxLength; i++)
            {
                char c = value[i];
                sb.Append(char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? '?' : c);
            }
            return sb.ToString();
        }

        private static bool ShouldLog<TKey>(HashSet<TKey> logged, ref long lastLogTicks, TKey key) where TKey : notnull
        {
            lock (_rejectionGate)
            {
                if (logged.Count >= RejectionLogSenderCap) logged.Clear();   // bounded memory — reaching the cap restarts per-sender logging
                if (!logged.Add(key)) return false;   // already logged this sender (for this cause)
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                long window = (long)(System.Diagnostics.Stopwatch.Frequency * 5.0);   // 5-second log window
                if (lastLogTicks != 0 && now - lastLogTicks < window) return false;
                lastLogTicks = now;
                return true;
            }
        }

        /// <summary>Test hook — rewinds every rejection-log window (ownership, rate limit, malformed) so the 5-second rollover can be exercised without a sleep (internal test-only style, same as the reset hook).</summary>
        internal static void AgeRejectionLogThrottleForTests(double seconds)
        {
            long delta = (long)(System.Diagnostics.Stopwatch.Frequency * seconds);
            lock (_rejectionGate)
            {
                if (_lastRejectionLogTicks != 0) _lastRejectionLogTicks -= delta;
                if (_lastRateLimitLogTicks != 0) _lastRateLimitLogTicks -= delta;
                if (_lastMalformedServerRpcLogTicks != 0) _lastMalformedServerRpcLogTicks -= delta;
            }
        }

        /// <summary>
        /// Resets the rejection-log throttle (every sender set and every window). Test hook — the editor can run the
        /// EditMode and PlayMode suites in one domain (Enter Play Mode domain reload disabled), leaking static throttle
        /// state across suites and silently suppressing the expected rejection log. Batch runs (separate processes) never
        /// need this.
        /// </summary>
        internal static void ResetRejectionLogThrottleForTests()
        {
            lock (_rejectionGate)
            {
                _ownershipRejectionLoggedConns.Clear();
                _rateLimitLoggedConns.Clear();
            _versionMismatchLoggedConns.Clear();
            _lastVersionMismatchLogTicks = 0;
                _malformedServerRpcLoggedSenders.Clear();
                _lastRejectionLogTicks = 0;
                _lastRateLimitLogTicks = 0;
                _lastMalformedServerRpcLogTicks = 0;
            }
        }

        /// <summary>Returns the instance in a sub slot (RPC routing).</summary>
        public object Get(ulong netId, byte subId)
        {
            lock (_gate)
            {
                return _objects.TryGetValue(netId, out var e)
                    && subId < e.Subs.Length ? e.Subs[subId].Instance : null;
            }
        }

        /// <summary>Returns the server-side object entry.</summary>
        public ServerObjectEntry GetEntry(ulong netId)
        {
            lock (_gate) return _objects.TryGetValue(netId, out var e) ? e : null;
        }

        /// <summary>
        /// R2-F06 — lock-free registry read for the replication tick (main thread only). The tick used to take the
        /// process-wide <see cref="_gate"/> once per candidate (2000 candidates = 2000 acquisitions a tick) and contend
        /// with the DRPC dispatch thread's <see cref="Get(ulong)"/>/<see cref="GetEntry"/> lookups.
        /// Safe because every <c>_objects</c> mutation goes through <see cref="RegisterSceneObject"/>
        /// (<c>NetworkBehaviour.RegisterAllToServer</c> — startup and the scene-load hook),
        /// <see cref="RegisterDynamicObject"/> (Unity <c>Instantiate</c> spawn path) and <see cref="DestroyObject"/>
        /// (driver-Update sweeps, lifecycle events, scene unload) — all main-thread paths, documented as such on the
        /// destroy/spawn contracts — while the tick itself is main-thread only. The gate therefore only arbitrates
        /// off-main READERS against those writers, which is why the public lookup keeps it: an off-main caller must never
        /// observe a half-built entry table, and the tick can never race a writer because both live on the main thread.
        /// </summary>
        private ServerObjectEntry TryGetEntryNoLock(ulong netId)
            => _objects.TryGetValue(netId, out var e) ? e : null;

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

        /// <summary>Attaches a new connection — schedules the Welcome; the remaining attach work (ownership reassignment, catch-up, the ClientConnected event) runs at approval (CON-001): immediately when version checking is inactive (empty <see cref="ExpectedProtocolVersion"/>) AND no <see cref="ConnectionApprover"/> is set, otherwise once the client's wire-7 declaration matches and — with an approver — the game approval callback accepts it. An undeclared or unapproved connection receives no game data and is swept by <see cref="SweepUnapprovedConnections"/>. F12 — returns 0 and rolls the registration back COMPLETELY (connection, approval index, channel id, plus a real transport close) when the normal main queue is saturated OR reserved disconnect cleanup is still waiting. New arrivals cannot replenish the admitted cohort while cleanup is backlogged; each previously admitted connection contributes at most one cleanup.</summary>
        public long AttachConnection(IUniNetSystemChannel channel)
        {
            lock (_gate)
            {
                var conn = new ServerConnection(_nextConnId++, channel);
                channel.UniNetConnId = conn.ConnId;
                conn.SessionToken = IssueSessionToken();   // ADR-0034 — grace-session reattach identity
                // CON-001 — AttachedAtClock stays NaN here: this section runs on the DRPC ACCEPT thread and
                // UniNetTime.LocalClock is Unity's Time.unscaledTimeAsDouble, which throws off the main thread —
                // stamping here would abort the attach entirely. The queued main lambda stamps it instead.
                if (string.IsNullOrEmpty(ExpectedProtocolVersion) && ConnectionApprover == null)
                {
                    conn.VersionApproved = true;   // CON-001 — checking inactive and no game gate: immediate synchronous approval, exact legacy behavior
                    _approvedConns[conn.ConnId] = 1;   // hot-path index — kept in sync with the approval flag
                }
                // CON-002 — an approver keeps the hold until the wire-7 declaration (version + credential) passes the
                // callback, even when version checking itself is inactive: the declaration is the only moment the
                // credential arrives, so waiting for it is what makes the gate reachable on every connection.
                _connections.Add(conn);
                InvalidateConnectionsSnapshot();   // R1-F12/R2-F07 — the registry changed; the writer republishes below
                _connById[conn.ConnId] = conn;   // pre-auth hardening — dispatch-thread O(1) lookup index (re-assignment is harmless)
                var connId = conn.ConnId;
                var sessionToken = conn.SessionToken;
                // R3-F06 — the WRITER publishes: ONE O(C) build, on this thread, at the end of the write section instead of on
                // whichever thread reads first (routinely the DRPC dispatch thread). It runs BEFORE the admission enqueue so the
                // queued post-approval tail observes its own connection — the same publish→enqueue order the previous
                // reader-side publish provided.
                PublishConnectionsSnapshot();
                bool admitted = UniNetEnvironment.TryQueueConnectionOnMain(() =>
                {
                    conn.AttachedAtClock = UniNetTime.LocalClock();   // CON-001 — main-thread stamp: the undeclared-timeout window starts once the Welcome is dispatchable (the client can declare from then on)
                    channel.SendWelcome(connId, ExpectedProtocolVersion, sessionToken);   // always — the client needs the server version + session token to declare
                    conn.WelcomeSent = true;
                    RunPostApproval(conn);
                });
                if (admitted) return conn.ConnId;
                // F12 — reject admission at capacity or while reserved cleanup is backlogged (even if normal work made room).
                // Roll the registration back completely (no half-attached residue) while still under the gate.
                _connections.RemoveAt(_connections.Count - 1);
                InvalidateConnectionsSnapshot();   // R1-F12/R2-F07 — rollback marks the view stale so the republish below drops the rejected connection
                _connById.TryRemove(conn.ConnId, out _);
                _approvedConns.TryRemove(conn.ConnId, out _);
                channel.UniNetConnId = 0;
                // R3-F06 — the rollback publishes its own corrected view inside this gate section. No reader publishes, so the
                // rejected connection cannot survive as the published view once this section ends (F12's no-half-attached-residue
                // contract is preserved on the registry, the indices, and the published snapshot alike).
                PublishConnectionsSnapshot();
            }
            // F12 — actually refuse the transport side too (outside the registry gate: the hub's Disconnected event may
            // re-enter DetachConnection, which takes _gate — reentrant Monitor, but transport callbacks never run under
            // the registry lock). The channel is gone from every index, so the re-entrant detach is a no-op.
            if (channel is global::DRPC.Shared.Network.HubBase hub)
            {
                try { hub.Disconnect(); }
                catch { /* admission-reject close noise must not propagate into the accept path */ }
            }
            return 0;
        }

        /// <summary>
        /// Runs the post-approval attach work exactly once (CON-001) in the legacy order: pending scene join,
        /// ownership reassignment, catch-up, then the ClientConnected event. Held while the connection is
        /// unapproved — the wire-7 acceptance re-enters here via the main queue. Queue-order agnostic (a declaration
        /// can land before the attach lambda pumps): the per-connection flag makes re-entry a no-op.
        /// </summary>
        private void RunPostApproval(ServerConnection conn)
        {
            if (conn.Disconnected || conn.PostApprovalRun) return;
            if (!conn.VersionApproved) return;   // held — no game data, no reassignment, no event yet
            conn.PostApprovalRun = true;
            var joinScenes = JoinerSceneSequence();   // SCN-001 + ADR-0057 — the joiner replays the active set (base + additive, plus any in-flight transition)
            if (joinScenes.Count > 0)
            {
                // SCN-002 — hold game data until every ready report: reports are sent AFTER client registration
                // (UniNetManager registers scene objects, then reports), so the catch-up full state always lands on
                // registered objects instead of being silently dropped. Timeout/retry is game responsibility (ADR-0035).
                conn.CatchupHeld = true;   // SCN-002 — the attach tail waits for the ready reports
                foreach (var (scene, mode) in joinScenes)
                {
                    conn.AddPendingScene(scene);   // per-entry generation — later sends never invalidate earlier scenes' reports (r1-1)
                    conn.SceneLoadSent = true;
                    conn.Channel.SendLoadScene(scene, mode);
                }
                return;   // the reassignment/catch-up/ClientConnected tail runs on the LAST ready report (RunPostSceneReady)
            }
            RunPostSceneReady(conn, true);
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

        /// <summary>Reconciles ownership and full state after approval or scene readiness. Only the initial attach
        /// raises ClientConnected; existing participants still need baselines for changes missed during the hold.</summary>
        private void RunPostSceneReady(ServerConnection conn, bool notifyConnected)
        {
            if (conn.Disconnected) return;
            // The current full state supersedes this recipient's queued deltas, not other clients' changes.
            InvalidateDeferredRecipient(null, conn.ConnId);
            ReassignOwnership(conn.ConnId);   // an adoption to THIS connection needs no extra baseline — the catch-up below is its owner-view baseline (OWN-002); adoptions to other connections still get one
            SendCatchup(conn);
            if (notifyConnected)
                RaiseLifecycle(ClientConnected, conn.ConnId);   // after catch-up — spawns raised here never race the catch-up
        }

        /// <summary>Detaches a connection (observed when the hub disconnects).</summary>
        public void DetachConnection(IUniNetSystemChannel channel)
        {
            lock (_gate)
            {
                for (int i = 0; i < _connections.Count; i++)
                {
                    if (ReferenceEquals(_connections[i].Channel, channel))
                    {
                        var conn = _connections[i];
                        conn.Disconnected = true;
                        _approvedConns.TryRemove(conn.ConnId, out _);   // CON-001 — the approval index dies with the connection (unknown → unapproved)
                        _connById.TryRemove(conn.ConnId, out _);   // pre-auth hardening — the dispatch index dies with the connection HERE (same visibility as the _connections removal below; the cleanup lambda runs a queue hop later)
                        _connections.RemoveAt(i);
                        InvalidateConnectionsSnapshot();   // R1-F12/R2-F07 — same visibility as the removal
                        // R3-F06 — the writer publishes (ONE O(C) build at the end of this gate section) instead of leaving the
                        // rebuild to the first reader. It runs BEFORE the cleanup enqueue below, so the queued cleanup
                        // (ReassignOwnership / CheckSceneGate read the snapshot) already sees the departed connection gone.
                        PublishConnectionsSnapshot();
                        bool wasApproved = conn.VersionApproved;   // CON-001 — a never-approved connection never surfaced to the game (no event, no grace session); it owns nothing
                        Action cleanup = () =>
                        {
                            conn.PendingSceneDestroys = null;
                            _viewerPositions.Remove(conn.ConnId);   // P3/P4 cleanup — same main thread as the tick
                            _visible.Remove(conn.ConnId);
                            _everVisible.Remove(conn.ConnId);   // prevents HashSets lingering across reconnects (connIds are monotonically increasing)
                            _gridRelevant.Remove(conn.ConnId);   // clears the P4 grid sets too
                            InvalidateDeferredRecipient(null, conn.ConnId);
                            try
                            {
                                if (wasApproved)
                                    RaiseLifecycle(ClientDisconnected, conn.ConnId);   // before reassignment — the game can identify and handle owned objects
                            }
                            finally
                            {
                                // Always runs regardless of subscriber exceptions — server invariant that keeps dead connections from
                                // staying owners (letting a rethrown exception skip the rest of this lambda would lose OwnerOnly delta receivers)
                                if (wasApproved && conn.IntentionalLeave)
                                {
                                    // REC-002 — a notified voluntary leave discards the grace save (the leaving client burned its
                                    // resume token in ClientStop — a preserved session could never be resumed and would only block
                                    // orphan adoption for the whole grace window); orphans are adopted immediately instead.
                                    // Tombstoning the token (same one-grace-window bound as the sweep) makes a stale wire-10 resume
                                    // report UnknownToken (terminal — no retry armed) instead of a misleading retryable SessionNotFound.
                                    // Empty token = grace identity never issued — nothing to tombstone.
                                    if (!string.IsNullOrEmpty(conn.SessionToken) && SessionGraceSeconds > 0)
                                    {
                                        lock (_gate)   // issuance reads the registry from the transport accept thread (ADR-0041) — same gate arbitrates
                                            _closedResumeTokens[conn.SessionToken] = ((byte)GraceResumeResult.UnknownToken, UniNetTime.LocalClock() + SessionGraceSeconds);
                                    }
                                    ReassignOwnership();
                                }
                                else if (wasApproved && SessionGraceSeconds > 0)
                                    SaveGraceSession(conn.ConnId, conn.SessionToken);
                                else
                                    ReassignOwnership();
                                _playerObjects.Remove(conn.ConnId);   // ADR-0031 — the mapping dies with the connection, AFTER the event (ClientDisconnected handlers can still read GetPlayerObject for custom cleanup — loot drops etc.)
                                _rpcWindows.TryRemove(conn.ConnId, out _);   // ADR-0032 — rate state dies with the connection
                                _systemWireWindows.TryRemove(conn.ConnId, out _);   // pre-auth hardening — system-wire rate state dies with the connection
                                _oversizedRpcDropsByConn.TryRemove(conn.ConnId, out _);   // R1-F22 — per-connection oversized-drop state dies with the connection (an approved client must not grow it by reconnecting)
                                conn.PendingScenes.Clear();   // ADR-0035/0057 — the scene gate readiness dies with the connection (CheckSceneGate skips disconnected)
                                CheckSceneGate();   // departure may complete the gate
                            }
                        };
                        // F12 — a saturated main queue must not orphan this ONE-SHOT cleanup (dead-owner invariant,
                        // player mapping, grace session, lifecycle event). The normal queue keeps FIFO ordering; only a
                        // REJECTED enqueue falls back to the reserved cleanup FIFO, which PumpMain guarantees to drain —
                        // bounded because AttachConnection refuses admission while reserve work remains, not just at the normal cap.
                        if (!UniNetEnvironment.TryQueueOnMain(cleanup))
                            UniNetEnvironment.QueueReservedOnMain(cleanup);
                        return;
                    }
                }
            }
        }

        /// <summary>
        /// List of live connections — an immutable snapshot of the registry. While the registry is unchanged every call returns
        /// the SAME instance (R1-F12: no lock, no allocation on the tick hot path); an attach/detach publishes a new one and the
        /// snapshot a caller already holds is never modified. R2-F07 — the publish is coalesced: N registry changes inside one
        /// gate section cost one O(C) build. R3-F06 — this is a PURE read: the publication belongs to the WRITING side (attach /
        /// admission rollback / detach, each once at the end of its gate section), so a reader — routinely the DRPC dispatch
        /// thread — never pauses on <see cref="_gate"/> to rebuild an O(C) view.
        /// </summary>
        public IReadOnlyList<ServerConnection> SnapshotConnections() => _connectionsSnapshot;

        /// <summary>R2-F07/R3-F06 — marks the published view stale after a registry change (caller holds <see cref="_gate"/>).
        /// The republish is the WRITER's job (<see cref="PublishConnectionsSnapshot"/>, once the change is complete); a reader
        /// never publishes. The mark sits inside the same gate section as the registry change and before any admission/cleanup
        /// work is queued, so the publish that follows it precedes that enqueue and the queued work (the CON-001 post-approval
        /// tail reads through <see cref="SnapshotConnections"/>) observes the state that was current when it was enqueued.</summary>
        private void InvalidateConnectionsSnapshot() => _connectionsSnapshotStale = true;

        /// <summary>R1-F12/R2-F07/R3-F06 — publishes the pending registry state as a new immutable view. Called by the WRITERS
        /// (attach, admission rollback, detach) at the end of their gate section, never by a reader: a reader-side publish moved
        /// the O(C) array build onto whichever thread read first, which is routinely the DRPC dispatch thread. Idempotent and
        /// reentrant (the gate is a reentrant Monitor, so a caller already holding it is fine) and a no-op when nothing changed;
        /// the field is written BEFORE the stale flag clears, so a lock-free reader can never pair a clear flag with the
        /// previous view.</summary>
        private void PublishConnectionsSnapshot()
        {
            lock (_gate)
            {
                if (!_connectionsSnapshotStale) return;
                _connectionsSnapshot = Array.AsReadOnly(_connections.ToArray());
                _connectionsSnapshotStale = false;
            }
        }

        /// <summary>Applies a client's version declaration (ADR-0028 wire 7 — generated server hub) without a game credential.
        /// Kept for public-API compatibility (pre-CON-002 generated hubs and manual callers); the credential reads as empty.</summary>
        public bool OnClientVersionDeclared(long connId, string version)
            => OnClientVersionDeclared(connId, version, string.Empty);

        /// <summary>Applies a client's version declaration with its game credential (CON-002, wire 7 — generated server hub).
        /// Returns whether the declaration itself was accepted; a version mismatch kicks with VersionMismatch (the generated
        /// hub logs the rejection). CON-001: an accepted declaration approves the connection and releases the held attach
        /// work (main queue); a redeclaration by an already-approved connection is idempotent (accepted, nothing re-runs).
        /// CON-002: with a <see cref="ConnectionApprover"/> set, the accepted declaration instead queues the game approval
        /// callback on the main thread — approval (and the held work) waits for its verdict, a false verdict kicks with
        /// ApprovalRejected, and redeclarations while the callback is queued/pending never re-dispatch it.</summary>
        public bool OnClientVersionDeclared(long connId, string version, string credential)
        {
            if (string.IsNullOrEmpty(ExpectedProtocolVersion) || version == ExpectedProtocolVersion)
            {
                if (!string.IsNullOrEmpty(ExpectedProtocolVersion))
                {
                    var declared = FindConnection(connId);   // pre-auth hardening — O(1) index lookup (wire 7 runs per packet, no registry snapshot)
                    if (declared != null && !declared.Disconnected && !declared.VersionApproved && ConnectionApprover == null)
                    {
                        var conn = declared;
                        conn.VersionApproved = true;
                        _approvedConns[conn.ConnId] = 1;   // hot-path index — kept in sync with the approval flag
                        if (IsConnectionGone(conn.ConnId)) _approvedConns.TryRemove(conn.ConnId, out _);   // R2-F03 — the detach ran first: withdraw our own insert
                        if (!UniNetEnvironment.TryQueueOnMain(() => RunPostApproval(conn)))
                        {
                            // F12 — the release work was rejected by a saturated main queue. Revert the approval so the
                            // connection does not stay stuck approved-but-held forever: the declare-timeout sweep now
                            // owns it (kick), and a re-declaration can retry the release (ApprovalRequested is still false).
                            conn.VersionApproved = false;
                            _approvedConns.TryRemove(conn.ConnId, out _);
                            UniNetEnvironment.LogFault(new InvalidOperationException(
                                $"[UniNet] post-approval release for connection {conn.ConnId} was rejected by a saturated main queue — reverting to unapproved; the declare-timeout sweep will kick it."));
                        }   // dispatch thread — held work runs in order on the main queue
                    }
                }
                var approver = ConnectionApprover;
                if (approver != null)
                {
                    ServerConnection target = FindConnection(connId);   // pre-auth hardening — O(1) index lookup
                    // A detached connection has nothing to approve (the callback would no-op); ApprovalRequested makes a
                    // redeclaration while the callback is queued/pending — or after it already approved — an idempotent no-op,
                    // so the game sees exactly one request per connection (the verdict must not be solicited twice).
                    if (target != null && !target.Disconnected && !target.ApprovalRequested && !target.VersionApproved)
                    {
                        target.ApprovalRequested = true;   // dispatch-thread write; read on the main queue and by later declarations
                        if (!UniNetEnvironment.TryQueueOnMain(() => RunApprovalAsync(target, version, credential)))
                            UniNetEnvironment.LogFault(new InvalidOperationException(
                                $"[UniNet] approval callback dispatch for connection {target.ConnId} was rejected by a saturated main queue — the connection stays unapproved and the declare-timeout sweep will kick it."));   // F12 — the request is not re-armed (ApprovalRequested stays true), matching the hung-callback contract
                    }
                }
                // R3-F08 — game data starts flowing with this declaration: report ONCE if the server never received its options.
                return true;
            }
            bool kicked = DisconnectClient(connId, UniNetDisconnectReason.VersionMismatch);
            if (!kicked)
                UniNetEnvironment.LogFault(new InvalidOperationException(
                    $"Version-mismatch kick found no connection {connId} — declaration raced attachment (ADR-0028). The mismatched client may survive this check."));   // surfaced instead of a silent false — the accept callback attaches synchronously so this window is theoretical, but never silent
            return false;
        }

        /// <summary>Runs the CON-002 approval callback on the main thread (invoked via the main queue from the wire-7
        /// handler). The callback is user code: a throw is logged (LogFault) and treated as a rejection — a faulty
        /// validator must not wedge a connection into the held state until the sweep. The await resumes off the main
        /// thread, so the verdict lands back on the main queue (FinishApproval) — main-thread contract for the
        /// post-callback state change, not relying on any SynchronizationContext.</summary>
        private async void RunApprovalAsync(ServerConnection conn, string version, string credential)
        {
            var approver = ConnectionApprover;
            if (approver == null) return;   // approver cleared mid-flight — nothing to consult; the sweep owns the held connection
            bool approved;
            try
            {
                approved = await approver(new UniNetApprovalRequest(conn.ConnId, version, credential)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                UniNetEnvironment.LogFault(ex);   // user-code fault surfaced, not swallowed — then handled like a rejection
                approved = false;
            }
            if (!UniNetEnvironment.TryQueueOnMain(() => FinishApproval(conn, approved)))
                UniNetEnvironment.LogFault(new InvalidOperationException(
                    $"[UniNet] approval verdict for connection {conn.ConnId} was rejected by a saturated main queue — the connection stays unapproved and the declare-timeout sweep will kick it."));
            // F12 — a rejected verdict enqueue is explicit: the connection stays unapproved and ApprovalRequested stays
            // true, which the declare-timeout sweep already owns exactly like a hung callback (CON-002 contract).
        }

        /// <summary>Applies the CON-002 callback verdict (main thread). Approval sets the CON-001 approval state and runs
        /// the held attach work; rejection reuses the existing kick path (notice → close) with ApprovalRejected. Completing
        /// after a detach is a harmless no-op — the connection is already gone from every index.</summary>
        private void FinishApproval(ServerConnection conn, bool approved)
        {
            if (approved)
            {
                if (conn.Disconnected || conn.VersionApproved) return;   // detached mid-callback / already approved (should not happen — ApprovalRequested guards re-entry)
                conn.VersionApproved = true;
                _approvedConns[conn.ConnId] = 1;   // hot-path index — kept in sync with the approval flag
                if (IsConnectionGone(conn.ConnId))
                {
                    _approvedConns.TryRemove(conn.ConnId, out _);   // R2-F03 — the detach ran first: withdraw our own insert
                    return;
                }
                RunPostApproval(conn);   // already on the main thread — direct call keeps the legacy release order
            }
            else
            {
                if (conn.Disconnected) return;   // the client dropped while the callback awaited — nothing to reject
                DisconnectClient(conn.ConnId, UniNetDisconnectReason.ApprovalRejected);   // false here means the connection detached in this queue hop — quiet, expected race
            }
        }

        /// <summary>Whether the connection has declared an accepted protocol version (CON-001) — the generated dispatch gate for game ServerRpcs. O(1) index lookup; unknown and detached connections report unapproved (safe default).</summary>
        public bool IsVersionApproved(long connId) => _approvedConns.ContainsKey(connId);

        /// <summary>Records one game ServerRpc dropped at the approval gate (CON-001) — called by the generated dispatch; <see cref="UnapprovedServerRpcDrops"/> is the only observable (quiet by design, no log flood).</summary>
        public void ReportUnapprovedServerRpc(long connId) => System.Threading.Interlocked.Increment(ref _unapprovedRpcDrops);

        private long _unapprovedRpcDrops;

        /// <summary>Total game ServerRpc calls dropped because the sender never declared an accepted protocol version (CON-001; all connections, since server start).</summary>
        public long UnapprovedServerRpcDrops => System.Threading.Interlocked.Read(ref _unapprovedRpcDrops);

        /// <summary>Records one SYSTEM wire message dropped for being malformed (unparsable, oversized, or with unconsumed
        /// trailing bytes) — called by the generated system handlers. Pre-auth hardening: those paths must stay quiet (a
        /// per-message log would hand an unauthenticated attacker a console-flooding lever), so <see cref="MalformedSystemWireDrops"/> is
        /// the ONLY observable for the drop.</summary>
        public void ReportMalformedSystemWire() => System.Threading.Interlocked.Increment(ref _malformedSystemWireDrops);

        /// <summary>Total system-wire messages dropped as malformed/oversized (pre-auth hardening; all connections, since server start) — the only observable for those quiet drops.</summary>
        public long MalformedSystemWireDrops => System.Threading.Interlocked.Read(ref _malformedSystemWireDrops);

        /// <summary>Records one SYSTEM wire message dropped because the sender was never approved — called by the generated
        /// wire-12 (scene loaded) handler before queueing. A scene report from an unapproved connection can do no useful work
        /// (it owns nothing, receives no data) and would only feed the main queue, so the drop is quiet and
        /// <see cref="UnapprovedSystemWireDrops"/> is the ONLY observable.</summary>
        public void ReportUnapprovedSystemWire() => System.Threading.Interlocked.Increment(ref _unapprovedSystemWireDrops);

        /// <summary>Total system-wire messages dropped at the pre-auth approval gate (all connections, since server start) — the only observable for those quiet drops.</summary>
        public long UnapprovedSystemWireDrops => System.Threading.Interlocked.Read(ref _unapprovedSystemWireDrops);

        // REC-002 — voluntary-leave notices (wire 15) applied to live connections. Quiet observability like
        // _unapprovedRpcDrops: a notice that loses the detach race is counted only by its absence here.
        private long _intentionalLeaves;

        /// <summary>Records a voluntary-leave notice for one connection (REC-002 wire 15 — called by the generated
        /// dispatch on the network thread). Sets <see cref="ServerConnection.IntentionalLeave"/>, so the detach path
        /// skips the grace save for this departure — the client burned its resume token in ClientStop, so a preserved
        /// session could never be resumed and would only block orphan adoption for the whole grace window. Best
        /// effort by contract: a notice for an unknown/already-detached connection is ignored (the departure keeps
        /// the legacy grace behavior). Runtime dispatch point — not intended for direct game calls.</summary>
        public void OnIntentionalLeave(long connId)
        {
            foreach (var conn in SnapshotConnections())
                if (conn.ConnId == connId && !conn.Disconnected)
                {
                    conn.IntentionalLeave = true;
                    System.Threading.Interlocked.Increment(ref _intentionalLeaves);
                    return;
                }
        }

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

        /// <summary>
        /// Kicks connections that are still unapproved within VersionDeclareTimeoutMs — VersionMismatch notice then close,
        /// reusing the existing kick path. Unapproved means: never declared an accepted protocol version (CON-001) or
        /// still inside the pending CON-002 approval callback (the budget covers the whole declaration+approval flow —
        /// a hung callback is swept exactly like an undeclared connection, UE PreLoginAsync's hang warning has the same
        /// rationale). Call from the driver tick alongside SweepGraceSessions; the time argument shares
        /// UniNetTime.LocalClock's domain (the attach reading).
        /// </summary>
        public void SweepUnapprovedConnections(double time)
        {
            if (VersionDeclareTimeoutMs <= 0) return;
            if (string.IsNullOrEmpty(ExpectedProtocolVersion) && ConnectionApprover == null) return;   // nothing can hold a connection unapproved — the sweep would only see approved connections
            double timeout = VersionDeclareTimeoutMs / 1000.0;
            foreach (var conn in SnapshotConnections())
            {
                if (conn.Disconnected || conn.VersionApproved) continue;
                if (double.IsNaN(conn.AttachedAtClock)) continue;   // Welcome not yet dispatched — the timeout window has not started (thread-safe stamping, CON-001)
                if (time - conn.AttachedAtClock > timeout)
                    DisconnectClient(conn.ConnId, UniNetDisconnectReason.VersionMismatch);
            }
        }

        /// <summary>Applies a client's RTT report from its ping probe (ADR-0029 wire 8 — client-measured EMA, piggybacked on each ping).</summary>
        public void OnClientRttReported(long connId, double rttMs)
        {
            if (!(rttMs >= 0 && rttMs < 1e6)) return;   // trust-boundary clamp — drop NaN/negative/absurd client reports (observational data, keep it clean)
            if (_connById.TryGetValue(connId, out var conn) && !conn.Disconnected)   // pre-auth hardening — O(1) index lookup (wire 8 runs per probe, no registry snapshot/copy)
                conn.RttMs = rttMs;
        }

        /// <summary>
        /// Rate-limit gate for one ServerRpc call (ADR-0032) — called by the generated dispatch on the dispatch thread.
        /// Fixed 1-second window per connection; over-limit calls are refused and counted (RateLimitedServerRpcDrops).
        /// Runtime enforcement point — not intended for direct game calls.
        /// </summary>
        public bool AllowsServerRpc(long connId)
        {
            int limit = ServerRpcRateLimitPerSecond;
            if (limit <= 0) return true;
            double now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;   // thread-safe clock — dispatch thread, Unity clocks are main-thread only
            if (IsConnectionGone(connId)) return true;   // R2-F03 — never (re)create a detached connection's window: the id is never reused, so the entry would outlive the connection forever
            var w = _rpcWindows.GetOrAdd(connId, static _ => new RpcRateWindow());
            if (IsConnectionGone(connId)) { _rpcWindows.TryRemove(connId, out _); return true; }   // the cleanup ran first: withdraw our own insert
            lock (w)
            {
                if (now - w.WindowStart >= 1.0)
                {
                    w.WindowStart = now;
                    w.Count = 0;
                }
                if (w.Count >= limit)
                {
                    w.Drops++;
                    System.Threading.Interlocked.Increment(ref _rateLimitedDrops);
                    return false;
                }
                w.Count++;
                return true;
            }
        }

        /// <summary>Total ServerRpc calls dropped by the rate limit (ADR-0032; all connections, since server start).</summary>
        public long RateLimitedServerRpcDrops => System.Threading.Interlocked.Read(ref _rateLimitedDrops);

        /// <summary>Rate-limited ServerRpc drops for one connection (ADR-0032; 0 for unknown/never-limited connections).</summary>
        public long GetRateLimitedServerRpcDrops(long connId)
        {
            if (!_rpcWindows.TryGetValue(connId, out var w)) return 0;
            lock (w) return w.Drops;   // consistent with the write side — no torn 64-bit read on 32-bit runtimes
        }

        /// <summary>
        /// S1 (audit R1-F22) — records one game ServerRpc dropped for exceeding <see cref="MaxServerRpcPayloadBytes"/>,
        /// called by the generated server dispatch BEFORE parsing. Quiet by design (an approved client could otherwise
        /// drive one log per oversized packet): <see cref="OversizedServerRpcDrops"/> and the per-connection
        /// <see cref="GetOversizedServerRpcDrops"/> are the ONLY observables. Its own counter/dictionary — deliberately not
        /// shared with the rate-limit drops or the rejection-log throttle, so each signal stays readable on its own.
        /// R2-F03 (audit) — the per-connection entry is removed by the MAIN-thread detach cleanup while this runs on the
        /// DISPATCH thread, so per-connection state is only recorded for a connection that is still live, and the liveness is
        /// re-checked AFTER the insert: a packet racing the cleanup either skips the insert or removes what it just inserted,
        /// instead of resurrecting an entry for a dead connId that GetOrAdd would then keep for the life of the server
        /// (connIds are never reused). The GLOBAL counter above is unconditional and stays exact — only the per-connection
        /// breakdown is skipped for departed connections.
        /// Runtime enforcement point — not intended for direct game calls.
        /// </summary>
        public void ReportOversizedServerRpc(long connId)
        {
            System.Threading.Interlocked.Increment(ref _oversizedServerRpcDrops);
            if (IsConnectionGone(connId)) return;   // R2-F03 — already detached/rolled back: never re-insert its per-connection state
            var c = _oversizedRpcDropsByConn.GetOrAdd(connId, static _ => new RpcDropCounter());
            lock (c) c.Drops++;
            if (IsConnectionGone(connId))
                _oversizedRpcDropsByConn.TryRemove(connId, out _);   // R2-F03 — the cleanup ran first: withdraw our own insert
        }

        /// <summary>
        /// R2-F03 — whether a connId's per-connection diagnostic state must no longer be created: a connection this server
        /// already issued and that is now detached or rolled back. connIds are monotonically increasing and never reused, so
        /// "issued but absent from the live index" is terminal. Never-issued ids (synthetic ids used by diagnostics/tests)
        /// are NOT gone — they keep the legacy accounting, which is why this is not a plain <c>_connById</c> miss check.
        /// Liveness here is the same unsynchronized <c>Disconnected</c> read the other dispatch hot paths use (wire 7/8): a
        /// stale <c>false</c> can only mean the detach has not published yet — and the post-insert re-check in
        /// <see cref="ReportOversizedServerRpc"/> withdraws the entry in that case.
        /// </summary>
        private bool IsConnectionGone(long connId)
        {
            if (_connById.TryGetValue(connId, out var live)) return live.Disconnected;
            return connId < System.Threading.Interlocked.Read(ref _nextConnId);   // inside the issued range but no longer indexed → detached/rolled back
        }

        /// <summary>Total game ServerRpc calls dropped for exceeding <see cref="MaxServerRpcPayloadBytes"/> (all connections, since server start).</summary>
        public long OversizedServerRpcDrops => System.Threading.Interlocked.Read(ref _oversizedServerRpcDrops);

        /// <summary>Oversized game ServerRpc drops for one connection (0 for unknown/never-dropped connections).</summary>
        public long GetOversizedServerRpcDrops(long connId)
        {
            if (!_oversizedRpcDropsByConn.TryGetValue(connId, out var c)) return 0;
            lock (c) return c.Drops;   // consistent with the write side — no torn 64-bit read on 32-bit runtimes
        }

        /// <summary>
        /// S2 (audit R1-F23) / R2-F04 / R3-F07 — the ONE call every malformed game ServerRpc drop goes through: counts the drop
        /// and returns whether it should also be logged. Called by the generated server dispatch from its parse catch (and from
        /// the shared wrapper's null-frame guard, which previously counted without ever being able to log).
        ///
        /// Quiet by design: the old behavior logged a full stack trace PER PACKET, which an approved-but-malicious client could
        /// drive at will, so the count is unconditional and exact while the log decision is throttled — own sender set, own
        /// 5-second window, own 8192-sender cap, monotonic clock (deliberately NOT shared with <see cref="ReportServerRpcRejection"/>
        /// or <see cref="ReportRateLimitDrop"/>: a shared set made one kind of attack silence the other's log). The CAUSE
        /// (<paramref name="reason"/>, the exception type name the generated dispatch passes from its parse catch) is part of the
        /// sender key, so a serialization mismatch (say <c>InvalidDataException</c>) and hostile garbage
        /// (<c>IndexOutOfRangeException</c>/<c>ArgumentException</c>) each get their own first log per sender instead of one
        /// silencing the other. Core keeps its no-logging contract — this only decides; the generated call site writes the
        /// warning when the return value is true (first drop per sender+cause, then at most one global log per 5 seconds).
        ///
        /// R3-F07 — counting and deciding are ONE call on purpose: as two separate calls (the old
        /// <c>ReportMalformedServerRpc(long)</c> plus a static <c>ShouldLogMalformedServerRpc</c>) a new drop path could keep the
        /// counter and silently lose the throttle bookkeeping (or vice versa) with nothing to catch it.
        /// <paramref name="connId"/> identifies the sender for the throttle key; the drop counts globally, since the malformed
        /// signal is diagnostic rather than per-attacker accounting.
        /// Runtime enforcement point — not intended for direct game calls.
        /// </summary>
        public bool ReportMalformedServerRpc(long connId, string? reason)
        {
            System.Threading.Interlocked.Increment(ref _malformedServerRpcDrops);   // every drop, unconditionally
            return ShouldLog(_malformedServerRpcLoggedSenders, ref _lastMalformedServerRpcLogTicks, (connId, reason ?? string.Empty));
        }

        /// <summary>Total game ServerRpc calls dropped as malformed/unparsable (all connections, since server start) — exact for every drop; the throttled log decision is the return value of <see cref="ReportMalformedServerRpc"/>.</summary>
        public long MalformedServerRpcDrops => System.Threading.Interlocked.Read(ref _malformedServerRpcDrops);

        /// <summary>
        /// Rate-limit gate for one SYSTEM wire message (wires 7/8/10/12/15) — called by the generated system handlers on
        /// entry, after the traffic counters and before any parsing. Fixed 1-second window per connection, same shape as
        /// <see cref="AllowsServerRpc"/>; over-limit messages are refused and counted (<see cref="SystemWireDrops"/>).
        /// The wires bypass the CON-001 approval gate by design (the handshake must survive it), so this per-connection cap
        /// is what keeps an unauthenticated peer from driving unbounded parse/dispatch work.
        /// <see cref="SystemWireRateLimitPerSecond"/> = 0 disables the gate entirely.
        /// Runtime enforcement point — not intended for direct game calls.
        /// </summary>
        public bool AllowsSystemWire(long connId)
        {
            int limit = SystemWireRateLimitPerSecond;
            if (limit <= 0) return true;
            double now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;   // thread-safe clock — dispatch thread, Unity clocks are main-thread only
            if (IsConnectionGone(connId)) return true;   // R2-F03 — same as AllowsServerRpc: a dead connection's window must not be re-inserted
            var w = _systemWireWindows.GetOrAdd(connId, static _ => new RpcRateWindow());
            if (IsConnectionGone(connId)) { _systemWireWindows.TryRemove(connId, out _); return true; }   // the cleanup ran first: withdraw our own insert
            lock (w)
            {
                if (now - w.WindowStart >= 1.0)
                {
                    w.WindowStart = now;
                    w.Count = 0;
                }
                if (w.Count >= limit)
                {
                    w.Drops++;
                    System.Threading.Interlocked.Increment(ref _systemWireDrops);
                    return false;
                }
                w.Count++;
                return true;
            }
        }

        /// <summary>Total system-wire messages dropped by the pre-auth rate limit (wires 7/8/10/12/15; all connections, since server start).</summary>
        public long SystemWireDrops => System.Threading.Interlocked.Read(ref _systemWireDrops);

        /// <summary>System-wire rate-limit drops for one connection (0 for unknown/never-limited connections).</summary>
        public long GetSystemWireDrops(long connId)
        {
            if (!_systemWireWindows.TryGetValue(connId, out var w)) return 0;
            lock (w) return w.Drops;   // consistent with the write side — no torn 64-bit read on 32-bit runtimes
        }

        /// <summary>Test hook — rewinds one connection's system-wire window so the fixed 1-second rollover can be exercised without a sleep (internal test-only style, same as the rejection-log seams).</summary>
        internal void AgeSystemWireWindowForTests(long connId, double seconds)
        {
            if (!_systemWireWindows.TryGetValue(connId, out var w)) return;
            lock (w) w.WindowStart -= seconds;
        }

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

        /// <summary>
        /// Declares a connection's player object (ADR-0031, main thread) — the game-owned connId↔netId mapping behind
        /// GetPlayerObject/GetPlayerConnection. Register at avatar spawn; the mapping clears automatically when the
        /// connection detaches. Declarative: a SetOwner ownership transfer does NOT move the mapping.
        /// </summary>
        public void SetPlayerObject(long connId, ulong netId)
        {
            if (netId == 0)
                _playerObjects.Remove(connId);
            else
                _playerObjects[connId] = netId;
        }

        /// <summary>Removes a connection's player-object declaration (ADR-0031, main thread).</summary>
        public void ClearPlayerObject(long connId) => _playerObjects.Remove(connId);

        /// <summary>The connection's declared player object — 0 when none (ADR-0031).</summary>
        public ulong GetPlayerObject(long connId)
            => _playerObjects.TryGetValue(connId, out var netId) ? netId : 0;

        /// <summary>The connection that declared this object as its player object — 0 when none (ADR-0031; linear scan).</summary>
        public long GetPlayerConnection(ulong netId)
        {
            foreach (var kv in _playerObjects)
                if (kv.Value == netId) return kv.Key;
            return 0;
        }

        /// <summary>
        /// Tells every client to load a scene (ADR-0035, wire 11) — the server must load its own copy itself (game responsibility — this method only broadcasts and gates). Ready tracking
        /// begins immediately: <see cref="AllClientsSceneLoaded"/> fires once every live connection reports loaded (wire 12).
        /// The Unity layer loads via SceneManager; this Core method broadcasts and tracks (main thread).
        /// </summary>
        /// <summary>Tells every client to load a scene (ADR-0035, wire 11) — the server must load its own copy itself (game responsibility —
        /// RegisterAllToServer picks it up on load, and catch-up baselines land on registered objects).</summary>
        public void LoadScene(string sceneName) => StartSceneTransition(sceneName, SceneLoadMode.Replace);

        /// <summary>
        /// ADR-0057 — tells every client to load a scene ADDITIVELY (wire 11, mode 1). Existing objects are untouched;
        /// game data is held per connection until the ready report (SCN-002 semantics), then a catch-up baseline covers
        /// the new scene's objects. The server loads its own copy itself (game responsibility, same contract as Replace).
        /// One transition at a time — throws while another is in flight (await AllClientsSceneLoaded, then transition again).
        /// Throws for a scene that is already active.
        /// </summary>
        public void LoadSceneAdditive(string sceneName) => StartSceneTransition(sceneName, SceneLoadMode.Additive);

        /// <summary>
        /// ADR-0057 — tells every client to UNLOAD a previously loaded additive scene (wire 11, mode 2). The server first
        /// destroys that scene's registered scene objects (the destroys are propagated before the unload command on the
        /// same reliable stream), then clients unload locally. The server unloads its own copy itself (game responsibility).
        /// Only additive scenes can be unloaded — replacing the base scene is LoadScene. Throws while another transition is in flight.
        /// </summary>
        public void UnloadScene(string sceneName) => StartSceneTransition(sceneName, SceneLoadMode.Unload);

        /// <summary>Transition core (main thread) — one in-flight transition, per-connection pending-scene tracking, SCN-003 generation guard.</summary>
        private void StartSceneTransition(string sceneName, SceneLoadMode mode)
        {
            if (string.IsNullOrEmpty(sceneName)) throw new ArgumentNullException(nameof(sceneName));
            if (_pendingScene != null)
                throw new InvalidOperationException($"[UniNet] another scene transition is in flight ('{_pendingScene}') — await AllClientsSceneLoaded before starting '{sceneName}' (ADR-0057)");
            if (mode == SceneLoadMode.Additive && IsActiveScene(sceneName))
                throw new ArgumentException($"[UniNet] scene '{sceneName}' is already active (ADR-0057)", nameof(sceneName));
            if (mode == SceneLoadMode.Unload && !_additiveScenes.Contains(sceneName))
                throw new ArgumentException($"[UniNet] scene '{sceneName}' is not a loaded additive scene — only additive scenes can be unloaded (ADR-0057)", nameof(sceneName));

            if (mode == SceneLoadMode.Unload)
                DestroySceneObjects(sceneName);   // destroys propagate BEFORE the unload command — same reliable stream, ordered per connection

            _pendingScene = sceneName;
            _pendingSceneMode = mode;
            foreach (var conn in SnapshotConnections())
            {
                System.Threading.Interlocked.Increment(ref conn.SceneLoadGeneration);
                conn.SceneLoadSent = false;   // SCN-003 — reports predating THIS transition's wire 11 are stale (same-name re-transition guard)
                if (conn.Disconnected || !conn.WelcomeSent || !conn.VersionApproved || !conn.PostApprovalRun) continue;   // the pending approval tail delivers this transition exactly once
                if (mode == SceneLoadMode.Replace)
                    conn.PendingScenes.Clear();   // r1-1 — a Replace supersedes THIS connection's awaited set too: the old scenes never load (or report) after the world is replaced — leaving them pending would strand the gate forever
                conn.AddPendingScene(sceneName);   // SCN-002 + r1-1 per-entry generation — hold game data until the ready report
                conn.SceneLoadSent = true;
                conn.Channel.SendLoadScene(sceneName, mode);   // wire 11
            }
        }

        /// <summary>Whether the scene is part of the active set (base or completed additive, excluding an in-flight transition).</summary>
        private bool IsActiveScene(string sceneName)
            => sceneName == _currentScene || _additiveScenes.Contains(sceneName);

        /// <summary>ADR-0057 — destroys every REGISTERED scene object of one scene (unload path). Dynamic objects are not scene-tagged; games destroy their dynamics before unloading.</summary>
        private void DestroySceneObjects(string sceneName)
        {
            List<ulong>? victims = null;
            foreach (var (netId, entry) in SnapshotObjects())
                if (entry.SceneName == sceneName)
                    (victims ??= new List<ulong>()).Add(netId);
            if (victims == null) return;
            foreach (var netId in victims)
                DestroyObject(netId);   // registry removal + destroy propagation to every connection
        }

        /// <summary>Applies a client's scene-loaded report (ADR-0035, wire 12). Convenience overload for legacy generated
        /// handlers and manual reports — it captures the generation at call time; the current generated handler instead
        /// captures at dispatch receipt and calls the three-argument overload directly. SCN-002: the report releases the
        /// game-data hold (the client registers scene objects BEFORE reporting, so catch-up full state lands on registered
        /// objects). SCN-003 rejects reports arriving before this connection's current wire 11 send. An already-sent old
        /// same-scene report arriving after that send is indistinguishable without wire tokens.</summary>
        public void OnClientSceneLoaded(long connId, string sceneName)
            => OnClientSceneLoaded(connId, sceneName, CaptureSceneLoadGeneration(connId));

        /// <summary>Captures the connection's local scene-load generation at wire-12 dispatch receipt, before parsing or
        /// main-thread queueing. Pass it to the three-argument OnClientSceneLoaded overload. Thread-safe; no wire token.</summary>
        public long CaptureSceneLoadGeneration(long connId)
        {
            // Pre-auth hardening — O(1) index lookup instead of a registry-lock scan: wire 12 runs per report, so a
            // packet-rate attacker must not serialise the main thread's registry lock. A detached connection reports -1.
            return _connById.TryGetValue(connId, out var conn) && !conn.Disconnected
                ? System.Threading.Interlocked.Read(ref conn.SceneLoadGeneration)
                : -1;
        }

        /// <summary>Processes a queued scene-ready report on the main thread using its dispatch-receipt generation.
        /// ADR-0057 — the report must name a scene this connection is still awaiting (multi-scene joiner sequences drain one
        /// report at a time; only the LAST one releases the hold and runs the attach tail). r1-1 — staleness is judged PER ENTRY:
        /// a report dispatched BEFORE its scene's wire-11 send (captured generation &lt; the entry's stamped generation) is stale;
        /// later sibling sends bump the connection scalar but never invalidate an earlier scene's valid report (the tokenless
        /// same-name ambiguity — an old report dispatched AFTER a newer send — remains the accepted ADR-0045 limitation).</summary>
        public void OnClientSceneLoaded(long connId, string sceneName, long receivedGeneration)
        {
            var conn = FindConnection(connId);
            if (conn == null || conn.Disconnected || !conn.VersionApproved) return;
            if (!conn.SceneLoadSent) return;
            int idx = conn.IndexOfPendingScene(sceneName);
            if (idx < 0) return;   // not awaited by this connection — stale or unknown report
            var consumed = conn.PendingScenes[idx];
            if (receivedGeneration < consumed.Gen) return;   // dispatched before that scene's wire-11 send — SCN-003 per-entry guard
            conn.PendingScenes.RemoveAt(idx);
            bool released = false;
            try
            {
                if (conn.PendingScenes.Count == 0)
                {
                    DrainPendingSceneDestroys(conn);   // keep the hold until every pending destroy has succeeded
                    conn.SceneLoadSent = false;
                    bool notifyConnected = conn.CatchupHeld;
                    conn.CatchupHeld = false;
                    released = true;   // r1-2 — the report is consumed HERE (original invariant): a subscriber fault during the release tail must not restore the pending entry — the client will not re-report
                    RunPostSceneReady(conn, notifyConnected);   // existing participants also missed ownership notices and state while held
                }
                else
                    released = true;   // mid-sequence — the hold stays, nothing to restore
            }
            finally
            {
                if (!released)
                {
                    conn.PendingScenes.Add(consumed);   // restore — only a THROWING DRAIN consumes nothing (r1-2: notify faults no longer reach here)
                    conn.SceneLoadSent = true;
                }
                CheckSceneGate();   // gate evaluation always runs — a throwing drain must not strand the last valid report either
            }
        }

        private void DrainPendingSceneDestroys(ServerConnection conn)
        {
            var destroys = conn.PendingSceneDestroys;
            if (destroys == null) return;
            var ids = new ulong[destroys.Count];
            destroys.CopyTo(ids);
            foreach (ulong netId in ids)
            {
                // Re-registration replaces the old lifetime; catch-up owns its current baseline.
                if (GetEntry(netId) == null) conn.Channel.SendDestroy(netId);
                destroys.Remove(netId);   // a throwing send retains this and all remaining IDs for the next valid report
            }
            conn.PendingSceneDestroys = null;
        }

        /// <summary>The pending scene identifier (null when no transition is in progress — ADR-0035/0057).</summary>
        public string? PendingScene => _pendingScene;

        /// <summary>The kind of the in-flight transition (meaningful only while <see cref="PendingScene"/> is non-null — ADR-0057).</summary>
        public SceneLoadMode PendingSceneMode => _pendingSceneMode;

        /// <summary>Completed additive scenes in load order (ADR-0057) — read-only view.</summary>
        public IReadOnlyList<string> AdditiveScenes => _additiveScenes;

        /// <summary>Whether a specific connection has reported every scene it was sent (ADR-0035; ADR-0057 generalizes to the
        /// multi-scene pending set — true once the connection's PendingScenes drain; false while any hold remains).</summary>
        public bool IsClientSceneReady(long connId)
        {
            var conn = FindConnection(connId);
            return conn != null && !conn.Disconnected && conn.VersionApproved && conn.PendingScenes.Count == 0;
        }

        /// <summary>Fires AllClientsSceneLoaded when every live connection has drained its pending scenes (ADR-0035/0057, main thread).
        /// The pending scene is cleared BEFORE the raise, so the transition completes (and the gate state advances) whatever a
        /// subscriber does; subscriber faults never escape this method — see <see cref="RaiseAllClientsSceneLoaded"/>.</summary>
        private void CheckSceneGate()
        {
            if (_pendingScene == null) return;
            foreach (var conn in SnapshotConnections())
                if (!conn.Disconnected && conn.VersionApproved && conn.PendingScenes.Count > 0) return;   // someone not ready — undeclared connections cannot report (CON-001); scene-held connections report after loading (SCN-002)
            var scene = _pendingScene;
            var mode = _pendingSceneMode;
            _pendingScene = null;
            if (mode == SceneLoadMode.Replace)
            {
                _currentScene = scene;   // SCN-001 — post-completion joiners receive this scene
                _additiveScenes.Clear();   // ADR-0057 — Replace supersedes the whole additive set
            }
            else if (mode == SceneLoadMode.Additive)
            {
                if (!_additiveScenes.Contains(scene!)) _additiveScenes.Add(scene!);
            }
            else
                _additiveScenes.Remove(scene!);
            RaiseAllClientsSceneLoaded(scene!);
        }

        /// <summary>Saves a grace session for a disconnecting connection (ADR-0034, main thread). An empty token (never issued —
        /// inactive grace) skips the session and reassigns ownership immediately instead of preserving a session nothing can resume.</summary>
        private void SaveGraceSession(long connId, string sessionToken)
        {
            var token = sessionToken;
            if (string.IsNullOrEmpty(token)) { ReassignOwnership(); return; }

            var owned = new List<ulong>();
            foreach (var (netId, entry) in SnapshotObjects())
                if (entry.OwnerConnId == connId)
                    owned.Add(netId);
            var playerObj = _playerObjects.TryGetValue(connId, out var po) ? po : 0;

            lock (_gate)   // issuance reads the registry from the transport accept thread (ADR-0041) — same gate arbitrates
            {
                _graceSessions[token] = new GraceSession
                {
                    Token = token,
                    OldConnId = connId,
                    ExpiresAt = UniNetTime.LocalClock() + SessionGraceSeconds,
                    OwnedNetIds = owned,
                    PlayerObjectNetId = playerObj,
                };
            }
        }

        /// <summary>
        /// Reattaches a grace session to a new connection (ADR-0034, main thread — called by the generated resume handler).
        /// Returns true only when the token matched a live, unexpired session AND newConnId is a current live connection;
        /// ownership is then transferred. A wrong, guessed, expired, or unissued token — or an unknown/dead newConnId —
        /// returns false WITHOUT consuming the session, so a probing attacker can never burn a victim's grace window
        /// (ADR-0041). Expired sessions are left for SweepGraceSessions, which also reassigns their orphans.
        /// </summary>
        public GraceResumeResult ResumeSession(string token, long newConnId)
        {
            GraceResumeResult result;
            double retryableMs = 0;
            GraceSession session = null;
            if (string.IsNullOrEmpty(token))
            {
                result = GraceResumeResult.UnknownToken;   // nothing presented — cannot match any issued token (defensive; the handler never sends an empty token)
            }
            else
            {
                lock (_gate)
                {
                    if (!_graceSessions.TryGetValue(token, out var found))
                    {
                        // tombstones only exist for tokens REMOVED from _graceSessions — check them HERE, first:
                        // consumed (UnknownToken) and swept-expired (Expired) report exactly, never as a retryable NotFound
                        if (_closedResumeTokens.TryGetValue(token, out var closed))
                            result = (GraceResumeResult)closed.Reason;   // exact terminal outcome — NOT retryable
                        else
                        {
                            result = GraceResumeResult.SessionNotFound;   // detach race (not saved yet) or a bogus token — indistinguishable server-side
                            retryableMs = SessionGraceSeconds > 0 ? SessionGraceSeconds * 1000.0 : 0;   // the grace window may still save it — retry until then (REC-001); with grace off nothing can appear
                        }
                    }
                    else if (UniNetTime.LocalClock() > found.ExpiresAt)
                    {
                        result = GraceResumeResult.Expired;   // expired — sweep owns removal+reassignment (terminal)
                    }
                    else if (!IsLiveConnection(newConnId))
                    {
                        result = GraceResumeResult.UnknownToken;   // invalid/dead new connId — session survives for the genuine reconnect (terminal for this attempt)
                    }
                    else
                    {
                        _graceSessions.Remove(token);   // consumed only on the verified success path
                        _closedResumeTokens[token] = ((byte)GraceResumeResult.UnknownToken, found.ExpiresAt);   // the double-consume loser learns its outcome exactly
                        session = found;
                        result = GraceResumeResult.Reattached;
                    }
                }
            }
            if (session != null)
            {
                foreach (var netId in session.OwnedNetIds)
                {
                    var entry = GetEntry(netId);
                    if (entry == null) continue;
                    long previousOwner = entry.OwnerConnId;
                    entry.OwnerConnId = newConnId;
                    foreach (var conn in SnapshotConnections())
                        if (!conn.Disconnected && conn.VersionApproved && !conn.AwaitingSceneReady)
                        {
                            conn.Channel.SendOwnerUpdate(netId, newConnId);   // CON-001 — undeclared connections receive the baseline at approval instead; SCN-002 — scene-held at ready report
                            // OWN-002 — same conditional-field baseline as SetOwner: the pre-drop catch-up showed the
                            // reattached client the Others view only (the owner was still the dead connId back then)
                            if (conn.ConnId == newConnId)
                                SendOwnershipBaseline(conn, netId, entry, isOwner: true);
                            else if (previousOwner != 0 && conn.ConnId == previousOwner)
                                SendOwnershipBaseline(conn, netId, entry, isOwner: false);   // fires only when grace let the object move to another live connection meanwhile
                        }
                }
                if (session.PlayerObjectNetId != 0)
                    _playerObjects[newConnId] = session.PlayerObjectNetId;
            }
            // REC-001 wire 14 — every terminal outcome reports to the requesting connection (default no-op on test channels;
            // failures consumed nothing, SEC-001 intact)
            ServerConnection requester = FindConnection(newConnId);
            requester?.Channel.SendResumeResult(result == GraceResumeResult.Reattached, (byte)result, retryableMs);
            return result;
        }

        private ServerConnection FindConnection(long connId)
        {
            // Pre-auth hardening — single index path (no lock, no copy, no fallback scan: a fallback would reintroduce the
            // registry-lock contention this index exists to remove). Detached/unknown connIds return null.
            return _connById.TryGetValue(connId, out var conn) ? conn : null;
        }

        private bool IsLiveConnection(long connId)
        {
            lock (_gate)
            {
                for (int i = 0; i < _connections.Count; i++)
                    if (_connections[i].ConnId == connId && !_connections[i].Disconnected) return true;
                return false;
            }
        }

        /// <summary>Sweeps expired grace sessions (ADR-0034 — call from the tick; expiry releases objects to reassignment).</summary>
        public void SweepGraceSessions(double time)
        {
            if (time < _nextGraceSweep) return;
            _nextGraceSweep = time + 0.5;
            bool reassign = false;   // set under the lock, executed after it: owner updates serialize + send, which must not
                                     // happen while the registry gate is held (IsOwner/GetOwner/dispatch all take it)
            lock (_gate)
            {
                // REC-001 — prune tombstones past their original expiry (bounded memory: at most one grace window of closed tokens).
                // R3-F01 — this MUST stay ABOVE the no-grace-session early return: tombstones are written by the voluntary-leave
                // path (which deliberately saves NO grace session) and by reattach consumption, so keying the prune to a
                // non-empty _graceSessions made it unreachable the moment the last session expired — one permanent tombstone per
                // connect→leave→reconnect cycle (remote-driven, unbounded). Pruning FIRST is order-equivalent: the expiry block
                // below stamps fresh tombstones with a sweep-time window (time + SessionGraceSeconds), which this rule never deletes.
                List<string>? spent = null;
                foreach (var kv in _closedResumeTokens)
                    if (time > kv.Value.ExpiresAt)
                        (spent ??= new List<string>()).Add(kv.Key);
                if (spent != null)
                    foreach (var tk in spent) _closedResumeTokens.Remove(tk);

                if (_graceSessions.Count == 0) return;
                List<string>? expired = null;
                foreach (var kv in _graceSessions)
                    if (time > kv.Value.ExpiresAt)
                        (expired ??= new List<string>()).Add(kv.Key);
                if (expired != null)
                {
                    foreach (var tk in expired)
                    {
                        _graceSessions.Remove(tk);
                        // swept tombstones use a sweep-time-based window — the ORIGINAL expiry is already in the past,
                        // so the same sweep's prune step would delete the tombstone instantly (zero lifetime).
                        // time + SessionGraceSeconds keeps the one-grace-window bound from the sweep moment.
                        double tombstoneUntil = time + SessionGraceSeconds;
                        _closedResumeTokens[tk] = ((byte)GraceResumeResult.Expired, tombstoneUntil);   // REC-001 — a late resume for a swept session reports Expired exactly, not a retryable NotFound
                    }
                    reassign = true;   // R14 — never send under _gate: the sweep only collects, the reassignment runs outside
                }
            }
            if (reassign) ReassignOwnership();
        }


        /// <summary>Whether a connId is held by an active grace session (ADR-0034 — ReassignOwnership skips these).</summary>
        private bool IsInGraceSession(long connId)
        {
            lock (_gate)
            {
                foreach (var kv in _graceSessions)
                    if (kv.Value.OldConnId == connId) return true;
                return false;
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

        /// <summary>
        /// NETWORK-side destroy of every DYNAMIC object owned by the connection (ADR-0031, main thread) — server
        /// deregistration + destroy wire + visibility cleanup, precise from server entries (no scene scans). Does NOT
        /// destroy the local GameObject (Core is engine-free) — in Unity use UniNetManager.DestroyObjectsOwnedBy,
        /// which delegates here AND destroys the local instances. Scene objects are untouched (level furniture; their
        /// ownership falls to the reassignment policy). Returns the number destroyed on the wire.
        /// </summary>
        public int DestroyObjectsOwnedBy(long connId)
        {
            int destroyed = 0;
            foreach (var (netId, entry) in SnapshotObjects())
            {
                if (entry.IsDynamic && entry.OwnerConnId == connId && DestroyObject(netId))
                    destroyed++;
            }
            return destroyed;
        }

        /// <summary>
        /// Transfers an object's ownership to a specific connection (ADR-0030, main thread) — pickup, vehicles, capture points.
        /// Propagates to every client via the existing OwnerUpdate wire. connId 0 releases the object (the next
        /// reassignment pass adopts it round-robin); a non-live connId behaves like a release once reassignment runs.
        /// Explicit ownership survives joins/leaves (the policy only adopts orphans). Returns false for unknown netIds.
        /// </summary>
        public bool SetOwner(ulong netId, long ownerConnId)
        {
            var entry = GetEntry(netId);
            if (entry == null) return false;
            long previousOwner = entry.OwnerConnId;
            entry.OwnerConnId = ownerConnId;
            foreach (var conn in SnapshotConnections())   // all connections — same propagation as ReassignOwnership (clients without the object ignore the notice harmlessly)
                if (!conn.Disconnected && conn.VersionApproved && !conn.AwaitingSceneReady)   // CON-001 — undeclared connections receive the notice at approval instead; SCN-002 — scene-held at ready report
                {
                    conn.Channel.SendOwnerUpdate(netId, ownerConnId);
                    // OWN-002 — the notice alone leaves conditional fields stale: the new owner has only ever received
                    // the Others view (no OwnerOnly/InitialOnly values) and the previous owner never received SkipOwner
                    // values. A state-only baseline re-send closes both; everyone else keeps the notice-only wire.
                    if (conn.ConnId == ownerConnId)
                        SendOwnershipBaseline(conn, netId, entry, isOwner: true);
                    else if (previousOwner != 0 && conn.ConnId == previousOwner)
                        SendOwnershipBaseline(conn, netId, entry, isOwner: false);   // connId 0 release: no incoming owner, the outgoing owner only
                }
            return true;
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

        /// <summary>
        /// Disconnects a client explicitly (ADR-0027) — flushes a disconnect notice to the wire (the reason rides
        /// the wire, best effort) and then closes the transport connection; DetachConnection follows via the hub's
        /// Disconnected event, so ownership reassignment and lifecycle events run the normal path. Returns false when
        /// the connection id is unknown. The close is asynchronous (it waits for the notice flush) — the connection
        /// stays live until the flush completes or faults. Test channels (not HubBase) receive the notice but are not
        /// transport-closed.
        /// </summary>
        public bool DisconnectClient(long connId, UniNetDisconnectReason reason = UniNetDisconnectReason.Kicked)
        {
            foreach (var conn in SnapshotConnections())
            {
                if (conn.ConnId != connId || conn.Disconnected) continue;
                _ = CloseAfterNoticeAsync(conn.Channel, reason);
                return true;
            }
            return false;
        }

        /// <summary>Notice-then-close — the flush must reach the wire BEFORE the transport closes, and the close waits a short grace so the client's async dispatch of the notice (DRPC fire-and-forget ThreadPool) settles first.</summary>
        private static async System.Threading.Tasks.Task CloseAfterNoticeAsync(IUniNetSystemChannel channel, UniNetDisconnectReason reason)
        {
            try
            {
                await channel.SendDisconnectNoticeAsync(reason).ConfigureAwait(false);
            }
            catch
            {
                // best effort — a broken connection cannot carry the notice; the client degrades to ConnectionLost
            }
            await System.Threading.Tasks.Task.Delay(150).ConfigureAwait(false);   // grace — let the client dispatch the notice before the close datagram arrives
            if (channel is global::DRPC.Shared.Network.HubBase hub)
            {
                try { hub.Disconnect(); }
                catch { /* disconnect cleanup noise must not propagate */ }
            }
        }

        /// <summary>
        /// Sends a disconnect notice to every live connection and waits until every flush reaches the wire (ADR-0027) —
        /// UniNetManager.ServerStopAsync uses this before disposing the listener. Best effort: notices lost with
        /// dying connections degrade to ConnectionLost on those clients.
        /// </summary>
        public async System.Threading.Tasks.Task BroadcastDisconnectNoticeAsync(UniNetDisconnectReason reason)
        {
            var tasks = new List<System.Threading.Tasks.Task>();
            foreach (var conn in SnapshotConnections())
                if (!conn.Disconnected)
                    tasks.Add(conn.Channel.SendDisconnectNoticeAsync(reason));
            try
            {
                await System.Threading.Tasks.Task.WhenAll(tasks.ToArray()).ConfigureAwait(false);
            }
            catch
            {
                // best effort — see CloseAfterNoticeAsync
            }
        }

        /// <summary>Fire-and-forget variant for synchronous stop paths (quit) — the flushes race the teardown; best effort by design.</summary>
        public void BroadcastDisconnectNotice(UniNetDisconnectReason reason)
        {
            foreach (var conn in SnapshotConnections())
                if (!conn.Disconnected)
                    _ = conn.Channel.SendDisconnectNoticeAsync(reason);
        }

        /// <summary>
        /// Minimal ownership policy — objects whose owner is still a live connection KEEP it (explicit
        /// ownership survives joins/leaves/rejoins); only orphaned objects (owner 0 or a gone connection)
        /// are (re)assigned round-robin by ascending netId. Notifies clients on every change.
        /// ponytail: round-robin for orphans; replace with an explicit ownership-transfer API if production demands it.
        /// </summary>
        /// <param name="immediateCatchupConnId">Connection whose own catch-up runs right after this pass — an adoption to it
        /// needs no separate baseline (the catch-up IS its owner-view baseline, OWN-002); other adopters still get one.</param>
        private void ReassignOwnership(long immediateCatchupConnId = 0)
        {
            var objects = SnapshotObjects();
            var connections = SnapshotConnections();
            if (connections.Count == 0 || objects.Count == 0) return;

            var live = new HashSet<long>();
            var candidates = new List<ServerConnection>();
            foreach (var conn in connections)
            {
                if (conn.Disconnected || !conn.VersionApproved) continue;   // CON-001 — undeclared connections neither take nor receive ownership
                live.Add(conn.ConnId);   // an approved owner KEEPS its objects even while scene-held — a re-transition must not steal ownership (SCN-002)
                if (!conn.AwaitingSceneReady) candidates.Add(conn);   // scene-held connections cannot TAKE orphans yet — the ready report re-runs this pass
            }
            if (candidates.Count == 0) return;   // nobody approved yet — orphans stay ownerless until an approval re-runs this pass

            var sorted = new List<(ulong NetId, ServerObjectEntry Entry)>(objects);
            sorted.Sort((a, b) => a.NetId.CompareTo(b.NetId));

            int rr = 0;
            foreach (var (netId, entry) in sorted)
            {
                if (entry.OwnerConnId != 0 && live.Contains(entry.OwnerConnId)) continue;
                if (entry.OwnerConnId != 0 && IsInGraceSession(entry.OwnerConnId)) continue;   // ADR-0034 — grace-held   // 살아 있는 소유자는 그대로

                long owner = candidates[rr++ % candidates.Count].ConnId;
                if (owner == entry.OwnerConnId) continue;
                long previousOwner = entry.OwnerConnId;
                entry.OwnerConnId = owner;
                foreach (var conn in candidates)
                {
                    conn.Channel.SendOwnerUpdate(netId, owner);
                    // OWN-002 — adoption baseline: the adopter never received the OwnerOnly/InitialOnly view of the
                    // orphan. The previous owner is never a live approved connection here (live owners skip adoption),
                    // so the previous-owner branch below is defensive symmetry with SetOwner. Skipped for a connection
                    // whose own catch-up immediately follows — that catch-up already carries its owner-view baseline.
                    if (conn.ConnId == owner)
                    {
                        if (conn.ConnId != immediateCatchupConnId)
                            SendOwnershipBaseline(conn, netId, entry, isOwner: true);
                    }
                    else if (previousOwner != 0 && conn.ConnId == previousOwner)
                        SendOwnershipBaseline(conn, netId, entry, isOwner: false);
                }
            }
        }

        // R31 — baseline full-state sends (catch-up, ownership re-entry, relevance re-entry) ride the SAME wire-13 batch the
        // replication tick uses instead of one reliable message per sub-object. A join in a large world used to push thousands
        // of messages (one writer rent + ToArray copy + main-queue slot each) into a single frame. The batch is on the same
        // ReliableOrdered lane as the single entry it replaced and is always sent after that object's OwnerUpdate/spawn, so
        // per-object ordering is preserved. Main-thread only; flushed by the enclosing operation (or at the byte cap).
        // CONTRACT: every IUniNetSystemChannel implementation must decode wire 13 (SendReplicateBatch) — it already carries the
        // tick's deltas, and it now also carries baselines, so a stubbed batch sender loses join state.
        private const int BaselineBatchBytes = 1000;   // same per-message cap as the tick batch
        private readonly BatchBuffer _baselineBatch = new();

        private void AddBaseline(ServerConnection conn, ulong netId, byte subId, int methodId, byte[] state)
        {
            _baselineBatch.Add(new ReplicateEntry(netId, subId, methodId, state));
            if (_baselineBatch.Bytes >= BaselineBatchBytes) FlushBaseline(conn);
        }

        private void FlushBaseline(ServerConnection conn) => FlushBatch(_baselineBatch, conn.Channel, unreliable: false);

        /// <summary>Late-join catch-up — dynamic objects arrive as spawn messages; scene objects as per-sub full-state replication (batched: one message per ~1000 B, not one per sub-object).</summary>
        private void SendCatchup(ServerConnection conn)
        {
            foreach (var (netId, entry) in SnapshotObjects())
            {
                if (!IsRelevant(entry, conn, netId)) continue;   // irrelevant object — excluded from catch-up (sent on relevance transition)
                GetVisibleSet(conn.ConnId).Add(netId);
                GetEverVisibleSet(conn.ConnId).Add(netId);
                SendBaseline(conn, netId, entry, invalidateDeferred: false, flush: false);   // RunPostSceneReady already pruned the entire recipient once
            }
            FlushBaseline(conn);   // one tail flush for the whole catch-up
        }

        /// <summary>
        /// Object entry baseline for a connection (late-join catch-up and relevancy re-entry share this exact sequence).
        /// The ownership notice goes FIRST — including owner 0, which is an explicit baseline that overwrites stale client
        /// metadata — so the client's owner cache is correct before any full state applies and Notify callbacks observe
        /// the real owner (OWN-001). Reusing the existing OwnerUpdate wire: the receiver updates the cache synchronously
        /// while replication/spawn payloads apply on the main queue, so a pre-state notice is already visible to them.
        /// </summary>
        private void SendBaseline(ServerConnection conn, ulong netId, ServerObjectEntry entry, bool invalidateDeferred, bool flush = true)
        {
            // Single-object re-entry must prune here; catch-up prunes all objects before its first baseline.
            if (invalidateDeferred) InvalidateDeferredRecipient(netId, conn.ConnId);
            conn.Channel.SendOwnerUpdate(netId, entry.OwnerConnId);
            bool isOwner = entry.OwnerConnId == conn.ConnId;
            if (entry.IsDynamic)
            {
                GetSpawnTransform(entry, out float px, out float py, out float pz, out float qx, out float qy, out float qz, out float qw);
                SendSpawnState(conn.Channel, netId, entry, px, py, pz, qx, qy, qz, qw, isOwner);
                if (flush) FlushBaseline(conn);   // spawn is its own wire; nothing was queued, this is a no-op today and keeps the contract explicit
                return;
            }
            for (byte subId = 0; subId < entry.Subs.Length; subId++)
            {
                var handler = entry.Subs[subId].Replication;
                if (handler == null || !handler.HasFields) continue;
                byte[] state = TryWriteFull(handler, entry.Subs[subId].Instance, isOwner);
                if (state != null && state.Length > 0)   // null when every field is filtered out by conditions — skip catch-up (also null on a serializer fault — that sub-object is skipped)
                    AddBaseline(conn, netId, subId, handler.MethodId, state);
            }
            if (flush) FlushBaseline(conn);
        }

        /// <summary>
        /// State-only conditional-field baseline for ONE recipient after an ownership transfer (OWN-002) — shared by
        /// dynamic and scene objects. Unlike SendBaseline this never re-sends the spawn message: a transferred dynamic
        /// object already exists on the receiver and a second spawn would re-instance it client-side. The caller sends
        /// the OwnerUpdate FIRST (same per-recipient ordering as SendBaseline — the client's owner cache must be
        /// correct while the full state applies and Notify observes the real owner). Prunes this recipient's deferred
        /// deltas first so a queued pre-transfer delta cannot overwrite the fresh baseline (stale-override guard, same
        /// contract as SendBaseline). RepNotify fires for every field in the recipient's mask including unchanged
        /// values — the same contract the spawn/catch-up baseline already has. The server-side snapshot is untouched,
        /// so dormancy flush accounting and subsequent change detection stay exact.
        /// </summary>
        private void SendOwnershipBaseline(ServerConnection conn, ulong netId, ServerObjectEntry entry, bool isOwner)
        {
            if (!IsRelevant(entry, conn, netId)) return;   // an irrelevant recipient keeps the existing baseline contract — the relevance re-entry re-sends full state (SendBaseline); a hook- or cull-rejected connection must not receive state here
            InvalidateDeferredRecipient(netId, conn.ConnId);
            for (byte subId = 0; subId < entry.Subs.Length; subId++)
            {
                var handler = entry.Subs[subId].Replication;
                if (handler == null || !handler.HasFields) continue;
                byte[] state = TryWriteFull(handler, entry.Subs[subId].Instance, isOwner);   // fault-isolated — a throwing user serializer skips that sub-object, not the whole pass
                if (state != null && state.Length > 0)   // null when conditions filter every field out — also null on a serializer fault
                    AddBaseline(conn, netId, subId, handler.MethodId, state);
            }
            FlushBaseline(conn);
        }

        /// <summary>
        /// Replication tick (call from the driver Update) — picks only changed [Replicated] fields per sub-object
        /// and sends deltas per receive group (OwnerOnly/SkipOwner).
        /// The driver can share ghost sweeps and snapshots to limit copying to once per frame.
        /// Without a time argument it runs in immediate mode (no rate, starvation, or budget policy) — the P2-compatible path.
        /// </summary>
        public void TickReplication()
            => TickReplication(SnapshotObjects());

        /// <summary>Tick overload accepting a snapshot — immediate mode (no policy applied).</summary>
        public void TickReplication(IReadOnlyList<(ulong NetId, ServerObjectEntry Entry)> objects)
            => TickReplication(objects, double.NaN);

        /// <summary>
        /// P3 tick — refreshes visibility (cull distance, relevancy hook), then sends delta candidates filtered by
        /// dormancy and update rate, ordered by priority (with starvation boost), within the global and per-type
        /// budgets; anything over budget is deferred to the next tick. time is a monotonic clock in seconds.
        /// Not re-entrant: calling it from a hook/callback raised during a tick throws <see cref="InvalidOperationException"/>.
        /// </summary>
        public void TickReplication(IReadOnlyList<(ulong NetId, ServerObjectEntry Entry)> objects, double time)
        {
            if (_tickActive)
                throw new InvalidOperationException("[UniNet] TickReplication은 재진입할 수 없습니다 — 훅/콜백에서 직접 호출하지 마세요(replication tick)");
            _tickActive = true;
            try
            {
                TickReplicationCore(objects, time);
            }
            finally
            {
                _tickActive = false;   // released on every exit — a throwing tick (user serializer/send fault) still ticks next frame
            }
        }

        /// <summary>Tick body — runs only behind the <c>TickReplication</c> re-entrancy guard.</summary>
        private void TickReplicationCore(IReadOnlyList<(ulong NetId, ServerObjectEntry Entry)> objects, double time)
        {
            var connections = SnapshotConnections();   // capture once per tick (avoids per-object copies)
            if (connections.Count == 0) return;

            EnsureBatchLists(connections.Count);
            // R4/P1+P3 — the per-tick scratch is recycled as-is: no allocation once the peak sizes are reached.
            ResetVisibilityCells(connections.Count);
            _overflowArenaCursor = 0;

            bool timed = !double.IsNaN(time);
            int budget = timed ? ReplicationBudgetPerTickBytes : 0;   // immediate mode skips the budget policy too (P2-compatible contract)
            int budgetLeft = budget > 0 ? budget : int.MaxValue;
            if (_gridEnabled) RefreshGrid(objects, connections);   // P4 — refresh grid visibility once per tick

            long[] recipientIds = null;   // one immutable, shared ID snapshot per tick, only if something is deferred
            _pending.Clear();
            try
            {
                foreach (var (netId, entry) in objects)
                {
                    // irrelevant to every connection — skip compare and send (restores the baseline on re-entry). The visibility
                    // pass also returns the inline low-64 recipient word it accumulated while deciding each connection (bit i ==
                    // connection i, exactly the min(C,64) scan it used to require afterwards).
                    if (!UpdateVisibility(netId, entry, connections, out ulong relevantMask)) continue;
                    // R5 — the overflow slice (Array.Copy + arena cursor advance) is only needed once this object actually yields a
                    // candidate; every sub candidate of the object shares the same slice, so one lazy capture covers them all.
                    bool captured = false;

                    // Fresh candidates reuse this tick's visibility bits; deferred candidates also check current relevancy.
                    // Higher indexes read the object pass's shared words (no per-candidate rent/copy/return).
                    var policy = entry.Instance as IUniNetReplicationPolicy;
                    if (policy != null && policy.IsNetworkDormant) continue;   // dormant — skip delta compare (flushing dormancy sends the accumulated changes)

                    float hz = policy?.NetworkUpdateFrequencyHz ?? 0f;
                    for (byte subId = 0; subId < entry.Subs.Length; subId++)
                    {
                        var sub = entry.Subs[subId];
                        var handler = sub.Replication;
                        if (handler == null || !handler.HasFields) continue;
                        if (timed && hz > 0f && time < sub.NextReplicateTime) continue;   // rate not due yet — snapshot kept, changes go on the due tick

                        bool unreliableSub = (policy?.NetworkReplicationDelivery ?? Delivery.ReliableOrdered) == Delivery.Unreliable;

                        // FR-02 — periodic in-motion baseline. The snapshot advances the moment a delta is produced, so a
                        // LOST delta's bits never reappear while OTHER fields keep changing (the quiescence resend below only
                        // fires once the whole sub goes quiet). While an unreliable sub keeps producing deltas, re-send its full
                        // state on the reliable batch at a fixed interval — every receiver converges to the latest authoritative
                        // state within one interval regardless of drops (NGO axial-frame direction; the full state replaces
                        // collections wholesale — a tag-1 full, never an arbitrary op-delta replay). Armed on the first
                        // evaluation; every full baseline send (periodic or quiescence) restarts the interval.
                        if (timed && unreliableSub)
                        {
                            if (sub.LastBaselineTime < 0) sub.LastBaselineTime = time;
                            else if (time - sub.LastBaselineTime >= UnreliableBaselineIntervalSeconds
                                     && sub.LastChangeTime >= 0 && time - sub.LastChangeTime < UnreliableBaselineIntervalSeconds)   // IN-MOTION only — a quiet sub is healed once by the quiescence resend below; without this gate every idle-but-visible unreliable sub would re-send full state forever
                            {
                                sub.LastBaselineTime = time;
                                sub.QuiescenceResent = true;   // this full baseline already heals a lost final delta — no extra quiescence resend for the current quiet stretch
                                if (!captured) { CaptureObjectOverflow(connections.Count); captured = true; }   // R5 — first candidate of this object owns the capture
                                _pending.Add(new DeferredDelta
                                {
                                    NetId = netId,
                                    SubId = subId,
                                    MethodId = handler.MethodId,
                                    Owner = TryWriteFull(handler, sub.Instance, true),
                                    Others = TryWriteFull(handler, sub.Instance, false),
                                    SenderType = sub.Instance.GetType(),
                                    Priority = policy?.NetworkPriority ?? 1f,
                                    EnqueuedAt = time,
                                    RelevantMask = relevantMask,
                                    RelevantOverflow = ObjectOverflowWords,
                                    OverflowOffset = _objectOverflowOffset,
                                    Seq = _seq++,
                                    ForceReliable = true,
                                });
                            }
                        }

                        byte[] toOwner, toOthers;
                        try
                        {
                            (toOwner, toOthers) = handler.CompareAndWriteDelta(sub);
                        }
                        catch (Exception ex)
                        {
                            // A faulty user serializer (custom Write/Read/Equals, see ADR-0020) must not kill the whole
                            // replication tick — skip this sub-object; the snapshot was not updated, so it retries next tick.
                            // The rate deadline still advances: a deterministic fault (e.g. an over-limit collection kept as-is)
                            // would otherwise re-throw at the full send rate and flood the console with stack traces.
                            UniNetEnvironment.LogFault(ex);
                            // Fault backoff — a deterministic fault must not re-throw (and log a stack trace) at the send rate.
                            // Immediate mode has no period, so fall back to a one-second floor instead of retrying every tick.
                            sub.NextReplicateTime = time + (timed && hz > 0f ? 1f / hz : 1f);
                            continue;
                        }
                        if (IsEmpty(toOwner) && IsEmpty(toOthers))
                        {
                            // Unreliable streams heal an in-motion loss with the next delta — but a lost FINAL delta strands
                            // the remote (nothing follows it). Once an unreliable sub has been quiet past the resend delay,
                            // re-send its full state once on the reliable batch. Reliable subs never need this.
                            if (timed && unreliableSub && !sub.QuiescenceResent && sub.LastChangeTime >= 0
                                && time - sub.LastChangeTime >= QuiescenceResendDelaySeconds)
                            {
                                sub.QuiescenceResent = true;
                                sub.LastBaselineTime = time;   // the quiescence resend IS a full baseline — the periodic interval restarts from here
                                if (!captured) { CaptureObjectOverflow(connections.Count); captured = true; }
                                _pending.Add(new DeferredDelta
                                {
                                    NetId = netId,
                                    SubId = subId,
                                    MethodId = handler.MethodId,
                                    Owner = TryWriteFull(handler, sub.Instance, true),
                                    Others = TryWriteFull(handler, sub.Instance, false),
                                    SenderType = sub.Instance.GetType(),
                                    Priority = policy?.NetworkPriority ?? 1f,
                                    EnqueuedAt = time,
                                    RelevantMask = relevantMask,
                                    RelevantOverflow = ObjectOverflowWords,
                                    OverflowOffset = _objectOverflowOffset,
                                    Seq = _seq++,
                                    ForceReliable = true,
                                });
                            }
                            continue;
                        }
                        if (timed && hz > 0f) sub.NextReplicateTime = time + 1f / hz;

                        if (timed) sub.LastChangeTime = time;
                        sub.QuiescenceResent = false;
                        bool flushReliable = sub.NextSendReliable;
                        sub.NextSendReliable = false;

                        if (!captured) { CaptureObjectOverflow(connections.Count); captured = true; }
                        _pending.Add(new DeferredDelta
                        {
                            NetId = netId,
                            SubId = subId,
                            MethodId = handler.MethodId,
                            Owner = toOwner,
                            Others = toOthers,
                            SenderType = sub.Instance.GetType(),
                            Priority = policy?.NetworkPriority ?? 1f,
                            EnqueuedAt = timed ? time : 0,
                            RelevantMask = relevantMask,
                            RelevantOverflow = ObjectOverflowWords,
                            OverflowOffset = _objectOverflowOffset,
                            Seq = _seq++,
                            ForceReliable = flushReliable,
                        });
                    }
                }

                // A queued predecessor and its fresh successor form one scheduling dependency. Give every candidate
                // of that key the group's highest effective priority, then Seq orders them oldest first. Comparing Seq
                // only for same-key pairs inside the old comparator would be NON-TRANSITIVE against other priorities.
                // Scratch space is reused and limited to queued keys, not all active objects.
                _queuedPriorities.Clear();
                foreach (var item in _queue)
                {
                    var key = (item.NetId, item.SubId);
                    double score = item.Priority * (1 + (timed ? time - item.EnqueuedAt : 0) / 0.1);
                    _queuedPriorities[key] = _queuedPriorities.TryGetValue(key, out double previous)
                        ? Math.Max(previous, score) : score;
                }
                if (_queuedPriorities.Count != 0)
                {
                    foreach (var item in _pending)
                    {
                        var key = (item.NetId, item.SubId);
                        if (_queuedPriorities.TryGetValue(key, out double previous))
                        {
                            double score = item.Priority * (1 + (timed ? time - item.EnqueuedAt : 0) / 0.1);
                            _queuedPriorities[key] = Math.Max(previous, score);
                        }
                    }
                }
                _pending.AddRange(_queue);
                // R1-F12 — stamp each candidate's effective priority once (group override included), then sort with the cached,
                // non-capturing comparer. Same ordering as the previous inline lambda, without the per-tick closure and the
                // per-comparison score math / dictionary probes.
                for (int i = 0; i < _pending.Count; i++)
                {
                    var item = _pending[i];
                    double score = item.Priority * (1 + (timed ? time - item.EnqueuedAt : 0) / 0.1);
                    if (_queuedPriorities.Count != 0 && _queuedPriorities.TryGetValue((item.NetId, item.SubId), out double grouped))
                        score = grouped;   // the key's group highest wins — queued predecessor and fresh successor stay adjacent in priority
                    item.SortScore = score;
                }
                _pending.Sort(ByEffectivePriority);

                foreach (var item in _queue) item.Queued = false;
                _queue.Clear();
                _queueByKey.Clear();   // R2-F05 — the queued entries are candidates again; a re-deferral re-registers its key
                _typeBudgetLeft.Clear();   // refill per-type channel budgets — left empty in immediate mode (no budget policy)
                if (timed)
                    foreach (var kv in _channelBudgets) _typeBudgetLeft[kv.Key] = kv.Value;

                foreach (var item in _pending)
                {
                    // R2-F06 — lock-free registry read: the tick runs on the main thread and every _objects mutation
                    // (RegisterSceneObject / RegisterDynamicObject / DestroyObject) is reachable only from main-thread
                    // paths, so contending on _gate per candidate (2000 locks a tick, against the DRPC dispatch thread's
                    // Get/GetEntry) bought nothing. The public GetEntry keeps its lock for the off-main callers.
                    var entry = TryGetEntryNoLock(item.NetId);
                    if (entry == null) { item.ReleaseRecipients(); continue; }   // destroyed mid-tick — drop the deferral

                    var entryPolicy = entry.Instance as IUniNetReplicationPolicy;
                    if (entryPolicy != null && entryPolicy.IsNetworkDormant)
                    {
                        // Went dormant — hold the deferrals too. Dropping them would lose changes permanently (the snapshot
                        // was already updated), so they are sent once dormancy is flushed. Held entries are exempt from the
                        // FR-06 cap force-send: dormancy halts candidate production, so holds are bounded by the object count.
                        DeferDelta(item, entry, connections, ref recipientIds);
                        continue;
                    }

                    // FR-06 ordering invariant — a key whose (coalesced, latest-full) entry is STILL QUEUED must not put a
                    // FRESH delta on the wire: FastArray op deltas carry absolute element indices, so an op produced after
                    // the queued full's state presumes elements the receiver never saw (its last wire state is an older full)
                    // — the receiver-side Insert lands out of range (isolated per-entry in the batch, but the entry is lost
                    // until a later full). Deferring the fresh candidate into the queued entry merges both into the latest
                    // full, which force-sends intact — the key's wire stream stays index-continuous end to end.
                    // (Every _pending item here has Queued == false: queue items had the flag cleared before the loop, and
                    // items deferred DURING the loop are not re-visited — the check below is on the key, not the flag.)
                    if (QueueHoldsKey(item.NetId, item.SubId))
                    {
                        DeferDelta(item, entry, connections, ref recipientIds);
                        continue;
                    }

                    int size = Math.Max(item.Owner?.Length ?? 0, item.Others?.Length ?? 0);
                    bool forceThrough = false;   // FR-06 — set when the deferred-queue cap forces this candidate through the budget
                    bool globalOk = budgetLeft >= size || (budget > 0 && size > budget);   // force-send a single delta larger than the budget (anti-starvation)
                    bool typeOk = true;
                    if (_typeBudgetLeft.TryGetValue(item.SenderType, out int typeLeft))
                    {
                        _channelBudgets.TryGetValue(item.SenderType, out int typeBudget);
                        typeOk = typeLeft >= size || (typeBudget > 0 && size > typeBudget);
                    }
                    if (!globalOk || !typeOk)
                    {
                        // FR-06 — the queue holds at most one entry per (NetId, SubId) after coalescing, so a FULL queue means
                        // more DISTINCT overloaded subs than the cap. Silent loss is forbidden: force this entry through the
                        // budget (same precedent as a single delta larger than the budget). Bounded — the burst drains the
                        // queue back under the cap — and explicit via DeferredForcedSendCount (counted below only when the
                        // forced candidate actually reached a recipient — an entry with no eligible recipient is not a send).
                        if (_queue.Count >= MaxDeferredDeltas)
                            forceThrough = true;
                        else
                        {
                            DeferDelta(item, entry, connections, ref recipientIds);   // EnqueuedAt is preserved so the starvation boost keeps growing
                            continue;
                        }
                    }

                    int spent = 0;
                    bool unreliable = !item.ForceReliable
                        && (entryPolicy?.NetworkReplicationDelivery ?? Delivery.ReliableOrdered) == Delivery.Unreliable;
                    SpawnPose pose = default;   // R1-F10 — one spawn read per candidate for every deferred recipient
                    // R4/P2 — walk the RECIPIENTS, not every connection: a fresh candidate enumerates its visibility bits
                    // (bit index == connection index), a deferred candidate merge-walks its retained ascending connId set against
                    // the ascending snapshot. Both visit the recipients in the same index-ascending order the previous full
                    // connection scan visited them in, so every connection's batch keeps the identical entry order — only the
                    // non-recipient connections (R ≪ C under spatial culling) stop being touched per candidate.
                    if (item.Recipients != null)
                    {
                        int recipientCursor = 0;
                        int connCursor = 0;   // monotonic — the fast-forward never rewinds
                        while (recipientCursor < item.Recipients.Length)
                        {
                            int recipientIndex = recipientCursor++;
                            if (!item.IsRecipientIndex(recipientIndex)) continue;
                            long connId = item.Recipients[recipientIndex];
                            // Both sequences strictly ascending and unique (attach appends monotonic IDs, removal never reorders):
                            // a connId that detached since the deferral simply finds no match here.
                            while (connCursor < connections.Count && connections[connCursor].ConnId < connId) connCursor++;
                            if (connCursor >= connections.Count) break;   // no later recipient can match either
                            var conn = connections[connCursor];
                            if (conn.ConnId != connId) continue;
                            if (conn.Disconnected || !conn.VersionApproved || conn.AwaitingSceneReady) continue;   // CON-001/SCN-002
                            if (!IsRelevant(entry, conn, item.NetId, ref pose)) continue;
                            spent += DeliverCandidate(item, entry, conn, connCursor, unreliable);
                        }
                    }
                    else
                    {
                        // Fresh candidates use this tick's index-stable visibility bits — inline word, then the captured ones.
                        var overflow = item.RelevantOverflow;
                        int wordCount = (connections.Count + 63) / 64;
                        for (int w = 0; w < wordCount; w++)
                        {
                            ulong word = w == 0 ? item.RelevantMask : overflow[item.OverflowOffset + w - 1];
                            while (word != 0)
                            {
                                int bit = LowestBitIndex(word);
                                word &= word - 1;   // clear the lowest set bit
                                int index = (w << 6) + bit;
                                if (index >= connections.Count) continue;   // defensive — bits are only ever set for live connections
                                var conn = connections[index];
                                if (conn.Disconnected || !conn.VersionApproved || conn.AwaitingSceneReady) continue;   // CON-001 — undeclared connections receive no replication until approval; SCN-002 — scene-held connections wait for their ready report
                                spent += DeliverCandidate(item, entry, conn, index, unreliable);
                            }
                        }
                    }
                    item.ReleaseRecipients();
                    if (forceThrough && spent > 0) _deferredForcedSends++;   // count actual forced deliveries, not zero-recipient attempts
                    budgetLeft = Math.Max(0, budgetLeft - spent);
                    if (_typeBudgetLeft.TryGetValue(item.SenderType, out int typeRemaining))   // one probe + one write instead of ContainsKey + two indexers
                        _typeBudgetLeft[item.SenderType] = Math.Max(0, typeRemaining - spent);
                }

                // Tail flush — at most two batch messages per connection this tick (one reliable, one unreliable)
                for (int i = 0; i < connections.Count; i++)
                {
                    FlushBatch(_batchRel[i], connections[i].Channel, unreliable: false);
                    FlushBatch(_batchSeq[i], connections[i].Channel, unreliable: true);
                }
            }
            finally
            {
                // A hook/channel fault may abort anywhere; only retained queue entries keep pool ownership.
                foreach (var item in _pending)
                    if (!item.Queued) item.ReleaseRecipients();
                _pending.Clear();
            }
        }

        /// <summary>
        /// Captures identity once per deferred tick; each candidate keeps only its own compact visibility bits.
        /// FR-06 — semantic-preserving coalescing: at most one deferred entry per (NetId, SubId). A queued delta whose
        /// snapshot already advanced cannot alone converge a receiver that missed the earlier deltas, so the RETAINED
        /// entry is rewritten to the latest full state (the same wire shape a catch-up baseline uses — a full mask applies
        /// from any prior state, and collections ride a tag-1 full replacement, never an op-delta replay). Seq/EnqueuedAt
        /// keep the retained entry's values (fair order + a starvation boost that keeps growing); recipient bits union so
        /// nobody entitled to the state loses it. Keeps the deferred queue FINITE under sustained overload (bounded by
        /// distinct sub-objects, not by time).
        /// </summary>
        /// <summary>FR-06 — whether the deferred queue already holds an entry for this (NetId, SubId) key. R2-F05 — the
        /// queue is coalesced per key and indexed by it, so this is a hash probe, not a scan of the queue.</summary>
        private bool QueueHoldsKey(ulong netId, byte subId) => _queueByKey.ContainsKey((netId, subId));

        private void DeferDelta(DeferredDelta item, ServerObjectEntry entry, IReadOnlyList<ServerConnection> connections, ref long[] recipientIds)
        {
            if (item.Recipients == null)
            {
                if (recipientIds == null)
                {
                    recipientIds = new long[connections.Count];
                    // Attach appends monotonically assigned IDs under _gate; detach preserves order.
                    for (int i = 0; i < connections.Count; i++) recipientIds[i] = connections[i].ConnId;
                }
                item.Recipients = recipientIds;
            }
            var key = (item.NetId, item.SubId);
            if (_queueByKey.TryGetValue(key, out var held))
            {
                // R2-F05 — the index names the ONE retained entry for this key (the queue is coalesced per key, so the
                // previous reverse scan only ever found this same instance).
                if (CoalesceIntoHeld(held, entry))
                {
                    held.ForceReliable |= item.ForceReliable;   // a reliable flush/baseline subsumed into a held delta keeps riding the reliable batch
                    MergeRecipientBits(held, item);
                    item.ReleaseRecipients();
                    _deferredCoalesced++;
                    return;   // the new candidate is subsumed — the queue keeps exactly one entry for this key
                }
                // F11 — merge impossible (a faulted serializer view or an all-empty rewrite). The old keep-BOTH fallback
                // appended a same-key entry EVERY tick, growing the queue past MaxDeferredDeltas without bound. Instead
                // the OLDER entry (by Seq — priority sorting can reorder pending entries, so the held entry is NOT always
                // the older one) is force-drained to the wire on the RELIABLE batch past the budget (same precedent as the
                // cap force-send), and the NEWER entry stays queued — the queue keeps exactly one entry per key, the
                // per-key wire stream stays seq-monotonic (an op-delta never runs ahead of an older full), and nothing is
                // dropped. The evicted entry leaves the queue BEFORE its send, so a channel fault is at most a loss on the
                // unsent receivers (the existing force-send exposure) — never a duplicate re-send.
                // Keep the retained successor on the SAME reliable stream as the forced predecessor. Otherwise an
                // Unreliable op can overtake its required predecessor on another delivery lane.
                held.ForceReliable = true;
                item.ForceReliable = true;
                if (item.Seq < held.Seq)
                {
                    ForceSendHeld(item, entry, connections);   // the incoming candidate is the older one (a re-processed queue entry) — drain it, keep held
                    return;
                }
                // Replace in place — FIFO position preserved; held (older) is evicted below. The index is repointed BEFORE
                // the force-send so it can never name an evicted entry. The position lookup is the one remaining linear
                // step and only on this rare fallback (a faulted serializer view or an all-empty rewrite).
                OwnOverflowWords(item);   // R4/P3 — the retained candidate now mutates its words (prune/union) and outlives the arena reuse
                _queueByKey[key] = item;
                int position = _queue.IndexOf(held);   // reference equality — held is the queued instance itself
                if (position >= 0) _queue[position] = item;
                else _queue.Add(item);   // defensive: never drop a queued candidate from the FIFO on an index mismatch
                item.Queued = true;
                ForceSendHeld(held, entry, connections);
                return;
            }
            OwnOverflowWords(item);   // R4/P3 — same ownership transfer as the replace-in-place path above
            _queue.Add(item);
            _queueByKey[key] = item;
            item.Queued = true;
        }

        /// <summary>
        /// F11 — force-drains one deferred entry to every currently-eligible recipient on the RELIABLE batch, past the
        /// tick budget (the merge-fallback counterpart of the cap force-send). Recipient semantics are identical to the
        /// normal send loop: stable recipient IDs + this entry's own visibility bits, current relevancy/owner/
        /// approval/scene-ready gates, pooled overflow words owned by the entry. Returns the payload bytes delivered
        /// (0 = no eligible recipient — not a send).
        /// </summary>
        private int ForceSendHeld(DeferredDelta held, ServerObjectEntry entry, IReadOnlyList<ServerConnection> connections)
        {
            // The entry has already left _queue. Clear ownership BEFORE any hook/channel call, so TickReplication's
            // finally returns overflow bits even if a relevance hook or an intermediate batch flush throws.
            held.Queued = false;
            int spent = 0;
            try
            {
                // R4/P2 — recipients only (merge walk), same index-ascending visit order as the previous full scan.
                if (held.Recipients != null)   // defensive — every entry reaching the merge fallback has recipients stamped
                {
                    int recipientCursor = 0;
                    int connCursor = 0;
                    SpawnPose pose = default;   // R1-F10 — one spawn read per forced entry for every recipient
                    while (recipientCursor < held.Recipients.Length)
                    {
                        int recipientIndex = recipientCursor++;
                        if (!held.IsRecipientIndex(recipientIndex)) continue;
                        long connId = held.Recipients[recipientIndex];
                        while (connCursor < connections.Count && connections[connCursor].ConnId < connId) connCursor++;
                        if (connCursor >= connections.Count) break;
                        var conn = connections[connCursor];
                        if (conn.ConnId != connId) continue;
                        if (conn.Disconnected || !conn.VersionApproved || conn.AwaitingSceneReady) continue;   // CON-001/SCN-002 — same receive gates as the tick send loop
                        if (!IsRelevant(entry, conn, held.NetId, ref pose)) continue;
                        spent += DeliverCandidate(held, entry, conn, connCursor, unreliable: false);   // reliable — the merge fallback must not ride the lossy stream
                    }
                }
            }
            finally
            {
                // R3-F02 — the entry already left _queue/its index, so nothing else releases it: an IsRelevant hook or an
                // intermediate FlushBatch fault must still return the pooled overflow array exactly once (ReleaseRecipients
                // is idempotent — it nulls the reference before returning the pool array).
                held.ReleaseRecipients();
            }
            if (spent > 0) _deferredForcedSends++;   // count actual forced deliveries, not zero-recipient attempts
            return spent;
        }

        /// <summary>
        /// FR-06 — rewrites a held deferral's payloads to the entry's CURRENT full state. F11 — the replacement is
        /// ATOMIC per fault: a WriteFull fault on EITHER view voids the whole merge (a partial success — e.g. the owner
        /// view faulting while the others view succeeds — must not keep the retained STALE side and destroy the fresh
        /// candidate's payload for that view), so the caller's merge-fallback force-drains the older entry instead. A
        /// legitimately EMPTY view (every field condition-hidden — not a fault) does not void the merge; per side, a
        /// non-empty write replaces and an empty write keeps the retained payload (pre-existing contract).
        /// </summary>
        private bool CoalesceIntoHeld(DeferredDelta held, ServerObjectEntry entry)
        {
            if (entry == null || held.SubId >= entry.Subs.Length) return false;
            var sub = entry.Subs[held.SubId];
            var handler = sub.Replication;
            if (handler == null || !handler.HasFields) return false;
            byte[] ownerFull;
            byte[] othersFull;
            try { ownerFull = handler.WriteFull(sub.Instance, true); }
            catch (Exception ex)
            {
                UniNetEnvironment.LogFault(ex);
                return false;   // F11 — faulted view = partial failure: void the merge, keep the candidate's own payloads
            }
            try { othersFull = handler.WriteFull(sub.Instance, false); }
            catch (Exception ex)
            {
                UniNetEnvironment.LogFault(ex);
                return false;   // F11 — same atomicity for the others view
            }
            if (IsEmpty(ownerFull) && IsEmpty(othersFull)) return false;   // both legitimately empty — nothing to merge onto (caller's fallback keeps the newer delta queued)
            if (!IsEmpty(ownerFull)) held.Owner = ownerFull;
            if (!IsEmpty(othersFull)) held.Others = othersFull;
            return true;
        }

        /// <summary>FR-06 — unions the incoming candidate's visibility bits into the held entry over shared connIds (both recipient arrays are ascending).</summary>
        private static void MergeRecipientBits(DeferredDelta held, DeferredDelta item)
        {
            int h = 0, n = 0;
            while (h < held.Recipients.Length && n < item.Recipients.Length)
            {
                long hc = held.Recipients[h], nc = item.Recipients[n];
                if (hc < nc) { h++; continue; }
                if (nc < hc) { n++; continue; }
                if (item.IsRecipientIndex(n) && !held.IsRecipientIndex(h)) held.AddRecipient(h);
                h++; n++;
            }
        }

        private void InvalidateDeferredRecipient(ulong? netId, long connId)
        {
            // ponytail: scan on baseline/relevance changes; index by netId if transition churn makes this hot.
            // R2-F05 — one compacting pass instead of "RemoveAt inside a backward walk": every prune used to shift the
            // whole tail, so a burst of (object × connection) exit transitions cost O(D²). Survivors move down once and
            // the key index drops exactly the pruned entries (the per-connId reverse index that would make the netId
            // case O(1) would cost O(recipients) on every deferral — the wrong trade for a ≤1024-entry queue).
            int keep = 0;
            for (int i = 0; i < _queue.Count; i++)
            {
                var item = _queue[i];
                if (netId.HasValue && item.NetId != netId.Value) { _queue[keep++] = item; continue; }
                item.RemoveRecipient(connId);
                if (item.HasRecipients()) { _queue[keep++] = item; continue; }
                var key = (item.NetId, item.SubId);
                if (_queueByKey.TryGetValue(key, out var mapped) && ReferenceEquals(mapped, item))
                    _queueByKey.Remove(key);
                item.Queued = false;
                item.ReleaseRecipients();
            }
            if (keep < _queue.Count) _queue.RemoveRange(keep, _queue.Count - keep);
        }

        /// <summary>
        /// R4/P3 — captures this object pass's relevance words (the bits above the inline 64) ONCE. Every sub candidate of the
        /// object reads the same slice: the words are never mutated while a candidate is fresh (the only mutations — the bit
        /// prune on a relevance exit and the coalescing union — touch candidates already retained past the tick, and those own a
        /// private copy made by <see cref="OwnOverflowWords"/> before they enter the queue), so sharing cannot leak one
        /// candidate's recipient change into a sibling. The arena is a plain reused buffer: nothing is rented, copied out, or
        /// returned per sub-object.
        /// </summary>
        private void CaptureObjectOverflow(int connectionCount)
        {
            _objectOverflowOffset = 0;
            _objectOverflowWords = 0;
            if (connectionCount <= 64) return;   // every bit fits the inline mask — no words to capture
            int words = (connectionCount - 1) / 64;
            int start = _overflowArenaCursor;
            if (start + words > _overflowArena.Length) GrowOverflowArena(start + words);
            Array.Copy(_relevanceOverflowScratch, 0, _overflowArena, start, words);
            _objectOverflowOffset = start;
            _objectOverflowWords = words;
            _overflowArenaCursor = start + words;
        }

        /// <summary>R4/P3 — this object pass's shared relevance words (null when every bit fits the inline mask).</summary>
        private ulong[] ObjectOverflowWords => _objectOverflowWords == 0 ? null : _overflowArena;

        /// <summary>
        /// R4/P3 — grows the per-tick arena (doubling, so the peak size is reached in a few ticks and then never again). The
        /// used prefix is deliberately NOT copied: every candidate created so far keeps reading the OLD array, where its slice
        /// already lives, so the new array's prefix is never read.
        /// </summary>
        private void GrowOverflowArena(int needed)
        {
            int size = _overflowArena.Length == 0 ? Math.Max(needed, 64) : _overflowArena.Length;
            while (size < needed) size *= 2;
            _overflowArena = new ulong[size];
        }

        /// <summary>
        /// R4/P3 — promotes a fresh candidate's shared arena slice to a private pooled copy. A candidate that outlives the tick
        /// is mutated in place later (bit prune on a relevance exit, union on coalescing) and the arena is reused next tick, so
        /// it must own its words. This is the ONLY rent site: a candidate that is sent in its own tick never touches the pool,
        /// and the matching <see cref="DeferredDelta.ReleaseRecipients"/> return is gated on the same ownership flag.
        /// </summary>
        private static void OwnOverflowWords(DeferredDelta item)
        {
            if (item.OverflowPooled || item.RelevantOverflow == null) return;
            int words = (item.Recipients.Length - 1) / 64;
            var owned = ArrayPool<ulong>.Shared.Rent(words);
            Array.Copy(item.RelevantOverflow, item.OverflowOffset, owned, 0, words);
            item.RelevantOverflow = owned;
            item.OverflowOffset = 0;
            item.OverflowPooled = true;
        }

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
        /// R4/P1 — index of the lowest set bit (callers loop while the word is non-zero). Branching binary search over the six
        /// halvings: no System.Numerics/table dependency, no allocation, and it lets the fresh send path visit set bits only.
        /// </summary>
        private static int LowestBitIndex(ulong bits)
        {
            int index = 0;
            if ((bits & 0xFFFF_FFFFUL) == 0) { index += 32; bits >>= 32; }
            if ((bits & 0x0000_FFFFUL) == 0) { index += 16; bits >>= 16; }
            if ((bits & 0x0000_00FFUL) == 0) { index += 8; bits >>= 8; }
            if ((bits & 0x0000_000FUL) == 0) { index += 4; bits >>= 4; }
            if ((bits & 0x0000_0003UL) == 0) { index += 2; bits >>= 2; }
            if ((bits & 0x0000_0001UL) == 0) index += 1;
            return index;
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

        private void EnsureBatchLists(int count)
        {
            if (_batchRel.Length < count)
            {
                _batchRel = new BatchBuffer[count];
                _batchSeq = new BatchBuffer[count];
            }
            for (int i = 0; i < count; i++)
            {
                _batchRel[i] ??= new BatchBuffer();
                _batchSeq[i] ??= new BatchBuffer();
                _batchRel[i].Clear();
                _batchSeq[i].Clear();
            }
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

        private void FlushBatch(BatchBuffer batch, IUniNetSystemChannel channel, bool unreliable)
        {
            if (batch.Count == 0) return;
            // R1-F09 — the writer rents an ArrayPool buffer, so it MUST be returned; ToArray has already copied, so the
            // return happens right after the copy (finally covers a faulting write path too).
            // R1-F14 — one writer per message is the best available: MessageBufferWriter exposes no Reset/Clear (its
            // position is private), so reusing it for the next message would need a public API change — out of scope here.
            var w = MessageBufferWriter.Create();
            byte[] blob;
            try
            {
                w.WriteUInt16((ushort)batch.Count);
                foreach (var e in batch.Entries)
                {
                    w.WriteUInt64(e.NetId);
                    w.WriteByte(e.SubId);
                    w.WriteInt32(e.MethodId);
                    w.WriteInt32(e.Payload.Length);
                    w.WriteBytes(e.Payload);
                }
                blob = w.ToArray();
            }
            finally { w.Dispose(); }
            batch.Clear();
            channel.SendReplicateBatch(blob, unreliable ? DRPC.RpcDeliveryMode.Sequenced : DRPC.RpcDeliveryMode.ReliableOrdered);
        }

        /// <summary>Forces the next send of every sub of one object onto the reliable batch — dormancy flush rides reliable (a lost unreliable flush would strand stale state until the quiescence resend).</summary>
        public void MarkNextSendReliable(ulong netId)
        {
            var entry = GetEntry(netId);
            if (entry == null) return;
            foreach (var sub in entry.Subs)
                sub.NextSendReliable = true;
        }

        private static bool IsEmpty(byte[] payload) => payload == null || payload.Length == 0;

        // ── P3 — visibility (relevancy), channel budget, viewers ────────────────────────────

        /// <summary>Sets a connection's viewer position — the reference point for cull-distance tests (main thread). Connections without one are never distance-culled (always relevant).</summary>
        public void SetViewerPosition(long connId, float x, float y, float z)
            => _viewerPositions[connId] = new ViewerPosition(x, y, z);

        /// <summary>Clears a connection's viewer position — the connection is no longer distance-culled (main thread).</summary>
        public void ClearViewerPosition(long connId) => _viewerPositions.Remove(connId);

        /// <summary>Sets a per-type (channel) send budget per tick — stops one type's flood from starving others (bytesPerTick ≤ 0 disables; main thread).</summary>
        public void SetReplicationChannelBudget(Type behaviourType, int bytesPerTick)
        {
            if (behaviourType == null) throw new ArgumentNullException(nameof(behaviourType));
            if (bytesPerTick > 0) _channelBudgets[behaviourType] = bytesPerTick;
            else _channelBudgets.Remove(behaviourType);
        }

        /// <summary>
        /// P4 grid spatial-partition visibility (RepGraph style) — divides the world into a cellSize grid (XZ plane) and
        /// spatially pre-filters objects in cells within visibleRadius of a viewer (quantized test, boundary error ≤ cellSize).
        /// Applies only to objects with NetworkCullDistance > 0 (ANDed with their own cull); cull=0 objects stay always
        /// relevant per the P3 contract (ADR-0026). Connections without a viewer position fail open per the P3 contract (main thread).
        /// </summary>
        public void SetVisibilityGrid(float cellSize, float visibleRadius)
        {
            if (cellSize <= 0f) throw new ArgumentOutOfRangeException(nameof(cellSize));
            if (visibleRadius <= 0f) throw new ArgumentOutOfRangeException(nameof(visibleRadius));
            _gridCellSize = cellSize;
            _gridRadius = visibleRadius;
            _gridEnabled = true;
        }

        /// <summary>Disables grid visibility — falls back to P3 distance culling (main thread).</summary>
        public void ClearVisibilityGrid() => _gridEnabled = false;

        /// <summary>P4 grid refresh — assigns objects to cells and computes each connection's (viewer-radius) relevant set, once per tick.
        /// Bucket lists and connection sets are reused to eliminate per-tick GC pressure. ponytail: extend pooling if object/connection counts grow very large.</summary>
        private void RefreshGrid(IReadOnlyList<(ulong NetId, ServerObjectEntry Entry)> objects, IReadOnlyList<ServerConnection> connections)
        {
            // Recycle buckets — clear the previous tick's lists for reuse (the dictionary is rebuilt because keys change)
            foreach (var bucket in _bucketUsed) bucket.Clear();
            _bucketFree.AddRange(_bucketUsed);
            _bucketUsed.Clear();
            _gridBuckets.Clear();
            _gridAlwaysRelevant.Clear();

            foreach (var (netId, entry) in objects)
            {
                if (entry.Instance is IUniNetSpawnTransform transform)
                {
                    transform.GetSpawnTransform(out float px, out _, out float pz, out _, out _, out _, out _);
                    var key = ((int)Math.Floor(px / _gridCellSize), (int)Math.Floor(pz / _gridCellSize));
                    if (!_gridBuckets.TryGetValue(key, out var bucket))
                    {
                        bucket = _bucketFree.Count > 0 ? PopBucket() : new List<ulong>();
                        _gridBuckets[key] = bucket;
                    }
                    bucket.Add(netId);
                }
                else _gridAlwaysRelevant.Add(netId);   // object without position — always relevant (fail-open)
            }

            // Reuse per-connection sets — keep the dictionary, clear and refill each set (no GC pressure). Keys of dropped connections are removed in DetachConnection
            int range = (int)Math.Ceiling(_gridRadius / _gridCellSize);
            foreach (var conn in connections)
            {
                if (conn.Disconnected) continue;
                if (!_viewerPositions.TryGetValue(conn.ConnId, out var viewer)) continue;   // no set created — IsRelevant's fail-open handles it
                if (!_gridRelevant.TryGetValue(conn.ConnId, out var set)) _gridRelevant[conn.ConnId] = set = new HashSet<ulong>();
                set.Clear();   // reuse the existing instance — keeps capacity
                int cx = (int)Math.Floor(viewer.X / _gridCellSize);
                int cz = (int)Math.Floor(viewer.Z / _gridCellSize);
                for (int dx = -range; dx <= range; dx++)
                    for (int dz = -range; dz <= range; dz++)
                        if (_gridBuckets.TryGetValue((cx + dx, cz + dz), out var bucket))
                            set.UnionWith(bucket);
                set.UnionWith(_gridAlwaysRelevant);
            }
        }

        private List<ulong> PopBucket()
        {
            var last = _bucketFree[_bucketFree.Count - 1];
            _bucketFree.RemoveAt(_bucketFree.Count - 1);
            _bucketUsed.Add(last);
            return last;
        }

        /// <summary>Whether an object is relevant to a connection — relevancy hook AND (grid membership OR cull distance against the viewer position). Always relevant without a policy.</summary>
        private bool IsRelevant(ServerObjectEntry entry, ServerConnection conn, ulong netId)
        {
            SpawnPose pose = default;   // single-recipient caller — captured at most once, exactly as before (uncaptured = not read yet)
            return IsRelevant(entry, conn, netId, ref pose);
        }

        /// <summary>
        /// R1-F10 — the same relevance decision, with the object's spawn pose passed in so a (object × connection) pass reads the
        /// provider ONCE per object instead of once per connection. <paramref name="pose"/> starts uncaptured and is filled by the
        /// first connection that actually needs the cull test, so an object nobody cull-tests (cull=0, no viewer, no provider)
        /// still never has its provider called. The verdict per connection is identical to the three-argument overload.
        /// R4/P1 — single-recipient callers resolve the per-connection inputs into a call-local link, so they do exactly the two
        /// lookups the inline code did (and only when the cull test needs them).
        /// </summary>
        private bool IsRelevant(ServerObjectEntry entry, ServerConnection conn, ulong netId, ref SpawnPose pose)
        {
            VisibilityLink link = default;   // unresolved — filled on the first cull test of this call
            return IsRelevant(entry, conn, netId, ref pose, ref link);
        }

        /// <summary>
        /// R4/P1 — the relevance decision with the per-connection inputs (viewer + grid membership) supplied by the caller, so a
        /// visibility pass resolves them once per connection instead of once per (object × connection) pair. A link that arrives
        /// unresolved is resolved here, which is why the single-recipient overload can share this body.
        /// The verdict is bit-identical to the previous inline version: same hook first, same cull&gt;0 gate, same viewer fail-open,
        /// same grid AND, same pose/distance test.
        /// </summary>
        private bool IsRelevant(ServerObjectEntry entry, ServerConnection conn, ulong netId, ref SpawnPose pose, ref VisibilityLink link)
        {
            if (entry.Instance is not IUniNetReplicationPolicy policy) return true;
            if (!policy.IsNetworkRelevant(conn.ConnId)) return false;

            float cull = policy.NetworkCullDistance;
            // Grid membership gates only objects with their own cull distance — a cull=0 object keeps the P3 contract
            // ("never distance-culled") and is not grid-culled either (ADR-0026). For cull>0 objects the grid is a spatial
            // pre-filter (quantization error ≤ cellSize); their own cull distance still ANDs below.
            // The viewer lookup stays behind cull>0 — the common unculled object never touches the dictionary.
            if (cull <= 0f) return true;
            if (!link.Resolved) link.Resolve(_viewerPositions, _gridRelevant, conn.ConnId);
            if (!link.HasViewer) return true;   // no viewer — fail-open (neither grid- nor distance-culled)
            if (_gridEnabled && (link.GridSet == null || !link.GridSet.Contains(netId))) return false;   // GridContains — no set means not in the viewer's radius
            if (!pose.Captured) SpawnPose.Capture(entry, ref pose);
            if (!pose.HasTransform) return true;   // no spawn-transform provider — the distance test cannot run (fail-open, the same type check the old inline read had)
            float dx = pose.Px - link.Viewer.X, dy = pose.Py - link.Viewer.Y, dz = pose.Pz - link.Viewer.Z;
            if (dx * dx + dy * dy + dz * dz > cull * cull) return false;
            return true;
        }

        /// <summary>
        /// Per-object visibility refresh — tracks per-connection relevancy changes and returns whether anything
        /// is relevant. A scene object's first evaluation silently seeds only (P2 contract — after registration,
        /// only subsequent change deltas are sent). Re-entry (irrelevant → relevant again) and a dynamic
        /// object's first evaluation (the client doesn't have it) restore the baseline with a spawn/full state —
        /// preventing loss of deltas missed while irrelevant.
        /// </summary>
        private bool UpdateVisibility(ulong netId, ServerObjectEntry entry, IReadOnlyList<ServerConnection> conns, out ulong lowMask)
        {
            lowMask = 0;
            // R5 — the inline low-64 recipient word (bit i = connection i is relevant) is accumulated below in the branch that
            // already decides each connection, replacing the caller's min(C,64)-wide rescan of a bool scratch. Bit-identical
            // verdict (C<64, C==64, C>64, i==63: the bit is only set where the per-connection result is relevant).
            // R4/P1 — the connection's loop invariants (connId's visibility sets, viewer position, grid membership) are resolved
            // on the first object that reaches it and then reused for every remaining object of the tick. The per-connection
            // verdict is unchanged: the same sets are mutated in place, and the same IsRelevant inputs are read. A viewer moved
            // by SetViewerPosition DURING this pass therefore takes effect on the NEXT tick (it used to be re-read per object — the
            // documented, accepted trade: one dictionary probe per connection per tick instead of one per (object × connection)).
            if (_visibilityCells.Length < conns.Count) _visibilityCells = new VisibilityCell[conns.Count];
            var cells = _visibilityCells;
            int overflowWords = (conns.Count - 1) / 64;
            if (_relevanceOverflowScratch.Length < overflowWords) _relevanceOverflowScratch = new ulong[overflowWords];
            Array.Clear(_relevanceOverflowScratch, 0, overflowWords);
            bool anyRelevant = false;
            SpawnPose pose = default;   // R1-F10 — one spawn read per object for the whole connection pass (uncaptured until a cull test needs it)
            for (int i = 0; i < conns.Count; i++)
            {
                var conn = conns[i];
                if (conn.Disconnected || !conn.VersionApproved || conn.AwaitingSceneReady)
                {
                    continue;   // blocked connections neither receive re-entry baselines nor seed visibility before catch-up
                }
                ref var cell = ref cells[i];
                cell.Seen ??= GetVisibleSet(conn.ConnId);   // P1 — created on the first object that reaches the connection, exactly as before
                if (IsRelevant(entry, conn, netId, ref pose, ref cell.Link))
                {
                    anyRelevant = true;
                    if (i < 64) lowMask |= 1ul << i;   // the caller's inline recipient word, decided here instead of rescanned
                    else _relevanceOverflowScratch[i / 64 - 1] |= 1ul << (i % 64);
                    cell.EverSeen ??= GetEverVisibleSet(conn.ConnId);
                    bool everNew = cell.EverSeen.Add(netId);
                    if (cell.Seen.Add(netId) && (!everNew || entry.IsDynamic))
                        SendVisibilityState(conn, netId, entry);   // re-entry baseline restore · dynamic object creation
                }
                else
                {
                    if (cell.Seen.Remove(netId)) InvalidateDeferredRecipient(netId, conn.ConnId);   // prune even while budget-starved; peers keep their queued changes
                }
            }
            return anyRelevant;
        }

        /// <summary>Sends a relevancy transition — the same entry baseline as catch-up (ownership notice first, then spawn/full state), outside the budget.</summary>
        private void SendVisibilityState(ServerConnection conn, ulong netId, ServerObjectEntry entry)
            => SendBaseline(conn, netId, entry, invalidateDeferred: true);

        private HashSet<ulong> GetVisibleSet(long connId)
        {
            if (!_visible.TryGetValue(connId, out var set))
                _visible[connId] = set = new HashSet<ulong>();
            return set;
        }

        private HashSet<ulong> GetEverVisibleSet(long connId)
        {
            if (!_everVisible.TryGetValue(connId, out var set))
                _everVisible[connId] = set = new HashSet<ulong>();
            return set;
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

        /// <summary>
        /// Raises a lifecycle event — isolates subscribers (the first exception never silences the rest) and
        /// rethrows the last exception afterwards.
        /// The rethrown exception is logged by the main-pump guard (driver/generated code catch), and remaining
        /// pump work resumes next frame.
        /// </summary>
        private static void RaiseLifecycle(Action<long> handlers, long connId)
        {
            Exception? last = IsolateSubscriberFaults(handlers, connId);
            if (last != null) ExceptionDispatchInfo.Capture(last).Throw();   // preserves the original stack trace — lifecycle events rethrow (the Unity layer logs); the SCENE GATE event logs instead (see RaiseAllClientsSceneLoaded)
        }

        /// <summary>
        /// Raises <see cref="AllClientsSceneLoaded"/> with the same per-subscriber isolation as the connection lifecycle
        /// events, but the fault is LOGGED instead of rethrown (F13). The gate runs from OnClientSceneLoaded's finally, so
        /// rethrowing here would replace the exception already unwinding from the report (a ClientConnected subscriber
        /// fault) with the gate subscriber's — the caller's fault must stay the one the driver sees. LogFault keeps the
        /// subscriber fault observable without touching control flow; the transition itself already completed (the pending
        /// scene is cleared before the raise), so the gate never wedges on a faulty subscriber.
        /// </summary>
        private void RaiseAllClientsSceneLoaded(string scene)
        {
            Exception? last = IsolateSubscriberFaults(AllClientsSceneLoaded, scene);
            if (last != null) UniNetEnvironment.LogFault(last);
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

        /// <summary>One (netId, subId, methodId, payload) slot in a per-connection replication batch.</summary>
        private readonly struct ReplicateEntry
        {
            public ReplicateEntry(ulong netId, byte subId, int methodId, byte[] payload)
            {
                NetId = netId; SubId = subId; MethodId = methodId; Payload = payload;
            }

            public ulong NetId { get; }
            public byte SubId { get; }
            public int MethodId { get; }
            public byte[] Payload { get; }

            /// <summary>Bytes this entry occupies in the batch blob — payload + netId(8) + subId(1) + methodId(4) + length(4).</summary>
            public int WireBytes => Payload.Length + 17;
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

        /// <summary>Encodes one isOwner variant of the per-sub spawn state — the same bytes SendSpawnState has always produced.</summary>
        private static SpawnPayload EncodeSpawnState(ServerObjectEntry entry, bool isOwner)
        {
            var typeKeys = new ulong[entry.Subs.Length];
            var states = new byte[entry.Subs.Length][];
            for (int i = 0; i < entry.Subs.Length; i++)
            {
                typeKeys[i] = entry.Subs[i].TypeKey;
                states[i] = entry.Subs[i].Replication != null && entry.Subs[i].Replication.HasFields
                    ? TryWriteFull(entry.Subs[i].Replication, entry.Subs[i].Instance, isOwner)
                    : Array.Empty<byte>();
            }
            return new SpawnPayload { TypeKeys = typeKeys, States = states };
        }

        /// <summary>Assembles the spawn message for ONE receiver — [7 transform values][sub count][per-sub typeKey + full state] (sub slots implied by order).</summary>
        private static void SendSpawnState(IUniNetSystemChannel channel, ulong netId, ServerObjectEntry entry,
            float px, float py, float pz, float qx, float qy, float qz, float qw, bool isOwner)
        {
            var payload = EncodeSpawnState(entry, isOwner);
            channel.SendSpawn(netId, px, py, pz, qx, qy, qz, qw, entry.PrefabId, (byte)entry.Subs.Length, payload.TypeKeys, payload.States);
        }

        private static void GetSpawnTransform(ServerObjectEntry entry,
            out float px, out float py, out float pz, out float qx, out float qy, out float qz, out float qw)
        {
            px = py = pz = 0f;
            qx = qy = qz = 0f;
            qw = 1f;
            if (entry.Instance is IUniNetSpawnTransform provider)
                provider.GetSpawnTransform(out px, out py, out pz, out qx, out qy, out qz, out qw);
        }
    }
}
