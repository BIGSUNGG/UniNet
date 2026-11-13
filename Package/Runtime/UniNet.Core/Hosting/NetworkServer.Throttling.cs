using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;
using MessageProtocol.Serialize;

namespace UniNet.Core.Hosting
{
    /// <summary>
    /// Server-side runtime — registers scene/dynamic objects (one netId per object plus a NetworkBehaviour sub
    /// table), keeps per-connection hubs, applies the minimal ownership policy, runs the replication tick,
    /// propagates spawns/destroys, and catches late joiners up.
    /// Calls can arrive on network threads, so state access is lock-protected. Broadcasts and catch-up run on
    /// the main thread.
    /// </summary>
        public sealed partial class NetworkServer
    {

        /// <summary>
        /// Should a ServerRpc OWNERSHIP/gate rejection be logged (ADR-0016 log throttling — defends against log-flooding
        /// DoS). First rejection per sender, plus at most one global log per 5 seconds. Core keeps its no-logging
        /// contract — this only decides.
        /// A sender first rejected inside an open 5-second window is recorded but not logged (and not retried —
        /// churn cap takes priority).
        /// </summary>
        public static bool ReportServerRpcRejection(long senderConnId)
            => ShouldLog(_ownershipRejectionLoggedConns, ref _lastRejectionLogTicks, senderConnId);

        /// <summary>
        /// Should a RATE-LIMIT drop be logged (ADR-0032/ADR-0041 flood defence) — same throttle shape as
        /// <see cref="ReportServerRpcRejection"/> (first drop per sender, then at most one global log per 5 seconds) but on a
        /// SEPARATE sender set, so rate-limit noise never silences an ownership-rejection log and vice versa.
        /// Core keeps its no-logging contract — this only decides.
        /// </summary>
        public static bool ReportRateLimitDrop(long senderConnId)
            => ShouldLog(_rateLimitLoggedConns, ref _lastRateLimitLogTicks, senderConnId);

        /// <summary>
        /// Whether the protocol version-mismatch warning should be logged for this sender right now — first per sender plus
        /// one per 5 s globally, on its OWN sender set and window (R4/5 audit): a peer that re-declares a mismatching version
        /// used to emit one line per declaration and could spend the handshake wire budget on console output.
        /// </summary>
        public static bool ShouldLogVersionMismatch(long connId)
            => ShouldLog(_versionMismatchLoggedConns, ref _lastVersionMismatchLogTicks, connId);

