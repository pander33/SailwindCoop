# SailwindCoop Dedicated WorldServer (`SailwindCoop.Server`)

`SailwindCoop.Server` is the standalone, headless **.NET 10** authoritative server for SailwindCoop (`SailwindCoop.WorldServer`). It requires **no Unity runtime, no GPU, and no Sailwind game install**, persists world state with a crash-safe write-ahead log (`WAL`) and generational checkpoints, and coordinates multi-ship **Bubble Authority** so crews can sail independently across different archipelagos.

Both the **Full** and **Thunderstore** client editions use the same wire protocol and can play together on the same dedicated server.

## Requirements

- **.NET 10.0 Runtime** (unless using a `-SelfContained` server archive or Docker)
- **UDP port `7777`** forwarded/allowed in your firewall (configurable via `Port` or `--port`)
- Clients running a matching wire protocol (`Protocol.Version`, currently **143**; Classic LAN / Steam P2P remains **142**) and compatible Sailwind version (`0.41.1` or `1.0.x`)

## Teams and ownership

Use `"CrewMode": "solo_teams"` and `"SharedCrewWalletDefault": false` for separate crews. Leaders choose InviteOnly (default), Open or ByRequest in Teams. Joining drops the applicant's solo missions and associated cargo at the time of admission.

Invitations can be accepted by solo players and expire after three minutes. A solo sailor who sends an invitation remains solo until another player accepts it. The founder keeps their mission journal and the associated cargo becomes shared.

Set `"LockVesselsToCrew": true` to restrict the controls and mooring lines of assigned boats to their crew. A personal owner can further restrict their boat via **Private controls** in Teams and reopen it via **Share controls**.

On startup, a boat assigned to a deleted crew returns to the current crew of its recorded personal owner, when that player still belongs to a valid crew. Assignments to existing crews and unassigned boats keep their current status.

Set `ItemOwnershipPolicy` in `server.config.json` before startup.

| Value | Picking up, using, or carrying another player's cargo | Selling it |
| --- | --- | --- |
| `CoopProtected` (default) | Allowed | Blocked |
| `StrictPersonal` (compatibility alias) | Allowed | Blocked |
| `Open` | Allowed | Allowed |

Normal item interactions require the item to be available, not in somebody else's hand or belt. Putting a tracked item into a free slot of your belt does not change its market owner. The delivery contract and reward-recipient rules for mission goods are unchanged. Existing goods without ownership metadata load as public. New purchases follow the paying wallet.

### Shared chart marks

New standalone Dedicated worlds with the normal generated world ID save shared paper-chart marks automatically. There is no chart setting to enable. All players need Sailwind 1.0.4 and a Co-op build that supports this feature. Existing worlds keep their saved layout. A custom non-UUID world ID cannot identify a durable chart and keeps legacy behavior.

Hold a native chart, choose **Make held item public** in Teams, and place it directly on your boat's deck. Once the crew can see the chart, draw or erase as usual. The server confirms edits before sharing them; reconnecting or replacing the current simulator restores the confirmed marks. Removing the last mark saves an empty chart. A private, held, nested, shore or modded chart is **not** shared by this feature; its local marks aren't the server's copy. Restoring marks is tied to the same chart and boat, not a transfer between boats. Cursor previews on eligible charts are transient and aren't saved.

## Quick Start

### Windows

1. Extract the dedicated server archive into its own folder.
2. **Double-click `start-server.bat`** (or `SailwindCoop.Server.exe`).
   - Like Minecraft's `server.properties`, `server.config.json` is **not** inside the download archive — the server generates a clean `server.config.json` right next to `start-server.bat` on **first launch** (with a unique `WorldId`), creates the world (`world/` by default), writes `logs/server.log`, and opens UDP `Port` `7777`.
   - Because `server.config.json` is not in release archives, extracting a newer server version over your folder **will not overwrite** your config, world, ops, whitelist, or banlist.
   - To customize settings (`WorldName`, `WorldDirectory`, `StartRegion`, `Port`, `Passcode`, etc.), edit the generated `server.config.json` and restart (or edit it before second launch).
   - If launched from Explorer and startup fails (for example, port in use or invalid config), the console pauses so you can read the error message.
3. Optional CLI smoke boot / custom flags:
   ```cmd
   start-server.bat --smoke-boot
   SailwindCoop.Server.exe --config C:\SailwindServer\server.config.json
   SailwindCoop.Server.exe --world C:\SailwindServer\world --port 7777
   ```

### Linux / macOS / VPS

1. Extract the archive and mark the launcher executable:
   ```sh
   chmod +x start-server.sh
   ```
   (`start-server.sh` also sets `chmod +x` on `SailwindCoop.Server` automatically.)
2. Run once to generate `server.config.json` and start the server immediately (from anywhere — it creates/reads `server.config.json` right next to the executable):
   ```sh
   ./start-server.sh
   ```
   Or invoke the self-contained binary directly:
   ```sh
   ./SailwindCoop.Server
   ```
   Optional smoke verification before opening the port / running under `tmux` or `systemd`:
   ```sh
   ./start-server.sh --smoke-boot
   ```
   For a `-Runtime portable` package (framework-dependent without native apphost):
   ```sh
   dotnet SailwindCoop.Server.dll
   ```

### Docker (source build)

Build the multi-stage image from a checkout of the repository root (`Server/Dockerfile` expects the full source tree and is not bundled in prebuilt server ZIP/tar.gz archives):

```sh
docker build -f Server/Dockerfile -t sailwindcoop-server .
```

Run with persistent world storage and UDP port `7777` exposed:

```sh
docker run -d \
  --name sailwind-server \
  --restart unless-stopped \
  -p 7777:7777/udp \
  -v sailwind_world:/world \
  sailwindcoop-server
```

Run an ephemeral smoke check inside Docker:

```sh
docker run --rm sailwindcoop-server --world /world --smoke-boot
```

For a new Compose deployment, build the local image above, then use
`docker compose -f Server/docker-compose.yml up -d` from the repository root.
The template uses a new named volume, `/world/server.config.json`, and `/world/world`
for checkpoints. Do not switch an existing volume between layouts without migrating it.
Adjust the UDP mapping if you change the server port. With Steam Friend Join enabled,
set `PublicEndpoint` to a reachable hostname or IP and configure UDP forwarding manually.
No ports are opened automatically on the router.

