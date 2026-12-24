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

### One weather for the whole world

Wind and storms will belong to a place in the world. Today each group of nearby players has its own weather, so two groups can see a different wind until they meet.

### Smoother joining on busy servers

Today a purchase or a mission taken by another player while you load can make the game start joining again. We want more of these changes to reach you while you load.

## Under consideration

These ideas are not decided yet.

- **Session rules:** presets for a world, such as who can pause it, how fast food and water run out, whether thrown items knock players down, and whether dice stakes are allowed.
- **Crew tax:** a share of mission rewards goes to the team treasury automatically.
- **Sleeping with an idle crewmate:** a player who is away from the keyboard would no longer keep the crew from skipping the night together.

## For mod authors

Our main way to support more mods is the public [Mod API](docs/MOD_API_GUIDE.md): a mod uses it to work in multiplayer by itself. The list of blocked mods should shrink to nothing over time. See [Mod Compatibility](MOD_COMPATIBILITY.md) for what works today.

## Suggest something

Open an issue on [GitHub](https://github.com/pander33/SailwindCoop/issues). For a bug, add your Sailwind and SailwindCoop versions and describe what happened.
