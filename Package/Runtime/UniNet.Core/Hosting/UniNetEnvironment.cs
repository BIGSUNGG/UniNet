using System;
using System.Collections.Concurrent;
using System.Threading;

namespace UniNet.Core.Hosting
{
    /// <summary>
    /// Process-wide UniNet environment — holds the server and client runtimes (both in host mode) and the hub
    /// factory registered by generated code. Dispatches received on network threads are queued to the main
    /// thread so Unity objects are touched safely.
    /// </summary>
    public static class UniNetEnvironment
    {
        private static readonly ConcurrentQueue<Action> MainQueue = new();

        // F12 — reserved FIFO for ONE-SHOT cleanup of an ALREADY-ACCEPTED connection (DetachConnection's
        // fallback when the normal queue is saturated). New connections cannot enter while this FIFO is nonempty,
        // even if normal work has made room. Otherwise a throwing normal action could starve cleanup while repeated
        // attach/detach cycles grow an unbounded history queue. Only the already-admitted cohort can add cleanups.
        private static readonly ConcurrentQueue<Action> ReservedMainQueue = new();

        // FR-06 — finite main-queue bound. _mainQueueDepth is incremented before enqueue and decremented at dequeue,
        // so under enqueue races the cap is approximate (a safety bound, not an exact invariant); the drain path is exact.
        private static long _mainQueueDepth;
        private static long _droppedMainActions;
        private static long _rejectedAdmissionsOnReserve;
        private static long _droppedReplicateEntries;
        private static long _reservedCleanupEnqueued;
        private static long _reservedCleanupDrained;

        // F13 — PumpMain reentrancy guard (1 while a pump call is draining on this thread). A callback that pumps again
        // returns immediately: a nested drain would let a requeueing callback stretch one frame without bound. Reset in
        // finally so a throwing action cannot wedge every later pump.
        private static int _pumpingMain;

        // FR-06 — the overflow fault is logged on the FIRST drop and then at most once per 5 seconds (monotonic clock).
        // A dropped queue is a mass event, so one LogFault per rejected action would turn the overflow into a
        // console-flooding amplifier on the thread that is already starving. _droppedMainActions still counts every drop.
        private static long _lastQueueDropLogTicks;
        private const double QueueDropLogWindowSeconds = 5.0;

        /// <summary>FR-06 — default cap on queued main-thread actions (see <see cref="MainQueueCapacity"/>).</summary>
        public const int DefaultMainQueueCapacity = 65536;

        /// <summary>F13 — default per-call drain budget (see <see cref="MainPumpActionBudget"/>).</summary>
        public const int DefaultMainPumpActionBudget = 2048;

        /// <summary>
        /// F13 — maximum number of NORMAL queued actions one <see cref="PumpMain"/> call runs; the rest stay queued in FIFO
        /// order and are carried to the next frame. This bounds the TIME one frame spends pumping (a callback that requeues
        /// work used to stretch a single pump call without limit) exactly like <see cref="MainQueueCapacity"/> bounds its
        /// growth. Read once per call, so a callback changing it takes effect on the NEXT call. <c>0</c> (or negative) =
        /// unlimited — the pre-F13 full drain. Reserved cleanup (<see cref="QueueReservedOnMain"/>) is never budgeted:
        /// disconnect/ownership cleanup must not be deferred by game work.
        /// NOTE (R2-F08): 0 means UNLIMITED <b>here</b>, while 0 in <see cref="MainQueueCapacity"/> means the exact opposite
        /// (nothing may be enqueued at all). The two knobs sit next to each other on purpose — one bounds work per frame, the
        /// other bounds queue growth — so read the right doc before setting either to 0.
        /// </summary>
        public static int MainPumpActionBudget { get; set; } = DefaultMainPumpActionBudget;