For systemd, install the self-contained Linux build under `/opt/sailwind-server`,
mark `SailwindCoop.Server` executable and create a dedicated unprivileged user and
group named `sailwind`. Copy `sailwind-server.service` to `/etc/systemd/system/`.
After reviewing paths and access, use `systemctl daemon-reload` and
`systemctl enable --now sailwind-server.service`. Configuration, logs and the world
live under `/var/lib/sailwind-server`. The service accepts SIGTERM for a clean shutdown.

Because `Server/Dockerfile` sets `CMD ["--world", "/world"]` without `--config`, `/world/server.config.json`, `/world/logs/` (`server.log`, `server.prev.log`, `server.status.json`), and `/world/server_plugins/` all reside inside `/world` and persist in the mounted `-v sailwind_world:/world` volume.

## Updating an Existing Server

1. Get the server archive for your OS and architecture. For the Linux x64 `.tar.gz`, put `SHA256SUMS` next to it and run `sha256sum -c SHA256SUMS` from that directory.
2. Stop the service cleanly and back up the active `server.config.json`, world directory, and any custom server plugins. Check the service arguments for custom `--config` or `--world` paths.
3. Extract the update over the server installation, keeping the existing service arguments. The archive leaves `server.config.json` and world data in place. If you manage your own WorldMap plugin, check the bundled `server_plugins/SailwindWorldMap.ServerPlugin.dll` before replacing it.
4. Restart the service and confirm `protocol=143` in the startup log. Update every client to the matching build: protocol 142 Dedicated clients cannot connect, and older protocol 143 builds may connect without supporting the newest optional features. Classic LAN / Steam uses its separate protocol 142. Schema v7 loads WST1–WST6 checkpoints and reads existing PRO5 player profiles. A checkpoint with private freight history or mission acceptance revisions uses PRO6; worlds without these records still write PRO5. Old per-player mission files are imported with their original values. Do not start an older server against an upgraded directory: restore the matching pre-upgrade world and binary together.

On the first writable open of an older world, the server verifies and publishes a rollback copy of the manifests (including their fallback copies), template, checkpoints and operation journal in `<world>.before-v7-<id>`. Ensure the parent directory of the world is writable (for Docker or restricted systemd units, mount or allow writes to that parent during migration). Reserve space for the rollback copy and new checkpoints. If verification fails or the backup cannot be created, fix the listed error first. A directory ending in `.partial` is not a verified rollback copy.

New standalone worlds use WST8 automatically and record vessel authority handovers, native water refills, hand-to-hand payments, and ordinary food and drink as required world features. Public deck charts are included in standard worlds with a UUID. No feature flags are needed. Existing worlds and imports keep their saved layout; enabling these defaults does not migrate them. Do not mix files from different layouts. Automatic checkpoint ZIPs for WST8 include the required layout marker; restore the entire ZIP into a new directory. Older server builds cannot open these worlds.

**Eating and drinking are saved together with character needs in new standalone worlds.** No configuration flags are required. Every client must use a supported Sailwind 1.0.4 build and the matching co-op client. This covers ordinary vanilla food and drinks from bottles, mugs, barrels, and buckets. A lost client reply does not eat or drink twice; rejoin to see the last confirmed state. Soup, elixirs, strange mushrooms, and modded effects are not covered. The standalone server uses the saved world layout, not the old experimental configuration keys. Existing worlds, worlds imported from a World Pack, and Classic LAN / Steam are unchanged. Staged native rescue remains unavailable in production.

The automatic schema rollback copy is not a complete operator backup: it does not replace a separate copy of the active config, plugins and the world's `plugin_data/` (for example HeraldChat data). Make a complete stopped-world backup before changing binaries, including same-schema upgrades. To roll back, stop the server, keep the upgraded directory separate, and restore the whole pre-upgrade copy with matching binaries and config. Do not mix manifests, checkpoint generations or WAL files. Progress made since the upgrade stays in the upgraded world. In particular, vanilla currency exchange, bound freight acceptance/cancellation, prepared freight settlement, and the optional vanilla warehouse checkout add journal records even on worlds that stay on schema WST7 and protocol 143. Older server binaries do not support these records. Never roll back by replacing only the binary; keep the upgraded world separate and restore the complete stopped pre-upgrade backup.

If you ran an unpublished Economy Overhaul build that saved native market continuation **without a settings fingerprint**, these snapshots may be readable but cannot elect a new simulator. Do not remove sidecars to make it resume. Keep a complete backup and test the original build and settings in a separate copy, or use a fresh disposable world for the updated dynamic profile.

To smoke-test the archive before deployment, extract it to a separate directory and run `./start-server.sh --smoke-boot` there. The command creates a test world and writes a checkpoint. Self-contained Linux builds bundle .NET 10 and use the system ICU libraries for globalization.

For a local Linux package build on Windows, run `Tools/pack-server.ps1` under **PowerShell 7.4+** (`pwsh`). Pass `-Runtime linux-x64` or `-Runtime linux-arm64` with `-SelfContained -Format TarGz`. The archive records executable permissions for the shell launcher and server binary; no extra `chmod` is needed.

## Optional Vanilla Trade Protection

Both settings below default to `false`; an existing mixed-client world keeps its ordinary trade behavior unless the operator opts in. Enable them only on a backed-up world after updating the server and every client. The warehouse book and physical shelves have separate game-build requirements. Unsupported clients are refused with an explanation instead of being allowed to trade on a conflicting path.

- `"VanillaWarehouseCheckout": true` makes compatible one-crate trades from the vanilla warehouse book server-authoritative. The 1.0.3 release targets the verified Steam build 27456040 with the corresponding SailwindCoop hooks. The server quotes against ready shared stock and exchange rates, rechecks the quote and wallet, then records payment, stock, cargo and receipt together. It does not enable Economy Overhaul pricing, credit, or carrier fees. Do not combine it with `AuthoritativeCargoTrade`, `AuthoritativeCargoCarrierFees`, or `OwnerBoundFinancedCargo`. An unsupported or unready warehouse selection is refused instead of falling back to an unprotected checkout.
- `"VanillaShelfReservations": true` still requires the separate Sailwind 1.0.2 scene survey; a 1.0.3 client cannot join a world that requires this reservation mode. It reserves a surveyed physical shop slot before the native purchase runs, so two clients cannot proceed with that slot at once. The native shop still controls prices and payment. This is not a durable transaction: a server crash between the native purchase and the next checkpoint can still leave payment, item state, or cooldown out of sync. The warehouse setting does not cover physical shelves.

