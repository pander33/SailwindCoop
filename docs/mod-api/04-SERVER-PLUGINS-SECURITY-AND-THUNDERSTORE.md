# 04. .NET Server Plugins, Quotas, Fault Isolation & Thunderstore

[Architecture Overview](README.md) · [Protocol `223..228`](01-REGISTRATION-AND-WIRE-PROTOCOL.md) · [Authority & State Store](02-AUTHORITY-BUBBLES-AND-STATE-STORE.md)

This document defines the optional **Server Plugin API v1** (`SailwindCoop.Server.Contracts` — `IServerPlugin` / `ServerPluginBase`, recommended) and legacy (`ISailwindServerPlugin`) SDK for the `.NET 10` dedicated daemon (`SailwindCoop.Server`), DoS/anti-dupe quotas and rate limiting, fault containment, and compliance with **Thunderstore** policies and [Tools/scan-strings.ps1](../../Tools/scan-strings.ps1).

---

## 1. Server Plugin Architecture (`SailwindCoop.Server.Contracts` v1 & Legacy)

### 1.1. Strict Isolation from the Client Plugin
All dynamic assembly loading lives **exclusively** inside [Server/SailwindCoop.Server.csproj](../../Server/SailwindCoop.Server.csproj) (`HEADLESS_SERVER`, `.NET 10`) via [Server/Plugins/ServerPluginLoader.cs](../../Server/Plugins/ServerPluginLoader.cs). The `Server/` directory is removed from [SailwindCoop.csproj](../../SailwindCoop.csproj) (`<Compile Remove="Server\**\*.cs" />`).

As a result, the client `SailwindCoop.dll` (both `Full` and `Thunderstore`) contains **zero** `AssemblyLoadContext` or `ServerPluginLoader` references; `ServerContracts/` and `WorldServer/Mods/ServerPluginContracts.cs` only declare pure contract types.

### 1.2. `server.config.json` Options (Disabled by Default)
[ServerConfig.cs](../../WorldServer/Core/ServerConfig.cs) exposes top-level settings:
- `"EnableServerPlugins": false` — plugins are off by default;
- `"ServerPluginsDirectory": "server_plugins"` — folder resolved strictly under the server/world root (path traversal `..`, UNC paths, outside rooted paths, and reparse-point symlinks are rejected);
- `"ServerPluginPermissions": { "<pluginGuid>|*": ["WorldRead", "CustomCommands", ...] }` — optional operator-side permission cap intersected with both `Metadata.RequestedPermissions` and the optional `<Plugin>.plugin.json` manifest;
- `"ModApiMaxBytesPerMod"` / `"ModApiMaxTotalBytes"` — memory caps (default `2 MB` per mod and `15 MB` total in `ModStateStore`, clamped under the 16 MiB sidecar ceiling).

Each `.dll` loads inside its own collectible `PluginLoadContext` (`AssemblyLoadContext`) that delegates `SailwindCoop.Server.Contracts`, `SailwindCoop.Server`, and `LiteNetLib` to the host context. Contracts v1 plugins support optional sidecar `<Plugin>.plugin.json` manifests, topological dependency ordering (`Metadata.Dependencies`), and two-phase lifecycle (`OnLoad` -> `OnStart` -> `OnStop`).

### 1.3. Recommended SDK: API v1 (`SailwindCoop.Server.Contracts`)

Third-party `.NET 10` plugins should reference **only** `SailwindCoop.Server.Contracts.dll` (zero `SailwindCoop.Server` or `LiteNetLib` references) and subclass `ServerPluginBase`. A ready-to-build starter project lives in [Tools/ServerPluginTemplate/](../../Tools/ServerPluginTemplate/README.md) and the bundled reference plugin is [ServerPlugins/WorldMap/WorldMapServerPlugin.cs](../../ServerPlugins/WorldMap/WorldMapServerPlugin.cs).

```csharp
using SailwindCoop.Server.Contracts;

public sealed class MyPlugin : ServerPluginBase
{
    public override PluginMetadata Metadata => new PluginMetadata
    {
        Guid = "com.example.myplugin",
        DisplayName = "My Plugin",
        Version = "1.0.0",
        ApiVersion = PluginMetadata.CurrentApiVersion, // 1
        RequestedPermissions = PluginPermission.WorldRead | PluginPermission.CustomCommands | PluginPermission.PanelRpc,
    };

    public override void OnLoad(IPluginContext ctx)
    {
        ctx.Commands.RegisterCommand("hello", (cmd, args) => "Hello from Contracts v1!");
        ctx.Panel.RegisterStatusContributor("info", () => new Dictionary<string, object> { ["ok"] = true });
    }

    public override void OnStart(IPluginContext ctx)
    {
        ctx.Events.Subscribe<PeerJoinedEvent>(e => ctx.Logger.Info("Joined: " + e.Peer.PlayerName));
        ctx.Scheduler.RunEvery(1000L, dt => { /* server-thread periodic work */ });
    }
}
```

