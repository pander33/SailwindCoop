# Economy Overhaul: Dedicated ship rental status

**The original rental sign is not available in Dedicated or Embedded sessions.**
It must not spend a local wallet, create an offline lease or move another crew's vessel.
The [Classic Steam shared rental](CLASSIC-EO-RENTALS.md) is a separate path.

The Dedicated ledger is internal and has no advertised feature, command or network endpoint.
A transport-neutral checkout coordinator prepares offers and publishes a minimal lease view for future adapters. Its offline tests exercise a server-owned quote, not an actual sign interaction:

* The pinned game and EO 1.2.4 profile, hull price, surveyed pier, home currency and double FX rates determine the deposit and daily charge. Test tariffs are synthetic, not a catalog of observed native signs.
* A playing crew leader at the pier may book a single cloned ship against a personal wallet. An existing lease reserves its ship scene, payer, crew and berth even while away. Normal sale, transfer and refit operations cannot consume the clone.
* An authenticated quote expires after eight seconds. Commit rechecks the canonical day, the accepted amount, the sign proof, and the hull generation for a return. A returning player can ask for their prior receipt instead of performing the request again.
* The canonical day scheduler processes one WAL transaction per call; older installments catch up in order. A 20-day installment is charged once per revision. Insufficient funds mark arrears without seizing a ship or deleting cargo. Settlement at home deducts the deposit and bills only unpaid days. A damaged, occupied, active, unmoored or loaded vessel cannot be retired.
* WAL 27 (facts marker 253) commits the lease revision, clone membership, receipt and wallet change together. Returned leases retain a revision to reject stale confirmations.

Before activation, bind the native sign and berth capture to the exact world settings and authoritative FX observation; validate native eligibility, clean hull, sails, and pledge status. Fence crew changes, administrative moves and simulation handover; coordinate release of a parked clone, projection on observers, replay and rejoin. Connect the scheduler, lease view diffs/baselines and settlement UI only after these checks. Offshore forced relocation, insolvency, sinking and actual two-client Unity behavior remain outside the verified path.
