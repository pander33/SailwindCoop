# SailwindCoop Mod Network SDK (`Tools/ModApiSdk`)

This folder contains the zero-dependency drop-in bridge ([`CoopModBridge.cs`](CoopModBridge.cs)) for third-party BepInEx mods that want SailwindCoop multiplayer synchronization without taking a hard compile-time reference on `SailwindCoop.dll`.

> For full reference documentation, server plugin details, and engine pitfalls, see [`docs/MOD_API_GUIDE.md`](../../docs/MOD_API_GUIDE.md) and the full [Mod Network API Specification & Cookbook](../../docs/mod-api/README.md).

## Choose Your Integration Tier

### Tier 1 — Drop-in `CoopModBridge.cs` (No Reference Required)
Copy [`CoopModBridge.cs`](CoopModBridge.cs) directly into your C# mod project (compatible with `net46` / C# 5.0+ and `UnityEngine`). Add `[BepInDependency("com.sailwind.coop", BepInDependency.DependencyFlags.SoftDependency)]` to your plugin class so BepInEx initializes SailwindCoop before your mod when installed (with zero DLL reference required).
- **Single-player safe:** When `SailwindCoop.dll` is absent, your mod compiles and runs unchanged (`IsCoopLoaded == false`, `SimulatesBoat == true`, `CanControlItem == true`, packet sends are no-ops, state writes use an in-memory local cache).
- **Zero per-frame reflection cost:** Reflection (`Delegate.CreateDelegate`) runs once on construction against `SailwindCoop.ModApi.CoopModApiBridgeEntry` (`BridgeApiVersion = 2`, backward-compatible with v1 hosts via `RequiredBridgeApiVersion = 1` and `CoopModBridge.HasBridgeV2`). Bridge v2 adds official zero-reflection input capture (`SetInputCapture`, `GetExternalUiBlocks`), `ShowToast`, `PickRenderCamera`, `GetLocalBoat`, `IsPeerCompatible`, `GetLocalNetId`, `IsWorldAuthority`, `TryGetPlayerRealPos`, `TryGetPlayerName`, and `GetSessionPeerNetIds`.
- **Both editions supported:** Works identically against `Full` and `Thunderstore` builds of `SailwindCoop.dll`.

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
- Multi-operation `ModStateTransactionBuilder` with `OperationReceiptStatus` and `ExpectedRevision` CAS

### Tier 3 — Authoritative `.NET 10` Dedicated Server Plugins (`SailwindCoop.WorldServer` / `ISailwindServerPlugin`)
Build a `.NET 10` class library referencing `SailwindCoop.Server.dll` (`<Private>false</Private>`) using `SailwindCoop.WorldServer` (`ISailwindServerPlugin` with `TargetServerPluginApiVersion => 3`, accepting `1..3`, plus `SailwindCoop.Net` wire enums), place the compiled `.dll` into the dedicated server's configured `ServerPluginsDirectory` (`server_plugins`), and set `"EnableServerPlugins": true` in `server.config.json`.
- Isolated inside a collectible `AssemblyLoadContext` (`ServerPluginLoader`).
- Receives `IServerModEndpoint` packets (`ToWorldServer`), `IServerModStateAccessor` reads/writes, `ISailwindServerWorldView` (`IsSingleCrewMode`, `GetItems`, `TryGetItem`, `GetNearbyItems`, `CrewWorldSnapshot.IsGlobalSingleCrew`/`IsExplicitTeam`), optional `ISailwindServerCrewObserver` (`OnPlayerCrewChanged`) and `ISailwindServerEconomyObserver`, plus `OnPeerAuthenticating`, `OnBeforeEconomyOp`, `OnBeforeItemOp`, `OnBeforeModStateWrite`, `OnBeforeModPacketRelay`, and `OnConsoleOrAdminCommand`.

## Quick Rules Checklist
1. Never reference `SailwindCoop.WorldServer` server internals or `ServerPluginLoader` from client BepInEx mods.
2. Never put executable or archive headers (`MZ`, `ELF`, `Mach-O`, `PK`, `Rar!`, `7z`, `GZip`, `XZ`, `BZip2`, `Zstd`, `ar`, `TAR`) into `SendMediaStream` — media streams only accept verified non-executable payloads (`PNG`, `JPEG`, `WebP`, `OggVorbis`, `Utf8Json`, `RawNonExec` <= `1 MB`).
3. Always use `TrySetItemPoseSafe` when moving a `ShipItem` (keeps both `ShipItem.transform` and `ItemRigidbody.transform` synchronized), and convert ocean/deck positions with Tier 1 `CoopModBridge.ToRealPos` / `CoopModBridge.ToLocalPos` / `bridge.ToBoatLocal` or Tier 2 `handle.Coords.ToReal` / `handle.Coords.ToLocal` / `handle.Coords.ToBoatLocal`.
4. Always use `GetLocalPlayerRenderBody()` (`playerObserver`) instead of `playerController` for visuals attached to the local player.
