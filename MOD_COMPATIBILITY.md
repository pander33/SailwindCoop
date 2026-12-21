# Mod Compatibility — SailwindCoop

## Development scope

Current work focuses on the multiplayer core and vanilla Sailwind. Existing integrations stay in place. New adapters and changes specific to individual mods are on hold. The next phase will extend the shared [Mod API](docs/MOD_API_GUIDE.md) so authors can implement multiplayer behavior in their own mods.

When reporting an issue, please say whether it also occurs with only SailwindCoop installed. The compatibility list below describes existing behavior.

This document lists Sailwind mods that have dedicated co-op integration, mods that work out of the box, known version caveats, guidelines on what other mods are likely compatible automatically, and how mod authors can integrate directly with `SailwindCoop.ModApi`.

Unless noted as **client-side / local only**, every player in a session should install the **same mod versions** (and matching shared-world config settings). In **Dedicated sessions**, `HelloExtMsg` carries 64-bit `ModFeatures` capability flags and `ModApi` registration records, servers enforce `RequiredModGuids` and optional `PinFirstClientMods` (`compat:pinned_caps`, `SMC3`), and `ServerModCompatCoordinator` persists `23` mod compat sidecars across bubble baselines, splits/merges, and failover.

---

## 1. Mods with Dedicated Co-op Integration

