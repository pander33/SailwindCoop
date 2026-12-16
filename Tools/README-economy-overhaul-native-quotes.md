# Economy Overhaul: recording native Dedicated cargo quotes

NativeQuotesV2 is an optional server cargo provider for **unfinanced, pristine
warehouse cargo**, using real reference quotes rather than the live client's
claims. It extends the [manual price grid](README-economy-overhaul-price-grid.md).
The regular Shared Markets mode and old PriceGridV1 remain unchanged.

## Record from a disposable offline client

1. Use a disposable Sailwind **1.0.2**, Steam build **27229928** profile with
   Economy Overhaul **1.2.4** and the updated SailwindCoop plugin. Do not copy
   real saves, use private worlds or connect any multiplayer session. Match the
   EO options planned for the server. Avoid other mods that change markets,
   prices, reputation or cargo condition.
2. Create an empty, absolute reference directory outside the game and save
   directories. Pass <code>--sailwind-coop-eo-reference-directory &lt;absolute path&gt;</code>
   as a Steam launch option on that disposable reference client. Quote capture
   does not run without this argument. No existing files are overwritten.
3. Open an ordinary port trade book in its native currency, using the local
   warehouse, no hired cart and no alternate office. Select one supported cargo
   good per page. Do not buy, sell, hold a bulk key, or click a loan. The collector
   writes one **eo124-port-PORT-good-GOOD.json** per selected good per run.
   It asks the actual EO-patched market to price exact float32 stock at each
   tier, then calls EO's spread and native quote functions. It does not change
   stock or call the trade action.
4. Save the observation directory for audit. Preserve the same observed game/FX
   day and rates across all markets, and the same effective capacity and
   reputation across goods at one port. The operator is responsible for use of
   a matching reference world and reviewing the evidence. A SHA-256 digest
   identifies an input, not its authenticity. A mismatched port currency,
   unknown stock range, unsupported condition or profile is not estimated.

## Pack a catalog for a fresh test world

Use the [vanilla asset catalog exporter](README-cargo-catalog.md) with the same
verified install to produce the base catalog. In PowerShell:

~~~powershell
$evidence = @(Get-ChildItem -LiteralPath 'C:/reference/eo124' -Filter 'eo124-port-*-good-*.json' | ForEach-Object FullName)
./Tools/New-EconomyOverhaulNativeCatalog.ps1 -GameDir 'D:/SteamLibrary/steamapps/common/Sailwind' -BaseCatalog 'C:/reference/vanilla.json' -Evidence $evidence -OutputPath 'C:/reference/cargo-market-v1.json' -ApproveDisposableReference
~~~

Place that file in a new disposable Dedicated world and enable
**AuthoritativeCargoTrade**. All clients need the updated adapter, the pinned EO
binary and matching live settings. Do not migrate a running world or replace
its pinned catalog. Under this provider the trade book gives server quotes for
one kind of ordinary cargo at a time (1, 5, 10 or 20 depending on the EO key).
Click again with the same selection and quantity to confirm. If any unit is
out of stock, unverified, ineligible or stale, the whole order is refused.
Prices outside the captured stock window are never extrapolated.

Prices and purchase constraints remain tied to the reference profile. This is
not a headless EO simulation: no live production/demand, FX changes, debt,
offices, cart delivery, condition-adjusted values or NPC commerce. Automated
checks use synthetic quote tiers; the offline Unity collector and end-to-end
game UI still need to be exercised with the real release.
