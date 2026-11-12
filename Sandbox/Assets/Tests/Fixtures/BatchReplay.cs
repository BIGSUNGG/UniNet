using System;

namespace UniNet.Tests
{
    /// <summary>
    /// Test-side decoder for the wire-13 replication batch. Tick deltas AND baseline full-state (late-join catch-up,
    /// ownership/relevance re-entry) travel on this batch, so a test channel that stubs <c>SendReplicateBatch</c> with
    /// an empty body silently loses both. Forwarding every entry back through the channel's own <c>SendReplicate</c>
    /// keeps a double's pre-batching recording identical whichever wire carried it.
    /// </summary>
    public static class BatchReplay
    {
        public static void Replay(byte[] blob, Action<ulong, byte, int, byte[]> onEntry)
        {
            if (blob == null || blob.Length == 0 || onEntry == null) return;
            var r = new global::MessageProtocol.Serialize.MessageBufferReader(blob);
            int count = r.ReadUInt16();
            for (int i = 0; i < count; i++)
            {
                ulong netId = r.ReadUInt64();
                byte subId = r.ReadByte();
                int methodId = r.ReadInt32();
                int length = r.ReadInt32();
                byte[] payload = length > 0 ? r.ReadBytes(length).ToArray() : Array.Empty<byte>();
                onEntry(netId, subId, methodId, payload);
            }
        }
    }
}
