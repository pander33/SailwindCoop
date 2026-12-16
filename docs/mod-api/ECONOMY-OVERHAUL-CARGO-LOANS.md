# Economy Overhaul 1.2.4: owner-bound cargo loans

This **optional Dedicated adapter is off by default**. It protects collateral across economy-leader handoffs. It does not turn the server into a lender. The elected client's native Economy Overhaul (EO) still calculates credit, deducts money, updates reputation and decides when a loan is closed. The server never accepts a wallet balance from the loan protocol.

## Enabling it

Start with a fresh, disposable Dedicated starter world and add these server settings before first play:

```json
{
  "OwnerBoundFinancedCargo": true,
  "UseRealStarterWorld": true,
  "AuthoritativeCargoTrade": false
}
```

All players must have EO **1.2.4**, active shared-market hooks and a compatible SailwindCoop finance adapter. The server refuses legacy collateral lists, existing player worlds and imported saves instead of guessing who owes the debt. Once a world contains the owner-bound ledger, it cannot silently revert to ID-only mode. Do not edit the sidecar to migrate it.

Do not combine this delegated mode with authoritative cargo checkout. Its loan rows are not a server wallet ledger and cannot be migrated automatically. The price-grid pilot has a separate [atomic warehouse credit mode](ECONOMY-OVERHAUL-ATOMIC-CARGO-CREDIT.md) for loans newly originated by the server. Classic P2P keeps its host-owned finance model.

## What changes

- The elected player opens a native cargo loan. Until the server acknowledges it, the cargo cannot be spent. At most 1,024 loans can be outstanding worldwide.
- Everyone receives the locked item IDs. Only the authenticated origin receives its own principal, interest, region, originating port, gold denomination and credit reservation. No player identifier is added to the wire.
- A replacement leader cannot collect or close another player's debt, even if a local item has the same ID. The original owner must regain economy authority and have the exact native loan record. Missing or inconsistent records stay locked. A demotion or an owner-filtered baseline cannot clear a native loan. Only a new row produced by the native Loan action can be registered; a stale row loaded after settlement or administrative removal is not a new loan. A pending loan is sent again if its owner regains authority with matching terms; the server must confirm it before settlement.
- A successful native close produces a matching-term release. World epoch and revision prevent a retry from reapplying a previous change. The server replies with the current collateral view, not a balance-changing command. World checkpoints retain the ledger; an administrative hard deletion prunes the deleted item's collateral.

## Limits and acceptance

This is **checkpoint persistence**, not an atomic transaction between the server and EO's local wallet. A crash or disconnection between native settlement and acknowledgment can leave an unresolved lock. Native loan records, ship rentals, bottomry, defaults and bankruptcy are not reconstructed or transferred between players. Other players cannot independently borrow against the same global economy authority.

The dedicated parity runner covers admission, two owners, handoff, replay, restart and malformed terms. The compatibility smoke exercises native-row matching with a stub game. Before enabling for real play, validate with two EO clients and a disposable world: originate a loan, observe the guest lock, switch leader, reconnect the original owner with the same EO state, regain authority, settle once, verify the wallet and reputation once, then checkpoint and restart. Repeat with a missing native row and verify it stays locked.