| Mod | What Sailwind Co-op syncs / handles | Notes |
|---|---|---|
| **Vittles 1.0.70-beta** | Host-authoritative cutting, skillet and bowl cooking, dry dough and cooked rice balls, soaking salt meat and brine tipping, pot and mug pours, baking, mills, jars, casks, food crate sealing and labeling, and feeding and collecting eggs. World item snapshots carry recipes, ingredient metadata, preservatives, bowl/jar consumption updates, soaking slots, and poultry state across late joins. | Matching Vittles and Better Stoves packages and 10 simulation/shop settings required at join. Guest output collection places the item beside its source. |
| **Dizzy.Clothesline 0.3.22** | Tie, untie, hang, release and spread actions relay through the host. The host sends line and item assignments to late joiners and after changes. | Matching builds and 4 line/hanging settings checked at join. |
| **BetterPorts** | Checks the two port bundles in `BepInEx/plugins/Better Ports/` and `CustomIslandAPI` before joining. Syncs Fort Aestrin dry dock state bidirectionally across host and guests so any player inside the shipyard keeps the dock closed and drained. | Matching builds installed in `BepInEx/plugins/Better Ports/` required. |
| **Crystal Isles Sail Pack** (The Gaff Pack) | Checks its sail bundle, Shipyard Expansion, and the expected sail at index 135. Shipyard refits use the existing sail sync. | Matching builds required. |
| **MooringLineFix** | The host restores ties and rope lengths. The guest applies the existing co-op rope stream while the upstream restore cache is suspended. | — |
| **NANDCommand** | Commands that mutate shared state are restricted to the Dedicated Bubble Leader console. Read-only and personal commands still run on the local console. | No guest command forwarding. Authority effects depend on the existing domain sync. |
| **BetterTradeBook** (Protocol 120+) | Captures bulk trades and cart purchases. The host stages all purchases and checks sale inputs before applying a trade. Protocol 122 confirms trades against a separate co-op checkpoint and leaves the normal backup rotation to ordinary saves. | Requires matching loaded builds. |
| **Economic Events** (Protocol 120) | The host drives event scheduling. Guests apply a snapshot on join, then receive changes to port assignments and event dates. Native price hooks read the synchronized assignments. | Requires matching loaded builds. |
| **Virtual Crew** (Protocol 120+) | `ModFeatures.VirtualCrewTrade` is advertised in the Dedicated handshake (`HelloExtMsg`). A guest relays bail strokes and supercargo sales through the host/leader; guest rosters and payroll persist in per-world `CoopProfile` sidecars and pay from personal funds while the shared wallet is active. | Virtual Crew can be installed per player. |
| **Ship Shuffle 1.0.4** | Guests restore the host's saved sale berths. `Shuffle newly added boats` can assign new berths when the host loads its own save. A guest loading that world uses the saved layout. | For a world with saved berths, the guest's `General / Enabled` must match the host's setting when that world loaded. A mismatch stops the join before writing the guest slot. |
| **Shattered Seas** | Veil Piercer (1.3.1), Sloop (`bt1.1.9`) or Sh’ba (`sb0.2.1`) use the regular boat sync. Co-op reuses their loaded bundles when the scene reloads, compares the boat files when joining, and blocks joining before writing the guest slot if a boat required by the host's world is missing, altered, or unregistered. | Install the same release on every machine in its original `BepInEx/plugins/ShatteredSeasExpansion/` or `BepInEx/plugins/Shattered Seas Small/` folder. Install only one small boat. Remove the legacy `ClipperSaveCleaner.dll` for Veil Piercer to spawn. |
| **Scrambled Seas: NANDbrew Edition 7.3.2** | Guests load the map embedded in the host's save. The guest's map exports are left alone during the join. Region, boat and recovery-port references are rebuilt on scene reloads. | Custom `regions.json` must describe the same regions on both sides. The default works without a local file. Use the same version, island mods and Border Expander on all machines. The `World / Eastwind Fix` setting is compared at join. Changes made with the live scramble command require a fresh save and rejoin for guests. |
| **Better Fishing** (1.7.2) | Modded fish catches route through the existing catch pipeline; bobber movement and line tension run only on the rod holder; fish crate sealing (`HammerCrateSealer.SealCrate`) runs as one host-authoritative compound operation consuming the crate, fish and nails once and creating one sealed crate; stock 1.7.2 shop previews use shared meshes without mutating registered tool prefabs. | Lure swapping is not supported on Dedicated servers yet; attempting it leaves the current lure unchanged. Solo lure swapping is unchanged. Use matching Better Fishing packages and shared shop/price settings (checked at join). Stock 1.7.2 crate prefabs (slots 802 and 806–808) share one mesh whose runtime name depends on the loaded port; Sailwind Co-op accepts all five exact stock names on join. |
| **PowerfulOar** (1.1.5) | Scaled oars (Big Oar, Huge Oar, BFO 5000) carry their adjusted `rowForce` and `maxBoatSpeed` through `ItemSync`; guest reverse rowing (`Q` key) forwards reverse thrust direction to the boat simulator; picking up the Bone Island BFO 5000 display item authors it across the crew and clears any unpicked local display copy. | Install the same PowerfulOar version on all players. |
| **Better Storm** (1.2.5) | Host drives the 9 custom `WanderingStorm` clones (positions, enabled mask, active flags, Magnetic Mist); guests interpolate storm positions and keep local cloud/mist rendering relative to their own camera, restoring local config on disconnect. | Requires matching loaded builds on host and guests (enforced at join). |
| **Climate** | Host generates daily pressure cells and pressure-system wiggles and broadcasts them (`ClimateState`); guests suppress local randomization and rebuild the derived wind field once the synced day matches. | Requires matching loaded builds and all 5 shared calendar/wind settings on host and guests (enforced at join). |
| **Hanging Hammocks** (1.2.0) | Restores live hanging geometry from `ItemDetails` after the remote pose and physics twin are ready. Keeps physical support drops host-authoritative once the restore window closes. | All players need the mod. Dedicated checkpoints and cold wake-up do not preserve hammock geometry. |
| **Alarm Clock** (0.3.0) | Syncs chronometer alarm settings (`Minute`, `Enabled`, `NextDue`), ring dismissal, late-join baseline, and waking the crew from shared sleep through `SleepSync`. | All players must have the mod installed. |
| **TimeScale** (1.0.2) | `EnvironmentSync` carries the host's `Sun.initialTimescale` in `EnvState` and restores the guest's local base speed on disconnect. | Works automatically when installed on the host. |
| **Throwing Hooks** (1.0.0) | Relays grappling-hook tethers (`ThrowingHookPull`) to host or Bubble Leader `FixedUpdate` physics with per-target contention checks, lease expiry and release on disconnect (including dedicated disconnect cleanup); registers harpooned fish as client-authored items. | Requires matching loaded builds on all players (enforced at join / capability handshake). |
| **Sail Customization** (`SailEmblems`) | Syncs committed built-in sail emblems/patterns (`SailPaint`) by stable sail key across refits and late join (custom local PNG files remain local). | All players must have the mod installed. |
| **Sea Life** (0.1.20) | Bubble Leader drives natural wildlife spawns and streams species, scale, male orca variant, pose/velocity and animator state (`SeaLife`); other players suppress local natural spawns and render interpolated wildlife ghosts. Server/bubble sessions persist via `compat:sealife` (`SidecarSeaLife`) with stable ID remapping, bubble split/merge migration (`ServerModCompatCoordinator`), and despawn on disconnect. (`RandomEncounters` whales stay on their own stream.) | All players must have the mod installed. |
| **Terra Incognita** (0.1.1) | Verifies the build and generation settings, then loads a temporary copy with the host's seed. Commits the guest slot only after the generated islands match. | All players must have the same build and world settings. If a guest already generated a different Terra Incognita world in the same process, restart and join from the title screen. |
| **HelmVR** (`com.skeptic043.sailwind.helmvr`, 0.11.0) | Bridges VR hand pointers and rotary grabs (`VrHandInteractor`, `VrRotaryController`) into `ControlsSync`, `ItemSync`, `PlayerHands` and `InputScopePatches`, guarding dual-hand held-item, crate (`CrateInventoryButton.OnActivate`), cargo hold (`CargoCarrier.WithdrawItem`) and belt slot (`GPButtonInventorySlot.OnActivate`) withdrawals against conflicts; excluded from `ModSync.BuiltInExcludes` so VR and non-VR players can join together. | Optional per player. |
| **Mission Rework** | Relays guest deliveries from the port staging area (`MissionPatches.portLists`) through `MissionSync` (`StagedCargo`). | Requires matching loaded builds on host and guests when enabled (enforced at join). |

