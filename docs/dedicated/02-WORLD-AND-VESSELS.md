# 02. The world, bubble physics, Crest, and vessel handovers

[Project map](README.md) · [Session and protocol](01-SESSION.md) · [Players and items](03-PLAYERS-AND-ITEMS.md) · [Clustering and edge cases](07-PROXIMITY-REPLICATION.md)

## Vanilla engine limits confirmed in bytecode

Decompiling the installed `Sailwind 1.0-beta` build (`Assembly-CSharp.dll` and `Crest.dll`) explains why a single `Sailwind.exe` process cannot simulate physics across multiple archipelagos at once. It also identifies the thresholds the bubble model must respect:

| Engine component | Bytecode findings | Architectural implications |
|---|---|---|
| `Crest.SimSettingsAnimatedWaves`, `Crest.QueryDisplacements` | The default is `_collisionSource = ComputeShaderQueries` (`_maxQueryCount = 4096`). `QueryDisplacements` samples the GPU texture `_LD_TexArray_AnimatedWaves` and `QueryFlow` around a single `OceanRenderer.Instance.Viewpoint`. The `GerstnerWavesCPU` fallback uses a single `FindObjectOfType<ShapeGerstnerBatched>()` and ignores the GPU depth map `LodDataMgrSeaFloorDepth` (`_attenuationInShallows = 0.95f`). | Without GPU Crest, waves do not attenuate in bays. A single `Viewpoint` cannot simulate water in two archipelagos 150 km apart. Each active bubble needs its own client-side `BubbleLeader` running native GPU Crest. |
| `OceanUpdaterCrest.DCTInertiaUpdate` | Scales inertial wave amplitude using the global `GameState.distanceToLand` and `GameState.eyesFullyClosed` values and reads the global `Wind.currentWind`. | Open water and sheltered bays require independent `OceanUpdaterCrest` instances. As bubbles approach, these parameters must converge before the merge. |
| `Wind.SetNewWindTarget` / `GetCurrentTradeWind`, `BoatWind` | The static `Wind.currentWind` vector depends on the coordinates of a single `Refs.observerMirror`, one `Weather.instance.currentRegion`, and one `WeatherStorms.currentStormDistance`. | The `BubbleLeader` must compute local wind for its own area, while the `.NET` server coordinates roaming storms worldwide. |
| `FloatingOriginManager` | The globe scale is `1° = 9000 m` (`GetGlobeCoords`). The entire `float32` world shifts around a single `shifterObject`. `ShapeGerstnerBatched.SetOrigin(-shiftVector)` compensates by adding `Vector3.Dot(newOrigin, k_i)` to `_phases[i]`. | Physics bodies must stay within `~1–2 km` of the `(0,0,0)` origin on their `BubbleLeader`. Otherwise, `HingeJoint`/`ConfigurableJoint`/`ItemRigidbody` lose accuracy due to `float32` precision limits. |
| `IslandHorizon` | `islandLoadDistance = 1800f`, `fullyEmergedDistance = 1000f`. Starting at `1000 m` (`InverseLerp(1000f, 2250f, distance)`), the island gradually drops along the Y axis to `maxDrop = -20 m` / `sunkHeight = -500 m` relative to `player.position`. | To keep all vessels in a shared bubble at the same physical height relative to docks and the seabed without shifting the shoreline, the merge radius **must be ≤ 1000 m** (chosen value: `R_merge = 900 m`). |
| `BoatHorizon.DistanceCheck` and `UpdateKinematic` | The check is hard-coded: `closeToPlayer = (distanceToPlayer <= 1000f \|\| GameState.currentBoat == transform)`. If `closeToPlayer == false`, `BoatHorizon.UpdateKinematic` forces `rigidbody.isKinematic = true`, and `BoatLocalItems.Update` calls `CacheItemsOnOutOfRange()` and destroys live deck items. | A second boat `900..1350 m` from the `BubbleLeader` (while towing or during split hysteresis) will become kinematic and lose its deck crates unless Harmony patches `BoatHorizon.DistanceCheck`. |
| `BoatLocalItems.SpawnCachedItems` and `SafeToEnableBoatPhysics` | Spawning cached deck items requires `rigidbody.isKinematic == true`. `SafeToEnableBoatPhysics()` returns `true` only after `10` `FixedUpdate` frames have elapsed since `itemsLoaded = true`. | During a merge, the incoming `BubbleLeader` must receive the manifest and spawn the incoming boat's cached items during `BubblePrewarm`. **The boat must remain kinematic for at least 10 FixedUpdate steps before the new leader takes over dynamic physics.** |
| `BoatMass.FixedUpdate` (`Update` on <= 1.0.6) and `BoatDamage.DailyDamage` | `BoatMass.FixedUpdate` (`Update` on <= 1.0.6) checks `if (GameState.lastBoat != base.transform) return;`, and `UpdateMass()` adds `160f` only at the `Refs.observerMirror` position for `GameState.currentBoat`. Likewise, `BoatDamage.DailyDamage` runs only for `GameState.lastBoat`. | A `BubbleLeader` simulating two or more boats in one bubble needs Harmony patches for `BoatMass` (sum all crew aboard using `BoatAuthority` poses) and `BoatDamage` (wear and flooding on every vessel in the bubble). |

