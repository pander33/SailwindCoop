# Ordinary carrier placement and fees

Ordinary cart load/unload is different from server-settled warehouse purchases.
For EO 1.2.4/1.3.3 and BetterTradeBook 1.0.1 a **selected hired cart** is a distinct delivery target. Its native trade charges an aggregate fee in addition to the market transaction. The protected warehouse provider has no canonical native-port → hired-carrier binding or atomic combined sale/grant, carrier membership and fee settlement; it therefore does not redirect that order to a warehouse or charge a guessed fee. A hired cart that is *not* selected does not prevent warehouse purchases.

Qualifying this flow requires an exact port and carrier binding (market IDs are not carrier inventory IDs), verified per-prefab transport/withdrawal fees and storage age in the selected currency, and one durable transaction that persists the exact item IDs, membership, fee and market total together. Tests must cover a cart changed during confirmation, missing/mixed ownership, insufficient funds, a retry, an authority switch and cold replay. The existing per-item deposit/withdrawal transaction cannot substitute for that combined commit.

For the supported Sailwind binary, SailwindCoop captures the fee from the native
cart method and defers the local wallet change, entry in the day log, and money
notification until the native cargo list, inventory slot, and withdrawal
holder confirm that the local action actually finished. If this local action
fails, no staged coin deduction is made. The game may still need to repair an
item after a native exception; an item rollback is not assumed. Modded game
binaries or patches that change the verified debit site are not advertised as
covered.

In Dedicated bubbles, an ordinary cargo request waits for the
authority's carrier to become ready. The authority publishes success only
after installing the real cargo membership. Related pickup/drop actions wait
behind the cargo request. On denial, the requester receives a separate
unavailable notice. When safe, the authority also sends the unchanged item
state so the client can reconcile the previous view.

**Remaining limitation:** a guest's *successful local* cargo move still uses a
local wallet action, and a later authority denial or disconnect is not a
refundable, journaled cart transaction. This patch does not change remote fee
availability or simulate a fee from an untrusted client quote. Full atomic
settlement requires the authority to obtain native-equivalent carrier
valuation and confirmed stored age, commit the debit and placement together,
and expose a durable result after an authority change or reconnect. Do not
treat the local guard or delayed membership confirmation as that guarantee.
