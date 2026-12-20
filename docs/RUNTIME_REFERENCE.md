# Runtime reference

Current implementation: plugin 0.20.0 (Dedicated / Embedded protocol 143; Classic LAN / Steam protocol 142), Sailwind 0.41.1 / 1.0.x. The Hello handshake compares
the players' `Major.Minor` game release line before the host sends the world; hotfix patches within one line
(such as `1.0` and `1.0.1`) pass `Hello` and are verified through `SaveLoadManager.gameVersion`, `ModSync`,
and `JoinWorldManifest` (which rejects `PrefabsDirectory` drift when both peers run identical mod sets). Note
that format/slot checks catch save and item differences rather than gameplay code or physics rule changes between
hotfix patches.
For the project overview, see the [repository README](../README.md).
The locally maintained status notes record verification results and the only active task list.
Protocol numbers within subsystem descriptions identify when a feature was introduced.
Paths inside code spans are relative to the repository root.
Dedicated WorldServer & Bubble Authority architecture specs are in [Dedicated multiplayer](dedicated/README.md) and summarized in [WorldServer, dedicated mode, and Bubble Authority](#worldserver-dedicated-mode-and-bubble-authority).

**Client trust.** The host fully trusts connected
clients. Do not add eligibility checks or numeric checks of request values. The only checks are the
sender's handshake, the PlayerState NetId matching its sender, object index bounds/null, and packet
format. `MessageDirection` rejects a packet sent in the wrong direction; that is a format rule, not
a gameplay one.

**Addressing.** Controls, anchor, mooring, damage and interactions have a separate context per
owned boat (`BoatContexts<T>`). Packets carry `BoatIndex` plus an object index; `LayoutHash` is
diagnostic only. Layout-indexed messages carry `Generation`: after a shipyard refit, hull domains
resume behind a generation barrier and a targeted context rebuild. `BoatAuthority` keeps guest
poses only to decide which distant boats stay active.

**State is sent on change.** Controls, anchor, mooring, damage, storms, items, instruments and the
mission journal go through `ChangeStream` or revisions. The one exception is hull damage: the host
also resends it unchanged every 30 s (`BoatDamageSync.RefreshSeconds`). A freshly bound receiver asks once with
`ResyncRequest` (105). Request and revision counters are session-wide; a pending request times out
after 5 s.

**Events come from interactions only.** An interaction event arises from real input, a hold, or a
domain handler. Snapshots, initial sync, pose streams and echoes are not actions and never replace
the last-action diagnostics (`MooringState.IsInteraction`, `SpawnObject.IsSnapshot`,
`InteractionContext`).

**Held things are protected from snapshots.** A rope, winch, anchor, mooring part, folded item or
orb in the local hand is not overwritten by incoming state. Mouse and sticky grab, rope divergence
and quick-release are supported.

Domain notes:

- **Winch cranks:** rope length (`RopeController.currentLength`) is authoritative; winch crank angles
  are never sent over the wire. Each machine derives handle rotation locally from length changes
  (`Sync/Boats/ControlsWinches.cs`, `Sync/Boats/WinchCrank.cs`) with exponential smoothing (~50 ms),
  gating drives on `SessionGateway.IsGameplayConnected(_net)` (covering P2P, Embedded Bubble-Host, and
  Dedicated), skipping drives while locally held, syncing `lastAngle` via reflection, and resetting
  accumulation on length jumps > `WinchCrank.JumpLengthForGear(gearRatio)` (clamped `[0.25, 0.75]` for
  `MaxStepDegrees = 540°` so quick-release on low-gear winches animates while load/refit jumps reset).
- **Bilge pump:** actual movement and effort travel through the host. Pump visuals use the
  saveable hull index, including unowned hulls; the host applies pumping to water on owned hulls.
- **Hatches:** `HatchState`/`HatchOpen` with deferred application after an interaction; a one-time
  `HatchSnapshot` on join or for a new hull. Hatches outside the fleet toggle locally.
- **Mooring:** waits for the acknowledgement of the last `RequestId` and for the rope or reel to be
  released. An unavailable dock is acknowledged with `StateAvailable=false`; a client without the
  dock defers application. Rope ends and the length reel are carried through `MooringCarry`.
  In 0.41, dropping an end near a bollard uses the same Moor request as a targeted throw.
  On 0.41.1, the drop of a freshly untied end only considers bollards closer than 1 m,
  matching the game's `justUnmoored` rule. The explicit throw still selects its own target.
  A relayed drop returns the end to the deck if the Moor request is still waiting for its dock.
  Requests with a dock identity wait for that identity. Position lookup is used for messages
  without an identity.
  Game 0.40.1 parents a moored rope to `Refs.shiftingWorld` (0.40: under the dock's spring), so
  `MooringSync.DockFor` takes the dock from the spring's GameObject, never from the rope's parent.
- **Anchor:** bound through `RopeControllerAnchor.joint` (`Anchor.Awake` moves it above the hull).
  `AnchorRequest` (88) carries pickup, held pose and drop: boat-local on the holder's own deck,
  real-space on shore and on drop. `Anchor.ExtraFixedUpdate` is suppressed only on the remote copy;
  free physics stays with the host. That method is the only writer of `RopeControllerAnchor.canPull`,
  which the winch needs to take a pull, so `AnchorState` carries the host's value (Protocol 112)
  and a client writes it into its rope. Pickup and drop, local or remote, empty the anchor's
  `groundedCols`: a carried anchor is a trigger and gets no `OnCollisionExit`, so the list kept
  the seabed or dock and the host dug a guest's dropped anchor in mid-air (`ForgetGround`).
  The high `anchorDrag` is applied on pickup only when the anchor was set. For a local pickup,
  the game's `ExtraFixedUpdate` reduces the drag while the anchor is carried. For a guest's
  pickup, the host suppresses that method and leaves drag alone on subsequent hand poses. On
  drop or guest disconnect, the host subtracts the decay for the time spent carrying the anchor,
  with `anchorDragUp` as the minimum (`MeltCarriedDrag`).
  Every player hull in game 0.39 has exactly one anchor (asset inventory), so binding the first
  one covers them all.
- **Held item wall check (client):** an item in a client's hand is a puppet, but its proxy is a
  kinematic trigger placed into the walk copy each frame (`HeldItemProbe`), as the game's held
  proxy is. The game's `PickupableItemCollisionChecker` then sees walls, `GoPointer` pushes a big
  item out of them and refuses a drop inside one. `SetPuppet` leaves that proxy alone while it is in
  the hand. Without the probe a guest could put a crate inside the hull; the host woke its physics
  there and `BoatMass` threw the boat's centre of mass with it.
  Free cargo (big items, crates, trade goods with `Good`) keeps a solid kinematic proxy that
  follows its item (`_solidCargo`, decided in `ApplyRemote`), so the hand stops at cargo on deck
  too, and the guest's character collides with it as in single player. `SetPuppet` and
  `MoveProxyToItem` read the set, so these colliders are not switched off and on every frame. The
  hand's checker drops colliders that were switched off (`PruneCollisionChecker`): they send no
  `OnTriggerExit`.
- **Pushing with full hands:** nobody pushes a boat (hull, dock or sail push control) with cargo
  (`ItemSync.IsCargo`) in his arms; host and client follow the same rule, and a small item does
  not stop a push. The game itself does not stop it. `InteractionSync.ShouldBlockPushWhileHolding` skips the push control's
  `ExtraFixedUpdate` on the pushing machine; the host applies a client's push from its request,
  not through that method. Wheel, winches and other controls stay usable with an item in hand, as
  in the game.
- **Items:** full ordered item state with revision, acknowledgement and tombstones. Compound
  operations (cutting, elixirs, oakum, oil, candles, tobacco packs) go through
  `ItemOperationRequest`/`Result` and apply once. Typed components cover food, soup, kettle, stove,
  fuel and pipe. `ShipItemFoldable` applies `amount` through absolute Fold/Unfold. Values the
  host's world moves every frame (drying, spoiling, a burning log) get a new revision only after
  a step or at a mark the game reads (`ItemAgeing`). A log in a stove is the stove's child with
  no pose of its own (`ItemComponents.PlaceFuel`). A tilted pot is emptied by one machine only —
  its holder's, or the host's (`ItemSync.OwnsDrain`) — and its level goes as item state.
  Crate moves wait for the item and the affected crates' rigidbodies before calling vanilla
  insert or withdraw. Both vanilla methods recalculate mass after changing membership.
  Guests retry through the item-state queue. The host gives a delayed crate request up to two
  real-time seconds and acknowledges the actual state, including when a later action supersedes
  the request. Compound operations stage newly created crate items before committing changes,
  so the items' rigidbodies can initialize before insertion.
  Drying, spoiling, the heat left after the stove, a soup's spoiling and the fuel of a burning
  lamp or log belong to the host's world: the host does not take them from a drop or from a
  report of a held item (`ItemComponents.PreserveWorldOwned`, `ItemDetails.TakeWorldOwned`), and the
  holder takes only those from host states (`ItemComponents.ApplyWorldOwned`). `Sync/Items/ItemStreamPolicy.cs`
  adds two-tier resting wave-rock hysteresis on deck (`2.5 cm / 18°` wake threshold vs `5 mm / 1.5°` active),
  AOI throttling (`15 Hz` within `30 m` or on occupied boats, `~5 Hz` / `0.20 s` at `30..90 m`, `0 Hz`
  `DeferredFarSync` beyond `90 m` on unoccupied boats with `1.5 s` quiet flush), and client-side Crest
  wave-bobbing offload (`ClientFloatingOnCrest` using hydrostatic draft + `SampleHeightHelper`, with
  `<= 0.4 Hz` `SendOceanDriftCheckpoint` horizontal updates `> 35 cm`), while `ItemSync` runs
  non-blocking `PendingDrop` ground ballistics (`0.60 s` window) on throws and drops. Protocol 120 guests send a
  field mask and the effects of the operation on existing items. The host merges them with the
  live state after dependencies are ready. It calculates drinking, ingredient spoilage and lamp
  oil transfer using current values. Sealing names its nail input separately. New items and
  confirmed results still carry full states. The cached result is resent for duplicate requests.
  Protocol 121 sends salt consumed by the operation and subtracts it from the host's current amount.
  Protocol 122 also sends the food identity. The host recalculates both the salt spent and the
  food's salted fraction against the current supply and the food's own requirement.
- **Client's boat copy:** `BoatDamagePatches` skips `Impact`, `Overflow` and `DailyDamage` on a
  hull `BoatSync` drives and puts `waterLevel`/`waterIntakeChunk` back after `BoatDamage.Update`;
  the pump and the bucket change water outside `Update`. `Sync/Boats/BilgeWaterVisualMath.cs` and
  `BoatDamageSync.SyncClientWaterVisuals` drive the client's kinematic `BoatDamageWater` scale,
  renderer visibility (`EffectiveLevel > 0.02`), `joint.connectedAnchor`, horizon-aligned world rotation,
  and level smoothing (`_localPumpHoldUntil`) without unfreezing the joint. Under WorldServer/Bubble
  authority, `Sync/Boats/BoatActivityPatches.cs` overrides `BoatHorizonPerformanceSwitcher.SetHidden`,
  `BoatHorizon.DistanceCheck` (`closeToPlayer = true`), and `BoatMass.Update` so all simulated bubble
  hulls past `1000 m` retain physics and cargo mass instead of restricting updates to `GameState.lastBoat`.
- **Instruments, charts, dirt, orb:** watch/quadrant/scroll targets, chip log and fishing rod child
  poses, chart marks per map instance, hull dirt by UV stroke with a chunked PNG result, wind totem
  orb carry and the actual cast. Dirt is addressed by saveable scene index and surface index
  (`-1` for the primary cleanable, otherwise its index in `extraCleanables`). A joining guest
  buffers incoming textures until the host's world has loaded.
- **Shipyard:** `RefitRequest`/`RefitState` (102/103) carry committed sails, parts, five hull color
  slots, cleaning and repair. A guest sends the surface indices reached by the paid order.
  The host clears those surfaces, deferring newly enabled surfaces until their textures are ready,
  and publishes them via `DirtState` with the same revisions used for broom strokes.
  Colors apply directly to the existing layout. A partial order carries a repair only if it reached
  the repair step, and a joining guest installs queued refits after its host world has loaded.
  Payment and UI run locally. A remote WorldServer client waits for the vessel assignment,
  initial state, handover and deck cargo before admitting the hull. The camera follows the
  boat at its berth. Both native moves are skipped and only the automatic unmooring inside
  admission is suppressed. A control transfer closes the unpaid preview before taking or
  applying a snapshot. A slow cargo load can keep the hull kinematic after network takeover
  until BoatHorizon releases it. Far poses, checkpoints and vanilla prewarm applies omit
  the hull and its settled deck items during the preview and rebuild. The local Embedded
  owner and legacy P2P keep native movement while still requiring readiness/preview tracking
  before admission; an unpaid preview must finish closing before a handover snapshot is taken
  or applied. An unpurchased showroom hull is rejected with the purchase notice. Remote
  Embedded guests use the same handshake as Dedicated clients.
- **Dedicated sleep** (`SleepSync`, `EnvironmentSync`, `WorldServerHost`). With
  `AllowAllOnlineSleepFastForward` enabled, the server counts occupied beds immediately.
  When the server announces fast-forward, clients start sleep in those beds without waiting
  for the native 3–6 second delay. The Dedicated and Embedded world clock uses the
  vanilla rate: 125 real seconds per game hour (50 real minutes per game day) at 1×.
  Both host schedulers use fractional intervals at the configured 1–60 TPS
  (default 20) without rounding down to whole milliseconds. Under load Dedicated
  still drops missed deadlines, and Embedded still limits catch-up to five ticks
  per frame, so the clock can advance more slowly than the nominal rate.
  Shared sleep keeps its 9× at sea or 18× when everyone permits a time skip (4.32 or
  8.64 game minutes per real second). Clients use the same rate for Sun and recovery
  between snapshots. The clock packet is unchanged, so update the Dedicated server
  and clients together: mixed versions can predict different rates. At sea a fully
  rested group cannot start a warp. During
  warp each sleeper reports rest at 99.99. At sea the server wakes a rested group
  after at least two game hours, with a 4.5 hour limit. `SleepEnded` wakes the group.
  Players entering a bed during an active warp join immediately. The first three
  seconds of personal sleep block bed exit by input. Alarms and low needs can still wake
  a sleeper. The client logs the wake reason under `[SleepSync]`.
  If a player gets up early, tired players continue sleeping personally.
- **P2P sleep:** two forms (`Sync/World/SleepSync.cs`). The game's `FallAsleep` only
  starts a *personal* sleep: dark screen, sleep need recovered at `PersonalWarp` (4), hunger and
  thirst frozen, no time warp, and
  **`GameState.sleeping` stays false** (on the host that flag freezes other players' boats and
  items). It ends when the player is rested or gets up, not by duration; a player lying awake in
  a bed keeps all needs unchanged (`AdjustsNeeds`). Clients report `SleepPresence` (112: in bed /
  wants / rested / tavern / timeskip); the host alone starts the *shared* sleep (blackout for all,
  `timeScale` 4) when every loaded player is in bed or asleep — rested or not, except a fully
  rested crew where time cannot be skipped — and alone ends it; every player then gets the game's
  sleep flags. The game wakes only its own sleeper, so for a personal sleep the host sends
  `GameplayNoticeKind.BoatAlarm` (a damaging `BoatDamage.Impact`, or `Overflow`) with the boat
  index, and a player asleep alone on that boat wakes.
  `Sleep.timeskipSleep` is set on every machine in a shared time skip (the game's `Sun` runs nine
  times faster under it, and needs are counted by the Sun). A `WakeUp` from
  `PlayerNeedsUI.PlayWarning` (own hunger or thirst) wakes that player alone: the host ends the
  shared sleep with `SleepPhase.Cancel`, on which everyone else goes on in a personal sleep
  (`SleepOnAlone`); the host does the same when a loaded player is no longer lying.
  `[SleepSync]` log lines carry the player's needs at every transition. A native `WakeUp` from outside `Sleep.Update` on the host
  (collision, aground, water) ends the shared sleep. Clients send
  no sleep transitions; `SleepRequest` carries only the onsen entrance and the baseline request.
  `PlayerNeeds.LateUpdate` uses the host's simulation rate for passive needs during shared sleep.
  The environment snapshot sends the ratio of simulated to real time measured over its sample
  window, including frames Unity capped. Guests apply it in the native needs calculation, before
  the game's caps and fainting checks. Guests freeze passive needs after five seconds without
  a snapshot and resume them when a new one arrives. `AdjustNeeds` handles personal sleep and lying awake.
  The host keeps the normal 22 ms physics step and caps catch-up at eight steps per frame, or the
  game's existing lower cap. The former 222 ms step could send the hull into a collider under
  buoyancy or mooring forces. `SharedSleepTiming` tracks hours advanced by the host's Sun, including
  midnight. The host wakes the crew after 15 seconds without world-clock progress. A guest can
  leave after 180 seconds without host clock snapshots, including when the last snapshot said
  the host was paused. A pause snapshot stops blocking guest movement when it is 180 seconds old.
  Fresh snapshots sustain an intentional pause. The host's stall timer suspends during an
  intentional pause, including while the F8 window covers the game's settings. Wake and
  disconnect restore the host's clock and frame budget. If the clock
  stopped during the fade-in with no pause owner, wake restores the pre-sleep rate. The sleep
  fade uses unscaled time so it can clear on a frozen world. Escape or the native bed controls
  leave a shared sleep after three real seconds, even if the host is paused. The guest reports
  this immediately with `SleepPresence`. A paused host processes the wake when it resumes,
  cancels the warp and lets the remaining players continue their personal sleep. Bed interaction
  inputs are ignored while a menu owns the cursor.
  `ItemRigidbody.FixedUpdate` puts loose cargo aboard into kinematic mode before physics while the
  local player is in bed or in shared sleep. The item sync applies the same rule when releasing a
  proxy. Cargo keeps its colliders and weight, and the drop pose's overlap correction is capped
  when the cargo becomes dynamic again. The native item step decides when to make the body
  dynamic again. The mod restores the previous continuous collision mode at that point, or
  the normal dynamic mesh mode if the release began with an already kinematic proxy. A deferred
  mesh drop gets its first dynamic step even if the item's vanilla idle timer has expired.
- **Recovery:** the game's own (`Recovery.RecoverPlayer`: passed out, the Recover button of the
  Escape menu, the world border). `Sync/World/RecoveryPatches.cs`. The host's recovery takes
  the boat to the port with whoever is aboard; when `RecoverBoat` is done (its enumerator is
  wrapped, `Run`) a host with clients brings its origin to the offset a client ends on
  (`OriginCatchUp.AlignToLoadedOffset`), resends every change-only stream
  (`CoopBehaviour.ResendBoatState`) and stops its world for 1.5 s (`OriginCatchUp.SettleHost`,
  the same hold as after a teleport). `SettleHost` also sends the host's origin offset in
  steps (`GameplayNoticeKind.OriginOffset`, a notice kind and not a message: 0.5.0 ignores it);
  a client that stands within one step of zero under that offset — it came along on the boat —
  takes it instead of working one out from its own position, because the host's wave phases
  fit only at the host's offset. Clients elsewhere keep theirs. A client's recovery skips `Recovery.RecoverBoat`
  and sets `boatRecovered` itself; the player is refilled and, off a boat, moved to his port.
  Whoever is recovered pays: with a shared wallet the fee is put back before it reaches the host
  and taken from the client's money set aside (`WalletSync.MoveFeeToOwn`). The dark screen is
  the personal sleep; `SleepSync.TickRecovery` ends a recovery that lasts over 120 s, and
  that cancels the game's coroutines too: in a session `DoRecoverPlayer` and `RecoverBoat` are
  stepped by `RecoveryPatches.Run` under a generation number that `Cancel` and every new
  `RecoverPlayer` move on. A guest recovered aboard stays aboard and pays; a player being
  recovered counts neither as in bed nor as asleep for the shared sleep. While the
  host's world is held (`JoinPause.Settling`) the host ticks of boats, controls, anchor and
  mooring get unscaled time (`CoopBehaviour.SendDt`) — only ticks that use time for nothing but
  their send timers may. `ReloadGameScenes`
  must leave `GameState.loadingScenes` at zero: the recovery waits for it.
- **Return to title.** After the old ocean unloads, `ResetNativeBootSceneState` resets the day, known prices, manual hints, alcohol and storm totem effect. It gives the new world a fresh `GameState.modData` dictionary before the native menu starts. This also covers solo play with the optional SailwindReturnToMainMenu add-on.
- **Missions:** `Sync/Economy/MissionSync.cs` enforces the vanilla 5-slot array (`MissionSync.Slots = 5`
  via `NormalizePlayerMissionArray()` after loads and port UI resets); the journal is sent on change
  and to a client that finished loading, quietly refreshing an open personal journal
  (`RefreshOpenPersonalJournal`) and clearing stale `MissionDetailsUI`; a guest takes the journal only
  from the host.
- **House doors:** `HouseDoor` (106) carries the absolute target of island house doors.
- **World pause:** Escape and F8 offer **Pause world** / **Resume world** in a loaded co-op session.
  Escape retains its camera and cursor behavior. `Runtime/UI/GameMenuPause.cs` hands the clock from
  the stock menu to co-op on session start and back when the session ends. The Escape page follows
  the camera while the world runs. The host applies `PauseRequest` as a desired state and sends
  `PauseState` reliably, including the baseline for joining players. `JoinPause` owns the host
  clock until the manual, loading and teleport reasons have all cleared. The loading timeout clears
  only the load hold. A join can use a fresh save taken under manual pause. If that save stalls,
  it waits for the crew to resume. Unscaled environment snapshots carry the pause revision, so
  delayed UDP updates cannot roll back the clock after a transition. `HostPauseSync` holds local
  movement while the menu pointer stays available. Sleep, recovery and knockdown can hand back player control
  through `HostPauseSync`, which restores it as soon as no sleep, pause or menu holds it. During a
  world pause, the normal needs update and movement drain wait on both roles. The stock Escape
  menu blocks local locomotion independently of the clock, including diving with the primary
  stick, while gravity, collisions and the secondary-stick pointer remain active.
- **Saves:** the profile and the co-op slot are written atomically with a backup and `GameVersion`.
  If the game's `DoSaveGame` coroutine throws, the recovery patch clears its manager's busy flag
  and records the failed slot. World transfer and Save and Join require that slot to complete
  a successful save before proceeding. The coroutine exception still reaches Unity.
  The vanilla world save writes and closes a temporary file before rotating the game's five
  backups and replacing the primary. A serialization failure leaves the primary and backups intact.
  A join from a loaded world first returns to the title screen (`CoopBehaviour.LeaveWorldFirst`):
  the session is torn down, an own world is saved, the game's static state is reset and scene 0 is
  loaded again, then the join is repeated. The game itself never leaves a world, so this path has
  no vanilla counterpart. Protocol 119 adds a compatibility descriptor to `SaveSnapshotBegin`.
  The host reads the actual item slots from `PrefabsDirectory.directory`, which is populated
  before the stock title menu can load that scene. The guest waits briefly if its registry
  or a required boat is still registering. Before merging the profile or writing the slot,
  it rejects index collisions and requires each prefab used by the host's shared save, excluding
  the host's personal belt. The comparison
  uses asset and mesh names and the item, save and cargo types. When both peers run identical non-excluded mod
  sets, `JoinWorldManifest` requires exact bidirectional `PrefabsDirectory` slot parity to catch
  vanilla hotfix item additions before saving or loading (`Mods/ModSyncExclude` is only for personal
  non-item mods; excluding an item-adding mod on one side causes exact catalog parity to reject the
  slot difference); when optional mods differ, non-overlapping additions on either machine are permitted
  while unused by the shared world. Guest-only items keep their local physics.
  A guest that cannot resolve a newly shared item leaves the session with a prefab diagnostic.
  The game's normal loader reads a staged file during join. The guest slot is committed after
  the load and world checks succeed. A rejected or cancelled load discards the staged file.
  `Save/CoopSaveSlot` defaults to `6` (`slot6.save`, a dedicated hidden 7th co-op slot outside
  vanilla slots `0..5` so single-player saves are never overwritten; `0..5` remain selectable).
  For slots outside `SaveSlots.slotsActive[0..5]`, `SaveTransferSync` starts the load directly
  through `StartMenu.LoadGame(0)` with an early check before writing `.join` and rolls back
  `slotsActive` on late scene init. Protocol 127 hardens `AtomicSaveFile` with OS/AV lock retries
  (`RetryIo`), `FlushFileBuffers`, `.prev` swap, backup rollback before `File.Replace`, off-thread
  save compression (`Task.Run`) before `Pause.Hold`, and paced chunk sending (`TickSend`).
  `Runtime/Session/FastReconnectPolicy.cs` enables in-place P2P reconnects within `MaxOfflineSeconds = 300.0`
  when the client still holds the live world copy (`resume:v1:` token in `HelloMsg.WorldId`,
  `SaveSnapshotBeginMsg.RawBytes` `-1` resume / `-2` reject sentinels), skipping `JoinPause` and
  save streaming. `Runtime/Session/LocalInstanceSlot.cs` acquires non-shared OS lock files across
  slots `0..63` (`MaxSlots = 64`, `MaxUiSlots = 16`) so single-window client switching (`Client #1..#16`:
  `<`, `>`, `New Client`, 2-step `Reset Start`, `Leave to Title` in F8 and `[Client #N: Name]` +
  `"Save checkpoint"` in 3D `GameMenuUI`) and multi-copy launches (`-coop-slot`, `-coop-client`,
  `-coop-profile`, `-coop-name`, `-coop-fresh`, `Tools/start-copies.ps1` `-Fresh`/`-FreshAll`/`-NamePrefix`/
  `-StartServer`/`-ResetServerWorld`/`-NoBuild`/`-ServerPort`) isolate `coop_identity.{N}.key`,
  `player-identity.{N}.txt`, `coop_profile.{N}.dat`, `player-name.{N}.txt`, `selected_avatar.{N}.txt`
  (`AvatarCatalog.ReloadForCurrentSlot`), `slot6.{N}.save`, `slot6_backup1..5.{N}.save`
  (`SaveSync.ResolveSlotSavePath`/`ResolveSlotBackupPath`), and `slot6.{N}.save.ded-*.join` without
  overwriting shared slot 0 BepInEx config when `CurrentSlot > 0` (using dirty-only name commits via
  `CommitEditedPlayerNameIfDirty`). For title-screen standalone multi-client hosting without a vanilla
  save, `Runtime/Session/EmbeddedHostController.cs` manages `StandaloneNewWorldName = "new-world"` under
  `BepInEx/config/SailwindCoop/embedded-worlds/new-world` (`Host New Bubble World (Separate Starts)`,
  `Continue Bubble World`, 2-step `New Bubble World`, and `Save Checkpoint`) under a single `prelocked`
  `world.lock` transferred into `WorldServerHost`. Server admin `reset-player <netId|playerName|playerId|pubKeyHex>`
  (`CrewMutationSubOp.ResetPlayer = 13` in `WorldServer/Economy/EconomyEngine.cs` and
  `WorldServer/Core/WorldServerHost.cs`, console + `WorldAdminEnvelope` `255` + F8 `Reset`) evicts
  online sessions (`+120 ms` deferred peer disconnect on remote self-reset), clears `PlayerBelt`/recursive
  `ParentItemId` items, deletes parked solo cloned vessels (`>= 1000`, stripping dangling moorings and
  purging `Handovers`), unclaims active/starter boats, preserves earned `GlobalSingleCrew.Treasury` in
  `single_crew`, and prunes orphaned `ModStateScope.Player`/`Vessel`/`Item` entries in `ModApiStore` both
  live (emitting `Deleted` deltas) and at each `CrewMutation` step during WAL replay.
- **Mods:** after `HelloAck` the host sends `ModManifest` (107) and starts the world transfer only on
  the client's `ModSyncResult` (108); member state `CheckingMods`. A client with the same mods answers
  by itself; otherwise the F8 **Mods** section offers Download / Join anyway / Cancel. Files are
  requested by manifest index (109–111), staged in `BepInEx/cache/SailwindCoop/modsync`, checked by
  size and SHA-256 and moved into `plugins` without overwriting anything; then the game must be
  restarted. Only missing mods are installed. Better Fishing, Better Storm, Climate, Throwing
  Hooks and Mission Rework require matching loaded builds on both machines and their co-op adapters must start.
  Climate also checks the configured calendar and shared wind settings. Other manifest
  differences can be accepted in the Mods section. Config section `Mods` (`ShareMods` is on by
  default). The pure parts (`ModPathRules`, `ModCatalog`, `ModTransfer`) are covered by RuntimeSmoke.
  `ModManifest` also carries the host's values of `ModCatalog.SimulationSettings` (config entries of
  other mods that change the shared world, read through each plugin's `Config` by section and key;
  `ModLimits.MaxSettings = 192` in Protocol 131 to cover all 67 rules plus build signatures and
  `regions.json` without truncation);
  the client lists differing ones in the Mods section and the log. A setting goes on
  that list only when it changes what both machines simulate.
  Fixed-folder bundle validation (`ModCatalog.TryFixedFolderPackage` / `FixedFolderProblem` and
  `WorldContentCompat.BuildSignature`) covers `Shattered Seas` (`ShatteredSeasExpansion`,
  `Shattered Seas Small`), `Better Ports` (`betterports`, `betterportsscenery`), and `Crystal Isles
  Sail Pack` (`s_topsail_gaff_135`), verifying bundle presence and hashes before the guest slot is
  written. The snapshot
  descriptor records the host's registered Veil Piercer, Sh’ba and Sloop packages with their
  plugin versions and bundle hashes. A missing, changed or unregistered required boat blocks
  the join before the guest slot is written, including after Join anyway. The Sh’ba rope at
  slot 163 is distinguished from the Sloop hull. `ShatteredSeasCompat` reuses loaded bundles
  across scene reloads and compares the install file to the fingerprint recorded at load.
  The ships use ordinary boat and hatch sync.
  Shattered Seas packages use their fixed loader paths. A conflicting local folder requires
  manual installation. Scrambled Seas map exports and their backups are excluded from manifests.