## Vessel states and calibrated distance bands

Each vessel (`VesselId`, `BoatIndex`) has one of four states in the `.NET` server database and in client scenes:

```text
  [0..900 m]               [900..2400 m]             [2400..6500 m]            [> 6500 m / 0 players]
  Shared bubble            Prewarm                   Far horizon               Isolated / Parked
+--------------+         +--------------------+    +--------------------+    +------------------------+
|  Simulated   | <-----> |  Own BubbleLeader  |    |   HorizonGhost     |    |         Parked         |
|  (on Leader) | Handover| + kinematic proxy  |    | (FarBoatState at   |    | (frozen in server DB   |
|  Slaved (on  |         | + Crest wave and   |    |  1-2 Hz; no deck   |    |  with the final        |
|  Member)     |         |   phase alignment  |    |  cache or voice)   |    |  BubbleCheckpoint)     |
+--------------+         +--------------------+    +--------------------+    +------------------------+
```

The thresholds below measure the distance between the centers of the closest active objects in two bubbles. Exit thresholds always exceed entry thresholds to provide hysteresis:

| Zone / event | Entry threshold | Exit threshold (hysteresis) | Purpose and data |
|---|---|---|---|
| **Horizon (`Horizon`)** | `R_horizon_enter = 6500 m` | `R_horizon_exit = 7500 m` | The server starts sending `FarBoatState` (`1–2 Hz`) so players can see the hull, heading, and sails through a spyglass. No items, avatars, or voice data are sent. |
| **Prewarm (`Prewarm`)** | `R_prewarm_enter = 2400 m` | `R_prewarm_exit = 2800 m` | The server sends `BubblePrewarm`. The prospective `BubbleLeader` prepares the incoming hull with `isKinematic = true` and instantiates `BoatLocalItems`. The other side gradually aligns wave time, weight, and `_phases` in `CrestWaterSync`. |
| **Merge (`Merge`)** | `R_merge = clamp(900 + v_closing * 4.0, 900, 1100)` m | `R_split = 1350 m` held for `>= 10 s` with `0` locks | At `<= 900 m`, both vessels are already within the `1000 m` island horizon, but contact is still roughly 60 seconds or more away at a cruising speed of 12 knots. `VesselHandover` brings both vessels into a single `BubbleId`. |
| **Voice (`Voice`)** | `70 m` for normal speech / `135 m` for shouting (`Shout`) | Relay within `BubbleId` | The server forwards `VoiceData` only to listeners in the same bubble and within speaking range. |

### Harmony patches for vessel activity and damage ([BoatActivityPatches.cs](../../Sync/Boats/BoatActivityPatches.cs), [BoatDamageSync.cs](../../Sync/Boats/BoatDamageSync.cs))

1. **`BoatActivityPatches` (three hooks):**
   - **`BoatHorizonPerformanceSwitcher.SetHidden` (`PreSetHidden`):** keeps a vessel active (`newState = true`) when both `Authority.HasBubbleAssignment` and `Authority.SimulatesBoat(boatIndex)` are true, or when a player is nearby in legacy host mode.
   - **`BoatHorizon.DistanceCheck` (`PostDistanceCheck`):** if `Boats.Drives(__instance.transform)` or `Authority.SimulatesBoat(boatIndex)` is true, sets `__instance.closeToPlayer = true`. This prevents the boat from becoming kinematic and blocks `BoatLocalItems.CacheItemsOnOutOfRange()` throughout the bubble, out to `1350+ m`.
   - **`BoatMass.FixedUpdate` / `Update` (`PostBoatMassUpdate`):** at up to 10 Hz (`0.1 s`), forces a call to `UpdateMass` for each vessel the `BubbleLeader` simulates (`Authority.SimulatesBoat(boatIndex)`) other than the local `GameState.lastBoat`.
