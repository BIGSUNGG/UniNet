using System;

namespace UniNet.Unity
{
    /// <summary>
    /// F10 — owner-side send gate for the movement input stream. It compares each step's serialized input with the
    /// last one that was actually sent and suppresses the message while the input stays identical, up to
    /// <c>maxHoldTicks</c>. A send always reports how many steps it represents (<c>holdCount</c>): 1 for a changed
    /// input, and the accumulated same-hold run at the boundary heartbeat. The server turns that count into
    /// reconstructed sequence numbers, so the compressed and uncompressed streams simulate the same steps.
    /// Not thread-safe — driven from the owner's fixed-step loop on the main thread.
    /// </summary>
    internal sealed class MoveInputSendGate
    {
        private byte[] _lastPayload;   // copy of the last sent payload — custom PredictStep implementations may reuse their buffer
        private int _heldSteps;        // steps since the last send (the next send's holdCount)

        /// <summary>
        /// Decides whether this step sends. Returns false while an identical input is held below the boundary;
        /// otherwise true with <paramref name="holdCount"/> = steps represented by this message (1 = changed input,
        /// 2..maxHoldTicks = same-input heartbeat). The gate copies the payload it keeps for comparison.
        /// </summary>
        public bool ShouldSend(byte[] payload, int maxHoldTicks, out int holdCount)
        {
            if (payload == null) throw new ArgumentNullException(nameof(payload));
            if (maxHoldTicks < 1) maxHoldTicks = 1;

            if (_lastPayload != null && PayloadEquals(payload, _lastPayload))
            {
                _heldSteps++;
                if (_heldSteps < maxHoldTicks)
                {
                    holdCount = 0;
                    return false;
                }
                holdCount = _heldSteps;
                _heldSteps = 0;
                return true;
            }

            _lastPayload = (byte[])payload.Clone();   // copy: a custom PredictStep may reuse its payload buffer
            _heldSteps = 0;
            holdCount = 1;
            return true;
        }

        /// <summary>Restarts the stream (ownership rebind / pooled reuse) — the next step sends regardless of its value.</summary>
        public void Reset()
        {
            _lastPayload = null;
            _heldSteps = 0;
        }

        private static bool PayloadEquals(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }
    }
}
