# SailwindCoop Server Plugin API v4 — Starter Template

This folder contains a minimal, standalone `.NET 10` server plugin referencing **only** `SailwindCoop.Server.Contracts` (no dependency on `SailwindCoop.Server.dll`, `LiteNetLib.dll`, or Unity).

## Build

```powershell
dotnet build Tools\ServerPluginTemplate\MySailwindPlugin.csproj -c Release
```

## Deploy

1. Copy `bin\Release\MySailwindPlugin.dll` and `bin\Release\MySailwindPlugin.plugin.json` into your dedicated server's `server_plugins/` directory.
2. Enable plugins in `server.config.json`:
   ```json
   {
     "EnableServerPlugins": true,
     "ServerPluginsDirectory": "server_plugins"
   }
   ```
3. (Optional) Restrict permissions per plugin in `server.config.json`:
   ```json
   {
     "ServerPluginPermissions": {
       "com.example.mysailwindplugin": ["WorldRead", "CustomCommands", "PanelRpc"]
     }
   }
   ```

See [`docs/mod-api/04-SERVER-PLUGINS-SECURITY-AND-THUNDERSTORE.md`](../../docs/mod-api/04-SERVER-PLUGINS-SECURITY-AND-THUNDERSTORE.md) for the complete API v4 reference.
