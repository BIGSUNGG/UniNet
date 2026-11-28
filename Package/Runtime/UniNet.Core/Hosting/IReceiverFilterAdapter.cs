namespace UniNet.Core.Hosting
{
    /// <summary>
    /// F01 — the pluggable receiver decision for server-originated game RPCs (ClientRpc / Multicast / To / ToOwner).
    /// UniNet ships one built-in implementation (<see cref="RpcInterestFilter"/>, driven by
    /// <see cref="InterestFilterOptions"/>); when <see cref="NetworkServer.ReceiverFilter"/> is null every eligible
    /// connection receives the send, i.e. the legacy broadcast path.
    /// A returned false skips that one connection for that one send. Exceptions are treated as false — the server
    /// counts the skip, logs on a throttle, and keeps transmitting to the remaining connections.
    /// The adapter is consulted at most once per (connection, object) per replication frame: the server caches the
    /// verdict, so implementations may be as expensive as the decision needs.
    /// This is the adapter seam DRPC's own receiver filter (RPC-F11) plugs into later; until then the decision lives
    /// in UniNet's per-connection send path.
    /// </summary>
    public interface IReceiverFilterAdapter
    {
        /// <summary>Whether <paramref name="netId"/>'s game RPC should be sent to <paramref name="connId"/>.</summary>
        /// <param name="connId">Destination connection.</param>
        /// <param name="netId">Target object (decoded from the send payload).</param>
        /// <param name="methodId">Game RPC method id (always ≥ <see cref="UniNetWireIds.ReservedMethodIdBoundary"/>).</param>
        bool ShouldSend(long connId, ulong netId, int methodId);
    }
}
