# Changelog

All notable user-facing changes are documented in this file.

## [0.22.0] - 2027-01-02

- **Everyone must update:** use matching builds on the server, host and all clients.
- **Personal port cargo carts:** each player gets their own storage at the cart, even in a crew. Items you take out can be shared again; purchases and recovered sales keep the correct cart owner, and existing clearly owned cargo moves into its owner's cart.
- **Night shops and returning treasures:** world owners can keep shops and shipyards open at night. Hidden, one-time world items can respawn after a configurable interval (100 in-game days by default).
- **Sailing together:** improved deck cargo movement, anchor and winch behavior when several players share a boat, and smoother waves as groups of ships meet or separate.
- **Ship appearance and prices:** improved synchronization of paint, dirt, sails and ropes on owned ships, including refits; improved shipyard paint and repair pricing, and recovery from interrupted loads with Shipyard Expansion.
- **Fishing and navigation:** improved fishing rods, chip logs, floats and lines when players pick up, store or hand over these tools. More reliable lure changes with Better Fishing.
- **Mission boards and Postal Expansion:** mission offers using the standard market now use shared world prices instead of an individual player's price reports. Improved mission acceptance, crew mission boards and special letter hand-ins.
- **World items and mods:** improved item recognition when joining with several content mods, protection of unavailable saved items, and more reliable timing for collected items to return after saving, restarting or moving a world.
- **Connection reliability:** more reliable transitions between groups of players, fewer lingering item copies and clearer information when connecting.
- **Help and convenience:** view admin help replies in game, use improved admin boarding controls, and eat fully burnt food as in the original game.

<!--full-->
- **Faster server mod transfers:** larger mod collections can transfer in parallel, use less network traffic and reuse matching local files.
<!--/full-->

**Server operators:** back up your world before updating; keep the backup if you need to return to an earlier release.

## [0.21.0] - 2027-01-01

