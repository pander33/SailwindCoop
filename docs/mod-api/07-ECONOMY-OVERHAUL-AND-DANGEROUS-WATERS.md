# Compatibility plan: Economy Overhaul and Dangerous Waters

**Status:** Design only. This plan covers exactly these two mods on Dedicated servers.
This is a plan, not an installed integration or a multiplayer test result. The
current-state statements below refer to SailwindCoop `develop` at `08cb34d`
(Dedicated protocol 143). Upstream versions are test targets, not compatibility claims.

| Target | Ready today | Release claim after this plan |
|---|---|---|
| Economy Overhaul 1.2.4 | SailwindCoop has an existing Economy Overhaul compatibility adapter. The published matrix covers 1.1.5, 1.2.0 and 1.2.2. With the optional authoritative cargo mode on, the current client blocks ordinary cargo trades when it detects Economy Overhaul. With it off (the default), the legacy adapter remains available; this is not a claim of 1.2.4 parity. | The pinned 1.2.4 provider supports the explicitly verified mechanics below, with the server owning the ledger. |
| Dangerous Waters 0.1.2 | No verified SailwindCoop adapter or Dedicated gameplay result for this target. The upstream listing describes standalone behavior, not SailwindCoop support. | The author ships a native integration and each declared feature passes its own Dedicated acceptance gate. Until then, list it as not tested. |

## Economy Overhaul 1.2.4