### Added in 0.20.0 (develop)

| Mod | What Sailwind Co-op syncs / handles | Notes |
|---|---|---|
| **Sailwind Radio** (`local.sailwind.radio`, 1.7.3) | `SailwindCoop.CoopStatus` (`InSession`, `IsCaptain`), `RadioPowerButton`/`RadioActionButton`/`RadioVolumeKnob` in `InteractionPolicy.Local`, host or Bubble Leader device/playback state and stack chains (`RadioState` 167, `RadioRequest` 168), action/knob/stack/unstack forwarding, late-join track metadata (`Title`/`Artist`/`Album`), and real-time 48 kHz stereo Opus audio streaming (`RadioAudio` 169 via `RadioAudioWorker`). Dedicated/bubble sessions track per-bubble playback state in `ServerModCompatCoordinator` (`_radioByBubble`). Shop stalls sync natively via `ShopSync`. | Optional for clients (`ModFeatures.SailwindRadio`), though all players need the mod to see/hear radios. |
| **Custom Paintings** (`com.skeptic043.sailwind.custompaintings`, 0.2.4) | `MenuButton` in `InteractionPolicy.Local`, runtime attachment of `PaintingPicture` on newly spawned/bought paintings (plus `Store` fallback for distant boats), suppression of remote `RandomPictures`, host or Bubble Leader image selection/slideshow/fit/rotation/filter/background sync (`PaintingState` 170), and SHA-256 cached 1024 px downscaled JPEG/PNG chunk transfer over `FileTransferChannel` (`PaintingImageRequest` 171, `PaintingImageChunk` 172). Dedicated servers store metadata and LRU-cached image payloads in `compat:paintings` (`SidecarPaintings`, up to `64` images / `16 MB` total). | Optional (`ModFeatures.CustomPaintings`); synced images cache locally under `BepInEx/cache/SailwindCoop/Paintings`. |
| **New Beginnings** (`com.skeptic043.sailwind.newbeginnings`, 1.9.1) | Checks `SessionGateway.IsHostOrBubbleLeader` and `SessionGateway.SimulatesBoat` before releasing startup `OffshoreHold` whenever a remote crewmate boards the held starter boat; excluded from `ModSync` (`BuiltInExcludes`) because it only configures initial game starts. | Host/leader or per-player start modifier; other players need not install it. |
| **Voyage Recorder** (`com.skeptic043.sailwind.voyagerecorder`, 0.4.7) | `BoardButton` and `CapitalBoardButton` in `InteractionPolicy.Local`, and seeds a deterministic 12-hex-char `GameId` derived from `DiceJournal.SaveKey` (or `Dedicated.WorldId` fallback on Dedicated Server when `SaveKey` is absent) during `LoadModData` so all players record matching voyage histories; excluded from `ModSync` (`BuiltInExcludes`). | Optional per player; all players record independently under the shared world `GameId`. |

