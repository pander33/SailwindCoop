# Releasing a version

Paths and commands below are relative to the repository root.

The whole procedure, in order. Steps 5–10 publish outside this machine: do each of them only when
the maintainer has asked for it in that session; an earlier go-ahead does not carry over.

**Release texts are English only**: the GitHub release title and notes, the
Thunderstore description, the commit message and the tag. No Russian section in them.
`README.md` is English only too (since 0.7.1) and short: what the mod is, installation, how to
host and join, the main settings, troubleshooting. Gameplay detail goes to `MULTIPLAYER_GUIDE.md`.

1. **Check that the tree is what ships.**
   - Run `pwsh Tools/verify-all.ps1` (runs `Check-ClassicUsage.ps1`, `Debug`, `Thunderstore` + `scan-strings.ps1`, `Full Release`,
     `DevConsole`, `Server/SailwindCoop.Server.csproj`, `ProtocolSmoke`, `RuntimeSmoke`,
     `WorldServerSmoke`, `CompatSmoke.ps1`, and `git diff --check`): 0 errors, 0 warnings, all pass.
   - `dotnet run --project Server/SailwindCoop.Server.csproj -c Release -- --smoke-boot`: exits 0 cleanly.
   - The locally maintained status notes are up to date: the status table, what was and was not verified in game, open tasks.

2. **Choose the number.** Thunderstore accepts only `Major.Minor.Patch` (no letters, no suffix), and
   the number is the same in both editions. The handshake does not compare the mod
   version: builds with the same `Protocol.Version` connect, so a release that
   changes behaviour both sides rely on must bump the protocol, not only the version.
   - Third digit: fixes and small additions, `Protocol.Version` unchanged.
   - Second digit: new features, a changed behaviour players rely on, or a new `Protocol.Version`.
   - First digit stays 0 while the mod is declared early development.
   - Two builds that were ever run on two machines must not share a protocol number if their
     message sets differ: bump `Protocol.Version` in the same change that adds a message.

3. **Update documentation and write the number everywhere.** Before tagging, make sure project
   documentation reflects all user-facing and server changes in the release (`README.md`,
   `MULTIPLAYER_GUIDE.md`, `Server/README-SERVER.md`, `MOD_COMPATIBILITY.md`, `CHANGELOG.md`,
   and relevant `docs/`), and update the version/protocol number in all of these, every time:
   - `Plugin.cs` — `Version`;
   - `manifest.json` — `version_number` (`pack.ps1` refuses a mismatch);
   - `Server/SailwindCoop.Server.csproj` — `<Version>`, `Server/Cli/ServerCliOptions.cs` fallback version string, `ServerContracts/SailwindCoop.Server.Contracts.csproj` — `<Version>`, and `ServerPlugins/WorldMap/SailwindWorldMap.ServerPlugin.csproj` — `<Version>`;
   - `CHANGELOG.md` — rename `[Unreleased]` to `[X.Y.Z] - YYYY-MM-DD`; keep the summary understandable to players (no numeric protocol IDs or internal implementation details). If the protocol changed, the
     first line says that everyone must update;
   - `README.md` — `Latest published release`, requirements, installation and troubleshooting version lines, and the overlay title example. Keep the matching-build warning; remove the upcoming-release notice when those changes ship.
   - `MULTIPLAYER_GUIDE.md` — the current version and overlay title example; move the shipped upcoming changes into the ordinary guide and remove their development-only labels.
   - `MOD_COMPATIBILITY.md`, `Server/README-SERVER.md`, `docs/dedicated/README.md`, `docs/mod-api/README.md` — update the released/development distinction and the version/protocol lines in technical references.
   - `docs/mod-api/VERSIONS.md` — regenerate with `pwsh Tools/ModApiSdk/Get-SdkVersions.ps1`;
   - `website/downloads/Sailwind-Player-Guide.html` — regenerate/sync from `MULTIPLAYER_GUIDE.md` (with `vX.Y.Z` GitHub doc links);
   - Local status notes — the header line and the release section.
   Then run `pwsh Tools/verify-all.ps1`.

