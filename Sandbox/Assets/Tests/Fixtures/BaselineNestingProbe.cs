using MessageProtocol.Serialize;
using UniNet.Core;
using UniNet.Core.Hosting;
using UniNet.Unity;

namespace UniNet.Tests
{
    /// <summary>
    /// SEC-006 fixture — a replicated custom serializer whose write has a one-shot ownership side effect. When it is armed,
    /// writing this sub-object's full state calls <see cref="NetworkServer.SetOwner"/>, which nests another ownership
    /// baseline inside the outer baseline write. Put this component AFTER another replicated component so the outer batch
    /// already holds a draft entry when the nested flush runs.
    /// </summary>
    public sealed partial class BaselineNestingProbe : NetworkBehaviour
    {
        [Replicated]
        public int Lead = 11;

        [Replicated(Serializer = typeof(NestedOwnershipSerializer))]
        public NestedOwnershipSignal Signal;

        [Replicated]
        public int Tail = 22;
    }

    /// <summary>Plain value type carried by <see cref="NestedOwnershipSerializer"/>.</summary>
    public struct NestedOwnershipSignal
    {
        public int Value;
    }

    /// <summary>Write/Read/Equals serializer with an optional one-shot SetOwner side effect for SEC-006.</summary>
    public static class NestedOwnershipSerializer
    {
        private static NetworkServer _armedServer;
        private static ulong _targetNetId;
        private static long _newOwner;

        /// <summary>Arms the next full-state write to transfer <paramref name="targetNetId"/> to <paramref name="newOwner"/>, then disarms itself.</summary>
        public static void Arm(NetworkServer server, ulong targetNetId, long newOwner)
        {
            _armedServer = server;
            _targetNetId = targetNetId;
            _newOwner = newOwner;
        }

        /// <summary>Drops a pending side effect — mandatory in test teardown so it never leaks into another test.</summary>
        public static void Disarm()
        {
            _armedServer = null;
            _targetNetId = 0;
            _newOwner = 0;
        }

        public static void Write(ref MessageBufferWriter w, in NestedOwnershipSignal v)
        {
            w.WriteInt32(v.Value);
            var server = _armedServer;
            if (server == null) return;
            _armedServer = null;   // one-shot — a re-entrant write of this object cannot recurse forever
            server.SetOwner(_targetNetId, _newOwner);
        }

        public static NestedOwnershipSignal Read(ref MessageBufferReader r)
            => new NestedOwnershipSignal { Value = r.ReadInt32() };

        public static bool Equals(in NestedOwnershipSignal a, in NestedOwnershipSignal b)
            => a.Value == b.Value;
    }
}
