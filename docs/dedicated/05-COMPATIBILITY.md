# 05. Mod compatibility and all 54 adapters

[Project map](README.md) · [Session and protocol](01-SESSION.md) · [World and bubbles](02-WORLD-AND-VESSELS.md) · [Economy and saves](04-ECONOMY-AND-SAVE.md) · [Mod Network API](../mod-api/README.md)

[MOD_COMPATIBILITY.md](../../MOD_COMPATIBILITY.md) describes the baseline contract for standard co-op in the unified architecture. This document explains how **all 54 files in `Sync/Compat/*.cs`** work with a standalone `.NET` world server and client-side simulation bubbles.

## 64-bit `ModFeatures`, `Capabilities` / `ClientModApis` (`SMC3`) and the `Full` / `Thunderstore` editions

The **64-bit `[Flags] enum ModFeatures : ulong`** replaces the old 32-bit `ModFeatures` ([ModManifest.cs](../../Net/ModManifest.cs), bits `0..32` mapped via `ModCapabilityMap`). New third-party mods can use the public multiplexed [SailwindCoop.ModApi](../mod-api/README.md) SDK without consuming `ModFeatures` bits or requiring new `MsgType` values. The `HelloExt` (`200`) / `HelloExtAck` (`201`) handshake carries:
- **`ModCapabilityEntry[] Capabilities`:** A list of `(Guid, Version, ulong FeatureFlags)` tuples for built-in adapters (`ModCapabilityMap.ClampClientFlags` filters out forged flags).
- **`ModRegistrationRecord[] ClientModApis`:** Up to `64` third-party mods, each with a policy (`ClientOptional`, `SessionSymmetric`, `WorldCritical`), `SchemaVersion`, `ConfigFingerprint` and `PrefabFingerprint`. The server pins these records in `WorldDatabase.Sidecars["compat:pinned_caps"]` under the **`SMC3`** header (`0x534D4333u`), migrating older `SMC2` worlds.
- **`TemplateSha256`:** The hash of the neutral `template.save`.

**Rules for the two client editions:**
- Automatic mod file transfers (`ModManifest` / `ModSyncResult` / `ModFileRequest` / `Chunk` / `End`, `107..111`, [ModSync.Download.cs](../../Sync/Mods/ModSync.Download.cs), [ModTransfer.cs](../../Sync/Mods/ModTransfer.cs), [ServerModSharing.cs](../../WorldServer/Mods/ServerModSharing.cs)) are available in the **`Full`** edition under `#if !THUNDERSTORE` for classic P2P co-op and connections to **`WorldServer` / `Dedicated`** or `Embedded Bubble Host`. The `Full` client requests the `CheckingMods` phase with `HelloExtMsg.ModeFlagModCheck` (`0x02`, leaving `Protocol.Version = 137` unchanged). `SailwindCoop.Server` automatically indexes enabled mods in the web panel's store (`../mods/installed/<id>/{manifest.json,payload}`, reading `[BepInEx.BepInPlugin]` via `PEReader`/`MetadataReader` without loading assemblies) or in `client_mods/` (`ClientModsDirectory`). It sends missing files in chunks over `FileTransferChannel` (`ShareMods = true` by default; hot reload via `reload-mods`) and waits for `ModSyncDecision.Proceed` before applying `PinFirstClientMods`.
- The **`Thunderstore`** edition excludes all mod download code and string literals containing download-related terms (`#if !THUNDERSTORE` + `Tools/scan-strings.ps1`). The client connects with the base `RequestedMode = 1`. If a required mod is missing, the server immediately rejects the connection (`RejectReason.ModVersionMismatch`) and lists the exact mod names and versions to install via a mod manager or the web panel's ZIP modpack.

For the new modding SDK specification, see [docs/mod-api/README.md](../mod-api/README.md) and [05-MODDER-COOKBOOK-AND-COMPAT-MAPPING.md](../mod-api/05-MODDER-COOKBOOK-AND-COMPAT-MAPPING.md).

## Three adapter execution layers

