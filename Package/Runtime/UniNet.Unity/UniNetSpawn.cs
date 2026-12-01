using UniNet.Core.Hosting;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace UniNet.Unity
{
    /// <summary>
    /// Applies client-side dynamic spawns and destroys — called from the generated client hub when a Spawn/Destroy
    /// message arrives (marshalled through the main queue). The spawn message carries the stamped prefab id
    /// (ADR-0024); the object is instantiated from the baked prefab table and verified against the sub composition.
    /// Public only so generated code (in user assemblies) can call it — never call it directly.
    /// </summary>
    public static class UniNetSpawn
    {
        /// <summary>Applies a spawn message from the server — instantiates the prefab, assigns the netId, registers subs, and applies full state (main thread). Generated code only.</summary>
        public static void Apply(ulong netId,
            float px, float py, float pz, float qx, float qy, float qz, float qw,
            ulong prefabId, byte subCount, ulong[] typeKeys, byte[][] states)
        {
            var client = UniNetEnvironment.Client;
            if (client == null) return;

            var existing = client.Get(netId);
            if (existing != null && existing.Length > 0)
            {
                // FR-04 — a duplicate spawn is the AOI re-entry baseline for an EXISTING client instance (the object was
                // deliberately kept client-side on exit). Refresh in place instead of ignoring: a host entry holds the
                // server originals (the server stays authoritative — never overwrite them); a pure client re-applies the
                // spawn-form baseline (transform + per-sub full state, RepNotify raised like the first spawn).
                if (UniNetEnvironment.Server?.GetEntry(netId) != null) return;   // host duplicate — registration already IS the server original
                RefreshExistingInstance(netId, existing, px, py, pz, qx, qy, qz, qw, subCount, typeKeys, states);
                return;
            }

            // Host — reuse the server's component array as the client registration (avoids double instantiation). Values and transform are already the server originals, left as-is.
            var server = UniNetEnvironment.Server;
            var serverEntry = server?.GetEntry(netId);
            if (serverEntry != null && serverEntry.Subs.Length > 0)
            {
                var own = new object[serverEntry.Subs.Length];
                for (int i = 0; i < own.Length; i++) own[i] = serverEntry.Subs[i].Instance;
                client.Register(netId, own);
                for (int i = 0; i < own.Length; i++)
                {
                    var nb = (NetworkBehaviour)own[i];
                    nb.MarkClientRegistered();
                    UniNetTypeRegistry.Find(nb.GetType())?.InitClientSnapshot(nb);   // seed the RepNotify previous-value baseline
                }
                return;
            }

            if (subCount == 0 || typeKeys == null || typeKeys.Length != subCount)
            {
                Debug.LogError($"[UniNet] 스폰 실패 — 서브 구성이 무효 (netId={netId}, subCount={subCount})");
                return;
            }

            // Instantiate the SAME prefab the server spawned — resolved by the stamped id through the baked table (ADR-0024).
            // Unknown id = this build lacks the prefab (not marked here, or version skew) — fail loudly.
            var prefab = UniNetPrefabTable.Lookup(prefabId);
            if (prefab == null)
            {
                Debug.LogError($"[UniNet] 스폰 실패 — 알 수 없는 프리팹 아이디 {prefabId} (netId={netId}) — 이 빌드에 해당 spawnable 프리팹이 없다 (미마킹·버전 어긋남)");
                return;
            }
            var spawned = NetworkObjectPool.Acquire(prefabId, prefab, new Vector3(px, py, pz), new Quaternion(qx, qy, qz, qw));
            var primary = spawned.GetComponent<NetworkBehaviour>();
            if (primary == null)
            {
                Debug.LogError($"[UniNet] 스폰 실패 — 프리팹 루트에 NetworkBehaviour 가 없다 (netId={netId}, prefab={prefab.name})");
                DestroyObject(spawned);   // never leave an unregistered orphan in the scene
                return;
            }

            var comps = primary.gameObject.GetComponents<NetworkBehaviour>();
            if (!VerifySlots(comps, typeKeys))
            {
                Debug.LogError($"[UniNet] 스폰 슬롯 불일치 (netId={netId}, prefab={prefab.name}) — 이 빌드의 프리팹이 서버 구성과 다르다(초과·누락·순서 어긋남) — 양단 프리팹을 동일하게 맞추세요");
                DestroyObject(primary.gameObject);
                return;
            }

            primary.AssignNetId(netId);
            var boxed = (object[])comps;
            client.Register(netId, boxed);
            for (byte i = 0; i < comps.Length; i++)
            {
                comps[i].AssignSubId(i);
                comps[i].AssignNetId(netId);
                comps[i].MarkClientRegistered();

                var handler = UniNetTypeRegistry.Find(comps[i].GetType());
                handler?.InitClientSnapshot(comps[i]);
                if (states != null && i < states.Length && states[i] != null && states[i].Length > 0 && handler != null)
                {
                    var reader = new MessageProtocol.Serialize.MessageBufferReader(states[i]);
                    handler.ApplyDelta(comps[i], ref reader);   // full state — includes InitialOnly; raises RepNotify (local initial values)
                }
            }

            // F07 — the spawn callback sees the finished object: registration marks, baseline applied (contract shared with the server path).
            for (byte i = 0; i < comps.Length; i++) comps[i].NotifyNetworkSpawn();
        }

        /// <summary>
        /// FR-04 — AOI re-entry: applies the spawn-form baseline (transform + per-slot full state) to an EXISTING client
        /// instance without re-instantiating. Slot composition is verified against the message's typeKeys first — a
        /// mismatched message leaves the instance untouched and fails loudly (the same contract as the first spawn).
        /// </summary>
        private static void RefreshExistingInstance(ulong netId, object[] existing,
            float px, float py, float pz, float qx, float qy, float qz, float qw, byte subCount, ulong[] typeKeys, byte[][] states)
        {
            var comps = new NetworkBehaviour[existing.Length];
            for (int i = 0; i < existing.Length; i++)
            {
                if (existing[i] is not NetworkBehaviour nb)
                {
                    Debug.LogError($"[UniNet] 재진입 스폰 실패 — 등록된 슬롯이 NetworkBehaviour 가 아니다 (netId={netId}, slot={i})");
                    return;
                }
                comps[i] = nb;
            }
            if (subCount != comps.Length || typeKeys == null || typeKeys.Length != subCount || !VerifySlots(comps, typeKeys))
            {
                Debug.LogError($"[UniNet] 재진입 스폰 슬롯 불일치 (netId={netId}) — 서버 구성이 클라 인스턴스와 다르다 (초과·누락·순서 어긋남)");
                return;
            }

            // Spawn baseline order — transform first, then per-slot state (the object may have moved while irrelevant).
            comps[0].transform.SetPositionAndRotation(new Vector3(px, py, pz), new Quaternion(qx, qy, qz, qw));
            for (byte i = 0; i < comps.Length; i++)
            {
                var handler = UniNetTypeRegistry.Find(comps[i].GetType());
                if (states != null && i < states.Length && states[i] != null && states[i].Length > 0 && handler != null)
                {
                    var reader = new MessageProtocol.Serialize.MessageBufferReader(states[i]);
                    handler.ApplyDelta(comps[i], ref reader);   // full state — includes InitialOnly; raises RepNotify (same contract as the first spawn baseline)
                }
            }
        }

        // F02b — hidden object → renderers disabled by its Hide signal. Keyed by the instance so a destroyed object's entry
        // is collected with it (no netId-keyed leak across scene unloads); the object stays spawned and registered.
        private static readonly ConditionalWeakTable<NetworkBehaviour, Renderer[]> HiddenRenderers = new();

        /// <summary>
        /// F02b — applies an interest hide/show signal to an already-spawned client instance (main thread). Hide only
        /// disables rendering: the instance, its registration and its components stay alive at the last received state,
        /// and no further replication arrives until the server sends the re-entry baseline. Generated code only.
        /// </summary>
        public static void ApplyVisibility(ulong netId, bool visible)
        {
            var client = UniNetEnvironment.Client;
            if (client == null) return;
            var comps = client.Get(netId);
            if (comps == null || comps.Length == 0 || comps[0] is not NetworkBehaviour primary || primary == null) return;

            if (!visible)
            {
                if (HiddenRenderers.TryGetValue(primary, out _)) return;   // hide is idempotent — keep the original renderer list
                var renderers = primary.GetComponentsInChildren<Renderer>(true);
                var hidden = new List<Renderer>(renderers.Length);
                for (int i = 0; i < renderers.Length; i++)
                {
                    if (renderers[i] == null) continue;
                    // UNI-F7-01: record only what this hide switches off. A renderer the game itself disabled stays off,
                    // otherwise the later show would switch on what the game turned off.
                    if (!renderers[i].enabled) continue;
                    renderers[i].enabled = false;
                    hidden.Add(renderers[i]);
                }
                HiddenRenderers.Add(primary, hidden.ToArray());
                return;
            }

            if (!HiddenRenderers.TryGetValue(primary, out var disabled)) return;   // show without a prior hide is a no-op
            HiddenRenderers.Remove(primary);
            for (int i = 0; i < disabled.Length; i++)
                if (disabled[i] != null) disabled[i].enabled = true;
        }

        /// <summary>Applies a destroy message from the server — unregisters and destroys locally (main thread). No-op if the object is already gone. Generated code only.</summary>
        public static void Remove(ulong netId)
        {
            var client = UniNetEnvironment.Client;
            if (client == null) return;

            var comps = client.Get(netId);
            if (comps != null && comps.Length > 0 && comps[0] is NetworkBehaviour hiddenPrimary)
            {
                // UNI-F8-01 — restore before dropping the record: a pooled instance is released inactive and re-acquired
                // as-is, so discarding the list would resurrect it with the hide's disabled renderers still switched off.
                if (HiddenRenderers.TryGetValue(hiddenPrimary, out var hiddenRenderers))
                {
                    HiddenRenderers.Remove(hiddenPrimary);
                    for (int i = 0; i < hiddenRenderers.Length; i++)
                        if (hiddenRenderers[i] != null) hiddenRenderers[i].enabled = true;
                }
            }
            if (comps != null && comps.Length > 0 && comps[0] is NetworkBehaviour primary && primary != null)
            {
                // F07 — despawn callback while the registration is still intact (NetId/ownership valid), then teardown.
                // The host instance is a server original: the server already ran the despawn callback and destroyed it.
                if (!primary.IsServer)
                    for (int i = 0; i < comps.Length; i++)
                        if (comps[i] is NetworkBehaviour nb0 && nb0 != null)
                            nb0.NotifyNetworkDespawn();
            }
            client.Unregister(netId);
            // F1 — release only a client-owned mirror. On a host the registration IS the server original and the server
            // path (NetworkDestroy / departure cleanup) already released or destroyed it; releasing again would pool one
            // GameObject twice, and the next spawns would put two netIds on a shared instance.
            if (comps != null && comps.Length > 0 && comps[0] is NetworkBehaviour nb && nb != null && !nb.IsServer)
            {
                var prefabId = nb.GetComponent<NetworkSpawnable>()?.PrefabId ?? 0UL;
                if (!NetworkObjectPool.Release(prefabId, nb.gameObject)) DestroyObject(nb.gameObject);
            }
        }

        /// <summary>Checks that the instantiated object's components match the spawn message's sub type list slot by slot.</summary>
        private static bool VerifySlots(NetworkBehaviour[] comps, ulong[] typeKeys)
        {
            if (comps.Length != typeKeys.Length) return false;
            for (int i = 0; i < comps.Length; i++)
                if (UniNetSpawnRegistry.TypeKeyOf(comps[i].GetType()) != typeKeys[i])
                    return false;
            return true;
        }

        private static void DestroyObject(GameObject go)
        {
            if (Application.isPlaying) Object.Destroy(go);
            else Object.DestroyImmediate(go);
        }
    }
}
