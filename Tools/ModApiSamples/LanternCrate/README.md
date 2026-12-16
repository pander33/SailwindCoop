# Lantern Crate: a World Content v1 example

This small BepInEx mod shows how an author can add one shared box and one consumable without a new rule in SailwindCoop. The client owns the Unity models, input and temporary light. The Dedicated server owns the offer, stock, price, player balance, item IDs, remaining count and consumption. No server plugin or Unity DLL goes on the server.

**Use a separate test world.** The server pins the exact bytes of [world-content.v1.json](world-content.v1.json) to the world on first startup. Keep that file with its save and backups. Removing or even reformatting it later can prevent startup. Do not overwrite another world's catalog. This sample requires a compatible Dedicated build and the same client mod on every player; it does not implement a solo or Classic economy. Existing Signal Flares installations do not need this sample.

## Build and try it

1. Build on a machine with Sailwind and BepInEx 5 installed. From the repository root (or use Samples/LanternCrate/LanternCrate.csproj in the unpacked SDK):

   ```powershell
   dotnet build Tools/ModApiSamples/LanternCrate/LanternCrate.csproj -c Release -p:GameDir="D:\SteamLibrary\steamapps\common\Sailwind"
   ```

   The project links the SDK source bridge, CoopModBridge.cs, and reads local game references. It does not install anything. Copy only `bin/Release/net46/LanternCrate.dll` from the sample project to each client's `BepInEx/plugins` folder alongside a compatible SailwindCoop build.
2. With the test server stopped, place the JSON file at the root of its **world directory**. Start the server. Check the log for `Pinned World Content v1 catalog loaded`. Join the same world on both clients. Check for **world content** in F8 diagnostics after the baseline loads.
3. At the Gold Rock City merchant, empty your hand and press **F6**. The prompt shows the agreed price of 80 units of currency 0. Press **F6** again within four seconds to buy eight lanterns. This is a fixed catalog offer: the handshake checks both terms and capacity, not a live price quote. This is a desktop purchase shortcut, not a physical shop shelf or vanilla buy dialog. The server checks your distance and restocks after 120 seconds.
4. Set down the crate. With an empty hand, use the game's alternate activation on it to take one lantern. Hold the lantern and activate it to consume it. The glow lasts 15 seconds and is local to the user. Other players should see the held items, count changes and removal, not a replicated light.

## Contract for mod authors

- Register in `Awake` as `PolicyWorldCritical` with a lowercase GUID, release version, positive schema and nonzero configuration fingerprint. Then call `DeclareWorldContent` once before connecting. Give each product a local key, a stable box and unit slot, and a capacity. The fully qualified identity here is `examples.sailwind.lanterncrate:lantern-crate`; the bridge scopes wire requests to the registered mod ID, so pass local keys only.
- Keys use 1–48 lowercase ASCII letters, digits, hyphens or underscores. Use distinct slots in 24568–32767 across all mods and retain them across saves. Capacities are 1–64. To compute the prefab fingerprint, format each row as `key:box:unit:capacity` with invariant decimal numbers, sort the rows ordinally, append LF to **every** row, then calculate IEEE CRC-32 over UTF-8 bytes without a BOM (map zero to one). For `lantern-crate:24570:24571:8\n` this is `a699734b`. This checks layout compatibility, not authorization.
- For `configFingerprint`, use the same CRC-32 algorithm over all package offer rows `offer-key:product-key:port:currency:price:restockMs`. The single row `lantern-crate-gold-rock:lantern-crate:0:0:80:120000\n` gives `ebd35d16`. Coordinates are server policy and are not part of this fingerprint. Changing the price, currency or any other hashed term requires updating the client presentation and fingerprint as well as the server catalog, using a separate test world or explicit migration. The server independently computes both layout and offer fingerprints. They detect configuration drift, not a dishonest operator.
- Build inactive-parent templates with a `ShipItem` and `SaveablePrefab`. Pass the complete set to `RegisterConsumables` once the game's prefab directory exists, before joining. The bridge checks slots and amounts, and registers both the prefab and ship item arrays. Keep the templates alive. The same models also back remote spawns and restored items.
- Require `GetSessionCapabilities().WorldContentReady` before submitting a fresh request ID. For purchase (1), pass zero source, box slot, capacity and the **offer key**, not a price or coordinates. For take (2), pass the shared box ID, box slot and observed count. For use (3), pass the held unit's shared ID, unit slot and one. For both, send an empty offer key.
- Bind a new visual with `BindConsumable` only during its successful receipt callback, before vanilla save registration and pickup. Never debit locally, decrement a second time, or mint items while disconnected. On uncertain outcome, reconnect to reconcile before another purchase. Reserve message IDs `0xFB10` and `0xFB11` under the declaring mod.

## Manual acceptance checks

These are in-game checks, not claims about headless test coverage. Race two buyers for one offer; verify one charge and one crate. Let the second player take a lantern, then verify both clients show 7/8. Consume it once, leave the crate on a moving deck, reconnect and restart the test world. Verify the count, placement and balance persist. Repeat with a mismatched client layout and with a server missing the catalog: no item or local debit should be created.
