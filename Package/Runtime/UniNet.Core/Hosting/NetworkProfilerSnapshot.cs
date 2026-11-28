using System;

namespace UniNet.Core.Hosting
{
    /// <summary>
    /// Traffic buckets the profiler separates — one per wire purpose, so "where did the bytes go" needs no guessing.
    /// Spawn covers <c>SendSpawn</c>/<c>SendDestroy</c>, State the replication deltas and batches, Rpc the generated game
    /// RPCs (ClientRpc/Multicast, i.e. the event traffic), System everything else that travels a UniNet channel
    /// (system wire ids, welcome, time sync, scene load, resume results).
    /// </summary>
    public enum UniNetTrafficChannel
    {
        /// <summary>UniNet system wire traffic (non-game method ids, welcome, time sync, scene load, disconnect notice).</summary>
        System = 0,

        /// <summary>Spawn / destroy messages.</summary>
        Spawn = 1,

        /// <summary>Replicated state — single deltas and per-tick batches.</summary>
        State = 2,

        /// <summary>Generated game RPCs — ClientRpc / Multicast (the "event" traffic of the interest filter).</summary>
        Rpc = 3,
    }

    /// <summary>One sampled frame. A value type so the window array holds no per-frame objects.</summary>
    public readonly struct NetworkProfilerFrame
    {
        internal NetworkProfilerFrame(double seconds, long bytesSent, long bytesReceived, long messagesSent,
            long messagesReceived, double serializeMilliseconds)
        {
            Seconds = seconds;
            BytesSent = bytesSent;
            BytesReceived = bytesReceived;
            MessagesSent = messagesSent;
            MessagesReceived = messagesReceived;
            SerializeMilliseconds = serializeMilliseconds;
        }

        /// <summary>Sample time in seconds on the process's monotonic clock (the same domain for every frame in a snapshot).</summary>
        public double Seconds { get; }

        /// <summary>UniNet payload bytes sent during this frame (server send path + client sends).</summary>
        public long BytesSent { get; }

        /// <summary>UniNet payload bytes received during this frame (from the existing traffic counters — see the feature doc).</summary>
        public long BytesReceived { get; }

        /// <summary>Messages (wire calls) sent during this frame.</summary>
        public long MessagesSent { get; }

        /// <summary>Messages received during this frame (the received-packet counter delta).</summary>
        public long MessagesReceived { get; }

        /// <summary>Time spent inside state serialization (full + delta writes) during this frame.</summary>
        public double SerializeMilliseconds { get; }
    }

    /// <summary>Per-bucket totals over the whole profiling session.</summary>
    public sealed class NetworkProfilerChannelEntry
    {
        internal NetworkProfilerChannelEntry(UniNetTrafficChannel channel, long bytes, long messages)
        {
            Channel = channel;
            Bytes = bytes;
            Messages = messages;
        }

        /// <summary>Which bucket these totals belong to.</summary>
        public UniNetTrafficChannel Channel { get; }

        /// <summary>Payload bytes attributed to this bucket.</summary>
        public long Bytes { get; }

        /// <summary>Messages attributed to this bucket.</summary>
        public long Messages { get; }
    }

    /// <summary>One object's send totals — the top-N table the profiler ranks.</summary>
    public sealed class NetworkProfilerObjectEntry
    {
        internal NetworkProfilerObjectEntry(ulong networkObjectId, long bytesSent, long messagesSent)
        {
            NetworkObjectId = networkObjectId;
            BytesSent = bytesSent;
            MessagesSent = messagesSent;
        }

        /// <summary>The replicated object's id.</summary>
        public ulong NetworkObjectId { get; }

        /// <summary>Payload bytes sent for this object (state deltas, batch entries, spawns, game RPCs that name it).</summary>
        public long BytesSent { get; }

        /// <summary>Message count for this object.</summary>
        public long MessagesSent { get; }
    }

    /// <summary>One generated RPC method's send totals.</summary>
    public sealed class NetworkProfilerRpcEntry
    {
        internal NetworkProfilerRpcEntry(int methodId, long calls, long bytes)
        {
            MethodId = methodId;
            Calls = calls;
            Bytes = bytes;
        }

        /// <summary>The generated RPC method id.</summary>
        public int MethodId { get; }

        /// <summary>How many times the method was sent (per receiving connection).</summary>
        public long Calls { get; }

        /// <summary>Payload bytes sent for this method.</summary>
        public long Bytes { get; }
    }

    /// <summary>One connection's send totals (server role) — per-connection bandwidth.</summary>
    public sealed class NetworkProfilerConnectionEntry
    {
        internal NetworkProfilerConnectionEntry(long connId, long bytesSent, long messagesSent)
        {
            ConnId = connId;
            BytesSent = bytesSent;
            MessagesSent = messagesSent;
        }

        /// <summary>The connection id.</summary>
        public long ConnId { get; }

        /// <summary>Payload bytes sent to this connection.</summary>
        public long BytesSent { get; }

        /// <summary>Messages sent to this connection.</summary>
        public long MessagesSent { get; }
    }

    /// <summary>
    /// A read-only view of the profiler. Every call allocates one snapshot object plus its entries — cache it for a
    /// frame (the overlay refreshes it a few times per second) instead of calling it in a tight loop.
    /// </summary>
    public sealed class NetworkProfilerSnapshot
    {
        internal NetworkProfilerSnapshot(long totalBytesSent, long totalBytesReceived, long totalMessagesSent,
            long totalMessagesReceived, double totalSerializeMilliseconds, NetworkProfilerFrame[] frames,
            NetworkProfilerChannelEntry[] channels, NetworkProfilerObjectEntry[] objects,
            NetworkProfilerRpcEntry[] rpcs, NetworkProfilerConnectionEntry[] connections)
        {
            TotalBytesSent = totalBytesSent;
            TotalBytesReceived = totalBytesReceived;
            TotalMessagesSent = totalMessagesSent;
            TotalMessagesReceived = totalMessagesReceived;
            TotalSerializeMilliseconds = totalSerializeMilliseconds;
            Frames = frames;
            Channels = channels;
            Objects = objects;
            Rpcs = rpcs;
            Connections = connections;
        }

        /// <summary>Cumulative payload bytes sent since the profiler started (or was reset).</summary>
        public long TotalBytesSent { get; }

        /// <summary>Cumulative payload bytes received.</summary>
        public long TotalBytesReceived { get; }

        /// <summary>Cumulative messages sent.</summary>
        public long TotalMessagesSent { get; }

        /// <summary>Cumulative messages received.</summary>
        public long TotalMessagesReceived { get; }

        /// <summary>Cumulative time spent inside state serialization.</summary>
        public double TotalSerializeMilliseconds { get; }

        /// <summary>The frame window, oldest first, always exactly <see cref="NetworkProfilerOptions.SampleWindowFrames"/> long (unused slots are default).</summary>
        public NetworkProfilerFrame[] Frames { get; }

        /// <summary>Per-bucket totals.</summary>
        public NetworkProfilerChannelEntry[] Channels { get; }

        /// <summary>Top objects by bytes sent, descending (at most <see cref="NetworkProfiling.TopObjectCount"/>).</summary>
        public NetworkProfilerObjectEntry[] Objects { get; }

        /// <summary>Game RPC methods by bytes sent, descending.</summary>
        public NetworkProfilerRpcEntry[] Rpcs { get; }

        /// <summary>Per-connection send totals, descending by bytes.</summary>
        public NetworkProfilerConnectionEntry[] Connections { get; }
    }
}
