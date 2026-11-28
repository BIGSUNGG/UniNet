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

        private void AddBaseline(ServerConnection conn, ulong netId, byte subId, int methodId, byte[] state)
        {
            _baselineBatch.Add(new ReplicateEntry(netId, subId, methodId, state));
            if (_baselineBatch.Bytes >= BaselineBatchBytes) FlushBaseline(conn);
        }

        private void FlushBaseline(ServerConnection conn) => FlushBatch(_baselineBatch, conn.Channel, unreliable: false);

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
