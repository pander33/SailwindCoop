# Opt-in Classic carrier checkout

This pilot supports **Steam Classic P2P** with either shared or personal
wallets. Enable **ClassicHostCarrierTransactions** under **Economy** on the
host before players join. **SharedWallet** selects whose wallet pays the fee.
Use updated clients. [Paired Classic LAN](CLASSIC-LAN-CARRIER-AUTH.md)
also supports the personal wallet option. Default, unpaired sessions still
use the existing local cart path.

1. With the cart's load mode active and empty hands, alt-click an ordinary
   sealed trade crate sitting loose on the dock. The host checks the actual
   merchant for that carrier, your distance to the crate and the native fee.
2. Repeat the cart action after the price is shown to approve that quote.
   The host revalidates the final placement and fee.
3. An accepted deposit goes into the cart. An accepted withdrawal waits on a
   clear, level, dry spot near the merchant instead of going into your hand.
   If the host cannot verify a safe spot above the waves, it refuses the
   withdrawal without charging.
4. Until the checkpoint succeeds, the crate cannot be moved or sold. The host
   checks that the saved item ID, prefab and storage placement match the order.

In shared-wallet mode, the host saves the fee and the cart placement together.
In personal-wallet mode, the host first saves the quote, and the guest reserves
the fee in both copies of their own character profile before confirming.
A completed host checkpoint consumes the reservation; a saved cancellation
returns it. A disconnect or timeout does not refund a fee by itself. Rejoin the
same Steam host with the same Steam account and world, or use the same
verified LAN key pair, guest profile and host world to resolve a pending
payment. Reconnect will ask for the result or a saved cancellation, never buy
again. If that host no longer has the world or its receipt data, the extension
cannot automatically resolve the reservation.

The extension does not migrate legacy charges, change Dedicated carrier checkout,
or settle regular market trades. In this opt-in mode, deselect the cart before
buying or selling from the Economy Overhaul trade book: only warehouse trading,
not its bulk cart button, is available. The feature is limited to one unfinanced,
mission-free sealed trade crate per cart approval. If the private receipt ledger
fills, the adapter refuses new orders rather than forgetting which operations
it has already processed. As with other Classic personal-wallet gameplay, a
player can edit their own local profile; the host does not attest those balances.