Sources: the author's [1.2.4 package](https://thunderstore.io/c/sailwind/p/DogEggz/EconomyOverhaul/v/1.2.4/)
and [source repository](https://github.com/DogEggz01/EconomyOverhaul), the
[SailwindCoop compatibility matrix](../../MOD_COMPATIBILITY.md), and the existing
[authoritative cargo service](../../WorldServer/Services/WorldServerHost.CargoTrade.cs)
and [catalog](../../WorldServer/Economy/CargoTradeCatalog.cs). See the current
[client-side cargo guard](../../Sync/Economy/AuthoritativeCargoTradePatches.cs)
and [legacy adapter](../../Sync/Compat/EconomyOverhaulCompat.cs). The GitHub default
branch is background material; match the exact package to a revision before treating
its source as a 1.2.4 reference.

### Authority and provider contract

- Keep `AuthoritativeCargoTrade` off by default. Keep the existing compatibility adapter
  intact for worlds that use it, and do not infer headless parity from market telemetry.
- Add an explicit operator-approved provider for Economy Overhaul. Pin the exact upstream
  version and source revision or artifact digest, Sailwind build, provider API/state schema,
  and normalized simulation settings and compiled catalog hashes. Never fetch or load the
  Unity mod on the server or trust a client-supplied catalog, price or ledger as canonical.
  Prefer an upstream-owned deterministic provider. An operator-supplied export may
  provide data but cannot replace executable rules for production, FX or events.
  Stop at shadow comparison if the rules and inputs cannot be reproduced. Never
  fall back to vanilla prices for a world with the Economy Overhaul provider pinned.
- On the server, quote and commit against the same authoritative stock, market revision,
  applicable currency and event state. Apply the debit or credit, stock and ownership
  changes, and receipt as one durable operation. The client presents quotes and projects
  confirmed state, not the other way around. The trade book and the confirmation UI
  must use the same provider revision; stale displays must refresh rather than silently
  accepting a different charge. Client-side market/event writers must not also commit
  changes when the provider is active.
- Use authoritative game time and an explicit ordering for production, trader activity,
  currency changes, demand events and contract expiry. Persist the state and receipt
  revisions needed to resume without resetting, repeating or skipping a market cycle.
- Pin provider identity when activating a world. Reject a missing or mismatched provider
  with a specific reason. Back up the world and operator config before activation or migration.
  Reverting the provider or switching off an activated ledger requires a pre-migration
  backup or an explicit offline migration. The existing reseed switch is not a parity migration.

### Delivery and acceptance

1. **Baseline and shadow.** Freeze fixtures from the exact 1.2.4 build on a disposable
   save. Replay the same seeds, game-time boundaries, orders and initial stock behind
   the existing behavior without writing authoritative state. Compare prices, rounding,
   quantities, currencies, event transitions and contract outputs. Mark each intentional
   difference; unexplained money or stock discrepancies block promotion.
2. **First vertical slice: one port, one good, buy and sell.** Use two clients and one
   shared stock ledger. Require both clients to see the same quotes, remaining stock and
   resulting balances. Commit only confirmed cargo at the correct office and use stable
   request IDs. After a lost reply, reconnect and ask for the original receipt instead
   of issuing the trade again. A repeated request must return the original result.
3. **Expand one subsystem at a time.** Add regional production, consumption and
   trader-driven supply; then markets with different currencies and exchange/rounding
   rules; then demand events and cargo contracts, including expiry and one-time settlement.
   Verify background trader transactions separately from visible trading vessels. Keep
   player offices, bulk/cart workflows, loans, fragile cargo and water damage outside the
   release claim unless they have their own acceptance results.
   Each subsystem must have deterministic fixtures, persistence coverage and live parity
   checks before being advertised.
4. **Regression and rollout.** Concurrent purchases of the last available unit result
   in one successful trade and no negative stock. Two players submitting the same cargo
   result in one credit. Expired quotes and stale revisions cannot mutate the ledger.
   Test restart after a committed transaction with a lost reply, stock and event
   rollover across restart, late join while the market changes, and rejected provider or
   config mismatch. Verify with two clients on a new world and then a copy of an existing
   world. Restore the backup and repeat the migration before widening rollout.

**Non-goals:** BetterTradeBook and Virtual Crew bulk workflows are separate integration
projects; retain their current authoritative-mode restrictions. Do not claim parity for
unverified loans/finance, unrelated ship systems, UI mods or Classic/Embedded topologies.
Keep provider-specific business rules outside the Coop core.

## Dangerous Waters 0.1.2

Source: the author's [0.1.2 listing and terms](https://thunderstore.io/c/sailwind/p/Dixiecapt/DangerousWaters/v/0.1.2/).
The author asks for permission before alterations and forbids repackaging or re-uploading.
All third-party behavior, assets, distribution and integration implementation stay with
the author. This plan does not request permission on anyone's behalf, contact the author,
modify their package, or copy third-party models, textures or code into SailwindCoop.
The Coop side can independently add or verify reusable APIs with neutral first-party fixtures.

### Delivery and acceptance

1. **First vertical slice: one inert world item.** Use a neutral placeholder in a
   disposable world to verify stable content/entity IDs, registration, matching prefab
   layout, server-owned purchase or placement, attach/detach interactions, motion
   presentation and persistence. Asset loading and user-facing behavior stay in the
   upstream mod. The adapter can initially cover one declared item category; it must
   not silently treat an absent upstream asset as a valid item.
2. **Persistent item and interaction state.** Put durable ownership, placement and
   state transitions in server-owned storage. Send intents, not client declarations of
   completed changes. Use revisioned state and operation receipts, a shared coordinate
   contract and stable entity IDs. On late join and restart, rebuild from a baseline
   before accepting intents. Reject duplicate/stale transitions without reapplying them.
3. **NPC/vessel lifecycle after item parity.** Keep encounter identity, lifecycle and
   durable state server-owned. Delegate physics to the current vessel simulation
   authority only. Replicate read-only state to other clients and use a baseline/epoch
   boundary on bubble join, split, merge and leader failover. Preserve a minimal
   persistent snapshot and restore or park by an explicit rule, never by creating a
   new encounter on each client.
4. **Live Dedicated acceptance.** Start with two clients and a disposable save; add a
   third for late joins or leader failover. With active state, cross bubble boundaries,
   disconnect the leader, reconnect, and restart the server. Require one authoritative
   entity and encounter ID, consistent state on late join, no duplicate spawn or
   interaction, and no movement snap from parallel simulation. Verify local-only visuals
   never mutate world state. Test absent/old mod, mismatched config or prefab fingerprint,
   unsupported feature and missing asset with precise messages and no writes.

### Compatibility markers and scope

- Persisted mod content requires matching `WorldCritical` registration: stable mod GUID,
  supported schema, shared config/prefab fingerprint, and an operator-approved activation.
  A local-only display may be `ClientOptional`, but must not activate world mechanics.
- Use separate capability markers for registered content, persistent vessel/item state and
  NPC lifecycle. Advertise a capability only after validation on both sides; a matching
  DLL version is not a substitute. Keep a single generic registration and route surface,
  not a pair of unique core packets or a separate physics stack for this mod.
- **Non-goals:** No upstream fork, bundled assets, optional ship refits, or claim of
  full gameplay parity after the first slice. Exact upstream mechanics and any optional
  dependencies are author-owned and eligible only after separate authorization and testing.

## Test both mods together only after standalone acceptance

The Economy Overhaul author [documents a Dangerous Waters interaction](https://github.com/DogEggz01/EconomyOverhaul#mod-compatibility):
loaned cargo taken by pirates should not accrue interest. Treat this as a separate
compatibility target, not proof of multiplayer support. Leave it disabled until both
integrations and the loan feature are verified. Test the exact pinned versions alone
and together on disposable saves. For the combined case, compare the documented
interest outcome against the standalone reference, including duplicate delivery of the
same cargo-loss event, reconnect and restart. Require one authoritative cargo-loss
record and one resulting ledger transition. Do not infer this outcome from a client
visual or NPC event alone.

## Definition of done

Record the Coop build, game build, upstream mod build, matching settings, provider or
capability versions, topology, save fixture and passing cases for each release claim.
Keep regressions and not-tested combinations visible in the compatibility matrix.
Update release notes only after the relevant Dedicated acceptance gates pass. List
results separately for Economy Overhaul only, Dangerous Waters only, and the two
mods together; none of those results implies either of the others.
