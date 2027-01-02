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
2. **Ordinary shelves (`ShopSync`):** The vanilla shop completes the purchase locally. The server mirrors the item and the shelf's remaining cooldown to the buyer and nearby peers. This notification neither reserves the shelf nor commits payment and item together. The old `VanillaShelfReservations` switch is retired, and the staged atomic shelf pilot is not enabled by the current world profile. Managed consumable offers have a separate server-authoritative checkout with a durable receipt.
3. **Markets and remote price lookups (`MarketSync`):** At the start of each in-game day, the server updates demand, exchange rates and price events once for all ports. Subscribers to a port's bubble automatically receive its `EconomyState`/`EconomyDelta`. Opening the market book for a remote region requests data directly via **`MarketQuery` (`219`) → `MarketSnapshot` (`220`)** on `MarketChannel = 1` without loading the remote port's scenes.
4. **Warehouse cargo (`EconomyUI`):** In the ordinary vanilla path, the client mirrors the resulting item, wallet and market changes separately. When the server advertises the warehouse stock check, the trade book stays read-only for a selected port until its server stock is applied to the live market. The economy authority publishes stock without a trade; a port it cannot load or publish stays read-only rather than trading against local defaults. The staged quote/confirm adapters (`AuthoritativeCargoTrade` and `VanillaWarehouseCheckout`) are not enabled by the current Dedicated world profile; adding their old config keys does not turn them on.