- **Other mods:** HarmonyX runs every prefix and every postfix even when one prefix skipped the
  original, so another mod's postfix still runs on a method our prefix skips (and the reverse).
  `InteractionSync` hooks only game-assembly button types, and `InteractionPolicy.Local` explicitly
  lists mod `GoPointerButton` classes (`HearthDoorLeaf`, `HearthOvenDoor`, `HearthOvenMouth`,
  `GRPart`, `VittlesButton`, `CoopHatch`, `MillButton`, `ClotheslineLine`, `PortLadder`) so their
  own adapters own their networking. Shipyard Expansion's per-sail data (`modData["SEboatSails.{sceneIndex}"]`)
  travels in `RefitBody.ModRig` and is applied through SE's `SailDataManager` by reflection
  (`Sync/Boats/ShipyardExpansionRig.cs`). `NpcBoatPatches.PostUpdateKinematic` (last postfix) keeps a
  driven body kinematic against Towable Boats' sleep postfix. `AnchorThrow` adds Anchor
  Improvements' throw to a client's anchor drop.
  Ship Shuffle 1.0.4 reads its saved berths from `GameState.modData` during the stock load.
  `SaveTransferSync` removes `ShipShuffle.BoatRoster` from the guest's copy before writing the
  co-op slot. Ship Shuffle applies the stored berths and records the loaded roster without
  planning any new moves. The original host save retains the roster.
  Scrambled Seas: NANDbrew Edition loads the host's embedded map in `LoadModData`.
  `SaveTransferSync` marks the guest's copy from the menu click until the load settles, even
  across disconnect. While the mod loads that copy, `ScrambledSeasCompat` suppresses local XML
  and JSON exports and restores the user's settings in a finalizer. A scrambled save requires
  a working adapter on the guest. After a scene reload the adapter drops destroyed boats and
  recovery ports and lets the mod rebuild its region cache before moving or generating a map.
  Before writing the guest slot, `SaveTransferSync` verifies the host's region definition
  fingerprint and the host's Ship Shuffle state for the worlds that use them. The region hash
  uses the mod's parser and defaults. Both checks use the existing mod settings message.
  Terra Incognita compares its loaded build, seed and generation settings. If a guest process
  already generated islands, the existing layout must match before the slot is written. A
  fresh process uses the host seed during the staged load and compares the generated
  island layout before committing the slot and advertising its world as ready.
  Patch sets that name another mod's types are installed from `CoopBehaviour.Start`, not `Awake`:
  the loader may start this plugin before that mod. Economy Overhaul (`Sync/Compat/EconomyOverhaulCompat.cs`):
  finance is the host's (on a client its daily loan and rental processing
  is skipped, loan/rental/repay/bankruptcy entry points refuse, `Loans.Debit` does nothing, and
  `Loans.Use` refuses cargo in the host's current financed-id list; unseal and sale guards run before
  their relays/EO trade prefixes); its trade book (`BulkTrade.Execute`) creates and destroys goods past our
  market hooks, so on a client new goods become client-authored (put into the cart through
  `ItemSync.QueueCargoAfterAuthor` once the host id lands) and destroyed ones are consumed on the
  host; plank repairs go as `DamageAction.RepairHull`/`RemoveOakum`; pole forces go through
  `InteractionSync.CaptureBodyPush`; mission modifiers travel in `MissionEntry.ModModifiers`/`ModFlags`.
  The host watches `extraSetting` of every purchasable boat once a second and sends each change as
  `BoatPurchase` with `Owned` (both ways), since mods change ownership without `PurchaseBoat`.
  Markets (`Sync/Economy/MarketSync.cs`, `Sync/Compat/EconomyOverhaulCompat.Markets.cs`): the host sends each
  ready client what changed in every port's `IslandMarket.currentSupply`, EO's capacity bonus, its
  currency state and demand events (checked once a second, everything every 20 s); a client that
  got one skips EO's `Economy.Cycle`, `Demand.Midnight` and `Fx.AdvanceDay`. A client's trade
  (`BulkTrade.Execute`, `Shopkeeper.TryToSellItem`/`TryToBuyItem` at `Priority.First`,
  `FxBooth.Confirm`) is measured from before to after and sent as a delta with a sequence number; the
  host adds it and acknowledges it in the next state, and the client shows unacknowledged deltas on
  top (the shared wallet's pattern). This historical market adapter by itself did not
  synchronize distant price reports, trader fleets or cargo condition. Protocol 105 closes review R1–R4: `FinancedCargoSync` publishes new
  host loans before their item stream, market acknowledgements recompute the saved host base plus
  remaining trades, and unowned purchasable hulls reject late poses. The host immediately refreshes
  its streamed fleet on ownership changes, even when the last owned boat is removed.
  The client's Kicia altar trigger also refuses financed cargo before effects and EO's direct
  `Loans.Sacrifice` path; the host's trigger remains authoritative.
  `pwsh Tools/CompatSmoke.ps1` checks production logic with stub game/transport (see §3 of the local status notes for current results);
  R6/R7 capture the shelf before EO's shop prefix and relay a sale only after the offered item's
  destruction completes. R8 runs EO's `Bottomry.BoughtBack` on the host when it applies a guest
  purchase. R9 records the shop debit before later UI work, and R10 holds a sale against the
  pending authoring request until the host id arrives. Unity/EO acceptance remains open in
  §4, item 31 of the local status notes.
  EO 1.2.0 (protocol 107): trade offices are the host's. A client skips `Office.Midnight` and
  `OfficeFleet.Trade` and refuses converting, upgrades, treasury moves, wages, crew, the fleet and
  moving or restyling a clerk; `OfficeStateSync` sends the host's `OfficeState` (every int/float/
  string array except the per-ship `fleet*` arrays and `playerLook`, by field name) as
  `OfficeState` (130) on change, checked once a second, and after a client's world load; the client
  writes it over its copy and calls `OfficeSites.Refresh`. A unique item a client buys at an office
  is authored by the host (`NotifyClientAuthored`). `WoodPoles.ResizeAttached` sends the item's
  state from either side. `MissionEntry.ModOffered` carries the offered crate count of a mission
  cut with the board's arrows. Per machine: the fleet tab's per-ship figures, the cooperation
  book's daily count until the host's next change.
  Protocol 111 sends an explicit empty office snapshot when the host clears offices. With EO 1.2.0
  on both ends, successful shop and trade-book deletions use a reliable sale request. An early
  sale carries the authoring ID. The guest saves unconfirmed sales with the profile and replays
  them when rejoining the same world. The host stores author identities and sale receipts with
  the world save and applies each sale once.
