---
name: uninet
description: User manual for the UniNet Unity networking library (com.ds.uninet) — server-authoritative RPCs, replicated state, dynamic spawning, bandwidth policies, prediction, lag compensation, compile diagnostics & runtime errors, and advanced tuning. Use when writing, reviewing, or debugging Unity game code that consumes UniNet, or when wiring a Unity project to a dedicated game server.
---

# UniNet — User Manual

This is the consumer-facing manual for **UniNet** (`com.ds.uninet`), written for developers and AI agents using the library in **their own Unity project**. It covers every implemented feature, wrong-usage failure modes, and deep tuning paths. It does not require access to the UniNet repository — everything a consumer needs is here.

## Overview

UniNet is a **server-authoritative** networking framework for Unity, targeting the feature level of Unreal Engine's Network Framework. You declare RPCs and replicated state directly on `MonoBehaviour` subclasses; a Roslyn source generator (bundled with the package) wires dispatch, serialization, and replication.

- **Principle** — "Simple to use, powerful under the hood."
- **Server is always authoritative.** Clients send `[ServerRpc]`s and receive replicated state. Works for dedicated servers and listen-servers (host) alike — one API on both sides.
- **Requirements** — Unity 6000.0+ (Unity 6 LTS), runtime targets `netstandard2.1`, server runs as a Unity server build.
- **Zero external setup** — transport (RUDP + optional DTLS), serialization, and RPC plumbing ship as DLLs inside the package.

### Install

Add one line to your project's `Packages/manifest.json`:

```json
"com.ds.uninet": "https://github.com/BIGSUNGG/UniNet.git?path=/Package#v0.24.0"
```

> 최신 릴리스 태그는 `v0.24.0`이다. 이 문서 뒤쪽에서 서술하는 0.25.0 항목(사전 인증 와이어 상한 ADR-0058 등)은 **아직 태그되지 않은 개발 상태**이므로, 핀으로는 받을 수 없다.

- `#v0.24.0` pins a release tag (omit to track the default branch).
- All dependencies are bundled — no NuGet feed, no extra config. Private repos work if your editor account can `git clone`.

### Mental model

| Concept | Meaning |
| --- | --- |
| `NetworkBehaviour` | Base class for networked components. Declare `partial` — the generator fills in the plumbing. |
| `netId` + `SubId` | Two-level identity: one `netId` per GameObject, one `SubId` slot per `NetworkBehaviour` component. Scene objects: the id is **stamped into the scene asset at save time** (hash of the `GlobalObjectId`) — stable across renames, sibling reorders, hierarchy changes, `DontDestroyOnLoad`, and differing build versions. Never-stamped objects fall back to the legacy hierarchy-path hash. Dynamic spawns: server-assigned. Scene objects register at connection start **and on every scene load** (v0.2.1) — scenes loaded after connecting (lobby → gameplay) register automatically on the next main-pump drain after the load (v0.2.2, deferred out of the load callback); keep your scene-ready gate before the server targets the new scene's objects with RPCs. |
| `IsServer` / `IsClient` / `IsOwner` | Role booleans on every behaviour (≈ UE Authority / AutonomousProxy / SimulatedProxy). Branch simulation and input on them. |
| Server tick | The server diffs `[Replicated]` snapshots every tick and sends only changed fields to each client. |
| Main-thread contract | All RPC execution, replication application, and lifecycle events fire on the Unity main thread. You never touch network threads. |

### Quick start

**Namespaces** — `UniNet.Core` (`[Replicated]`/`[ServerRpc]`/`[ClientRpc]`/`Delivery`), `UniNet.Core.Hosting` (runtime types used in the snippets below: `UniNetTime`, `UniNetEndpointOptions`, `UniNetEnvironment`, `MoveSimulation<,>`, `SnapshotBuffer<>`, `RpcSender`, `NetworkServer`/`NetworkClient`), and `UniNet.Unity` (`NetworkBehaviour`, `NetworkTransform`, `UniNetManager`).

```csharp
using System.Threading.Tasks;
using UniNet.Core;      // Replicated / ServerRpc / ClientRpc / Delivery live here
using UniNet.Unity;
using UnityEngine;

public sealed partial class Player : NetworkBehaviour
{
    [Replicated(Notify = nameof(OnHpChanged))]   // server-authoritative field, auto-synced
    private int _hp = 100;

    private void OnHpChanged(int prevHp) { /* update UI with previous value */ }

    [ServerRpc(Validate = true)]                 // client → server; owner-only by default
    private partial void RpcRequestHit(int damage);
    private Task<bool> RpcRequestHit_Validate(int damage) => Task.FromResult(damage > 0);
    private void RpcRequestHit_Implementation(int damage) => _hp -= damage;

    [ClientRpc(Delivery.Unreliable)]             // server → specific client(s)
    private partial void RpcPlayHitFx(int damage);
    private void RpcPlayHitFx_Implementation(int damage) { /* FX */ }

    private void Update()
    {
        if (!IsOwner) return;
        if (Input.GetKeyDown(KeyCode.Space)) RpcRequestHit(10);
    }
}

// Bootstrap — pick one:
await UniNetManager.HostAsync(7777);                    // server + client in one process (dev)
// await UniNetManager.ServerAsync(7777);               // dedicated server
// await UniNetManager.ClientAsync("127.0.0.1", 7777);  // client
```

Rules that follow from the design:

- RPC methods are `partial` declarations — the body goes in `{Name}_Implementation`, never in the declaration.
- Legal C# parameter names, including `netId`, `r`, `server`, and escaped keywords, are supported without colliding with generated codec locals. Public payload names remain available for named arguments. In a targeted `To` companion, use a positional recipient if the payload itself has `connId`: the recipient name is prefixed with `__` until it no longer conflicts.
- Wrong declarations fail at **compile time** with `UNINET0xx` diagnostics (see Exception & Error).
- Minimal runnable sample: Package Manager → **UniNet ▸ Samples ▸ Basics**.

## Core Usage

### RPC — three kinds

| Attribute | Direction | Notes |
| --- | --- | --- |
| `[ServerRpc]` | client → server | **Owner-only by default**; runs on the server. |
| `[ClientRpc]` | server → specific clients | A client-side call is ignored (UE parity). Sent only to eligible connections (see the send gate below). |
| `[MulticastRpc]` | server → everyone (+ server) | Called on a client it executes locally without propagating. |

- **Game-RPC send gate (server → client)** — broadcast `[ClientRpc]`, the `To`/`ToOwner` companions, and `[MulticastRpc]` network sends go only to connections that are **approved and not scene-held** (`!Disconnected && VersionApproved && !AwaitingSceneReady`). Calls made before approval or during a scene transition are **dropped immediately — no queue, no replay**; the multicast local execution and the system handshake (Welcome etc.) are unaffected. A connection that was approved but never changed scenes sends normally.

