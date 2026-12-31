# Dev Console (development only)

A separate BepInEx plugin that runs C# snippets inside the running game, so a question about live
state ("is this item a member of the house?", "what is in the host's item cache?") can be answered
without a rebuild. `devrun.ps1` / `devrun.sh` compiles a snippet and posts it to a loopback HTTP port; the plugin
loads it and runs it on Unity's main thread.

**It executes arbitrary code in the game process. Never ship it and never copy it to another
player.** The build writes to the project output, not the installed game. For testing only,
manually copy the DLL to an isolated game's `BepInEx/plugins/SailwindCoopDevConsole/` folder.
Delete that folder to uninstall it. It is not packed with SailwindCoop.

## Build

```bash
dotnet build Tools/DevConsole/DevConsole.csproj -c Release
# Or select a different staging directory:
dotnet build Tools/DevConsole/DevConsole.csproj -c Release -p:OutputPath=bin\DevConsole\
```

## Use

```powershell
# PowerShell (recommended on Windows — avoids Bash quote escaping)
pwsh Tools/DevConsole/devrun.ps1 'CoopBehaviour.Instance.Dedicated.State'
pwsh Tools/DevConsole/devrun.ps1 -Port 7779 'Dev.All<ShipItem>().Length'
pwsh Tools/DevConsole/devrun.ps1 -File snippet.cs
curl.exe http://127.0.0.1:7778/status
curl.exe -H "X-DevConsole: 1" -X POST http://127.0.0.1:7778/reset
```

```bash
# Git Bash alternative
Tools/DevConsole/devrun.sh 'CoopBehaviour.Instance.Dedicated.State'
Tools/DevConsole/devrun.sh -p 7779 'Dev.All<ShipItem>().Length'
Tools/DevConsole/devrun.sh -f snippet.cs
```

The port is 7778. If it is busy, the next free one up to 7787 is taken — so with two copies of the
game on one machine the first started gets 7778 and the second 7779. The chosen port is in
`BepInEx/LogOutput.log`.

- One expression (no `;`) is returned as the value. Anything else is a method body: end it with
  `return x;` to return something.
- The response is JSON: `ok`, `type`, `value`, `error`, and `out` (lines written with `Dev.Print`).
  A compile error is printed by `devrun.ps1` / `devrun.sh` itself and nothing is sent.
- Every snippet is its own assembly, so local variables do not survive. Keep values between
  snippets in `Dev.Vars["name"]`; `POST /reset` clears it.
- Code runs on Unity's main thread, so it may touch any game object. A request waits up to
  `TimeoutSeconds` (15) for the main thread.

Snippets see every assembly in `Sailwind_Data/Managed`, `BepInEx.dll`, `SailwindCoop.dll`,
`LiteNetLib.dll`, and `SailwindCoopDevConsole.dll`, with these namespaces imported: `System`, `System.Linq`,
`System.Collections.Generic`, `UnityEngine`, `SailwindCoop`, `SailwindCoop.Net`,
`SailwindCoop.Sync`, `SailwindCoop.Runtime`, `SailwindCoop.DevConsole`. Private members are reached
through the `Dev.Get`/`Dev.Call` helpers.

### Why the snippet is compiled outside the game

The game's `mscorlib` is the .NET Standard profile: `AssemblyBuilder`, `TypeBuilder` and
`ILGenerator` are stubs that throw `PlatformNotSupportedException`. An in-process compiler
(`Mono.CSharp.Evaluator` was tried) cannot emit code there. `devrun.ps1` / `devrun.sh` therefore runs the SDK's
`csc` against the game's own assemblies (`-nostdlib+`) and posts the DLL; `POST /run` takes that
DLL as its body. This needs the .NET SDK on the machine (`curl` is only required by `devrun.sh`;
`devrun.ps1` posts via .NET `HttpWebRequest`).

### Helpers (`Dev.*`)

| Call | What it returns |
|---|---|
| `Dev.One<T>()`, `Dev.All<T>()` | active objects of a type |
| `Dev.AllLoaded<T>()` | also inactive objects and assets |
| `Dev.Type("Name")` | a type by short or full name |
| `Dev.Get(obj, "field")`, `Dev.Get<T>(obj, "field")`, `Dev.TryGet(obj, "field", out val)`, `Dev.Set(obj, "field", value)` | reads or writes a field or property, private or not; pass a `Type` for a static one |
| `Dev.Call(obj, "Method", args)` | calls a method, private or not; optional parameters may be left out |
| `Dev.Dump(obj)` | all instance fields, inherited private ones included |
| `Dev.Path(component\|gameObject\|transform)` | the transform path from the scene root |
| `Dev.Needs(food: 75, sleep: 60, water: 90)` | sets the supplied needs and returns all three values |
| `Dev.Items()` | one row per saved `ShipItem`: `name`, `instanceId`, `prefabIndex`, `parentObject`, `parent`, `sold`, `held`, `collider`, `position` |
| `Dev.Print(value)` | adds a line to `out` |
| `Dev.Vars` | a dictionary that survives between snippets |

