# Verifying a client/server release pair

A plugin version in a filename does not establish wire compatibility. Normal packaging must run from
a clean source checkout into ignored `dist` or an external output directory. Both client editions
and standalone server archives now have an adjacent `.identity.json` containing the protocol and
full commit **read from the archived assembly**, plus its actual release version and the assembly
and whole-archive SHA-256. For clients the release version comes from the archived
`SailwindCoop.Plugin.Version` constant, not the general CLR assembly version.
CI and `pack.ps1 -IncludeServer` reread the actual files, not loose build output or manifest names. The combined pack builds and verifies the entire set before replacing any existing archive or proof. Packaging retains same-volume backups until the file promotions (including checksum files) all succeed; an ordinary promotion failure rolls back the prior files. Do not run overlapping pack commands. A hard process/OS crash or failed rollback can leave a `.release-candidate-*` recovery directory; inspect and verify before distributing.

Before distributing a pair, run from its exact release commit:

```powershell
pwsh Tools/check-release-identity.ps1 -Mode Pair -Archive <full-or-thunderstore.zip> -ServerArchive <server.zip-or.tar.gz>
```

Both the local server packer and the CI tag resolver require the semantic base to equal
Plugin.Version (e.g. v0.20.0-rc.2 is allowed for 0.20.0, v0.21.0 is not).
Record, Inspect, Verify and Pair also compare the archived release version with the committed
Plugin.Version, including on manually produced artifacts. Server prereleases preserve their
full version while pairing against a client with the same base. A pre-version identity
(schema 1) cannot certify a current release: rebuild, or record again from the exact clean
source if the archive still proves its commit, wire and release version.
Upload the Full client ZIP and its generated identity sidecar to the matching GitHub release (a
draft is sufficient) before running/retrying the server publication job. A server-only dry run
can validate server packages without a client; publication cannot. Keep old archives separate.
For existing archives without pins, `-Mode Inspect -Role client|server` only inspects the actual
payload against the checkout: it does not mint a distribution pin or approve a pair.

`pack.ps1 -PublishedArchive` remains a packaging-only mode: the output DLL must be byte-identical
to the one in the input archive. It does not claim that a historical DLL was built at HEAD, and
its output is not eligible as a newly built release pair. An unknown historical Plugin.Version
is never accepted by the current identity gate; Preserve may still verify unchanged bytes.
Test these guards without game binaries
or real releases with `pwsh Tools/ReleaseIdentitySmoke.ps1`. No archive DLL is executed.
