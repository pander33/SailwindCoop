# Third-Party Mod Network API (`SailwindCoop.ModApi`) — Engineering Specification

For a step-by-step integration, see the [mod author guide](AUTHOR-GUIDE.md). It covers new hulls, custom controls, content, older clients and the acceptance scenarios for each integration.

The current main-branch protocol is **163** (unreleased; published 0.21.0 uses 158) for standalone Dedicated (`.NET 10` `SailwindCoop.Server`, `net46` BepInEx plugin). This specification defines the **public, versioned networking and persistence SDK** for third-party Sailwind modders and future compatibility adapters.

> **Implementation status:** The current main-branch Dedicated target is Sailwind 1.0.7 (protocol 163; unreleased). The typed client API, source bridge ABI and recommended .NET 10 Server Contracts are separately versioned at 1; see [SDK versions](VERSIONS.md). Automated smoke suites cover the client contracts, message IDs 223..228, ModStateTransaction (18) and the server plugin loader. This is not live game acceptance. See the [Mod API Guide](../MOD_API_GUIDE.md) and [SDK overview](../../Tools/ModApiSdk/README-MOD-API.md).

## Specification Map

Start here when porting an existing mod: the [author SDK README](../../Tools/ModApiSdk/README-SDK-PACKAGE.md) and the [open-world sample](../../Tools/ModApiSamples/OpenWorldSample/README.md).

| Document | Scope |
|---|---|
| [01. Registration & Wire Protocol](01-REGISTRATION-AND-WIRE-PROTOCOL.md) | `ModRegistrationSpec`, `ClientOptional` / `SessionSymmetric` / `WorldCritical` policies, `HelloExt` (`200`) integration, 6-byte `(uint ModId, ushort MessageId)` addressing, exact binary wire formats for `MsgType 223..228` |
| [02. Authority, Bubbles & State Store](02-AUTHORITY-BUBBLES-AND-STATE-STORE.md) | Authority matrix (true Solo / `Dedicated` / `EmbeddedBubble`), `Join` / `BubblePrewarm` / `VesselHandover` / `Leader Failover` / `Parked` catch-up transitions, 5 storage scopes, `SMA1` container (`Sidecars["modapi:v1"]`), `WalOpKind.ModStateTransaction = 18`, and 24/7 GC |
| [03. Client SDK, Entities, Coordinates & Zero-DLL Bridge](03-ENTITIES-COORDINATES-AND-CLIENT-SDK.md) | Public `namespace SailwindCoop.ModApi`, `CoordSpace` and `NetTransform` wrappers, dual-transform `ShipItem` safety, custom prefab registration, dynamic `ModBubbleLinkLease`, `CoopBehaviour` tick order, `RunGuarded` fault isolation, and single-file `CoopModBridge.cs` |
| [04. .NET Server Plugins, Quotas, Fault Isolation & Thunderstore](04-SERVER-PLUGINS-SECURITY-AND-THUNDERSTORE.md) | Optional `ISailwindServerPlugin` SDK for the `.NET 10` daemon (`Server/`), session/economy/anti-grief hooks, router token buckets and `ModStateStore` quotas, `ModFaultTracker` circuit breaker, and **Thunderstore** / `Tools/scan-strings.ps1` compliance |
| [05. Modder Cookbook & `Sync/Compat` Evolution](05-MODDER-COOKBOOK-AND-COMPAT-MAPPING.md) | 5 end-to-end C# examples (boat tint, brewing/cooking with `Parked` catch-up & WAL CAS, pet/grappling hook with `NetTransform` & `BubbleLink`, `Channel 3` PNG media streams, `.NET 10` server anti-grief guard) and freezing bespoke `MsgType` growth |

Related architecture docs: [docs/dedicated/README.md](../dedicated/README.md), [docs/dedicated/05-COMPATIBILITY.md](../dedicated/05-COMPATIBILITY.md).

---

## Core Principle: Write Once for Solo and WorldServer Bubbles

Sailwind has no built-in multiplayer, and SailwindCoop supports Solo, standalone Dedicated and Embedded multiplayer:
1. **Solo (single-player):** `GetSessionCapabilities().CanRunSolo` confirms local execution. `IsInSession == false` and `Topology == Offline` alone do not: the network world may be joining, replaying or reconnecting.
2. **WorldServer — `BubbleLeader`:** the server (standalone or embedded in the host game) owns world persistence without running Unity/PhysX; boat physics inside a spatial bubble `(BubbleId, BubbleEpoch)` are simulated by the elected bubble leader.
3. **WorldServer — `BubbleMember`:** a client sailing near another leader receives kinematic/replicated boat and mod states relayed through `WorldServer`.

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
              | Solo (CanRunSolo)                        | Wire (223..228)
              v                                                 v
  Direct local execution                          +----------------------------+
  (IsBubbleLeader == true,                        |   WorldServer (.NET)       |
   SimulatesBoat == true)                         |   (standalone Dedicated)   |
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

The old Classic P2P enum value 1 is reserved. The public topology is `EmbeddedBubble` for the Embedded host and `Dedicated` for clients joining a WorldServer. Both use the same authority model; a host may be a follower. Gate gameplay by capability and per-key authority, not by topology or host identity.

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
3. **BubbleAuthority & Anti-Spoof:** Client-to-peer traffic flows through `WorldServer`, which stamps the true sender `NetId` from the authenticated session and validates `BubbleEpoch`, eliminating spoofing and split-brain races during `VesselHandover`.