| Layer | Runs on | State and responsibilities |
|---|---|---|
| **1. World server (`WorldServer`)** | Standalone `.NET` runtime (no Unity DLLs) | Required mod map and seed keys, `Refit` and paint schemes keyed by `VesselId + Generation`, additional semantic fields for `ItemId`, server-side wallets, offices and mail, and opaque or typed `sidecars/` persisted in checkpoints and the WAL |
| **2. Bubble leader (`BubbleLeader`)** | Designated client for `(BubbleId, BubbleEpoch)` | Live physics for modded deck systems, `PhysX` for tenders, hooks and sails, cooking over fire, and local spawning of marine life and NPCs within the bubble. Reports results periodically via `BubbleCheckpoint` and `OperationId`. |
| **3. Local client (`Client Local`)** | Each client independently | Free camera, VR controllers, local HUD hints and client-side optimizations. This layer cannot change world time or the server economy. |

## Map, fleet, shipyard and port geometry

| Adapter / file (`Sync/Compat/`) | Layer and shared-world contract | Acceptance scenario |
|---|---|---|
| `WorldContentCompat.cs` | **Layers 1+2.** The server stores a hash of custom prefabs and islands and checks it in `HelloExt` before loading `template.save`. | A missing or reordered prefab causes rejection before spawning. |
| `ScrambledSeasCompat.cs` | **Layer 1.** Region and port offsets are saved by `WorldId` and checked before islands initialize. All bubbles use the same map. | Run two bubbles in different shifted regions, then restart the server. |
| `TerraIncognitaCompat.cs` | **Layer 1.** The server stores the seed, generator version and configuration hash. It rejects clients with a different seed. | A seed mismatch prevents entry. Two crews meet at a generated island. |
| `ShipShuffleCompat.cs` | **Layer 1.** `VesselRecord` fixes the initial placement of boats for sale when the world is created or exported. Joining does not reshuffle them. | A third player joining does not move another player's boat assigned to a port. |
| `ShatteredSeasCompat.cs` | **Layers 1+2.** Modded hull keys are registered by `VesselId` in `template.save` and `VesselsBootstrapDto`. The `BubbleLeader` simulates hull physics. | Two modded vessels meet, undergo `VesselHandover` and return to different archipelagos. |
| `BetterPortsDockSync.cs` | **Layers 1+2.** The server stores dry dock gate state by `PortId + DockKey` and replicates it to the port bubble. A guest disconnecting does not disrupt another player's dock. | Bring two vessels into Fort Aestrin, close the dock and disconnect one player. |
| `MooringLineFixCompat.cs` | **Layers 1+2.** Saved lines and attachment points are restored when a `Parked` boat wakes, before it leaves kinematic mode. | As a player approaches, the berth loads and the moored vessel wakes. |
| `LeopardCompat.cs` | **Layers 1+2.** Bell, gunport and tender state is stored by `VesselId + Generation`. The active bubble simulates volleys, the tender and rowing. The tender gets its own vessel or dependent index within the bubble. | Firing and launching the tender in a shared bubble produce no traffic in a distant archipelago. |
| `ModCompatMath.cs` | **Shared math.** Both the client and the `.NET` server validator check that numeric values and angles are finite. | Unit tests cover `NaN` / `Infinity`. |

Other map and shipyard mods: **CustomIslandAPI**, **Deep Ports** and **Border Expander** contribute to the `template.save` fingerprint and `MapFingerprint`. **Crystal Isles Sail Pack**, **Shipyard Expansion** and **MoreSailwindSails** include the sail and dynamic winch layout in the vessel's `Generation` before `VesselHandover`. **Towable Boats** creates a hard bubble dependency that prevents `BubbleSplit` between the towing and towed hulls. **Anchor Improvements** runs as part of anchor physics on the `BubbleLeader`. See [TerraIncognitaCompat.cs](../../Sync/Compat/TerraIncognitaCompat.cs), [BetterPortsDockSync.cs](../../Sync/Compat/BetterPortsDockSync.cs).

