# 06. Implementation Roadmap & Verification Matrix

[Architecture Overview](README.md) · [Protocol `223..228`](01-REGISTRATION-AND-WIRE-PROTOCOL.md) · [Server Plugins & Thunderstore](04-SERVER-PLUGINS-SECURITY-AND-THUNDERSTORE.md)

This document summarizes the repository file layout, the five incremental stages (`M1`–`M5`), and the verification matrix covering headless smoke suites and live Unity Mono acceptance.

---

## 1. Module & File Layout

```text
SailwindCoop/
  Net/
    Messages/
      Messages.cs                      # MsgType 223..228 (slot 250 remains unassigned; 173..199 reserved)
      ModApiMessages.cs                # ModRegistrationRecord + DTOs 223..228 + ModStreamInspector
      BubbleMessages.cs                # HelloExtMsg.ClientModApis / HelloExtAckMsg.EffectiveModApis
    MessageDirection.cs                # Direction + AcceptOnWorldServer for 223..228
    Protocol.cs                        # Version 137, ReadBody / WriteShared / ChannelForSend (no reliable upgrade for 224)

  WorldServer/                         # Shared pure .NET (net46 + net10.0)
    Storage/
      WorldModels.cs                   # WalOpKind.ModStateTransaction = 18
      WalJournal.cs                    # Replay / receipt restore for OpKind = 18
    Mods/
      ModApiStore.cs                   # 5 scopes, Sidecars["modapi:v1"] ("SMA1"), Parked hours, 24/7 GC
      ModApiRouter.cs                  # SenderNetId stamping, BubbleEpoch, proximity filter, token buckets, leases
      ServerPluginContracts.cs         # ISailwindServerPlugin, ISailwindServerContext, ModHookVerdict (no loader)
      ServerModCompatCoordinator.cs    # SMC3 pinning (with SMC2 migration), WorldCritical / SessionSymmetric enforcement
    Core/
      ServerConfig.cs                  # EnableServerPlugins, ServerPluginsDirectory, ModApiMaxBytesPerMod/TotalBytes
      WorldServerHost.cs               # Dispatch 223..228, BubbleAssign -> Baseline, Prune, Parked hours, modapi/plugins commands

  Server/                              # .NET 10 daemon only (excluded from SailwindCoop.csproj)
    Program.cs                         # CLI loop, host.PollNetwork(), delegates plugin loading
    Plugins/ServerPluginLoader.cs      # Collectible AssemblyLoadContext, path-traversal/symlink guards, unload

  ModApi/                              # Public client SDK (net46, Full == Thunderstore)
    ModApiContracts.cs                 # CoopModApi, ICoopModHandle, ModRegistrationSpec, service interfaces
    ModApiRuntime.cs                   # Registry, tick drain, StateCache, P2P/Dedicated/Embedded routing, Channel 3 streams
    ModApiEntityAdapter.cs             # CoordSpace, NetTransform, ShipItem proxy moves, custom prefabs
    ModApiBubbleAdapter.cs             # Auto-renewed ModBubbleLinkLease handles
    ModApiBridgeEntry.cs               # Reflection entry point for CoopModBridge (BridgeApiVersion = 1)
    ModFaultTracker.cs                 # Exception isolation + circuit breaker (> 50 faults / 5 s)

  Runtime/
    CoopBehaviour.cs                   # SyncStep("ModApi.Tick") at [active *Compat] + LateTick + session hooks

  Tools/
    ModApiSdk/
      CoopModBridge.cs                 # Single-file drop-in bridge (C# 5.0+, zero SailwindCoop dependency)
      README-MOD-API.md                # Quick-start guide for third-party modders
    ProtocolSmoke/                     # Round-trip, bounds, truncation, MsgType 250 unknown check
    WorldServerSmoke/                  # ModStateStore, SMA1, WAL OpKind 18, router quotas/leases, .NET 10 plugin loader
    RuntimeSmoke/                      # Mono.Cecil (Full == Thunderstore), scan-strings, ModFaultTracker, CSharpCodeProvider bridge
```

---

## 2. Incremental Implementation Stages (`M1`–`M5`) — Implemented on `main` (`Protocol 137`)

All stages `M1`–`M5` are implemented and merged on `main` (`Protocol.Version = 137`); automated headless smoke suites pass (`ProtocolSmoke`, `WorldServerSmoke`, `RuntimeSmoke`, `CompatSmoke.ps1`), while live multi-instance Unity verification (Section 3.2 below) remains open.

