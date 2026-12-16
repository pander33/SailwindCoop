# Economy Overhaul: NPC traders in co-op

Use matching Sailwind 1.0.2 and unmodified Economy Overhaul 1.2.4 installations.
Enable **Visible Traders** in EO on each client that should render the ships.
No additional save, API plug-in or third-party DLL change is required.

* **Classic**: the host advances native routes. Negotiated guests receive the
  global NPC list, not just hulls visible in the host's camera. Each client
  uses EO's own local hull selection, visibility settings, pool and berth logic.
  A late join gets the current host view and periodic refreshes.
* **Dedicated / Embedded with native dynamic markets**: the elected client
  supplies an observation of EO's simulation. The server validates the writer,
  lease, sequence, market revision, port coverage and traffic clock. A single
  accepted observation updates the market checkpoint and routes. Handover
  requires the same EO settings, a new writer lease and restored local stock
  and clocks. If that simulator reloads its world while still connected, the
  server revokes the previous lease and sends a fresh paired baseline before
  it can advance again. Without a compatible simulator, the last accepted state remains
  available; the headless server does not run EO itself.
* **Static price-grid servers** do not negotiate this dynamic adapter. Older
  peers without route synchronization may still see the previous limited
  nearby visual stream. Do not downgrade a world with paired route checkpoints
  without a backup and compatible restore plan.

The shared data includes regular NPC legs, freight, port reports, last departures,
trade-book pointers, demand knowledge and traffic time. Private discoveries
are not sent as the player's trade book. Player-owned office ships are not
replicated as NPC traders. The guest runs EO's visual clock without running
native fleet arrivals or settlements. Animation, camera range and berth choice
can differ across clients. This is checkpoint recovery, not an individual
transaction log for every native arrival.

For acceptance, compare a nearby ship on two clients and move one client to
another region, away from the host. Check the same route after rejoining,
then transfer authority while the next authority's port is still loading.
After a checkpoint restart verify the destination, stock and pending demand
together. Automated fixtures cover protocol, restart and authority rules;
they cannot establish visual parity in running Unity clients.