## Sea, climate, NPCs and random encounters

| Adapter / file (`Sync/Compat/`) | Layer and shared-world contract | Acceptance scenario |
|---|---|---|
| `BetterStormCompat.cs` | **Layers 1+2.** The `.NET` server tracks storm paths and phases in `real-space`. Each bubble calculates magnetic fog and local squalls based on its distance from the front. | A storm hits bubble A, misses B, then crosses both as they meet. |
| `ClimateCompat.cs` | **Layers 1+2.** The pressure field is a deterministic function of `WorldId` and the server's calendar day. The `BubbleLeader` computes wind at the vessel's coordinates. | Wind and pressure agree when two bubbles merge and the day rolls over. |
| `BetterNpcBoatsCompat.cs` | **Layers 1+2.** Fishing boat route anchors are stored by region. The `BubbleLeader` handles boat physics and poses in the active bubble. Boats enter `Parked` with the bubble without duplication. | Two bubbles merge near a fishing fleet without duplicating NPCs. |
| `SeaLifeCompat.cs` | **Layers 2+1.** Each `BubbleLeader` spawns transient marine groups (`SeaLife`) in its own waters. [ServerModCompatCoordinator.cs](../../WorldServer/Mods/ServerModCompatCoordinator.cs) remaps their server IDs by `SeaLifeSourceKey(OwnerNetId, RawId)`, automatically **migrates entries when bubbles merge** (`EmitSeaLifeSpawnForMigratedEntry`) and sends `Despawn` to the remaining participants when the owner leaves. | Groups spawn independently in two archipelagos, migrate on merge and despawn cleanly on disconnect. |
| `RandomEncountersCompat.cs` | **Layers 1+2.** The server maintains one registry of random events (`EncounterState`: wreckage and flotsam with persistent loot `ItemId` values, schools of fish, fog and unique whales). The `BubbleLeader` handles local pickups. | Two crews see different events in their respective waters. Wreckage cannot be looted twice. |
| `AlarmClockCompat.cs` | **Layers 1+2.** `ItemRecord` stores the alarm time against the server's world clock. The alarm wakes only nearby sleepers in the same bubble. | The alarm wakes a sleeper aboard the boat without disturbing another archipelago. |
| TimeScale / SimpleTides | **Layers 1+2.** The `.NET` server configuration sets the clock multiplier. Tide height is a deterministic function of server time and port coordinates. | Moor at different ports with different tide heights as the day rolls over. |

See [SeaLifeCompat.cs](../../Sync/Compat/SeaLifeCompat.cs), [RandomEncountersCompat.cs](../../Sync/Compat/RandomEncountersCompat.cs), [ClimateCompat.cs](../../Sync/Compat/ClimateCompat.cs).

## Life aboard, deck equipment, sails and rigging

