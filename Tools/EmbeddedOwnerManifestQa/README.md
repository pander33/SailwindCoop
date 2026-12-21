# Private A/B package preflight

After the two disposable copies have been staged, run
`Check-ABStagedPackage.ps1 -Run <run> -ChildTempRoot <scratch> -PayloadManifestSha256 <reviewed SHA-256>`
in the supervising PowerShell 7 process on Windows. Use the existing
`approved-inputs.json` A-side inventory and its independently recorded
SHA-256, not a new digest of unreviewed inputs. TEMP, TMP, and the .NET
temporary directory must agree with the planned child TEMP directory.

After reading the inventory, the check only reads the exact `clientA` and
`clientB` paths below the run.
It requires the two expected `app.info` roles (and the inventory pin for A)
and checks both BepInEx plugin trees against that one inventory: same pinned
Co-op files, optionally the same pinned DevConsole, and the pinned owner
witness only in A. Unexpected files, directories, aliases, and mismatched
or missing pins are refused. Before reading content, it verifies the exact
Windows file handle is a regular disk file at the expected normalized
path, named by only one link. Missing proof is a refusal, not a fallback.
Native game/core binaries, presets, saves, identities, and the user's
profile are not read by this check.

This is not approval to launch. It does not assert native PlayerSettings,
port availability, runtime behavior, or live filesystem identity after the
input handles are released. Use the separate reviewed launch/evidence
procedure for those checks. The existing A-only observer is unchanged.

Run the offline regression with `pwsh -NoProfile -File Tools/EmbeddedOwnerManifestQa/Test-ABStagedPackage.ps1`.
It creates only synthetic text fixtures in a fresh temporary directory.
