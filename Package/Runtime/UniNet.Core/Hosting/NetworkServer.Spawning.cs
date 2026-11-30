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
            foreach (var set in _hidden.Values) set.Remove(netId);   // F02b — a destroyed object cannot be shown again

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
                        DetachConnection(conn.RawChannel);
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

        /// <summary>Late-join catch-up — dynamic objects arrive as spawn messages; scene objects as per-sub full-state replication (batched: one message per ~1000 B, not one per sub-object).</summary>
        private void SendCatchup(ServerConnection conn)
        {
            // SEC-005 — the batch is local to THIS recipient. The shared buffer used to keep A's unflushed baseline on a
            // mid-loop fault, and the next recipient's tail flush then delivered A's owner-view state to B. Visibility is
            // committed only after the whole layout was sent; a failure rolls the additions back so a retry sends the
            // complete baseline instead of trusting a phantom one (the relevance path only re-sends on a NOT-visible entry).
            var batch = new BatchBuffer();
            var added = new List<ulong>();
            try
            {
                foreach (var (netId, entry) in SnapshotObjects())
                {
                    bool relevant;
                    try { relevant = IsRelevant(entry, conn, netId); }
                    catch (Exception fault)
                    {
                        // A destroyed dynamic object faults its policy/transform read; the frame sweeps it later (the driver
                        // pumps before SweepDestroyed), so skip only this object and finish the join.
                        ReportBaselineSkip(conn, netId, fault);
                        continue;
                    }
                    if (!relevant) continue;   // irrelevant object — excluded from catch-up (sent on relevance transition)
                    if (!SendBaseline(conn, batch, netId, entry, invalidateDeferred: false)) continue;   // transform fault — that object only
                    GetVisibleSet(conn.ConnId).Add(netId);
                    GetEverVisibleSet(conn.ConnId).Add(netId);
                    added.Add(netId);
                }
                FlushBaseline(conn, batch);   // one tail flush for the whole catch-up
                added.Clear();   // committed — nothing left to roll back
            }
            catch
            {
                // A channel/write fault aborts the join (the connection is faulty, so it must surface). Discard the unflushed
                // remainder and undo this recipient's visibility so no object counts as delivered without a baseline.
                foreach (ulong netId in added)
                {
                    GetVisibleSet(conn.ConnId).Remove(netId);
                    GetEverVisibleSet(conn.ConnId).Remove(netId);
                }
                batch.Clear();
                throw;
            }
        }

        /// <summary>
        /// Object entry baseline for a connection (late-join catch-up and relevancy re-entry share this exact sequence).
        /// The ownership notice goes FIRST — including owner 0, which is an explicit baseline that overwrites stale client
        /// metadata — so the client's owner cache is correct before any full state applies and Notify callbacks observe
        /// the real owner (OWN-001). Reusing the existing OwnerUpdate wire: the receiver updates the cache synchronously
        /// while replication/spawn payloads apply on the main queue, so a pre-state notice is already visible to them.
        /// </summary>
        /// <summary>
        /// Queues one object's baseline into <paramref name="batch"/> (the caller owns flush timing). Returns false when the
        /// object's spawn transform faulted — the caller skips that object; a fault is logged and counted here.
        /// </summary>
        private bool SendBaseline(ServerConnection conn, BatchBuffer batch, ulong netId, ServerObjectEntry entry, bool invalidateDeferred)
        {
            bool isOwner = entry.OwnerConnId == conn.ConnId;
            if (entry.IsDynamic)
            {
                // Resolve the transform BEFORE the owner notice so a faulted object leaves no partial effect behind.
                if (!TryGetSpawnTransform(entry, out float px, out float py, out float pz, out float qx, out float qy, out float qz, out float qw, out Exception fault))
                {
                    ReportBaselineSkip(conn, netId, fault);
                    return false;
                }
                // Single-object re-entry must prune here; catch-up prunes all objects before its first baseline.
                if (invalidateDeferred) InvalidateDeferredRecipient(netId, conn.ConnId);
                conn.Channel.SendOwnerUpdate(netId, entry.OwnerConnId);
                SendSpawnState(conn.Channel, netId, entry, px, py, pz, qx, qy, qz, qw, isOwner);
                return true;   // spawn is its own wire — nothing queued, the caller's flush is a no-op
            }
            if (invalidateDeferred) InvalidateDeferredRecipient(netId, conn.ConnId);
            conn.Channel.SendOwnerUpdate(netId, entry.OwnerConnId);
            for (byte subId = 0; subId < entry.Subs.Length; subId++)
            {
                var handler = entry.Subs[subId].Replication;
                if (handler == null || !handler.HasFields) continue;
                byte[] state = TryWriteFull(handler, entry.Subs[subId].Instance, isOwner);
                if (state != null && state.Length > 0)   // null when every field is filtered out by conditions — skip catch-up (also null on a serializer fault — that sub-object is skipped)
                    AddBaseline(conn, batch, netId, subId, handler.MethodId, state);
            }
            return true;
        }

        /// <summary>SEC-005 — one baseline object dropped because user code (policy / IUniNetSpawnTransform) faulted. Explicit, never silent.</summary>
        private void ReportBaselineSkip(ServerConnection conn, ulong netId, Exception fault)
        {
            _baselineSkipped++;
            UniNetEnvironment.LogFault(new InvalidOperationException(
                $"UniNet 기준선 스킵 — 관심/스폰 transform 예외 (conn {conn.ConnId}, netId {netId}).", fault));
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
            try
            {
                for (byte subId = 0; subId < entry.Subs.Length; subId++)
                {
                    var handler = entry.Subs[subId].Replication;
                    if (handler == null || !handler.HasFields) continue;
                    byte[] state = TryWriteFull(handler, entry.Subs[subId].Instance, isOwner);   // fault-isolated — a throwing user serializer skips that sub-object, not the whole pass
                    if (state != null && state.Length > 0)   // null when conditions filter every field out — also null on a serializer fault
                        AddBaseline(conn, _baselineBatch, netId, subId, handler.MethodId, state);
                }
                FlushBaseline(conn, _baselineBatch);
            }
            finally
            {
                // SEC-005 — one object's baseline shares the server buffer, so a fault must discard the remainder here; a
                // leftover would ride the next recipient's flush.
                _baselineBatch.Clear();
            }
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

        /// <summary>SEC-005 — a destroyed dynamic object faults its Unity transform read; that object's baseline is skipped, not the recipient's.</summary>
        private static bool TryGetSpawnTransform(ServerObjectEntry entry,
            out float px, out float py, out float pz, out float qx, out float qy, out float qz, out float qw, out Exception fault)
        {
            try
            {
                GetSpawnTransform(entry, out px, out py, out pz, out qx, out qy, out qz, out qw);
                fault = null;
                return true;
            }
            catch (Exception ex)
            {
                px = py = pz = 0f;
                qx = qy = qz = 0f;
                qw = 1f;
                fault = ex;
                return false;
            }
        }
    }
}
