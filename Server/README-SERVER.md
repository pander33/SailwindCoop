# SailwindCoop Dedicated WorldServer (`SailwindCoop.Server`)

`SailwindCoop.Server` is the standalone, headless **.NET 10** authoritative server for SailwindCoop (`SailwindCoop.WorldServer`). It requires **no Unity runtime, no GPU, and no Sailwind game install**, persists world state with a crash-safe write-ahead log (`WAL`) and generational checkpoints, and coordinates multi-ship **Bubble Authority** so crews can sail independently across different archipelagos.

Both the **Full** and **Thunderstore** client editions use the same wire protocol and can play together on the same dedicated server.

## Requirements

- **.NET 10.0 Runtime** (unless using a `-SelfContained` server archive or Docker)
- **UDP port `7777`** forwarded/allowed in your firewall (configurable via `Port` or `--port`)
- Clients running a matching wire protocol (`Protocol.Version`, currently **133** in SailwindCoop `0.13.0`)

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

## World Creation & Migrating an Existing Save

`SailwindCoop.Server` creates or loads its world directly from the `server.config.json` sitting next to the executable / `start-server` launcher (similar to Valheim / Minecraft server folders):

1. **Create a brand-new world automatically (1 click):**
   Leave `ImportSave` empty and keep `WorldDirectory` (default `"world"`) pointing to a new/empty folder. On first startup the server creates a ready-to-play Sailwind world in bright morning daylight (`Day 1, 10:00`) with an owned starter ship moored right at the regional starter dock:
   - `"StartRegion": "alankh"` (`0`, default): Gold Rock City starter dock + **Dhow** (`sceneIndex = 10`)
   - `"StartRegion": "emerald"` (`1`): Dragon Cliffs starter dock + **Kakham** (`sceneIndex = 80`)
   - `"StartRegion": "aestrin"` (`2`): Fort Aestrin starter dock + **Cog** (`sceneIndex = 40`)
