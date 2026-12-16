# Economy Overhaul: shared ship rental in Classic

This adapter is for **Classic Steam co-op**, the verified Sailwind 1.0.2 game assembly and Economy Overhaul 1.2.4. The host must enable **Shared Wallet** before inviting the crew. **ClassicHostRentals** in the Economy config is on by default; it has no effect on separate wallets, LAN sessions or Dedicated worlds.

Use the original rental sign. The first click requests a quote from the host. Repeat the same action to confirm the displayed payment or refund. A member must be near the ship; the host checks the actual native ship, home berth, available shared funds and Economy Overhaul rules. The ship must be clean and undamaged for this path. To return it, moor it at its native berth and leave no crew or movable cargo aboard. The pilot refuses returns requiring a berth relocation or personal overdraft.

Economy Overhaul stores a single rental in a save. The host books one ship for the whole co-op crew; vanilla ownership replication makes that ship visible to the crew. Late arrivals receive the current public rental terms, not another player's identity or receipt. The host's native eligibility rules, including regional reputation, apply to the shared rental. Neither a guest's private wallet nor a host's separate wallet is used. A tracked rental cannot be pledged.

An accepted transaction saves the shared balance, the native EO rental state, the ship's scene ownership flag and a private receipt in the same atomic co-op checkpoint. The host only reports success and projects the scene change after that write succeeds. Repeating the same confirmation cannot spend again. If confirmation is interrupted, the same request can be checked against the host's recent receipt. Do not copy a contested lease between worlds.

Every 20 game days the host attempts the native installment from the shared wallet. If funds are insufficient the debt remains due; add funds or settle it by an eligible return. Automatic offshore repossession, sinking, insolvency and linked-credit settlement are not implemented in the co-op adapter. It does not force-move unrelated crew or seize their belongings. Resolve an unrecoverable legacy lease on a backed-up save outside the Classic adapter. Existing rentals created outside this shared path are not enrolled automatically.

Dedicated servers use separately owned or cloned hulls. They do not offer this Classic native rental and will not run Economy Overhaul's local-wallet rental action in its place.
