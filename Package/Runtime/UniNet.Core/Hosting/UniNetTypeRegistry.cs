using System.Collections.Generic;
using System;
using UniNet.Core.Hosting;

namespace UniNet.Core.Hosting
{
    /// <summary>
    /// Per-type replication handler registry — generated code registers handlers on assembly load.
    /// <para>
    /// Thread contract (ARCH-005): registration runs on the main thread (generated <c>__UniNetRegistration.Register()</c>
    /// from a Unity hook or assembly load, or an explicit call) and lookups run on the main thread only — the wire-2 and
    /// wire-13 receivers queue the apply there. The map is therefore deliberately lock-free, matching
    /// <see cref="UniNetSpawnRegistry"/>; registering from a worker thread while main-thread lookups run is unsupported
    /// (it can corrupt the dictionary), so register before the first network pump starts.
    /// </para>
    /// </summary>
    public static class UniNetTypeRegistry
    {
        private static readonly Dictionary<Type, UniNetReplicationHandler> Handlers = new();

        /// <summary>Registers a type's replication handler.</summary>
        public static void Register(Type type, UniNetReplicationHandler handler)
        {
            Handlers[type] = handler ?? throw new ArgumentNullException(nameof(handler));
        }

        /// <summary>Returns a type's handler — walks the base-type chain so [Replicated] members declared on an intermediate base class are found.</summary>
        public static UniNetReplicationHandler Find(Type type)
        {
            for (var t = type; t != null; t = t.BaseType)
                if (Handlers.TryGetValue(t, out var h))
                    return h;
            return null;
        }
    }
}
