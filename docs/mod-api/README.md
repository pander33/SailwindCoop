# Third-Party Mod Network API (`SailwindCoop.ModApi`) — Engineering Specification

Branch `main` (`Protocol 137`, `.NET 10` `SailwindCoop.Server`, `net46` BepInEx plugin). This specification defines the **public, versioned networking and persistence SDK** for third-party Sailwind modders and future compatibility adapters.

> **Implementation status:** Stages `M1`–`M5` are implemented and merged on `main`: `SailwindCoop.ModApi` contracts, `MsgType 223..228`, `WalOpKind.ModStateTransaction = 18`, and the `.NET 10` `ISailwindServerPlugin` host/loader are built and covered by automated smoke suites (see [docs/MOD_API_GUIDE.md](../MOD_API_GUIDE.md) and [Tools/ModApiSdk/README-MOD-API.md](../../Tools/ModApiSdk/README-MOD-API.md)).

## Specification Map

| Document | Scope |
|---|---|
| [01. Registration & Wire Protocol](01-REGISTRATION-AND-WIRE-PROTOCOL.md) | `ModRegistrationSpec`, `ClientOptional` / `SessionSymmetric` / `WorldCritical` policies, `HelloExt` (`200`) integration, 6-byte `(uint ModId, ushort MessageId)` addressing, exact binary wire formats for `MsgType 223..228` |
| [02. Authority, Bubbles & State Store](02-AUTHORITY-BUBBLES-AND-STATE-STORE.md) | Authority matrix (`Offline` / `P2P` / `EmbeddedBubble` / `Dedicated`), `Join` / `BubblePrewarm` / `VesselHandover` / `Leader Failover` / `Parked` catch-up transitions, 5 storage scopes, `SMA1` container (`Sidecars["modapi:v1"]`), `WalOpKind.ModStateTransaction = 18`, and 24/7 GC |
| [03. Client SDK, Entities, Coordinates & Zero-DLL Bridge](03-ENTITIES-COORDINATES-AND-CLIENT-SDK.md) | Public `namespace SailwindCoop.ModApi`, `CoordSpace` and `NetTransform` wrappers, dual-transform `ShipItem` safety, custom prefab registration, dynamic `ModBubbleLinkLease`, `CoopBehaviour` tick order, `RunGuarded` fault isolation, and single-file `CoopModBridge.cs` |
| [04. .NET Server Plugins, Quotas, Fault Isolation & Thunderstore](04-SERVER-PLUGINS-SECURITY-AND-THUNDERSTORE.md) | Optional `ISailwindServerPlugin` SDK for the `.NET 10` daemon (`Server/`), session/economy/anti-grief hooks, router token buckets and `ModStateStore` quotas, `ModFaultTracker` circuit breaker, and **Thunderstore** / `Tools/scan-strings.ps1` compliance |
| [05. Modder Cookbook & `Sync/Compat` Evolution](05-MODDER-COOKBOOK-AND-COMPAT-MAPPING.md) | 5 end-to-end C# examples (boat tint, brewing/cooking with `Parked` catch-up & WAL CAS, pet/grappling hook with `NetTransform` & `BubbleLink`, `Channel 3` PNG media streams, `.NET 10` server anti-grief guard) and freezing bespoke `MsgType` growth |
| [06. Implementation Roadmap & Verification Matrix](06-IMPLEMENTATION-ROADMAP.md) | Target file layout, incremental stages `M1`–`M5`, `ProtocolSmoke`, `WorldServerSmoke`, `RuntimeSmoke`, `scan-strings.ps1`, and live Unity multi-client acceptance scenarios |
| [07. Economy Overhaul & Dangerous Waters](07-ECONOMY-OVERHAUL-AND-DANGEROUS-WATERS.md) | Separate compatibility plan, upstream boundaries, rollout gates and Dedicated acceptance |

Related architecture docs: [docs/dedicated/README.md](../dedicated/README.md), [docs/dedicated/05-COMPATIBILITY.md](../dedicated/05-COMPATIBILITY.md), [docs/RUNTIME_REFERENCE.md](../RUNTIME_REFERENCE.md).

---

## Core Principle: Write Once for Solo, P2P, and Dedicated Bubbles

Sailwind has no built-in multiplayer, and SailwindCoop runs across four distinct runtime topologies:
1. **Offline (single-player):** `IsInSession == false`; the local player owns the world, all ships, and all items.
2. **Legacy P2P / Embedded PeerHost:** 1-click co-op over LAN or Steam (classic `CoopNet` P2P or `EmbeddedWorldServer` inside the host game).
3. **Dedicated Server (`.NET 10`) — `BubbleLeader`:** the dedicated server owns world persistence without running Unity/PhysX; boat physics inside a spatial bubble `(BubbleId, BubbleEpoch)` are simulated by the elected bubble leader.
4. **Dedicated Server (`.NET 10`) — `BubbleMember`:** a client sailing near another leader receives kinematic/replicated boat and mod states relayed through `WorldServer`.

