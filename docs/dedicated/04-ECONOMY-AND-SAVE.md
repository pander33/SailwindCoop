# 04. Economy, shipyard, write-ahead log and saves

[Project map](README.md) · [Session](01-SESSION.md) · [Players and items](03-PLAYERS-AND-ITEMS.md) · [Mods](05-COMPATIBILITY.md)

## Unity-independent server model

The economy, missions, shipyard, profiles and saves all run on a standalone `.NET` server **without `UnityEngine`, `SaveLoadManager.DoSaveGame` or any swaps of global singletons** (`PlayerGold`, `PlayerMissions`, `GameState.currentShipyard`). The client only intercepts player actions and displays the tables the server returns for its `PlayerId` / `CrewId` / `PortId` / `VesselId` in Sailwind's local UI. While connected to a server, the local `coop_profile.dat` is not authoritative and does not overwrite the server profile.

| Server entity | Persistent key | State owned by the entity |
|---|---|---|
| Player (`PlayerRecord`) | `WorldId, PlayerId` | Personal balances `Currencies[4]`, selected currency, reputation `Reputation[]`, needs, belt `Belt[5]`, known prices, receipt log and last supporting surface |
| Crew and fleet (`CrewRecord`, `VesselRecord`) | `CrewId, VesselId` | Shared crew treasury, access control list, active crew contracts (up to 5 in the UI), vessel ownership and vessel `Generation` |
| Port, shop and berths (`PortMarketRecord`, `ShopShelfState`, `BoatListingRecord`) | `PortId, MerchantKey, SlotKey / BerthKey` | Port-wide supply and demand (`Goods`), individual merchants' shelf stock (`Shelves`), boats for sale (`BoatListings`) and port revision `PortRevision` |
| Contract (`ContractRecord`) | `ContractId, ItemId[]` | Origin, destination, cargo type, reward, deadline, payout account (personal wallet or crew treasury) and the exact `ItemId` of each assigned crate |
| Experimental shipyard checkout | `WorldEpoch, PlayerId, SessionId, VesselId, Generation, QuoteId` | Only a committed checkout advances `Generation`; another quote from the old generation cannot debit a wallet. |
| Receipt (`OperationReceiptRecord`) | `WorldId, PlayerId, ClientRequestGuid` | An idempotent response with `OperationId` and `DomainRevision` prevents duplicate charges and rewards. |

## Server-side economy handlers

1. **Wallets and treasury (`WalletSync`):** The server supports personal wallets by default. A crew can opt to use its shared treasury (`CrewTreasury`). A direct transfer (`MoneyTransfer` / `MoneyOffer`) moves funds from `PlayerId_A` to `PlayerId_B` in one WAL transaction. If the recipient is offline, the server rejects the transfer and leaves the sender's balance unchanged.
2. **Ordinary shelves (`ShopSync`):** The vanilla shop completes the purchase locally. The server mirrors the item and the shelf's remaining cooldown to the buyer and nearby peers. The default cooldown notification neither reserves the shelf nor commits payment and item together. The optional `VanillaShelfReservations` setting gives each supported physical slot one buyer at a time; it does not make the native payment, item, and cooldown one durable transaction. Managed consumable offers have a separate server-authoritative checkout with a durable receipt.
3. **Markets and remote price lookups (`MarketSync`):** At the start of each in-game day, the server updates demand, exchange rates and price events once for all ports. Subscribers to a port's bubble automatically receive its `EconomyState`/`EconomyDelta`. Opening the market book for a remote region requests data directly via **`MarketQuery` (`219`) → `MarketSnapshot` (`220`)** on `MarketChannel = 1` without loading the remote port's scenes.
4. **Warehouse cargo (`EconomyUI`):** In the ordinary vanilla path, the client mirrors the resulting item, wallet and market changes separately. When the server advertises the warehouse stock check, the trade book stays read-only for a selected port until its server stock is applied to the live market. The economy authority publishes stock without a trade; a port it cannot load or publish stays read-only rather than trading against local defaults. Older servers keep their existing behavior. Two optional modes use quote/confirm routes with a durable checkout: the existing pinned catalog (`AuthoritativeCargoTrade`) and the vanilla 1.0.2 warehouse book (`VanillaWarehouseCheckout`). The latter uses confirmed live market stock and rates and handles one eligible cargo item at a time.