### Added in earlier releases (0.7–0.10)

| Mod | What Sailwind Co-op syncs / handles | Notes |
|---|---|---|
| **Economy Overhaul** (1.1.5 / 1.2.0 / 1.2.2) | Host-owned finances (loans, boat ownership, financed cargo guards), shared markets/currencies/demand events, trade offices (1.2.0+), trade book sales & offline receipts, mission crate modifiers, hull plank repair, pole pushing, and attached plank/pole resizing. | Host and guests must run the same Economy Overhaul version (do not mix versions). `Visible traders` setting is checked at join. |
| **Shipyard Expansion** | Custom sail data (flip, texture, scaling) during shipyard refits, saves and late joins. | `Add lug sails` and `Link topmasts` settings are checked at join. |
| **Towable Boats** | Keeps towed boats under host physics authority (including during shared sleep) and treats towing cleats as mooring points rather than generic deck buttons. | `Small boats can tow` setting is checked at join. |
| **Anchor Improvements** (v2.0.0+) | Guest anchor throws are forwarded to the host with matching throw power; `Resize brig anchor` setting is checked at join. | **Requires v2.0.0+ (GitHub).** Legacy Thunderstore v1.1.7 is incompatible with Sailwind 0.40+ co-op anchor sync. |
| **HooksHangMore** (2.2.3–2.3.1) | Custom non-`HangableItem` hook attachments (rods, brooms, chip logs, quadrants, knives, hammers, oars, anemometers, anchors) sync live across the crew and on late join. Client-side hooked-rod fishing catch rolls and hanging-food drying postfixes are suppressed so only the host/leader simulates them. | Standard hangable items (buckets, kettles, pots, mugs, fish) already sync via vanilla `HangableItem`. |
| **Sail Damage** | Host-authoritative sail damage snapshots, guest cloth repairs, yard repairs and late-join resync. | Non-idempotent repair deltas are protected against double-application on timeout. |
| **Postal Expansion** | Shared host mission board, special mail, letter drop-offs, gold payouts and reputation penalties. | Host and guests must use the same Postal Expansion version. |
| **FurstMate** (0.9.6) | Host or Bubble Leader owns pets (dog, cat, booby), persisted in Dedicated bubble sessions via `compat:pet` (`SidecarPet`) and `CoopProfile.DogPurchases`, handling feeding, commands, taming/purchase recovery across reconnects and late-join snapshots. | Separate-wallet purchases keep their recorded charge and recover host/leader results on reconnect. |
| **MusicMod** | Crew instrument notes and sustained sounds follow the player holding the instrument. | Plays across all nearby crewmates. |
| **Viking Horn** | Horn blasts and sustained sound follow the player blowing the horn. | Plays across all nearby crewmates. |

### Added in 0.11.0 (Protocol 116)