- **Vanilla NPC boats:** Both ends use the scene's native save slots, not hierarchy order.
  Classic sends a reliable current baseline to each ready player. Dedicated replays fresh poses
  from the current bubble leader to a newly ready player and queues a fresh reliable baseline
  when a leader receives a changed assignment. Updated Dedicated peers use the existing
  stamped envelope to validate bubble, epoch and producer; legacy observers keep the direct packets.
  Modern observers leave vanilla NPCs local while a legacy peer leads, because that source
  cannot prove the identity or epoch of its samples. Replays enforce the age of the producer's
  original capture, not just its time of arrival. Live updates remain unreliable with a rotating
  urgent budget and room for dormant keepalives.
- **EO 1.2.4 NPC traders in a shared area:** With matching updated adapters, the Classic host
  or Dedicated economy authority publishes the native trader hulls it is actually drawing.
  Within 1.2 km of that observer, other players see those same actors via EO's own hull pool.
  The projections have no physical collisions, never enter the fleet scheduler and do not trade.
  The server caches a live baseline for late joins and removes it on authority loss. Silence
  times out in four seconds. An empty view is a withdrawal, not proof the harbour is empty:
  EO also culls by its observer and pool availability. Outside coverage, without usable templates,
  or on the fixed price-grid pilot, this adapter leaves EO's native behavior alone. It does not
  synchronize traffic on the other side of the map, captain outfits, or the fleet's schedule.
- **Optional crew mods (protocol 108):** MusicMod and Viking Horn use reliable `CrewNote` events
  addressed by player and shared item ID. HooksHangMore sends the hook and the attached item
  or the anchor's boat index. The host commits the attachment once the carry transition has
  settled, and replays attachments after world load. Sail Damage reflects its save keys and
  damage arrays, blocks accrual on a connected guest and mirrors the host's initial state.
  FurstMate runs pet AI on the host, buffers remote poses in the pets' parent coordinates and
  relays guest interactions through the host. Postal Expansion matches the host's mod version,
  shares all three offer tabs and preserves special mail metadata in the journal. Letter drop-offs
  use the game's trigger on the guest and the mod's delivery hours on the host. Their gold and
  signed reputation changes enter the normal co-op rewards path. See the local status notes for acceptance status.
- **Co-op mod corrections (protocol 110):** each sail keeps unreported and in-flight repairs
  separately from the clamped preview. The host acknowledges each accepted batch with current
  damage and handles full mends explicitly. Guests pay with their own wallet when balances
  are separate. The pending charge and wallet are saved together in the character profile
  before sending. A guest who rejoins the same world queries the result by its purchase ID.
  The host stores it in the world's mod data with the dog state. Host restarts recover the
  state present in the loaded save. A newer attachment replaces pending work for its item
  or hook. Postal acceptance preserves quantity and price. A successful drop-off reply
  starts the dialogue while the area still exists, even if the letter has left the trigger.
- **Vittles, Better Stoves, Clothesline, BetterPorts, Gaff Pack, MooringLineFix, NANDCommand (Protocols 128–132):**
  `VittlesCompat` + `VittlesItemState` + `BetterStovesCompat` use `VittlesAction` (`164`),
  `OvenDoorRequest` (`165`), and `VittlesPourRequest` (`166`), plus `KnownRevision` on `ItemRequest`,
  `GameplayNoticeKind.ActionUnavailable`, and `ItemComponents.VittlesSoakSlotBase = -10` for soaking
  salt meat slots. Host-authoritative handlers cover cutting, skillet/bowl cooking, dry dough and
  cooked rice balls (`TakeDryBall`), soaking salt meat and brine tipping (`TakeSoakedMeat`,
  `DiscardBrine`), pot/mug pours and boiler ladling, oven doors, baking, mills, jars, casks, sealed
  food crate appearance restore (`SyncCrateAppearance`), and poultry feeding / egg collection;
  `ItemSync.ApplyOperationChange` calls `VittlesCompat.SyncHostOperationChange` to keep bowl drinks
  and empty jars/bowls in sync. 10 Vittles simulation/shop settings are checked at join.
  `ClotheslineCompat` uses `ClotheslineRequest` (`162`) and `ClotheslineState` (`163`) to relay
  tie, untie, hang, release and spread actions and send snapshots on join/change, checking 4 settings.
  `BetterPortsDockSync` uses bidirectional `BetterPortsDock` (`161`, `MsgFlow.Both`) so host
  `_remoteInDock` (cleared in `ClearRemoteActor` on `OnPlayerLeft`) and local Fort Aestrin dry-dock
  occupancy (`< 1500f` radius guard) keep the dock closed and drained while any player is inside.
  `WorldContentCompat` validates Better Ports and Crystal Isles Sail Pack (`s_topsail_gaff_135` +
  Shipyard Expansion) bundles; `MooringLineFixCompat` suspends the guest's upstream mooring restore
  cache while co-op applies the rope stream; `NandCommandCompat` restricts world-mutating console
  commands to the host while keeping local/read-only commands available.
