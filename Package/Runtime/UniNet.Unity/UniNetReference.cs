using System.Threading;
using MessageProtocol.Serialize;
using UniNet.Core.Hosting;

namespace UniNet.Unity
{
    /// <summary>
    /// Network object references on the wire — a <see cref="NetworkBehaviour"/> field or RPC argument travels as its
    /// network identity (8-byte <see cref="NetworkBehaviour.NetId"/> + 1-byte <see cref="NetworkBehaviour.SubId"/>),
    /// never as a C# / Unity object reference. The receiver resolves that identity against the live object table, so a
    /// sender and receiver never share a heap and a scene reload, respawn or late join cannot leave a stale pointer.
    /// </summary>
    /// <remarks>
    /// Wire (UNI-F06): null = <c>UInt64 0</c> (8 B, no sub id follows); otherwise <c>UInt64 netId + Byte subId</c> (9 B).
    /// netId 0 is the framework's existing "unassigned" sentinel (<see cref="NetworkClient.GetOwner"/> uses it too), so a
    /// null reference costs 8 bytes and no new frame is introduced — the identity bytes are the ones the spawn/owner
    /// wires already carry. Reference-free messages are byte-identical to 0.28.0 (no codec runs for them).
    ///
    /// Resolution contract: a reference is valid only while the target is registered on the receiving side. Before the
    /// target spawns, after it despawns, or on a late-joining client that has not received it yet, the read yields
    /// <c>null</c> and increments <see cref="UnresolvedCount"/> — state is never held back or retried, matching the
    /// "server decides, client observes" model. Games that need to wait should poll
    /// <see cref="TryGet{T}(ulong, byte, out T)"/> with the stored identity instead of caching the reference.
    ///
    /// Self references (an object pointing at itself) and cycles (A → B → A) are legal: only identities are written, so
    /// the encoder never walks the graph and cannot recurse.
    /// </remarks>
    public static class UniNetReference
    {
        private static long _unresolved;

        /// <summary>Number of reads that produced <c>null</c> because no live object matched the wire identity (type mismatch included). A null reference on the wire is not a miss and is not counted.</summary>
        public static long UnresolvedCount => Interlocked.Read(ref _unresolved);

        /// <summary>Reset <see cref="UnresolvedCount"/> — diagnostics only (tests, operator tooling); never changes object state.</summary>
        public static void ResetDiagnostics() => Interlocked.Exchange(ref _unresolved, 0);

        /// <summary>Write one reference — generated code calls this for a replicated field or an RPC argument. A destroyed Unity object writes the null sentinel (Unity's null overload).</summary>
        public static void Write(ref MessageBufferWriter writer, NetworkBehaviour value)
        {
            if (value == null)                     // UnityEngine.Object null check — a destroyed target must not emit a dead identity
            {
                writer.WriteUInt64(0);
                return;
            }
            writer.WriteUInt64(value.NetId);
            writer.WriteByte(value.SubId);
        }

        /// <summary>Read one reference into <typeparamref name="T"/> — generated code calls this when applying a delta or decoding an RPC argument.</summary>
        public static T Read<T>(ref MessageBufferReader reader) where T : NetworkBehaviour
        {
            ulong netId = reader.ReadUInt64();
            if (netId == 0) return null;           // null on the wire — deliberate, not an unresolved identity
            if (Lookup(netId, reader.ReadByte()) is T typed) return typed;
            Interlocked.Increment(ref _unresolved);
            return null;
        }

        /// <summary>Resolve a network identity to the live component on this side (client table first — a host shares the instances — then the server table). Null when the target is not registered; a failed lookup is counted.</summary>
        public static NetworkBehaviour Resolve(ulong netId, byte subId)
        {
            if (netId == 0) return null;
            var hit = Lookup(netId, subId);
            if (hit == null) Interlocked.Increment(ref _unresolved);
            return hit;
        }

        /// <summary>Resolve a network identity to <typeparamref name="T"/>; false when the target is absent or a different component type (a despawn/re-slot mismatch surfaces here instead of an invalid cast).</summary>
        public static bool TryGet<T>(ulong netId, byte subId, out T value) where T : NetworkBehaviour
        {
            value = netId == 0 ? null : Lookup(netId, subId) as T;
            return value != null;
        }

        private static NetworkBehaviour Lookup(ulong netId, byte subId)
        {
            // Unity's null overload also rejects a DESTROYED (despawned) instance that the table still holds — a
            // reference must never come back as a zombie object.
            var hit = (UniNetEnvironment.Client?.Get(netId, subId) ?? UniNetEnvironment.Server?.Get(netId, subId)) as NetworkBehaviour;
            return hit != null ? hit : null;
        }
    }
}
