# Sailwind Co-op Player Guide

This guide covers SailwindCoop 0.22.0. Use the same build as your server or host.

A Dedicated server, or the game of the player who hosts, runs the world and keeps your character
progress. Use Sailwind **1.0.7** and matching SailwindCoop client and server
builds. Update the server, host and all guests together. Previous Open World profiles are not migrated. Keep their files
separately and start in a new directory, or restore a compatible Dedicated backup.

### New in 0.22.0

This update focuses on more reliable sailing, trading, missions and mod compatibility. Not every gameplay scenario has been verified in game.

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

## Start Here

1. Get the same version as the server or host, plus the address and passcode if the server is
   not listed on the **Co-op** page.
   The client and server need matching SailwindCoop **0.22.0** builds, Sailwind **1.0.7**
   and a matching world profile.
2. Install SailwindCoop as described in the README or use the server's download link, then start
   Sailwind.
3. Choose **Co-op** on the title screen and select a public or discovered server or a bookmark. Or
   choose **Join by address** and enter the address. Enter the passcode if the page asks for it.
4. Choose a starting location if asked. Sail together or take separate ships. When you finish,
   choose **Co-op -> Disconnect**. Rejoin with the same client identity to keep your progress.

**In-game Co-op Guide:** Every character receives a built-in **Co-op Guide** scroll once per world
in a free belt slot (if your belt is full on join, free a slot and rejoin, or read the same pages
under **Escape -> Co-op -> Help**). Scroll the mouse wheel to turn pages, right-click to roll or
unroll the scroll, and middle-click while open to open this full guide in your browser.

If you lose your **HeraldChat** scroll, free a belt slot and choose **Escape -> Co-op -> Recover Herald Scroll**.
This option appears in worlds that support recovery and issue the scroll as a starter item.
You can request a replacement only when you have no Herald Scroll in your hand or on your belt.

**Before joining another team:** finish any solo deliveries you want to keep. Joining another team
cancels your solo missions and removes their mission cargo.

## What You Can Play Now

| Mode | What to expect |
|---|---|
| **Dedicated (available)** | A separate server keeps the world running and saves shared state and character progress. You join it from the game. The server operator supplies a reachable address and the matching build. |
| **Host from the game (new, still being tested)** | The same world runs inside the owner's game, and only while that game is open. Friends join over LAN, VPN or Steam. See [Hosting From The Game](#hosting-from-the-game). |

Classic 0.14.x clients cannot join 0.22.0 worlds. Keep old Classic saves separate.
You can use your group's own server or a public one from the **Co-op** page. A public server is run
by its operator: it may be offline, require a passcode or run a different build.

<!--full-->
## Editions

