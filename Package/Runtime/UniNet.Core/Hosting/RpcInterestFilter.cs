using System;

namespace UniNet.Core.Hosting
{
    /// <summary>
    /// F01 — the built-in <see cref="IReceiverFilterAdapter"/>: a connection receives a game RPC when (a) its player
    /// object sits in the target object's interest cells on the <see cref="InterestFilterOptions.CellSize"/> XZ grid and
    /// (b) the object is spawned to that connection (<see cref="InterestFilterOptions.IncludeUnspawnedObservers"/> skips b).
    /// Fail-open by design, mirroring the replication visibility contract: an object without a spawn transform, a
    /// connection without an observation point, or a nonsensical cell size never costs a send.
    /// The server caches each verdict per replication frame, so this runs at most once per (connection, object) per frame.
    /// </summary>
    internal sealed class RpcInterestFilter : IReceiverFilterAdapter
    {
        private readonly NetworkServer _server;

        internal RpcInterestFilter(NetworkServer server) => _server = server;

        public bool ShouldSend(long connId, ulong netId, int methodId)
        {
            var options = _server.InterestFilter;
            float cellSize = options.CellSize;
            if (!(cellSize > 0f) || float.IsInfinity(cellSize)) return true;   // misconfigured grid — never cull on it

            // (b) spawn gate — the connection must have been sent this object already.
            if (!options.IncludeUnspawnedObservers && !_server.IsObjectSpawnedTo(connId, netId)) return false;

            // (a) cell gate — needs a position on the object side and an observation point on the connection side.
            if (!_server.TryGetObjectCellXZ(netId, cellSize, out int objectX, out int objectZ)) return true;

            ulong playerNetId = _server.GetPlayerObject(connId);
            // No self special case: the connection's own object resolves its observer cell from the same object cell read
            // above, so the delta is 0 and every radius (radius 0 included) keeps it. The suite pins that behavior.
            if (!_server.TryGetObserverCellXZ(connId, playerNetId, cellSize, out int observerX, out int observerZ)) return true;

            int radius = RadiusCells(options.MaxCellsPerObject);
            return WithinRadius(objectX - observerX, radius) && WithinRadius(objectZ - observerZ, radius);
        }

        private static bool WithinRadius(int delta, int radius) => (delta < 0 ? -delta : delta) <= radius;

        /// <summary>
        /// Neighborhood radius in cells for <paramref name="maxCells"/> — the largest odd square that fits (9 ⇒ 3×3 ⇒
        /// radius 1). Values below 1 behave as 1 (the object's own cell); the side is capped at 33 cells so a large
        /// value cannot turn the decision into a full scan.
        /// </summary>
        internal static int RadiusCells(int maxCells)
        {
            if (maxCells <= 1) return 0;
            int side = (int)Math.Sqrt(maxCells);
            if (side < 1) side = 1;
            if ((side & 1) == 0) side--;
            if (side > 33) side = 33;
            return (side - 1) / 2;
        }

        /// <summary>XZ grid cell index — same <c>floor(coordinate / cellSize)</c> bucketing the visibility grid uses.</summary>
        internal static int CellIndex(float coordinate, float cellSize) => (int)Math.Floor(coordinate / cellSize);
    }
}
