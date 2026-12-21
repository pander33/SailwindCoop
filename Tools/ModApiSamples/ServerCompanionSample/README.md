# ServerCompanionSample (.NET 10 Dedicated Server Plugin Sample)

Demonstrates a Dedicated `.NET 10` server plugin targeting `SailwindCoop.Server.Contracts`
(API v4.1) with zero coupling to `SailwindCoop.Server.dll`:

- Fail-closed `ServerCompanionSample.plugin.json` manifest with minimal explicit permissions;
- Correlated client-to-server RPC (`ModNet.RegisterRpcHandler` + `ModNet.HasCompatibleClient`);
- Atomic multi-key CAS + WAL state transaction (`State.SubmitTransaction`) and key discovery (`State.EnumerateKeys`);
- Post-commit `ItemSpawnedEvent` and `SleepWarpCompletedEvent` event bus subscriptions;
- Declarative `AtomicCatalog.Submit(...)` gated by `PluginPermission.CatalogAuthoring`.

## Build

```powershell
dotnet build ServerCompanionSample.csproj -c Release
```

Deploy `bin/Release/ServerCompanionSample.dll` and `bin/Release/ServerCompanionSample.plugin.json`
into your Dedicated server's `server_plugins/` directory (`"EnableServerPlugins": true`).
