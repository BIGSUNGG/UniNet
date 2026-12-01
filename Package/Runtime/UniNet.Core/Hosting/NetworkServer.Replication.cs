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
        /// Replication tick (call from the driver Update) — picks only changed [Replicated] fields per sub-object
        /// and sends deltas per receive group (OwnerOnly/SkipOwner).
        /// The driver can share ghost sweeps and snapshots to limit copying to once per frame.
        /// Without a time argument it runs in immediate mode (no rate, starvation, or budget policy) — the P2-compatible path.
        /// </summary>
        public void TickReplication()
        {
            // UNI-PERF-008 — the snapshot buffer is reused; the re-entrancy guard runs BEFORE it is filled so a nested call
            // cannot overwrite the outer tick's input.
            if (_tickActive) throw new InvalidOperationException(TickReentrancyMessage);
            SnapshotObjects(_tickSnapshot);
            TickReplication(_tickSnapshot);
        }

        private const string TickReentrancyMessage =
            "[UniNet] TickReplication은 재진입할 수 없습니다 — 훅/콜백에서 직접 호출하지 마세요(replication tick)";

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
                throw new InvalidOperationException(TickReentrancyMessage);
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
            ResetSendVerdicts();   // F01 — receiver-filter verdicts are valid for exactly one replication frame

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
                    ulong relevantMask;
                    try
                    {
                        if (!UpdateVisibility(netId, entry, connections, out relevantMask)) continue;
                    }
                    catch (Exception fault)
                    {
                        ReportVisibilitySkip(netId, fault);
                        continue;   // UNI-PERF-011 — this object is skipped for the frame, the rest of the tick still runs
                    }
                    // R5 — the overflow slice (Array.Copy + arena cursor advance) is only needed once this object actually yields a
                    // candidate; every sub candidate of the object shares the same slice, so one lazy capture covers them all.
                    bool captured = false;

                    // UNI-PERF-013 — the class-wide isolation rule. EVERY user policy read for this object is done once, here,
                    // through the single guarded access path (TryReadPolicy) and BEFORE anything produces a delta. A hook that
                    // throws therefore costs this object and nothing else (counted + throttled), and because no snapshot has
                    // advanced yet the next tick reproduces the identical delta — no delta is lost, and no field diverges from a
                    // snapshot that moved for a payload the hook then killed.
                    //
                    // Everything below is user code that is already isolated per call (CompareAndWriteDelta, TryWriteFull) plus
                    // pool bookkeeping — no channel call — so the transport-fault abort contract stays exactly as it was, and a
                    // hook read added to this body later still has one place to go through.
                    if (!TryReadPolicy(netId, 0, entry.Instance, deliveryPass: false, out var view)) continue;
                    if (view.Dormant) continue;   // dormant — skip delta compare (flushing dormancy sends the accumulated changes)

                    float hz = view.UpdateFrequencyHz;
                    for (byte subId = 0; subId < entry.Subs.Length; subId++)
                    {
                        var sub = entry.Subs[subId];
                        var handler = sub.Replication;
                        if (handler == null || !handler.HasFields) continue;
                        if (timed && hz > 0f && time < sub.NextReplicateTime) continue;   // rate not due yet — snapshot kept, changes go on the due tick

                        bool unreliableSub = view.Delivery == Delivery.Unreliable;
                        DeferredDelta baselineCandidate = null;   // UNI-PERF-014 — set only when this tick produced the periodic full-state baseline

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
                                sub.LastBaselineTime = time;   // the interval restarts from this tick whether or not the write below succeeds
                                // UNI-PERF-014 — serialize BEFORE committing the send. One candidate carries both receive groups, so a
                                // full that faulted for EITHER group is not a complete replacement for that group's recipients (its
                                // payload is null and the delivery pass drops it for them), while the compare's delta below is the
                                // tick's only remaining representation of the change. A faulted write therefore schedules NO baseline —
                                // the delta goes out alone, exactly as before this fix, and the next interval retries the heal.
                                byte[] fullOwner = TryWriteFull(handler, sub.Instance, true, out bool ownerFullFaulted);
                                byte[] fullOthers = TryWriteFull(handler, sub.Instance, false, out bool othersFullFaulted);
                                if (!ownerFullFaulted && !othersFullFaulted)
                                {
                                    sub.QuiescenceResent = true;   // this full baseline already heals a lost final delta — no extra quiescence resend for the current quiet stretch
                                    if (!captured) { CaptureObjectOverflow(connections.Count); captured = true; }   // R5 — first candidate of this object owns the capture
                                    baselineCandidate = AddPendingCandidate(netId, subId, handler.MethodId, fullOwner, fullOthers,
                                        sub.Instance.GetType(), view.Priority, time, relevantMask, forceReliable: true);
                                }
                            }
                        }

                        byte[] toOwner, toOthers;
                        object[] before = sub.Snapshot;   // UNI-PERF-013 — pre-compare baseline, handed to the candidate below
                        long serializeStarted = NetworkProfiling.BeginSerialization();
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
                        finally
                        {
                            NetworkProfiling.EndSerialization(serializeStarted);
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
                                AddPendingCandidate(netId, subId, handler.MethodId,
                                    TryWriteFull(handler, sub.Instance, true), TryWriteFull(handler, sub.Instance, false),
                                    sub.Instance.GetType(), view.Priority, time, relevantMask, forceReliable: true);
                            }
                            continue;
                        }
                        if (baselineCandidate != null)
                        {
                            // UNI-PERF-014 — one representation per sub per tick. The baseline above was produced BEFORE this
                            // compare and already carries the whole sub state (WriteFull covers every replicated field of the
                            // sub-object, collections as a tag-1 full replacement), so sending this compare's delta too means a
                            // FastArray op sequence (tag 0) lands on the Sequenced lane and is applied AFTER the reliable
                            // baseline (reliable flush precedes sequenced): Insert duplicates, RemoveAt deletes the wrong
                            // element, and the advanced snapshot leaves nothing to repair it until the next baseline. The
                            // compare already advanced the snapshot, so the suppressed delta is not lost — the full carries the
                            // very same state. Its (before, advanced) pair rides the baseline instead, so a baseline the
                            // delivery pass drops (hook fault) still re-produces this delta next tick (UNI-PERF-013), and a
                            // baseline whose own WriteFull faulted above never becomes a candidate at all.
                            baselineCandidate.SnapshotRollback = (before, sub.Snapshot);
                            continue;
                        }
                        if (timed && hz > 0f) sub.NextReplicateTime = time + 1f / hz;

                        if (timed) sub.LastChangeTime = time;
                        sub.QuiescenceResent = false;
                        bool flushReliable = sub.NextSendReliable;
                        sub.NextSendReliable = false;

                        if (!captured) { CaptureObjectOverflow(connections.Count); captured = true; }
                        // UNI-PERF-013 — the compare's (before, advanced) snapshot pair travels with the candidate, so a delivery-pass
                        // hook fault can put the pre-compare reference back (the generated compare assigns a FRESH array, so the undo is
                        // exact) and the next tick re-produces this very delta instead of losing it with a snapshot that already moved.
                        AddPendingCandidate(netId, subId, handler.MethodId, toOwner, toOthers, sub.Instance.GetType(),
                            view.Priority, timed ? time : 0, relevantMask, flushReliable, (before, sub.Snapshot));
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
                    // UNI-PERF-013 — the delivery pass runs user code for every candidate: dormancy and delivery mode through
                    // TryReadPolicy, and IsNetworkRelevant / NetworkCullDistance / SpawnPose through IsRelevant. One throwing
                    // hook — deterministic every tick once its deferral is carried in from the previous tick — must cost only
                    // that candidate: the remaining candidates and the tail flush still complete. Mirrors the object-pass
                    // isolation above, and both passes read policy through the same single access path.
                    //
                    // The isolation covers USER CALLBACKS only, hence the hookCall filter on the one remaining inline callback
                    // (IsRelevant): a channel send fault is an engine / transport failure and callers rely on it aborting the tick
                    // (the tick finally then hands pooled ownership back on the abort path — CoreInvariantRegressionTests).
                    int spent = 0;   // debited in finally: a faulted candidate still pays for every recipient it reached
                    bool hookCall = false;
                    try
                    {
                        // R2-F06 — lock-free registry read: the tick runs on the main thread and every _objects mutation
                        // (RegisterSceneObject / RegisterDynamicObject / DestroyObject) is reachable only from main-thread
                        // paths, so contending on _gate per candidate (2000 locks a tick, against the DRPC dispatch thread's
                        // Get/GetEntry) bought nothing. The public GetEntry keeps its lock for the off-main callers.
                        var entry = TryGetEntryNoLock(item.NetId);
                        if (entry == null) { item.ReleaseRecipients(); continue; }   // destroyed mid-tick — drop the deferral

                        // UNI-PERF-013 — the SAME guarded access path the object pass uses; a throw here rejects this candidate
                        // alone (counted + throttled), and SkipCandidate hands its pre-compare snapshot back so the next tick
                        // re-produces the very same delta.
                        if (!TryReadPolicy(item.NetId, item.SubId, entry.Instance, deliveryPass: true, out var view))
                        {
                            SkipCandidate(item, spent);
                            continue;
                        }
                        if (view.Dormant)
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

                        bool unreliable = !item.ForceReliable && view.Delivery == Delivery.Unreliable;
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
                                hookCall = true;
                                bool relevant = IsRelevant(entry, conn, item.NetId, ref pose);
                                hookCall = false;
                                if (!relevant) continue;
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
                    }
                    catch (Exception fault) when (hookCall)
                    {
                        // A user callback threw: skip this candidate only. An entry that already reached the queue (DeferDelta's
                        // replace-in-place path sets Queued before ForceSendHeld) keeps its pooled words for the next tick; every
                        // other candidate hands its pre-compare snapshot back first (UNI-PERF-013) so the change it carried is
                        // re-produced next tick instead of disappearing with the advanced snapshot. Engine/transport faults miss
                        // the filter and still abort the tick, as before.
                        ReportDeliverySkip(item.NetId, item.SubId, fault);
                        SkipCandidate(item, spent);
                    }
                    finally
                    {
                        // Budget accounting stays honest on the fault path: recipients reached before the throw were transmitted,
                        // so they must not be re-spent by the next candidate — otherwise a deterministic fault would silently
                        // disable the budget for the recipients it keeps reaching. A deferral (spent == 0) pays nothing.
                        if (spent > 0)
                        {
                            budgetLeft = Math.Max(0, budgetLeft - spent);
                            if (_typeBudgetLeft.TryGetValue(item.SenderType, out int typeRemaining))
                                _typeBudgetLeft[item.SenderType] = Math.Max(0, typeRemaining - spent);
                        }
                    }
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
                // A hook/channel fault may abort anywhere; only retained queue entries keep pool ownership. Every other
                // candidate returns to the reuse pool with its payload views dropped (UNI-PERF-007).
                foreach (var item in _pending)
                    if (!item.Queued) RetireDelta(item);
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

        /// <summary>
        /// UNI-PERF-007 — builds one tick candidate from the reuse pool. The payload views, group priority and this object's
        /// already-captured relevance words are exactly what the previous object initializer read; Seq is assigned here.
        /// </summary>
        private DeferredDelta AddPendingCandidate(ulong netId, byte subId, int methodId, byte[] owner, byte[] others, Type senderType,
            float priority, double enqueuedAt, ulong relevantMask, bool forceReliable,
            (object[] Before, object[] Advanced)? snapshotRollback = null)
        {
            var item = _deltaPool.Count > 0 ? _deltaPool.Pop() : new DeferredDelta();
            item.NetId = netId;
            item.SubId = subId;
            item.MethodId = methodId;
            item.Owner = owner;
            item.Others = others;
            item.SenderType = senderType;
            item.Priority = priority;
            item.EnqueuedAt = enqueuedAt;
            item.RelevantMask = relevantMask;
            item.SnapshotRollback = snapshotRollback;
            item.RelevantOverflow = ObjectOverflowWords;
            item.OverflowOffset = _objectOverflowOffset;
            item.OverflowPooled = false;
            item.Recipients = null;
            item.SortScore = 0;
            item.Queued = false;
            item.Seq = _seq++;
            item.ForceReliable = forceReliable;
            _pending.Add(item);
            return item;   // UNI-PERF-014 — the caller may attach a snapshot rollback once the same tick's compare has run
        }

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
                        // UNI-PERF-013 — the relevance hook is user code too: skip this recipient and keep the frame's other deltas
                        // and the tail flush, instead of aborting the tick. Nothing needs rolling back — this entry was produced (and
                        // its snapshot advanced) in an earlier tick, and on the merge-fallback path the newer entry that just replaced
                        // it in _queueByKey is the retry that heals the skipped recipient.
                        bool relevant;
                        try
                        {
                            relevant = IsRelevant(entry, conn, held.NetId, ref pose);
                        }
                        catch (Exception fault)
                        {
                            ReportDeliverySkip(held.NetId, held.SubId, fault);
                            continue;
                        }
                        if (!relevant) continue;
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
                // Inside a tick the entry is still listed in _pending (whose finally retires it) — retiring twice would hand
                // one instance to two future candidates, so only the outside-tick path (pumped catch-up/ownership) pools it here.
                if (_tickActive) item.ReleaseRecipients();
                else RetireDelta(item);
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
        /// UNI-PERF-011 — one object skipped this tick because a user visibility/dormancy hook faulted. The fault is
        /// throttled per object and counted; the tick keeps replicating the other objects instead of aborting entirely.
        /// </summary>
        private void ReportVisibilitySkip(ulong netId, Exception fault)
        {
            _visibilitySkipped++;
            if (LogThrottle.ReportVisibilityFault(netId))
                UniNetEnvironment.LogFault(new InvalidOperationException(
                    $"UniNet 가시성 스킵 — 사용자 훅 예외 (netId {netId}).", fault));
        }

        /// <summary>
        /// UNI-PERF-012 — one delta candidate skipped on the delivery pass because a user hook (dormancy, delivery mode, or
        /// relevancy/cull/spawn pose through <c>IsRelevant</c>) threw. The candidate alone is dropped, the fault is throttled per
        /// object and counted; the remaining candidates and the tail flush still complete, so a throwing hook cannot freeze
        /// replication for every object that shares the tick.
        /// </summary>
        private void ReportDeliverySkip(ulong netId, byte subId, Exception fault)
        {
            _deliverySkipped++;
            if (LogThrottle.ReportDeliveryFault(netId))
                UniNetEnvironment.LogFault(new InvalidOperationException(
                    $"UniNet 전달 스킵 — 사용자 콜백 예외 (netId {netId}, subId {subId}).", fault));
        }

        /// <summary>
        /// UNI-PERF-013 — THE single guarded access path for the replication tick's user policy reads. The object pass reads
        /// the four scheduling members once per object, before any delta exists; the delivery pass re-reads dormancy and
        /// delivery mode per candidate (a deferral outlives the tick that produced it). Nothing else in the tick touches
        /// <see cref="IUniNetReplicationPolicy"/> members — <c>IsRelevant</c> is the other sanctioned site and is itself always
        /// called from a guarded unit.
        /// </summary>
        /// <remarks>
        /// A throwing getter is not an engine fault: it costs the enclosing unit (one object on the object pass, one candidate on
        /// the delivery pass), is counted, and is throttled per object — it never aborts the tick. Returning false means "skip this
        /// unit"; the caller decides what a skip costs (the object pass has produced nothing yet, the delivery pass rolls the
        /// candidate's snapshot back). The skip surfaces through the pass that hit it: <see cref="VisibilitySkippedCount"/> for the
        /// object pass, <see cref="DeliverySkippedCount"/> for the delivery pass.
        /// </remarks>
        private bool TryReadPolicy(ulong netId, byte subId, object instance, bool deliveryPass, out ReplicationPolicyView view)
        {
            view = ReplicationPolicyView.None;
            if (instance is not IUniNetReplicationPolicy policy) return true;
            try
            {
                view = deliveryPass
                    ? new ReplicationPolicyView(policy, 0f, policy.NetworkReplicationDelivery, 1f, policy.IsNetworkDormant)
                    : new ReplicationPolicyView(policy, policy.NetworkUpdateFrequencyHz, policy.NetworkReplicationDelivery,
                        policy.NetworkPriority, policy.IsNetworkDormant);
                return true;
            }
            catch (Exception fault)
            {
                if (deliveryPass) ReportDeliverySkip(netId, subId, fault);
                else ReportVisibilitySkip(netId, fault);
                return false;
            }
        }

        /// <summary>
        /// UNI-PERF-013 — drops one candidate whose hook faulted, WITHOUT losing the change it carries: the sub's snapshot goes
        /// back to the pre-compare baseline and the next tick's dirty compare re-produces the identical delta. Two boundaries are
        /// deliberate: a candidate already re-queued by <c>DeferDelta</c> owns a retained retry (the queue is that promise, so its
        /// rollout is not undone), and a candidate that already reached at least one recipient (<paramref name="spent"/> &gt; 0)
        /// keeps the advanced snapshot — replaying it would re-emit collection op deltas the receiver already applied.
        /// </summary>
        private void SkipCandidate(DeferredDelta item, int spent)
        {
            if (item.Queued) return;
            if (spent == 0) TryRollbackSnapshot(item);
            item.ReleaseRecipients();
        }

        /// <summary>
        /// UNI-PERF-013 — restores a skipped candidate's pre-compare snapshot so the change it carried survives to the next tick.
        /// Only a candidate that still owns the sub's baseline may roll back: a newer queued entry for the key means the delta was
        /// superseded, and a snapshot that no longer matches the array this candidate's compare assigned means a fresher compare
        /// owns it — undoing that would regress the baseline and put an older absolute state back on the wire.
        /// </summary>
        private void TryRollbackSnapshot(DeferredDelta item)
        {
            var rollback = item.SnapshotRollback;
            item.SnapshotRollback = null;
            if (rollback == null) return;   // a quiescence resend carries no rollback: no compare advanced the snapshot for it
            if (_queueByKey.TryGetValue((item.NetId, item.SubId), out var held) && held != item) return;   // superseded by a retained entry
            var entry = TryGetEntryNoLock(item.NetId);
            if (entry == null || item.SubId >= entry.Subs.Length) return;   // destroyed mid-tick
            var sub = entry.Subs[item.SubId];
            if (!ReferenceEquals(sub.Snapshot, rollback.Value.Advanced)) return;   // already re-produced — keep the fresher baseline
            sub.Snapshot = rollback.Value.Before;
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

        /// <summary>Forces the next send of every sub of one object onto the reliable batch — dormancy flush rides reliable (a lost unreliable flush would strand stale state until the quiescence resend).</summary>
        public void MarkNextSendReliable(ulong netId)
        {
            var entry = GetEntry(netId);
            if (entry == null) return;
            foreach (var sub in entry.Subs)
                sub.NextSendReliable = true;
        }

        /// <summary>Sets a per-type (channel) send budget per tick — stops one type's flood from starving others (bytesPerTick ≤ 0 disables; main thread).</summary>
        public void SetReplicationChannelBudget(Type behaviourType, int bytesPerTick)
        {
            if (behaviourType == null) throw new ArgumentNullException(nameof(behaviourType));
            if (bytesPerTick > 0) _channelBudgets[behaviourType] = bytesPerTick;
            else _channelBudgets.Remove(behaviourType);
        }

        private List<ulong> PopBucket()
        {
            var last = _bucketFree[_bucketFree.Count - 1];
            _bucketFree.RemoveAt(_bucketFree.Count - 1);
            _bucketUsed.Add(last);
            return last;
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
    }
}
