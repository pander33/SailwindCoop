# ⚓ SailwindCoop — Open World & Co-op Mod

[![Release 0.21.0](https://img.shields.io/badge/release-0.21.0-blue)](https://github.com/pander33/SailwindCoop/releases/tag/v0.21.0)
[![Game](https://img.shields.io/badge/game-Sailwind%201.0.7-1b2838?logo=steam&logoColor=white)](https://store.steampowered.com/app/1764530/)
[![BepInEx](https://img.shields.io/badge/BepInEx-5.x-orange)](https://github.com/BepInEx/BepInEx/releases)
[![License](https://img.shields.io/badge/license-MIT-green)](LICENSE)

An Open World co-op mod for Sailwind by **pander33**. Sail one ship together or captain
separate ships across different archipelagos, in a world hosted from your game or on a Dedicated server.

- **Latest published release:** 0.21.0
- **Requirements:** Sailwind 1.0.7, BepInEx 5.x, and matching client and Dedicated server builds.
- **Hosting:** Load a solo save and choose **Co-op → Host this game**, or run `SailwindCoop.Server` on Windows, Linux, or Docker.
- **Project site:** <https://sailwind-mp.online/>
- **Worlds:** Start in an empty directory or restore a compatible Dedicated backup. Older Open World
  saves are not migrated or replaced. New worlds use the full gameplay profile without feature switches.

Expect occasional bugs. Development focuses on the vanilla Open World and the Co-op core.

Update the server, host and all guests together. The main branch contains an upcoming update that is incompatible with the published 0.21.0 build. Its features are listed under [Unreleased](CHANGELOG.md#unreleased). Use 0.21.0 on every machine to play the published release.
<!--full-->
The full edition offers matching server updates in the join prompt and F8 menu.
<!--/full-->

## Start here

1. Get SailwindCoop **0.21.0** (see [Installation](#installation)). Ask the host or server operator for the address and passcode if the server is not listed in the game. Use Sailwind **1.0.7**, BepInEx **5.x**, and matching client and server builds, including the matching world profile.
2. Start Sailwind, choose **Co-op** and select a public or discovered server or a bookmark, or choose **Join by address**.
3. Choose a starting location if asked. Leave with **Co-op → Disconnect**. Return with the same client identity to keep your character progress.

**Host from the game (new, still being tested):** load any solo save (or start a New Game in an empty slot) and choose **Co-op → Host this game**. Choose whether new friends spawn together in your crew or pick their own port and starter boat, set Access / Passcode / LAN options, and confirm. The world runs while your game is open, **Save and stop** writes your progress back to that slot (keeping a backup), and friends' progress carries over next time you host. See [Hosting From The Game](MULTIPLAYER_GUIDE.md#hosting-from-the-game). A Steam invitation to a Dedicated server is a shortcut to its regular server address.

**Older Classic releases are separate.** A Classic 0.14.x client or a Classic world is not compatible with 0.21.0. Keep those saves separate. If a server runs another version, the join screen says which one.

## Features

### Sailing, World & Multi-Ship
- **One shared world & safe co-op slot:** guests load the world into a dedicated hidden co-op slot
  (`slot6.save`, leaving single-player slots 1-6 untouched); boats, items, weather, waves and time
  of day stay synchronized across all players.
- **Sail together:** sails, winches, rudder, anchor, mooring, hatches, bilge pumps and repairs work
  from any player's hands.
- **Multi-ship Bubble Authority:** crews sail
  independently across archipelagos with horizon ship silhouettes (~6.5 km), wave prewarm, and
  smooth bubble merge/split handovers.
- **Shared items & deck interactions:** cargo, food, cooking, hatchet chopping, lamps, crates,
  fishing, eye-level spyglasses and quadrants, live 3D chart plotting, and foraged mushrooms and
  coconuts sync across the crew. Catch items thrown by crewmates mid-air instead of getting knocked
  over.
- **Sleep & hot springs:** rest alone in a bed, skip time together when the whole crew is asleep
  (up to 16× in open sea with automatic safety braking near land, ships or storms), or pay once to
  open hot springs for everyone.

### Economy, Missions & Teams
- **Missions & money:** share one crew wallet or keep personal wallets with split delivery rewards;
  hand coins directly to a crewmate standing next to you (hold **H**).
- **Teams & cargo ownership (Dedicated):** browse and join open teams, send applications or
  invitations, transfer personal/team/public cargo ownership, and optionally lock vessel controls
  to a crew.

### Voice Chat, Avatars & Deck Life
- **3D proximity voice chat:** talk to nearby players on the same server using push-to-talk (**V**) or open mic
  with Opus 48 kHz audio, optional RNNoise noise filtering (**Noise filter** in **Co-op Settings ->
  Voice** or **F8 -> Voice**), extended shout range, underwater muffling,
  structural hull/cabin/building sound occlusion,
  per-crewmate mute/volume controls and optional speaking visuals on avatars.
- **Modular native NPC sailors:** customizable sailors built from native game NPC parts with a live
  3D Character Studio, automatic look differentiation, first-person animated shadows and
  third-person/free-camera local visibility, directional gait, two-bone arm IK (wheel, winch, pump,
  oar, broom grips), tool/eating/drinking/smoking animations, walking/swimming/sitting/leaning/bed
  poses, 3D footsteps and work sounds, pipe smoke, cold breath vapor, belt items, burning lanterns
  and a gesture wheel (hold **G**).
- **Deck dice:** folding dice table for 2–5 players (**Three Rounds** and **Liar's Dice**), with
  optional coin stakes.

### Menus, Reconnect & Modding
- **Native 3D Co-op & Escape menus:** on the title screen choose **Co-op**; its main button is
  **Join by address**, with public and discovered `[Server]` servers, bookmarks and Steam friends on the scroll and
  an inline **Passcode** prompt when needed. **Settings** opens **Co-op Settings**. **Escape**
  opens the native 3D pause menu with **Resume**, **Pause world** / **Resume world** (server
  operators only), **Co-op**, vanilla **Settings** and **Quit Game**. **Co-op -> Settings** opens
  **Co-op Settings** (`General`, `Audio`, `Voice`, `Controls`). In a session the
  page has **Players**, **Teams**, **Teleport to boat**, **Help** (built-in Co-op Guide pages),
  **Request admin help** (on Dedicated servers) and invitations. Press **F8** for the **Sailwind Co-op**
  window (join, reconnect, Teams, Teleport to boat, settings and diagnostics).
- **Fast in-place reconnect & auto-reconnect:** resume a matching Dedicated world within
  5 minutes without reloading the scene (disconnected Dedicated players keep their character needs
  frozen while waiting).
- **Mod API & `.NET 10` server plugins:** public `SailwindCoop.ModApi` networking/state SDK for
  third-party mods and optional isolated `.NET 10` `ISailwindServerPlugin` modules on Dedicated
  servers.

The Dedicated server saves character progress, including needs, belt and money.

## Documentation

- [Release notes and upcoming changes](CHANGELOG.md) - what has changed for players.
- [Open World Guide](MULTIPLAYER_GUIDE.md) - gameplay, joining a server, teams, voice chat and deck dice.
- [Dedicated Server Guide](Server/README-SERVER.md) — Windows/Linux/Docker setup, `server.config.json`, backups, teams and admin commands.
- [Mod Compatibility](MOD_COMPATIBILITY.md) - supported third-party mods, out-of-the-box compatibility and shared settings.
- [Roadmap](ROADMAP.md) - what is planned after the first release with in-game hosting.
- [Mod Network API Guide](docs/MOD_API_GUIDE.md) - building co-op native mods with `SailwindCoop.ModApi` and `.NET 10` server plugins.

## Installation

<!--full-->
The mod comes in two editions that play together. The **Thunderstore edition** installs through
a mod manager: <https://thunderstore.io/c/sailwind/p/pander33/SailwindCoop/>. The **full
edition** (GitHub) can also download missing or updatable mods the server has. The title of the
status overlay (**F8 -> Settings -> DIAGNOSTICS -> Show Status**) shows the edition, for example
`Sailwind Co-op 0.21.0 (Thunderstore)`.

Manual install of the full edition:

1. Close the game. Download `SailwindCoop-<version>.zip` from
   your server operator or the [matching release](https://github.com/pander33/SailwindCoop/releases) (the ZIP asset, not
   **Source code**). It includes BepInEx 5.4.23.5 for Windows x64.
2. In Steam, right-click **Sailwind** -> **Manage** -> **Browse local files** to open the folder
   with `Sailwind.exe`.
3. Extract the **contents** of the ZIP into that folder, merging folders and replacing files.
   Not into `BepInEx/plugins/`, and not into a new folder named after the ZIP.
4. Check that `winhttp.dll` is next to `Sailwind.exe` and the mod is at
   `BepInEx/plugins/SailwindCoop/SailwindCoop.dll`.
5. Start the game, choose **Co-op** on the title screen and select **Join by address**. (**F8**
   opens the secondary **Sailwind Co-op** window and diagnostics.)

**Updating:** extract the new archive the same way. Saves and configs are not touched. To keep a
BepInEx you already have, copy only the `BepInEx/plugins/SailwindCoop` folder from the archive.

**Dizzy Mod Synchronizer:** add the full edition ZIP to your pack with **Import Mod DLL/ZIP**, or
add this repository. Its catalog also lists a different mod named **SailwindCoop**
(`DiamondMiner99/sailwind-coop`). The two cannot play together and use the same folder, so keep
only one of them in a pack. Start the game with the synchronizer's **Play** button: after a
vanilla start the mods are off and there is no **Co-op** button. When a strict server refuses extra
mods from your pack, **Match server mods** can temporarily suppress them in memory via
`SailwindCoop.Patcher` without changing files in your synchronizer pack, and the 3D **Co-op** menu
can switch SailwindCoop releases in place when a server runs another version.

Do not mix a manual install with a mod manager profile.
<!--/full-->
<!--thunderstore:
1. Install the **SailwindCoop** version your server operator specifies and its dependencies through your Thunderstore mod manager.
2. Start Sailwind from the modded profile, choose **Co-op** on the title screen and select
   **Join by address**. (**F8** opens the secondary **Sailwind Co-op** window.)
3. For a manual install, first install BepInEx 5 for Windows x64 into the folder with
   `Sailwind.exe`, then extract this package into `BepInEx/plugins/SailwindCoop/`.
-->

## How to Play

**Host from the game (new, still being tested):** load a solo save, choose **Co-op -> Host this game**,
pick whether friends join your crew or start on their own boat & port, set access/passcode, and confirm.
The world runs while your game is open; finish with **Save and stop...**. See
[Hosting From The Game](MULTIPLAYER_GUIDE.md#hosting-from-the-game).

**Dedicated Server:** run `SailwindCoop.Server` on Windows, Linux, or Docker for an always-on
multi-ship world with WAL persistence, backups, teams and admin controls — see the
[Dedicated Server Guide](Server/README-SERVER.md).

**Join:** choose **Co-op** on the title screen; its main button is **Join by address**. Available
`[Server]` public, LAN or bookmarked servers and Steam friends appear on the scroll. Select **Join by
address**, enter the server address (`IP`, `domain`, `IP:port`, `[IPv6]:port`, or `srv:<endpoint>`)
and press **Enter** (the button reads **Join** while you type). Enter the inline **Passcode** if
required. The world is loaded into the hidden co-op save slot (`slot6.save`); ordinary
single-player slots are not overwritten. Joining from a loaded world asks first and saves it
before leaving.

**Leave:** **Escape** -> **Co-op** -> **Disconnect** -> **Yes, disconnect**, or **F8** ->
**Disconnect**.

The **Teams** page (**Co-op -> Teams**, or **F8 -> Crew**) shows each crew member's state, ping
and boat (`Boat #n` or `Shore`). A team leader can promote or kick team members; server operators
can kick or ban players in **F8 -> Session -> SERVER ADMIN**. **Teleport to boat** (**Escape -> Co-op**, or
**F8**) puts you back on deck if you fell overboard.

LAN servers are discovered automatically, and public servers that answer are listed from
[`servers.txt`](https://github.com/pander33/SailwindCoop/blob/main/servers.txt). For any other remote
server, use its public address, a bookmark,
or a Steam link shared by a player on that server. Steam provides the address; game traffic goes
directly to the server over UDP. A Dedicated process on your own computer can
be joined at `127.0.0.1:7777`.

## Configuration

`BepInEx/config/com.sailwind.coop.cfg`, created on the first start; every setting is described
in the file. The ones most often changed:

| Setting | Default | What it does |
|---|---|---|
| `Network.PlayerName` | Player | Your name in the crew list |
| `Network.PublicServers` | true | Show public servers on the **Co-op** page (the list is read from GitHub) |
| `Audio.CrewSoundsVolume` | 0.7 | Volume for other players' footsteps, splashes and work sounds |
| `Audio.SoundOcclusion` | true | Muffle crew actions, footsteps, ship gear and voice through decks, cabin walls and buildings |
| `Voice.VoiceEnabled` | true | Enable 3D spatial proximity voice chat |
| `Voice.VoiceNoiseSuppression` | false | Optional RNNoise neural noise filter (**Noise filter** in **Co-op Settings -> Voice** or **F8 -> Voice**) |
| `Voice.PushToTalkKey` | V | Hold key to talk in push-to-talk voice mode |
| `Network.AutoReconnect` | true | Automatically try to reconnect after an unexpected drop |
| `Steam.UseSteam` | false | The **F8 Sailwind Co-op** window opens on **Steam friends** instead of **LAN** |
| `UI.MenuKey` / `UI.EmoteKey` / `UI.GiveKey` | F8 / G / H | **Sailwind Co-op** window, gesture wheel, handing money (also editable in **Co-op -> Settings -> Controls** or **F8 -> Settings -> Controls**) |

## Troubleshooting

- **Friends can't connect:** the server and every client need matching SailwindCoop builds
  and Sailwind **1.0.7**. Allow `SailwindCoop.Server` through the server
  firewall; over the internet, forward UDP 7777 and set `PublicEndpoint` in `server.config.json`.
- **The mod does not start:** check that BepInEx is installed (a `BepInEx/LogOutput.log` appears
  after a start showing `Sailwind Open World & Co-op`) and that `SailwindCoop.dll` is in
  `BepInEx/plugins/SailwindCoop/`. If a notice appears on screen at start, it reports the game
  version or the startup error.
- **Other players appear as simple capsules:** modular NPC sailors (`npc:auto`) build automatically
  from the game's shared NPC template once the world finishes loading, and retry every few seconds
  if the template was not ready yet.
- **Lag:** prefer a wired connection; the server machine and its connection matter most.
- **Reporting a bug:** press **F8 -> Settings -> DIAGNOSTICS -> Logging: off** to switch
  full diagnostics on before reproducing the problem, then attach `BepInEx/LogOutput.log` (or
  use **Export report** in the same card) and say which version each machine runs. Send reports to
  [GitHub Issues](https://github.com/pander33/SailwindCoop/issues) or message **pander33** on
  [Discord](https://discord.com/users/314436692498972672).

## Thanks

- **jankykev** — the fork [jankykev/SailwindCoop](https://github.com/jankykev/SailwindCoop),
  whose reports and fixes led to many of the crate, hook, sail, wave and mission fixes in this mod.

## License

SailwindCoop source code is MIT-licensed; see [LICENSE](LICENSE). Bundled dependencies retain their own licenses. The archive includes the LiteNetLib and Facepunch.Steamworks notices beside the plugin and the Opus and RNNoise notices in `native/`.
