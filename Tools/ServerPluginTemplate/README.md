# SailwindCoop dedicated server plugin starter

This .NET 10 starter references only `SailwindCoop.Server.Contracts` (not the server
runtime, Unity or LiteNetLib). Try `myplugin` in the server console to show sample
statistics. The sample does not mutate world state or write files.

## Build

In the unpacked SDK:

```powershell
dotnet build ServerPluginTemplate/MySailwindPlugin.csproj -c Release
```

In a SailwindCoop checkout, use path `Tools/ServerPluginTemplate/MySailwindPlugin.csproj`
instead. If neither source project nor SDK layout is available, pass
`-p:ContractsPath=PATH_TO_CONTRACTS_DLL`. Use the version matching your target server.

## Deploy to a test server

1. Set a unique plugin GUID and match its version/permissions in source and its manifest.
2. Copy only `MySailwindPlugin.dll` and `MySailwindPlugin.plugin.json` from
   `bin/Release/` to the server's configured `server_plugins` directory. Do not copy
   `SailwindCoop.Server.Contracts.dll`; the server provides the runtime Contracts.
3. Enable loading in `server.config.json` with `"EnableServerPlugins": true`. If
   restricting permissions with `ServerPluginPermissions`, this starter needs only
   `WorldRead` and `CustomCommands`.

Typed service exchange works only with identical CLR type identity. Co-package entry points using a custom interface in one plugin DLL; private interface assemblies loaded by separate plugin DLLs are not shared. For separate plugins use shared host contract interfaces or the supported network/state interfaces.

For additional privileges, typed RPC and lifecycle guidance, open
`docs/mod-api/04-SERVER-PLUGINS-SECURITY-AND-THUNDERSTORE.md` in your matching checkout of the
[SailwindCoop repository](https://github.com/pander33/SailwindCoop). If you are using the standalone
SDK, its root `sdk-manifest.json` identifies the exact revision in `sourceBaseCommit`.
