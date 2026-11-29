using System;
using System.Collections.Generic;

namespace UniNet.Core.Hosting
{
    /// <summary>
    /// F01 — RPC interest filter surface: the per-server options, the pluggable receiver adapter, the per-frame verdict
    /// cache, the skip counter, and the send-path decoration of each connection.
    /// Default OFF: with the option disabled and no adapter installed the channel is never decorated, so the legacy
    /// broadcast path sends exactly what it always did.
    /// </summary>
    public sealed partial class NetworkServer
    {
        /// <summary>
        /// Verdict cache bound — one frame cannot hold more (connection × object) entries than this without the O(n·m)
        /// decision loop becoming the frame's cost; past the bound the cache resets and recomputes (still correct, just
        /// not cached). 32 K entries cover a 600-object session with 50 connections.
        /// </summary>
        private const int SendVerdictCacheCap = 32 * 1024;

        private IReceiverFilterAdapter _receiverFilter;
        private RpcInterestFilter _builtInReceiverFilter;

        /// <summary>
        /// Per-frame verdict cache, allocated on the first filtered send — with the filter off it stays null (OFF costs no
        /// allocation, matching the options contract). Main-thread only: game-RPC broadcasts run on the same thread as the
        /// replication tick that clears it, so it needs no lock; the skip counter below is Volatile because diagnostics
        /// read it from other threads.
        /// </summary>
        private Dictionary<(long ConnId, ulong NetId), bool> _sendVerdicts;

        private int _broadcastSkipped;

        /// <summary>
        /// F01 — tuning for the built-in receiver filter. Replacing this instance (or editing it) is the documented way
        /// to turn the filter on; <see cref="UniNetManager.InterestFilter"/> publishes the pending instance here at start.
        /// Assigning null means "no options" — the built-in verdict reads as off (a custom <see cref="ReceiverFilter"/>
        /// still decides), so a later send never faults outside the filter's own exception isolation (round 3 SEC-004).
        /// </summary>
        public InterestFilterOptions InterestFilter { get; set; } = new InterestFilterOptions();

        /// <summary>
        /// F01 — the receiver decision for game RPCs, or null to send to every eligible connection (the legacy path).
        /// Defaults to the built-in <see cref="RpcInterestFilter"/> once <see cref="InterestFilterOptions.Enabled"/> is
        /// true; assigning here replaces the decision entirely (null clears the override and falls back to the built-in).
        /// The adapter is the seam DRPC's own receiver filter (RPC-F11) delegates to when the bundled DLL offers it.
        /// </summary>
        public IReceiverFilterAdapter ReceiverFilter
        {
            get => _receiverFilter ?? (InterestFilter?.Enabled == true ? _builtInReceiverFilter ??= new RpcInterestFilter(this) : null);
            set => _receiverFilter = value;
        }

        /// <summary>
        /// Diagnostic (F01) — game-RPC sends the receiver filter suppressed, accumulated process-session wide: verdict
        /// false plus filter faults. Stays 0 while the filter is off.
        /// </summary>
        public int BroadcastSkippedCount => System.Threading.Volatile.Read(ref _broadcastSkipped);

        /// <summary>The verdict cache is per replication frame — a send loop must not re-run the cell math per connection.</summary>
        internal void ResetSendVerdicts()
        {
            if (_sendVerdicts != null && _sendVerdicts.Count > 0) _sendVerdicts.Clear();
        }

        /// <summary>
        /// F01 — whether one game-RPC send reaches one connection. Returns true when no filter is installed (legacy
        /// broadcast). A faulting adapter counts as "skip" for that send only: the remaining connections still transmit
        /// and the frame keeps running.
        /// </summary>
        internal bool AllowsGameSend(long connId, ulong netId, int methodId)
        {
            IReceiverFilterAdapter filter = ReceiverFilter;
            if (filter == null) return true;

            var key = (connId, netId);
            Dictionary<(long ConnId, ulong NetId), bool> verdicts = _sendVerdicts;
            if (verdicts != null && verdicts.TryGetValue(key, out bool cached))
            {
                if (!cached) CountBroadcastSkip();
                return cached;
            }

            bool verdict;
            try
            {
                verdict = filter.ShouldSend(connId, netId, methodId);
            }
            catch (Exception exception)
            {
                verdict = false;
                if (LogThrottle.ReportReceiverFilterFault(connId, netId))
                    UniNetEnvironment.LogFault(new InvalidOperationException(
                        $"UniNet RPC 관심 필터 예외 — 이 브로드캐스트를 건너뜁니다 (conn {connId}, netId {netId}).", exception));
            }

            if (verdicts == null) _sendVerdicts = verdicts = new Dictionary<(long ConnId, ulong NetId), bool>();
            if (verdicts.Count >= SendVerdictCacheCap) verdicts.Clear();
            verdicts[key] = verdict;
            if (!verdict) CountBroadcastSkip();
            return verdict;
        }

        private void CountBroadcastSkip() => System.Threading.Interlocked.Increment(ref _broadcastSkipped);

        /// <summary>
        /// Per-connection channel decoration — the filter gate (and, with the F09 profiler, the meter) wrap the raw
        /// generated hub. The raw channel stays reachable through <see cref="ServerConnection.RawChannel"/> for identity
        /// checks and transport casts; nothing else may bypass the decorators.
        /// </summary>
        internal IUniNetSystemChannel DecorateChannel(IUniNetSystemChannel raw, long connId)
        {
            IUniNetSystemChannel channel = raw;
            // Profiler innermost (it only counts), filter outermost (a skipped send is never counted as sent).
            if (NetworkProfiling.Enabled) channel = new ProfiledSystemChannel(channel);
            if (ReceiverFilter != null) channel = new FilteringSystemChannel(this, connId, channel);
            return channel;
        }

        /// <summary>Whether a connection has been sent this object (replication visibility set) — the spawn arm of the filter.</summary>
        internal bool IsObjectSpawnedTo(long connId, ulong netId)
            => _visible.TryGetValue(connId, out HashSet<ulong> set) && set.Contains(netId);

        /// <summary>Object XZ grid cell, or false when the object has no spawn transform (always-interest bucket).</summary>
        internal bool TryGetObjectCellXZ(ulong netId, float cellSize, out int cellX, out int cellZ)
        {
            cellX = cellZ = 0;
            ServerObjectEntry entry = GetEntry(netId);
            if (entry?.Instance is not IUniNetSpawnTransform provider) return false;
            provider.GetSpawnTransform(out float x, out _, out float z, out _, out _, out _, out _);
            cellX = RpcInterestFilter.CellIndex(x, cellSize);
            cellZ = RpcInterestFilter.CellIndex(z, cellSize);
            return true;
        }

        /// <summary>
        /// The connection's observation point: its player object's cell when mapped, else the explicit viewer position
        /// (the same fail-open fallback the grid visibility path uses). False means "no observation point" — never cull.
        /// </summary>
        internal bool TryGetObserverCellXZ(long connId, ulong playerNetId, float cellSize, out int cellX, out int cellZ)
        {
            if (playerNetId != 0 && TryGetObjectCellXZ(playerNetId, cellSize, out cellX, out cellZ)) return true;
            if (_viewerPositions.TryGetValue(connId, out ViewerPosition viewer))
            {
                cellX = RpcInterestFilter.CellIndex(viewer.X, cellSize);
                cellZ = RpcInterestFilter.CellIndex(viewer.Z, cellSize);
                return true;
            }
            cellX = cellZ = 0;
            return false;
        }
    }
}
