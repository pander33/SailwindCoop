# SailwindCoop Mod Network API Guide

`SailwindCoop.ModApi` (Protocol `134`, wire `MsgType 223..228`) gives third-party Sailwind mod authors a first-class, deterministic, topology-agnostic networking and persistent-state SDK across **Solo**, **Legacy P2P**, **Embedded Bubble Host**, and **Dedicated `SailwindCoop.Server` (`.NET 10`)** sessions.

Both client distributions of `SailwindCoop.dll` (**Full** and **Thunderstore**) expose the **exact same public `SailwindCoop.ModApi` API surface and wire protocol**. Only state, lifecycle events, and verified non-executable media streams travel over the network — mods are never transferred between peers.

> For wire packet layouts (`MsgType 223..228`), `ModStateStore` internals (`SMA1`, `WalOpKind 18`), and five complete C# cookbook recipes, see the [Mod Network API Specification (`docs/mod-api/`)](mod-api/README.md) and [Modder Cookbook](mod-api/05-MODDER-COOKBOOK-AND-COMPAT-MAPPING.md).

---

## 1. Architecture Overview

| Integration Tier | Target Runtime | Coupling | Best For |
|---|---|---|---|
| **Tier 1: [`Tools/ModApiSdk/CoopModBridge.cs`](../Tools/ModApiSdk/CoopModBridge.cs)** | Unity Mono (`net46`, C# 5.0+) | Zero DLL dependency (`Delegate.CreateDelegate`) | Gameplay & UI mods that must still run standalone when `SailwindCoop` is not installed |
| **Tier 2: `SailwindCoop.ModApi`** | Unity Mono (`net46`) | `<Reference>` (`<Private>false</Private>`) | Complex mods wanting typed writers/readers, `IModNetInterpolator`, multi-op WAL CAS transactions |
| **Tier 3: `ISailwindServerPlugin`** | `.NET 10` Dedicated Server only | Isolated collectible `AssemblyLoadContext` | Authoritative MMO/server logic, custom admin commands, anti-cheat hooks on `OnBeforeEconomyOp` / `OnBeforeItemOp` |

---

## 2. Mod Registration & Compatibility Policies

Mods call `CoopModApi.RegisterMod(ModRegistrationSpec)` once in `Awake()` or `Start()` (before joining a session):

```csharp
using SailwindCoop.ModApi;
using SailwindCoop.Net;

ICoopModHandle handle = CoopModApi.RegisterMod(new ModRegistrationSpec
{
    ModGuid = "com.example.myboatmod",   // 3..96 chars: [a-zA-Z0-9._-], cannot start with com.sailwind.coop
    DisplayName = "My Boat Mod",
    ModVersion = "1.2.0",
    SchemaVersion = 1,                    // bump when wire payload or state schema breaks compatibility
    Requirement = ModRequirementPolicy.SessionSymmetric,
    ConfigFingerprint = 0u,
});
```

### `ModRequirementPolicy`

| Policy | Handshake Behavior |
|---|---|
| `ClientOptional` (`0`) | Joining clients do not need the mod installed. Packets with schema-match flags are routed only to compatible peers (`handle.HasActiveRemotePeer`, `handle.IsPeerCompatible(netId)`). Ideal for client HUDs, visual tweaks, optional audio. |
| `SessionSymmetric` (`1`) | Active players in the session/cohort must match (`ModGuid`, `Requirement`, `SchemaVersion`, `ConfigFingerprint`, `PrefabFingerprint`). In dedicated worlds, requirements reset cleanly if all peers leave and a new cohort starts. |
| `WorldCritical` (`2`) | Pinned into the world's `SMC3` compatibility record on first join (Dedicated Server) and enforced symmetrically on every future join (P2P and Dedicated). Even joining clients cannot add a *new* `WorldCritical` mod once a world was pinned without it. Ideal for mods adding persistent `ShipItem` prefabs or world-altering simulation state. |

### `ModId` Derivation & Collision Guard
`ModIdHasher.ComputeModId(modGuid)` normalizes the GUID (`Trim().ToLowerInvariant()`) and hashes via `Crc32` (remapping `0` to `1`). Both P2P (`ModSync`) and Dedicated Server (`ServerModCompatCoordinator`) verify `ModGuid` <-> `ModId` and reject sessions on hash collision.

---

## 3. Session Topology, Bubbles & Authority (`IModAuthorityView`)

Use `handle.Authority` instead of hardcoding `Net.Role == Role.Host`! Under Multi-Bubble WorldServer, multiple bubble leaders run boat physics concurrently in different archipelagos:

- `LocalNetId` / `LocalPlayerId`: current session IDs (`1u` for P2P host, server-assigned IDs in Dedicated/Embedded).
- `IsWorldAuthority`: `true` only on P2P host or embedded-host owner. Always `false` on remote dedicated clients (world truth lives in `WorldServerHost`).
- `IsBubbleLeader`: `true` on P2P host or the elected simulation leader of the local spatial bubble (`~900..1350 m` clustering hysteresis).
- `SimulatesBoat(ushort boatIndex)`: **the canonical physics gate**. Returns `true` in Solo, on P2P host, or on the bubble leader currently assigned to `boatIndex`. Always `false` for slaved/puppet hulls.
- `CanControlItem(uint itemId)`: returns `true` when the local client holds authority/ownership over the item.

### Session Lifecycle & Tick Order
In `CoopBehaviour`:
1. Network decoding happens in `Net.PollEvents()` / `Dedicated.PollAndTick()`. Incoming mod packets and state deltas are queued/cached safely on decode.
2. Inside `BuildSteps()` right at `SyncStep("ModApi.Tick")`:
   - Queued callbacks (`SessionStarted`, inbound packets, `StateChanged`, `VesselPrewarmed`, `VesselSimulationAcquired`, `VesselSimulationReleased`) drain in order.
   - Then `NetworkTick(dt)` fires after `Boats`, `Env`, `Players`, `Items`, and built-in compat adapters have already updated all vessel and item transforms for the frame.
3. In `AvatarSnapshotSender.LateUpdate()`:
   - `NetworkLateTick(dt)` runs after `playerObserver` mirroring completes.
4. Every mod handler and `NetworkTick` / `NetworkLateTick` subscriber executes under `ModFaultTracker` (circuit breaker: `> 50` unhandled exceptions in `5 s` mutes the faulted mod for the rest of the session without crashing `SailwindCoop` or other mods).

### Bubble Acquisition, `ElapsedGameHours`, and `AcquireVesselLink`
- `VesselPrewarmed`: fired when another ship approaches within `2400 m`; `ModStateBaseline(BubblePrewarm)` has already populated `State` before this event.
- `VesselSimulationAcquired`: fired after `BubbleAssign` and `ModStateBaseline` (`WorldJoin`, `VesselHandover`, or `Failover`). Inspect `ctx.ElapsedGameHours` and `ctx.ElapsedRealSeconds` to advance simulation timers (growth, spoilage, weathering) across offline/parked periods when a vessel wakes from `Parked`.
- `VesselSimulationReleased`: fired when a vessel leaves local simulation (handover, split, unload).
- **Dynamic Cluster Link (`IModBubbleService`):** Calling `handle.Bubbles.AcquireVesselLink(boatA, boatB, "towing", ttlSeconds: 15f)` holds two ships in the same bubble even past `1350 m` until `.Dispose()` or server TTL expiry on crash.

---

## 4. Custom Networking (`IModNetChannel`)

| Method / Wire Type | Channel & Reliability | Max Payload | Notes |
|---|---|---|---|
| `SendToWorldServer` (`223`) | `ReliableOrdered` | `16 384 B` | Only delivered to a `.NET 10` `ISailwindServerPlugin` registering `RegisterModEndpoint` on `WorldServer`. |
| `SendToBubbleLeader` (`223`/`224`) | `Reliable` or `Unreliable` | `16 KB` / `900 B` | Forwarded only to the bubble leader simulating the sender's bubble. |
| `BroadcastToBubbleMembers` (`223`/`224`) | `Reliable` or `Unreliable` | `16 KB` / `900 B` | Relayed within current `BubbleId`. |
| `BroadcastToSessionPeers` (`223`/`224`) | `Reliable` or `Unreliable` | `16 KB` / `900 B` | Relayed to every compatible peer across all bubbles. |
| `BroadcastToBoatSimulators` (`223`/`224`) | `Reliable` or `Unreliable` | `16 KB` / `900 B` | Filtered to peers in the bubble containing `boatIndex` (`ScopeRef = boatIndex`). |
| `SendToPlayer` (`223`/`224`) | `Reliable` or `Unreliable` | `16 KB` / `900 B` | Direct unicast (`targetNetId`). |
| `BroadcastNearbyUnreliable` (`224`) | **`Unreliable` ONLY** | `900 B` | `ModPacketUnreliable` (`224`) never upgrades to `ReliableOrdered`. Reliable `ToNearbyPeers` is rejected at the wire/router level. |

> **Security:** `WorldServer` always overwrites `PeerNetId` with the authenticated sender's real `NetId`, validates `BubbleEpoch` when set, and enforces per-peer token buckets (`30 pkt/s`, `128 KB/s` reliable; `60 pkt/s`, `36 KB/s` unreliable).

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
- Immediate helpers (`SetVesselState`, `SetItemState`, `SetPlayerState`) use fast delta updates (`ModStateWriteMode.UpsertImmediate`).
- Critical state (unlocks, durable cargo metadata, currency-linked state) uses `SubmitTransaction(build, onReceipt)` (`ModStateWriteMode.DurableWalTransaction` -> `WalOpKind.ModStateTransaction = 18`):
  - Atomic multi-op batch (up to `16` ops per transaction).
  - Supports optimistic concurrency (`expectedRevision`) returning `OperationReceiptStatus.Conflict` without partial commits.
  - Idempotent on `ClientRequestGuid` retry (`OperationReceiptStatus.DuplicateCached`).
  - Quotas: up to `64` keys per `(ModId, Entity)`, `2 MB` per `ModId` (configurable via `ModApiMaxBytesPerMod`), `15 MB` total across all mods (`ModApiMaxTotalBytes`, safely inside `WorldDatabase`'s `16 MB` sidecar ceiling).

---

## 6. Solving Sailwind Engine Pitfalls

1. **Floating Origin (`IModCoordService`):** `FloatingOriginManager` shifts world coordinates continuously as players sail. Never send raw `transform.position` over the wire!
   - Use `handle.Coords.ToReal(localPos)` / `handle.Coords.ToLocal(realPos)` for world positions.
   - For objects riding on a ship deck, use `handle.Coords.ToBoatLocal(boatIndex, worldPos, worldRot)` and `handle.Coords.TryToBoatWorld(...)` (resolves via `BoatSync`'s hull body `Transform`, immune to origin shifts and hull wave bobbing).
   - Use `handle.Coords.CreateInterpolator(ModTransformSpace.BoatLocal, 0.10f)` for smooth `100 ms` buffered interpolation (`NetTransform`).
2. **Dual-Transform `ShipItem` (`IModEntityService.TrySetItemPoseSafe`):** Every Sailwind `ShipItem` maintains both visual `ShipItem.transform` (under `currentActualBoat`) and physics proxy `ItemRigidbody.transform` (under `currentWalkCol`). Always call `TrySetItemPoseSafe(itemId, worldPos, worldRot, kinematic)` rather than setting `item.transform.position` directly.
3. **Player Render Body & Layers (`GetLocalPlayerRenderBody`, `TryGetPlayer`):** `playerController` sits at an offset (~250 units) from visible `playerObserver`. Always attach third-person visuals to `GetLocalPlayerRenderBody()` and check `ModPlayerInfo.RenderLayer`.
4. **Custom Item Prefabs (`RegisterCustomPrefabs`):** Call `handle.Entities.RegisterCustomPrefabs(handle, prefabs)` during startup (after registering custom prefabs with `SaveLoadManager`). `ModApiRuntime` appends deterministic hashes into `SharedPrefabRegistry` and automatically updates your `ModRegistrationRecord.PrefabFingerprint` so mismatched prefab tables are caught at handshake!

---

## 7. Non-Executable Media Streams (`IModStreamService`, `MsgType 228`)

For custom paintings, chart overlays, or audio clips (`<= 1 MB`, `8 KB` chunks):
- Allowed `ModMediaKind`: `Png` (`1`), `Jpeg` (`2`), `Webp` (`3`), `OggVorbis` (`4`), `Utf8Json` (`5`), `RawNonExec` (`6`).
- On `Begin`, sender, router (`ModApiRouter`), and receiver all verify magic signatures (`PNG`/`JPEG`/`WebP`/`OggS` or valid JSON/text) and **unconditionally abort** executable headers (`MZ`, `ELF`, Mach-O) and archive containers (`PK\x03\x04`, `Rar!`, `7z`, `GZip`, `XZ`, `BZ2`, `Zstd`, `TAR`).
- Incremental SHA-256 verification runs across the stream before `Action<ModStreamReceivedContext>` is invoked in memory.

---

## 8. Dedicated `.NET 10` Server Plugins (`ISailwindServerPlugin`)

Create a `.NET 10` library (`<TargetFramework>net10.0</TargetFramework>`) referencing `SailwindCoop.Server.dll` (and `LiteNetLib.dll` if needed) with `<Private>false</Private>`:
- Compiled plugins live inside `server_plugins/` (configured by `ServerPluginsDirectory`, default `"server_plugins"`, confined strictly inside server root without symlinks/UNC paths, and enabled via `"EnableServerPlugins": true`).
- `ServerPluginLoader` isolates each `.dll` inside a collectible `AssemblyLoadContext` (`PluginLoadContext`), sharing host contract assemblies (`SailwindCoop.Server`, `LiteNetLib`).
- `ISailwindServerContext` exposes:
  - `RegisterModEndpoint(modGuid, schemaVersion, handler)` (`ModRoutingTarget.ToWorldServer`)
  - `State` (`IServerModStateAccessor` with `ServerPluginOnly` write privilege, triggering `FromServerPlugin` deltas to eligible clients)
  - `World` (`ISailwindServerWorldView` API v2: `GetPluginDataDirectory()` confined to `<worldDir>/plugin_data/<guid>/`, `GetVessels()`, `GetPlayers(includeOffline)`, `GetActiveBubbles()`, `GetEconomySnapshot()`, `EconomyRevision`, `IsPaused`, `StartRegion`)
  - `SendModPacketToPeer`, `BroadcastModPacket`, `GetOnlinePeers` (with `RealX`/`RealY`/`RealZ`), `TryGetPeerByNetId`, `TryGetVesselOwnerCrew`, `IsPlayerInVesselCrew`, `KickPeer`, `BanPlayer`, `LogInfo`, `LogWarning`
- Lifecycle & server-authoritative guard hooks:
  - `OnPeerAuthenticating`, `OnPeerJoined`, `OnPeerLeft`, `OnServerTick`, `OnConsoleOrAdminCommand`
  - `OnBeforeEconomyOp`, `OnBeforeItemOp`, `OnBeforeModStateWrite`, `OnBeforeModPacketRelay` -> return `ModHookVerdict.Deny("...", notifyPlayer: true)` to block griefing or enforce custom server rules.
  - Optional `ISailwindServerEconomyObserver.OnAfterEconomyOpCommitted(EconomyOpCommittedContext)` receives post-commit WAL economy operations (`TradeSale`, `ShopBuy`, `BoatPurchase`, `ShipyardRefit`, `MissionAccept`, `MissionDeliver`, `WalletTransfer`, `DiceSettle`).
- **Bundled Server Plugin (`server_plugins/SailwindWorldMap.ServerPlugin.dll`):** ships out of the box (`TargetServerPluginApiVersion = 2`) and exports on-demand `atlas.json`, `positions.json`, and `economy.json` snapshots for the companion web management panel while sleeping at zero idle I/O when `viewer.lease` is inactive.
- Repeated exceptions (`> 50` within `5 s` in `ServerPluginHost`) automatically suspend the offending plugin and unregister its endpoints without taking down the server.
- Built-in server console / admin commands:
  - `plugins` / `plugins list`
  - `modapi` / `modapi status`
  - `modapi prune <ModGuid>` (requires `WorldServerHost` admin auth)