| Mod | What Sailwind Co-op syncs / handles | Notes |
|---|---|---|
| **BetterStoves** | The host applies pours into mugs and ladling from boilers into pots. Item snapshots include oven door state and the existing cookware and fuel connections. The mug component carries nutrition, heat and spoilage. | Cabin Stove & Galley Range capacity/burn settings are checked at join. |
| **Boat Colors** | Live hull, cabin/roof and trim repaints and color resets sync across the crew and to late joiners. | Sail color settings (`Use Custom Sail Colors`, `Custom Sail Color 1/2`) are checked at join. *Upstream note:* Boat Colors 0.2.2 throws an NRE on startup if `Use Custom Sail Colors` is left `false`. |
| **Tent and Plank** | Guest wood-plank hull repairs, bundle unbundling, pallet cutting, canvas pack consumption/spawning and canvas tarps (tie, repair, untie) sync across the crew. Tarp updates carry only tarp records, so they never reset other players' cargo condition or half-placed tie spots; if two players edit tarps at once the host's set wins. `TarpKnot` buttons stay local so deck button hashes remain stable. | Plank repair, tarp wear and cargo water/fragile damage settings are checked at join. Picking up an item with tarps tied to it unties them for everyone. |
| **Sailor's Keepsakes** (`AdornosMod`, 1.1.0) | Sword, helmet and lamp display racks (`EspaderoItem`, `SoporteItem`, `SoporteLamparaItem`) attach/detach across the crew; lantern pole height adjustments (`esPoste`) stream live while held and revert local key bleed on remote-held poles; incense smoke toggles relay through the host; Mjolnir summons the storm around the player who raised it, with lightning and thunder for crewmates nearby (the cooldown starts only when the host confirms). | Hidden treasures appear for everyone at their configured spot; the first player to pick one up takes it for the whole crew (the others' copies vanish and are marked found), and it becomes a normal shared item. Late joiners receive current rack attachments and lit incense state. |
| **RadRefinements** | Continual rowing strokes on clients and belt slot swaps (`SwapItems`). Knife container-to-firewood cutting is not supported in Dedicated multiplayer. | Dedicated worlds block the recognized cutting action before it changes items. HUD readouts, pipe/tobacco and personal needs multipliers remain local. |
| **Kemy's Furniture** | `AutoLeveler` pose adjustments broadcast to the crew via `ItemSync`; custom furniture prefabs, shops and `CrateInventory` storage sync natively. | All players must have the mod installed. |
| **BetterTables** | Unlocks `AutoLevel` tabletops while carried by a remote player so tabletops re-level cleanly when placed on a differently sloped deck. | All players must have the mod installed. |
| **MoreSailwindSails** | Refreshes `ControlsSync` automatically when dynamic `OwnedWinch` mounts are created or swapped; custom sails and shipyard refits sync natively. | `ForceSheetFallbacks` setting is checked at join. |
| **SimpleTides** | Deterministic tide height stays aligned automatically because `EnvironmentSync` already syncs sun time and moon phase. | All 12 solar, antipodal and regional tide/offset settings are checked at join. |
| **FreeCameraAndWaterCollision** | Keeps Photo Mode time-of-day previews local (host Photo Mode no longer shifts the sky for guests, whose clock keeps running at the normal rate; client snapshots no longer fight the slider) and defers `HostPauseSync` control restore until free camera exits. | Local-only mod; safe to install on only one machine. |
| **Player Home** | Host owns the sidecar save (`ModSave`) and warehouse item capture/restore (restored `ShipItem`s replicate via `ItemSync`). Home/tavern ownership syncs on join and on live `HomeBuyButton` claims; guests suppress local sidecar I/O and duplicate item restores. | 8 claiming/radii/persistence settings are checked at join. |
| **BetterNPCBoats** | Host or Bubble Leader simulates the pooled regional fishing boats (`BetterNPCFishingBoat`) and streams poses, velocities, lanterns, pilot/fisherman visibility and sail animation at 5 Hz; other peers slave fishing boat bodies kinematically (cooperating with `BoatHorizon`), with bubble persistence in `compat:fishingboats` (`SidecarFishingBoats`). | All players must have the mod installed. |
| **RandomEncounters** | Host or Bubble Leader drives encounter generation and save restore (persisted in bubble sessions via `compat:encounters` / `SidecarEncounters`); other peers suppress local RNG timers and `LoadEncounter`. Standard flotsam syncs via `ItemSync`; asset-bundle wreckage, Dense Fog, Fishing Bonanza (seagulls + guest catch boost), Intense Storm Crest wave/lightning/rain overrides, and SeaLifeMod whales stream across the crew (including late join). | `Control SeaLifeMod spawns` setting is checked at join. |
| **HMS Leopard** | Base hull, sails, winches, anchor, mooring and damage sync natively; dedicated adapter syncs the ship's bell, lower/upper/quarter gunport groups (gunport `GPButtonTrapdoor`s stay `InteractionPolicy.Local` with overflows/masks/triggers synced by the adapter), cannons and carriages (single & broadside push/pull/fire), cutter launch/hoist, cutter rowing (`OarController` forces on boat simulator + remote oar visuals), and late-join snapshots (persisted via `compat:leopard` / `SidecarLeopard` on servers). | All players must have the mod installed. |

