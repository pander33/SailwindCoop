# Third-party notices shipped in the release bundles

`Tools/pack.ps1` copies the loader notices (`BepInEx-*`, `Doorstop-*`, `Harmony-*`, `Cecil-*`,
`MonoMod-*`, `UnityDoorstop-4.5.0-source.zip`) into `BepInEx/licenses/` of the Full bundle, and
copies `Opus-LICENSE.txt` and `RNNoise-LICENSE.txt` into `native/` alongside `sailwind_opus.dll`
and `sailwind_rnnoise.dll` in both Full and Thunderstore bundles (and into `BepInEx/licenses/` for
Full). Kept in the repository so release archives stay reproducible without network access.

| File | Taken from |
|---|---|
| `BepInEx-LICENSE.txt` | the BepInEx repository, `LICENSE` (added by hand with the bundle, 2026-10-09; the exact revision was not recorded) |
| `Doorstop-LICENSE.txt` | <https://raw.githubusercontent.com/NeighTools/UnityDoorstop/v4.5.0/LICENSE> |
| `Harmony-LICENSE.txt` | <https://raw.githubusercontent.com/BepInEx/BepInEx.Harmony/d4cdcb4cdeac14a0b77012165f5f5a9f5032a9fa/LICENSE> |
| `Cecil-LICENSE.txt` | <https://raw.githubusercontent.com/jbevain/cecil/0.10.4/LICENSE.txt> |
| `MonoMod-LICENSE.txt` | <https://raw.githubusercontent.com/MonoMod/MonoMod/reorganize/LICENSE> (a branch, read 2026-10-09) |
| `UnityDoorstop-4.5.0-source.zip` | <https://codeload.github.com/NeighTools/UnityDoorstop/zip/refs/tags/v4.5.0> |
| `LiteNetLib-LICENSE.txt` | <https://raw.githubusercontent.com/RevenantX/LiteNetLib/f57b9eafe72b924681a371d671af911478b6ab88/LICENSE.txt> (revision in the bundled DLL) |
| `Facepunch.Steamworks-LICENSE.txt` | <https://raw.githubusercontent.com/Facepunch/Facepunch.Steamworks/d06054875ae63b1e605929d83dcb7729f8faebc0/LICENSE> (upstream release-era source; [NuGet 2.3.3](https://www.nuget.org/packages/Facepunch.Steamworks/2.3.3) declares MIT) |
| `Opus-LICENSE.txt` | <https://github.com/xiph/opus/releases/download/v1.5.2/opus-1.5.2.tar.gz> (`COPYING`, BSD-3-Clause) |
| `RNNoise-LICENSE.txt` | <https://github.com/xiph/rnnoise/releases/download/v0.2/rnnoise-0.2.tar.gz> (`COPYING`, BSD-3-Clause) |

Both client archives include the LiteNetLib and Facepunch.Steamworks notices at the plugin/archive root.
The bundled managed `Facepunch.Steamworks.Win64.dll` and native `steam_api64.dll` match the
`lib/net46` and `content` entries of Facepunch.Steamworks 2.3.3 on NuGet. The Facepunch
MIT notice covers the managed wrapper; it is not a license for Valve's native binary.

Doorstop is LGPL, so its source ships beside its binary and must be of the same version. The
version is whatever the loader archive carries (its `.doorstop_version` file): `pack.ps1` reads it
and fails when `UnityDoorstop-<that version>-source.zip` is not here, or when a source archive of
another version is. After changing `$bepInExVersion` in `pack.ps1`, replace the source archive and
check the license files against the new loader.
