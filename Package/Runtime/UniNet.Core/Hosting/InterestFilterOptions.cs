namespace UniNet.Core.Hosting
{
    /// <summary>
    /// F02b — what happens to an already-spawned object when a connection leaves its interest area.
    /// <see cref="Keep"/> is the pre-F02b behavior: the client keeps the instance at its last received state.
    /// <see cref="Hide"/> additionally sends that connection a hide signal (wire 16), so the client can stop
    /// rendering the frozen instance until the object re-enters interest (show + relevance baseline).
    /// </summary>
    public enum InterestExitPolicy
    {
        /// <summary>Keep the frozen instance visible on the client (default — no extra wire traffic).</summary>
        Keep = 0,

        /// <summary>Hide the frozen instance on that client only; show it again on re-entry.</summary>
        Hide = 1,
    }

    /// <summary>
    /// F01 — RPC interest filter tuning. State replication already culls by interest (cull distance + spatial grid);
    /// server-originated game RPCs (ClientRpc/Multicast) were sent to every eligible connection. Turning this on
    /// gates those sends by the same idea: a connection receives a game RPC only when its player object sits within
    /// the target object's interest cells AND the object is spawned to it.
    /// Default OFF — with <see cref="Enabled"/> false the send path keeps its original channel: no decorator, no verdict
    /// cache allocation, and the only cost is the option read in <see cref="NetworkServer.ServerConnection.Channel"/>.
    /// The option is read on every send (the channel getter rebuilds the decorator chain when the active mask changes),
    /// so flipping <see cref="Enabled"/> mid-session takes effect from the next send — connections attached earlier are
    /// not stuck on the chain they were created with.
    /// </summary>
    public sealed class InterestFilterOptions
    {
        private InterestExitPolicy _exitPolicy = InterestExitPolicy.Keep;

        /// <summary>Whether the RPC interest filter is applied. Default false (legacy: every eligible connection).</summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// F02b — exit behavior for an object that leaves this connection's replication interest (distance cull or
        /// <c>IUniNetReplicationPolicy.IsNetworkRelevant</c>). <see cref="InterestExitPolicy.Keep"/> (default) keeps the
        /// client instance visible at its last state and sends nothing extra. <see cref="InterestExitPolicy.Hide"/> sends a
        /// hide signal (wire 16) to that connection only, so the client stops rendering the frozen instance; re-entry
        /// restores it (show + the existing relevance baseline). The connection's OWN object is never hidden (ownership
        /// exception) — even when it moves outside the interest area. Undefined enum values are treated as
        /// <see cref="InterestExitPolicy.Keep"/>.
        /// </summary>
        public InterestExitPolicy ExitPolicy
        {
            get => _exitPolicy;
            set => _exitPolicy = value == InterestExitPolicy.Hide ? InterestExitPolicy.Hide : InterestExitPolicy.Keep;
        }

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