- **Sailwind Radio, Custom Paintings, New Beginnings, Voyage Recorder (Protocol 133):**
  `SailwindCoop.CoopStatus` exposes `InSession` (true during client world loading as well) and
  `IsCaptain`. `ModFeatures` is widened to `ulong` with `SailwindRadio = 1UL << 22` and
  `CustomPaintings = 1UL << 32`. `InteractionPolicy.Local` includes `RadioPowerButton`,
  `RadioActionButton`, `RadioVolumeKnob`, `MenuButton`, `BoardButton`, and `CapitalBoardButton`.
  `ModSync.BuiltInExcludes` excludes `HelmVR`, `DropSafety`, `EasySweeper`, `ReceiptAlert`,
  `VoyageRecorder`, and `NewBeginnings`, while `ModCatalog.IsScrambledSeasExport` skips
  `scrambled-seas-*.xml`/`.json` map exports.
  `RadioCompat` + `RadioAudioWorker` implement `RadioSync` (`ApiVersion == 1`) with host
  state/stack snapshots (`RadioState = 167`), guest action/30 Hz knob/stack requests
  (`RadioRequest = 168`), local `ItemSync.RefreshNow()` on stack/unstack, and 48 kHz stereo
  Opus streaming over pooled strict-`Unreliable` `InteractiveChannel` frames (`RadioAudio = 169`)
  using `Stopwatch`-paced 20 ms TX frames (80 ms prime lead) and FEC/PLC RX recovery.
  `CustomPaintingsCompat` syncs `PaintingState` (`170`), `PaintingImageRequest` (`171`), and
  `PaintingImageChunk` (`172`, chunked on `FileTransferChannel`), attaching `PaintingPicture`
  at runtime (with `Store` fallback for distant boats), suppressing guest `RandomPictures`,
  and caching 1024 px downscaled JPEG/PNG assets by SHA-256 under `BepInEx/cache/SailwindCoop/Paintings`.
  `NewBeginningsCompat` releases host `OffshoreHold` when a remote guest boards the held
  starter boat, and `VoyageRecorderCompat` seeds a deterministic 12-hex-char `GameId` from
  `DiceJournal.SaveKey` during guest `LoadModData`.
- **Needs FPS:** in a loaded co-op world, normalize the two food-debt refill steps by unscaled
  frame time and the movement drain by the inverse of scaled frame time. All co-op players
  consume 70% of the usual food and water through passive and movement drain, including food
  spent refilling food debt and the guest's shared-sleep catch-up. The reduction also applies
  with the FPS fix disabled.
- **Steam transport:** a second way to carry the same LiteNetLib datagrams.
  `Net/Transport/DatagramTunnel.cs` forwards UDP between loopback sockets and an `IDatagramRelay` on its own
  thread (a world load blocks `Update` longer than the disconnect timeout); `SteamRelay` is Steam
  P2P, unreliable, channel 4703. `CoopNet.StartSteamHost` is the normal LAN host plus the tunnel,
  so a Steam host can also accept LAN clients (only with `FriendsOnly` off); `StartSteamClient(steamId)` connects LiteNetLib to the
  loopback tunnel. Nothing in `Sync/`, `Protocol` or the handshake knows which transport is in use.
  **All Steamworks types stay inside `SteamNative`/`SteamRelay` in `Net/Transport/SteamLink.cs`**; the
  `SteamLink` facade has none and guards every call, so a missing library or a stopped Steam client
  never affects LAN. Steam is started when the F8 menu is switched to Steam, or 3 s after launch
  when `Steam/UseSteam` is on or the game was started by Steam with a join request. Hosts advertise
  through rich presence (`sailwind_coop` = protocol version, and Steam's `connect` key =
  `SteamJoinLink.Format(hostId)`, which gives "Join Game"/"Invite to Game" in the Steam friends
  list); the menu lists friends in game. `CoopBehaviour.TickSteamJoin` takes a request from the
  callback or the command line and joins once the title screen (`StartMenu`) exists. Config
  section `Steam` (`FriendsOnly` is a transport admission rule, not a gameplay check: Steam friends
  only and the LAN port refuses everyone; off = anyone over Steam and LAN). The host tells a Steam
  peer from a LAN one with `DatagramTunnel.TryGetPeer(endpoint)` (`PeerSession.SteamId`); a kicked
  Steam player is blocked until the next session. `libs/steam_api64.dll` is in git and ships in both
  editions. Two copies
  on one PC share a SteamID, so this transport can only be tested on two machines.
- **Money:** two modes, the host chooses (`Economy/SharedWallet`, the Money row in the F8 SESSION
  card). *Shared*: the host's `PlayerGold.currency` is the crew's wallet. A
  client sets its own money aside (kept in its profile through `WalletSync.WalletForProfile`),
  shows the host's balance in `PlayerGold.currency` and lets the game spend against it;
  `WalletSync.Tick` sends what changed as `WalletDelta` (116) and the host answers with
  `WalletState` (115, balance plus `AckSeq`). Rewards are not divided and hand-to-hand is off.
  *Personal* (default): wallets are personal (`PlayerGold.currency` on each machine; shops, shipyard and
  cargo run against the acting player's own wallet). A delivery reward is paid by the game into
  the host's wallet and `MissionSync.ForwardReward` divides it equally between the host and the
  `Ready` clients (`Sync/Economy/WalletShare.cs`; the remainder stays with the host; reputation is not
  divided). `Sync/Economy/WalletSync.cs` lets a player give money to another: `MoneyTransfer` (113, both
  directions) is debited by the giver, routed by the host and credited by the receiver; money with
  no receiver comes back with `Returned`. The only way to give is hand to
  hand (`Runtime/UI/MoneyHandUI.cs`): look at a player within
  3 m and hold `UI.GiveKey` (H); the wheel sets the amount, the other player presses the key to
  take. That adds `MoneyOffer` (114: Offer / Withdraw / Take), which moves no money — on `Take`
  the giver calls the same `WalletSync.Give`. The held-out hand is `EmoteId.Offer` (not in the
  wheel, held with `PlayerSync.SustainEmote`) plus a coin primitive at the right hand bone.
- **Shop shelves:** every machine builds a shop's stock for itself. A purchase sends `ShopTaken`
  (117: prefab index and the shelf place in real space, taken from `ShipItem.shopPos`/`shopArea`
  before the purchase); the other machines take the item at that place off sale. A machine that
  does not have the island loaded keeps its copy. Buying is the alternative
  action on an unsold item (`ShipItem.OnAltActivate` -> `Shopkeeper.TryToSellItem`), so
  `ItemOperationPatches` must not open an operation capture for it.
- **Belts of other players:** `Sync/Players/PlayerBelt.cs`. A belt item is player-local (it leaves the
  shared set on `ClaimItemToBelt`) and the game's slots are a panel at the camera, so the others
  have nothing to show. Each machine sends its own player's five slots as `BeltState` (124:
  prefab index per slot, a bit per burning lamp) on change and every 5 s while not empty; the
  host sets `NetId` from the connection and relays. The receiver hangs visual copies (prefab
  meshes and materials only, no game script, collider or body) around the avatar's `Hips` bone,
  with a light for a burning lamp. On the host, an item given a new id after coming back from
  the host's belt loses its author mark (`_authoredIdentity`), and a client waits for its own
  authored item only while it still holds that request (`ItemAuthoring.Awaits`).
- **Forage spots (game 0.40):** `Sync/World/ForageSync.cs`. `WorldItemSpawner` spawns its item on every
  machine for itself (sold, no instance id, so `ItemSync` does not see it; the place is random
  per machine) and keeps the respawn time in `ItemSpawners.cooldowns`, which is in the save. The
  item gets an id only when taken in hand. A prefix/postfix of `WorldItemSpawner.Update` notices
  that moment; the taker sends `ForageTaken` (123: spot index and its cooldown), the others
  destroy their item of that spot unless they hold it and take the cooldown. A client's picked
  item becomes shared through `NotifyClientAuthored` (as a bought good), the host's through its
  item scan. A client writes the takes it received again after `SaveLoadManager.LoadGame`, so a
  take made while it loads the host's save is not lost.
- **Hatchet (game 0.41.1):** `ShipItemAxe.ChopItem` consumes a wooden item and creates registered
  firewood. The actor runs the game action and the item operation carries the consumed identity
  and the firewood to the host. A conversion whose source was already consumed creates no
  additional items on the host.
- **Floating finds:** `RandomFloatingItemSpawner.Update` runs on the host and in single-player.
  Sailwind 0.41.1 registers finds during spawn. The host's item scan assigns an identity to
  unregistered finds from older or modded spawners. Guests receive the items and their long-range LOD through
  `ItemSync`'s normal spawn and late-join manifest.
- **Teleport to boat:** `Sync/Boats/BoatTeleport.cs`, the F8 button. Local only, no message: it boards
  through `PlayerEmbarkerNew` (private `currentBoat`, `TeleportToWalkCol`, `PlayerEmbark`) and the
  pose goes out through `PlayerSync`.
- **Avatar motion:** `Runtime/AvatarSnapshotSender.cs` captures the local observer after the
  game's pose update in `LateUpdate` and sends on an unscaled timer. `Sync/Players/PlayerSync.LocalAvatar.cs`
  renders the local player's own 3rd-person avatar in `BoatCamera` or `FreeCam`/`PhotoMode` during both
  solo and co-op play (keeping `NetId = 0` outside `_remotes`). Remote avatars still render
  on their buffered timeline in `Update` after the boats and before the held objects. When extrapolation
  has run out, the avatar can blend a correction of up to 2.5 m, including after a long render frame.
  Nearby support changes carry the remaining correction into the new frame. Held poses use the
  carrier's correction for the current frame. `SupportHistory<T>` and `SupportPoseBuffer` preserve
  up to 128 out-of-order support-frame transitions (shore ↔ boat and boat A → B → A) without
  rewinding played frames or blocking relay to third observers; fishing-rod handoff restores the
  latest fish/line/body snapshot and timers before resuming native callbacks.
- **Avatar arms & calibrated skeleton:** `Sync/Players/PlayerHands.cs`, `Sync/Players/SyntyRigMap.cs`,
  `Sync/Players/AvatarPoseMath.cs`, `Sync/Players/AvatarActionOverlays.cs`. `SyntyRigMap` calibrates
  the native Synty NPC skeleton once via `BindLocalRot` to eliminate FBX axis skew; `AvatarPoseMath`
  drives pure-C# 360-degree directional gait, crouch, sitting/leaning, swimming/diving, landing springs,
  and sea-legs balance; `AvatarActionOverlays` layers procedural tool/action/instrument/mooring poses
  (`PlayerSoundKind` events plus local `KindPlayInstrument = 250` and `KindMooringHaul = 251`). The
  sender's `LocalHandProbe` reads the held item and held control from its own `GoPointer` and puts
  grip points into `PlayerState` (`Hands` flags plus `HandR`/`HandL`, in the frame of the transmitted
  player pose). The receiver's `AvatarArmIk` (`Sync/Players/PlayerHands.cs`) is a two-bone solver.
  An avatar has one `LateUpdate` (`AvatarRigDriver` at order `100`): locomotion/overlays, visual root
  offset/tilt, calibrated skeleton bones, eye-level held props, and arm/wrist IK — keep that order.
- **Crew sounds, poses, atmosphere & item catch:** `Sync/Players/StepSignal.cs`, `Sync/Players/PlayerSteps.cs`,
  `Sync/Players/PlayerActionAudio.cs`, `Sync/Players/PlayerSit.cs`, `Sync/Players/SitGeometry.cs`,
  `Sync/Players/AvatarBodyEffects.cs`, `Sync/Items/ItemCatchSync.cs`. The sender packs ground type and water bits into `PlayerState.Hands`
  (no new fields) for local step cadence and splash detection (`SplashDetector`), while discrete 3D
  action sounds (eating, drinking, pouring, pipe, axe, knife, hammer, oakum, bilge pump, oars,
  fishing rod, broom, charts, rigging, mug heat, yawns/snoring/hunger, item catch, onsen coins)
  travel as `PlayerSoundMsg` (`158`), scaled by `[Audio]` `CrewSoundsVolume`, `EmoteVoiceVolume` and
  `CrewMusicVolume`. Targeted sitting (`Sit` / `SitLedge`, including pier decks, placed items and
  cross-frame shore↔boat↔boat seating via `BoatLocator.FindAllBoats`) and leaning (`SitLeanBack` /
  `SitLeanRail`), drunk sway (`Alcohol`), eye-level spyglass/quadrant poses, and live 3D chart
  navigator cursors (`ChartCursorMsg` `159`, `ChartLean`) drive remote avatar rigs and `AvatarBodyEffects`
  (pipe smoke/embers, wet drips, cold breath vapor, hot mug steam). `ItemCatchSync` opens a `0.28 s`
  empty-hand `PickUp` window (`Gameplay/CatchThrownItems`) to catch thrown `ShipItem`s mid-air and
  cancel knockdown. `avatar.bundle` has been removed: modular NPC sailor customization (`Avatar/NpcAppearance.cs`,
  `Avatar/NpcSkinLibrary.cs`, `Avatar/AvatarOutfitStore.cs`, `Avatar/NpcPreviewStudio.cs`,
  `Avatar/AvatarSelectUI.cs`) uses game-native Synty NPC skins exclusively (`npc:auto` by default,
  migrating legacy selections), renders a live `Layer 30` 3D Character Studio (`Customize` / `Outfits` /
  `World NPCs`), restyles avatars in place, and differentiates colliding default/legacy NPC skins by `NetId`
  (see `AVATAR_PIPELINE.md`).
- **Structural 3D audio occlusion:** `Sync/World/WorldAudioOcclusion.cs` and `Sync/World/AudioOcclusionMath.cs`,
  gated by `[Audio] SoundOcclusion` (default `true`, toggled in F8 and 3D `Co-op -> Settings -> Audio`).
  Evaluates staggered `10 Hz` bidirectional `RaycastNonAlloc[128]` probes across `worldBoat`/`walkCol` and
  shore colliders (including `DockPushCol` stone piers while ignoring railings/masts/items), resolves a
  3-offset aperture cascade and `0.60 m` convex barrier clustering, drives a logarithmic `AudioLowPassFilter`
  (`22 kHz -> 750 Hz`, automatically disabled in clear air) with a `0.45` gain floor (`0.85x` shout scale)
  on remote steps, action/emote sounds, winches, and bilge pumps, and feeds `VoiceSync` ->
  `VoiceSpeaker.OnAudioFilterRead` (`OnePoleLowPass`) with zero extra raycasts.
- **4-channel packet routing (Protocol 127):** `PeerExt.ChannelFor` / `ChannelForSend` splits
  traffic across 4 LiteNetLib channels (`Interactive = 0`, `Market = 1`, `BulkState = 2`,
  `FileTransfer = 3`, `512 KB` socket buffers, Steam `MtuOverride = 1150`) to eliminate HoL
  blocking from dirt textures, market snapshots and world-save chunks; `NetTrafficStats` tracks
  zero-allocation per-`MsgType` counters for `DebugPanel` and `CoopReport`.