**Port cart ownership (upcoming update).** The server keeps an independent depositor identity for cargo in a port carrier, separate from the cargo's personal or crew ownership. Only that player's cart projection exposes the deposited item tree. Existing unambiguously player-owned contents migrate; unowned legacy contents remain available until withdrawn. A cart deposit removes previous copies from the other recipients of those items, even after they leave the immediate area. This is separate from carried/loose items in the shared world. See [CargoCarrierOwnership.cs](../../WorldServer/Storage/CargoCarrierOwnership.cs) and [the server guide](../../Server/README-SERVER.md#upcoming-development-changes).

**Carrier storage age.** Dedicated counts in-game midnights for each confirmed carrier deposit. Moving out of storage or into another carrier resets that item's days; repeated updates for the same deposit do not. Imported ages are preserved. Rewinding the world calendar does not refund days or count the same date again for an existing deposit, including after a checkpoint restart. New clients get the same age in live carrier views and their join save. Old clients can still join, but they continue to use their native local age display. Storage age is not a fee or a client-supplied wallet command.
5. **Missions and deliveries (`MissionSync`):** The server keeps a journal per crew. Supported vanilla freight hand-ins commit the matching crate, progress, payout and reputation together; see the scope and compatibility notes below.
6. **Boat purchases and shipyard (`ShipyardSync` / `ShipyardRefitSync`):** Buying a listed vessel briefly locks `(PortId, BerthKey)` and transfers ownership of `VesselId` to the crew. A simultaneous second purchase fails without charging the other buyer. Legacy shipyard checkout still applies native payment locally and then reports the resulting rig separately; it is not an atomic server transaction.
   The default purchase prices in `WorldServer/Data/vessels-catalog.json` are the Gold Lion prices shown by active vanilla Sailwind 1.0.3 sellers. Dedicated uses this server catalog rather than the price sent by a client. A world operator can set `priceGold` in `vessels-catalog.override.json` inside the world directory; for old house overrides, `minPriceGold` remains a floor when no explicit price is set. Restart the server after changing an override. A malicious or stale client price cannot change the debit. Existing recorded vessel purchase prices and completed transactions are not rewritten.

   The legacy Cutter key `252` remains reserved and recognized for old worlds, but in Sailwind 1.0.3 it is a storm, not a seller. Only enable new purchases at that key with an explicit world override (`allowNewPurchases: true`, `isPurchasable: true` and an operator-verified `priceGold`), and only when a compatible mod really provides that vessel there.

### Shipyard and hot springs checkout

Current Dedicated worlds use native client checkout for refits and hot springs, followed by synchronization. Neither is an atomic server payment in this profile. `AtomicNativeShipyard` and `NativeOnsenPurchases` are retired gameplay settings; putting them in `server.config.json` does not enable the staged adapters. The shipyard adapter remains a limited paint-and-repair implementation, not a player or operator feature.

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
- **Creating or restoring a world:** A fresh directory creates a starter world in the selected archipelago (`alankh`/`emerald`/`aestrin`). To restore a compatible Dedicated backup, use `--restore-backup` and a new destination. Starting a Dedicated process with a raw `slot*.save` or `--import-save` is refused; `--inspect-save` remains read-only.
- **Export World Pack** in F8 Settings ([WorldPackExporter.cs](../../Sync/Save/WorldPackExporter.cs)) creates a world pack for the supported Dedicated workflow described in the [server guide](../../Server/README-SERVER.md). A world hosted from the game is never copied back to its original solo save slot.

### Copying one owner back to Solo

This is a separate copy, not a World Pack: the world stays the original. Two explicit steps exist. The offline
`--export-transfer <new-file.json> --owner-copy <UUID>` ([PortableWorldTransferCli.Owner.cs](../../Server/Cli/PortableWorldTransferCli.Owner.cs))
reads a stopped world. The game client then projects that file into a **new** `OwnerCopy-*.save` next to BepInEx
([PortableTransferAuthoring.cs](../../Sync/Save/PortableTransferAuthoring.cs)). Neither step writes to a game slot, and nothing
is exported when a session stops. The second step supports the verified Sailwind 1.0.3 build and any Sailwind 1.0.6+
build whose save/rig IL, `SavedLength` mooring layout, and `level24` port/dock/hull scene match the verified native contract.
The client matches the hulls, ropes, docks, items and ports against the loaded scene, and checks the finished bytes
before publishing the file. Loading a generated 1.0.6+ save in a new slot has not been tried in the game yet.
Port supplies are copied exactly and prices follow from them. Local mission demand
is not copied: the scene creates it and draws it again every day.

| Data of the selected player | In the copy |
|---|---|
| Personal wallet including the reserve, regional reputation, needs, effects, last port | Exact |
| Position | Exact on shore. On a vessel it is converted from hull-local to world coordinates |
| Belt (five slots), own and unowned loose items, crates, amounts, health and extra values | Exact, with the same item ids |
| Vanilla missions with their cargo, owned houses | Exact |
| Owned vessels: pose, damage, water, oakum, sails, parts and hull colours | Exact on a vanilla hull |
| Dock ropes | On 1.0.6+, a supported rope requires a unique native dock and a verified length; unresolved links refuse the copy. Older verified builds copy pose only |
| Market stock | Copied when a verified vanilla snapshot exists, otherwise left out and named in the preview |
| Other players and crews, chart drawings, logs, weather, events, shelves, mod data | Left out. The file lists these domains and the counts of excluded vessels, items and links |

The copy is refused, with nothing published, for:

- a shared wallet or a crew with other members, a wallet that does not fit a vanilla save, reputation outside the four vanilla regions;
- an unfinished import, active contracts, modded missions, incomplete mission cargo, open dice stakes;
- an owned vessel or item without a vanilla equivalent, borrowed or inconsistent belt items, a set anchor;
- a world that is running, changed since the checkpoint or not verifiable, a wrong player, an occupied destination or a destination inside the world.

Future 1.0.x builds qualify automatically when their save/rig IL, `SavedLength` mooring layout, and semantic `level24` port/dock/hull checks match the verified contract; live acceptance still requires loading a produced save in an isolated copy of the game.

## Crash recovery acceptance tests

| Failure point | Expected state after restart |
|---|---|
| Crash before WAL `Flush(true)` | Wallet balance, shelf stock, inventory and contracts remain unchanged. The server processes a retry as a fresh request. |
| Crash immediately after WAL `Flush(true)` but before sending `OperationReceipt` | The server replays the operation once at startup. On reconnect, the client sends the same `ClientRequestGuid` and receives the stored receipt. |
| Power loss while writing `generations/000043/` | Directory `000043` fails `manifest` validation and is discarded. The server starts from `current.manifest` (`000042`) and replays the entire WAL. |
| Bubble leader client exits with `Alt+F4` | Another player takes over the live bubble within `<= 1.5 s` using `BubbleCheckpoint`. If no players remain, the vessel enters `Parked` and loses at most one checkpoint interval of travel (`<= 1.5 s`). All trade and item transactions survive. |
| Power loss corrupts the tail of `000001.journal` | The scanner truncates the incomplete final record with an invalid `CRC32` and preserves all previously confirmed operations. |
