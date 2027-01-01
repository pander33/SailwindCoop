# 02. Authority, Bubbles, and Server `ModStateStore`

[Architecture Overview](README.md) · [Protocol `223..228`](01-REGISTRATION-AND-WIRE-PROTOCOL.md) · [Client SDK](03-ENTITIES-COORDINATES-AND-CLIENT-SDK.md)

This document defines the unified authority model for true Solo and WorldServer (Dedicated and Embedded), bubble lifecycle transitions (`Join`, `BubblePrewarm`, `VesselHandover`, `Leader Failover`, `Parked` catch-up), and the persistent `ModStateStore` + `WalJournal` storage format.

---

## 1. Unified Authority Matrix (`IModAuthorityView`)

For open-world simulation, ask `handle.Scopes.IsAuthorityFor(key)` for the exact global, vessel, item, player or place key. The Embedded owner is an ordinary client, not the default simulator. A world-executor offer and a scene lease express readiness and interest, not ownership. Bind per-key state using `handle.State.Bind` and `MarkChanged`; network `Apply` is a projection, never a trigger to charge or grant items. For a counter that must show only what the server has stored, see [reading confirmed state](../MOD_API_GUIDE.md#reading-confirmed-state).

Use `IModAuthorityView` from [CoopSessionContext.cs](../../Sync/Bubbles/CoopSessionContext.cs) to check a current client's simulation authority. The Dedicated server owns world state even when a client leads a bubble.

| Member | Offline (Solo) | WorldServer `BubbleLeader` | WorldServer `BubbleMember` |
|---|---|---|---|
| `IsInSession` | `false` | `true` | `true` |
| `Topology` | `Offline` (true Solo only with CanRunSolo) | `Dedicated` or `EmbeddedBubble` | `Dedicated` or `EmbeddedBubble` |
| `IsWorldAuthority` | `true` | `false` | `false` |
| `IsBubbleLeader` | `true` | `true` | `false` |
| `SimulatesBoat(boatIdx)` | `true` | Active bubble's assigned boats | `false` |
| `CanControlItem(itemId)` | `true` | Items on simulated boats and locally held items | Locally held items only |
| `LocalNetId` | `0` | Server-assigned | Server-assigned |
| `LocalPlayerId` | Local GUID | Local GUID | Local GUID |
| `BubbleId` / `BubbleEpoch` | `0` / `0` | Current `BubbleId` / `Epoch` | Current `BubbleId` / `Epoch` |

Gate vessel simulation with `SimulatesBoat(boatIdx)`, not by comparing a player to a host ID. Classic P2P enum value 1 is reserved. The Embedded host reports `EmbeddedBubble`, other admitted clients report `Dedicated`. While joining or reconnecting, clients may report `Offline`; check the capability `CanRunSolo` before standalone gameplay.

---

## 2. Bubble Lifecycle: Join, Prewarm, Handover, Failover & `Parked`

### 2.1. Initial Join Order (`BubbleAssign` -> `ModStateBaseline`)
As enforced in [WorldServerHost.cs](../../WorldServer/Core/WorldServerHost.cs), mod state baselines are always sent **after** `BubbleAssign` (`212`) so bubble initialization on the client never clears freshly loaded mod state:

```text
Client                            WorldServer
  |--- HelloExt (ClientModApis) ----->|  Validate Schema, ModId, WorldCritical
  |<-- HelloExtAck (EffectiveMods) ---|
  |<-- JoinBootstrap (template/DB) ---|
  |--- ClientBootstrapReady --------->|
  |<-- BubbleAssign (BubbleId,Epoch)--|  Client initializes CoopSessionContext
  |<-- ModStateBaseline(WorldJoin) ---|  Global + Player + Bubble Vessel/Item/Scene + PeerDirectory
  |    [client populates StateCache]  |
  |<-- CatchUpBarrier (210) ----------|
  |<-- SpawnGrant (209) --------------|  Spawn pose/vessel + await barriers & scene load
  |--- CatchUpAck (211) ------------->|
  |    => ModApi: SessionStarted      |
  |    => ModApi: VesselSimulationAcquired(WorldJoin) for leader's simulated boats
```


### 2.2. Horizon Approach & Prewarming at `2400 m` (`BubblePrewarm`)
When two ships from distinct bubbles approach within `2400 m` (exit hysteresis `2800 m`), `WorldServerHost.EmitPrewarmNotifications` emits `BubblePrewarm` (`214`) followed by `ModStateBaseline(Reason = BubblePrewarm)`:
- Includes `Vessel` and `Item` keys (custom hull paint, sail upgrades, mounted decor, carried items) with `Public` or `BubbleOnly` visibility.
- Kinematic ships appearing at `2400 m` already have their visual state applied before bubbles merge at `900 m`.

### 2.3. Ownership Transfer (`VesselHandover`, `215..217`) & `Leader Failover`

```text
Old BubbleLeader                  WorldServer                 New BubbleLeader
  |                                    |                                 |
  |<- VesselHandoverFreeze (215) ------|  (StepClustering holds ModStateBaseline while active)
  |-- Flush ModStateWrite (Vessel/Item)|                                 |
  |-- OnVesselSimulationReleased()     |                                 |
  |-- VesselHandoverSnapshot (216) --->|                                 |
  |                                    |-- ModStateBaseline ------------>| (Reason = VesselHandover)
  |                                    |-- VesselHandoverSnapshot (216)->|
  |                                    |<- VesselHandoverCommit (217) ---|
  |                                    |                                 |-- VesselSimulationAcquired(VesselHandover)
```

If the previous `BubbleLeader` crashes (`Alt+F4`), `HandoverCoordinator` triggers `Leader Failover` after `1500 ms`:
- The new leader receives the latest committed `ModStateStore` revisions with `Reason = Failover` (plus `ElapsedGameHours` / `ElapsedRealSeconds` even if `Entries` is empty), and `VesselSimulationAcquired` fires with `Reason = Failover`.
- Because `ModApi` state writes are flushed alongside checkpoints and immediate updates, state loss stays bounded within the checkpoint window.

### 2.4. Waking from `Parked` (`ElapsedGameHours` / `ElapsedRealSeconds`)
Dedicated servers do not execute third-party Unity scripts in empty oceans. When all players leave a ship's range, its `VesselSimState` becomes `Parked`, recording wall-clock `VesselRecord.ParkedAtUtcMs` and world clock `ParkedGameHours`.

When a player returns or joins onto a `Parked` boat, `WorldServer` computes:
- `double ElapsedRealSeconds = max(0, (nowUtcMs - vessel.ParkedAtUtcMs) / 1000.0)`
- `double ElapsedGameHours = max(0, (nowGameTotalHours - parkedGameTotalHours))`

Those durations arrive in `ModStateBaselineMsg` (`WorldJoin`, `VesselHandover`, or `Failover`) and are surfaced via `VesselSimAcquiredContext` so brewing, spoilage, battery drain, or crew wages advance deterministically in one step on acquisition.

---

## 3. Server `ModStateStore` Architecture

### 3.1. Five Canonical Scopes (`ModStateScope`)

| Scope (`ModStateScope`) | Canonical Key | Lifecycle & GC | Typical Use Cases |
|---|---|---|---|
| `Global = 0` | `(uint ModId, ushort KeyId)` | Lives with world save | World seeds, global weather/events |
| `Vessel = 1` | `(Guid VesselId, uint ModId, ushort KeyId)` | Pruned when `VesselRecord` is deleted | Hull/sail colors, shipyard refits, drying racks |
| `Item = 2` | `(uint ItemId, uint ModId, ushort KeyId)` | Pruned immediately when `ItemRecord` is removed or `Tombstone` | Barrel contents, stew pot state, canvas paintings |
| `Player = 3` | `(Guid PlayerId, uint ModId, ushort KeyId)` | Bound to `PlayerRecord.PlayerId` | Personal companion stats, mod quest progress |
| `Scene = 4` | `(string SceneKey, uint ModId, ushort KeyId)` | Sanitized single-line non-control token `<= 64` chars (`ModIdHasher.SanitizeSceneKey`) | Drydock gates, owned houses, port stashes |

> **Canonical `VesselId` resolution:** Client APIs accept `ushort boatIndex`, which `ModApiRuntime` resolves to `Guid VesselId` (and when a newly purchased boat sends `EntityGuid == Guid.Empty` with `EntityUInt = boatIndex`, `ModStateStore.CanonicalizeKey` resolves `VesselId` on the server so boat history never shifts when indices change).

### 3.2. Visibility & Write Policies

```csharp
namespace SailwindCoop.Net
{
    public enum ModVisibility : byte
    {
        Public = 0,      // Visible to all peers on join and BubblePrewarm
        OwnerOnly = 1,   // Scope == Player only: delivered strictly to owner PlayerId (and ServerPlugin)
        BubbleOnly = 2,  // Delivered only to peers sharing the entity's bubble / Prewarm
    }

    public enum ModWritePolicy : byte
    {
        /// <summary>Default for Vessel/Item: writable only by the active BubbleLeader
        /// (verifying BubbleEpoch and simulated boat membership).</summary>
        BubbleLeaderOnly = 0,

        /// <summary>For Player keys: writable strictly by the owning PlayerId (EntityGuid == playerId);
        /// for Vessel: crew member matching OwnerCrewId (or BubbleLeader if unowned);
        /// for Item: holding player, else boat crew / BubbleLeader.</summary>
        EntityOwnerOnly = 1,

        /// <summary>Global/Scene/shared keys: writable by any authenticated client
        /// matching (ModId, SchemaVersion).</summary>
        AnyAuthenticatedPeer = 2,

        /// <summary>Requires ModStateWriteMode.DurableWalTransaction with CheckExpectedRevision
        /// (atomic CAS for craft/loot/spending).</summary>
        TransactionalCasOnly = 3,

        /// <summary>Writable only by ISailwindServerPlugin or world admin command.</summary>
        ServerPluginOnly = 4,
    }
}
```

Clients cannot escalate or strip an existing key's `WritePolicy` or `Visibility` (even within later operations of the same batch): unauthorized writes return `OperationReceiptStatus.Rejected` (and invalid router traffic/leases increment `ModApiRouter.DroppedByAuthorityCount`).

---

## 4. Persistence (`Sidecars["modapi:v1"]`), WAL (`18`), and 24/7 GC

### 4.1. `SMA1` Binary Container
`ModStateStore` serializes persistent state into `WorldDatabase.Sidecars["modapi:v1"]`, protected by a 16 MiB sidecar ceiling in `WorldDatabase`:

```text
[uint32 Magic = 0x534D4131]       // "SMA1"
  Body (starts here for CRC-32 calculation):
    [uint16 FormatVersion = 1]
    [int32  HighWaterCount]       // Monotonic per-mod revision table:
      [uint32 ModId][uint32 HighWaterRevision] * HighWaterCount
    [int32  ParkedHoursCount]     // Accumulated Parked game hours per vessel:
      [Guid(16B) VesselId][double GameHours] * ParkedHoursCount
    [int32  EntryCount]           // 0 .. 65536 (live entries with Persistent == true)
      For each entry:
        [uint32 ModId]
        [uint16 SchemaVersion]
        [byte   Scope]
        [byte   Visibility]
        [byte   WritePolicy]
        [uint16 KeyId]
        [Guid   EntityGuid]
        [uint32 EntityUInt]
        [string EntitySceneKey]   // BinaryWriter length-prefixed UTF-8, <= 64 chars
        [uint32 Revision]
        [int64  UpdatedUtcMs]
        [int32  ValueLen]         // 0 .. 8192
        [byte[] Value]
[uint32 Crc32OfBody]              // Crc32 over Body bytes starting at FormatVersion
```

- Automatically covered by `CheckpointWriter` (`SidecarsSha256`) and backup fallbacks, preserving current Dedicated world state in compatible checkpoint backups.

### 4.2. Idempotent WAL Transactions (`WalOpKind.ModStateTransaction = 18`)
When a client submits `ModStateWriteMsg` with `WriteMode = DurableWalTransaction` (`1`) and a non-empty `ClientRequestGuid`:
1. `WorldServerHost` checks `ReceiptCache.TryGet(playerId, ClientRequestGuid, ...)` first; retries immediately return `OperationReceiptStatus.DuplicateCached`.
2. Active `ISailwindServerPlugin.OnBeforeModStateWrite` hooks validate the batch.
3. Policy, quota, and (when `CheckExpectedRevision` is set) `ExpectedRevision == currentRevision` checks run across **all** ops atomically (staged intra-batch keys included). On conflict or policy denial, zero keys mutate and `OperationReceiptMsg` returns `Conflict` (with current revisions) or `Rejected`.
4. On success, `WalRecord` (`OpKind = 18`) appends to `WalJournal` with `FileOptions.WriteThrough + Flush(true)`, updates `ModStateStore`, caches the receipt, and broadcasts filtered `ModStateDeltaMsg` updates.
5. Crash recovery uses `Wal.OpenAndScan` to scan all valid WAL segments and repopulate `ReceiptCache`, then calls `ModStateStore.ApplyWalReplay` to replay uncheckpointed `OpKind == 18` records above `manifest.LastOperationId` idempotently.

### 4.3. 24/7 Garbage Collection (`ModStateStore.PruneOrphanedState`)
Runs on startup (after WAL replay) and on every `WorldServerHost.WriteAndPruneCheckpoint()`:
1. **`Scope == Item`:** immediately removes keys whose `ItemId` is absent from `Database.Items` or marked `ItemPlacementKind.Tombstone`.
2. **`Scope == Vessel`:** immediately removes keys and `_parkedGameHoursByVessel` entries whose `VesselId` is absent from `Database.Vessels`.
3. **Temporarily unloaded mods:** **never** auto-pruned on server restart (admins may update or temporarily disable a mod). Data remains within its `2 MB` per-mod quota until explicitly removed via admin command `modapi prune <ModGuid|ModId|0xHex>`.
