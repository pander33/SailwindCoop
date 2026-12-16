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
| Shipyard (`VesselRecord`) | `PortId, VesselId, ActiveYardVisitId, Generation` | `VesselRecord.ActiveYardVisitId` prevents two players from starting a `Refit` on the same vessel at once and increments `Generation`. Players can still refit different vessels simultaneously. |
| Receipt (`OperationReceiptRecord`) | `WorldId, PlayerId, ClientRequestGuid` | An idempotent response with `OperationId` and `DomainRevision` prevents duplicate charges and rewards. |

## Server-side economy handlers

1. **Wallets and treasury (`WalletSync`):** The server supports personal wallets by default. A crew can opt to use its shared treasury (`CrewTreasury`). A direct transfer (`MoneyTransfer` / `MoneyOffer`) moves funds from `PlayerId_A` to `PlayerId_B` in one WAL transaction. If the recipient is offline, the server rejects the transfer and leaves the sender's balance unchanged.
2. **Shops (`ShopSync`):** The client sends `PortId`, `MerchantKey`, `SlotKey` and `ClientRequestGuid`. The server checks that the item is still on the shelf and the buyer can afford it. It debits the buyer, marks the shelf slot as sold (broadcasting `ShopTaken` only to that port's bubble), allocates a new `ItemId` and sends `OperationReceipt` + `SpawnObject` to the bubble.
3. **Markets and remote price lookups (`MarketSync`):** At the start of each in-game day, the server updates demand, exchange rates and price events once for all ports. Subscribers to a port's bubble automatically receive its `EconomyState`/`EconomyDelta`. Opening the market book for a remote region requests data directly via **`MarketQuery` (`219`) → `MarketSnapshot` (`220`)** on `MarketChannel = 1` without loading the remote port's scenes.
4. **Bulk cargo (`CargoStorageUI` / `TradeSale` / `TradePurchase`):** For a batch sale, the server checks `ItemId[]` to confirm that every item is in the buyer's area or hands and none is in `Tombstone`. It credits the proceeds and moves the sold `ItemId` entries to `Tombstone` in one atomic WAL record.

**Carrier storage age.** Dedicated counts in-game midnights for each confirmed carrier deposit. Moving out of storage or into another carrier resets that item's days; repeated updates for the same deposit do not. Imported ages are preserved. Rewinding the world calendar does not refund days or count the same date again for an existing deposit, including after a checkpoint restart. New clients get the same age in live carrier views and their join save. Old clients can still join, but they continue to use their native local age display. Storage age is not a fee or a client-supplied wallet command.
5. **Missions and deliveries (`MissionSync`):** The server generates each port's mission board deterministically from `(WorldId, PortId, GameDay)` and stores it. On `MissionAccept`, it creates a `ContractId` and assigns individual mission crates (`ItemId`) that spawn at the dock in the bubble. On `MissionDeliver`, it checks `ContractId` + `ItemId`, consumes the cargo and awards payment and reputation exactly once, even if two crews at different ports simultaneously deliver crates based on the same prefab.
6. **Boat purchases and shipyard `Refit` (`ShipyardSync` / `ShipyardRefitSync`):** Buying a listed vessel briefly locks `(PortId, BerthKey)` and transfers ownership of `VesselId` to the crew. A simultaneous second purchase fails without charging the other buyer. Only the buyer's client previews shipyard parts, leaving `GameState.currentShipyard` available to other players. Confirming the order atomically debits the payment, writes the new layout to `VesselRecord` with `Generation + 1` and broadcasts `RefitState` to the active bubble.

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
