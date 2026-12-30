# Economy Overhaul 1.2.4: Dedicated cargo pilot

Experimental. Standard Embedded and Dedicated startup force this pilot off. This is a fixed price-grid adapter for operator-verified ports and goods. The original PriceGridV1 profile settles one ordinary cargo at a native warehouse in the port's local currency. The qualified NativeQuotesV2 accounting engine can settle a same-good warehouse order of up to 20 units. Multi-crate **sales** are available through the book; multi-crate **purchases** are not exposed by the upgraded books (see the placement gate below). It does not cover trade offices or carts. It is not a port of Economy Overhaul and does not simulate its economy. No third-party code, DLL, catalog or assets are shipped. Do not enable it as a replacement for the existing compatibility adapter on a production world.

The older compatibility path remains available with `AuthoritativeCargoTrade=false`. Ordinary vanilla authoritative cargo uses the previous catalog when no `Provider` field is present. The pilot additionally requires an operator-supplied catalog, a fresh disposable world, exact reference game version, Economy Overhaul 1.2.4, and matching client DLL and settings SHA-256 digests.

**Trade-book input.** In an isolated provider world, BetterTradeBook 1.0.1 uses the plain server catalog and Economy Overhaul uses its own pinned price provider; their local wallet/stock edits do not run on this route. The hovered Buy/Sell button provides the actual quantity (Alt/Ctrl/Shift); a second press confirms the server quote. A single buy or a sale of up to 20 existing crates can be quoted. Selecting several crates for purchase never becomes a one-crate purchase. Hiring a cart without selecting cart delivery does not switch the purchase away from the warehouse. Cart contents are never substituted for loose warehouse stock. The legacy native path and standard Open World startup are unchanged; the latter does not activate the pilot by setting the old server flags.

### Remaining work: Sailwind 1.0.7 with EO 1.3.3

Do not reuse the Sailwind 1.0.2 / EO 1.2.4 price grid for this combination. The current collector observes `GetGoodPriceAtSupply → Rules.Spread → Fx.Quote`. In the released EO 1.3.3 DLL, `BulkTrade.Quote` also reads the regional council step and bonus, and applies `CouncilTrade.Raw` (buy) or `CouncilTrade.Sale` (sell) before calling `Fx.Quote`. Positive FX fees can receive a regional council discount. Executing a trade calls `CouncilTrade.Moved` and records purchases with `CouncilTrade.Bought`. Updating the accepted DLL digest would neither reproduce those prices nor persist those effects.

The independently re-decoded static inputs for build 27660374 are now available (32 ports, 62 payable goods); see the [static audit](../../Tools/README-cargo-catalog.md) and the [separate EO 1.2.4 witnessed profile](../../Tools/README-economy-overhaul-native-quotes.md). All 15 source hashes differ from 1.0.2, although the compiled static warehouse facts agree at game precision. Static data cannot qualify the 1.3.3 pricing adapter. In ordinary Shared Markets the existing office snapshot already carries council and port development, and cargo condition carries the same-port purchase price/cut. The frozen provider deliberately ignores office updates. It must not treat a missing/frozen council as a zero bonus. Compare real native single and bulk quotes at fixed stock, FX day, reputation and council state; reject a stale quote if those inputs change. Verify that a retry or server restart cannot apply council progress twice. This combination has not been qualified for server-owned prices or loans; normal Open World startup stays unchanged.

### Placement gate for purchases

EO 1.2.4 and BetterTradeBook 1.0.1 call native `CargoPlacement.Place` for the whole purchase and cancel before debit when there is insufficient space. The headless catalog currently has only one `Port.Spawn` and rotation: assigning them to several crates makes their physical poses collide. The upgraded authoritative book therefore offers no multi-crate purchase or loan. The server also refuses the newly added sizes/loans over the wire; the old operator-only plain (up to 12) and NativeQuotesV2 paid (up to 20) admission contracts are not a guarantee of placement. Existing native Open World trades are unaffected.

To qualify purchases, the current warehouse/bubble authority must run the native full-order placement preflight and return one identified position/rotation per crate, with its authority epoch, stock revision, cargo footprints and an expiring reservation. The server must validate the witness/warehouse, nonoverlap and still-current reservations, then commit all exact poses, identities, money, stock and debts once, or none. Test a full/partly blocked warehouse, concurrent purchases, authority handover, reconnect and restart. Do not generate guessed offsets.

## Legacy shared Economy Overhaul (outside the pilot)

