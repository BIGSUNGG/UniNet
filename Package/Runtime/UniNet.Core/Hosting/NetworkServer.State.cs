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
        private long _baselineSkipped;   // SEC-005 — baseline objects skipped by a policy/transform fault (fault-logged, counter is public)
        private long _visibilitySkipped;   // UNI-PERF-011 — objects skipped for a tick by a visibility/dormancy hook fault (counter is public)
        private long _deliverySkipped;   // UNI-PERF-012 — delta candidates skipped on the delivery pass by a hook/channel fault (counter is public)

        // UNI-PERF-007 — candidates released after a tick are reused instead of re-allocated (a changed sub used to allocate one
        // DeferredDelta per tick). Only non-queued candidates ever enter; queued ones keep their payloads and words.
        private readonly Stack<DeferredDelta> _deltaPool = new();

        // UNI-PERF-008 — the no-argument immediate tick's snapshot buffer, reused across calls (the driver passes its own).
        private readonly List<(ulong NetId, ServerObjectEntry Entry)> _tickSnapshot = new();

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

        // Wire gates + quiet drop accounting live in WireGate (constructed in the ctor with the server's liveness probe).
        private readonly WireGate _wireGate;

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

        // ADR-0035 — scene transition tracking
        private string? _pendingScene;
        private SceneLoadMode _pendingSceneMode;   // ADR-0057 — kind of the in-flight transition
        private string? _currentScene;   // SCN-001 — the last COMPLETED Replace scene: post-completion joiners receive it (previously unrecoverable)
        private readonly List<string> _additiveScenes = new();   // ADR-0057 — COMPLETED additive scenes in load order (joiner replay + unload validation)
        private const int MaxPendingSceneDestroys = 4096;

        // REC-002 — voluntary-leave notices (wire 15) applied to live connections. Quiet observability like
        // _unapprovedRpcDrops: a notice that loses the detach race is counted only by its absence here.
        private long _intentionalLeaves;

        // R31 — baseline full-state sends (catch-up, ownership re-entry, relevance re-entry) ride the SAME wire-13 batch the
        // replication tick uses instead of one reliable message per sub-object. A join in a large world used to push thousands
        // of messages (one writer rent + ToArray copy + main-queue slot each) into a single frame. The batch is on the same
        // ReliableOrdered lane as the single entry it replaced and is always sent after that object's OwnerUpdate/spawn, so
        // per-object ordering is preserved. Main-thread only; flushed by the enclosing operation (or at the byte cap).
        // CONTRACT: every IUniNetSystemChannel implementation must decode wire 13 (SendReplicateBatch) — it already carries the
        // tick's deltas, and it now also carries baselines, so a stubbed batch sender loses join state.
        // SEC-006 — each baseline call owns a LOCAL BatchBuffer; a shared one let a nested ownership baseline flush another
        // recipient's draft. Local buffers also make an exception discard the draft for free.
        private const int BaselineBatchBytes = 1000;   // same per-message cap as the tick batch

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
    }
}