- **Everyone must update:** update the Dedicated server, host, and all clients together.
- **Cloned ship decks & cabin doors:** fixed open cabin doorways blocking passage on cloned Ganjas, remapped cloned deck part options and Junk ratline climb points to the cloned deck, and synchronized ship cabin doors across crewmates, late joiners, refits, and storage or sale resets.
- **FurstMate compatibility:** improved dog purchase recovery across leader changes and reconnects, and matched sleeping sound behavior in FurstMate 0.9.9. Existing ambiguous purchases are not silently refunded or charged again.
- **Item trades:** pending buys and sales retain their ownership and evidence until settlement. Failed sales restore the item when its confirmed location is available; rejected or stale requests cannot transfer unpaid items or pay twice.
- **Steam Relay:** connection cleanup and rejection now track the exact native connection instance, so delayed callbacks cannot close a replacement connection.
- **Server plugins:** fixed registration ownership and shutdown ordering for network handlers, market modifiers, panel callbacks, and required dependencies. Removed or stopping registrations no longer receive new callbacks during cleanup.
- **Automatic server backups:** rotation keeps the configured number of verified recovery points before pruning older archives. An incomplete or corrupted archive no longer displaces a recoverable backup.
- **Hull repair:** pending caulking requests now follow their exact vessel and authority generation; switching simulator or refitting no longer blocks a subsequent valid repair.
- **Caulking and wind:** interrupted caulking requests no longer leave the current ship simulator waiting indefinitely; the client explains why a repair cannot be applied, including when a hull is already caulked. Wind no longer interpolates toward the previous bubble leader after a change of simulator. Weather and wind can still change between bubbles.
- **Mod API and SDK:** improved persistent vessel state, client callback cleanup, server plugin dependency lifetimes, and SDK package verification for mod authors. Stopped plugins cannot leave scheduled work behind, and stale callbacks or permissions cannot carry over to another vessel or multiplayer session.
- **Multiplayer reliability:** vessel handover cleanup now stays with its own session. Help requests handle retries and cancellations without duplicating or removing another report, and text-only fallback gets a fresh reply window.
- **Custom Paintings compatibility:** bounded the in-memory image cache while preserving saved artwork and safely reusing images across reconnects and simultaneous clients.
- **In-game admin help tickets & centered banners:** players on Dedicated servers can submit help requests directly from **Escape -> Co-op -> Request admin help**<!--full--> (with automatic client log and diagnostic attachment on the full edition)<!--/full-->, and operator notices/warnings now appear as a prominent non-blocking centered HUD banner.
- **Sunk-boat cargo, shop buys & private World Pack owners:** fixed sunk boats losing cargo in multiplayer, kept bought items sold after rejoin and unblocked stalled guest purchases, enabled `MissionTimerMode` on Dedicated servers, and restored private World Pack owners' balances and fleets without duplicate starter grants.
<!--full-->
- **Match server mods & Dizzy Mod Synchronizer:** when a strict server refuses extra client mods (`UnknownModPolicy = Refuse`), the full edition offers **Match server mods** to temporarily suppress those plugins in memory via `SailwindCoop.Patcher` without modifying or deleting modpack files on disk. While active, **SERVER MOD MODE ACTIVE** offers **Restore all mods & restart** (a normal restart also restores the full modpack, and hosting is paused until restored).
- **3D Co-op menu version switching:** LAN/Steam rows marked `(ver)` and version-mismatch refusals now open a 3D menu explanation that can switch to the server's official GitHub release in either direction (updating the plugin and patcher together, with manual restart guidance on Wine/Proton).
<!--/full-->
<!--thunderstore:
- **3D Co-op menu version mismatch guidance:** LAN/Steam rows marked `(ver)` and version-mismatch refusals now open a 3D menu explanation naming the server version to install in your mod manager.
-->
- **Client-only mods & display name:** known client-only mods (including `UUVR` / `raicuparta.uuvr-legacy` alongside `HelmVR`) are separated from server mod requirements and allowed even on strict `UnknownModPolicy = Refuse` servers. The BepInEx plugin display name is now **Sailwind Open World & Co-op**.
- **Remote NPC ships in bubbles:** vanilla NPC ships now activate and remain visible when any remote player in the bubble approaches them, even while the bubble leader is farther away.
- Load a solo save and choose **Co-op → Host this game** to host. The **Host a world** and **From Solo...** menus have been removed. Existing world folders stay on disk. An intact, unfinished copy from the old import menu no longer blocks hosting that slot.
- **Guest start mode toggle (`Host's crew` / `Own boat & port`):** hosts can now choose in **Host this game** whether new friends start immediately in the host's crew on the host's boat (**Host's crew**, default) or choose their own starting region and starter boat (**Own boat & port**). Independent guest boats stay separate from the host's solo save on **Save and stop** and carry over into future co-op sessions.
- **Adaptive fast sea sleep (up to 16×):** shared sleep at sea now ramps smoothly from `4×` up to **`16×`** (`4× → 8× → 12× → 16×`) in open ocean by suspending hidden 3D/Crest rendering behind the black sleep screen, using a zero-latency ocean height provider and a moderate `fixedDeltaTime` step (`×2–×3`, still 3.3× finer than vanilla sleep). A full 4.5-hour sea sleep now takes ~40–50 seconds instead of ~2.5 minutes, while keeping distance per game hour, deck cargo, and crew needs accurate.
- **Automatic sleep safety braking:** shared sea sleep immediately slows down near land or other vessels (`8×` / `4×` / `2×`), during heavy storms or flooding (`4×` with full Crest waves), in VR or open menus (`4×`), during vessel handovers (`1×`), or when a bubble leader's CPU cannot sustain `16×`. Storm and proximity exits use hysteresis and step back up smoothly.
- **Server & client sleep tuning:** added optional `server.config.json` keys `MaxSeaSleepRate` (default `16`, up to `24`; set `4` for legacy pacing), `MinSeaSleepRate` (default `4`), and `EnableAdaptiveSleepPacing` (default `true`), plus client BepInEx setting `[Coop] SleepRenderShedding` (default `true`). Server logs now record `[SleepWarp]` transitions and `server.status.json` exposes `sleepWarpMode` and `sleepWarpRate`.
- A friend who joins at your exact position no longer blocks your view. Their body is hidden while your camera is inside it.
- **More mods in open worlds:** with Vittles 1.0.80, Better Stoves 1.0.20, Virtual Crew 0.4.3 or Player Home 1.0.0, recipes and cooking, drinking straight from a pot, hired crews with their wages, and bought tavern rooms are now kept by the server, both on a Dedicated server and when you host from the game. A world that has used Vittles, Better Stoves or Player Home can no longer be opened by an older server.
- **NANDFixes 1.4.4–1.5.0:** boarding, dropping ropes, anchors and shop shelves now work with it in co-op. Everyone should use the same release.
- **Mod compatibility:** planks, bundles and canvas packs from Tent and Plank are now used up when a crewmate uses them, two ships of the same model keep separate Boat Colors paint, Hanging Hammocks keep their rope length after a server restart, and Towable Boats and Shipyard Expansion work after returning to the main menu. Joining waits for modded items such as the Viking Horn to load. Installed mods such as Boat Colors no longer appear as missing at the server join check. HMS Leopard's cutter stays hoisted when delayed movement updates arrive, including after a change of simulator.
- **Sea Life and Random Encounters:** whales and orcas no longer freeze in place when you sail from one group of players to another, players who join or reconnect see the animals that are really there, and encounter whales no longer vanish early for crewmates who are farther away. Encounter fog, storms and fishing bonanzas stay the same for the whole crew when groups split or meet. Joining a server no longer changes who controls wildlife in your solo game; match the server's RandomEncounters wildlife setting before joining.
- **Cargo and hung items stay where you left them:** crates left on a pier no longer jump away or sink when another player sails off, and items on a ship's deck and hooks keep their places after others sail out of range and come back. The same applies to hooks, lamps and other wall items ashore.
- **Hosting over Steam:** friends now see that the host closed the world, not a lost connection, when saving takes longer while the game is busy sending data.
- **Crate contents and shared drinks:** items stored in a crate no longer become unreachable when the crate itself is removed, and taking quick sips while sailing with others is no longer refused with "The item is not ready to use".
- **Saffron and delivery contracts:** mission offices now keep their goods when another player takes over the market, and everybody sees the same contracts. Before, offices could take goods from the market again and again, which left Saffron Island with nothing to sell. Existing worlds get about 15 saffron back for sale once. Accepting a delivery contract now updates office stock together with issuing cargo, even if the player disconnects. Ordinary mail still works without warehouse stock. **Server operators:** back up your world before updating; do not downgrade after accepting contracts with the new server, as older servers cannot replay the new mission records.

## [0.20.2] - 2026-12-29

Stability update on protocol **156**.

- **Ship stability & handovers:** Stabilized ship handovers after server restarts and when sailing near other vessels, preventing ships from freezing in place.
- **Eating, drinking & deck items:** Improved item synchronization for food, drinks, and pickups so consumables and deck interactions work reliably.
- **Player profile persistence:** Your player profile and settings are now stored outside `BepInEx`, so updating or reinstalling the mod no longer resets your character.
- **Menus, deck detection & reconnects:** Improved Escape menu behavior after teleporting, deck detection on hulls, and overall reconnect and admin tool stability.

## [0.20.1] - 2026-12-28

The same mod as 0.20.0 under a new number. The protocol is still **156**: players, hosts and servers on 0.20.0 and 0.20.1 can play together.

- Players of the public beta `v0.20.0-beta.1` could not see that a new release was out, because 0.20.0 has the same number as the beta. They have to update to join.
<!--full-->
- The full edition of the beta now offers this update in the F8 menu and when a 0.20.1 server refuses the join.
<!--/full-->

## [0.20.0] - 2026-12-28

**Everyone must update:** the server, the host and all players. Host a world from the game or join a Dedicated server. Use Sailwind **1.0.7** and matching client and server builds (protocol **156**). Clients of `v0.20.0-beta.1` cannot join and show the same version number, so install this release over them by hand. New worlds use the current profile without gameplay switches; existing incompatible worlds are not changed or migrated.

- Modded boats can use free native save slots through 9999, including 300–322. Extra embark hulls no longer overwrite the primary hull. New multiplayer clones start at 10000. When an older world is opened, its existing clones move to 10000 and above, so ship mods can use the freed slots. A copy of the world is made first (`<world>.before-clone-slots-…`). Settings that a third-party mod saves by ship number outside the co-op world may need to be set again for a moved ship.
- **Ships from mods** can be bought on a server at the price their seller shows. **Host this game**, **From Solo...** and the world pack accept a save with modded ships, launch boats, moored lines and anchors. An object that nothing identifies is left out and named in the log; it no longer stops the import. Not checked in the game yet.
- **Host this game** saves and reloads the current solo game for co-op. **Save and stop** writes progress back to the original slot and keeps the previous save as a backup. **From Solo...** creates a separate copy.
- After a server crash, a purchase, Co-op Guide or starter item can reclaim a belt slot freed since the last checkpoint. The previous item returns to its last confirmed location.
- After an admin resets or purges a player, the new character gets the Co-op Guide and starter items from mods again, and stale crew freight, cargo credit, join requests and mod sidecars are cleaned up (profiles with an active boat rental or native wall/lamp fixtures must settle them first).
- House and ship purchases recheck the buyer's account and funds after server plugins run. Selling a ship from a plugin during the same sale no longer pays twice.
- Shop payments identify the exact goods bought or sold. A sale no longer makes an unrelated item removal permanent after a crash.
- Evacuating a connected player from the server panel sends that player to the chosen pier. Other crew members stay aboard.
- **Server panel, player card:** pick a player to give or take money, give items, move them to a port or to the pier nearest to another player, send a message, or repair, pump out and recover their boat. Every item of the game that has a known start state can be given, and items of mods when everybody online has the same one. Needs the matching server panel.
- **Version offer on join:** when your SailwindCoop or a mod from the server's list has another version than the server, the join screen shows both versions and offers to match the server, also when yours is newer. You can still join anyway unless a mod is required. An automatic reconnect is not interrupted.
- Dedicated server on Linux: a second server can no longer open a world that is already running. Before, both wrote to it and could damage the save.
- **Mod packs outside the game folder** share one co-op profile kept in the game folder: your player identity, avatar, known servers and hosted worlds. A new pack no longer makes you a new player on a server you already played on. A pack that already has its own profile keeps it.
<!--full-->
- **Dizzy Mod Synchronizer:** mod versions taken from a server stay in place. The synchronizer puts its own copies back every time you press Play, which brought the version mismatch back after every restart. The mod now restores the server's versions while the game starts. If you choose another version of that mod in the synchronizer, your choice wins.
- **Restart game now** starts the game with mods again from a mod pack too.
- The full edition can switch to a test version of a server when the release is published under a tag like `v0.20.0-beta.1`.
<!--/full-->
- **Fewer fixed limits:** the server's mod list and the list of players online no longer stop at 64 entries. A host types any number of players from 2 to 250 instead of picking 2, 4, 8 or 16, and **Host this game** no longer stops at 4. A world can be joined with more than 4,096 ships or items and more than 64 purchased houses, and the purchase of any house is shared. This also applies when you continue an existing world, and to Steam friends. A team can hold every player on the server. Not checked in the game yet.
- The network protocol is now **156**: update the server, the host and all players together.
- F8 checks for a deck under the last standing position before returning a swimmer to the boat.
- **Postal Expansion 1.1.4–1.1.9:** the shared mail board, letters and special mail work again. Express mail and letters keep their kind for crewmates, so a crewmate can deliver a letter. Region filters no longer hide offers from others, and urgent, golden and express mail can be handed in at the port.
- **Kemy's Furniture 1.8.1:** shared sinks, bilge pumps and shop displays work as in 1.8.0.
- **Economy Overhaul:** a crewmate can hand in cargo while a member of the same crew with the mod leads the area.
- **Unknown mods:** a player with a mod the server does not know is told that it is not verified for co-op. The server log, the `players` command and the server status name these mods. Server owners can ask such players to confirm, or refuse them (`UnknownModPolicy`), and list the mods they have checked themselves (`ApprovedModGuids`).
- **Player names (optional):** turn on **Co-op -> Settings -> General -> Player names** to see names over other players, also through walls and decks. They are fully visible up to 40 m and fade out by 500 m. Off by default; only your own screen changes.
- **Handing money over** works right next to the other player. With two players in line, the nearer one is chosen.
- Bilge water lies flat for everyone aboard medium and large boats, so crewmates can bail it where they see it. A flooding or sunk boat keeps its state when another player takes over the area, and leaks work on every boat the crew sails. Winch handles, a remote rower's oar and the fallback anchor position now match across players. Not checked in the game yet.
- Distant boats park when they lose their simulator. Clients discard delayed hull updates from the previous leader. Mods no longer inherit a sold boat's data when another boat takes its index.
- **Shared sleep at sea:** the ship now sails on while the crew sleeps and covers the distance of the hours that pass. Time at sea runs 4 times faster instead of 16, so a full sleep takes about two and a half minutes. Running aground or a hard hit wakes the crew. At a mooring, ashore and in a tavern nothing changes. Update the server and all players: with an older client in charge of the area the ship keeps its normal speed. Not checked in the game yet.
- A player counts as away from the keyboard after **20 minutes** without input instead of 2. Until then the crew waits for them to lie down before time speeds up.
- Sleep completion reports the elapsed time and sleeper count to mods. Deck charts above 4,096 marks open read-only and keep the original marks.
- Joining requires an exclusive local profile. A window without a profile leaves the first profile's avatar, name and join settings alone. Use the profile arrows to select a newly available slot. A previous session cannot overwrite the new owner's co-op save or avatar.
- Sailwind 1.0.7 support: recognizes the updated prefab metadata, hooks `BoatMass.FixedUpdate` (falling back to `Update` on earlier builds), and enables the verified native freight and Solo copy checks on 1.0.7 without changing the protocol.

- Host from the game (new, still being tested): **Co-op → Host a world** starts or continues a co-op world inside your game, for yourself, for players on LAN or VPN, or for Steam friends. A co-op world can also be made from a copy of a solo save. The world runs while your game is open; finish with **Save and stop**.
- The **Co-op** page now shows public servers, so a new player can join one without typing an address. The list is read from `servers.txt` in the mod's GitHub repository; turn it off with `Network.PublicServers`.
- The **Co-op** page in the game menu is reworked. **Players** lists everybody online with ping, mute and voice volume. In **Teams** you choose a boat or a player first, then what to do. **Teleport to boat** and **Join again** are on the first page, new invitations and requests are counted on the **Teams** button, long lists turn with the mouse wheel, and selling, giving away, removing or leaving always asks first. **Settings** has a **Voice** tab with the microphone choice and test. Not checked in the game yet.
- Joining and playing on a Dedicated server is now encrypted, including the passcode, player name, admin commands and voice. The client remembers each server's key and asks before joining if the key has changed. Server owners: keep a private copy of the new `server_identity.key` file, which is not part of world backups.
- Dedicated server: after five wrong passcodes or admin tokens from one address, further attempts from it are refused for up to ten minutes.
- Dedicated server: one address can hold at most four unfinished logins, so a single person can no longer keep everyone else out.
- Dedicated server in Docker: the server no longer runs as root. Existing worlds keep working; their files change owner on the first start.
- Dedicated server in Docker: the copy of the world made before a format upgrade is now kept in the world volume, in `backups`. Before, it stayed inside the container and was lost when the container was removed.
- Dedicated server: a single-player `slot*.save` can be imported directly again, with one button in the web panel or with `--import-save <file>` for a new world. The ships, houses, money and belt go to the configured owner, otherwise to the first operator to join, or to the first player if there are no operators. A newly exported World Pack follows the same order.
- **Export World Pack** no longer refuses Sailwind 1.0.6 saves with a moored boat.
- Deck Dice: place a table on any solid surface under the crosshair within 3 metres, including pier edges, slopes and cargo. Nearby boats keep their tables in their own moving frame.
- Deck Dice: the server now keeps the last 200 completed games. The score board shows you the ones you played in, also after reconnecting. The first dice game in a world, with or without a stake, changes the world's storage format, and older server builds can no longer open it. Take a backup before updating if you may want to go back.
- Joining: the server now waits as long for a slow scene load as the game itself does, instead of dropping the player after 30 seconds. If the world changes too much while it loads, the game joins again by itself, up to three times. A refused mod operation of another player no longer interrupts a join.
- Source compatibility: the public development types `LagRelay` and `LinkSimulation`, `LinkIssueKind.PacketLoss` and `LinkHealthMonitor.Advance` are removed. They belonged to the retired peer-to-peer mode.
- Dedicated server on Windows: the server answers player actions sooner. It now asks Windows for a 1 ms timer; before, it read the network only about every 15 ms.
- The regular world save no longer pauses the server while files are written.
- The player who simulates the boats changes less often: a short ping spike no longer moves the role. Items and mission crates created while the role changes are no longer lost.
- Mission Rework: cargo handed in from a port's receiving area is now paid and removed by the server, for the leader too. A partial hand-in keeps the mission open, a stale button no longer abandons the mission, and a crew member's request to abandon a mission is no longer also carried out on their own computer.
- Mod support: **Windicators** 1.2.2 and **ISA_RainCollector** 1.0.2 now work in co-op. Neither has been checked in the game yet.
- Mod support: **Shipyard Expansion** 0.13.1. A refit of a boat with the mod's extra paint slots now reaches the crew and the server. Joining a world no longer moves sails or changes parts of the sanbuq and the jong. Not checked in the game yet.
- The label and weight of a bottle, mug, bucket or barrel now follow its contents when another player changes them.
- Sailwind 1.0.6 clients recognize the updated prefab references and restore the saved rope length when a boat is moored again. This change does not affect the protocol.
- Retired client config keys: `Network.ListenIp`, `Server.AnnounceOnLan`, `Steam.FriendsOnly`, `Steam.JoinId`, `Save.CoopSaveSlot`, `Save.ForceHostSaveOnJoin`, `Save.PauseHostOnJoin`, `Save.AutoSyncEmbeddedWorldOnStop`, `Coop.HostMode`, `Economy.SharedWallet`, `Economy.ClassicHostCarrierTransactions`, `Economy.ClassicLanCartIdentity`, `Economy.ClassicLanCartPeer`, `Economy.ClassicHostRentals`, `Dice.AllowStakes`, `Gameplay.KnockdownByItems`, and `Gameplay.CatchThrownItems`. Old values have no effect. Set Dedicated access and address in the server configuration; choose a treasury when creating a team.
- After a ship is recovered or teleported, its captain sends the crew its sails, anchor, mooring and damage again.
- The unused peer-to-peer transport is removed. Clients that still use its connection key are refused by the server instead of being redirected; update them. Source compatibility: the public types `CoopNet`, `Role`, `LinkState`, `PeerSession`, `SessionMemberInfo` and `SaveTransferSync`, the handshake, save transfer and roster messages of that mode, and `CoopBehaviour.Net` and `CoopBehaviour.SaveTransfer`, no longer exist. The documented Mod API is unchanged.
- Source compatibility: mods that used the retired public `CoopConfig` fields, `HostModeMultiShip`, `HostModeClassicP2P`, or `IsClassicP2PHostMode` must remove those dependencies. This does not change the documented Mod API.
- The current Dedicated server and client must be updated together. The complete native consumption adapter now batches soup input while one confirmation is pending. Eating a strange mushroom durably commits the item and nourishment; the separate temporary effect can be lost when a client disconnects before receiving the result or closes before the vanilla dose completes.

- In first person, your sailor casts a shadow without drawing the character or belt over the camera. This uses the game's shadow settings in both solo and multiplayer.
- Joining or reconnecting to a dedicated world restores nearby players' held items even if the holder keeps still. Private belt contents stay out of the shared item snapshot.
- In multiplayer, the Debug panel requires the host or a dedicated server operator identity, plus local opt-in. The panel responds to operator grants and revocations during play.
- Dedicated admins can run every F8 admin debug operation from any bubble position, whether or not they are the bubble leader: item spawns, time advance, storm placement and port/vessel teleport go through validated server admin commands and replicate to the bubble.
- Team members in different areas can update different mission slots concurrently. Conflicting edits reload the server journal. Recovery fees come from personal reserves when the treasury is shared.
- Added team browsing, open enrollment, requests and invitations to the core dedicated game. Joining cancels personal missions and removes their cargo.
- Added personal, team and public goods, with transfers and configurable sale and pickup permissions. Back up your world before upgrading to Schema v5.

### Added

- **Standalone Dedicated `.NET 10` WorldServer (`SailwindCoop.Server`):**
  - Sail separate ships across different archipelagos simultaneously on one standalone server.
  - Spatial **Bubble Authority** clustering (`~900..1350 m` merge/split hysteresis), `Parked` tracking for unoccupied ships, horizon `FarBoatState` silhouettes (`~6500 m`), wave-phase prewarm (`~2400 m` with `CrestPhaseSlewer`), `VesselHandover`, and `1500 ms` leader failover.
  - Valheim/Minecraft-style world lifecycle: auto-generated `server.config.json` next to the launcher (`--world <dir>` self-contained mode for Docker), read-only inspection of vanilla saves (`--inspect-save`, `--inspect-save-json`), automatic regional starter worlds (`alankh`/`emerald`/`aestrin`), **Export World Pack**, binary WAL persistence with automatic checkpoint pruning (`CheckpointKeepGenerations`), `world.lock` (`FileShare.Read`), atomic `logs/server.status.json` (`--status-file`), `SIGINT`/`SIGTERM`/`SIGHUP` graceful shutdown, and console/remote `WorldAdminEnvelope` commands (`players`/`list`, `status`, `save`, `pause`, `kick`, `ban`/`unban`/`bans`, `op`/`deop`/`ops`, `whitelist`, `modapi`, `plugins`, `drain [on|off]`, `stop`) plus in-game **F8 -> SERVER ADMIN**.
- **Unified 3D `Co-op` join (`Join by address`) & `[Server]` discovery:** live UDP `LanBeacon` `[Server]` entries, Steam friend `[Server]` Rich Presence (`srv:<host>:<port>`), live player-count pinging on saved bookmarks, and inline `Passcode` prompt directly on the native 3D scroll.
- **`SailwindCoop.ModApi` & `.NET 10` `ISailwindServerPlugin` SDK:**
  - Public mod networking and persistent-state API identically exposed in both client editions: zero-dependency `Tools/ModApiSdk/CoopModBridge.cs`, typed `SailwindCoop.ModApi` (`ModPayloadWriter`/`ModPayloadReader`, `IModCoordService`, `IModEntityService.TrySetItemPoseSafe`/`RegisterCustomPrefabs`, `AcquireVesselLink`, `ModFaultTracker`), and `SMC3` capability negotiation (`ClientOptional`, `SessionSymmetric`, `WorldCritical`).
  - Wire messages `223..228` supporting reliable (`<= 16 KB`) and non-upgrading unreliable (`<= 900 B`, `1..4000 m` proximity) packets, 5-scope WAL-backed `ModStateStore` (`Global`, `Vessel`, `Item`, `Player`, `Scene`, `SMA1` sidecar, `WalOpKind 18`, CAS transactions, `OwnerOnly`/`BubbleOnly` visibility), and signature-checked SHA-256 non-executable `ModStreamChunk` (`228`, `<= 1 MB`).
  - Optional `.NET 10` `ISailwindServerPlugin` modules isolated in collectible `AssemblyLoadContext` (`Server/Plugins/ServerPluginLoader.cs`) with economy, item, state, and packet-relay guard hooks (`EnableServerPlugins`, `server_plugins/`).
- **Fast in-place reconnect:** Dedicated clients can resume a matching loaded world within 300 seconds. Dedicated checks the world identity and template SHA-256, falls back to a full join when the loaded scene is incompatible, and stops automatic retries when the server shuts down.
- **Detached Dedicated world needs stay frozen:** a client disconnected from a dedicated server no longer loses food, water, sleep or other needs while it remains in the server's world copy; the server's saved character values are restored on reconnect.
- **Structural 3D audio occlusion (`Audio.SoundOcclusion`):** muffles crew actions, footsteps, ship gear, and proximity voice chat through hull decks, cabin walls, closed hatches/doors, and island buildings (toggleable in **Co-op -> Settings -> Audio** and **F8 -> Settings**).
- **Third-person local avatar & native-only procedural animations/IK/overlays:** your own sailor is now visible in third-person and detached/free-camera views, and all avatars build strictly from native game NPC parts (`avatar.bundle` removed) with calibrated `SyntyRigMap` + `AvatarPoseMath` 360-degree directional gait, two-bone `AvatarArmIk` (steering wheel spokes, winch cranks, bilge pumps, oars, brooms, large items, eye-level instruments), and pure-C# `AvatarActionOverlays` (eating, drinking, pipe smoking, tool strokes, oar rowing, fishing rod cast/reel, rigging climb, item catch, instruments, mooring hauling).
- **Multi-instance slot isolation (`LocalInstanceSlot`):** OS lock-file slot allocation gives concurrent local game copies separate cryptographic identities and personal co-op profiles.

### Changed

- Enabled cross-patch joins within the same `Major.Minor` Sailwind release line (`0.41.1` / `1.0.x`), while validating `SaveLoadManager.gameVersion` and the shared prefab catalog (`SharedPrefabRegistry` / `JoinWorldManifest`) before loading a guest save slot.
- Hardened `ModSync` automatic `BuiltInExcludes` (`HelmVR`, `DropSafety`, `EasySweeper`, `ReceiptAlert`, `Voyage Recorder`, and `New Beginnings`) so local VR, QoL, and startup-only plugins are not flagged as mismatches.

### Mod Compatibility

- **Sailwind Radio 1.7.3 (`local.sailwind.radio`):** host-authoritative device/playback state and stack chains (`RadioState`, `RadioRequest`), guest action/knob/stack relays, late-join track metadata, and 48 kHz stereo Opus audio streaming (`RadioAudio`).
- **Custom Paintings 0.2.4 (`com.skeptic043.sailwind.custompaintings`):** runtime `PaintingPicture` attachment, client `RandomPictures` suppression, slideshow/fit/rotation/filter/background sync, and SHA-256 cached image chunk streaming.
- **New Beginnings 1.9.1 (`com.skeptic043.sailwind.newbeginnings`) & Voyage Recorder 0.4.7 (`com.skeptic043.sailwind.voyagerecorder`):** automatic host `OffshoreHold` release when guests board the starter boat, deterministic shared world `GameId` seeding from `DiceJournal.SaveKey`, and `BuiltInExcludes` handling.

### Performance, Visual Sync & Fixes

- **Dedicated and Embedded economy:** Concurrent market trades are reconciled on the server. Financed cargo stays protected through economy leader changes, and the previous leader receives the latest Economic Events state. The server persists mission payouts before notifying players, and shelf purchases retain their original restock time when another player loads the shop later.

- **Smoothness & visual sync:** decoupled 1–2 ms server network polling from 20 TPS `WorldServerHost.Tick` with monotonic `CurrentLogicMs`, preserved neutral steering wheel rest rotation and improved rotary winch/pump/anchor/mooring motion, added `SupportPoseBuffer` & `PlayerPlaybackClock` smoothing, improved `NpcBoatSync` & `FarBoatRenderer` sail/pose transitions, stabilized `ServerDiceEngine` & `DiceTableView` presentation timing, sustained remote oar/broom/instrument visuals, moved item drop ground probes off blocking frames, and enforced forward-only `CrestPhaseSlewer` wave prewarm alignment across bubble merges/failovers.
- **Client bilge water visual level (`BilgeWaterVisualMath`):** smoothly slews guest bilge water levels and aligns `BoatDamageWater` rotation to the world horizon.
- **Crest float offload & item AOI hysteresis:** offloads calm ocean-floating item bobbing to clients' synchronized Crest sea (`ClientFloatingOnCrest`) and applies distance-based AOI hysteresis (`<= 30 m`, `30–90 m`, `> 90 m`) on host item updates to cut bandwidth and CPU overhead.
- **Mission journal & UI/physics fixes:** fixed 5-slot mission journal synchronization (`MissionSync.Slots = 5`), restored cursor and `MouseLook` state cleanly across native 3D/F8 menu transitions, and fixed multi-instance vessel body pose/slot isolation.
- **Sitting and leaning on a sailing boat:** sitting down, leaning, the deck-return point of boat recovery, dice-table placement and the Debug panel port teleport no longer break after another boat sails close by.

## [0.14.5] - 2026-12-23

Sailwind 1.0.6 support. Wire protocol **132** is unchanged. Update both host and guests to **0.14.5**.

### Fixed

- Hosting and joining work again on Sailwind 1.0.6. The game now saves the length of each mooring rope,
  and 0.14.4 did not recognize the new save layout and disabled co-op.
- Joining a host that never answers the compatibility check now ends with an explanation after 20 seconds
  instead of waiting forever. A 0.14.4 host does this to a guest on Sailwind 1.0.6.

### Compatibility

- Sailwind 1.0.6 restores saved moorings differently from 1.0.5, so the two cannot join each other. Use
  the same game build on every PC.

## [0.14.4] - 2026-12-22

Fixes only. Wire protocol **132** is unchanged. Update both host and guests to **0.14.4**.

### Fixed

- A crate with an item put into it (for example a hook or a lure) no longer slides or flips, and no
  longer ends up in a different place on the host and on the guest.
- An item taken out of a crate by another player now leaves the crate on every screen.
- Players are no longer knocked down while sailing by crates, stored, attached or resting items on
  deck that nobody threw.

## [0.14.3] - 2026-12-21

Classic player-hosted co-op for Sailwind 1.0.5 and compatible 1.0.x patches from 1.0.3 onward.
Wire protocol **132** is unchanged. Update both host and guests to **0.14.3** to enable all new
mod compatibility integrations. This release does not include a standalone dedicated server.

### Mod Compatibility

- **Kemy's Furniture 1.8.0:** Added host-authoritative sink liquid transfers (bottles, kegs, kettles,
  soups) and synchronized portable bilge pumps when both sides run the published 1.8.0 release and
  asset bundle; shop display previews now use shared meshes without mutating registered furniture
  prefabs, and join diagnostics explain missing/mismatched `kemyfurnitureassets` bundles.
