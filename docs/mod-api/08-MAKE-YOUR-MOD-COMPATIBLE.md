# Making a mod work in an open Sailwind world

Two groups can sail on opposite sides of the map. Nobody's Unity process owns the whole world, including the player running Embedded. Register once, choose what each piece of state belongs to, and let the shared WorldServer choose its writer.

## 1. Register before joining

Compile the single `CoopModBridge.cs` into your mod, without a reference to SailwindCoop.dll. Use the same GUID as your BepInEx plugin. `TryCreateSelfSynced(..., out bridge)` requests `SynchronizesItself` on your registration. Your own synchronization replaces the built-in adapter for that GUID. Do not follow it with the regular bridge constructor: that would request a different policy. A prefab fingerprint describes the shared prefab schema, not a local instance.

Check `HasOpenWorldScopes` for these specific methods. The source bridge remains usable with older runtime ABIs; if the capability is missing, **do not silently run single-player mutations in multiplayer**. Use `GetSessionCapabilities(modGuid).CanRunSolo` to decide whether to offer your separate solo path. A transient failure, unknown capability or partially joined world is not Solo. Optional client-only UI mods do not need a self-synced gameplay registration at all.

## 2. Choose a stable key

| Key | Suitable data | Writer |
|---|---|---|
| `StateKey.Item(itemId)` | A timer on one network item | The client responsible for that specific item |
| `StateKey.Vessel(boatIndex)` | A boat's visit counter | Its current simulator |
| `StateKey.Player(playerId)` | A player's personal state | That player's client |
| `StateKey.Scene("stable.place.key")` | A house or workbench fixed to a place | A server-assigned group near that place |
| `StateKey.Global()` | A world day or world-wide simulation | The ready executor selected for this mod |

Use Co-op's item, vessel and player identifiers, never a Unity instance ID. For a place, use a fixed, unique key, not a display name or coordinates that change with the floating origin. Hold the lease returned by `AcquireScene(modGuid, sceneKey, localPosition)` only while the place is in use, and dispose it on exit. Acquiring a lease is not an authority grant. `SetWorldExecutorReady` only volunteers a client; recheck `IsAuthorityFor` whenever you act. Role labels, a local clock or a menu event cannot authorize a write.

## 3. Replace per-save synchronization

Keep `GameState.modData` or your `ModSave` serializer for actual Solo worlds. In multiplayer, bind a stable `(scope, keyId)` once. `Capture` returns the complete, bounded snapshot (at most 8183 bytes); null deletes it. `Apply` may run again after rejoin or when an object loads; it projects state and must **not** make a purchase, grant an item or echo a write. Its elapsed time is measured in world-game hours. Clear your local projection in `Reset`; do not import a player's old Solo data into a joined world. Mark only the affected key. `MarkChanged` can refuse while that key awaits its baseline, is held by someone else, or is being applied. It queues a capture, not a durable receipt.

`GetWorldStatus` reports Optional, Required or Inactive. The server chooses. Inactive means hide or disable shared interactions, even if your own mod assembly loaded correctly; the player need not uninstall an optional UI. Use `IsCrewmate` for local presentation, not as the only authorization for a server-owned purchase.

## 4. Money and shared items

A mod-state binding cannot atomically debit a wallet, consume an item and issue two outputs. Neither can an RPC timeout or two successive state writes. Until a runtime provides the full world-operation capability and the current world negotiates it, **leave paid interactions unavailable**. Do not replace them with a local debit or retry a purchase under a fresh request ID. When testing the operation-capable path, require one stored request ID, one applied result and a status lookup after reconnect; compare the wallet, item IDs and mod state together.

## 5. Check on a real world

Use two distant groups, then move them together. Try a later join, lost leader, rejoin and a server restart. Verify per-item timers and per-boat counters on both groups, one writer for a place, no duplicate outputs and an intelligible response when the server marks the mod inactive. Repeat on Dedicated and Embedded when the latter is available. SDK compilation and fake transports are **not** a live pass.
