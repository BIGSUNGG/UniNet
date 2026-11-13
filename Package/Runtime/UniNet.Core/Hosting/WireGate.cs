using System;
using System.Collections.Concurrent;

namespace UniNet.Core.Hosting
{
    /// <summary>
    /// Per-connection wire gates and quiet drop accounting (ADR-0032/0041, audit R1-F03·F05·F22·F23, R2-F02·F03).
    /// Two gates share one shape: a fixed 1-second window per connection, opened on the dispatch thread with the monotonic
    /// Stopwatch clock (Unity clocks are main-thread only) and never re-inserted for a connection that has already detached —
    /// connIds are not reused, so a resurrected entry would live for the life of the server.
    /// Drops are counted, never logged: an approved-but-malicious client could otherwise drive one console line per packet.
    /// Call sites stay on <see cref="NetworkServer"/> (the generated hubs emit them into the consumer assembly); this type owns
    /// the state and the algorithm, so a new drop path cannot invent its own counter or forget the liveness re-check.
    /// </summary>
    internal sealed class WireGate
    {
        // ADR-0032 — per-connection ServerRpc fixed-window rate state. Keyed separately from the connection registry so the
        // dispatch-thread check never contends with the registry lock; the per-window lock is per connection.
        private readonly ConcurrentDictionary<long, RpcRateWindow> _rpcWindows = new();
        private long _rateLimitedDrops;

        // S1/S2 — quiet drop accounting for the GAME ServerRpc path. Per-connection state exists only for the oversized bound
        // (the rate-limit window shape is not needed — there is no per-window decision).
        private readonly ConcurrentDictionary<long, RpcDropCounter> _oversizedRpcDropsByConn = new();
        private long _oversizedServerRpcDrops;
        private long _malformedServerRpcDrops;

        // Pre-auth hardening — per-connection fixed-window cap for the SYSTEM wires. They bypass the approval gate by design
        // (the handshake must survive it), so without their own cap an unauthenticated peer drives unbounded parse work.
        private readonly ConcurrentDictionary<long, RpcRateWindow> _systemWireWindows = new();
        private long _systemWireDrops;
        private long _malformedSystemWireDrops;
        private long _unapprovedSystemWireDrops;
        private long _unapprovedRpcDrops;

        private readonly Func<long, bool> _isConnectionGone;

        /// <param name="isConnectionGone">Liveness probe owned by the server — the gate never resurrects a departed connection.</param>
        public WireGate(Func<long, bool> isConnectionGone) => _isConnectionGone = isConnectionGone;

        public long RateLimitedDrops => System.Threading.Interlocked.Read(ref _rateLimitedDrops);
        public long OversizedServerRpcDrops => System.Threading.Interlocked.Read(ref _oversizedServerRpcDrops);
        public long SystemWireDrops => System.Threading.Interlocked.Read(ref _systemWireDrops);
        public long MalformedServerRpcDrops => System.Threading.Interlocked.Read(ref _malformedServerRpcDrops);
        public long MalformedSystemWireDrops => System.Threading.Interlocked.Read(ref _malformedSystemWireDrops);
        public long UnapprovedSystemWireDrops => System.Threading.Interlocked.Read(ref _unapprovedSystemWireDrops);
        public long UnapprovedServerRpcDrops => System.Threading.Interlocked.Read(ref _unapprovedRpcDrops);

        public void ReportUnapprovedServerRpc() => System.Threading.Interlocked.Increment(ref _unapprovedRpcDrops);
        public void ReportMalformedSystemWire() => System.Threading.Interlocked.Increment(ref _malformedSystemWireDrops);
        public void ReportUnapprovedSystemWire() => System.Threading.Interlocked.Increment(ref _unapprovedSystemWireDrops);
        public void CountMalformedServerRpc() => System.Threading.Interlocked.Increment(ref _malformedServerRpcDrops);

