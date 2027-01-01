# SailwindCoop Mod Network SDK (`Tools/ModApiSdk`)

Read the [mod author guide](../../docs/mod-api/AUTHOR-GUIDE.md) for a checklist by mod type, a ship integration example and a plan for supporting older clients.

This folder contains the zero-dependency drop-in bridge ([`CoopModBridge.cs`](CoopModBridge.cs)) for third-party BepInEx mods that want SailwindCoop multiplayer synchronization without taking a hard compile-time reference on `SailwindCoop.dll`.

> For full reference documentation, server plugin details, and engine pitfalls, see [`docs/MOD_API_GUIDE.md`](../../docs/MOD_API_GUIDE.md) and the full [Mod Network API Specification & Cookbook](../../docs/mod-api/README.md).

## Build and verify the author SDK

Start with the packaged [author SDK walkthrough](README-SDK-PACKAGE.md) and
[generated compatibility table](../../docs/mod-api/VERSIONS.md). The published v0.20.2 GitHub release does not have a standalone SDK asset. The SDK sources are in the repository at the corresponding tag; use a clean Git checkout for a provenance-checked bundle rather than assuming a source snapshot ZIP is the SDK. CI verifies the bundle but does not publish an SDK release asset. From a clean checkout,
run the packager from the repository root:

    pwsh -File Tools/ModApiSdk/Pack-Sdk.ps1 -GameDir "PATH_TO_SAILWIND"

Use the same archive for the C# 5 source bridge and standalone server starter.
Use the archive's Test-Sdk.ps1 to check its hashes and local build prerequisites.
For world-changing mods, require the specific capability and initial baseline before
writes. Never substitute a local action for a rejected or unavailable multiplayer operation.

## Physical SignalFlares (optional consumables extension)

This is a fixed product contract, not an arbitrary currency or spawn API. Use matching
SailwindCoop builds on the Dedicated server and clients. Register
`com.pander33.sailwind.signalflares` version `1.1.0` as WorldCritical, wire schema 2, config fingerprint
`0x53460208`. The bridge pins the layout fingerprint before prefabs exist. Call
`RegisterConsumables(GameObject[])` when the prefab directory loads: four boxes
(24560–24563), then four singles (24564–24567), both red, green, white, amber.
Localized display names are not part of this layout contract.

Use `IsNetworkWorld` to avoid solo fallback during connection or teardown. Require
`ConsumablesReady` before sending: the item baseline and Dedicated capability flag 0x40 must be ready. If this extension is absent, do not
substitute solo actions in a multiplayer session.

Call `RequestConsumable(requestId, op, sourceId, prefabIndex, expectedAmount, offerKey, completed)`
with a new GUID per action. A true return means submitted, not approved.

- **1 Buy:** source 0, box index, amount 8. Offer key:
  `port:colorIndex:realX:realY:realZ` (invariant formatting). Ports 0/9/15;
  price 80 local units. Restock after 120 seconds per port and color.
- **2 Take:** box ID, box index, current count, empty offer key.
- **3 Use:** single ID, single index, amount 1, empty offer key.

The callback `(success, grantedId, remaining, reason)` reports the operation result. Use grants no new ID. On successful Buy/Take, reuse an existing grant if
already projected; otherwise call `BindConsumable(grantedId, item)` once **inside**
the callback. Do not separately debit or act before confirmation. On unknown
outcome reconnect and inspect inventory instead of submitting another purchase.

## Dedicated world content (new mods)

For server-validated boxes and consumable items, follow the
[LanternCrate example](../ModApiSamples/LanternCrate/README.md) and its
[operator manifest](../ModApiSamples/LanternCrate/world-content.v1.json).
It is a separate capability; the fixed SignalFlares layout is not the contract for new mods.


## Choose Your Integration Tier

### Tier 1 — Drop-in `CoopModBridge.cs` (No Reference Required)
Copy [`CoopModBridge.cs`](CoopModBridge.cs) directly into your C# mod project (compatible with `net46` / C# 5.0+ and `UnityEngine`). Add `[BepInDependency("com.sailwind.coop", BepInDependency.DependencyFlags.SoftDependency)]` to your plugin class so BepInEx initializes SailwindCoop before your mod when installed (with zero DLL reference required).
- **Single-player safe:** When `SailwindCoop.dll` is absent, your mod compiles and runs unchanged (`IsCoopLoaded == false`, `SimulatesBoat == true`, `CanControlItem == true`, packet sends are no-ops, state writes use an in-memory local cache).
- **Zero per-frame reflection cost:** the source bridge binds on startup. See the [version table](../../docs/mod-api/VERSIONS.md) and check optional capabilities separately.
- **Both editions supported:** Works identically against `Full` and `Thunderstore` builds of `SailwindCoop.dll`.
- **Saved-key durable transactions:** Use `SubmitMultiCasWithKey`, `QueryTransactionStatus`, `IsTransactionUncertain`, and `AcknowledgeUncertainTransaction` (guard with `if (CoopModBridge.IsCoopLoaded && !CoopModBridge.HasSavedKeyTransactions)` for older v4 builds; standalone Solo works locally). See [`SavedKeyTransactionSample`](../ModApiSamples/SavedKeyTransactionSample/README.md).