2. **`BoatDamageSync` and `BoatDamagePatches`:** manage hull wear and bilge water visuals for multiple vessels in the bubble via `_fleet` (`BoatContexts<BoatDamageSync>`) and [SessionGateway.cs](../../Sync/Bubbles/SessionGateway.cs) (`SimulatesBoat` / `DrivesRemoteBoat`). They suppress `DailyDamage`/`Impact`/`Overflow`/`WaterIntake` on slaved hulls and use `SyncClientWaterVisuals` to smooth water level updates on kinematic boats.

## Origin-independent wave alignment with `CrestWaterSync` and prewarming (`Prewarm`)

> With unified wave replay (protocol 161 and later), follower playback uses the shared near-group presentation tick and performs a transient live surface transition on route changes. It does not mutate a still-authoritative leader through the extended inter-bubble multiset prewarm. The optional `CrestExtendedPrewarm` setting and the legacy projection below apply only when the unified Crest clock patch could not be installed; this setting remains off by default.

The key relationship comes from [ShapeGerstnerBatched.SetOrigin](../../Sync/World/CrestWaterSync.cs):
In `Crest`, the wave at a shifted world position $\mathbf{x}_{\text{local}}$ is $\sin(\mathbf{k}_i \cdot \mathbf{x}_{\text{local}} + \varphi_i + \omega_i t)$. For the same physical point in the ocean $\mathbf{x}_{\text{real}}$, the local coordinates on machines $A$ and $B$ depend on their current `FloatingOriginManager.instance.outCurrentOffset` values ($\mathbf{o}_A, \mathbf{o}_B$):
$$\mathbf{x}_{\text{local}, A} = \mathbf{x}_{\text{real}} + \mathbf{o}_A, \qquad \mathbf{x}_{\text{local}, B} = \mathbf{x}_{\text{real}} + \mathbf{o}_B$$
At distances of `900..2400 m`, one machine may have crossed a `shiftDistance` boundary while the other has not. To match wave heights at every point despite different origins, client $B$ must compute the target phase for each wave component $i$ as follows:
$$\mathbf{k}_i = \frac{2\pi}{\lambda_i} \Big(\cos(\theta_{\text{wind}} + \alpha_i),\; 0,\; \sin(\theta_{\text{wind}} + \alpha_i)\Big)$$
$$\varphi_{i,\text{target}}^{(B)} = \operatorname{Repeat}\Big(\varphi_i^{(A)} + \mathbf{k}_i \cdot (\mathbf{o}_A - \mathbf{o}_B),\; 2\pi\Big)$$

**How `WorldServerHost.EmitPrewarmNotifications`, [CrestPhaseSlewer.cs](../../Sync/Bubbles/CrestPhaseSlewer.cs), and [CrestWaterSync.cs](../../Sync/World/CrestWaterSync.cs) ensure a smooth transition into `Prewarm` (`900..2400 m`):**
Before $B$ hands over the boat, its `Rigidbody` is still dynamic. Overwriting `_phases` instantly would move a wave crest by 2–3 meters in a single frame, throwing the boat and cargo into the air. Instead:
1. On the server, `WorldServerHost.EmitPrewarmNotifications` tracks each member's state in `PeerPrewarmState` (`WaveHasCycle`, `WavePhaseCount`, `WaveTargetLeaderNetId`). It sends `BubblePrewarm` with the leader's integer origin steps (`LeaderOriginStepsX/Z = -(int)Math.Round(leaderPos / 1000.0)`), water cycle, and phase array. If the target vessel has no active leader (`Parked`, `srcBubbleId == 0`) or the wave source disappears, the server explicitly isolates prewarming for the parked boat (`TargetLeaderNetId = 0`, `CurrentTime = -1f`). It resends `BubblePrewarm` when the leader has valid phases and a valid cycle.
2. When client $B$, the future member, receives `BubblePrewarm` with `TargetLeaderNetId != 0`, it uses `CrestPhaseSlewer` to calculate $\varphi_{i,\text{target}}^{(B)}$ for both wave sets (`windWaves`, `inertiaWaves`) using the formula above, then finds the shortest angular error:
   $$\Delta \varphi_i = \operatorname{Repeat}\big(\varphi_{i,\text{target}}^{(B)} - \varphi_{i,\text{local}}^{(B)} + \pi,\; 2\pi\big) - \pi$$
