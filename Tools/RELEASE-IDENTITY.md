# Verifying a client/server release pair

A plugin version in a filename does not establish wire compatibility. Normal packaging must run from
a clean source checkout into ignored `dist` or an external output directory. Both client editions
and standalone server archives now have an adjacent `.identity.json` containing the protocol and
full commit **read from the archived assembly**, plus the assembly and whole-archive SHA-256.
CI and `pack.ps1 -IncludeServer` reread the actual files, not loose build output or manifest names. The combined pack builds and verifies the entire set before replacing any existing archive or proof. Packaging retains same-volume backups until the file promotions (including checksum files) all succeed; an ordinary promotion failure rolls back the prior files. Do not run overlapping pack commands. A hard process/OS crash or failed rollback can leave a `.release-candidate-*` recovery directory; inspect and verify before distributing.

Before distributing a pair, run from its exact release commit:

```powershell
pwsh Tools/check-release-identity.ps1 -Mode Pair -Archive <full-or-thunderstore.zip> -ServerArchive <server.zip-or.tar.gz>
```

The CI tag's semantic base must equal Plugin.Version (e.g. v0.20.0-rc.2 is allowed for 0.20.0, v0.21.0 is not).
Upload the Full client ZIP and its generated identity sidecar to the matching GitHub release (a
draft is sufficient) before running/retrying the server publication job. A server-only dry run
can validate server packages without a client; publication cannot. Keep old archives separate.
For existing archives without pins, `-Mode Inspect -Role client|server` only inspects the actual
payload against the checkout: it does not mint a distribution pin or approve a pair.

`pack.ps1 -PublishedArchive` remains a packaging-only mode: the output DLL must be byte-identical
to the one in the input archive. It does not claim that a historical DLL was built at HEAD, and
its output is not eligible as a newly built release pair. Test these guards without game binaries
or real releases with `pwsh Tools/ReleaseIdentitySmoke.ps1`. No archive DLL is executed.
