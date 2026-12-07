# SailwindCoop Dedicated WorldServer (`SailwindCoop.Server`)

`SailwindCoop.Server` is the standalone, headless **.NET 8** authoritative server for SailwindCoop (`SailwindCoop.WorldServer`). It requires **no Unity runtime, no GPU, and no Sailwind game install**, persists world state with a crash-safe write-ahead log (`WAL`) and generational checkpoints, and coordinates multi-ship **Bubble Authority** so crews can sail independently across different archipelagos.

Both the **Full** and **Thunderstore** client editions use the same wire protocol and can play together on the same dedicated server.

## Requirements

- **.NET 8.0 Runtime** (unless using a `-SelfContained` server archive or Docker)
- **UDP port `7777`** forwarded/allowed in your firewall (configurable via `Port` or `--port`)
- Clients running a matching wire protocol (`Protocol.Version`, currently **132** in SailwindCoop `0.13.0`)

## Quick Start

### Windows

1. Extract the dedicated server archive into its own folder.
2. (Optional) Copy `server.config.example.json` to `world\server.config.json` and edit it before first launch, or run once to auto-generate `world\server.config.json`.
3. Verify the installation with a smoke boot:
   ```cmd
   start-server.bat --smoke-boot
   ```
4. Start the server:
   ```cmd
   start-server.bat
   ```
   Or with explicit flags:
   ```cmd
   SailwindCoop.Server.exe --world C:\SailwindServer\world --port 7777
   ```

### Linux / macOS

1. Extract the archive and mark the launcher executable:
   ```sh
   chmod +x start-server.sh
   ```
   (`start-server.sh` also ensures `+x` on `SailwindCoop.Server` automatically if present.)
2. Verify with a smoke boot:
   ```sh
   ./start-server.sh --smoke-boot
   ```
3. Start the server:
   ```sh
   ./start-server.sh --world ./world --port 7777
   ```
   For a `-Runtime portable` package (framework-dependent without native apphost):
   ```sh
   dotnet SailwindCoop.Server.dll --world ./world --port 7777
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

## CLI Arguments

Flags defined in `Server/Program.cs`:

| Argument | Description |
|---|---|
| `--world <dir>` | Path to the world directory (default: `./world` under the current working directory). Loads or creates `<dir>/server.config.json`. |
| `--port <udpPort>` | Override `Port` (`0..65535`). |
| `--bind <ip>` | Override `BindAddress` (e.g. `0.0.0.0` or a specific interface IP). |
| `--max-clients <n>` | Override `MaxClients` (`1..256`). |
| `--smoke-boot` | Bind an ephemeral UDP port (`0`), step 5 server ticks, print `status`, write a checkpoint via `DrainAndSave()`, and exit `0`. |
| `--help`, `-h` | Print CLI usage and interactive console commands, then exit `0`. |

## Configuration (`<world>/server.config.json`)

On first startup, the server creates `server.config.json` inside the world directory if it does not already exist. You can also copy `server.config.example.json` to `<world>/server.config.json` and customize it first.

> **Important:** The server parser (`SimpleJson`) requires **strict JSON**: no comments (`//` or `/* ... */`) and no trailing commas.

