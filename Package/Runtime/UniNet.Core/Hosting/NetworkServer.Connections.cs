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

        /// <summary>Returns the representative instance of a registered object by netId (object-level lookup, e.g. for ghost sweeps).</summary>
        public object Get(ulong netId)
        {
            lock (_gate) return _objects.TryGetValue(netId, out var e) ? e.Instance : null;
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

        /// <summary>Attaches a new connection — schedules the Welcome; the remaining attach work (ownership reassignment, catch-up, the ClientConnected event) runs at approval (CON-001): immediately when version checking is inactive (empty <see cref="ExpectedProtocolVersion"/>) AND no <see cref="ConnectionApprover"/> is set, otherwise once the client's wire-7 declaration matches and — with an approver — the game approval callback accepts it. An undeclared or unapproved connection receives no game data and is swept by <see cref="SweepUnapprovedConnections"/>. F12 — returns 0 and rolls the registration back COMPLETELY (connection, approval index, channel id, plus a real transport close) when the normal main queue is saturated OR reserved disconnect cleanup is still waiting. New arrivals cannot replenish the admitted cohort while cleanup is backlogged; each previously admitted connection contributes at most one cleanup.</summary>
        public long AttachConnection(IUniNetSystemChannel channel)
        {
            // public surface — the channel id is stamped below, so a null channel must fail HERE as a contract violation
            // instead of an NRE inside the registry gate with the connection already numbered
            if (channel == null) throw new ArgumentNullException(nameof(channel));
            lock (_gate)
            {
                var conn = new ServerConnection(this, _nextConnId++, channel);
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

        /// <summary>Detaches a connection (observed when the hub disconnects).</summary>
        public void DetachConnection(IUniNetSystemChannel channel)
        {
            lock (_gate)
            {
                for (int i = 0; i < _connections.Count; i++)
                {
                    if (ReferenceEquals(_connections[i].RawChannel, channel))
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
                            _hidden.Remove(conn.ConnId);   // F02b — reconnect starts with no hidden set (connIds are unique)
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
                                _wireGate.ClearConnection(conn.ConnId);   // ADR-0032/R1-F22 — rate + oversized-drop state dies with the connection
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

        /// <summary>The connection that declared this object as its player object — 0 when none (ADR-0031; linear scan).</summary>
        public long GetPlayerConnection(ulong netId)
        {
            foreach (var kv in _playerObjects)
                if (kv.Value == netId) return kv.Key;
            return 0;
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
                    else if (!IsApprovedConnection(newConnId))
                    {
                        // SEC-001 — CON-001 approval is the last gate before a connection may touch game data, and the resume
                        // request rides the hub constructor, so an unapproved (still-declaring, or probing) connection reaches
                        // here. Consuming on that path would let a half-open connection burn the victim's window and walk off
                        // with its ownership. Refuse RETRYABLY instead: a genuine client re-sends every 0.5 s (REC-001) once
                        // its declaration is approved, so the legitimate reattach still converges.
                        result = GraceResumeResult.SessionNotFound;
                        retryableMs = SessionGraceSeconds > 0 ? SessionGraceSeconds * 1000.0 : 0;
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

        /// <summary>Whether the connection exists, is live, and already passed the CON-001 version-approval gate.</summary>
        private bool IsApprovedConnection(long connId)
        {
            lock (_gate)
            {
                for (int i = 0; i < _connections.Count; i++)
                    if (_connections[i].ConnId == connId && !_connections[i].Disconnected) return _connections[i].VersionApproved;
                return false;
            }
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
                _ = CloseAfterNoticeAsync(conn.RawChannel, reason);   // raw — CloseAfterNoticeAsync closes through the HubBase cast
                return true;
            }
            return false;
        }

        private static bool IsEmpty(byte[] payload) => payload == null || payload.Length == 0;
    }
}
