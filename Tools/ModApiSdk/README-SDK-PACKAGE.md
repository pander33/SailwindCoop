# SailwindCoop author SDK

This is a developer bundle, not a game mod or a server distribution. It contains the
C# 5 source bridge, a client starter, and the .NET 10 server starter and its compile-only
Contracts reference, plus the LanternCrate world-content sample. See [SDK versions](VERSIONS.md) and [the manifest](sdk-manifest.json)
for the exact source contract included.

## Client: no SailwindCoop DLL needed to build

Requirements: a .NET SDK, a local copy of Sailwind, and BepInEx 5. On first build the
.NET Framework 4.6 reference package may need to be restored from NuGet.

1. Run powershell: `pwsh -File ./Test-Sdk.ps1 -GameDir "PATH_TO_SAILWIND"`.
2. Build: `dotnet build ClientStarter/SailwindModStarter.csproj -c Release -p:GameDir="PATH_TO_SAILWIND"`.
3. Give the plugin its own BepInEx GUID and version. Keep the fragment `CoopModBridge.cs` next
   to the project as in the bundle, or update the linked compile path.
4. Into a test copy of the game, copy only the output mod DLL (from
   `ClientStarter/bin/Release/net46/`), not this SDK, BepInEx, Unity or SailwindCoop.
   This sample registers an optional API feature and only logs session startup. Build never installs anything.
   Dedicated operators can still pin the ordinary BepInEx inventory: use matching mod sets
   when inventory pinning applies. ClientOptional does not bypass this server policy.
   The starter shows how to report structured status using TryCreate and GetSessionCapabilities.
   SessionStarted is a lifecycle notification, not permission to change world state.

## Dedicated server: no repo clone or server runtime needed to build

1. Build with .NET 10: `dotnet build ServerPluginTemplate/MySailwindPlugin.csproj -c Release`.
2. Give the plugin a unique GUID in both source and `MySailwindPlugin.plugin.json`.
3. Copy only the plugin DLL and its manifest from `ServerPluginTemplate/bin/Release/`
   to the server's configured `server_plugins` directory. The running server already provides
   Contracts. Never install the SDK reference assembly on a server.
4. On a test server enable plugins with `"EnableServerPlugins": true`. The starter explicitly
   declares its permissions and logs the current online-peer count through a console command.

`Test-Sdk.ps1 -Json` verifies the archive without launching or loading mods. Passing
`-GameDir` additionally checks your local compile references. The checker does **not** make
any claim about an installed server's supported capabilities or live world state.

## Publish your own mod

- Match requirement policy to behavior: client-optional display, session-symmetric shared
  behavior or world-critical persisted entities/state. Do not copy the starter's optional
  policy for an economy or item system.
- Keep a stable GUID. Treat release version, message schema, saved-state schema and relevant
  config/prefab fingerprints separately. Do not derive identity from translated labels.
- Wait for authority, baseline and the specific capability before writes. Do not fall back
  to local gameplay changes inside a multiplayer world when capability checks fail.
- Build against the oldest SDK you support and against the current SDK. Verify solo without
  co-op, supported co-op topologies, missing/older mods, a late join, leader handover, and
  restart on copies of saves. Report only combinations you verified.
- Find the maintained API reference and cookbook at
  [SailwindCoop](https://github.com/pander33/SailwindCoop/blob/develop/docs/MOD_API_GUIDE.md).
  The [LanternCrate example](Samples/LanternCrate/README.md)
  shows the separate Dedicated-only, world-critical content flow.

## Packaging (maintainers)

From a SailwindCoop checkout, run `pwsh -File Tools/ModApiSdk/Pack-Sdk.ps1 -GameDir "PATH_TO_SAILWIND"`.
The archive defaults to `dist/sdk`; pass `-OutputDirectory` for another destination. The
packager allowlists inputs, builds both unpacked starters and LanternCrate, and prints the archive SHA-256.
`-SkipClientBuild` produces an archive without verifying the client starter; the manifest
records the distinction. No game, BepInEx or Coop runtime files are included.