- **Lying in bed:** `PlayerState` flag `Lying` (same byte as `Hands`) plus `LieHead`/`LieDir`, the
  head point and the head-to-feet direction in the frame of `Pos` (boat or real space). The sender takes
  them from `GameState.inBed`; the receiver's `AvatarVisualOffsetDriver` lays the model on its back.
- **Emotes:** hold `UI.EmoteKey` (G) for the wheel (`Runtime/UI/EmoteWheelUI.cs`); `PlayerState`
  carries `Emote` plus `EmoteTick`, the host-clock start, and receivers compute the phase from it.
  Gestures are procedural hand targets relative to the shoulder (`Sync/Players/PlayerEmotes.cs`) played by
  the same arm IK — there are no clips, so there are no dances. `Avatar/EmoteAudio.cs` plays
  `sounds/landho.wav` for "Land ho!". `EmoteId` values are wire values: append only.
- **Deck dice:** `Sync/Dice/DiceSync.cs`. The
  host owns every table: `DiceGame` is the pure rule model (RuntimeSmoke covers it), the host rolls
  with its own `System.Random`, and `DiceState` (119) is the full state of one table, sent on
  change to every `Ready` client, players or not. `DiceRequest` (118) carries the table's
  `Epoch`/`MatchId`/`TurnId`/`Revision`; a request that does not match them is dropped and the
  current state is sent back. The host does not check whose turn it is or how far the player
  stands; the local input does. A table is boat-local, or real-space on shore
  (`BoatIndex = NoBoat`); one per boat, one per player (`DiceTable.Owner`, by identity) and five in
  a world. Tables are not saved: a table lives in the session and is removed when its owner leaves
  (`DiceSync.PlayerLeft`). A `Place` from a player who already owns a table moves it (the old one
  is removed at once) unless dice are being rolled at it; only the owner folds a table away, also
  a paused one. `Runtime/Dice/DiceTableView.cs` builds the table from
  primitives and plays the roll from the host clock (`DiceClock` stops with `timeScale` 0);
  `Runtime/Dice/DiceTableInput.cs` is called from the `GoPointer.LateUpdate` prefix and returns
  "consumed" to skip the game's handler. There is no F8 panel: `DiceTableInput.Choose` maps the cup,
  the dice and the score board to actions for the pick-up and use buttons, and the gesture wheel
  sector `EmoteId.DiceTable` (local, never sent) starts placement. `Runtime/Dice/DiceCloseUp.cs` is the
  close view (local, nothing sent): it moves the main camera above the table only between
  `Camera.onPreCull` and `onPostRender`, frees the cursor like the gesture wheel does, and
  `DiceTableInput.HandleCloseUp` maps the left and right mouse buttons to the same choices. It
  opens on `Join` (`Dice/CloseUp`) or with `UI/DiceViewKey` (T) and closes in `Update`, before the
  game's Escape menu reads the mouse look in `LateUpdate`. Stakes (`Dice/AllowStakes`, on
  by default) are paid by each loser from its own machine with `WalletSync.Give` when it sees the
  party end. The table materials are copies of an item material of the game (`Dice/LitMaterials`).
  Completed matches go to `DiceJournal`: its id is kept in
  the save itself (`GameState.modData["SailwindCoop.DiceJournal"]`), the file is
  `coop_dice_<id>.dat` next to the saves, and `DiceSavePatches` drops the id on a load and on a
  new game because the game does not clear `modData`. `Hello` carries `PlayerGuid`
  (`BepInEx/config/SailwindCoop/player-identity.txt`); a second copy from the same install folder
  gets an identity of its connection (`CoopNet.SharesPlayerGuid`), decided once for a connection
  (`DiceSync.IdentityOf` keeps it until the player leaves).
  Protocol 97 adds a lobby-selectable Liar's Dice mode (`LiarDiceGame`): five dice per seat,
  no wild ones, ascending quantity/face bids, challenge loses one die, last survivor wins.
  Full hands exist only in the host's game model. Every outbound dice state uses
  `DiceSync.SendState`, including baseline and request replies: only the recipient's hand is
  sent before a challenge, all hands afterwards. `Runtime/Dice/DiceTableInput.Liar.cs` owns bid/peek controls;
  `Runtime/Dice/DiceTableView.Liar.cs` owns the cup row and hand/reveal meshes. The journal writes schema 4
  (game mode) and reads schemas 3 and 4. This new mode has not been verified in game.
  Visual maintenance: `Runtime/Dice/DiceVisuals.cs` owns the 8 × 128 px face atlas and procedural
  meshes, `Runtime/Dice/DiceBoard.cs` the score board, and `Runtime/Dice/DiceGameMaterials.cs` the game-material source.
  Keep atlas indexing consistent with its 1024 × 128 layout. Roll/cup animation, writing/coin
  sounds, placement feedback and the close-up HUD are local presentation; changing them alone
  does not require wire changes. Close-up input has separate normal/Liar paths; verify both.
- **Knocked over by an item:** `Sync/Players/PlayerKnockdown.cs`. The hit player's own machine decides,
  from the poses of free items it already has (`ItemSync.CollectLoose`), measuring each item's
  velocity in its parent's frame; no message. The fallen player is a capsule `Rigidbody` next to
  the `CharacterController`, in its parent (the walk copy on a boat); control is off, the
  controller follows the capsule, the camera is tilted only between `onPreCull` and
  `onPostRender`. On the fall the GoPointer prefix (`InputScopePatches`) drops the held item and
  releases the held button once, then skips the pointer while the player lies. Space gets up. Others see the `Lying` flag (`PlayerSync.LocalLying`).
  Config `Gameplay/KnockdownByItems`.
- **Co-op in the game's menu:** `Runtime/UI/GameMenuUI.cs`, `Runtime/UI/GameCoopSettingsUI.cs`,
  `Runtime/UI/CoopKeybinds.cs`, `Runtime/UI/CoopKeybindLogic.cs`. The game's menus are 3D
  `StartMenuButton`s (a `GoPointerButton`) with `TextMesh` labels, clicked through
  `MouseButtonPointer` (`OnActivate()`). Copies of them, with the script swapped for
  `CoopMenuButton`, build a **Co-op** button under Settings on the title screen, a native 3D pause
  menu (`coop pause UI`) on `Esc`/`F10` in a loaded world (**Resume**, dynamic **Pause world** /
  **Resume world**, **Co-op**, vanilla **Settings**, **Quit Game**), the `coop UI` session/join page
  (with LAN discovery, recent/pinned `HostBookmarks`, **Join again**, **Join by address**,
  **Settings**, and **More (F8)**), and the unified 3D `Co-op Settings` page (`General` / `Audio` /
  `Controls` tabs with night-adapted parchment tinting, `Player name`, Avatar Character Studio,
  host money mode, guest save slot `Co-op (Slot 7)` / `Slot 1..6`, auto-reconnect, link warnings,
  teleport to boat, separate crew/voice audio sliders, and conflict-checked co-op keybinds).
  `coop UI` acts through `CoopMenuUI`'s methods and answers join prompts itself (`PageOpen` keeps
  F8 closed). While typing an address or player name, `GameInput.GetKeyDown/GetKey/GetKeyUp` are
  suppressed. Places on the page were measured in game 0.39–0.41.1; a menu built differently leaves
  only the F8 window.
- **Version mismatch:** builds with different protocol numbers cannot play together, and the join
  failure says which side must update. `CoopNet.OnConnectionRequest` reads the connection key
  itself; for another protocol it refuses with `RejectMsg` `ProtocolMismatch`
  (`ModVersions.ProtocolMismatch`), which clients since 0.4.3 read from the refusal. A host up to
  0.4.3 refuses in silence, and the client then says that the versions most likely differ. Same
  protocol, different mod version: no message, only a muted line in the F8 crew card
  (`SessionRosterMsg` carries the versions after the members, read only when bytes remain). No
  internet request and no install, the same in both editions.
- **LAN & remote server beacon search:** `Net/Transport/LanDiscovery.cs`. Two datagrams
  outside a connection (LiteNetLib unconnected packets, `LanBeacon`), not `MsgType` messages:
  builds with different protocols see each other, and the reply carries the host's protocol,
  mod version, and optional trailing `IsDedicated` flag (`LanBeacon.StableSessionId` hashes `WorldId`
  via 64-bit FNV-1a). P2P hosts answer from `CoopNet.OnLanQuery`; dedicated/embedded `WorldServer`
  instances answer from `LiteNetLibWorldTransport` (`BroadcastReceiveEnabled = true`, up to 64 replies/s)
  via `LanHostProvider` (`Server/Program.cs` and `EmbeddedHostController.BuildLanHostInfo`).
  `LanSearch` runs whenever the 3D `GameMenuUI` or F8 join screen is open (`CoopMenuUI.WantsLanSearch`,
  regardless of `SteamMode`), probing 4 candidate LAN ports (`SearchPort`, `Cfg.Port`, `7777`, `LastJoinPort`)
  plus unicast probing bookmarked/recent remote IP or DNS servers (`LanSearch.WatchEndpoint` with
  off-thread DNS resolution).
- **Player needs in Debug:** F8 → Settings → Debug opens `Runtime/Diagnostics/DebugPanel.cs` when
  `[Debug] EnableDebugPanel` is enabled and the player is offline in their own world, is hosting,
  or has a server-issued operator flag in the current dedicated session's crew roster.
  In a loaded world, the Food, Sleep and Water sliders
  show the current bars and set the selected bar to 0–100 for the local player.
- **Wrong game version:** `CoopBehaviour` names game classes in its fields, so on a game that
  lacks one Unity does not create it and reports that only in `Player.log`. `Plugin.Awake` adds
  it through `Runtime/UI/StartupNotice.cs`, which then shows an on-screen notice and logs the reason
  past the logging switch. `StartupNotice` must not name a game class;
  `Runtime/UI/StartupText.cs` uses Sailwind `1.0.3` as its startup diagnostic target (`SupportedGame`).
  This diagnostic is not the build admission policy for native game features.
- **Proximity voice chat:** Protocol 128 adds spatial proximity voice chat over `CoopNet`
  (`LAN`, VPN, and `Steam` P2P) and `WorldServer` (`RelayRouter.RelayVoice`) using native win-x64 `/MT`
  `libs/native/sailwind_opus.dll` (`libopus v1.5.2`) and `libs/native/sailwind_rnnoise.dll` (`rnnoise v0.2`, SSE2 dispatch), built
  from upstream sources via `Tools/build-voice-natives.ps1` and staged under `native\` beside
  the plugin with BSD-3-Clause notices (`Opus-LICENSE.txt`, `RNNoise-LICENSE.txt`).
  `Sync/Players/VoiceSync.cs` captures `UnityEngine.Microphone` non-blockingly (`GetPosition` +
  preallocated chunk `GetData`, notifying worker capture discontinuity on `>250 ms` hitches) and
  pushes audio into a dedicated background thread (`Voice/VoiceWorker.cs`, `CoopVoiceWorker`,
  `0 UnityEngine` calls, `0` steady-state heap allocations). The worker applies stateful EMA +
  hysteresis + slewed `2–64`-channel downmix (`WriteInterleavedToMono`), resamples to `48 000 Hz`
  mono, runs `70 Hz` HPF, `RNNoise` v0.2 denoising/VAD (`±32768f` scale with smoothed `1.6x` pre-boost
  and 64-sample downward peak ramp, `960`-sample synthesis-delay-aligned `_prevRnVad`,
  `60 Hz`-HPF-matched `960`-sample `RnnoiseDryDelay` dry consonant floor, perceptual `sqrt(p)` VAD +
  `0.65x` sustain hysteresis, and automatic fallback to continuous-speech-safe pure-C# `FallbackRmsVad`
  if RNNoise is disabled or unavailable), `2.2 kHz` vocal presence high-shelf (`+3.2 dB`),
  `60 ms` (3-frame) Open-Mic onset pre-roll with conditional fade-in, speech-memory `+20 dB`
  (`10x`, `TargetRms = 0.22`) dual-gain `VoiceAgcLimiter` (preserving gain across short pauses and
  soft-limiting spikes without stalling ramp-up), and `libopus` `48 kbps` Fullband VBR Complexity `10`
  VOIP encoding (`20 ms` / `960` samples, Inband FEC, `ExpectedLossPerc = 8`). `MsgType.VoiceData` (`160`)
  stays strictly `DeliveryMethod.Unreliable` on `InteractiveChannel` (`PeerExt.ChannelForSend` never
  upgrades it and drops frames larger than peer MTU), uses a pooled `VoiceDataMsg` scratch (`240 B` max,
  `8 B` header for 0-byte `EndOfBurst`), and is dispatched before `Shipyard.Defer`. On both P2P host
  and `WorldServer` (`RelayRouter.RelayVoice`), the server stamps authoritative `SpeakerNetId` via
  `PlayerNetIdForPeer` / session net id and relays without decoding, filtering out Ready peers
  beyond `70 m` normal / `135 m` shout audio cutoff (`EndOfBurst` markers relay within `cutoff + 15 m`).
  Per-peer jitter buffers (`Voice/VoiceJitterBuffer.cs`, `MaxBufferedFrames = 9`, wraparound-safe
  `WithinSlotWindowOfOccupied` rewind guard) reorder `ushort` sequences, apply `N+1` Inband FEC on
  single-packet loss and up to `4` PLC frames, and feed `Voice/VoiceSpeaker.cs` (`1.0f` carrier
  `AudioClip` driven in `OnAudioFilterRead` with `totalFrames`-aware priming/lag bounds for `256..2048`
  FMOD buffers, per-sample crossfaded `4.0` max volume / `220 Hz` shout HPF / `550 Hz` underwater LPF
  via `Crest.SampleHeightHelper` gated off inside an upright hull, structural `WorldAudioOcclusion` LPF,
  `0.85..0.98` soft limiter, `dopplerLevel = 0`, `Normal 5.5..55 m` / `Shout 10..120 m` with `+3 m`
  playing hysteresis in `VoiceSync`). Privacy-safe per-member keys (`SessionRosterMsg.Member.VoiceKey`
  or `Dedicated.LatestCrewRoster` `PlayerId` GUID via `VoiceKeyUtil.Derive`; transient `netid-*` keys
  kept memory-only and purged on session/peer teardown) persist per-crewmate mutes and `0–200%` volumes
  atomically in `BepInEx/config/SailwindCoop/voice_peers.txt` (`Voice/VoicePrefsStore.cs`).
  All P2P/Dedicated/Bubble session entry points (`CoopBehaviour.Session.cs`) and menu closes
  clear `Test Mic` loopback before joining (`Voice?.SetMicTest(false)`). Config keys live under `[Voice]` (`VoiceEnabled`,
  `CrewVoiceVolume`, `VoiceOpenMic`, `VoiceNoiseSuppression`, `VoiceInputDevice`, `VoiceMicGain`,
  `VoiceVadThreshold`, `PushToTalkKey`, `VoiceShoutKey`, `VoiceVisualMode`) plus `[Audio] SoundOcclusion`, surfaced in 3D `GameCoopSettingsUI`
  (`Audio` + `Controls`) and `F8` (`VOICE CHAT` with `Avatar waves` `Always`/`Shout only`/`Off` and `Test Mic` loopback, plus per-peer `CREW`
  controls); Opus load failures degrade only `PatchHealth` `"VoiceChat"`. Speaking receivers also drive
  local zero-wire avatar feedback (`Voice/VoiceAvatarVisuals.cs`, `AvatarBodyEffects`, `PlayerSync`):
  mouth sound-wave rings (`CoopVoiceWaves`), underwater mouth air bubbles (`CoopVoiceBubbles`), speech-driven
  cold breath vapor, syllable head micro-nods (`NpcLocomotionDriver` and temporary primitive fallback heads),
  and free-hand cupping beside the mouth via `AvatarArmIk` while shouting.
- **Patches:** every patch set is installed through `PatchHealth.Install`; a failed set disables
  only its feature. Only `Input origin` is mandatory. Patch bodies are wrapped by `PatchGuard`, except
  patches that run every frame or per item (`Update`, `LateUpdate`, `ExtraFixedUpdate`…): its
  lambda and delegates are garbage on every call (they were most of the mod's garbage), so those
  use a plain `try/catch` that reports through a never-throwing `Report` or `PatchGuard.Fail`.
- **Scene searches:** avoid repeated full-scene searches in hot paths. Historical tests measured
  roughly 1.2 ms per search in their scene; that is not a universal cost. Ship items (lights
  included) come from `Sync/Items/ShipItemRegistry.cs` (a `ShipItem.Awake`
  postfix; `Snapshot`/`Active` return exactly the items on active objects, and fall back to the
  search when the hook is missing; its check against that search, `Verify`, is compiled only in
  Debug). Temporary checks and measurements go under `#if DEBUG`, never into Release. `BoatLocator` caches the hulls of each registry boat and
  rereads only ownership once a second; call `BoatLocator.Invalidate()` when a boat's hulls
  change. Wind orbs bind from the `WindTotemOrb.Update` prefix, running a full orb scan only on
  world join, additive scene load, pending waiting orbs, or when the hook is absent.

