# 07. Bubble clustering, bandwidth, and edge cases

[Project map](README.md) · [Session and protocol](01-SESSION.md) · [World and bubbles](02-WORLD-AND-VESSELS.md)

## `WorldServer` clustering algorithm (spatial hash + union-find, 4 Hz)

Every `250 ms` (4 Hz), the `.NET` server recalculates active simulation bubbles in `real-space` for all non-parked entities (players and active or waking vessels):

1. **Spatial hash grid (`CellSize = 2000 m`):** The server assigns each active entity to cell `(floor(x / 2000), floor(z / 2000))`. It searches for neighboring pairs only within a `3×3` block of cells in `O(N)` time. Grid cells **only speed up the search**. They are not physical boundaries.
2. **Graph edges and union-find hysteresis:** Two vessels (or a vessel and a lone swimmer) $u, v$ belong to the same connected component (`BubbleId`) if **at least one** of these conditions holds:
   - **Hard dependency (`HardDependencyEdge`, independent of distance):**
     1. A player is on the vessel's deck (`Player.BoatIndex == V`).
     2. A mooring or tow line (`MooringLink(V1, V2)`) or a grappling hook connects the vessels.
     3. A third-party mod holds an active dynamic link lease, `ModBubbleLinkLease` (`BubbleControlEnvelope` `254`, subtypes `100` `VesselLinkLease` / `101` `VesselLinkRelease`, TTL `1..30 s`). Each peer can hold up to `16` active leases (`MaxLeasesPerPeer`). The server clears leases on expiry or disconnect.
     4. Players on different boats are handing over an item, or a thrown item is still in flight within the active window (`HostMovingUntil` / interception).
     5. A `VesselHandover` is pending for either vessel.
     6. Both vessels are tied to the same active dry dock order or the same pier during an operation.
   - **Spatial proximity:**
     - If $u$ and $v$ are **in different bubbles**, they merge at the following distance:
       $$d(u, v) \le R_{\text{merge}} = \operatorname{clamp}\big(900 + v_{\text{closing}} \cdot 4.0,\; 900,\; 1100\big)\text{ m}$$
       where $v_{\text{closing}} \ge 0$ is their current closing speed (m/s). Vessel nodes supply live closing speed; player nodes stay at `RealVel = Vector3.zero` on `develop` (the experimental player-velocity forecast was moved out of `develop` to archive branch `archive/experimental-player-velocity-forecast`, commit `7b98f0ba`, because a sharp U-turn near `920 m` triggered an extra merge/split cycle).
     - If $u$ and $v$ are **in the same bubble**, the edge persists while $d(u, v) \le R_{\text{split}} = 1350\text{ m}$ **or** until they have spent `T_split_hold = 10 s` continuously beyond `1350 m` with no hard dependencies.
3. **Independent visibility rings (separate from union-find):**
   - `2400 m` (exit at `2800 m`) → `BubblePrewarm` (prepare the hull on the prospective leader and align `CrestWaterSync` phases on the prospective follower).
   - `6500 m` (exit at `7500 m`) → `FarBoatState` (`2 Hz`, `FarBoatIntervalSec = 0.5f`, a distant silhouette on the horizon).
4. **Parking empty components (`Parked`):** If a connected component has `0` connected players and no player is in its `Prewarm` ring (`<= 2400 m`), the server saves its last `BubbleCheckpoint` and marks it `Parked` in the database (no CPU or network usage).

## Bubble leader scoring (`Leader Election`)

When a bubble forms, bubbles merge, or a bubble loses its leader, the server selects a single `BubbleLeader` from all ready (`Playing`) players in component $B$. The highest score wins:

$$\text{Score}(p) = -\text{RttP95}_{\text{ms}}(p) - 4.0 \cdot \text{Jitter}_{\text{ms}}(p) - 200.0 \cdot \text{LossRate}(p) + \text{StickyBonus}(p) + \text{VesselAffinity}(p)$$

