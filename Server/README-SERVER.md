# SailwindCoop Dedicated WorldServer (`SailwindCoop.Server`)

`SailwindCoop.Server` is the standalone, headless **.NET 10** authoritative server for SailwindCoop (`SailwindCoop.WorldServer`). It requires **no Unity runtime, no GPU, and no Sailwind game install**, persists world state with a crash-safe write-ahead log (`WAL`) and generational checkpoints, and coordinates multi-ship **Bubble Authority** so crews can sail independently across different archipelagos.

Both the **Full** and **Thunderstore** client editions use the same wire protocol and can play together on the same dedicated server.

## Requirements

- **.NET 10.0 Runtime** (unless using a `-SelfContained` server archive or Docker)
- **UDP port `7777`** forwarded/allowed in your firewall (configurable via `Port` or `--port`)
- Sailwind **1.0.7** and matching SailwindCoop Dedicated server and client builds. SailwindCoop 0.22.0 uses protocol 164. Update the server and all clients together. The current world profile is mandatory; matching version labels alone are not sufficient.

## Changes in 0.22.0

See the [player-facing changelog](../CHANGELOG.md#0220---2027-01-02). Back up your world before updating; not every scenario has final in-game acceptance.

- Port cargo carts are individual per player, independently of crew ownership. Existing clearly owned cart contents migrate to their owner's cart; unowned legacy contents remain accessible until withdrawn. With protected-item policy, players cannot put someone else's protected cargo in their private cart.
- Owners can enable all-night shops and shipyards and configure respawning of one-time world items. See the settings and console commands below. Ordinary forage continues to use its existing respawn behavior.
- Full-edition clients support compressed, pipelined and parallel mod transfers and can reuse matching local files. Thunderstore clients continue to install mods separately.
- Standard-market mission boards use authoritative shared-world prices without changing the player's private price book.
- Required item catalogs must agree on the installed item content, not just mod names and versions. Do not remove required item mods from an existing world without a backup. Unknown saved items may be hidden pending catalog registration or placed in recoverable admin trash according to the policy below.

## Teams and ownership

Players start independently and can form crews in **Teams**. Leaders choose Open (default), ByRequest or InviteOnly. Joining drops the applicant's solo missions and associated cargo at admission.

Invitations can be accepted by solo players and expire after three minutes. A solo sailor who sends an invitation remains solo until another player accepts it. The founder keeps their mission journal and the associated cargo becomes shared.

Set `"LockVesselsToCrew": true` to restrict the controls and mooring lines of assigned boats to their crew. A personal owner can further restrict their boat via **Private controls** in Teams and reopen it via **Share controls**.

Set `"PassOutRecoverToPort": false` (default) to wake players who pass out from thirst, hunger, scurvy, or malnutrition right on their boat (with a survival needs floor and a reduced personal fee, half of vanilla recovery). Set `"PassOutRecoverToPort": true` for vanilla-style port recovery on pass-out (with the boat when alone aboard, or player-only on the pier when other players are aboard). Operators can also toggle this live with `passout boat` or `passout port`.

On startup, a boat assigned to a deleted crew returns to the current crew of its recorded personal owner, when that player still belongs to a valid crew. Assignments to existing crews and unassigned boats keep their current status.

Set `ItemOwnershipPolicy` in `server.config.json` before startup.

| Value | Picking up, using, or carrying another player's cargo | Selling it |
| --- | --- | --- |
| `CoopProtected` (default) | Allowed | Blocked |
| `StrictPersonal` (compatibility alias) | Allowed | Blocked |
| `Open` | Allowed | Allowed |

Normal item interactions require the item to be available, not in somebody else's hand or belt. Putting a tracked item into a free slot of your belt does not change its market owner. The delivery contract and reward-recipient rules for mission goods are unchanged. Existing goods without ownership metadata load as public. New purchases follow the paying wallet.

### Shared chart marks

Shared marks on public paper charts placed directly on deck are part of the Dedicated world format. All clients must support this format on Sailwind 1.0.7. Use a generated or explicit UUID as `WorldId`; use `WorldName` for the display name.

Hold a native chart, choose **Make held item public** in Teams, and place it directly on your boat's deck. Once the crew can see the chart, draw or erase as usual. The server confirms edits before sharing them. Confirmed public marks follow that chart after rescue or transfer to another public deck. Removing the last mark saves an empty chart. A private, held, nested, shore or modded chart is **not** shared by this feature. Private edits do not replace an existing server document. Cursor previews on eligible charts are transient and aren't saved.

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

The server itself does not run as root. The container starts as root only to give the files in `/world`
to the account that runs the server, so worlds made by older images keep working. That account is `app`
(uid 1654), or the owner of the folder you mount at `/world`. With `--user` or `user:` in Compose this step
is skipped, and that user needs write access to `/world`. If the log warns that the server runs as root,
the mounted folder is not writable for that account: give the folder to an ordinary user.

Run an ephemeral smoke check inside Docker:

```sh
docker run --rm sailwindcoop-server --world /world --smoke-boot
```

For a new Compose deployment, build the local image above, then use
`docker compose -f Server/docker-compose.yml up -d` from the repository root.
The template uses a new named volume, `/world/server.config.json`, and `/world/world`
for checkpoints. Use a new volume for the current format; do not overwrite an older world volume.
Adjust the UDP mapping if you change the server port. With Steam Friend Join enabled,
set `PublicEndpoint` to a reachable hostname or IP and configure UDP forwarding manually.
No ports are opened automatically on the router.

For systemd, install the self-contained Linux build under `/opt/sailwind-server`,
mark `SailwindCoop.Server` executable and create a dedicated unprivileged user and
group named `sailwind`. Copy `sailwind-server.service` to `/etc/systemd/system/`.
After reviewing paths and access, use `systemctl daemon-reload` and
`systemctl enable --now sailwind-server.service`. Configuration, logs, the world
and the server's private key `server_identity.key` live under `/var/lib/sailwind-server`. The service accepts SIGTERM for a clean shutdown.

Because `Server/Dockerfile` sets `CMD ["--world", "/world"]` without `--config`, `/world/server.config.json`, `/world/server_identity.key`, `/world/logs/` (`server.log`, `server.prev.log`, `server.status.json`), and `/world/server_plugins/` all reside inside `/world` and persist in the mounted `-v sailwind_world:/world` volume.

## Updating an Existing Server

1. Stop the service and back up the whole world (including `plugin_data/`), active config, plugins,
   and matching server installation.
2. Install the new binaries and client together. Use a new empty world directory unless your
   current checkpoint was created with the complete matching Dedicated profile.
3. Smoke-boot the package in a disposable directory before changing the service. Start it with the
   intended config and verify the server log and join address.

The playable format is **WST8** with one fixed profile: scoped vessel authority, public deck chart
saves, water transfers, hand payments, and complete native consumption. These are always active
for a fresh world and cannot be changed by adding old config flags. The server refuses old or
experimental layouts before opening their journal; no automatic migration or replacement takes
place. An old world remains on disk and still needs its previous matching build.

A player consuming a supported vanilla soup, elixir or mushroom receives the effect only after a
server confirmation. A lost reply does not eat/drink twice. Special visuals follow the vanilla
session lifetime; a restart does not play them again. Experimental warehouse, physical-shelf,
shipyard, cargo and hot-spring checkout switches do not select separate gameplay modes in this
Dedicated profile. These mechanics use the supported normal path; no claim is made here that their
checkout is crash-atomic.

For a local Linux package build on Windows, run `Tools/pack-server.ps1` under **PowerShell 7.4+**.
Choose `-Runtime linux-x64` or `-Runtime linux-arm64` with `-SelfContained -Format TarGz`. Linux still
needs the system ICU libraries for globalization.

## World Creation

`SailwindCoop.Server` creates or loads its world directly from the `server.config.json` sitting next to the executable / `start-server` launcher (similar to Valheim / Minecraft server folders):

1. **Create a brand-new world automatically (1 click):**
   Leave `ImportSave` empty and keep `WorldDirectory` (default `"world"`) pointing to a new/empty folder. On first startup the server creates a ready-to-play Sailwind world in bright morning daylight (`Day 1, 10:00`) with an owned starter ship moored right at the regional starter dock:
   - `"StartRegion": "alankh"` (`0`, default): Gold Rock City starter dock + **Dhow** (`sceneIndex = 10`)
   - `"StartRegion": "emerald"` (`1`): Dragon Cliffs starter dock + **Kakham** (`sceneIndex = 80`)
   - `"StartRegion": "aestrin"` (`2`): Fort Aestrin starter dock + **Cog** (`sceneIndex = 40`)
2. **Create a new Dedicated world from a trusted solo save:**
   Use the web panel's **Import & Start Server** button, or start the server once with `--import-save <file>` and a new, empty world directory. See [Using an Existing Save](#using-an-existing-save). An existing world is never replaced, and the save file itself is not changed.

### Rolling back a server update

Before upgrading, stop the server and back up the **complete world directory**,
including WAL segments, plugin_data, and any server config or provider profiles
stored outside the world. Keep the matching server and plugin binaries.

Do not start an older binary against storage written by the newer version. A
matching format label does not guarantee replay compatibility: older binaries can
skip WAL operation kinds they do not recognize. To roll back, first stop the
newer server, then restore the complete **pre-upgrade** backup into a separate
directory and run the matching release against that copy. Changes after the
backup are not merged. A clean stop and new checkpoint are not a downgrade
procedure for newly added economy features. With negotiated Economy Overhaul
global traders, each accepted paired fleet and market observation is flushed to
the WAL before the server publishes it. Keep the matching executable for crash
recovery; older releases cannot replay this operation.

The first finished or staked Deck Dice game marks the world as one with match
history. Server builds before 0.20.0 refuse to open such a world, and the mark
cannot be removed. Only a backup taken before that game works with them.

### Offline copy for Sailwind 1.0.3 and 1.0.6+ (experimental)

The client can create a separate save on the verified Sailwind 1.0.3 build and on any Sailwind 1.0.6+ build
whose native save/rig IL and `level24` port/dock/hull scene pass structural contract verification.
On 1.0.6+, the writer and its checks have been verified offline; loading the resulting copy in
the game is still pending live acceptance. Keep the original world and try the result in an unused
Solo slot before relying on it. No game slot is changed by the copy action.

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
not a WST migration and does not repair old records.
Always keep the full stopped world, plugin data, configuration and game slots.

## How Players Join (No F8 Required)

- **Local network / VPN:** Open **Co-op** on Sailwind's title screen. The server appears automatically as `[Server] <WorldName> 0/16` via UDP `LanBeacon` discovery — click once to join.
- **Remote Internet / VPS (3D Co-op Scroll or F8):** enter the server public IP or hostname, with a UDP port if needed. Bracketed IPv6 and `srv:<endpoint>` are supported. This connects directly to the Dedicated server, then prompts for its passcode if configured. A saved bookmark can show the server status on later launches.
- **Public list:** the **Co-op** page also shows the servers named in
  [`servers.txt`](https://github.com/pander33/SailwindCoop/blob/main/servers.txt) on the repository's `main` branch, while they answer on their UDP
  port. The mod's author maintains that list; running a server does not add it.
- **1-Click via Steam Friends:** Set `PublicEndpoint` to your public hostname/IP and keep `AllowSteamFriendJoin` set to `true`. Once one player is connected, they broadcast `+sailwind_coop_join srv:<PublicEndpoint>:<Port>` in Steam Rich Presence so Steam friends see `[Server] <FriendName>` in **Co-op** (and **Join Game** in Steam) and join in one click without typing an IP.
- **Invite via Steam:** With the same `PublicEndpoint` and `AllowSteamFriendJoin` settings, any player connected directly to the dedicated server can open **Esc -> Co-op -> Invite via Steam** or **F8 -> Invite via Steam**. Choose a friend, check their Steam ID, then press **Send invite**. They need not be playing Sailwind yet. The invite includes the public server address, never its password. Steam accepting the request does not confirm delivery.
  Start Sailwind from your Steam library. If Steam was unavailable, use **Refresh friends** to retry. If your friend already has the game open, ask them to open **Co-op** once to initialize Steam before accepting. They still need a compatible mod and must enter the server password if required.

## CLI Arguments

Flags defined in `Server/Program.cs`:

| Argument | Description |
|---|---|
| `--config <file>` | Path to `server.config.json` (default: `server.config.json` next to `SailwindCoop.Server`). Resolves `WorldDirectory` relative to the config file unless `--world` is also passed. |
| `--world <dir>` | Override the world directory directly (when passed without `--config`, loads/creates `<world>/server.config.json`, matching Docker and legacy CLI scripts). |
| `--import-save <file>` | Create a new world from a copy of a vanilla `slot*.save`. Refused if the world directory already holds a world. |
| `--world <dir> --export-transfer <new-file.json> --world-only` | Read a stopped world or complete immutable backup and publish a partial world-only JSON handoff. Pass `--config <file>` if the effective configuration is outside the chosen world. Not a playable save. |
| `--world <dir> --export-transfer <new-file.json> --owner-copy <UUID>` | Private offline JSON handoff for a verified solo owner. The experimental old native save writer is not part of current Dedicated gameplay. |
| `--region <name>` | Starting region when creating a new world: `alankh` (`0`, default), `emerald` (`1`), or `aestrin` (`2`). |
| `--name <worldName>` | Override `WorldName` shown in the in-game server list and bookmarks. |
| `--passcode <code>` | Set or override `Passcode` (`""` disables passcode protection). |
| `--port <udpPort>` | Override `Port` (`0..65535`). |
| `--bind <ip>` | Override `BindAddress` (e.g. `0.0.0.0` or a specific interface IP). |
| `--max-clients <n>` | Override `MaxClients` (`1..250`). |
| `--inspect-save <file>` | Parse and print summary metadata (day, time, player pose, boats, item count) of a vanilla `slot*.save` file and exit (`0` valid / `2` missing / `3` invalid). |
| `--inspect-save-json <file>` | Inspect a vanilla `slot*.save` and emit a single-line JSON preview (`day`, `timeOfDay`, objects/items, owned boats), then exit (`0` valid / `2` missing / `3` invalid). |
| `--inspect-world-json <worldDir>` | Inspect an existing world directory offline and emit a single-line JSON summary. |
| `--reset-player <playerId\|pubKeyHex>` | Offline equivalent of `reset-player` for a stopped world directory. |
| `--restore-backup <archive.zip> --world <new-directory>` | Verify and restore a backup ZIP into a new, non-existent world directory without starting the server. |
| `--admin-lab <parentDir> --owner <uuid> --port <udpPort> [--guest <uuid>]...` | Create and launch an isolated localhost-only Private Admin Workbench LAB world (see [Private Admin Workbench LAB](#private-admin-workbench-lab)). |
| `--world-pack --help` | Print options for offline local stopped-world pack transfer. |
| `--check-port-override <file> [--json] [--require-no-retained-berths]` | Validate a `port-berths.override.json` file offline without opening a world or listening on UDP. |
| `--status-file <file>` | Write periodic atomic live JSON telemetry snapshots (default `logs/server.status.json`). |
| `--smoke-boot` | Bind an ephemeral UDP port (`0`), step 5 server ticks, print `status`, write a checkpoint via `DrainAndSave()`, and exit `0`. |
| `--no-pause` | Disable the error-pause prompt when launching `SailwindCoop.Server.exe` directly on Windows. |
| `--help`, `-h` | Print CLI usage and interactive console commands, then exit `0`. |

> **Note:** Runtime CLI overrides (`--port`, `--passcode`, `--name`, `--bind`, `--max-clients`, `--region`) apply in memory for that run only and do not overwrite `server.config.json` on disk; only administrative mutations (`op`/`deop`, `ban`/`unban`, `whitelist`, `WorldId`) update `server.config.json`. Existing corrupt checkpoints or missing explicit `--import-save`/`ImportSave` paths fail closed instead of overwriting world data.

## Private Admin Workbench LAB

The standalone server can create a **new disposable test world** for local testing.
Select an existing private parent directory outside the game installation, live
world directories and previous LABs. Supply the verified player UUID of the
operator and, optionally, up to seven ordinary guest UUIDs:

```powershell
SailwindCoop.Server.exe --admin-lab "D:\SailwindLabs" --owner <player-uuid> --port 17782 --guest <guest-uuid>
```

This exclusive launch mode creates a unique child directory, a new world and
a dedicated server identity. It binds **127.0.0.1 only**, disables discovery,
Steam friend advertisement, server plugins and server mod sharing, and admits
only the listed identities. It never imports a Solo slot, existing save or
backup. LAB genesis carries a separate required durable layout feature. Ordinary Dedicated or
Embedded startup, backup, restore, portable export and World Pack transfer refuse it,
even if the loose marker disappears. Older readers cannot open the required feature.
Make a fresh LAB for another run. A copied marker or a config flag cannot grant LAB rights.
The original signed allowlist and operator are immutable; proof drift drains the private server.
Ban/unban and other admission-list changes are refused in LAB, including in the console.
Kick remains session-only: an invited player can rejoin. Create a fresh LAB to change admissions.
Stopping leaves the test directory for manual inspection; nothing is
automatically deleted or copied back. Embedded currently has no verified LAB
launcher; it retains only the normal LIVE actions.

Operators (`AdminIds`) can create items in ordinary worlds as well, in the game's **Administration ->
Items & objects -> Spawn catalog**. Stand on a deck or on shore near a port and use **Preview near me**.
The server checks other items at the place, but not terrain or walls. An entry marked **[View]** cannot
be created; the entry names the reason. A world keeps a receipt for each creation, up to 4,096.

In the native Co-op **Admin tools** menu, World conditions previews pause,
resume and forward calendar changes; the calendar must be paused, and calendar
changes follow normal checkpoint rules (not an automatic backup or physics
step). A native storm request is available only with an active compatible
bubble leader and the world clock running. The server verifies the selected
scope and sends it to the leader; **requested does not mean applied**. There
is no client acknowledgement to the server. Wind/wave overrides and physics
single-step are not supported.

Diagnostics provides a bounded aggregate server sample on request, up to
sixteen run-local predefined marks, and an explicitly copied redacted report
(no names, endpoints, private messages, user state or raw logs). Zero timing
samples means unavailable, not zero lag. Dedicated LAB recipes expose only
fixed pause/resume, mark and pause-state assertion steps. A failed step stops
the remaining sequence and reports completed steps; no automatic rollback,
arbitrary script evaluation, object spawning or reset is part of these recipes.
## Backups and recovery

On a new installation, an hourly timer runs even when the game clock is paused.
Type `backup` at the local console to take a backup immediately, or `save` for a checkpoint only.
The server writes a fresh checkpoint on the host loop, then compresses and verifies that
generation in the background. Wait for `Backup complete` before copying a ZIP.
Files are stored in `<WorldDirectory>/backups/world-YYYYMMDD-HHmm.zip` (UTC;
another backup in the same minute adds the generation number). Rotation only targets
archives marked for this world after a new backup is published. An ordinary saved checkpoint can
exceed the ZIP restore limit of 128 MiB per uncompressed component. In that case the checkpoint
stays in the world directory; the server logs the oversized entry, publishes no ZIP and keeps the
previous recovery points. Historical AtomicIntent archives also require space for one more
checkpoint sidecar and one lineage ancestor; the server refuses a backup at either exhausted
limit rather than rotating the last recoverable archive.

Each ZIP contains the template, current manifest and a single complete checkpoint,
including player profiles, receipts, markets and packed sidecars. Pinned world content,
cargo market and carrier fee catalogs are included and checked against the world's hashes.
For older archives, restore the exact original catalogs separately. Keep archives private.
Server settings, plugins, logs, `server_identity.key` and the active WAL are **not** included.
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

By default, the server charges the Gold Lion price from its built-in catalog, taken from the
Sailwind 1.0.3 sellers (for example: Dhow 42, Sanbuq 75, house #201 300). The server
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
| `PauseWhenEmpty` | bool | `true` for new configs | Pause game time with no players in `Playing`. Older configs without this key keep `false`. |
| `MissionTimerMode` | string | `"WorldTime"` | Mission deadline clock mode: `"WorldTime"` (advances with world time), `"CrewOnlineTime"` (advances only while the crew is online), or `"NoDeadline"` (disables mission expiry). |
| `BackupIntervalMinutes` | int | `60` for new configs | Standalone server uptime between backups. `0` disables the timer (also the default for older configs without this key). |
| `BackupKeepCount` | int | `24` | Recovery points retained per world, minimum 1. Includes manual backups. Before pruning older archives, the server verifies the retained replacements' checkpoint contents and checksums. Unreadable or damaged archives may be left for manual inspection without counting toward the limit. |
| `CrewMode` | string | `"solo_teams"` | `"solo_teams"` (players start solo and can create/join teams) or `"single_crew"` (all players share one crew). |
| `SharedCrewWalletDefault` | bool | `false` | When `true`, puts the world in single-crew shared-wallet mode (mirrors `CrewMode = "single_crew"`). |
| `SpawnPolicy` | string | `"player_choice"` | `"player_choice"` (new players choose their starting port) or `"server_region"` (new players spawn in `StartRegion`). |
| `AllowCrewVesselTeleport` | bool | `true` | Allows crew members to teleport to their crew's vessel. |
| `LockVesselsToCrew` | bool | `false` | Restricts controls and mooring lines of assigned boats to their owning crew (owners can also toggle **Private controls** / **Share controls** in Teams). |
| `PassOutRecoverToPort` | bool | `false` | When `false` (default), passing out from needs on a non-sunk boat wakes the player in place on deck (survival needs floor, half recovery fee). Set `true` for vanilla-style port recovery on pass-out. |
| `ShopsOpenAtNight` | bool | `false` | When `false` (default), shops and shipyards close from 18:00 to 07:00 local solar time, as in vanilla. Set `true` to keep them open all night for every player. Prices, stock and restocking do not change. |
| `SecretItemRespawnDays` | int | `100` | In-game days before collected one-time world items respawn; `0` keeps the vanilla permanent pickup behavior. |
| `ItemOwnershipPolicy` | string | `"CoopProtected"` | Sale/ownership rule for personal cargo: `"CoopProtected"` (default; others may carry/unload, only owner can sell), `"StrictPersonal"` (compat alias), or `"Open"`. |
| `AllowSteamFriendJoin` | bool | `true` | Allows connected players to advertise the server's `PublicEndpoint:Port` to Steam friends for 1-click joining. |
| `AdminIds` | string[] | `[]` | Operator `PlayerId` GUIDs (with or without hyphens) or 64-char hex public keys. Updated automatically by `op` / `deop`. |
| `AdminWorkbenchObserverIds` | string[] | `[]` | Optional read-only Admin Workbench observer identities (`PlayerId` GUIDs or public keys). |
| `AdminWorkbenchTesterIds` | string[] | `[]` | Optional Admin Workbench tester identities (`PlayerId` GUIDs or public keys) for LAB actions. |
| `WhitelistIds` | string[] | `[]` | Optional allowlist of `PlayerId` GUIDs or public key hex strings (empty allows all valid clients). Updated by `whitelist add` / `remove`. |
| `BlacklistIds` | string[] | `[]` | Banned `PlayerId` GUIDs or 64-char hex public keys. Updated by `ban` / `unban`. A decimal SteamID64 can be evaluated only by a trusted Steam admission path, not by UDP or a friends-list link. |
| `WorldId` | string | Auto-generated GUID (`N`) | Unique world identifier verified during handshake (`HelloExt`). Generated automatically on first launch or adopted from an existing world checkpoint. |

### Optional / Advanced Settings (Omitted Until Customized)

Add any of these to `server.config.json` only if needed; non-default values are preserved automatically when the config is saved:

| Key | Type | Default | Description |
|---|---|---|---|
| `ImportSave` | string | `""` | Legacy import setting. Leave empty; use `--import-save <file>` instead. |
| `ImportOwnerPlayerId` | string | `""` | Verified `PlayerId` UUID allowed to claim the private imported profile, wallet, belt and vessels on first spawn. |
| `AllowOldCharacters` | bool | `true` | Allows a guest to bring their character from a 0.14.x `coop_profile.dat` once on their first spawn in this world. Omitting the key means `true`. Set to `false` to disallow old characters (amounts come from the player's PC). |
| `StoreIdleStarterBoatAfterDays` | int | `7` | Days of owner inactivity before an untouched starter boat still at its starter harbour is moved to storage (`0` disables). |
| `AllowAllOnlineSleepFastForward` | bool | `true` | Enables shared time fast-forward when every eligible online player is asleep. |
| `AdminToken` | string | `""` | Optional shared secret token for remote `WorldAdminEnvelope` commands (`token:<AdminToken>\n<command>`). |
| `RequireVerifiedSteamIdentity` | bool | `false` | Reserved for hosts with an integrated trusted Steam verification provider. Stock Dedicated does not have one and refuses to start if this is enabled. |
| `RequiredModGuids` | string[] | `[]` | Optional list of BepInEx plugin GUIDs required on joining clients. |
| `OrphanedPrefabPolicy` | string | `Trash` | Hides unavailable items and their contents, including while learning required catalogs. `Warn` keeps the saved rows. `Trash` moves eligible trees to admin Trash once every required catalog has slots or a confirmed empty build. |
| `ConfirmedNonItemMods` | string[] | `[]` | Exact BepInEx `guid@version` pairs you verified never register item prefabs in this configuration. Use the plugin version, which can differ from its Mod API version. Pin the same version in `RequiredModGuids` to enforce it. A wrong declaration can quarantine items before late registration. Remove the declaration, reload the config, let the correct catalog register and restore the items from admin Trash. Recovery is manual. The built-in audit recognizes Sail Collision Fix `com.nandbrew.sailcollisionfix@1.1.3` only; contradictory catalog or version evidence still takes priority. |
| `PinFirstClientMods` | bool | `false` | When `true` and `RequiredModGuids` is empty, records the first joining client's mod list as the world's required mod set. |
| `AutoRequireSharedClientMods` | bool | `false` | When `true`, a joining client must have every mod from the shared client mod catalog that affects the shared world, in the same version. Local-only mods are not required. |
| `EnforceSimulationConfigs` | bool | `false` | When `true`, a client whose shared-world mod settings differ from the files in `ClientConfigsDirectory` cannot join. When `false`, the player only sees a warning. |
| `ClientConfigsDirectory` | string | `""` | Folder with the BepInEx `.cfg` files of client mods, used to compare settings at join. It must be inside the server/config root. When empty, `client_configs` next to `server.config.json` is used, then `client_configs` in the world folder. |
| `AllowUnsupportedDedicatedMods` | bool | `false` | When `true`, lets in clients with mods that are blocked by default (**Terra Incognita**, **Scrambled Seas**, **Ship Shuffle**). They are not supported: back up the world first. |
| `UnknownModPolicy` | string | `"Allow"` | What happens to a player with a mod the server does not know. `"Allow"`: the player joins and is told which mods are not verified for co-op. `"Ask"`: the player must also confirm before joining. `"Refuse"`: the player cannot join; the message names the mods. See **Unknown mods** below. |
| `ApprovedModGuids` | string[] | `[]` | Plugin GUIDs of mods you have checked yourself. They are never treated as unknown. This does not require anyone to install them. |
| `ShareMods` | bool | `true` | Offers automatic in-game mod downloading (`ModManifest` / `ModFileChunk` on `FileTransferChannel`) to joining **Full** edition clients for mods discovered in `ClientModsDirectory` (Thunderstore clients continue to use mod managers or the web panel's client modpack `.zip`). |
| `ClientModsDirectory` | string | `""` | Optional directory holding client BepInEx mods to offer to **Full** edition clients. When empty (`""`), automatically resolves `<configDir>/client_mods` if populated, otherwise `../mods/installed` when managed by `sailwind-server-panel` (honoring each package's `Enabled` flag), or `<configDir>/client_mods`. |
| `CheckpointIntervalSeconds` | int | `60` | Interval in seconds between periodic world checkpoints (`>= 5` clamped at runtime). |
| `BubbleCheckpointIntervalMs` | int | `1500` | Interval in milliseconds at which bubble leaders send `BubbleCheckpoint` state to the server. |
| `HandoverTimeoutMs` | int | `1500` | Timeout in milliseconds for vessel ownership handovers / leader failover. |
| `CatchUpMaxPendingDeltas` | int | `2048` | Maximum queued delta messages while a joining client is loading its scene before disconnecting that join attempt. |
| `CatchUpMaxLoadSeconds` | int | `30` | Maximum seconds allowed for template transfer and for receiving the world snapshot (`>= 5` clamped at runtime). Scene loading always gets at least 125 seconds, which covers every limit of the client. |
| `TicksPerSecond` | int | `20` | Server simulation loop tick rate (`1..60`). |
| `MaxSeaSleepRate` | float | `16` | Maximum adaptive clock/physics speed during shared sleep at sea (`1..24`; quantized to `1/2/4/6/8/12/16/20/24`). Set `4` to force conservative legacy sea-sleep pacing. |
| `MinSeaSleepRate` | float | `4` | Minimum CPU-pacing floor during shared sleep at sea (`1..MaxSeaSleepRate`). Safety limits (land/vessel proximity, heavy storm, fade-in, handover) can still drop below this floor. |
| `EnableAdaptiveSleepPacing` | bool | `true` | Enables closed-loop CPU pacing from bubble leaders during shared sleep at sea (`false` ignores CPU throttling while still honoring safety/proximity caps). |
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

### Unknown mods

The server receives the names and versions of each player's mods, but it cannot tell what a mod does. A mod counts as unknown when it is not in `MOD_COMPATIBILITY.md`, does not use the Mod API, and is not in `RequiredModGuids`, the mods recorded by `PinFirstClientMods`, your shared client mods or `ApprovedModGuids`. Unknown does not mean broken: most HUD, sound and visual mods are harmless.

- The log has one line for each joining player with unknown mods. `players` and the web panel show them too. When a player sees a different world, check these mods first.
- `Refuse` also stops harmless mods that nobody has checked yet. Known client-only mods (such as `HelmVR`, `UUVR`, `FreeCamera`, `ConfigurationManager`, and local HUD/performance tweaks) are automatically allowed without listing them. Add other mods you trust to `ApprovedModGuids`, then run `reload-mods`. Players on the full edition with `SailwindCoop.Patcher` can also use **Match server mods** to temporarily disable refused extra plugins in memory without editing their mod pack. Players who are already online stay connected.
- `Ask` asks once per server until the player closes the game. It relies on the player's client: a client without this feature joins without the question.
- A misspelled `UnknownModPolicy` counts as `Refuse`, and the log says so.
- The list comes from the player's PC. This setting prevents accidents, not cheating.

### Adding or updating boxed Signal Flares on an existing world

Signal Flares works through `RequiredModGuids` (and `ShareMods` when `AutoRequireSharedClientMods` is enabled) just like every other mod — no separate migration flag is required.
1. Stop the server, back up the world directory if desired, and install the desired compatible Signal Flares release (`1.1.0` or `1.1.1`) in your mod-sharing catalog and on clients.
2. Add `com.pander33.sailwind.signalflares` (or `com.pander33.sailwind.signalflares@1.1.1` to require an exact version) to `RequiredModGuids` in `server.config.json`.
3. Restart the server. On an intact SMC3 baseline, the server automatically synchronizes the Signal Flares pin and checkpoints before accepting players. Both boxed releases (`1.1.0` and `1.1.1`) share schema 2 and the same eight item IDs, so compatible patch releases interoperate seamlessly unless an exact `@version` is pinned in `RequiredModGuids`. If a historical catalog and inventory disagree, startup still fails closed until a matching backup is restored.

## Logs, Console & Remote Admin Commands

The in-game **F8 -> Settings -> DIAGNOSTICS -> Debug** panel requires an operator identity in `AdminIds` and `[Debug] EnableDebugPanel = true` in that player's BepInEx config. `op` and `deop` update this access during play. A shared `AdminToken` only authorizes the supported remote commands below.

Live server events (authentication, player joins/leaves with `NetId`/`Bubble`/`Online`, `[SleepWarp]` speed transitions, rejected connections, and remote admin calls) are printed with timestamps to both stdout and `logs/server.log` (the previous run's log is rotated to `logs/server.prev.log`). The server also writes periodic atomic JSON telemetry snapshots to `logs/server.status.json` (configurable via `--status-file`), including `sleepWarpMode` and `sleepWarpRate`. Why each item disappeared and which player simulated each ship is kept in `logs/world-diagnostics/<world id>.jsonl` (up to 4 MB plus one `.prev` copy).

When running interactively in a terminal (`!Console.IsInputRedirected`), type any of the following commands at stdin:

- `help` / `?` — lists available console commands.
- `players` / `list` — shows online count and each connected player's `NetId`, name, stage, `Bubble` (`*` on leader), `Boat`, ping, and `PlayerId`.
- `status` — prints `WorldId`, `Tick`, `Day`, `Peers`, `Playing`, `Bubbles`, `OpId`, `Gen`, and `Paused` (or `status --json` / `panel-snapshot` for single-line structured JSON telemetry).
- `save` — immediately writes a checkpoint generation.
- `backup` — writes a fresh checkpoint and queues a verified ZIP (local standalone console only).
- `pause [on|off]` — toggles or sets global world pause and broadcasts `PauseState` to connected players.
- `passout [boat|port]` — inspects or switches needs pass-out mode live (`boat` = wake on deck, `port` = vanilla port recovery) and broadcasts the setting to connected players.
- `nightshops [on|off]` — inspects or switches `ShopsOpenAtNight` live (`on` = shops and shipyards stay open all night, `off` = vanilla hours) and broadcasts the setting to connected players.
- `secretrespawn [days|off]` — inspects or switches the respawn interval for one-time world items.
- `kick <netId|playerName>` — disconnects the matching online player.
- `reset-player <netId|playerName|playerId|pubKeyHex>` (alias `resetplayer`) — evicts any matching online session, deletes the player's server profile, personal belt/child items, solo crew/contracts, and all personal and disbanded-crew vessels including starter boats, clones, stored and trashed vessels and their cargo. Surviving crews keep their fleets. Quarantine, active rentals and occupied vessels can block reset before disconnection. A successful reset prunes orphaned `ModApi` player/vessel/item state, and allows the same keypair to respawn with a fresh region/starter choice.
- `ban <netId|playerId|pubKeyHex>` — adds an online player's `PlayerId` (when given a `NetId`) or explicit identifier to `BlacklistIds`, saves `server.config.json`, and disconnects matching online sessions.
- `unban <playerId|pubKeyHex>` (alias `pardon`) — removes an identifier from `BlacklistIds` and saves `server.config.json`.
- `bans` (alias `banlist`) — prints banned identifiers.
- `op <netId|playerId|pubKeyHex>` / `deop <netId|playerId|pubKeyHex>` / `ops` (alias `admins`) — manages operator `AdminIds` in memory and in `server.config.json`.
- `whitelist [list|add <netId|playerId|pubKeyHex>|remove <netId|playerId|pubKeyHex>]` — manages allowlist `WhitelistIds` in memory and in `server.config.json`, disconnecting non-whitelisted peers.
- `modapi [status|prune <modGuid|0xModId>]` — prints `ModApiStore` / `ModApiRouter` counters (`entries`, `bytes`, dropped packets, rejected streams) or prunes persisted mod state entries for a mod.
- `reload-mods` (alias `mods reload`) — hot-reloads `RequiredModGuids`, `ConfirmedNonItemMods`, `OrphanedPrefabPolicy`, `UnknownModPolicy`, `ApprovedModGuids`, `ShareMods`, and `ClientModsDirectory` from `server.config.json` and rescans the shared client mod catalog without restarting the server.
- `plugins` — lists loaded `.NET 10` server plugins, active/suspended state, and fault counts.
- `drain [on|off]` — blocks new client connections (`on`, default) or cancels drain (`off`); while draining, standalone `SailwindCoop.Server` automatically writes a final checkpoint and exits cleanly once 0 peers remain connected.
- `stop` / `quit` / `exit` — drains connections, writes a final checkpoint, and exits cleanly (`Ctrl+C` / `SIGINT`, `SIGTERM`, and `SIGHUP` trigger the same graceful shutdown).

Authorized operators can invoke `status`, `players`/`list`, `save`, `pause`, `kick`, `reset-player`, `ban`, `unban`, `whitelist`, `modapi`, `reload-mods`, `plugins`, `drain`, and `stop` (which enables drain mode remotely) via `WorldAdminEnvelope` (`MsgType 255`) — including through the in-game **F8 -> Session -> SERVER ADMIN** section (shown directly for identities in `AdminIds`; select **Admin token...** for token access) — using either an operator keypair in `AdminIds` or `AdminToken`; privilege-escalating `op`, `deop`, and owner promotion (`ImportOwner`) require an operator identity in `AdminIds` (or the local server console), never `AdminToken` alone.

## Server Plugins (.NET 10)

Optional server-side `.NET 10` plugins extend `SailwindCoop.Server` without modifying client builds:

- Set `"EnableServerPlugins": true` in `server.config.json` and drop compiled `.NET 10` plugin `.dll`s alongside their `<Plugin>.plugin.json` permission manifests into `server_plugins/` (configured via `ServerPluginsDirectory`).
- New plugins should reference `SailwindCoop.Server.Contracts.dll` (`<Private>false</Private>`) and inherit `ServerPluginBase` (or implement `IServerPlugin`, API v1); legacy `SailwindCoop.WorldServer.ISailwindServerPlugin` v1–v3 assemblies remain supported via the compatibility bridge.
- `ServerPluginLoader` (`Server/Plugins/ServerPluginLoader.cs`) loads each `.dll` inside a collectible `AssemblyLoadContext` (`PluginLoadContext`), strictly enforcing path confinement under the server/config root (rejecting `..` traversal, UNC paths, outside rooted paths, and symlink/reparse directory segments).
- Fault isolation in `ServerPluginHost` enforces a circuit breaker (`> 50` unhandled exceptions within `5 s` suspends the offending plugin and unregisters its endpoints without stopping the server).
- See [`docs/MOD_API_GUIDE.md`](../docs/MOD_API_GUIDE.md) for the full `IPluginContext` API, fail-closed `<Plugin>.plugin.json` manifests, economy/item/state/relay guard hooks, and cookbook recipes.

## Companion Web Panel (`sailwind-server-panel`)

For browser-based setup, live SSE console/status telemetry, world management with Trash recovery, scheduled backups, mod capability policies, attention alerts, ship/mission/item administration, player help tickets, world event history (`logs/world-history/`), and release updates, use the separate **.NET 10** web companion project **`sailwind-server-panel`**. It imports a `slot*.save` with one button.

Under **Players**, the panel shows a card for each player. From it an operator can:

- give or take money. If the crew shares a treasury, the treasury changes. A balance never goes below zero. This works for offline players too;
- give 1 to 10 items. They appear beside the player, on the deck or on land within 300 m of a port. The player must be online and the world not paused;
- move the player (or player and boat together) to a port, or to the pier nearest to another player. Small and medium boats moor at a free surveyed pier berth when available, while large hulls (Ganja, Jong) and full ports anchor safely offshore;
- send a centered notice or warning banner, review in-game player help tickets, and repair, pump out or recover the boat.

The first given item turns on the `AdminWorkbenchV1` feature of the world. Server builds without it cannot open that world afterwards.

The server does not know the items of mods by itself. Each client reports them when it joins, and an item can be given only while everybody online reports the same one. The report is not saved.

## Using an Existing Save

**In the web panel:** open **World & Saves**, choose a found save or drop the file, and the server starts with the new world. The previous world goes to Trash.

**Without the panel:** start the server with `--import-save <file>` and a new, empty world directory. If the save cannot be read, the server stops with an error and creates nothing.

Who receives the ships, houses, money, belt and character of the save:

- the player in `ImportOwnerPlayerId`, if it is set;
- otherwise the first operator from `AdminIds` to join;
- if there are no operators, the first player to join. On a public server, set an operator or a passcode before you start it.

On the first spawn of a new private import, the recipient restores the saved balance without extra starter money. If the import contains ships, the recipient chooses a regional pier and receives the imported fleet without an additional starter boat or starter set. If no ships were imported, the normal starter boat and set remain available. Other new players receive the usual starter options.

Not carried over: hull dirt and paint textures, and the port prices the player had already seen. Exchange rates come from the game of the first player who simulates the market. A save made by the co-op mod itself can be refused if it contains extra copies of a boat.

> **World Pack version compatibility:** Use the same updated Co-op build for transfer, activation and the first start. Checkpoints written by builds with generation creation timestamps include that timestamp in the verified activation fingerprint. An older reader that omits it can refuse a newly activated World Pack while its current checkpoint is still the activation cut, even if the required feature bits otherwise match. Do not downgrade that world in place; update the receiving build or use a pre-transfer backup compatible with the older build. Older manifests without the timestamp retain their original fingerprint when read by the updated build.
### Export World Pack

The same world can also be prepared in the game:

1. Load a trusted local copy of the vanilla save in Sailwind with SailwindCoop installed. Press **F8 -> Settings -> DIAGNOSTICS -> Export World Pack**.
2. Use the exact path reported by F8. The first export normally uses `BepInEx/WorldServerPack`; if that name already exists, the verified export uses a new `WorldServerPack-<timestamp>-<suffix>` directory without replacing the old pack. It contains `server.config.json`, `template.save`, and generation 1.
3. Keep the pack private. Transfer it as a unit into a new, empty server world directory while the server is stopped. Do not copy it over an existing directory or merge checkpoint pointers, generations, or the operation log. Start with `--world <new-directory>` (or point `WorldDirectory` in the selected config at the new directory), after reviewing `PublicEndpoint`, `Port`, `Passcode`, and `AdminIds`.
4. To restore the imported owner's private profile, wallet and belt, set `ImportOwnerPlayerId` in `server.config.json` to that player's verified UUID before the owner first joins. A trusted operator can obtain it from `players` / `list` while the intended owner is connected with the same client profile; it is the `PlayerId` column, not a Steam ID or display name. If it is unset, a new pack follows the same order as above: the first operator, or the first player if there are no operators. Packs exported by older versions wait until it is set. Personal balances are not credited to a shared crew treasury. Conflicting mission slots are not overwritten.

## Server key

Connections are encrypted. On the first start the server creates `server_identity.key` next to
`server.config.json` and prints its public half in the log as `Server key: <64 hex digits>`.
Players' games remember that key and warn when it changes.

- Keep a private copy of the file. World backups do not contain it.
- When you move the server to another machine, move the file with the configuration.
- Never publish or share it: whoever has it can impersonate your server.
- If the file is lost, delete what is left of it and start the server. It creates a new key, and
  every player is asked once whether to trust it. Tell them in advance.
- If the file is damaged, the server does not start and names the file. Restore your copy.
- The folder with `server.config.json` must be writable on the first start.

## Login limits

These limits are always on and have no settings. Connections from the server's own computer are exempt.

- After five wrong passcodes or admin tokens from one address, the server refuses further attempts from it
  for up to ten minutes.
- One address can hold at most four unfinished logins at a time. If many players behind one router join
  together, some may have to try again.

An IPv6 address is counted by its `/64` network.

## Server & World Directory Layout

By default (or when `--config <file>` is passed), `server.config.json`, `logs/` (`server.log`, `server.prev.log`, and `server.status.json`), and `server_plugins/` reside next to the server executable / launcher (or config file), while `WorldDirectory` (default `"world"`) stores the world data. When `--world <dir>` is passed without `--config`, `server.config.json`, `logs/`, and `server_plugins/` live inside `<world>/` (matching Docker).

- `server.config.json` — written via atomic `.tmp` swap (`AtomicSaveFile.Write`, rotating `.bak` fallback on replace).
- `server_identity.key` — the server's permanent private key, see [Server key](#server-key).
- `logs/server.log`, `logs/server.prev.log`, `logs/server.status.json` — rotated server logs and periodic atomic JSON status telemetry.
- `logs/world-history/` — compact history of ordinary ship and player events for the web panel (admin actions are not recorded here).
- `logs/world-diagnostics/<world id>.jsonl` (and `.prev`) — size-limited diagnostics (up to 4 MB plus one older copy) recording why items disappeared, vessel simulation leader changes, and preparation timeouts.
- `server_plugins/` — optional `.NET 10` `ISailwindServerPlugin` DLLs (when `EnableServerPlugins` is `true`).

Inside `WorldDirectory`:

- `world.lock` — single-process lock (writing `pid=<pid>;utc=<timestamp>`) preventing two server instances from corrupting the same world. On Windows it stays readable for diagnostics; on Linux and macOS other .NET programs, including the web panel, see only that the world is in use.
- `template.save` (or `template.pro6.save` after the profile-format upgrade): neutral or imported world template sent on client cache miss. Never rename or copy one over the other.
- `operations/*.journal` — binary write-ahead log for durable economy/world operations.
- `current.manifest` / `previous.manifest` — atomic checkpoint manifest pointers.
- `generations/<NNNNNN>/` — full checkpoint generation directories containing:
  - `manifest.json` (generation metadata and SHA-256 digests)
  - `world-state.bin`
  - `profiles.bin`
  - `markets.bin`
  - `sidecars/sidecars.pack` and individual `<key>.bin` sidecar files (`world_spawn`, `modapi:v1`, mod compat sidecars)

A checkpoint already at its packed sidecar-entry limit can defer migration of an older native forage baseline instead of making that world unloadable. The old template and existing sidecars are preserved; those legacy permanent pickups remain permanent until normal mod-state cleanup has freed sufficient space and the world has been reopened. The log reports when new shop, forage and door state can only be kept in memory. Native Solo export refuses an incomplete snapshot rather than overwriting a save with missing cooldowns. Do not remove sidecars manually to make room.



**Mission-profile upgrades and rollback.** Before preparing PRO6, a server or writable offline admin command holds the world lock and replays the checkpoint and WAL in memory without touching the original journal. It then prepares a stopped-world copy in a sibling named `<world>.before-pro6-*-v2`, or in `<world>/backups/` when the world folder is a mounted volume or disk of its own (such as `/world` in Docker), before repairing the live WAL or switching the template name. The copy preserves the original WAL, both checkpoint pointers, `plugin_data`, catalogs and custom files. It omits only the root `backups` archive directory, the live lock and replacement marker, and specific runtime files. It omits `server.log`, `server.prev.log`, and `server.status.json` from the root `logs` directory and from `logs` beside the selected configuration if that directory is inside the world. The offline panel's `logs/panel-rpc` mailbox beside that configuration is filtered only when it is inside the world: only files named with a 32-digit hexadecimal request ID followed by `.req.json`, `.res.json`, or `.tmp` are omitted. Directories with those names, other files, and lookalike names outside the selected mailbox are kept. Keep operational ZIPs and logs separately if you need them. The configured JSON and its backup are also saved when outside the copied tree. If that configuration is inside an excluded path, only the explicitly selected JSON and its backup are captured; the server will not follow a link at the excluded path. Allow free space comparable to the world state where the copy is stored. Read-only inspection does none of these writes.

The initial adoption image is preserved rather than copied again at every PRO5 restart. Ordinary WAL entries such as wallet changes can be replayed without staging another copy if the world still does not require PRO6. When the loaded checkpoint or replayed state requires the new format, cutover needs an image matching the durable inputs. Repeated attempts reuse that image despite changes to operational ZIPs, runtime logs, or panel messages. An absent service directory and one containing only excluded runtime files are equivalent for retries. Each new image keeps the selected directories and their modes as captured; mode changes still count when the directory exists in both the world and the image. Directories with operator files or other subdirectories count as durable. Earlier v2 images keep their original contents and full checksums. A failed stage is cleaned where possible and cannot build up multiple staging directories. If both retained cutover slots contain different verified images, move one safely aside before retrying a changed world.

The server log names the rollback folder. `COMPLETE.txt` records the snapshot UTC time, checkpoint and replay watermarks, and inventory checksum. It is not necessarily from the moment you first accepted a mission. A `.partial` or `.partial-*` directory is not a recovery image. On Linux the new copies preserve and verify ordinary permission bits, not ownership, ACLs or privileged execution bits. Before restoring an earlier byte-only image, check its permissions, especially on server configuration files. To roll back, **stop all hosts**, keep the current world separately, restore the complete `world/` into a clean directory, restore the matching external configuration with restrictive permissions, and use the matching binary and plugins. Progress after that backup is not included. An image taken from a world that already used PRO6 is not a PRO5 downgrade. Never mix a previous manifest, template or WAL from different images.

### Authoritative water refills

New Dedicated worlds automatically use the durable two-container transfer path. A confirmed transfer
persists both the source and the destination, including recovery after a server restart. No setting
enables it, and an incompatible world is never silently converted.
Update clients and server together. The NWR3 capability orders the pour and inventory actions
on the same reliable channel, including moving the bottle onto the belt in the same frame.
