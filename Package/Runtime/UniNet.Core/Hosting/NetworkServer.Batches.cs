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

        private void AddBaseline(ServerConnection conn, BatchBuffer batch, ulong netId, byte subId, int methodId, byte[] state)
        {
            batch.Add(new ReplicateEntry(netId, subId, methodId, state));
            if (batch.Bytes >= BaselineBatchBytes) FlushBatch(batch, conn.Channel, unreliable: false);
        }

        private void FlushBaseline(ServerConnection conn, BatchBuffer batch) => FlushBatch(batch, conn.Channel, unreliable: false);

        private void FlushBatch(BatchBuffer batch, IUniNetSystemChannel channel, bool unreliable)
        {
            if (batch.Count == 0) return;
            // R1-F09 — the writer rents an ArrayPool buffer, so it MUST be returned; ToArray has already copied, so the
            // return happens right after the copy (finally covers a faulting write path too).
            // R1-F14 — one writer per message is the best available: MessageBufferWriter exposes no Reset/Clear (its
            // position is private), so reusing it for the next message would need a public API change — out of scope here.
            var w = MessageBufferWriter.Create();
            byte[] blob;
            try
            {
                w.WriteUInt16((ushort)batch.Count);
                foreach (var e in batch.Entries)
                {
                    w.WriteUInt64(e.NetId);
                    w.WriteByte(e.SubId);
                    w.WriteInt32(e.MethodId);
                    w.WriteInt32(e.Payload.Length);
                    w.WriteBytes(e.Payload);
                }
                // F05 — one trailing batch stamp, appended AFTER the entry table so a decoder that stops after
                // `count` entries (every pre-F05 client) reads the exact same prefix and simply ignores it, while this
                // decoder tolerates its absence (option off / pre-F05 server). One stamp per batch = one shared,
                // jitter-free time axis for every field in it (per-entry stamps would cost 8 bytes per entry for the
                // same information).
                if (StampSnapshotTime) w.WriteDouble(UniNetTime.Now);
                blob = w.ToArray();
            }
            finally { w.Dispose(); }
            if (NetworkProfiling.Enabled)
            {
                // F09 — the blob itself is already counted once by the profiler channel, so this only fills the per-object
                // table (state bytes of each object).
                foreach (var e in batch.Entries) NetworkProfiling.OnBatchEntry(e.NetId, e.Payload.Length);
            }
            batch.Clear();
            channel.SendReplicateBatch(blob, unreliable ? DRPC.RpcDeliveryMode.Sequenced : DRPC.RpcDeliveryMode.ReliableOrdered);
        }
    }
}
