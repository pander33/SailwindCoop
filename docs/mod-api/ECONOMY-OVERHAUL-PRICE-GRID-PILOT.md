# Economy Overhaul 1.2.4: Dedicated cargo pilot

Experimental, disabled by default. This is a fixed price-grid adapter for one ordinary cargo, one office, the office's local currency, and one item per purchase or sale. It is not a port of Economy Overhaul and does not simulate its economy. No third-party code, DLL, catalog or assets are shipped. Do not enable it as a replacement for the existing compatibility adapter on a production world.

The older compatibility path remains available with `AuthoritativeCargoTrade=false`. Ordinary vanilla authoritative cargo uses the previous catalog when no `Provider` field is present. The pilot additionally requires an operator-supplied catalog, a fresh disposable world, exact reference game version, Economy Overhaul 1.2.4, and matching client DLL and settings SHA-256 digests.

## Legacy shared Economy Overhaul (outside the pilot)

With the pilot disabled, an Economy Overhaul client with its shared-market adapter active runs the native economy. A Dedicated world can explicitly require it with `"RequiredModGuids": ["DogEggz.EconomyOverhaul@1.2.4"]`. A plugin that loads without working market hooks is not eligible. The server prioritizes a ready leader and does not replace required EO stock with vanilla stock when that leader changes. A world without a required or pinned EO adapter retains the previous option to return to vanilla when all EO peers are gone.

The server persists accepted stock, FX rates/day and demand together with their market revision. This improves clean checkpoint restarts and leader changes; it is not a journal for every legacy trade. Pending native FX pressure, NPC trading, offices, loans and late-join behavior still require separate live proof. To test, use two approved clients and a disposable copy, change leader, and reconnect after a checkpoint. Verify quantities and FX against the saved state. Do not mix this mode with the experimental grid or claim that a headless checkpoint test proves native economy parity.

## Operator-owned input

Start from an installed-game `cargo-market-v1.json` fixture on a disposable test copy. Use the existing vanilla canonical merchant, warehouse, spawn, good and local currency fields, reduced to one port and one good. Add this object, replacing the placeholders with observed SHA-256 values:

~~~json
"Provider": {
  "Kind": "PriceGridV1",
  "ModGuid": "DogEggz.EconomyOverhaul",
  "ModVersion": "1.2.4",
  "AssemblySha256": "<exact installed EconomyOverhaul DLL>",
  "SettingsSha256": "<live settings SHA-256 from the chosen reference client>"
}
~~~

For the chosen good, `Production` is the frozen starting stock. Add `PriceSteps` containing 3 to 4096 rows, each with `Stock`, `Buy` and `Sell`. Stock must be ascending and exactly one unit apart in both directions. Each row describes the stock **before** the trade, and prices are localized whole-coin values observed for one immediately available ordinary cargo through Economy Overhaul's trade confirmation, not the book's cached tooltip. Do not guess missing values, derive from vanilla prices, capture loan/cart or remote-office fees, or commit a transaction just to collect reference prices. The pilot does not interpolate, simulate stock production, or allow transactions that leave the verified range. A read-model price of `-1` denotes unavailable, never free.

The reference client logs the exact `AssemblySha256` and `SettingsSha256` in the BepInEx log as `[EconomyOverhaul] Cargo pilot ...` when matching reflection hooks are available, without logging configuration contents. The settings digest is SHA-256 of a little-endian Int32 count followed by three .NET BinaryWriter UTF-8 strings per BepInEx entry: ordinal-sorted section and key, then its current serialized value. Use the same settings on both test clients; no credentials or private saves should be copied.

The server pins the exact catalog bytes before admission. Do not edit the installed file after activation. Screening mismatched client metadata is for compatibility; the actual prices and ledger never come from the client. A configured pilot disables known legacy market writers and will not silently quote vanilla prices elsewhere. It cannot be added to an existing world through the ordinary reseed switch.

## Confirmation, limits and release gate

The trade button sends only a quote request. The client always shows the server price or payout and requires a second click on the same action. The server validates current stock, original buyer's sale rights and warehouse placement, then commits the wallet, item, stock and receipt together. Only full official cargo previously purchased in the pilot can be sold, excluding imported or loaned cargo. If a reply is lost, the client queries the old receipt instead of buying again.

Before promoting beyond an isolated trial, compare actual 1.2.4 captured quotes for both actions; join from two game clients, buy/sell on the supported row, contend for the last unit, and verify stock, explicit confirmation, wallet, reconnect and restart. Automated tests use synthetic prices and do not verify Unity UI behavior or actual Economy Overhaul prices.

Not covered: live production or demand, trader NPCs, price discovery, changing FX, offices, loans, rentals, cart/bulk trading, cargo damage rules and mission parity. No Classic support is implied.