        /// <summary>
        /// Sanitized, length-capped form of a client-supplied string for log output — control and format characters are
        /// replaced so a remote peer cannot forge log lines (newline/terminal escape) or flood a line with 4 KB of text.
        /// </summary>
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
                if (logged.Count >= RejectionLogSenderCap) logged.Clear();   // bounded memory — reaching the cap restarts per-sender logging
                if (!logged.Add(key)) return false;   // already logged this sender (for this cause)
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                long window = (long)(System.Diagnostics.Stopwatch.Frequency * 5.0);   // 5-second log window
                if (lastLogTicks != 0 && now - lastLogTicks < window) return false;
                lastLogTicks = now;
                return true;
            }
        }

        /// <summary>Test hook — rewinds every rejection-log window (ownership, rate limit, malformed) so the 5-second rollover can be exercised without a sleep (internal test-only style, same as the reset hook).</summary>
        internal static void AgeRejectionLogThrottleForTests(double seconds)
        {
            long delta = (long)(System.Diagnostics.Stopwatch.Frequency * seconds);
            lock (_rejectionGate)
            {
                if (_lastRejectionLogTicks != 0) _lastRejectionLogTicks -= delta;
                if (_lastRateLimitLogTicks != 0) _lastRateLimitLogTicks -= delta;
                if (_lastMalformedServerRpcLogTicks != 0) _lastMalformedServerRpcLogTicks -= delta;
            }
        }

        /// <summary>
        /// Resets the rejection-log throttle (every sender set and every window). Test hook — the editor can run the
        /// EditMode and PlayMode suites in one domain (Enter Play Mode domain reload disabled), leaking static throttle
        /// state across suites and silently suppressing the expected rejection log. Batch runs (separate processes) never
        /// need this.
        /// </summary>
        internal static void ResetRejectionLogThrottleForTests()
        {
            lock (_rejectionGate)
            {
                _ownershipRejectionLoggedConns.Clear();
                _rateLimitLoggedConns.Clear();
            _versionMismatchLoggedConns.Clear();
            _lastVersionMismatchLogTicks = 0;
                _malformedServerRpcLoggedSenders.Clear();
                _lastRejectionLogTicks = 0;
                _lastRateLimitLogTicks = 0;
                _lastMalformedServerRpcLogTicks = 0;
            }
        }

        /// <summary>Records one game ServerRpc dropped at the approval gate (CON-001) — called by the generated dispatch; <see cref="UnapprovedServerRpcDrops"/> is the only observable (quiet by design, no log flood).</summary>
        public void ReportUnapprovedServerRpc(long connId) => System.Threading.Interlocked.Increment(ref _unapprovedRpcDrops);

        /// <summary>Records one SYSTEM wire message dropped for being malformed (unparsable, oversized, or with unconsumed
        /// trailing bytes) — called by the generated system handlers. Pre-auth hardening: those paths must stay quiet (a
        /// per-message log would hand an unauthenticated attacker a console-flooding lever), so <see cref="MalformedSystemWireDrops"/> is
        /// the ONLY observable for the drop.</summary>
        public void ReportMalformedSystemWire() => System.Threading.Interlocked.Increment(ref _malformedSystemWireDrops);

        /// <summary>Records one SYSTEM wire message dropped because the sender was never approved — called by the generated
        /// wire-12 (scene loaded) handler before queueing. A scene report from an unapproved connection can do no useful work
        /// (it owns nothing, receives no data) and would only feed the main queue, so the drop is quiet and
        /// <see cref="UnapprovedSystemWireDrops"/> is the ONLY observable.</summary>
        public void ReportUnapprovedSystemWire() => System.Threading.Interlocked.Increment(ref _unapprovedSystemWireDrops);

        /// <summary>
        /// Rate-limit gate for one ServerRpc call (ADR-0032) — called by the generated dispatch on the dispatch thread.
        /// Fixed 1-second window per connection; over-limit calls are refused and counted (RateLimitedServerRpcDrops).
        /// Runtime enforcement point — not intended for direct game calls.
        /// </summary>
        public bool AllowsServerRpc(long connId)
        {
            int limit = ServerRpcRateLimitPerSecond;
            if (limit <= 0) return true;
            double now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;   // thread-safe clock — dispatch thread, Unity clocks are main-thread only
            if (IsConnectionGone(connId)) return true;   // R2-F03 — never (re)create a detached connection's window: the id is never reused, so the entry would outlive the connection forever
            var w = _rpcWindows.GetOrAdd(connId, static _ => new RpcRateWindow());
            if (IsConnectionGone(connId)) { _rpcWindows.TryRemove(connId, out _); return true; }   // the cleanup ran first: withdraw our own insert
            lock (w)
            {
                if (now - w.WindowStart >= 1.0)
                {
                    w.WindowStart = now;
                    w.Count = 0;
                }
                if (w.Count >= limit)
                {
                    w.Drops++;
                    System.Threading.Interlocked.Increment(ref _rateLimitedDrops);
                    return false;
                }
                w.Count++;
                return true;
            }
        }

        /// <summary>Rate-limited ServerRpc drops for one connection (ADR-0032; 0 for unknown/never-limited connections).</summary>
        public long GetRateLimitedServerRpcDrops(long connId)
        {
            if (!_rpcWindows.TryGetValue(connId, out var w)) return 0;
            lock (w) return w.Drops;   // consistent with the write side — no torn 64-bit read on 32-bit runtimes
        }

        /// <summary>
        /// S1 (audit R1-F22) — records one game ServerRpc dropped for exceeding <see cref="MaxServerRpcPayloadBytes"/>,
        /// called by the generated server dispatch BEFORE parsing. Quiet by design (an approved client could otherwise
        /// drive one log per oversized packet): <see cref="OversizedServerRpcDrops"/> and the per-connection
        /// <see cref="GetOversizedServerRpcDrops"/> are the ONLY observables. Its own counter/dictionary — deliberately not
        /// shared with the rate-limit drops or the rejection-log throttle, so each signal stays readable on its own.
        /// R2-F03 (audit) — the per-connection entry is removed by the MAIN-thread detach cleanup while this runs on the
        /// DISPATCH thread, so per-connection state is only recorded for a connection that is still live, and the liveness is
        /// re-checked AFTER the insert: a packet racing the cleanup either skips the insert or removes what it just inserted,
        /// instead of resurrecting an entry for a dead connId that GetOrAdd would then keep for the life of the server
        /// (connIds are never reused). The GLOBAL counter above is unconditional and stays exact — only the per-connection
        /// breakdown is skipped for departed connections.
        /// Runtime enforcement point — not intended for direct game calls.
        /// </summary>
        public void ReportOversizedServerRpc(long connId)
        {
            System.Threading.Interlocked.Increment(ref _oversizedServerRpcDrops);
            if (IsConnectionGone(connId)) return;   // R2-F03 — already detached/rolled back: never re-insert its per-connection state
            var c = _oversizedRpcDropsByConn.GetOrAdd(connId, static _ => new RpcDropCounter());
            lock (c) c.Drops++;
            if (IsConnectionGone(connId))
                _oversizedRpcDropsByConn.TryRemove(connId, out _);   // R2-F03 — the cleanup ran first: withdraw our own insert
        }

        /// <summary>Oversized game ServerRpc drops for one connection (0 for unknown/never-dropped connections).</summary>
        public long GetOversizedServerRpcDrops(long connId)
        {
            if (!_oversizedRpcDropsByConn.TryGetValue(connId, out var c)) return 0;
            lock (c) return c.Drops;   // consistent with the write side — no torn 64-bit read on 32-bit runtimes
        }

        /// <summary>
        /// S2 (audit R1-F23) / R2-F04 / R3-F07 — the ONE call every malformed game ServerRpc drop goes through: counts the drop
        /// and returns whether it should also be logged. Called by the generated server dispatch from its parse catch (and from
        /// the shared wrapper's null-frame guard, which previously counted without ever being able to log).
        ///
        /// Quiet by design: the old behavior logged a full stack trace PER PACKET, which an approved-but-malicious client could
        /// drive at will, so the count is unconditional and exact while the log decision is throttled — own sender set, own
        /// 5-second window, own 8192-sender cap, monotonic clock (deliberately NOT shared with <see cref="ReportServerRpcRejection"/>
        /// or <see cref="ReportRateLimitDrop"/>: a shared set made one kind of attack silence the other's log). The CAUSE
        /// (<paramref name="reason"/>, the exception type name the generated dispatch passes from its parse catch) is part of the
        /// sender key, so a serialization mismatch (say <c>InvalidDataException</c>) and hostile garbage
        /// (<c>IndexOutOfRangeException</c>/<c>ArgumentException</c>) each get their own first log per sender instead of one
        /// silencing the other. Core keeps its no-logging contract — this only decides; the generated call site writes the
        /// warning when the return value is true (first drop per sender+cause, then at most one global log per 5 seconds).
        ///
        /// R3-F07 — counting and deciding are ONE call on purpose: as two separate calls (the old
        /// <c>ReportMalformedServerRpc(long)</c> plus a static <c>ShouldLogMalformedServerRpc</c>) a new drop path could keep the
        /// counter and silently lose the throttle bookkeeping (or vice versa) with nothing to catch it.
        /// <paramref name="connId"/> identifies the sender for the throttle key; the drop counts globally, since the malformed
        /// signal is diagnostic rather than per-attacker accounting.
        /// Runtime enforcement point — not intended for direct game calls.
        /// </summary>
        public bool ReportMalformedServerRpc(long connId, string? reason)
        {
            System.Threading.Interlocked.Increment(ref _malformedServerRpcDrops);   // every drop, unconditionally
            return ShouldLog(_malformedServerRpcLoggedSenders, ref _lastMalformedServerRpcLogTicks, (connId, reason ?? string.Empty));
        }

        /// <summary>
        /// Rate-limit gate for one SYSTEM wire message (wires 7/8/10/12/15) — called by the generated system handlers on
        /// entry, after the traffic counters and before any parsing. Fixed 1-second window per connection, same shape as
        /// <see cref="AllowsServerRpc"/>; over-limit messages are refused and counted (<see cref="SystemWireDrops"/>).
        /// The wires bypass the CON-001 approval gate by design (the handshake must survive it), so this per-connection cap
        /// is what keeps an unauthenticated peer from driving unbounded parse/dispatch work.
        /// <see cref="SystemWireRateLimitPerSecond"/> = 0 disables the gate entirely.
        /// Runtime enforcement point — not intended for direct game calls.
        /// </summary>
        public bool AllowsSystemWire(long connId)
        {
            int limit = SystemWireRateLimitPerSecond;
            if (limit <= 0) return true;
            double now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;   // thread-safe clock — dispatch thread, Unity clocks are main-thread only
            if (IsConnectionGone(connId)) return true;   // R2-F03 — same as AllowsServerRpc: a dead connection's window must not be re-inserted
            var w = _systemWireWindows.GetOrAdd(connId, static _ => new RpcRateWindow());
            if (IsConnectionGone(connId)) { _systemWireWindows.TryRemove(connId, out _); return true; }   // the cleanup ran first: withdraw our own insert
            lock (w)
            {
                if (now - w.WindowStart >= 1.0)
                {
                    w.WindowStart = now;
                    w.Count = 0;
                }
                if (w.Count >= limit)
                {
                    w.Drops++;
                    System.Threading.Interlocked.Increment(ref _systemWireDrops);
                    return false;
                }
                w.Count++;
                return true;
            }
        }

        /// <summary>System-wire rate-limit drops for one connection (0 for unknown/never-limited connections).</summary>
        public long GetSystemWireDrops(long connId)
        {
            if (!_systemWireWindows.TryGetValue(connId, out var w)) return 0;
            lock (w) return w.Drops;   // consistent with the write side — no torn 64-bit read on 32-bit runtimes
        }

        /// <summary>Test hook — rewinds one connection's system-wire window so the fixed 1-second rollover can be exercised without a sleep (internal test-only style, same as the rejection-log seams).</summary>
        internal void AgeSystemWireWindowForTests(long connId, double seconds)
        {
            if (!_systemWireWindows.TryGetValue(connId, out var w)) return;
            lock (w) w.WindowStart -= seconds;
        }
    }
}