A 1.0.3 warehouse checkout build does not migrate a world pinned to managed carrier tariffs or native Economy Overhaul pricing. Check required modes and pinned profiles on a disposable copy before upgrading an existing world.

## World Creation & Migrating an Existing Save

`SailwindCoop.Server` creates or loads its world directly from the `server.config.json` sitting next to the executable / `start-server` launcher (similar to Valheim / Minecraft server folders):

1. **Create a brand-new world automatically (1 click):**
   Leave `ImportSave` empty and keep `WorldDirectory` (default `"world"`) pointing to a new/empty folder. On first startup the server creates a ready-to-play Sailwind world in bright morning daylight (`Day 1, 10:00`) with an owned starter ship moored right at the regional starter dock:
   - `"StartRegion": "alankh"` (`0`, default): Gold Rock City starter dock + **Dhow** (`sceneIndex = 10`)
   - `"StartRegion": "emerald"` (`1`): Dragon Cliffs starter dock + **Kakham** (`sceneIndex = 80`)
   - `"StartRegion": "aestrin"` (`2`): Fort Aestrin starter dock + **Cog** (`sceneIndex = 40`)
2. **Load an existing single-player or Classic co-op world using a World Pack:**
   Load a trusted local copy in Sailwind and choose **F8 > Settings > Export World Pack**. Install that complete private pack in a fresh, stopped world directory. New raw `slot*.save` imports on the server are refused: the headless NRBF inspector does not produce a verified privacy-safe guest template. Removing the raw save from the import location is required when starting a blank world. Already initialized worlds are unchanged.

### Rolling back a server update

Before upgrading, stop the server and back up the **complete world directory**,
including WAL segments, plugin_data, and any server config or provider profiles
stored outside the world. Keep the matching server and plugin binaries.

Do not start an older binary against storage written by the newer version. A
matching WST7 label does not guarantee replay compatibility: older binaries can
skip WAL operation kinds they do not recognize. To roll back, first stop the
newer server, then restore the complete **pre-upgrade** backup into a separate
directory and run the matching release against that copy. Changes after the
backup are not merged. A clean stop and new checkpoint are not a downgrade
procedure for newly added economy features. With negotiated Economy Overhaul
global traders, each accepted paired fleet and market observation is flushed to
the WAL before the server publishes it. Keep the matching executable for crash
recovery; older releases cannot replay this operation.

### Offline copy for Sailwind 1.0.3 (experimental)

The offline `--export-transfer` action requires the normal world lock file and the effective server
configuration. It verifies the current checkpoint, template checksum and complete contiguous WAL;
it does not repair or write to the source or silently fall back to a previous checkpoint. Use a new
JSON path outside the source directory. Stop and save the server normally first; a damaged checkpoint,
incomplete journal, missing lock or unsettled escrow blocks export.

Choose exactly one mode. Neither replaces a server backup or installs a game slot.

- **World only:** `--world <stopped-world-dir> --export-transfer <new-file.json> --world-only`
  gives a new pilot at Neverdin with empty pockets. It copies supported public ships,
  loose/deck/container cargo, the clock and available vanilla market quantities. No profiles,
  wallets or private inventory are included.
- **Private owner:** `--world <stopped-world-dir> --export-transfer <new-file.json> --owner-copy <UUID>`
  requires the verified co-op PlayerId to match `ImportOwnerPlayerId` in the supplied configuration.
  Use an offline copy of that configuration when necessary, not a change to the running server.
  Only an existing solo crew with a personal wallet qualifies. The copy adds that pilot's
  position, needs, four balances including personal reserve, native reputations, belt, supported
  houses, items and fully accounted ordinary missions. Owner copies accept verified vanilla
  equipment such as knives and compasses, not just trade goods. The client checks each
  item's prefab ID and native type; it does not guess replacements for mismatched IDs.
  Use the same local co-op identity to preview and create the save. No keys, names,
  avatars or other profiles are exported. The identity check prevents accidental mix-ups;
  it does **not** encrypt the JSON.

Keep both files private. Use only a trusted original export from your own server. Copy the
unchanged JSON into `BepInEx/WorldTransfer.json` on a matching client. In an offline vanilla
world open **F8 → Settings → Diagnostics → Preview BepInEx/WorldTransfer.json**. Check the
counts and omissions, then confirm within 45 seconds. The client verifies the source again,
checks the native scene and writes a new `BepInEx/WorldOnly-<digest>.save` or
`BepInEx/OwnerCopy-<digest>.save` without replacing any file. Try the result in a separate
test profile with an unused slot before relying on it. Do not copy identity keys, use a
shared save folder for testing or overwrite the original save.

Before an owner copy, resolve any pending imports, finish custom contracts, stow held or
borrowed items, remove unsupported attachments and raise anchors. A missing belt binding,
unresolved mission cargo, unsupported deck mapping, active anchor without a known pose,
duplicate native hull scene or incompatible catalog blocks creation. Unique eligible ships
become owned native hulls. Cross-vessel lines, exact dock tension, stored ships, custom rigs,
mod state, fixtures, event and weather history, drawings, logs, receipts, private third-party
assets and the authoritative cargo ledger are not transferred. This is a vanilla projection,
not a WST migration. It neither enables raw server-side save imports nor repairs old records.
Always keep the full stopped world, plugin data, configuration and game slots.

## How Players Join (No F8 Required)

