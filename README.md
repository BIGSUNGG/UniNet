# UniNet

[![upm-package](https://github.com/BIGSUNGG/UniNet/actions/workflows/upm.yml/badge.svg)](https://github.com/BIGSUNGG/UniNet/actions/workflows/upm.yml)

A server-authoritative networking framework for Unity, targeting the feature level of Unreal Engine's Network Framework. Declare RPCs and replicated state directly on `MonoBehaviour` — a Roslyn source generator wires the dispatch, serialization, and replication plumbing.

> Principle — **"Simple to use, powerful under the hood."**

- **RPC** — `[ServerRpc]` / `[ClientRpc]` / `[MulticastRpc]` on `NetworkBehaviour`, object-scoped, with per-call delivery modes.
- **State replication** — `[Replicated]` fields synchronize automatically; only changed fields (or changed collection elements) are sent.
- **Built for Unity server builds** — one API on both sides; the server is authoritative whether you run dedicated or listen-server.
- **Zero external setup** — transport (RUDP + DTLS), serialization, and RPC plumbing are bundled as DLLs plus three source generators inside the package. One Git URL installs everything.

Sister projects (bundled): [DS_Communication](https://github.com/BIGSUNGG/DS_Communication) (transport), [DS_MessageProtocol](https://github.com/BIGSUNGG/DS_MessageProtocol) (serialization), [DS_RPC](https://github.com/BIGSUNGG/DS_RPC) (RPC plumbing).

## Requirements

- Unity `6000.0` or newer (Unity 6 LTS). Server = Unity server build (dedicated or listen). Runtime targets `netstandard2.1`.
- Package Manager Git URL install; the repository is public, so consumers need no authentication.

## Features

### RPC

- Three object-scoped RPC kinds: `[ServerRpc]` (client → server), `[ClientRpc]` (server → connected clients; generated `To`/`ToOwner` companions provide targeting), `[MulticastRpc]` (server → everyone; called on a client it executes locally without propagating).
- Per-declaration delivery mode on Client/Multicast RPCs — `Delivery.ReliableOrdered` (default) or `Delivery.Unreliable` for loss-tolerant data such as movement or FX. (The bundled RUDP transport provides five delivery modes underneath.)
- **Owner-only ServerRpc by default** — the server dispatch rejects calls from non-owners (spoofed `netId` payloads cannot invoke other objects' RPCs) with a rate-limited warning log; opt out with `[ServerRpc(RequireOwnership = false)]` for cross-client reporting.
- **Verified sender context (ADR-0056)** — append a trailing `RpcSender` parameter to `{Name}_Implementation`/`{Name}_Validate` and the generated dispatch injects the transport-assigned caller: `ConnId` (unforgeable — never serialized on the wire), `IsLocal` (server/host direct call), `PlayerNetId` (declared player object). The caller-side signature stays unchanged. ServerRpc-only — Client/Multicast implementations with a trailing `RpcSender` are compile errors (UNINET018); putting it on the RPC declaration itself is UNINET017.
- **Targeted ClientRpc (ADR-0051)** — every `[ClientRpc]` also gets generated companions: `{Name}To(connId, args)` (send to one connection — FishNet TargetRpc parity) and `{Name}ToOwner(args)` (send to the object's owner — UE owner ClientRpc parity). The existing broadcast call stays identical; methodId/payload/delivery are unchanged (wire-compatible), filtering happens in the server send loop only, and client-side calls stay no-ops.
- **Receive-path payload guards** — truncated or forged system/replication payloads die at the receiver boundary (no dispatch-thread escapes); drops are observable via `NetworkClient.FaultedPayloadCount` and `LogFault`.
- **Game-RPC send gate** — broadcast ClientRpc, `To`/`ToOwner`, and Multicast network sends go only to approved, non-scene-held connections (`!Disconnected && VersionApproved && !AwaitingSceneReady`, exposed as `ServerConnection.CanReceiveGameData`); calls before approval or during a scene transition are dropped immediately — no queue, no replay. Multicast local execution and the system handshake are unaffected, and an approved connection that never changed scenes sends normally.
- **Collection RPC parameters** — one-dimensional `T[]`/`List<T>` ride a null-flag + `UInt16` count + elements codec: up to **65,535 elements** (larger collections throw `ArgumentException` before serialization — never a truncated payload), and a truncated or misaligned payload is rejected at the generated decode boundary so the game implementation is never invoked with corrupted collection data. On receive, a count exceeding the remaining payload bytes is rejected before allocation; malformed lengths are never clamped into empty or shorter arrays (generator 0.2.19).
- **RPC parameter names** — legal C# identifiers (including escaped keywords and names such as `netId`, `r`, or `server`) are kept separate from generated codec locals. Public payload parameter names stay usable in named arguments. A targeted companion's recipient is named `connId`, prefixed with `__` until free if the RPC payload already uses that name; a positional recipient avoids that collision.
- **Enum parameters and replicated fields** — enums ride their declared underlying integer's codec (byte..ulong) with identical wire bytes; out-of-range values pass through unvalidated (range-check in your Validate hook).
- **Registration-collision guard** — a cross-assembly method-ID clash on the dispatch table is rejected first-wins and surfaced through `LogFault`; re-registering the same handler is idempotent.
- **Documented server-time contract** — `UniNetTime.Now` always progresses (offset decreases stall interpolation for at most one EMA step), is monotonic, and carries at most a one-way-delay bias (documented; no hidden compensation).
- **Persistent rotation/scale sync (opt-in)** — `NetworkTransform.SyncRotation` adds Slerp-interpolated quaternion replication with angular-displacement snap; `SyncScale` replicates localScale immediately; `SetNetworkRotation` teleports rotation server-authoritatively.
- **Symmetric lifecycle cleanup** — `ServerStopAsync` sweeps dynamic spawns like the sync stop, a failed listen rolls the environment back, and scene objects re-register automatically to a new server instance after restarts (generation-stamped registration). Client sessions are role-aware (F06): connecting a new client generation purges the previous generation's stale dynamic mirrors (no ghost duplicates on reconnect catch-up), and `ClientStop` in host mode preserves the live server's authoritative originals until `ServerStop`.
- **Opt-in validation hooks** — `[ServerRpc(Validate = true)]` awaits a `{Name}_Validate` (`Task<bool>`) before the implementation; returning `false` skips execution.
- `[Message]` message parameters and fields with official polymorphism support — declare a base type, send a subclass, cast on the server.
- Offline and host paths execute locally; malformed declarations fail at compile time with `UNINET0xx` diagnostics.

### Variable replication

- `[Replicated]` fields sync server → clients; each server tick diffs the snapshot and sends only the changed fields.
- `RepNotify` — `Notify = nameof(Callback)` fires on clients with the previous value whenever the field changes over the network.
- **Conditional replication** — `ReplicateCondition.OwnerOnly` / `SkipOwner` / `InitialOnly` restrict who receives a field (initial full state at spawn for `InitialOnly`, nothing after). Ownership transfers re-deliver the condition-field baselines — the new owner (owner view) and the previous owner (others view) receive the current values with RepNotify instead of stale defaults (OWN-002/ADR-0048).
- Late-join catch-up — connecting clients receive the full state of every relevant scene and dynamic object automatically, each preceded by its ownership baseline (existing `OwnerUpdate` wire, owner 0 included) so `IsOwner` is correct from the moment state applies (OWN-001); initial dynamic spawn broadcasts follow the same order.
- Host keeps the authoritative original (client-side re-application rules never fight the server copy).

### Dynamic objects & ownership

- **Stable scene-object identity** — scene `NetworkBehaviour`s get their `netId` stamped into the scene asset at save time (hash of the object's `GlobalObjectId`), so both ends agree even when hierarchies differ at runtime (renames, sibling reorders, added/removed objects, `DontDestroyOnLoad`) or across different build versions. Scenes must be saved once in the editor to stamp; never-stamped objects fall back to the legacy hierarchy-path hash.
- **Scenes loaded after connecting register automatically** (v0.2.1) — a `sceneLoaded` hook re-runs scene-object registration on every load (lobby → gameplay flows); re-registration is idempotent. Keep a scene-ready gate before the server targets the new scene's objects with RPCs; `SceneManager.CreateScene` does not fire `sceneLoaded` (use dynamic spawns for runtime-created scenes).

- `NetworkInstantiate` / `NetworkDestroy` — spawn and destroy dynamic networked objects in one call; position/rotation and full initial state propagate to every client. Optional `configure` callback seeds private `[Replicated]` fields on the clone before it propagates.
- **Object pooling (`NetworkObjectPool`, v0.29.0, F07)** — opt-in reuse of prefab instances on the spawn/despawn path (default **off**; off keeps the exact `Instantiate`/`Destroy` behaviour and byte-identical spawn baselines). `NetworkObjectPool.Enabled = true` pools per prefab id with a per-prefab cap (`CapacityPerPrefab`, default 32 — returns beyond the cap are destroyed), and the pool is cleared on scene transition, client/server stop and domain reload. `OnNetworkSpawn` / `OnNetworkDespawn` are new protected callbacks that fire for dynamic spawns only, with the **same count and ordering whether or not the pool is used**; on reuse the same instance additionally gets `OnNetworkPoolReset` first. Reused instances are scrubbed before the new life: identity (netId/slot/generation stamps, rewind history), the policy values as of first spawn, every `[Replicated]` field (generator-emitted reset — `OwnerOnly` fields never reach non-owners and `SkipOwner` fields never reach owners, so a baseline alone cannot clear them), and component caches through `OnNetworkPoolReset`. See [Document/features/object-pooling.md](Document/features/object-pooling.md).
- **Explicit-owner spawn** — `NetworkInstantiate(original, ownerConnId)` spawns an object owned by a specific connection the moment it connects.
- Automatic dynamic ownership round-robins only among approved, connected, non-scene-held participants (`CanReceiveGameData`), or stays 0 when none qualify. Explicit server-selected owners are unchanged. Ownership reassignment keeps live owners intact and reassigns only orphans (`ReassignOwnership`) — reconnections and restarts cannot steal ownership.
- **Spawnable prefab gating (Fusion-style)** — a prefab must carry a `NetworkSpawnable` marker on its root to be spawnable; the editor stamps a prefab-GUID-hash id at save time and bakes the runtime table (`Assets/Resources/UniNet/UniNetPrefabTable.asset`) automatically. `NetworkInstantiate` rejects unmarked prefabs and runtime-created objects (warning + null). The spawn message carries the prefab id and every client instantiates **its own copy of the same prefab** — both ends must ship the prefab asset; composition mismatches are rejected (not auto-restored). Multiple prefabs per component type are allowed.
- Ghost prevention — a registered object destroyed with a plain `Destroy` is detected and the destroy is propagated.
- **Multiple `NetworkBehaviour`s per object** — two-level identity (`netId` + `SubId` slot); each component gets its own RPCs and replicated fields (up to 255 per object). Same-type duplicates are allowed.
- **Network roles** — `IsServer` / `IsClient` / `IsOwner` on every behaviour model authority and ownership (UE's Authority / AutonomousProxy / SimulatedProxy as three booleans). Client and server share one API and branch on the role.
- **Network parenting (`NetworkParent`, v0.28.0)** — hierarchies replicate server-authoritatively (mounting, carrying, attaching). Add the opt-in `NetworkParent` component and call `TrySetParent(parent)` / `TrySetParent(parent, localPosition, localRotation)` / `ClearParent()` on the server: the parent is replicated as an **identity** (netId + slot) plus the child's local pose as ordinary `[Replicated]` state, so delta batching, baselines, catch-up and interest filtering all apply and no new wire message is needed. Self and descendant targets are rejected (no cycles can enter the wire); clients resolve the parent through netId rather than a cached `Transform`, so the link survives scene transitions, late registration and re-spawning. Promotion policy is documented: a destroyed parent component detaches its children (world pose preserved) on the server, while Unity still destroys the GameObject hierarchy itself — call `ClearParent()` in your destroy path if the children must survive. See [Document/features/network-parent.md](Document/features/network-parent.md).

### Serialization control

- **Custom field serializers** — `[Replicated(Serializer = typeof(T))]` delegates a field's wire format to a static `Write`/`Read` pair (e.g. quantized positions in 6 bytes). An optional `Equals` suppresses resends when the quantized value didn't change. This also unlocks non-primitive types such as `Vector3` for replication.
- **Collection element deltas** — `T[]` / `List<T>` fields synchronize per element: `Set` / `Insert` / `RemoveAt` / `Clear` operations only, instead of resending the whole collection (up to 65,535 elements). Elements may be primitives, `string`, `[Message]` types, or custom-serialized types.
- **Object references (F06, v0.29.0)** — `[Replicated]` fields and RPC parameters accept `NetworkBehaviour` (and any derived component) directly: the wire carries the 9-byte identity (`netId` + `SubId`) that spawning already uses, and the receiver resolves it in its live object table, so `null` (8-byte `netId 0` sentinel) and unresolved/despawned/wrong-type references all arrive as `null` — misses are counted in `UniNetReference.UnresolvedCount` instead of throwing. No new wire frame, no protocol bump, and messages that use no references stay byte-identical. Self and cyclic references are safe (identities, not graphs); `UniNetReference.Resolve` / `TryGet<T>` cover lookups outside generated code. Collections of references need a `[Message]` wrapper. See [Document/features/object-reference-serialization.md](Document/features/object-reference-serialization.md).

### Bandwidth control (UE NetDriver parity)

- **Relevancy / visibility** — `NetworkCullDistance` per object, an `IsNetworkRelevant(connId)` override hook, and server-side `SetViewerPosition` per connection. Objects leaving relevancy stop sending deltas (the client keeps its last state); re-entering restores the baseline — and for dynamic objects the client's EXISTING instance is refreshed in place with the latest spawn-form baseline (transform + full state, no re-instantiation). `InterestFilter.ExitPolicy = InterestExitPolicy.Hide` (v0.31.0) optionally hides that frozen instance on the exiting connection (renderers off via wire 16; `Keep` is the default and sends nothing, and the owner's own objects are never hidden), showing it again just before the re-entry baseline.
- **Priority & starvation compensation** — `NetworkPriority` orders sends under bandwidth pressure using the UE `GetNetPriority` formula (priority × wait time), so starved objects eventually go through.
- **Dormancy** — `NetworkDormant = true` skips delta comparison entirely for idle objects; `FlushNetworkDormancy()` releases it and flushes accumulated changes in one shot.
- **Update frequency** — `NetworkUpdateFrequencyHz` caps how often an object's changes are sent (e.g. projectiles at 30 Hz); misses coalesce to the latest value. **Defaults to 30 Hz** (ADR-0040 — an unlimited default made every object replicate at full tick rate); set `0` to opt back in to every-tick sends.
- **Batched replication & per-object delivery (ADR-0039)** — each tick sends at most two replication messages per connection (one reliable + one unreliable batch) instead of one message per delta, and `NetworkReplicationDelivery = Delivery.Unreliable` moves an object's stream to loss-tolerant ordered delivery (no per-packet ACKs). `NetworkTransform` uses this by default; a lost final state is recovered by an automatic one-shot reliable resend ~0.25 s after the object stops changing, and while an unreliable stream keeps changing its full state is re-sent as a reliable baseline every 1.0 s so a lost delta converges to the latest authoritative state within one interval (collections re-baseline wholesale — never a partial op replay). Dormancy flushes are forced reliable.
- **Budgets** — global `ReplicationBudgetPerTickBytes` plus per-type `SetReplicationChannelBudget(type, bytes)` so a flood of bullets cannot starve other object types. Oversized single deltas force through.
- **RPC interest filter (default OFF)** — `UniNetManager.InterestFilter.Enabled` cuts `ClientRpc`/`Multicast` broadcasts down to the connections that actually observe the object: the connection's player object must sit within `MaxCellsPerObject` (default 9 = 3×3) cells of `CellSize` (default 64) around the target, and the object must be spawned to it (`IncludeUnspawnedObservers` relaxes that). The verdict is cached per (connection, object) for one replication tick, fails open when it cannot tell, and a throwing filter drops that single send instead of the frame (`BroadcastSkippedCount`, throttled log). Turning it on also gates `To`/`ToOwner` (they share the transport call — the runtime cannot tell them apart), so pair it with server-side interest culling; a DRPC receiver-filter API later takes over through `NetworkServer.ReceiverFilter` / `IReceiverFilterAdapter`.

### Prediction & timing

- **`UniNetTime`** — server-authoritative monotonic clock, auto-synced to clients every second (EMA offset, anti-regression clamp). Query `UniNetTime.Now` anywhere.
- **`NetworkTransform`** — a built-in component covering position replication, owner-side client prediction, and remote interpolation. You inject a `MoveSimulation<TInput, TState>` with your own input/state structs and a pure step rule (shared verbatim by the server and prediction), feed input every frame with `SetInput`, and gate simulation with `SimulationEnabled`. Stateful movement — jumps (gravity/velocity), dashes & rolls (timed windows, cooldowns), teleports — reconciles exactly via rollback + re-simulation (ADR-0038). Acks also reconcile the authoritative game state when positions already agree: one snapshot comparison per ack, a re-simulation only on real divergence — cooldowns and movement modes converge to the server even while standing still (v0.23.0). Ownership transfers (ADR-0030) are movement-safe: the engine resets the input stream and bumps a server-authoritative movement epoch on every real owner change, so the new owner's stream is adopted immediately and stale in-flight packets from the previous owner are rejected (ADR-0042). The `SimulationEnabled` gate is death-safe: entering the gate drops the unacknowledged prediction history (state/input survive), so a remote respawn re-anchors to the server position instead of rendering the pre-death trajectory (ADR-0049). Move input is adopted from the received frame slice (`INetworkMoveSimulation.AdoptInput(uint, ReadOnlySpan<byte>)`, a default interface method, so custom engines keep working unchanged) — the built-in `MoveSimulation` parses in place with no per-receive copy. By default the simulation holds the last input while the input queue starves (hold-last); pass `inputExpirySteps` to opt into server-side input expiry — after that many starved steps the input is sealed to `default` until fresh input arrives, stopping runaway movement for stalled or grace-session owners (ADR-0050).
- **`SnapshotBuffer<T>`** — client interpolation buffer; render remote objects at `Now − InterpolationDelay` (default 0.12 s) so network jitter never reaches the screen.
- **Snapshot tick stamps (opt-in, v0.28.0)** — set `UniNetEnvironment.Server.StampSnapshotTime = true` (or the server instance's `NetworkServer.StampSnapshotTime`) and every replication batch carries the server send time as an 8-byte trailer, which the generated receiver exposes to `NetworkTransform` as a **server-time axis** (`UniNetSnapshotClock`) instead of arrival time. Two snapshots 100 ms apart then interpolate on their real spacing regardless of jitter, and a late reliable baseline cannot poison the axis. The trailer is append-only and existing decoders stop after the entry count, so an updated server and an old client coexist with no protocol bump; the option defaults to **off** (wire byte-identical). See [Document/features/snapshot-tick-interpolation.md](Document/features/snapshot-tick-interpolation.md) and ADR-0060.
- **Remote apply-time correction (opt-in, v0.29.0)** — a state that arrives now was produced one-way delay ago. Set `UniNetTime.CorrectRemoteApplyTime = true` and a remote object's arrival-axis sample is buffered at `Now − RTT/2` instead of `Now`, so `NetworkTransform`'s render instant sits `RTT/2` closer to the production time. The RTT is the existing ping EMA (`NetworkClient.RoundTripTimeMs`) — no new instrumentation — and the correction is clamped: never negative (`-1`/NaN/infinity/unknown → 0), never above `UniNetTime.MaxRemoteApplyCorrectionSeconds` (default 0.25 s = 500 ms RTT; `0` disables). Authority instances and the predicting owner never enter this path (their state is local, so nothing self-drags or oscillates), and a server-stamped sample (snapshot tick stamps above) is **never** corrected — the stamp already is the production time, so correcting it would subtract the delay twice. Defaults to **off**: timing, bytes and public API are unchanged. See [Document/features/remote-apply-time-correction.md](Document/features/remote-apply-time-correction.md) and ADR-0053.
- **Move input compression (opt-in, v0.30.0)** — a standing-still owner currently resends the same move input every fixed step. Set `UniNetManager.MoveInputCompression.Enabled = true` and the owner still simulates every step but sends only when the input bytes change, plus a heartbeat every `MaxHoldTicks` (1..8, default 8 = the server queue capacity) carrying a 1-byte `holdCount`. The server reconstructs the skipped sequence numbers (subtracting steps it already simulated with hold-last), so acks advance in order and rollback converges; if the server is ahead, it adopts immediately and jumps the ack. The compressed heartbeat is an append-only `8+L` → `9+L` layout, so an uncompressed stream stays byte-identical to 0.29.0. Bandwidth while holding still (60 Hz, 8-byte payload): 960 B/s → 127.5 B/s (~87%). Same input sequence ⇒ same state bytes and position with or without compression. Defaults to **off**; do not combine with `inputExpirySteps` (the server falls back to the legacy path). See [Document/features/move-input-compression.md](Document/features/move-input-compression.md).
- **Lag compensation** — opt in with `NetworkRewindHistory = true`; the server records position history, and hit-scan logic queries `GetHistoryPosition(serverTime)` against the shooter's (clamped) aim time. For a full pose (position **and** rotation), enable `UniNetManager.HitboxHistory.Enabled` and query `TryGetHistoricalPose(serverTime, out position, out rotation)`; the history depth, sample interval, object budget and maximum rewind are configurable, and an out-of-window query returns `false` with the current pose as a fallback instead of rejecting the shot.
- **Grid visibility** — `SetVisibilityGrid(cellSize, radius)` spatially pre-filters objects with a cull distance set for large worlds (RepGraph-style); objects without `NetworkCullDistance` stay always relevant in every mode.

### Connection lifecycle & shutdown

- Server events `ClientConnected` / `ClientDisconnected` (by `connId`), fired on the main thread; disconnect fires **before** ownership reassignment so you can destroy the leaving connection's avatars precisely. Reassignment is guaranteed even if a subscriber throws — and even if the main queue is saturated at the disconnect moment (the one-shot cleanup is retained in a reserved FIFO; admission returns 0 both at normal capacity and while reserved cleanup remains, even if normal work has made room. Thus connection churn cannot grow an unbounded cleanup history. A throwing action still aborts that pump call; pending work waits for a later pump) (F12).
- **Scene transition readiness (ADR-0045)** — clients joining after a transition completed still receive the current network scene. Game data and visibility-entry baselines (including dynamic spawns) wait for each connection's scene-ready report, sent automatically after registration, without marking unsent state as visible. Destroy IDs held for approved connections are delivered once before ownership/catch-up baselines, only if still absent on the server; re-registering the same netId instead restores its current baseline, and disconnect retires pending IDs. Deferred deliveries require both their original stable connection-ID membership and current relevancy (including >64 clients); disconnect/irrelevance pruning drops empty entries even under budget pressure. A pending approval tail alone sends the scene instruction, avoiding duplicate loads. Full baselines (catch-up, relevancy re-entry, or spawn) supersede only that object's stale deliveries to that recipient, preserving peers' queued changes. Every reporting connection gets ownership reconciliation and full-state catch-up, invalidating only its own stale budget-deferred deliveries in one queue pass before any catch-up baseline while preserving other recipients' queued changes; existing participants do not repeat `ClientConnected`, and subscriber faults do not skip gate evaluation. SCN-003 rejects reports arriving before that connection's wire 11 send only: an already-sent old same-scene report arriving after the new wire 11 is indistinguishable without transition tokens (accepted limitation; wire/token changes are out of scope).
- **Recipient-atomic catch-up & allocation-free tick (0.31.1)** — a fault mid-catch-up (destroyed dynamic object's transform provider, channel send, relevancy hook) can no longer leak one recipient's draft baselines into the next recipient's flush or leave unsent objects marked visible (a failed re-entry baseline is un-marked and retried); only the faulting object is skipped, counted in `server.BaselineSkippedCount`, and the rest of that recipient's catch-up still runs. Replication ticks no longer allocate a `DeferredDelta` per candidate, and the per-frame object snapshot no longer allocates an array — `server.SnapshotObjects(List<...>)` fills your own list (existing `IReadOnlyList` overload unchanged). Measured with 1,000 changed sub-objects: ~647 KB → ~463 KB per tick; 1,000 registered objects: 16 KB → 0 B per snapshot.
- **Fault-isolated visibility hooks & recipient-local baselines (0.31.2)** — a throwing user relevancy/dormancy hook now skips only that object for that tick instead of aborting the whole replication tick: the rest of the objects still replicate in the same tick, the faulting object is retried next tick, and skips are counted in `server.VisibilitySkippedCount` (one throttled `LogFault` per object). Ownership and visibility baselines use a per-call buffer, so a custom serializer that calls `SetOwner` mid-write (a nested baseline flush) or a send fault can no longer leak one recipient's draft entries into another recipient's flush. Wire format and catch-up ordering are unchanged.
- **Fault-isolated delivery-pass hooks (0.31.4)** — the tick's delivery pass also runs your hooks per candidate (`IsNetworkDormant`, `NetworkReplicationDelivery`, and `IsNetworkRelevant` / `NetworkCullDistance` / spawn pose through `IsRelevant`). A throw there now skips only that delta candidate for that tick (counted in `server.DeliverySkippedCount`, one throttled `LogFault` per sub-object) instead of aborting the tick — which, because a budget-deferred candidate returns on the next tick, used to fail deterministically every tick and drop the deltas the object pass had already produced. Channel send faults still abort the tick. Wire format unchanged.
- **Hook isolation covers the whole hook class & skipped deltas retry (0.31.5)** — every user policy/spawn hook the tick reads (`NetworkUpdateFrequencyHz`, `NetworkReplicationDelivery`, `NetworkPriority`, `IsNetworkDormant`, `IsNetworkRelevant`, `GetSpawnTransform`) now goes through one guarded access path, so a throw anywhere — object pass, delivery pass, `ForceSendHeld`'s recipient loop, or the pre-tick grid refresh — costs only the object/candidate that owns it: the tick still completes, its tail flush still runs, and the skip is counted in `VisibilitySkippedCount` / `DeliverySkippedCount` (one throttled `LogFault`). A hook faulted object also stops disappearing: a candidate that reached no recipient hands its pre-compare snapshot back, so the next tick's compare re-produces the very same delta even though the field never changed again. No new public API; wire format unchanged.
- **Additive scene synchronization (ADR-0057)** — `server.LoadSceneAdditive(name)` / `server.UnloadScene(name)` extend the scene system beyond single Replace transitions: the active set is base + additive scenes, one transition runs at a time (a second start throws until `AllClientsSceneLoaded`), joiners replay the whole active set in order with per-scene modes, and unload destroys that scene's registered objects BEFORE the unload command on the same reliable stream. Wire 11 now carries `[mode][sceneName]` — clients ≤0.23 are rejected by the version handshake, so update both ends together. Clients report unload readiness automatically (`sceneUnloaded` hook — wire 12). The server loads/unloads its own copy (game responsibility, same contract as Replace).
- **Resume result + auto-retry (ADR-0044)** — every grace-session resume reports its terminal outcome to the client (`NetworkClient.ResumeResultReceived`: Reattached / SessionNotFound / Expired / UnknownToken); a fast-reconnect race (reconnecting before the server noticed the old connection died) retries automatically every 0.5 s until the grace window closes, converging to a reattach instead of a silently fresh player. `ReconnectAsync` still only reports the connection attempt.
- **Connection approval (ADR-0043)** — while a protocol version is expected (the default), a connection that has not declared an accepted version receives nothing but the Welcome: no ownership, no catch-up, no replication, no game ServerRpcs; undeclared connections are kicked after `VersionDeclareTimeoutMs` (default 10 s). Real clients declare automatically — no code change.
- **Kick & disconnect reasons (ADR-0027)** — `server.DisconnectClient(connId, reason)` force-disconnects a client (reason notice flushed to the wire, then the transport close); the client's `UniNetManager.ClientDisconnected` event carries an `Action<UniNetDisconnectReason>` (**Kicked / ServerShutdown / ConnectionLost / VersionMismatch**) so games can pick the right UX. `ServerStopAsync` notifies every client with ServerShutdown before unbinding.
- **Protocol version handshake (ADR-0028)** — set `UniNetEndpointOptions.ProtocolVersion` to your game build version on both ends (defaults to `UniNetInfo.Version` — the wire-format version, bumped only on a wire change, so same-wire-generation ends always match). Clients declare it on connect; a mismatched client is rejected with the `VersionMismatch` reason — the building block for forced-update flows. The server's version rides the Welcome (`NetworkClient.ServerProtocolVersion`). Constraint: with the **default** ProtocolVersion a wire-format difference rejects the client (e.g. a 0.3.x client against a 0.4.0 server); a package-only release (0.25.0) keeps older clients connectable because the constant is not bumped. If you set a **custom** ProtocolVersion, the handshake compares YOUR identifier — an SDK/wire-changing release (like 0.4.0) does not auto-reject old clients unless you also bump your app protocol identifier on both ends (the Arena demo does: `arena-1` → `arena-2-uninet-0.4`).
- **Plaintext credential warning (ADR-0047)** — starting a server with a `ConnectionApprover` but no `ServerCertificate` (DTLS) logs a `[UniNet] 서버가 자격증명 승인 경로(ConnectionApprover)를 평문으로 시작합니다 …` warning, because approval credentials would cross the wire unencrypted. The same qualification is public as `UniNetEndpointOptions.HasUnencryptedCredentialPath` for engine-less hosts; warnings go to `UniNetEnvironment.LogWarning`.
- **Network statistics (ADR-0029)** — `server.TrafficStats` / `UniNetEnvironment.Client.TrafficStats` expose UniNet payload bytes/packets sent & received (application-bandwidth view — wire framing/transport overhead excluded), `NetworkClient.RoundTripTimeMs` (client-measured EMA via the built-in 1 Hz ping probe) and `ServerConnection.RttMs` per connection, plus queue-depth observability (`NetworkServer.DeferredSendCount`, `UniNetEnvironment.PendingMainActions`).
- **Network profiler & overlay (default OFF, F09)** — `UniNetManager.NetworkProfiler.Enabled` answers "where did those bytes come from": per-frame sent/received bytes and message counts, a channel split (system / spawn / state / RPC), per-object and per-RPC rankings, per-connection bandwidth, and serialization time, kept in a `SampleWindowFrames` ring buffer (default 120) and read through the read-only `NetworkProfiling.GetSnapshot()`. `ShowOverlay` draws an FPS/KB-per-second/message/object/RPC box, `CsvOutputPath` appends one row per frame (relative paths resolve under `Application.persistentDataPath`, header written once). Received traffic is the existing `UniNetTrafficCounters` delta and skipped sends are never counted, so nothing is double-counted; while off, nothing is collected and no channel is wrapped. Bytes are UniNet payload bytes (ADR-0029), not socket bytes. See `Document/features/network-profiler.md`.
- **Finite backlog & explicit overflow (FR-06)** — sustained overload never accumulates without bound: budget-deferred replication coalesces per (NetId, SubId) into the LATEST full state (`DeferredCoalescedCount`), so the deferred queue is bounded by the sub-object count; past the queue cap the excess is force-sent, not dropped (`DeferredForcedSendCount`). Receivers converge to the latest authoritative state — collections included (latest full replacement, never an op-delta replay). A merge that a faulting serializer voids force-drains the OLDER same-key entry on the reliable batch (by Seq) and keeps the newer one queued on the same reliable lane — the cap holds even under per-tick serializer faults, a partial view fault never discards the fresh candidate's delta, and eligible receive groups converge after serializer recovery when sends succeed (F11; channel failures are not automatically replayed). A priority change cannot move a fresh delta ahead of that key's older backlog: the dependent group shares its highest effective priority and is sent in Seq order (F15). The main thread queue keeps a finite capacity (`UniNetEnvironment.MainQueueCapacity`, default 65536) — overflow drops are explicit via `LogFault` + `DroppedMainActions`, receive-side skips (no live object / unregistered methodId) are counted in `DroppedReplicateEntries`, and `UniNetEnvironment.TryQueueOnMain` exposes the accept/reject result so callers can refuse work instead of assuming it ran. A single pump call is also finite (2026-11-10): `MainPumpActionBudget` (default 2048, `0` = unlimited) runs at most that many normal actions and carries the rest to the next frame in FIFO order, so a callback that re-queues work cannot stretch one frame without bound; a `PumpMain` call from inside a pumped action returns immediately (no nested drain), while the reserved cleanup FIFO always drains fully. The budget is a per-frame ceiling, not a throughput guarantee: if sustained inflow exceeds it, the carry-over grows frame by frame until `MainQueueCapacity` (65536) — where work is refused and counted in `DroppedMainActions`, exactly like any other capacity overflow. Raise the budget (or `0`) only when a frame is known to tolerate the longer pump.
- **Explicit ownership transfer (ADR-0030)** — `server.SetOwner(netId, connId)` moves a live object's ownership to another connection (pickups, vehicles, capture) and propagates to every client over the existing OwnerUpdate wire. Transfers also re-deliver the condition-field baselines (owner-only/skip-owner/initial-only current values) to the new and previous owners with RepNotify (OWN-002/ADR-0048). `connId 0` releases the object (the reassignment pass adopts it); explicit ownership survives joins/leaves. Destroyed objects clear the client's owner cache — `GetOwner` returns 0 (unassigned) after a network destroy and `OwnershipChanged` stays silent for destroys (it signals live reassignments only) (OWN-003).
- **Player-object mapping & departure cleanup (ADR-0031)** — `server.SetPlayerObject(connId, netId)` declares a connection's avatar (auto-cleared on detach — readable inside the disconnect handler); `GetPlayerObject`/`GetPlayerConnection` answer "whose avatar is this" without game-side dictionaries. `UniNetManager.DestroyObjectsOwnedBy(connId)` destroys the leaver's dynamic objects precisely from server entries — network wire + local GameObjects, no scene scans, safe in the disconnect event (fires before ownership reassignment). The Core `server.DestroyObjectsOwnedBy` is network-side only (engine-free layer).
- **Pre-auth system-wire bounds (ADR-0058, 2026-11-10)** — the handshake wires (7/8/10/12/15) must bypass the approval gate to survive it, so they carry their own limits instead of trusting the game-RPC gate: `server.SystemWireRateLimitPerSecond` (default 32/s per connection, 0 = unlimited) drops excess quietly, and malformed/oversized payloads are refused BEFORE parsing (`MaxVersionDeclarationPayloadBytes` 4096, `MaxRttReportPayloadBytes` 64, `MaxSceneLoadedPayloadBytes` 512, plus a trailing-byte check). The handlers' catch/parse paths log nothing per packet — an unauthenticated peer must not be able to drive console output. Two logs on this surface are deliberately kept: a protocol-version mismatch (a real contract violation, one per declaration) and a kicked sender re-declaring. Observe the drops through `SystemWireDrops` / `GetSystemWireDrops(connId)`, `MalformedSystemWireDrops`, and `UnapprovedSystemWireDrops`.
- **Secure defaults for game ServerRpcs (ADR-0032, 2026-11-10)** — a server started without options now gets the same bounds as one started with them: `ServerRpcRateLimitPerSecond` **256** per connection (`0` = unlimited), `MaxServerRpcPayloadBytes` **65536** (`0` or negative = unlimited) checked BEFORE parsing (these now apply to engine-less Core hosts too — `server.ApplyOptions(options)` / `CreateSecureDefaults()`) — oversized payloads are dropped quietly and counted in `OversizedServerRpcDrops` / `GetOversizedServerRpcDrops(connId)` — and `MaxConnections` **256** (`0` = unlimited, negative = reject all). The generated dispatch gates BEFORE the handler runs: legitimate-owner floods (macros) are dropped with a throttled warning and counted (`RateLimitedServerRpcDrops`); malformed payloads are dropped quietly and counted in `MalformedServerRpcDrops` instead of writing a stack trace per packet. Tune with a generous multiple of normal gameplay peaks; `options == null` no longer bypasses any of these.
- **Full CSP&R prediction (ADR-0038)** — the injected `MoveSimulation` drives a fixed-step (default 60 Hz) input stream: the client sequences inputs, the server adopts and echoes the acknowledged (position, state) pair, and on mismatch the client restores the server state (velocity, cooldowns included) and re-simulates unacknowledged inputs. See `Document/features/movement-prediction.md`.
- **Editor Network Debugger (ADR-0036)** — Window → UniNet → Network Debugger shows live connections (RTT, player, ready), traffic counters, registered objects with owners, and server config during Play Mode. Read-only.
- **Targeted editor persistence (F07)** — marking a prefab spawnable or baking the prefab table saves only the prefab/table assets the operation changed (Unity 6 `SaveAssetIfDirty`, deferred off the import callback) — never a global `SaveAssets` that would flush your other in-progress edits to disk.
- **Scene transition sync (ADR-0035)** — `server.LoadScene(sceneName)` tells every client to load a scene (wire 11); clients auto-load and report back (wire 12). `server.AllClientsSceneLoaded` fires when every live connection is ready — the lobby-to-battlegate coordination primitive.
- **Reconnect session preservation (ADR-0034/0041)** — set `server.SessionGraceSeconds` (e.g. 10) to preserve a disconnected player's objects and ownership for that duration. The client's session token — 32 bytes of cryptographic randomness as an opaque Base64 string, unique per connection, never a predictable counter — rides the Welcome; on reconnect the generated hub automatically sends a resume request and the server reattaches ownership only when the token matches a live grace session **and** the new connection is valid. Wrong, guessed, expired, or replayed tokens are rejected without consuming the session. `UniNetManager.ReconnectAsync(address, port)` carries the token for a seamless rejoin. Treat the token as a secret (it is a reattach credential); it is never logged, and the editor debugger shows only its presence. A voluntary `ClientStop` announces wire 15 so the server discards the session immediately instead of keeping a never-resumable grace session — a fresh client joining within the grace window adopts orphaned ownership right away. For admission control, set `ConnectionApprover` on the server (an async game callback validating the client's credential before any game data flows — rejects close with the `ApprovalRejected` reason) and `ConnectionCredential` on the client; the credential rides the version declaration (CON-002). Ownership transfers re-deliver the condition-field baselines (owner-only, skip-owner, initial-only) to the new and previous owners with RepNotify — the new owner immediately sees the current values instead of defaults (OWN-002).
- **Keep-alive tuning (ADR-0033)** — `UniNetEndpointOptions.DisconnectTimeoutMs` tunes the transport's dead-peer detection window (0 = default 5000 ms; 10000–15000 for lossy/mobile links). The built-in 1 Hz RTT probe keeps traffic flowing, so the window measures genuine silence.
- Client side: `UniNetManager.ClientDisconnected` event for session loss (server shutdown, network drop) and `IsClientConnected` state query. `UniNetEnvironment.ServerChanged` fires the moment the server instance is set, before any connection is accepted.
- Subscriber exceptions are isolated — one handler's bug never kills the others or the pump.
- Start/stop one-liners: `UniNetManager.HostAsync / ServerAsync / ClientAsync` and `ServerStopAsync / ClientStop / HostStop` — stop is idempotent and clears the listener so the same port re-listens cleanly.

### Security & transport

- RUDP transport (reliable/unordered/sequenced delivery) over UDP.
- Optional **DTLS 1.2** encryption with certificate pinning.
- Connection key, handshake timeouts, connection caps, optional CRC32c packet integrity — all configured through `UniNetEndpointOptions`; game code never touches the underlying stack types.

Everything above is implemented and verified (EditMode/PlayMode tests + two-process RUDP round-trips). The Unreal-feature mapping matrix lives in [`Document/roadmap.md`](Document/roadmap.md).

**Namespaces** — `UniNet.Core` (`[Replicated]`/`[ServerRpc]`/`[ClientRpc]`/`Delivery`), `UniNet.Core.Hosting` (runtime types used in the snippets below: `UniNetTime`, `UniNetEndpointOptions`, `UniNetEnvironment`, `MoveSimulation<,>`, `SnapshotBuffer<>`, `RpcSender`, `NetworkServer`/`NetworkClient`), and `UniNet.Unity` (`NetworkBehaviour`, `NetworkTransform`, `UniNetManager`).

## Quick Start

### 1. Install

Add one line to your project's `Packages/manifest.json`:

```json
"com.ds.uninet": "https://github.com/BIGSUNGG/UniNet.git?path=/Package#v0.24.0"
```

`#v0.24.0` pins a version tag (omit it to track the default branch). Releases: [Releases](https://github.com/BIGSUNGG/UniNet/releases) · details: [Document/deployment.md](Document/deployment.md)

### 2. Declare a networked object

RPC methods are `partial` declarations — the body goes in `{Name}_Implementation`; validation hooks opt in with `[ServerRpc(Validate = true)]` and go in `{Name}_Validate`.

```csharp
using System.Threading.Tasks;
using UniNet.Core;      // Replicated / ServerRpc / ClientRpc / Delivery live here
using UniNet.Unity;
using UnityEngine;

public sealed partial class Player : NetworkBehaviour
{
    [Replicated(Notify = nameof(OnHpChanged))]  // server-authoritative field + RepNotify callback
    private int _hp = 100;

    // Runs on clients whenever _hp changes over the network (receives the previous value)
    private void OnHpChanged(int prevHp) { /* update UI */ }

    [ServerRpc(Validate = true)]           // client → server; owner-only by default + opt-in validation
    private partial void RpcRequestHit(int damage);

    private Task<bool> RpcRequestHit_Validate(int damage)   // runs before the implementation; false skips it
        => Task.FromResult(damage > 0);

    private void RpcRequestHit_Implementation(int damage)   // runs on the server only
    {
        _hp -= damage;
        if (_hp <= 0) RpcPlayDeathFx();
    }

    [ClientRpc(Delivery.Unreliable)]       // server → client(s), delivery mode per declaration
    private partial void RpcPlayHitFx(int damage);
    private void RpcPlayHitFx_Implementation(int damage) { /* FX */ }

    [MulticastRpc]                          // server → server + all clients (client calls stay local)
    private partial void RpcPlayDeathFx();
    private void RpcPlayDeathFx_Implementation() { /* death FX */ }

    private void Update()
    {
        if (!IsOwner) return;
        if (Input.GetKeyDown(KeyCode.Space))
            RpcRequestHit(10);
    }
}
```

### 3. Start the network and run

```csharp
// Security, timeouts, and DTLS are configured via UniNetEndpointOptions.
await UniNetManager.HostAsync(7777);                    // server + client in one process (development)
// await UniNetManager.ServerAsync(7777);               // dedicated server
// await UniNetManager.ClientAsync("127.0.0.1", 7777);  // client
```

- **Host mode** — press Play with the host bootstrap and everything works in one editor.
- **Two processes** — run a server build and a client build (or use Unity's Multiplayer Play Mode for one editor with virtual players). The Arena demo verifies this path (`Sandbox-2proc-*.log` round-trips); the Basics README explains the dedicated-server split.
- Minimal runnable sample: import **UniNet ▸ Samples ▸ Basics** in the Package Manager.

Full API usage walkthrough: [Package/Documentation~/index.md](Package/Documentation~/index.md)

## Usage

### Conditional replication

```csharp
using static UniNet.Unity.Net;   // unqualified NetworkInstantiate / NetworkDestroy

public sealed partial class Projectile : NetworkBehaviour
{
    [Replicated] private float _x;                                               // everyone, always
    [Replicated(ReplicateCondition.OwnerOnly, Notify = nameof(OnDamageChanged))]
    private int _damage;                                                         // owning client only
    [Replicated(ReplicateCondition.InitialOnly)] private int _seed;             // once, at spawn
    [Replicated(Serializer = typeof(PositionQuantized))] private Vector3 _pos;  // custom serializer (quantized); unlocks Vector3
    [Replicated] private List<int> _scores = new();                             // element-level deltas (FastArray)

    private void Update()
    {
        if (!IsServer) return;                   // server-authoritative simulation
        _x += 8f * Time.deltaTime;
        if (_age >= _lifetime) UniNetManager.NetworkDestroy(gameObject);
    }
}
```

`PositionQuantized` is a custom serializer you write yourself — a static `Write`/`Read` pair (see *Custom serializers* in `skills/uninet/SKILL.md`); it is not shipped with the package. This snippet also needs `using System.Collections.Generic;` for `List<int>`, plus `MessageProtocol.Serialize` for the buffer types.

Late joiners are automatically caught up with every existing dynamic object.

### Dynamic spawn / destroy

```csharp
// On the server: one call clones, registers, and propagates the spawn to all clients.
// The return value is the registered instance (the original stays put).
var projectile = NetworkInstantiate(_projectilePrefab, pos, rot);   // _projectilePrefab must carry NetworkSpawnable (ADR-0024)
UniNetManager.NetworkDestroy(projectile);        // destroy sync

// Private [Replicated] initial values (the InitialOnly baseline) go through the configure callback,
// executed on the clone right after duplication, right before propagation:
var avatar = UniNetManager.NetworkInstantiate(_avatarPrefab,
    clone => clone.GetComponent<Player>().InitServerState("Alpha"));

// Spawnable marking happens at edit time: add a NetworkSpawnable marker to the prefab root
// and save once — the editor stamps a GUID-hash id and bakes the runtime prefab table.
// No runtime catalog registration is needed (ADR-0024).

// Spawn for a specific connection, the moment it connects:
var token = UniNetManager.NetworkInstantiate(_avatarPrefab, connId);   // explicit owner: UniNetManager's overload (Net does not expose ownerConnId)
```

### Object pooling (optional)

```csharp
// Opt in once at startup. Default is off — nothing below changes behaviour when it stays off.
NetworkObjectPool.Enabled = true;
NetworkObjectPool.CapacityPerPrefab = 32;      // per prefab id; 0 disables pooling for it

// The spawn/despawn path does the rest: NetworkInstantiate / NetworkDestroy (server) and the
// spawn/despawn messages (client) reuse instances instead of Instantiate/Destroy.

public sealed partial class Projectile : NetworkBehaviour
{
    [Replicated] public int Damage;              // cleared to default on reuse
    private float _spawnedAt;                    // plain C# field — the library cannot know about it

    protected override void OnNetworkPoolReset() // fires only when the instance comes from the pool
    {
        Damage = 0;                              // or reset in OnNetworkSpawn, which always fires
        _spawnedAt = 0f;
    }
}

// [Message] fields become null on reset (MessageProtocol rejects null), so re-seed them in the hook:
protected override void OnNetworkPoolReset() => _ackState = new UniNetBlobEnvelope { Data = new byte[0] };
```

`OnNetworkSpawn` runs after registration and **before the spawn baseline is encoded**, so values it sets travel with the spawn. `OnNetworkDespawn` runs before deregistration, while `NetId`, `SubId` and `IsOwner` are still valid.

### Multiple network behaviours on one object

```csharp
public sealed partial class MovementBrain : NetworkBehaviour { [Replicated] public int Speed; /* ... */ }
public sealed partial class HealthTank : NetworkBehaviour
{
    [Replicated(ReplicateCondition.OwnerOnly)] public int Armor;
}

// Mark the prefab at edit time: NetworkSpawnable on the prefab root, saved once (ADR-0024).
// The prefab carries both components — order in the prefab defines the SubId slots.
var go = UniNetManager.NetworkInstantiate(_robotPrefab);   // every component registers in its own SubId slot
```

Do not add or remove `NetworkBehaviour`s at runtime — slot order must match on both ends (dynamic-spawn composition mismatches are rejected at spawn; scene objects rely on this contract).

### Bandwidth policies

```csharp
public sealed partial class Bullet : NetworkBehaviour
{
    public void Init()
    {
        NetworkUpdateFrequencyHz = 30f;   // cap trajectory sends at 30 Hz (misses coalesce to latest)
        NetworkCullDistance = 24f;        // no sends to connections beyond this radius
    }

    public override bool IsNetworkRelevant(long viewerConnId)   // optional per-viewer hook
        => viewerConnId == _allowedConnId;
}

public sealed partial class Player : NetworkBehaviour
{
    private void Die()      => NetworkDormant = true;    // stop diffing entirely while idle/dead
    private void Respawn()
    {
        _hp = MaxHp;
        FlushNetworkDormancy();        // release dormancy; accumulated changes flush at once
        NetworkPriority = 2f;          // higher priority wins when bandwidth is short
    }
}

// Server bootstrap — cull origin per connection and bandwidth budgets per type:
server.SetViewerPosition(connId, x, y, z);
server.SetReplicationChannelBudget(typeof(Bullet), 512);   // bullets can't starve other types
server.ReplicationBudgetPerTickBytes = 8192;               // global per-tick budget (0 = unlimited)
```

### NetworkTransform — built-in movement prediction & interpolation

```csharp
public struct MoveInput { public sbyte Dx, Dz; public bool Jump, Dash; }
public struct MoveState { public float Vy, DashTimer, DashCooldown; public sbyte DashDx, DashDz; }

public static class CharacterMovement
{
    // pure step rule — (state, position, input, fixed dt) only; no Time.*, no randomness.
    // Edge triggers (jump start, dash start) are detected here via the state.
    public static void Step(ref MoveState st, ref float x, ref float y, ref float z, in MoveInput i, float dt) { /* ... */ }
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
        _nt = GetComponent<NetworkTransform>();   // add a NetworkTransform alongside this behaviour
        _sim = new MoveSimulation<MoveInput, MoveState>(
            CharacterMovement.Step, CharacterMovement.WriteInput, CharacterMovement.ReadInput,
            CharacterMovement.WriteState, CharacterMovement.ReadState, stepsPerSecond: 60f);
        _nt.Simulation = _sim;
    }

    private void HandleInput()
    {
        _sim.SetInput(new MoveInput { Dx = dx, Dz = dz, Jump = jumpHeld, Dash = dashHeld });
        _nt.SimulationEnabled = IsAlive();        // gate — pauses/resumes server & prediction together
    }
}
// The client streams sequenced inputs at the fixed step rate; the server echoes the acknowledged
// (position, movement-state) pair and the client rolls back + re-simulates on divergence — so
// gravity arcs, dash windows, and cooldowns reconcile exactly. Teleports use SetNetworkPosition
// (state reset + prediction re-anchor). Remote clients render at Now − InterpolationDelay (0.12 s default).
```

### Lag compensation (rewind)

```csharp
public sealed partial class Player : NetworkBehaviour
{
    private void Awake() => NetworkRewindHistory = true;  // server records position history

    // The shooter sends the server time it aimed at; the server rewinds targets for the hit test.
    private partial void RpcFire(float dirX, float dirY, double hitTime);
    private void RpcFire_Implementation(float dirX, float dirY, double hitTime)
    {
        double t = Math.Clamp(hitTime, UniNetTime.Now - 1.0, UniNetTime.Now);   // trust-boundary clamp
        foreach (var target in FindTargets())
        {
            target.GetHistoryPosition(t, out float hx, out _, out float hz);    // query past position
            if (HitTest(dirX, dirY, hx, hz)) { target.ApplyDamage(); break; }
        }
    }
}

// Server bootstrap — optional grid visibility for large worlds
// (spatial pre-filter for objects with NetworkCullDistance > 0; cull=0 objects stay always relevant):
server.SetVisibilityGrid(10f, 30f);
```

### Pose rewind for hitboxes (position + rotation, opt-in)

```csharp
// Server bootstrap — full-pose history for lag-compensated hit tests (default OFF).
UniNetManager.HitboxHistory.Enabled = true;
UniNetManager.HitboxHistory.Depth = 64;                    // samples per object
UniNetManager.HitboxHistory.SampleIntervalSeconds = 1.0 / 60.0;
UniNetManager.HitboxHistory.MaxObjects = 64;               // allocation budget (existing buffers keep recording past it)
UniNetManager.HitboxHistory.MaxRewindSeconds = 0.4;        // older requests fall back to current pose

// Server hit test — the game computes the request instant.
// Client UniNetTime.Now already lags the server by the s→c one-way delay, so ADD half-RTT:
//   request = client shot instant (UniNetTime.Now) + RTT/2 − interpolation delay
// A game that sends its raw local clock instead subtracts half-RTT. Budget: server-side age
// = RTT/2 + interpolation, so 0.4 covers ~200 ms RTT at the 0.12 s default delay.
private void RpcFire_Implementation(float dirX, float dirY, double hitTime)
{
    double t = Math.Clamp(hitTime, UniNetTime.Now - UniNetManager.HitboxHistory.MaxRewindSeconds, UniNetTime.Now);   // trust-boundary clamp
    foreach (var target in FindTargets())
    {
        if (!target.TryGetHistoricalPose(t, out var pos, out var rot))
        {
            // Out of the rewind window / history not recorded: approximate with the current pose.
            pos = target.transform.position;
            rot = target.transform.rotation;
        }
        if (HitTest(dirX, dirY, pos, rot)) { target.ApplyDamage(); break; }
    }
}
```

- History is recorded on the **server only** from the behaviour's transform, so the wire is unchanged. Enable `NetworkRewindHistory` on each target; the driver samples it every tick within the `MaxObjects` budget.
- With the option **off**, no `PoseHistory` is allocated and the tick path is the same as v0.29.0 (position-only rewind, if `NetworkRewindHistory` is set).
- Memory: 36 B per sample (about 40 B with the ring slot), so depth 64 ≈ 2.5 KiB per object and 64 objects ≈ 160 KiB. CPU: one transform read + one ring write per tracked object per sample interval (64 objects at 60 Hz ≈ 3,840 records/s); zero when off.
- A child hitbox with its own collider needs its own `NetworkBehaviour` (with `NetworkRewindHistory = true`) — the history records that component's transform, not the collider shape, scale or child hierarchy. See [Document/features/hitbox-pose-rewind.md](Document/features/hitbox-pose-rewind.md).

### Network parenting (hierarchy)

```csharp
// Opt-in: add NetworkParent next to your NetworkBehaviour (server-authoritative).
public sealed partial class Carryable : NetworkBehaviour
{
    private NetworkParent _parent;
    private void Awake() => _parent = GetComponent<NetworkParent>();

    // Server only — returns false for null, self, or a descendant (cycle protection).
    public bool Mount(NetworkBehaviour holder) => _parent.TrySetParent(holder);
    public bool MountAt(NetworkBehaviour holder, Vector3 localPos, Quaternion localRot)
        => _parent.TrySetParent(holder, localPos, localRot);
    public void Drop() => _parent.ClearParent();
}

// Clients need no code: the link replicates as netId + slot, and the child is re-parented
// (with its replicated local pose) wherever that object lives — including after a scene reload.
// Read it with: _parent.HasParent / _parent.ParentNetId / _parent.CurrentParent
```

### Connection lifecycle events

```csharp
// Server (authority) — handle joins and leaves yourself (see the Arena example):
server.ClientConnected += connId =>
{
    // Fires after welcome, ownership assignment, and catch-up — safe to spawn an avatar right here.
    SpawnAvatar(connId);
};
server.ClientDisconnected += connId =>
{
    // Fires BEFORE ownership reassignment — identify objects owned by the leaving connection:
    DestroyOwnedAvatar(connId);   // → UniNetManager.NetworkDestroy propagates the despawn to all clients
};

// Client — notice session loss (server shutdown, network drop):
UniNetManager.ClientDisconnected += reason => ShowReconnectPrompt(reason);   // Kicked / ServerShutdown / ConnectionLost / VersionMismatch
bool alive = UniNetManager.IsClientConnected;
```

All events fire on the main thread. Subscriber exceptions are isolated.

### Shutdown

Stop explicitly so the same port re-listens without binding failures:

```csharp
await UniNetManager.ServerStopAsync();   // also ServerStop / ClientStop / HostStopAsync / HostStop (sync)
```

Idempotent — no-op when not listening. Stop also sweeps dynamically spawned objects, so a fresh session in the same process never collides with stale netIds. Call the sync versions from `OnApplicationQuit`.

## Sample & example game

- **Basics** — minimal RPC + variable replication sample, installable from the Package Manager (`UniNet ▸ Samples ▸ Basics`). Source: [`Package/Samples~/Basics`](Package/Samples~/Basics).
- **Arena shooter** — a top-down 2–4 player demo exercising nearly every implemented feature (all three RPC kinds, validation hooks, conditional replication, dynamic spawn, bandwidth policies, client prediction, hitscan lag compensation, time sync, grid visibility; custom serializers and collection deltas have their own demo, `Sandbox/Assets/Scripts/Usage/SerializationUsage.cs`). Uses only Unity primitives — no assets. Runs with Multiplayer Play Mode (main editor = server, virtual players = clients). Scene: `Sandbox/Assets/Scenes/Arena.unity` · code: `Sandbox/Assets/Scripts/Arena/` · matrix: [Document/examples/arena-shooter.md](Document/examples/arena-shooter.md)

## Repository layout

| Path | Contents |
| --- | --- |
| `Package/` | The UniNet UPM package (`com.ds.uninet`) — the library itself, with bundled dependencies, sample, and user docs |
| `Sandbox/` | Unity 6000.0.83f1 sandbox project — spikes, demos, tests (disposable) |
| `CodeGenerator/` | `UniNet.CodeGenerator` — the Roslyn source generator source |
| `Document/` | Documentation vault — definitions, architecture, decisions (SSoT) |

## Documentation

| Document | Contents |
| --- | --- |
| [skills/uninet/SKILL.md](skills/uninet/SKILL.md) | **Agent skill** — this whole manual as a `SKILL.md` for AI agents (pi / Claude Code / Codex compatible); install into your repo so your coding agent knows UniNet |
| [Package/Documentation~/index.md](Package/Documentation~/index.md) | User manual — install & quickstart (shipped with the package) |
| [Document/roadmap.md](Document/roadmap.md) | Unreal Network Framework parity matrix — every feature, mapped |
| [Document/features/](Document/features/) | Per-feature documents — RPC & replication, connection lifecycle, custom serialization, collection deltas, bandwidth policies, prediction & timing hooks |
| [Document/architecture.md](Document/architecture.md) | Architecture overview |
| [Document/deployment.md](Document/deployment.md) | Distribution channel & release procedure |
| [Document/decisions/](Document/decisions/) | ADRs — why the framework is shaped this way |
| [Document/00-INDEX.md](Document/00-INDEX.md) | Documentation index |

## Release

A `v*` tag is the deployment: CI validates package integrity and auto-creates the GitHub Release (the `Package/CHANGELOG.md` section becomes the release note). Consumer install always pins a tag — [Releases](https://github.com/BIGSUNGG/UniNet/releases).