Through `IPluginContext`, a Contracts v1 plugin receives capability-gated services (enforced by `PluginPermission` and server-thread affinity):
1. **`Events` (`IServerEventBus`):** prioritized (`First`/`Normal`/`Last`/`Monitor`) subscriptions to `PeerAuthenticatingEvent`, `PeerJoinedEvent`, `PeerLeftEvent`, `EconomyOpValidatingEvent`, `EconomyOpCommittedEvent` (with `SourcePluginGuid`), `ItemOpValidatingEvent`, `ModStateWriteValidatingEvent`, `ModPacketRelayValidatingEvent`, `PlayerCrewChangedEvent`, `VesselSpawnPlanningEvent`, `VesselActionValidatingEvent`, `VesselLifecycleEvent`, `CrewActionValidatingEvent`, `SleepWarpValidatingEvent`, `BubbleTopologyChangedEvent`, `WorldDayChangedEvent`, `WorldPausedChangedEvent`, `CheckpointWrittenEvent`.
2. **`World` (`IWorldQueryService`) & `Ports` (`IPortCatalogContract`):** read-only world/vessel/player/bubble/economy/item snapshots plus `RegisterCustomPort`/`RegisterCustomBerth`/`RegisterCustomAnchorage` (honored directly by `VesselSpawnService` alongside `world/port-berths.override.json`).
3. **Mutations (`Economy`, `Items`, `Vessels`, `Control`, `Moderation`):** WAL-backed wallet & crew treasury adjustments, dynamic market price modifiers, contract creation/completion, item spawn/despawn/ownership, vessel spawn/rename/assign/store/restore/recover/sweep, pause/time/notice control, and kick/ban/unban/whitelist/admin operations.
4. **`ModNet` (`IModNetworkService`) & `State` (`IModStateService`):** raw mod endpoints + typed request/response RPC (`RegisterRpcHandler`/`SendRpcRequest`) over `ModPacketReliable`, and `ServerPluginOnly` state writes. Active server endpoints are advertised to clients via reserved global key `(0x53574550u, 1)` so client mods can check `handle.HasServerEndpoint` and `handle.ServerEndpointSchemaVersion` without bumping `Protocol.Version`.
5. **`Commands` (`ICommandRegistry`), `Panel` (`IPanelExtensionContract`), `Scheduler` (`ISchedulerContract`), `Storage` (`IPluginStorageService`), `Services` (`IPluginServiceRegistry`):** custom admin commands, `server.status.json` `plugins.<guid>` sections + `__panel_rpc` handlers, server-thread timers (`RunAfter`/`RunEvery`/`EnqueueMainThread`), confined JSON config & world sidecars, and typed inter-plugin service exchange.
6. **Fault circuit breaker (`PluginFaultGuard`):** exceeding `50` exceptions in `5 s` suspends the offending plugin and automatically tears down its events, timers, commands, panel extensions, market modifiers, and mod endpoints (updating the client endpoint advertisement).

Required dependencies must meet `MinVersion` (dotted numeric versions, with missing trailing parts treated as zero) at registration and must start before the dependent's `OnStart`. Failed plugins lose their port registrations, including overrides. The inspector lists all active ports with surveyed anchorages. Offline inspection includes file-based overrides. Runtime plugin ports are available while their plugin is running.

Subscriptions to informational events require `WorldRead`. Mutable callbacks require the corresponding capability even at monitor priority.

| Event | Required permission |
| --- | --- |
| Vessel planning and vessel action validation | `VesselMutate` |
| Economy and item validation | `EconomyMutate` and `ItemMutate`, respectively |
| State write and packet relay validation | `ModStateWrite` and `ModNetwork`, respectively |
| Peer authentication | `Moderation` |
| Crew actions and sleep warp validation | `WorldControl` |

`SpawnItem` accepts `WorldShore` with an empty vessel ID, or `VesselDeck` and `Fixture` with an active vessel ID. Deck and fixture poses are body-local. Container and player placements require parent or holder data outside this API.

### 1.4. Legacy Compatibility: API v1–v3 (`ISailwindServerPlugin`)

