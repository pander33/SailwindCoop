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

## Private guest observation (not a launch path)

The private Unity fixture can pass one public, current B-slot observation to
an already published, owner-only A planner in memory. The bridge requires
the same reviewed staging pin, rechecks both exact observations, and expires
after five seconds. Its one-shot ticket never grants a slot or admits a
connection.

No reviewed A/B process supervisor is implemented here. The package check
above cannot attest a running process or live slot lease, and the A-only
observer does not launch a second copy. No file or IPC message can supply an
observation. A cold B has no cached identity to observe. In the verified
disposable B copy, open **Show Status** at the idle title screen and choose
**Inspect Existing Guest Profile** to check the selected slot's existing
primary and see its public player ID. Viewing the panel does not read the
profile. The explicit check does not create, repair or load a signing
identity into the client and never falls back to a backup. It is not a
handoff observation, a permission to join, or evidence that two copies work
together. Ordinary identity loading, the signed Hello, scoped access rules
and live two-copy acceptance are still separate requirements.
