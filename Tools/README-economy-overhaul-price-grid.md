# Producing an Economy Overhaul pilot price grid

This is an operator workflow for the experimental Dedicated **static** price-grid
provider. It is not a full Economy Overhaul simulation, and does not enable the
pilot or create a catalog from a game save. Do not copy any sample/test prices
over a real world's catalog.

## Record reference data on a disposable offline copy

1. Use a disposable Sailwind **1.0.2**, Steam build **27229928** installation and a
   fresh isolated profile. Do not point the reference game, save tools, or this
   script at an existing profile/world. Use **DogEggz.EconomyOverhaul 1.2.4**,
   DLL SHA-256 `77e199fbdc1f6c2c292d213bc62cf548fa330e27cbf841363d5a2649afcbb31f`,
   plus its required dependencies. No other market/condition mods. Use the same
   EO options the pilot clients will use. Retain the canonical **SettingsSha256**
   from the co-op client's `[EconomyOverhaul] Cargo pilot AssemblySha256=...
   SettingsSha256=...` log line, not a hash of the raw BepInEx config file.
2. Run the [vanilla asset catalog exporter](README-cargo-catalog.md) on that
   installation before reference sampling. Choose one ordinary buyable Good and
   one vanilla Port from that catalog, in that port's native currency. The
   vanilla catalog supplies geometry, the Good/prefab mapping and condition
   constraints; do not infer those from a price screen.
3. For each pre-trade stock level, observe the game's **successful** ordinary
   quantity-1 buy and sell quote previews for that exact local Good. Check that
   both previews use the same local currency and market, with no office, cart,
   rider fees, debt, credit, mission cargo or condition penalty. Use full-condition
   unfinanced cargo from the reference profile. Cancel previews; do not use
   screenshots of the cached trade book prices.
4. To acquire values precisely, a debugger or an operator-controlled read-only
   probe **during normal reference UI use** must observe
   `EconomyOverhaul.BulkTrade.Quote(EconomyUI, TradeAction, Int32)` at quantity 1,
   taking the pre-trade float32 stock from
   `TradeBatch.Market.currentSupply[TradeBatch.Good]`. Check the returned batch:
   `Units.Count == 1`, no error, no Office/Absent/Carrier/CartCharge,
   local currency, no `TradeUnit.Principal` or `Shortfall`.
   On an ordinary buy, record `TradeBatch.Total`; on an ordinary sale, record
   `TradeBatch.NetPayout` and require that it equals `Total` (no debt/storage).
   Record stock with sufficient decimal precision to round-trip float32.
   Record the same effective EO `FxState.smooth` rates, local reputation level
   and game day for the whole grid. Any drift means discard the mismatched row.
   If no exact-stock observation is available, **stop**: the rounded UI is not a
   substitute.
5. Collect at least three contiguous, reversible stock levels (one unit apart
   in both directions). Advance stock only by ordinary actions in that disposable
   profile and only while gathering evidence. If background stock drift or a
   failed preview breaks the grid, record a smaller coherent range or stop.
   The server does not interpolate, extrapolate or advance EO's economy.

No automatic quote invocation is supplied: EO's book getters use cached
prices, inspect local cargo and office context, and can call FX initialization.
The quantity-1 settlement preview is a separate path. No quote archive has
been captured or certified without a live, disposable reference run.

## Pack the observed evidence offline

Create a UTF-8 approval/profile JSON with these fields. Replace placeholders
with observed data; this is a shape illustration, **not** usable evidence.

```json
{
  "Format": 1,
  "Mode": "EO124NativeWarehouseSingleUnit",
  "DisposableOfflineWorld": true,
  "FreshUnfinancedCargoOnly": true,
  "NoOfficeCartOrDebt": true,
  "PortId": "<integer from the vanilla catalog>",
  "GoodId": "<integer Good from the vanilla catalog>",
  "PaymentCurrency": "<integer native currency index>",
  "GameDay": "<integer>",
  "ReputationLevel": "<integer>",
  "SmoothedRates": ["<complete numeric EO FxState.smooth array>"],
  "InitialStock": "<exact observed stock as a decimal string>",
  "SettingsSha256": "<lowercase client-reported canonical settings digest>"
}
```

Hash the final **profile JSON bytes** separately:
`(Get-FileHash -LiteralPath .\eo-reference-profile.json -Algorithm SHA256).Hash.ToLowerInvariant()`.
Create a CSV with exact header `Stock,Buy,Sell,ProfileSha256`. For each stock
in ascending order, record its decimal float32 representation, both localized
integer amounts, and the same **profile** hash. Keep the profile and reference
records for audit. The digest binds the scope of the submitted evidence, not its
truth; the operator must verify the observations.

```powershell
pwsh -File Tools/New-EconomyOverhaulPriceGrid.ps1 -GameDir "D:\PATH\TO\SAILWIND" `
  -BaseCatalog "$env:TEMP\vanilla-cargo.json" -Settings "$env:TEMP\eo-reference-profile.json" `
  -QuotesCsv "$env:TEMP\eo-reference-quotes.csv" -OutputPath "$env:TEMP\eo-pilot-cargo.json"
```

Validate with the PriceGrid-capable build of WorldServerSmoke:
pass `--cargo-catalog-only <catalog>`. This validates schema and bounds,
not gameplay parity. The generated JSON is Format 1 with one Port, one Good
and `Provider.Kind = "PriceGridV1"`. A multi-market catalog also requires the updated
cargo-condition adapter on every peer. A resale is unavailable until the
current world has received that item's native condition, and opened or
damaged cargo cannot be sold through this full-condition price grid. Old
single-good pilots keep their existing admission. Before intentionally enabling the trial
on a **new disposable server world**, run real buy/sell, replay and restart
checks. Retain the three hashes and do not deploy an unverified grid.

A pinned optional fixed-grid credit profile requires server-recorded reputation
and funds. Native, client-reported earnings and mission rewards are not
canonical in credit worlds. See the [native warehouse credit limits](README-economy-overhaul-native-quotes.md#enable-verified-cargo-credit-for-one-lending-port-optional).
Unfinanced grid profiles do not change.
