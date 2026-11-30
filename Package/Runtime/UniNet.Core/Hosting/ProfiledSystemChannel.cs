using DRPC;

namespace UniNet.Core.Hosting
{
    /// <summary>
    /// F09 — the send-path tap: wraps a connection's channel, measures every UniNet message that leaves it, and hands the
    /// message on untouched. Enabled only while <see cref="NetworkProfiling.Enabled"/> is true; the payload never changes, so
    /// the wire format is unaffected.
    ///
    /// <para>Byte counts are the serialized payload sizes produced by the generated hub (the same quantity the existing
    /// <see cref="UniNetTrafficCounters"/> counts), not UDP/RUDP framing. Control messages that are not part of the
    /// replication/RPC stream (welcome, load-scene, resume-result, disconnect notice) are passed through unmeasured.</para>
    /// </summary>
    internal sealed class ProfiledSystemChannel : SystemChannelDecorator
    {
        /// <summary>Owner-update payload: netId (8) + owner connection id (8).</summary>
        private const int OwnerUpdatePayloadBytes = 16;

        /// <summary>Destroy payload: netId (8).</summary>
        private const int DestroyPayloadBytes = 8;

        /// <summary>Replicate header: netId (8) + sub id (1).</summary>
        private const int ReplicateHeaderBytes = 9;

        /// <summary>Spawn header: netId (8) + position (12) + rotation (16) + prefab id (8) + sub count (1).</summary>
        private const int SpawnHeaderBytes = 45;

        /// <summary>Per spawn sub: type key (8) + state length (4).</summary>
        private const int SpawnSubHeaderBytes = 12;

        /// <summary>Time-sync payload: one double.</summary>
        private const int TimeSyncPayloadBytes = 8;

        /// <summary>F02b visibility payload: netId (8) + visible (1).</summary>
        private const int VisibilityPayloadBytes = 9;

        internal ProfiledSystemChannel(IUniNetSystemChannel inner) : base(inner)
        {
        }

        public override void SendOwnerUpdate(ulong netId, long ownerConnId)
        {
            NetworkProfiling.OnSend(UniNetConnId, UniNetTrafficChannel.Spawn, 0, netId, OwnerUpdatePayloadBytes);
            Inner.SendOwnerUpdate(netId, ownerConnId);
        }

        public override void SendReplicate(ulong netId, byte subId, int methodId, byte[] payload)
        {
            NetworkProfiling.OnSend(UniNetConnId, UniNetTrafficChannel.State, methodId, netId,
                ReplicateHeaderBytes + (payload?.Length ?? 0));
            Inner.SendReplicate(netId, subId, methodId, payload);
        }

        public override void SendReplicateBatch(byte[] batch, RpcDeliveryMode mode)
        {
            NetworkProfiling.OnSend(UniNetConnId, UniNetTrafficChannel.State, 0, 0, batch?.Length ?? 0);
            Inner.SendReplicateBatch(batch, mode);
        }

        public override void SendSpawn(ulong netId, float px, float py, float pz, float qx, float qy, float qz, float qw,
            ulong prefabId, byte subCount, ulong[] typeKeys, byte[][] states)
        {
            int bytes = SpawnHeaderBytes + (SpawnSubHeaderBytes * subCount);
            if (states != null)
            {
                for (int i = 0; i < states.Length && i < subCount; i++)
                    if (states[i] != null) bytes += states[i].Length;
            }
            NetworkProfiling.OnSend(UniNetConnId, UniNetTrafficChannel.Spawn, 0, netId, bytes);
            Inner.SendSpawn(netId, px, py, pz, qx, qy, qz, qw, prefabId, subCount, typeKeys, states);
        }

        public override void SendDestroy(ulong netId)
        {
            NetworkProfiling.OnSend(UniNetConnId, UniNetTrafficChannel.Spawn, 0, netId, DestroyPayloadBytes);
            Inner.SendDestroy(netId);
        }

        public override void SendTimeSync(double serverTime)
        {
            NetworkProfiling.OnSend(UniNetConnId, UniNetTrafficChannel.System, 0, 0, TimeSyncPayloadBytes);
            Inner.SendTimeSync(serverTime);
        }

        public override void SendVisibility(ulong netId, bool visible)
        {
            NetworkProfiling.OnSend(UniNetConnId, UniNetTrafficChannel.System, 0, netId, VisibilityPayloadBytes);
            Inner.SendVisibility(netId, visible);
        }

        public override void UniNetSend(int methodId, byte[] payload, RpcDeliveryMode mode)
        {
            NetworkProfiling.OnSend(UniNetConnId, UniNetTrafficChannel.Rpc, methodId, NetIdOf(payload), payload?.Length ?? 0);
            Inner.UniNetSend(methodId, payload, mode);
        }

        /// <summary>The target object id an RPC payload starts with (generated encoders write netId then sub id).</summary>
        private static ulong NetIdOf(byte[] payload)
            => payload == null || payload.Length < sizeof(ulong)
                ? 0UL
                : new global::MessageProtocol.Serialize.MessageBufferReader(payload).ReadUInt64();
    }
}