| Adapter / file (`Sync/Compat/`) | Layer and shared-world contract | Acceptance scenario |
|---|---|---|
| `VittlesCompat.cs`, `VittlesItemState.cs` | **Layers 1+2.** Recipes, fermentation, brine, jars, drying, the mill, the chicken coop and sealed crates are serialized into `SemanticState` in the server's `ItemRecord`. The `BubbleLeader` advances cooking. Serving portions and consuming ingredients use a WAL `OperationId`. | Cook in two bubbles, transfer a finished jar to another boat and restart the server. |
| `BetterStovesCompat.cs`, `BetterStovesDoorCompat.cs` | **Layers 1+2.** The server stores stove heat, fuel, pot and mug contents (`SoupMugState`) and door state by `ItemId`. Pouring and stoking occur in the bubble, with portions confirmed via the WAL. | Close the door and serve soup during a bubble merge and when waking from `Parked`. |
| `BetterFishingCompat.cs` | **Layers 1+2.** The bubble replicates casting (`RodState` `80` / float) and suppresses guest-side catch simulation. Fish caught (`FishCatch`) and fish crates sealed using nails (`ItemOperationRequest` `SealCrate`) are recorded with a WAL `OperationId`. | Fish in two seas at once and deliver crates without duplication. |
| `ClotheslineCompat.cs` | **Layers 1+2.** Drying racks and clothing slots are stored by `VesselId` / `ItemId`. Drying progress reflects bubble weather and catches up using world time when leaving `Parked`. | Hang and remove clothing in the bubble, then check that the state survives parking. |
| `BoatColorsCompat.cs`, `SailCustomizationCompat.cs` | **Layers 1+2.** Hull paint (`BoatColorState`) and sail paint (`SailPaint`) keys are stored in `VesselRecord + Generation` and sent as early as `BubblePrewarm`. | Another vessel shows its correct colors on the horizon and when bubbles merge. |
| `SailDamageCompat.cs` | **Layers 1+2.** The `BubbleLeader` tracks sail wear (`SailDamage`) and records it in `BubbleCheckpoint`. Repairs that consume sailcloth use a server operation. | Tear a sail in a storm and repair it in port while transferring boat ownership. |
| `TentandPlankCompat.cs` | **Layers 1+2.** The server associates tents, tarps (`TarpState`), pallets and plank flooring with `VesselId`/`ItemId`. The `BubbleLeader` handles placement physics. | Move planks and pallets between boats in a shared bubble. |
| `SailorsKeepsakesCompat.cs` | **Layers 1+2.** Stands, lamp hangers and incense are stored in the item's `KeepsakeState`. The `.NET` server marks one-time scene treasures as claimed by `SceneKey + ObjectKey`. Summoning a storm with Mjolnir registers a server storm in the caller's area. | Two crews cannot claim the same treasure twice. |
| `HooksHangMoreCompat.cs`, `HangingHammocksCompat.cs` | **Layers 1+2.** The server stores attachment points (`HookAttachment`, hammocks) with `VesselId + Generation`. During `BubblePrewarm`, they attach once deck colliders are ready and before kinematic mode ends. | A hanging item and hammock survive `VesselHandover` without falling. |
| `ThrowingHooksCompat.cs` | **Layer 2.** The `BubbleLeader` simulates the grappling hook cast and pull (`ThrowingHookPull`). Attaching to a second hull creates a hard dependency that prevents `BubbleSplit`. | Pull a boat or crate closer with a hook during an encounter. |
| `KemyFurnitureCompat.cs`, `BetterTablesCompat.cs` | **Layers 2+1.** Tabletops level automatically on the `BubbleLeader` physics proxy. Items on the table retain their offsets in `BubbleCheckpoint`. | Utensils do not fall through a rocking table when the leader changes. |
| `RadRefinementsCompat.cs` | **Layers 1+2.** Rowing impulses go to the `BubbleLeader`. Chopping wood and rearranging belt items use server operations. Each client handles its own HUD. | Chop wood and row without duplicate credits. |

## Mod economies, profiles and local mods