        /// <summary>Fixed 1-second window gate for one ServerRpc call; <paramref name="limit"/> ≤ 0 disables the gate.</summary>
        public bool AllowsServerRpc(long connId, int limit)
            => Allows(_rpcWindows, connId, limit, ref _rateLimitedDrops);

        /// <summary>Fixed 1-second window gate for one system wire message; <paramref name="limit"/> ≤ 0 disables the gate.</summary>
        public bool AllowsSystemWire(long connId, int limit)
            => Allows(_systemWireWindows, connId, limit, ref _systemWireDrops);

        private bool Allows(ConcurrentDictionary<long, RpcRateWindow> windows, long connId, int limit, ref long dropCounter)
        {
            if (limit <= 0) return true;
            double now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
            if (_isConnectionGone(connId)) return true;   // R2-F03 — never (re)create a detached connection's window
            var w = windows.GetOrAdd(connId, static _ => new RpcRateWindow());
            if (_isConnectionGone(connId)) { windows.TryRemove(connId, out _); return true; }   // cleanup ran first: withdraw our insert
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
                    System.Threading.Interlocked.Increment(ref dropCounter);
                    return false;
                }
                w.Count++;
                return true;
            }
        }

        /// <summary>Rate-limited drops for one connection (0 for unknown/never-limited connections).</summary>
        public long GetRateLimitedDrops(long connId)
            => ReadDrops(_rpcWindows, connId);

        /// <summary>System-wire rate-limit drops for one connection (0 for unknown/never-limited connections).</summary>
        public long GetSystemWireDrops(long connId)
            => ReadDrops(_systemWireWindows, connId);

        private static long ReadDrops(ConcurrentDictionary<long, RpcRateWindow> windows, long connId)
        {
            if (!windows.TryGetValue(connId, out var w)) return 0;
            lock (w) return w.Drops;   // consistent with the write side — no torn 64-bit read on 32-bit runtimes
        }

        /// <summary>
        /// Records one game ServerRpc dropped for exceeding the payload bound. The GLOBAL counter is unconditional and exact;
        /// the per-connection breakdown is skipped for a connection that already departed, and the liveness is re-checked
        /// AFTER the insert so a packet racing the detach cleanup either skips the insert or removes what it just inserted.
        /// </summary>
        public void ReportOversized(long connId)
        {
            System.Threading.Interlocked.Increment(ref _oversizedServerRpcDrops);
            if (_isConnectionGone(connId)) return;   // R2-F03 — already detached/rolled back: never re-insert its per-connection state
            var c = _oversizedRpcDropsByConn.GetOrAdd(connId, static _ => new RpcDropCounter());
            lock (c) c.Drops++;
            if (_isConnectionGone(connId))
                _oversizedRpcDropsByConn.TryRemove(connId, out _);   // R2-F03 — the cleanup ran first: withdraw our own insert
        }

        /// <summary>Oversized drops for one connection (0 for unknown/never-dropped connections).</summary>
        public long GetOversizedDrops(long connId)
        {
            if (!_oversizedRpcDropsByConn.TryGetValue(connId, out var c)) return 0;
            lock (c) return c.Drops;   // consistent with the write side — no torn 64-bit read on 32-bit runtimes
        }

        /// <summary>Per-connection state dies with the connection — connIds are never reused, so a surviving entry lives for the server's lifetime.</summary>
        public void ClearConnection(long connId)
        {
            _rpcWindows.TryRemove(connId, out _);
            _systemWireWindows.TryRemove(connId, out _);
            _oversizedRpcDropsByConn.TryRemove(connId, out _);
        }

        /// <summary>Test hook — rewinds one connection's system-wire window so the fixed 1-second rollover can be exercised without a sleep.</summary>
        public void AgeSystemWireWindowForTests(long connId, double seconds)
        {
            if (!_systemWireWindows.TryGetValue(connId, out var w)) return;
            lock (w) w.WindowStart -= seconds;
        }

        private sealed class RpcRateWindow
        {
            public double WindowStart;
            public int Count;
            public long Drops;
        }

        private sealed class RpcDropCounter
        {
            public long Drops;
        }
    }
}
