# SailwindCoop Mod Network API Guide

**[Start here if you maintain a mod](mod-api/AUTHOR-GUIDE.md)**. The author guide explains which
behaviors to implement, how to support older clients and what to verify for each kind of mod.
The [version table](mod-api/VERSIONS.md) covers the client API, bridge and server contracts.

## Ship save indices (since protocol 154)

Use an unused native `SaveableObject.sceneIndex` from **1 through 9999** for each ship and its saveable parts. Check the game and other installed mods for conflicts. The primary hull keeps its full scene index as its boat index, including slots above 255. No Co-op allowlist or ship-specific version check is needed for discovery.

New dynamic clones use blocks of ten starting at **10000**. A world created before protocol 154 can have clones in 1000–9999. The server moves them to 10000 and above when it opens the world. A clone stays in its old slot only when no free block is left; keep that **root** slot free. If a local object occupies a root, Co-op defers that clone and leaves the object untouched. Occupied child slots and extra ropes use spare registry space. All embark frames on the same saveable resolve to one boat index through `TryGetBoatIndex`. Do not infer identity from the low byte or assume a boat is a clone based on a threshold. Use `TryGetVesselId` for persistent identity and the current vessel's boat index for scoped state. See the [deck mechanic sample](../Tools/ModApiSamples/DeckMechanicSample/README.md) for ship-specific interactions.

### Recognizing purchased copies

If `CoopModBridge.HasVesselDiscovery` is true, call `bridge.GetVesselBoatIndices(templateIndex)` to find every known copy of your hull, including a native instance if present. `TryGetVesselInfo(slot, out vesselId, out prefabIndex, out isClone)` reads the original template and the persistent identity from the server manifest. Use `TryGetVesselBoatIndex(vesselId, out slot)` after a move. A template can match many ships. A slot can be reused by a different ship. Save the GUID and verify it again before applying a delayed command.

Discovery does not load a ship or grant simulation rights. Resolve the body with `TryGetBoatBody` and check `SimulatesBoat` for physics.

### Following local ship bodies