| Key | Type | Default | Description |
|---|---|---|---|
| `WorldId` | string | Auto-generated GUID (`N`) | Unique world identifier verified during handshake (`HelloExt`). Keep stable across restarts; match the exported world's ID if migrating a save. |
| `WorldName` | string | `"Sailwind Dedicated World"` | Display name for the world. |
| `BindAddress` | string | `"0.0.0.0"` | Local IP interface to bind the UDP socket on. |
| `Port` | int | `7777` | UDP listen port (`1..65535`). |
| `PublicEndpoint` | string | `""` | Public hostname or IP (without port) advertised in Steam Rich Presence (`+sailwind_coop_join srv:<PublicEndpoint>:<Port>`) when `AllowSteamFriendJoin` is `true`. |
| `MaxClients` | int | `16` | Maximum simultaneous connected clients. |
| `CheckpointIntervalSeconds` | int | `60` | Interval in seconds between periodic world checkpoints (`>= 5` clamped at runtime). |
| `BubbleCheckpointIntervalMs` | int | `1500` | Interval in milliseconds at which bubble leaders send `BubbleCheckpoint` state to the server. |
| `HandoverTimeoutMs` | int | `1500` | Timeout in milliseconds for vessel ownership handovers / leader failover. |
| `CatchUpMaxPendingDeltas` | int | `2048` | Maximum queued delta messages while a joining client is loading its scene before disconnecting that join attempt. |
| `CatchUpMaxLoadSeconds` | int | `30` | Maximum seconds allowed for template transfer / bootstrap scene loading (`>= 5` clamped at runtime). |
| `AllowSteamFriendJoin` | bool | `true` | Allows connected players to advertise the server's `PublicEndpoint:Port` to Steam friends for 1-click joining. |
| `AllowAllOnlineSleepFastForward` | bool | `true` | Advertises sleep fast-forward support flag in `HelloExtAck`. |
| `SharedCrewWalletDefault` | bool | `false` | Default shared-wallet setting for the dedicated world. |
| `PauseWhenEmpty` | bool | `false` | When `true`, pauses server tick/day progression while zero players are in `Playing` state. |
| `TicksPerSecond` | int | `20` | Server simulation loop tick rate (`>= 1`). |
| `TemplateChunkBytes` | int | `16384` | Chunk byte size when streaming `template.save` (`1024..65536`). |
| `TemplateChunksPerTickPerClient` | int | `16` | Max `TemplateChunk` packets sent per tick per downloading client. |
| `JoinBootstrapChunkBytes` | int | `32768` | Chunk byte size for compressed `JoinBootstrap` transfer (`1024..65536`). |
| `WalSegmentRotateBytes` | int | `16777216` | Maximum WAL journal segment size in bytes before rotating (default 16 MiB). |
| `ReceiptRetentionCount` | int | `16384` | Maximum operation receipts kept in memory for idempotency. |
| `ReceiptRetentionHours` | int | `24` | Receipt retention window in hours. |
| `Passcode` | string | `""` | Optional server passcode checked during `HelloExt` authentication. Empty string disables passcode prompt/check. |
| `AdminToken` | string | `""` | Optional shared secret token for remote `WorldAdminEnvelope` commands (`token:<AdminToken>\n<command>`). Keep empty to rely solely on `AdminIds` or local console stdin. |
| `AdminIds` | string[] | `[]` | List of operator `PlayerId` GUIDs (with or without hyphens) or 64-char hex secp256k1 public keys allowed to run remote admin commands. |
| `WhitelistIds` | string[] | `[]` | Optional allowlist of `PlayerId` GUIDs or public key hex strings. Empty array allows any valid client (subject to `Passcode` and `BlacklistIds`). |
| `BlacklistIds` | string[] | `[]` | Banned `PlayerId` GUIDs or 64-char hex public keys. Updated automatically by the `ban` admin command. Dedicated server identity verification uses local keypairs (`coop_identity.key`), not SteamID64. |
| `RequiredModGuids` | string[] | `[]` | Optional list of BepInEx plugin GUIDs required on joining clients. |
| `PinFirstClientMods` | bool | `false` | When `true` and `RequiredModGuids` is empty, records the first joining client's mod list as the world's required mod set. |

## Console & Remote Admin Commands

When running interactively in a terminal (`!Console.IsInputRedirected`), type any of the following commands at stdin:

- `status` — prints `WorldId`, `Tick`, `Day`, `Peers`, `Playing`, `Bubbles`, `OpId`, `Gen`, and `Paused`.
- `save` — immediately writes a checkpoint generation.
- `pause [on|off]` — toggles or sets global world pause and broadcasts `PauseState` to connected players.
- `kick <netId>` — disconnects the player with the specified `NetId`.
- `ban <playerId|pubKeyHex>` — adds an identifier to the ban list, persists `BlacklistIds` to `server.config.json`, and disconnects any matching online session.
- `drain` — blocks new client connections while preparing for shutdown.
- `stop` / `quit` / `exit` — drains connections, writes a final checkpoint, and exits cleanly (`Ctrl+C` / `SIGINT` triggers the same graceful shutdown).

Authorized operators (`AdminIds` or `AdminToken`) can also invoke `status`, `save`, `pause`, `kick`, `ban`, and `drain` remotely via `WorldAdminEnvelope` (`MsgType 255`).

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

1. **Direct IP / Port:** Open **F8** in Sailwind (LAN tab), type `<ip>:<port>` (or `<ip>` if using the configured port `7777`), and click **Dedicated**.
2. **Embedded Bubble Host over Steam Relay:** Open **F8**, enter `steam:<17-digit SteamID>` (or `steam:<17-digit SteamID>:<port>`) on the LAN tab and click **Dedicated** (or press Enter), or switch to the Steam tab and use **Join Dedicated / Bubble (Steam ID)**.
3. **1-Click Steam Friend Join:** Set `PublicEndpoint` to your public IP or domain and keep `AllowSteamFriendJoin` set to `true`. Any friend already playing on the server broadcasts `+sailwind_coop_join srv:<PublicEndpoint>:<Port>`, letting friends join directly from the Steam friends list or Steam **Join Game**.