## WorldServer, dedicated mode, and Bubble Authority

### Playable world startup

The Dedicated CLI calls `PlayableWorldStartup.PrepareDedicated`, binds the transport and calls `Open` once. The internal `PrepareEmbedded` entry accepts an explicit New or Continue choice. Continue compares the selected world ID, epoch and generation during preflight and again under the world lock. Both paths use the canonical gameplay profile and defer configuration publication. The public Host action remains disabled while the Unity controller still uses its older startup path.

Embedded checks the in-memory config path, world directory and server plugin setting again at `Open` before creating any files. The check under the world lock separately detects operator edits on disk.

During scoped replay the client can temporarily report `Playing` to compatibility handlers before the server grants live simulation. The Mod API exposes a network topology only after `OnDedicatedCatchUpComplete`. See [the SDK guide](MOD_API_GUIDE.md) for pending writes, loopback and vessel links.

### Dedicated water, charts and admission

The NWR3 handshake requires matching client and server adapters in worlds with atomic water.
The guest's intent precedes inventory requests on Interactive. The simulator sends its proposal
on that same ordered channel before reporting a placement. A local simulator computes the proposal
in the input callback. The server confirms both volumes on Market after the durable write.
Simulator ACKs share Interactive ordering with placements. Pending placements keep the committed
volumes, and an older pose on another channel cannot authorize a new volume.

The join tracks item IDs from the bootstrap and queued spawns. Before granting play, the server
queues the public consumption result or each visible water endpoint on Interactive. These rows
carry no personal needs. Chart documents are queried after admission. The server advances its
proof only for the corresponding committed operation IDs. A gap still requires a new snapshot.

The active simulator can refresh the stored binding of the same public chart after a vessel
generation change or deck transfer. The checkpoint retains confirmed public marks and supersedes
the old revision. A new seed reclaims documents belonging to tombstoned items. Held and private
charts retain their documents.

Dedicated starter and purchase placement uses the same port catalog. A surveyed pier keeps the player's shore pose separately from the hull pose. A custom starter berth without a shore pose places the player aboard. Server-provided berths use reserved system mod `0x53574550`, key 2, on the interactive channel for world join and live changes. Index zero begins a replacement list. Each entry carries three position floats and the two bollard names. Session teardown clears the list. The simulating client retries for six seconds while the docks load. Explicit unmooring cancels the retry. If no line is attached or held at timeout, the simulator lowers the anchor when available.

Dedicated server item snapshots carry body-local positions on deck and real positions on shore. The server sends ownership after the snapshot. Leaders and members apply incremental snapshots through the restoration queue, which converts deck poses to hull space when the hull is ready.

The dedicated panel reads and previews vessel operations through file RPC v1 under `logs/panel-rpc` beside the server configuration. The managed server handles the request on its tick thread. Offline reads replay the journal in memory. Offline writes hold the world lock. Crew mutation 35 records reversible changes and a bounded operation history. Only idle starter storage releases on login. Quarantine and trash require an explicit restore. See [the server guide](../Server/README-SERVER.md) for rollback.

`SailwindCoop` runs both classic single-bubble P2P co-op and multi-ship **WorldServer + Bubble Authority** on the same codebase (`Protocol.Version = 138`, reserving `MsgType 173..199` for future expansion, assigning `200..222` and `254..255` to WorldServer/bubble messages, `223..228` to `SailwindCoop.ModApi`, `229..234` & `238..242` to dedicated/refit/fleet/house/sleep-warp sync, reserving `235..237` for `SailwindHeraldChat`, and keeping `243..253` unassigned with `250` asserted unknown in `ProtocolSmoke`).

- The web panel reads `onlinePlayers[].pingMs` from the server status snapshot. After the first latency update, this is the full transport RTT in milliseconds from LiteNetLib's `NetPeer.RoundTripTime`. The in-game HUD measures RTT independently through `TimeSync`.
- **Authoritative kernel & world lifecycle (`WorldServer/Core/WorldServerHost.cs`, `WorldModels.cs`, `WorldDatabase.cs`, `WorldServer/Storage/VanillaSaveImporter.cs`, `Server/Dockerfile`):**
  Pure `.NET` world authority (`NetId = 1`, zero `UnityEngine`/`Assembly-CSharp`/`Crest` references) shared by standalone `.NET 10` `SailwindCoop.Server` (`Server/Program.cs`, packaged with a multi-stage `.NET 10` SDK/runtime `Server/Dockerfile`) and in-process `EmbeddedWorldServer` (`WorldServer/Core/EmbeddedWorldServer.cs`). Following Minecraft's update-safe server folder layout, release archives (`Tools/pack-server.ps1`) omit `server.config.json`; on first launch without flags (e.g. double-clicking `start-server.bat` / `SailwindCoop.Server.exe` on Windows or `./start-server.sh` / `./SailwindCoop.Server` on a VPS), `Program.cs` generates a compact server config `server.config.json` right next to the executable (`AppContext.BaseDirectory`), creates `logs/server.log` (rotating the prior run to `logs/server.prev.log`), writes periodic live telemetry snapshots to `--status-file` (default `logs/server.status.json`), auto-generates a unique `WorldId`, and resolves `WorldDirectory` (default `world`) relative to the config file; explicit `--world <dir>` without `--config` stays self-contained inside `<world>/server.config.json`. On first boot without an existing `current.manifest` / `previous.manifest`, `WorldServerHost` checks for any vanilla Sailwind `*.save` file in `WorldDirectory`, next to `server.config.json` (`SecondarySaveSearchDir`), or configured via `ImportSave` / `--import-save <file>` using `VanillaSaveImporter` (a pure-.NET, bounded MS-NRBF stream parser that extracts owned boats `customization != null && extraSetting`, deck/shore items excluding personal belt slots, day/time, currency rates, and `sceneIndex = 0` spawn pose without `BinaryFormatter.Deserialize`); if none is present, `WorldDatabase.CreateStarterWorld` generates a ready-to-play regional starter world (`StartRegion`: `"alankh"`/`0` Neverdin Dhow `#10`, `"emerald"`/`1` Crab Beach Kakham `#90`, or `"aestrin"`/`2` Siren Song Cog `#40` at `Day 1, 10:00`, persisted in `world_spawn` sidecar). Persists vessels, items, players, crews, ports, contracts, and mod sidecars via `WalJournal` (`0x53574F50` magic, `CRC32`, `Flush(true)`, automatic truncated-tail recovery, and `PruneCoveredSegments`), `ReceiptCache` (idempotent `OperationReceipt` lookup), and `CheckpointWriter` (Schema v6 `WST6`/`PRO5` with v1..v5 read compatibility, generational `world-state.bin` snapshots with `current.manifest` / `previous.manifest` fallback, `CheckpointKeepGenerations` / `PruneOldGenerations` 24/7 disk pruning, and `world.lock` opened via `FileShare.Read` in `AcquireWorldLock` so external tools/panels can read `pid=...` while exclusive write locking holds).
  The vessel inspector writes the same snapshot to two generations and verifies both manifest pointers before appending an admin mutation to the WAL. Storage filtering follows item parents before checking the root vessel. Removing incoming lines advances each source vessel's generation and sends its remaining moorings to clients. Checkpoints and handovers discard links to stored targets. Preview binds both support identifiers and the complete wire representation of every mooring to release. On manual restore, direct server SpawnObject snapshots follow the lifecycle notice in parent-first order. These snapshots carry body-local positions. ItemSync clears the corresponding despawn markers and applies a boat-scoped bootstrap when the hull is available, preserving unrelated items.
  Player poses relative to stored vessels are discarded before routing. Item state and spawn messages check revisions and container ancestry before mutation. The server maps food, soup and kettle details to the five vanilla save fields and the client reapplies them when reconciling restored items. An optional WST6 section after the sidecars records manual starter restore times by vessel ID. Old WST6 snapshots end before this section. The idle sweep uses the later of manual return and owner activity.
- **Cargo deadlines.** `MissionTimerMode` defaults to `WorldTime`. At each forward calendar change, `CrewOnlineTime` records the affected offline crews and clock boundary in one crew WAL mutation (52), extending journal dates and bound freight together. Only Playing members count. `NoDeadline` leaves saved dates intact and skips the late deduction for prepared deliveries. HelloExtServerFlags bit 10 tells updated clients to use today's date for native reward calculations and display “No deadline”. Classic and postal missions retain their own rules.
- **Crew journals (Protocol 141).** Dedicated and embedded clients send their original journal and edited slots in `CrewMissionRequestMsg`. The server compares up to five slots, keeps unrelated changes and returns its current journal on a conflict or crew mismatch. Vanilla deliveries check the recorded owner, slot, product and destination. Shared-wallet recovery refunds the visible treasury before sending a personal debit. The server refreshes the player's reserve after processing it.
- **Teams and cargo (Protocol 140).** `EconomyEngine.Teams.cs` journals policy, applications and access changes. New join mutations cancel the old solo journal and tombstone mission cargo. Legacy WAL entries retain their original semantics. Bootstrap carries ownership with each item and `ItemOwnershipMsg` updates it during play. The client filters sales at the warehouse and shopkeeper. The server validates known IDs and checks nested goods. The bubble leader resolves trade journal author IDs before consumption.
- **Dedicated starter boats, pier-first berths, pristine hull prototypes & idle storage (`Protocol 138`, Schema v4 `WST4`/`PRO4`):**
  - *Atomic starter supplies (Dedicated 143, CAP1 id 15, client feature bit 25).* After deck authority settles, the simulator includes the region's native templates in `ClaimStarterSet`. Positions and rotations are relative to the saveable vessel body. The server allocates IDs, assigns personal ownership to the original owner and journals all rows with the pending flag in one `GrantStarterItems` mutation. The bubble receives direct restore snapshots, including the simulator. The lifecycle reply only acknowledges the grant. Legacy peers retain client-side creation. Upgrade the server and every potential simulator together. A previously cleared flag alone cannot distinguish a lost set from supplies already used or sold.
  - *Deck items during handover.* The client matches starter acknowledgements to the vessel GUID and scene index. While a deck is frozen or awaiting its lease, the leader retains blocked first publications for ordinary items. After release it sends a fresh creation only for the same live object on the same simulated vessel, provided the server has no record for that ID. A manifest alone cannot register an item. Losing leadership or rejoining clears the queue. This retry covers local blocking before transmission and requires the original simulator to retain the item. Missing replicas use the bounded bootstrap retry queue. A handover keeps unrelated cached cargo intact.
  - *First-join guest option & deferred starter claim:* In `solo_teams`, `BuildSpawnOptionsMsg` offers active non-stored boats of online players (`Kind = 1`, `Region = 255`) alongside the 3 regional starter ports (`Kind = 0`). Selecting `Kind = 1` spawns the newcomer aboard that player's boat as a guest in their own solo crew without creating a boat or consuming `PlayerRecord.StarterBoatGranted`; they can claim their one-time free starter boat later at Neverdin, Crab Beach, or Siren Song (`<= 450 m`) via `CrewActionKind.ClaimStarterBoat` (`15`, surfaced in F8 & 3D `GameMenuUI` when `CrewRosterStateMsg.CanClaimStarterBoat` is true). `StarterBoatGranted` enforces strictly one free starter boat per player for the lifetime of the world (`single_crew` retains one shared starter boat per global crew); lost/sunk boats are replaced only by purchasing at a shipyard.
  - *Pier-first berths & pristine hull clones:* `WorldDatabase.TryFindFreeStarterPierBerth` allocates 3 berths at Neverdin, 2 at Crab Beach and 3 at Siren Song, then uses `FindHarbourAnchoragePose` when the pier is full. Initial auto-mooring resolves the berth from the authoritative spawn pose and uses only that berth's two named bollards. A delayed initial spawn announcement preserves a more recent vessel manifest already available on the client. A pending handover can apply only while the same bubble still assigns that boat to the recipient. `DynamicBoatCloneManager` captures pristine inactive hull prototypes before `LoadGame()`.
  - *Sail deployment:* New clones and slaved boats after world load apply the vessel's saved reef rope lengths when the rig matches. New hulls without lengths start with furled sails. Near controls, handover and distant rendering derive the visible sail deployment from the replicated length, including reverse reefing. Followers retry the initial control request while the vessel or its rig finishes loading.
  - *Automatic idle starter boat storage:* `WorldServerHost.SweepIdleStarterBoats` runs periodically (governed by `ServerConfig.StoreIdleStarterBoatAfterDays`, default `7`, `0` = disabled) in `solo_teams` and marks untouched starter boats (`IsStarterVessel && !HasLeftStarterHarbour`, within `250 m` of their starter pier, nobody aboard/online in owning crew, owner offline `>= N` days by persisted `PlayerRecord.LastSeenUtcMs`) as `IsStored = true` (`CrewMutationSubOp.StoreIdleStarterVessel = 26`). Stored vessels leave bubbles, live bootstraps, roster/map views, and pier berths while preserving all deck/container items in `Database.Items`; when the owner (or crewmate) reconnects, `RestoreStoredVesselsForPlayer` (`CrewMutationSubOp.RestoreStoredVessel = 27`) automatically returns the boat to the next free pier berth (or harbour anchorage) with cargo intact and without re-granting `StarterBoatGranted` or `StarterSetPending`. Boats that have ever sailed `> 250 m` from their starter pier set `HasLeftStarterHarbour = true` and are never auto-stored.