```text
+-----------------------------------------------------------------------------+
|   Third-Party BepInEx Mod (C# / Harmony)                                    |
|   Option A: SoftDependency on SailwindCoop.dll (direct SailwindCoop.ModApi) |
|   Option B: Single-file drop-in CoopModBridge.cs (0 external DLL refs)      |
+--------------------------------------+--------------------------------------+
                                       |
                                       v
+-----------------------------------------------------------------------------+
|   SailwindCoop.ModApi (unified client facade)                               |
|   - Authority: IsWorldAuthority / IsBubbleLeader / SimulatesBoat / Item     |
|   - Net: SendToWorldServer / Bubble / SessionPeers / Boat / Proximity       |
|   - State: Global / Vessel / Item / Player / Scene + CAS / WAL Transaction  |
|   - Entities & Coords: CoordSpace, NetTransform, ShipItem proxies, Prefabs  |
|   - Bubbles: ModBubbleLinkLease (hard cluster edges against bubble splits)  |
|   - Streams: Channel 3 non-exec media streams with header inspection        |
+-------------+------------------------+------------------------+-------------+
              | Solo (IsInSession=false)                        | Wire (223..228)
              v                                                 v
  Direct local execution                          +----------------------------+
  (IsBubbleLeader == true,                        |   WorldServer (.NET)       |
   SimulatesBoat == true)                         |   (Embedded or Dedicated)  |
                                                  |  - ModStateStore + WAL(18) |
                                                  |  - ModApiRouter + quotas   |
                                                  |  - Sidecar "modapi:v1"     |
                                                  +-------------+--------------+
                                                                | Dedicated Server Only
                                                                | (.NET 10 CLI, EnableServerPlugins=true)
                                                                v
                                                  +----------------------------+
                                                  | ISailwindServerPlugin[]    |
                                                  | Anti-grief, moderation,    |
                                                  | audit, server endpoints    |
                                                  +----------------------------+
```

---

## Why `ModStateStore` Solves the Headless Dedicated Server Problem

The standalone server `SailwindCoop.Server` targets `.NET 10` with zero references to `UnityEngine.dll`, `Assembly-CSharp.dll`, or `BepInEx` ([Server/SailwindCoop.Server.csproj](../../Server/SailwindCoop.Server.csproj)). Loading client BepInEx mods into the daemon process is neither possible nor necessary.

Instead, roughly 95% of third-party mods require **zero server-side DLL code**, because `WorldServer` provides a typed, replicated key-value state engine (`ModStateStore`):
- Mods attach opaque versioned blobs (up to `8 KB` per key) to canonical world entities (`Global`, `Vessel`, `Item`, `Player`, `Scene`) with explicit write policies and visibility rules.
- `WorldServer` automatically:
  - delivers matching snapshots (`ModStateBaseline`, `227`) on world join (ordered after `BubbleAssign`), at horizon prewarm (`BubblePrewarm` at `2400 m`), and on vessel authority transfers (`VesselHandover` / `Failover`);
  - tracks both in-game hours and wall-clock seconds while unoccupied ships are `Parked`, forwarding `ElapsedGameHours` / `ElapsedRealSeconds` when a bubble wakes so mods catch up brewing, drying, wear, or crew timers deterministically without Unity running on the server;
  - enforces atomic optimistic concurrency (`ExpectedRevision` + `WalJournal` durability via `WalOpKind.ModStateTransaction = 18` + `ReceiptCache` idempotency);
  - prunes orphaned state 24/7 when items become `Tombstone` or vessels are removed.

The remaining ~5% of scenarios (public economy/RP rules, anti-grief enforcement, Discord/web panel integration, custom server business logic) are served by optional pure `.NET 10` `ISailwindServerPlugin` assemblies loaded exclusively by `SailwindCoop.Server`.

---

## Layer & Module Boundaries

| Layer / File | Target & Dependencies | Unity Access | In `Thunderstore` | Responsibility |
|---|---|---|---|---|
| `Net/Messages/ModApiMessages.cs` | `net46` + `net10.0`, `LiteNetLib` only | No | Yes (1:1 with `Full`) | Wire DTOs `MsgType 223..228`, `ModStateKey`, `ModRegistrationRecord`, bounded deserialization |
| `WorldServer/Mods/ModApiStore.cs`, `ModApiRouter.cs`, `ServerPluginContracts.cs` | `net46` + `net10.0`, pure `.NET` | No (`UnityMathShim`) | Yes | `ModStateStore`, `SMA1` container, `ModApiRouter` quotas/leases, server plugin contracts (no loader) |
| `Server/Plugins/ServerPluginLoader.cs` (invoked by `Server/Program.cs`) | `.NET 10` only (`SailwindCoop.Server`) | No | No (excluded in `SailwindCoop.csproj`) | Collectible `AssemblyLoadContext` plugin loader from `server_plugins/` (`EnableServerPlugins = true`) |
| `ModApi/` (in `SailwindCoop.csproj`) | `net46` (Unity Mono) | Yes (`CoordSpace`, `NetTransform`, `ItemSync`, `BoatSync`) | Yes (1:1 with `Full`) | Public `CoopModApi`, `ModApiRuntime`, `ModFaultTracker`, `CoopBehaviour` wiring |
| `Tools/ModApiSdk/CoopModBridge.cs` | Single `.cs` file copied into mod project | `UnityEngine` + BCL only | N/A (for mod authors) | Zero-dependency reflection delegate bridge with no-op solo fallback |

---

## Cross-Cutting Invariants

1. **Preserve `F1` & Protocol Reserves:** `MsgType` slots `173..199` remain reserved for upstream gameplay messages and slot `250` remains unassigned (enforced by `ProtocolSmoke`). All modder networking multiplexes over just **6 `MsgType` values (`223..228`)**.
2. **Preserve `ModFeatures` Bits:** The 64-bit `ModFeatures` bitmask remains strictly for built-in `Sync/Compat/` adapters. Third-party mods are identified by 32-bit CRC hashes of normalized `ModGuid` strings and never require edits to `SailwindCoop` core.
3. **BubbleAuthority & Anti-Spoof:** Client-to-peer traffic flows through `WorldServer` (or `EmbeddedHost` / P2P host relay), which stamps the true sender `NetId` from the authenticated session and validates `BubbleEpoch`, eliminating spoofing and split-brain races during `VesselHandover`.