---

## 2. Compatible Out of the Box

These mods were audited against Sailwind Co-op's sources and need no adapter:

- **SailwindModdingHelper** (`2.1.1`) — helper library and event hooks; compatible as-is (note that mods storing separate sidecar files via `ModSave` outside `SaveContainer` still need their own sync if those files represent shared world state).
- **CookedInfo** (`1.2.3`) — local food/soup tooltip text; reads fields already synced by `ItemSync`.
- **ProfitPercent** (`1.2.1`) — local `EconomyUI` profit columns and standard receipt printing.
- **SailInfo** (`1.2.1`) — local winch/rudder/boat HUD; works accurately on clients because `BoatSync` restores kinematic boat velocity after each physics step.
- **ModVersionChecker** (`1.3.3`) — local title-screen version notice; no menu hierarchy collision.
- **Furniture Fix** (`1.1.3`) — local pickup/insert crouch gating; does not interfere with remote `ItemSync` cargo loading.
- **Kemy's Navigation Tools** (`1.2.2`) — standard `ShipItem`/`ShipItemLight` prefabs and visual needle scripts; syncs natively when installed on all machines.
- **Better Lanterns and Lights** (`1.1.3`) — local flicker visuals and belt lantern toggling via standard `ShipItemLight.OnAltActivate()` / `SetLight()`.
- **SailCollisionFix** (`1.1.3`) — shipyard placement collision relaxation; final `SaveSailData` applies cleanly via `ShipyardSync`.
- **Performance Tweaks** (`1.1.0`) — local CPU/rendering optimizations; compatible with `DirtSync`, `ItemSync` and `ShopSync`.
- **RadFixes** (`1.3.4`) — bug fixes and scene shopkeeper fixes; compatible when installed on both sides.
- **NANDFixes** (`1.4.4`–`1.5.0`) — bug fixes; compatible with Sailwind Co-op's kinematic boats and anchors (*upstream note:* its `Ambient Occlusion fog fix` option can throw an NRE in `Plugin.Update` during loading screens — disable that option if you see log spam).
- **NANDTweaks** (`1.7.6`) — QoL tweaks; Sailwind Co-op registers `BoatDamagePatches` prefixes at `Priority.First` (and postfixes at `Priority.Last`) so guest bailing still syncs when `bailingTweaks` is enabled.
- **Save Cleaner** (`0.4.1`) — cleans invalid entries from `SaveContainer` on load; safe in co-op without an adapter.
- **Deep Ports** (`0.3`) — deterministic startup harbor terrain/mesh swap; compatible when installed in `BepInEx/plugins/Deep Ports/` on every player (hardcoded asset bundle path).
- **ModSaveBackups** (`1.2.0`) — sidecar backup library for `SailwindModdingHelper.ModSave`; safe by itself, though sidecar files are not streamed with the world save (each consumer mod needs its own adapter, such as `Player Home`).
- **Drop Safety** (`0.1.3`) — personal drop/pickup safety guards; excluded from `ModSync` (`BuiltInExcludes`).
- **Easy Sweeper** (`0.1.5`) — personal junk sweep QoL mod; excluded from `ModSync` (`BuiltInExcludes`).
- **Receipt Alert** (`0.1.2`) — local UI notification for printed merchant receipts; excluded from `ModSync` (`BuiltInExcludes`).
- **Scrambled Seas World Generator** — `ModCatalog.IsScrambledSeasExport` ignores `scramble_*` and `scrambled-seas-*` exported files plus `islandCoords` and `islandCoords_prev` during Scrambled Seas manifest checks.

---

## 3. Which Other Mods Are Likely Automatically Compatible

Even if a mod is not listed above, it will **usually work out of the box** with Sailwind Co-op if it falls into one of these categories:

