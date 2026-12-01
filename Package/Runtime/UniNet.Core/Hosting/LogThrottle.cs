using System;
using System.Collections.Generic;

namespace UniNet.Core.Hosting
{
    /// <summary>
    /// Process-wide log-throttle state for remote-triggerable rejection/drop warnings (ADR-0016/0032/0041, audit R1-F05·F07·F08).
    /// Every set is bounded (<see cref="SenderCap"/>) and every window uses the monotonic Stopwatch clock, so a remote peer
    /// cannot flood the console, grow the throttle without limit, or re-arm a window with a wall-clock jump.
    /// State is deliberately static: the counters it gates are process diagnostics, not per-server accounting.
    /// Call sites stay on <see cref="NetworkServer"/> (public statics forward here) because the generated hubs emit those calls
    /// into the consumer assembly.
    /// </summary>
    internal static class LogThrottle
    {
        private static readonly HashSet<long> _ownershipRejectionLoggedConns = new();
        private static readonly HashSet<long> _rateLimitLoggedConns = new();
        private static readonly HashSet<(long ConnId, string Reason)> _malformedServerRpcLoggedSenders = new();
        private static long _lastRejectionLogTicks;   // monotonic Stopwatch ticks — wall-clock jumps must not re-arm or suppress the window
        private static long _lastRateLimitLogTicks;
        private static long _lastMalformedServerRpcLogTicks;
        private static readonly object _rejectionGate = new();   // lock for the static throttle state only — separate from the instance _gate
        private const int SenderCap = 8192;
        private static readonly HashSet<long> _versionMismatchLoggedConns = new();
        private static long _lastVersionMismatchLogTicks;
        private static readonly HashSet<(long ConnId, ulong NetId)> _receiverFilterFaultLogged = new();
        private static long _lastReceiverFilterFaultLogTicks;
        private static readonly HashSet<ulong> _visibilityFaultLogged = new();
        private static long _lastVisibilityFaultLogTicks;
        private static readonly HashSet<ulong> _deliveryFaultLogged = new();
        private static long _lastDeliveryFaultLogTicks;

        /// <summary>Should a ServerRpc OWNERSHIP/gate rejection be logged — first rejection per sender, plus at most one global log per 5 seconds.</summary>
        public static bool ReportServerRpcRejection(long senderConnId)
            => ShouldLog(_ownershipRejectionLoggedConns, ref _lastRejectionLogTicks, senderConnId);

        /// <summary>Should a RATE-LIMIT drop be logged — same shape, separate sender set, so neither signal silences the other.</summary>
        public static bool ReportRateLimitDrop(long senderConnId)
            => ShouldLog(_rateLimitLoggedConns, ref _lastRateLimitLogTicks, senderConnId);

        /// <summary>Whether the protocol version-mismatch warning should be logged for this sender right now — its own set and window.</summary>
        public static bool ShouldLogVersionMismatch(long connId)
            => ShouldLog(_versionMismatchLoggedConns, ref _lastVersionMismatchLogTicks, connId);

        /// <summary>
        /// F01 — whether a receiver-filter fault should be logged for this (connection, object) right now — first fault per pair,
        /// plus one global log per 5 seconds. A pair first seen inside an open window is recorded but not logged (and not retried —
        /// the churn cap takes priority), same as the ownership/rate-limit reports.
        /// </summary>
        public static bool ReportReceiverFilterFault(long connId, ulong netId)
            => ShouldLog(_receiverFilterFaultLogged, ref _lastReceiverFilterFaultLogTicks, (connId, netId));

        /// <summary>UNI-PERF-011 — whether a visibility/dormancy hook fault should be logged for this object right now (first fault per netId, plus one global log per 5 seconds).</summary>
        public static bool ReportVisibilityFault(ulong netId)
            => ShouldLog(_visibilityFaultLogged, ref _lastVisibilityFaultLogTicks, netId);

        /// <summary>UNI-PERF-012 — whether a delivery-pass hook/channel fault should be logged for this object right now (its own set and window, so the object pass cannot silence the delivery pass on the same netId in one tick).</summary>
        public static bool ReportDeliveryFault(ulong netId)
            => ShouldLog(_deliveryFaultLogged, ref _lastDeliveryFaultLogTicks, netId);

