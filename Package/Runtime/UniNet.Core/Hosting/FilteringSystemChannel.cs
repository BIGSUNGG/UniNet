using DRPC;

namespace UniNet.Core.Hosting
{
    /// <summary>
    /// F01 — gates server-originated game RPCs per connection (ClientRpc / Multicast / To / ToOwner all ride
    /// <see cref="IUniNetSystemChannel.UniNetSend"/>). System wires (&lt; <see cref="UniNetWireIds.ReservedMethodIdBoundary"/>)
    /// pass through untouched, so the handshake, scene gate, time sync and RTT never depend on interest.
    /// The payload always starts with the encoded target [netId][subId]; a payload too short to carry a netId is
    /// forwarded (never drop what the gate cannot attribute).
    /// </summary>
    internal sealed class FilteringSystemChannel : SystemChannelDecorator
    {
        private readonly NetworkServer _server;
        private readonly long _connId;

        internal FilteringSystemChannel(NetworkServer server, long connId, IUniNetSystemChannel inner) : base(inner)
        {
            _server = server;
            _connId = connId;
        }

        public override void UniNetSend(int methodId, byte[] payload, RpcDeliveryMode mode)
        {
            if (methodId >= UniNetWireIds.ReservedMethodIdBoundary && !Passes(methodId, payload)) return;
            Inner.UniNetSend(methodId, payload, mode);
        }

        private bool Passes(int methodId, byte[] payload)
        {
            if (payload == null || payload.Length < sizeof(ulong)) return true;
            ulong netId = new global::MessageProtocol.Serialize.MessageBufferReader(payload).ReadUInt64();
            return _server.AllowsGameSend(_connId, netId, methodId);
        }
    }
}