| Adapter / file (`Sync/Compat/`) | Layer and shared-world contract | Acceptance scenario |
|---|---|---|
| `EconomyOverhaulCompat.cs`, `EconomyOverhaulCompat.Markets.cs`, `EconomyOverhaulCompat.Office.cs` | **Partial support.** In normal operation, the authoritative client calculates the market. The server stores and relays snapshots of the market, the list of cargo pledged as collateral and office state. It does not maintain a server-side loan ledger. The separate `PriceGridV1` pilot is disabled by default and covers only the purchase or sale of a single commodity at one port against an approved price grid. | Test late joins, authority changes and restarts. For the pilot, separately verify exact EO 1.2.4 quotes and trade confirmation in Unity. |
| Dangerous Waters 0.1.2 | **Unverified.** ModApi tests with a neutral item cover part of the infrastructure but do not exercise the original mod's items, NPCs or encounters. | Before claiming support, test content IDs, duplicate simulation suppression, late joins and authority transfers with the original mod. |
| `BetterTradeBookCompat.cs` | **Layer 1.** Batch trades from the book use one server-side WAL transaction without temporary files on the guest's machine. | Disconnecting immediately after clicking “Sell All” does not duplicate gold. |
| `EconomicEventsCompat.cs` | **Layer 1.** The server stores the schedule and active price modifiers by port (`EconomicEventsState`) and delivers them in `EconomyState`/`MarketSnapshot`. | All players see the same events when they open the trade book. |
| `VirtualCrewCompat.cs`, `VirtualCrewCompat.Profile.cs` | **Layers 1+2.** The server manages virtual crew hiring and daily wage deductions in `CrewRecord`. The `BubbleLeader` handles deck duties such as pumping and steering. | The crew persists after the captain leaves. Wages are deducted exactly once per day. |
| `PostalExpansionCompat.cs`, `MissionReworkCompat.cs` | **Layer 1.** The `.NET` server ties postal boards (`PostalBoard`), parcels and warehouse errands to `ContractId` and records deliveries in the WAL. | Different crews deliver mail simultaneously in two ports. |
| `FurstMateCompat.cs`, `FurstMateCompat.Network.cs`, `FurstMateCompat.Patches.cs` | **Layers 1+2.** The server stores pet ownership (`PetState`, `PetRequest`, `Sidecars["compat:pet"]`). `WorldServerHost` routes behavior and interaction requests within the bubble. | Keep two pets on different boats and verify purchases and interactions without ownership conflicts. |
| `PlayerHomeCompat.cs` | **Layer 1.** The server stores house and tavern ownership (`PlayerHomeState`) and items kept in houses in `sidecars/`. | Buy houses and store cargo in different archipelagos. |
| `RadioCompat.cs` | **Layers 2+1.** Radio devices, stacks and track metadata (`RadioState` `167`, `RadioRequest` `168`) replicate within the bubble. The 48 kHz stereo Opus frames (`RadioAudio` `169`) use `Unreliable` without promotion to `ReliableOrdered`. | Listen to the radio inside a bubble and have non-leaders switch stations. |
| `CustomPaintingsCompat.cs` | **Layers 1+2.** `Sidecars["compat:paintings"]` stores painting settings (`PaintingState` `170`) and compressed images keyed by SHA-256 (`PaintingImageRequest` `171`, `PaintingImageChunk` `172` on `Channel 3`), with `MaxStoredPaintingImages = 64`. | A painting on the wall appears for joining players and in new bubbles. |
| `NewBeginningsCompat.cs` | **Layer 2.** The `BubbleLeader` / host releases the starting anchor or hold (`OffshoreHold.RemoveActive`) when another player boards the held starting vessel. | The starting boat is released when a crewmate boards. |
| `VoyageRecorderCompat.cs` | **Layer 3.** Clients assign a deterministic `GameId` in `GameState.modData` (`SessionGateway.IsGuestWorld` / `Dedicated.WorldId`) to keep the ship's log continuous. | A returning guest continues the same world's log. |
| `NandCommandCompat.cs` | **Layers 1+3.** Only operators can run world-changing commands, which are logged and sent via `WorldAdminEnvelope` (`255`). Diagnostic commands stay local. | Ordinary players cannot use the console to grant money or change the weather for everyone. |
| `FreeCamCompat.cs`, `HelmVRCompat.cs` | **Layer 3.** Photo mode, free camera and VR input are entirely local. Photo mode cannot change time in multiplayer. | Use VR and photo mode in one bubble without affecting other players' physics. |
| `MusicModCompat.cs`, `VikingHornCompat.cs` | **Layer 2.** The server relays musical notes (`CrewNote`) and horn sounds only within hearing range and within the same `BubbleId`. | Nearby players hear the sound. It fades out beyond the bubble's radius. |

Information and client-side mods (**CookedInfo**, **ProfitPercent**, **SailInfo**, **ModVersionChecker**, **Furniture Fix**, **Kemy's Navigation Tools**, **Better Lanterns and Lights**, **SailCollisionFix**, **Performance Tweaks**, **RadFixes**, **NANDFixes**) run on clients and do not need to be installed on the `.NET` server.