        /// <summary>
        /// FR-06 — hard cap on normal actions waiting for <see cref="PumpMain"/> (reserved disconnect cleanup is separate).
        /// A healthy pump drains every frame, so real
        /// depth stays in the tens; the cap exists to keep a blocked or starved main thread from growing the queue without
        /// bound. An action enqueued past the cap is DROPPED but never silently: <see cref="LogFault"/> fires and
        /// <see cref="DroppedMainActions"/> counts it (throwing instead would kill network dispatch threads — the least
        /// destructive explicit failure). Default <see cref="DefaultMainQueueCapacity"/> (≈ a few MB of delegates worst case).
        /// R2-F08 (audit) — <b>0 or negative = EVERY normal enqueue is rejected</b> (the pump is effectively disabled: the
        /// queue can never accept work, so dispatch is refused and <see cref="DroppedMainActions"/> grows). That is the
        /// OPPOSITE of <see cref="MainPumpActionBudget"/>, where 0 = unlimited. There is no "unlimited queue" setting: the
        /// point of the knob is to keep a starved main thread's queue finite. The reserved cleanup FIFO
        /// (<see cref="QueueReservedOnMain"/>) is NOT governed by this cap, so disconnects of already-admitted connections
        /// still clean up even at 0.
        /// </summary>
        public static int MainQueueCapacity { get; set; } = DefaultMainQueueCapacity;

        /// <summary>
        /// FR-06 / R2-F09 — cumulative main-thread actions rejected on the MAIN QUEUE, summed over TWO causes: the queue sat
        /// at <see cref="MainQueueCapacity"/> (pump not keeping up — fault-logged), or a NEW connection admission was refused
        /// because reserved disconnect cleanup was still waiting. The value keeps its pre-R2-F09 meaning as this total, so
        /// existing "&gt; 0 ⇒ 펌프 정체" dashboards keep their numbers; use <see cref="RejectedAdmissionsOnReserve"/> to tell the
        /// two causes apart (it is the admission-backlog subset — the cause that does NOT indicate a stalled pump).
        /// </summary>
        public static long DroppedMainActions => Interlocked.Read(ref _droppedMainActions);

        /// <summary>
        /// R2-F09 — cumulative NEW connection admissions refused because the reserved cleanup FIFO was still non-empty
        /// (<see cref="TryQueueConnectionOnMain"/>). A subset of <see cref="DroppedMainActions"/>, counted separately so a
        /// backlog of disconnects (cleanup history) is not misread as a stalled pump.
        /// </summary>
        public static long RejectedAdmissionsOnReserve => Interlocked.Read(ref _rejectedAdmissionsOnReserve);

        /// <summary>F12 — cumulative one-shot connection cleanups admitted to the reserved FIFO (see <see cref="QueueReservedOnMain"/>).</summary>
        public static long ReservedCleanupCount => Interlocked.Read(ref _reservedCleanupEnqueued);

        /// <summary>F12 — reserved cleanups dequeued by <see cref="PumpMain"/>. Subtract from ReservedCleanupCount for approximate queued reserve depth (not in-flight work).</summary>
        public static long ReservedCleanupDrainedCount => Interlocked.Read(ref _reservedCleanupDrained);

        /// <summary>
        /// FR-06 — cumulative replication/RPC entries dropped at the client apply step (no live object at the
        /// (netId, subId) slot, or an unregistered methodId — version-skew or spawn/destroy races). Counted by the
        /// generated batch/single dispatch paths so the drop is observed instead of silently skipped.
        /// </summary>
        public static long DroppedReplicateEntries => Interlocked.Read(ref _droppedReplicateEntries);

        /// <summary>
        /// FR-06 — whether a main-queue overflow should be fault-logged right now: true for the first overflow, then at
        /// most once per 5-second window (monotonic Stopwatch clock, Interlocked CAS — network threads call this). Split
        /// out of the logging call so the throttle is observable without asserting on log output.
        /// </summary>
        internal static bool ShouldLogMainQueueDrop()
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long window = (long)(System.Diagnostics.Stopwatch.Frequency * QueueDropLogWindowSeconds);
            while (true)
            {
                long last = Interlocked.Read(ref _lastQueueDropLogTicks);
                if (last != 0 && now - last < window) return false;
                if (Interlocked.CompareExchange(ref _lastQueueDropLogTicks, now, last) == last) return true;
            }
        }

        /// <summary>Test hook — rewinds the main-queue drop-log window so the 5-second rollover can be exercised without a sleep (internal test-only style, same as the NetworkServer throttle seams).</summary>
        internal static void AgeMainQueueDropLogThrottleForTests(double seconds)
        {
            long delta = (long)(System.Diagnostics.Stopwatch.Frequency * seconds);
            while (true)
            {
                long last = Interlocked.Read(ref _lastQueueDropLogTicks);
                if (last == 0) return;   // never logged — nothing to rewind
                if (Interlocked.CompareExchange(ref _lastQueueDropLogTicks, last - delta, last) == last) return;
            }
        }

