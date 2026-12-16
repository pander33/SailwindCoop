# 08. Implementation roadmap, code layout, and test plan

[Project index](README.md) · [Session and protocol](01-SESSION.md) · [World and bubbles](02-WORLD-AND-VESSELS.md) · [Traceability](06-TRACEABILITY.md)

This document records the code layout, contracts, and stages of implementing the architecture in [01](01-SESSION.md)–[07](07-PROXIMITY-REPLICATION.md) in `SailwindCoop` while keeping both editions (`Full` and `Thunderstore`) buildable.

> **Historical snapshot of `main` (`Protocol 139`):** Milestones **`P1`–`P6`**, the public [SailwindCoop.ModApi](../mod-api/README.md) (`M1`–`M5`), and improvements to smoothness and fast reconnection **were implemented in source**. The Unity-free suites (`ProtocolSmoke`, `RuntimeSmoke`, `WorldServerSmoke`, `CompatSmoke`) passed. Live acceptance testing in Unity Mono was still in progress. See the [test plan](#automated-and-in-game-test-plan).

## Code and directory layout

Instead of using a separate `SailwindCoop.Protocol` assembly, both the `SailwindCoop.csproj` plugin (`net46`) and the standalone `Server/SailwindCoop.Server.csproj` server (`net10.0`, `HEADLESS_SERVER`) compile the shared `Net/` and `WorldServer/` sources directly:

```text
SailwindCoop/
  Net/                               # Shared compile: net46 (Unity) + net10.0 (HEADLESS_SERVER)
    Primitives/
      UnityMathShim.cs               # Vector2/Vector3/Quaternion/Mathf shim for headless .NET 10
      Crc32.cs                       # CRC-32 for WAL, SMA1, and ModIdHasher
    Messages/*                       # All MsgType values in 1..172 + 200..255 (including 223..228 ModApi, 229..234/238..242 Dedicated/Gameplay)
    Protocol.cs                      # v137 codec with ThreadStatic pools and 4 PeerExt channels
    MessageDirection.cs              # MsgFlow + IsBubbleLeaderRequest + IsBubbleBroadcastState + AcceptOnWorldServer
    ModManifest.cs, ModVersions.cs   # 64-bit ulong ModFeatures, ModCapabilityMap, SameGameFamily
    Transport/*                      # SteamLink, DatagramTunnel, SteamJoinLink, LanDiscovery, LagRelay, LinkHealthMonitor
  WorldServer/                       # Shared pure .NET core (net46 for EmbeddedHost + net10.0 for Server)
    Core/
      WorldServerHost.cs             # Main loop, PollNetwork(), ExecuteAdminCommand, routing, and database input/output
      ServerConfig.cs                # Configuration (15 base fields + limits/plugins/CheckpointKeepGenerations = 10)
      EmbeddedWorldServer.cs         # Adapter for starting WorldServerHost in-process
    Auth/IdentityStore.cs            # secp256k1 BIP-340 Schnorr, allowlists/denylists, admins, and Passcode
    Storage/
      WorldModels.cs                 # VesselRecord, ItemRecord, PlayerRecord, CrewRecord, PortMarketRecord, WalOpKind 1..18
      WorldDatabase.cs               # CreateStarterWorld, world-state/profiles/markets serialization, Sidecars
      WalJournal.cs                  # Binary WAL 0x53574F50 + CRC32 + WriteThrough + PruneCoveredSegments
      CheckpointWriter.cs            # generations/<NNNNNN>/, world.lock (FileShare.Read), PruneOldGenerations
      VanillaSaveImporter.cs         # Pure .NET MS-NRBF parser for vanilla slot*.save files (no BinaryFormatter)
      JoinBootstrapCodec.cs          # "JBOT" codec (0x4A424F54)
    Economy/EconomyEngine.cs         # Shops, markets (MarketQuery), missions, shipyard (ActiveYardVisitId / Generation), WAL
    Social/ServerDiceEngine.cs       # Pure C# dice engine (_maxRevision, AdvanceTables, Folding -> Removed)
    Bubbles/
      SpatialGrid.cs, BubbleClusterer.cs, LeaderElection.cs, HandoverCoordinator.cs
    Mods/
      ServerModCompatCoordinator.cs  # SMC3 pinning, 54 compatibility adapters, SeaLife migration, sidecars["compat:*"]
      ModApiStore.cs                 # Sidecars["modapi:v1"] ("SMA1"), Parked hours, WAL OpKind 18, 24/7 GC
      ModApiRouter.cs                # Rate limits, ModStreamInspector, ModBubbleLinkLease (100/101)
      ServerPluginContracts.cs       # ISailwindServerPlugin / ISailwindServerContext interfaces (no loader)
    Routing/RelayRouter.cs           # RelayStampedEnvelope, 70/135 m voice filter, LiteNetLibWorldTransport
  Server/                            # net10.0 only (excluded from SailwindCoop.csproj)
    SailwindCoop.Server.csproj       # TargetFramework net10.0, LangVersion 9.0, HEADLESS_SERVER
    Dockerfile                       # Multi-stage build mcr.microsoft.com/dotnet/sdk:10.0 -> runtime:10.0
    Program.cs                       # CLI (--world, --import-save, --inspect-save-json, --status-file), PollNetwork loop
    Plugins/ServerPluginLoader.cs    # Isolated collectible AssemblyLoadContext for server_plugins/
  ModApi/                            # Public client SDK (net46, Full == Thunderstore parity)
    ModApiContracts.cs, ModApiRuntime.cs, ModApiEntityAdapter.cs, ModApiBubbleAdapter.cs, ModApiBridgeEntry.cs, ModFaultTracker.cs
  Runtime/Session/
    EmbeddedHostController.cs        # In-place Host multi-ship world using the active slot*.save
    DedicatedClientSession.cs        # Protocol 200+ client session (BIP-340 + JoinBootstrap + FastReconnect)
    LocalInstanceSlot.cs             # Key/profile isolation for multiple instances on one PC
  Sync/Bubbles/                      # IAuthorityContext, CoopSessionContext, SessionGateway, BubbleClientController,
                                     # VesselHandoverClient, CrestPhaseMath, CrestPhaseSlewer, FarBoatRenderer
  Sync/Save/
    ClientBootstrapSynthesizer.cs    # SW_NEUTRAL_TEMPLATE_V1 + JoinBootstrapData -> SaveContainer
    WorldPackExporter.cs             # SP/slot*.save <-> world/ export and Sync world to save
  Tools/
    WorldServerSmoke/                # Headless tests on net10.0 (54/54)
    ModApiSdk/                       # CoopModBridge.cs (zero-DLL C# 5.0 bridge) + README-MOD-API.md
```

> **`Full` / `Thunderstore` build rule:** Mod file transfers (`109..111` and `ModSync.Download.cs`) stay behind `#if !THUNDERSTORE`. Both editions **allow** fetching `TemplateChunk` (`202..204`) because it contains saved world map data, not plugin DLLs. In the template implementation, avoid the substrings `Download`/`Upload` in strings and method names. `Tools/scan-strings.ps1` rejects them. Use `FetchTemplate`/`TemplateStream` instead.

## Key C# contracts

```csharp
public interface IWorldServerTransport
{
    void SendToPeer(uint peerSessionId, byte channel, DeliveryMethod method, INetMessage msg);
    void SendRawEnvelope(uint peerSessionId, byte channel, DeliveryMethod method,
                         uint bubbleId, uint bubbleEpoch, uint senderNetId,
                         MsgType innerType, ArraySegment<byte> innerPayload);
    void SendRawDirect(uint peerSessionId, byte channel, DeliveryMethod method,
                       MsgType msgType, ArraySegment<byte> payload);
    void DisconnectPeer(uint peerSessionId, RejectReason reason, string detail);
}

public interface IAuthorityContext
{
    bool IsDedicatedClient { get; }
    bool IsWorldAuthority { get; }
    bool HasBubbleAssignment { get; }
    uint ActiveBubbleId { get; }
    uint ActiveBubbleEpoch { get; }
    bool IsBubbleLeader { get; }

    bool SimulatesBoat(ushort boatIndex);
    bool DrivesRemoteBoat(ushort boatIndex);
    bool SimulatesItem(uint itemId, ushort supportBoatIndex);
}
```

## Six implementation stages (`P1`–`P6`)

| Stage | Work | Criteria for advancing |
|---|---|---|
| **P1. Shared `Net/` layer, `CoopSessionContext`, and `MessageDirection`** *(implemented on `main`)* | Move shared math to `Net/Primitives/UnityMathShim.cs` (`HEADLESS_SERVER`), reserve `173..199`, and add `MsgType 200..255` (`235..237` reserved for `SailwindHeraldChat`). Replace direct `Role.Host` checks in `Sync/*` with `IAuthorityContext` and `SessionGateway` without breaking P2P | `Debug`, `Full`, and `Thunderstore` builds succeed. `Tools/scan-strings.ps1`, `ProtocolSmoke` (`176` types), and `RuntimeSmoke` (`302` tests) pass |
| **P2. `WorldServer/` core, WAL, and `SailwindCoop.Server` console application (`net10.0`)** *(implemented on `main`)* | Implement `WorldDatabase`, binary WAL (`0x53574F50`, `WalOpKind` `1..18`), `CheckpointWriter` with rotation (`CheckpointKeepGenerations = 10`), `IdentityStore` (BIP-340 Schnorr), `VanillaSaveImporter`, `WorldPackExporter`, `ClientBootstrapSynthesizer`, `EconomyEngine` / `ServerDiceEngine`, and the `.NET 10` daemon (`Server/`) | `WorldServerSmoke` (`54/54`) passes WAL crash tests, `world.lock` (`FileShare.Read`) checks, concurrent economy tests, and restart tests without losing receipts |
| **P3. Spatial bubble clustering and distant archipelagos** *(implemented on `main`)* | Run `SpatialGrid` + `BubbleClusterer` at 4 Hz, enable `Simulated` / `Parked` states, `BoatActivityPatches` (`SetHidden`, `DistanceCheck`, `BoatMass`), and `BoatDamageSync`. Send `BubbleCheckpoint` every `1.5 s` and filter relayed traffic by `BubbleId` | Two crews in different archipelagos remain isolated. `WorldServerSmoke` confirms `0` packets between crews |
| **P4. Horizon ring, `Crest` phase alignment, and `VesselHandover`** *(implemented on `main`)* | Implement `FarBoatState` (`2 Hz`, `6500/7500 m`), `BubblePrewarm` (`PeerPrewarmState` + `CrestPhaseSlewer` with a forward-only water clock), `VesselHandoverFreeze/Snapshot/Commit` (`900/1350 m`), hard edges (including `ModBubbleLinkLease`), and `Leader Failover` within `1500 ms` | Live Unity Mono checks for wave alignment, collision, cargo transfer, and leader exit via `Alt+F4` were tracked separately |
| **P5. Unified 3D UI, `SteamJoinLink`, `SW_REDIRECT_DEDICATED`, and `Host multi-ship world`** *(implemented on `main`)* | Connect `EmbeddedHostController` to the active `slot0..5.save` in one click (`Sync world to save`), add `+sailwind_coop_join srv:<host>:<port>` to `SteamJoinLink`, provide a unified 3D join screen in `GameMenuUI` / `CoopMenuUI`, and redirect P2P to Dedicated automatically | UI, redirect, and bookmark smoke tests passed. Live testing of Steam friend joins was still in progress |
| **P6. All 54 mod adapters, `SailwindCoop.ModApi`, and acceptance** *(implemented on `main`)* | Switch to 64-bit `ulong ModFeatures` + `Capabilities`/`ClientModApis` (`SMC3`), integrate **54** `Sync/Compat` files, and implement `SailwindCoop.ModApi` (`223..228`), the `.NET 10` `ServerPluginLoader`, `WorldAdminEnvelope` (`255`), and `Server/Dockerfile` | All Unity-free suites (`ProtocolSmoke`, `RuntimeSmoke`, `WorldServerSmoke`, `CompatSmoke`) and release packaging passed. Multi-client in-game acceptance was still pending |

## Automated and in-game test plan

1. **Headless suite `Tools/WorldServerSmoke` (`.NET 10`, `54` tests, runs in seconds in CI without the game):**
   - *WAL & Crash Matrix:* Write 1000 operations, truncate bytes from the end of the file, simulate a failure between `Flush` and `Receipt`, and verify `CRC32` and idempotency for 100% of receipts.
   - *Cluster & Failover Fuzz:* Simulate 20 moving boats on a 200×200 km grid. Check `900/1350 m` hysteresis, hard edges (towing/passenger on board), chain merges, the `+50` incumbent leader bonus, and `1500 ms` failover without losing `VesselId`/`ItemId`.
   - *Economy Races:* Have 50 concurrent threads try to buy the last item or boat and redeem the same `ContractId`. Expect exactly 1 winner per race and 0 negative balances.
2. **Live multi-client scenarios (`Tools/start-copies.ps1 -Copies 3` + `DevConsole` ports `7778`/`7779`/`7780`):**
   - Start a local `SailwindCoop.Server` on a separate port, `7777`, with isolated profiles (a different `coop_identity.key` for each of the 3 instances).
   - Scenario 1 (*Long voyage*): Instances 1 and 2 start in Al'Ankh and Aestrin, moor, and buy cargo. The `NetTrafficStats` counters record `0` packets from the other instance.
   - Scenario 2 (*Rendezvous and leader failure*): Two boats approach each other at sea. `DevConsole` logs the `CrestWaterSync.ProbeHeight` height error at `2400`, `1500`, `950`, and `850 m`, the instant of `VesselHandoverCommit`, a crate transfer between decks, and whether the world survives a `kill` of the leader process.
   - Scenario 3 (*One-click Steam*): Run `PeerHost` with `EmbeddedWorldServer` and verify that `SteamJoinLink` parses `+sailwind_coop_join srv:...`.
