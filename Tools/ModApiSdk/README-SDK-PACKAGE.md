# SailwindCoop author SDK

This is a developer bundle, not a game mod or a server distribution. It contains the
C# 5 source bridge (ABI 1), a client starter, the `OpenWorldSample`, `DeckMechanicSample`,
and `LanternCrate` client samples, and the .NET 10 server starter and its compile-only
Contracts reference. See [SDK versions](../../docs/mod-api/VERSIONS.md) and the bundled
`sdk-manifest.json` for the source revision, checksums and builds.

**Start with the [mod author guide](../../docs/mod-api/AUTHOR-GUIDE.md)** to decide which changes your
mod needs for ships, equipment, items, buildings or player progression. The published 0.20.1
client predates the discovery and ship body callbacks. Check the installed capabilities. If a standalone SDK asset is not provided on a release (for example v0.20.2), obtain the repository sources at the matching tag and build the bundle in a clean Git checkout. CI verification is not release publication.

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

For scoped gameplay, start with the [open-world sample](../ModApiSamples/OpenWorldSample/README.md). The sample includes an item timer, UUID-scoped vessel visits, a calendar counter written by the world's executor, a place purchase and a one-to-two item exchange. Counter reads use the optional confirmed binding view; they never claim that a queued write has reached the server. The optional scope capability is independent of support for operations that also change money or items.

### Finding players and items already present at join

The starter counts compatible players in the local simulation bubble at `SessionStarted`.
Check `CoopModBridge.HasEntityDiscovery` first. With an earlier ABI 1 runtime the new
bridge returns empty lists and `false` for these optional calls.

- `bridge.GetBubblePeerNetIds()` returns the other players in your bubble. Use
  `GetSessionPeerNetIds()` for the whole session and `IsPeerCompatible(netId)` before sending.
- `bridge.TryGetPlayerId(netId, out playerId)` reads the character GUID even without an avatar.
  If the directory has not arrived, wait for `PeerJoinedSession`. Never persist a NetId.
- `bridge.GetTrackedItemIds(prefabIndex)` returns locally tracked items of one type.
  Omit the argument for all types. Resolve each ID again with `TryGetItem` before use.

Subscribe before joining. Seed your cache from these snapshots on the main thread, then
handle `PeerJoinedBubble`, `PeerLeftBubble`, `ItemRegistered` and `ItemDespawned` by ID.
Updates can overlap the initial snapshot. Clear the cache on `SessionEnded`.
A distant item can unload locally while the server still owns it. Never delete saved
state because an item is absent from a snapshot. Avoid scanning every frame.

### Supporting multiple copies of a custom ship

A purchased copy has its own slot and vessel GUID. If your mod needs a local object,
subscribe once after registering your bridge. No per-frame search or mod version list is needed.

```csharp
private System.IDisposable _watch;
private readonly System.Collections.Generic.Dictionary<System.Guid, UnityEngine.Transform> _bodies =
    new System.Collections.Generic.Dictionary<System.Guid, UnityEngine.Transform>();

private void ObserveShips(CoopModBridge bridge)
{
    _watch = bridge.WatchVesselBodies(
        (slot, vessel, template, clone, body) => _bodies[vessel] = body,
        (slot, vessel) => _bodies.Remove(vessel));
}

private void OnDestroy()
{
    if (_watch != null) _watch.Dispose();
}
```

The default matches every hull. Pass your ship's root template index as the optional third
argument to watch just that design. The first update includes existing active bodies.
The watch releases old bindings before attaching their replacements and survives reconnects.
Register and dispose on the Unity thread. On earlier runtimes `HasVesselBodyEvents` is false
and registration returns null. A detach can mean a distant ship was hidden. Keep its saved state.

For a one-time list, check `CoopModBridge.HasVesselDiscovery`, then use
`bridge.GetVesselBoatIndices()` and `TryGetVesselInfo(slot, out vessel, out template, out clone)`.
That directory also covers distant ships without a local body.
Use `TryGetVesselBoatIndex(vessel, out slot)` before acting on a saved GUID.
For an incoming command, verify that the slot still belongs to that GUID and call
`SimulatesBoat(slot)` before applying physics. Keep each copy's interpolation separate.
The [deck mechanic sample](../ModApiSamples/DeckMechanicSample/README.md) shows those checks.

### Reading the in-game Mod API panel

Open **F8 → Settings → Mods → Show Mod API** on the client you are testing. A registered
binding is not a grant. Under **Owned scopes**, **own player** means only this player;
world, vessel and place grants are shown separately. **Tracked items owned** is the
number owned out of those this mod actually watched at its last scope tick, not an
inventory of the whole world. Opening the panel does not request or renew an item.

