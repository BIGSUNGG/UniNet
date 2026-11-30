using System.Collections.Generic;
using UnityEngine;

namespace UniNet.Unity
{
    /// <summary>
    /// UNI-F07 — prefab instance pooling for the spawn/despawn path. OFF by default: while <see cref="Enabled"/> is false
    /// every acquire/release call falls straight through to <c>Object.Instantiate</c>/<c>Object.Destroy</c>, so behavior,
    /// wire bytes and cost are exactly the pre-F07 ones.
    /// <para>
    /// When enabled, a despawned prefab instance is deactivated and kept under one hidden root (keyed by
    /// <see cref="NetworkSpawnable.PrefabId"/>) instead of being destroyed; the next spawn of that prefab wakes it and
    /// resets it (<see cref="NetworkBehaviour.ResetForPoolReuse"/>) before the spawn state is applied. The
    /// <c>OnNetworkSpawn</c>/<c>OnNetworkDespawn</c> contract is NOT affected: the callbacks fire from the network
    /// lifecycle (registration/removal), which runs on both paths identically.
    /// </para>
    /// <para>
    /// Cleanup: <see cref="Clear"/> on scene load (<c>UniNetDriver</c>), on session stop (<c>UniNetManager</c>), and on
    /// domain reload (<see cref="Clear"/> subscription reset). Pooled instances are inactive and carry a dynamic identity,
    /// so scene registration and the server/client sweeps ignore them until they are acquired again.
    /// </para>
    /// </summary>
    public static class NetworkObjectPool
    {
        /// <summary>Opt-in switch — the spawn path pools prefab instances instead of instantiating/destroying them. Default: off.</summary>
        public static bool Enabled { get; set; }

        /// <summary>Per-prefab retention cap — a release beyond the cap destroys the instance instead of keeping it (0 = keep nothing).</summary>
        public static int CapacityPerPrefab
        {
            get => _capacityPerPrefab;
            set => _capacityPerPrefab = value < 0 ? 0 : value;
        }

        private static int _capacityPerPrefab = 32;
        private static readonly Dictionary<ulong, Stack<GameObject>> Pools = new();
        private static Transform _root;

        /// <summary>Instances currently retained for <paramref name="prefabId"/> (diagnostics/tests).</summary>
        public static int Count(ulong prefabId)
            => Pools.TryGetValue(prefabId, out var stack) ? stack.Count : 0;

        /// <summary>Number of prefabs with a retained instance (diagnostics/tests).</summary>
        public static int PooledPrefabCount => Pools.Count;

        /// <summary>
        /// Takes an instance of <paramref name="prefab"/> — a retained one (woken, repositioned, reset) or a fresh
        /// <c>Instantiate</c> when pooling is off, the prefab id is unknown, or the pool is empty.
        /// </summary>
        internal static GameObject Acquire(ulong prefabId, GameObject prefab, Vector3 position, Quaternion rotation)
        {
            if (Enabled && prefabId != 0 && Pools.TryGetValue(prefabId, out var stack))
            {
                while (stack.Count > 0)
                {
                    var pooled = stack.Pop();
                    if (pooled == null) continue;   // destroyed behind the pool's back (scene unload, sweep) — drop the entry
                    // Reposition while inactive and BEFORE activation, then reset: NetworkTransform re-seeds its replicated
                    // pose from this transform (what a fresh Instantiate's Awake used to do), so the spawn state is the placement.
                    pooled.transform.SetParent(null, false);
                    pooled.transform.SetPositionAndRotation(position, rotation);
                    pooled.SetActive(true);
                    foreach (var nb in pooled.GetComponents<NetworkBehaviour>())
                        nb.ResetForPoolReuse();
                    return pooled;
                }
                Pools.Remove(prefabId);
            }
            return Object.Instantiate(prefab, position, rotation);
        }

        /// <summary>
        /// Returns a despawned instance to the pool (deactivated, parented under the hidden root).
        /// Returns false when pooling is off, the prefab is unknown, or the cap is reached — the caller destroys it.
        /// Idempotent: an instance the pool already retains is not stored again (it is the pool's, not the caller's).
        /// </summary>
        internal static bool Release(ulong prefabId, GameObject instance)
        {
            if (!Enabled || prefabId == 0 || instance == null) return false;
            if (_capacityPerPrefab == 0) return false;
            // A retained instance already sits under the hidden root. Releasing it twice would push two entries for one
            // GameObject, and two Acquires would then hand that instance to two netIds at once (the host mirror repeats
            // what the server path already did). Report it as released — the pool owns it, so the caller must not destroy it.
            if (_root != null && instance.transform.parent == _root) return true;

            if (!Pools.TryGetValue(prefabId, out var stack))
            {
                stack = new Stack<GameObject>();
                Pools[prefabId] = stack;
            }
            if (stack.Count >= _capacityPerPrefab) return false;

            instance.SetActive(false);
            instance.transform.SetParent(Root(), false);
            stack.Push(instance);
            return true;
        }

        /// <summary>
        /// Drops every retained instance (destroys them) — scene transition, session stop, or a manual wipe.
        /// Instances currently spawned are untouched: they are released to the pool when their own despawn runs.
        /// </summary>
        public static void Clear()
        {
            foreach (var stack in Pools.Values)
                while (stack.Count > 0)
                {
                    var pooled = stack.Pop();
                    if (pooled != null) DestroyObject(pooled);
                }
            Pools.Clear();

            if (_root != null)
            {
                DestroyObject(_root.gameObject);
                _root = null;
            }
        }

        /// <summary>Domain reload / play mode entry — statics are reset to the shipped defaults (off, nothing retained).</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Enabled = false;
            _capacityPerPrefab = 32;
            Pools.Clear();
            _root = null;
        }

        private static Transform Root()
        {
            if (_root != null) return _root;
            var go = new GameObject("UniNetPool") { hideFlags = HideFlags.HideAndDontSave };
            if (Application.isPlaying) Object.DontDestroyOnLoad(go);   // survives scene loads; Clear() runs on sceneLoaded anyway
            _root = go.transform;
            return _root;
        }

        private static void DestroyObject(Object target)
        {
            if (Application.isPlaying) Object.Destroy(target);
            else Object.DestroyImmediate(target);
        }
    }
}