**Carrier storage age.** Dedicated counts in-game midnights for each confirmed carrier deposit. Moving out of storage or into another carrier resets that item's days; repeated updates for the same deposit do not. Imported ages are preserved. Rewinding the world calendar does not refund days or count the same date again for an existing deposit, including after a checkpoint restart. New clients get the same age in live carrier views and their join save. Old clients can still join, but they continue to use their native local age display. Storage age is not a fee or a client-supplied wallet command.
5. **Missions and deliveries (`MissionSync`):** The server keeps a journal per crew. Supported vanilla freight hand-ins commit the matching crate, progress, payout and reputation together; see the scope and compatibility notes below.
6. **Boat purchases and shipyard (`ShipyardSync` / `ShipyardRefitSync`):** Buying a listed vessel briefly locks `(PortId, BerthKey)` and transfers ownership of `VesselId` to the crew. A simultaneous second purchase fails without charging the other buyer. Legacy shipyard checkout still applies native payment locally and then reports the resulting rig separately; it is not an atomic server transaction.
   The default purchase prices in `WorldServer/Data/vessels-catalog.json` are the Gold Lion prices shown by active vanilla Sailwind 1.0.3 sellers. Dedicated uses this server catalog rather than the price sent by a client. A world operator can set `priceGold` in `vessels-catalog.override.json` inside the world directory; for old house overrides, `minPriceGold` remains a floor when no explicit price is set. Restart the server after changing an override. A malicious or stale client price cannot change the debit. Existing recorded vessel purchase prices and completed transactions are not rewritten.

   The legacy Cutter key `252` remains reserved and recognized for old worlds, but in Sailwind 1.0.3 it is a storm, not a seller. Only enable new purchases at that key with an explicit world override (`allowNewPurchases: true`, `isPurchasable: true` and an operator-verified `priceGold`), and only when a compatible mod really provides that vessel there.

### Experimental vanilla shipyard checkout (Sailwind 1.0.4)

`"AtomicNativeShipyard": true` opts this Dedicated world into a **limited** checkout. Leave it off on public worlds until a two-client test passes. All clients in an opted-in world need the matching Co-op build and the verified vanilla Sailwind 1.0.4 scene and assembly. Shipyard Expansion, alternate economy rules, custom ports and unsurveyed hulls are not covered. Classic/LAN is unchanged.

- Supported: hull paint and repair for Dhow, Sanbuq, Cog, Brig, Junk and Kakham. Sail work, parts changes and hull cleaning are refused before charging. A strict world does not fall back to locally paid orders.
- At a surveyed shipyard port, press **Confirm** to request a server price. Press **Confirm** again before the 15-second quote expires. The server uses native fee and per-line rounding, its own regional exchange rate, and the canonical hull rather than a client total. Each editor visit admits one paid order; exit and re-enter to make another.
- Two players can preview independently. Only the first successful confirmation advances the vessel generation; a stale, expired or unapproved order does not debit funds. A confirmed order writes one wallet and vessel change and a receipt to the journal. Reopening or reconnecting receives the committed world, while unanswered quotes do not survive restart.
- Before enabling, verify paint and repair together with two crew members: quote at the same time, accept one, then confirm the other. Compare the joint/personal balance, paint and damage on both clients after reconnect and after a test-server restart. Verify an unsupported sail order never charges. This path has not yet been verified in live Unity.
- A painted factory hull without a saved sail layout still cannot be exported to a portable single-player save. Dedicated checkpoints and reconnects retain the paint and repair.
- Keep a full stopped-world backup before trying the mode. Do not start an older server on the experimental journal: it cannot read the newly tagged transaction and stops replay rather than dropping the operation.

## WAL binary format (`operations/*.journal`)

The `.NET` server processes all durable operations through a single-threaded domain dispatcher. This includes transfers, purchases, sales, crafting, chopping, mission deliveries, boat purchases and refits, and creation or deletion of `ItemId` entries. The dispatcher writes each operation to the write-ahead log (WAL) before applying it in memory:

```text
Requested ──▶ Validated & Reserved ──▶ Flush WAL (0x53574F50 + CRC32) ──▶ Apply In-Memory ──▶ Receipt & Broadcast
                  │ Error: reject without changes │ Power loss after flush: replay idempotently at startup
```

Each record in `operations/<segment:D6>.journal` uses the following little-endian layout, read with `BinaryReader`:

| Offset / field | Type | Size | Purpose |
|---|---|---|---|
| `Magic` | `uint32` | 4 B | Signature `0x53574F50` (`"SWOP"`) that identifies record boundaries during a scan |
| `PayloadLen` | `uint32` | 4 B | Total payload length, from `OperationId` through the end of `Receipt` |
| `Crc32` | `uint32` | 4 B | `CRC-32` checksum over `PayloadLen` bytes of payload |
| `OperationId` | `uint64` | 8 B | Strictly increasing global operation number (`1, 2, 3, ...`) |
| `OpKind` | `ushort` | 2 B | Operation code (`WalOpKind` `1..18` in [WorldModels.cs](../../WorldServer/Storage/WorldModels.cs): `WalletTransfer=1`, `ShopBuy=2`, `TradeSale=3`, `TradePurchase=4`, `MissionAccept=5`, `MissionDeliver=6`, `CompoundItemOp=7`, `BoatPurchase=8`, `ShipyardRefit=9`, `DiceSettle=10`, `ItemCreate=11`, `ItemPick=12`, `ItemPlace=13`, `ItemDelete=14`, `WorldAdmin=15`, `MissionAbandon=16`, `PlayerCreate=17`, `ModStateTransaction=18`) |
| `PlayerId` | `byte[16]` | 16 B | Persistent `Guid` of the player who initiated the operation |
| `ClientRequestGuid` | `byte[16]` | 16 B | Idempotency key for deduplicating client retries |
| `UtcMs` | `int64` | 8 B | Server timestamp (`UnixTimeMilliseconds`) |
| `FactsLen` + `Facts` | `uint32` + `byte[]` | Variable | Deterministic results: final balances, assigned `ItemId` values, `ContractId` and `Generation` changes. Replay never reruns the random number generator. |
| `ReceiptLen` + `Receipt` | `uint32` + `byte[]` | Variable | Serialized `OperationReceipt` ready to resend to the client immediately |

- **Disk durability and flushing:** The server opens the journal with `FileOptions.WriteThrough` and calls `FileStream.Flush(flushToDisk: true)` after each batch or operation (`FlushFileBuffers` on Windows / `fsync` on Linux).
- **Power loss recovery:** At startup, the server loads the most recent valid checkpoint generation, then scans the WAL using `Magic` and `Crc32`. If the final record is incomplete or fails its `CRC32` check, the server truncates the segment at the last valid record boundary. It then replays all valid records with `OperationId > manifest.LastOperationId` idempotently into memory.
- **Receipt retention (`ReceiptCache`):** The server indexes receipts by `(PlayerId, ClientRequestGuid)` both in memory and in the checkpoint, retaining at least the last `16 384` operations / `24` hours. Even after a restart, a delayed retry returns the original receipt without charging the client again.

### Vanilla freight settlement

An updated Dedicated server and compatible clients can settle ordinary unstaged freight from the same crew, including when the area leader hands in the crate. A crew member asks the leader to confirm the scene item without removing it; the leader can also submit a hand-in observed at the native receiving trigger. The server verifies the item and crew journal and writes one durable change for the crate, mission progress, payout and reputation before reporting success. The existing hand-in path when the area leader is in another crew remains available.

The unmodified Lagoon ports use Emerald currency and reputation, as in Sailwind 1.0.2. Compatible clients acknowledge the resulting reputation generation in their periodic character reports; an older report can update needs but cannot replace the awarded reputation. The submitter receives a live mission log update even when the payout goes into the crew treasury or is zero. These cosmetic log notices are not replayed after a disconnect or crash; the server ledger still recovers the committed delivery.

At unmodified Gold Rock City on Sailwind 1.0.2, the server can reject a hand-in when a known position places the crate clearly away. The leader route gives a late position update a single opportunity to arrive. This is a departure check, not an exact collision test. Other ports and layouts rely on the client scene trigger and server checks of the item and journal. If the server cannot verify a mission endpoint (for example an operator override), the leader-only prepared route rejects the delivery rather than calculating an unverified reward.

Old clients, explicitly public mission cargo from a native import with a known mission slot, postal or staged deliveries, and modded missions retain their existing paths where applicable. A missing item identity or journal is not permission to hand in an unbound crate. On compatible clients, a recently released crate can also be handed in after the area leader actually observes that item at the native receiving trigger. The server rechecks the recorded release, custody, and the current journal before settling. Old releases and cargo moved into a container or another player's hand do not qualify.

For new vanilla missions accepted through a leader from the same crew, the server records the identity of the mission and each registered crate. After a partial delivery, cancellation retires only the remaining bound crates and applies the reputation penalty in one record. Wait for the crate spawn to finish, and leave the remaining crates loose on shore or on a deck. Legacy or imported missions without a known binding retain their previous behavior; the server does not guess which old crates belong to them.

## Server root and `world/` layout, rotation and `WorldPackExporter`

