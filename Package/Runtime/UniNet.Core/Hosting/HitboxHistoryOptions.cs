namespace UniNet.Core.Hosting
{
    /// <summary>
    /// F03 — hitbox pose rewind settings. Default OFF: the server allocates no pose history and records nothing,
    /// so spawn and tick cost stay exactly as before. Enabling it records a full pose (position + rotation) per
    /// tracked object on the server tick, which lets a delayed shot judge a rotated hitbox at its historical pose.
    /// Configure before the session starts; the driver reads the option on every tick.
    /// </summary>
    public sealed class HitboxHistoryOptions
    {
        /// <summary>Turns pose recording on. Off means no buffer allocation and no per-tick pose read.</summary>
        public bool Enabled { get; set; }

        /// <summary>Retained samples per tracked object (clamped to 2..512 when a buffer is created). Default 64 ≈ 1.07 s at 60 Hz.</summary>
        public int Depth { get; set; } = 64;

        /// <summary>Minimum gap between pose records in seconds (clamped to 0 or more). Default 1/60 — one record per server tick.</summary>
        public double SampleIntervalSeconds { get; set; } = 1.0 / 60.0;

        /// <summary>
        /// Upper bound on objects that may ALLOCATE a pose buffer (clamped to 0 or more). Default 64. An object that
        /// already has a buffer keeps recording past the budget — lowering the option mid-session never tears down a
        /// live buffer, so 0 stops new allocation only (it does not disable recording for objects already tracked).
        /// </summary>
        public int MaxObjects { get; set; } = 64;

        /// <summary>
        /// Maximum rewind age in seconds. A query older than <c>UniNetTime.Now − MaxRewindSeconds</c> returns false
        /// and the caller falls back to the current pose. 0 or less means no age cap (the buffer window still applies).
        /// Default 0.4 s.
        /// <para>
        /// Budget, not a taste value: with the request instant <see cref="UniNetHitboxHistory"/> documents
        /// (<c>Now + RTT/2 − interpolation delay</c>) the age the server sees is <c>RTT/2 + interpolation delay</c> plus
        /// jitter/queueing. 0.4 s covers RTT 300 ms (one-way 0.15) + the 0.12 s default interpolation delay + 0.10 s of
        /// jitter, and stays inside the default buffer window (64 samples at 60 Hz ≈ 1.07 s), so the cap — not the
        /// window — is the bound a game tunes. A cap of 0.25 s cannot absorb the bias and silently falls back to the
        /// current pose from RTT ≈ 130 ms upward.
        /// </para>
        /// </summary>
        public double MaxRewindSeconds { get; set; } = 0.4;
    }

    /// <summary>F03 — process-wide hitbox pose rewind settings (<see cref="HitboxHistoryOptions"/>).</summary>
    public static class UniNetHitboxHistory
    {
        /// <summary>Active settings. The driver and NetworkBehaviour read them per tick/query.</summary>
        public static HitboxHistoryOptions Options { get; } = new HitboxHistoryOptions();
    }
}
