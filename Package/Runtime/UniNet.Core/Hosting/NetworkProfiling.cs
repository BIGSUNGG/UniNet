using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace UniNet.Core.Hosting
{
    /// <summary>
    /// F09 — network profiler: where the bytes go, per frame, per bucket, per object, per RPC and per connection.
    /// Off by default and free when off (one bool check at each sampled send and one at the frame boundary).
    ///
    /// <para><b>What is measured.</b> Sent bytes/messages are counted at UniNet's own send choke points (the server's
    /// per-connection send channel and the client's existing traffic counters), so the numbers are UniNet payload bytes —
    /// the same contract as <see cref="UniNetTrafficCounters"/>: no UDP/RUDP framing, no ACKs, no DTLS. Received bytes come
    /// from the existing <see cref="UniNetTrafficCounters"/> deltas (generated hubs) — never double counted with the send
    /// path. Serialization time is the wall time spent inside the replication state writers.</para>
    ///
    /// <para><b>Threading.</b> Profiled sends run on the main thread (replication tick and RPC pump), so the accumulators
    /// are plain fields — the same convention as the rest of the send path. Properties and RPCs that send from network
    /// threads (welcome, disconnect notice) are not profiled.</para>
    /// </summary>
    public static class NetworkProfiling
    {
        /// <summary>Default size of the top-object table.</summary>
        public const int DefaultTopObjectCount = 10;

        private const int ChannelCount = 4;   // System / Spawn / State / Rpc

        private static readonly NetworkProfilerOptions _options = new NetworkProfilerOptions();
        private static readonly long[] _channelBytes = new long[ChannelCount];
        private static readonly long[] _channelMessages = new long[ChannelCount];
        private static readonly Dictionary<ulong, ObjectBucket> _objects = new Dictionary<ulong, ObjectBucket>();
        private static readonly Dictionary<int, RpcBucket> _rpcs = new Dictionary<int, RpcBucket>();
        private static readonly Dictionary<long, ConnectionBucket> _connections = new Dictionary<long, ConnectionBucket>();

        private static NetworkProfilerFrame[] _frames = Array.Empty<NetworkProfilerFrame>();
        private static int _windowFrames = -1;
        private static int _writeIndex;

        private static long _frameBytesSent;
        private static long _frameMessagesSent;
        private static long _totalBytesSent;
        private static long _totalMessagesSent;
        private static long _totalBytesReceived;
        private static long _totalMessagesReceived;
        private static double _frameSerializeMilliseconds;
        private static double _totalSerializeMilliseconds;

        private static long _lastServerReceivedBytes;
        private static long _lastServerReceivedMessages;
        private static long _lastClientSentBytes;
        private static long _lastClientSentMessages;
        private static long _lastClientReceivedBytes;
        private static long _lastClientReceivedMessages;
        private static int _topObjectCount = DefaultTopObjectCount;

        /// <summary>Profiler settings — set these before the session starts (see the feature doc for why).</summary>
        public static NetworkProfilerOptions Options => _options;

        /// <summary>True when collection is on. The one branch every instrumented path checks.</summary>
        public static bool Enabled => _options.Enabled;

        /// <summary>True when the overlay should be drawn — requires collection (<see cref="NetworkProfilerOptions.Enabled"/>) and <see cref="NetworkProfilerOptions.ShowOverlay"/>.</summary>
        public static bool OverlayVisible => _options.Enabled && _options.ShowOverlay;

        /// <summary>How many objects the top-N table keeps (0 disables it). Default <see cref="DefaultTopObjectCount"/>.</summary>
        public static int TopObjectCount
        {
            get => _topObjectCount;
            set => _topObjectCount = value < 0 ? 0 : value;
        }

        /// <summary>
        /// Samples one frame: closes the current frame, folds in the received/client-sent counter deltas, and appends the
        /// frame to the window (writing the CSV when the window fills). Called once per frame by the driver; does nothing
        /// when collection is off.
        /// </summary>
        public static void Sample()
        {
            if (!_options.Enabled) return;

            EnsureWindow();
            FoldCounterDeltas();

            _frames[_writeIndex] = new NetworkProfilerFrame(Seconds(), _frameBytesSent, _frameReceivedBytes, _frameMessagesSent,
                _frameReceivedMessages, _frameSerializeMilliseconds);
            _frameBytesSent = 0;
            _frameMessagesSent = 0;
            _frameReceivedBytes = 0;
            _frameReceivedMessages = 0;
            _frameSerializeMilliseconds = 0.0;

            _writeIndex++;
            if (_writeIndex < _frames.Length) return;
            _writeIndex = 0;
            _windowFull = true;
            if (!string.IsNullOrEmpty(_options.CsvOutputPath)) WriteCsv();   // window closed — one CSV batch
        }

        /// <summary>
        /// A read-only snapshot. Allocates the snapshot plus its entries on every call (the frame window is a copy of
        /// <see cref="NetworkProfilerOptions.SampleWindowFrames"/> slots, oldest first) — refresh it a few times per
        /// second rather than every frame.
        /// </summary>
        public static NetworkProfilerSnapshot GetSnapshot()
        {
            EnsureWindow();

            var frames = new NetworkProfilerFrame[_frames.Length];
            CopyWindow(frames);

            var channels = new NetworkProfilerChannelEntry[ChannelCount];
            for (int i = 0; i < ChannelCount; i++)
                channels[i] = new NetworkProfilerChannelEntry((UniNetTrafficChannel)i, _channelBytes[i], _channelMessages[i]);

            var objects = new List<NetworkProfilerObjectEntry>(_objects.Count);
            if (_topObjectCount > 0)
            {
                foreach (var pair in _objects)
                    objects.Add(new NetworkProfilerObjectEntry(pair.Key, pair.Value.TotalBytes, pair.Value.Messages));
                objects.Sort(static (a, b) => b.BytesSent.CompareTo(a.BytesSent));
                if (objects.Count > _topObjectCount) objects.RemoveRange(_topObjectCount, objects.Count - _topObjectCount);
            }

            var rpcs = new List<NetworkProfilerRpcEntry>(_rpcs.Count);
            foreach (var pair in _rpcs)
                rpcs.Add(new NetworkProfilerRpcEntry(pair.Key, pair.Value.Calls, pair.Value.Bytes));
            rpcs.Sort(static (a, b) => b.Bytes.CompareTo(a.Bytes));

            var connections = new List<NetworkProfilerConnectionEntry>(_connections.Count);
            foreach (var pair in _connections)
                connections.Add(new NetworkProfilerConnectionEntry(pair.Key, pair.Value.Bytes, pair.Value.Messages));
            connections.Sort(static (a, b) => b.BytesSent.CompareTo(a.BytesSent));

            return new NetworkProfilerSnapshot(_totalBytesSent, _totalBytesReceived, _totalMessagesSent, _totalMessagesReceived,
                _totalSerializeMilliseconds, frames, channels, objects.ToArray(), rpcs.ToArray(), connections.ToArray());
        }

        /// <summary>
        /// Copies the window into <paramref name="destination"/> oldest first. The ring writes wrap, so storage order is
        /// only time order until the first wrap — every public window read goes through here.
        /// </summary>
        private static void CopyWindow(NetworkProfilerFrame[] destination)
        {
            if (!_windowFull || _writeIndex == 0)
            {
                Array.Copy(_frames, destination, _frames.Length);   // not wrapped yet — storage order is time order
                return;
            }
            int older = _frames.Length - _writeIndex;   // [_writeIndex..) is the older half after the wrap
            Array.Copy(_frames, _writeIndex, destination, 0, older);
            Array.Copy(_frames, 0, destination, older, _writeIndex);
        }

        /// <summary>Frame at time offset <paramref name="offset"/> (0 = oldest) — the write path used by the CSV dump.</summary>
        private static NetworkProfilerFrame WindowFrameAt(int offset)
            => _frames[_windowFull ? (_writeIndex + offset) % _frames.Length : offset];

        /// <summary>
        /// Appends the current frame window in time order (oldest frame first) to <see cref="NetworkProfilerOptions.CsvOutputPath"/> (creating the file and its
        /// header on first write). Called automatically when the window fills; call it yourself to flush on demand. A
        /// relative path resolves against <see cref="UniNetEnvironment.PersistentDataPath"/>. Never throws — a broken path
        /// is reported through <see cref="UniNetEnvironment.LogFault"/> and collection continues.
        /// </summary>
        public static void WriteCsv()
        {
            string path = ResolveCsvPath();
            if (path == null) return;
            try
            {
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                bool writeHeader = !File.Exists(path) || new FileInfo(path).Length == 0;
                var text = new StringBuilder();
                if (writeHeader) text.Append("seconds,bytesSent,bytesReceived,messagesSent,messagesReceived,serializeMs\n");
                for (int i = 0; i < _frames.Length; i++)
                {
                    if (!_windowFull && i >= _writeIndex) break;   // window not filled yet — only the sampled slots are real
                    NetworkProfilerFrame frame = WindowFrameAt(i);   // time order, not ring storage order
                    text.Append(frame.Seconds.ToString("F3", CultureInfo.InvariantCulture)).Append(',')
                        .Append(frame.BytesSent).Append(',')
                        .Append(frame.BytesReceived).Append(',')
                        .Append(frame.MessagesSent).Append(',')
                        .Append(frame.MessagesReceived).Append(',')
                        .Append(frame.SerializeMilliseconds.ToString("F3", CultureInfo.InvariantCulture)).Append('\n');
                }
                File.AppendAllText(path, text.ToString());
            }
            catch (Exception exception)
            {
                UniNetEnvironment.LogFault(new IOException($"[UniNet] 네트워크 프로파일러 CSV 기록 실패: {path}", exception));
            }
        }

        // ---- instrumentation hooks (send path) -------------------------------------------------------------------

        /// <summary>Counts one message sent to one connection. Ignored when collection is off.</summary>
        internal static void OnSend(long connId, UniNetTrafficChannel channel, int methodId, ulong netId, int bytes)
        {
            if (!_options.Enabled) return;
            if (bytes < 0) bytes = 0;

            _totalBytesSent += bytes;
            _frameBytesSent += bytes;
            _totalMessagesSent++;
            _frameMessagesSent++;

            int bucket = (int)channel;
            if ((uint)bucket < ChannelCount)
            {
                _channelBytes[bucket] += bytes;
                _channelMessages[bucket]++;
            }

            if (connId != 0)
            {
                if (!_connections.TryGetValue(connId, out ConnectionBucket connection))
                    _connections[connId] = connection = new ConnectionBucket();
                connection.Bytes += bytes;
                connection.Messages++;
            }

            if (netId != 0)
            {
                if (!_objects.TryGetValue(netId, out ObjectBucket entry))
                    _objects[netId] = entry = new ObjectBucket();
                if ((uint)bucket < ChannelCount) entry.Bytes[bucket] += bytes;
                entry.Messages++;
            }

            if (bucket == (int)UniNetTrafficChannel.Rpc && methodId > 0)
            {
                if (!_rpcs.TryGetValue(methodId, out RpcBucket rpc))
                    _rpcs[methodId] = rpc = new RpcBucket();
                rpc.Calls++;
                rpc.Bytes += bytes;
            }
        }

        /// <summary>
        /// Attributes one replication-batch entry to its object. Frame/channel/connection totals already counted the batch
        /// blob once, so this only fills the per-object table — no double counting.
        /// </summary>
        internal static void OnBatchEntry(ulong netId, int bytes)
        {
            if (!_options.Enabled || netId == 0) return;
            if (bytes < 0) bytes = 0;
            if (!_objects.TryGetValue(netId, out ObjectBucket entry))
                _objects[netId] = entry = new ObjectBucket();
            entry.Bytes[(int)UniNetTrafficChannel.State] += bytes;
            entry.Messages++;
        }

        /// <summary>Starts a serialization measurement; 0 when collection is off (the caller then skips the end hook cost too).</summary>
        internal static long BeginSerialization() => _options.Enabled ? Stopwatch.GetTimestamp() : 0L;

        /// <summary>Adds the elapsed time of a serialization measurement started by <see cref="BeginSerialization"/>.</summary>
        internal static void EndSerialization(long startTimestamp)
        {
            if (startTimestamp == 0L) return;
            double milliseconds = (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;
            _frameSerializeMilliseconds += milliseconds;
            _totalSerializeMilliseconds += milliseconds;
        }

        /// <summary>Clears every counter, table and frame (test isolation; also a manual reset).</summary>
        internal static void ResetForTests()
        {
            _options.Enabled = false;
            _options.ShowOverlay = false;
            _options.SampleWindowFrames = 120;
            _options.CsvOutputPath = null;
            _topObjectCount = DefaultTopObjectCount;
            Array.Clear(_channelBytes, 0, ChannelCount);
            Array.Clear(_channelMessages, 0, ChannelCount);
            _objects.Clear();
            _rpcs.Clear();
            _connections.Clear();
            _frames = Array.Empty<NetworkProfilerFrame>();
            _windowFrames = -1;
            _writeIndex = 0;
            _windowFull = false;
            _frameBytesSent = 0;
            _frameMessagesSent = 0;
            _frameReceivedBytes = 0;
            _frameReceivedMessages = 0;
            _totalBytesSent = 0;
            _totalMessagesSent = 0;
            _totalBytesReceived = 0;
            _totalMessagesReceived = 0;
            _frameSerializeMilliseconds = 0.0;
            _totalSerializeMilliseconds = 0.0;
            _lastServerReceivedBytes = 0;
            _lastServerReceivedMessages = 0;
            _lastClientSentBytes = 0;
            _lastClientSentMessages = 0;
            _lastClientReceivedBytes = 0;
            _lastClientReceivedMessages = 0;
        }

        // ---- internals -------------------------------------------------------------------------------------------

        private static bool _windowFull;
        private static long _frameReceivedBytes;
        private static long _frameReceivedMessages;

        private static void EnsureWindow()
        {
            int wanted = _options.SampleWindowFrames < 1 ? 1 : _options.SampleWindowFrames;
            if (wanted == _windowFrames) return;
            _windowFrames = wanted;
            _frames = new NetworkProfilerFrame[wanted];
            _writeIndex = 0;
            _windowFull = false;
        }

        /// <summary>
        /// Folds the traffic-counter deltas that the send decorator cannot see: client→server sends and everything received
        /// (the generated hubs count those). A counter that went backwards means a new session — resync from zero.
        /// </summary>
        private static void FoldCounterDeltas()
        {
            NetworkServer server = UniNetEnvironment.Server;
            if (server != null)
            {
                UniNetTrafficCounters counters = server.TrafficStats;
                long received = counters.BytesReceived;
                long receivedMessages = counters.PacketsReceived;
                if (received < _lastServerReceivedBytes) _lastServerReceivedBytes = 0;
                if (receivedMessages < _lastServerReceivedMessages) _lastServerReceivedMessages = 0;
                AddReceived(received - _lastServerReceivedBytes, receivedMessages - _lastServerReceivedMessages);
                _lastServerReceivedBytes = received;
                _lastServerReceivedMessages = receivedMessages;
            }

            NetworkClient client = UniNetEnvironment.Client;
            if (client == null) return;
            UniNetTrafficCounters clientCounters = client.TrafficStats;
            long sent = clientCounters.BytesSent;
            long sentMessages = clientCounters.PacketsSent;
            if (sent < _lastClientSentBytes) _lastClientSentBytes = 0;
            if (sentMessages < _lastClientSentMessages) _lastClientSentMessages = 0;
            _frameBytesSent += sent - _lastClientSentBytes;
            _totalBytesSent += sent - _lastClientSentBytes;
            _frameMessagesSent += sentMessages - _lastClientSentMessages;
            _totalMessagesSent += sentMessages - _lastClientSentMessages;
            _lastClientSentBytes = sent;
            _lastClientSentMessages = sentMessages;

            long clientReceived = clientCounters.BytesReceived;
            long clientReceivedMessages = clientCounters.PacketsReceived;
            if (clientReceived < _lastClientReceivedBytes) _lastClientReceivedBytes = 0;
            if (clientReceivedMessages < _lastClientReceivedMessages) _lastClientReceivedMessages = 0;
            AddReceived(clientReceived - _lastClientReceivedBytes, clientReceivedMessages - _lastClientReceivedMessages);
            _lastClientReceivedBytes = clientReceived;
            _lastClientReceivedMessages = clientReceivedMessages;
        }

        private static void AddReceived(long bytes, long messages)
        {
            if (bytes > 0)
            {
                _totalBytesReceived += bytes;
                _frameReceivedBytes += bytes;
            }
            if (messages > 0)
            {
                _totalMessagesReceived += messages;
                _frameReceivedMessages += messages;
            }
        }

        private static string ResolveCsvPath()
        {
            string raw = _options.CsvOutputPath;
            if (string.IsNullOrEmpty(raw)) return null;
            if (Path.IsPathRooted(raw)) return raw;
            string root = UniNetEnvironment.PersistentDataPath;
            return string.IsNullOrEmpty(root) ? raw : Path.Combine(root, raw);
        }

        private static double Seconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        private sealed class ObjectBucket
        {
            internal readonly long[] Bytes = new long[ChannelCount];
            internal long Messages;

            internal long TotalBytes
            {
                get
                {
                    long total = 0;
                    for (int i = 0; i < Bytes.Length; i++) total += Bytes[i];
                    return total;
                }
            }
        }

        private sealed class RpcBucket
        {
            internal long Calls;
            internal long Bytes;
        }

        private sealed class ConnectionBucket
        {
            internal long Bytes;
            internal long Messages;
        }
    }
}