Examples:

```csharp
CoopBehaviour.Instance.Dedicated.State
Dev.Items().Where(r => (int)r["parentObject"] > 0).ToList()
Dev.Get(Dev.One<BoatLocalItems>(), "cachedItems")
```

### Player needs

Load a save or join a game, then run:

```bash
Tools/DevConsole/devrun.sh 'Dev.Needs()'
Tools/DevConsole/devrun.sh 'Dev.Needs(food: 75, sleep: 60, water: 90)'
Tools/DevConsole/devrun.sh -p 7779 'Dev.Needs(water: 100)'
```

Values are percentages from 0 to 100, with 100 meaning full, rested or hydrated. Each argument
is optional. Changes apply once to the local player in the selected game instance. Normal
consumption and debt mechanics continue, so setting water to 0 can trigger recovery.

## Acceptance commands (`acceptance/`)

Guarded commands for isolated copies: join, wait, take and buy items, snapshots of boats, money,
missions and belts, a comparison of two snapshots, screenshots, and a ready Dedicated run with a report.
Prefer them to hand-written snippets. See [acceptance/README.md](acceptance/README.md).

## Automated Co-op Smoke (`run-coop-smoke.ps1`)

`Tools/DevConsole/run-coop-smoke.ps1` compiles C# probes with Roslyn `csc.dll` and executes them against running Host (`-HostPort 7778`) and optional Client (`-CheckClient -ClientPort 7779`) game instances:

- **Offline snippet compile check (no running game required):**
  - `-CompileCheckOnly` — compiles all embedded verification snippets against `Managed\*.dll`, `SailwindCoop.dll` (`-PluginDllPath`), and `SailwindCoopDevConsole.dll` (`-DevConsoleDllPath`) without making HTTP requests.
- **Live co-op verification switches (non-destructive / reversible):**
  - Always runs the Session / Clock / `PatchHealth` / `NetTrafficStats` / roster readiness probe.
  - `-ExerciseBoats` — checks `BoatCount`, boat names/indices, client slaved `Rigidbody.isKinematic` and `BoatPhysicsSwitcher` state, rope lengths, hinge node counts, wheel inputs/locks, anchor set state, mooring counts, and `BoatDamage` parity.
  - `-ExerciseItems` — checks `ItemSync` map consistency, zero null/destroyed `_byInstanceId` entries, client loose puppet kinematic proxies, shared item ID parity, and `PlayerBelt` views for active remote peers.
  - `-ExercisePlayersAndAudio` — checks `RemoteCount == ReadyPeerCount`, avatar camera-visible layers and renderers, finite `[0..1]` `WorldAudioOcclusion` trackers, `VoiceSync` codec/worker health, and reversible `Pause` / `PlayerSit` toggles.
  - `-ExerciseEconomy` — checks active `PlayerMissions` slots/data and `WalletSync.Shared` agreement.
  - `-ExercisePauseAndSit` — exercises reversible world pause and `PlayerSit` transitions only.
  - `-ExerciseAll` — enables all live suites above (`-ExercisePauseAndSit`, `-ExerciseBoats`, `-ExerciseItems`, `-ExercisePlayersAndAudio`, `-ExerciseEconomy`).

Example offline compile verification:

```powershell
pwsh -NoProfile -File Tools/DevConsole/run-coop-smoke.ps1 -CompileCheckOnly
```

## Safety

- The listener binds `127.0.0.1` only; nothing on the network can reach it.
- The `Host` header must name the loopback address.
- A `POST` must carry the `X-DevConsole` header and no `Origin`, so a web page open in a browser on
  the same machine cannot send code to the game.
- `POST /run` accepts only a compiled assembly, at most 1 MB.
- `DevConsole.Enabled = false` in `BepInEx/config/com.sailwind.coop.devconsole.cfg` turns it off
  without removing the files.

Any local program can still use it: treat the game as running whatever was sent to that port.
