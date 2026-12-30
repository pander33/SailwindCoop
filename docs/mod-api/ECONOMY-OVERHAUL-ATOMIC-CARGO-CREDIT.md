# Economy Overhaul: atomic warehouse cargo credit

Experimental provider. Standard Open World startup keeps the protected cargo-market pilot off; this is not an ordinary server configuration recipe. This is a separate extension of the [Dedicated cargo price grid](ECONOMY-OVERHAUL-PRICE-GRID-PILOT.md), not a migration or replacement for [delegated owner-bound collateral](ECONOMY-OVERHAUL-CARGO-LOANS.md).

The original Format 1 profile can issue a single cargo on credit from one lender port, alongside ordinary grid purchases and sales. It commits the down payment, stock decrement, cargo grant, debt and confirmation receipt in one journal entry. The borrower alone can settle by selling that crate back to the same local-currency warehouse. The server computes the quoted payout or shortfall from the approved grid and loan terms. Confirming a prior receipt after a disconnect or journal replay cannot debit twice.

## Operator-owned terms

Start with a disposable new world and a verified-condition price grid (`Provider.MultiMarket: true`). The terms below are fields, not ready-to-use Economy Overhaul values. Capture a positive reputation level band, available credit before reservations, interest and currency rate from your exact installed EO version and settings. This pilot applies only to a port whose EO reputation account maps to the native local currency account. Do not model Chronos, gold debt or another special regional account as an ordinary region. The game archive does not ship a ready-made credit table.

Add a top-level `CargoCredit` object to the catalog before the world is pinned:

- `Format`: **1**
- `Ports`: a list with one record containing `PortId`, inclusive `MinimumReputation` and `MaximumReputation` (server player reputation points), `CreditUnits` of credit before other obligations at that level, and the fractional `Interest`

Every player needs the credit-capable SailwindCoop adapter, the pinned EO 1.2.4 DLL/settings, and verified cargo condition. Keep `OwnerBoundFinancedCargo` disabled. Do not enable this on any production or imported campaign.

## Native Format 2: one order, separate collateral

The accounting service in a disposable **durable command world** pinned to Sailwind 1.0.2 / EO 1.2.4 NativeQuotesV2 + CargoCredit Format 2 supports 1–20 units of the same good. **Only one crate may be bought or financed through the upgraded book**: larger purchases still require a physical [warehouse placement witness](ECONOMY-OVERHAUL-PRICE-GRID-PILOT.md#placement-gate-for-purchases). Multi-crate grant/loan tests call the underlying accounting service directly; they do not enable this action on a live server. The server prices each unit at its own stock step, subtracts its exact lender reservation before the next unit, rounds interest per crate and returns one aggregate down-payment quote. Confirming grants all crates or none. Each crate keeps its own loan. The borrower can repay one without releasing another, or sell several eligible crates of the same good at the original warehouse in one transaction. Each pledged crate clears its own original principal and interest; an ordinary crate in the same sale has no debt. A stale or inaccessible crate cancels the entire order. A client on an older server may receive a refusal for a batch. No 1.3.3 pricing or lending profile is implied by a matching trade-book method signature.

A single loan still writes the prior facts format. The first successful **bulk** loan or multi-crate collateral settlement uses a physical `CB1` world marker (feature bit 26) before cargo checkout WAL v6; it stores one identified pair of principal/interest amounts per item (zero for an ordinary item sold alongside collateral). Nothing in the normal world path promotes this feature. Back up the entire stopped pilot world before its first bulk loan: older servers refuse the promoted world rather than ignoring some of its debt. A failed or uncertain fence never permits an unfenced checkout. Partial portable JSON (`--export-transfer`, either mode) and its reader reject this feature: a partial projection has no per-crate loan ledger. Native Solo publication also refuses to export a borrower or collateral with outstanding authoritative debt, including legacy single loans. A guest-only debt whose crate stays in the hosted world does not block the owner; after repayment the owner can publish again. A full stopped-world copy retains its physical marker, pinned cargo catalog, sidecar ledger and journal.

A **server confirmation** and a **printed trade-book receipt** are different. With an itemizing client and server, the credit quote carries the merchandise price, principal and interest for each original unit, bound to its sale ID or purchase ordinal. The confirmation shows merchandise and loan separately. The printed native page uses the actual wallet movement for ordinary and pledged units on separate rows, as both released EO books do; it never replaces an unrelated open draft. A standalone repayment creates no merchandise receipt.

The client persists the bounded unit breakdown with its existing single pending confirmation before sending a commit. The server checks the unit breakdown again before settlement. After a lost reply or restart the client combines the immutable original terms with the confirmed request, operation, total and exact item IDs; it never re-prices cargo or repeats the trade. Older peers keep their original wire messages and the explicit no-itemized-receipt notice. The quote attachment is optional per peer (feature bit 60, Protocol 158); there is no new financial WAL format, world requirement or transaction history. The server alone cannot reconstruct an old item's historic purchase basis, and native EO profit and historic per-port details are not manufactured.

## Repay without selling (native Format 2 only)

In a world already pinned to **NativeQuotesV2** with verified **CargoCredit Format 2** terms, an updated borrower can repay a loan without a sale. This is optional per client; the older Format 1 profile above is unchanged.

1. Place the financed crate on the ground inside the **original warehouse** and stand next to it. Use your personal wallet.
2. Hold **Shift** and use **Unseal**. Read the server's quote for principal plus interest in local coins. The crate stays sealed.
3. Release Shift, then use **Shift + Unseal** on the same crate again within eight seconds to confirm. To cancel, let the quote expire. A changed wallet, moved crate or insufficient funds can invalidate the quote.
4. Wait for the server receipt. The loan is released for everyone. Unseal normally if desired; repayment does not sell, open, repair or replace the crate, or change warehouse stock.

Damage and missing sale-price evidence do not change the recorded repayment amount. A missing, stored or transferred crate cannot be repaid through this route. An older client can still settle by selling eligible cargo under the existing rules. The optional quote extension uses feature bit 51; the standalone receipt is stored in cargo checkout WAL format 4. Back up the entire stopped world before upgrading and do not replay new WAL records with an older binary.

## Where it stops

- Use eligible pristine cargo for warehouse sales and the borrower's personal coins. No ordinary wallet fallback, shared treasury, converted prices, cart delivery, office credit, or loan migration.
- A sale cannot overdraw the borrower or change reputation; credit is limited to the approved reputation band. The pilot covers immediate same-port loans; it does not simulate EO clocks, credit pauses, insolvency, rentals or defaults.
- The server's collateral projection prevents using or unsealing the financed crate before settlement. Damage or missing collateral is not treated as repayment. The separate Format 2 action above supports damaged crates that are still present, not lost cargo. Do not use any server administration route to remove the item and clear the debt.
- The suite covers actual headless joins, quotes, confirmations, replay after forced crash, second-player isolation and replicated collateral. It uses synthetic observations. Before any real use, capture independently verified values and validate the client buttons, layout, borrow/sell flow, synchronization and condition in a disposable two-client Unity session.