4. **Build the archives.** `pwsh Tools/pack.ps1 -Edition All` writes
    `dist\SailwindCoop-X.Y.Z.zip` and `dist\SailwindCoop-X.Y.Z-thunderstore.zip`; pass `-IncludeServer` (or run `pwsh Tools/pack.ps1 -Edition Server`) to also produce `dist\SailwindCoop-Server-X.Y.Z-<runtime>.zip` via `Tools/pack-server.ps1`. It builds each
   edition into `dist\stage\`, so a running game does not get in the way. It fails when the version
   in `manifest.json` differs from `Plugin.cs`, a description is longer than 250 characters,
    `icon.png` is not 256x256, a Steam library or voice native asset (`native\sailwind_opus.dll`,
    `native\sailwind_rnnoise.dll`, `Opus-LICENSE.txt`, `RNNoise-LICENSE.txt`) is missing from either
    archive, or the Thunderstore DLL contains mod download code or text (`Tools/scan-strings.ps1`). The Full ZIP includes official
    BepInEx 5.4.23.5 for Windows x64 and installs by extracting into the folder containing `Sailwind.exe`.
    The official loader ZIP is SHA256-pinned; third-party license texts (`BepInEx-*`, `Doorstop-*`,
    `Harmony-*`, `Cecil-*`, `MonoMod-*`, `Opus-LICENSE.txt`, `RNNoise-LICENSE.txt`) and Doorstop source ship
    under `BepInEx/licenses/` (the Doorstop source as its archive), while `native/` carries
    `Opus-LICENSE.txt` and `RNNoise-LICENSE.txt` in both editions. They are files of the repository
    (`Tools/ReleaseNotices/`, origins in its `SOURCES.md`), not downloads: only the loader ZIP is fetched, once, into `dist\cache`. The
    Doorstop source must be of the version the loader carries (`.doorstop_version`); the script
    fails when it is not, so changing `$bepInExVersion` means replacing that source archive too.
    "Full" names the edition of the code, not a kind of archive.
    **Dedicated server packaging:** `pwsh Tools/pack-server.ps1` publishes `Server\SailwindCoop.Server.csproj` (.NET 10) and stages `README-SERVER.md`, `server.config.example.json`, `start-server.bat`, `start-server.sh`, and `LICENSE` (use `Server/Dockerfile` directly from the repository root via `docker build -f Server/Dockerfile -t sailwindcoop-server .`). `server.config.json` is intentionally not bundled (and `pack-server.ps1` fails if found in staging) so the server generates it on first launch and updates never overwrite user configuration. Key flags: `-Configuration` (`Release`/`Debug`), `-Runtime` (`win-x64` default, `linux-x64`, `osx-arm64`, `portable`, etc.), `-SelfContained` (names the archive `SailwindCoop-Server-X.Y.Z-<runtime>-selfcontained.zip`/`.tar.gz`), `-OutputDirectory` (default `dist\server`, or `dist\` when called from `pack.ps1`), `-Format` (`Zip`/`TarGz`), `-NoZip`, and `-Version` override. Each server archive also records `<archive>.identity.json` and updates `SHA256SUMS` locally for verification (no per-archive `<archive>.sha256` sidecars). `pack.ps1` forwards `-ServerRuntime`, `-ServerSelfContained`, and `-ServerFormat` when `-Edition Server` or `-IncludeServer` is used.
    **Where each archive goes:** the full archive (the install bundle) and the `SailwindCoop-Server-*.zip`/`.tar.gz` archives go to GitHub only; the
    Thunderstore archive goes to Thunderstore, Nexus Mods and anywhere else. There is no archive
    of the plugin alone, and the bundle is not uploaded to Nexus Mods (its automated checks
    quarantine it). Packaging-only replacement:
    `pwsh Tools/pack.ps1 -PublishedArchive <published-archive>` — an install bundle or an archive
    made before it (plugin files at the root); only the plugin is taken from it.
    A trial run that leaves `dist\` alone: `-OutputDirectory <folder>`.
    `dist\` is not tracked by git. When replacing only an existing release's packaging, reuse its
    published DLLs and resources byte-for-byte; do not rebuild newer development code under its tag.

5. **Commit, tag, push.** The maintainer commits; give the commit message in English and short.
   The tag is `vX.Y.Z` on that commit: `git tag vX.Y.Z` then `git push origin main --tags`. Build
   the archives from the tagged commit — if anything changed after `pack.ps1`, run it again.

6. **Release notes.** Write `dist\release-notes-X.Y.Z.md` in English only, from the `[X.Y.Z]`
   section of `CHANGELOG.md`: what is new, what changed, what was fixed, whether everyone must
   update, and that the attached archive is the full edition.

7. **GitHub release.** The assets go to GitHub only (`dist/SailwindCoop-X.Y.Z.zip` plus the dedicated server archives):
    `gh release create vX.Y.Z dist/SailwindCoop-X.Y.Z.zip dist/SailwindCoop-X.Y.Z.zip.identity.json --title "Sailwind Open World & Co-op X.Y.Z" --notes-file dist/release-notes-X.Y.Z.md`.
   The pushed tag starts `server-release.yml`. After its tests it verifies the local `SHA256SUMS` and `.identity.json`
   files against the release's client archive and uploads only the three self-contained server archives (`win-x64`
   `.zip`, `linux-x64` `.tar.gz`, `linux-arm64` `.tar.gz`). Do not upload server `.identity.json`, `.sha256`, or
   `SHA256SUMS` files to the release page: GitHub exposes a native `sha256:` digest per asset (which `SelfUpdater`
   verifies for the client), and the workflow summary lists the verified server checksums. Keep
   `SailwindCoop-X.Y.Z.zip.identity.json` on the release so `server-release.yml` can verify pairing on reruns.
   If the client files were attached too late, rerun the workflow. If it fails for another reason,
   add locally packed server archives with `gh release upload` (archives only).
   The client archive must come first: Dizzy Mod Synchronizer gives every `SailwindCoop*.zip` the same score and takes
   the first asset of the release, so a server archive listed first would be installed as the mod.
   Check it with `gh release view vX.Y.Z`: the tag points at the release commit, expected assets attached, the
   notes have no Russian text.

8. **Website (`sailwind-mp.online`).** There is no automatic sync from `SailwindCoop` to the
   website repo (`pander33/SailwindWebsite`). After publishing the GitHub release, update the
   website documentation and downloads manually in `SailwindWebsite`:
   - update `downloads/Sailwind-Player-Guide.html` to match the updated `MULTIPLAYER_GUIDE.md`
     (keep the local `website/downloads/Sailwind-Player-Guide.html` copy in sync if used);
   - replace `downloads/SailwindCoop-X.Y.Z.zip` with the released Full archive and update
     `clientVersion` / `protocol` in `build.mjs` and the expected archive name in
     `.github/workflows/deploy-site.yml`, `deploy.ps1`, `deploy/site-install.sh`, and `README.md`;
   - push to `SailwindWebsite` `main` (which triggers `deploy-site.yml` to build, deploy to VPS,
     and verify SHA-256 on `https://sailwind-mp.online/downloads/Sailwind-Player-Guide.html` and
     `/guide`).

9. **Thunderstore.** Upload `dist\SailwindCoop-X.Y.Z-thunderstore.zip` by hand at
   <https://thunderstore.io/c/sailwind/create/> (team `pander33`, package `SailwindCoop`). There is
   no script for it. Never upload the full archive there: it carries code that downloads mods, which
   Thunderstore forbids (the Steam libraries are allowed and are in both archives). The page text comes from `README.md` and `CHANGELOG.md` inside the
   archive and the description from `manifest.json`. Check the listing after the upload.
   The same archive is uploaded by hand to Nexus Mods (<https://www.nexusmods.com/sailwind/mods/5>);
   its page must name BepInEx 5 as a requirement.

10. **Announce.** The Discord post goes to `dist\discord-post-X.Y.Z.md` and links the GitHub release
   (the full edition) and the Thunderstore page.
