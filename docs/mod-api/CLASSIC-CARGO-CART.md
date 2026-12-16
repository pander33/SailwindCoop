# Opt-in Classic carrier checkout

This first authoritative cart checkout supports **Steam Classic P2P with a shared
host wallet**. Enable both `[Economy] SharedWallet` and
`[Economy] ClassicHostCarrierTransactions` on the host before players join.
Use updated clients. The default remains the existing local cart path; older
clients, LAN and personal-wallet sessions do not use this feature.

1. With the cart's load mode active and empty hands, alt-click an ordinary
   sealed trade crate sitting loose on the dock. The host checks the actual
   merchant for that carrier, your distance to the crate and the native fee.
2. Repeat the cart action after the price is shown to approve that quote.
   If placement, funds or fees change, the host declines it without a charge.
3. An accepted deposit goes into the cart. An accepted withdrawal waits on a
   clear, level, dry spot near the merchant instead of going into your hand.
   If the host cannot verify a safe spot above the waves, it refuses the
   withdrawal without charging.
4. Until the checkpoint succeeds, the crate cannot be moved or sold. The host
   checks that the saved item ID, prefab and storage placement match the order
   and writes the shared wallet and receipt together with that placement. The
   host applies the charge only after the write succeeds. A missing or
   mismatched item cancels the order rather than blocking future saves; the
   previous checkpoint remains usable. Rejoining the same updated Steam host shows the
   latest saved receipt for that player.

The extension does not move or refund a guest's personal wallet, authenticate
persistent LAN identities, migrate legacy charges, change Dedicated carrier
checkout, or settle regular market trades. In this opt-in mode, deselect
the cart before buying or selling from the Economy Overhaul trade book: only
warehouse trading, not its bulk cart button, is available. It is intentionally limited to one
unfinanced, mission-free sealed trade crate per cart approval. If the private
receipt ledger fills, the adapter refuses new orders rather than forgetting
which committed operations it already processed.
