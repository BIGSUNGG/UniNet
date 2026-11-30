namespace UniNet.Core.Hosting
{
/// <summary>Contract for sending system messages (Welcome, ownership, replication, spawn, destroy) — implemented by the generated server hub.</summary>
public interface IUniNetSystemChannel
{
    /// <summary>Connection ID assigned by the server (set on AttachConnection) — used to identify ServerRpc senders.</summary>
    long UniNetConnId { get; set; }

    /// <summary>Tells a client its own connection ID and the server's protocol version (ADR-0028 handshake).</summary>
    /// <summary>Sends the Welcome (wire 1) — connection ID, protocol version (ADR-0028), and the opaque Base64 session token
    /// (ADR-0034/0041; 32 random bytes — never a predictable counter; empty = none issued).</summary>
    void SendWelcome(long connId, string serverVersion, string sessionToken);

    /// <summary>Notifies clients that an object's owner changed (per object).</summary>
    void SendOwnerUpdate(ulong netId, long ownerConnId);

    /// <summary>Sends a sub-object replication delta (methodId is the generated per-type value).</summary>
    void SendReplicate(ulong netId, byte subId, int methodId, byte[] payload);

    /// <summary>
    /// Sends one batched replication message — a count-prefixed blob of (netId, subId, methodId, length, payload)
    /// entries. It carries BOTH the tick's deltas AND every full-state baseline (late-join catch-up, ownership and
    /// relevance re-entry); the baselines flush at a ~1000 B cap outside the tick budget, so this is not limited to
    /// two messages per tick. An implementation that drops this wire loses join state, not just deltas — the generated
    /// hub decodes it, and every alternative channel must too. Delta batches are reliable (ReliableOrdered) or, for
    /// loss-tolerant movement streams, unreliable (Sequenced); baselines always ride the reliable lane.
    /// </summary>
    void SendReplicateBatch(byte[] blob, DRPC.RpcDeliveryMode mode);

    /// <summary>
    /// Sends a dynamic object spawn — the seven transform values place it initially; the prefab id (ADR-0024
    /// stamped NetworkSpawnable GUID hash) tells the client which prefab to instantiate; the sub count plus
    /// per-sub typeKey/state verify composition and seed every NetworkBehaviour's full state
    /// (sub slots are implied by array order).
    /// </summary>
    void SendSpawn(ulong netId, float px, float py, float pz, float qx, float qy, float qz, float qw,
        ulong prefabId, byte subCount, ulong[] typeKeys, byte[][] states);

    /// <summary>Sends a dynamic object destruction (the whole object).</summary>
    void SendDestroy(ulong netId);

    /// <summary>
    /// F02b — tells THIS connection to hide or show an already-spawned object (wire 16). The object is neither
    /// despawned nor re-spawned: <paramref name="visible"/> = false freezes rendering at the last applied state,
    /// and re-entry restores it with the usual relevance baseline. Default no-op: the generated server hub
    /// implements the wire send; test channels inherit the default.
    /// </summary>
    void SendVisibility(ulong netId, bool visible) { }

    /// <summary>P4 time sync — sends the authoritative server time (UniNetTime domain, seconds) to clients (periodic broadcast).</summary>
    void SendTimeSync(double serverTime);

    /// <summary>
    /// Tells the client why the session is about to end (wire system message 6, ADR-0027) — flushed to the wire
    /// before the caller closes the connection, so the client can distinguish kick/server-shutdown from an
    /// unexplained connection loss. Best effort: a notice lost with a dying connection degrades to ConnectionLost.
    /// </summary>
    System.Threading.Tasks.Task SendDisconnectNoticeAsync(UniNetDisconnectReason reason);

    /// <summary>Tells the client to load a scene (ADR-0035, wire 11 — scene transition). ADR-0057 — the mode
    /// variant carries Replace/Additive/Unload on the wire; the single-argument overload stays the abstract member
    /// test channels implement (defaults to Replace).</summary>
    void SendLoadScene(string sceneName);

    /// <summary>ADR-0057 — mode-carrying wire-11 send. Default forwards to the Replace overload so existing test
    /// channels keep compiling; the generated hub implements this one.</summary>
    void SendLoadScene(string sceneName, SceneLoadMode mode) => SendLoadScene(sceneName);

    /// <summary>
    /// Sends the grace-session resume result (REC-001, wire 14) to THIS connection — every terminal outcome of a
    /// ResumeRequest reports back: ok=true (Reattached) or the rejection reason, plus the remaining retryable
    /// window in ms when the reason is SessionNotFound (the detach race may still save the session). Default
    /// no-op: the generated server hub implements the wire send; test channels inherit the default.
    /// </summary>
    void SendResumeResult(bool ok, byte result, double retryableRemainingMs) { }

    /// <summary>Sends a generic RPC payload (assembly-agnostic send path).</summary>
    void UniNetSend(int methodId, byte[] payload, DRPC.RpcDeliveryMode mode);
}

}