Use `bridge.WatchVesselBodies(onAttached, onDetached)` to install visuals or bind custom components as ships appear. The default covers every ship. An optional third argument filters by root template. The same mod can watch several copies with separate GUIDs without looking up object names. See the [source bridge example](../Tools/ModApiSdk/README-SDK-PACKAGE.md#supporting-multiple-copies-of-a-custom-ship).

The watch lasts until you dispose it. It reports the first active set after session startup, then changes to the local bodies. Hiding a distant hull, changing its slot or replacing its body releases the previous binding. Save progress by GUID independently of these notifications. A crew handover can change simulation authority while leaving the body intact. Continue using the simulation events for that transition.

On earlier clients `CoopModBridge.HasVesselBodyEvents` is false and the method returns null. Typed callers can use [IModVesselBodyEvents](mod-api/03-ENTITIES-COORDINATES-AND-CLIENT-SDK.md#local-vessel-body-events) on the mod handle.

`SailwindCoop.ModApi` lets mods synchronize their own mechanics in **Embedded** and **Dedicated** worlds. Both use WorldServer. Check session capabilities before enabling gameplay or falling back to Solo. See [SDK and wire versions](mod-api/VERSIONS.md) and the [migration quickstart](../Tools/ModApiSdk/README-SDK-PACKAGE.md#migrating-an-existing-mod-to-dedicated).

Both client distributions of `SailwindCoop.dll` expose the same public `SailwindCoop.ModApi` surface and wire protocol. The API carries messages, state and non-executable media. Mod installation is separate.

> For wire packet layouts (`MsgType 223..228`), `ModStateStore` internals (`SMA1`, `WalOpKind 18`), and five complete C# cookbook recipes, see the [Mod Network API Specification (`docs/mod-api/`)](mod-api/README.md) and [Modder Cookbook](mod-api/05-MODDER-COOKBOOK-AND-COMPAT-MAPPING.md).

---

## 1. Architecture Overview

| Integration Tier | Target Runtime | Coupling | Best For |
|---|---|---|---|
| **Tier 1: [`Tools/ModApiSdk/CoopModBridge.cs`](../Tools/ModApiSdk/CoopModBridge.cs)** | Unity Mono (`net46`, C# 5.0+) | Zero DLL dependency (`Delegate.CreateDelegate`) | Gameplay & UI mods that must still run standalone when `SailwindCoop` is not installed |
| **Tier 2: `SailwindCoop.ModApi`** | Unity Mono (`net46`) | `<Reference>` (`<Private>false</Private>`) | Complex mods wanting typed writers/readers, `IModNetInterpolator`, multi-op WAL CAS transactions |
| **Tier 3: `SailwindCoop.Server.Contracts` (API v1) / `ISailwindServerPlugin` (legacy)** | `.NET 10` Dedicated Server only | Zero host coupling (`SailwindCoop.Server.Contracts.dll`) in isolated collectible `AssemblyLoadContext` | Authoritative MMO/server logic, custom ports/berths, panel extensions, custom admin commands, typed RPC, event-driven anti-cheat & economy hooks (starter template: [`Tools/ServerPluginTemplate/`](../Tools/ServerPluginTemplate/README.md)) |

---

## 2. Mod Registration & Compatibility Policies

Use a hard dependency for the typed example below. Call `CoopModApi.RegisterMod(ModRegistrationSpec)` once before joining a session. For an optional dependency, use the [source bridge starter](../Tools/ModApiSdk/ClientStarter/SailwindModStarter.cs).

```csharp
using BepInEx;
using SailwindCoop.ModApi;
using SailwindCoop.Net;

[BepInPlugin("com.example.myboatmod", "My Boat Mod", "1.2.0")]
[BepInDependency("com.sailwind.coop", BepInDependency.DependencyFlags.HardDependency)]
public sealed class MyBoatModPlugin : BaseUnityPlugin
{
    private ICoopModHandle _handle;

    private void Awake()
    {
        _handle = CoopModApi.RegisterMod(new ModRegistrationSpec
        {
            ModGuid = "com.example.myboatmod",   // 3..96 chars [a-zA-Z0-9._-], no leading/trailing '.', not com.sailwind.coop[. *]
            DisplayName = "My Boat Mod",
            ModVersion = "1.2.0",
            SchemaVersion = 1,                    // >= 1; bump when wire payload or state schema breaks compatibility
            Requirement = ModRequirementPolicy.SessionSymmetric,
            ConfigFingerprint = CoopModApi.ComputeConfigFingerprint("difficulty=hard", "enableFeature=true"),
            PrefabFingerprint = 0u,               // auto-updated by RegisterCustomPrefabs, or set manually
            Flags = 0u,                           // reserved mod metadata/capability flags
        });
    }
}
```

> **Dedicated mod policy:** Vittles and Player Home are no longer on the built-in rejection list. Terra Incognita, Scrambled Seas and Ship Shuffle remain on that list for their built-in paths; a mod registered as self-synchronizing uses its own path instead. Being admitted is not proof that every interaction is supported. Server inventory/config pinning still applies (including `EnforceSimulationConfigs`, `ClientConfigsDirectory`, and `AutoRequireSharedClientMods`). For gameplay-affecting settings, compute a deterministic `ConfigFingerprint` using `CoopModApi.ComputeConfigFingerprint` or `CoopModBridge.ComputeConfigFingerprint`. See [the open-world sample](../Tools/ModApiSamples/OpenWorldSample/README.md) for registering self-sync, checking world status and binding scoped state; do not infer support for money/item operations from the scope capability.

> **Registration Limits (`ModIdHasher.IsValidModGuid` & `ModApiRuntime`):** `ModGuid` must be `3..96` trimmed characters from `[a-zA-Z0-9._-]`, cannot start or end with `.`, and cannot equal `"com.sailwind.coop"` or start with `"com.sailwind.coop."` (case-insensitive). Each client can register at most `64` mods (`HelloExtMsg.MaxClientModApis`), and `SchemaVersion` must be `>= 1`. `PrefabFingerprint` tracks custom item tables (automatically updated by `RegisterCustomPrefabs`), and `Flags` carries optional `uint` mod metadata flags.

### `ModRequirementPolicy`

| Policy | Handshake Behavior |
|---|---|
| `ClientOptional` (`0`) | Joining clients do not need the mod installed. Packets with schema-match flags are routed only to compatible peers (`handle.HasActiveRemotePeer`, `handle.IsPeerCompatible(netId)`). Ideal for client HUDs, visual tweaks, optional audio. |
| `SessionSymmetric` (`1`) | Active players in the session/cohort must match (`ModGuid`, `Requirement`, `SchemaVersion`, `ConfigFingerprint`, `PrefabFingerprint`). In dedicated worlds, requirements reset cleanly if all peers leave and a new cohort starts. |
| `WorldCritical` (`2`) | Pinned into the world's `SMC3` compatibility record on first join (Dedicated Server) and enforced symmetrically on every future Dedicated join. Even joining clients cannot add a *new* `WorldCritical` mod once a world was pinned without it. Ideal for mods adding persistent `ShipItem` prefabs or world-altering simulation state. |

### `ModId` Derivation & Collision Guard
`ModIdHasher.ComputeModId(modGuid)` normalizes the GUID (`Trim().ToLowerInvariant()`) and hashes via `Crc32` (remapping `0` to `1`). The Dedicated server (`ServerModCompatCoordinator`) verifies `ModGuid` <-> `ModId` and reject sessions on hash collision.

---

## 3. Session Topology, Bubbles & Authority (`IModAuthorityView`)

For an opt-in Dedicated endpoint that fastens or releases an existing deck item, use the [vessel item fixture capability](mod-api/VESSEL-ITEM-FIXTURES.md). Its scope is checked again by the server and is not an NPC authority lease.

Use `handle.Authority` to decide whether your mod can simulate a boat or update an item. WorldServer can assign different simulation leaders in different archipelagos.

- `LocalNetId` is the network session ID, or zero without an assignment. `LocalPlayerId` identifies the network character during an active connection and the local profile in Solo. Returning to Solo restores the profile ID even if the network key remains cached.
- `IsWorldAuthority` is true in Solo. WorldServer owns persistent state for every network client, including the player running a local server. A missing assignment during join or reconnect grants no Solo permissions.
- `IsBubbleLeader` is true in Solo or for the elected simulation leader of the local spatial bubble after catch-up.
- `GameDay`, `TimeOfDay`, `IsWorldPaused`: calendar and pause state exposed on `IModAuthorityView` (and `CoopModBridge.GetGameCalendar`); time of day is local solar time.
- For durable game-hour durations, use the optional `CoopModBridge.TryGetSharedGameHours(out hours)`. It reads the same confirmed global WorldServer calendar as bound state, not the local sun or the millisecond network clock. It returns false/zero before a published join has a sample, in Solo, or on an older runtime. Backwards corrections do not re-add elapsed time; a new session starts with no sample.
- `SimulatesBoat(ushort boatIndex)`: **the canonical physics gate**. Returns `true` in Solo or on the bubble leader currently assigned to `boatIndex`. Always `false` for slaved/puppet hulls.
- `CanControlItem(uint itemId)`: returns `true` when the local client holds authority/ownership over the item.

### Additional Lifecycle Events (`ApiVersion 1` / `BridgeApiVersion 1`)
- `BubbleAuthorityChanged(ModBubbleAuthorityChangedContext)`: fires on Dedicated bubble re-assignment, epoch advance, or leader failover/demotion (`BubbleId`, `BubbleEpoch`, `LeaderNetId`, `IsBubbleLeader`, `WasBubbleLeader`, `Reason`).
- `PeerJoinedSession(uint netId)` / `PeerLeftSession(uint netId)`: fires when remote peers enter or leave the session directory (`SystemPeerDirectory`).
- `PeerJoinedBubble(uint netId)` / `PeerLeftBubble(uint netId)`: fires when remote peers enter or leave your active spatial bubble.
- `ItemRegistered(uint itemId, int prefabIndex, GameObject go)` / `ItemDespawned(uint itemId)`: fires when `ItemSync` tracks or removes a networked item.
- `Scope.Player` (`ModVisibility.OwnerOnly`) baseline keys are delivered before `SessionStarted` is emitted, so reading own player state inside `SessionStarted` is always hydrated.

### Discovering existing players and items

Join events report changes. A player already in your bubble when you join may never generate a join event for you. Subscribe before joining, then seed local caches in `SessionStarted`. The [source bridge starter](../Tools/ModApiSdk/ClientStarter/SailwindModStarter.cs) works with older runtimes too.

```csharp
// Inside SessionStarted, on the Unity thread. Example for Lantern Crate boxes.
if (CoopModBridge.HasEntityDiscovery)
{
    foreach (uint id in bridge.GetTrackedItemIds(24570))
    {
        GameObject box;
        if (bridge.TryGetItem(id, out box)) AttachOnce(id, box);
    }
    foreach (uint peer in bridge.GetBubblePeerNetIds())
    {
        Guid player;
        if (bridge.IsPeerCompatible(peer) && bridge.TryGetPlayerId(peer, out player))
            RememberPeer(peer, player);
    }
}
```

`AttachOnce` and `RememberPeer` are your mod's own handlers. Reuse them for new arrivals. If a peer's GUID is missing, retry on `PeerJoinedSession`. Key temporary routing by NetId and saved player state by GUID. Clear temporary associations on departure and `SessionEnded`. Queued events may overlap snapshots, so update by ID and tolerate duplicates.

The typed equivalent is `handle.Entities as IModEntityDiscovery` on clients with the new SDK. The interface is separate to preserve existing implementations of `IModEntityService`. Use the source bridge for an optional dependency on earlier Co-op DLLs. These queries return sorted copies and confer no authority. Item queries cover the local projection only. Never infer destruction from absence or rescan every frame. See [entity discovery](mod-api/03-ENTITIES-COORDINATES-AND-CLIENT-SDK.md#entity-discovery).

### Session Lifecycle & Tick Order
In `CoopBehaviour`:
1. `Dedicated.PollAndTick()` decodes incoming messages inside the receive batch and queues mod packets and state changes for dispatch.
2. Inside `BuildSteps()` right at `SyncStep("ModApi.Tick")`:
   - Queued callbacks (`SessionStarted`, inbound packets, `StateChanged`, `VesselPrewarmed`, `VesselSimulationAcquired`, `VesselSimulationReleased`) drain in order.
   - Subscribed mods receive local vessel body changes before state bindings tick. An acquisition callback may precede the local body's arrival.
   - Then `NetworkTick(dt)` fires after `Boats`, `Env`, `Players`, `Items`, and built-in compat adapters have already updated all vessel and item transforms for the frame (runs whenever the active session loop steps, including during reconnect waits).
3. In `AvatarSnapshotSender.LateUpdate()`:
   - `NetworkLateTick(dt)` runs after `playerObserver` mirroring completes, and **only** executes while `IsMultiplayerConnected && !ClientAwaitingWorldSync` (unlike `NetworkTick`).
4. Every mod handler and `NetworkTick` / `NetworkLateTick` subscriber executes under `ModFaultTracker` (circuit breaker: `> 50` unhandled exceptions in `5 s` mutes the faulted mod for the rest of the session without crashing `SailwindCoop` or other mods).

During connection, catch-up or reconnect, `Topology` can report `Offline` while a network world is pending. Use `GetSessionCapabilities` and check `CanRunSolo` before running Solo logic. A provisional `Playing` state during replay does not start the Mod API session. Pending sessions suppress local packet loopback and ignore immediate writes. The bridge returns `false` from `SetState`, and transactions receive a single `Rejected` receipt when a callback is supplied.

### Bubble Acquisition, `ElapsedGameHours`, and `AcquireVesselLink`

Outside a started session, `AcquireVesselLink` returns `null` (bridge token `0`). Request a new link after `SessionStarted`.
- `VesselPrewarmed`: fired when another ship approaches within `2400 m`; `ModStateBaseline(BubblePrewarm)` has already populated `State` before this event.
- `VesselSimulationAcquired`: fired after `BubbleAssign` and `ModStateBaseline` (`WorldJoin`, `VesselHandover`, or `Failover`). Inspect `ctx.ElapsedGameHours` and `ctx.ElapsedRealSeconds` to advance simulation timers (growth, spoilage, weathering) across offline/parked periods when a vessel wakes from `Parked`.
- `VesselSimulationReleased`: fired when a vessel leaves local simulation (handover, split, unload).
- **Dynamic Cluster Link (`IModBubbleService`):** Calling `handle.Bubbles.AcquireVesselLink(boatA, boatB, "towing", ttlSeconds: 15f)` holds two ships in the same bubble even past `1350 m` until `.Dispose()` or server TTL expiry on crash (`ttlSeconds` clamped to `1..30 s`, auto-renewed while active; max `16` active leases per peer; caller must be the **bubble leader** actively simulating at least one of the two vessels with both vessels within simulated or prewarmed range `<= 2400 m`).

---

## 4. Custom Networking (`IModNetChannel`)

| Method / Wire Type | Channel & Reliability | Max Payload | Notes |
|---|---|---|---|
| `SendToWorldServer` (`223`) | `ReliableOrdered` | `16 384 B` | Delivered to a `.NET 10` server plugin (`IModNetworkService.RegisterEndpoint` / `RegisterRpcHandler` in `SailwindCoop.Server.Contracts` API v1 or legacy `RegisterModEndpoint`). Clients can check `handle.HasServerEndpoint` and `handle.ServerEndpointSchemaVersion` to detect whether the connected dedicated server hosts a matching companion plugin. |
| `SendToBubbleLeader` (`223`/`224`) | `Reliable` or `Unreliable` | `16 KB` / `900 B` | Forwarded to the bubble leader simulating the sender's bubble. Delivered locally in Solo or when the sender leads the bubble. |
| `BroadcastToBubbleMembers` (`223`/`224`) | `Reliable` or `Unreliable` | `16 KB` / `900 B` | **Leader-only** (`IsBubbleLeader`; packets from non-leaders are dropped). Relayed within current `BubbleId`; set `includeSelf: true` to loopback locally as well. |
| `BroadcastToSessionPeers` (`223`/`224`) | `Reliable` or `Unreliable` | `16 KB` / `900 B` | Relayed to every compatible peer across all bubbles; set `includeSelf: true` to include the sender. |
| `BroadcastToBoatSimulators` (`223`/`224`) | `Reliable` or `Unreliable` | `16 KB` / `900 B` | Targeted to `boatIndex` (`ScopeRef = boatIndex`): fans out to bubble members when sent by the bubble leader, and delivers **only to the bubble leader** when sent by a non-leader member. |
| `SendToPlayer` (`223`/`224`) | `Reliable` or `Unreliable` | `16 KB` / `900 B` | Direct unicast (`targetNetId`). |
| `BroadcastNearbyUnreliable` (`224`) | **`Unreliable` ONLY** | `900 B` | `ModPacketUnreliable` (`224`) never upgrades to `ReliableOrdered`. Clamps `maxRangeMeters` to `1..4000 m`. Reliable `ToNearbyPeers` is rejected at the wire/router level. |
| `SendRpcToServer` / `SendRpcToBubbleLeader` / `RegisterRpcHandler` (`223`) | `ReliableOrdered` | `16 379 B` | Built-in correlated request/response RPC (`[0x01/0x02][uint32 corrId LE][payload]`), wire-compatible with server plugin `IModNetworkService.RegisterRpcHandler` and `SendRpcRequest`. Timeouts (`100..60000 ms`) and session teardown invoke `onResponse(null)`. |

> **Security & Rate Limits:** `WorldServer` always overwrites `PeerNetId` with the authenticated sender's real `NetId`, validates `BubbleEpoch` when set, and enforces both **per-`(Peer, ModId)`** token buckets (`30 pkt/s`, `128 KB/s` reliable; `60 pkt/s`, `36 KB/s` unreliable) and **per-peer** aggregate token buckets (`180 pkt/s` total unreliable across all mods, `20 write/s` state writes, `140 frames/s` & `540 KB/s` media streams).

---

## 5. Persistent Replicated State Store (`IModStateClient`)

Instead of writing manual `Resync` baselines and save patches, mods can store keys (`keyId`, `byte[] <= 8192 B`) in five server-backed scopes (`BulkStateChannel`):

| Scope | Entity Key | Persistence & Lifecycle |
|---|---|---|
| `Global` (`0`) | *(none)* | World-wide key. Persists in `SMA1` sidecar across server restarts. |
| `Vessel` (`1`) | `boatIndex` (mapped on server to durable `VesselId`) | Survives reconnects/restarts; tracks `LastParkedAtGameHours` so wake delivers `ElapsedGameHours`; pruned when vessel is permanently deleted. |
| `Item` (`2`) | `itemId` | Synced with item lifecycle; pruned automatically when `ItemRecord` transitions to `Tombstone`. |
| `Player` (`3`) | `playerId` (`Guid`) | Per-player data. Supports `ModVisibility.OwnerOnly` so other peers never even receive private player keys. |
| `Scene` (`4`) | `sceneKey` (`string <= 64 chars`) | Port/dock/island keys (`"alankh_port"`). |

### Write Policies & Visibility
- `ModVisibility`: `Public` (`0`), `OwnerOnly` (`1`), `BubbleOnly` (`2`, delivered only to peers sharing the bubble with the vessel or the item's containing `VesselId`).
- Immediate helpers use `ModStateWriteMode.UpsertImmediate` (passing `value: null` deletes the key):
  - `SetVesselState(boatIndex, keyId, value, vis = ModVisibility.Public)` — enforces `ModWritePolicy.BubbleLeaderOnly` (`Public` visibility by default).
  - `SetItemState(itemId, keyId, value, vis = ModVisibility.Public)` — enforces `ModWritePolicy.BubbleLeaderOnly` (`Public` visibility by default).
  - `SetPlayerState(playerId, keyId, value, vis = ModVisibility.OwnerOnly)` — enforces `ModWritePolicy.EntityOwnerOnly` (`OwnerOnly` visibility by default).
- Critical state (global world flags, port/scene state, unlocks, durable cargo metadata, currency-linked state) uses `SubmitTransaction(build, onReceipt)` or the saved-key recovery methods (`ModStateWriteMode.DurableWalTransaction` -> `WalOpKind.ModStateTransaction = 18`):
  - `ModStateTransactionBuilder` provides `PutGlobal`, `PutScene` (default `AnyAuthenticatedPeer`), `PutVessel`, `PutItem`, `PutPlayer`, `Delete`, and `PutCas` (`ModWritePolicy.TransactionalCasOnly` across any scope).
  - Atomic multi-op batch (up to `16` ops per transaction).
  - Supports optimistic concurrency (`expectedRevision`) returning `OperationReceiptStatus.Conflict` without partial commits.
  - **Saved-key idempotency & read-only status recovery (`SubmitTransactionWithKey` / `CoopModBridge.SubmitMultiCasWithKey`, `QueryTransactionStatus`, `IsTransactionUncertain`, `AcknowledgeUncertainTransaction`):**
    - Persist a non-empty `ClientRequestGuid` and its canonical parameters **before** calling `SubmitTransactionWithKey`. On WorldServer, each committed receipt stores an `MTM1` metadata footer binding `(ModId, SHA-256 canonical request hash)` through WAL replay and checkpoints. Reusing the same `ClientRequestGuid` with different parameters or from a different mod returns `OperationReceiptStatus.Conflict` without mutating state.
    - Calling `SubmitTransaction` (without a saved key) still creates a **new** `ClientRequestGuid` per call; a timeout or disconnect never proves a transaction failed.
    - When a saved-key transaction times out or disconnects without a receipt, `ModApiRuntime` reports `OperationReceiptStatus.UnknownOrArchived` (`4`), marks the key uncertain (`IsTransactionUncertain(key) == true`, scoped to the current `WorldId`), and blocks automatic re-submission across reconnects (`OperationReceiptStatus.Pending = 5` while already in flight).
    - After reconnect, call `QueryTransactionStatus(key, onStatus)` (read-only 0-op `DurableWalTransaction`, zero WAL/state mutation) to recover `DuplicateCached` (exact `OperationId` + `Revisions[]`) or `UnknownOrArchived`. Only definitive `Applied`/`DuplicateCached` clears an active uncertain fence on a status query; transient `Rejected`/rate-limit replies leave the fence armed. Call `AcknowledgeUncertainTransaction(key)` only after reconciling authoritative state.
    - Check `if (CoopModBridge.IsCoopLoaded && !CoopModBridge.HasSavedKeyTransactions)` when using the zero-dependency Tier 1 bridge (`HasSavedKeyTransactions` is `false` when `SailwindCoop.dll` is absent, while standalone Solo still supports saved-key transactions locally). Scope persisted intent files per world/profile. See [`Tools/ModApiSamples/SavedKeyTransactionSample/`](../Tools/ModApiSamples/SavedKeyTransactionSample/README.md).
    - **Atomicity boundary:** A mod-state CAS does **not** atomically debit the game's vanilla wallet or grant a vanilla `ShipItem`. Use a world operation (below), `WorldContent` or a Dedicated `.NET 10` server plugin for vanilla economy/item coupling.
  - Private, unregistered M7 fixtures rehearse explicit Prepare/Confirm and status-only recovery for vanilla economy coupling (`AtomicModCompassPurchase`). No public vanilla-purchase endpoint is enabled yet.
  - Quotas: up to `65536` total entries (`MaxEntriesTotal`), `64` keys per `(ModId, Entity)`, `2 MB` per `ModId` (configurable via `ModApiMaxBytesPerMod`), `15 MB` total across all mods (`ModApiMaxTotalBytes`, safely inside `WorldDatabase`'s `16 MB` sidecar ceiling).

### Reading confirmed state

To inspect a live integration, open **F8 → Settings → Mods → Show Mod API**. See [Reading the in-game Mod API panel](../Tools/ModApiSdk/README-SDK-PACKAGE.md#reading-the-in-game-mod-api-panel) for the distinction between declared bindings, observed authority, outstanding operations and confirmed refusals.

A bound value may be your own write that the server has not stored yet. When that difference matters, as for a counter, open `CoopModBridge.OpenConfirmedBindingView(modGuid, scope, keyId)` after `SessionStarted`, on a key registered with `BindStateAfterWriteClock`. Check `HasConfirmedBindingView` first.

- The view returns **null** when it cannot answer. Otherwise it returns the payload last received from the server (null: none has been seen) and a flag that tells whether a write of yours is still on its way. "None has been seen" is not proof that there is none, so keep the expected revision on the first write.
- It gives no write permission and never saves. Open it again after a session change or a new registration.
- `StateKey.Vessel` holds the current **boat index**, not a permanent ship ID. If a record is about one ship, store the UUID from `TryGetVesselId` inside it and compare it on every read and before every save.

### Paid actions and lost answers

`IModWorldOperations` (`CoopModBridge.WorldOperation`) takes items, creates items, charges money and writes mod state as one step: all of it happens or none of it. No group and no leader has to be near the buyer; each operation is checked by the WorldServer.

The answer can get lost, or the game can close before it arrives. To never charge twice and never lose a purchase:

1. Save the request ID **and the terms** before sending. Keep the file separate for each world and player: the same ID means nothing in another world. If it cannot be saved, do not send.
2. After `UnknownOrArchived`, a disconnect or a restart, call `QueryStatus(id)` (`QueryWorldOperation`). It only reads.
3. If there is still no receipt, call `Retry(id, sameTerms)` (`RetryWorldOperation`; check `HasWorldOperationRetry`). The server applies one ID at most once, so a first request that did arrive is answered with its original receipt and its original item IDs.
4. `Applied`, `DuplicateCached`, `Rejected` and `Conflict` are final for that ID. Use the result first (for example the created item IDs) and remove the saved entry after that. If the game closes in between, the same result comes once more, so your code must recognise an ID it has already handled. A new attempt is a new decision of the player and a new ID.
5. Wait longer before each repeat. A paused world refuses without a receipt, and a new ID for every attempt would use up the limit on open requests (128 for each mod) or fill the server's permanent history, which all mods share.

`Submit` refuses an ID it has already seen. `Retry` refuses terms that differ from those this game process sent before. If the server already has a receipt for the ID under other terms, the result is `UnknownOrArchived` with `IsKeyConflict` (`IsWorldOperationKeyConflict(status, message)`): nothing was charged by this offer, so go back to step 2. This is also what a repeat with **bound state** gets after a restart when the first request did arrive, because bound state carries the time of the offer.

An input item that is already gone does not stop a repeat, since the first request may have taken it. It does stop a new operation. Save shore positions as real positions (`ToRealPos`), not local ones: the origin is different after a restart. The way back through local coordinates rounds a little differently each time; `Retry` treats a difference of up to 5 cm as the same place and sends the first exact position.

[`SavedWorldActions.cs`](../Tools/ModApiSamples/OpenWorldSample/SavedWorldActions.cs) in the open-world sample does all of this for a place purchase and a one-to-two item exchange; [`SavedActionsFile.cs`](../Tools/ModApiSamples/OpenWorldSample/SavedActionsFile.cs) keeps the notes on the disk.

---

## 6. Solving Sailwind Engine Pitfalls

1. **Floating Origin (`IModCoordService`):** `FloatingOriginManager` shifts world coordinates continuously as players sail. Never send raw `transform.position` over the wire!
   - Use `handle.Coords.ToReal(localPos)` / `handle.Coords.ToLocal(realPos)` for world positions.
   - On deck, use `bridge.TryToBoatLocal(...)` and `bridge.TryToBoatWorld(...)`. Skip a failed conversion. Typed callers should discard a `handle.Coords.ToBoatLocal(...)` result with `BoatIndex == ushort.MaxValue`.
   - Use `handle.Coords.CreateInterpolator(ModTransformSpace.BoatLocal, 0.10f)` for smooth `100 ms` buffered interpolation (`NetTransform`).
2. **Dual-Transform `ShipItem` (`IModEntityService.TrySetItemPoseSafe`):** Every Sailwind `ShipItem` maintains both visual `ShipItem.transform` (under `currentActualBoat`) and physics proxy `ItemRigidbody.transform` (under `currentWalkCol`). Always call `TrySetItemPoseSafe(itemId, worldPos, worldRot, kinematic)` rather than setting `item.transform.position` directly.
3. **Player Render Body & Layers (`GetLocalPlayerRenderBody`, `TryGetPlayer`):** `playerController` sits at an offset (~250 units) from visible `playerObserver`. Always attach third-person visuals to `GetLocalPlayerRenderBody()` and check `ModPlayerInfo.RenderLayer`.
4. **Custom Item Prefabs (`RegisterCustomPrefabs` / `RegisterConsumables`):** Register at any time before joining (`Plugin.Awake()`, a `PrefabsDirectory.Start` prefix/postfix, or scene load) — `SailwindCoop` owns the `PrefabsDirectory.Start` lifecycle hook, binds pending templates once `PrefabsDirectory.instance` and `shipItems` are populated, and automatically rebinds surviving `DontDestroyOnLoad` templates across scene reloads. Mods do not need `Update()` polling or duplicate prefix/postfix patches. The legacy native catalog binds every numeric `SaveablePrefab.prefabIndex` to a unique stable prefab name and concrete `ShipItem` component type. Registration order does not matter. A duplicate key/ID, another owner's slot, a conflicting native/auxiliary binding or an invalid item rejects the entire batch atomically (including deferred conflicts when `PrefabsDirectory.Start` runs). The primitive bridge returns `false`; the typed API throws. A required catalog must still be live in the current `PrefabsDirectory.instance` and confirmed by the server before projection (unbound or destroyed templates fail closed at handshake). When a Solo slot actually contains one of a registered legacy package's IDs, its new world's `RequiredModGuids` includes `guid@native-map-v1:xxxxxxxx:registeredVersion`; this pins the exact map even before the first client joins. A merely installed optional mod does not create that requirement; unknown native IDs are not guessed. The regular `guid@version` form keeps its normal plugin-version meaning. The server separately witnesses new pins after a bilateral SDK capability handshake; the private witness is not part of the ordinary inventory or a wire-format bump. Historical nonzero generic prefab pins without that witness cannot certify an ID mapping, even if a plugin had set today’s proof bits in its old public flags. Back up the stopped world, verify or migrate every persisted numeric ID on a copy, then explicitly release/re-establish the old pin. Simply relaunching as the Embedded owner never approves a different mapping.

---

## 7. Non-Executable Media Streams (`IModStreamService`, `MsgType 228`)

For custom paintings, chart overlays, or audio clips (`<= 1 MB`, `8 KB` chunks):
- `SendMediaStream(uint targetNetId, ModMediaKind mediaKind, byte[] data)`: pass `targetNetId = 0u` to broadcast to compatible peers in your bubble or `targetNetId > 0u` to unicast to one peer. Returns a local `streamId` (`0u` if invalid or `Offline`). Call `AbortStream(streamId)` to cancel an active stream, and `RegisterStreamHandler(mediaKind, handler)` to receive completed payloads. Router allows at most `2` concurrent inbound streams per peer (`MaxInboundStreamsPerPeer`).
- Allowed `ModMediaKind`: `Png` (`1`), `Jpeg` (`2`), `Webp` (`3`), `OggVorbis` (`4`), `Utf8Json` (`5`), `RawNonExec` (`6`).
- On `Begin` and completion, sender, router (`ModApiRouter`), and receiver verify magic signatures (`PNG`/`JPEG`/`WebP`/`OggS`) or `Utf8Json` (no NUL bytes, strict UTF-8, starts with `{` or `[`), and **unconditionally abort** executable headers (`MZ`, `ELF`, Mach-O) and archive containers (`PK\x03\x04`, `Rar!`, `7z`, `GZip`, `XZ`, `BZ2`, `Zstd`, Unix `ar` `!<arch>`, `TAR`).
- Incremental SHA-256 verification runs across the stream before `Action<ModStreamReceivedContext>` is invoked in memory.

---

## 8. Dedicated `.NET 10` Server Plugins (`SailwindCoop.Server.Contracts`, API v1)

Create a `.NET 10` library (`<TargetFramework>net10.0</TargetFramework>`) referencing **`SailwindCoop.Server.Contracts.dll`** (`<Private>false</Private>`). Inherit from `ServerPluginBase` or implement `IServerPlugin`. Set `ApiVersion` to `PluginMetadata.CurrentApiVersion` (currently 1). See the [server starter template](../Tools/ServerPluginTemplate/README.md).

### Deployment & Fail-Closed Permissions (`<Plugin>.plugin.json`)
- Place the compiled `<Plugin>.dll` alongside a companion **`<Plugin>.plugin.json`** manifest inside `server_plugins/` (configured by `ServerPluginsDirectory`, default `"server_plugins"`, confined strictly inside the server root without symlinks/UNC paths, enabled via `"EnableServerPlugins": true`).
- **Permissions (Contracts v1):** Server plugins are disabled by default. When enabled, grants start from `Metadata.RequestedPermissions` and are intersected with any optional `<Plugin>.plugin.json` cap and the applicable `ServerPluginPermissions` cap (per GUID, or the wildcard fallback). A present but invalid, unreadable or symlinked manifest rejects the plugin. The default configuration filename is `server.config.json`; `--config` selects an explicit path.
- `ServerPluginLoader` isolates each plugin inside a collectible `AssemblyLoadContext` (`PluginLoadContext`), sharing only `SailwindCoop.Server.Contracts`.

### `IPluginContext` Services (API v1)
- `World` (`IWorldQueryService`): `CurrentServerTick`, `GameDay`, `TimeOfDay`, `WorldId`, `IsPaused`, `StartRegion`, `EconomyRevision`, `IsSingleCrewMode`, `GetOnlinePeers()`, `TryGetPeerByNetId`, `GetVessels()`, `GetPlayers(includeOffline)`, `GetActiveBubbles()`, `GetEconomySnapshot()`, `GetItems(includeTombstones)`, `TryGetItem`, `GetNearbyItems`, `TryGetVesselOwnerCrew`, `IsPlayerInVesselCrew`.
- `Events` (`IServerEventBus`): subscribe to lifecycle, validation, and post-commit events (`PeerAuthenticatingEvent`, `PeerJoinedEvent`, `PeerLeftEvent`, `EconomyOpValidatingEvent`, `EconomyOpCommittedEvent`, `ItemOpValidatingEvent`, `ItemSpawnedEvent`, `ItemDespawnedEvent`, `ItemTransferredEvent`, `ModStateWriteValidatingEvent`, `ModPacketRelayValidatingEvent`, `PlayerCrewChangedEvent`, `VesselSpawnPlanningEvent`, `VesselActionValidatingEvent`, `VesselLifecycleEvent`, `CrewActionValidatingEvent`, `SleepWarpValidatingEvent`, `SleepWarpCompletedEvent`, `WorldDayChangedEvent`, `WorldPausedChangedEvent`, `BubbleTopologyChangedEvent`, `CheckpointWrittenEvent`). Validation events carry `PluginHookVerdict` (`Allow()` / `Deny(reason, notifyPlayer)`).
  - `SleepWarpValidatingEvent`: `RequestedMultiplier` remains 4 at sea and 144 for a stationary time skip for existing v1 plugins; it identifies the request kind, not the current adaptive rate. `MaxAllowedMultiplier` starts at the configured maximum sea rate (default 16) or 144 for a time skip. To limit shared sleep, lower that ceiling (e.g. to 4 at sea to retain the old speed, or to 1 to suppress acceleration); the chosen rate may be lower due to adaptive pacing and safety caps. Sea sleep accelerates the clock and the bubble leader's sailing physics. A stationary time skip only accelerates the clock, including when a plugin limits it to 4 or below.
- `ModNet` (`IModNetworkService`): `ComputeModId`, `RegisterEndpoint`, `SendToPeer`, `Broadcast`, `RegisterRpcHandler`, `SendRpcRequest` (5-byte `[0x01/0x02][corrId][body]` envelope interoperable with client `SendRpcToServer`), and `HasCompatibleClient(peerNetId, modId, minSchemaVersion)`. Reserved system/consumable message IDs (`0xFB10`, `0xFB11`) and system `ModId`s are blocked. The World Operations IDs (`0xFB12`, `0xFB13`) are reserved only for a mod and peer that negotiated World Operations. Legacy peers can still exchange ordinary packets with those IDs.
- `State` (`IModStateService`): `TryGetGlobal`/`Vessel`/`Item`/`Player`/`Scene`, `EnumerateKeys(modId, scope?)`, `TryWriteState(...)` (WAL-durable when `persistent: true`, blocks `0x53574550`), and `SubmitTransaction(modId, ops, out newRevisions, out error)` for atomic multi-key CAS + WAL mutations with delta broadcast.
- `Ports` (`IPortCatalogContract`), `Economy` (`IEconomyMutationService`), `Items` (`IItemMutationService`), `Vessels` (`IVesselMutationService`), `Control` (`IWorldControlService`), `Moderation` (`IModerationService`), `Commands` (`ICommandRegistry`), `Panel` (`IPanelExtensionContract`), `Scheduler` (`ISchedulerContract`), `Storage` (`IPluginStorageService` confined to `<worldDir>/plugin_data/<guid>/`), and `Services` (`IPluginServiceRegistry` for typed plugin services). Each external plugin DLL has its own collectible load context: a typed `TryGet<T>` requires the identical CLR type, not just an interface with the same name. Put cooperating entry types in the same plugin DLL or use deliberately shared host contract interfaces; independently shipped plugins can otherwise coordinate using supported network/state interfaces. Required dependents are stopped in reverse dependency order when a provider is suspended (optional dependents are unaffected). `OnStop` is attempted once, including partial load/start failures; cleanup must tolerate partial initialization.
- **World Content & Catalog Overrides:** Custom items/ships/berths on Dedicated servers can be declared via `WorldContent` (`DeclareWorldContentAuto` + `world-content.json`) or operator `*.override.json` files (`items-catalog.override.json`, `vessels-catalog.override.json`, `port-berths.override.json`).
- **Bundled Server Plugin (`server_plugins/SailwindWorldMap.ServerPlugin.dll`):** ships out of the box on API v1 (`SailwindCoop.Server.Contracts`) and exports on-demand `atlas.json`, `positions.json`, `economy.json`, and `tracks.json` for the companion web management panel while sleeping at zero idle I/O when `viewer.lease` is inactive.
- Repeated exceptions (`> 50` within `5 s` in `PluginFaultGuard`) automatically suspend the offending plugin and unregister its endpoints without taking down the server.
- Built-in server console / admin commands:
  - `plugins` / `plugins list`
  - `modapi` / `modapi status`
  - `modapi prune <ModGuid|0xModId>` (WAL-durable prune + delete delta broadcast; requires admin auth)

*(Legacy `ISailwindServerPlugin` v1–v3 remains supported for existing assemblies via compatibility bridge, but all new server plugins should target `SailwindCoop.Server.Contracts` API v1.)*
