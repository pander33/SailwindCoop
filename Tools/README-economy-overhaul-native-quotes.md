# Economy Overhaul: recording native Dedicated cargo quotes

NativeQuotesV2 is an optional server cargo provider for **pristine warehouse
cargo**, using real reference quotes rather than the live client's claims.
It extends the [manual price grid](README-economy-overhaul-price-grid.md).
Lending is off by default. Regular Shared Markets and existing unfinanced
PriceGridV1 profiles do not change.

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

## Enable verified cargo credit for one lending port (optional)

In the same disposable reference profile, use an ordinary regional warehouse at
reputation level 1–8 when recording prices. The collector records the native
lender account/currency, level bounds, credit capacity, interest and precise
smoothed FX. It does not open a loan or record a wallet balance. Do not copy
a private save or substitute hand-entered balances or computed quote evidence.

Pass `-CreditPort <native market port ID>` to the same packing command. All
observations for that port must agree. Keep the resulting `CargoCredit` Format 2
descriptor with the native provider in a new world. Adding credit to an
existing pinned catalog requires a new world, not a byte replacement. Version,
settings, condition and native credit capabilities are required on every
client. A legacy fixed-grid credit descriptor is not valid for NativeQuotesV2.

The server checks each player's recorded regional reputation and personal
wallet, calculates the native currency principal and interest, and commits
the cargo and debt together. Borrowing and selling collateral each use one
unit. The borrower can settle at the originating warehouse in the same currency
when the gross sale and any shortfall are available. An updated client can
also [repay without selling](../docs/mod-api/ECONOMY-OVERHAUL-ATOMIC-CARGO-CREDIT.md#repay-without-selling-native-format-2-only)
with Shift + Unseal at that warehouse, including for damaged cargo. Treasury, cross-currency
settlement, sinking/default penalties and imported native debts are not
supported. This pilot does not allow balances to go negative.

In any pinned cargo-credit world, legacy client-reported earnings and native
mission reward notices do not credit the wallet. Use server-authorized sales,
transfers and server contracts. Character snapshots do not overwrite lending
reputation. The server notifies a player when it declines an unverified deposit
or payout. Native mission acceptance and delivery are blocked before mutating
cargo or journal progress; older clients without those guards cannot join a
cargo-credit world. Existing native missions may still be abandoned. This
restriction is part of the pilot, not transparent vanilla
mission compatibility.

## Limits

Prices, lending and purchase constraints remain tied to the reference profile.
This is not a headless EO simulation: no live production/demand, FX changes,
offices, cart delivery, condition-adjusted values or NPC commerce. Automated
checks use synthetic quote tiers and verified native arithmetic; an offline
Unity capture and end-to-end game UI test are still required before use.

## Retail 1.0.7 with EO 1.2.4: separately witnessed checkout

For Steam **27660374**, first export the separate non-deployable audit with
`--audit-build 27660374 --compare-warehouse WorldServer/Economy/VanillaWarehouse102.cs`.
Use the same explicit disposable offline reference-directory option above. Open a local
warehouse book with sufficient funds and at least one pristine, unfinanced unit of that same
good offered for sale: **both** real one-unit buy and sell previews must agree with the
native reference, with stable settings/stock/FX/reputation on the current FX day. No order
is executed. An ineligible good can be checked again after changing the setup.

Supply the exact audit and observed files to `New-EconomyOverhaulNativeCatalog.ps1`
as before. It re-decodes all 15 local inputs with Python/UnityPy, compares the complete
audit bytes, and then consumes its own fresh result. Use `-EconomyOverhaulDll` if the
official EO 1.2.4 DLL is in a separate reference directory. The resulting optional
`NativeQuotes107V1` catalog must not replace an already pinned world. Old readers
reject it; current readers reject mixed build/mod/provider provenance. This remains a
**sampled** server-owned price grid, not a simulator, and does not qualify 1.3.3 Council
prices, cart placement, or cross-profile physical loans. Synthetic packer/restart tests do
not mean an actual play session or a payable runtime price was observed.

## EO 1.3.3: diagnostic quote evidence, not a catalog

On exact retail 1.0.7 with the released EO 1.3.3, the same optional reference
directory enables a different observer. A postfix inspects an already returned
local warehouse preview; it does not call Quote, Execute, or any EO initializer.
It only records eligible Buy/Sell previews (1–20 units, regular currencies,
no cart and no remote office) during offline solo play. Each new bounded
`eo133-PORT-GOOD-ACTION-COUNT.json` contains the FX day/smooth values, start stock,
Council step and bonus, and each unit's sampled stock, raw price, fee and totals.
Only buys can be marked independently matched; condition, pledged principal and
original purchase terms must not be inferred from a seller's displayed payout.
Up to 256 different samples are collected per run. Existing files are never replaced.

The format is **Eo133CouncilQuoteAuditV1**. It cannot be packed or deployed as
an EO 1.2.4 grid. The observer never grants a multiplayer capability or writes
a player/world save. No live evidence is bundled. For the offline arithmetic
and contract test using the official binaries, see
[EconomyOverhaulPriceWitness](EconomyOverhaulPriceWitness/README.md).
