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
                    SendLoadSceneOrRollback(conn, scene, mode);   // ARCH-002 — a failed send must not leave the attach tail awaiting a report that can never come
                }
                // ARCH-002 residual — when EVERY join send failed, this connection awaits nothing, so no ready report can
                // ever release the tail below (ownership reassignment, catch-up, ClientConnected would never run). Drain it
                // here instead, then evaluate the gate — the failed connection is no longer keeping it open. A partially
                // failed sequence keeps the hold: the scenes that did reach the wire still report.
                if (conn.PendingScenes.Count == 0)
                {
                    bool notifyConnected = conn.CatchupHeld;
                    conn.CatchupHeld = false;
                    try { RunPostSceneReady(conn, notifyConnected); }
                    finally { CheckSceneGate(); }   // a throwing tail must not strand the transition either
                }
                return;   // the reassignment/catch-up/ClientConnected tail runs here (all sends failed) or on the LAST ready report
            }
            RunPostSceneReady(conn, true);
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

        /// <summary>Applies a client's RTT report from its ping probe (ADR-0029 wire 8 — client-measured EMA, piggybacked on each ping).</summary>
        public void OnClientRttReported(long connId, double rttMs)
        {
            if (!(rttMs >= 0 && rttMs < 1e6)) return;   // trust-boundary clamp — drop NaN/negative/absurd client reports (observational data, keep it clean)
            if (_connById.TryGetValue(connId, out var conn) && !conn.Disconnected)   // pre-auth hardening — O(1) index lookup (wire 8 runs per probe, no registry snapshot/copy)
                conn.RttMs = rttMs;
        }
    }
}