```text
<AppContext.BaseDirectory>/         # Dedicated server root (alongside SailwindCoop.Server)
  server.config.json                # Port, WorldDirectory, StartRegion, Passcode and plugin options
  logs/
    server.log                      # Current run
    server.prev.log                 # Previous run
    server.status.json              # Periodic atomic JSON snapshot for the panel (--status-file)
  server_plugins/                   # Optional .NET 10 ISailwindServerPlugin DLLs (if EnableServerPlugins=true)
  world/                            # "WorldDirectory" path (or --world /world in Docker, with config inside)
    world.lock                      # Exclusive write lock with FileShare.Read (PID + UTC timestamp)
    template.save                   # Immutable base slot / imported .save (or SW_NEUTRAL_TEMPLATE_V1) + SHA-256
    current.manifest                # Atomic pointer to the current generation (via AtomicSaveFile)
    previous.manifest               # Backup pointer to the previous fully validated generation
    generations/
      000042/
        world-state.bin             # WorldId, SchemaVersion, clock, VesselRecord[], ItemRecord[], Sidecars
        profiles.bin                # PlayerRecord[], CrewRecord[], active ReceiptCache entries
        markets.bin                 # PortMarketRecord[], BoatListings, ShopShelfState[]
        sidecars/
          sidecars.pack             # Combined binary sidecar modules (compat:* and modapi:v1)
          <sanitized_key>.bin       # Individual sidecar key dumps for diagnostics and backups
        manifest.json               # WorldId, SchemaVersion, ServerTick, LastOperationId, file SHA-256 hashes
    operations/
      000001.journal                # WAL segments (rotate at 16 MB)
```

- **Checkpointing without gameplay pauses and continuous rotation ([CheckpointWriter.cs](../../WorldServer/Storage/CheckpointWriter.cs), [WalJournal.cs](../../WorldServer/Storage/WalJournal.cs)):** Every `CheckpointIntervalSeconds` (`60 s` by default), `CheckpointWriter.WriteCheckpoint` synchronously writes the next generation on the main server loop with `FileOptions.WriteThrough` + `Flush(true)` without pausing players in bubbles. It then switches `current.manifest` atomically ([AtomicSaveFile.cs](../../Sync/Save/AtomicSaveFile.cs)). Next, `PruneOldGenerations(CheckpointKeepGenerations = 10)` retains the generations protected by manifests (`current`/`previous` + `.bak`) and at least the latest `3` generations (default: `10`). `WalJournal.PruneCoveredSegments` removes closed `operations/*.journal` segments below the lowest retained `LastOperationId`.
- **Importing or creating a world:** On the first startup without checkpoints, the standalone `.NET` MS-NRBF parser [VanillaSaveImporter.cs](../../WorldServer/Storage/VanillaSaveImporter.cs) imports a `slot*.save` supplied via `--import-save` or `"ImportSave"`, or placed beside the configuration file or in the world directory. It uses neither `UnityEngine` nor `BinaryFormatter.Deserialize`. If no save is available, `WorldDatabase.CreateStarterWorld` creates a starter world in the selected archipelago (`alankh`/`emerald`/`aestrin`).
- **The `WorldPackExporter` bridge ([WorldPackExporter.cs](../../Sync/Save/WorldPackExporter.cs)), `Host multi-ship world` and `Sync world to save`:**
  1. **Export World Pack** in the F8 settings (`CoopMenuUI.Settings.cs`) takes the current `SaveContainer`, creates a neutral `template.save` and exports a world directory ready to transfer to a `Dedicated` VPS.
  2. Starting **`Host Bubble World (Multi-Ship)`** (`EmbeddedHostController`) expands the active `slot0..5.save` into `embedded-worlds/slot-<N>/` on the fly without reloading the host's scene. **`Sync world to save`** (under `Esc -> Co-op` and in F8 as `Sync World to Save`) copies the accumulated vessel and cargo state from `WorldDatabase` back to the original `slot<N>.save`.

## Crash recovery acceptance tests

| Failure point | Expected state after restart |
|---|---|
| Crash before WAL `Flush(true)` | Wallet balance, shelf stock, inventory and contracts remain unchanged. The server processes a retry as a fresh request. |
| Crash immediately after WAL `Flush(true)` but before sending `OperationReceipt` | The server replays the operation once at startup. On reconnect, the client sends the same `ClientRequestGuid` and receives the stored receipt. |
| Power loss while writing `generations/000043/` | Directory `000043` fails `manifest` validation and is discarded. The server starts from `current.manifest` (`000042`) and replays the entire WAL. |
| Bubble leader client exits with `Alt+F4` | Another player takes over the live bubble within `<= 1.5 s` using `BubbleCheckpoint`. If no players remain, the vessel enters `Parked` and loses at most one checkpoint interval of travel (`<= 1.5 s`). All trade and item transactions survive. |
| Power loss corrupts the tail of `000001.journal` | The scanner truncates the incomplete final record with an invalid `CRC32` and preserves all previously confirmed operations. |
