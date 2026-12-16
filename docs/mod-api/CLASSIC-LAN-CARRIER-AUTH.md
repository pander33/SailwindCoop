# Personal cart payments over Classic LAN

This opt-in path is for **two trusted players**, one host and one guest,
using updated SailwindCoop clients. It works with the native cart and
the Economy Overhaul 1.2.4 cart hooks. It does not change Dedicated
checkout, Steam identity, LAN shared wallets or other LAN messages.

## Pair the two PCs

1. Close the game. On both PCs, in the **Economy** section of
   `BepInEx/config/com.sailwind.coop.cfg`, set `ClassicLanCartIdentity = create`.
   Keep `ClassicLanCartPeer` empty. Start the game once with your usual
   profile, then close it. The game replaces `create` with your own public key.
2. Exchange **only the 64-character public values** using a trusted channel.
   Check the entire value. On each PC put the other player's public key in
   `ClassicLanCartPeer`. Do not change your own value. Never share the private
   `.lan-cart.key` file next to the character profile, its backup or your
   profile. Protect local backups of the keys, profiles and host save.
3. On the host enable `ClassicHostCarrierTransactions = true` and set
   `SharedWallet = false`. Restart both games. Host and join a Classic LAN
   world. Do not copy the same key to both players. Pairing is tied to
   the profile slot used during setup. Switching slots clears the current
   LAN cart session; use the original slot to recover any pending fee.
4. [Use the cart](CLASSIC-CARGO-CART.md). Check the displayed fee, then repeat
   the same action to confirm. The signed path only handles one ordinary
   sealed trade crate per order. Bulk trade from the cart is not supported.
   If a pairing notice appears, check the selected profile and both keys.
   A configured client cannot fall back to local fees in a signed-cart
   world when its profile has no matching pair. In sessions without this
   opt-in, the old local cart path remains available; it is **not** a
   signed payment.

## If you disconnect

Reconnect with the same two identities, same guest profile and original
host world. Keep both key pins even if the host disables new transactions.
If a send is interrupted, temporary loading does not consume a cart
message sequence. An interrupted connection may require rejoining.
Recovery asks the host for an existing result or a saved cancellation. It
does not repeat the purchase, trust a timeout or refund an unknown order.
Do not rotate keys, restore an older world or reset a profile while a fee is
pending. Missing keys or lost host receipts can prevent automatic recovery.

The key exchange uses fresh nonces and role-separated proofs tied to the
Classic protocol, host world and both public keys. Each order and reply is
individually signed and sequenced. Capabilities 52 (recovery) and 53
(checkout) negotiate the optional lane, not authorization. WorldAdmin 161
is distinct from the Steam cart envelope. The host saves an offer before
sending it. The guest saves a private reservation before confirming. The
host commits the item placement and terminal receipt in one checkpoint;
the guest only settles the matching reservation. Receipts and escrow are
stripped from guest world snapshots.

The world has a separate 4,096-row LAN cart ledger. Offers, including
abandoned quotes, count toward this limit. New orders stop at capacity;
existing reservations can still settle. No automatic pruning: even an
expired offer may cover an offline reservation. Signatures protect cart
messages, not the rest of the session or local profile files. They do
not encrypt traffic or prevent players from editing their own saves.

Offline checks cover key setup, mutual proofs, replay rejection, simulated
restart, debit, refund, ledger limits and native hook wiring. A live
two-PC session with disposable profiles still needs validation.
