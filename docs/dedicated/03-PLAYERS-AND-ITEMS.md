# 03. Players, the shared item registry, and communication

[Project map](README.md) · [World and bubbles](02-WORLD-AND-VESSELS.md) · [Economy and persistence](04-ECONOMY-AND-SAVE.md)

## Replacing `Role.Host` checks with an authority context (`CoopSessionContext`)

[ItemSync.cs](../../Sync/Items/ItemSync.cs#L17-L18), [BoatSync.cs](../../Sync/Boats/BoatSync.cs#L131), and other `*Sync` modules currently use the hard-coded check `_net.Role == Role.Host` for physics, economy, and network authority. In the new architecture, a single client can simultaneously be:
- the `BubbleLeader` for boats and items in its own bubble (`SimulatesBoat(boatIndex) == true`);
- a `BubbleMember` in a remote or linked bubble when another client simulates both hulls;
- connected to `EmbeddedWorldServer` (`PeerHost`) or a remote `SailwindCoop.Server` (`Dedicated`).

The [IAuthorityContext.cs](../../Sync/Bubbles/IAuthorityContext.cs) interface, its [CoopSessionContext.cs](../../Sync/Bubbles/CoopSessionContext.cs) implementation, and the shared [SessionGateway.cs](../../Sync/Bubbles/SessionGateway.cs) handle these cases:
- **IsWorldAuthority** is false for DedicatedClientSession participants: WorldServerHost holds world authority, including for the owner in an internal Embedded session. CoopBehaviour.IsInOwnHostedBubbleWorld identifies that local Embedded client, not authority to write world state.
- **`HasBubbleAssignment` / `IsBubbleLeader`** reflect the client's active assignment `(ActiveBubbleId, ActiveBubbleEpoch)` in WorldServer sessions. Legacy fallbacks belong to retired Classic P2P and are not another supported session path.
- **`SimulatesBoat(ushort boatIndex)`** is true on the `BubbleLeader` client if `boatIndex` appears in the active bubble's `SimulatedBoatIndices`.
- **`SimulatesItem(uint itemId, ushort supportBoatIndex)`** checks whether `supportBoatIndex != ushort.MaxValue`. If so, it uses `SimulatesBoat(supportBoatIndex)`. Otherwise, for items on shore or in the water, it checks `IsBubbleLeader`.
- **`DrivesRemoteBoat(ushort boatIndex)`** is true for all `Slaved` hulls in the bubble on a `BubbleMember`.

## Presence, moving between decks, needs, and individual sleep

| Mechanic | Existing modules | Behavior in the `WorldServer` + `Bubble` model |
|---|---|---|
| Pose, head, hands, and IK (`PlayerState`) | [PlayerSync.cs](../../Sync/Players/PlayerSync.cs), [PlayerPlaybackClock.cs](../../Sync/Players/PlayerPlaybackClock.cs), [PoseSupportOrder.cs](../../Sync/Players/PoseSupportOrder.cs) | The client moves `playerObserver` locally and sends `PlayerState` to the server (`CoordFrame.Boat` with `BoatIndex` on deck, or `CoordFrame.World` in `real-space` on shore). The `.NET` server updates the player's `real-space` position in the spatial index and relays the packet only to members of the same `BubbleId`. The receiver applies the hull and `walkCollider` first, followed by the pose, IK, and held item. |
| Boarding another vessel, jumping, climbing ladders, and swimming | `PlayerEmbarkerNew`, `BoatLadder`, `PlayerKnockdown`, `SplashDetector` | By the time the boats are `900 m` apart, they already share one `BubbleId` and one `BubbleLeader`. When player `B2` jumps onto deck `A`, only the `CoordFrame.Boat` reference changes to `BoatIndex(A)`. The `SupportHistory` interpolation buffer resets without interrupting the subscription. A player aboard another boat creates a **hard dependency edge**: the server blocks `BubbleSplit` until the player returns to their own boat or reaches shore. |
| Spawning and recovery (`SpawnGrant` / `Recovery`) | [RecoveryPatches.cs](../../Sync/World/RecoveryPatches.cs), [BoatTeleport.cs](../../Sync/Boats/BoatTeleport.cs), [CoopProfile.cs](../../Sync/Save/CoopProfile.cs) | `WorldServer` stores each profile's last safe support as `(SupportKind, VesselId, Generation, DeckPose)` or `(SceneKey, RealPose)`. On join, if the support is the player's own vessel or a crew vessel, the server spawns the player at the vessel's current coordinates, waking it from `Parked` or adding the player to its active bubble. If the vessel has sunk or is unavailable, the player spawns at the profile's last visited port. The fallback to the host's boat #1 has been removed. |
| Needs (`Food`, `Water`, `Sleep`, `Vitamins`, `Protein`, `Alcohol`, `Tobacco`) | `NeedsFrameRatePatches`, `PlayerNeeds` | `PlayerProfile` on the `.NET` server holds authoritative values. The client updates needs continuously and periodically syncs deltas. A server operation on the `ItemId` confirms food or water consumption, preventing duplicate consumption after disconnects. Needs do not deplete while players are offline, so they cannot starve while disconnected. |
| Sleeping in a bunk, visiting a tavern or hot spring | [SleepSync.cs](../../Sync/World/SleepSync.cs) | **Shared sleep with server clock fast-forward:** in Dedicated mode, `AllowAllOnlineSleepFastForward` is enabled by the Dedicated gameplay profile. When all eligible online players are asleep, the server fast-forwards the shared clock at 4× at sea or 144× when everyone permits a time skip (`WorldClockRates`), and clients use the same rate for Sun and recovery between snapshots. At sea the bubble leader also simulates at 4× ([SleepPhysics.cs](../../Sync/World/SleepPhysics.cs)), so the ship covers the distance of the hours that pass; followers stay at 1× and receive the poses. A time skip moves only the clock. Individual sleep recovers at `PersonalWarp = 4f` without advancing the server clock. A boat alarm (`GameplayNoticeKind.BoatAlarm`) wakes everyone asleep on that hull. During shared sleep at sea a hard hit and a grounding also raise it, except at a mooring. |
| Sitting and leaning (`Sit`/`Lean`), emotes, and avatars | `PlayerSit`, `SitGeometry`, `AvatarCatalog`, `NpcAppearance`, `AvatarBodyEffects` | The `.NET` server stores the selected skin string in the player profile. `AvatarChange` updates it and broadcasts it to the current bubble. Seat attachments to railings, barrels, or the shore, as well as pipe smoke and visible breath, are sent only within the active `BubbleId`. |

## Shared item registry (`ItemId`) for `WorldServer` and `BubbleLeader`

The `.NET` server stores all world items centrally, while each bubble simulates live deck and throwing physics:

1. **Single ID allocator.** Only the `.NET` server issues a persistent `uint ItemId`. It is stored in `world-state.bin` and mapped `1:1` to `SavePrefabData.instanceId` during `JoinBootstrapDto`. Persistent worlds must never match identical crates by proximity.
2. **`ItemRecord` structure on the `.NET` server:**
   - `uint ItemId`, `int PrefabIndex`, `uint LifecycleRevision`, `uint ItemRevision`;
   - `CanonicalPlacement`: `WorldShore(SceneKey, RealPose)` | `VesselDeck(VesselId, LocalPose, Nailed)` | `Container(CrateItemId, LocalPose)` | `Fixture(ParentItemId, SlotKey)` | `PlayerBelt(PlayerId, Slot 0..4)` | `PlayerHand(PlayerId, LastConfirmedSupport)` | `Tombstone(Reason)`;
   - `SemanticState` (`ItemRecord` fields in [WorldModels.cs](../../WorldServer/Storage/WorldModels.cs)): durability (`Health`), quantity (`Amount`), numeric slots `ExtraValues[5]`, server timestamp `LastTickUtcMs`, and removal reason `TombstoneReason`. Adapter and mod item state is stored separately in `Sidecars["compat:*"]` ([ServerModCompatCoordinator.cs](../../WorldServer/Mods/ServerModCompatCoordinator.cs)) and `Sidecars["modapi:v1"]` ([ModApiStore.cs](../../WorldServer/Mods/ModApiStore.cs)).

```text
[Loose on deck, ashore, or afloat] ──> BubbleLeader simulates physics (ItemRigidbody on walkCol / SimpleFloatingObject).
                                       BubbleCheckpoint records settled poses and changes.
[Held by PlayerId]                 ──> The server moves the item to PlayerHand(PlayerId, LastConfirmedSupport).
                                       The holder sends the pose to the bubble. On disconnect, the server returns
                                       the item to LastConfirmedSupport with a new ItemRevision, avoiding loss or duplication.
[On personal belt, Belt(0..4)]     ──> The server stores ItemId in PlayerBelt(PlayerId, Slot).
                                       Within the bubble, BeltState displays the item on the avatar's belt.
[In a crate, hold, or container]    ──> Move atomically to Container(CrateItemId). BubbleLeader updates the hull mass;
                                       the server tracks the contents.
[Consumed, delivered, or destroyed] ──> Record a Tombstone with LifecycleRevision and ignore late packets.
```

### Behavior by item mechanic

| Mechanic | Existing files | Contract in the new architecture |
|---|---|---|
| Picking up, throwing, catching in midair, and attaching to walls (`F`) | [ItemSync.cs](../../Sync/Items/ItemSync.cs), [ItemSync.Physics.cs](../../Sync/Items/ItemSync.Physics.cs), [ItemStateGate.cs](../../Sync/Items/ItemStateGate.cs), `ItemCatchSync` | Picking up or placing an item sends a request with `KnownRevision`. The player or leader checks wall collisions against `walkCollider`. Within a `0.28 s` window, the `BubbleLeader` authorizes free flight and midair catches. The server records the final support. During `VesselHandover`, `VesselHandoverSnapshot.LiveItems` transfers airborne or rolling items along with their velocities. |
| Cooking, stoves, pots, kettles, food spoilage, and fuel | `ItemAgeing`, `ItemComponents`, `ItemSemanticState` | The `BubbleLeader` updates these systems while the bubble is active and periodically sends state to the server via `ItemExtra` / `BubbleCheckpoint`. When a `Parked` vessel with no players nearby wakes up, cooking and cooling timers advance linearly by the elapsed world time. An unattended stove cools down normally but cannot burn down the ship. |
| Multi-step operations (chopping, slicing, caulking, oil, candles, salt, and pouring) | [ItemOperations.cs](../../Sync/Items/ItemOperations.cs), `OperationLedger` | Each step uses a WAL `OperationId` on the `.NET` server. The server reduces or removes the source consumable, assigns persistent `ItemId` values to the resulting firewood, pieces, or sealed crates, and issues a receipt exactly once. |
| Fishing, rods, floats, and catches | `ItemInstruments`, `InstrumentRequestEpoch`, `FishCatch`, `RodState` | The bubble receives line and float visuals (`RodState`). Hooking a fish sends `FishCatch` with an `OperationId` to the `.NET` server, which issues a new `ItemId` without creating duplicates if the packet is retried. |
| Charts, instruments, wind totem, foraging spots, and house doors | `ChartSync`, `WindTotemSync`, `OrbCarrySync`, `ForageSync`, `HouseDoorSync` | Interaction requests (`ChartRequest`, `WindRequest`, `OrbRequest`, `InstrumentRequest`) go through `WorldServerHost` to the active `BubbleLeader` via `RelayStampedEnvelope` (`222`). State replies and the 3D cursor (`ChartCursor`) are broadcast within the bubble. For `ForageTaken` (which requires a finite `Cooldown`) and `HouseDoor`, the server checks that the session is in the `Playing` stage. `WorldServerHost` relays both within the active bubble. |

## Voice, audio occlusion, and tabletop dice

| Subsystem | Implementation in the shared architecture | Acceptance criteria |
|---|---|---|
| **Spatial voice chat and structural occlusion** | Microphone capture, `sailwind_rnnoise.dll`, `sailwind_opus.dll`, `VoiceSpeaker`, and calculations for attenuation and filtering through bulkheads ([WorldAudioOcclusion.cs](../../Sync/World/WorldAudioOcclusion.cs), [AudioOcclusionMath.cs](../../Sync/World/AudioOcclusionMath.cs)) run **only on clients**. The `.NET` server does not link native audio libraries, decode Opus, or load colliders. It validates the `VoiceData` header, inserts the actual `SpeakerNetId`, and forwards the frame in `O(bubble_size)` time to members of the same bubble within `70 m` (or `135 m` for `Shout`). | Bulkheads muffle speech in the hold. Players in other archipelagos receive `0` bytes of voice traffic. Server DSP uses `0%` CPU. |
| **Action sounds (`PlayerActionSoundSync`)** | The server relays sounds only within the bubble. Clients automatically stop looping sounds (winch, fishing rod) when the source leaves the bubble or disconnects. The listener's client applies occlusion. | No sounds continue looping after bubbles split or a player exits with `Alt+F4`. |
| **Dice and Liar's Dice ([DiceSync.cs](../../Sync/Dice/DiceSync.cs), [ServerDiceEngine.cs](../../WorldServer/Social/ServerDiceEngine.cs))** | The table engine (`DiceGame`, `LiarDiceGame`) runs in pure C# on the `.NET` server. `ServerDiceEngine` maintains a monotonic `_maxRevision`, sends each cup's hidden dice only to its owner, and uses `EconomyEngine` to handle bets, payouts, and disconnect refunds. It defers roll completion until the animation ends (`AdvanceTables` after `RollDurationMs`), transitions dismissed tables through `Folding -> Removed` while tracking `_removedTableIds`, and reassigns the table's bubble through `ReassignOwnerBubble`. | Games can run simultaneously in different taverns or aboard different ships. Network traffic reveals no other player's hidden dice. Disconnects trigger the correct settlement or refund. |
