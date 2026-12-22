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

A mod-state binding cannot atomically debit a wallet, consume an item and issue two outputs. Neither can an RPC timeout or two successive state writes. Use `CoopModBridge.WorldOperation` (`SubmitWorldOperation` / `QueryWorldOperation`) on Dedicated and Embedded worlds whenever `HasWorldOperations` and `IsWorldOperationAvailable(modGuid)` return `true`:

- **Co-op trust model (default):** Active mods (`GetWorldStatus != WorldInactive`) on durable worlds can submit compound operations (consume/update/create items, charge currency, write CAS mod state) without a server plugin. The server enforces structural integrity: personal hand/belt custody, item/vessel scope authority, mission/socket/handover/cart locks, wallet balance (no debt), CAS revisions, idempotency, and one atomic WAL commit.
- **Optional strict recipe mode:** If a server operator enables `"RequireModWorldRecipes": true` in `server.config.json`, or if a mod has an explicit server recipe registered (such as `repair-held-item-v1` in `world-content.v1.json` schema 3), the server enforces that exact recipe strictly.
- **Bound-state envelope helpers:** `BindState` and `BindStateAfterWriteClock` wrap stored values in a 9-byte timestamp envelope (`[byte 1][double worldHours][payload]`, max 8,183 payload bytes), while `PutState` and `CreatedItemState` write raw bytes (max 8,192 bytes). To write into a `(scope, keyId)` managed by `BindState` inside a `WorldOperation`, use **`PutBoundState`** or **`CreatedItemBoundState`** — Sailwind Co-op stamps them with the confirmed shared world clock at submit time so `BindState` applies them with exact elapsed-hour catch-up. Never write raw `PutState` / `CreatedItemState` bytes into a key bound via `BindState`.
- **Solo:** `IsWorldOperationAvailable` is `false` in Solo (the vanilla save path cannot commit compound operations atomically). Keep Solo handling separate behind `GetSessionCapabilities(modGuid).CanRunSolo`.

### Optional strict recipe example: repair one catalogued tool

This is a narrow operator opt-in, not a generic action provider. On a disposable **standalone Dedicated** world using the durable Native Consumption profile, prepare a `world-content.v1.json` with top-level `schema: 3`. The server must support schema 3 and the mod-operation lane; an older runtime or a world using the experimental Atomic Intent lane cannot use this recipe. Nothing is enabled merely by upgrading the client or server.

```json
{
  "schema": 3,
  "mods": [{
    "guid": "examples.sailwind.repair",
    "version": "1.0.0",
    "schema": 1,
    "configFingerprint": "30e2ef92",
    "prefabFingerprint": "91585dff",
    "products": [{ "kind": "item", "key": "hand-tool", "boxPrefab": 24570 }],
    "offers": [{
      "key": "tool-gold-rock", "product": "hand-tool", "port": 0, "currency": 0,
      "price": 80, "restockMs": 120000, "x": -43645.439, "y": 2.797, "z": -44054.786
    }],
    "worldOperation": { "kind": "repair-held-item-v1", "product": "hand-tool", "currency": 0, "price": 17 }
  }]
}
```

1. Use your own lowercase BepInEx GUID and an unused, stable prefab slot. Keep the four `worldOperation` field names exactly as shown. The example slot conflicts with LanternCrate; do not load both unchanged. Register your client as `PolicyWorldCritical` with the exact catalog version, mod schema and pins. Declare and bind your one-item template before joining, using the same box/unit slot and capacity `1`. The author catalog provides the product and purchase offer; it does not supply a game model or a wear mechanic.
2. Before installing your authoring copy, run `pwsh -File ./New-WorldContentManifest.ps1 -ManifestPath ./world-content.v1.json -UpdateInPlace -EmitCSharp` from the SDK folder. This updates the authoring copy and prints the registration constants. The config pin covers the normal offers plus `@repair-held-item-v1|<product>|<currency>|<price>`; the prefab pin is unchanged by the recipe. Without `-UpdateInPlace`, the tool only reads. The server still validates the entire catalog, including slots and merchant placement.
3. With the new test server stopped, place the prepared file in its **world directory** before that world first pins content. The server pins the exact file bytes; keep it with backups. Do not regenerate, reformat or replace a file in a world that already pinned a catalog. All clients joining this test world need the matching package.
4. On the game thread, wait for the optional `HasWorldOperations` SDK capability and `IsWorldOperationAvailable(modGuid)`. Offer repair only with the confirmed terms. For this example the whole request is `new CoopModBridge.WorldOperation().Update(itemId, health: 1f).Charge(0, 17)`. It describes a worn (`0 <= health < 1`), sold non-mission item of that package that the player or their crew owns, held in their hand or recorded in their exact belt slot. A fresh or public item, an item owned by someone else, or a stale belt association is not eligible. No local repair, debit, item creation, or mod-state write is part of this recipe.
5. Persist a fresh request ID together with the world and player profile before sending a player-confirmed action. `SubmitWorldOperation` returning true means the request may have been sent, not that it was committed. After a lost reply, reconnect and call the read-only `QueryWorldOperation` with the same ID. Pending or unknown is not a reason to submit again or mint a new ID. Only a confirmed result and the ordinary WorldServer projection establish the new health and balance. A confirmed rejection settles that request ID even if the tool later wears down. Start a new repair only after a new player decision. A timeout or missing receipt still requires a status query.

The managed fixture models item wear; it is not evidence that a Unity tool can become worn or that the repair passed live play. Under `"RequireModWorldRecipes": true`, custom house purchases and one-to-two item exchanges require their own server rules; under the default co-op trust model (`RequireModWorldRecipes: false`), active mods can execute them directly through `WorldOperation`.

## 5. Check on a real world

Use two distant groups, then move them together. Try a later join, lost leader, rejoin and a server restart. Verify per-item timers and per-boat counters on both groups, one writer for a place, no duplicate outputs and an intelligible response when the server marks the mod inactive. Repeat on Dedicated and Embedded when the latter is available. SDK compilation and fake transports are **not** a live pass.