- **Local network / VPN:** Open **Co-op** on Sailwind's title screen. The server appears automatically as `[Server] <WorldName> 0/16` via UDP `LanBeacon` discovery — click once to join.
- **Remote Internet / VPS (3D Co-op Scroll or F8):** Open **Co-op** -> **Join by address / ID** (or press **F8** and enter the target in the **Join** field) with `<host>` (defaults to port `7777`), `<host>:<port>`, `[ipv6]:port`, `srv:<host>[:<port>]`, or `steam:<17-digit SteamID>[:<port>]`, and press **Enter** (or **Join** / **Dedicated**). The client auto-detects Dedicated `WorldServer` endpoints (`SW_REDIRECT_DEDICATED` + `LanBeacon`) without switching tabs, prompts inline for `Passcode` on the 3D scroll if configured, and saves the server in bookmarks where live online player counts (`3/16`) are pinged automatically on future launches.
- **1-Click via Steam Friends:** Set `PublicEndpoint` to your public hostname/IP and keep `AllowSteamFriendJoin` set to `true`. Once one player is connected, they broadcast `+sailwind_coop_join srv:<PublicEndpoint>:<Port>` in Steam Rich Presence so Steam friends see `[Server] <FriendName>` in **Co-op** (and **Join Game** in Steam) and join in one click without typing an IP.
- **Invite via Steam:** With the same `PublicEndpoint` and `AllowSteamFriendJoin` settings, any player connected directly to the dedicated server can open **Esc -> Co-op -> Invite via Steam** or **F8 -> Invite via Steam**. Choose a friend, check their Steam ID, then press **Send invite**. They need not be playing Sailwind yet. The invite includes the public server address, never its password. Steam accepting the request does not confirm delivery.
  Start Sailwind from your Steam library. If Steam was unavailable, use **Refresh friends** to retry. If your friend already has the game open, ask them to open **Co-op** once to initialize Steam before accepting. They still need a compatible mod and must enter the server password if required.

## CLI Arguments

Flags defined in `Server/Program.cs`:

| Argument | Description |
|---|---|
| `--config <file>` | Path to `server.config.json` (default: `server.config.json` next to `SailwindCoop.Server`). Resolves `WorldDirectory` relative to the config file unless `--world` is also passed. |
| `--world <dir>` | Override the world directory directly (when passed without `--config`, loads/creates `<world>/server.config.json`, matching Docker and legacy CLI scripts). |
| `--import-save <file>` | Legacy argument. New raw vanilla import is refused; use **Export World Pack**. |
| `--world <dir> --export-transfer <new-file.json> --world-only` | Read a stopped world or complete immutable backup and publish a partial world-only JSON handoff. Pass `--config <file>` if the effective configuration is outside the chosen world. Not a playable save. |
| `--world <dir> --export-transfer <new-file.json> --owner-copy <UUID>` | Private handoff for a verified solo owner. Use the same client's offline F8 preview to create a separate experimental vanilla save. |
| `--region <name>` | Starting region when creating a new world: `alankh` (`0`, default), `emerald` (`1`), or `aestrin` (`2`). |
| `--name <worldName>` | Override `WorldName` shown in the in-game server list and bookmarks. |
| `--passcode <code>` | Set or override `Passcode` (`""` disables passcode protection). |
| `--port <udpPort>` | Override `Port` (`0..65535`). |
| `--bind <ip>` | Override `BindAddress` (e.g. `0.0.0.0` or a specific interface IP). |
| `--max-clients <n>` | Override `MaxClients` (`1..250`). |
| `--inspect-save <file>` | Parse and print summary metadata (day, time, player pose, boats, item count) of a vanilla `slot*.save` file and exit (`0` valid / `2` missing / `3` invalid). |
| `--inspect-save-json <file>` | Inspect a vanilla `slot*.save` and emit a single-line JSON preview (`day`, `timeOfDay`, objects/items, owned boats), then exit (`0` valid / `2` missing / `3` invalid). |
| `--status-file <file>` | Write periodic atomic live JSON telemetry snapshots (default `logs/server.status.json`). |
| `--smoke-boot` | Bind an ephemeral UDP port (`0`), step 5 server ticks, print `status`, write a checkpoint via `DrainAndSave()`, and exit `0`. |
| `--no-pause` | Disable the error-pause prompt when launching `SailwindCoop.Server.exe` directly on Windows. |
| `--help`, `-h` | Print CLI usage and interactive console commands, then exit `0`. |

> **Note:** Runtime CLI overrides (`--port`, `--passcode`, `--name`, `--bind`, `--max-clients`, `--region`) apply in memory for that run only and do not overwrite `server.config.json` on disk; only administrative mutations (`op`/`deop`, `ban`/`unban`, `whitelist`, `WorldId`) update `server.config.json`. Existing corrupt checkpoints or missing explicit `--import-save`/`ImportSave` paths fail closed instead of overwriting world data.

## Backups and recovery

On a new installation, an hourly timer runs even when the game clock is paused.
Type `backup` at the local console to take a backup immediately, or `save` for a checkpoint only.
The server writes a fresh checkpoint on the host loop, then compresses and verifies that
generation in the background. Wait for `Backup complete` before copying a ZIP.
Files are stored in `<WorldDirectory>/backups/world-YYYYMMDD-HHmm.zip` (UTC;
another backup in the same minute adds the generation number). Rotation only targets
archives marked for this world after a new backup is published. A failed backup is logged.

Each ZIP contains the template, current manifest and a single complete checkpoint,
including player profiles, receipts, markets and packed sidecars. Pinned world content,
cargo market and carrier fee catalogs are included and checked against the world's hashes.
For older archives, restore the exact original catalogs separately. Keep archives private.
Server settings, plugins, logs, loose keys and the active WAL are **not** included.
Keep the configuration and plugins separately, and copy important backups off-host.

For a verified Dedicated-to-Dedicated transfer, run `backup` and wait for completion. Use a trusted archive.
Copy the ZIP privately, then run `SailwindCoop.Server --restore-backup <archive.zip> --world <new-directory>`.
The destination must not exist; its parent must exist. The command verifies and stages
the snapshot before publishing it, never overwrites a world and never starts the server.
The archived checkpoint retains all player profiles, shared crew treasury, cargo and
mission state, rather than projecting one player into a vanilla save. It does not include
progress after the snapshot, separate server configuration, custom unpinned catalogs,
plugin binaries or plugin-managed files outside checkpoint sidecars. Keep those
separately where required; use matching settings and server build. The archive is not
a public shareable save: it contains player data.

To restore manually: stop the server, keep the old directory intact, extract one trusted archive
into a new empty directory and point `WorldDirectory` at it in the matching configuration.
If using `--world`, update that argument too, since it overrides the config.
Do not merge with old manifests or WAL segments. Restart and confirm the world ID
and generation before allowing players back in.

## Ship and house prices

