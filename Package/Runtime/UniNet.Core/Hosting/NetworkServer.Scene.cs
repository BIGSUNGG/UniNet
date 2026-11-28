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
            bool rolledBack = false;   // ARCH-002 — only a rolled-back entry can leave the gate with nobody to wait for
            foreach (var conn in SnapshotConnections())
            {
                System.Threading.Interlocked.Increment(ref conn.SceneLoadGeneration);
                conn.SceneLoadSent = false;   // SCN-003 — reports predating THIS transition's wire 11 are stale (same-name re-transition guard)
                if (conn.Disconnected || !conn.WelcomeSent || !conn.VersionApproved || !conn.PostApprovalRun) continue;   // the pending approval tail delivers this transition exactly once
                if (mode == SceneLoadMode.Replace)
                    conn.PendingScenes.Clear();   // r1-1 — a Replace supersedes THIS connection's awaited set too: the old scenes never load (or report) after the world is replaced — leaving them pending would strand the gate forever
                conn.AddPendingScene(sceneName);   // SCN-002 + r1-1 per-entry generation — hold game data until the ready report
                conn.SceneLoadSent = true;
                rolledBack |= SendLoadSceneOrRollback(conn, sceneName, mode);
            }
            // A connection that never received the instruction can never report it, so its rollback may have been the only
            // thing keeping the gate open — complete the transition instead of wedging the next one. NOT called when nothing
            // failed: a transition with no participants yet stays legitimately pending (late joiners must still catch up).
            if (rolledBack) CheckSceneGate();
        }

        /// <summary>
        /// Sends wire 11 and, when the transport throws, undoes this connection's awaited entry. ARCH-002 — the ready report
        /// for a scene that never reached the wire can never arrive, so leaving the entry behind pins <c>_pendingScene</c>
        /// forever and every later transition throws "another transition is in flight". The fault is logged via LogFault; the
        /// connection's own disconnect sweep owns whatever happens to the transport.
        /// </summary>
        private bool SendLoadSceneOrRollback(ServerConnection conn, string sceneName, SceneLoadMode mode)
        {
            try
            {
                conn.Channel.SendLoadScene(sceneName, mode);   // wire 11
                return false;
            }
            catch (Exception ex)
            {
                int idx = conn.IndexOfPendingScene(sceneName);
                if (idx >= 0) conn.PendingScenes.RemoveAt(idx);
                if (conn.PendingScenes.Count == 0) conn.SceneLoadSent = false;   // SCN-003 — nothing awaits this connection any more
                UniNetEnvironment.LogFault(ex);
                return true;
            }
        }

        /// <summary>Whether the scene is part of the active set (base or completed additive, excluding an in-flight transition).</summary>
        private bool IsActiveScene(string sceneName)
            => sceneName == _currentScene || _additiveScenes.Contains(sceneName);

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
    }
}
