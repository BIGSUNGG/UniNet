using System;
using System.Collections.Generic;
using MessageProtocol.Serialize;

namespace UniNet.Core.Hosting
{
    /// <summary>
    /// Generic fixed-step movement simulation over game-defined input/state structs (ADR-0038) — the standard
    /// implementation of <see cref="INetworkMoveSimulation"/>. The game injects five static functions:
    /// a pure step rule and the ADR-0020-style Write/Read codecs for input and state. Structs may contain any
    /// value fields (Unity types included) because they never cross assembly boundaries — only their serialized
    /// bytes do; keep them free of reference-type fields so struct copies stay independent.
    /// Determinism contract: Step must depend on (state, position, input, dt) only. Step is called with the SAME
    /// fixed dt on the server and during rollback re-simulation, so stateful rules (gravity/jump velocity, dash
    /// cooldowns, roll windows) reconcile exactly instead of drifting.
    /// </summary>
    public sealed class MoveSimulation<TInput, TState> : INetworkMoveSimulation
        where TInput : struct
        where TState : struct
    {
        /// <summary>One simulation step — advances the movement state and position. Must be a pure function of its arguments (no Time.*, no randomness).</summary>
        public delegate void StepFn(ref TState state, ref float x, ref float y, ref float z, in TInput input, float dt);

        /// <summary>Serializes an input (custom serializer contract — static Write, ADR-0020 shape).</summary>
        public delegate void WriteInputFn(ref MessageBufferWriter w, in TInput input);

        /// <summary>Deserializes an input (custom serializer contract — static Read, ADR-0020 shape). Malformed bytes must throw — the engine drops the input and continues.</summary>
        public delegate TInput ReadInputFn(ref MessageBufferReader r);

        /// <summary>Serializes a state (custom serializer contract — static Write, ADR-0020 shape).</summary>
        public delegate void WriteStateFn(ref MessageBufferWriter w, in TState state);

        /// <summary>Deserializes a state (custom serializer contract — static Read, ADR-0020 shape).</summary>
        public delegate TState ReadStateFn(ref MessageBufferReader r);

        /// <summary>History ring capacity — at the default 60 Hz this covers ~2.1 s of unacknowledged inputs; beyond it reconciliation degrades to a hard snap.</summary>
        private const int HistoryCapacity = 128;

        /// <summary>Server input queue capacity — the client sends one input per step; a deeper backlog means the server is starving and the oldest inputs are dropped (the client converges back via rollback).</summary>
        private const int ServerQueueCapacity = 8;

        private readonly StepFn _step;
        private readonly WriteInputFn _writeInput;
        private readonly ReadInputFn _readInput;
        private readonly WriteStateFn _writeState;
        private readonly ReadStateFn _readState;

        private TInput _input;      // current input — set locally (predicting owner / listen-server host) or adopted from the queue (dedicated server)
        private TState _state;      // authoritative (server) or predicted (owner client)
        private uint _lastSeenSeq;  // server — monotonic guard against stale/replayed inputs

        // MOV-003 — opt-in server input-expiry policy (default 0 = legacy hold-last forever, byte-for-byte today's behavior)
        private readonly int _inputExpirySteps;  // grace window: inputless server steps tolerated before the held input swaps to default(TInput)
        private int _idleSteps;                  // consecutive TickServer steps with an empty queue — reset on adoption, at explicit boundaries (teleport / ownership reset / death gate), and on every SetInput refresh (a live host feed never expires)
        private int _holdSteps;                  // F10 — empty-queue steps since the last compressed adoption (the server already simulated these via hold-last)
        private bool _holdTracking;              // F10 — set by a compressed adoption; off means TickServer never touches _holdSteps (legacy path cost unchanged)

        // server input queue — parsed inputs (deserialized at adoption; malformed payloads never reach the ring)
        private readonly uint[] _qSeq = new uint[ServerQueueCapacity];
        private readonly TInput[] _qData = new TInput[ServerQueueCapacity];
        private int _qHead;         // next write index
        private int _qCount;

        // owner client history ring — (seq, input value, position after the step, state after the step); struct copies, no serialization on replay.
        // The state snapshot (v0.23.0) is what ReconcileState compares against the server's ack echo — the state the
        // owner predicted for that exact sequence, without re-running anything.
        private readonly uint[] _hSeq = new uint[HistoryCapacity];
        private readonly TInput[] _hIn = new TInput[HistoryCapacity];
        private readonly TState[] _hState = new TState[HistoryCapacity];
        private readonly float[] _hX = new float[HistoryCapacity];
        private readonly float[] _hY = new float[HistoryCapacity];
        private readonly float[] _hZ = new float[HistoryCapacity];
        private int _hHead;         // next write index
        private int _hCount;

        /// <summary>Fixed step in seconds (1 / stepsPerSecond).</summary>
        public float StepIntervalSeconds { get; }

        /// <summary>Accepted input payload cap — wire inputs larger than this are rejected before adoption.</summary>
        public int InputCapacityBytes { get; }

        /// <summary>Unacknowledged predicted inputs still in the history ring.</summary>
        public int PendingCount => _hCount;

        /// <summary>Sequence of the last input adopted on the server.</summary>
        public uint LastAdoptedSeq { get; private set; }

        /// <param name="step">Pure step rule — shared by the server and the predicting client (a diverging rule makes prediction error permanent).</param>
        /// <param name="writeInput">Input serializer.</param>
        /// <param name="readInput">Input deserializer.</param>
        /// <param name="writeState">State serializer (echoed to the owner for rollback anchoring).</param>
        /// <param name="readState">State deserializer.</param>
        /// <param name="stepsPerSecond">Fixed simulation rate — 60 renders smoothly with one-step-behind interpolation; lower trades input cadence for bandwidth.</param>
        /// <param name="inputCapacityBytes">Input payload cap (default 64).</param>
        /// <param name="inputExpirySteps">Server-only opt-in starvation bound (MOV-003): after this many consecutive inputless TickServer steps the held input is swapped to default(TInput) — exactly once at the crossing step, then applied every step until a fresh input is adopted — so a disconnected or stalled owner stops driving the object. 0 (default) keeps the legacy hold-last extrapolation forever.</param>
        public MoveSimulation(
            StepFn step,
            WriteInputFn writeInput,
            ReadInputFn readInput,
            WriteStateFn writeState,
            ReadStateFn readState,
            float stepsPerSecond,
            int inputCapacityBytes = 64,
            int inputExpirySteps = 0)
        {
            _step = step ?? throw new ArgumentNullException(nameof(step));
            _writeInput = writeInput ?? throw new ArgumentNullException(nameof(writeInput));
            _readInput = readInput ?? throw new ArgumentNullException(nameof(readInput));
            _writeState = writeState ?? throw new ArgumentNullException(nameof(writeState));
            _readState = readState ?? throw new ArgumentNullException(nameof(readState));
            if (stepsPerSecond <= 0f) throw new ArgumentOutOfRangeException(nameof(stepsPerSecond));
            if (inputCapacityBytes <= 0) throw new ArgumentOutOfRangeException(nameof(inputCapacityBytes));
            if (inputExpirySteps < 0) throw new ArgumentOutOfRangeException(nameof(inputExpirySteps));

            StepIntervalSeconds = 1f / stepsPerSecond;
            InputCapacityBytes = inputCapacityBytes;
            _inputExpirySteps = inputExpirySteps;
        }

        /// <summary>Sets the input used by the next step — call from the game's Update before the driver steps (predicting owner and listen-server host).</summary>
        public void SetInput(in TInput input)
        {
            _input = input;
            _idleSteps = 0;   // MOV-003 (r19 ISSUE-1): a refreshed input is not "inputless" — live host input must never expire
        }

        /// <summary>Replaces the state directly (game-side initialization, custom teleport semantics).</summary>
        public void SetState(in TState state) => _state = state;

        // ── owner client (prediction) ─────────────────────────────

        /// <inheritdoc />
        byte[] INetworkMoveSimulation.PredictStep(uint seq, ref float x, ref float y, ref float z)
        {
            var w = MessageBufferWriter.Create();
            byte[] payload;
            try
            {
                _writeInput(ref w, in _input);   // ref — CS1657 rules out `using var`, so the finally returns the pooled buffer
                payload = w.ToArray();   // fresh exact-size array — safe to hand to the async send path
            }
            finally { w.Dispose(); }

            _step(ref _state, ref x, ref y, ref z, in _input, StepIntervalSeconds);

            // record AFTER the step — the stored position is what the server should echo for this seq
            _hSeq[_hHead] = seq;
            _hIn[_hHead] = _input;
            _hState[_hHead] = _state;
            _hX[_hHead] = x; _hY[_hHead] = y; _hZ[_hHead] = z;
            _hHead = (_hHead + 1) % HistoryCapacity;
            if (_hCount < HistoryCapacity) _hCount++;
            return payload;
        }

        /// <inheritdoc />
        bool INetworkMoveSimulation.TryGetPredicted(uint seq, out float x, out float y, out float z)
        {
            int tail = (_hHead - 1 + HistoryCapacity) % HistoryCapacity;
            for (int i = 0; i < _hCount; i++)
            {
                int idx = (tail - i + HistoryCapacity * 2) % HistoryCapacity;
                if (_hSeq[idx] == seq) { x = _hX[idx]; y = _hY[idx]; z = _hZ[idx]; return true; }
                if (_hSeq[idx] < seq) break;   // entries are stored in increasing seq order — everything older cannot match
            }
            x = y = z = 0f;
            return false;
        }

        /// <inheritdoc />
        void INetworkMoveSimulation.DiscardThrough(uint ackSeq) => Compact(ackSeq);

        /// <inheritdoc />
        void INetworkMoveSimulation.Rollback(uint ackSeq, byte[] serverState, float serverX, float serverY, float serverZ, ref float x, ref float y, ref float z)
        {
            bool found = IndexOfSeq(ackSeq) >= 0;
            RestoreStateCore(serverState);
            x = serverX; y = serverY; z = serverZ;

            if (found)
            {
                // replay unacknowledged inputs (seq > ackSeq, oldest first) — refreshing their snapshots (position AND
                // state, v0.23.0) so the NEXT ack compares against exactly what this replay produced
                int oldest = (_hHead - _hCount + HistoryCapacity) % HistoryCapacity;
                for (int i = 0; i < _hCount; i++)
                {
                    int idx = (oldest + i) % HistoryCapacity;
                    if (_hSeq[idx] <= ackSeq) continue;
                    TInput input = _hIn[idx];
                    _step(ref _state, ref x, ref y, ref z, in input, StepIntervalSeconds);
                    _hState[idx] = _state;
                    _hX[idx] = x; _hY[idx] = y; _hZ[idx] = z;
                }
            }

            Compact(ackSeq);   // acked inputs (a prefix of the ring — sequences only increase) are dropped; not-found leaves an empty ring (hard snap)
        }

        /// <inheritdoc />
        bool INetworkMoveSimulation.ReconcileState(uint ackSeq, byte[] serverState, float serverX, float serverY, float serverZ, ref float x, ref float y, ref float z)
        {
            // FR-05 — the caller has already judged the positions consistent; decide the STATE question exactly:
            // compare the snapshot predicted for ackSeq against the server's echo and replay only on real divergence.
            // An agreeing ack costs one lookup + one state serialization + a byte compare — never a re-simulation.
            int idx = IndexOfSeq(ackSeq);
            if (idx < 0 || StateMatchesAt(idx, serverState))
                return false;   // no anchor (outside the ring — the caller's hard-snap path owns stale windows) / exact agreement
            ((INetworkMoveSimulation)this).Rollback(ackSeq, serverState, serverX, serverY, serverZ, ref x, ref y, ref z);
            return true;
        }

        // ── server (authority) ────────────────────────────────────

        /// <inheritdoc />
        void INetworkMoveSimulation.AdoptInput(uint seq, byte[] payload)
        {
            if (payload == null) return;   // null is "no input" — not a malformed payload, so it must not touch the fault counter
            ((INetworkMoveSimulation)this).AdoptInput(seq, new System.ReadOnlySpan<byte>(payload));
        }

        /// <inheritdoc />
        void INetworkMoveSimulation.AdoptInput(uint seq, System.ReadOnlySpan<byte> payload)
            => AdoptCore(seq, payload, 0);

        /// <inheritdoc />
        void INetworkMoveSimulation.AdoptInput(uint seq, System.ReadOnlySpan<byte> payload, int holdCount)
            => AdoptCore(seq, payload, holdCount);

        /// <summary>
        /// Shared adoption path. <paramref name="holdCount"/> 0 = legacy per-step message (existing behavior untouched).
        /// A positive count is a compressed message: the server subtracts the empty-queue steps it already simulated via
        /// hold-last and enqueues the remaining steps under reconstructed sequence numbers, so TickServer acks each step
        /// exactly as the uncompressed stream would. Compression is honored only when the option is on and the MOV-003
        /// input-expiry policy is off (expiry swaps the held input to default, so the hold-last steps are not the same
        /// input — the legacy path is the safe fallback).
        /// </summary>
        private void AdoptCore(uint seq, System.ReadOnlySpan<byte> payload, int holdCount)
        {
            if (seq <= _lastSeenSeq) return;   // stale or replayed (reliable-ordered delivery keeps order; the guard is defense in depth)
            if (payload.Length > InputCapacityBytes) return;   // rejected upstream by Validate — belt and braces
            try
            {
                var r = new MessageBufferReader(payload);
                TInput input = _readInput(ref r);
                bool compressed = holdCount > 0
                    && UniNetMoveInputCompression.Options.Enabled
                    && _inputExpirySteps == 0;
                if (!compressed)
                {
                    Enqueue(seq, input);
                    _holdSteps = 0;
                    // Compression-on streams start with a count-1 message on the legacy layout; track hold steps from it,
                    // otherwise the first heartbeat would reconstruct steps the server already hold-simulated. Off — or
                    // MOV-003 expiry on (the compressed path is never taken) — stays false, so TickServer never touches
                    // _holdSteps there (F10 N-4).
                    _holdTracking = UniNetMoveInputCompression.Options.Enabled && _inputExpirySteps == 0;
                }
                else
                {
                    int owed = holdCount - _holdSteps;
                    if (owed <= 0 && holdCount > 1)
                    {
                        // A heartbeat whose steps this server already simulated with hold-last (the queue is empty in this
                        // branch): adopt the value for the next tick and acknowledge the sequence the client has reached.
                        // Only a multi-step count may take this path — see below.
                        _input = input;
                        LastAdoptedSeq = seq;
                    }
                    else
                    {
                        // Reconstruct the skipped sequence numbers, one per future tick. A count-1 message with no owed
                        // budget still contributes exactly one step: two changed inputs can arrive between two server
                        // ticks, and the second one must not overwrite the first (determinism contract — the compressed
                        // stream must simulate the same inputs as the uncompressed one). Never reconstruct before seq 1
                        // (malformed/hostile count).
                        int steps = owed > 0 ? owed : 1;
                        uint maxOwed = (uint)Math.Min((long)steps, (long)seq);
                        uint first = seq - maxOwed + 1;
                        uint afterSeen = _lastSeenSeq + 1;   // _lastSeenSeq < seq here, so no overflow
                        if (first < afterSeen) first = afterSeen;   // never re-simulate an already-seen sequence
                        uint s = first;
                        while (true)
                        {
                            Enqueue(s, input);
                            if (s == seq) break;
                            s++;
                        }
                    }
                    _holdSteps = 0;
                    _holdTracking = true;
                }
                _lastSeenSeq = seq;
            }
            catch (System.Exception ex)
            {
                // malformed payload — dropped (the sender's next well-formed input continues the stream), but observable:
                // a client spraying parse failures is a version mismatch or a cheat probe. The sequence guard does not stop
                // it (a failing parse never advances _lastSeenSeq), so the fault log is throttled (first + one per 5 s) and
                // counted — a stack trace per input would be a remote console-flooding lever.
                if (UniNetEnvironment.ReportMalformedMoveInput())
                    UniNetEnvironment.LogFault(ex);
            }
        }

        private void Enqueue(uint seq, in TInput input)
        {
            if (_qCount == ServerQueueCapacity)
            {
                // server is starving — drop the oldest input; the client's rollback will converge on the next ack
                _qHead = (_qHead + 1) % ServerQueueCapacity;
                _qCount--;
            }
            int slot = (_qHead + _qCount) % ServerQueueCapacity;
            _qSeq[slot] = seq;
            _qData[slot] = input;
            _qCount++;
        }

        /// <inheritdoc />
        void INetworkMoveSimulation.TickServer(ref float x, ref float y, ref float z)
        {
            if (_qCount > 0)
            {
                _input = _qData[_qHead];
                LastAdoptedSeq = _qSeq[_qHead];
                _qHead = (_qHead + 1) % ServerQueueCapacity;
                _qCount--;
                _idleSteps = 0;   // fresh input — the expiry window restarts (MOV-003)
            }
            else
            {
                if (_holdTracking) _holdSteps++;   // F10 — hold-last steps the server has already simulated; a later heartbeat subtracts them
                if (_inputExpirySteps > 0 && ++_idleSteps == _inputExpirySteps)
                {
                    // MOV-003 — the input stream has been absent for the configured grace window: hold-last ends and a
                    // neutral default input takes over. Swapped exactly once at the crossing step (never re-swapped
                    // while starving), then applied every step — default stays default, so every step is identical
                    // and deterministic (ADR-0038). The next adoption above re-arms hold-last.
                    _input = default;
                }
            }
            _step(ref _state, ref x, ref y, ref z, in _input, StepIntervalSeconds);   // empty queue → re-apply the latest input (hold-last extrapolation; with inputExpirySteps > 0 the held input becomes default(TInput) once the window elapses — MOV-003)
        }

        /// <inheritdoc />
        byte[] INetworkMoveSimulation.WriteState()
        {
            var w = MessageBufferWriter.Create();
            try
            {
                _writeState(ref w, in _state);
                return w.ToArray();
            }
            finally { w.Dispose(); }   // R1-F09 — the rented buffer returns on every path (ToArray already copied)
        }

        private void RestoreStateCore(byte[] blob)
        {
            if (blob == null || blob.Length == 0)
            {
                _state = default;
                return;
            }
            try
            {
                var r = new MessageBufferReader(blob);
                _state = _readState(ref r);
            }
            catch (System.Exception ex)
            {
                // Corrupt echo (never expected from the server) — a defined reset beats a stuck arc, and the fault log is
                // throttled: a version-skewed server echoes a bad state on every correction, so a stack trace per frame would
                // repeat for as long as the skew lasts.
                if (UniNetEnvironment.ReportMalformedMoveEcho())
                    UniNetEnvironment.LogFault(ex);
                _state = default;
            }
        }

        /// <inheritdoc />
        void INetworkMoveSimulation.OnTeleport()
        {
            _state = default;
            _input = default;
            _qHead = 0;
            _qCount = 0;
            _idleSteps = 0;   // fresh expiry window for the next stream (MOV-003)
            _holdSteps = 0;   // F10 — a teleport starts a fresh compression window
            _holdTracking = false;
            _hHead = 0;
            _hCount = 0;
        }

        /// <inheritdoc />
        public void ResetOwnershipStream()
        {
            _qHead = 0;
            _qCount = 0;
            _hHead = 0;
            _hCount = 0;
            _lastSeenSeq = 0;      // the tenure guard restarts — the new owner's stream may begin at seq 1 (MOV-001)
            LastAdoptedSeq = 0;
            _idleSteps = 0;        // the new tenure starts with a fresh input-expiry window (MOV-003) — a handoff must not inherit the previous owner's starvation clock
            _holdSteps = 0;        // F10 — the new owner's compression window starts clean
            _holdTracking = false;
            // deliberately NOT touching _state (authoritative game state survives the handoff — the contract
            // difference from OnTeleport above) nor _input (hold-last continues until the new owner's first input
            // arrives or the opt-in input-expiry window elapses — MOV-003)
        }

        /// <inheritdoc />
        void INetworkMoveSimulation.DropPendingHistory()
        {
            // Death-gate cleanup (MOV-002) — clears ONLY the server queue cursors and the owner history ring.
            // _state/_input are deliberately preserved (the contract difference from OnTeleport above): the gate
            // (death cutscene) must not erase live game state (e.g. the paused velocity a cutscene resumes into),
            // and the owner's position self-aligns afterwards — a death-window ack misses the empty ring and
            // hard-snaps, and pending==0 on re-enable lets the unchanged teleport re-anchor adopt the respawn
            // position.
            _qHead = 0;
            _qCount = 0;
            _idleSteps = 0;   // fresh expiry window after the gate (MOV-003) — the resumed stream is not pre-spent by pre-gate starvation
            _holdSteps = 0;   // F10 — the gate drops pending compressed state too
            _holdTracking = false;
            _hHead = 0;
            _hCount = 0;
        }

        // ── internals ─────────────────────────────────────────────

        private int IndexOfSeq(uint seq)
        {
            int oldest = (_hHead - _hCount + HistoryCapacity) % HistoryCapacity;
            for (int i = 0; i < _hCount; i++)
            {
                int idx = (oldest + i) % HistoryCapacity;
                if (_hSeq[idx] == seq) return idx;
            }
            return -1;
        }

        /// <summary>Exact state comparison at a history slot: serializes the snapshot predicted for that sequence and
        /// byte-compares it against the server's echo. A null/empty echo means the server's default state (the wire
        /// convention <see cref="RestoreStateCore"/> applies when restoring).</summary>
        private bool StateMatchesAt(int idx, byte[] serverState)
        {
            if (serverState == null || serverState.Length == 0)
                return EqualityComparer<TState>.Default.Equals(_hState[idx], default);
            var w = MessageBufferWriter.Create();
            byte[] local;
            try
            {
                _writeState(ref w, in _hState[idx]);
                local = w.ToArray();
            }
            finally { w.Dispose(); }   // R1-F09 — the rented buffer returns on every path (ToArray already copied)
            if (local.Length != serverState.Length) return false;
            for (int i = 0; i < local.Length; i++)
                if (local[i] != serverState[i]) return false;
            return true;
        }

        /// <summary>Compacts the ring by dropping entries with Seq &lt;= cutoff. Sequences only increase, so the dropped set is a prefix — a single in-place pass suffices (the write cursor can never overtake the read cursor).</summary>
        private void Compact(uint cutoff)
        {
            if (_hCount == 0) return;
            int oldest = (_hHead - _hCount + HistoryCapacity) % HistoryCapacity;
            int write = oldest;
            int newCount = 0;
            for (int i = 0; i < _hCount; i++)
            {
                int idx = (oldest + i) % HistoryCapacity;
                if (_hSeq[idx] <= cutoff) continue;
                if (write != idx)
                {
                    _hSeq[write] = _hSeq[idx];
                    _hIn[write] = _hIn[idx];
                    _hState[write] = _hState[idx];
                    _hX[write] = _hX[idx]; _hY[write] = _hY[idx]; _hZ[write] = _hZ[idx];
                }
                write = (write + 1) % HistoryCapacity;
                newCount++;
            }
            _hHead = write;
            _hCount = newCount;
        }
    }
}
