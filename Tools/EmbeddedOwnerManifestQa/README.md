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

The package check above cannot attest a running process or live slot lease, and
the A-only observer does not launch a second copy. There is no live A/B game
supervisor. The private runtime exposes a read-only public projection of the
already verified owner cut and the ordinary B-cache observation. It does not
read another profile or consume incoming IPC bytes as a source. A cold B has
no cached identity to observe. In the verified disposable B copy, open
**Show Status** at the idle title screen and choose
**Inspect Existing Guest Profile** to check the selected slot's existing
primary and see its public player ID. Viewing the panel does not read the
profile. The explicit check does not create, repair or load a signing
identity into the client and never falls back to a backup. It is not a
handoff observation, a permission to join, or evidence that two copies work
together.

**Prepare Existing Identity** is a separate explicit action in the same
verified B panel. It warms only the exact existing primary's local cache for
pre-Connect observation. It does not open a connection, create a key, or try
a backup. Changing the disposable scope or releasing its slot clears this
cache; the ordinary Connect path always loads normally and still requires the
signed Hello, scoped access rules and live two-copy acceptance.


### Closed process-boundary smoke

Build the non-distributable .NET 10 project
`Tools/EmbeddedOwnerManifestQa/SupervisorSmoke/SupervisorSmoke.csproj` and
run its Windows apphost with `--smoke`. It starts only two of its own hidden
synthetic roles per case. The parent retains each exact Process and the
anonymous standard pipes established at creation. There is no named inbox,
process discovery, game launch, network, profile data, or fallback to a file.

Each role gets one 64-byte request and can return one 116-byte public metadata
frame tied to its approved synthetic run, manifest, selected role/slot and
request generation. The parent checks its own process handles, common deadline
and exact frame. The role rechecks the same local source after the explicit
completion signal; the parent also requires clean exact exits and no extra
output. This establishes only a past synthetic observation. Real use would
require retaining the separately approved live A/B launch and threading their
current source projections into the process channel. The smoke results cannot
be fed into the planner and do not authorize a connection, slot, or ACL.


The private net46 endpoint shares this exact codec. It accepts a typed, already
retained inherited-channel mailbox from a future trusted bootstrap, and reads
the existing verified A or B source only on that mailbox's bound game control
thread. It never opens a pipe, trusts a PID or path from a request, or reads
Unity stdout. The mailbox must stage bounded buffers off the control thread.
No implementation or automatic endpoint call exists in the game build.
Run the same self-apphost with `--endpoint-smoke` for bounded in-memory
checks; `--smoke` also exercises the adapter through its real inherited pipes
in the two synthetic processes. A live, explicitly approved A/B launcher with
its own inherited endpoints and exact current profile leases is still missing.

### Sealed staged-tool handoff (Windows x64, inert tool only)

Run the audited apphost directly with
`--staged-smoke <reviewed-exe-sha256> <reviewed-dll-sha256> <reviewed-deps-json-sha256> <reviewed-runtimeconfig-json-sha256>`.
Record those four SHA-256 values separately from the exact reviewed build,
in that order. Do not derive approval from the staged destination or a manifest
provided by a child. The command takes no executable, directory, handle,
process, or game selection from the caller. It opens the already running inert
tool's four fixed files and checks all independently supplied pins on their
held handles before creating any stage, then copies those same inputs to
separate disposable `clientA` and `clientB` tool directories and seals the new
run manifest.
Unexpected files, same-byte aliases and another run's manifest are refused.
Read-only file and directory handles remain held across both child lifetimes.
The game package preflight and its `approved-inputs.json` are separate and do
not approve this tool or launch a game.

The launcher verifies the exact suspended image against the staged path
before it resumes. It supplies only the two anonymous pipe handles via the
[Windows explicit handle list](https://learn.microsoft.com/windows/win32/procthread/creating-processes).
It uses the original 64/116-byte codec and the same bounded supervisor
exchange. The exact handle list contains only the two anonymous pipe ends.
The child verifies its staged role and does not use standard I/O. Nothing is
inferred from stdout, a role environment variable, or a PID received from
the child. The parent's actual process handle is the lifetime
authority. If it cannot confirm exit, it refuses the result and leaves
scratch intact rather than cleaning an active stage. Cleanup retires only
objects created by the run, using the same open handle that passed
[Windows file identity](https://learn.microsoft.com/windows/win32/api/winbase/ns-winbase-file_id_info)
checks for the [deletion operation](https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-setfileinformationbyhandle).
A collision, uncertain ownership, or a failed directory proof leaves
scratch for inspection. Held inputs and inventory checks do not claim to
sandbox arbitrary code running with the same Windows account.

This is evidence that the inert tool handoff works, not evidence about a
Sailwind process or a guest. A real A/B Unity launcher still needs separately
approved native inputs, its own inherited bootstrap, exact current game
leases and in-game acceptance. The tool does not read a player's profile,
create a guest proof, or supply anything to the planner or allowlist.
