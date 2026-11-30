using System.Collections.Generic;
using DRPC;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>Shared P3 replication test support — recording system channel plus scene registration helper.</summary>
    internal static class ReplicationTestSupport
    {
        /// <summary>Registers a scene object exactly as the live path does (keyed by the component's NetId). Caller owns DestroyImmediate.</summary>
        internal static T RegisterScene<T>(NetworkServer server, string name) where T : NetworkBehaviour
        {
            var go = new GameObject(name);
            var comp = go.AddComponent<T>();
            server.RegisterSceneObject(comp.NetId, new object[] { comp });
            return comp;
        }
    }

    /// <summary>Test channel that records every system message instead of sending it.</summary>
    internal class RecordingChannel : IUniNetSystemChannel
    {
        public long UniNetConnId { get; set; }
        internal readonly List<string> Order = new();   // cross-message send order — OWN-001 baseline assertions (owner before state/spawn)
        internal readonly List<(ulong netId, byte subId, int methodId, byte[] payload)> Replicates = new();
        internal readonly List<(RpcDeliveryMode mode, List<(ulong netId, byte subId, int methodId, byte[] payload)> entries)> Batches = new();
        internal readonly List<byte[]> BatchBlobs = new();   // F05 — raw wire-13 frames (trailer assertions need the bytes, not the parsed entries)
        internal readonly List<ulong> Spawns = new();
        internal readonly List<ulong> Destroys = new();
        internal readonly List<(ulong netId, long owner)> Owners = new();
        internal readonly List<double> TimeSyncs = new();
        internal readonly List<UniNet.Core.UniNetDisconnectReason> DisconnectNotices = new();
        internal readonly List<string> LoadScenes = new();
        internal readonly List<UniNet.Core.Hosting.SceneLoadMode> LoadSceneModes = new();   // ADR-0057 — mode per recorded SendLoadScene
        internal readonly List<(ulong netId, bool visible)> Visibilities = new();   // F02b — hide/show signals (wire 16)

        public void Clear()
        {
            Order.Clear();
            Replicates.Clear();
            Batches.Clear();
            BatchBlobs.Clear();
            Spawns.Clear();
            Destroys.Clear();
            Owners.Clear();
            TimeSyncs.Clear();
            DisconnectNotices.Clear();
            LoadScenes.Clear();
            LoadSceneModes.Clear();
            Visibilities.Clear();
            RpcSends.Clear();
        }

        public void SendWelcome(long connId, string serverVersion, string sessionToken) { }
        public void SendOwnerUpdate(ulong netId, long ownerConnId)
        {
            Owners.Add((netId, ownerConnId));
            Order.Add($"owner:{netId}:{ownerConnId}");
        }
        public void SendReplicate(ulong netId, byte subId, int methodId, byte[] payload)
        {
            if (payload != null && payload.Length > 0)
            {
                Replicates.Add((netId, subId, methodId, payload));
                Order.Add($"replicate:{netId}:{subId}");
            }
        }

        public void SendReplicateBatch(byte[] blob, RpcDeliveryMode mode)
        {
            var r = new global::MessageProtocol.Serialize.MessageBufferReader(blob);
            int count = r.ReadUInt16();
            var entries = new List<(ulong netId, byte subId, int methodId, byte[] payload)>(count);
            for (int i = 0; i < count; i++)
            {
                ulong netId = r.ReadUInt64();
                byte subId = r.ReadByte();
                int methodId = r.ReadInt32();
                int len = r.ReadInt32();
                byte[] payload = len > 0 ? r.ReadBytes(len).ToArray() : System.Array.Empty<byte>();
                entries.Add((netId, subId, methodId, payload));
                if (payload.Length > 0)
                {
                    Replicates.Add((netId, subId, methodId, payload));   // merged view — pre-batching assertions keep passing
                    Order.Add($"replicate:{netId}:{subId}");             // per-entry order, exactly as the unbatched wire reported it
                }
            }
            Batches.Add((mode, entries));
            BatchBlobs.Add(blob);   // F05 — the raw frame (the parser above stops after `count` entries and ignores any trailer)
        }

        public void SendSpawn(ulong netId, float px, float py, float pz, float qx, float qy, float qz, float qw,
            ulong prefabId, byte subCount, ulong[] typeKeys, byte[][] states)
        {
            Spawns.Add(netId);
            Order.Add($"spawn:{netId}");
        }
        public virtual void SendDestroy(ulong netId)
        {
            Destroys.Add(netId);
            Order.Add($"destroy:{netId}");
        }
        public void SendVisibility(ulong netId, bool visible)   // F02b — wire 16
        {
            Visibilities.Add((netId, visible));
            Order.Add($"visibility:{netId}:{visible}");
        }
        public void SendTimeSync(double serverTime) => TimeSyncs.Add(serverTime);
        public System.Threading.Tasks.Task SendDisconnectNoticeAsync(UniNet.Core.UniNetDisconnectReason reason)
        {
            DisconnectNotices.Add(reason);
            return System.Threading.Tasks.Task.CompletedTask;
        }
        public void SendLoadScene(string sceneName) => LoadScenes.Add(sceneName);
        public void SendLoadScene(string sceneName, UniNet.Core.Hosting.SceneLoadMode mode)   // ADR-0057 — shadows the interface default so modes are recorded
        {
            LoadScenes.Add(sceneName);
            LoadSceneModes.Add(mode);
        }
        /// <summary>F01 — game/system RPCs that reached this channel through <see cref="UniNetSend"/>. Cleared by <see cref="Clear"/>.</summary>
        internal readonly List<(int methodId, byte[] payload)> RpcSends = new();

        public void UniNetSend(int methodId, byte[] payload, RpcDeliveryMode mode)
            => RpcSends.Add((methodId, payload));
    }
}
