# ⚓ Sailwind LAN/Steam Co-op

[![Version](https://img.shields.io/github/v/release/pander33/SailwindCoop?label=version&color=blue)](https://github.com/pander33/SailwindCoop/releases/latest)
[![Game](https://img.shields.io/badge/game-Sailwind%201.0.x-1b2838?logo=steam&logoColor=white)](https://store.steampowered.com/app/1764530/)
[![BepInEx](https://img.shields.io/badge/BepInEx-5.x-orange)](https://github.com/BepInEx/BepInEx/releases)
[![Players](https://img.shields.io/badge/players-2--11-brightgreen)](#features)
[![License](https://img.shields.io/badge/license-MIT-green)](LICENSE)

A co-op multiplayer mod for Sailwind: sail one world together with up to ten friends, over a
local network, a VPN, or Steam.

**Current version:** 0.14.5

**Game:** Sailwind 1.0.6 (Steam build 27613042) and compatible 1.0.x patches from 1.0.3
onward, on Windows x64 with BepInEx 5.x. Automated native-code checks cover 1.0.3 to 1.0.6;
the Co-op menu was checked in game on 1.0.5. Sailwind 1.0.6 needs mod version 0.14.5 or later.

**Wire protocol:** 132. Update the host and all guests to 0.14.5. Different game patches can
join if their native mooring behaviour, ordered dock table, save format and world item registrations agree.
Sailwind 1.0.4, 1.0.5 and 1.0.6 restore moorings differently and cannot join each other.
The original 0.14.0 mod can still join on stock Steam 1.0.3 (build 27456040), but it cannot
report its own dock table. Use 0.14.5 on both sides for modified worlds.

This is Classic co-op: one player hosts a world from their game. This release does not include
or connect to a standalone dedicated server.

The mod is in early development. Expect bugs, and please report them.

**Coming next:** version 0.20.0 with dedicated servers, many ships in one world and teams. It is in
development, without a release date yet. A public server is opening soon: <https://sailwind-mp.online/>.
Versions 0.14.x and 0.20.0 cannot play together.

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
  per-crewmate mute/volume controls and optional speaking visuals on avatars.
- **Crewmates you can see and hear:** customizable modular NPC sailors with a live 3D Character
  Studio (no `avatar.bundle` required), automatic look differentiation, walking/swimming/sitting/
  leaning/bed poses, 3D footsteps, splashes and work sounds, pipe smoke, cold breath vapor, belt
  items, burning lanterns and a gesture wheel (hold **G**).
- **Deck dice:** a folding dice table for 2–5 players (Three Rounds and Liar's Dice), with optional
  coin stakes.
- **Native 3D Co-op & pause menus:** **Co-op** on the title screen joins (with recent/pinned hosts
  and automatic LAN discovery); **Escape** opens a native 3D pause menu with **Pause world** /
  **Resume world**, **Co-op** and **Co-op Settings** (`General`, `Audio`, `Controls`).

Guest character progress (needs, belt, money) is kept in a local co-op profile on each guest's
machine. Gameplay details are in [MULTIPLAYER_GUIDE.md](MULTIPLAYER_GUIDE.md); mods with co-op
support are listed in [MOD_COMPATIBILITY.md](MOD_COMPATIBILITY.md).

## Installation

<!--full-->
The mod comes in two editions that play together. The **Thunderstore edition** installs through
a mod manager: <https://thunderstore.io/c/sailwind/p/pander33/SailwindCoop/>. The **full
edition** (GitHub) can also download mods the host has and you are missing. The title of the
status overlay (F8 -> Settings -> Show Status) shows the edition, for example
`Sailwind Co-op 0.14.5 (Thunderstore)`.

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

**Updating:** extract the new archive the same way. Saves and configs are not touched; back up a
custom `avatar.bundle` first. To keep a BepInEx you already have, copy only the
`BepInEx/plugins/SailwindCoop` folder from the archive.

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

**Join:** on the title screen choose **Co-op**. A game on your local network appears under
**Games on this network**; otherwise type the host's address (`ip` or `ip:port`) and press
**Join**. The host's world is sent to you and loaded into a dedicated hidden co-op save slot
(`slot6.save` by default, so your single-player slots 1–6 stay untouched; vanilla slots 1–6
remain selectable in **Co-op -> Settings -> General**). Joining from a loaded world saves it
first and asks before leaving.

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
| `Voice.VoiceEnabled` | true | Enable 3D spatial proximity voice chat |
| `Voice.PushToTalkKey` | V | Hold key to talk in push-to-talk voice mode |
| `Network.AutoReconnect` | true | Automatically try to reconnect after an unexpected drop |
| `Steam.UseSteam` | false | The co-op menu opens in Steam mode |
| `Steam.FriendsOnly` | false | Steam host: only Steam friends may join, and the LAN port is closed |
| `UI.MenuKey` / `EmoteKey` / `GiveKey` | F8 / G / H | Co-op menu, gesture wheel, handing money (also editable in **Co-op -> Settings -> Controls**) |

## Troubleshooting

- **Friends can't connect:** update the mod on both PCs. If a mooring save layout differs, match the game builds too.
  Allow the game through the firewall on the host; over the internet without a VPN, forward UDP 7777.
- **Better Fishing 1.7.2 reports an item mismatch:** install the same Better Fishing package
  on both machines and update the joining player's Sailwind Co-op to 0.14.0.
- **The mod does not start:** check that BepInEx is installed (a `BepInEx/LogOutput.log` appears
  after a start) and that `SailwindCoop.dll` is in `BepInEx/plugins/SailwindCoop/`. If a notice
  appears on screen at start, it reports the game version or the startup error.
- **Other players appear as simple capsules:** modular NPC sailors (`npc:auto`) load automatically
  once the world's shared NPC template is ready, with no extra file needed. For custom Unity
  models, place `avatar.bundle` next to `SailwindCoop.dll` and pick it in **Avatar** (Character
  Studio).
- **Lag:** prefer a wired connection; the host's machine matters most.
- **Reporting a bug:** press **F8** -> **Settings** -> **Logging** before reproducing the
  problem, then attach `BepInEx/LogOutput.log` (or **Export report**) and say which version each
  machine runs. Issues: <https://github.com/pander33/SailwindCoop/issues>.

## Thanks

- **jankykev** — the fork [jankykev/SailwindCoop](https://github.com/jankykev/SailwindCoop),
  whose reports and fixes led to many of the crate, hook, sail, wave and mission fixes in this mod.

## License

MIT, see [LICENSE](LICENSE).