- **Better Fishing 1.7.2:** Fixed shared-mesh join rejections across stock crate prefabs (slots 802
  and 806–808), synchronized client lure swaps and host-authoritative fish crate sealing
  (`HammerCrateSealer.SealCrate`), bracketed rod-hook Harmony priorities alongside `HooksHangMore`,
  and added shared shop/price config checks.
- **HooksHangMore 2.3.1:** Added client postfix guards so hooked-rod fishing catch rolls and
  hanging-food drying simulate on the host only.
- **PowerfulOar 1.1.5:** Added co-op adapter forwarding `Q`-key reverse rowing thrust to the host
  and authoring the Bone Island BFO 5000 display item on the host when picked up by a guest
  (clearing unpicked local copies across the crew).
- **Windicators 1.2.2:** Added `WindicatorsCompat` to unlock `WindiBridge.AutoLevel` while carried
  by a remote player and reconcile `InvSwitcher.toSwitch` visuals across remote pickups, drops,
  wall attachments, hanging telltales and disconnects.
- **ISA_RainCollector 1.0.2:** Added `RainCollectorCompat` to rebind `rainAudioSources`,
  `swUISoundPlayer` and the Al'Nilem well collider across scene reloads and reconnects, keep rain
  collection host-authoritative, and relay well refills immediately through `ItemSync`.