With the pilot disabled, an Economy Overhaul client with its shared-market adapter active runs the native economy. A Dedicated world can explicitly require it with `"RequiredModGuids": ["DogEggz.EconomyOverhaul@1.2.4"]`. A plugin that loads without working market hooks is not eligible. The server prioritizes a ready leader and does not replace required EO stock with vanilla stock when that leader changes. A world without a required or pinned EO adapter retains the previous option to return to vanilla when all EO peers are gone.

The server persists accepted stock, FX rates/day and demand together with their market revision. This improves clean checkpoint restarts and leader changes; it is not a journal for every legacy trade. The elected client restores saved same-day cargo and shop FX queues only when they match its canonical baseline. Unsubmitted work is not recovered. With the verified EO 1.2.4 settings and negotiated native continuation, accepted production clocks and NPC FX queues survive checkpoint and handover. Older readers see the public market view only. Early development saves with a native continuation but no settings digest are not automatically rebound: consult the [upgrade notes](../../Server/README-SERVER.md#updating-an-existing-server) before testing an upgrade. Office and collateral compatibility have separate tests and limits; native trading and leader handoff still need live proof. To test, use two approved clients and a disposable copy, change leader, and reconnect after a checkpoint. Verify quantities and FX against the saved state. Do not mix this mode with the experimental grid or claim that a headless checkpoint test proves native economy parity.

## Operator-owned input

Start from an installed-game `cargo-market-v1.json` fixture on a disposable test copy. Use the existing vanilla canonical merchant, warehouse, spawn, good and local currency fields. The [operator tool](../../Tools/README-economy-overhaul-price-grid.md) prepares a grid from independently captured profile/CSV pairs for one or more port and good combinations. All combinations must share the same approved reference settings, game day, reputation level and exchange rates. Add this object, replacing the placeholders with observed SHA-256 values:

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

The trade button sends only a quote request. The client always shows the server price or payout and requires a second click on the same action. The server validates current stock, original buyer's sale rights and warehouse placement, then commits the wallet, item, stock and receipt together. Only full official cargo previously purchased in the pilot can be sold, excluding imported or loaned cargo. Multi-market mode requires the cargo-condition capability on every client. A sale cannot proceed until a confirmed sample says the cargo is pristine and unopened; quote and commit both check it. The legacy single-market catalog keeps its existing behavior. If a reply is lost, the client queries the old receipt instead of buying again.

Before promoting beyond an isolated trial, compare actual 1.2.4 captured quotes for both actions; join from two game clients, buy/sell on the supported row, contend for the last unit, and verify stock, explicit confirmation, wallet, reconnect and restart. Automated tests use synthetic prices and do not verify Unity UI behavior or actual Economy Overhaul prices.

An additional opt-in [NativeQuotesV2 provider](../../Tools/README-economy-overhaul-native-quotes.md)
records the actual EO unit quotes on a disposable offline client, then allows
server-settled ordinary orders up to 20 units. Its catalog binds the original
EO/Sailwind binaries and sampled profile. It is an alternative to PriceGridV1,
not a switch for an already pinned world.

The original grid does not implement live production or demand, trader NPCs, price discovery, changing FX, offices, loans, rentals, cart/bulk trading, valuation of damaged cargo, or mission parity. The [owner-bound collateral mode](ECONOMY-OVERHAUL-CARGO-LOANS.md) cannot be enabled alongside authoritative cargo trade.

### Current retail profile and EO 1.3.3

Retail 1.0.7, Steam build 27660374, has a separate **NativeQuotes107V1**
sampled-price format for **EO 1.2.4 only**. Native market inputs are verified
from the actual installed assets; byte identity with the 1.0.2 asset set is
not assumed. Both native one-unit buy and sell previews are required before
a reference for a port/good can be packed. Local packer and ledger/restart
smokes use synthetic observed prices; they do not prove a live transaction,
physical delivery of multiple crates, or a Unity client session.

The released **EO 1.3.3** computes per-unit supply using a fractional Council
step (the first sale samples starting stock plus one, not plus one step).
The buy/sell Council bonus, cargo condition, same-port purchase terms including
financed principal, regional conversion fees, and the currency's rounding
rule can all change the result. Execution records Council movements and the
purchase price/cut. Ordinary native-market synchronization already carries
office/Council and port-growth data, and there is a separate adapter for the
original purchase state. In grid mode office updates are deliberately rejected;
the grid has no atomic server-owned revision tying those inputs, seat/boon
lookup, same-day FX and pledged item state to each unit of an accepted trade.
Passing the [offline numeric witness](../../Tools/EconomyOverhaulPriceWitness/README.md)
does not eliminate this requirement. Do not bind a 1.3.3 client to any 1.2.4
catalog, or use diagnostic audit files as a quote or as a world migration.