        private static long _lastMalformedMoveInputLogTicks;
        private static long _malformedMoveInputDrops;

        /// <summary>Total move-input payloads dropped because they failed to parse (all connections, since start).</summary>
        public static long MalformedMoveInputDrops => System.Threading.Interlocked.Read(ref _malformedMoveInputDrops);

        /// <summary>
        /// Records one malformed move input and reports whether the fault should be LOGGED right now — first drop plus one
        /// per 5 s (monotonic clock). A client that keeps the sequence advancing can drive a parse failure per input, so a
        /// stack trace per packet would be a remote log-flooding lever (same class as the ServerRpc/system-wire paths).
        /// </summary>
        public static bool ReportMalformedMoveInput()
        {
            System.Threading.Interlocked.Increment(ref _malformedMoveInputDrops);
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long window = (long)(System.Diagnostics.Stopwatch.Frequency * QueueDropLogWindowSeconds);
            while (true)
            {
                long last = System.Threading.Interlocked.Read(ref _lastMalformedMoveInputLogTicks);
                if (last != 0 && now - last < window) return false;
                if (System.Threading.Interlocked.CompareExchange(ref _lastMalformedMoveInputLogTicks, now, last) == last) return true;
            }
        }

        private static long _lastMalformedMoveEnvelopeLogTicks;
        private static long _malformedMoveEnvelopeDrops;

        /// <summary>Total move-input ENVELOPES dropped because they failed to parse (epoch/length prefix), all connections.</summary>
        public static long MalformedMoveEnvelopeDrops => System.Threading.Interlocked.Read(ref _malformedMoveEnvelopeDrops);

        /// <summary>
        /// Records one malformed move envelope and reports whether the fault should be logged now — first drop plus one per
        /// 5 s (monotonic clock). Kept separate from <see cref="ReportMalformedMoveInput"/> so an envelope-level cheat probe
        /// and a payload-level serializer fault stay distinguishable, and neither can log per packet.
        /// </summary>
        public static bool ReportMalformedMoveEnvelope()
        {
            System.Threading.Interlocked.Increment(ref _malformedMoveEnvelopeDrops);
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long window = (long)(System.Diagnostics.Stopwatch.Frequency * QueueDropLogWindowSeconds);
            while (true)
            {
                long last = System.Threading.Interlocked.Read(ref _lastMalformedMoveEnvelopeLogTicks);
                if (last != 0 && now - last < window) return false;
                if (System.Threading.Interlocked.CompareExchange(ref _lastMalformedMoveEnvelopeLogTicks, now, last) == last) return true;
            }
        }

        private static long _lastMalformedMoveEchoLogTicks;
        private static long _malformedMoveEchoDrops;

        /// <summary>Total authoritative state echoes dropped because they failed to decode (state version skew / transport damage).</summary>
        public static long MalformedMoveEchoDrops => System.Threading.Interlocked.Read(ref _malformedMoveEchoDrops);

        /// <summary>
        /// Records one undecodable state echo and reports whether the fault should be logged now — first drop plus one per
        /// 5 s (monotonic clock). A version-skewed server echoes a bad state on every correction, so a stack trace per frame
        /// would repeat for as long as the skew lasts (same containment contract as the move-input paths).
        /// </summary>
        public static bool ReportMalformedMoveEcho()
        {
            System.Threading.Interlocked.Increment(ref _malformedMoveEchoDrops);
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long window = (long)(System.Diagnostics.Stopwatch.Frequency * QueueDropLogWindowSeconds);
            while (true)
            {
                long last = System.Threading.Interlocked.Read(ref _lastMalformedMoveEchoLogTicks);
                if (last != 0 && now - last < window) return false;
                if (System.Threading.Interlocked.CompareExchange(ref _lastMalformedMoveEchoLogTicks, now, last) == last) return true;
            }
        }

        // ── F03 — hitbox rewind fallback telemetry ──

        private static long _lastHitboxRewindAgeLogTicks;
        private static long _hitboxRewindFallbacks;
        private static long _hitboxRewindAgeRejections;