```csharp
namespace SailwindCoop.WorldServer
{
    public enum ModHookDecision : byte
    {
        Allow = 0,
        DenySilent = 1,
        DenyWithNotice = 2,
    }

    public readonly struct ModHookVerdict
    {
        public readonly ModHookDecision Decision;
        public readonly string Reason;
        public static ModHookVerdict Allow() => default;
        public static ModHookVerdict Deny(string reason, bool notifyPlayer = true)
            => new ModHookVerdict(notifyPlayer ? ModHookDecision.DenyWithNotice : ModHookDecision.DenySilent, reason ?? "Action denied");
    }

    public interface ISailwindServerPlugin
    {
        int TargetServerPluginApiVersion { get; } // 1..3
        string PluginGuid { get; }
        string DisplayName { get; }
        string Version { get; }

        void Initialize(ISailwindServerContext context);
        void Shutdown();
        void OnServerTick(long serverTick, double deltaSeconds);

        // Session & admin hooks
        ModHookVerdict OnPeerAuthenticating(PeerAuthContext auth);
        void OnPeerJoined(PeerSessionSnapshot peer);
        void OnPeerLeft(PeerSessionSnapshot peer, string reason);
        bool OnConsoleOrAdminCommand(AdminCommandContext cmd);

        // Authoritative anti-grief / rule enforcement hooks
        ModHookVerdict OnBeforeEconomyOp(EconomyOpHookContext op);
        ModHookVerdict OnBeforeItemOp(ItemOpHookContext op);
        ModHookVerdict OnBeforeModStateWrite(ModStateWriteHookContext write);
        ModHookVerdict OnBeforeModPacketRelay(ModPacketRelayHookContext packet);
    }
}
```

Through `ISailwindServerContext`, a `.NET 10` server plugin gains:
1. **`RegisterModEndpoint(string modGuid, ushort schemaVersion, IServerModEndpoint handler)`:** receives `ModRoutingTarget.ToWorldServer` packets (`ModPacketReliable`/`ModPacketUnreliable`) for server-side logic without Unity dependencies.
2. **`State` (`IServerModStateAccessor`):** reads (`TryGetGlobal`, `TryGetVessel`, `TryGetItem`, `TryGetPlayer`, `TryGetScene`) and writes (`TryWriteState`) with `ServerPluginOnly` privilege, automatically broadcasting `ModStateDeltaFlags.FromServerPlugin` deltas to eligible peers.
3. **`World` (`ISailwindServerWorldView`, API v2/v3):** read-only snapshots of vessels (with heading/speed), online & offline players, spatial bubbles, items (`GetItems` / `TryGetItem` / `GetNearbyItems` with `ItemWorldSnapshot` in API v3), live economy (`EconomyOverhaul` / `EconomicEvents` / `Database.Markets` / contracts / crews with `IsSingleCrewMode` & `CrewWorldSnapshot`), `EconomyRevision`, and a world-confined per-plugin storage folder via `GetPluginDataDirectory()` (`<worldDir>/plugin_data/<guid>/` with symlink/traversal checks).
4. **Post-commit WAL & Crew observers (`ISailwindServerEconomyObserver` API v2/v3, `ISailwindServerCrewObserver` API v3):** implement `OnAfterEconomyOpCommitted(EconomyOpCommittedContext)` alongside `ISailwindServerPlugin` to observe committed WAL transactions (`EconomyOpHookContext.PortId` defaults to `-1` in API v3 when outside port range) and `OnPlayerCrewChanged(PlayerCrewChangedContext)` (with `ISailwindServerCrewRegistrar`) to observe live crew membership changes without affecting `TargetServerPluginApiVersion == 1..2` plugins.
5. **Moderation & queries:** `KickPeer`, `BanPlayer`, `SendModPacketToPeer`, `BroadcastModPacket`, `GetOnlinePeers` (with `RealX`/`RealY`/`RealZ`), `TryGetPeerByNetId`, `TryGetVesselOwnerCrew`, `IsPlayerInVesselCrew`, `LogInfo`, `LogWarning`.
6. **Out-of-the-box telemetry plugin:** [ServerPlugins/WorldMap/SailwindWorldMap.ServerPlugin.csproj](../../ServerPlugins/WorldMap/SailwindWorldMap.ServerPlugin.csproj) compiles into `server_plugins/SailwindWorldMap.ServerPlugin.dll`, exports `atlas.json`, `positions.json`, and `economy.json` for `sailwind-server-panel`, and skips serialization/writes unless the `viewer.lease` file is refreshed within 25 s.

> **Anti-cheat note:** Public servers wanting transaction rate caps, cargo crew-protection logs, teleport checks, or boat locks on `OnBeforeItemOp` / `OnBeforeEconomyOp` implement them as optional `.NET 10` server plugins without altering vanilla co-op for private friends.

---

## 2. 24/7 Quotas, Rate Limiting & Fault Circuit Breaker

`ModApiRouter` and `ModApiStore` enforce bounded per-peer and per-mod limits so rogue or buggy clients cannot exhaust dedicated server memory or flood channels:

| Resource | Default Limit | Exceeded Behavior |
|---|---|---|
| Registered ModApi entries per peer | `64` (`HelloExtMsg.MaxClientModApis`, alongside `MaxCapabilities = 128`) | Reject handshake (`RejectReason.ModVersionMismatch`) |
| `ModPacketReliable` (`223`) payload | `16 384 B` | Read failure / router drop |
| `ModPacketReliable` rate per `(Peer, ModId)` | `30 pkt/s` & `128 KB/s` (`2.0x` burst = `60` pkts) | Token-bucket drop (`DroppedByRateLimitCount++`) |
| `ModPacketUnreliable` (`224`) payload | `900 B` (never upgraded to `ReliableOrdered`) | Dropped before send and on deserialization |
| `ModPacketUnreliable` rate per `(Peer, ModId)` | `60 pkt/s` & `36 KB/s` (`UnreliablePktsPerSec`, `UnreliableBytesPerSec`) | Silent drop without stalling channel `0` |
| `ModPacketUnreliable` total rate per `Peer` | `180 pkt/s` & `128 KB/s` (`UnreliableTotalPktsPerSecPerPeer`, `1.5x` burst) | Token-bucket drop (`DroppedByRateLimitCount++`) |
| `ModStateWrite` (`225`) value & batch size | `8 192 B` per op, `16` ops per batch | Rejected (`OperationReceiptStatus.Rejected`) |
| `ModStateWrite` rate per `Peer` | `20 write/s` & `256 KB/s` (`StateWritesPerSecPerPeer`, `2.0x` burst) | Dropped (`DroppedByRateLimitCount++`) |
| Keys per `(ModId, Entity)` / total `ModStateStore` entries | `64` keys (`MaxKeysPerEntity`), `65 536` entries total (`MaxEntriesTotal`) | Atomic rollback & `Rejected` |
| Total storage per `ModId` | `2 097 152 B` (`2 MB`) | Rejected without impacting other mods |
| Dynamic `ModBubbleLinkLease` (`VesselLinkLease`) | `16` active leases per peer (`MaxLeasesPerPeer`), TTL clamped `1..30 s` (`1 000..30 000 ms`) | Ignored above `16` leases; auto-removed on TTL expiry or disconnect |
| Total `Sidecars["modapi:v1"]` container | `16 777 216 B` (`16 MB`, `WorldDatabase` ceiling) | Hard storage cap (`ModApiMaxTotalBytes`, default `15 MB`) |
| `ModStreamChunk` (`228`) total size & chunk | `1 048 576 B` (`1 MiB`), chunk `<= 8 192 B` | Immediate `Abort` |
| Concurrent inbound streams & stream rate | `2` streams per peer (`512 B` header buffer, `140 frames/s`, `540 KB/s`, `2.0x` burst covering 1 MiB) | `Abort` on excess streams/rate or `30 s` timeout |
| `.NET 10` server plugin fault breaker | `> 50` exceptions within `5 s` in `ServerPluginHost` | Suspends faulted plugin & unregisters its endpoints |

---

## 3. Thunderstore Compliance & `Tools/scan-strings.ps1`

Because Thunderstore strictly bans dynamic mod-code transfer, `SailwindCoop.ModApi` keeps both `Full` and `Thunderstore` builds **100% functionally identical** without introducing any banned strings or assemblies:

1. **Zero executable or mod-archive distribution:**
   - Only mod state, gameplay packets, and verified non-executable media streams move over the wire.
   - Missing required `SessionSymmetric` / `WorldCritical` mods surface clear human-readable names/versions for manual mod-manager installation.
2. **Structural executable blocking in `ModStreamChunk` (`228`):**
   - Incoming `ModStreamChunk` payloads live only in memory (`byte[]`) — no plugin-dir write API exists — and `ModStreamInspector` blocks `MZ`, `ELF`, Mach-O, `PK`, `Rar!`, `7z`, `GZip`, `XZ`, `BZip2`, `Zstd`, `ar`, and `TAR` (`ustar`) across sender, router (`512 B` pre-inspect buffer), and receiver.
3. **Zero forbidden identifiers/strings for [Tools/scan-strings.ps1](../../Tools/scan-strings.ps1):**
   - Client/shared code strictly avoids `Download`, `Upload`, `ModFile`, `ModChunk`, `ShareMods`, and related strings matched by `scan-strings.ps1`.
   - Every build passes `pwsh -NoProfile -File Tools\scan-strings.ps1 bin\Thunderstore\SailwindCoop.dll` with `0 matching string(s)` and Mono.Cecil `Full == Thunderstore` parity in `RuntimeSmoke`.
4. **Identical public surface (`Full == Thunderstore`):**
   - Zero `#if !THUNDERSTORE` guards exist inside `ModApi/` or `MsgType 223..228`; third-party mods built against one edition work seamlessly with the other.
