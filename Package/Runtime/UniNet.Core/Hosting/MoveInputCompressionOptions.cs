namespace UniNet.Core.Hosting
{
    /// <summary>
    /// F10 — movement-input stop compression settings. Default OFF: the owner client sends one input message per
    /// fixed step, byte-for-byte as before. When ON, consecutive identical inputs are sent once and then held for at
    /// most <see cref="MaxHoldTicks"/> steps; a heartbeat message at the boundary carries the same-hold count so the
    /// server can reconstruct the skipped sequence numbers. The server always understands both wire forms, so a
    /// mixed-version pair still runs (a server with the option off adopts a compressed message once and relies on
    /// hold-last, which converges through the normal ack rollback).
    /// Configure before the session starts; the send path reads the option every step.
    /// </summary>
    public sealed class MoveInputCompressionOptions
    {
        private int _maxHoldTicks = UniNetMoveInputCompression.MaxSupportedHoldTicks;

        /// <summary>Turns compression on. Off means the original per-step send path with no gate, no comparison, no extra byte.</summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// Longest run of identical inputs that may go unsent before a heartbeat message. Clamped to 1..
        /// <see cref="UniNetMoveInputCompression.MaxSupportedHoldTicks"/> (8 — the server's input-queue capacity, so the
        /// reconstructed catch-up never exceeds the queue). 1 means every step sends (compression effectively off).
        /// </summary>
        public int MaxHoldTicks
        {
            get => _maxHoldTicks;
            set => _maxHoldTicks = value < 1 ? 1
                : value > UniNetMoveInputCompression.MaxSupportedHoldTicks ? UniNetMoveInputCompression.MaxSupportedHoldTicks
                : value;
        }
    }

    /// <summary>F10 — process-wide movement-input compression settings (<see cref="MoveInputCompressionOptions"/>).</summary>
    public static class UniNetMoveInputCompression
    {
        /// <summary>Upper bound for <see cref="MoveInputCompressionOptions.MaxHoldTicks"/> — matches the server input queue.</summary>
        public const int MaxSupportedHoldTicks = 8;

        /// <summary>Active settings. The owner send path and the server reconstruction read them per step.</summary>
        public static MoveInputCompressionOptions Options { get; } = new MoveInputCompressionOptions();
    }
}