- **Purely local / client-side mods** (safe even when only one player has them installed): HUD overlays, extra tooltips and instrument readouts, compass/chart/clock annotations that only change display text, camera tweaks, audio/music replacements, weather visuals, lighting/shader/color tweaks, hotkeys, UI layout fixes, and local CPU/rendering performance mods.
- **Standard-API content mods** (must be installed with the same version on **all** players):
  - New items built as standard `ShipItem` / `SaveablePrefab` prefabs sold through vanilla `ShopItemSpawner`s (including standard `ShipItemFood`, `ShipItemBottle`, `ShipItemLight`, `ShipItemCrate` with `CrateInventory`, `HangableItem`, and `ShipItemStove`).
  - New sails or shipyard parts registered through vanilla `PrefabsDirectory` / `SaveableBoatCustomization` / `Mast.LoadSail` without custom per-frame physics scripts.
  - Static island/port geometry and visual/collider tweaks (such as port or harbor layout mods) when every player loads the exact same scene assets.
  - Deterministic world-state mods whose output depends only on synced vanilla inputs (wind, sun time, moon phase, waves, or host-saved `GameState.modData` that does not change mid-session).

By contrast, a mod **usually needs `SailwindCoop.ModApi` integration (Section 4) or a dedicated adapter** (and may desync without one) if it:
- Mutates `GameState.modData` or custom world objects live during a session (e.g., building structures, painting hulls, spawning world encounters or custom NPC ships);
- Stores shared world progress in external sidecar save files outside Sailwind's `SaveContainer`;
- Implements custom item attachment/docking systems that bypass vanilla `HangableItem`, `CrateInventory` or `GPButtonInventorySlot`;
- Lets clients directly spawn (`Instantiate` + `RegisterToSave`) or destroy (`DestroyItem`) items, apply forces directly to kinematic client boat `Rigidbody`s, or modify host-authoritative hull damage/economy/storms outside vanilla methods.

---

## 4. Building Co-op Native Mods (`SailwindCoop.ModApi`, current Dedicated protocol 143)

With **Dedicated protocol 143**, external BepInEx mods no longer require bespoke adapters inside `SailwindCoop.dll` to replicate custom state, custom messages, or media in Dedicated sessions. See [docs/MOD_API_GUIDE.md](docs/MOD_API_GUIDE.md) and [Tools/ModApiSdk/README-MOD-API.md](Tools/ModApiSdk/README-MOD-API.md) for the complete SDK reference across all three integration tiers:

1. **Tier 1 — Zero-dependency session awareness (`Tools/ModApiSdk/CoopModBridge.cs` & `CoopStatus`)**:
   - Read `SailwindCoop.CoopStatus` (`InSession`, `IsCaptain`) directly or drop the single C# 5.0 file `Tools/ModApiSdk/CoopModBridge.cs` into any BepInEx mod project (`ModApiBridgeEntry` reflection delegates with automatic no-op fallback in solo play — zero compile-time reference to `SailwindCoop.dll`).
2. **Tier 2 — Managed client networking & replicated state (`SailwindCoop.ModApi`, `MsgType 223..228`)**:
   - Multiplexes mod traffic over six protocol messages (`223..228`, including unreliable `ModPacketUnreliable = 224`) routed by `(uint ModId, ushort MessageId)` with `HelloExtMsg` capability registration and `SMC3` compatibility pinning (`ClientOptional`, `SessionSymmetric`, `WorldCritical`).
   - Replicated key-value and transactional state (`IModStateClient`) persists across world restarts in `WorldDatabase.Sidecars["modapi:v1"]` (`SMA1` container via `ModStateStore`, plus WAL replay on Dedicated servers) with server-enforced quotas and leases in `ModApiRouter`.
   - Exposes `IModAuthorityView`, `IModNetChannel`, `IModCoordService` (floating-origin & boat-local coordinate helpers + `IModNetInterpolator`), `IModEntityService` (safe boat/item lookup & custom prefab registration), `IModBubbleService` (`ModBubbleLinkLease`), and `IModStreamService` (binary/media transfers), all isolated by `ModFaultTracker` runtime fault guards.
3. **Tier 3 — Pure `.NET 10` server plugins (`ISailwindServerPlugin` in `server_plugins/`)**:
   - Dedicated server operators with `EnableServerPlugins` enabled can deploy pure `.NET 10` assemblies implementing `ISailwindServerPlugin` inside `server_plugins/` (`ServerPluginsDirectory`) for server-side validation, custom persistence, economy hooks, or headless world rules.
