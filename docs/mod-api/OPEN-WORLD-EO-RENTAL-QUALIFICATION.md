# Economy Overhaul: Open World rental qualification

**Not a playable rental release.** Dedicated and Embedded still refuse native Rent/Return.
No capability is advertised and no server processes a real rental click. True solo keeps EO's
own lease. In a copied server scene the EO lease getter is isolated: loading cannot mark a
hull privately owned or clear the player's solo rental if the hull is absent.

## What has been qualified offline

* EO **1.2.4** and **1.3.3**, stock Sailwind **1.0.7** (Steam 27660374). Examine both released
  DLLs with `Tools/Test-OpenWorldRentalRelease.ps1 -EconomyDll <paths>`.
  RentalPanel.Confirm calls Rent or Return. Metadata checks cover that call, the save-load
  mutator, prices and rounding, the components of a return bill, and the unpaid-rental path.
  They do not execute Unity physics or a live sign interaction.
* Eight active non-house native sale signs: scene/price in gold **10/42, 20/75, 30/260,
  40/50, 50/110, 70/333, 80/88, 90/44**. Obtained from the installed game assets, not from
  a clerk, player or UI. Scene 252 is **not** a stock sale fixture. 1.0.7 reference files:
  `level24` ed1cc123b304a87374b3c677d29687e5a628aabe59af7e700042fee3d2f28f45,
  `globalgamemanagers.assets` 5e590e36e826366c436f0c3e15e97928c89a2686fd4ba99500318958be74b16b.
* The internal checkout can now price an independently qualified sign from the *same world's*
  elected EO market. Use smoothed rates for the current server day: hull gold price divided
  by the smooth gold rate, multiplied by the smooth home-currency rate. EO rounds the 20%
  deposit and 5% daily fee to nearest even. Spot rates, display quotes, vanilla markets,
  static sign rows, legacy market snapshots without authenticated EO settings, static cargo
  grids, unmatched EO versions, stale days and stale confirmations are not substitutes. The old 1.0.2/v1 fixture keeps its original prices and byte representation.
* WAL 27 still commits money, lease, hull identity and receipt together. Current profiles
  are stored in the existing fixed-size row; earlier readers do **not** understand the new
  profile bytes. Modern WAL/profile writes require the physical RNT1 marker (bit 28).
  The previous main reader refuses boot, inspect and portable export both before and
  after the first post-promotion checkpoint, without changing the source. World-only
  and owner-copy JSON refuse these worlds; the current import reader also refuses a
  checksummed JSON that claims the feature. Solo export and Hosted Save and stop likewise
  refuse before a replacement slot can be staged. A complete WorldPack preserves wallet, hull,
  lease and receipt byte-for-byte both ways. Downgrade using a verified pre-activation
  backup, not by opening a modern rental with an old reader. Missing sign evidence blocks
  new actions, but does not erase observer state or suspend already signed installments
  while no clients are online.
* Headless cases use the real EO market handler, WAL, clone registry, receipts and
  scheduler, but substitute a surveyed sign witness. Coverage includes two crews/ports
  per release, a lost reply, offline 20-day installments, cold replay, daily and intraday
  FX changes, epoch changes, and a return under the wrong release profile.

## Read-only evidence for the next acceptance

`Tools/DevConsole/acceptance/read-eo-rental-sign.cs.txt` is an optional manual fixture:
it observes the one bound hull on the **visible native EO panel** or returns no evidence;
it never searches for a neighboring boat. It reports sign identity, native home port,
currency, cleats/mooring and actual clean/hull/sail fee inputs, without reading a player's
wallet or private collateral state. The optional Sail Damage adapter must be available;
an unavailable adapter is **unknown**, not zero. Nothing here confirms a rental, alters
a hull, sends an operation or produces an authoritative bill. Use only on a disposable
world, when game testing is authorized. `Tools/DevConsole/run-coop-smoke.ps1 -CompileCheckOnly`
compiles it without connecting to a game. No live result is claimed.

The current server has hull damage and water values, but the mesh's current native dirt
textures are not a persisted lease witness. Sail damage samples do not supply native
installed sail price, sail area and the exact optional repair configuration. An EO cargo
credit record is not a ship's Bottomry collateral. Neither zero fees nor a clean return
may be inferred when these observations are unavailable. A trustworthy native observation
must be bound to the correct vessel, current elected authority and generation, recomputed
after actions/handover, then checked by a server-owned settlement. No untrusted fee from
the signing player's UI can substitute for that contract.

## Remaining work before enabling the sign

1. Bind a real sign witness to the current native scene, exact release and settings,
   unowned/unseized hull, authentic berth, elected spatial authority, generation and
   any pending handover. A client-supplied price, name or "eligible" bool is not evidence.
   Stock pricing is not evidence for shuffled or third-party hulls.
2. Connect Rent/Return to the existing session/transaction lane and send confirmed current
   state to the renter and nearby observers. The public view must not reveal balances,
   private receipts, or opening/confirmation tokens. Recover pending confirms using the
   original operation after disconnect; do not invoke EO's local wallet as a fallback.
3. Match actual return/default behavior. EO's bill is unpaid rent **plus twice** hull
   repair, sail repair and cleaning fees **minus the deposit**. Check exact home cleats,
   optional Sail Damage and condition, encumbrances and current native repair FX before
   settlement. Default, lender seizure and sinking can remove a hull, settle loans and
   move the occupants: contract this with vessel/crew/item authority rather than deleting
   a boat or its contents while another group still owns its physics. The current headless
   clean-return/arrears policy does not provide these native behaviors.
4. Qualify the 1.0.7 market producer, not just its consumer. On this base, client
   `EconomyOverhaulCompat.NativeMarketContinuationReady` checks the native game hash
   against `CargoPriceGridProvider.GameAssemblyDigest` (1.0.2). A stock 1.0.7 client
   therefore does **not** advertise qualified continuation data. The headless tests
   deliberately provide a simulated elected producer with authenticated settings; they
   are not proof that the stock client produces those inputs. Do not remove the binary
   check or substitute an unqualified legacy FX snapshot. Qualify cargo-market profiles
   without an elected current EO FX source separately.
5. Confirm real sign, late join, physical return and forced recovery on disposable
   Embedded and Dedicated copies only when game testing is authorized.
