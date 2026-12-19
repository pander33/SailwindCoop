# Sailwind Co-op Multiplayer Guide

This guide explains how co-op gameplay works for actions that behave differently from single-player Sailwind.

The short rule is: the host owns the world, while each player keeps their own character progress where possible.

Every machine needs a build with the same protocol number and compatible game version. This development build (0.20.0) uses **protocol 143** for Dedicated/Bubble sessions (**protocol 142** for Classic P2P). Update the dedicated server and all clients together. This build supports Sailwind 0.41.1 / 1.0.x (hotfix patches within the same `Major.Minor` release line, such as `1.0` and `1.0.1`, can play together).
Earlier releases use different protocols.

<!--full-->
## Editions

The mod comes in two editions that use the same protocol and can play together. The **Thunderstore
edition** (<https://thunderstore.io/c/sailwind/p/pander33/SailwindCoop/>) plays over LAN, VPN or Steam and
compares mods when joining. The **full edition** adds
downloading missing mods from the host. The title of the status overlay shows the edition,
for example `Sailwind Co-op 0.20.0 (Thunderstore)`. Sections below that apply to one edition say so.

<!--/full-->

## Session Model

- The host loads the real world save. Up to ten guests plus the host (`Server.MaxClients = 10` by default) can play together.
- The game's own 3D menus integrate the session directly. On the title screen, **Co-op** (under **Settings**) opens a unified page showing live local games and `[Server]` dedicated worlds, active Steam friends (P2P and dedicated), recent/pinned bookmarks (`SailwindCoop.hosts.txt`), **Join again**, **Join by address / ID** (click it, type an address, `srv:<host>`, `steam:<SteamID>`, or 17-digit Steam ID, and press Enter; Ctrl+V pastes; dedicated servers prompt inline for **Passcode** if required), and **Settings**. In a loaded world, **Escape** opens a native 3D pause menu with **Resume**, **Pause world** / **Resume world** (during an active session), **Co-op** (which also includes **Host this world** and **Network: LAN/Steam**, which appear only inside a loaded world and not on the title screen), **Settings** (vanilla game settings), and **Quit Game**. Inside **Co-op**, **Settings** opens a three-tab 3D settings screen (**General** for player name, Avatar Character Studio, host money mode, guest save slot, auto-reconnect, link warnings and teleport to boat; **Audio** for **Crew steps & work**, **Emote shouts**, **Crew instruments**, and **Crew voice** volumes plus **Sound occlusion**, **Mic mode**, **Noise filter**, and **Avatar waves**; **Controls** for remapping all co-op keybinds with conflict checking). Questions of a join (mods, leaving a loaded world, a failed attempt) are answered on the **Co-op** page, and **More (F8)** opens the full co-op overlay window.
- Open F8 in a loaded world and press **Host a game** for classic single-bubble P2P hosting, or **Host Bubble World (Multi-Ship)** to run an in-process `WorldServer` session that lets multiple ships sail in separate archipelagos without the 1 km range limit (configure **Bubble port** and **Steam relay: ON / off** right below the button). At the title screen the button says that a save must be loaded first. Both session cards have address/Steam ID copy actions and **End session** / **Stop Bubble Host**.
- In a co-op world, opening or closing the Escape menu leaves the simulation running at its
  current rate. Use **Pause world** / **Resume world** in the Escape pause menu or in the F8
  window. Any player can resume a pause set by another player. The world can still briefly stop
  while a guest loads or after the host teleports.
- If a live session drops unexpectedly, **Auto-reconnect** (`Network.AutoReconnect`, on by default) retries automatically across both P2P and Dedicated sessions (`Network.AutoReconnectAttempts`, `Network.AutoReconnectDelaySec`); a deliberate host or server shutdown or kick does not trigger auto-reconnect. **Fast in-place reconnect** lets a guest resume a matching P2P or Dedicated world within **5 minutes (`<= 5 min` / 300 s)** while still inside that world copy without returning to the title screen or re-streaming the world save (P2P verifies live session token and save version without pausing the host; Dedicated verifies world identity, template SHA-256, world epoch and player slot, and keeps disconnected character needs frozen while waiting). When ineligible (expired window, mismatched world/token, or incompatible scene), it falls back automatically to a full world join. When latency, packet loss or silence spikes, a compact warning banner appears (`Network.ConnectionIndicator`).
- On the LAN tab, **Games on this network** lists the games hosted on the same local network, each with its own **Join**; the list fills and empties by itself while the menu is open. A host that is not listed (another network, a VPN that does not pass broadcasts, a firewall, a host on 0.4.3 or older) is joined by address. A host turns the listing off with `AnnounceOnLan = false` under `[Server]`.
- To join, the same screen has the **Join** field for a LAN address (on the Steam tab: the friends list and **Host ID**), optionally including a port (`192.168.1.4:7777` or `[::1]:7777`), then **Join** or Enter. Steam friends advertising a session have an enabled Join button; merely playing Sailwind is not a hosted session.
- From a loaded world, every join source asks for confirmation. Personal worlds are saved and checked before leaving (**Save and join**); failure stops the transition. A host's world copy is not saved as your personal world (**Leave and join**; only your guest profile is written). By default (`Save/CoopSaveSlot = 6`), the host's world goes into a dedicated hidden 7th slot (`slot6.save`) so your single-player slots 1–6 are never overwritten; if you pointed `CoopSaveSlot` at a vanilla slot (`0..5`) that holds your own world, it is saved and then replaced by the host's world, with one `.bak` copy left next to it, and the confirmation warns about it. A repeated request to join the host you are already with changes nothing. Cancel before leaving changes no world; after leaving, your old scene cannot be restored automatically.
- **Join again** remembers only a host whose session reached Ready, including across restarts. **Retry** repeats the failed attempt, not an unrelated saved host. There is no automatic reconnect after a kick.
- The connection screen uses actual transfer/loading state. Synchronous scene loading can block input; Cancel does not promise immediate interruption. LAN addresses are for local networks/VPN, not a guarantee of internet access.
- The host streams the current world save to the client.
- The client loads that world into a dedicated co-op slot.
- The guest keeps a local co-op profile for personal character progress such as money, reputation, needs, known prices, missions, journal data, and personal belt inventory.

Profile and received-world writes keep the previous readable file as a `.bak` backup. If the profile
cannot be read, its backup is tried; if both fail, joining stops. Handshake allows cross-patch
joins within the same Sailwind `Major.Minor` release line (such as `1.0` and `1.0.1`), while
`SaveLoadManager.gameVersion` and the shared prefab catalog (`JoinWorldManifest` / `SharedPrefabRegistry`
item slots and required boat bundles) must match; any mismatch stops the join cleanly before
writing or loading the world.

Do not treat the guest's normal single-player save as the active co-op world. In co-op, the host world is authoritative.

By default (`CoopSaveSlot = 6`), the client writes the received world into a dedicated hidden 7th save slot (`slot6.save`), keeping your single-player slots 1–6 (`slot0.save`–`slot5.save`) untouched. If you change `CoopSaveSlot` to one of the vanilla slots (`0..5`), joining **overwrites whatever was in that slot**. Back up saves you care about before a long session.

Joining a host means loading a save file that host sends you, so **only join people you trust** — the same
caution you would apply to any save file someone hands you. Every machine must also run a build with
the same protocol number: builds with different protocol numbers refuse to connect.

## Economy

The host chooses between two money models in the co-op menu (F8, **Money** row of the SESSION
card): **Personal** (the default) or **Shared**. The choice can be changed during a session.

**Shared.** The whole crew uses the host's money. Every purchase, sale, shipyard order and reward
of any player changes the host's wallet, and everyone sees the same balance. A guest's own money
is not touched: it is kept in the guest's profile and comes back when the guest leaves or when the
host switches to Personal. Mission rewards are not divided, and money cannot be handed from player
to player. Two players spending at the same moment can take the balance below zero.

**Personal.** Each player has a wallet of their own:

- Each player pays with their own wallet.
- Each player receives money into their own wallet.
- Buying an item creates or claims a shared physical item so both players can see and use it.
- Selling an item removes the shared physical item from the world.
- Currency exchange and trade UI browsing are local UI actions.
- You can hand money to a player standing next to you. Look at them and hold `H`: your avatar holds
  out a hand with a coin, and a note on screen shows the amount. The mouse wheel changes the amount,
  the middle mouse button changes the currency. The other player looks at you and presses `H` to
  take it. Release `H` to lower your hand without giving anything. The key is `UI.GiveKey` in the
  config file; change it if `H` is bound to something else. Money can only be handed over in
  person; there is no way to send it to a player who is somewhere else.

Example: if the guest buys a good at a market, the guest pays locally. The bought item is then shared through item sync so the host can see it and interact with it.

## Missions

Missions are shared through the host world, with personal reward handling.

- The host's mission journal is the authoritative shared journal.
- Clients can view mission-related UI locally.
- Mission accept/abandon actions are sent to the host.
- A delivery reward is divided equally between the players who are in the world, each part going to that player's own wallet. What does not divide stays with the host. Reputation is given to everyone in full.
- Mission offers can differ between machines, so the mod sends the mission details instead of relying on a local offer index.

If mission UI looks different between host and client, trust the shared journal and the host-side result.

## Cargo And Port Storage

Cargo uses local money, shared physical membership.

- Loading or unloading cargo runs against the acting player's own wallet.
- The result is mirrored as item membership in the cargo carrier.
- A cargo item unloaded by the client should appear in the client's hand and be visible to the host.
- Cargo items are tracked as shared items once they are outside personal inventory.

Known practical advice: after unloading cargo, wait a moment for the item to settle in hand before throwing or placing it.

## Items

Most sold physical `ShipItem` objects are synchronized.

Supported item behavior includes:

- pickup and drop;
- carrying items in hand;
- throwing, knockdown (`Gameplay.KnockdownByItems`), and mid-air catching (`Gameplay.CatchThrownItems`: click Pick Up with an empty hand as a thrown item flies within reach to catch it instead of getting knocked over);
- placing or hanging items;
- moving items while the boat is underway;
- hatchet chopping into firewood and compound tool/consumable operations (cutting, salting, elixirs, oakum, oil, candles, tobacco);
- item amount, heat, steam and health for many consumables/tools;
- spyglass zoom/folding and quadrant eye-level poses, plus live 3D chart navigator cursor/ruler on map tables;
- crates and crate unsealing;
- cargo carrier membership;
- fishing rod cast visuals, rod hook state, and caught fish authoring;
- personal belt transitions.

Personal belt inventory is player-local. When a shared item is put into a belt slot, it becomes part of that player's local co-op profile. When it is taken back out, the mod re-authors it into the shared world.

## Food, Drink, Consumables, And Tools

- Eating or drinking affects the acting player's own needs.
- The consumed shared item is removed or updated for everyone.
- Bottles and similar items sync their amount/health when changed.
- Hammer/nailing actions are forwarded so the target item's nailed state is shared.
- Some held tool behavior is supported, but new unusual item types may still need dedicated sync handling.

## Fishing

Fishing is partly local and partly shared.

- The rod holder's bobber/line visuals are sent to other players.
- The actual catch is authored through the host so the fish becomes a shared item.
- Hook attach/detach state is synchronized.

If a bobber looks slightly off during latency spikes, the catch result should still converge through item sync.

## Boat Controls

The host remains authoritative for boat physics.

Shared controls include:

- sail ropes and winches;
- reefing;
- steering wheel and rudder command;
- anchor rope length;
- anchor pose and dropped/raised state;
- several shared deck toggles;
- pushing interactions that affect boat physics.

Clients can interact with many controls, but the host applies the authoritative result and sends it back. Brief visual delay is normal on slower connections.

## Mooring And Anchor

Mooring is synchronized as a host-authoritative state.

- Unmooring a rope on the client sends a request to the host.
- Mooring to a dock is matched by dock position.
- Rope length changes are mirrored.
- The anchor's position and set state are driven by the host.

Edge cases to watch:

- joining while the host is already moored;
- unmooring immediately after a client finishes loading;
- dropping or raising anchor near docks or shallow water.

If a rope looks wrong after a join, try unmooring and mooring again after both players are fully loaded.

## Damage, Water, And Repairs

Boat damage is host-authoritative.

- Hull damage, water level, oakum, water intake, and sunk state are mirrored from the host.
- Client bilge-pump use is sent as a held action to the host.
- Oakum repair and water bailing are sent to the host as damage requests.
- The host applies the real damage state and broadcasts snapshots back.

For testing, keep the status overlay open and watch the damage line while using the pump or repairing.

## Sleep, Time, And Pausing

Sleep and time advance are shared-world actions.

- The host controls world time.
- Time is skipped only when **every player lies down** (a paid tavern night counts): whoever lies,
  sleeps, rested or not. Then every screen goes dark and the host runs the world at up to four
  times normal speed. Everyone recovers, and everyone gets hungry and thirsty at the same rate.
  One rested player does not wake the others: at sea the sleep ends when the whole crew is
  rested, at a mooring or ashore it lasts the usual length. A crew that is already rested skips
  time only at a mooring or ashore.
- When the shared sleep ends, everyone is put out of bed.
- A player who lies down while someone stays up, or collapses from exhaustion, sleeps by himself.
  His screen goes dark and his sleep need recovers at four times the normal rate. Hunger and
  thirst stand still, and the world keeps its normal pace for the others.
- That sleep ends when he is rested: the screen clears and he can stay in bed. Lying there he
  does not get tired, hungry or thirsty, and still counts as asleep, so the shared sleep starts as
  soon as the rest of the crew lies down. Any key gets him up; a player who collapsed outside a
  bed is woken by any key too.
- A hit that damages his boat, or water coming over its side, wakes a player asleep by himself.
- A tavern night taken alone restores the player but does not skip to the morning.
- Once the screen is dark, press Escape, Activate or Pick Up to leave a shared sleep. World time
  returns to normal, and the other players continue sleeping individually. If the world is paused,
  resume it from the menu before leaving shared sleep. A collision, running aground or water coming into
  the hull wakes the whole crew, as in the single-player game.
- Loose cargo stays where it was on deck while the crew sleeps. Its weight still affects the ship.
- A player woken by his own hunger or thirst gets up alone. Time stops running fast, and the
  others sleep on, each by himself, until he lies down again. A player who is nearly out of water
  or food cannot take part in the shared sleep: he is woken a few seconds after it starts.
- At a mooring, ashore and in a tavern the game speeds up the day clock further, so the crew spends
  less real time asleep.

Clients should not expect independent time skipping.

Any player can pause or resume the shared world from Escape or F8. During a pause, players can
open the menu to resume. A brief automatic pause can also occur while a new player receives the
host's world.

Hot springs (onsen) entrances are shared. On a Dedicated server with native 1.0.4 payments enabled, the server charges the first confirmed payer only. Once any player pays to open an entrance, it opens
for the whole crew (including late joiners) and displays **Open** to prevent double payment.

## Sea, Waves, And Weather

The sea is host-authoritative and identical on every machine.

- Wave shape, size and direction, wind, time of day and the weather cycle all run on the host's clock.
- The water is drawn at the same instant as the boat, so hull and wave stay in step even on a slow link.
- The sea stops while the world is paused, and resumes with it.

If the water ever looks different on one machine, press **Dump water state** (F8 menu, **Settings**) on both machines
at the same moment and compare the two `debug/water-*.txt` files — they are plain `key = value` text meant to
be diffed.

## Shipyard And Boat Purchases

Shipyard browsing is local UI, but world-changing results must converge through the host/save model.

- Boat purchases are mirrored so both peers know the boat was bought.
- More complex shipyard customization should be applied carefully.

Avoid making rapid shipyard changes during unstable connections.

## Embark, Disembark, And Multiple Boats

Player position is synchronized in either boat-local or world-real coordinates.

- Walking on the same boat is the best-supported case.
- Disembarking to land is supported through player pose sync.
- Under classic single-bubble P2P hosting (**Host a game**), multiple boats share the host's single 1 km simulation bubble and some control systems remain safest when the crew sails the same active boat; to host multi-ship worlds across different archipelagos without the 1 km limit, use **Host Bubble World (Multi-Ship)** or the standalone dedicated server **`SailwindCoop.Server`** (see [Dedicated WorldServer And Multi-Ship Bubble Host](#dedicated-worldserver-and-multi-ship-bubble-host)).
- **Teleport to boat** in the F8 menu (or **Co-op -> Settings -> General**) puts you back on a deck if you fell overboard or the boat left
  without you. It picks the boat you last stood on, otherwise the host's boat, and places you where
  you last stood, next to the crew, or amidships. A rope end, anchor or winch in your hand is
  released first; an ordinary item stays in your hand.

Best current practice: in classic single-bubble P2P co-op, sail one main boat together; for multi-ship voyages across different regions, use **Host Bubble World (Multi-Ship)** or **`SailwindCoop.Server`**.

## Avatars And Skins

- Open **Co-op -> Settings -> General -> Avatar** (or **F8 -> Settings -> Avatar**) to launch the
  live 3D Character Studio (`Customize`, `Outfits`, and `World NPCs`).
- By default (`npc:auto`), Sailwind Co-op builds modular NPC sailors strictly from the game's own native Synty
  character parts without external `avatar.bundle` assets, so every player sees the exact same crew
  appearances. Your own sailor casts an animated shadow in first person (using the game's shadow
  settings, without drawing the character or belt over the camera) and is rendered locally in
  third-person and detached/free-camera views. Players with colliding default looks are automatically
  differentiated, while custom outfits
  (`npc:custom|...`) stay exact so a crew can wear matching uniforms.
- Avatars (both remote crewmates and your local third-person sailor) animate with a calibrated procedural
  directional gait (360-degree walking, strafing, backing, swimming, airborne/landing, crouched, seated,
  leaning, and sea-legs deck tilt), two-bone arm and wrist IK (steering wheel spokes, revolving winch
  cranks, bilge pumps, oars, brooms, large items, and eye-level instruments), and upper-body action
  overlays (eating, drinking, pipe smoking, axe/hammer/knife/broom/oakum tool strokes, oar rowing,
  fishing rod cast/reel, rigging climb, item catching, instrument playing, and mooring hauling).
- Customize 17 body, hair and clothing slots plus whole-body and per-part colors, and save/load
  presets in `BepInEx/config/SailwindCoop/outfits.txt`.
- Skin and color changes update live on other players in place during a session. If the game's
  shared NPC template has not loaded yet, players temporarily appear as a simple capsule proxy until
  the template is captured.

### Gestures, Sitting, And Deck Atmosphere

- Hold `G` during a session to open the gesture wheel, move the mouse to a gesture and release.
  Release in the middle, or press `Esc`, to cancel.
- Gestures include Wave, Land ho!, Point, Come here, Applause, Shrug, Salute, Hooray, **Cheers!**
  (clinks mugs/bottles with a nearby crewmate), **Sit**, **Lean**, and **Dice table** (sets up a
  deck dice table; see below). "Land ho!" and "Point" aim where you are looking; "Land ho!" also
  shouts in 3D space.
- **Sit** (`Coop.SitKey` or the gesture wheel) seats you where you look — on the deck, benches,
  gunwales, piers, or placed barrels and crates, including across pier and neighboring boat decks.
- **Lean** (`Coop.LeanKey` or the gesture wheel) leans against railings/gunwales or back against a
  wall or mast while keeping your hands free for a pipe or mug.
- Crewmates also display 3D footsteps, splashes and work/tool sounds (adjustable in **Co-op ->
  Settings -> Audio**), pipe smoke and glowing embers, wet drips after climbing out of the water,
  drunk sway, and cold-weather breath vapor.
- Walking or pressing `Space` ends a gesture, sit or lean. Keys can be remapped in **Co-op ->
  Settings -> Controls** or in `com.sailwind.coop.cfg`.

## Proximity Voice Chat

Spatial 3D voice chat works over LAN, VPN and Steam in every build without external servers.

- **Talk modes:** **Push-to-Talk** (default, hold `V` / `Voice.PushToTalkKey`) or **Open Mic**
  with voice activity detection (`Voice.VoiceOpenMic`). Switch modes, pick a microphone, toggle
  the optional **Noise filter** (RNNoise neural noise suppression, `Voice.VoiceNoiseSuppression`,
  off by default), adjust **Mic gain** and **Open-mic gate**, or verify your input locally with
  **Test Mic** under **F8 -> Settings -> VOICE CHAT** (key sliders and toggles are also in
  **Co-op -> Settings -> Audio** and **Controls**).
- **3D range & acoustics:** normal voice carries up to ~55 m; holding the optional **Shout** key
  (`Voice.VoiceShoutKey`) extends range up to ~120 m with a focused shout tone and a free-hand
  cupping gesture. Diving underwater muffles speech on both the speaker and listener sides. With
  **Sound occlusion** enabled (`Audio.SoundOcclusion = true` by default, toggleable under
  **Co-op -> Settings -> Audio** and **F8 -> Settings**), crew actions, footsteps, ship gear, and
  voice chat are muffled smoothly through ship decks, cabin walls, closed hatches/doors, and island
  buildings.
- **Per-crewmate controls:** mute or scale any crewmate from `0%` to `200%` in the F8 **CREW**
  list; preferences persist in `BepInEx/config/SailwindCoop/voice_peers.txt`.
- **Speaking visuals:** speaking crewmates show subtle head micro-nods, cold-weather speech vapor,
  underwater air bubbles when speaking submerged, and optional mouth sound-wave rings
  (`Voice.VoiceVisualMode`: `Always`, `Shout only`, or `Off`).

### Deck Dice

Two games for two to five players at a low folding table, played sitting on the deck (crouch).
The table owner chooses **Three Rounds** or **Liar's Dice** in close view while the table is in the lobby.
Changing the game resets everyone's ready confirmation. The hint under the crosshair names what the pick-up button and the use button do
on the part of the table you are looking at.

- **Set up a table:** hold `G`, choose **Dice table**, look at a level spot on the deck, a pier or
  the ground, turn the table with the mouse wheel and press the pick-up button. The use button cancels.
  A player has one table at a time, a boat has one table, and a world has at most five. Setting
  up a table again moves the one you already have, wherever it stands, unless dice are being
  rolled at it right now; a paused party ends with the move.
- **Sit down and start:** look at any part of the table and press the pick-up button to join. Press the cup or **Ready** in close view to say you are
  ready. The party starts by itself as soon as everyone seated is ready (two players or more).
- **Three Rounds:** the cup rolls three dice. Press a die to keep it, the cup to reroll the others once,
  or the score board to take the points. Points are the sum of the dice, plus 4 for a pair or 12
  for a triple. Three rounds; the highest total wins and equal totals share the victory.
- **Liar's Dice:** everyone starts with five hidden dice. Hold **P**, the right mouse button,
  or **Hold to peek** in close view to inspect your own hand. Ones are ordinary faces, not wild.
  In your turn, bid how many dice of a face you believe exist across all hands. Increase the
  quantity, or increase the face while keeping the quantity. The panel offers quantity and
  face buttons; arrows adjust them and **Enter** submits the bid.
  Press **L** or **Liar!** to challenge the previous bid. All hands are revealed: if the bid
  exists, the caller loses a die; otherwise the bidder loses one. Read the result, then press
  **Space / Next round**. The loser opens the next round, or the next surviving player if the
  loser has no dice left. The last player with dice wins. Spectators receive no hidden faces.
- **Pause:** the use button on the score board pauses the party; so does a seated player who
  leaves the boat, goes to bed or disconnects. Everyone seated presses the cup to go on. A paused
  party can be cancelled by a vote at the board, or by a player who leaves at the cup.
- **After the party:** the cup starts a new one for those who played. The owner folds the table away with the use
  button on the score board, also during a pause (that ends the party). The score board also shows the rules and the past parties.
- A table belongs to the session and to the player who set it up: it is not saved with the world,
  and it disappears when its owner leaves the game. The history of finished parties belongs to
  the world and follows its save.
- **Stakes** are enabled by default (`Dice.AllowStakes = true`), but only with personal wallets.
  The host can disable them by setting `AllowStakes = false` in the config file's `[Dice]` section.
  An existing config keeps its saved value: if it has `AllowStakes = false`, change it to `true`
  to enable stakes. Seated players set a stake with the mouse wheel on the score board
  before the start; a changed stake asks everyone to confirm again. When the party ends, every
  loser pays the stake to the winner, divided between the winners of a shared victory.
- **Close view:** sitting down brings the table close, so that it fills the screen. The cursor is
  free there: the left mouse button does what the pick-up button does and the right one what the
  use button does in Three Rounds. Press `Esc`, `T`, **Step back**, or take a step aside to step back;
  a seated player comes close again with the pick-up button on the cup, and `T` on a table you are
  looking at opens the view for anyone, also for a player who only watches.
  The other players see no difference. `Dice.CloseUp = false` stops the view from opening by
  itself, and `UI.DiceViewKey` changes the key.
- Players who do not sit down see the table, the rolls and the score like everyone else.
- If the table looks wrong, turn off `Dice.LitMaterials` in the config file.

## Saving And Guest Progress

- The host world save is the source of truth for the shared world.
- The client loads a streamed copy into a dedicated co-op slot.
- The guest's personal co-op profile is saved locally on disconnect or shutdown.
- Disconnect from the F8 menu when possible so the guest profile is saved cleanly.

While disconnected, use F8 to select another client. If the Classic character cannot be saved, the current client and world stay open. **New Client** selects an empty slot; it never replaces an existing character.

**Reset Start** requires a second confirmation. It archives the selected slot's local character and co-op identity in matching `.coop-reset-…` folders alongside the original profile directories. It doesn't reset single-player slots or delete data on the server.

If the log reports an interrupted reset, close all game windows and back up the affected files before recovery. The log names the slot's `.reset.pending` marker, whose contents identify its archive folders. Restore missing files from those folders to their original locations without overwriting newer files. Remove the marker only after verifying the original files are back. If files conflict, keep both copies and ask for help before reopening that slot.

Before a long session, make a normal backup of important Sailwind saves.

## Recommended Play Flow

1. Host loads the save and waits until the world is fully playable.
2. Host presses Escape, chooses `Co-op` and presses `Host this world` (or F8 and `Host a game`).
3. Client stays in the main menu, chooses `Co-op` and joins the host from the list or by address (or opens F8, enters the host IP, and presses `Join`).
4. Wait for the client to finish loading the host world.
5. Use the status overlay if something looks wrong.
6. Disconnect through F8 when finished.

## Playing Over Steam

<!--full-->
Both editions.

<!--/full-->
The F8 menu has a **LAN / Steam** switch in the **Connection** section. LAN works as before: the
guest types the host's IP address. Steam mode needs no IP address, port forwarding or VPN.

- Steam must be running on every PC, and each player needs their own Steam account that owns
  Sailwind. Two copies of the game on one PC cannot connect to each other over Steam.
- **Host:** load the world, switch to **Steam**, press **Host**.
- **Guest:** stay in the main menu, switch to **Steam**. Friends who are in Sailwind are listed;
  press **Join** next to the one marked `hosting`. A host who is not listed can be joined by typing
  their Steam ID (17 digits) into **Host ID**; the host copies it with **Copy ID**.
- **Join Game in Steam:** a friend who hosts over Steam also has **Join Game** in your Steam friends
  list, and the host can send you **Invite to Game** from there. A request that arrives while you
  are hosting is refused with a notice; from a loaded world the game returns to the title screen first. If the game is not
  running, Steam starts it and the join begins when the title screen appears. For a running game
  this works only while the F8 menu is in Steam mode.
- **Friends only / Anyone** (host): by default a session is open to **Anyone**: whoever knows your
  Steam ID can connect, and LAN players can join the same session by IP. **Friends only** lets in
  only your Steam friends and refuses joining by IP. The **Who can join** row is in the F8 menu on
  the Steam tab before hosting and in the session block while hosting; a change applies at once,
  and players already in stay. A config written by an earlier version keeps its saved value
  (`FriendsOnly = true` under `[Steam]`): press **Anyone** once to open the session.
- A Steam player removed with **Kick** stays out until you host again.
- A guest who is not on a **Friends only** host's friends list gets no answer and sees the
  connection time out.
- `hosting, other version` means that friend runs a different build of the mod; update both sides.
- The first connection can take up to half a minute while Steam finds a route.
- If the menu says Steam is unavailable, start Steam and press **Retry Steam**. LAN play does not
  need Steam at all.

## Dedicated WorldServer And Multi-Ship Bubble Host

Sailwind Co-op supports two multi-ship **WorldServer + Bubble Authority** workflows on top of the same wire protocol:

- **Embedded Bubble Host (`Host Bubble World (Multi-Ship)`):** started by a player from a loaded save inside Sailwind so friends can connect over Steam or LAN while sailing separate ships in different archipelagos.
- **Dedicated WorldServer (`SailwindCoop.Server`):** a standalone headless `.NET 10` server running persistently with zero Unity or GPU requirements, WAL persistence (`operations/*.journal`), and generational checkpoints (with optional companion web UI in `sailwind-server-panel`).

### Embedded Bubble Host (`Host Bubble World (Multi-Ship)`)

1. Load your save and open the co-op menu (**F8**).
2. Set **Bubble port** (defaults to `Port`) and toggle **Steam relay: ON / off** if needed, then click **Host Bubble World (Multi-Ship)** to launch the in-process `WorldServer` alongside your game client.
3. Unlike classic single-bubble hosting, **Bubble Authority** groups nearby crews into independent physics bubbles and tracks empty ships as `Parked` on the server: crews can sail to different archipelagos without the 1 km limit while keeping economy, markets, missions, shipyard refits, and world time synchronized.
4. As two vessels approach each other across open sea, horizon silhouettes appear (~6500 m), wave phases prewarm (~2400 m), and bubbles merge smoothly (~900 m) with physics handover (`VesselHandover`); when vessels separate past ~1350 m, they split back into independent bubbles.
5. When hosting from your loaded save, **Sync World to Save** exports only what a single-player slot supports. Extra or stored ships and their cargo stay in the hosted checkpoint. **Stop Bubble Host** ends the server.

When hosting the same slot again, choose **Resume hosted world** to keep your guests' profiles, extra ships and cargo. Your current single-player game is saved and closed first. The hosted world then loads separately. Use **Save Checkpoint** to keep its progress; this does not merge any newer single-player progress into the hosted world.

Choose **Replace from current slot** only to start over from the loaded single-player save. The old hosted world moves to a `.prior-world-*` recovery directory. Guest profiles and anything missing from the single-player slot will no longer be active. Choose **Cancel** to leave both worlds as they are.

### Connecting To A Dedicated WorldServer Or Bubble Host

- **Directly from the 3D Co-op scroll (no F8 required):** Open **Co-op** on the title screen (or from **Escape** in-world):
  - **LAN / VPN beacons:** Local dedicated servers appear automatically as `[Server] <WorldName> 0/16`.
  - **Steam friends:** Friends playing on a public server appear as `[Server] <FriendName>` (and Steam **Join Game** / **Invite to Game** launches directly to the server).
  - **Saved bookmarks:** Bookmarked remote servers automatically display live pinged player counts (`3/16`).
  - **Join by address / ID:** Enter an `IP`, `domain`, `IP:port`, `[ipv6]:port`, `srv:<host>[:port]`, `steam:<17-digit SteamID>[:port]`, or a 17-digit Steam ID and press **Enter**. If a Dedicated/Bubble server is contacted via standard P2P handshake, it returns `SW_REDIRECT_DEDICATED`, seamlessly redirecting the client to the dedicated session and prompting inline for **Passcode** on the 3D scroll if enabled.
- **Via F8 (`Join` / `Dedicated`):** Open **F8**, enter the server address (`203.0.113.10:7777`, or `steam:<17-digit SteamID>[:port]`), and click **Join** (auto-redirects) or **Dedicated**; on the **Steam** tab, enter the host Steam ID and click **Join Dedicated / Bubble (Steam ID)**.
- **Via Steam friend / relay link:** When the server configures `AllowSteamFriendJoin = true` and a reachable `PublicEndpoint`, any connected player publishes `+sailwind_coop_join srv:<host>:<port>` in Steam Rich Presence.
- **Passwordless identity & no-pause join:** Clients automatically generate a local keypair (`BepInEx/config/SailwindCoop/coop_identity.key`) for handshake authentication (plus a server `Passcode` if enabled). On first join to a world, the client caches the neutral `template.save` locally and loads a compact compressed bootstrap into `Save.CoopSaveSlot` (`slot6.save` by default) without pausing active players on the server.
- **Exporting an existing world:** In a loaded save, open **F8 -> Settings -> Export World Pack** to write a server-ready directory (`server.config.json`, `template.save`, and initial checkpoint) under `BepInEx/WorldServerPack` (or drop any vanilla `slot*.save` next to `server.config.json` on first boot).
- **`ModApi` & `.NET 10` server plugins (Protocol 134+, currently 143 Dedicated / 142 Classic P2P):** Dedicated servers negotiate third-party `SailwindCoop.ModApi` capabilities (`SMC3` world-critical pinning alongside `RequiredModGuids` and `PinFirstClientMods` in `server.config.json`) and optionally load isolated `.NET 10` `ISailwindServerPlugin` DLLs from `server_plugins/` (`EnableServerPlugins = true`). See the [Mod Network API Guide](https://github.com/pander33/SailwindCoop/blob/main/docs/MOD_API_GUIDE.md).

### Teams And Item Ownership (Dedicated)

In `solo_teams` mode (the default on new Dedicated servers), open **Teams** in the 3D menu or F8 to browse teams. Join an open team, apply for approval or accept an invitation. The leader can change the join policy (`InviteOnly`, `Open`, or `ByRequest`) and review requests. **Joining cancels all current solo missions and removes their cargo**, including missions taken while an application was pending. Creating your own team keeps your journal. Leaving starts an empty solo journal.

With the default `CoopProtected` ownership policy, you can carry another player's goods and help unload them, but only the owner can sell a personal purchase (even within a team). Purchases paid from the shared treasury belong to the team. Hold an item and open **Teams** to give it to another online player, share it with your team, or make it public. Public goods can be sold by anyone. The last member leaving inherits the remaining team goods.

### Server Admin Commands

Server operators can manage a live `SailwindCoop.Server` instance from the server console, remotely via `WorldAdminEnvelope`, or in-game using the **F8 -> SERVER ADMIN** card (available when bubble-hosting or connected as an authorized operator):

| Command | Effect |
|---|---|
| `players` / `list` | Lists online player count and each connected peer's `NetId`, name, stage, `Bubble` (`*` on leader), `Boat`, ping, and `PlayerId`. |
| `status` | Shows `WorldId`, tick, game day, connected peers, active playing count, bubble count, WAL `OpId`, checkpoint generation, and pause state (`status --json` / `panel-snapshot` for JSON). |
| `save` | Writes an immediate checkpoint generation to disk. |
| `pause [on\|off]` | Toggles or sets global world pause and broadcasts `PauseState` to connected players. |
| `kick <netId\|playerName>` | Disconnects the online peer matching the given `NetId` or unique player name. |
| `ban <netId\|playerId\|pubKeyHex>` | Resolves an online `NetId` (or explicit `PlayerId` GUID / 64-char public key hex), adds it to `BlacklistIds`, saves `server.config.json`, and disconnects any matching active session. |
| `unban <playerId\|pubKeyHex>` | Removes an identifier from `BlacklistIds` (alias `pardon`) and saves `server.config.json`; use `bans` (`banlist`) to inspect banned entries. |
| `op` / `deop` / `ops` (`admins`) | Grants or revokes operator status (`op <netId\|playerId\|pubKeyHex>`, `deop <netId\|playerId\|pubKeyHex>`) in `AdminIds`, or lists current admins. |
| `whitelist` | Manages allowlist access (`whitelist [list\|add <netId\|playerId\|pubKeyHex>\|remove <netId\|playerId\|pubKeyHex>]`) and disconnects non-whitelisted peers. |
| `modapi` | Prints `ModApi` state/rate counters (`modapi [status]`) or prunes stored state (`modapi prune <modGuid\|0xModId>`). |
| `plugins` | Lists loaded `.NET 10` server plugins, active/suspended status, and fault counts. |
| `drain [on\|off]` | Blocks new joins (`on`, default) or cancels drain (`off`); on standalone `SailwindCoop.Server`, auto-saves a final checkpoint and exits cleanly once 0 peers remain. |
| `stop` / `quit` / `exit` | Console-only: drains sessions, writes a final checkpoint, and exits cleanly (`stop` remotely enables drain mode). |

Remote admin requests are accepted from operators whose `PlayerId` GUID or public key hex appears in `AdminIds`, or from requests carrying `AdminToken` (configured in `server.config.json`; **F8 -> SERVER ADMIN** uses the **Token** field, or blank token on an embedded host). Privilege-escalating `op`, `deop`, and owner promotion require an operator keypair in `AdminIds` or the local server console, never `AdminToken` alone.

## Other Mods

See [MOD_COMPATIBILITY.md](MOD_COMPATIBILITY.md) for the full list of mods with dedicated co-op integration and mods reviewed as compatible out of the box.

Right after connecting, and before the world is sent, the host tells the joining player which other
BepInEx mods it runs. Nothing happens when both sides have the same ones.

If the joining player lacks some of the host's mods, or has another version, the F8 menu opens with a
**Mods** section listing the differences and its buttons.<!--thunderstore: Install the missing mods
yourself, restart the game and join again.-->
<!--full-->
The Thunderstore edition has no
**Download** button: install the missing mods yourself, restart the game and join again. A host
running the Thunderstore edition does not offer downloads either.
<!--/full-->

<!--full-->
- **Download** (full edition) — fetch the missing mods from the host. Available while the host has
  **Sharing: ON** in its F8 menu (`ShareMods`, on by default). The files are checked against the host's
  list and placed into `BepInEx/plugins`; the session then ends and **the game must be restarted** before
  joining again. Existing files and folders are never overwritten.
<!--/full-->
- **Join anyway** — join with your current mods. Things those mods change may not match the host.
- **Cancel** — do not join.

<!--full-->
Mods are programs: a downloaded mod runs on your PC with your rights. **Download only from a host you
trust.** The checksum shown in the list guards against a damaged transfer, not against a dishonest host.

<!--/full-->
Details:

<!--full-->
- Only missing mods are downloaded. A mod you already have in another version is reported, but you
  update it yourself.
- A downloaded folder contains `.coop-installed.json`, which lists what was installed and from which host.
  Delete the folder to remove the mod.
<!--/full-->
- `ModSyncExclude` in the config lists plugin GUIDs that are never compared<!--full--> or shared<!--/full-->. By default it
  holds the XUnity translator, and `SailwindCoop` also automatically skips `BuiltInExcludes`
  (`HelmVR`, `DropSafety`, `EasySweeper`, `ReceiptAlert`, `Voyage Recorder`, and `New Beginnings`);
  add other personal or host-only mods to `ModSyncExclude` as needed.
<!--full-->
- Hosts (full edition): sharing is on by default, so anyone who joins can download your listed mods. Press
  **Sharing** under **Settings** in the F8 menu to turn it off, and share only mods whose authors allow redistribution.
<!--/full-->

### Settings Of Other Mods

A few settings of other mods change the shared world, so the host and the joining player should
have the same value. The joining player sees the ones that differ in the F8 **Mods** section and in
`BepInEx/LogOutput.log`. The join is never refused over them. Change the value in that mod's file in
`BepInEx/config` and restart the game.

| Mod | Setting | Why it must match |
|---|---|---|
| Shipyard Expansion | `[Settings] Add lug sails` | Creates three sails; a rig using them cannot be built without it |
| Shipyard Expansion | `[Settings] Link topmasts` | Ties a topsail's angle to the sail below |
| Towable Boats | `[Settings] Small boats can tow` | Adds towing cleats to the cog, dhow and kakam |
| Anchor Improvements | `[Options] Resize brig anchor` | Changes the brig's anchor windlass |
| Economy Overhaul | `[Traders] Visible traders` | Hides the game's NPC ships and sails its own traders |

Additional shared-world settings (such as **Vittles**, **Better Stoves**, **Dizzy.Clothesline**,
**Climate**, **SimpleTides**, **Tent and Plank**, **Boat Colors**, **Player Home**, **Ship Shuffle**,
**Scrambled Seas**, and **Terra Incognita**) are also checked automatically at join; see
[MOD_COMPATIBILITY.md](MOD_COMPATIBILITY.md) for the complete list. Purely local settings may
differ between players.

Known behaviour with other mods:

- **Shipyard Expansion**: sail angle, jib flip and sail texture are sent with a refit, and a guest's
  refit updates them in the host's save.
- **Anchor Improvements**: version 1.1.7 on Thunderstore fails to load on game 0.38 and newer, with
  or without co-op (reported by its users). With version 2.0.0 (its GitHub source), an anchor thrown
  by a guest is sent to the host with the throw's speed.
- **Towable Boats**: tow lines go through the host like any mooring rope, and guests' copies of
  towed boats stay driven by the host during a shared sleep.
- **Sail Collision Fix**: a rig the host builds with it reaches everyone; a player without it just
  cannot build the same rig at a shipyard.
- **HMS Leopard**: bell, lower/upper/quarter gunports, cannons and carriages (single and broadside),
  cutter launch/hoist and cutter rowing sync across the crew and on late join.
- **Vittles, Better Stoves, Dizzy.Clothesline, BetterPorts, Crystal Isles Sail Pack, MooringLineFix,
  NANDCommand, Sailwind Radio, Custom Paintings, New Beginnings, and Voyage Recorder**: have dedicated
  co-op integration; see [MOD_COMPATIBILITY.md](MOD_COMPATIBILITY.md) for exact scope and required
  install folders.
- A mod that fails while the game starts is not listed by the loader, so it is missing from the mod
  comparison. **Export report** (F8, Settings) lists such DLLs as `plugin.notLoaded`.

### Economy Overhaul

Economy Overhaul (1.1.5–1.2.2) keeps one economy, one set of loans, and one set of trade offices
(1.2.0+, synchronized via `OfficeStateSync`) for one player. In co-op the host owns them:

- **Loans, ship rentals, repayments, bankruptcy, and trade offices (1.2.0+) are the host's.** A guest
  who tries one is told so. The daily loan, rental, and trade-office processing runs only on the
  host, so a guest is never charged for the host's loans and mirrors office state via `OfficeStateSync`.
  Financed cargo (bought on a loan) is the host's to open, use and sell. Leave it
  to the host. The host shares the current list of financed cargo, including loans made after a
  guest joins. Guests are refused opening, using or selling that cargo.
- Ships the host rents, returns or loses to a lender change owner for everyone.
- Goods a guest buys or sells through the trade book, also in bulk and through a hired cart, appear
  or disappear for everyone.
- Mission modifiers (Bulk, Pristine, Rush, Fragile) stay on a mission a guest accepts.
- A guest's plank repair and pole bracing act on the host's ship.
- **The host's markets are everyone's.** Stock and prices at every port, port capacity, demand
  events and currency rates follow the host's game; a guest's own market simulation stays off while
  connected. Guest trades in the book, at shops and at currency booths update the shared markets.
- A completed shop sale removes the item for the crew. Buying from a shelf shares the purchased
  item and clears its place. A guest's buyback clears the seizure from the host's world.
- **Still per player:** the price reports of other ports in the trade book, the visible traders
  (each game sails its own), cargo water damage and fragile damage. A guest may see a trader the
  host does not, or a slightly different condition on the same crate.
- Install it on every player or on none. With it on a guest only, it treats the host's world as a
  first installation (market stock cleared, a preparation before play); the F8 Mods section warns
  about this.

## Crew Status And Session Access

- The F8 **Crew** list shows whether each player is waiting, comparing mods, receiving/loading the world, ready, or failed.
- Ping and the last known boat are shown beside each player.
- The host may close the session to new joins without removing anyone already connected.
- Removing a guest uses a two-step confirmation and sends that guest a readable reason.
- **Fast in-place reconnect** resumes a guest who stays in a matching P2P or Dedicated world copy and reconnects within 5 minutes (`<= 5 min` / 300 s) without returning to the title screen or re-streaming the save (P2P verifies the live session token and save version without pausing the host; Dedicated verifies world identity, template SHA-256, world epoch and player slot, and freezes disconnected character needs while waiting). If the reconnect window has expired or the world state/token no longer matches, reconnect falls back automatically to a full fresh join (returning to the title screen first from a loaded world; `AutoReconnect` retries automatically after unexpected drops, except on deliberate host/server shutdown or kick).
- **Export report** (under **Settings**) creates a single diagnostic text file that can be attached to a bug report.
  It holds the session state, your character's needs, the installed plugins and the last few
  hundred lines the mod would have logged, even if logging was off. Press it on every machine
  right after the problem, before restarting the game: the lines live in memory only. The file
  name ends with the role (`-host`, `-client`). It can contain player names, LAN addresses and
  Steam IDs.

## Reporting A Problem

Routine logging is off by default; serious errors still use a limited log budget. Press F8 → **Logging** to switch full diagnostics on,
reproduce the problem, then attach `BepInEx/LogOutput.log` and say which mod version each machine was
running. Turning logging on afterwards does not help — the log will not contain the moment it broke.

## Known Limitations

- This is an early mod; expect occasional edge cases.
- The host world is authoritative; independent guest world changes are not merged back.
- Unusual item subclasses may need specific sync support.
- In classic single-bubble P2P co-op, multi-boat control workflows are less mature than same-boat sailing; use **Host Bubble World (Multi-Ship)** or **`SailwindCoop.Server`** for multi-ship voyages across separate archipelagos.
- High latency can cause temporary visual delay even when the authoritative result eventually converges.
