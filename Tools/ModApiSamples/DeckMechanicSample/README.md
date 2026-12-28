# DeckMechanicSample (Tier 1 Zero-Dependency Client Sample)

Demonstrates a Dedicated-ready deck mechanic mod using only the single-file C# 5.0
`CoopModBridge.cs` (API 1, ABI 1, zero compile-time reference to `SailwindCoop.dll`):

- `CoopModBridge.ComputeConfigFingerprint(...)` for deterministic config matching;
- `BubbleAuthorityChanged`, `VesselSimulationAcquired` (`elapsedGameHours`), and `SimulatesBoat(boatIndex)`;
- Persistent `ScopeVessel` replicated state (`SetState` / `TryGetState` / `StateChanged`);
- Correlated client-to-bubble-leader RPC (`SendRpcToBubbleLeader` / `RegisterRpcHandler`);
- Boat-local interpolation (`CreateInterpolator`, `BindInterpolatorBoat`, `PushInterpolatorSnapshot`, `SampleInterpolator`, `TryGetNetworkTimeMs`).

## Vessel identity and sample schema 2

Install the same sample version on each peer. The bridge and Mod API stay at version 1.
The sample uses RPC 101 with an 18-byte request (little-endian UInt16 slot followed by
16 bytes from Guid.ToByteArray). Success returns a little-endian Int32 counter.
A one-byte zero means rejection. The leader checks the current UUID and SimulatesBoat
before writing. A late reply for a replaced vessel is ignored.

ScopeVessel addresses the current slot. The 20-byte value contains the vessel UUID
followed by the Int32 counter. Purchased copies of one hull have separate UUIDs.
The session cache follows the UUID across slots. Legacy four-byte values and mismatched
records are ignored. Anonymous deletions cannot safely clear a network vessel.
Each slot has its own boat-local interpolator. On clients with `WatchVesselBodies` the
sample also drops the interpolator when the body unloads or changes under the same UUID.
It recreates the buffer on the next pose for the active body. A visual unload leaves
the vessel counter intact. Earlier clients use the UUID check alone.

Network operations use `TryGetVesselInfo` when available and otherwise wait for
`TryGetVesselId` to resolve a nonempty UUID. When simulation returns to this client,
the next increment reads the baseline again. Solo can run
without Co-op and uses local slot state when there is no UUID. In that fallback,
the sample cannot distinguish successive occupants of a reused slot.

## Build

```powershell
dotnet build DeckMechanicSample.csproj -c Release -p:GameDir="PATH_TO_SAILWIND"
```