        /// <summary>
        /// F03 — every documented <see cref="UniNet.Unity.NetworkBehaviour.TryGetHistoricalPose"/> fallback (option off, no
        /// buffer, age cap, before the buffer window). A non-zero value alone is NOT a fault: falling back to the current
        /// pose is the contract. Use it to prove the feature is actually running (a request stream that should rewind but
        /// shows only fallbacks means the option or the buffer is missing), and compare it with
        /// <see cref="HitboxRewindAgeRejections"/> to separate benign misses from a latency-budget mismatch.
        /// </summary>
        public static long HitboxRewindFallbacks => System.Threading.Interlocked.Read(ref _hitboxRewindFallbacks);

        /// <summary>
        /// F03 — the age-cap subset of <see cref="HitboxRewindFallbacks"/>. This is the actionable number: every tick here
        /// is a request the server refused as too old, i.e. the game's request instant or <c>MaxRewindSeconds</c> does not
        /// match the measured latency (RTT ≳ 2·(MaxRewindSeconds − interpolationDelay)). Before this counter the rejection
        /// was silent because <c>false</c> is a legal answer, so a total-failure-at-RTT case looked like a healthy rewind.
        /// </summary>
        public static long HitboxRewindAgeRejections => System.Threading.Interlocked.Read(ref _hitboxRewindAgeRejections);

        /// <summary>F03 — counts one documented rewind fallback (see <see cref="HitboxRewindFallbacks"/>).</summary>
        public static void ReportHitboxRewindFallback()
            => System.Threading.Interlocked.Increment(ref _hitboxRewindFallbacks);

        /// <summary>
        /// F03 — counts one age-cap rejection (also a fallback) and returns true when the caller should log the details,
        /// throttled to one line per <see cref="QueueDropLogWindowSeconds"/> so a mis-tuned request stream cannot flood.
        /// </summary>
        public static bool ReportHitboxRewindAgeRejection()
        {
            System.Threading.Interlocked.Increment(ref _hitboxRewindFallbacks);
            System.Threading.Interlocked.Increment(ref _hitboxRewindAgeRejections);
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long window = (long)(System.Diagnostics.Stopwatch.Frequency * QueueDropLogWindowSeconds);
            while (true)
            {
                long last = System.Threading.Interlocked.Read(ref _lastHitboxRewindAgeLogTicks);
                if (last != 0 && now - last < window) return false;
                if (System.Threading.Interlocked.CompareExchange(ref _lastHitboxRewindAgeLogTicks, now, last) == last) return true;
            }
        }

        /// <summary>This process's server runtime (set when the server/host starts).</summary>
        public static NetworkServer Server { get; private set; }

        /// <summary>Raised the moment a server instance is set — on the main thread, BEFORE the server can accept
        /// any connection. Lets scene components (NetSession) hook lifecycle events without a polling race
        /// (a polling hook can lose a fast loopback ClientConnected that pumps before the first Update).</summary>
        public static event Action<NetworkServer> ServerChanged;

        /// <summary>This process's client runtime (set when the client/host starts).</summary>
        public static NetworkClient Client { get; private set; }

        /// <summary>Hub factory produced by the code generator (set by the user assembly's registration hook).</summary>
        public static UniNetHubFactory HubFactory { get; private set; }

        /// <summary>Client hub send slot — the generated client hub registers itself here on connect (assembly-agnostic).</summary>
        public static IUniNetClientSender ClientSender { get; private set; }

        /// <summary>
        /// F01 — interest-filter settings configured before a session starts. <c>UniNetManager.ServerAsync</c> hands this
        /// instance to the new server, so <c>UniNetManager.InterestFilter</c> is both the pre-start configuration slot and
        /// the running server's options. Unset by engine-less hosts that construct NetworkServer directly (they use
        /// <see cref="NetworkServer.InterestFilter"/>).
        /// </summary>
        public static InterestFilterOptions PendingInterestFilter { get; } = new InterestFilterOptions();

        /// <summary>
        /// F09 — this application's writable data directory, set by the engine layer at startup
        /// (<c>Application.persistentDataPath</c>). Core uses it only to resolve relative profiler CSV paths
        /// (<see cref="NetworkProfilerOptions.CsvOutputPath"/>); empty means "resolve relative paths against the working
        /// directory", so engine-less hosts still work.
        /// </summary>
        public static string PersistentDataPath { get; set; } = string.Empty;