        /// <summary>Sanitized, length-capped form of a client-supplied string for log output.</summary>
        public static string SanitizeLogText(string? value, int maxLength)
        {
            if (string.IsNullOrEmpty(value) || maxLength <= 0) return string.Empty;
            var sb = new System.Text.StringBuilder(System.Math.Min(value!.Length, maxLength));
            for (int i = 0; i < value.Length && sb.Length < maxLength; i++)
            {
                char c = value[i];
                sb.Append(char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? '?' : c);
            }
            return sb.ToString();
        }

        private static bool ShouldLog<TKey>(HashSet<TKey> logged, ref long lastLogTicks, TKey key) where TKey : notnull
        {
            lock (_rejectionGate)
            {
                if (logged.Count >= SenderCap) logged.Clear();   // bounded memory — reaching the cap restarts per-sender logging
                if (!logged.Add(key)) return false;   // already logged this sender (for this cause)
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                long window = (long)(System.Diagnostics.Stopwatch.Frequency * 5.0);   // 5-second log window
                if (lastLogTicks != 0 && now - lastLogTicks < window) return false;
                lastLogTicks = now;
                return true;
            }
        }

        /// <summary>Test hook — rewinds every rejection-log window (ownership, rate limit, version mismatch, malformed, receiver-filter fault, visibility fault, delivery fault) so the 5-second rollover can be exercised without a sleep.</summary>
        internal static void AgeForTests(double seconds)
        {
            long delta = (long)(System.Diagnostics.Stopwatch.Frequency * seconds);
            lock (_rejectionGate)
            {
                if (_lastRejectionLogTicks != 0) _lastRejectionLogTicks -= delta;
                if (_lastRateLimitLogTicks != 0) _lastRateLimitLogTicks -= delta;
                if (_lastVersionMismatchLogTicks != 0) _lastVersionMismatchLogTicks -= delta;
                if (_lastMalformedServerRpcLogTicks != 0) _lastMalformedServerRpcLogTicks -= delta;
                if (_lastReceiverFilterFaultLogTicks != 0) _lastReceiverFilterFaultLogTicks -= delta;
                if (_lastVisibilityFaultLogTicks != 0) _lastVisibilityFaultLogTicks -= delta;
                if (_lastDeliveryFaultLogTicks != 0) _lastDeliveryFaultLogTicks -= delta;
            }
        }

        /// <summary>
        /// Resets the rejection-log throttle (every sender set and every window). Test hook — the editor can run the EditMode and
        /// PlayMode suites in one domain (Enter Play Mode domain reload disabled), leaking static throttle state across suites
        /// and silently suppressing the expected rejection log. Batch runs (separate processes) never need this.
        /// </summary>
        internal static void ResetForTests()
        {
            lock (_rejectionGate)
            {
                _ownershipRejectionLoggedConns.Clear();
                _rateLimitLoggedConns.Clear();
                _versionMismatchLoggedConns.Clear();
                _lastVersionMismatchLogTicks = 0;
                _receiverFilterFaultLogged.Clear();
                _lastReceiverFilterFaultLogTicks = 0;
                _visibilityFaultLogged.Clear();
                _lastVisibilityFaultLogTicks = 0;
                _deliveryFaultLogged.Clear();
                _lastDeliveryFaultLogTicks = 0;
                _malformedServerRpcLoggedSenders.Clear();
                _lastRejectionLogTicks = 0;
                _lastRateLimitLogTicks = 0;
                _lastMalformedServerRpcLogTicks = 0;
            }
        }

        /// <summary>
        /// S2 (audit R1-F23) / R2-F04 / R3-F07 — counts nothing here (the caller owns the counter) but decides whether a malformed
        /// game ServerRpc drop should be logged. The CAUSE is part of the sender key, so a serialization mismatch and hostile
        /// garbage each get their own first log per sender instead of one silencing the other.
        /// </summary>
        internal static bool ShouldLogMalformedServerRpc(long connId, string? reason)
            => ShouldLog(_malformedServerRpcLoggedSenders, ref _lastMalformedServerRpcLogTicks, (connId, reason ?? string.Empty));
    }
}
