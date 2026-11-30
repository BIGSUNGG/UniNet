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
                    if (conn.ConnId == ownerConnId) ShowHiddenToOwner(conn, netId);   // F02b — a hidden instance must not stay invisible to its new controller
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
                        ShowHiddenToOwner(conn, netId);   // F02b — ownership exception applies to adoption too
                        if (conn.ConnId != immediateCatchupConnId)
                            SendOwnershipBaseline(conn, netId, entry, isOwner: true);
                    }
                    else if (previousOwner != 0 && conn.ConnId == previousOwner)
                        SendOwnershipBaseline(conn, netId, entry, isOwner: false);
                }
            }
        }
    }
}