```csharp
using SailwindCoop.ModBridge;
using UnityEngine;

public sealed class MyModNet
{
    private readonly CoopModBridge _coop;

    public MyModNet()
    {
        _coop = new CoopModBridge(
            modGuid: "com.author.mymod",
            displayName: "My Mod",
            modVersion: "1.0.0",
            schemaVersion: 1,
            requirementPolicy: CoopModBridge.PolicySessionSymmetric);

        _coop.RegisterPacketHandler(1, true, OnReliablePacket);
        _coop.SessionStarted += (topo, netId, playerId, isLeader, isWorldAuth) =>
        {
            // Initialize session state
        };
    }

    public void SendPing(ushort boatIndex)
    {
        if (_coop.SimulatesBoat(boatIndex))
            _coop.SendPacket(CoopModBridge.RouteToBubbleMembers, 1, new byte[] { 42 }, reliable: true);
    }

    private void OnReliablePacket(uint senderNetId, ushort msgId, bool reliable, byte[] payload)
    {
        // Always guard engine lookups
    }
}
```

### Tier 2 — Direct Reference (`SailwindCoop.ModApi` & `SailwindCoop.Net`)
Reference `SailwindCoop.dll` as `<Private>false</Private>` and mark `[BepInDependency("com.sailwind.coop", BepInDependency.DependencyFlags.SoftDependency)]` (or `HardDependency`) to use typed interfaces directly (`using SailwindCoop.ModApi;` and `using SailwindCoop.Net;` for shared wire enums such as `ModRequirementPolicy`, `ModRoutingTarget`, `ModStateScope`, `ModVisibility`, `ModWritePolicy`, `ModMediaKind`, and `OperationReceiptStatus`):
- `CoopModApi.RegisterMod(new ModRegistrationSpec { ... })` -> `ICoopModHandle`
- Strongly-typed `ModPayloadWriter` / `ModPayloadReader` (clamped finite floats, bounded strings)
- `IModCoordService.CreateInterpolator(ModTransformSpace, float)` wrapping `NetTransform` (`handle.Coords.ToReal` / `handle.Coords.ToLocal` / `handle.Coords.ToBoatLocal`)
- `IModEntityService.RegisterCustomPrefabs(...)`, `TrySetItemPoseSafe(...)`, `GetLocalPlayerRenderBody()`, `GetLocalBoat()`, `PickRenderCamera()`, `GetSessionPeerNetIds()`, plus `ModPlayerInfo` real position (`HasRealPosition`, `RealPosition`, `IsAvatarPlaced`)
- `IModInputService` (`handle.Input.SetInputCapture`, `GetExternalUiBlocks`, `ShowToast`) for conflict-free mod UI typing/input suppression without Harmony hooks on SailwindCoop
- Multi-operation `ModStateTransactionBuilder` with `OperationReceiptStatus` (`Applied=0`, `DuplicateCached=1`, `Rejected=2`, `Conflict=3`, `UnknownOrArchived=4`, `Pending=5`) and `ExpectedRevision` CAS
- Saved-key durable transactions (`SubmitTransactionWithKey` / `CoopModBridge.SubmitMultiCasWithKey`, `QueryTransactionStatus`, `IsTransactionUncertain`, `AcknowledgeUncertainTransaction`; check `CoopModBridge.IsCoopLoaded && !CoopModBridge.HasSavedKeyTransactions` in Tier 1) with `MTM1` canonical parameter binding and uncertainty fencing across reconnects — see [`SavedKeyTransactionSample`](../ModApiSamples/SavedKeyTransactionSample/README.md)

### Tier 3 - Authoritative .NET 10 Dedicated Server Plugins

Start from [ServerPluginTemplate](../ServerPluginTemplate/README.md) with the compile-only
SailwindCoop.Server.Contracts reference. Deploy only the plugin DLL and its manifest;
the server supplies Contracts. Legacy API v1–v3 plugins are not the starter path for new mods.
Server operators control plugin loading and permissions. Dedicated server plugins are not shipped
through the game or run on players' computers.

## Quick Rules Checklist
1. Never reference `SailwindCoop.WorldServer` server internals or `ServerPluginLoader` from client BepInEx mods.
2. Never put executable or archive headers (`MZ`, `ELF`, `Mach-O`, `PK`, `Rar!`, `7z`, `GZip`, `XZ`, `BZip2`, `Zstd`, `ar`, `TAR`) into `SendMediaStream` — media streams only accept verified non-executable payloads (`PNG`, `JPEG`, `WebP`, `OggVorbis`, `Utf8Json`, `RawNonExec` <= `1 MB`).
3. Use `TrySetItemPoseSafe` to move both the `ShipItem` and its physics proxy. Convert ocean coordinates with `CoopModBridge.ToRealPos` and `CoopModBridge.ToLocalPos`. On deck, skip the snapshot if `bridge.TryToBoatLocal` fails or the typed `handle.Coords.ToBoatLocal` returns `BoatIndex == ushort.MaxValue`.
4. Always use `GetLocalPlayerRenderBody()` (`playerObserver`) instead of `playerController` for visuals attached to the local player.
