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
| **Better Fishing** | Embedded live acceptance of ordinary hook to spoon to swimbait, correct returned hand item, guest rejoin and same-slot Save and stop passed for 1.7.2. Prove newly purchased rods in already running worlds, other fitted variants, crate sealing and live Dedicated paths. Existing worlds without a known slot and untagged/ambiguous native saves cannot return an unknown lure. Older mod releases need their own DLL and asset qualification. |
| **RadRefinements** | 1.10.0's atomic knife exchange passed a live guest cut of an empty native barrel and rejoin (six identical wood IDs). Exercise the remaining verified container types, moving decks, the native hatchet and live Dedicated paths. Unknown or unprovably empty items are not treated as containers. In 1.11.0 the mod removed the knife; use the game's hatchet. |
| **Better Stoves**, **Vittles** | Guest drinking from the large native pot with Better Stoves 1.0.20 and Vittles 1.0.80 passed Embedded live acceptance. Repeat in-game host drinking after the held-pot scope fix; verify the small pot, Better Stoves alone and Dedicated live. Qualify additional versions. |
| **Vittles** | Verify in-game multi-group handover, rejoin and item interactions. The item-scoped server persistence is implemented for 1.0.80. Native Solo/hosted Save and stop can now preserve qualified keyed recipes and direct prefab fields; a pure-water decrease and same-slot reload passed in-game. Packed bowl ingredients, skillet energy and unsupported states still need a native persistence contract. A full World Pack preserves the complete server payload; partial JSON is not supported. |
| **Player Home** | Host this game imports previously paid houses and matching floor items; live Embedded acceptance confirmed title, crew access, no second charge and the same-slot reload. Extend same-slot write-back to new deeds and changed or warehouse-only items: publishing both the native slot and SMH file requires recoverable pairing (including after a closed/restarted host). Verify two-group room access and placement in-game. |
| **Virtual Crew** | Server roster and daily wages are implemented for 0.4.3; live Embedded hiring and separate guest roster passed. Verify the live day boundary and trade-book settlement. Automatic Supercargo sales and per-item profit shares on the server-owned market, preserving native guest purchase basis across a granted item ID change, in-game verification and qualification of other versions remain open. |
| **Economy Overhaul** | EO 1.2.4 on stock 1.0.7 now has a separate observed-price profile. EO 1.3.3 needs a live authoritative Council/FX revision. Bind native rental signs, return/default and Bottomry; the return bill is qualified. Connect native multi-crate placement and cart observations to the server checkout; finance and per-crate receipts are implemented in the pilot, not enabled for ordinary worlds. |
| **BetterTradeBook** | Connect native placement and carrier custody to the server checkout; a verified per-crate layout path and bulk sales exist. Test actual native delivery in-game. |

Mods that are not listed in [Mod Compatibility](MOD_COMPATIBILITY.md) will be checked one by one. Tell us which ones you play with.

### Crew tax

A team leader will be able to send a share of every mission reward to the team treasury automatically. It will be off by default, and the crew will see the current rate.

### One weather for the whole world

Wind and storms will belong to a place in the world. Today each group of nearby players has its own weather, so two groups can see a different wind until they meet.

### Smoother joining on busy servers

Today a purchase or a mission taken by another player while you load can make the game start joining again. We want more of these changes to reach you while you load.

### Server-side character self-reset from the 3D menu

Today `Reset Start` in `F8 → Client` only archives the local identity key (`coop_identity.key`) and leaves the old character and starter boat on the server as unowned. We plan to add a confirmed self-reset option directly in the 3D pause menu (`ESC → Co-op`) that deletes the player's character and starter boat on the server (with safety checks for shared crews, boats, and items), then lets the player pick a new starting region right away without needing an admin.

## Under consideration

These ideas are not decided yet.

- **Architecture improvements** (deferred) · [Local plan](docs/dedicated/HYBRID_SIMULATION_PLAN.md)
- **Session rules:** presets for a world, such as who can pause it, how fast food and water run out, whether thrown items knock players down, and whether dice stakes are allowed.
- **Player weight on a boat:** an optional setting for how much each player adds to a boat. The game uses 160 kg per player, which a small boat notices with a crew aboard; a lower value would make the boat sit higher and heel less. Every player would need the same value.

## For mod authors

Our main way to support more mods is the public [Mod API](docs/MOD_API_GUIDE.md): a mod uses it to work in the Open World by itself. Built-in support is for mods that cannot do that. See [Mod Compatibility](MOD_COMPATIBILITY.md) for what works today.

## Suggest something

Open an issue on [GitHub](https://github.com/pander33/SailwindCoop/issues). For a bug, add your Sailwind and SailwindCoop versions and describe what happened.