- **Authentication, console commands & configuration (`WorldServer/Auth/IdentityStore.cs`, `WorldServer/Core/ServerConfig.cs`):**
  Passwordless secp256k1 BIP-340 Schnorr challenge-response (`coop_identity.key`, `PlayerId = Hash128(IdentityPubKey)`), optional `Passcode` (with inline passcode prompt on both the native 3D `GameMenuUI` scroll and F8), `WhitelistIds` (with `IdentityStore.IsExplicitlyWhitelisted` returning `true` only on explicit `_whitelist` entries rather than open empty lists, backing `knownPlayers[*].isWhitelisted` telemetry), `BlacklistIds`, `AdminIds`, and remote/console operator commands (`help`, `players`/`list`, `status`, `status --json`, `panel-snapshot`, `save`, `pause`, `kick <netId|name>`, `ban`/`unban`, `bans`, `op`/`deop`/`ops`, `whitelist [list|add|remove]`, `modapi`, `plugins`, `drain [on|off]`, `stop`, with unified non-standard/corrupt entry cleanup in `whitelist remove`/`deop`/`unban`, separate `_draining` vs `_shutdownSaved` state so `drain [on|off]` refuses new joins and exits `RunInteractiveLoop` cleanly at `0` peers while `Dispose()` still writes a final checkpoint, live `LogSink` join/leave/reject telemetry persisted to `logs/server.log`, and config mutations persisted back to `ConfigFilePath`). `ServerConfig` (`SimpleJson` tolerant of UTF-8 BOM, comments, trailing commas, and string/int `StartRegion`) serializes essential settings cleanly (including `CheckpointKeepGenerations = 10` plus `EnableServerPlugins`, `ServerPluginsDirectory`, `ModApiMaxBytesPerMod`, and `ModApiMaxTotalBytes` when customized) while keeping optional/advanced tuning fields lossless, and accepts CLI overrides (`--config`, `--world`, `--import-save`, `--region`, `--name`, `--passcode`, `--port`, `--bind`, `--max-clients`, `--inspect-save`, `--inspect-save-json`, `--status-file`, `--smoke-boot`, `--no-pause`, `--help`), integrating with the separate `.NET 10` web panel (`../sailwind-server-panel`).
- **Spatial clustering, handover & routing (`WorldServer/Bubbles/*`, `WorldServer/Routing/RelayRouter.cs`):**
  `BubbleClusterer` ticks at 4 Hz over a `2000 m` `SpatialGrid` with hysteresis rings (`6500/7500 m` horizon `FarBoatState`, `2400/2800 m` `BubblePrewarm`, `900..1100 m` closing-aware merge, `1350 m` + 10 s split hold), hard dependency edges (`TowOrMooring`, aboard/handover), and `Parked` state for unoccupied ships. `LeaderElection` applies a `+50` sticky bonus; `HandoverCoordinator` drives `VesselHandoverFreeze -> VesselHandoverSnapshot -> VesselHandoverCommit` and `1500 ms` `Leader Failover` from the latest `BubbleCheckpoint` (`1.5 s`). `RelayRouter` forwards `ToBubbleLeader` requests wrapped in `RelayStampedEnvelope` (`222`, stamping `TrueSenderNetId` and `BubbleEpoch` to prevent spoofing), relays `BubbleLeader` state streams within `BubbleId`, relays `FarBoatState` (`213`) to horizon bubbles, and filters `VoiceData` (`160`) by `70/135 m` range.
- **Server mod compatibility, Full-edition mod sharing & Mod Network API (`ServerModCompatCoordinator`, `ServerModSharing`, `ModApi/*`, `WorldServer/Mods/*`):**
  Coordinates server-side mod verification during `HelloExt` (`Capabilities` + `ClientModApis`), enforcing `RequiredModGuids`, `PinFirstClientMods`, and `ModRequirementPolicy` (`ClientOptional`, `SessionSymmetric`, `WorldCritical` persisted in `SMC3` format while reading legacy `SMC2` records) against joining clients, alongside bubble-scoped compat sidecars (`RadioState`/`RadioAudio`, `CustomPaintings`). Under `#if !THUNDERSTORE`, `WorldServer/Mods/ServerModSharing.cs` (`ShareMods = true` by default, `ClientModsDirectory`, live `reload-mods` admin command, `shareMods` telemetry in `server.status.json`) discovers enabled client mods from `sailwind-server-panel`'s `../mods/installed/<id>/{manifest.json,payload}` store, standalone `client_mods/` folders (extracting `[BepInEx.BepInPlugin]` metadata via BCL `PEReader`/`MetadataReader` without loading assemblies and rejecting symlinks/reparse points), or `EmbeddedHostController`'s loaded host plugins; when a `Full`-edition client sets `HelloExtMsg.ModeFlagModCheck` (`0x02`, negotiated within Dedicated protocol 143), `WorldServerHost` enters `PeerJoinStage.CheckingMods` (`DedicatedClientState.CheckingMods`, pre-evaluating capabilities with `commitPins: false` so `PinFirstClientMods` never pins an incomplete mod set), sends `ModManifestMsg` (`107`, encoding server name and enriched blocking requirement diagnostics via `DedicatedManifestMeta`), and streams requested files (`109..111`) with queue backpressure on `PeerExt.FileTransferChannel` before completing join on `ModSyncDecision.Proceed`.
  The public third-party `SailwindCoop.ModApi` SDK (`ModApi/ModApiContracts.cs`, `ModApiRuntime.cs`, `ModApiEntityAdapter.cs`, `ModApiBubbleAdapter.cs`, `ModApiBridgeEntry.cs`, `ModFaultTracker.cs`, and zero-dependency [`Tools/ModApiSdk/CoopModBridge.cs`](../Tools/ModApiSdk/CoopModBridge.cs)) is identically exposed in both `Full` and `Thunderstore` builds (`scan-strings.ps1` clean; zero `ServerPluginLoader`/`AssemblyLoadContext` references in client `SailwindCoop.dll`). Wire messages `223..228` provide custom reliable (`<=16 KB`) and non-upgrading unreliable (`<=900 B`, optional spatial proximity `<=4000 m`) messaging (`ModPacketReliable`/`ModPacketUnreliable`), 5-scope replicated/WAL-backed `ModStateStore` (`Global`, `Vessel`, `Item`, `Player`, `Scene`, `SMA1` CRC sidecar, `WalOpKind.ModStateTransaction = 18`, `OwnerOnly`/`BubbleOnly` visibility, `Parked` `ElapsedGameHours`), and signature-validated non-executable `ModStreamChunk` (`228`, `<=1 MB`, SHA-256 verified, blocking `MZ`/`ELF`/`PK` headers). `WorldServerHost`, `ModApiRouter`, `EconomyEngine` hooks, `ServerPluginContracts`, and `.NET 10` isolated collectible `ServerPluginLoader` (`Server/Plugins/ServerPluginLoader.cs`) allow third-party `ISailwindServerPlugin` modules with economy/item/state/relay guard hooks (`modapi status`, `modapi prune <ModGuid>`, `plugins list`).
- **Session authority & transport gateway (`Sync/Bubbles/SessionGateway.cs`, `CoopSessionContext.cs`, `IAuthorityContext.cs`, `Net/MessageDirection.cs`):**
  `CoopBehaviour` owns the local profile name and avatar seed, session clock and registry. `Dedicated.PollAndTick()` processes server traffic on the Unity main thread. `CoopSessionContext` derives simulation rights from the current assignment and scoped leases. The server owns persistent world state, including in an embedded process.
  `SessionGateway.Send` requires `Playing` and sends through `DedicatedClientSession`. The client may receive state during `WaitingCatchUp`. `LocalNetId()` returns zero without an active client. `SenderNetId()` reads the server-stamped player ID from the current envelope. `IsFromServer` checks the transport peer. `RelayBubble` uses envelope subtype `0x5201` to exclude the originating member and blocks item relays during handover. `MessageDirection` checks server ingress. Some Sync modules and UI classes still depend directly on `CoopNet` during migration.
- **Smoothness & visual sync architecture (`P1.1`–`P5.3`, Protocol 134+ baseline unchanged):**
  - *Server & session clocks:* `Server/Program.cs` pumps `host.PollNetwork()` on a 1–2 ms loop decoupled from 20 TPS `host.Tick()`; `WorldServerHost` maintains monotonic `_logicOffsetMs` (`CurrentLogicMs() => ClockMs + _logicOffsetMs`) aligned with `TimeSyncMsg.ServerTick`; `DedicatedClientSession` feeds `LinkHealthMonitor` with transport silence, `TimeSync` RTT, and a client-only window of completed periodic server checks. The HUD counts unanswered checks, not LiteNetLib ACK gaps, and resets the check window on load, pause, rejoin, or a stalled client poll. Raw transport counters and server leader scoring are unchanged.
  - *Controls, winches, helm & deck:* `ControlsSync` raises held inputs (`ControlHz = 20f`) with unreliable held frames + reliable release, interpolates `RotSnapshot.Lengths` on the same `(renderTick, alpha)` as hinge joints, exposes actual `rc.currentLength` aligned with `Rotations` at `state.Tick`, defers requester acknowledgements during remote rope slew, keeps `_remoteWheelLeaseUntil` alive via steady-hold heartbeats without clobbering `ControlTrack.Gate`, ignores steering while `Locked(wheel)`, sets child `Sail` `Rigidbody`s kinematic on client boats, and preserves neutral wheel rest rotation via `InputScopePatches.EnsureWheelRestRotation` (`PreLocalRotation * AngleAxis(-preInput, Vector3.right)` + rudder offset wrap via `Mathf.DeltaAngle`). `BoatDamageSync.SyncClientWaterVisuals` slews bilge water level smoothly with `_localPumpHoldUntil` and aligns `BoatDamageWater` rotation to the world horizon; `BilgePumpSync` separates `HostMotion` (`PumpVisualMotion`) on simulators from local grab clears; `AnchorSync`, `MooringCarrySync`, and `MooringSync`/`MooringDockRequests` flush zero-velocity rest stops reliably, restore carry slaving on moored ropes, disambiguate cleats/docks for handover (`ApplyHandoverMoorings`), and reset cross-leader gates/revision caches in `ResetClientResync()` / `InvalidateHull()`.
  - *Buffers & NPC/Horizon:* `SupportPoseBuffer` resolves equal-tick cross-support collisions across `_history` and inserts idle rest anchors; `PlayerPlaybackClock` caps idle-tail latency inflation; `PlayerPoseSample.IsStationaryKeepalive` inspects hand/lie poses; `NpcBoatSync` separates near/active ships, keeps child sails kinematic, scales capture velocity by `Time.timeScale`, and restores body velocity on handover; `FarBoatRenderer` snaps on first spawn and slews sails smoothly.
  - *Dice, items, oars, charts & avatars:* `ServerDiceEngine` populates `Running`/`AnchorTick`/`PresentationAtMs`/`Rerolled`, defers `RollDurationMs` resolution to `AdvanceTables`, transitions `Remove` through `Folding -> Removed`, and assigns globally monotonic revisions (`_maxRevision`); `DiceTableView` evaluates fractional `NetClock.ServerTimeMs` and suppresses post-reveal cup shake/peek (`closingFromReveal`). `ItemOar`/`AvatarBodyEffects` sustain full 1.0 s remote oar strokes + water loops; remote `ShipItemBroom` renders via `DirtPatches.PreHold` (`AnimateRemoteBroomVisual`) without triggering local `PaintObject` cleaning; `ItemInstruments` animates compass sundials, rod spinner, spyglass elevation, `ChronometerLatitude`, and `ShipItemTotem` charging without wire schema edits; `ChartSync` skips measuring ruler previews (`color == 0`) and indexes cursor samples from `Players.TryGetAvatarPlaybackTick`; `ItemSync` runs non-blocking `PendingDrop` ground checks (`_pendingDropHits = 16`) + `DropBlendOffset` handovers; `AvatarBodyEffects` tracks `_eyeNetId` so both `0u` 3rd-person and remote props restore cleanly; `AvatarActionOverlays` adds pure-C# `KindPlayInstrument` (`250`) and `KindMooringHaul` (`251`); `CrewMusic` guards `Actor == 0` on all receivers.
  - *Crest prewarm & mod compat:* `WorldServerHost.EmitPrewarmNotifications` isolates parked vessels (`TargetLeaderNetId = 0u`, `CurrentTime = -1f`) from remote-bubble `EnvState`/`WavePhases` prewarms (`vr.AssignedBubbleId`), computes `LeaderOriginSteps` with matching FloatingOrigin sign, tracks `PeerPrewarmState.WaveHasCycle` / `WavePhaseCount` so late `EnvStateMsg`/`WavePhasesMsg` re-emit `BubblePrewarmMsg` without letting non-active bubbles overwrite `WaveSourceBubbleId`, and re-emits on leader promotions/failovers; `CrestPhaseSlewer` & `CrestWaterSync` enforce monotonic forward-only ocean time across bubble merges/switches; `ServerModCompatCoordinator` + compat adapters align `FurstMate` (`ReqBuyDog`/`Status` offset `25`, tags `15`/`18`/`6`, `GuestWorld` demotion), `SeaLife` (bubble-merge migration + disconnect despawn + leader receive block), `CustomPaintings` (Embedded host seeding + `WaitingCatchUp` deferral), `RandomEncounters` (`ClearAll` + `RestoreClientOverrides`), `VirtualCrew`, `NandCommand`, `Leopard`, `BetterStorm`, `Clothesline`, `BetterStoves`, and `BetterPorts`.