- **Audited out of the box:** Verified **All Sails in All Shipyards 1.0.2** and **BetterDrag 1.4.0**.

### Fixed

- `ItemSync.ApplyScalarState` now refreshes `ShipItemBottle.UpdateLookText()` and `UpdateMass()`
  when replicated bottle/barrel liquid scalars change, keeping tooltips and boat cargo weight in
  sync after remote refills and pours.

## [0.14.1] - 2026-12-20

Classic player-hosted co-op for Sailwind 1.0.5 and compatible 1.0.x patches from 1.0.3 onward.
Wire protocol **132** is unchanged. This release does not include a standalone dedicated server.

### Fixed

- Fixed a startup error that disabled hosting and joining on Sailwind 1.0.5 even when the game
  had a compatible anchor update. The shipyard guard now recognizes both branches to the same
  instruction without disabling the rest of the anchor physics.
- Restored guest mooring throws on 1.0.5 without creating a second attachment while waiting for
  the host. Shipyard work preserves anchors on other boats.

### Compatibility

- Hosts and guests should update to 0.14.1. The patch number alone no longer blocks joining.
  Each side checks the native hooks, save behaviour and actual ordered dock table; existing
  world item and save checks remain in place.
- Sailwind 1.0.4 and 1.0.5 restore saved moorings differently and cannot join each other. Use
  the same game build if this check fails.

## [0.14.0] - 2026-12-17

Sailwind 1.0.3 compatibility release for Classic player-hosted co-op over Steam, LAN or VPN.
Wire protocol **132** is unchanged. This release does not include a standalone dedicated server.

### Fixed

- Restored the title-screen Co-op button in Sailwind's updated Settings layout. The pause menu opens the game's Settings and Recovery pages and restores its controls if a page fails to open.
- Refitting a boat in co-op no longer resets unrelated anchors. Guests can see a mooring throw without creating a duplicate rope attachment while waiting for the host.
- Stock Better Fishing 1.7.2 can use different names for identical tool meshes. Joining with this release accepts the eight known matches; real item conflicts still block entry.

## [0.13.0] - 2026-12-06

Everyone must update to wire protocol **132**. Supports Sailwind 0.41.1 and 1.0.

### Added

- **3D spatial proximity voice chat** over LAN, VPN and Steam: push-to-talk (`V`) or open-mic voice activity detection with RNNoise noise suppression, Opus 48 kHz audio with packet-loss recovery, extended shout range (`Voice.VoiceShoutKey`), underwater muffling, microphone loopback test, per-crewmate mute and 0–200% volume controls (`voice_peers.txt`), and speaking crewmate visuals (mouth sound-wave rings with `Always`/`Shout only`/`Off` setting, natural head micro-nods, hand-cupping shout gesture, underwater air bubbles, and cold-weather speech vapor).
- **Modular NPC sailor customization & live 3D Character Studio:** customizable 17-slot Synty sailor outfits and whole-body/per-part colors (`outfits.txt`), default `npc:auto` without requiring `avatar.bundle`, live in-place restyling, and automatic look differentiation for colliding default/legacy NPC skins.
- **Native 3D Escape pause menu & unified 3D Co-op Settings:** pressing Escape in a loaded world opens a native 3D pause menu (`Resume`, `Pause world`/`Resume world`, `Co-op`, `Settings`, `Quit Game`); **Co-op -> Settings** provides `General`, `Audio` (separate crew footsteps/work, emote shouts, crew instruments and voice chat levels) and `Controls` (remapping all co-op keybinds with conflict detection), and **End session** / **Disconnect** ask for confirmation in the 3D Co-op menu.
- **Dedicated hidden 7th co-op save slot (`slot6.save`):** guests now write the received host world into slot 6 by default (`Save/CoopSaveSlot = 6`), keeping single-player slots 1–6 untouched (vanilla slots 1–6 remain selectable).
- **Crew atmosphere, poses & deck life:** targeted **Sit** (`Coop/SitKey`, including pier decks, placed crates/barrels and cross-frame pier↔boat↔boat seating) and **Lean** (`Coop/LeanKey`, railing or wall/mast), `Cheers!` mug-clinking gesture, eye-level spyglass/quadrant poses, live 3D chart navigator cursor/ruler & lean, 3D crew footsteps/splashes/action sounds (axe, knife, hammer, oakum, bilge pump, oars, rod, broom, charts, rigging, mug heat, yawns/snoring/hunger), pipe smoke & embers, wet drips, drunk sway, and cold-weather breath vapor.
- **Mid-air item catch & shared hot springs:** click Pick Up with an empty hand to catch thrown items mid-air (`Gameplay/CatchThrownItems`) instead of getting knocked over; hot springs (onsen) entrances now sync open state across late joins, prevent double payment, and display `Open`.
- **Connection convenience & diagnostics:** recent/pinned host bookmarks (`SailwindCoop.hosts.txt`), automatic reconnect on unexpected drops (`Network/AutoReconnect`), failure hints, compact link-health warning banner (`Network/ConnectionIndicator`),<!--full--> optional GitHub update check (`Updates/CheckForUpdates`),<!--/full--> and per-message traffic counters in Debug / Export report.

### Changed

- Increased default `Server.MaxClients` from `4` to `10` (up to 10 guests plus the host).
- Upgraded item operations to field-level delta requests merged on the host against live state (drinks, ingredient spoilage, lamp oil, candles, additive salt consumption, durable cargo trade checkpoints).
- Hardened join compatibility checks before writing the guest slot (`PrefabsDirectory` slot/type validation, required boat/world checks, staged temporary load).

### Mod Compatibility

- **Vittles 1.0.70-beta & Better Stoves 1.0.20:** host-authoritative cutting, skillet/bowl cooking, dry dough and cooked rice balls, soaking salt meat & brine tipping, pot/mug pours and boiler ladling, oven doors, baking, mills, jars, casks, food crate sealing/labeling, poultry feeding & egg collection, late-join item state sync, and 10 shared simulation/shop settings checked at join.
- **Dizzy.Clothesline 0.3.22:** tie, untie, hang, release and spread sync with late-join snapshots and 4 settings checked at join.
- **BetterPorts:** fixed-folder bundle verification (`Better Ports/`) and bidirectional Fort Aestrin dry-dock occupancy sync.
- **Crystal Isles Sail Pack (Gaff Pack), MooringLineFix & NANDCommand:** bundle/sail-135 validation, suspended guest mooring restore cache, and host-restricted world-mutating console commands.
- **BetterTradeBook, Economic Events & Virtual Crew:** host-staged bulk/cart trades with separate co-op checkpoints, synchronized port event schedules, and guest bail/supercargo relays with per-world crew profiles.
- **Better Fishing, Better Storm, Climate, Hanging Hammocks, Alarm Clock, TimeScale, Throwing Hooks, Sail Customization, Sea Life, Terra Incognita, HelmVR, Mission Rework, Economy Overhaul 1.2.2 & Sailor's Keepsakes 1.1.0:** dedicated adapters, shared settings checks, and live pole-height sync.
- **Ship Shuffle 1.0.4, Shattered Seas & Scrambled Seas:** guests restore saved berths and embedded maps without local XML export conflicts, bundles reuse across scene reloads, and required boat/region checks run before writing the guest slot.<!--full--> Mod sharing omits Scrambled Seas map exports, and Shattered Seas requires its original folder for automatic installation.<!--/full-->

### Performance & Stability

- Added 4-channel LiteNetLib packet routing (`Interactive`, `Market`, `BulkState`, `FileTransfer`), paced world-save chunk delivery, Steam MTU tuning (`1150`) and 512 KB socket buffers.
- Hardened atomic save writes with OS/antivirus lock retries, `FlushFileBuffers`, `.prev` swap, backup rollback and off-thread save compression before pausing the world.
- Reduced hot-path GC allocations and CPU time across item puppets, instruments, raycasts, control states, audio lookups and inactive compat adapters.

## [0.12.2] - 2026-11-28

Requires Sailwind 0.41.1. Wire protocol 118 is unchanged. Update the host and all guests
to 0.12.2 for hatchet and mooring sync.

### Changed

- Hatchet actions sync the wooden item being broken up and the firewood it yields. Guests wait
  for the host to confirm removal. Firewood spawned on a moving deck stays with the boat, and
  simultaneous chops of the same item produce one batch.
- Dropping a freshly untied mooring line follows the game's new rule. It can automatically tie
  to a bollard strictly less than one metre away. A targeted throw still uses the chosen bollard.
- Floating finds use Sailwind 0.41.1's native save registration. The co-op fallback still
  assigns an ID when a spawner leaves an item unregistered.

## [0.12.1] - 2026-11-26

Requires Sailwind 0.41. Wire protocol 118 is unchanged, so 0.12.0 and 0.12.1 can connect.
Update the host to get the world save recovery fix.

### Fixed

- A failed world save no longer leaves the save manager busy. The game writes to a temporary
  file before replacing the primary save and rotating backups, so a serialization failure
  leaves the previous save intact. A failed slot must save successfully before it can be sent
  to a guest or used by Save and Join.
- Crate inserts and withdrawals wait for the item and crate physics to be ready. A superseded
  request returns the current state to the guest, and compound operations wait for newly
  created crate items to initialize before applying their results.
- A mooring line held by a guest no longer reattaches itself when it passes a bollard on the host.
- Finishing shipyard or broom input restores the interaction state so later actions can be relayed.

### Performance

- Settled item copies skip redundant transform and physics work. Knockdown checks skip stationary
  items, and wind totems no longer need periodic scene scans while idle.
- Broom strokes are batched before encoding the dirt texture. Control sync and network sends
  reuse buffers to reduce per-frame allocations.

## [0.12.0] - 2026-11-25

Everyone must update to wire protocol 118. Requires Sailwind 0.41. The host checks the installed
game version before transferring the world.

- Shipyard paint colors sync across the crew and late joiners. Painting alone preserves the
  existing sails, and an early exit rejected by the shipyard keeps the local preview active.
- Brooms and shipyard orders sync dirt on every cleanable hull surface. Partial orders carry
  only the cleaning steps reached and the repair actually performed.
- Dropping a mooring line near a bollard relays the selected target to the host, which waits for
  that bollard to load.
- Random floating finds spawn on the host and keep their long-range visibility for guests.
- Guests apply queued shipyard and dirt updates after loading the host's world.

## [0.11.0] - 2026-11-22

Everyone must update to wire protocol 116. Requires Sailwind 0.40 or 0.40.1.

### Co-op and mod compatibility

- **Player Home:** home/tavern ownership syncs on join and live claims; host owns sidecar saves and item restore (items replicate via `ItemSync`), and 8 claiming/radii settings are checked at join.
- **BetterNPCBoats:** host simulates the 30 pooled regional fishing boats and streams poses, lanterns, crew visibility and sail animation to guests.
- **RandomEncounters:** host drives encounter generation; guests receive synchronized Dense Fog, Fishing Bonanza (seagulls + catch boost), Intense Storm wave/lightning/rain overrides, asset-bundle wreckage and SeaLifeMod whales (including on late join).
- **HMS Leopard:** bell, lower/upper/quarter gunport groups, cannons and carriages (single and broadside), cutter launch/hoist, cutter rowing and late-join snapshots now sync across the crew.
- **Save Cleaner, Deep Ports, ModSaveBackups & Shattered Seas Expansion:** audited and documented in `MOD_COMPATIBILITY.md`.