By default, the server charges the Gold Lion price from the active Sailwind
1.0.3 seller (for example: Dhow 42, Sanbuq 75, house #201 300). The server
does not use a client-supplied price. Custom prices in the world's
`vessels-catalog.override.json` still apply after a server update and restart;
they can differ from the native sign. Use `priceGold` for an exact custom price,
or keep `minPriceGold` as a house price floor. Previous purchase records are not
repriced. A hull that has no recorded purchase price uses the current catalog
as its estimate for resale. Historical Economy Overhaul rental v1 records still
use their original pinned validation rules. The legacy Cutter key #252 is reserved but has no stock seller;
only enable `allowNewPurchases` for that key when your mod supplies that hull.

For maintainers, `Tools/verify-vanilla-vessel-catalog103.py <Sailwind_Data>`
optionally checks the embedded prices against a local Steam 1.0.3 installation
using Python and UnityPy 1.25.4. The verifier is read-only and neither UnityPy
nor a copy of the game is required on a dedicated server.

## Configuration (`server.config.json`)

On **first launch**, `SailwindCoop.Server` automatically generates a clean, minimal `server.config.json` (without internal engine clutter) right next to `start-server.bat` / `start-server.sh` / `SailwindCoop.Server` — or inside `<world>/server.config.json` when `--world <dir>` is passed without `--config`. Because `server.config.json` is not bundled in release archives, unzipping a future update over an existing server folder preserves your settings (`server.config.example.json` is included only as a readable reference).

> **Note:** `SimpleJson` accepts UTF-8 with or without BOM, `//` / `/* ... */` comments, and optional trailing commas. Internal tuning fields keep smart defaults unless explicitly added to `server.config.json`.

### Essential Settings (Generated by Default)

| Key | Type | Default | Description |
|---|---|---|---|
| `WorldName` | string | `"Sailwind Dedicated World"` | Display name for the world in the in-game **Co-op** menu and bookmarks. |
| `WorldDirectory` | string | `"world"` | World data folder, relative to `server.config.json` (or an absolute path such as `C:\Worlds\Crew1` or `/srv/sailwind/world`). |
| `StartRegion` | string or int | `"alankh"` (`0`) | Starting region when creating a new world: `"alankh"` (`0`), `"emerald"` (`1`), or `"aestrin"` (`2`). |
| `Port` | int | `7777` | UDP listen port (`1..65535`). |
| `BindAddress` | string | `"0.0.0.0"` | Local IP interface to bind the UDP socket on (`0.0.0.0`/`::` dual-stack wildcard; `127.*`/`::1`/`localhost` dual-stack loopback; concrete IPv4 binds IPv4-only without opening `[::]`; concrete IPv6 pairs with `127.0.0.1` instead of `0.0.0.0`). |
| `PublicEndpoint` | string | `""` | Public hostname or IP (without port) advertised in Steam Rich Presence (`+sailwind_coop_join srv:<PublicEndpoint>:<Port>`) when `AllowSteamFriendJoin` is `true`. |
| `MaxClients` | int | `16` | Maximum simultaneous connected clients (`1..250`). |
| `Passcode` | string | `""` | Optional server passcode checked during `HelloExt` authentication. Empty string disables passcode prompt/check. |
| `MissionTimerMode` | string | `WorldTime` | Native cargo missions. `WorldTime` uses normal deadlines. `CrewOnlineTime` extends the due date by one day for every in-game midnight with no crew member playing. `NoDeadline` waives late fees and reputation loss from lateness without changing the saved date. Restart the server after changing modes. Update clients for the journal and client-calculated rewards. |
| `PauseWhenEmpty` | bool | `true` for new configs | Pause game time with no players in `Playing`. Older configs without this key keep `false`. |
| `BackupIntervalMinutes` | int | `60` for new configs | Standalone server uptime between backups. `0` disables the timer (also the default for older configs without this key). |
| `BackupKeepCount` | int | `24` | Maximum archives retained per world, minimum 1. Includes manual backups. |
| `CrewMode` | string | `"solo_teams"` | Crew model: `"solo_teams"` (separate solo/team crews via the in-game **Teams** UI) or `"single_crew"` (all players share one crew). |
| `SharedCrewWalletDefault` | bool | `false` | Default shared-wallet setting for the dedicated world (`true` implies `single_crew`). |
| `SpawnPolicy` | string | `"player_choice"` | New player starting region: `"player_choice"` (player picks region/starter) or `"server_region"` (uses `StartRegion`). |
| `AllowCrewVesselTeleport` | bool | `true` | Allows crew members to teleport to their crew's vessel. |
| `LockVesselsToCrew` | bool | `false` | Restricts controls and mooring lines of assigned boats to their owning crew (owners can also toggle **Private controls** / **Share controls** in Teams). |
| `ItemOwnershipPolicy` | string | `"CoopProtected"` | Sale/ownership rule for personal cargo: `"CoopProtected"` (default; others may carry/unload, only owner can sell), `"StrictPersonal"` (compat alias), or `"Open"`. |
| `AllowSteamFriendJoin` | bool | `true` | Allows connected players to advertise the server's `PublicEndpoint:Port` to Steam friends for 1-click joining. |
| `AdminIds` | string[] | `[]` | Operator `PlayerId` GUIDs (with or without hyphens) or 64-char hex public keys. Updated automatically by `op` / `deop`. |
| `WhitelistIds` | string[] | `[]` | Optional allowlist of `PlayerId` GUIDs or public key hex strings (empty allows all valid clients). Updated by `whitelist add` / `remove`. |
| `BlacklistIds` | string[] | `[]` | Banned `PlayerId` GUIDs or 64-char hex public keys. Updated by `ban` / `unban`. A decimal SteamID64 can be evaluated only by a trusted Steam admission path, not by UDP or a friends-list link. |
| `WorldId` | string | Auto-generated GUID (`N`) | Unique world identifier verified during handshake (`HelloExt`). Generated automatically on first launch or adopted from an existing world checkpoint. |

### Optional / Advanced Settings (Omitted Until Customized)

Add any of these to `server.config.json` only if needed; non-default values are preserved automatically when the config is saved:

| Key | Type | Default | Description |
|---|---|---|---|
| `ImportSave` | string | `""` | Legacy import setting. Leave empty; raw vanilla import into a new world is refused. |
| `AdminToken` | string | `""` | Optional shared secret token for remote `WorldAdminEnvelope` commands (`token:<AdminToken>\n<command>`). |
| `RequireVerifiedSteamIdentity` | bool | `false` | Reserved for hosts with an integrated trusted Steam verification provider. Stock Dedicated does not have one and refuses to start if this is enabled. |
| `VanillaWarehouseCheckout` | bool | `false` | Enables server-authoritative single-crate vanilla warehouse book checkout (see [Optional Vanilla Trade Protection](#optional-vanilla-trade-protection)). |
| `VanillaShelfReservations` | bool | `false` | Reserves surveyed physical shop slots before native purchase (Sailwind 1.0.2 survey only; see [Optional Vanilla Trade Protection](#optional-vanilla-trade-protection)). |
| `RequiredModGuids` | string[] | `[]` | Optional list of BepInEx plugin GUIDs required on joining clients. |
| `PinFirstClientMods` | bool | `false` | When `true` and `RequiredModGuids` is empty, records the first joining client's mod list as the world's required mod set. |
| `ShareMods` | bool | `true` | Offers automatic in-game mod downloading (`ModManifest` / `ModFileChunk` on `FileTransferChannel`) to joining **Full** edition clients for mods discovered in `ClientModsDirectory` (Thunderstore clients continue to use mod managers or the web panel's client modpack `.zip`). |
| `ClientModsDirectory` | string | `""` | Optional directory holding client BepInEx mods to offer to **Full** edition clients. When empty (`""`), automatically resolves `<configDir>/client_mods` if populated, otherwise `../mods/installed` when managed by `sailwind-server-panel` (honoring each package's `Enabled` flag), or `<configDir>/client_mods`. |
| `AllowAllOnlineSleepFastForward` | bool | `true` | Advertises sleep fast-forward support flag in `HelloExtAck`. |
| `NativeOnsenPurchases` | bool | `false` | Require verified Sailwind 1.0.4 clients for server-authoritative hot springs purchases. |
| `CheckpointIntervalSeconds` | int | `60` | Interval in seconds between periodic world checkpoints (`>= 5` clamped at runtime). |
| `BubbleCheckpointIntervalMs` | int | `1500` | Interval in milliseconds at which bubble leaders send `BubbleCheckpoint` state to the server. |
| `HandoverTimeoutMs` | int | `1500` | Timeout in milliseconds for vessel ownership handovers / leader failover. |
| `CatchUpMaxPendingDeltas` | int | `2048` | Maximum queued delta messages while a joining client is loading its scene before disconnecting that join attempt. |
| `CatchUpMaxLoadSeconds` | int | `30` | Maximum seconds allowed for template transfer / bootstrap scene loading (`>= 5` clamped at runtime). |
| `TicksPerSecond` | int | `20` | Server simulation loop tick rate (`1..60`). |
| `TemplateChunkBytes` | int | `16384` | Chunk byte size when streaming `template.save` (`1024..65536`). |
| `TemplateChunksPerTickPerClient` | int | `16` | Max `TemplateChunk` packets sent per tick per downloading client. |
| `JoinBootstrapChunkBytes` | int | `32768` | Chunk byte size for compressed `JoinBootstrap` transfer (`1024..65536`). |
| `WalSegmentRotateBytes` | int | `16777216` | Maximum WAL journal segment size in bytes before rotating (default 16 MiB). |
| `CheckpointKeepGenerations` | int | `10` | Recent checkpoint generation folders retained on disk (`0` = unlimited; minimum `3` when enabled). Old covered WAL journal segments are pruned automatically alongside checkpoint rotation. |
| `ReceiptRetentionCount` | int | `16384` | Maximum operation receipts kept in memory for idempotency. |
| `ReceiptRetentionHours` | int | `24` | Receipt retention window in hours. |
| `EnableServerPlugins` | bool | `false` | Enables loading `.NET 10` `ISailwindServerPlugin` DLLs from `ServerPluginsDirectory` at startup. |
| `ServerPluginsDirectory` | string | `"server_plugins"` | Subdirectory strictly confined inside the server/config root containing `.NET 10` server plugin DLLs. |
| `ModApiMaxBytesPerMod` | int | `2097152` | Maximum `ModStateStore` byte budget per mod (`2 MiB`, clamped `65536..15728640`). |
| `ModApiMaxTotalBytes` | int | `15728640` | Maximum total `ModStateStore` byte budget across all mods (`15 MiB`, clamped `65536..15728640`). |

### Adding boxed Signal Flares to an existing world

A world already pinned to a mod set (even an empty one) rejects extra world-critical items by default.
To add Signal Flares 1.1.0, stop the server, back up the **complete world directory**, config and plugins,
and use matching updated SailwindCoop clients and server. **Older protocol 143 servers without
the boxed-item handler are not sufficient.** Install Signal Flares 1.1.0 on every client.
If using a mod-sharing catalog, replace its old optional version too. Update any explicit
`RequiredModGuids` version constraint for this mod to `1.1.0`.

Set `"AddSignalFlaresConsumablesToWorld": true` in the active `server.config.json` and **restart**; hot reload
does not apply this option. On an intact SMC3 baseline, the server adds only this catalog, preserves
unrelated pins, updates an existing 1.0.0 Signal Flares capability and checkpoints before accepting
players. An uninitialized world instead requires Signal Flares 1.1.0 on its first join and pins the rest
of that client's world-critical mods normally. Keep the setting enabled until a successful join and save.
Restarting with it again is safe. Removing the option does **not** remove the saved requirement.
To roll back, restore the complete pre-migration backup and matching binaries together.

## Logs, Console & Remote Admin Commands

The in-game **F8 → Settings → Debug** panel requires an operator identity in `AdminIds` and `[Debug] EnableDebugPanel = true` in that player's BepInEx config. `op` and `deop` update this access during play. A shared `AdminToken` only authorizes the supported remote commands below.

Live server events (authentication, player joins/leaves with `NetId`/`Bubble`/`Online`, rejected connections, and remote admin calls) are printed with timestamps to both stdout and `logs/server.log` (the previous run's log is rotated to `logs/server.prev.log`). The server also writes periodic atomic JSON telemetry snapshots to `logs/server.status.json` (configurable via `--status-file`).

When running interactively in a terminal (`!Console.IsInputRedirected`), type any of the following commands at stdin:

- `help` / `?` — lists available console commands.
- `players` / `list` — shows online count and each connected player's `NetId`, name, stage, `Bubble` (`*` on leader), `Boat`, ping, and `PlayerId`.
- `status` — prints `WorldId`, `Tick`, `Day`, `Peers`, `Playing`, `Bubbles`, `OpId`, `Gen`, and `Paused` (or `status --json` / `panel-snapshot` for single-line structured JSON telemetry).
- `save` — immediately writes a checkpoint generation.
- `backup` — writes a fresh checkpoint and queues a verified ZIP (local standalone console only).
- `pause [on|off]` — toggles or sets global world pause and broadcasts `PauseState` to connected players.
- `kick <netId|playerName>` — disconnects the matching online player.
- `reset-player <netId|playerName|playerId|pubKeyHex>` (alias `resetplayer`) — evicts any matching online session, deletes the player's server profile, personal belt/child items, solo crew/contracts, and parked solo cloned vessels (`>= 1000`), unclaims active/starter boats, prunes orphaned `ModApi` player/vessel/item state, and allows the same keypair to respawn with a fresh region/starter choice.
- `ban <netId|playerId|pubKeyHex>` — adds an online player's `PlayerId` (when given a `NetId`) or explicit identifier to `BlacklistIds`, saves `server.config.json`, and disconnects matching online sessions.
- `unban <playerId|pubKeyHex>` (alias `pardon`) — removes an identifier from `BlacklistIds` and saves `server.config.json`.
- `bans` (alias `banlist`) — prints banned identifiers.
- `op <netId|playerId|pubKeyHex>` / `deop <netId|playerId|pubKeyHex>` / `ops` (alias `admins`) — manages operator `AdminIds` in memory and in `server.config.json`.
- `whitelist [list|add <netId|playerId|pubKeyHex>|remove <netId|playerId|pubKeyHex>]` — manages allowlist `WhitelistIds` in memory and in `server.config.json`, disconnecting non-whitelisted peers.
- `modapi [status|prune <modGuid|0xModId>]` — prints `ModApiStore` / `ModApiRouter` counters (`entries`, `bytes`, dropped packets, rejected streams) or prunes persisted mod state entries for a mod.
- `reload-mods` (alias `mods reload`) — hot-reloads `RequiredModGuids`, `ShareMods`, and `ClientModsDirectory` from `server.config.json` and rescans the shared client mod catalog without restarting the server.
- `plugins` — lists loaded `.NET 10` server plugins, active/suspended state, and fault counts.
- `drain [on|off]` — blocks new client connections (`on`, default) or cancels drain (`off`); while draining, standalone `SailwindCoop.Server` automatically writes a final checkpoint and exits cleanly once 0 peers remain connected.
- `stop` / `quit` / `exit` — drains connections, writes a final checkpoint, and exits cleanly (`Ctrl+C` / `SIGINT`, `SIGTERM`, and `SIGHUP` trigger the same graceful shutdown).

Authorized operators can invoke `status`, `players`/`list`, `save`, `pause`, `kick`, `reset-player`, `ban`, `unban`, `whitelist`, `modapi`, `reload-mods`, `plugins`, `drain`, and `stop` (which enables drain mode remotely) via `WorldAdminEnvelope` (`MsgType 255`) — including through the in-game **F8 -> SERVER ADMIN** card — using either an operator keypair in `AdminIds` or `AdminToken`; privilege-escalating `op`, `deop`, and owner promotion (`ImportOwner`) require an operator identity in `AdminIds` (or the local server console), never `AdminToken` alone.

## Server Plugins (.NET 10)

Optional server-side `.NET 10` plugins extend `SailwindCoop.Server` without modifying client builds:

- Set `"EnableServerPlugins": true` in `server.config.json` and drop compiled `.NET 10` plugin `.dll`s into `server_plugins/` (configured via `ServerPluginsDirectory`).
- Plugins implement `SailwindCoop.WorldServer.ISailwindServerPlugin` with `TargetServerPluginApiVersion => 3` (host accepts `1..3`, referencing `SailwindCoop.Server.dll` and `LiteNetLib.dll` with `<Private>false</Private>`).
- `ServerPluginLoader` (`Server/Plugins/ServerPluginLoader.cs`) loads each `.dll` inside a collectible `AssemblyLoadContext` (`PluginLoadContext`), strictly enforcing path confinement under the server/config root (rejecting `..` traversal, UNC paths, outside rooted paths, and symlink/reparse directory segments).
- Fault isolation in `ServerPluginHost` enforces a circuit breaker (`> 50` unhandled exceptions within `5 s` suspends the offending plugin and unregisters its endpoints without stopping the server).
- See [`docs/MOD_API_GUIDE.md`](../docs/MOD_API_GUIDE.md) for the full `ISailwindServerContext` API, economy/item/state/relay guard hooks, and cookbook recipes.

## Companion Web Panel (`sailwind-server-panel`)

For browser-based setup, live SSE console/status telemetry, drag-and-drop `slot*.save` preview/import with Trash recovery, scheduled backups, mod capability policies, and release updates, use the separate **.NET 10** web companion project **`sailwind-server-panel`**.

## Using an Existing Save (`Export World Pack`)

1. Load a trusted local copy of the vanilla save in Sailwind with SailwindCoop installed. Press **F8 -> Settings -> Export World Pack** (under **DIAGNOSTICS**).
2. Use the exact path reported by F8. The first export normally uses `BepInEx/WorldServerPack`; if that name already exists, the verified export uses a new `WorldServerPack-<timestamp>-<suffix>` directory without replacing the old pack. It contains `server.config.json`, `template.save`, and generation 1.
3. Keep the pack private. Transfer it as a unit into a new, empty server world directory while the server is stopped. Do not copy it over an existing directory or merge checkpoint pointers, generations, or the operation log. Start with `--world <new-directory>` (or point `WorldDirectory` in the selected config at the new directory), after reviewing `PublicEndpoint`, `Port`, `Passcode`, and `AdminIds`.
4. To restore the imported owner's private profile, wallet and belt, set `ImportOwnerPlayerId` in `server.config.json` to that player's verified UUID before the owner first joins. A trusted operator can obtain it from `players` / `list` while the intended owner is connected with the same client profile; it is the `PlayerId` column, not a Steam ID or display name. Leave it unset if you cannot verify it: an ordinary guest does not claim the pending data, wallet, boats or houses. Personal balances are not credited to a shared crew treasury. Personal missions stay pending in `single_crew`; conflicting slots are not overwritten.

## Server & World Directory Layout

By default (or when `--config <file>` is passed), `server.config.json`, `logs/` (`server.log`, `server.prev.log`, and `server.status.json`), and `server_plugins/` reside next to the server executable / launcher (or config file), while `WorldDirectory` (default `"world"`) stores the world data. When `--world <dir>` is passed without `--config`, `server.config.json`, `logs/`, and `server_plugins/` live inside `<world>/` (matching Docker).

- `server.config.json` — written via atomic `.tmp` swap (`AtomicSaveFile.Write`, rotating `.bak` fallback on replace).
- `logs/server.log`, `logs/server.prev.log`, `logs/server.status.json` — rotated logs and periodic atomic JSON status telemetry.
- `server_plugins/` — optional `.NET 10` `ISailwindServerPlugin` DLLs (when `EnableServerPlugins` is `true`).

Inside `WorldDirectory`:

- `world.lock` — single-process lock (`FileShare.Read`, writing `pid=<pid>;utc=<timestamp>`) preventing two server instances from corrupting the same world while remaining readable for diagnostics.
- `template.save` (or `template.pro6.save` after the profile-format upgrade): neutral or imported world template sent on client cache miss. Never rename or copy one over the other.
- `operations/*.journal` — binary write-ahead log for durable economy/world operations.
- `current.manifest` / `previous.manifest` — atomic checkpoint manifest pointers.
- `generations/<NNNNNN>/` — full checkpoint generation directories containing:
  - `manifest.json` (generation metadata and SHA-256 digests)
  - `world-state.bin`
  - `profiles.bin`
  - `markets.bin`
  - `sidecars/sidecars.pack` and individual `<key>.bin` sidecar files (`world_spawn`, `modapi:v1`, mod compat sidecars)

**Server-authoritative hot springs (Sailwind 1.0.4).** Enable `NativeOnsenPurchases` in the server configuration and restart. All players must use the matching Co-op client and the verified 1.0.4 island assets before joining. The surveyed native entrance costs 260 Emerald-region coins. The server records the single debit and opening together, using the payer's active personal wallet or crew treasury, and sends the opening to every client. An already-open entrance, including one in a legacy world, is free to enter. The original safety exit can still open locally without registering a server purchase. Classic co-op and Dedicated worlds without this setting keep the legacy behavior.

The server audit retains the original payer, transaction, wallet, and native price. A missing client confirmation is not proof of failure; reconnecting refreshes the authoritative balance and door state. Native expense feedback is shown only to the currently waiting payer. A disconnect or crash before confirmation can omit that local expense entry; the server's committed audit and wallet still survive. Before downgrading, stop normally with the updated server and keep a complete world backup. An older binary refuses a journal that still needs to replay an onsen payment; after a clean checkpoint the opened entrance and debited balance are stored in the legacy-compatible world format.

**Mission-profile upgrades and rollback.** Before preparing PRO6, a server or writable offline admin command holds the world lock and replays the checkpoint and WAL in memory without touching the original journal. It then prepares a stopped-world copy in a sibling named `<world>.before-pro6-*-v2`, before repairing the live WAL or switching the template name. The copy preserves the original WAL, both checkpoint pointers, `plugin_data`, catalogs and custom files. It omits only the root `backups` archive directory, the live lock and replacement marker, and specific runtime files. It omits `server.log`, `server.prev.log`, and `server.status.json` from the root `logs` directory and from `logs` beside the selected configuration if that directory is inside the world. The offline panel's `logs/panel-rpc` mailbox beside that configuration is filtered only when it is inside the world: only files named with a 32-digit hexadecimal request ID followed by `.req.json`, `.res.json`, or `.tmp` are omitted. Directories with those names, other files, and lookalike names outside the selected mailbox are kept. Keep operational ZIPs and logs separately if you need them. The configured JSON and its backup are also saved when outside the copied tree. If that configuration is inside an excluded path, only the explicitly selected JSON and its backup are captured; the server will not follow a link at the excluded path. Allow free space comparable to the world state beside the world. Read-only inspection does none of these writes.

The initial adoption image is preserved rather than copied again at every PRO5 restart. Ordinary WAL entries such as wallet changes can be replayed without staging another copy if the world still does not require PRO6. When the loaded checkpoint or replayed state requires the new format, cutover needs an image matching the durable inputs. Repeated attempts reuse that image despite changes to operational ZIPs, runtime logs, or panel messages. An absent service directory and one containing only excluded runtime files are equivalent for retries. Each new image keeps the selected directories and their modes as captured; mode changes still count when the directory exists in both the world and the image. Directories with operator files or other subdirectories count as durable. Earlier v2 images keep their original contents and full checksums. A failed stage is cleaned where possible and cannot build up multiple staging directories. If both retained cutover slots contain different verified images, move one safely aside before retrying a changed world.

The server log names the rollback folder. `COMPLETE.txt` records the snapshot UTC time, checkpoint and replay watermarks, and inventory checksum. It is not necessarily from the moment you first accepted a mission. A `.partial` or `.partial-*` directory is not a recovery image. On Linux the new copies preserve and verify ordinary permission bits, not ownership, ACLs or privileged execution bits. Before restoring an earlier byte-only image, check its permissions, especially on server configuration files. To roll back, **stop all hosts**, keep the current world separately, restore the complete `world/` into a clean directory, restore the matching external configuration with restrictive permissions, and use the matching binary and plugins. Progress after that backup is not included. An image taken from a world that already used PRO6 is not a PRO5 downgrade. Never mix a previous manifest, template or WAL from different images.

### Authoritative water refills

New standalone WST8 worlds require atomic native refills and scoped vessel authority.
A refill saves both quantities in one journal operation before confirmation. The
adapter covers the three vanilla kettles and two vanilla soup pots verified for
Sailwind 1.0.4. Kettle heat is transient; it is not part of the stored water volume.

For an existing world that previously opted in, retain its existing
`AtomicNativeWater` and `RequireScopedAuthorityV1` settings. A legacy layout without
the native-water feature may lose a whole uncheckpointed refill on abrupt shutdown;
it does not adopt the new layout by editing a config or starting a newer binary.