- **Abandoning vanilla freight (Dedicated/Embedded, Sailwind 1.0.2):** Update the server and clients together. For new jobs accepted by your own crew's area leader, including requests forwarded by that crew, the server records the acceptance identity and each actual crate as it spawns. Wait until all crates have appeared and set remaining crates down on shore or on deck before abandoning. A successful cancellation retires only that job's recorded crates and deducts 100 reputation per undelivered crate in the origin region from the cancelling player. It does not reverse earlier payments. Older, imported, modded or foreign-leader jobs are not retroactively matched by journal slot. Classic is unchanged. Before updating, stop the server and back up the complete world, including checkpoints, journal, plugin data and configuration. Old binaries cannot replay crew operation 51 or enforce the new freight bindings: restore the complete pre-update backup to roll back.
- **Vanilla currency exchange (Dedicated/Embedded):** Updated clients wait for the server to confirm the displayed trade before changing the wallet. Both currencies and the new exchange rates settle together. If another crew member spends the money first or the quote changes, neither side of the exchange is applied. New clients disable this action on older servers. Update all clients for this guarantee: older clients still use the legacy wallet path. Classic and Economy Overhaul's separate FX booth are unchanged. Before upgrading, stop the server and back up the full world directory (checkpoints, operation journal, and plugin data) and configuration. Once the new exchange journal format has been written, do not roll back by replacing only the binaries. Stop the server and restore the complete pre-upgrade backup before running the old binaries.
- **Dedicated/Embedded authoritative cargo adapter (opt-in):** on worlds advertising the cargo capability, the native economy book's Buy/Sell prefixes read the selection before mutating anything. A matching server price can commit a one-unit local-currency trade immediately; if the price differs, the player confirms the exact server quote by pressing the same button again. The server alone publishes wallet/item changes. A local intent is saved before commit, scoped to player, slot and world epoch; rejoin asks for status without sending the commit again. With no terminal response, a recheck of the same request is required before accepting a new checkout. Legacy prices and stock displayed by the native scroll are indicative: the authoritative quote determines availability and cost. Bulk Better Trade Book and Economy Overhaul orders and Virtual Crew supercargo sales are not supported in this mode. Classic, offline, ordinary shop purchases and Signal Flares keep their existing paths.
- **Dedicated client & bubble runtime (`Runtime/Session/DedicatedClientSession.cs`, `Sync/Bubbles/BubbleClientController.cs`, `VesselHandoverClient.cs`, `FarBoatRenderer.cs`, `CrestPhaseSlewer.cs`, `Sync/Save/ClientBootstrapSynthesizer.cs`, `WorldPackExporter.cs`, `TradeWorldIdentity.cs`):**
  `DedicatedClientSession` manages the `Idle -> Connecting -> Handshaking -> FetchingTemplate -> LoadingBootstrap -> WaitingCatchUp -> Playing` lifecycle: 2-phase Schnorr `HelloExt`, SHA-256 `template.save` cache check (`ResumeChunkIndex = -1` bypass on cache hit), `ClientBootstrapSynthesizer` overlay into `slot6.save` (with deterministic `TradeWorldIdentity.Derive`), `CatchUpBarrier`/`SpawnGrant`/`CatchUpAck`, and `SteamLink.PublishDedicatedServer` (`+sailwind_coop_join srv:<host>:<port>` via `SteamJoinLink.FormatServer`). `BubbleClientController` applies `BubbleAssign`, dispatches `RelayStampedEnvelope`, emits 2 Hz `FarBoatState` and 1.5 s `BubbleCheckpoint`, and resets resync/carry states on leader transitions. `VesselHandoverClient` waits on `BoatLocalItems.SafeToEnableBoatPhysics()` before engaging dynamic leadership; `FarBoatRenderer` drives horizon hulls (`2400..7500 m`); `CrestPhaseSlewer` aligns Gerstner phases across differing `FloatingOriginManager` offsets at `0.35 rad/s`.
- **Embedded Bubble Host & unified menu controls (`EmbeddedHostController`, `Runtime/UI/GameMenuUI.cs`, `Runtime/UI/CoopMenuUI*.cs`, `Runtime/Session/JoinPreferences.cs`, `Sync/Save/SaveSync.cs`):**
  `EmbeddedHostController` drives an in-process `EmbeddedWorldServer` directly from the host player's active single-player save (`slot0..5.save`) for multi-archipelago sailing without the 1 km cap: when started mid-game (`StartEmbeddedBubbleHostSession` -> `SaveAndStartEmbeddedBubbleHost`, outside bed/shipyard), it triggers a quick vanilla `SaveGame()`, exports the slot via `WorldPackExporter` into `BepInEx/config/SailwindCoop/embedded-worlds/slot-<N>/` (`template.save` + `WorldDatabase` + owner `AdminIds`), connects the local owner over loopback with `SkipDiskStageForLocalHost = true` / `_bubbleStayInOwnWorld = true` so the owner stays in the live scene without reloading (`LoadDedicatedBootstrapWorld`), keeps vanilla `SaveGame()` active for the owner's local bubble (`IsInOwnHostedBubbleWorld` in `SavePatches.GuestConnected()`) while `Sync World to Save` merges all distant bubbles from `WorldDatabase` back into `slot<N>.save`, and accepts 1-click joins over both Steam Relay (`SteamLink.OpenHost` + `DatagramTunnel` + `SteamLink.PublishDedicatedServer("steam:" + steamId, port, ...)` advertising `srv:[steam:<SteamID>]:<port>`) and LAN (`LanBeacon`) without pausing active players (`JoinPause`). The native 3D `GameMenuUI` `Co-op` page unifies live LAN/remote bookmarked servers (`[Server] <WorldName> 2/16`), Steam friends (P2P and Dedicated/Embedded Rich Presence), and offline bookmarks on one screen without requiring F8 or `Steam/LAN` mode toggling. `JoinPreferences.TryParseUniversal` accepts IP, domain, `IP:port`, 17-digit SteamID64, `steam:<id>[:port]`, `srv:<host>[:port]`, or pasted `+sailwind_coop_join` links in one field; `LiteNetLibWorldTransport` returns `Protocol.DedicatedRedirectMarker` (`SW_REDIRECT_DEDICATED`) if contacted with a P2P key so `CoopBehaviour.TickJoinFlow` transparently redirects to `DedicatedClientSession`. On unseeded servers (`SW_NEUTRAL_TEMPLATE_V1`), `ClientBootstrapSynthesizer` captures a live baseline `SaveContainer` from the title-screen scene (`EnsureLoadSafeFields`), sets `extraSetting = true` on server-owned vessels, and places `sceneIndex = 0` at the server's spawn pose.
- **Dedicated and Embedded economy, world replay, and reconnect (Protocol 139):**
  `WorldServerHost` splits a mission reward across online crew members at delivery time and commits the payout in a single WAL record. The delivering player keeps the rounding remainder. Shared awards credit the treasury. Shelf replays carry the remaining time until restock, and the client holds a matching shelf spawner even when the item has yet to spawn. Door states and unexpired forage cooldowns are also replayed on join and bubble changes.
  The economy authority submits its trades as deltas. The client overlays pending trades until acknowledgement, and the server rejects absolute snapshots based on older market revisions. A promoted leader preserves financed cargo whose native loan record is missing and keeps it protected until Economy Overhaul can manage it. The former leader receives an Economic Events baseline on demotion, and Dedicated clients can request it again through world resync.
  The economy authority publishes `TradeBookQuotes` (245, an optional Dedicated capability) for each confirmed currency when `HelloExtServerFlags.TradeBookQuotes` is set. Otherwise it sends local prices only (244). In 245 a sale price of -1 means no good, while 0 is a valid rounded price. The local row carries the game's whole units for sale, computed from HasGood, unrounded stock and the port purchase limit. Other rows include the game's exchange fee. WorldMap 2.2 exports `availableToBuy`, `allowsConversion`, `currencyBuys`, `currencySells` and `currencyQuoteTimes` alongside local prices. WorldServer still accepts `MarketQuotes` (244) from older clients without treating their supply as available quantity. The map uses only one currency per route. It marks restricted exchanges and omits profit if trading is unavailable.
  The client captures confirmed prices immediately and checks for price-only changes every five seconds. A timeout rebuilds pending adjustments. WorldServer invalidates quotes per port and currency, and clears all prices on authority changes. The panel displays receipt times in the browser's time zone.
  An in-place reconnect compares the loaded world's identity and template SHA-256 with the authenticated reply, then checks the 300-second window again before applying bootstrap to the scene. The loaded scene path decodes the wire bootstrap directly and skips synthesizing a disk save. A server-initiated shutdown cancels automatic reconnect.
- **Verification & Cycles 1–3 hardening:**
  Three adversarial review-and-fix cycles tightened security, persistence, save bootstrap fidelity, and join/reconnect flows: `BindAddress` strictly isolates IPv4/IPv6 sockets (`IPv6Enabled = false` on concrete IPv4, `IPAddress.Loopback` pairing on concrete IPv6); `SaveConfigSafe` patches only persisted admin/list/world-id fields onto existing `server.config.json` without clobbering ephemeral CLI flags (`--port`, `--passcode`, `--name`, `--bind`, `--max-clients`, `--region`); `op`/`deop`/`ImportOwner` require `AdminIds` operator identity (never `AdminToken` alone); corrupt manifests, orphaned WAL journals, and invalid explicit `ImportSave` paths fail closed instead of silently recreating a starter world; `VanillaSaveImporter` handles NRBF `ObjectNullMultiple` reference compression and boat `PartLayout`/`HullColors`; `WorldDatabase.TryResolveItemRelevance` preserves house-local (`parent:`) and global `CargoCarrier` (`inv:`) items beyond 3000 m while `fullWorldExport` restores held items via `LastConfirmed*` poses; `ClientBootstrapSynthesizer` unifies `CoopSettingsLogic.DedicatedCoopSaveSlot` (`6`), propagates nested crate `parentObj`, strips stale template anchors/moorings, and seeds `SaveBoatCustomizationData` so default sails remain intact; `CoopBehaviour`/`LanSearch`/`SteamJoinLink`/`GameMenuUI`/`CoopMenuUI` add IPv6/multi-DNS/quote-safe parsing, unified LAN/Steam/Dedicated `Join`, multi-attempt dedicated `AutoReconnect`, and safe mid-load disconnect teardown.
  `Tools/WorldServerSmoke/WorldServerSmoke.csproj` (`.NET 10`) tests zero-Unity assembly hygiene, secp256k1 identity/banlist, WAL crash-tail recovery, checkpoint fallback, 900/1350 m clustering, 1500 ms handover failover, 50-thread economy contention, live UDP 3-client isolation, template cache bypass, security gates, gameplay parity, FarBoat/Dice/reconnect hardening, compat sidecars/pinning/LAN beacon, 64-bit Protocol 133 Radio/CustomPaintings pinning & image transfer, Cycle 1 hardening/unicast/failover, Valheim/Minecraft world lifecycle, Cycle 2 audit hardening, `.NET 10` panel telemetry/pruning, `BubbleControlEnvelope` `0x5201` / monotonic `CurrentLogicMs()` / `ServerDiceEngine` / `EmitPrewarmNotifications` / `SeaLife` bubble-merge regressions, `SailwindCoop.ModApi` handshake/SMC3/store/router/`ServerPluginLoader` tests, `world.lock` `FileShare.Read`, and Full-edition dedicated mod discovery/live UDP chunk download/`reload-mods` (`55` tests). `Tools/RuntimeSmoke` includes Cecil and unit checks across bootstrap synthesis, bubble tick ordering, `FarBoatRenderer`, `MooringSync`, `ItemSync`, `CoopBehaviour`, `DedicatedModCapabilities`, `ModCapabilityMap`, `HostBookmarks` `v2`, `HasValidWorldCheckpoint`, `SessionGateway` `CanSendUnreliable`/`IsReceivingUnreliable` guards, `main` avatar animation/voice/stream-policy/bilge-water/fast-reconnect regressions, smoothness/visual-sync wiring, `ModApi` smoke tests, and LAN/Steam/universal join hardening (`302` tests). `Server/SailwindCoop.Server.csproj --smoke-boot` verifies headless UDP startup, tick loop, `logs/server.status.json` output, and clean `DrainAndSave()` shutdown.

**Verification.** Smoke checks (2026-12-11, `Protocol 139`, `16a89b7`) passed for Debug, Full, Thunderstore, DevConsole, Server, and WorldMap with zero errors and warnings. The Thunderstore string scan found zero matches. ProtocolSmoke covered 176 message types, 284 populated round-trips, and 46,498 truncated packets. RuntimeSmoke passed 302/302, WorldServerSmoke 58/58, and CompatSmoke 65/65. The Linux x64 package passed `--smoke-boot` from an extracted archive in Ubuntu under WSL and saved a checkpoint. The .NET Framework and .NET 10 smoke checks
do not replace in-game Unity Mono acceptance (§3 and §6 of the local status notes). Section 3 records
each in-game acceptance result and lists what remains unverified. Check it before claiming
a subsystem works.