- **BetterStoves:** soup ladled into a mug now syncs nutrition, temperature, steam and spoilage across the crew, and stove/firewood settings are checked at join.
- **Boat Colors:** live hull, roof and trim repaints sync across all players and late joiners, and custom sail color settings are checked at join.
- **Tent and Plank:** client wood-plank hull repairs, bundle unbundling, pallet cutting and canvas tarps (tie, repair, untie) now sync with the host. Tarp updates carry only tarp records and never reset other players' cargo condition or half-placed tie spots; the host's tarp set wins if two players edit at once. Tarp knots no longer shift deck button indices, and shared repair/tarp-wear settings are checked at join.
- **Sailor's Keepsakes:** sword/helmet/lamp racks, incense burner smoke and Mjolnir storm summoning now sync across the crew. Mjolnir calls the storm around the player who raised it, nearby crewmates see the lightning and hear the thunder, and the cooldown starts only when the host confirms the call. Hidden treasures appear for everyone; the first player to pick one up takes it for the whole crew, and it becomes a normal shared item.
- **RadRefinements:** continual rowing, knife container-to-firewood cutting and belt slot swapping now sync cleanly on clients.
- **Kemy's Furniture & BetterTables:** `AutoLeveler` pose changes broadcast to the crew, and `BetterTables` tabletops re-level when carried by a crewmate.
- **MoreSailwindSails & SimpleTides:** dynamic winch mounts refresh `ControlsSync` automatically, and `ForceSheetFallbacks` plus `SimpleTides` sea-level settings are checked at join.
- **FreeCameraAndWaterCollision:** Photo Mode time-of-day previews stay local without fighting `EnvironmentSync` (the crew's clock keeps running while the host is in Photo Mode), and host pause defers controller restoration until free camera exits.

### Performance and smoothness

- Sub-millisecond playback clocks (`double`) and frame-jitter damping in `PlayerPlaybackClock`, `HingePlayback`, `NetTransform` and `ItemSync` reduce avatar and boom stutter on 60–165 FPS displays.
- `NetClock` filters asymmetric RTT spikes and limits clock offset steps per sample; `BoatSync` streams active/occupied boats at 30 Hz with physical linear velocity and idle unoccupied boats at 2 Hz.
- `CrestWaterSync` compensates snapshot age for wave crossfade and prevents premature local wave-cycle rollover on clients.

### Fixed

- **Belt withdrawal on boats:** pulling heavy items (barrels, oakum kegs) from a client's personal belt while aboard a boat no longer violently jerks or launches the ship. Client-authored held items now spawn directly as held boat puppets with temporary concave `MeshCollider` templates disabled, `ItemRigidbody.Start()` restores walk-collider parenting before `BoatMass` registration, and `BoatMass.UpdateMass()` guards against uninitialized or out-of-frame item proxies.
- **"Save and join" & pause lifecycle:** joining another session from `Escape -> Co-op` no longer freezes the clock before saving, and session teardown/reloads reliably restore `Physics.autoSyncTransforms`, `GameMenuPause`, belts and wallets.
- **Dice table (3+ players):** leaving a lobby after a rematch keeps `Seat` and `FirstSeat` aligned across all players.
- **UI & input:** releasing a sticky-clicked control during a world pause or knockdown no longer re-enables player movement prematurely; closing F8 preserves in-game UI cursors; IMGUI panels snapshot Layout/Repaint state cleanly.
- **Items & world sync:** disconnecting with held/belt/hooked items restores `detectCollisions`, colliders and visuals; hanging a lantern on a hook as a client preserves joint flags; late join during shared sleep no longer aborts tavern or exhaustion sleep; timed-out sail repair deltas no longer double-apply.
- **Transport bounds:** packet deserializers validate counts and lengths before allocating memory.

## [0.10.0] - 2026-11-19

Everyone must update to wire protocol 113. Requires Sailwind 0.40 or 0.40.1.

### Added

- Any player can pause or resume the shared world from the Escape menu or F8. Opening the
  Escape menu in co-op leaves the world running.
- F8 Debug has controls for food, water and sleep needs.

### Fixed

- Players already in a session receive a new guest's avatar choice when that guest joins.
- Recovering from a knockdown during a world pause restores movement when play can resume.
- The movement stick no longer triggers diving while the Escape menu is open.
- The world pause freezes player needs for the whole crew.
- Guests can weigh the anchor with the winch. The winch now follows the host's rule for when the
  rope can be pulled.
- An anchor a guest lets go of falls normally. Pickup and drop clear stale ground contacts, and
  the host accounts for the drag that would have decayed while the guest carried the anchor.
- A crate or other cargo in a guest's hands no longer passes through walls, the hull or other
  cargo, and cannot be put down inside them. A crate left inside the hull could roll the boat
  over or spin it.
- Guests now bump into cargo lying on deck and can stand on crates, as in single player.
- Nobody can push a boat while carrying cargo, the host included.
- Shared sleep keeps the regular physics step to reduce abrupt hull motion during time acceleration.
  A stalled world clock wakes the crew automatically. Players can also leave shared sleep with
  Escape or the usual bed controls. During a manual world pause, use the menu to resume first.
  Clicking in F8 leaves shared sleep active.
- Shared sleep measures the host's actual simulation rate for guests' needs. At low frame rates
  the crew can sleep for the full in-game duration while the world clock is progressing.
- Shared sleep stops changing guest needs when host updates go stale. If the updates never
  resume, guests wake and regain movement even when the last update reported a pause.
- Loose cargo aboard stays kinematic during sleep, including cargo the network releases from a
  player's hands. Its weight still counts, and the normal drop correction limit applies when
  physics resumes. Mesh cargo released during sleep regains its normal dynamic collision mode
  when it thaws.

## [0.9.0] - 2026-11-16

Everyone must update to wire protocol 111. Requires Sailwind 0.40; 0.40.1 is supported.

### Fixed

- Remote players recover more smoothly after delayed snapshots, including when boarding or
  stepping ashore. Held items follow the player's position correction.

### Co-op and mod compatibility

- Food-debt refill and the food and water cost of running and swimming use a 60 FPS reference
  during co-op. Toggle frame-rate normalization under `Coop.NeedsFrameRateFix`. Food and water
  drain is 30% lower for every player in co-op, including during shared sleep.
- MusicMod and Viking Horn send the crew's instrument sounds.
- HooksHangMore shares attachments for items and anchors, including when a guest joins mid-session.
- Sail Damage shares the host's sail damage and applies guest repairs on the host.
- Postal Expansion shares the host's mission board and special mail, including letter drop-offs
  and gold rewards. Guests need the host's Postal Expansion version for these features.
- FurstMate shares the host's pets, including feeding, commands and purchase or taming requests.
- Guest repairs retain the full amount of work while host damage updates arrive. Separate-wallet
  dog purchases keep their recorded charge and recover the host's result when the buyer rejoins
  the same world.
- Sustained music follows the actual item holder. A newer attachment replaces pending work
  for either the item or its hook. Postal boards preserve the selected cargo count and price.
  Confirmed letter drop-offs show the delivery dialogue even if the letter has left the trigger.

### Economy Overhaul 1.2.0

- Trade offices belong to the host, like loans: guests can use an office but cannot convert a
  house, buy upgrades, move treasury money, pay wages, hire crew, move the clerk or manage the
  trade fleet. What the host does at an office (upgrades, treasury, the clerk, free carts) appears
  for guests within a second.
- A unique item a guest buys at a trade office appears for everyone.
- Clearing the host's trade offices also clears them for guests.
- Early resale in the trade book uses the original purchase identity. Unconfirmed guest sales
  are retried when the guest rejoins the same world.
- Resizing an attached plank or pole is shared with the other players.
- A mission a guest takes with fewer crates than offered gives the reduced reputation and port
  capacity, as in single player.
- Economy Overhaul's "Prepare to uninstall" works only on the host.

## [0.8.0] - 2026-11-07

Everyone must update to wire protocol 106. Requires Sailwind 0.40; 0.40.1 is supported.

### Performance

- Shared Economy Overhaul markets use a separate reliable channel, so a delayed market snapshot
  can no longer block item and boat events in the gameplay queue. Repeated snapshots skip unchanged
  price reports and retry missing markets individually.
- Optional market, credit, mission and sail data goes only to machines that support it. Hosts
  without Economy Overhaul skip its credit and ownership scans.
- Consecutive item creations and removals share a registry rebuild during a network poll.
  Guests bind incoming item IDs immediately and reuse one scene lookup for the boat and house caches
  during a burst. A failed purchase confirmation is retried independently of the rest.

### Fixed

- Sailwind 0.40.1: the host no longer searches the whole scene every second for each moored rope.
  The game now keeps moored ropes outside the dock, and the mod finds the dock through the rope's
  spring instead. Works on both 0.40 and 0.40.1.
- Economy Overhaul: guests running the mod cannot open, use or sell the host's financed cargo, including new loans
  made after joining. Refused actions no longer charge the host or forgive a sale's unpaid debt.
  The Kicia altar also refuses financed cargo on guests before sacrifice effects or consumption.
- Market stock and currency rates reconcile immediately after a trade acknowledgement, including
  replies with no changed values after compensating crew trades.
- Returned or seized boats ignore late movement packets instead of becoming frozen copies again.
- Refused shop sales leave shared items in place. Economy Overhaul shelf purchases sync regardless
  of patch load order, and a guest's buyback clears the seizure in the host's save.
- Paid shop purchases still sync if a later market or UI update fails. A guest can resell an item
  before its host id arrives and the host removes it once the purchase is acknowledged.

- Passing or dropping a fishing rod preserves its latest fish, line state and simulation timers
  before the new owner starts simulating it.
- Reordered player and held-item poses preserve short visits to another deck, including a return
  to the original support. Carried anchors and mooring parts retain their previous support until
  the carrier's playback reaches the crossing.
- A stalled pose history resumes from fresh snapshots instead of blocking movement. Historical
  held poses reach other observers even when the host has already played them.

- Shipyard Expansion: sail angle, jib flip and sail texture now follow a refit to the whole crew,
  and a guest's refit no longer leaves the host's save with the previous sails' settings.
- Towable Boats: towed boats no longer drop out of sync for guests during a shared sleep, and a tow
  line is tied to the right cleat on a moving boat.
- Anchor Improvements: an anchor thrown by a guest now flies for everyone instead of dropping at
  their feet.
- Economy Overhaul: a guest no longer pays the host's loans or loses the host's ships to them; loans,
  rentals and bankruptcy are the host's. Ships rented, returned or seized change owner for the whole
  crew. Trade book purchases and sales of a guest, in bulk and through hired carts, reach everyone.
  Mission modifiers survive a guest's accept, and a guest's plank repairs and pole bracing work.
  Markets, prices, demand events and currency rates are the host's for the whole crew, and a guest's
  trades change them, so the shared wallet can be used with the mod.

- Bilge pump handles now show the operator's actual movement to the crew. Holding the handle still
  leaves it still, and guests drain water at the rate they actually pump.
- Guests see a deck hatch start moving as soon as they click. The host still confirms the hatch
  state and its walk collider.
- Held items use the same playback time as their remote carrier. The host forwards the original
  sample time to keep hands and carried objects together.
- Ship movement, rudders and booms use adaptive playback on guests. The crew and their held items
  change support at the recorded time when stepping between the deck and shore.
- Fishing rods and chip logs synchronize from join. Bobbers and lines follow the original sample
  time and older packets cannot rewind a newer sample.
- Instrument playback stays continuous when ownership changes. A delayed drop state cannot
  overwrite a later pickup, and reordered player poses preserve brief intermediate deck crossings.
- The host spreads a guest's rowing and pushing over physics steps, preserving the effort and
  torque of short strokes and holding the point of application relative to the hull.

### Added

- The joining player is told when a setting of another mod that changes the shared world differs
  from the host's (Shipyard Expansion, Towable Boats, Anchor Improvements, Economy Overhaul), in the
  F8 Mods section and the log. The join goes ahead. A guest with Economy Overhaul joining a host
  without it is warned that the mod will treat the world as a first installation.
- Export report lists plugin DLLs that the loader did not start.
- Liar's Dice for 2–5 players, selectable by the table owner in the lobby alongside Three Rounds.
  Start with five dice each, raise a bid or call a bluff, and lose one die when wrong; the last
  player with dice wins. Ones are not wild.
- Hold P or the right mouse button in close view to peek at your own dice. Other hands are
  sent only when a bluff is called. All hands stay visible until the crew starts the next round.
- Liar's Dice uses the existing stakes, pause, reconnect and match journal. Old journals remain
  readable; new journal files store the game mode.

## [0.7.1] - 2026-11-04

The protocol is still 96: 0.7.1 plays together with 0.7.0, but updating is recommended.

### Changed

- The mod costs about half as much frame time on the host and a third less on a client.
  The periodic searches through the whole scene for items, lights, wind orbs and boat hulls
  are gone, and the longest frames on the host are about 3 ms shorter.
- The mod's hooks that run every frame no longer make garbage on each call, so the game's
  garbage collection, a short hitch of a few milliseconds, should come less often, most of all
  on a client.
- A message to every client is written once instead of once per client, and the host sends
  the periodic item state in four parts instead of all at once.
- The mission journal reaches clients within a quarter of a second of a change instead of in
  the same frame.

### Fixed

- The anchor winch handle no longer spins on the other machines while a player carries the
  anchor.
- An item the host takes from its belt is reliably shown in the host's hand on every client.
- An item a client holds moves smoothly on the host's screen and stays in the avatar's hand,
  instead of moving in steps and running ahead of the hand.
- A rope a client moors to a post is shown on the post on the host's screen too, instead of
  hanging in the air where the client's hand was.
- A boat bought at a shipyard becomes bought for everyone in the session. Since game 0.39 the
  purchase stayed on the buyer's machine.
- A shared sleep in house beds lasts until morning, as a house bed does in the game, instead of
  ending after four and a half hours.

## [0.7.0] - 2026-11-03

The protocol is now 96: every player must update. Earlier builds cannot join a 96 host.

**Sailwind 0.40 is now required.**

### Added

- Foraging (new in Sailwind 0.40) works in co-op: a mushroom or coconut picked up by one player
  disappears for everyone else and becomes a shared item, and the spot comes back at the same
  time for the whole crew.
- The items in another player's belt hang at the belt of their avatar, and a burning lantern
  on the belt lights the deck for everyone.

### Fixed

- The cranks of the winches turn for everyone: a winch the host cranks is now seen turning on a
  client instead of standing still, and one a guest cranks no longer jumps on the host's screen.
  The handle angle follows the rope length on each machine, so neither side waits for a pose packet.
  A host grabbing a winch a guest had just cranked no longer makes the rope length jump.
- An item the host put into its belt and took out again no longer stays invisible for a client
  that had once taken the same item out of its own belt.
- While a client carries an item on deck, the host no longer takes it out of the boat a few
  times a second, which flooded the host's log with `ExitBoat` lines.
- Yards, booms and the rudder move smoothly on a client: their angles are played back from
  the host's timeline instead of jumping to each packet, and the host sends them more often.
- The wind on a client changes smoothly between the host's updates instead of in steps, which
  showed in sails, flags and the wind sound.
- When a guest unseals a crate, the host no longer hears the seal break.
- Belt items of another player hang at the hips on avatar models whose skeleton has no
  `Hips` bone, instead of at the feet.
- A client's log is no longer flooded with PhysX warnings about kinematic bodies when it
  receives the host's items.
- Sails and yards no longer shake on a client: the game's sail physics no longer fights the
  pose the host sends.
- The sea a client sees follows the host's even when the host is asleep alone or far from the
  client: the height of the inertia waves now uses the host's distance to land and sleep state.
- A mug or bowl the host sets down no longer falls over and spills on the other players' screens.
- An item taken off a lamp hook on another player's machine no longer freezes in the air when
  dropped; a client can no longer hang a second item on a hook the host already uses.
- A good a client buys is ordinary stock for the host too, not cargo of the first mission. A
  mission good taken from a belt slot keeps its mission and its state.
- A crate a client bought can only be unsealed once the host knows it; unsealing it earlier
  created contents the host never had. Items inside a crate keep pointing at it when it gets
  the host's id, and the crate window no longer drags extra items to hidden slots.
- Dirt sync skips objects that have no dirt texture instead of failing every half second.
- Goods whose mission slot names another product are treated as ordinary stock.

Many of these fixes come from the reports and fixes in jankykev's fork
([jankykev/SailwindCoop](https://github.com/jankykev/SailwindCoop)). Thank you!

## [0.6.0] - 2026-10-18

The protocol is still 92, so 0.6.0 connects to 0.5.0 - 0.5.3. Everything new works on the machine
that has it: the menu is your own, only a player on 0.6.0 can be knocked over, and the boat fix is
the guest's. Update every machine anyway.

### Added

- Co-op in the game's own menu: **Co-op** on the title screen joins a crew (games on this network,
  Steam friends, join again, join by address), and **Co-op** in the Escape menu hosts the loaded
  world, shows the session and ends it; in a world without a session it also lists the games to
  join, so a player whose session ended can join again from there. The F8 window stays for the
  other settings.
- An item another player throws at you knocks you over: you fall, and Space gets you up. The
  others see you lying on the deck. Turn it off for yourself with `Gameplay/KnockdownByItems`.

### Fixed

- On a guest's machine a boat's body could stay behind its hull: the wake, foam and hull sounds
  did not follow the boat, and after a disconnect the boat was left without its physics.

## [0.5.3] - 2026-10-11

The protocol is still 92, so 0.5.3 connects to 0.5.0, 0.5.1 and 0.5.2. Update every machine
anyway: each fix works only on the machine that has it, and with an older build in the session
firewood in a stove and a tilted pot of soup still behave the old way for that player.

### Fixed

- A guest filling a bottle, a kettle or a pot from a barrel got the water, but the barrel stayed
  full.
- A mug or a bowl a guest put on a table stood tilted for the other players, fell over and
  spilled.
- A crate could be thrown about after it was opened: its window kept dragging back the items
  another player had already taken out.
- Soup in a pot a guest carried did not spoil, and its freshness jumped back when the pot was
  put down.
- The Debug panel's island teleport could capsize the host's boat and throw it away once the
  game went on. The boat is now moved the way the game's own recovery moves it and ends up
  moored at the port.
- A guest's copy of a boat could take hits, waves over the side and a leak of its own and sink
  while the host's boat was whole. A guest's game no longer counts them; they come from the host.
- Firewood put into a stove stayed a loose item for everyone but the player who put it in: it
  lay beside the stove, could be picked up while burning and did not move with the stove. It now
  sits inside the stove for every player.
- A pot of soup tilted in one player's hands was also spilled by every other player's game that
  saw it, so it emptied faster than it should. Eating soup could also drop the frame rate.
- A guest now hears a kettle boil, and a stove's "1 / 1" firewood text is the same for everyone.
- Much less network traffic with food aboard: every piece of food and every burning lamp used to
  be sent to all players twice a second for the whole session.
- When a guest broke the seal of a crate, the crate's contents window opened on the host's
  screen and not on the guest's. It now opens for the player who unsealed the crate.
- The Debug panel's island list missed five ports (Dragon Cliffs, Fort Aestrin, Serpent Isle,
  Saffron Island, On'na) and had nine entries that led nowhere. Every port of the game is listed
  now; On'na has no place for a boat in the game and takes a player on foot only.

## [0.5.2] - 2026-10-10

The protocol is still 92, so 0.5.2 connects to 0.5.0 and 0.5.1. Update every machine anyway:
each fix works only on the machine that has it.

### Fixed

- A player who joined from a loaded world and was then recovered (passed out from thirst or
  hunger, or **Recover** in the Escape menu) stayed on the dark "recovering..." screen for ever.
- A recovery that cannot finish is now ended after two minutes instead of keeping the screen
  dark.
- A guest's recovery no longer casts off the ropes and resets the anchor on its own copy of the
  boat. With a shared wallet its fee comes out of the guest's own money, not the crew's.
- After the host's teleport the sea could look different to the host and to a player right
  next to it. Players who came along now take the host's world origin.
- A player being recovered no longer counts as lying down for the crew's shared sleep.

### Changed

- When the host is recovered, the boat goes to the port with whoever is aboard, and the game
  pauses for everyone for about a second and a half, as it does after a teleport. A guest
  recovered aboard stays on the boat.

## [0.5.1] - 2026-10-10

The protocol is still 92, so 0.5.1 connects to 0.5.0. Update every machine anyway: the two
versions handle a teleport differently, and in a mixed crew the sea can look different to each
player after one.

### Fixed

- A crew member standing on a sailing boat no longer rises above the deck and sinks into it in
  the eyes of the others.
- After **Teleport to boat**, or a teleport from the Debug panel, the picture shook and the
  shadows jumped for minutes. The world now settles at once.
- The Debug panel's teleports moved the hull without the rest of the boat and left it moored.

### Changed

- When the host teleports, the game pauses for everyone for about a second and a half while the
  boat's new place and the sea reach the crew.

## [0.5.0] - 2026-10-10

**Everyone must update.** The protocol is now 92: 0.5.0 cannot connect to 0.4.3 or earlier.

### Added

- Dice tables can also be placed on level piers and island ground, using shared world coordinates.
- Deck dice: a folding table with three dice, a cup and a score board for two to five players;
  three rounds with one optional reroll, pair +4, triple +12. Everything is done at the table:
  the hint under the crosshair says what the pick-up and use buttons do. Players who do not sit
  down see the same rolls and score.
- The table is set up from the gesture wheel (`G`, **Dice table**). One table per player, one per
  boat, five in a world. A table is not saved with the world and leaves with its owner.
- A party can be paused and resumed, a player who reconnects returns to the same seat, and the
  score board shows the rules and the history of finished parties. The history belongs to the
  world: it follows the save, its backups and its copies, and a new game starts an empty one.
- Close view of the dice table: sitting down brings the table close and frees the cursor, and the
  table is played with the mouse buttons. `T` opens and closes it (`UI.DiceViewKey`);
  `Dice.CloseUp = false` leaves it to the key. The other players see no difference.
- Optional stakes in coins, enabled by default (`Dice.AllowStakes`, personal wallets only).
  Existing configs retain their saved value; set `AllowStakes = true` under `[Dice]` to enable them
  if previously disabled.
- Reconnecting has been reworked. Joining or reconnecting from a loaded world now goes through
  the main menu and a full reload: the game leaves the current world, returns to the title screen
  and loads the host's world from scratch. It does this by itself; the game does not have to be
  restarted.
- A Steam host sees their Steam ID and the **Copy ID** button while hosting, not only before it.
- A join refused because the two builds cannot play together now says so: which side has the
  older mod and who has to update. A host that still runs 0.4.3 or older refuses without a reason;
  the message then says that the versions most likely differ.
- The crew card of the `F8` menu notes when a crewmate plays with a later version of the mod that
  can still play with yours. Nothing is checked on the internet and nothing is installed.
- A full session now refuses a join with "the session is full".
- The other players are heard: their footsteps on wood, sand, stone and in shallow water, a
  step when they land from a jump, and their swimming, all from where they are and fading with
  distance. The sounds are the game's own.
- Games on the local network are found by themselves: the LAN tab of the `F8` menu lists them
  above the address field, each with the host's name, crew size, address and a **Join** button.
  A host with another version of the mod is listed with the reason it cannot be joined. Typing an
  address still works. A host can stay unlisted with `AnnounceOnLan = false` under `[Server]`;
  a host that admits Steam friends only is never listed.

### Changed

- **Export report** now also holds the last few hundred lines the mod would have logged, kept in
  memory even when logging is off, the character's needs, the game's time scale, the sleep state
  and the installed plugins. The file name ends with the role.
- A Steam session is open to anyone by default, over Steam and on the LAN port
  (`Steam/FriendsOnly` is now off). Existing configs retain their saved value: press **Anyone** in
  the F8 menu, or set `FriendsOnly = false` under `[Steam]`.
- Sleep. Whoever lies down, sleeps: the time skip starts when every player lies down, rested or
  not (a rested crew skips time only at a mooring or ashore). A player who sleeps while someone
  stays up recovers at a quarter of the speed of the shared sleep, until rested instead of for a
  fixed time; hunger and thirst stand still. A rested player who stays in bed does not get tired,
  hungry or thirsty. A player who collapsed outside a bed is woken by any key, and a hit that
  damages the boat or water coming over its side wakes a player asleep by himself. A player
  woken by his own hunger or thirst during the shared sleep gets up alone; the others sleep on.

- The `[Avatar]` config section is gone: the avatar height offset is fixed, and old entries in
  an existing config file are ignored.

### Fixed

- On a game version the mod does not support, the co-op menu key did nothing and the log was
  empty. The mod now says on screen that it did not start and which game version it needs, and
  writes the reason to `BepInEx/LogOutput.log`.
- The game's wind sound broke after a player joined: it stopped following the wind and the game
  wrote "Attempt to set pitch to infinite value" to its log every frame.
- During the shared sleep the host recovered much faster than the guests.
- With three or more players, the avatar of a player who left stayed in the world on the other
  guests' machines.

## [0.4.3] - 2026-10-07

The protocol is still 89. Hosts should update: a host on 0.4.2 or earlier still refuses players
with another version.

### Changed

- **Different versions can play together when the protocol is the same.** A host on 0.4.3 or later
  accepts a player with any version of the mod that uses the same protocol number (shown as
  **Wire Protocol** in the README). Before, the versions had to match exactly.
- Internal cleanup of the mod list check.

## [0.4.2] - 2026-10-07

**Everyone must update.** The protocol is still 89, but players with different versions of the mod
cannot connect to each other.

### Changed

- No gameplay changes. The Thunderstore package was rebuilt and its page text was shortened.

## [0.4.1] - 2026-10-07

**Everyone must update.** The protocol is still 89, but players with different versions of the mod
cannot connect to each other.

### Changed

- **The Thunderstore edition can play over Steam.** It now has the **LAN / Steam** switch, the
  friends list and **Join Game** in Steam<!--full-->, the same as the full edition<!--/full-->, and its archive carries
  `Facepunch.Steamworks.Win64.dll` and `steam_api64.dll`.<!--full--> The only difference left between the
  editions is that the full edition can download missing mods from the host.<!--/full-->

## [0.4.0] - 2026-10-07

**Everyone must update.** Protocol 89: this build cannot play with 0.3.1 or earlier.

### Added

- **Hand money to another player.** Look at a crewmate standing next to you and hold `H`: your
  avatar holds out a hand with a coin. The mouse wheel changes the amount, the middle mouse button
  changes the currency. The other player looks at you and presses `H` to take it; release the key
  to cancel. The key is `UI.GiveKey` in the config file.

- **Shared wallet.** The host can switch **Money** to **Shared** in the co-op menu (F8) while
  hosting: the whole crew then spends and earns the host's money and sees one balance. A guest's
  own money is kept and comes back when the guest leaves or the host switches back to
  **Personal**.

### Fixed

- An item bought in a shop stayed on the shelf for the other players, who could buy it again.
- A guest who bought an elixir, snake oil, oakum or a lamp kept it only for themselves: the host
  never saw the item, and for the guest it hung in the air after being put down.

### Changed

- **Mission rewards are divided.** A delivery reward is split equally between the players who are
  in the world; what does not divide stays with the host. Before, every player received the whole
  reward. Reputation is still given to everyone in full.

## [0.3.1] - 2026-10-07

### Added

<!--full-->
- **Two editions.** The Thunderstore edition plays over LAN or VPN and compares mods when joining;
  it has no Steam mode and does not download mods. The full edition has both. The editions use the
  same protocol and can play together. The status overlay title shows the edition.
<!--/full-->
- **Join through Steam itself**<!--full--> (full edition)<!--/full-->. A friend who hosts over Steam has **Join Game** in
  your Steam friends list, and the host can send **Invite to Game**. Do it from the main menu; if
  the game is not running, Steam starts it and the join begins at the title screen.

### Changed

- With the menu left in Steam mode, the mod now connects to Steam a few seconds after the game
  starts instead of when the menu is first opened. Steam can pass a join request only to a game
  that is connected to it.
- **Friends only** on a Steam host now also closes the LAN port: only Steam friends can join.
  **Anyone** accepts players by Steam ID and LAN players on the UDP port. The button applies to a
  session that is already running; players who are in stay.
- A Steam player removed with **Kick** cannot rejoin until the host starts a new session.
- Sessions over Steam wait 12 seconds without packets before dropping a player, instead of 5.
- A locked or full Steam session is no longer shown to friends as one they can join.

### Fixed

- A Steam host could stop hearing a player after a connection failure until hosting was restarted.
- Joining over Steam now fails at once when Steam reports that the host is not in the game, does
  not own it or is offline, instead of waiting half a minute.
- Quitting the game during a Steam session is seen by the others at once, not after a timeout.
- A guest refused by a **Friends only** host is told that this is a possible reason.

### Network

- **Everyone must update.** The protocol is still `86`, but `0.3.1` and `0.3.0` refuse each other
  at the handshake because the mod version differs.

## [0.3.0] - 2026-10-06

### Added

- **Other mods are compared when joining.** Before the world is sent, the host tells the joining
  player which other BepInEx mods it runs. With the same mods nothing changes. Otherwise the F8 menu
  opens a **Mods** section listing what is missing or different, with <!--full-->**Download**, <!--/full-->**Join anyway**
  and **Cancel**.
<!--full-->
- **Missing mods can be downloaded from the host.** The files are checked against the host's list
  (size and SHA-256) and placed into `BepInEx/plugins`; the game must then be restarted. Existing
  files and folders are never overwritten, and a mod you already have in another version is only
  reported. Mods run code on your PC: download only from a host you trust.
- Host sharing is **on by default**; the **Sharing** button in the F8 menu (`ShareMods`) turns it
  off. `AllowModDownload` disables downloading on the client.
<!--/full-->
- `ModSyncExclude` lists plugin
  GUIDs that are never compared<!--full--> or shared<!--/full--> (the XUnity translator by default).
- The crew list shows `Mods` while a joining player is comparing mods.
- **Play over Steam without an IP address.** The F8 menu has a **LAN / Steam** switch. In Steam
  mode the host is reachable by Steam ID, and a joining player sees Steam friends who are in the
  game, with **Join** next to a friend who is hosting. No port forwarding or VPN is needed. Steam
  must be running, and each player needs their own Steam account that owns Sailwind.
- A Steam host still accepts LAN players on its UDP port. LAN play itself is unchanged and does not
  need Steam.
- By default a Steam host accepts only Steam friends (`Steam/FriendsOnly`, the **Friends only**
  button).
- The mod now ships two more files that must sit next to `SailwindCoop.dll`:
  `Facepunch.Steamworks.Win64.dll` and `steam_api64.dll`.
- **Teleport to boat.** A button in the F8 menu puts you back on the deck: where you last stood,
  next to the crew, or amidships. For a player who fell overboard or was left ashore.

### Changed

- **The F8 menu was redesigned.** It now shows only the session (connection settings, or the
  running session), the crew and **Teleport to boat**. Avatar, <!--full-->mod sharing, <!--/full-->the status overlay,
  logging, reports and the debug panel moved under a **Settings** section that is collapsed by
  default. The window is as tall as its content.
- **Joining over a slow connection pauses the host for less time.** The world sent to a joining
  player is now compressed to about a quarter of its size.

### Fixed

- **Goods no longer look like mission cargo on a guest.** A good the host got during the session
  (bought at a market, or cargo of a mission in a slot other than the first) showed the destination
  and due date of the first mission on a guest's screen. The guest now gets the mission slot of
  each good from the host.
- Goods created with the debug item spawn are ordinary goods, not mission cargo.
- **Other players' arms follow what they do.** An avatar now reaches for the item it carries and
  puts its hands on the winch, wheel or rope the player is holding.
- **Gesture wheel.** Hold `G` in a session, pick a gesture with the mouse and release: Wave,
  Land ho!, Point, Come here, Applause, Shrug, Salute, Hooray. "Land ho!" shouts, and other players
  hear it from where you stand. The key is `UI.EmoteKey`; it is shown in the F8 menu and in a
  one-time on-screen hint.
- **Sleep waits for the whole crew.** Time is skipped only when every player is in a bed. A player
  who lies down alone, or collapses from exhaustion, sleeps by himself: his screen goes dark, he
  recovers at the usual sleep speed and does not get hungry or thirsty, while the world keeps
  going for the others.
- Fixed: during a shared sleep guests lost food and water about 16 times slower than the host.
- **Players lie in their beds.** The avatar of a player who is in a bed lies on its back on that
  bed instead of standing in it.

### Network

- **Everyone must update.** The wire protocol moved from `80` to `86`; `0.2.x` and `0.3.0` refuse
  to connect to each other.

## [0.2.1] - 2026-10-05

### Changed

- NPC avatar gait follows movement speed relative to the deck or ground, with smoother
  transitions and a limited running cadence.
- NPC avatars now use procedural crouch, look and turn poses. Crouching bends the legs
  more deeply and smoothly lowers the visual model along Y without moving the network root.

### Fixed

- Leg movement uses model-space axes instead of assuming the NPC bones' local axes.
- NPC skin discovery includes inactive NPCs in loaded scenes and checks for skinned meshes
  with bones instead of rejecting every hierarchy containing a node named `combiner`.

### Network

- Wire protocol remains `80`. These animation changes add no fields or messages to player
  synchronization; bone poses and crouch height are calculated locally.

## [0.2.0] - 2026-10-05

### Changed

- **Everyone must update.** The network protocol moved from `57` to `80`; `0.1.6` and `0.2.0`
  refuse to connect to each other.
- **Sailwind 0.39 is now required.** The mod uses classes unavailable in older game builds.
- Every owned boat has independent controls, anchors, mooring lines, pumps, hatches and hull damage.
  Boats stay active on the host while any crewmate is nearby, even when the host is far away.
- The host's mission journal is mirrored by guests without mixing in missions from their profiles.
- Controls, anchors, mooring lines, hull damage, storms, items, instruments and missions are sent
  only when they change. Joining players request the current values once.

### Added

- Guests can pick up, carry, pay out and drop anchors; everyone sees the anchor in its carrier's hands.
- Guests can start shared sleep for the whole crew.
- Guest shipyard orders for sails, parts, cleaning and repair reach the host and every crewmate.
  The ordering player pays once; local shipyard previews stay out of the shared world and save.
- Food preservation, spoilage, cooking progress, soup and kettle contents, fuel and stove slots
  travel with items. Consumption and use of food, drinks, knives, elixirs, oakum, oil and candles
  take effect for everyone at the same moment.
- Pocket watch lids, quadrants, scroll pages, chip log lines and fishing rod state are visible
  to other players, including the line, bobber, rod bend and hooked fish.
- Chart drawings are shared, survive late joins and persist in the host's world save.
  Folding and unfolding maps and furniture is shared.
- Hull scrubbing removes the same dirt for everyone, stroke by stroke.
- Wind totem orbs are visible in another player's hands; guest casts change weather for the crew.
- Sailwind 0.39 tobacco packs can be cut by guests, house doors are shared with late arrivals,
  and sleeping in house beds skips time as in single player.

### Stability

- Failed game hook groups disable only the affected feature and name it in an on-screen notice.
- Character profiles and received world saves use atomic writes with backups. Readable backups
  are recovered; unreadable profiles and incompatible save versions stop the join with a message.
- Packets are accepted only from handshaken peers and in the expected direction. Snapshots too
  large for one datagram are delivered reliably.
- Unanswered requests are abandoned after five seconds instead of blocking the object indefinitely.
- Lamps retain their identity when item lists are reordered; late packets cannot resurrect destroyed items.
- Fixed guest winches failing on every control update due to an inactive steering wheel check.
- Fixed guests being unable to release mooring ropes or length coils and pick them up after dropping.

### Reporting problems

Enable **F8 → Logging** before reproducing a problem and attach `BepInEx/LogOutput.log`
plus an **Export report** file.

## [0.1.6] - 2026-09-22

### Added

- **AI ships are now the same ships for everyone.** Until now every machine sailed its own private
  fleet: a trader the host was passing simply was not there for the guest, and a wreck the host had
  rammed was still afloat on the other screen. AI ships now run on the host and are mirrored to
  everyone, sails and all.
- AI ships stay alive around *any* crewmate, not just the host. The game normally freezes a ship once
  it is far from the player, which meant a guest who sailed ahead met motionless hulls; the range is
  now measured to whichever player is nearest.
- The F8 menu now shows the whole crew with loading/ready state, individual ping and current boat.
- Hosts can close the session to new players and remove a connected guest. Rejected or removed players
  receive a readable reason instead of a generic timeout.
- Short co-op notifications report joins, readiness, departures, session access, anchor and sleep events.
- A previously connected guest can reconnect from the main menu with one button; reconnect still performs
  a full safe world join rather than trying to merge into an already loaded client world.
- **Export report** writes one bounded diagnostic text file with protocol/session/crew/join state and recent
  warnings, even when normal logging was off.

### Fixed

- A mission cargo delivered by a guest now counts for the whole crew: the host's mission journal advances,
  and the payout reaches the host and every guest. Before, only the delivering guest's own screen counted it.
- A guest standing near the host while the host delivered cargo is no longer paid twice for it.
- A guest joining a host who owns several boats no longer sees two boats stacked in one place. When the
  host had sailed far away from one of their boats, the guest's copy of that boat was dragged onto the
  host's current ship (and players or items could end up on the wrong hull). Boats are now matched by
  their save identity instead of their order in a scan, and a guest's boats stay untouched until the
  host's world has finished loading.
- A guest's money and reputation are now kept when the connection drops (host quits, network timeout).
  Before, they were saved only on an F8 disconnect or when quitting the game while still connected.
- Hosting or joining again without disconnecting first now closes the previous session cleanly, saving
  the guest's progress and freeing any join that was still queued.
- Cargo carried by a guest should no longer stay behind on the host's screen at the spot where it was
  picked up. If it still happens, the log (with logging on) now records why.

### Notes

- The wire protocol moved from `53` to `57`, so every machine must be updated together again.
- Trading vessels that carry goods between ports are not covered yet — they are part of the economy
  rather than the sea traffic, and their prices are already settled by the host.

## [0.1.5] - 2026-08-13

A stability release: joins that finish cleanly, boats and items that stay where they belong, a sea that
is the same sea on every machine, and a mod that is quiet unless you ask it not to be.

### Added

- The co-op menu now reports problems that previously only reached the log file: a joining player who
  never finished loading, an unreadable or missing host save, a client rejected because the host has no
  world loaded, and a world that was un-paused automatically after a join. If something goes wrong
  during a join, the reason is on screen.
- Logging can be switched on and off from the F8 menu at any time, without restarting the game.

### Changed

- **Logging is now off by default.** A normal session writes nothing to `BepInEx/LogOutput.log`. Turn it
  on from the co-op menu (F8 → Logging) when you need to diagnose something or report a bug; the choice
  is remembered in the config file. Serious errors are still written even with logging off — a few lines,
  never a flood — so a broken installation can never look identical to a healthy one.
- Debug tools are hidden unless explicitly enabled in the config, so a public build no longer exposes
  them by accident. The menu says which mode it is in.
- Joins are now handled one at a time. If several players connect at once, each waits its turn for the
  world transfer instead of the transfers overlapping; the queue releases itself if a transfer stalls, so
  one bad join no longer blocks everyone behind it.
- Fewer scene-wide searches per frame while sailing, which removes a source of stutter — and with it the
  frame hitches that could drop a player through the deck.

### Fixed

- **Fixed boats sinking into the waves on the client.** The ocean ran on each machine's own clock, and the
  shape of a wave is a function of that clock — so the host placed the boat on a crest at a spot where the
  client was drawing a trough, and a passing wave swallowed the hull. The client's sea now runs on the
  host's clock, and so do the size and direction of the waves, which each machine used to decide for
  itself on its own free-running weather cycle. The water is also drawn at the same instant as the boat
  itself (the hull is rendered slightly in the past to smooth out network jitter; the water used to be
  drawn at the present moment) and no longer lags behind by the connection's latency.
- **Fixed the client's sea running on while the host had the game paused**, and fixed the water tearing
  across the screen when the host un-paused with the boat below the surface.
- **Fixed other players walking on the spot while the boat sails.** A crewmate standing still on deck
  was shown marching (and turning, when the ship came about), because the mod worked out whether someone
  was walking from how fast their position changed — and on a moving ship, the ship's own motion counts.
  Walking and turning are now measured at the source, against the deck the player is actually standing on.
- **The client is now held still while the host has the game paused.** Opening the host's menu stops the
  host's world, but a guest could still walk around it, step off the ship or fall in the water. Guests are
  now frozen for the duration and told why on screen; they are released the moment the host resumes, or if
  the connection drops.
- **Fixed a joining player being attached to the wrong boat.** While the world was still spawning boats,
  a boat could briefly answer to another boat's number, and a guest could be teleported onto — or have
  their view locked to — a hull that was not theirs. Boat numbering is now withheld until it is proven
  stable on both machines.
- **Fixed items jumping to the player.** Items carried on a deck could snap to whoever was looking at
  them for a fraction of a second after the boat set changed (most visibly right after buying a boat).
- **Fixed the world staying frozen after a player joined.** If the host opened the game menu during the
  join freeze and closed it afterwards, the world could end up paused with nothing left to un-pause it,
  which needed killing the game. This is now detected and undone automatically.
- **Fixed a join un-pausing the game behind an open settings menu.** Joining while the host already had
  the game paused no longer resumes the world, and no longer changes physics settings owned by that menu.
- **Fixed a guest being left behind when the client's boat snaps into place on join.** The player is now
  carried with the deck in the same step, instead of the boat moving out from under them.
- Fixed mooring ropes and deck controls going unresponsive for about three seconds after a boat was
  bought or the boat set otherwise changed.
- Fixed remote players sometimes taking up to half a second to appear after a world finished loading,
  including after the host reloads a save or leaves a shipyard.
- Fixed a stalled world transfer holding the host frozen until the two-minute safety timeout, and fixed a
  transfer cancelled by a disconnect interfering with the next player's join.
- Fixed failures inside the mod's own error handling going unreported, which could leave a subsystem
  silently doing nothing for a whole session.

### Notes

- The wire protocol moved from `47` to `53`. **Every machine must be updated together** — `0.1.3` and
  `0.1.5` cannot connect to each other.
- The co-op menu gained a **Dump water state** button. Press it on both machines at the same moment and
  compare the two `debug/water-*.txt` files if the sea ever looks different on one of them.

## [0.1.3] - 2026-07-07

### feat(sync): Enhance player synchronization and item handling

- Improved player synchronization on boats by stabilizing local positions and adding a fallback mechanism for boat detection.
- Introduced a new PatchHealth reporting system to monitor the success of various synchronization patches across different game systems (Save, Shop, Shipyard, Sleep).
- Added comprehensive item synchronization patches to ensure consistent item interactions (pickup, drop, eat, nail, etc.) across clients and hosts.
- Implemented a protocol smoke test to validate message types and ensure proper serialization/deserialization of network messages.

## [0.1.2] - 2026-07-06

### Added

- Added the F8 Sailwind Co-op menu for hosting, joining, disconnecting, avatar selection, diagnostics, and debug tools.
- Added a high-contrast dark menu backdrop/window background for readability in bright scenes and the main menu.

### Changed

- Replaced separate F6/F7/F8/F9/F10/F11 co-op hotkeys with menu-driven controls.
- Moved the debug panel to the left side of the screen so it does not overlap the co-op menu.
- The co-op menu captures cursor input while open and closes companion Avatar/Debug panels when closed.

## [0.1.1] - 2026-07-06

### Added

- Added character skin switching through the avatar selection menu.

## [0.1.0] - 2026-07-04

### Added

- Added host save streaming for joining clients: the host sends the current world save in reliable chunks, and the client loads it into a dedicated co-op slot.
- Added a separate client co-op profile for persistent character progress across sessions: currency, reputation, needs, known prices, missions, journal data, and personal belt inventory.
- Added join-pause handling while the host save is being transferred and loaded by the client.
- Added wave state synchronization so client sea surface and host-authoritative boat position stay aligned.
- Added fishing rod cast visual sync, including bobber position, line length, and rod bend.
- Added client support for throwing, placing, hanging, loading/unloading, and inventory movement of synced items.
- Added debug tools for island teleport and expanded coordinate diagnostics in the overlay.

### Changed

- Expanded item synchronization to cover more runtime state: attached/placed items, crates, cargo, inventory slots, sold goods, market-spawned goods, rod hooks, and lamp hooks.
- Improved economy, mission, and journal synchronization, including richer mission reward data and client-side trade flow handling.
- Updated the wire protocol from `39` to `47` and added message types `SaveSnapshotBegin`, `SaveSnapshotChunk`, `SaveSnapshotEnd`, `ClientWorldLoaded`, and `RodState`.
- Updated documentation and project status notes for the new save/profile, item, economy, and debug workflows.

### Fixed

- Fixed client purchase of trade goods in port.
- Fixed host interaction lockouts after a client unloaded items from cargo.
- Fixed client-side unloading behavior.
- Fixed moving items while the boat is underway.
- Fixed client cross-session inventory handling.
- Fixed client fastener/attachment handling.
- Fixed grill/brazier visuals turning into a white cube after pickup/drop replication.
- Fixed several fishing-related synchronization issues.

### Notes

- Client world loading now depends on the host's streamed save and overwrites the configured local co-op slot on the client.
- All peers must use the same mod build because the protocol changed after `0.1.0`.

## [0.0.1] - 2026-06-29

### Added

- Initial public LAN co-op release for Sailwind.
- Host/join/disconnect controls and diagnostic overlay.
- LAN and VPN/tunneling play support through LiteNetLib UDP.
- Host-authoritative boat, environment, controls, anchor, mooring, interaction, and player state synchronization.
- Default remote player avatar bundle: `avatar.bundle`.
- Basic avatar customization by replacing the included `avatar.bundle` with a compatible Unity 2019 Windows x64 AssetBundle.

### Notes

- This is an early release. Save-game progress is owned by the host and is not synced as separate guest progress.
- All players should use the same mod version and install `SailwindCoop.dll`, `LiteNetLib.dll`, and `avatar.bundle` together.