2. **Load an existing single-player or co-op save dropped onto the server/VPS (no export tool required):**
   Copy any vanilla Sailwind `slot*.save` file (from `%USERPROFILE%\AppData\LocalLow\Raw Lion Workshop\Sailwind\` on Windows) **right next to `server.config.json`** or into `WorldDirectory/` before first boot — or set `"ImportSave": "slot0.save"` in `server.config.json` (or pass `--import-save /path/to/slot0.save`). The built-in pure-.NET MS-NRBF parser (`VanillaSaveImporter`) imports owned vessels, world/deck items, day/time, currency rates, and spawn coordinates with zero Unity dependencies, stores `template.save`, and writes generation `1`. (Pre-exported `WorldServerPack` folders from F8 → Settings → `Export World Pack` also load directly when placed in `WorldDirectory`.)

## How Players Join (No F8 Required)

- **Local network / VPN:** Open **Co-op** on Sailwind's title screen. The server appears automatically as `[Server] <WorldName> 0/16` via UDP `LanBeacon` discovery — click once to join.
- **Remote Internet / VPS:** Open **Co-op** → **Join by address / ID**, type `your-domain.com` or `203.0.113.10` (default port `7777` is automatic; add `:port` only for custom ports), and press **Enter**. The client auto-detects that the endpoint is a Dedicated `WorldServer` (`SW_REDIRECT_DEDICATED` + `LanBeacon`), Prompts inline for `Passcode` on the 3D scroll if configured, and saves the server in bookmarks where live online player counts (`3/16`) are pinged automatically on future launches.
- **1-Click via Steam Friends:** Once one player is connected to a public server, Steam friends see `[Server] <FriendName>` in **Co-op** (and **Join Game** in Steam) and join in one click without typing an IP.

## CLI Arguments

Flags defined in `Server/Program.cs`:

| Argument | Description |
|---|---|
| `--config <file>` | Path to `server.config.json` (default: `server.config.json` next to `SailwindCoop.Server`). Resolves `WorldDirectory` relative to the config file unless `--world` is also passed. |
| `--world <dir>` | Override the world directory directly (when passed without `--config`, loads/creates `<world>/server.config.json`, matching Docker and legacy CLI scripts). |
| `--import-save <file>` | Import a specific vanilla Sailwind `slot*.save` file on first boot when the target world has no checkpoint manifest yet. |
| `--region <name>` | Starting region when creating a new world: `alankh` (`0`, default), `emerald` (`1`), or `aestrin` (`2`). |
| `--name <worldName>` | Override `WorldName` shown in the in-game server list and bookmarks. |
| `--passcode <code>` | Set or override `Passcode` (`""` disables passcode protection). |
| `--port <udpPort>` | Override `Port` (`0..65535`). |
| `--bind <ip>` | Override `BindAddress` (e.g. `0.0.0.0` or a specific interface IP). |
| `--max-clients <n>` | Override `MaxClients` (`1..250`). |
| `--inspect-save <file>` | Parse and print summary metadata (day, time, player pose, boats, item count) of a vanilla `slot*.save` file and exit `0`. |
| `--inspect-save-json <file>` | Inspect a vanilla `slot*.save` and emit a single-line JSON preview (`day`, `timeOfDay`, objects/items, owned boats), then exit (`0` valid / `2` missing / `3` invalid). |
| `--status-file <file>` | Write periodic atomic live JSON telemetry snapshots (default `logs/server.status.json`). |
| `--smoke-boot` | Bind an ephemeral UDP port (`0`), step 5 server ticks, print `status`, write a checkpoint via `DrainAndSave()`, and exit `0`. |
| `--no-pause` | Disable the error-pause prompt when launching `SailwindCoop.Server.exe` directly on Windows. |
| `--help`, `-h` | Print CLI usage and interactive console commands, then exit `0`. |

> **Note:** Runtime CLI overrides (`--port`, `--passcode`, `--name`, `--bind`, `--max-clients`, `--region`) apply in memory for that run only and do not overwrite `server.config.json` on disk; only administrative mutations (`op`/`deop`, `ban`/`unban`, `whitelist`, `WorldId`) update `server.config.json`. Existing corrupt checkpoints or missing explicit `--import-save`/`ImportSave` paths fail closed instead of overwriting world data.

## Configuration (`server.config.json`)

On **first launch**, `SailwindCoop.Server` automatically generates a clean, minimal `server.config.json` (15 essential settings, without internal engine clutter) right next to `start-server.bat` / `start-server.sh` / `SailwindCoop.Server` — or inside `<world>/server.config.json` when `--world <dir>` is passed without `--config`. Because `server.config.json` is not bundled in release archives, unzipping a future update over an existing server folder preserves your settings (`server.config.example.json` is included only as a readable reference).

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
| `PauseWhenEmpty` | bool | `false` | When `true`, pauses server tick/day progression while zero players are in `Playing` state. |
| `SharedCrewWalletDefault` | bool | `false` | Default shared-wallet setting for the dedicated world. |
| `AllowSteamFriendJoin` | bool | `true` | Allows connected players to advertise the server's `PublicEndpoint:Port` to Steam friends for 1-click joining. |
| `AdminIds` | string[] | `[]` | Operator `PlayerId` GUIDs (with or without hyphens) or 64-char hex public keys. Updated automatically by `op` / `deop`. |
| `WhitelistIds` | string[] | `[]` | Optional allowlist of `PlayerId` GUIDs or public key hex strings (empty allows all valid clients). Updated by `whitelist add` / `remove`. |
| `BlacklistIds` | string[] | `[]` | Banned `PlayerId` GUIDs or 64-char hex public keys. Updated by `ban` / `unban`. Dedicated identity uses local keypairs (`coop_identity.key`), not SteamID64. |
| `WorldId` | string | Auto-generated GUID (`N`) | Unique world identifier verified during handshake (`HelloExt`). Generated automatically on first launch or adopted from an existing world checkpoint. |

### Optional / Advanced Settings (Omitted Until Customized)

Add any of these to `server.config.json` only if needed; non-default values are preserved automatically when the config is saved:

| Key | Type | Default | Description |
|---|---|---|---|
| `ImportSave` | string | `""` | Optional vanilla `slot*.save` path (relative to `server.config.json` or absolute) imported automatically on first world creation. |
| `AdminToken` | string | `""` | Optional shared secret token for remote `WorldAdminEnvelope` commands (`token:<AdminToken>\n<command>`). |
| `RequiredModGuids` | string[] | `[]` | Optional list of BepInEx plugin GUIDs required on joining clients. |
| `PinFirstClientMods` | bool | `false` | When `true` and `RequiredModGuids` is empty, records the first joining client's mod list as the world's required mod set. |
| `AllowAllOnlineSleepFastForward` | bool | `true` | Advertises sleep fast-forward support flag in `HelloExtAck`. |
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

## Logs, Console & Remote Admin Commands

Live server events (authentication, player joins/leaves with `NetId`/`Bubble`/`Online`, rejected connections, and remote admin calls) are printed with timestamps to both stdout and `logs/server.log` (the previous run's log is rotated to `logs/server.prev.log`).

When running interactively in a terminal (`!Console.IsInputRedirected`), type any of the following commands at stdin:

- `help` / `?` — lists available console commands.
- `players` / `list` — shows online count and each connected player's `NetId`, name, stage, `Bubble`, `Boat`, ping, and `PlayerId`.
- `status` — prints `WorldId`, `Tick`, `Day`, `Peers`, `Playing`, `Bubbles`, `OpId`, `Gen`, and `Paused` (or `status --json` / `panel-snapshot` for single-line structured JSON telemetry).
- `save` — immediately writes a checkpoint generation.
- `pause [on|off]` — toggles or sets global world pause and broadcasts `PauseState` to connected players.
- `kick <netId|playerName>` — disconnects the matching online player.
- `ban <netId|playerId|pubKeyHex>` — adds an online player's `PlayerId` (when given a `NetId`) or explicit identifier to `BlacklistIds`, saves `server.config.json`, and disconnects matching online sessions.
- `unban <playerId|pubKeyHex>` (alias `pardon`) — removes an identifier from `BlacklistIds` and saves `server.config.json`.
- `bans` (alias `banlist`) — prints banned identifiers.
- `op <netId|playerId|pubKeyHex>` / `deop <playerId|pubKeyHex>` / `ops` — manages operator `AdminIds` in memory and in `server.config.json`.
- `whitelist [list|add <netId|playerId>|remove <playerId>]` — manages allowlist `WhitelistIds` in memory and in `server.config.json`.
- `drain` — blocks new client connections while preparing for shutdown.
- `stop` / `quit` / `exit` — drains connections, writes a final checkpoint, and exits cleanly (`Ctrl+C` / `SIGINT` triggers the same graceful shutdown).

Authorized operators can invoke `status`, `players`, `save`, `pause`, `kick`, `ban`, `unban`, `whitelist`, `drain`, and `stop` remotely via `WorldAdminEnvelope` (`MsgType 255`) using either an operator keypair in `AdminIds` or `AdminToken`; privilege-escalating `op`, `deop`, and owner promotion (`ImportOwner`) require an operator identity in `AdminIds` (or the local server console), never `AdminToken` alone.

## Companion Web Panel (`sailwind-server-panel`)

For browser-based setup, live SSE console/status telemetry, drag-and-drop `slot*.save` preview/import with Trash recovery, scheduled backups, mod capability policies, and release updates, use the separate **.NET 10** web companion project **`sailwind-server-panel`**.

## Using an Existing Save (`Export World Pack`)

1. Start Sailwind with SailwindCoop installed and load the save you want to host on the dedicated server.
2. Press **F8 -> Settings -> Export World Pack** (under **DIAGNOSTICS**).
3. The mod exports a ready-to-host directory at `BepInEx/WorldServerPack` containing `server.config.json`, `template.save`, and the initial checkpoint generation.
4. Copy the contents of `BepInEx/WorldServerPack` into your server's `--world` directory, configure `PublicEndpoint` / `Port` / `Passcode` / `AdminIds` as needed, and start `SailwindCoop.Server`.

## World Directory Layout

A live `--world` directory stores:

- `server.config.json` (plus `.bak` atomic backup)
- `world.lock` (single-process lock preventing two server instances from corrupting the same world)
- `template.save` (neutral world save template streamed only on client cache miss)
- `operations/*.journal` (binary write-ahead log for durable economy/world operations)
- `generations/<NNNNNN>/world-state.bin` + `current.manifest` / `previous.manifest` (atomic checkpoint snapshots)

## Connecting Players

1. **Unified In-Game Menu & F8 Join:** Open **Co-op** on Sailwind's title screen (or press **F8**), enter `<host>:<port>`, `<host>` (defaults to port `7777`), `[ipv6]:port`, `srv:<host>[:<port>]`, or `steam:<17-digit SteamID>[:<port>]` into the unified **Join** field, and click **Join** (or press **Enter**). Dedicated `WorldServer` endpoints redirect automatically without switching tabs or choosing between `Join` and `Dedicated`.
2. **LAN Discovery & Live Bookmarks:** Servers on the local LAN/VPN appear automatically via UDP `LanBeacon`; saved bookmarks ping live player counts directly on the native 3D scroll, and password-protected servers prompt inline for `Passcode`.
3. **1-Click Steam Friend Join:** Set `PublicEndpoint` to your public IP or domain and keep `AllowSteamFriendJoin` set to `true`. Any friend already playing on the server broadcasts `+sailwind_coop_join srv:<PublicEndpoint>:<Port>`, letting friends join directly from the Steam friends list or Steam **Join Game**.
