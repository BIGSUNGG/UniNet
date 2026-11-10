using System.Threading;

namespace UniNet.Tests
{
    /// <summary>
    /// Hands out a fresh UDP port per call and never repeats within a domain:
    /// RUDP listener sockets linger in the editor process for minutes after play
    /// mode ends, so any reused port collides with the leftover listener.
    /// Stride 8 keeps legacy port+1 / port+2 sub-uses inside one allocated slot.
    /// </summary>
    internal static class TestPortAllocator
    {
        private const int Base = 31000;
        private const int Span = 20000; // 2500 stride-8 slots (~80 full-suite runs before wrap)
        private const int Stride = 8;

        // The transport's discovery multicasts on FIXED ports (225.0.0.222:34997 and :54997). 34997 sits inside this
        // allocation range, and tests bind port+1/port+2 offsets, so slots 34992/35000/35008 can collide (observed:
        // Bind exception "address already in use", surfacing as a Welcome-receive timeout in real-session tests).
        private const int ReservedLo = 34988;   // first slot whose port+offset can reach the fixed port 34997
        private const int ReservedSlots = 3;    // 34992, 35000, 35008 — the whole reserved band at this stride

        // Slot space minus the reserved slots: a bijection, so skipping the band can never hand out a port another
        // slot already produces (a naive +Stride hop did exactly that).
        private const int Slots = Span / Stride - ReservedSlots;

        // Process-wide seed: a domain reload re-seeds from editor uptime, so a fresh
        // domain starts far from slots whose sockets may still be lingering.
        private static int _cursor = System.Environment.TickCount;

        /// <summary>
        /// Whether a slot port lies in the reserved band (fixed discovery port plus its +1/+2 sub-use reach). Exposed so
        /// the regression test reads the REAL bound — a copy of the constants in the test would keep passing while the
        /// allocator still collided.
        /// </summary>
        internal static bool IsReserved(int port) => port >= ReservedLo && port <= ReservedLo + ReservedSlots * Stride;

        public static int Next()
        {
            int v = Interlocked.Add(ref _cursor, Stride);
            int slot = (int)((uint)v % Slots); // uint cast keeps the slot index positive across int wrap
            int port = Base + slot * Stride;
            if (port >= ReservedLo) port += ReservedSlots * Stride;   // hop over the reserved band in one step
            return port;   // highest slot → 50992, so the port+2 sub-use stays below the writable ceiling
        }
    }
}
