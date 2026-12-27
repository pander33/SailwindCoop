# Economy Overhaul 1.2.4 and 1.3.3 contract smoke

Run this preflight from the SailwindCoop root **before** an Embedded or Dedicated playtest.
It reads the real managed assemblies with Mono.Cecil from BepInEx. It does not start
Sailwind, invoke EO code, install a plugin, read player settings, or touch saves.
Requires the .NET 10 SDK or newer with .NET 10 runtime, a trusted BepInEx
installation and the official [EO 1.3.3](https://github.com/DogEggz01/EconomyOverhaul/releases/tag/1.3.3)
or [EO 1.2.4](https://github.com/DogEggz01/EconomyOverhaul/releases/tag/1.2.4)
DLL with Sailwind 1.0.7. The legacy 1.0.2/1.2.4 pair is also recognized. No third-party game binaries are included.

```powershell
$game = 'D:\SteamLibrary\steamapps\common\Sailwind'
dotnet run --project Tools/EconomyOverhaulContractSmoke -c Release "-p:GameDir=$game"
```

Defaults to `BepInEx/plugins/EconomyOverhaul/EconomyOverhaul.dll` and
`Sailwind_Data/Managed/Assembly-CSharp.dll` under that directory.
For a different mod layout, append `-- "path/to/EconomyOverhaul.dll"`
and optionally the game assembly path. Exit codes: **0** contract matches,
**1** mismatches (see the JSON failure list), **2** input/inspection failure.
To exercise rejection, supply a different valid managed library as either input.

The check pins both DLLs and checks assembly/plugin identity, named reflection targets,
types, Harmony argument names, trade enums and pole force call sites. It checks
that ordinary cart use has one native selected-currency debit before physical
placement, while EO bulk checkout directly stages cart membership without
charging the vanilla cart and then debits its own aggregate cart fee separately.
It checks 15 configuration bindings for 1.2.4 and 14 for 1.3.3, which removed
`[Wood plank] Join side by side`. For 1.3.3 it also checks the delegation chain
of the three `OfficeFleet.KindRefusal` overloads and the regional ledger fields.
Passing the test does not enable a legacy pricing or native fleet profile.

## Combined offline carrier acceptance

On Windows with both assemblies installed, run the focused client, protocol and
Dedicated suites together with the preflight:

```powershell
pwsh -File Tools/EoCarrierAcceptance.ps1 -GameDir 'D:\SteamLibrary\steamapps\common\Sailwind'
```

Add `-EconomyOverhaulDll` if EO lives outside its default plugin directory. The
script builds Full into a fresh ignored checkout-local output and points client
smoke at that exact DLL, never the active BepInEx plugin. It uses temporary fixture
worlds and checks both nearby Dedicated recipients, out-of-area exclusion, native
cart age and reboot continuity. Add `-FullRuntime -EoAdapters` to run the full
client suite, three additional real-assembly metadata checks and the EO adapter
fixtures. It does not launch Unity or alter real profiles, saves, or installed
files. Compiled wiring and stub-based behavior do not establish native Harmony
or live billing. See the [isolated live acceptance matrix](../README-economy-overhaul-acceptance.md)
for release scenarios and isolation requirements.

## What still needs behavioral checks

- **Embedded:** run `Tools/ProtocolSmoke` for serialized admission and mismatches.
  Run `Tools/CompatSmoke.ps1` for simulated market and finance flows and
  `Tools/OfficeCompatSmoke` for the office codec.
- **Dedicated:** run `Tools/WorldServerSmoke` with `--dedicated-parity-only`
  for server continuity. Verify restart and authority migration separately from
  guest admission; metadata does not establish server-side settlement.
- **Both modes:** with disposable clients, check the guest's trade-book buy,
  sale and cart delivery against the other player's stock, cargo IDs and wallet;
  compare exchange rates after midnight and reconnect. Verify that only the
  authorized actor can settle collateral, once. Test a rejected transaction and
  check that neither wallet nor stock changed. Record unsupported operations
  separately from successful ones.

A passing preflight is **not** a Harmony installation or multiplayer result.
Use two isolated OS profiles or VMs with separate disposable game copies, saves,
mod configuration and no live cloud saves; use a scratch server world.
`-coop-slot` alone does not isolate Unity's persistent data directory.
Never use fresh/reset flags on a live profile.
