# SailwindCoop Mod Network SDK (`Tools/ModApiSdk`)

This folder contains the zero-dependency drop-in bridge ([`CoopModBridge.cs`](CoopModBridge.cs)) for third-party BepInEx mods that want SailwindCoop multiplayer synchronization without taking a hard compile-time reference on `SailwindCoop.dll`.

> For full reference documentation, server plugin details, and engine pitfalls, see [`docs/MOD_API_GUIDE.md`](../../docs/MOD_API_GUIDE.md) and the full [Mod Network API Specification & Cookbook](../../docs/mod-api/README.md).

## Choose Your Integration Tier

### Tier 1 — Drop-in `CoopModBridge.cs` (No Reference Required)
Copy [`CoopModBridge.cs`](CoopModBridge.cs) directly into your C# mod project (compatible with `net46` / C# 5.0+ and `UnityEngine`).
- **Single-player safe:** When `SailwindCoop.dll` is absent, your mod compiles and runs unchanged (`IsCoopLoaded == false`, `SimulatesBoat == true`, `CanControlItem == true`, packet sends are no-ops, state writes use an in-memory local cache).
- **Zero per-frame reflection cost:** Reflection (`Delegate.CreateDelegate`) runs once on construction against `SailwindCoop.ModApi.CoopModApiBridgeEntry` (`BridgeApiVersion = 1`).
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

        _coop.RegisterPacketHandler(messageId: 1, reliable: true, OnReliablePacket);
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

### Tier 2 — Direct Reference (`SailwindCoop.ModApi`)
Reference `SailwindCoop.dll` as `<Private>false</Private>` and mark `[BepInDependency("sailwind.coop", BepInDependency.DependencyFlags.SoftDependency)]` (or `HardDependency`) to use typed interfaces directly:
- `CoopModApi.RegisterMod(new ModRegistrationSpec { ... })` -> `ICoopModHandle`
- Strongly-typed `ModPayloadWriter` / `ModPayloadReader` (clamped finite floats, bounded strings)
- `IModCoordService.CreateInterpolator(ModTransformSpace, float)` wrapping `NetTransform`
- `IModEntityService.RegisterCustomPrefabs(...)`, `TrySetItemPoseSafe(...)`, `GetLocalPlayerRenderBody()`
- Multi-operation `ModStateTransactionBuilder` with `OperationReceiptStatus` and `ExpectedRevision` CAS

### Tier 3 — Authoritative `.NET 10` Dedicated Server Plugins (`ISailwindServerPlugin`)
Build a `.NET 10` class library referencing `SailwindCoop.Server.dll` (`<Private>false</Private>`), place the compiled `.dll` into the dedicated server's configured `ServerPluginsDirectory` (`server_plugins`), and set `"EnableServerPlugins": true` in `server.config.json`.
- Isolated inside a collectible `AssemblyLoadContext` (`ServerPluginLoader`).
- Receives `IServerModEndpoint` packets (`ToWorldServer`), `IServerModStateAccessor` reads/writes, `OnPeerAuthenticating`, `OnBeforeEconomyOp`, `OnBeforeItemOp`, `OnBeforeModStateWrite`, `OnBeforeModPacketRelay`, and `OnConsoleOrAdminCommand`.

## Quick Rules Checklist
1. Never reference `SailwindCoop.WorldServer` server internals or `ServerPluginLoader` from client BepInEx mods.
2. Never put executable archives (`MZ`, `ELF`, `PK`, `Rar!`, `7z`, `GZip`) into `SendMediaStream` — media streams only accept verified non-executable payloads (`PNG`, `JPEG`, `WebP`, `OggVorbis`, `Utf8Json`, `RawNonExec` <= `1 MB`).
3. Always use `TrySetItemPoseSafe` when moving a `ShipItem` (keeps both `ShipItem.transform` and `ItemRigidbody.transform` synchronized) and `ToRealPos` / `ToLocalPos` / `ToBoatLocal` for ocean positions.
4. Always use `GetLocalPlayerRenderBody()` (`playerObserver`) instead of `playerController` for visuals attached to the local player.
