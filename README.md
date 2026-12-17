# ⚓ Sailwind LAN/Steam Co-op

[![Version](https://img.shields.io/github/v/release/pander33/SailwindCoop?label=version&color=blue)](https://github.com/pander33/SailwindCoop/releases/latest)
[![Game](https://img.shields.io/badge/game-Sailwind%200.41.1%20%2F%201.0.x-1b2838?logo=steam&logoColor=white)](https://store.steampowered.com/app/1764530/)
[![BepInEx](https://img.shields.io/badge/BepInEx-5.x-orange)](https://github.com/BepInEx/BepInEx/releases)
[![Players](https://img.shields.io/badge/players-2--11-brightgreen)](#features)
[![License](https://img.shields.io/badge/license-MIT-green)](LICENSE)

A co-op multiplayer mod for Sailwind: sail one world together with up to ten friends, over a
local network, a VPN, or Steam.

**Current Version:** 0.13.0
**Wire protocol for this build:** 143 for Dedicated / Embedded Bubble Host; 142 for Classic LAN / Steam. Use matching client and server builds to get newly added optional features even when the protocol number is unchanged.
**Requirements:** BepInEx 5.x, Sailwind 0.41.1 or 1.0.x (hotfix patches within the same Major.Minor release line, such as 1.0 and 1.0.1, can play together)

The mod is in early development (v0.13.0). Expect bugs, and please report them.

Development currently focuses on vanilla multiplayer and the co-op core. Existing mod integrations remain available. See [Mod compatibility](MOD_COMPATIBILITY.md) for the scope of future work.

## Features

- **One shared world:** the host's save is sent to every guest into a dedicated hidden co-op slot
  (`slot6.save` by default, leaving single-player slots 1–6 untouched); boats, items, weather,
  waves and the time of day run on the host, so everyone sees the same sea under the same hull.
- **Sail together:** sails, winches, rudder, anchor, mooring, hatches, pumps and repairs work
  from any player's hands.
- **Shared items & interactions:** cargo, food, cooking, hatchet chopping, lamps, crates, fishing,
  eye-level spyglasses and quadrants, live 3D chart plotting, and foraged mushrooms and coconuts are
  shared across the crew. Catch items thrown by crewmates mid-air instead of getting knocked over.
- **Missions and money:** delivery rewards are split, or the crew shares one wallet; money can
  be handed from player to player (hold **H**).
- **Sleep and hot springs:** rest alone in a bed, skip time together when the whole crew is asleep,
  or pay once to open hot springs for everyone.
- **3D proximity voice chat:** talk over LAN, VPN or Steam using push-to-talk (**V**) or open mic
  with RNNoise noise suppression, Opus 48 kHz audio, extended shout range, underwater muffling,
  structural hull, cabin and building sound occlusion (`Audio.SoundOcclusion`), per-crewmate
  mute/volume controls and optional speaking visuals on avatars.
- **Crewmates you can see and hear:** customizable modular NPC sailors built from native game NPC
  parts with a live 3D Character Studio, automatic look differentiation, third-person and
  free-camera visibility for your own sailor, procedural directional gait, two-bone arm IK (wheel,
  winch, pump, oar, broom grips), tool/eating/drinking/smoking animations, walking/swimming/sitting/
  leaning/bed poses, 3D footsteps, splashes and work sounds (muffled through decks, cabin walls
  and buildings), pipe smoke, cold breath vapor, belt items, burning lanterns and a gesture wheel
  (hold **G**).
- **Deck dice:** a folding dice table for 2–5 players (Three Rounds and Liar's Dice), with optional
  coin stakes.
- **Multi-ship Bubble Worlds & Dedicated `.NET 10` Server:** host multi-ship worlds in-process
  (**Host Bubble World (Multi-Ship)**) or run the standalone headless `.NET 10`
  `SailwindCoop.Server` (with WAL persistence, checkpoints and optional `.NET 10` server plugins; see
  [Server README](https://github.com/pander33/SailwindCoop/blob/main/Server/README-SERVER.md)) to sail
  separate ships across different archipelagos without the 1 km limit, plus **fast in-place P2P
  reconnect** without reloading the world.
- **Native 3D Co-op & pause menus:** **Co-op** on the title screen joins via **Join by address /
  ID**, live local games, `[Server]` dedicated worlds, Steam friends, and recent/pinned bookmarks
  (with automatic dedicated-server detection and inline passcode entry); **Escape** opens a native
  3D pause menu with **Pause world** / **Resume world**, **Co-op** and **Co-op Settings**
  (`General`, `Audio`, `Controls`).

Guest character progress (needs, belt, money) is kept in a local co-op profile on each guest's
machine. Gameplay details are in [MULTIPLAYER_GUIDE.md](MULTIPLAYER_GUIDE.md); mods with co-op
support are listed in [MOD_COMPATIBILITY.md](MOD_COMPATIBILITY.md).

## Installation

<!--full-->
The mod comes in two editions that play together. The **Thunderstore edition** installs through
a mod manager: <https://thunderstore.io/c/sailwind/p/pander33/SailwindCoop/>. The **full
edition** (GitHub) can also download mods the host has and you are missing. The title of the
status overlay (F8 -> Settings -> Show Status) shows the edition, for example
`Sailwind Co-op 0.13.0 (Thunderstore)`.

Manual install of the full edition:

1. Close the game. Download `SailwindCoop-<version>.zip` from
   [GitHub Releases](https://github.com/pander33/SailwindCoop/releases) (the ZIP asset, not
   **Source code**). It includes BepInEx 5.4.23.5 for Windows x64.
2. In Steam, right-click **Sailwind** -> **Manage** -> **Browse local files** to open the folder
   with `Sailwind.exe`.
3. Extract the **contents** of the ZIP into that folder, merging folders and replacing files.
   Not into `BepInEx/plugins/`, and not into a new folder named after the ZIP.
4. Check that `winhttp.dll` is next to `Sailwind.exe` and the mod is at
   `BepInEx/plugins/SailwindCoop/SailwindCoop.dll`.
5. Start the game and press **F8** for the co-op menu.

**Updating:** extract the new archive the same way. Saves and configs are not touched. To keep a
BepInEx you already have, copy only the `BepInEx/plugins/SailwindCoop` folder from the archive.

Do not mix a manual install with a mod manager profile.
<!--/full-->
<!--thunderstore:
1. Install **SailwindCoop** and its dependencies through your Thunderstore mod manager.
2. Start Sailwind from the modded profile and press **F8** for the co-op menu.
3. For a manual install, first install BepInEx 5 for Windows x64 into the folder with
   `Sailwind.exe`, then extract this package into `BepInEx/plugins/SailwindCoop/`.
-->

## How to Play

**Host:** load your save, press **Escape** -> **Co-op** -> **Host this world** (or **F8** ->
**Host a game**). Give your friends your IP address (**Copy address**), or switch the menu to
**Steam** first so Steam friends can join without one.

**Join:** on the title screen choose **Co-op**. Live local games, `[Server]` dedicated worlds,
active Steam friends and saved bookmarks appear on the scroll; otherwise select **Join by address /
ID**, enter an address (`ip`, `domain`, or `ip:port`), `srv:<host>[:port]`, `steam:<SteamID>[:port]`,
or 17-digit Steam ID, and press **Enter** (dedicated servers are detected automatically and prompt
inline for **Passcode** if required). The host's world is sent to you and loaded into a dedicated
hidden co-op save slot (`slot6.save` by default, so your single-player slots 1–6 stay untouched;
vanilla slots 1–6 remain selectable in **Co-op -> Settings -> General**). Joining from a loaded
world saves it first and asks before leaving.

**Leave:** **Escape** -> **Co-op** -> **Disconnect**, or **F8** -> **Disconnect**.

The **Crew** section of the menu shows each player's state, ping and boat; the host can lock
the session or remove a guest. **Teleport to boat** puts you back on deck if you fell overboard.

**Finding your IP:** on the same network, run `ipconfig` and take the "IPv4 Address" (usually
`192.168.x.x`). Over a VPN (ZeroTier, Hamachi, Tailscale and the like), use the address the VPN
gives you. Over the internet without a VPN, the host must forward UDP port 7777. Playing over
Steam needs no address: see [Playing Over Steam](MULTIPLAYER_GUIDE.md#playing-over-steam).

## Configuration

`BepInEx/config/com.sailwind.coop.cfg`, created on the first start; every setting is described
in the file. The ones most often changed:

| Setting | Default | What it does |
|---|---|---|
| `Network.PlayerName` | Player | Your name in the crew list |
| `Network.Port` | 7777 | UDP port the host listens on |
| `Server.MaxClients` | 10 | Guests allowed besides the host |
| `Save.CoopSaveSlot` | 6 | Slot a guest writes the host's world into (`6` = dedicated hidden `slot6.save` that keeps slots 1–6 untouched; `0..5` = vanilla slots 1–6) |
| `Economy.SharedWallet` | false | Host: the crew shares the host's wallet instead of personal wallets |
| `Gameplay.KnockdownByItems` | true | Items thrown by other players knock you down (Space to get up) |
| `Gameplay.CatchThrownItems` | true | Click Pick Up with an empty hand to catch a thrown item mid-air |
| `Audio.CrewSoundsVolume` | 0.7 | Volume for other players' footsteps, splashes and work sounds |
| `Audio.SoundOcclusion` | true | Muffle crew actions, footsteps, ship gear and voice through decks, cabin walls and buildings |
| `Voice.VoiceEnabled` | true | Enable 3D spatial proximity voice chat |
| `Voice.PushToTalkKey` | V | Hold key to talk in push-to-talk voice mode |
| `Network.AutoReconnect` | true | Automatically try to reconnect after an unexpected drop |
| `Steam.UseSteam` | false | The co-op menu opens in Steam mode |
| `Steam.FriendsOnly` | false | Steam host: only Steam friends may join, and the LAN port is closed |
| `UI.MenuKey` / `EmoteKey` / `GiveKey` | F8 / G / H | Co-op menu, gesture wheel, handing money (also editable in **Co-op -> Settings -> Controls**) |

## Troubleshooting

- **Friends can't connect:** all machines need the same protocol (the version line above). Allow
  the game through the firewall on the host; over the internet without a VPN, forward UDP 7777.
- **The mod does not start:** check that BepInEx is installed (a `BepInEx/LogOutput.log` appears
  after a start) and that `SailwindCoop.dll` is in `BepInEx/plugins/SailwindCoop/`. If a notice
  appears on screen at start, it reports the game version or the startup error.
- **Other players appear as simple capsules:** modular NPC sailors (`npc:auto`) build automatically
  from the game's shared NPC template once the world finishes loading, and retry every few seconds
  if the template was not ready yet.
- **Lag:** prefer a wired connection; the host's machine matters most.
- **Reporting a bug:** press **F8** -> **Settings** -> **Logging** before reproducing the
  problem, then attach `BepInEx/LogOutput.log` (or **Export report**) and say which version each
  machine runs. Issues: <https://github.com/pander33/SailwindCoop/issues>.

## Thanks

- **jankykev** — the fork [jankykev/SailwindCoop](https://github.com/jankykev/SailwindCoop),
  whose reports and fixes led to many of the crate, hook, sail, wave and mission fixes in this mod.

## License

SailwindCoop source code is MIT-licensed; see [LICENSE](LICENSE). Bundled dependencies retain their own licenses. The archive includes the LiteNetLib and Facepunch.Steamworks notices beside the plugin and the Opus and RNNoise notices in `native/`.