        /// <summary>
        /// Protocol version this endpoint declares in the handshake (ADR-0028). Set from UniNetEndpointOptions.ProtocolVersion
        /// by UniNetManager.ClientAsync/HostAsync; the generated client hub sends it on connect. Defaults to UniNetInfo.Version (the
        /// wire-format version, not the package version).
        /// </summary>
        public static string LocalProtocolVersion { get; set; } = UniNetInfo.Version;

        /// <summary>
        /// Game credential this endpoint sends with its wire-7 version declaration (CON-002). Set from
        /// UniNetEndpointOptions.ConnectionCredential by UniNetManager.ClientAsync; the generated client hub appends it to
        /// the declaration payload. Empty (default) sends an empty credential — the server's approval callback decides what
        /// that means (games that gate on a token reject it; open servers pass it).
        /// </summary>
        public static string LocalCredential { get; set; } = string.Empty;

        /// <summary>
        /// Engine-level fault logger — the Unity layer wires UnityEngine.Debug.LogException here at startup so Core
        /// stays engine-agnostic. Core's replication tick routes user-serializer exceptions (custom Write/Read/Equals,
        /// see ADR-0020) through this hook: a faulty serializer skips its sub-object instead of killing the tick.
        /// Defaults to a no-op so engine-less hosts keep compiling.
        /// </summary>
        public static Action<Exception> LogFault { get; set; } = static _ => { };

        /// <summary>
        /// S1 (audit R1-F22) — engine-level WARNING logger, the non-fault sibling of <see cref="LogFault"/>: the Unity layer
        /// wires UnityEngine.Debug.LogWarning here at startup so Core/Unity startup paths can report configuration advice
        /// (e.g. "the server is running the credential path over plaintext transport") without pretending it is a fault and
        /// without Core referencing UnityEngine. Defaults to a no-op so engine-less hosts keep compiling.
        /// </summary>
        public static Action<string> LogWarning { get; set; } = static _ => { };

        /// <summary>Called by generated code to register its hub factory.</summary>
        public static void RegisterHubFactory(UniNetHubFactory factory)
        {
            HubFactory = factory ?? throw new ArgumentNullException(nameof(factory));
        }

        /// <summary>Sets the server runtime (UniNetManager only). Raises ServerChanged synchronously.</summary>
        public static void SetServer(NetworkServer server)
        {
            Server = server;
            ServerChanged?.Invoke(server);
        }

        /// <summary>Sets the client runtime (UniNetManager only).</summary>
        public static void SetClient(NetworkClient client) => Client = client;

        /// <summary>Sets the client hub send slot (generated client hub only).</summary>
        public static void SetClientSender(IUniNetClientSender sender) => ClientSender = sender;

        /// <summary>
        /// Schedules work for the main thread to run (callable from network threads). FR-06 — past
        /// <see cref="MainQueueCapacity"/> the action is dropped with an explicit fault (never a silent loss, never a
        /// throw that would kill the dispatch thread). Fire-and-forget callers that cannot observe the drop should
        /// migrate to <see cref="TryQueueOnMain"/> so the rejection is visible at the call site (F12).
        /// </summary>
        public static void QueueOnMain(Action action) => TryQueueOnMain(action);

        /// <summary>
        /// F12 — explicit accept/reject variant of <see cref="QueueOnMain"/>. Returns false when the main queue is at
        /// <see cref="MainQueueCapacity"/> and the action was NOT scheduled (counted in <see cref="DroppedMainActions"/>,
        /// fault-logged). Callers that must not advance state on a rejected enqueue (connection admission, approval
        /// release) branch on this instead of continuing as if the work were queued.
        /// </summary>
        public static bool TryQueueOnMain(Action action)
        {
            if (action == null) return true;   // same no-op contract as QueueOnMain — nothing to schedule, nothing rejected
            if (Interlocked.Increment(ref _mainQueueDepth) > MainQueueCapacity)
            {
                Interlocked.Decrement(ref _mainQueueDepth);
                Interlocked.Increment(ref _droppedMainActions);
                if (ShouldLogMainQueueDrop())   // FR-06 — throttled: first drop + one per 5 s (the counter above is exact)
                    LogFault(new InvalidOperationException(
                        $"[UniNet] main-thread queue over capacity ({MainQueueCapacity}) — action rejected. PumpMain is not keeping up (blocked or starved main thread); UniNet keeps the queue finite instead of growing without bound."));
                return false;
            }
            MainQueue.Enqueue(action);
            return true;
        }

