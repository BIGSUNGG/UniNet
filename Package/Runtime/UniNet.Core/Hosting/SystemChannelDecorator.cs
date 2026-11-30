using DRPC;

namespace UniNet.Core.Hosting
{
    /// <summary>
    /// Base for send-path decorators layered on a connection's channel (F01 receiver filter, F09 profiler). Everything
    /// forwards unchanged; a decorator overrides only the sends it observes or gates. Kept internal: the public seam is
    /// <see cref="IUniNetSystemChannel"/> and <see cref="NetworkServer.ReceiverFilter"/>.
    /// </summary>
    internal abstract class SystemChannelDecorator : IUniNetSystemChannel
    {
        protected readonly IUniNetSystemChannel Inner;

        protected SystemChannelDecorator(IUniNetSystemChannel inner) => Inner = inner;

        public long UniNetConnId
        {
            get => Inner.UniNetConnId;
            set => Inner.UniNetConnId = value;
        }

        public virtual void SendWelcome(long connId, string serverVersion, string sessionToken)
            => Inner.SendWelcome(connId, serverVersion, sessionToken);

        public virtual void SendOwnerUpdate(ulong netId, long ownerConnId) => Inner.SendOwnerUpdate(netId, ownerConnId);

        public virtual void SendReplicate(ulong netId, byte subId, int methodId, byte[] payload)
            => Inner.SendReplicate(netId, subId, methodId, payload);

        public virtual void SendReplicateBatch(byte[] blob, RpcDeliveryMode mode) => Inner.SendReplicateBatch(blob, mode);

        public virtual void SendSpawn(ulong netId, float px, float py, float pz, float qx, float qy, float qz, float qw,
            ulong prefabId, byte subCount, ulong[] typeKeys, byte[][] states)
            => Inner.SendSpawn(netId, px, py, pz, qx, qy, qz, qw, prefabId, subCount, typeKeys, states);

        public virtual void SendDestroy(ulong netId) => Inner.SendDestroy(netId);

        public virtual void SendVisibility(ulong netId, bool visible) => Inner.SendVisibility(netId, visible);   // F02b — system control, never gated

        public virtual void SendTimeSync(double serverTime) => Inner.SendTimeSync(serverTime);

        public virtual System.Threading.Tasks.Task SendDisconnectNoticeAsync(UniNetDisconnectReason reason)
            => Inner.SendDisconnectNoticeAsync(reason);

        public virtual void SendLoadScene(string sceneName) => Inner.SendLoadScene(sceneName);

        public virtual void SendLoadScene(string sceneName, SceneLoadMode mode) => Inner.SendLoadScene(sceneName, mode);

        public virtual void SendResumeResult(bool ok, byte result, double retryableRemainingMs)
            => Inner.SendResumeResult(ok, result, retryableRemainingMs);

        public virtual void UniNetSend(int methodId, byte[] payload, RpcDeliveryMode mode)
            => Inner.UniNetSend(methodId, payload, mode);
    }
}