The panel keeps the last five binding/operation issues for this join, newest first.
**Recorded** means the server has a durable result. **No durable receipt** or a timeout
does not tell you whether the original write took effect: query its status with the
original request ID. Rejoining clears this display, not the outstanding operation.
Unresolved counts refer only to this world, epoch, player and local profile. The panel
does not print IDs, positions, custom server text or item payloads.

### Migrating an existing mod to Dedicated

Keep the integration in your own mod. Start with the [optional client starter](ClientStarter/SailwindModStarter.cs):
include `CoopModBridge.cs` as source, keep the BepInEx soft dependency and load order,
and register a stable GUID with `CoopModBridge.TryCreate`. Check `GetSessionCapabilities(modGuid)`
for readiness and a reason you can show players. Do not read private Co-op fields,
probe a raw network object, or infer permission from a role or a session-start callback.

| If your mod does this | Use this path |
| --- | --- |
| Local HUD, menus or cosmetic effects | Use `PolicyClientOptional` for optional display integrations. Keep display safely local if a peer lacks the mod; on an unsupported runtime hide only the integration. A mod marked optional can still be subject to the server's ordinary inventory policy. |
| Replicates mod data or adds shared prefabs | Use `PolicySessionSymmetric` for paired behavior and `PolicyWorldCritical` when persisted content needs matching support. Keep the GUID, schema, stable content IDs and relevant fingerprints aligned; register the prefab catalog before joining and wait for the applicable capability and baseline before reading or writing shared state. The [LanternCrate example](../ModApiSamples/LanternCrate/README.md) shows the existing World Content v1 path in compatible Dedicated builds, including a pinned catalog and `WorldContentReady`. A server may require matching content to enter the world. |
| Changes gameplay, native physics or the economy | Use `CoopModBridge.WorldOperation` (`SubmitWorldOperation` / `QueryWorldOperation`) to atomically combine item consume/update/create, a wallet charge, and CAS mod-state writes (`PutState`/`PutBoundState`, `CreatedItemState`/`CreatedItemBoundState`) under WorldServer custody, wallet, CAS and WAL checks. When a server enables `"RequireModWorldRecipes": true` or installs a pinned recipe (such as LanternCrate's catalog handler), the server additionally enforces that exact server-side recipe; see the [server starter](../ServerPluginTemplate/README.md) for Dedicated server plugins. Plain mod-state CAS alone cannot debit, transfer or mint native items atomically. |

When an action is unsupported or the session is not ready, disable just that
action and show why. Do not apply a local gameplay fallback in a connected
world. Use `SessionCapabilities.CanRunSolo` only to decide whether true Solo
behavior is eligible; do not treat an incompatible or still-connecting
multiplayer session as Solo.

Classic P2P no longer exists, and its symbols left the source bridge:

| Removed symbol | Replacement |
| --- | --- |
| `TopologyLegacyP2P` (value `1`) | None: no session reports it. The value is never reused. Test for `TopologyDedicated` or `TopologyEmbeddedBubble`. |
| `DeclareClassicItemFixtures`, `TryOpenClassicItemFixture`, `TryApplyClassicItemFixture` | `TryGetVesselItemIntentScope` with a server plugin, see the [vessel item fixture guide](../../docs/mod-api/VESSEL-ITEM-FIXTURES.md). |

A mod already built with an older copy of the bridge still loads: these calls return `false`.

`DeclareClassicItemFixtures` also set the prefab fingerprint that the server compares, and the vessel item
fixture service requires one. Set it with `RegisterCustomPrefabs`, or pass `prefabFingerprint` to
`TryCreateSelfSynced`. This affects only development builds: no release contained that method. A development world that
pinned the old fingerprint refuses the mod with "Prefab catalog mismatch" until the fingerprint matches again.

#### Minimum Dedicated test matrix

| Run on a disposable world | Check |
| --- | --- |
| Solo with no SailwindCoop; Dedicated with one peer missing your client mod | The bundled source bridge adds no runtime dependency for Solo. Optional UI may stay local; shared content is not spawned or changed when required support is missing. |
| Matching server and two clients | Both see the same shared data and prefabs. If you send gameplay intents, verify a competing attempt cannot charge, consume or apply the same effect twice. |
| Late join and reconnect; restart if your mod persists state | The late or returning player sees committed IDs and state after the baseline. A pending action is not applied twice and not forgotten. |
| Older supported runtime without an optional capability | The base mod still starts where supported; the unsupported feature explains why it is unavailable and makes no local authoritative change. Record the exact builds and scenarios you verified. |

### Atomic world operations (`WorldOperation`)

This source adapter publishes ABI **1** (all optional capabilities are detected individually). Check `HasWorldOperations`
to detect the entry points, then `IsWorldOperationAvailable(modGuid)` to decide
whether the registered mod has a live write route. Active mods on durable Dedicated and Embedded worlds
negotiate world operations automatically under the server's structural, custody, wallet, CAS and WAL checks;
if an operator enables `"RequireModWorldRecipes": true` or installs a pinned recipe for the mod, the server
additionally requires an exact recipe match. Missing, older, incompatible and Solo worlds must not apply a local fallback.

Build one `WorldOperation` on the game thread and submit it only for an action the
player chose. An operation can describe item changes, one wallet charge and mod
state compare-and-set writes (`PutState`/`CreatedItemState` for raw bytes, or
`PutBoundState`/`CreatedItemBoundState` to stamp the confirmed shared world clock
envelope for keys managed by `BindState`/`BindStateAfterWriteClock`). The zero-based
`CreateOnBoat` / `CreateOnShore` return values are placeholders for `CreatedItemState` /
`CreatedItemBoundState`, not item IDs. Only a confirmed result carries assigned IDs in
creation order; display the resulting gameplay state through normal WorldServer synchronization.

Persist your exact request ID and the terms, separately for each world and player, before submitting.
`true` means the request may have been sent, not that it was committed. After timeout, disconnect, `ReceiptPending`
or `ReceiptUnknownOrArchived`, use `QueryWorldOperation` with that same ID after
readmission; never assign a new ID. A status query
is read-only and can succeed even when a write route is unavailable.

When the query finds no receipt, `RetryWorldOperation` offers the same terms again under
the same ID (check `HasWorldOperationRetry`). The server applies one ID at most once, so the
repeat cannot charge twice. `IsWorldOperationKeyConflict(status, message)` tells you that the ID
already has a receipt for other terms: query it again. A repeat with bound state gets this
answer after a restart if the first request did arrive, because bound state carries the time of the offer.
Use a final result first and forget the saved ID after that: the same result can come twice, but it is never lost.
`SavedWorldActions.cs` and `SavedActionsFile.cs` in `Samples/OpenWorldSample` show the whole cycle.

### Timestamping multiplayer snapshots

Use the optional, game-thread clock query from your existing snapshot sender:

~~~csharp
using SailwindCoop.ModBridge;

// Inside your game-thread snapshot update:
long tickMs;
if (!CoopModBridge.TryGetNetworkTimeMs(out tickMs))
    return; // No usable multiplayer clock yet; skip this sample.
// Encode tickMs alongside the pose in your existing snapshot payload.
~~~

This is the same WorldServer timeline used by Co-op interpolation, not UTC or
Unity wall-clock time. Missing Co-op, older Co-op runtimes without the clock
entry, and worlds that are not yet published or synchronized return false and
zero. Keep Solo behavior separate. A timestamp confers no write authority.
If a short-lived effect can outlive a reconnect in the state store, stamp it with
`TryGetNetworkRunTimeMs(out Guid run, out long tickMs)`. Only compare samples with
the same nonempty WorldServer run. Skip unverifiable legacy replays; never substitute
the sender's or receiver's UTC. This optional query does not change any wire schema.
For a countdown that follows sleep or skipped days, use the separate optional
`TryGetSharedGameHours` rather than network milliseconds or the local sun. It
returns the latest confirmed global calendar used by bound-state catch-up.
Register time-sensitive projections with the optional `BindStateAfterWriteClock`: when a newer state arrives before its clock, only that key waits. Its `Apply` still receives elapsed game hours, never a negative value. Regular `BindState` is unchanged. The optional registration returns false on older runtimes; do not silently substitute `BindState` for a timer. For item UI, open `OpenClockOrderedItemView(modGuid, keyId)` once after registration and check its result for the exact item before displaying a projection. If the view is missing or returns false, show “unavailable or still syncing”, not the last projected value. An old view is not revived by rebinding the same schema; it grants no write permission.
Follow the client starter’s BepInEx soft dependency and load order. The SDK
binds once on first use, so do not query before optional Co-op can load or
assume the SDK will bind again if it loads later.

## Dedicated server: no repo clone or server runtime needed to build

1. Build with .NET 10: `dotnet build ServerPluginTemplate/MySailwindPlugin.csproj -c Release`.
2. Give the plugin a unique GUID in its compiled Metadata and record the same GUID in `MySailwindPlugin.plugin.json`. Compiled Metadata determines GUID, version, API and dependencies; the companion manifest permissions cap is enforced.
3. Copy only the plugin DLL and its manifest from `ServerPluginTemplate/bin/Release/`
   to the server's configured `server_plugins` directory. The running server already provides
   Contracts. Never install the SDK reference assembly on a server.
4. On a test server enable plugins with `"EnableServerPlugins": true`. The starter explicitly
   declares its permissions and logs the current online-peer count through a console command.

Typed service exchange requires identical CLR types. Co-package entry points sharing a private service interface in one plugin DLL; independently loaded DLLs have separate collectible load contexts and do not share their private interface assemblies. For separate plugins use shared host contract interfaces or the supported network/state interfaces.

`Test-Sdk.ps1 -Json` verifies the archive without launching or loading mods. Passing
`-GameDir` additionally checks your local compile references. The checker does **not** make
any claim about an installed server's supported capabilities or live world state.

## Check a port override without opening a world

From an extracted SDK, supply your **trusted matching server distribution** and an isolated copy of
your override (the example uses a fictional port). The server itself interprets the file in memory.
No world is created or opened, no file is installed or modified, and the server never listens.

```
pwsh -File ./Test-WorldPorts.ps1 -ServerPath ./server/SailwindCoop.Server.dll -Path ./Samples/MapPorts/port-berths.override.json -Json
```

For self-contained server packages, pass the server executable instead of its DLL. Without PowerShell:
```
dotnet ./server/SailwindCoop.Server.dll --check-port-override ./Samples/MapPorts/port-berths.override.json --json
```

The result lists the resolved port center, region, authored and retained surveyed berths, first
candidate on an empty sea, and whether the anchorage is authored, surveyed, or absent. Errors name
the affected property. Exit 0 means the **port catalog** was accepted (read the warnings); 1 means
a bad input/authoring error, 2 means invalid command syntax. Noncanonical or ambiguous fields which
a live server might silently skip are rejected here. The reported digest is of the exact input file.

For a regular anchorage grid, supply a column count and spacing. For an explicit grid, supply
`colOffsets` without `colSpacing`; an optional `columns` must match the number of offsets.
The report gives the effective authored column count. The checker accepts at most **64 columns
per anchorage** in either form: 256 bytes of offsets and at most 1,600 grid candidates in the current
25-row spawn search (the bundled surveyed anchorages use 4–5 columns). This is an **authoring-tool
budget**, not a new game, persistence, or protocol limit. The checker evaluates the same X/Z
positions as WorldServer, including the last-resort fallback. It rejects a grid if a position is
not finite, even when each input number is finite. The runtime decoder and spawn order are unchanged.

**Moving a port center does not replace its surveyed berths.** WorldServer checks the vanilla berths
before added ones; the old coast can still be selected. To reject any touched port with a retained
vanilla berth, pass `-RequireNoRetainedBerths` (PowerShell) or `--require-no-retained-berths` (CLI).
The checker cannot verify that a named bollard, berth or safe water exists in the Unity scene.

This is not a map registration API or an admission override. Terra Incognita still needs matching
generation seed/settings and the actual island layout. Scrambled Seas still needs common region
definitions and the relocated map. Ship Shuffle still needs an authoritative sale-berth roster
separate from purchased vessel ownership. Do not mark a mod self-synchronizing based on this check.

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
- For the API reference and cookbook that match this SDK, open `docs/MOD_API_GUIDE.md` in the
  [SailwindCoop repository](https://github.com/pander33/SailwindCoop) at the `sourceBaseCommit`
  listed in the SDK's `sdk-manifest.json`, or at that commit in your local checkout.
  The [LanternCrate example](../ModApiSamples/LanternCrate/README.md)
  shows the separate Dedicated-only, world-critical content flow.

## Packaging (maintainers)

From a clean committed SailwindCoop checkout (or a separate clean worktree), run `pwsh -File Tools/ModApiSdk/Pack-Sdk.ps1 -GameDir "PATH_TO_SAILWIND"`.
The packager refuses uncommitted changes or a moving HEAD so `sourceBaseCommit` matches the source. The archive defaults to `dist/sdk`; pass `-OutputDirectory` for another destination. The
packager checks local documentation links, builds both starters and all four samples, and prints the archive SHA-256.
`-SkipClientBuild` skips the client starter and client samples. The manifest lists the builds performed.
No game, BepInEx or Coop runtime files are included.
