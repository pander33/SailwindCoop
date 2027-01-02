# SailwindCoop dedicated worlds and unified multiplayer: technical design

This is a technical overview of the shared Dedicated and Embedded architecture. For installation, configuration, and current operating guidance, see the [dedicated server guide](../../Server/README-SERVER.md). For setup and joining as a player, use the [Player Guide](../../MULTIPLAYER_GUIDE.md). Sailwind 1.0.7 and matching builds are required. The published 0.21.0 release uses protocol 158; the current main-branch implementation described here uses protocol 163 and is unreleased. The public client can join Dedicated servers and host a solo save itself (**Co-op -> Host this game**, over LAN, VPN or Steam Relay); hosting is new and still being tested. Classic P2P is removed. Some implementation details below are historical; verify current protocol and schema values against the source.

## Design documents

| Document | Scope |
|---|---|
| [01. Session, daemon, and protocol](01-SESSION.md) | Single client mod (`PeerHost` / `Host multi-ship world` / `Dedicated`), shared compilation of `Net/` via [UnityMathShim.cs](../../Net/Primitives/UnityMathShim.cs) without `UnityEngine`, extended `MsgType` range `200..255` (reserved: `173..199`, `235..237`, `243..253`), `MessageDirection` and `SessionGateway` helpers, BIP-340 Schnorr authentication (`coop_identity.key` + `LocalInstanceSlot`), `SteamJoinLink` bridge, generating `SaveContainer` (`SW_NEUTRAL_TEMPLATE_V1`) and `JoinBootstrapData` (`"JBOT"`) without `JoinPause` |
| [02. World, bubbles, and vessels](02-WORLD-AND-VESSELS.md) | Bytecode-verified constraints of `Crest`, `FloatingOrigin`, `BoatHorizon` (`1000 m`), `BoatMass`, and `BoatDamage`; `BoatActivityPatches` (`Authority.SimulatesBoat`, `Boats.Drives`); `BoatDamageSync`; vessel states (`Simulated`, `Slaved`, `HorizonGhost`, `Parked`); calibrated radii (`6500/7500`, `2400/2800`, `900`, `1350 m`); `WorldServerHost.EmitPrewarmNotifications` and invariant phase alignment via `CrestWaterSync`/`CrestPhaseSlewer`; five-step `VesselHandover` protocol and `Leader Failover` within `1500 ms` |
| [03. Players, items, and communication](03-PLAYERS-AND-ITEMS.md) | Replacing `Role.Host` checks with `IAuthorityContext` / `CoopSessionContext` / `SessionGateway`, moving between decks in a merged bubble, `SpawnGrant` without assuming the host owns boat #1, shared server-side `ItemId` allocator, `CanonicalPlacement`, `PlayerHand` rollback on disconnect, non-blocking individual sleep (`×4`), voice relay with local `WorldAudioOcclusion`, and server-side [ServerDiceEngine.cs](../../WorldServer/Social/ServerDiceEngine.cs) |
| [04. Economy, shipyard, and saves](04-ECONOMY-AND-SAVE.md) | Server database without `SaveLoadManager`, contracts for shops, markets (`MarketQuery` + `BoatListings`), missions (`ContractId`), loans, and the shipyard (`ActiveYardVisitId` / `Generation`), exact binary WAL format (`0x53574F50`, 18 `WalOpKind` values), checkpoint/WAL rotation (`CheckpointKeepGenerations = 10`), layout of the server root and `world/`, `VanillaSaveImporter`, and `WorldPackExporter` |
| [05. Mod compatibility](05-COMPATIBILITY.md) | 64-bit `ulong ModFeatures` (`Capabilities`) + `ClientModApis` (`SMC3`) and the [public Mod Network API](../mod-api/README.md), three mod execution layers, `Full` vs. `Thunderstore` rules, review of all **54** `Sync/Compat/*.cs` files |
| [07. Independent crews and clustering](07-PROXIMITY-REPLICATION.md) | Spatial hash index and Union-Find clustering at 4 Hz, hard dependency edges (including `ModBubbleLinkLease`), leader scoring formula (`+50` hysteresis), `O(N)` bandwidth calculation, 12 edge cases and their resolutions, and acceptance matrix |

