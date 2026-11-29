namespace UniNet.Core.Hosting
{
    /// <summary>
    /// F05 — the server tick stamp carried by the replication batch (wire 13) that is currently being applied.
    /// <para>
    /// The server writes one trailing time stamp per batch (see <c>NetworkServer.StampSnapshotTime</c>); the generated
    /// wire-13 decoder pushes it here for the duration of the apply loop, so every RepNotify callback raised by that
    /// batch sees the SERVER's send time instead of the client's arrival time. Receivers therefore get one shared,
    /// jitter-free time axis per batch and can interpolate on it (<c>NetworkTransform</c> does).
    /// </para>
    /// <para>
    /// <see cref="NoStamp"/> (NaN) means "this batch carried no stamp" — an option-off server or a pre-F05 peer.
    /// Receivers fall back to their local arrival clock in that case, so the stamp path is strictly opt-in.
    /// </para>
    /// <para>
    /// MAIN THREAD ONLY, exactly like <see cref="UniNetTime"/>: the decoder pushes and pops inside the main-queue
    /// apply loop. The value is not shared across threads and never needs synchronization.
    /// </para>
    /// </summary>
    public static class UniNetSnapshotClock
    {
        /// <summary>No stamp on the batch being applied (absent trailer, option off, or no batch in flight).</summary>
        public const double NoStamp = double.NaN;

        private static double _current = NoStamp;

        /// <summary>Server send time of the batch being applied, or <see cref="NoStamp"/>. In the server clock domain that
        /// <c>BroadcastTimeSync</c> replicates, so it lines up with <see cref="UniNetTime.Now"/> once the client is synced.</summary>
        public static double Current => _current;

        /// <summary>True when the batch being applied carried a server stamp.</summary>
        public static bool IsPresent => !double.IsNaN(_current);

        /// <summary>Enters a stamped apply scope; returns the previous value for <see cref="Pop"/>. Passing
        /// <see cref="NoStamp"/> simply leaves the scope unstamped.</summary>
        public static double Push(double stamp)
        {
            double previous = _current;
            _current = stamp;
            return previous;
        }

        /// <summary>Restores the value returned by <see cref="Push"/> (superscript-safe for nested applies).</summary>
        public static void Pop(double previous) => _current = previous;

        /// <summary>Clears any in-flight stamp — test/scenario reset, mirroring <see cref="UniNetTime.Reset"/>.</summary>
        public static void Reset() => _current = NoStamp;
    }
}
