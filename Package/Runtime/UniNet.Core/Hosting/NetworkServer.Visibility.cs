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

        // ── P3 — visibility (relevancy), channel budget, viewers ────────────────────────────

        /// <summary>Sets a connection's viewer position — the reference point for cull-distance tests (main thread). Connections without one are never distance-culled (always relevant).</summary>
        public void SetViewerPosition(long connId, float x, float y, float z)
            => _viewerPositions[connId] = new ViewerPosition(x, y, z);

        /// <summary>Clears a connection's viewer position — the connection is no longer distance-culled (main thread).</summary>
        internal void ClearViewerPosition(long connId) => _viewerPositions.Remove(connId);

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
                    // UNI-PERF-013 — the spawn hook is user code and this refresh runs OUTSIDE the tick's try/finally, so a
                    // throw here used to kill the whole tick before a single delta was built or flushed. It now costs this
                    // object's grid membership only, counted and throttled like every other hook skip, and the object falls
                    // back to the pre-grid verdict (always relevant) rather than becoming invisible everywhere.
                    float px, pz;
                    try
                    {
                        transform.GetSpawnTransform(out px, out _, out pz, out _, out _, out _, out _);
                    }
                    catch (Exception fault)
                    {
                        ReportVisibilitySkip(netId, fault);
                        _gridAlwaysRelevant.Add(netId);
                        continue;
                    }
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
                    if (cell.Seen.Add(netId))
                    {
                        ShowHidden(conn, netId);   // F02b — re-entry: clear the hide BEFORE the baseline (same reliable-ordered lane)
                        // SEC-005 — a faulted (skipped) baseline must not count as delivered: drop the visibility mark so the
                        // next tick retries it instead of the object staying phantom-visible forever.
                        if ((!everNew || entry.IsDynamic) && !SendVisibilityState(conn, netId, entry))
                            cell.Seen.Remove(netId);
                    }
                }
                else
                {
                    if (cell.Seen.Remove(netId))
                    {
                        InvalidateDeferredRecipient(netId, conn.ConnId);   // prune even while budget-starved; peers keep their queued changes
                        HideOnExit(conn, netId, entry);   // F02b — optional hide signal (owner-exempt, sent once)
                    }
                }
            }
            return anyRelevant;
        }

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

        // F02b — netIds hidden on a connection under InterestExitPolicy.Hide. A separate set (not _visible) because a
        // hidden object is still spawned client-side: its spawn bookkeeping is gone, but the instance stays. Used only
        // to send the hide/show transition exactly once and to know whether a re-entry needs a show signal.
        private readonly Dictionary<long, HashSet<ulong>> _hidden = new();

        private void HideOnExit(ServerConnection conn, ulong netId, ServerObjectEntry entry)
        {
            if (InterestFilter?.ExitPolicy != InterestExitPolicy.Hide) return;
            if (entry.OwnerConnId == conn.ConnId) return;   // ownership exception — the owner always keeps its own object visible
            if (!_hidden.TryGetValue(conn.ConnId, out var set))
                _hidden[conn.ConnId] = set = new HashSet<ulong>();
            if (set.Add(netId))
                conn.Channel.SendVisibility(netId, false);
        }

        private void ShowHidden(ServerConnection conn, ulong netId)
        {
            if (!_hidden.TryGetValue(conn.ConnId, out var set) || !set.Remove(netId)) return;
            conn.Channel.SendVisibility(netId, true);
        }

        /// <summary>F02b — reveals an object to the connection that just became its owner (ownership exception), so a
        /// hidden instance cannot stay invisible to the client that now controls it.</summary>
        private void ShowHiddenToOwner(ServerConnection conn, ulong netId)
        {
            if (conn.ConnId != GetOwnerNoLock(netId)) return;
            ShowHidden(conn, netId);
        }
    }
}
