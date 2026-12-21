# DeckMechanicSample (Tier 1 Zero-Dependency Client Sample)

Demonstrates a Dedicated-ready deck mechanic mod using only the single-file C# 5.0
`CoopModBridge.cs` (ABI v4, zero compile-time reference to `SailwindCoop.dll`):

- `CoopModBridge.ComputeConfigFingerprint(...)` for deterministic config matching;
- `BubbleAuthorityChanged`, `VesselSimulationAcquired` (`elapsedGameHours`), and `SimulatesBoat(boatIndex)`;
- Persistent `ScopeVessel` replicated state (`SetState` / `TryGetState` / `StateChanged`);
- Correlated client-to-bubble-leader RPC (`SendRpcToBubbleLeader` / `RegisterRpcHandler`);
- Boat-local interpolation (`CreateInterpolator`, `BindInterpolatorBoat`, `PushInterpolatorSnapshot`, `SampleInterpolator`, `TryGetNetworkTimeMs`).

## Build

```powershell
dotnet build DeckMechanicSample.csproj -c Release -p:GameDir="PATH_TO_SAILWIND"
```