- $\text{StickyBonus}(p) = +50.0$ if $p$ already leads most of the vessels in this bubble (or was the sole leader before a merge). This prevents unnecessary handovers when ping fluctuates by 5–10 ms. A leader who is present and healthy also keeps the role until another player has scored higher for 45 seconds without a break, so a single ping spike cannot move it. In a merge the better of the two leaders is chosen at once.
- $\text{VesselAffinity}(p) = +25.0 \cdot (\text{number of vessels belonging to the crew of } p \text{ in } B)$. With equal connection quality, a captain whose vessel is already in the bubble takes priority.
- Clients that are loading, teleporting, or flagged `DegradedHost` (low FPS or lost connectivity) receive a temporary `-1000` penalty. The server does not select them if a healthy alternative exists.

## Network traffic and `O(N)` scaling

Estimated inbound and outbound traffic per client and server for 4–10 players worldwide:

| Scenario | What the client receives | Estimated traffic (client ↓ / ↑) | Server scaling as the number of distant crews $K$ grows |
|---|---|---|---|
| **Solo captain in an archipelago (`1` bubble, `1` player)** | Only the captain's WAL receipts and occasional `StormState`/roster updates | `~1–2 KB/s` ↓ (receipts/clock), `~3–5 KB/s` ↑ (`BubbleCheckpoint` every `1.5 s` + `PlayerState` pose for the index) | Linear $O(K)$, no cross-bubble forwarding |
| **Crew of `3` on one vessel (`1` bubble)** | Bubble stream (`BoatState` at 30 Hz, `ControlState`, `PlayerState`, `ItemState`, proximity voice) | `~18–35 KB/s` per member (up to ~65 KB/s while speaking) | `WorldServer` forwards only within the same `BubbleId` (`O(bubble_size)`) |
| **Two boats meet on the horizon (`2.5..6.5 km`)** | Additional `FarBoatState` at 1–2 Hz (~60 bytes), plus a one-time transfer of `WavePhases` (~1.5 KB) and the manifest on approach at `< 2.4 km` | `+0.1 KB/s` in the horizon ring; brief `~15 KB` spike during `Prewarm` | No `ItemState`, `VoiceData`, or `PlayerState` streams between bubbles |
| **Merged bubble with `2` boats and `4` players (`< 900 m`)** | Full bubble updates for 2 vessels and 4 avatars | `~30–55 KB/s` (actively moving bodies, updates for stationary items suppressed) | The other $K-2$ distant crews worldwide **receive 0 bytes** from this encounter |

## Handling 12 critical edge cases