        /// <summary>Schedules connection admission only if normal capacity is available AND no reserved cleanup is waiting.
        /// The server serializes this check with its detach enqueue under the connection registry gate. Once reserve
        /// work exists, new arrivals cannot replenish the admitted cohort until the reserve drains. R2-F09 — a rejection
        /// from the reserve branch is counted twice on purpose: into <see cref="DroppedMainActions"/> (the historical total,
        /// unchanged) and into <see cref="RejectedAdmissionsOnReserve"/> (the admission-backlog subset, distinct from a
        /// capacity overflow).</summary>
        internal static bool TryQueueConnectionOnMain(Action action)
        {
            if (!ReservedMainQueue.IsEmpty)
            {
                Interlocked.Increment(ref _droppedMainActions);
                Interlocked.Increment(ref _rejectedAdmissionsOnReserve);   // R2-F09 — the admission-backlog subset, so this cause is not mistaken for a stalled pump
                return false;   // AttachConnection returns 0 and closes the transport; rejection is caller-visible
            }
            return TryQueueOnMain(action);
        }

        /// <summary>
        /// F12 — schedules a ONE-SHOT cleanup of an ALREADY-ACCEPTED connection (called by NetworkServer.DetachConnection
        /// only when <see cref="TryQueueOnMain"/> rejected). New connection admission stops at normal capacity OR while
        /// this FIFO is nonempty, so normal work plus the already-admitted cohort bounds pending main-thread work.
        /// Drained FIFO by <see cref="PumpMain"/> after the normal queue — never inline, never on a network thread — and
        /// never subject to <see cref="MainPumpActionBudget"/>: the reserve drains FULLY every pump call (F13).
        /// </summary>
        internal static void QueueReservedOnMain(Action action)
        {
            if (action == null) return;
            ReservedMainQueue.Enqueue(action);
            Interlocked.Increment(ref _reservedCleanupEnqueued);
        }

        /// <summary>FR-06 — counts a dropped apply-time entry (generated dispatch paths; see <see cref="DroppedReplicateEntries"/>).</summary>
        public static void CountDroppedReplicateEntry() => Interlocked.Increment(ref _droppedReplicateEntries);

        /// <summary>Number of normal and reserved actions waiting for the next pump drain (ADR-0029 queue-depth observability).</summary>
        public static int PendingMainActions => MainQueue.Count + ReservedMainQueue.Count;

        /// <summary>
        /// Runs scheduled main-thread work — call from the main thread (the Unity driver Update). F13 — the call is BUDGETED
        /// and NON-REENTRANT: at most <see cref="MainPumpActionBudget"/> normal actions run (the remainder stays queued in
        /// FIFO order for the next frame; the depth counter drops only for actions actually dequeued), and a callback that
        /// calls this method again returns immediately instead of draining the queue nested. Work a callback enqueues is
        /// therefore picked up by the ALREADY RUNNING call only while that call's own budget lasts, so neither a
        /// self-requeueing action nor a pumping callback can make one frame unbounded (FR-06 bounds queue growth at enqueue
        /// time, this bounds time per frame). F12 — after the normal queue the reserved cleanup FIFO drains FULLY regardless
        /// of the budget (disconnect/ownership cleanup is never carried over), in FIFO order. Any throwing action still
        /// aborts this pump call; the work it left behind — including this call's carry-over — resumes on the next call.
        /// </summary>
        public static void PumpMain()
        {
            if (Interlocked.CompareExchange(ref _pumpingMain, 1, 0) != 0) return;   // F13 — nested call: the running loop owns the queue
            try
            {
                int budget = MainPumpActionBudget;   // read once — a callback cannot stretch the call it is running inside
                int drained = 0;
                while ((budget <= 0 || drained < budget) && MainQueue.TryDequeue(out var action))
                {
                    Interlocked.Decrement(ref _mainQueueDepth);   // exact: only dequeued actions count, so a carry-over stays visible in PendingMainActions
                    drained++;
                    action();   // a throw aborts the call; nothing is lost — the dequeued action is the only one consumed
                }
                while (ReservedMainQueue.TryDequeue(out var reserved))
                {
                    Interlocked.Increment(ref _reservedCleanupDrained);
                    reserved();
                }
            }
            finally
            {
                Interlocked.Exchange(ref _pumpingMain, 0);
            }
        }
    }
}
