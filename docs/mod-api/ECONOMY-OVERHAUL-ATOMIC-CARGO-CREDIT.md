# Economy Overhaul: atomic warehouse cargo credit

Experimental and off by default. This is a separate extension of the [Dedicated cargo price grid](ECONOMY-OVERHAUL-PRICE-GRID-PILOT.md), not a migration or replacement for [delegated owner-bound collateral](ECONOMY-OVERHAUL-CARGO-LOANS.md).

An opted-in server can issue a single cargo on credit from one lender port, alongside ordinary grid purchases and sales. It commits the down payment, stock decrement, cargo grant, debt and confirmation receipt in one journal entry. The borrower alone can settle by selling that crate back to the same local-currency warehouse. The server computes the quoted payout or shortfall from the approved grid and loan terms. Confirming a prior receipt after a disconnect or journal replay cannot debit twice.

## Operator-owned terms

Start with a disposable new world and a verified-condition price grid (`Provider.MultiMarket: true`). The terms below are fields, not ready-to-use Economy Overhaul values. Capture a positive reputation level band, available credit before reservations, interest and currency rate from your exact installed EO version and settings. This pilot applies only to a port whose EO reputation account maps to the native local currency account. Do not model Chronos, gold debt or another special regional account as an ordinary region. The game archive does not ship a ready-made credit table.

Add a top-level `CargoCredit` object to the catalog before the world is pinned:

- `Format`: **1**
- `Ports`: a list with one record containing `PortId`, inclusive `MinimumReputation` and `MaximumReputation` (server player reputation points), `CreditUnits` of credit before other obligations at that level, and the fractional `Interest`

Every player needs the credit-capable SailwindCoop adapter, the pinned EO 1.2.4 DLL/settings, and verified cargo condition. Keep `OwnerBoundFinancedCargo` disabled. Do not enable this on any production or imported campaign.

## Repay without selling (native Format 2 only)

In a world already pinned to **NativeQuotesV2** with verified **CargoCredit Format 2** terms, an updated borrower can repay a loan without a sale. This is optional per client; the older Format 1 profile above is unchanged.

1. Place the financed crate on the ground inside the **original warehouse** and stand next to it. Use your personal wallet.
2. Hold **Shift** and use **Unseal**. Read the server's quote for principal plus interest in local coins. The crate stays sealed.
3. Release Shift, then use **Shift + Unseal** on the same crate again within eight seconds to confirm. To cancel, let the quote expire. A changed wallet, moved crate or insufficient funds can invalidate the quote.
4. Wait for the server receipt. The loan is released for everyone. Unseal normally if desired; repayment does not sell, open, repair or replace the crate, or change warehouse stock.

Damage and missing sale-price evidence do not change the recorded repayment amount. A missing, stored or transferred crate cannot be repaid through this route. An older client can still settle by selling eligible cargo under the existing rules. The optional quote extension uses feature bit 51; the standalone receipt is stored in cargo checkout WAL format 4. Back up the entire stopped world before upgrading and do not replay new WAL records with an older binary.

## Where it stops

- The verified path is one pristine crate and personal coins only. No ordinary wallet fallback, shared treasury, converted prices, cart delivery, office credit, or loan migration.
- A sale cannot overdraw the borrower or change reputation; credit is limited to the approved reputation band. The pilot covers immediate same-port loans; it does not simulate EO clocks, credit pauses, insolvency, rentals or defaults.
- The server's collateral projection prevents using or unsealing the financed crate before settlement. Damage or missing collateral is not treated as repayment. The separate Format 2 action above supports damaged crates that are still present, not lost cargo. Do not use any server administration route to remove the item and clear the debt.
- The suite covers actual headless joins, quotes, confirmations, replay after forced crash, second-player isolation and replicated collateral. It uses synthetic observations. Before any real use, capture independently verified values and validate the client buttons, layout, borrow/sell flow, synchronization and condition in a disposable two-client Unity session.
