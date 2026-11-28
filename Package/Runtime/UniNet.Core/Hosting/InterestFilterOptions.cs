namespace UniNet.Core.Hosting
{
    /// <summary>
    /// F01 — RPC interest filter tuning. State replication already culls by interest (cull distance + spatial grid);
    /// server-originated game RPCs (ClientRpc/Multicast) were sent to every eligible connection. Turning this on
    /// gates those sends by the same idea: a connection receives a game RPC only when its player object sits within
    /// the target object's interest cells AND the object is spawned to it.
    /// Default OFF — with <see cref="Enabled"/> false the send path is untouched (no decorator, no extra branch in
    /// the transport path; only the options object exists).
    /// Configure before the session starts: the send-path decorator is attached when a connection is attached, so
    /// changing <see cref="Enabled"/> afterwards only takes effect for connections attached later.
    /// </summary>
    public sealed class InterestFilterOptions
    {
        /// <summary>Whether the RPC interest filter is applied. Default false (legacy: every eligible connection).</summary>
        public bool Enabled { get; set; }

        /// <summary>Interest cell edge in world units (XZ plane) — the same XZ bias the visibility grid uses. Default 64.</summary>
        public float CellSize { get; set; } = 64f;

        /// <summary>
        /// Upper bound on the cells one object is interested in — the neighborhood is the largest odd square that
        /// fits (9 ⇒ 3×3 = self + 8 neighbours, i.e. one cell of radius). Values below 1 behave as 1 (self cell only);
        /// the square side is capped at 33 cells (radius 16) so a large value cannot turn the test into a full scan.
        /// </summary>
        public int MaxCellsPerObject { get; set; } = 9;

        /// <summary>
        /// When true the "object is spawned to that connection" arm is skipped and only the cell test decides.
        /// Default false — a connection never receives an RPC for an object it has not been sent.
        /// </summary>
        public bool IncludeUnspawnedObservers { get; set; } = false;
    }
}
