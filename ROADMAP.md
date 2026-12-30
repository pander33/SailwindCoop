# Roadmap

What we plan for SailwindCoop **after** the first release with **Host a world** (0.20.0). For what is already done, see the [Changelog](CHANGELOG.md).

There are no dates here. Plans can change, and fixes for problems found by players come first.

## Planned

### Copy a co-op world to a solo save

A **Copy to Solo** button in the Host menu. It will turn your co-op world into an ordinary Sailwind save in an empty slot that you choose.

- No existing save will be overwritten, and the co-op world will stay as it is.
- After copying, the two worlds will be separate: progress in one will not appear in the other.

You do not need this to play alone: open your world with **Host a world**, choose **Owner only** and **Continue**.

### Mods that change the map

Support for **Terra Incognita**, **Scrambled Seas** and **Ship Shuffle**, which are blocked today. A world with a changed map should be created and joined like any other. The server will remember the map, and every player's map will be checked before joining.

### Fuller support for other mods

The goal is that no mod is blocked and no mod action is refused in the Open World. These gaps are known today:

| Mod | What is missing |
|---|---|
| **Better Fishing** | Live acceptance of negotiated lure swaps, hand restoration and rehosting a freshly saved 1.7.2 rod with fitted lure tags 1–3. Existing worlds without a known slot and untagged/ambiguous native saves cannot return an unknown lure. Older mod releases need their own DLL and asset qualification. |
| **RadRefinements** | Live acceptance of 1.10.0's atomic knife exchange for 41 verified Sailwind 1.0.7 empty container prefabs, including on moving decks. Unknown or unprovably empty items are not treated as containers. In 1.11.0 the mod removed the knife; use the game's hatchet. |
| **Better Stoves**, **Vittles** | Accept ordinary-pot drinking in-game for Better Stoves 1.0.20 with and without Vittles 1.0.80; atomic serving logic and server tests are implemented. Qualify additional versions. |
| **Vittles** | Verify in-game multi-group handover, rejoin and item interactions. The item-scoped server persistence is implemented for 1.0.80; a full World Pack carries it, but native Solo/hosted Save and stop and partial JSON cannot yet preserve it. |
| **Player Home** | Host this game imports previously paid houses and matching floor items. Extend same-slot write-back to new deeds and changed or warehouse-only items: publishing both the native slot and SMH file requires recoverable pairing (including after a closed/restarted host). Verify two-group room access and placement in-game. |
| **Virtual Crew** | Server roster and daily wages are implemented for 0.4.3. Automatic Supercargo sales and per-item profit shares on the server-owned market, in-game verification and qualification of other versions remain open. |
| **Economy Overhaul** | Qualify current 1.0.7 native market pricing (including EO 1.3.3 council effects), vessel rentals and return settlement, multi-crate placement/carts and new financed purchases. The server-owned market pilot supports bounded bulk sales and repayment of existing per-crate loans; it is not enabled for ordinary worlds. |
| **BetterTradeBook** | Qualify new bulk purchases and cart placement for the server-owned market; the pilot can already select and sell multiple eligible crates. |

Mods that are not listed in [Mod Compatibility](MOD_COMPATIBILITY.md) will be checked one by one. Tell us which ones you play with.

### Crew tax

A team leader will be able to send a share of every mission reward to the team treasury automatically. It will be off by default, and the crew will see the current rate.

### One weather for the whole world

Wind and storms will belong to a place in the world. Today each group of nearby players has its own weather, so two groups can see a different wind until they meet.

### Smoother joining on busy servers

Today a purchase or a mission taken by another player while you load can make the game start joining again. We want more of these changes to reach you while you load.

## Under consideration

These ideas are not decided yet.

- **Architecture improvements** (deferred) · [Local plan](docs/dedicated/HYBRID_SIMULATION_PLAN.md)
- **Session rules:** presets for a world, such as who can pause it, how fast food and water run out, whether thrown items knock players down, and whether dice stakes are allowed.
- **Sleeping with an idle crewmate:** a player who is away from the keyboard would no longer keep the crew from skipping the night together.
- **Player weight on a boat:** an optional setting for how much each player adds to a boat. The game uses 160 kg per player, which a small boat notices with a crew aboard; a lower value would make the boat sit higher and heel less. Every player would need the same value.

## For mod authors

Our main way to support more mods is the public [Mod API](docs/MOD_API_GUIDE.md): a mod uses it to work in the Open World by itself. Built-in support is for mods that cannot do that. See [Mod Compatibility](MOD_COMPATIBILITY.md) for what works today.

## Suggest something

Open an issue on [GitHub](https://github.com/pander33/SailwindCoop/issues). For a bug, add your Sailwind and SailwindCoop versions and describe what happened.