3. It gradually adjusts the local phase (`CrestPhaseMath.DefaultMaxSlewRadPerSec = 0.35f` rad/s). This takes about 3–9 seconds and is imperceptible to the crew:
   $$\varphi_{i,\text{local}}^{(B)} \leftarrow \operatorname{Repeat}\Big(\varphi_{i,\text{local}}^{(B)} + \operatorname{Clamp}(\Delta \varphi_i,\; -0.35\,\Delta t,\; +0.35\,\Delta t),\; 2\pi\Big)$$
4. In parallel, `CrestWaterSync` adjusts `CurrentTime` via `SlewPrewarmTime`. The strictly monotonic `keepMonotonicProvider` keeps ocean time moving forward, even when switching providers. `CrestWaterSync` also adjusts `windWaves._weight` at `<= 0.15/s` (`MaxWeightSlewPerSec`). By `R_merge = 900 m`, the ocean surfaces on $A$ and $B$ nearly coincide, so switching to kinematic member mode does not cause the deck to jump.

## Vessel authority transfer protocol (`VesselHandover` and `Leader Failover`)

A strict five-step state machine transfers physics authority over a vessel. The monotonically increasing bubble epoch `BubbleEpoch` guards each transition:

```text
WorldServer                   OldOwner (B1)                       NewLeader (A1)
     |                              |                                    |
     |-- VesselHandoverFreeze ----->|                                    |
     |   (HandoverId, NewEpoch)     | 1. At a FixedUpdate boundary, take |
     |                              |    VesselHandoverSnapshot          |
     |                              | 2. Call BoatSync.EngageSlave       |
     |<-- VesselHandoverSnapshot ---|    (isKinematic=true, SyncTransf.) |
     |                              |                                    |
     |-- BubbleAssign(NewEpoch) --->| (to the other bubble members)      |
     |-- VesselHandoverSnapshot ---------------------------------------->|
     |                                                                   | 3. Wait for itemsLoaded==true
     |                                                                   | 4. Set pose, velocities,
     |                                                                   |    lines, rudder, anchors;
     |                                                                   |    isKinematic=false + SyncTransf.
     |<-- VesselHandoverCommit ------------------------------------------|
     |-- VesselHandoverCommit ----->| (allow BoatState for NewEpoch)     |
```

