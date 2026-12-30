# Roadmap

What we plan for SailwindCoop next. For what is already done, see the [Changelog](CHANGELOG.md).

There are no dates here. Plans can change, and fixes for problems found by players come first.

## Planned

### Mods that change the map

Support for **Terra Incognita**, **Scrambled Seas** and **Ship Shuffle**, which are blocked today. A world with a changed map should be created and joined like any other. The server will remember the map, and every player's map will be checked before joining.

### Fuller support for other mods

The goal is that no mod is blocked and no mod action is refused in the Open World. These gaps are known today:

| Mod | What is missing |
|---|---|
| **Better Fishing** | Swapping lures |
| **RadRefinements** | Cutting containers into firewood |
| **Better Stoves**, **Vittles** | Drinking straight from an ordinary pot |
| **Vittles** | Keeping all item details when several groups of players are far apart |
| **Player Home** | Keeping the house and its storage fully on the server |
| **Virtual Crew** | Keeping the hired crew and its payroll on the server |
| **Economy Overhaul** | Renting ships; bulk trades, carts and loans on servers with the server-owned cargo market |
| **BetterTradeBook** | Bulk trades on servers with the server-owned cargo market |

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
- **Player weight on a boat:** an optional setting for how much each player adds to a boat. The game uses 160 kg per player, which a small boat notices with a crew aboard; a lower value would make the boat sit higher and heel less. Every player would need the same value.

## For mod authors

Our main way to support more mods is the public [Mod API](docs/MOD_API_GUIDE.md): a mod uses it to work in the Open World by itself. Built-in support is for mods that cannot do that. See [Mod Compatibility](MOD_COMPATIBILITY.md) for what works today.

## Suggest something

Open an issue on [GitHub](https://github.com/pander33/SailwindCoop/issues). For a bug, add your Sailwind and SailwindCoop versions and describe what happened.