| # | Edge case | Deterministic protocol behavior |
|---|---|---|
| 1 | **Three-way chain merge (`A` ↔ `B` ↔ `C` in a line, 700 m apart)** | Union-find transitively merges `A`, `B`, and `C` into one `BubbleId` under one `BubbleLeader`. The `A–B` and `B–C` pairs are each 700 m apart and share contact physics even though `A–C` spans 1400 m. If `C` moves > `1350 m` away from `B` for `10 s`, only `C` splits off. |
| 2 | **A player falls overboard or is swimming as boats separate (`> 1350 m`)** | A swimmer is a separate node in the server's spatial graph. A boat within `1350 m` stays in the swimmer's bubble. If an uncrewed boat drifts beyond `1350 m` for `10 s`, it becomes `Parked` (or joins the nearest other player). The swimmer's own local bubble runs the simulation until the swimmer returns, teleports, or is rescued. |
| 3 | **A thrown crate is in flight when bubbles split** | A moving item (`HostMovingUntil`) creates a temporary dependency between the thrower and the target deck. This delays `BubbleSplit` until the crate lands and settles (or 5 s elapse), then anchors the crate to its final support. |
| 4 | **A player leaves an encounter, leaving an empty boat at the pier** | The boat remains in the active bubble while within `1350 m`. Once the only player stays beyond `1350 m` for 10 s, the server saves the empty boat's final `BubbleCheckpoint` (including moorings to pier `DockId`) and marks it `Parked`. |
| 5 | **Two players try to buy the same vessel or ordinary shelf item** | A supported server-side vessel checkout serializes the purchase and only one buyer can receive the vessel. Ordinary vanilla shelf purchases are local before the server receives the notice. Peers share one restock deadline, but two players can still buy before either sees the other's purchase. Managed consumable checkout validates stock on the server. |
| 6 | **Two vessels share a bubble in port and one orders a shipyard `Refit`** | Only the customer sees the preview (`GameState.currentShipyard` is not intercepted for others). On confirmation, `WorldServer` commits the new layout with `Generation + 1` and broadcasts `RefitState`. **Only** that `BoatIndex` is rebuilt. Physics continues as usual for the other vessel. |
| 7 | **A new player joins directly on the deck of a vessel at full speed** | While the client spends 5 seconds loading `template.save`, the server buffers deltas and updates the target support. On `ClientBootstrapReady`, `SpawnGrant` supplies the current `BubbleId`, `BubbleEpoch`, `VesselId`, and `deckLocalPose`. `BoatSync.EngageSlave` immediately moves the hull to its actual pose and places the player on deck using `Physics.SyncTransforms()` before removing the kinematic shield and loading screen. |
| 8 | **The `BubbleLeader` suddenly quits (`Alt+F4`) during a storm near another vessel** | When the server detects a peer timeout, a TCP/UDP disconnect, or `1500 ms` without a response, it builds a `VesselHandoverSnapshot` from the last `BubbleCheckpoint` (`<= 1.5 s` old), increments `BubbleEpoch`, and sends `BubbleAssign` to the remaining client (`Leader Failover`). Vessels and crates keep moving without a scene reload. |
| 9 | **Different `FloatingOriginManager.outCurrentOffset` values as vessels approach at sea** | `BubblePrewarm` and `WavePhases` carry `(LeaderOriginStepsX, LeaderOriginStepsZ)`. The server manages prewarming through `PeerPrewarmState`, tracking `WaveHasCycle`/`WavePhaseCount` and isolating parked vessels with `TargetLeaderNetId = 0, CurrentTime = -1f`. On the follower, `CrestPhaseSlewer` recalculates phases using $\varphi_i^{(A)} + \mathbf{k}_i \cdot (\mathbf{o}_A - \mathbf{o}_B)$ and gradually aligns them at `0.35 rad/s`. `CrestWaterSync` keeps the ocean clock moving strictly forward (`keepMonotonicProvider`), preventing wave crests from diverging at `shiftDistance` cell boundaries. |
| 10 | **One crew sleeps in a tavern while another sails through a storm** | By default, sleep affects only the sleeper (`×4` energy recovery without advancing the world clock). Neither wind nor time speeds up for the navigator in another archipelago. |
| 11 | **A player uses F8 to teleport to their `Parked` boat 150 km away** | The client requests a teleport from `WorldServer`. The server moves `PlayerId` to the destination, wakes the `Parked` vessel, creates a new bubble with the player as `BubbleLeader`, and sends a vessel and cargo snapshot. Local `OriginCatchUp` shifts `(0,0,0)` beneath the player without blocking anyone else. |
| 12 | **World migration between `PeerHost` (Steam) and `Dedicated` (VPS)** | `EmbeddedWorldServer` and `SailwindCoop.Server` share the same `world/` directory layout and DTO+WAL format. The owner can copy the `world/` folder (or use the F8 export option) to run a persistent 24/7 server with exactly the same world state, wallets, and vessels, or migrate back. |

## Acceptance matrix for isolation and encounters

| Test | Expected evidence in logs and `NetTrafficStats` |
|---|---|
| **Traffic isolation (2 archipelagos)** | During 60 s of active maneuvering, mooring, and voice chat in bubble A, client B receives exactly `0` `BoatState`, `ControlState`, `PlayerState`, `ItemState`, `PlayerSound`, or `VoiceData` packets from A. |
| **Approach (`6500 -> 2400 -> 900 m`)** | Over `2400..900 m`, the difference between `CrestWaterSync.ProbeHeight` water samples on the prospective leader and follower falls to `< 2 cm` by `900 m`. Switching `isKinematic` causes a hull height jump of `<= 5 cm`. |
| **Contact, crate transfer, and separation (`> 1350 m`)** | Both sides register consistent hull collision impulses. The crate retains its `ItemId` and changes `CanonicalPlacement` exactly once. After `10 s` beyond `1350 m`, both captains return to `SimulatesLocally == true` with vessel speed preserved. |
| **Leader exits during an encounter** | Terminating the `BubbleLeader` process transfers the remaining vessel to the second client's local physics in `<= 1.5 s` (LAN/VPS, no loss of boats or cargo). |