See the [architecture overview](#one-client-mod-and-a-portable-worldserver-core) below. Integration points in the existing mod: [CoopBehaviour.cs](../../Runtime/CoopBehaviour.cs), [CoopBehaviour.Session.cs](../../Runtime/CoopBehaviour.Session.cs), [CoopBehaviour.Dispatch.cs](../../Runtime/CoopBehaviour.Dispatch.cs), [MessageDirection.cs](../../Net/MessageDirection.cs).

## One client mod and a portable `WorldServer` core

Instead of separate, incompatible LAN/Steam and dedicated clients, players install **the same `SailwindCoop` plugin** (`Full` or `Thunderstore`). Both modes use the same architecture:

```text
+-------------------------------------------------------------------------+
|                    Unified client (SailwindCoop.dll)                    |
|   Sync/* (Boats, Items, Players, Voice, Compat, Harmony) + UI + Net     |
+--------------------+------------------------------------+---------------+
                     | Mode A: Embedded (internal)       | Mode B: Dedicated
                     v                                    v
        +----------------------------+       +----------------------------+
        |   EmbeddedWorldServer      |       |   Remote UDP socket        |
        |   (in the host's game      |       |   (direct IP or one click  |
        |    over SteamLink/UDP)     |       |    via SteamJoinLink)      |
        +-------------+--------------+       +-------------+--------------+
                      \                                    /
                       \-------- shared contract ---------/
                                        |
                                        v
                     +------------------------------------+
                     |   SailwindCoop.WorldServer (.NET)  |
                     |  - World DB, WAL (0x53574F50), time|
                     |  - Economy, missions, yard, dice   |
                     |  - Bubble clusters and packet relay|
                     +------------------------------------+
                                        ^
                                        |
                     +------------------+-----------------+
                     |  SailwindCoop.Server (.NET 10 CLI)|
                     |   (Win/Linux/Docker, ~50 MB RAM,   |
                     |    no GPU, separate ZIP on GitHub) |
                     +------------------------------------+
```

- **Embedded (`Host this game`):** EmbeddedWorldServer runs the Dedicated world core inside the owner's game. The world is open only while that game runs.
- **Dedicated hosting (`Dedicated`):** The `SailwindCoop.Server` daemon (~5–10 MB, `.NET 10`, [Server/Dockerfile](../../Server/Dockerfile)) runs around the clock on an inexpensive VPS without a GPU or `UnityEngine`. It loads server plugins in isolation (`Server/Plugins/ServerPluginLoader.cs`). `Thunderstore` clients do not download server binaries.
- **One-click Steam access to dedicated servers:** Any online player on an open dedicated server can publish its connection address (`+sailwind_coop_join srv:<host>:<port>`) via Steam Rich Presence. Friends can then select “Join Game” in Steam.

## Assembly dependencies and layer boundaries

| Directory / project | Target | External references | Purpose |
|---|---|---|---|
| `Net/` (compiled into both `.csproj` projects) | `net46` + `net10.0` (`HEADLESS_SERVER`) | `LiteNetLib` only (`UnityMathShim.cs` replaces `UnityEngine.dll`) | Math shims in `UnityMathShim.cs`, `Crc32`, [`MsgType`](../../Net/Messages/Messages.cs) and [routing matrix](../../Tools/ProtocolSmoke/RoutingMatrix.csv), all `*Msg` DTOs (including `200..255`), `Protocol` (163 for the unreleased Dedicated/Embedded main branch), `MessageDirection`, `NetClock`, `ModManifest`, `ModVersions` |
| `WorldServer/` (compiled into both `.csproj` projects) | `net46` + `net10.0` (`HEADLESS_SERVER`) | `LiteNetLib` | `WorldServerHost`, `ServerConfig`, `IdentityStore`, `WorldDatabase`, `WalJournal`, `CheckpointWriter`, `VanillaSaveImporter`, `EconomyEngine`, `ServerDiceEngine`, `SpatialGrid`, `BubbleClusterer`, `HandoverCoordinator`, `RelayRouter`, `ServerModCompatCoordinator`, `ModApiStore`, `ModApiRouter` |
| `Server/SailwindCoop.Server.csproj` | `net10.0` (`LangVersion 9.0`, `HEADLESS_SERVER`) | `LiteNetLib` + sources from `Net/` and `WorldServer/` | Standalone Windows/Linux/Docker console application (`Server/Program.cs`, `Server/Dockerfile`), [ServerPluginLoader.cs](../../Server/Plugins/ServerPluginLoader.cs), `world.lock`, admin console, `--status-file` telemetry |
| `SailwindCoop.csproj` (`Full` and `Thunderstore`) | `net46` (Unity Mono, excluding `Server\`) | `Assembly-CSharp`, `Crest`, `BepInEx`, `0Harmony`, `LiteNetLib` | Game patches, `Sync/*` (including `Sync/Bubbles/*` and **54** files in `Sync/Compat/*`), `ModApi/*`, `Voice/*`, `Avatar/*`, `ClientBootstrapSynthesizer`, `WorldPackExporter`, `EmbeddedHostController` |

## Architectural invariants across layers

| Existing problem | Target design | Documents |
|---|---|---|
| `Role.Host` combines world ownership, network routing, and physics for all vessels | Split these roles into `WorldServer` (world authority, `NetId = 1` without an avatar), `BubbleLeader` (physics for a particular `(BubbleId, BubbleEpoch)`), and `BubbleMember` | 01, 02, 07 |
| Crest has one `Viewpoint` and one `distanceToLand`, and `float32` loses precision beyond 100 km | The `BubbleLeader` always simulates physics within a local radius of ≤ `1350 m` around `(0,0,0)` using native GPU Crest. Empty areas enter `Parked` | 02, 07 |
| `BoatHorizon` disables physics and caches the deck when `distanceToPlayer > 1000 m` | Prewarm before merging bubbles at `R_merge = 900 m`, split at `1350 m`, and patch `BoatHorizon.DistanceCheck`, `BoatMass`, and `BoatDamage` | 02 |
| Global `JoinPause` freezes everyone on join and origin shifts | Join using cached `template.save` + `JoinBootstrapDto` (~20–60 KB) + `CatchUpBarrier` without stopping other bubbles | 01, 04 |
| `MessageDirection` drops `ToHost` on every client | Split traffic into `ToWorldServer` and `ToBubbleLeader`. The server sets the authenticated `SenderNetId` and routes packets to the active bubble leader | 01 |
| `SaveLoadManager.DoSaveGame` and global `PlayerGold` / `PlayerMissions` | Plain `.NET` server DTOs with WAL `0x53574F50`, atomic replacement of `current.manifest`, and a client UI that displays the player profile | 03, 04 |
| 32-bit `uint ModFeatures` limit and growing number of mod-specific `MsgType` values | Reserve `MsgType 173..199`, use messages `200..255`, 64-bit `ulong ModFeatures` + `Capabilities` + `ClientModApis` (`SMC3`), and the public [SailwindCoop.ModApi](../mod-api/README.md) | 01, 05 |
