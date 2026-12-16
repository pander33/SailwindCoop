# Opt-in Classic carrier checkout

This first authoritative cart checkout supports **Steam Classic P2P with a shared
host wallet**. Enable both `[Economy] SharedWallet` and
`[Economy] ClassicHostCarrierTransactions` on the host before players join.
Use updated clients. The default remains the existing local cart path; older
clients, LAN and personal-wallet sessions do not use this feature.

1. Select an ordinary sealed trade crate at the cart. The host checks the real
   carrier, item, proximity and native transport/storage fee.
2. Repeat the cart action after the price is shown to approve that quote.
   If placement, funds or fees change, the host declines it without a charge.
3. An accepted deposit goes into the cart. An accepted withdrawal waits beside
   the cart instead of being forced into the guest's hand.
4. The host confirms a saved receipt only after the native world checkpoint
   writes the shared balance, item and actor-bound receipt together. Rejoining
   the same updated Steam host shows the latest saved receipt for that player.

The extension does not move or refund a guest's personal wallet, authenticate
persistent LAN identities, migrate legacy charges, change Dedicated carrier
checkout, or settle regular market trades. It is intentionally limited to one
unfinanced, mission-free sealed trade crate per cart approval. If the private
receipt ledger fills, the adapter refuses new orders rather than forgetting
which committed operations it already processed.