The mod comes in two editions that use the same protocol and can play together. The **Thunderstore
edition** (<https://thunderstore.io/c/sailwind/p/pander33/SailwindCoop/>) joins servers and compares
your mods with the server when connecting. The **full edition** adds downloading missing or
updatable mods from the server. The title of the status overlay shows the edition, for example
`Sailwind Co-op 0.22.0 (Thunderstore)`. Sections below that apply to one edition say so.

<!--/full-->

## Joining A Server

- Start Sailwind and choose **Co-op** on the title screen. The page lists public servers,
  discovered Dedicated servers, saved bookmarks and friends on a public server. Select a server from the list, or select
  **Join by address**, enter the address and press **Enter** (the button reads **Join** while you
  type). If the server needs a passcode, the page prompts for **Passcode** before joining.
- An address can be a host name or IP with an optional port, such as `sailwind-mp.online:7777`,
  `127.0.0.1:7777`, `[IPv6]:port`, or a Steam server invite starting with `srv:`.
- Public servers come from
  [`servers.txt`](https://github.com/pander33/SailwindCoop/blob/main/servers.txt) in the mod's
  repository; only those that answer are shown. To turn the list off, set
  `Network.PublicServers = false` in `BepInEx/config/com.sailwind.coop.cfg`.
- Select **Settings** on the Co-op page to open **Co-op Settings** (**General**, **Audio**,
  **Voice**, **Controls**). These settings are also available in the pause menu under **Co-op -> Settings**.
- **Player names** on the **General** tab shows the names of other players over their heads, also
  through walls and decks. Names are fully visible up to 40 m and fade out by 500 m. It is off by
  default and changes only your own screen (`Coop.ShowPlayerNames`).
- The Co-op page keeps your last server on top as **Join again**; all other servers and friends are
  under **Servers**. Turn the pages of a long list with **< Prev** / **Next >** or the mouse wheel.
- Press **F8** (the **Co-op menu** key) to open the **Sailwind Co-op** window. Its tabs are
  **Session** (joining again, **Teleport to boat**), **Crew** (portraits and teams), **Voice** and
  **Settings** (with diagnostics). The Co-op page shows **More (F8)** for the same window.
<!--full-->
- **Updates & version switching:** when a newer release is on GitHub, or a server runs another
  SailwindCoop version (including LAN/Steam rows marked `(ver)` or a version-mismatch refusal), the
  3D **Co-op** page and F8 menu explain the mismatch and offer to switch to that official GitHub
  release in either direction (updating the plugin and `SailwindCoop.Patcher` together), then
  **Restart game now** (on Wine/Proton, restart manually through your launcher or Steam). It takes
  only the official releases of this repository.
<!--/full-->
<!--thunderstore: - **Updates:** LAN/Steam rows marked `(ver)` and version-mismatch refusals explain which version the server runs; switch to that version in your mod manager and restart the game.-->
- Joining from a loaded personal world asks for confirmation and saves that world first. The
  received template loads into the hidden Co-op slot, `slot6.save`. Ordinary save slots stay
  untouched.
- **Auto-reconnect** can recover an unexpected drop. A matching loaded scene may rejoin in place
  within five minutes; a changed world or incompatible scene requires a fresh join. Kicks and
  deliberate shutdowns are not retried.
- Only join servers you trust. Your client loads the server's supplied world template.
- The connection is encrypted. Your game remembers the key of every server you join. If it shows
  **SERVER KEY CHANGED**, ask the operator whether the server was moved or reinstalled. Choose
  **Trust new key** only if it was; otherwise choose **Cancel**.

## Hosting From The Game

Hosting is new and still being tested. Keep backups of worlds you care about.

1. Load any solo save slot (or start a **New Game** in an empty slot if you want a fresh co-op world),
   then open the pause menu and choose **Co-op -> Host this game** (or use **Host this game** in the **F8** window).
2. Configure the session right on the confirmation screen:
   - **Guests**: choose how new friends enter the world:
     - **Host's crew** *(default)*: new friends spawn right on your boat (or next to you) and join your crew automatically.
     - **Own boat & port**: new friends pick their own starting region and get their own starter boat in their own crew (or choose to spawn aboard an online player's boat).
   - **Access** decides who can join:
     - **LAN + Steam friends** *(default)*: players can join by IP/LAN or by your Steam invitation.
     - **Steam friends**: friends you invite with **Invite via Steam**. A friend first opens **Receive
       Steam invite...** on the **Co-op** page or in the **F8** window. Steam must be running for both of you.
     - **LAN / VPN**: players who can reach your address. Configure the UDP port, player limit and LAN search
       in **LAN settings...** (allow the port in your firewall).
     - **This PC**: only game copies on the same computer.
     - **Owner only**: nobody else.
   - **Passcode**: optional password for this hosted session (recommended before using **Open to internet**).
3. Confirm **Host this game** to save and reload the game into co-op.
4. While you host, the **Co-op** page of the pause menu has **Save and stop...**, and
   **World controls...** has **Invite via Steam**, **Lock session**, **Pause world**, **Pass out mode**,
   **Open to internet** and **Save checkpoint**.

Finish with **Save and stop...**: it saves the world, disconnects everyone, and writes your progress back
to the original solo slot while keeping an exact copy of the replaced slot plus up to four earlier backups.
Friends, their boats, their crews and their items carry over automatically the next time you host that slot.
If a previous hosted run was not written back, the game asks before loading that save again.
Choose **Continue hosted game** to recover the hosted world. Review access and guest settings before
you start it. The defaults are **LAN + Steam friends** and **Host's crew**. Enter a passcode again
if you want one. Returning players keep their progress and crew when you change the guest start mode.

## How The Shared World Works

- The Dedicated server owns durable world state: crews, inventories, wallets, missions, markets,
  saves and character progress.
- Nearby players share a physics bubble; crews in different archipelagos can sail independently.
  One player in each bubble is elected as its **bubble leader** and simulates that bubble's boats,
  waves and physical interactions. Leadership can change during play without ending the session.
- If you disconnect, your character waits for you on the server; food, water and sleep needs do
  not drain while you are away.

## Economy

New Dedicated worlds start with personal wallets. When creating a team in **Teams**, choose
**Money: personal wallets** or **Money: shared treasury**. In the F8 window, use
**Shared Treasury: ON/off** with **Form Crew**. A team leader can change the choice later in
**Teams -> Team settings**. The F8 **SESSION** card has no wallet toggle.

**Shared treasury.** The server keeps team funds separately from each player's personal reserves.
Actions paid from that treasury affect the team balance, not another player's personal wallet.
Use the team's treasury controls to deposit or withdraw funds as permitted. Recovery fees come
from personal reserves.

**Personal wallets.** Each player has a wallet of their own:

- Each player pays with their own wallet.
- Each player receives money into their own wallet.
- Buying an item creates or claims a shared physical item so the crew can see it and use it.
- Selling an item removes the shared physical item from the world.
- Currency exchange and trade UI browsing are local UI actions.
- You can hand money to a player standing next to you. Look at them and hold `H`: your avatar holds
  out a hand with a coin, and a note on screen shows the amount. The mouse wheel changes the amount,
  the middle mouse button changes the currency. The other player looks at you and presses `H` to
  take it. Release `H` to lower your hand without giving anything. The key is `UI.GiveKey` in the
  config file; change it if `H` is bound to something else. Money can only be handed over in
  person; there is no way to send it to a player who is somewhere else.

Example: when a player buys a good at a market, the purchase is charged to their wallet or team
treasury on the server. The bought item is then shared so the crew can see it and interact with it.

## Missions

The Dedicated server keeps the authoritative mission journal for each team, including solo teams.

- Clients open the native mission UI. Mission offers need not share one local offer index.
- Supported freight deliveries resolve the matched crate, journal progress, payout and reputation on
  the server.
- With a shared treasury, the payout goes into the team's treasury. In personal-wallet mode,
  eligible online teammates share the payout, with any rounding remainder going to the player
  reporting the delivery. Players in other teams do not share it.

If the local mission UI disagrees with the server, use the journal returned by the Dedicated server.

## Cargo And Port Storage

Cargo uses local money, shared physical membership.

- Loading or unloading cargo runs against the acting player's wallet or team treasury.
- The result is mirrored as item membership in the cargo carrier.
- A cargo item unloaded by a player should appear in their hand and be visible to the crew.
- Cargo items are tracked as shared items once they are outside personal inventory.

Known practical advice: after unloading cargo, wait a moment for the item to settle in hand before
throwing or placing it.

## Items

Most sold physical `ShipItem` objects are synchronized.

Supported item behavior includes:

- pickup and drop;
- carrying items in hand;
- throwing, knockdown, and mid-air catching (click Pick Up with an empty hand as a thrown item
  flies within reach). Set `Accessibility.ReduceKnockdownCameraMotion` in the client config to limit
  the camera effect;
- placing or hanging items;
- moving items while the boat is underway;
- hatchet chopping into firewood and compound tool/consumable operations (cutting, salting,
  elixirs, oakum, oil, candles, tobacco);
- item amount, heat, steam and health for many consumables/tools;
- spyglass zoom/folding and quadrant eye-level poses, plus live 3D chart navigator cursor/ruler on
  map tables;
- crates and crate unsealing;
- port cargo carts (individual storage for each player; under `CoopProtected`/`StrictPersonal`, another player's protected items cannot be stored
  into your personal cart);
- fishing rod cast visuals, rod hook state, and caught fish authoring;
- personal belt transitions.

Belt inventory is private to the player and saved by the server. Port cargo carts also provide individual storage: clearly owned legacy cargo moves into its owner's cart, while unowned legacy items remain accessible until withdrawn. Items taken back out become visible to other players when held or placed in the shared world.

## Food, Drink, Consumables, And Tools

- Eating or drinking affects the acting player's own needs.
- The consumed shared item is removed or updated for everyone.
- Bottles and similar items sync their amount/health when changed.
- Hammer/nailing actions are shared so the target item's nailed state is visible to everyone.
- Some held tool behavior is supported, but new unusual item types may still need specific sync
  handling.

## Fishing

Fishing is partly local and partly shared.

- The rod holder's bobber/line visuals are sent to other players.
- The actual catch is confirmed by the bubble leader so the fish becomes a shared item.
- Hook attach/detach state is synchronized.

If a bobber looks slightly off during latency spikes, the catch result should still converge
through item sync.

## Boat Controls

The bubble leader simulates boat physics for its area. Shared controls include:

- sail ropes and winches;
- reefing;
- steering wheel and rudder command;
- anchor rope length;
- anchor pose and dropped/raised state;
- several shared deck toggles;
- pushing interactions that affect boat physics.

You can interact with many controls, and the bubble leader applies the result and sends it back.
Brief visual delay is normal on slower connections.

## Mooring And Anchor

Mooring is synchronized through the bubble leader.

- Unmooring a rope sends a request to the bubble leader.
- Mooring to a dock is matched by dock position.
- Rope length changes are mirrored.
- The anchor's position and set state are driven by the bubble leader.
- **Boat recovery & port mooring:** recovering a boat to a port (or an admin port move) moors small
  and medium hulls automatically at a free surveyed pier berth when one is available, avoiding
  unowned `FOR SALE` starter boats. Large hulls (such as the Ganja and Jong), or ports where every
  berth is occupied, anchor safely at the port's surveyed anchorage instead. By default on Dedicated
  servers, passing out from needs on a floating boat wakes you in place on deck for a reduced fee
  unless the operator enables port recovery (`PassOutRecoverToPort = true`).

Edge cases to watch:

- joining while another player is already moored;
- unmooring immediately after joining finishes loading;
- dropping or raising anchor near docks or shallow water.

If a rope looks wrong after a join, try unmooring and mooring again after everyone is fully loaded.

## Damage, Water, And Repairs

Boat damage follows the bubble leader.

- Hull damage, water level, oakum, water intake, and sunk state are mirrored to the crew.
- Bilge-pump use is sent as a held action to the bubble leader.
- Oakum repair and water bailing are sent as damage requests.
- The bubble leader applies the real damage state and broadcasts snapshots back.

## Sleep, Time, And Pausing

The Dedicated server controls world time and sleep.

- World time advances on the server's clock.
- shops and shipyards still close from 18:00 to 07:00 local solar time by default. The world owner can keep them open:
  `ShopsOpenAtNight` or `nightshops on` on a Dedicated server, **Night shops** in **World controls** with **Host this game**.
- Time is skipped only when **every eligible player lies down** (a paid tavern night counts):
  whoever lies, sleeps, rested or not. Then every screen goes dark and the server fast-forwards the
  shared world clock: adaptively up to **16 times** normal speed in open sea (ramping `4× → 8× → 12× → 16×`),
  or **144 times** when everyone permits a time skip. At sea the ship sails on at the same rate, so
  a night asleep covers the distance of a night awake, and a full 4.5-hour sleep takes about
  40–50 seconds in open ocean. Speed automatically steps down near land or other vessels (`8×`/`4×`/`2×`),
  during heavy storms or hull flooding (`4×` with real waves), in VR or open menus (`4×`), or if the
  bubble leader's PC needs a lower rate. Behind the fully black screen, hidden 3D/ocean rendering is
  paused to keep physics smooth (disable locally with `[Coop] SleepRenderShedding = false`, which
  caps sea sleep at `8×`).
  Everyone recovers, and everyone gets hungry and thirsty at the same rate. One rested player does
  not wake the others: at sea the sleep ends when the whole crew is rested, at a mooring or ashore
  it lasts the usual length. A crew that is already rested skips time only at a mooring or ashore.
  A player who has touched no control for 20 minutes counts as away and does not hold the others up.
- When the shared sleep ends, everyone is put out of bed.
- A player who lies down while someone stays up, or collapses from exhaustion, sleeps by himself.
  His screen goes dark and his sleep need recovers at four times the normal rate. Hunger and
  thirst stand still, and the world keeps its normal pace for the others.
- That sleep ends when he is rested: the screen clears and he can stay in bed. Lying there he
  does not get tired, hungry or thirsty, and still counts as asleep, so the shared sleep starts as
  soon as the rest of the crew lies down. Any key gets him up after the first 3 seconds; a player
  who collapsed outside a bed is woken by any key too.
- A hit that damages his boat, or water coming over its side, wakes a player asleep by himself.
- A tavern night taken alone restores the player but does not skip to the morning.
- Once the screen is dark, press Escape or use the native bed controls (after about 3 real seconds)
  to leave a shared sleep. World time returns to normal, and the other players continue sleeping
  individually. A hard hit, running aground or water coming into the hull wakes the whole crew,
  as in the single-player game. A boat rubbing at its mooring does not.
- Loose cargo stays where it was on deck while the crew sleeps. Its weight still affects the ship.
- A player woken by his own hunger or thirst gets up alone. Time stops running fast, and the
  others sleep on, each by himself, until he lies down again. A player who is nearly out of water
  or food cannot take part in the shared sleep: he is woken a few seconds after it starts.
- At a mooring, ashore and in a tavern the game speeds up the day clock further, so the crew spends
  less real time asleep.

Time only advances while the server is running; you cannot independently skip time on your client.

Only server operators (with an admin identity or admin token) can pause or resume the shared
world, from **Escape** or **F8**. Other players see `World paused by the server.` The Dedicated
world does not pause for joins; players already sailing keep playing while a new player loads.

Hot springs (onsen) entrances share their open state. The first opening is paid in the native
client, and the entrance then shows **Open** for everyone, including late joiners. Nobody pays to
open the same hot spring again.

## Sea, Waves, And Weather

The sea and local weather follow the active nearby group of ships. World time follows the server's clock.

- Wave shape, size and direction stay synchronized within the active group. Wind and weather can change when you sail into another group; they are not yet one global simulation.
- the water and nearby ships use a shared presentation clock, with smoother wave transitions when groups merge or separate.
- The sea stops while the world is paused, and resumes with it.

If the water ever looks different on one machine, press **Dump water state** (**F8 -> Settings
-> DIAGNOSTICS -> Dump water state**) on both machines at the same moment and compare the
two `debug/water-*.txt` files - they are plain `key = value` text meant to be diffed.

## Shipyard And Boat Purchases

Shipyard browsing is local UI, but world-changing results are confirmed through the server.

- Boat purchases are confirmed by the Dedicated server, which sets the price and assigns the boat
  to your crew. A simultaneous second buyer is refused without being charged.
- Shipyard refits and paint are paid in your client and then synchronized to the server save.
  Complex customization is only partly synchronized. improved paint and repair quotes, including current exchange rates.

Avoid making rapid shipyard changes during unstable connections.

## Embark, Disembark, And Multiple Boats

Player position is synchronized in either boat-local or world-real coordinates.

- Walking on the same boat is the best-supported case.
- Disembarking to land is supported through player pose sync.
- **Teleport to boat** (**Escape -> Co-op**, or **F8**) puts you back on a deck if you
  fell overboard or the boat left without you. It picks the boat you last stood on, otherwise the
  bubble leader's boat, then another nearby eligible crew boat, and places you where you last
  stood, next to the crew, or amidships. A rope end, anchor or winch in your hand is released
  first; an ordinary item stays in your hand.

## Avatars And Skins

- Open **Co-op -> Settings -> General -> Avatar**, or **F8 -> Settings -> PLAYER -> Avatar**,
  to launch the live 3D Character Studio (`Customize`, `Outfits`, and `World NPCs`).
- By default (`npc:auto`), Sailwind Co-op builds modular NPC sailors strictly from the game's own
  native Synty character parts without external `avatar.bundle` assets, so every player sees the
  exact same crew appearances. Your own sailor casts an animated shadow in first person (using the
  game's shadow settings, without drawing the character or belt over the camera) and is rendered
  locally in third-person and detached/free-camera views. Players with colliding default looks are
  automatically differentiated, while custom outfits (`npc:custom|...`) stay exact so a crew can
  wear matching uniforms.
- Avatars (both remote crewmates and your local third-person sailor) animate with a calibrated
  procedural directional gait (360-degree walking, strafing, backing, swimming, airborne/landing,
  crouched, seated, leaning, and sea-legs deck tilt), two-bone arm and wrist IK (steering wheel
  spokes, revolving winch cranks, bilge pumps, oars, brooms, large items, and eye-level
  instruments), and upper-body action overlays (eating, drinking, pipe smoking, axe/hammer/knife/
  broom/oakum tool strokes, oar rowing, fishing rod cast/reel, rigging climb, item catching,
  instrument playing, and mooring hauling).
- Customize 17 body, hair and clothing slots plus whole-body and per-part colors, and save/load
  presets in `outfits.txt` inside your co-op profile folder (`%LocalAppData%\SailwindCoop\profile\SailwindCoop\`
  on new installs, or `BepInEx/config/SailwindCoop/` on existing packs).
- Skin and color changes update live on other players in place during a session. If the game's
  shared NPC template has not loaded yet, players temporarily appear as a simple capsule proxy
  until the template is captured.

### Gestures, Sitting, And Deck Atmosphere

- Hold `G` during a session to open the gesture wheel, move the mouse to a gesture and release.
  Release in the middle, or press `Esc`, to cancel.
- Gestures include Wave, Land ho!, Point, Come here, Applause, Shrug, Salute, Hooray, **Cheers!**
  (clinks mugs/bottles with a nearby crewmate), **Sit**, **Lean**, and **Dice table** (sets up a
  deck dice table; see below). "Land ho!" and "Point" aim where you are looking; "Land ho!" also
  shouts in 3D space.
- **Sit** (the gesture wheel, or `Coop.SitKey` if you bind one) seats you where you look - on the
  deck, benches, gunwales, piers, or placed barrels and crates, including across pier and
  neighboring boat decks.
- **Lean** (the gesture wheel, or `Coop.LeanKey` if you bind one) leans against railings/gunwales
  or back against a wall or mast while keeping your hands free for a pipe or mug.
- Crewmates also display 3D footsteps, splashes and work/tool sounds (adjustable in **Co-op ->
  Settings -> Audio**), pipe smoke and glowing embers, wet drips after climbing out of the water,
  drunk sway, and cold-weather breath vapor.
- Walking or pressing `Space` ends a gesture, sit or lean. Keys can be remapped in **Co-op ->
  Settings -> Controls**, or under **F8 -> Settings -> Controls** and in
  `com.sailwind.coop.cfg`.

## Proximity Voice Chat

Spatial voice travels with your Co-op session. You do not need a separate Steam Voice call.

- **Talk modes:** **Push-to-Talk** (default, hold `V` / `Voice.PushToTalkKey`), **Open Mic** with
  voice activity detection (`Voice.VoiceOpenMic`), or **Mic Off**. Switch modes, pick a
  microphone, toggle the optional **Noise filter** (RNNoise neural noise suppression,
  `Voice.VoiceNoiseSuppression`, off by default), adjust **Mic gain** and **Open-mic gate**, or
  verify your input locally with **Test Mic** under **F8 -> Voice**. The
  same is in **Co-op -> Settings -> Voice**, where the test is **Test microphone**; the keys are in
  **Controls**.
- **3D range & acoustics:** normal voice carries up to ~55 m; holding the optional **Shout** key
  (`Voice.VoiceShoutKey`) extends range up to ~120 m with a focused shout tone and a free-hand
  cupping gesture. Diving underwater muffles speech on both the speaker and listener sides. With
  **Sound occlusion** enabled (`Audio.SoundOcclusion = true` by default, toggleable under
  **Co-op -> Settings -> Audio** and **F8 -> Settings**), crew actions, footsteps, ship
  gear, and voice chat are muffled smoothly through ship decks, cabin walls, closed hatches/doors,
  and island buildings.
- **Per-crewmate controls:** mute or scale any crewmate from `0%` to `200%` under **F8 -> Crew**, or choose any player in **Co-op -> Players** and use **Mute** and **Voice
  volume** (`50%` to `200%`); preferences persist in `voice_peers.txt` inside your co-op profile
  folder (`%LocalAppData%\SailwindCoop\profile\SailwindCoop\` on new installs, or
  `BepInEx/config/SailwindCoop/` on existing packs).
- **Speaking visuals:** speaking crewmates show subtle head micro-nods, cold-weather speech vapor,
  underwater air bubbles when speaking submerged, and optional mouth sound-wave rings
  (`Voice.VoiceVisualMode`: `Always`, `Shout only`, or `Off`, also **Avatar waves** in settings).

### Deck Dice

Two games for two to five players at a low folding table, played sitting on the deck (crouch).
The table owner chooses **Three Rounds** or **Liar's Dice** in close view while the table is in
the lobby. Changing the game resets everyone's ready confirmation. The hint under the crosshair
names what the pick-up button and the use button do on the part of the table you are looking at.

- **Set up a table:** hold `G`, choose **Dice table** and point at a solid surface within 3 metres.
  It can be a sloping deck, pier, crate, control or the ground. Turn the table with the mouse
  wheel and press the pick-up button to place it; the use button cancels. Aboard a boat the
  table moves with the hull. Ashore it stays at the chosen spot, even if you move the crate.
  Each player can have one table, with one table per boat and up to five in one bubble.
  Setting up yours again moves it unless a game is in progress.
- **Sit down and start:** look at any part of the table and press the pick-up button to join.
  Press the cup or **Ready** in close view to say you are ready. The party starts by itself as
  soon as everyone seated is ready (two players or more).
- **Three Rounds:** the cup rolls three dice. Press a die to keep it, the cup to reroll the others
  once, or the score board to take the points. Points are the sum of the dice, plus 4 for a pair
  or 12 for a triple. Three rounds; the highest total wins and equal totals share the victory.
- **Liar's Dice:** everyone starts with five hidden dice. Hold **P**, the right mouse button, or
  **Hold to peek** in close view to inspect your own hand. Ones are ordinary faces, not wild. In
  your turn, bid how many dice of a face you believe exist across all hands. Increase the
  quantity, or increase the face while keeping the quantity. The panel offers quantity and face
  buttons; arrows adjust them and **Enter** submits the bid. Press **L** or **Liar!** to challenge
  the previous bid. All hands are revealed: if the bid exists, the caller loses a die; otherwise
  the bidder loses one. Read the result, then press **Space / Next round**. The loser opens the
  next round, or the next surviving player if the loser has no dice left. The last player with
  dice wins. Spectators receive no hidden faces.
- **Pause:** the use button on the score board pauses the party. Stepping away from the table or
  going to bed can pause it too. Everyone seated presses the cup to go on. The board offers a vote
  to cancel; a seated player can also leave at the cup. A connection loss ends an in-progress
  party instead of pausing it, and the server refunds any stake.
- **After the party:** the cup offers a rematch. The owner can fold the table using the score
  board, including during a pause. Tables belong to the running session and are not saved with the
  world. The result stays on the score board while its table remains open. The server keeps the last
  200 completed games, and participants can look up their own after reconnecting. On an older server
  the board shows **Match history unavailable on this server**; stakes are still paid or refunded.
- **Stakes:** seated players can change the stake with the mouse wheel on the score board before
  starting. A change asks everyone to confirm again. The server handles the in-game coins,
  including payouts and refunds, for personal wallets and shared treasuries.
- **Close view:** sitting down brings the table close, so that it fills the screen. The cursor is
  free there: the left mouse button does what the pick-up button does and the right one what the
  use button does in Three Rounds. Press `Esc`, `T`, **Step back**, or take a step aside to step
  back; a seated player comes close again with the pick-up button on the cup, and `T` on a table
  you are looking at opens the view for anyone, also for a player who only watches. The other
  players see no difference. `Dice.CloseUp = false` stops the view from opening by itself, and
  `UI.DiceViewKey` changes the key.
- Players who do not sit down see the table, the rolls and the score like everyone else.
- If the table looks wrong, turn off `Dice.LitMaterials` in the config file.

## Saving And Character Progress

- The Dedicated server's world save is the source of truth for the shared world.
- Your character progress belongs to the Dedicated server and survives reconnecting with the same
  identity.
- New player profiles (your co-op identity key, saved outfits, voice peer volumes, known servers and
  bookmarks) are stored outside `BepInEx` under `%LocalAppData%\SailwindCoop\profile\`, so updating
  or reinstalling the mod does not reset your character. Existing independent mod packs or hosted
  worlds keep using their original profile folder.
- Choose **Disconnect** from **Co-op** or **F8** when you finish, so your character is saved on the
  server and your session ends cleanly.
- While disconnected, the F8 window shows **Client** with **New Client** to select an empty local
  client slot; it never replaces an existing character.
- **Reset Start** requires a second confirmation. It archives the selected slot's local character
  and co-op identity in matching `.coop-reset-:` folders alongside the original profile directories.
  It doesn't reset single-player slots or delete data on the server.
- If the log reports an interrupted reset, close all game windows and back up the affected files
  before recovery. The log names the slot's `.reset.pending` marker, whose contents identify its
  archive folders. Restore missing files from those folders to their original locations without
  overwriting newer files. Remove the marker only after verifying the original files are back. If
  files conflict, keep both copies and ask for help before reopening that slot.
- Before a long session, make a normal backup of important Sailwind saves.

## Recommended Play Flow

1. The server operator starts `SailwindCoop.Server` with the [Dedicated Server Guide](Server/README-SERVER.md).
2. In Sailwind, choose **Co-op** on the title screen and join the server from the list or with
   **Join by address**.
3. Wait for the world to load and choose a starting location if prompted.
4. Press **F8** or **Pause (Escape) -> Co-op** when you need **Teams**, **Settings** or
   **Disconnect**.

## Playing Over Steam

On a Dedicated server configured with `AllowSteamFriendJoin = true` and a reachable public
endpoint, players can share that server through Steam. Click **Join Game** for a friend on that
server or accept an invitation. Steam is a way to find the same Dedicated server, not a way to
host a different type of world. The game still connects directly to the advertised UDP endpoint. A world hosted from the game with **Steam friends** access is different: its connection goes through Steam, see [Hosting From The Game](#hosting-from-the-game).

## Dedicated WorldServer

The standalone server runs without Unity or a GPU. It writes operations and periodic checkpoints.
The server operator can run `backup` at the server console to make a portable archive; restore it
only into a new directory using a matching build. This operation does not move the server config
or separately installed plugins. It does not convert the world into a solo save.

LAN beacons can discover local servers. An internet server appears on the **Co-op** page if it is
on the public list; otherwise join it by address (it is then kept as a bookmark) or follow a Steam
link. A world created by an old Co-op build may not open in this build.
Keep its files in a separate directory and do not overwrite them.

## Teams And Item Ownership

Dedicated worlds let you play solo or in a team. Open **Teams** in the 3D Co-op page or
press **F8 -> Crew** to browse teams. Join an open team, apply for approval or accept an
invitation. The leader can change the join policy (**Access: Open**, **Invite only**, or by
request) and review requests with **Approve** / **Decline**. **Joining cancels all current solo
missions and removes their cargo**, including missions taken while an application was pending.
Creating your own team keeps your journal. Leaving starts an empty solo journal.

With the default `CoopProtected` ownership policy, you can carry another player's goods and help
unload them, but only the owner can sell a personal purchase (even within a team). Purchases paid
from the shared treasury belong to the team. Hold an item and open **Teams** to give it to another
online player, share it with your team, or make it public. Public goods can be sold by anyone. The
last member leaving inherits the remaining team goods.

In the 3D Co-op page you choose the thing first, then what to do with it:

- **Players**: everybody online with ping. Choose a player to mute, change the volume, invite, give the
  held item, make team leader or remove from the team.
- **Teams -> Boats**: choose a boat to join it, rename it, give it to another crew or sell it.
- **Teams -> Requests** (or **Invitations** when you sail alone): the **Teams** button shows how many
  are new.
- **Teams -> Money**: move money between your reserve and the shared treasury.
- **Teams -> Team settings**: who can join, the team name, how money works, **Leave team**.
- **Teams -> Held item**: share the item in your hand or make it public.

Selling, giving away, removing and leaving always ask first, and the main button is **Cancel**.

The personal owner of a boat can also set **Share controls** or **Private controls** for it (**Controls** on the
boat's page in 3D). Team leaders can promote
or kick team members, and leave the crew.

## Server Operators

Dedicated server operators manage the live server from the server console, from the web management
panel (including world inspection, unknown-mod reporting, support tickets, and server notices), from
remote admin commands, or in-game from **F8 -> Session -> SERVER ADMIN** and **Escape -> Co-op ->
Admin tools**. Listed operators see the controls immediately; if you use a token instead, select
**Admin token...** to reveal them. In-game controls include **Status**, **Save**, **Pause / Resume**,
**Drain**, **Kick**, **Ban** and a command field. Operator notices and warnings appear to players as
a non-blocking centered banner on screen, and admin teleport invitations can be accepted or declined
under **Escape -> Co-op**. Ordinary players do not need admin controls. Setup, configuration, backups
and the full command reference are in the [Dedicated Server Guide](Server/README-SERVER.md).

## Other Mods

See [MOD_COMPATIBILITY.md](MOD_COMPATIBILITY.md) for the full list of mods with dedicated co-op
integration and mods reviewed as compatible out of the box.

Before sending the world, the server sends its list of client mods. Your game compares that list
with the BepInEx mods you have installed. The Dedicated server does not run those client DLLs.

If the joining player lacks some of the server's mods, or has another version, the **Sailwind
Co-op** F8 window opens on its **MODS** card listing the differences and its buttons.<!--thunderstore: Install the missing mods
yourself, restart the game and join again.-->
<!--full-->
The Thunderstore edition has no **Download** button: install the missing mods yourself, restart
the game and join again. Downloads are offered only by a Dedicated server with `ShareMods`
enabled.
<!--/full-->

<!--full-->
- **Download / Update / Sync N (X MB)** (full edition) - fetch the missing mods, or update
  differing ones, from the Dedicated server. Available while the server has sharing on
  (`ShareMods` in `server.config.json`, on by default). The files are checked against the server's
  list and placed into `BepInEx/plugins`; the session then ends and **the game must be restarted**
  before joining again. New mods go to new folders; a differing mod is updated in place only when
  its folder or file has no unrelated or excluded plugins. Larger collections can transfer in parallel, use compressed network transfers and reuse matching local files.
- **Match server mods** (full edition with `SailwindCoop.Patcher`) - when a strict server refuses
  extra mods (`UnknownModPolicy = Refuse`), restarts the game with those extra plugins temporarily
  suppressed in memory (combined with downloads when needed) without deleting or renaming files in
  your mod pack or **Dizzy Mod Synchronizer**. While active, a **SERVER MOD MODE ACTIVE** notice
  appears in the 3D Co-op menu and F8 with **Restore all mods & restart** (a normal next launch also
  restores your full mod pack automatically). Hosting (`Host this game`) is paused while server mod
  mode is active.
<!--/full-->
- **Join anyway** is available for advisory differences. It does not override required mods or
  enforced simulation settings; match the listed requirements and reconnect.
- **Cancel** - do not join.

<!--full-->
Mods are programs: a downloaded mod runs on your PC with your rights. **Download only from a
server you trust.** The checksum shown in the list guards against a damaged transfer, not against
a dishonest server.

<!--/full-->
Details:

<!--full-->
- Missing mods and safely updatable differing mods can be downloaded; a differing mod that cannot
  be updated in place is reported as `(update it yourself)`.
- With **Dizzy Mod Synchronizer**, versions downloaded from a server survive the next **Play**. The
  synchronizer first puts its own version back, then the mod restores the server's one while the
  game starts. To go back to your own version, pick another version of that mod in the
  synchronizer, or delete `BepInEx/cache/SailwindCoop/modsync-overrides` in the pack.
- A downloaded folder contains `.coop-installed.json`, which lists what was installed and from
  which server. Delete the folder to remove the mod.
<!--/full-->
- New co-op profiles (player identity, avatar, voice preferences and known servers) are kept outside
  `BepInEx` under `%LocalAppData%\SailwindCoop\profile\` and shared across mod packs so updating or
  reinstalling mods does not reset your character. A pack that already had its own profile or hosted
  worlds keeps using it.
- `ModSyncExclude` does not override server requirements. It lists optional plugins to skip when comparing mods<!--full--> or
  offering them to other players<!--/full-->. By default it holds the XUnity translator, and `SailwindCoop` also
  automatically skips `BuiltInExcludes` (`HelmVR`, `UUVR` / `raicuparta.uuvr-legacy`, `DropSafety`,
  `EasySweeper`, `ReceiptAlert`, `Voyage Recorder`, and `New Beginnings`); add other personal or
  server-only mods to `ModSyncExclude` as needed. Known client-only mods (including `HelmVR`,
  `UUVR`, `FreeCamera`, and local HUD/performance tweaks) are also allowed automatically on strict
  `UnknownModPolicy = Refuse` servers.
<!--full-->
- Server operators (full edition): a Dedicated server shares its listed mods by default (`ShareMods`
  in `server.config.json`). Set it to `false` there to turn sharing off, and share only mods whose
  authors allow redistribution.
<!--/full-->

- **Unknown mods:** a mod that is not in [MOD_COMPATIBILITY.md](MOD_COMPATIBILITY.md), does not use
  the Mod API and is not required, shared or approved by the server is reported as **not verified
  for co-op**. By default the player still joins with a warning. Operators can have the game ask the
  player to confirm, or refuse the join (`UnknownModPolicy`: `Allow`, `Ask`, `Refuse`), and list mods
  they have checked in `ApprovedModGuids`. The server log, the `players` command and the web panel
  name these mods next to each online player.

### Settings Of Other Mods

A few settings of other mods change the shared world, so the server and the joining player should
have the same value. The joining player sees the ones that differ in the **Sailwind Co-op** F8
window's **MODS** card and in `BepInEx/LogOutput.log`. By default these differences are warnings.
If the operator enables `EnforceSimulationConfigs`, mismatches with the server's declared settings
block the join. Match the indicated values in `BepInEx/config`, restart the game and reconnect.

| Mod | Setting | Why it must match |
|---|---|---|
| Shipyard Expansion | `[Settings] Add lug sails` | Creates three sails; a rig using them cannot be built without it |
| Shipyard Expansion | `[Settings] Link topmasts` | Ties a topsail's angle to the sail below |
| Towable Boats | `[Settings] Small boats can tow` | Adds towing cleats to the cog, dhow and kakam |
| Anchor Improvements | `[Options] Resize brig anchor` | Changes the brig's anchor windlass |
| Economy Overhaul | `[Traders] Visible traders` | Hides the game's NPC ships and sails its own traders |

Additional shared-world settings (such as **Vittles**, **Better Stoves**, **Dizzy.Clothesline**,
**Climate**, **SimpleTides**, **Tent and Plank**, **Boat Colors**, **Player Home**, **Ship
Shuffle**, **Scrambled Seas**, and **Terra Incognita**) are also checked automatically at join; see
[MOD_COMPATIBILITY.md](MOD_COMPATIBILITY.md) for the complete list. Purely local settings may
differ between players.

Known behaviour with other mods:

- **Shipyard Expansion** (unstable, co-op support is not finished): sail angle, jib flip and sail texture are sent with a refit, and a
  player's refit updates them in the server's save.
- **Anchor Improvements**: version 1.1.7 on Thunderstore fails to load on game 0.38 and newer, with
  or without co-op (reported by its users). With version 2.0.0 (its GitHub source), an anchor thrown
  by a player is sent with the throw's speed.
- **Towable Boats**: tow lines go through the bubble leader like any mooring rope, and copies of
  towed boats stay driven by the leader during a shared sleep.
- **Sail Collision Fix**: a rig built with it reaches everyone; a player without it just cannot
  build the same rig at a shipyard.
- **HMS Leopard** (unstable, co-op support is not finished): bell, lower/upper/quarter gunports, cannons and carriages (single and broadside),
  cutter launch/hoist and cutter rowing sync across the crew and on late join.
- **Postal Expansion (1.1.4–1.1.9)**: shared mail board, letters, express, urgent and golden mail
  work across the crew (region filters no longer hide offers from crewmates).
- **Kemy's Furniture (1.8.0–1.8.1)**: shared sinks, portable bilge pumps and shop displays sync
  across the crew. The Virtual Crew chair markers added in 1.8.1 are local to each player.
- **Vittles, Better Stoves, Dizzy.Clothesline, BetterPorts, Crystal Isles Sail Pack, MooringLineFix,
  NANDCommand, Sailwind Radio, Custom Paintings, New Beginnings, and Voyage Recorder**: have
  dedicated co-op integration; see [MOD_COMPATIBILITY.md](MOD_COMPATIBILITY.md) for exact scope and
  required install folders.
- A mod that fails while the game starts is not listed by the loader, so it is missing from the mod
  comparison. **Export report** (**F8 -> Settings -> DIAGNOSTICS -> Export report**) lists
  such DLLs as `plugin.notLoaded`.

### Economy Overhaul

Economy Overhaul (1.2.4 and 1.3.3) keeps one economy and one set of loans and trade offices for the server:

- The server owns durable wallets, markets and office state. One compatible player is elected
  automatically as the **economy authority** to run Economy Overhaul's native simulation. Loans
  and office administration run only on that authority; other players cannot independently borrow
  or administer them.
- **Native ship rentals and returns are disabled on Dedicated servers.**
- Financed cargo (bought on a loan) belongs to the player who took the loan. Other players cannot
  open, use or sell it. The authority shares the current list of financed cargo, including loans
  made after a player joins.
- Trades by any player update the shared trade book and markets. Mission modifiers (Bulk, Pristine,
  Rush, Fragile) stay on a mission a player accepts.
- A player's plank repair and pole bracing act on the shared ship.
- **The server's markets are everyone's.** Stock, prices, port capacity, demand events and currency
  rates follow the server-confirmed shared market; a player's own market simulation stays off while
  connected. Trades at shops and currency booths update the shared markets.
- A completed shop sale removes the item for the crew. Buying from a shelf shares the purchased
  item and clears its place. A buyback clears the seizure from the server's world.
- **Still local:** distant-port price reports in the trade book stay local estimates. With
  Economy Overhaul 1.2.4 or 1.3.3 and a negotiated server, NPC traders and cargo condition replicate
  through the server. 1.3.3 also syncs the council, port development and the price paid for a cargo,
  and compares the cargo, plank, pole, pallet and tarp settings at join. Otherwise trader visibility or crate condition may differ between players.
- Install the same Economy Overhaul version on every player.

## Crew Status And Session Access

- The **Teams** page (**Co-op -> Teams**, or **F8 -> Crew**) lists crew members with their online
  state, ping and location (`Boat #n` or `Shore`).
- A team leader can promote or kick team members; removing a member asks for confirmation.
- Server operators can stop new joins with **Drain** in **F8 -> Session -> SERVER ADMIN** or the console
  `drain on`. Players already connected stay connected.
- Server operators can **Kick** or **Ban** players in **F8 -> Session -> SERVER ADMIN**.
- **Fast in-place reconnect** resumes the same Dedicated world within five minutes if the server
  still recognizes the character and loaded world. Otherwise the game starts a full join.
- **Export report** (**F8 -> Settings -> DIAGNOSTICS -> Export report**) creates a single
  diagnostic text file that can be attached to a bug report. It holds the session state, your
  character's needs, the installed plugins and the last few hundred lines the mod would have
  logged, even if logging was off. Press it on every machine right after the problem, before
  restarting the game: the lines live in memory only. The file name ends with
  `-worldserverclient`. It can contain player names, LAN addresses and Steam IDs.

## Reconnecting And Getting Help

After an unexpected drop, allow Auto-reconnect to try the same server. If the loaded scene no
longer matches, the game needs a fresh join. If you deliberately left, were kicked, or the server
stopped, check with its operator before retrying.

If you cannot connect, check the exact game build, mod build, server address and passcode first.
After five wrong passcodes the server refuses your address for up to ten minutes.
Then confirm the server is running and ask the operator about any required mods or access rules.

While connected to a Dedicated server, you can contact server operators directly in-game via
**Escape -> Co-op -> Request admin help**. Describe your problem (up to 400 characters; `Ctrl+V`
pastes text and `Shift+Enter` adds a new line) and choose **Send help request**, or select
**Cancel admin help** to withdraw an open request<!--full-->. On the full edition, client logs and
diagnostics attach automatically to the ticket for the server operator<!--/full-->. If an operator
offers to move you to a pier, use **Accept shown teleport** or **Decline shown teleport** on the
same Co-op page.

## Reporting A Problem

Routine logging is off by default; serious errors still use a limited log budget. Press **F8 ->
Settings -> DIAGNOSTICS -> Logging: off** to switch full diagnostics on, reproduce the
problem, then attach `BepInEx/LogOutput.log` (or use **Export report** in the same card) and say
which mod version each machine was running. Review reports and logs before posting them: they may
include player names, local addresses and Steam IDs. Turning logging on afterwards does not help -
the log will not contain the moment it broke. Report issues on
<https://github.com/pander33/SailwindCoop/issues>, or in the Discord channel:
<https://discord.com/channels/898258030783791164/1586747730343100416>.

## Known Limitations

- This is an early mod; expect occasional edge cases.
- The Dedicated server's world is authoritative; unsynced local changes are not merged back.
  Editing a single-player save does not change a Dedicated world, and progress on one server does
  not carry to a different world.
- Unusual item subclasses may need specific sync support.
- High latency can cause temporary visual delay even when the authoritative result eventually
  converges.
