# Recording a managed Dedicated carrier fee profile

**Optional.** Managed carrier checkout requires a new disposable Dedicated world, verified Sailwind **1.0.2**, Steam build **27229928**, and an adapter-capable client cohort. With Economy Overhaul, use the verified **1.2.4** DLL and matching settings. The server pins exact profile bytes before play. Legacy carrier worlds do not change unless explicitly opted in.

## Capture privately on a disposable offline client

1. Use a disposable world in the exact game/EO build. Do not copy a production save. Use either vanilla or Economy Overhaul 1.2.4, not a combination of other mods that change carrier fees, currency, goods, weight, or item value.
2. Create an empty, absolute reference directory outside the game and save directories. Add `--sailwind-coop-carrier-fee-reference-directory <absolute directory>` as a Steam launch option for that disposable client.
3. Put the ordinary goods you wish to verify into a **native carrier** and open its storage UI. The capture itself does not move or create cargo, change the calendar, set item ages or change FX, pay a fee, or modify any save. It reads the stored items and compares the pure formula against the native transport price and a native withdrawal read-back at each item's current age. Separate 0-, 1-, 2- and 3,660-day probes call only the native currency converter with the verified withdrawal inputs; they do not simulate moving the game clock.
4. Save the resulting `carrier-fee-<native carrier index>.json` files. The index is not the island market port ID. Only captures with the same exact FX snapshot, world observations, game binary, and EO configuration can be packed together. Use a new directory to repeat a capture; existing observations are never overwritten.

The observation records contain public native prefab IDs, carrier position and currency, exact float rates, paired mass/value and amount/health, the exact native crate type marker, and fee evidence. They do not include player identities or wallet balances. Do not enable a shape whose mass or value can change from what was observed (for example mutable containers or custom commodities). Preserve the source observations; the pinned digest identifies the data, not its authenticity.

## Pack a profile

~~~powershell
$evidence = @(Get-ChildItem -LiteralPath 'C:/reference/carriers' -Filter 'carrier-fee-*.json' | ForEach-Object FullName)
./Tools/New-CargoCarrierFeeCatalog.ps1 -Evidence $evidence -OutputPath 'C:/reference/cargo-carrier-fees-v1.json' -ApproveDisposableReference
~~~

Place `cargo-carrier-fees-v1.json` in the fresh Dedicated world directory and set `"AuthoritativeCargoCarrierFees": true`. The server validates the evidence and pins it on first activation. A changed or missing profile fails to start the pinned mode. Do not place the profile in a production world's directory or change the file after the first activation. A matching EO profile requires the exact captured EO settings fingerprint from every joining client.

## Quote scope and limits

- Managed carriers only quote listed native indices (0–49), permitted currencies (the four native slots), verified nearby anchors and item shapes. Only a proved final native withdrawal fee is used beyond the last observation age.
- An empty or unsealed exact native `ShipItemCrate` may not be deposited, matching the game's own check. A verified existing crate can still be withdrawn. This rule does not apply to other types solely because their amount is zero.
- Transport uses the observed FX rate and native midpoint-to-even rounding. Withdrawal uses the rounded transport coins, the accrued storage days after the free first day, the native value cap, then converts and rounds again. The server never trusts a client quote, price, rate, or wallet.
- The observed reference FX rates are **frozen** for the selected profile. `FxDay` records when they were observed, not when the warehouse closes. A later live exchange rate can disagree with the fixed server quote. The storage calendar still advances.
- The exporter uses 3,660 days as the final proof age. The profile is rejected before activation unless every listed item already has its final rounded native withdrawal fee at its last observed age (or has a truly zero storage fee). This ensures cargo is not trapped as the server calendar advances; the verified capped amount remains available indefinitely. A row that does not plateau is not supported. This is not a migration or full Economy Overhaul pricing simulation.

`Tools/Test-CargoCarrierFeeContracts.ps1` verifies the installed assemblies and examines the native/EO fee and FX bindings without opening the game.

## In-game use

Only the native carrier indices in the pinned profile are available. An unlisted cart does not charge a native fee or silently fall back in this pilot. Use a verified profile covering the intended carts or leave the pilot disabled.

Select the exact item with the ordinary cart control to request its fee. Repeat the same action before that quote expires to approve it. A confirmation does not debit a local Unity wallet. After a successful server receipt, reconnect if the cart or your hand still does not display its exact cargo. Do not retry with another item to repair the first move.

Economy Overhaul bulk orders that directly stage or detach native cart cargo are disabled in this pilot. Use the cart controls for storage and the warehouse rather than the cart as the selected trade destination/source. Unmanaged worlds do not use this pilot guard.

`Tools/Test-ManagedCarrierClientContracts.ps1` verifies the installed input and bulk trade bindings without opening the game.