### `VesselHandoverSnapshot` contents and application rules
- **Body and motion:** `RealPos`, `Rot`, `LinearVel` (`rb.velocity`), `AngularVel` (`rb.angularVelocity`), and the exact `ServerTick`.
- **Controls:** an array of all `RopeController.currentLength` values (sheets, halyards, reefing lines, with binding order determined by `BoatIndex` and `Generation`), `GPButtonSteeringWheel.currentInput`, and `locked`.
- **Anchor and moorings:** the `Anchor.set` flag, `isHeld`, anchor line length `currentLength`, and a `MooringLinkDto` array with fields `(MooringIndex, IsVesselTarget, TargetDockId, TargetBoatIndex, TargetCleatIndex, SpringLength, IsActive)`.
- **Damage and deck items:** `waterLevel`, `hullDamage`, `oakum`, and the local poses of loose `ShipItem` objects moved or thrown in the last second that have not yet entered `PuppetSettled`.
- **Preserving the player's frame of reference when switching to kinematic mode on `B1`:** before setting `isKinematic = true`, `B1` records the player's deck-relative position (`boat.InverseTransformPoint(player.position)`), applies the first pose, and immediately calls `Physics.SyncTransforms()`. This prevents the deck collider from lagging by one `FixedUpdate` frame and the character from falling into the hold (the same proven pattern as in [BoatSync.cs](../../Sync/Boats/BoatSync.cs#L608-L658)).
- **Switching to `A1`:** `A1` sets `BoatPhysicsSwitcher.enabled = true`, resets `paused = false`, sets `rb.isKinematic = false` and `rb.interpolation = RigidbodyInterpolation.Interpolate`, assigns `rb.velocity = LinearVel` and `rb.angularVelocity = AngularVel`, applies line lengths without triggering `QuickRelease`, and calls `Physics.SyncTransforms()`.

### Emergency takeover (`Leader Failover`) and dormant vessels (`Parked`)
1. **Handover timeout or disconnect (`1500 ms`):** if the `OldOwner` during a merge or the active `BubbleLeader` during an abrupt exit (`Alt+F4`) fails to respond for more than `1500 ms` or closes the socket, the `.NET` server increments `BubbleEpoch` and selects a new leader from the remaining members. It builds `VesselHandoverSnapshot` from the last received `BubbleCheckpoint` (age `<= 1.5 s`) plus all subsequent confirmed WAL mutations.
2. **Parking a vessel (`Parked`):** when the last player sails beyond `R_split` on another boat or disconnects, the `BubbleLeader` sends a final `BubbleCheckpoint` before the bubble closes. After an abrupt exit, the server uses the last saved `BubbleCheckpoint`. The server marks the vessel as `Parked` and stores all `real-space` coordinates, moorings, anchor state, and cargo in the database. When any player comes within `2400 m` of the `Parked` vessel, it wakes up in a new bubble.

## Vessel subsystems within a bubble

| Subsystem | Behavior on `BubbleLeader` / `BubbleMember` | Persistence on `WorldServer` |
|---|---|---|
| `ControlsSync` | A `BubbleMember` sends `ControlRequest`/`SteerRequest`/`WheelLockRequest` (`ToBubbleLeader`). The leader applies the requests to `RopeController`/`Rudder` and sends `ControlState` to bubble members. | `BubbleCheckpoint` includes all current line lengths and the wheel lock state. |
| `AnchorSync` | The leader simulates the `Anchor` and its `ConfigurableJoint`, evaluating `canPull` and handling `SetAnchor()`. Members keep a kinematic copy. | The server database stores the `set` state and anchor line length by `VesselId`. |
| `MooringSync`, `MooringCarrySync` | The bubble leader simulates spring links to a dock (`TargetDockId`) or another vessel (`IsVesselTarget`, `TargetBoatIndex`, `TargetCleatIndex`), as well as the carried end of the line. **A mooring or towline between vessels prevents the bubble from splitting (`HardDependencyEdge`)**, keeping both hulls under the same leader. | Links `(MooringIndex, IsVesselTarget, TargetDockId, TargetBoatIndex, TargetCleatIndex, SpringLength, IsActive)` are stored in `VesselRecord.Moorings` and rebound on handover. |
| `BoatDamageSync`, `BilgePumpSync` | The leader calculates impacts, flooding, pumping, and bailing with a bucket for all vessels in the bubble. | `waterLevel`, `hullDamage`, and `oakum` are included in `BubbleCheckpoint` and repair operations. |
| `DirtSync` | Surface marks and cleaning ([DirtSync.cs](../../Sync/Boats/DirtSync.cs)) are relayed via live `DirtRequest`/`DirtState` messages (`BulkStateChannel = 2`) only within the active bubble. Neither `world-state.bin` nor `VesselRecord` stores binary dirt PNGs. | When a vessel enters the bubble, the client requests live state from the `BubbleLeader`. |
| `NpcBoatSync` | The bubble leader simulates nearby NPC traders (`NPCBoatController`) and sends `NpcBoatState` to members. `BubbleCheckpoint` does not store AI routes. After a handover, the new leader takes over local simulation of active NPC boats. | AI poses and inputs are synchronized in real time within the `BubbleId`. |
| `ShipyardSync`, `ShipyardRefitSync` | Only the buyer sees the order preview. The `Refit` runs as a transaction on the `.NET` server once confirmed. It increments the vessel's `Generation` and sends `RefitState` to the current bubble to rebuild just that hull. | The server database stores the hull configuration, sails, colors, and `Generation`. |
| `BoatTeleport` | F8 requests a server teleport to the player's own boat in another archipelago. The server moves the player from the previous bubble to the target boat's bubble, waking the boat from `Parked` if necessary. | Updates the profile's supporting `VesselId` and recalculates subscriptions. |