| Stage | Scope & Status | Exit Criteria |
|---|---|---|
| **M1. Protocol `223..228` & Handshake Pinning *(implemented on `main`)*** | Add `ModApiMessages.cs`, `MsgType 223..228`, `MessageDirection` rules, `Protocol.Version = 134..137`, `HelloExt`/`HelloExtAck` extensions, `SMC3` pinning (`SMC2` migration), and `ModId` collision detection. | `ProtocolSmoke` passes all round-trips (`176` types, `283` populated), truncation bounds (`46 392`), non-upgraded `224`, and `250` unknown; `scan-strings.ps1` reports `0` on `Thunderstore`. |
| **M2. Server `ModApiStore`, WAL `18` & `ModApiRouter` *(implemented on `main`)*** | Implement 5 `ModStateScope` buckets, `SMA1` sidecar serialization, `WalOpKind = 18` idempotent CAS transactions, `Parked` `ElapsedGameHours`, `BubbleAssign -> ModStateBaseline` ordering, token-bucket throttling, binary/UTF-8 stream inspection, and `PruneOrphanedState`. | `WorldServerSmoke` (`54/54`) passes crash WAL replay on `OpKind 18`, CAS `Conflict`/`Applied`, `SMA1` reload, `ToNearbyPeers`, rate-limit bursts, and `MZ`/`TAR` rejection. |
| **M3. Client `SailwindCoop.ModApi` & `CoopModBridge.cs` *(implemented on `main`)*** | Implement `CoopModApi`, `ModApiRuntime`, `ModApiEntityAdapter`, `ModApiBubbleAdapter`, `ModFaultTracker`, `CoopBehaviour` wiring, and C# 5.0 `CoopModBridge.cs`. | `RuntimeSmoke` (`302/302`, verified on `Debug`, `Full`, `Thunderstore`) confirms `Full == Thunderstore` parity, `ModFaultTracker`, `CSharpCodeProvider` solo/bound `CoopModBridge`, and zero `scan-strings.ps1` hits. |
| **M4. `.NET 10` Server Plugin Loader *(implemented on `main`)*** | Isolate `ServerPluginLoader` in `Server/Plugins/`, enforce path-traversal/symlink guards, expose `OnBeforeEconomyOp`/`OnBeforeItemOp`/`OnBeforeModStateWrite`/`OnBeforeModPacketRelay`, admin commands (`modapi [status\|prune <modGuid\|0xModId>]`, `plugins`), and fault suspension. | `RuntimeSmoke` confirms zero `ServerPluginLoader`/`AssemblyLoadContext` in client `SailwindCoop.dll`; `WorldServerSmoke` exercises plugin ALC loading, veto hooks, endpoints, and circuit breaker. |
| **M5. Documentation, Regression Suites & Unity Acceptance *(code & docs on `main`; live Unity acceptance open)*** | English modder guides ([docs/MOD_API_GUIDE.md](../MOD_API_GUIDE.md), [README-MOD-API.md](../../Tools/ModApiSdk/README-MOD-API.md), `docs/mod-api/*`), full headless smoke suites, and live Unity multi-client acceptance checklist. | All edition builds, `scan-strings.ps1`, `ProtocolSmoke`, `WorldServerSmoke`, `RuntimeSmoke`, `CompatSmoke.ps1`, and `DevConsole` checks pass; live Unity scenarios below await manual multi-instance verification. |

---

## 3. Verification Matrix

### 3.1. Headless & Build Checks
1. **All configurations build cleanly:**
   - `SailwindCoop.csproj` in `Debug`, `Release` (`Full`), and `Thunderstore`;
   - `Tools/DevConsole/DevConsole.csproj`;
   - `Server/SailwindCoop.Server.csproj` (`.NET 10`).
2. **Thunderstore compliance:**
   - `pwsh Tools/scan-strings.ps1 bin\Thunderstore\SailwindCoop.dll` -> `0 matching string(s)`;
   - Mono.Cecil check in `RuntimeSmoke` confirms identical `SailwindCoop.ModApi` public surface across `Full` and `Thunderstore` and zero server loader references.
3. **`ProtocolSmoke`:**
   - All `MsgType 223..228` populated round-trips pass, truncated payloads fail cleanly, `ModPacketUnreliable (224)` never upgrades to `ReliableOrdered`, and `MsgType 250` stays unknown.
4. **`WorldServerSmoke`:**
   - `SMC2 -> SMC3` migration and `WorldCritical`/`SessionSymmetric`/`ClientOptional` matrix;
   - `SMA1` CRC save/reload, WAL `OpKind = 18` crash replay, `Conflict`/`Applied`/`DuplicateCached`, quotas (`64` keys, `2 MB`), and 24/7 GC;
   - All `ModRoutingTarget` paths, rate limits, `1 MiB` synchronous PNG burst, `512 B` multi-byte UTF-8 boundary, and `VesselHandoverFreeze -> VesselHandoverSnapshot -> ModStateBaseline` gating;
   - Dynamic `.NET 10` server plugin ALC isolation, path traversal guards, `OnBeforeEconomyOp` veto, and fault suspension.
5. **`RuntimeSmoke`, `CompatSmoke.ps1`, & `DevConsole`:**
   - Verified across `Full`, `Debug`, and `Thunderstore` assemblies.

### 3.2. Live Unity / Mono Multi-Client Acceptance
Using `Tools/start-copies.ps1 -Copies 3` + `SailwindCoop.Server` + `Tools/DevConsole/devrun.ps1`:
1. **Handshake rejections:** Joining without a required `SessionSymmetric` or `WorldCritical` mod displays the exact mod name/version; `ClientOptional` interoperates safely when absent on some peers.
2. **Bubble horizon (`2400 m` -> `900 m` -> `1350 m`):** Custom `Vessel` state renders at `2400 m` via `ModStateBaseline(BubblePrewarm)`; active `ModBubbleLinkLease` prevents splitting past `1350 m` until `Dispose()`.
3. **Handover & `Leader Failover`:** Ownership transfer and abrupt leader termination deliver synchronized `ModStateStore` state and smooth `NetTransform` interpolation to the new leader.
4. **`Parked` catch-up:** Returning to an abandoned vessel hours later delivers exact `ElapsedGameHours` to `VesselSimulationAcquired`.
5. **Fault containment:** A test mod throwing every tick is tripped by `ModFaultTracker` cleanly without crashing Sailwind or sibling mods.
