# Experimental atomic operation handoff

This example is compiled into the managed smoke test only. It is not a BepInEx
plugin, public SDK, negotiated feature, or release artifact. Do not copy it into
a live mod. No game purchase or public endpoint is enabled.

The example's one supported command is the closed A11 Neverdin compass fixture.
The server selects the audited offer and validates the authenticated buyer. One
existing WAL operation updates the buyer's wallet, a stable item and an
owner-only mod counter. The mod supplies a displayed price to confirm, not the
price the server should charge. A receipt is history, not permission to change
wallet, inventory, or public projections on the client.

1. Choose a stable operation ID in the caller's business record. After a
   verified session has a current head and snapshot, use `DescribeNew` to
   obtain a draft. Save the **entire** handle before sending: world, epoch,
   lineage, actor, sequence, operation ID and the original command parameters.
   The draft does not reserve anything on the server. The presenter can compare
   the value you return, but it cannot prove that your business record is
   durable. Do not retain only the GUID and ask for a new sequence on retry.
2. On explicit first approval, pass that draft and the saved handle to
   `PrepareExplicit`. It returns at most one existing Prepare frame after the
   original slot journal records it. On a matching current quote, show the
   actual terms and require separate explicit confirmation. No timer or
   callback sends frames.
3. After any uncertain outcome, retain the original handle. Reconstruct it
   from the caller's durable record, and use **`ReadStatusOnly`**, never a new
   draft or automatic confirmation. Status uses the same slot journal, exact
   actor and canonical request, even after reconnect. A stale, wrong,
   unsupported or absent binding returns no request. Pending or archived
   status is not a failed purchase and is not authorization to buy again.
4. A verified terminal response yields `ReceiptPending`, not a cleared
   operation. The caller first records the whole result against the complete
   original handle. The fixture uses one bounded, immutable, atomically
   published file per operation, flushes it, and compares the published bytes
   before acknowledging to the slot. Neither an I/O failure nor a different
   existing value clears the journal. `Applied` or `NoEffect` from
   `Acknowledge` means this exact receipt was durably handed off.
5. If the process exits before that acknowledgement, ask for exact Status
   on the current verified route. If the caller already stored the result,
   compare the stable operation, reason and result bytes, not run or current
   cut, then acknowledge once. A duplicate or expired acknowledgement does
   not touch a subsequent operation. The caller can still read its own exact
   historical result after the local slot closes; that record alone cannot
   authorize a write or clear an unresolved slot on a new route.

The caller's business record is not a second transaction log. It does not keep
tickets, apply effects, revive old quotes, select a receipt for another actor,
or by itself recover a missing local journal. The verified session owns
admission, feature readiness, packet dispatch, and read-only responses.
Previously closed receipts older than the server's retained exact result may
require authoritative resynchronization instead of another execution. If the
server no longer retains the result and the caller did not record it, this
example cannot reconstruct it. Its file exercise covers process restart with
the existing save-file flush and atomic create, not hardware power-loss
recovery or a general SDK storage contract.

The managed test runs against the existing A11 reservation, wallet and item
reducer and the real client slot journal, without Unity, Steam, or sockets.
Remaining before integration: real scoped Unity merchant/body evidence,
trusted feature negotiation and ingress, and a reviewed public contract.
Published APIs and message formats are unchanged.

## Keep legacy transactions separate

Legacy V2 `SubmitTransaction` calls create a new GUID by design: a second call
is a distinct command, not a resume. A missing reply means the outcome is
unknown; do not automatically resubmit. The legacy receipt cache and retained
checkpoint receipts do not bind the original mod and exact canonical request
needed by the typed protocol. An old cached receipt cannot resolve a typed
operation even if the opaque GUID is identical. Resume only the complete
typed handle through its verified route and existing intent writer.