- **Delivery modes** — `[ClientRpc(Delivery.Unreliable)]` / `[MulticastRpc(Delivery.Unreliable)]` for loss-tolerant data (movement, FX). Default is `Delivery.ReliableOrdered`. The bundled RUDP transport provides five delivery modes underneath.
- **Owner enforcement (security default)** — the server rejects `ServerRpc` calls from connections that do not own the object (spoofed `netId` payloads cannot invoke another object's RPC). Opt out for cross-client reporting with `[ServerRpc(RequireOwnership = false)]`. Rejections are logged with a rate-limited warning (see Exception & Error).
- **Validation hooks (opt-in)** — `[ServerRpc(Validate = true)]` awaits `{Name}_Validate` (same parameters, returns `Task<bool>`) after the ownership check; returning `false` skips the implementation. There is **no automatic detection**: a `_Validate` method without the flag never runs (warning UNINET012).
- **Verified sender context (ADR-0056)** — append a trailing `RpcSender` parameter to `{Name}_Implementation` and/or `{Name}_Validate` and the generated dispatch injects the transport-assigned caller. `sender.ConnId` is unforgeable (never a client-supplied argument, never on the wire), `sender.IsLocal` marks server/host direct calls, `sender.PlayerNetId` resolves the connection's declared player object (main thread). The RPC declaration and every call site stay unchanged. Replace any existing "pass connId as an argument" pattern — client arguments are forgeable.
- **Message parameters** — RPC parameters can be primitives, `string`, or `[Message]` types (MessageProtocol). `[Message]` types support **official polymorphism**: declare the base type, send a subclass, cast on receipt. One-dimensional collections (`T[]` / `List<T>` with a supported element type) are also accepted as RPC parameters: null flag + `UInt16` element count + elements in order. **Length limit**: at most **65,535 elements** — anything larger throws `ArgumentException` before serialization (no silent truncation). A malformed payload (truncated collection, unconsumed trailing bytes) is dropped at the generated decode boundary and never invokes your implementation.

```csharp
[Message] public partial class DamageMsg { public int Amount { get; set; } }
[Message] public partial class CriticalHitMsg : DamageMsg { public float Multiplier { get; set; } = 2f; }

[ServerRpc]
private partial void RpcApplyDamage(DamageMsg damage);      // declare base type

RpcApplyDamage(new CriticalHitMsg { Amount = 20 });          // send subclass

private void RpcApplyDamage_Implementation(DamageMsg damage)
{
    if (damage is CriticalHitMsg crit) { /* subclass fields survive the wire */ }
}
```

Every concrete type sent must carry `[Message]` (non-ID message kinds are unsupported). Nested collections (`List<List<int>>`) are rejected with UNINET002 — wrap inner collections in a `[Message]` type.

### Replicated state

```csharp
[Replicated] private float _x;                                          // everyone, always
[Replicated(Notify = nameof(OnDamageChanged))] private int _damage;     // RepNotify: fires on clients with previous value
[Replicated(ReplicateCondition.OwnerOnly)] private int _aimYaw;         // owning client only
[Replicated(ReplicateCondition.SkipOwner)] private int _teamId;         // everyone except the owner
[Replicated(ReplicateCondition.InitialOnly)] private int _seed;         // once at spawn/catch-up, never again
[Replicated(Serializer = typeof(PositionQuantized))] private Vector3 _pos;  // custom wire format (see Advanced)
[Replicated] private List<int> _scores = new();                         // element-level deltas (see Advanced)
```

- Server-authoritative only: clients receive; the server diffs per tick and sends only changed fields (or changed collection elements).
- **RepNotify** — `Notify = nameof(Callback)` fires on clients whenever the field changes over the network, receiving the **previous value**. On the host, the callback fires without re-applying the value (the host keeps the authoritative original).
- **Late-join catch-up** — a connecting client automatically receives the full state of every scene and dynamic object, each preceded by its ownership baseline (existing `OwnerUpdate` wire, owner 0 included — overwrites stale client metadata) so `IsOwner` and `Notify` see the real owner from the moment state applies (OWN-001); initial dynamic spawn broadcasts (`BroadcastSpawn`) send the owner notice right before the spawn state, same order. The same baseline rides relevancy re-entry (scene and dynamic); irrelevant objects are excluded from it (no all-connection broadcast).
- The server keeps the authoritative original on the host process; client-side re-application rules never fight the server copy.

### Dynamic objects & ownership

```csharp
using static UniNet.Unity.Net;   // optional: unqualified NetworkInstantiate / NetworkDestroy

// One call on the server: clones the original, registers it, and propagates the spawn
// (netId, type keys, transform, full initial state) to all clients.
// The RETURN VALUE is the registered instance — the original template stays put, clean it up yourself.
var projectile = NetworkInstantiate(_projectilePrefab, pos, rot);   // prefab must carry NetworkSpawnable
UniNetManager.NetworkDestroy(projectile);        // destroy propagates to all clients

// Seed private [Replicated] initial values (the InitialOnly baseline) via the configure callback —
// Object.Instantiate only copies public/[SerializeField] fields, so private state needs this:
var avatar = UniNetManager.NetworkInstantiate(_avatarPrefab,
    clone => clone.GetComponent<Player>().InitServerState("Alpha"));

// Spawn owned by a specific connection, the moment it connects:
var token = UniNetManager.NetworkInstantiate(_avatarPrefab, connId);   // explicit owner: UniNetManager's overload (Net does not expose ownerConnId)
```

- **Spawnable prefab gating (ADR-0024, Fusion-style)** — a prefab must carry a `NetworkSpawnable` marker on its root to be spawnable. Save the prefab once in the editor: the postprocessor stamps a GUID-hash id and bakes `Assets/Resources/UniNet/UniNetPrefabTable.asset` (auto, per project). `NetworkInstantiate` accepts only stamped prefabs — unmarked prefabs and runtime-created objects are rejected (warning + null). The spawn message carries the prefab id and every client instantiates its own copy of the same prefab; both ends must ship the prefab asset. Composition mismatches are rejected (no auto-restore). Multiple prefabs per component type are allowed.
- **Targeted editor persistence (F07)** — stamp/table writes are coalesced into a deferred `SaveAssetIfDirty` for only the prefab/table assets changed by that operation, never global `SaveAssets`. Unrelated dirty assets stay unsaved; saving a target still persists that entire target asset.
- **Client generation cleanup (F06/F08)** — `ClientAsync`/`ReconnectAsync` remove the old client's dynamic mirrors before replacing its registry. `ClientStop` also removes mirrors but preserves the live host server's authoritative originals by component/GameObject identity, not recycled netId; server stop still destroys server dynamics. In Play Mode destruction is deferred to Unity's normal end-of-frame boundary. Driver recreation pairs its scene-loaded subscription with actual destruction.
- **Ghost prevention** — a registered object destroyed with plain `Destroy` is detected and the destroy is propagated. Prefer `NetworkDestroy` (propagation is immediate and intentional, not detected after the fact).
- **Multiple `NetworkBehaviour`s per object** — two-level identity gives each component its own SubId slot (up to 255 per object, same-type duplicates allowed). **Never add/remove `NetworkBehaviour`s at runtime** — slot order must match on both ends.
- **Ownership** — `NetworkInstantiate(original, ownerConnId)` preserves the trusted server's explicit owner selection. Without an explicit owner, dynamic spawns round-robin only among `CanReceiveGameData` participants (approved, connected, not scene-held); if none qualify, owner stays 0 until normal reassignment. Approved clients with no scene-transition history qualify normally. `ReassignOwnership` keeps live owners intact and reassigns only orphans, so reconnections and restarts cannot steal ownership.
- **Death gate clears pending prediction (0.13.0, ADR-0049)** — when `NetworkTransform.SimulationEnabled` turns off (death/disable), the engine calls `DropPendingHistory()` on the injected simulation once: unsent inputs and predicted history are cleared while the authoritative `TState` and latest input survive (the `MoveSimulation` implementation; the interface default falls back to `OnTeleport()`, which clears everything). On re-enable the component re-anchors to the server position — a remote respawn never renders the pre-death trajectory or replays dead-era inputs. Implement custom `INetworkMoveSimulation`s accordingly.
- **Opt-in input expiry (0.14.0, ADR-0050)** — by default `MoveSimulation` holds the last input forever while the input queue is empty (hold-last). Construct with `inputExpirySteps: N` (0 = disabled) to make the server seal the input to `default(TInput)` after N starved steps (swapped once, idempotent) until fresh input arrives — stops runaway movement for stalled connections and grace-session owners. The timer resets on `OnTeleport` / `ResetOwnershipStream` / `DropPendingHistory` and on every `SetInput` refresh (a live host feed never expires). Choose `TInput` so that `default` is a safe posture — the framework applies it verbatim (determinism contract).
- **Zero-copy move input (Round-1 PERF-002)** — the server receive path no longer copies each input payload: `INetworkMoveSimulation` gained `AdoptInput(uint seq, ReadOnlySpan<byte> payload)` with a **default implementation** that copies to an exact-size array and calls the old `AdoptInput(uint, byte[])`, so a custom engine needs no change; `MoveSimulation<,>` parses the span in place (zero allocation per receive). If you implement the interface yourself and want the saving, override the span overload and forward to your parser; malformed/short payloads must still be dropped (not thrown) — the built-in path reports them through the malformed-input counter and throttle.
- **ServerRpc ownership is re-checked after an awaited `Validate` (Round-1 ARCH-001)** — the generated dispatch verifies the sender still owns the object *after* `{Rpc}_Validate` returns, not only at frame arrival. A ServerRpc whose Validate awaits (network lookup, permission service) can therefore be dropped if the object changed owner or the sender disconnected meanwhile — the drop goes through the usual rejection counter and throttled warning. Keep Validate short, or re-check ownership inside your implementation when it must survive a transfer.
- **State-only ack reconciliation (v0.23.0, FR-05)** — an ack whose predicted position already matches within `RollbackThresholdSq` no longer returns early: the engine calls `ReconcileState(ackSeq, serverState, serverPos, ref x, ref y, ref z)` on the injected simulation, which byte-compares the state snapshot recorded for that sequence in the prediction history against the server's echoed state and, only on divergence, restores the authoritative `TState` and re-simulates the unacknowledged inputs (identical replay semantics to `Rollback`, returns `true`; the caller then resets its render baseline). An agreeing ack costs one comparison — no re-simulation. **Caveat**: the comparison is an exact byte match on `WriteState` output, so a lossy state codec (e.g. quantized floats) can encode distinct states identically — divergence below wire precision is skipped (the same wire-precision limit the rollback restore already has). The interface default is a no-op returning `false`, so custom `INetworkMoveSimulation` implementations keep the legacy discard-only behavior unless they implement it. Wire fields, the death gate, the ownership epoch, and the teleport re-anchor are unchanged.

- **Ownership-change event (0.5.0)** — `NetworkClient.OwnershipChanged(netId, prev, next)` fires only when the owner value actually changes (first assignment is a baseline — silent; repeated same-owner notices are silent). It fires on the **DRPC dispatch thread**: marshal with `UniNetEnvironment.QueueOnMain` before touching Unity state, and null-guard your local netId lookup (notices arrive for objects this client has not registered):

    ```csharp
    client.OwnershipChanged += (netId, prev, next) =>
        UniNetEnvironment.QueueOnMain(() => {
            var mine = client.Get(netId)?[0] as MyBehaviour;   // unregistered netIds arrive here too
            if (mine != null && next == client.LocalConnId) { /* I gained this object */ }
        });
    ```

- **Dispatch registration-collision guard (0.17.0)** — user-range method IDs (>= 64) reject a DIFFERENT handler registered over a taken ID (cross-assembly FNV clash): first-wins, surfaced through `LogFault` with both method names. Re-registering the same method is idempotent (safe across domain-reload-free play sessions). Reserved wire IDs (< 64) keep the multi-assembly silent-overwrite wiring.

- **Persistent rotation/scale sync (0.21.0)** — `NetworkTransform` gains `SyncRotation` (Slerp-interpolated quaternion with angular-snap) and `SyncScale` (immediate) opt-in flags, plus `SetNetworkRotation(Quaternion)` for server-authoritative rotation teleports. Default off — existing games unchanged.

- **Server-time contract (0.20.0)** — `UniNetTime.Now` guarantees forward progress (an offset decrease stalls rendering time for at most 0.25·|Δoffset|, then catches up), monotonicity, and a documented constant bias of at most the s2c one-way delay (no RTT/2 compensation — same as UE-style pushes). Not thread-safe: apply on the main thread (QueueOnMain does this for you).

- **Symmetric stop/fail/restart lifecycle (0.19.0)** — `ServerStopAsync` now sweeps dynamically spawned objects like the synchronous stop; a failed `ServerAsync` listen rolls the environment back (`Server == null`) before rethrowing; and scene objects re-register automatically to a new server/client instance after any stop/restart cycle (generation-stamped registration — previously silently dropped). Await `ServerStopAsync` on the main thread (it destroys Unity objects).

- **Enum parameters and replicated fields (0.18.0)** — enums are accepted wherever primitives are (RPC parameters, `[Replicated]` fields, collection elements): the generator resolves the declared underlying integer (byte..ulong) and emits its codec with explicit casts — wire bytes identical to the backing primitive. Out-of-range values pass through unvalidated (UE/Photon parity) — do range checks in your `[ServerRpc(Validate = true)]` hook. Nullable enums are not supported.

- **Malformed-payload guards (0.16.0)** — the generated OwnerUpdate and single-Replicate receivers contain their parse failures at the handler boundary: a truncated or forged payload is dropped (counted in `NetworkClient.FaultedPayloadCount` and surfaced through `LogFault`) and the next well-formed message applies normally. `FaultedPayloadCount` is the log-independent way to observe silent drops.

- **Targeted ClientRpc companions (0.15.0, ADR-0051)** — every `[ClientRpc]` gains `{Name}To(long connId, args)` (one connection) and `{Name}ToOwner(args)` (the object's owner) alongside the unchanged broadcast call. Same methodId/payload/delivery as the broadcast — wire-compatible; filtering is server-side only (client calls stay no-ops). `To` with an unknown connId is a silent no-op; `ToOwner` with owner==0 logs one warning and skips. Requires generator 0.2.14.

- **Destroy clears the client owner cache (0.12.0, OWN-003)** — when a networked object is destroyed (`NetworkDestroy` / `DestroyObjectsOwnedBy`), the receiving clients' `Unregister` clears both the object registration and the cached owner: `GetOwner(netId)` returns `0` (unassigned) afterwards and `IsOwner` cannot stay stale-true. `OwnershipChanged` does **not** fire for destroys — treat it as a live-reassignment signal only.

- **Movement objects survive ownership transfers (0.5.0)** — a `NetworkTransform` with an injected simulation bumps a server-authoritative movement epoch on every tenure→tenure owner change (direct transfer, or release) and resets the input stream (sequence guards included, **authoritative state preserved** — the new owner's stream starts at seq 1 immediately; a stale in-flight packet from the previous owner is dropped at the epoch gate, observable via `NetworkTransform.MoveEpochMismatches` on the server). Adoption from unowned (0 → conn — initial spawn, post-release reassignment) is a baseline: no bump, no reset. Nothing to opt in; `SetOwner`/reassignment/resume all benefit.
- Transform is propagated **once at spawn**. Ongoing movement is your job: `[Replicated]` fields or the `NetworkTransform` component (see Advanced).

### Connection lifecycle & shutdown

```csharp
// Server (authority):
server.ClientConnected += connId =>
{
    // Fires AFTER welcome, ownership assignment, and catch-up — safe to spawn an avatar here.
};
server.ClientDisconnected += connId =>
{
    // Fires BEFORE ownership reassignment — identify and destroy the leaver's objects here:
    // server.GetEntry(netId).OwnerConnId tells you who owns what.
};
server.DisconnectClient(connId, UniNetDisconnectReason.Kicked);    // force-disconnect (cheat/moderation/auth reject) — notice flushes, then the transport close; the client receives the Kicked reason
server.SetOwner(item.NetId, pickerConnId);                        // explicit ownership transfer (ADR-0030) — pickups/vehicles; 0 releases (reassignment adopts)
server.SetPlayerObject(connId, avatar.GetComponent<NetworkBehaviour>().NetId);                    // declare the connection's avatar (ADR-0031) — auto-cleared on detach (readable inside the disconnect handler)
UniNetManager.DestroyObjectsOwnedBy(connId);                    // departure cleanup — network destroy + local GO destroy of the leaver's dynamic objects (Core server.DestroyObjectsOwnedBy is network-only)
server.ServerRpcRateLimitPerSecond = 120;                          // per-connection flood guard (ADR-0032) — default 256, 0 = unlimited; drops counted in RateLimitedServerRpcDrops
// Oversized/malformed ServerRpc payloads never reach the handler: the generated dispatch checks
// MaxServerRpcPayloadBytes BEFORE parsing and drops the frame quietly (OversizedServerRpcDrops /
// GetOversizedServerRpcDrops(connId)); a payload that fails to parse counts in MalformedServerRpcDrops and
// logs at most once per (sender, cause) plus once per 5 s globally — never a per-packet stack trace.
server.SystemWireRateLimitPerSecond = 32;                          // handshake-wire guard (default 32/s, 0 = unlimited) — wires 7/8/10/12/15 bypass the approval gate, so they carry their own per-connection cap; drops counted in SystemWireDrops
server.SessionGraceSeconds = 10;  // reconnect grace (ADR-0034) — preserve ownership for 10 s; 0 = off
// The session token behind it (ADR-0041) is a 256-bit random opaque string issued in the Welcome and carried by
// ReconnectAsync/ClientAsync — treat it as a secret: never log or persist it; it is never printed by UniNet.
server.LoadScene("BattleScene");                               // scene transition (ADR-0035) — clients auto-load + report; gate event:
server.LoadSceneAdditive("ForestStage");                      // additive (ADR-0057) — active set = base + additive; one transition at a time
server.UnloadScene("ForestStage");                            // unload — destroys that scene's registered objects FIRST (wire order), then the unload command; clients report via the sceneUnloaded hook
// Editor debugging: Window → UniNet → Network Debugger — live connections, traffic, objects, ownership (ADR-0036)
server.AllClientsSceneLoaded += scene => { /* all clients ready — start gameplay */ };
// Scene-ready guard (ADR-0045): the generated wire-12 handler captures each connection's scene generation at dispatch
// receipt and calls OnClientSceneLoaded(connId, scene, generation) — reports predating that connection's wire 11 send
// are rejected. Manual scene reports must capture the generation first (thread-safe, call on the receive thread):
//   long gen = server.CaptureSceneLoadGeneration(connId);
//   server.OnClientSceneLoaded(connId, sceneName, gen);   // then queue on the main thread with that generation
// On disconnect: UniNetManager.ReconnectAsync(address, port) — auto-sends resume, ownership restored

// Protocol version handshake (ADR-0028) — declare your GAME build version on both ends:
var options = new UniNetEndpointOptions { ProtocolVersion = "mygame-1.4.2" };
options.DisconnectTimeoutMs = 10000;                             // keep-alive tuning (ADR-0033) — 0 = transport default 5000 ms; raise for lossy/mobile links (the 1 Hz RTT probe keeps traffic flowing)
await UniNetManager.ServerAsync(port, options);              // server enforces (ExpectedProtocolVersion)
await UniNetManager.ClientAsync(host, port, options);        // client declares on connect — mismatch rejects with the VersionMismatch reason
// Constraint: with the DEFAULT ProtocolVersion the handshake compares UniNetInfo.Version — the WIRE FORMAT version (ADR-0028),
// not the package version. It is bumped only on a wire-format change, so a wire-invariant release (package 0.25.0 stays at
// 0.24.0) keeps older clients connectable. A CUSTOM ProtocolVersion compares YOUR identifier only — you must bump it on BOTH
// ends yourself on an SDK/wire-changing release, or old clients keep passing the handshake with an incompatible wire.

// Network statistics (ADR-0029) — application-bandwidth view (UniNet payload bytes; wire framing excluded):
var st = server.TrafficStats;                                 // BytesSent/BytesReceived/PacketsSent/PacketsReceived (Interlocked)
double rtt = UniNetEnvironment.Client.RoundTripTimeMs;        // client-measured EMA (built-in 1 Hz ping probe, -1 until the first round trip)
int deferred = server.DeferredSendCount;                      // budget-deferred deltas this tick
long coalesced = server.DeferredCoalescedCount;              // FR-06 — deferrals merged into a retained latest-full-state entry (queue bounded per (NetId,SubId))
long forced = server.DeferredForcedSendCount;                // FR-06/F11 — entries force-sent past the budget: deferred-queue cap overflow AND merge-fallback evictions (older same-key entry drained reliably when a serializer fault voids the merge) — explicit overflow, never a silent drop
long baselineSkipped = server.BaselineSkippedCount;           // SEC-005 — objects skipped during catch-up because their spawn transform or relevancy hook faulted (LogFault once per object; the rest of that recipient's catch-up still runs)
long visibilitySkipped = server.VisibilitySkippedCount;       // PERF-011/013 — objects skipped for one replication tick because a user hook threw on the object pass or in the pre-tick grid refresh (throttled LogFault per object; the rest of the tick still sends)
long deliverySkipped = server.DeliverySkippedCount;          // PERF-012/013 — delta candidates skipped on the delivery pass because a user hook (dormancy / delivery mode / IsRelevant) threw (throttled LogFault per sub-object; the rest of the tick still sends and flushes, and an undelivered candidate's delta is retried next tick). Channel send faults are NOT counted — they still abort the tick
server.SnapshotObjects(reusableList);                        // PERF-008 — allocation-free object snapshot: clears and fills your List<(ulong NetId, ServerObjectEntry Entry)>; the IReadOnlyList overload still allocates a new array
long mqDropped = UniNetEnvironment.DroppedMainActions;       // FR-06/F12 — rejected ordinary work or connection admissions; capacity overflow raises LogFault, reserved-backlog admission returns 0
bool scheduled = UniNetEnvironment.TryQueueOnMain(work);    // F12 — explicit accept/reject: false means the saturated main queue REFUSED the work (do not assume queued work ran)
long reserved = UniNetEnvironment.ReservedCleanupCount
             - UniNetEnvironment.ReservedCleanupDrainedCount; // F12 — approximate queued (not in-flight) cleanup depth; new connections are refused until this FIFO empties
long rxEntries = UniNetEnvironment.DroppedReplicateEntries;  // FR-06 — receive-side entries skipped at apply time (no live object / unregistered methodId)
foreach (var conn in server.SnapshotConnections())
    /* conn.RttMs */;                                         // client-reported per-connection RTT (observational — do not use for authoritative decisions)

// Client:
UniNetManager.ClientDisconnected += reason => ShowReconnectPrompt(reason);   // Kicked / ServerShutdown / ConnectionLost / VersionMismatch (ADR-0027·0028)
bool alive = UniNetManager.IsClientConnected;                       // session state query
UniNetEnvironment.ServerChanged += runtime => { /* runtime is the new server (null when cleared) */ };
```

- All events fire on the **main thread**. Subscriber exceptions are isolated — one broken handler never kills the others or the pump. Disconnect-event subscribers cannot prevent ownership reassignment (guaranteed by the framework).
- **Main-queue saturation contract (F12)** — `UniNetEnvironment.TryQueueOnMain` returns whether the work was actually accepted (the legacy void `QueueOnMain` drops past `MainQueueCapacity` with `LogFault` + `DroppedMainActions`). A rejected one-shot disconnect cleanup is retained in a reserved FIFO, processed after normal work. `NetworkServer.AttachConnection` returns 0, rolls back, and disconnects the hub at normal capacity OR while reserved cleanup remains — even when normal work has made room. This prevents throwing normal actions plus connection churn from accumulating an unbounded history of cleanup delegates: normal capacity plus one cleanup per already-admitted connection bounds the backlog. Admission reopens once the reserve drains; `PendingMainActions` includes both queues. A throwing action still aborts the current pump call, leaving remaining work queued. **Per-call drain is finite (2026-11-10)**: `UniNetEnvironment.MainPumpActionBudget` (default 2048, `0` = unlimited) caps how many normal-queue actions one `PumpMain` runs, and the remainder carries to the next frame in FIFO order — a callback that re-queues work can no longer stretch one frame without bound. Calling `PumpMain` from inside a pumped action returns immediately (no nested drain); actions queued by that nested attempt are processed within the current call's budget. The reserved cleanup FIFO is never budgeted: it always drains fully, so mandatory lifecycle cleanup cannot be deferred or lost. The budget is a per-frame ceiling, not a throughput guarantee — when sustained inflow exceeds it the carry-over grows until `MainQueueCapacity` (65536), where work is refused and counted in `DroppedMainActions`. Engine-less hosts must set `UniNetEnvironment.LogFault` to see isolated faults (the Core default is a no-op) and `UniNetEnvironment.LogWarning` for warnings — the plaintext-credential startup warning is emitted by the Unity layer, so a Core-only host gets no such notice and must check `UniNetEndpointOptions.HasUnencryptedCredentialPath` itself. There is no inline user callback on network threads and no retry loop.
- **Faulting custom serializers stay bounded and convergent (F11)** — a custom replication handler whose `WriteFull` throws every tick (legitimate extension contract) no longer grows the deferred queue past its cap: the merge-impossible fallback force-sends the OLDER same-key entry on the reliable batch and keeps the newer one queued on that same reliable lane, and a fault on either view (owner or others) voids the merge atomically — a partial success never discards the fresh candidate's delta. After serializer recovery, eligible receive groups converge without another mutation when sends succeed. A channel exception is not an automatic retransmission guarantee; evicted overflow bits are still returned while retained entries keep their own bits. A queued predecessor and its fresh successor share the group's highest effective priority and are ordered by Seq, so runtime priority changes cannot replay an older value after a newer one (F15).
- A voluntary `ClientStop` does **not** fire the client disconnect event; it only flips `IsClientConnected`.
- **Catch-up is recipient-atomic (SEC-005, 0.31.1)** — a fault in the middle of catch-up (destroyed dynamic object's transform provider, `SendOwnerUpdate`/`SendSpawn`, a relevancy hook) discards that recipient's draft batch instead of leaking its remaining baselines into the next recipient's flush, and visibility is committed only for objects whose baseline actually queued (a failed re-entry baseline un-marks `Seen` so the next visibility update retries). Dynamic transform resolution happens before the owner notice, and a faulting object alone is skipped — the rest of the catch-up still completes. Skipped objects are counted in `BaselineSkippedCount` (one `LogFault` per object); wire format and `ClientConnected` timing (after catch-up) are unchanged.
- **Visibility hooks are fault-isolated (UNI-PERF-011, 0.31.2)** — a user relevancy/dormancy hook that throws skips only that object for that tick (`VisibilitySkippedCount`, one throttled `LogFault` per object); the rest of the tick still replicates and the object is retried next tick. Ownership and visibility baselines are per-call buffers (UNI-SEC-006), so a nested `SetOwner` from a custom serializer or a send fault cannot mix one recipient's draft into another's flush.
- **Delivery-pass hooks are fault-isolated too (UNI-PERF-012, 0.31.4)** — `IsNetworkDormant`, `NetworkReplicationDelivery`, and `IsRelevant` (`IsNetworkRelevant` / `NetworkCullDistance` / spawn pose) run per delta candidate on the delivery pass; a throw there skips only that candidate for that tick (`DeliverySkippedCount`, one throttled `LogFault` per sub-object) while the remaining candidates and the tail flush complete. This matters because a budget-deferred candidate returns on the following tick: before the fix one throwing hook aborted the tick every tick and the object pass's deltas were never flushed. Channel send faults still abort the tick.
- **The isolation covers the whole hook class, and a skipped candidate retries (UNI-PERF-013, 0.31.5)** — all six user hooks the tick reads (`NetworkUpdateFrequencyHz`, `NetworkReplicationDelivery`, `NetworkPriority`, `IsNetworkDormant`, `IsNetworkRelevant`, `GetSpawnTransform`) are reached through one guarded access path, so a throw in the object pass, the delivery pass, `ForceSendHeld`'s recipient loop, or the pre-tick grid refresh (which fails open to "always relevant" for that object) costs only its own object/candidate and the tick still completes and flushes. A candidate that faulted before reaching any recipient also hands its pre-compare snapshot back, so the next tick re-produces the same delta without the field changing again — a throwing policy hook no longer silently strands a value until the next change. Prefer fixing the hook: skips are counted and throttled, not silent, and a hook that throws every tick now skips that object every tick.
- **Connection approval (CON-002/ADR-0047)** — set `options.ConnectionApprover` on the server (async `Task<bool>` callback receiving `UniNetApprovalRequest{ConnId, ProtocolVersion, Credential}`; runs on the main thread, DB/HTTP validation allowed — the connection is held with zero game data until the verdict) and `options.ConnectionCredential` on the client (rides the wire-7 version declaration). `false`/throw closes the connection and the client observes `ClientDisconnected(UniNetDisconnectReason.ApprovalRejected)`. `VersionDeclareTimeoutMs` budgets declaration + callback completion (the timeout sweep kicks a hung validator). Callback unset = legacy behavior. Reconnect (ResumeSession) re-declares and passes through the callback once — re-validate or admit there. The approval callback's returned Task must complete independently of the Unity main thread pump (use `ConfigureAwait(false)` inside async validation code).
- **Ownership transfer baselines (OWN-002/ADR-0048)** — `SetOwner`/`ResumeSession`/orphan adoption re-deliver the condition-field baselines (`[Replicated(OwnerOnly)]`, `SkipOwner`, `InitialOnly`) to the new owner (owner view) and the previous owner (others view) with RepNotify — the new owner immediately observes current values (prev = its prior view) instead of defaults. Budget-deferred deltas for the same object are superseded (no stale override). Relevancy gates apply; relevancy re-entry still restores values via full baselines.
- **Voluntary leave (REC-002)** — `ClientStop` also announces wire 15: the server skips the grace save for this session, tombstones the burned token (`UnknownToken`), and reassigns orphaned ownership immediately — a fresh client joining within the grace window adopts right away instead of being blocked by a never-resumable session.
- **Stop explicitly** — `await UniNetManager.ServerStopAsync()` (also `ServerStop`, `ClientStop`, `HostStopAsync`, `HostStop`). Stop is idempotent, sweeps dynamically spawned objects, and releases the listener so the same port re-listens cleanly. Call the sync versions from `OnApplicationQuit`. Skipping stop leaves the socket bound — the next start fails with an RUDP binding error.

## Wrong Usage, Exceptions & Errors

### Compile-time diagnostics (UNINET0xx)

The source generator rejects broken declarations before you can ship them. Fix as directed:

| ID | Severity | Trigger | Fix |
| --- | --- | --- | --- |
| UNINET001 | Error | `NetworkBehaviour` subtype is not `partial` | Declare the type `partial`. |
| UNINET002 | Error | RPC parameter / replicated field type unsupported | Use a primitive, `string`, or a `[Message]`-marked type (non-ID kinds excluded). For other types use a custom serializer on fields. |
| UNINET003 | Error | RPC method has a body or is not `partial` | Declare `partial` without a body; write the body in `{Name}_Implementation`. |
| UNINET004 | Error | `{Name}_Implementation` missing or signature mismatch | Add the implementation with exactly the declaration's parameters. |
| UNINET005 | Error | `{Name}_Validate` signature mismatch | Same parameters as the RPC, returns `Task<bool>`. |
| UNINET006 | Error | RepNotify callback signature mismatch | The `Notify` method takes exactly one argument of the field's type, returns `void`. |
| UNINET007 | Error | Generated method ID collision | Rename one of the colliding RPC methods. |
| UNINET008 | Error | More than 32 `[Replicated]` fields in one type | The delta mask is a 32-bit uint — split the type across multiple `NetworkBehaviour`s. |
| UNINET009 | Error | Generated symbol name collision between two types | Rename one of the types. |
| UNINET010 | Error | `ReplicateCondition` with `OwnerOnly` + `SkipOwner` combined | Contradiction (nobody would receive it) — pick one. |
| UNINET011 | Error | `Validate = true` but `{Name}_Validate` missing | Add the hook: same parameters, `Task<bool>` return. |
| UNINET012 | Warning | `_Validate` method exists but no `Validate = true` flag | Opt in with `[ServerRpc(Validate = true)]` — there is no auto-detection. |
| UNINET013 | Error | Custom serializer contract violation | Provide `static void Write(ref MessageBufferWriter, in T)` + `static T Read(ref MessageBufferReader)` (optional `static bool Equals(in T, in T)`). |
| UNINET014 | Error | Replicated field collection element type unsupported | Elements must be primitives, `string`, `[Message]` types, or field-serializer-designated types. Custom field serializers do not extend RPC parameter types (UNINET002). |
| UNINET015 | Error | Nested collection (`T[][]`, `List<List<T>>`) | Wrap inner collections in a `[Message]` type or flatten. (The 65,535 element cap is a runtime check — see the runtime table.) |
| UNINET016 | Error | Generic `NetworkBehaviour` definition (`class Foo<T> : NetworkBehaviour`) | A generic type can never be attached as a Unity component. Declare a closed non-generic derived type (e.g. `class Player : Foo<int>`) — it flows the normal generation path. |
| UNINET017 | Error | `RpcSender` declared as an RPC parameter | The RPC declaration keeps the caller-facing signature — declare the trailing `RpcSender` on `{Name}_Implementation`/`{Name}_Validate` instead (ADR-0056). |
| UNINET018 | Error | Trailing `RpcSender` on a Client/Multicast `_Implementation` | Client-side implementations have no sender concept — ServerRpc only (ADR-0056). |

### Runtime errors & warnings

All runtime log messages are emitted **in Korean with a `[UniNet]` prefix** — these are stable strings you can grep for:

| Symptom (actual log) | Cause | Fix |
| --- | --- | --- |
| `[UniNet] 서버가 자격증명 승인 경로(ConnectionApprover)를 평문으로 시작합니다 — ServerCertificate(DTLS)를 설정하지 않으면 클라이언트 자격증명이 암호화되지 않습니다 (ADR-0047).` on server start | `ConnectionApprover` is set but `ServerCertificate` is not — the approval credentials cross the wire unencrypted (ADR-0047) | Set `ServerCertificate` (DTLS) for production; the qualification itself is public as `UniNetEndpointOptions.HasUnencryptedCredentialPath` (Core), so engine-less hosts can check it without the Unity layer |
| `[UniNet] 씬 저장 전 오브젝트의 GlobalObjectId를 만들 수 없다 — 경로 해시 폴백 유지 (0)` (editor, on scene save) | The scene was never saved before (no scene GUID yet), so the stable scene id could not be stamped. | Save the scene once — the next save stamps it. Unstamped objects fall back to the path hash (legacy behavior). |
| `[UniNet] 씬 안에서 안정 netId 중복 — 등록 시 조용히 덮어써진다…` (editor, on scene save) | Two objects in one scene resolved to the same stable id — impossible under Unity's GlobalObjectId guarantees; indicates a Unity-level anomaly. | Report it with the scene; the duplicate is logged instead of silently overwritten at registration. |
| `[UniNet] ServerRpc 거부 — 비소유 발신: <Type>.<Method> netId=… sender=… owner=…` (rate-limited: first per sender + max 1 per 5 s globally) | A `ServerRpc` arrived from a connection that does not own the object. Security default, not a bug. | If the call is legitimately cross-client, declare it `[ServerRpc(RequireOwnership = false)]` and validate input server-side. If not, investigate the spoofing/misrouting client. |
| `[UniNet] NetworkInstantiate 는 NetworkSpawnable 이 각인된 프리팹만 스폰할 수 있다 (ADR-0024) — …` | The original is not a spawnable-marked prefab: a runtime-created template, an unmarked prefab, or a marker added at runtime (unstamped, id 0). | Mark the prefab at edit time (add `NetworkSpawnable` to the prefab root, save once) and spawn the prefab. |
| `[UniNet] 스폰 실패 — 알 수 없는 프리팹 아이디 … (netId=…)` on the client | This build lacks the prefab the server spawned — not marked on this end or version skew. | Ship the same prefab assets on both ends; the baked table resolves ids at runtime. |
| `[UniNet] 스폰 슬롯 불일치 (netId=…, prefab=…) — …` | The client's prefab has a different NetworkBehaviour composition (extra/missing/out-of-order) than the server's. | Make the prefab identical on both ends — mismatches are rejected, not auto-restored. |
| `[UniNet] NetworkDestroy 는 서버에서 NetworkBehaviour 컴포넌트가 있는 오브젝트에만 유효하다` | Same misuse for destroy. | Destroy from the server; clients receive the despawn. |
| `[UniNet] 씬 로드 네트 등록 — {scene}: 서버 +N, 클라 +M` (on scene load) | A scene loaded while connected registered its `NetworkBehaviour`s on both ends (v0.2.1; registration runs on the next pump drain after the load — v0.2.2). Fires only when the load registered at least one object. | Informational — the lobby → gameplay flow working as intended. |
| `[UniNet] 오브젝트당 NetworkBehaviour는 최대 255개다 (SubId byte 상한) — 스폰 거부/등록 건너뜀` | More than 255 networked components on one object. | Split the object. |
| `RUDP 리스너 바인딩 실패` (binding failure on the next start) | Previous session was not stopped — the port is still bound. | Always `ServerStopAsync`/`HostStopAsync` (or sync variants in `OnApplicationQuit`) before starting again. Stop is idempotent. |
| `[UniNet] 송신 실패(정지·재접속 경로의 정상 종료 노이즈): <message>` | Sends racing the stop path (`InvalidOperationException`). Already handled inside generated code as a warning, not a throw. | Benign during shutdown; if you see it outside shutdown, check for manual sends on a closed session. |
| Server-tick exception on a collection field (that object's replication skips the tick) | A `T[]`/`List<T>` field exceeded the 65,535 element cap — a **runtime** check (UNINET015 only catches nesting at compile time). | Keep collections under 65,535 elements; split across fields or wrap in a `[Message]` type. |
| One handler's exception appears in the log, other subscribers still ran | Lifecycle-event subscriber isolation working as designed. | Fix the throwing handler; the framework only quarantines it. |
| Server-tick log of a serializer fault | A custom serializer's `Write`/`Read` threw during payload generation. The tick skipped that payload (fault isolation via `LogFault`). | Fix the serializer; it runs on the server payload path, not inside the dispatch isolation. |

### Wrong-usage patterns that misbehave quietly

- **Adding/removing `NetworkBehaviour`s at runtime** breaks the SubId slot contract. Scene objects have no detection window (contract-only); dynamic spawns are rejected at spawn. Keep composition fixed.
- **Mutating a `[Message]`-typed replicated field or collection element in place** does not sync — dirty checks use reference equality. Replace the instance (allocate a new message) instead.
- **Changing an `OwnerOnly` field while the object has no owner** can lose intermediate values to the next owner (the server snapshot is not split per receiver group). Re-seed state on ownership change if it matters.
- **Firing a one-way RPC immediately after connecting** can be lost (race before welcome/ownership). Send after `ClientConnected` (server) or after the connection is confirmed (client).
- **Moving the transform of a networked object on a client** does nothing authoritative — the server owns positions. Use `[Replicated]` fields or `NetworkTransform`.
- **Expecting transform sync after spawn** — spawn propagates position/rotation once; ongoing movement needs `[Replicated]` fields or `NetworkTransform`.
- **Reliance on plain `Destroy` for networked objects** works only because ghost detection propagates the destroy after the fact. Use `NetworkDestroy` for deterministic despawn.
- **Nested collection RPC parameters** — one-dimensional `T[]`/`List<T>` of a supported element type ARE valid RPC parameters (null flag + `UInt16` count + elements, at most 65,535). Only nesting (`T[][]`, `List<List<T>>`) and unsupported element types are rejected (UNINET002/UNINET014/UNINET015) — wrap the inner collection in a `[Message]` type.
- **Forgetting `SetViewerPosition` per connection** silently disables distance culling (relevancy hook AND distance; no viewer position ⇒ no cull).

## Advanced — Tuning & Deep Usage

### Bandwidth control (UE NetDriver parity)

Per-object policy members on `NetworkBehaviour` + server-side globals. Policy-free objects behave exactly like the basic (immediate) mode.

```csharp
public sealed partial class Bullet : NetworkBehaviour
{
    public void Init()
    {
        NetworkUpdateFrequencyHz = 30f;   // default is already 30 Hz (ADR-0040) — set lower to save bandwidth or 0 for every-tick sends
        NetworkCullDistance = 24f;        // no sends beyond this radius from the viewer
        NetworkReplicationDelivery = Delivery.Unreliable;   // loss-tolerant ordered stream — no per-packet ACKs (v0.3.0)
    }

    public override bool IsNetworkRelevant(long viewerConnId)   // optional per-viewer relevancy override
        => viewerConnId == _allowedConnId;
}

public sealed partial class Player : NetworkBehaviour
{
    private void Die()
    {
        NetworkDormant = true;             // freeze: skip delta comparison entirely while idle/dead
    }
    private void Respawn()
    {
        _hp = MaxHp;
        FlushNetworkDormancy();            // release dormancy; accumulated changes flush at once
        NetworkPriority = 2f;              // higher priority wins under bandwidth pressure
    }
}

// Server bootstrap:
server.SetViewerPosition(connId, x, y, z);                 // cull origin per connection (required for culling)
server.SetReplicationChannelBudget(typeof(Bullet), 512);   // per-type per-tick byte budget
server.ReplicationBudgetPerTickBytes = 8192;               // global per-tick budget (0 = unlimited)
server.SetVisibilityGrid(10f, 30f);                        // optional: spatial grid pre-filter (gates objects with a cull distance set; cull=0 objects stay always relevant)
server.ClearVisibilityGrid();                              // back to distance-based relevancy
```

Tuning notes:

- **Scheduling order** — candidates and deferred sends are merged, then sent in `priority × (1 + waitSeconds / 0.1)` order (UE `GetNetPriority` formula). Starved objects eventually go through — you do not need custom fairness logic.
- **Update frequency default** — objects replicate at 30 Hz out of the box (misses coalesce to the latest value); `NetworkUpdateFrequencyHz = 0` opts back in to every-tick sends. Immediate mode (`TickReplication(objects)` without a clock) ignores the rate, preserving the P2-compatible contract.
- **Budgets** — a type over its channel budget is deferred, not dropped; a single delta larger than the whole budget forces through so one huge object cannot stall.
- **Batching & delivery (v0.3.0)** — a tick sends at most two replication messages per connection (one reliable + one unreliable batch, wire 13), regardless of how many objects changed. `NetworkReplicationDelivery = Delivery.Unreliable` rides the lossy-but-ordered stream (no ACKs); if the final delta of a quiet stretch is lost, the server re-sends the object's full state once on the reliable batch ~0.25 s later, so a stopped object never strands. While an Unreliable sub keeps producing deltas, the server also re-sends its full state on the reliable batch every ~1 s (periodic baseline, v0.23.0) - any dropped delta converges to the latest authoritative state within one interval, and collections recover by wholesale full replacement (never partial op replay). A tick that sends that baseline sends it **alone** — the same tick's delta for that sub-object is suppressed (v0.31.6, UNI-PERF-014), because the reliable baseline flushes before the sequenced batch and a tag-0 op sequence replayed on top of a tag-1 full would duplicate or wrongly remove collection elements. `NetworkTransform` defaults to Unreliable; dormancy flushes are always forced reliable.
- **Dormancy** skips comparison (cheapest idle state); flush is a single batched send. Use it for dead/idle objects, not for pausing gameplay state you expect to change soon.
- **Relevancy transitions** — leaving relevancy stops deltas but does **not** despawn on the client (it keeps the last state); re-entering restores a baseline via full state - for dynamic objects this re-sends the spawn-form baseline and the client **updates the existing instance in place** (transform + full state, no re-instantiation, v0.23.0), so values changed server-side while off-screen are refreshed on re-entry. Design your game around frozen-at-last-state off-screen objects.
- **Grid visibility** spatially pre-filters objects with a cull distance set (quantization error ≤ `cellSize`), ANDed with their own `NetworkCullDistance`. Objects with **no cull distance stay always relevant in every mode** — the grid never culls them. For large worlds with many distance-culled objects, this is the scalable path (RepGraph-style).

### RPC interest filter & network profiler (v0.27 round 2 — both default OFF)

Two independent opt-in switches. Both leave the wire format unchanged and cost nothing while off, and neither needs a code-generator change.

```csharp
// F01 — cut RPC broadcasts down to the connections that actually observe the object.
UniNetManager.InterestFilter.Enabled = true;      // default false
UniNetManager.InterestFilter.CellSize = 64f;      // XZ grid cell used for "interest"
UniNetManager.InterestFilter.MaxCellsPerObject = 9;   // 9 => 3x3 cells => radius 1 (1 => own cell, 25 => 5x5)
UniNetManager.InterestFilter.IncludeUnspawnedObservers = false;
UniNetManager.InterestFilter.ExitPolicy = InterestExitPolicy.Keep;   // F02b: Hide = hide the frozen instance on exit (default Keep sends nothing)
await UniNetManager.ServerAsync(7777);
Debug.Log(UniNetEnvironment.Server.BroadcastSkippedCount);   // diagnostic counter

// F09 — per-frame/channel/object/RPC/connection send breakdown + overlay + CSV.
UniNetManager.NetworkProfiler.Enabled = true;     // default false — nothing is collected while off
UniNetManager.NetworkProfiler.ShowOverlay = true;  // on-screen summary (needs Enabled)
UniNetManager.NetworkProfiler.SampleWindowFrames = 120;
UniNetManager.NetworkProfiler.CsvOutputPath = "uninet-profiler.csv";   // relative => Application.persistentDataPath
var snapshot = UniNet.Core.Hosting.NetworkProfiling.GetSnapshot();     // allocates per call — poll a few times/sec
```

What to know before you turn them on:

- **The interest filter also gates targeted sends.** `ClientRpc`/`Multicast` and `To(connId)`/`ToOwner()` reach the transport through the same `conn.Channel.UniNetSend` call, and the runtime cannot tell them apart. Enable the filter **together with** server-side interest culling (`SetVisibilityGrid`/`NetworkCullDistance`); enabling it alone can drop targeted RPCs to objects a client still has spawned. A DRPC receiver-filter API will lift this limit later (the seam is `NetworkServer.ReceiverFilter` — implement `IReceiverFilterAdapter` to replace the built-in verdict, `null` restores it).
- **Exit policy (v0.31.0)** — when an object leaves a connection's interest, the client keeps a frozen instance by default (`Keep`). Setting `ExitPolicy = InterestExitPolicy.Hide` sends a per-connection hide (wire 16, reliable-ordered, once) so renderers turn off instead of freezing visibly on screen, and shows it again right before the re-entry baseline; the owner's own objects are never hidden. Hiding affects rendering only — targeted RPCs still reach the instance.
- **Filter verdict is fail-open.** Missing observation point, object without a spawn transform, or a non-positive `CellSize` all mean *send*. It only culls when it can prove the connection has no interest. A throwing adapter drops that one send, increments `BroadcastSkippedCount`, and logs throttled — the frame keeps running.
- **Profiler bytes are UniNet payload bytes**, the same contract as `UniNetTrafficCounters` (ADR-0029): no UDP/RUDP framing, no ACKs, no DTLS. Received traffic is the existing counter delta (never double-counted); control messages (welcome, scene load, resume result, disconnect notice) are not measured.
- **Skipped sends are not counted as sent.** The profiler wraps the channel *inside* the filter, so with both on the numbers describe traffic that actually left.
- Set the profiler on the side you want to observe — server-side gives the per-connection/object/RPC breakdown, a client-side profiler reports what the client sent/received.
- CSV output is appended one frame per row and flushes each time the `SampleWindowFrames` ring buffer fills; call `NetworkProfiling.WriteCsv()` to flush on demand.

Docs: `Document/features/rpc-interest-filter.md`, `Document/features/network-profiler.md`.

### Custom field serializers

Delegate a `[Replicated]` field's wire format to your own static pair (`MessageBufferWriter`/`MessageBufferReader` come from `MessageProtocol.Serialize`) — this is how you get quantized positions (6 bytes instead of 12) and how **non-primitive types** (e.g. `Vector3`) become replicable at all.

```csharp
using MessageProtocol.Serialize;   // MessageBufferWriter / MessageBufferReader live here — without it the pair does not compile

public static class PositionQuantized
{
    public static void Write(ref MessageBufferWriter w, in Vector3 value)
    {
        w.WriteInt16(Quantize(value.x));    // any MessageBufferWriter primitives, freely combined
        w.WriteInt16(Quantize(value.y));
        w.WriteInt16(Quantize(value.z));
    }
    public static Vector3 Read(ref MessageBufferReader r)
        => new(Dequantize(r.ReadInt16()), Dequantize(r.ReadInt16()), Dequantize(r.ReadInt16()));
}

[Replicated(Serializer = typeof(PositionQuantized), Notify = nameof(OnPosition))]
private Vector3 _position;
```

Contract details that matter:

- Exact signatures: `static void Write(ref MessageBufferWriter, in T)` + `static T Read(ref MessageBufferReader)`. The `in` modifier is optional (both `in T` and plain `T` accepted). No registration call — the attribute binds it.
- **Optional `static bool Equals(in T, in T)`** — when provided, it drives the dirty check. For quantized fields this suppresses resends when the quantized value did not change (the raw float may have moved; the wire value did not). Without it, `object.Equals` is used. `null` arguments never reach your `Equals` — the framework handles null↔null (skip) and null↔value (force send) itself.
- Serializer-designated fields bypass the primitive/`[Message]` type validation (that's the point) — but the contract itself is compile-checked (UNINET013).
- Spawn/catch-up full-state writes go through the same serializer, so initial state arrives quantized too.
- A serializer throwing during server payload generation is isolated per tick (fault log), not fatal to the process — but fix it; that field stops syncing.

### Collection element deltas (FastArray-style)

`T[]` and `List<T>` `[Replicated]` fields sync **per element**: only `Set(i)` / `Insert(i)` / `RemoveAt(i)` / `Clear` operations are sent, not the whole collection. Element cap is 65,535 (u16 op/index encoding) — exceeding it throws a runtime exception that is tick-isolated (only that object's replication skips). No extra attribute — the generator detects the field type.

```csharp
[Replicated(Notify = nameof(OnInventory))]                 // one RepNotify per applied delta batch (shallow-copied prev)
private List<int> _inventory;

[Replicated(Serializer = typeof(ItemQuantized))]           // per-element custom serialization composes fine
private Item[] _slots;
```

- Elements may be primitives, `string`, `[Message]` types, or serializer-designated types. Nested collections are rejected (UNINET015).
- Delivery rides the reliable-ordered replication channel, so the client simply replays ops in order — no sequence numbers or resync machinery.
- Dirty detection keeps a shadow copy per collection field. The diff is an O(n) heuristic optimized for append and end-region edits; heavy mid-collection insertion churn is the known weak spot (correct but possibly more ops than minimal).
- `[Message]` elements are compared by reference — mutate-and-hope does not sync; replace the element.
- The collection consumes one mask bit like any field (32-field limit unchanged), and `InitialOnly`/conditions/dormancy/frequency policies all apply to it unchanged.

### Prediction, timing & lag compensation

Primitives are provided by the library; the game assembles them.

**`UniNetTime`** — server-authoritative monotonic clock. The server's clock is the authority; clients sync every second (EMA offset, α = 0.25) with an anti-regression clamp. Query `UniNetTime.Now` anywhere — safe for gameplay math on both sides.

**`NetworkTransform`** — built-in component covering position replication, owner-side prediction, and remote interpolation. You inject a `MoveSimulation<TInput, TState>` with your own input/state structs and a pure step rule; server and prediction share the same function and the same fixed dt, so stateful movement (jump arcs, dash windows, cooldowns) reconciles exactly via rollback + re-simulation (ADR-0038).

```csharp
public struct MoveInput { public sbyte Dx, Dz; public bool Jump, Dash; }
public struct MoveState { public float Vy, DashTimer, DashCooldown; }

public static class CharacterMovement   // game-side static codecs + step rule (ADR-0020 serializer contract shape)
{
    public static void Step(ref MoveState st, ref float x, ref float y, ref float z, in MoveInput i, float dt) { /* pure: state+pos+input+dt only */ }
    public static void WriteInput(ref MessageProtocol.Serialize.MessageBufferWriter w, in MoveInput i) { /* ... */ }
    public static MoveInput ReadInput(ref MessageProtocol.Serialize.MessageBufferReader r) { /* ... */ }
    public static void WriteState(ref MessageProtocol.Serialize.MessageBufferWriter w, in MoveState s) { /* ... */ }
    public static MoveState ReadState(ref MessageProtocol.Serialize.MessageBufferReader r) { /* ... */ }
}

public sealed partial class Character : NetworkBehaviour
{
    private NetworkTransform _nt;
    private MoveSimulation<MoveInput, MoveState> _sim;

    private void Awake()
    {
        _nt = GetComponent<NetworkTransform>();
        _sim = new MoveSimulation<MoveInput, MoveState>(
            CharacterMovement.Step, CharacterMovement.WriteInput, CharacterMovement.ReadInput,
            CharacterMovement.WriteState, CharacterMovement.ReadState, stepsPerSecond: 60f);
        _nt.Simulation = _sim;    // null = position-replication-only
    }

    private void HandleInput()
    {
        _sim.SetInput(new MoveInput { Dx = dx, Dz = dz, Jump = jumpHeld, Dash = dashHeld });
        _nt.SimulationEnabled = IsAlive();   // gate: pauses/resumes server & prediction together
    }
}
```

The owner streams sequenced inputs every fixed step; the server echoes the acknowledged (position, state) pair; the client rolls back to it and re-simulates unacknowledged inputs when divergence exceeds `RollbackThresholdSq`. Teleport/respawn: server `SetNetworkPosition` (state reset + prediction re-anchor). Rolls are dashes with different state fields — same mechanism.

Knobs: `InterpolationDelay` (default 0.12 s — remote objects render at `Now − delay`, absorbing jitter), `RollbackThresholdSq` (0.01 — rollback trigger), `SnapThreshold` (0.5 — teleport re-anchor detection).

**`SnapshotBuffer<T>`** — the public client-side interpolation buffer (`Add(time, value)` + `TrySample(renderTime)`). `NetworkTransform`'s remote rendering runs on it; use it directly for your own replicated values that need jitter-free rendering — sample at `Now − InterpolationDelay` so network jitter never reaches the screen.

**Snapshot tick stamps (opt-in, v0.28.0)** — turn on `StampSnapshotTime` and remote interpolation runs on a **server-time axis** instead of arrival time. The server appends the send time (`UniNetTime.Now`, the same domain clients are synced to) as an 8-byte trailer to every replication batch; the generated receiver exposes it to user code through `UniNetSnapshotClock` for the duration of that batch's apply loop, and `NetworkTransform` records its samples at that stamp.

```csharp
UniNetEnvironment.Server.StampSnapshotTime = true;   // or server.StampSnapshotTime = true / UniNetEndpointOptions.StampSnapshotTime
// Clients need no code. Inside a [Replicated] Notify or a batch-applied handler you can read the stamp:
double? stamp = UniNetSnapshotClock.IsPresent ? UniNetSnapshotClock.Current : (double?)null;
```

Contracts: default **off** (wire byte-identical to 0.27.x); the trailer is append-only and every existing decoder stops after the entry count, so an updated server with old clients (and the reverse) works with no protocol bump; a late reliable baseline cannot rewind the axis (`SnapshotBuffer` drops time reversals); before time sync settles the stamp carries the same one-way-delay bias as `UniNetTime` itself (ADR-0060).

**Remote apply-time correction (opt-in, v0.29.0, F04)** — with no server stamps, a state that arrives now was produced one-way delay ago. Turn this on to buffer a **remote** sample at `Now − RTT/2` instead of `Now`, moving the render instant `RTT/2` closer to the production time:

```csharp
UniNetTime.CorrectRemoteApplyTime = true;                        // default false
UniNetTime.MaxRemoteApplyCorrectionSeconds = 0.25;              // default 0.25 s (= a 500 ms RTT) cap; 0 disables
// RTT source: UniNetTime.RoundTripMilliseconds, defaults to NetworkClient.RoundTripTimeMs (-1 until the first echo)
```

Contracts: clamped at **0** (never negative — `-1`/NaN/infinity/unknown RTT and a non-positive cap all yield no correction) and at `MaxRemoteApplyCorrectionSeconds` (one stale RTT sample can shift an apply time by the cap only). Correction applies to the **arrival axis only**: a server-stamped sample is never corrected (the stamp already is the production time — subtracting again would double-count), so the two options compose safely. Authority instances and the predicting owner are untouched structurally (their replication handlers return before the buffered path is reached), so enabling it cannot make a locally controlled object oscillate or self-drag. Off means bit-identical timing, bytes and public API; the half-RTT split assumes symmetric paths, and the correction is a constant shift, not jitter removal (that is what snapshot stamps are for). See `Document/features/remote-apply-time-correction.md`.

**Move input compression (opt-in, v0.30.0, F10)** — when the owner holds the same input, stop resending it every fixed step:

```csharp
UniNetManager.MoveInputCompression.Enabled = true;     // default false
UniNetManager.MoveInputCompression.MaxHoldTicks = 8;   // 1..8, clamped; 8 = server queue capacity
```

Contracts: the owner still **simulates every fixed step** — only the message is skipped, so prediction quality is unchanged. A changed input is sent immediately (`holdCount = 1`); identical input is sent as a heartbeat at the `MaxHoldTicks` boundary carrying a 1-byte `holdCount` (`8+L` → `9+L`, append-only — an uncompressed stream is byte-identical to 0.29.0). The server subtracts the steps it already simulated with hold-last and reconstructs the remaining sequence numbers, so acks advance in order; if the server is ahead, it adopts immediately and jumps the ack. Same input sequence ⇒ same state bytes and position with or without compression. Do **not** combine with `inputExpirySteps` (MOV-003): the server falls back to the legacy path because expiry can seal a held input to `default`, breaking the reconstruction premise. Custom `INetworkMoveSimulation` engines compile unchanged (the 3-argument `AdoptInput(seq, payload, holdCount)` is a default interface method that delegates to the 2-argument overload) but ignore `holdCount` unless they override it. `ResetOwnerStream` and pool reuse reset the send gate. Off: no gate call, no byte comparison, no extra byte. See `Document/features/move-input-compression.md`.

**`NetworkParent` (v0.28.0)** — opt-in hierarchy replication (mounting / carrying / attaching). Add the component and drive it from the server; clients need no code.

```csharp
public sealed partial class Carryable : NetworkBehaviour
{
    private NetworkParent _parent;
    private void Awake() => _parent = GetComponent<NetworkParent>();

    public bool Mount(NetworkBehaviour holder) => _parent.TrySetParent(holder);                       // keeps world pose
    public bool MountAt(NetworkBehaviour holder, Vector3 p, Quaternion r) => _parent.TrySetParent(holder, p, r);
    public void Drop() => _parent.ClearParent();
    // read: HasParent / ParentNetId / CurrentParent (resolved by netId — null while the parent is not registered)
}
```

Contracts: server-only mutation; `TrySetParent` returns `false` for `null`, self, or a **descendant** (so no cycle can enter the wire) and leaves state untouched; the link replicates as netId + slot plus the child's local pose as ordinary `[Replicated]` state (delta batching, baselines, catch-up and interest filtering all apply — no new wire message); a destroyed parent **component** detaches children with their world pose preserved, but Unity still destroys the GameObject hierarchy itself — call `ClearParent()` in your destroy path if children must survive (ADR-0061).

**Object references (v0.29.0, F06)** — `[Replicated]` fields and RPC parameters accept `NetworkBehaviour` (and any derived component) directly. The wire carries only the **identity** — `netId` (8 bytes) + `SubId` (1 byte) — and the receiver resolves it in its live object table, so you no longer carry netIds around by hand.

```csharp
public sealed partial class Turret : NetworkBehaviour
{
    [Replicated] public NetworkBehaviour Target;        // any component; nullptr = no target

    [ServerRpc] internal partial void RpcSetTarget(NetworkBehaviour target);
    private void RpcSetTarget_Implementation(NetworkBehaviour target)
    {
        if (target == null) return;                      // unresolved references arrive as null
        Target = target;
    }
}

NetworkBehaviour hit = UniNetReference.Resolve(netId, subId);           // manual lookup
if (!UniNetReference.TryGet<Health>(netId, subId, out var health)) { }   // typed lookup
long misses = UniNetReference.UnresolvedCount;                            // diagnostics (process-wide)
```

Contracts: 9 bytes per non-null reference (8-byte `netId 0` sentinel for `null`, which is not counted as a miss); no new wire frame and no protocol bump (the same identity encoding spawning and `NetworkParent` use). Resolution looks in the client table, then the server table, and uses Unity's null overload — a destroyed (despawned) instance resolves to `null` **and increments `UnresolvedCount`**, never to a zombie reference. The reference must be registered on that peer before the message arrives: an unknown id, a despawned id, or a registered instance of the wrong component type all yield `null` + a counted miss (no retry). Reference **fields** diff with `ReferenceEquals` (Unity's `Equals` treats a destroyed object as equal to `null`, which would swallow the "target despawned, clear the reference" delta). Collections of references (`List<NetworkBehaviour>`) are still rejected — wrap them in a `[Message]` type. Self and cyclic references are safe: the wire holds identities, not graphs. See `Document/features/object-reference-serialization.md`.

**Object pooling (v0.29.0, F07)** — opt-in reuse of prefab instances on the dynamic spawn/despawn path. Default **off**; while off the code path is the same `Instantiate`/`Destroy` as 0.28.0 and the spawn baseline bytes are identical.

```csharp
NetworkObjectPool.Enabled = true;            // default false
NetworkObjectPool.CapacityPerPrefab = 32;    // per prefab id; 0 or negative = never keep instances
int sleeping = NetworkObjectPool.Count(prefabId);
NetworkObjectPool.Clear();                   // library already clears on scene load / client+server stop / domain reload

public sealed partial class Projectile : NetworkBehaviour
{
    [Replicated] public int Damage;

    protected override void OnNetworkSpawn()   { /* fires for dynamic spawns only, pool or not */ }
    protected override void OnNetworkDespawn() { /* before deregistration — NetId/SubId/IsOwner still valid */ }
    protected override void OnNetworkPoolReset(){ /* pool reuse only: reset your own caches/seed values */ }
}
```

Contracts: the pool key is the prefab id, so unmarked prefabs (`NetworkSpawnable` missing / id 0) are never pooled; returns beyond `CapacityPerPrefab` are destroyed, the pool never grows. `OnNetworkSpawn`/`OnNetworkDespawn` fire for **dynamic spawns only** (scene-object registration stays callback-free) with the same count and ordering whether or not the pool is used — on reuse the instance additionally gets `OnNetworkPoolReset` first, then `OnNetworkSpawn`. Those three hook names are reserved: if a base type in your hierarchy already declares a same-name method, your `void OnNetworkSpawn()` **hides** it (the compiler warns and the library never calls yours — make it `override` or rename the base method). A server spawn fires `OnNetworkSpawn` after registration and **before the spawn baseline is encoded**, so fields it sets travel with the spawn; despawn fires before deregistration while identity and ownership are still readable. Reuse scrubs the instance: netId/slot/generation stamps and rewind history go to zero, the policy values (`NetworkPriority`, `NetworkUpdateFrequencyHz`, `NetworkReplicationDelivery`, `NetworkCullDistance`, `NetworkDormant`, `NetworkRewindHistory`) are restored to their **first-spawn** values, and every `[Replicated]` field is reset by generated code — not by the baseline, because `OwnerOnly` fields are never sent to non-owners and `SkipOwner` fields are never sent to owners. `[Message]` fields therefore become `null` (MessageProtocol rejects null), so re-seed them in `OnNetworkPoolReset`. Ownership and the interest-filter visibility set are cleaned by the destroy path, so the new life's spawn baseline and relevance decisions rebuild them. See `Document/features/object-pooling.md`.

**Lag compensation (rewind)** — opt in per behaviour; the server records a 128-sample position history ring buffer.

```csharp
private void Awake() => NetworkRewindHistory = true;   // on the target (server records its positions)

private partial void RpcFire(float dirX, float dirY, double hitTime);   // client attaches its aim time
private void RpcFire_Implementation(float dirX, float dirY, double hitTime)
{
    // Trust boundary: the client-supplied time is untrusted input — clamp before use.
    double t = Math.Clamp(hitTime, UniNetTime.Now - 1.0, UniNetTime.Now);
    foreach (var target in FindTargets())
    {
        target.GetHistoryPosition(t, out float hx, out _, out float hz);
        if (HitTest(dirX, dirY, hx, hz)) { target.ApplyDamage(); break; }
    }
}
```

**Pose rewind for hitboxes (opt-in, v0.30.0, F03)** — position-only rewind above is enough for XZ disc tests; for a hitbox that also depends on facing, record the full pose:

```csharp
UniNetManager.HitboxHistory.Enabled = true;              // default false
UniNetManager.HitboxHistory.Depth = 64;                  // samples per object (2..512 clamped)
UniNetManager.HitboxHistory.SampleIntervalSeconds = 1.0 / 60.0;
UniNetManager.HitboxHistory.MaxObjects = 64;             // allocation budget (0 or more; 0 stops new buffers only — objects that already have one keep recording)
UniNetManager.HitboxHistory.MaxRewindSeconds = 0.4;      // older requests fall back to the current pose

// On the target: NetworkRewindHistory = true;  (same opt-in flag as position rewind)
if (target.TryGetHistoricalPose(t, out Vector3 pos, out Quaternion rot))
    HitTest(dirX, dirY, pos, rot);
else
    HitTest(dirX, dirY, target.transform.position, target.transform.rotation);   // out of window / off
```

Contracts: **server-only**, server-local samples — the wire is unchanged. The game computes the request instant and clamps it at the trust boundary. With the documented instant — `client shot time (UniNetTime.Now) + RTT/2 − interpolation delay` — the server-side age is `RTT/2 + interpolation` (client `Now` already absorbs the s→c one-way delay; subtracting half-RTT again double-counts it); a game sending its raw local clock subtracts half-RTT instead. `MaxRewindSeconds` (default 0.4) must cover that age — at the 0.12 s default interpolation delay it covers ~200 ms RTT, while anything below `RTT/2 + interp` silently falls back from that RTT up. `TryGetHistoricalPose` returns `true` only when the server is running, the option is on, a pose buffer exists, and the time is inside both `MaxRewindSeconds` and the buffer window; otherwise it returns `false` and fills the **current** pose (approximate, not a rejected shot). Times newer than the newest sample hold that sample. Position is lerped, rotation is slerped (shortest arc). Recording is budgeted by `MaxObjects` per tick (the driver pre-counts already-tracked objects); when the option is off, no `PoseHistory` is allocated and spawn/tick cost is identical to 0.29.0. Memory: 36 B per sample (about 40 B with the ring slot) — depth 64 ≈ 2.5 KiB per object, 64 objects ≈ 160 KiB; CPU: one transform read + one ring write per tracked object per sample interval (64 objects at 60 Hz ≈ 3,840 records/s), zero when off. The history records the behaviour's own transform — a child hitbox with its own collider needs its own `NetworkBehaviour`, and collider shape/scale/child hierarchy are not captured. See `Document/features/hitbox-pose-rewind.md`.


### Security & transport tuning

All transport-level configuration lives in `UniNetEndpointOptions` — game code never touches the underlying stack types:

- `ConnectionKey` — shared secret for handshakes (reject foreign clients early).
- `ConnectTimeoutMs`, `MaxConnections` — handshake timeout and connection cap (**default 256**, `0` = unlimited, negative = reject all). Starting a server without options now applies the secure defaults (`MaxConnections` 256, `ServerRpcRateLimitPerSecond` 256, `MaxServerRpcPayloadBytes` 65536) instead of bypassing them.
- `EnableCrc32c` — optional packet integrity check.
- DTLS 1.2 — `ServerCertificate` (X509Certificate2), `TlsTargetHost`, `TlsAllowNameOnlyCertificateMatch`, or a custom `TlsCertificateValidation` callback (supports certificate pinning).

Checklist for a production dedicated server: set `ConnectionKey`, `MaxConnections`, enable DTLS with pinning, and keep `[ServerRpc]` ownership enforcement on (opt out only per-call, with server-side validation). Remember that client-supplied data (`hitTime`, RPC arguments, `_Validate` inputs) is untrusted — clamp and validate at the server boundary, as shown above.

### Threading & failure-isolation model (what you can rely on)

- Network receive happens on a network thread, but everything user-visible is queued to the main thread and drained in the driver update — never touch Unity APIs from your own threads.
- RPC dispatch, RepNotify callbacks, and lifecycle events are individually exception-isolated: one fault is logged, the pump survives, remaining work drains next frame.
- Server replication tick faults (custom serializer, field access) are isolated per tick via `LogFault`.
- Ownership reassignment on disconnect is guaranteed even if a disconnect subscriber throws (server invariant: no orphaned owners).

## Known Limitations

- **Move-input faults are counted, not logged per packet (2026-11-11)** — a move input whose envelope or payload fails to parse is dropped quietly and counted in `UniNetEnvironment.MalformedMoveEnvelopeDrops` / `MalformedMoveInputDrops`; a stack trace is written at most once per 5 s (the sequence guard does not stop a client that only advances `seq`, so a per-packet log would be a remote flooding lever).
- **Replication tick is not re-entrant (2026-11-11)** — `NetworkServer.TickReplication` owns per-frame scratch (visibility cells, relevance-overflow arena, candidate list); calling it again from an `IsNetworkRelevant` hook or an RPC handler throws `InvalidOperationException` instead of silently mixing recipient sets for that tick.
- **Options apply without the Unity layer (2026-11-11)** — `server.ApplyOptions(options)` is the single option→runtime mapping (it carries the approver, `VersionDeclareTimeoutMs`, the ServerRpc rate limit and the payload bound), and `UniNetEndpointOptions.CreateSecureDefaults()` is the null-option fallback. `UniNetManager.ServerAsync` delegates to it; a Core-only host MUST call `server.ApplyOptions(options)` itself or those settings silently stay at their defaults (no runtime warning — the project's log-silence convention makes one too noisy). `UniNetEnvironment.MainQueueCapacity` treats `0`/negative as "reject every enqueue" (the opposite of `MainPumpActionBudget`, where `0` = unlimited), and `DroppedMainActions` sums capacity overflow with reserve-backlog admission rejections — use `RejectedAdmissionsOnReserve` to separate them.
- **Pre-auth system-wire hardening (ADR-0058, 0.25.0)** — the handshake wires (7 version, 8 RTT, 10 resume, 12 scene report, 15 leave) must bypass the approval gate to survive it, so they are bounded individually instead: `SystemWireRateLimitPerSecond` (default 32/s per connection, 0 = unlimited), a payload bound checked BEFORE parsing (`MaxVersionDeclarationPayloadBytes` 4096, `MaxRttReportPayloadBytes` 64, `MaxSceneLoadedPayloadBytes` 512) plus a trailing-byte check, and wire 12 additionally drops reports from unapproved senders before they reach the main queue. The handlers' catch/parse paths log nothing per packet — an unauthenticated peer must never drive console output; observe them through `SystemWireDrops` / `GetSystemWireDrops(connId)`, `MalformedSystemWireDrops`, and `UnapprovedSystemWireDrops`. Two logs on this surface are deliberately kept as-is: a version mismatch (a real contract violation, one-shot per declaration) and a kicked sender re-declaring. Game ServerRpcs still report rate-limit and ownership drops through the throttled (`first per sender + one per 5 s`) warnings; the two throttles keep separate sender sets so one kind of attack cannot silence the other.

- **Connection approval (0.6.0)** — with an expected protocol version (the default), an undeclared connection gets no game data (ownership, catch-up, replication, spawns, `ClientConnected`, and game ServerRpcs are held) and is kicked with `VersionMismatch` after `VersionDeclareTimeoutMs` (default 10 s; 0 = hold indefinitely). Generated clients declare automatically — only custom channels/test doubles must call `server.OnClientVersionDeclared(ch.UniNetConnId, server.ExpectedProtocolVersion)` to model a real client. Quiet RPC drops are observable via `NetworkServer.UnapprovedServerRpcDrops`.
- **Scene transitions (0.8.0)** — every joiner receives the current network scene (even after the transition completed); game data to a scene-receiving connection is held until its ready report (automatic — registration precedes it), including visibility-entry baselines and dynamic spawns. Blocked connections do not seed visibility bookkeeping. Destroy IDs are retained per approved scene-held connection and sent once after registration/valid ready but before ownership/catch-up baselines, only while still absent from the server registry. Re-registering the same netId suppresses the stale destroy and catches up its current baseline instead; disconnect retires pending IDs. Ready connections still receive destroys immediately; unapproved clients receive none. If approval is accepted but its queued attach tail has not run, that tail alone delivers the scene instruction (no duplicate load). Disconnect/irrelevance pruning drops zero-recipient deferred entries even while the send budget stays exhausted; peers retain their queued changes. Every valid ready report reconciles ownership and restores full-state baselines (owner before state), including for existing participants, without repeating their `ClientConnected`. Catch-up invalidates only that reporting connection's stale queued deliveries; other eligible receivers retain their deferred changes. Deferred recipients use stable connection IDs, not indexes from a later tick, and must still be currently relevant when sent (>64 clients included). Any new full baseline (catch-up, scene/dynamic relevancy re-entry, or spawn) supersedes that object's older queued deliveries only for its recipient, so a retained queue cannot replay stale state after re-entry. A late joiner's held `ClientConnected` follows catch-up; subscriber faults propagate after isolation but cannot skip gate evaluation. SCN-003 rejects reports arriving before that connection's current wire 11 send only. An already-sent old same-scene report arriving after the new wire 11 remains indistinguishable without transition tokens (accepted ADR-0045 limitation; wire/token changes are out of scope). Do not send game data manually during a transition — the framework holds it. A client that never reports (asset failure) stays held — kick it from game code (ADR-0035 contract).
- **Resume result (0.7.0)** — observe the reconnect outcome via `client.ResumeResultReceived` / `client.LastResumeResult` (wire 14: Reattached, SessionNotFound with a retryable window, Expired, UnknownToken). `ReconnectAsync`'s `true` is only the connection attempt — never treat it as a reattach. A SessionNotFound detach race retries automatically (0.5 s interval) until the grace window closes; when a resume is pending, wait for the result before treating the join as a brand-new player.
- **Movement ownership epoch (0.5.0)** — the epoch bumps only on tenure→tenure changes (previous observed owner nonzero and different); adoption from unowned is a silent baseline, and the rule is timing-independent (a dynamic spawn whose owning connection attaches after the first Update does not bump). A same-frame A→B→A flip (two `SetOwner` calls in one frame on the same object) is observed as no change, so the restarted stream is adopted only after it climbs past the old tenure's last sequence (bounded, self-healing — seconds at 60 Hz). Spread transfers across frames if a game needs instant flip-flops. Also: right after gaining ownership, a client's inputs carry a stale (or absent) epoch until the OwnerOnly epoch delta reaches it (~1 replication tick for a continuing owner; up to the ~0.25 s quiescence resend for a first-time adoptee) and are rejected in that window (`MoveEpochMismatches` includes them).

- No transform/hierarchy parenting sync for dynamic objects — spawn flat objects and parent on each client yourself.
- No nested collection RPC parameters — one-dimensional `T[]`/`List<T>` with a supported element type is accepted directly (≤65,535 elements); wrap inner collections in a `[Message]` type. Collections **of `NetworkBehaviour` references** are also unsupported (a single reference field/parameter is fine, v0.29.0).
- 32 `[Replicated]` fields per `NetworkBehaviour` type (mask width); 255 `NetworkBehaviour`s per object (SubId width).
- OwnerOnly fields with no owner can lose intermediate changes to the next owner (single server snapshot).
- First one-way RPC right after connect may be lost (pre-welcome race) — send after the connection is confirmed.
- Ownership assignment is a round-robin minimal policy, not a game-specific allocator.
- Off-screen (non-relevant) objects freeze at their last replicated state on the client; they do not despawn.
- Diff-based replication is per-tick polling — no weaved/conflated per-property streams beyond the frequency cap.
- Loading the same scene **twice additively** duplicates the stamped scene ids by definition — unsupported for scene objects; spawn such instances dynamically instead.
- `SceneManager.CreateScene` (runtime empty-scene creation) does **not** fire `sceneLoaded` — the late-scene registration hook (v0.2.1) covers **loads** only. Use dynamic spawns for runtime-created scenes.
- Dynamic spawns only accept `NetworkSpawnable`-marked prefabs (edit-time marking; runtime-created objects are rejected) — see Quick start.
- Scene-id stamping requires the scene to be saved in the editor at least once; a mismatch between a stamped and an unstamped end (e.g. one side on an old build) is not detected — keep scene assets in sync.
