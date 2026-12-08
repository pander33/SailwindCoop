using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Single-writer WAL-backed transactional engine for wallets, shops, markets, missions,
    /// boat purchases, shipyard refits, and compound item conversions.
    /// Zero Unity dependencies.
    /// </summary>
    public sealed class EconomyEngine
    {
        private readonly object _txLock = new object();
        private readonly WorldDatabase _db;
        private readonly WalJournal _wal;
        private readonly ReceiptCache _receipts;
        internal ServerPluginHost PluginHooks;

        internal object TxSyncRoot => _txLock;

        public EconomyEngine(WorldDatabase db, WalJournal wal, ReceiptCache receipts)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _wal = wal ?? throw new ArgumentNullException(nameof(wal));
            _receipts = receipts ?? throw new ArgumentNullException(nameof(receipts));
        }

        public MarketSnapshotMsg QueryMarket(MarketQueryMsg query)
        {
            if (query == null) throw new ArgumentNullException(nameof(query));
            lock (_txLock)
            {
                if (!_db.Markets.TryGetValue(query.PortId, out PortMarketRecord port))
                {
                    return new MarketSnapshotMsg
                    {
                        RequestId = query.RequestId,
                        PortId = query.PortId,
                        PortRevision = 0u,
                        Goods = Array.Empty<MarketGoodsDto>(),
                        CurrencyRates = new CurrencyRatesDto
                        {
                            Rates = (double[])_db.CurrencyRates.Rates.Clone(),
                            FxDay = _db.CurrencyRates.FxDay,
                        },
                        Events = Array.Empty<ActiveEventsDto>(),
                    };
                }

                var events = new List<ActiveEventsDto>();
                for (int i = 0; i < _db.ActiveEvents.Count; i++)
                {
                    if (_db.ActiveEvents[i].PortId == port.PortId)
                        events.Add(_db.ActiveEvents[i]);
                }

                return new MarketSnapshotMsg
                {
                    RequestId = query.RequestId,
                    PortId = port.PortId,
                    PortRevision = port.PortRevision,
                    Goods = port.Goods.ToArray(),
                    CurrencyRates = new CurrencyRatesDto
                    {
                        Rates = (double[])_db.CurrencyRates.Rates.Clone(),
                        FxDay = _db.CurrencyRates.FxDay,
                    },
                    Events = events.ToArray(),
                };
            }
        }

        public OperationReceiptMsg TransferWallet(
            Guid fromPlayerId,
            Guid toPlayerId,
            Guid requestGuid,
            int currencyIndex,
            int amount,
            long nowUtcMs)
        {
            lock (_txLock)
            {
                if (TryGetCachedReceipt(fromPlayerId, requestGuid, nowUtcMs, out OperationReceiptMsg cached))
                    return cached;

                if (currencyIndex < 0 || currencyIndex >= 4 || amount <= 0 || fromPlayerId == toPlayerId)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Invalid transfer arguments.");

                if (!_db.Players.TryGetValue(fromPlayerId, out PlayerRecord sender) ||
                    !_db.Players.TryGetValue(toPlayerId, out PlayerRecord receiver) ||
                    !receiver.IsOnline)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Recipient unavailable.");

                if (sender.Currencies[currencyIndex] < amount)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Insufficient funds.");
                if ((long)receiver.Currencies[currencyIndex] + amount > int.MaxValue)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Recipient currency overflow.");

                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.WalletTransfer,
                        PlayerId = fromPlayerId,
                        ActorNetId = sender.CurrentNetId,
                        TotalCostOrDelta = amount,
                        CurrencyIndex = currencyIndex,
                    });
                    if (verdict.IsDenied)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, verdict.Reason);
                }

                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)1);
                    bw.Write(fromPlayerId.ToByteArray());
                    bw.Write(toPlayerId.ToByteArray());
                    bw.Write(currencyIndex);
                    bw.Write(amount);
                });

                byte[] resultPayload = EncodeFacts(bw =>
                {
                    bw.Write(sender.Currencies[currencyIndex] - amount);
                    bw.Write(receiver.Currencies[currencyIndex] + amount);
                });

                OperationReceiptMsg receipt = CommitAndReceipt(
                    WalOpKind.WalletTransfer,
                    fromPlayerId,
                    requestGuid,
                    nowUtcMs,
                    facts,
                    resultPayload,
                    opId => ApplyWalletTransfer(fromPlayerId, toPlayerId, currencyIndex, amount, opId));
                NotifyCommittedEconomyOp(receipt, WalOpKind.WalletTransfer, fromPlayerId, -1, amount, currencyIndex, 0, 0, nowUtcMs);
                return receipt;
            }
        }

        public OperationReceiptMsg BuyShopItem(
            Guid buyerPlayerId,
            Guid requestGuid,
            int portId,
            string merchantKey,
            int slotKey,
            long nowUtcMs,
            out uint allocatedItemId)
        {
            allocatedItemId = 0u;
            lock (_txLock)
            {
                if (TryGetCachedReceipt(buyerPlayerId, requestGuid, nowUtcMs, out OperationReceiptMsg cached))
                {
                    if (cached.Status != (byte)OperationReceiptStatus.Rejected && cached.ResultPayload.Length >= 4)
                        allocatedItemId = BitConverter.ToUInt32(cached.ResultPayload, 0);
                    return cached;
                }

                if (!_db.Players.TryGetValue(buyerPlayerId, out PlayerRecord buyer))
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Unknown player.");

                if (!_db.Markets.TryGetValue(portId, out PortMarketRecord port))
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Unknown port.");

                ShopShelfState shelf = FindShelf(port, merchantKey, slotKey);
                if (shelf == null)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Shelf not found.");
                if (shelf.Sold)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Shelf already sold.");

                if (shelf.CurrencyIndex < 0 || shelf.CurrencyIndex >= 4)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Invalid shelf currency.");
                if (buyer.Currencies[shelf.CurrencyIndex] < shelf.Price)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Insufficient funds.");

                uint newItemId = PeekNextItemId();
                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.ShopBuy,
                        PlayerId = buyerPlayerId,
                        ActorNetId = buyer.CurrentNetId,
                        PortId = portId,
                        TotalCostOrDelta = -shelf.Price,
                        CurrencyIndex = shelf.CurrencyIndex,
                        TargetItemId = newItemId,
                    });
                    if (verdict.IsDenied)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, verdict.Reason);
                }
                allocatedItemId = newItemId;

                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)2);
                    bw.Write(buyerPlayerId.ToByteArray());
                    bw.Write(portId);
                    bw.Write(merchantKey ?? "");
                    bw.Write(slotKey);
                    bw.Write(shelf.Price);
                    bw.Write(shelf.CurrencyIndex);
                    bw.Write(newItemId);
                    bw.Write(shelf.PrefabIndex);
                    bw.Write(shelf.SpawnPos.x);
                    bw.Write(shelf.SpawnPos.y);
                    bw.Write(shelf.SpawnPos.z);
                });

                byte[] payload = EncodeFacts(bw =>
                {
                    bw.Write(newItemId);
                    bw.Write(shelf.PrefabIndex);
                    bw.Write(buyer.Currencies[shelf.CurrencyIndex] - shelf.Price);
                    bw.Write(port.PortRevision + 1u);
                });

                int shelfPrice = shelf.Price;
                int shelfCurrency = shelf.CurrencyIndex;
                OperationReceiptMsg receipt = CommitAndReceipt(
                    WalOpKind.ShopBuy,
                    buyerPlayerId,
                    requestGuid,
                    nowUtcMs,
                    facts,
                    payload,
                    opId => ApplyShopBuy(buyerPlayerId, portId, merchantKey ?? "", slotKey, shelfPrice, shelfCurrency, newItemId, shelf.PrefabIndex, shelf.SpawnPos, opId));
                NotifyCommittedEconomyOp(receipt, WalOpKind.ShopBuy, buyerPlayerId, portId, -shelfPrice, shelfCurrency, 1, 0, nowUtcMs);
                return receipt;
            }
        }

        public OperationReceiptMsg PurchaseBoat(
            Guid buyerPlayerId,
            Guid requestGuid,
            int portId,
            int berthKey,
            long nowUtcMs,
            out ushort allocatedBoatIndex,
            out Guid vesselId)
        {
            allocatedBoatIndex = 0;
            vesselId = Guid.Empty;

            lock (_txLock)
            {
                if (TryGetCachedReceipt(buyerPlayerId, requestGuid, nowUtcMs, out OperationReceiptMsg cached))
                {
                    if (cached.Status != (byte)OperationReceiptStatus.Rejected && cached.ResultPayload.Length >= 18)
                    {
                        byte[] gb = new byte[16];
                        Buffer.BlockCopy(cached.ResultPayload, 0, gb, 0, 16);
                        vesselId = new Guid(gb);
                        allocatedBoatIndex = BitConverter.ToUInt16(cached.ResultPayload, 16);
                    }
                    return cached;
                }

                if (!_db.Players.TryGetValue(buyerPlayerId, out PlayerRecord buyer))
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Unknown player.");

                if (!_db.Markets.TryGetValue(portId, out PortMarketRecord port))
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Unknown port.");

                BoatListingRecord listing = FindBoatListing(port, berthKey);
                if (listing == null)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Boat berth not found.");
                if (listing.Purchased)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Boat already purchased.");
                if (listing.CurrencyIndex < 0 || listing.CurrencyIndex >= 4)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Invalid listing currency.");
                if (buyer.Currencies[listing.CurrencyIndex] < listing.Price)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Insufficient funds.");

                ushort boatIdx = PeekNextBoatIndex();
                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.BoatPurchase,
                        PlayerId = buyerPlayerId,
                        ActorNetId = buyer.CurrentNetId,
                        PortId = portId,
                        TotalCostOrDelta = -listing.Price,
                        CurrencyIndex = listing.CurrencyIndex,
                        TargetBoatIndex = boatIdx,
                    });
                    if (verdict.IsDenied)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, verdict.Reason);
                }
                allocatedBoatIndex = boatIdx;
                vesselId = listing.VesselId != Guid.Empty ? listing.VesselId : Guid.NewGuid();
                Guid targetVesselId = vesselId;

                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)3);
                    bw.Write(buyerPlayerId.ToByteArray());
                    bw.Write(portId);
                    bw.Write(berthKey);
                    bw.Write(targetVesselId.ToByteArray());
                    bw.Write(boatIdx);
                    bw.Write(listing.PrefabIndex);
                    bw.Write(listing.Price);
                    bw.Write(listing.CurrencyIndex);
                    bw.Write(listing.DockPos.x);
                    bw.Write(listing.DockPos.y);
                    bw.Write(listing.DockPos.z);
                });

                byte[] payload = EncodeFacts(bw =>
                {
                    bw.Write(targetVesselId.ToByteArray());
                    bw.Write(boatIdx);
                    bw.Write(buyer.Currencies[listing.CurrencyIndex] - listing.Price);
                });

                int listPrice = listing.Price;
                int listCurrency = listing.CurrencyIndex;
                OperationReceiptMsg receipt = CommitAndReceipt(
                    WalOpKind.BoatPurchase,
                    buyerPlayerId,
                    requestGuid,
                    nowUtcMs,
                    facts,
                    payload,
                    opId => ApplyBoatPurchase(buyerPlayerId, portId, berthKey, targetVesselId, boatIdx, listing.PrefabIndex, listPrice, listCurrency, listing.DockPos, opId));
                NotifyCommittedEconomyOp(receipt, WalOpKind.BoatPurchase, buyerPlayerId, portId, -listPrice, listCurrency, 1, boatIdx, nowUtcMs);
                return receipt;
            }
        }

        public OperationReceiptMsg RefitVessel(
            Guid playerId,
            Guid requestGuid,
            Guid vesselId,
            Guid yardVisitId,
            int cost,
            int currencyIndex,
            int[] newParts,
            int[] newColors,
            long nowUtcMs,
            out uint newGeneration)
        {
            newGeneration = 0u;
            lock (_txLock)
            {
                if (TryGetCachedReceipt(playerId, requestGuid, nowUtcMs, out OperationReceiptMsg cached))
                {
                    if (cached.Status != (byte)OperationReceiptStatus.Rejected && cached.ResultPayload.Length >= 4)
                        newGeneration = BitConverter.ToUInt32(cached.ResultPayload, 0);
                    return cached;
                }

                if (!_db.Players.TryGetValue(playerId, out PlayerRecord player) ||
                    !_db.Vessels.TryGetValue(vesselId, out VesselRecord vessel))
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Unknown player or vessel.");

                if (vessel.ActiveYardVisitId != Guid.Empty && vessel.ActiveYardVisitId != yardVisitId)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Vessel is currently being refitted.");

                if (cost < 0 || currencyIndex < 0 || currencyIndex >= 4 || player.Currencies[currencyIndex] < cost)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Insufficient funds.");

                int[] parts = newParts ?? Array.Empty<int>();
                int[] colors = newColors ?? Array.Empty<int>();
                newGeneration = vessel.Generation + 1u;
                uint gen = newGeneration;

                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.ShipyardRefit,
                        PlayerId = playerId,
                        ActorNetId = player.CurrentNetId,
                        TotalCostOrDelta = -cost,
                        CurrencyIndex = currencyIndex,
                        TargetBoatIndex = vessel.BoatIndex,
                    });
                    if (verdict.IsDenied)
                    {
                        newGeneration = 0u;
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, verdict.Reason);
                    }
                }

                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)4);
                    bw.Write(playerId.ToByteArray());
                    bw.Write(vesselId.ToByteArray());
                    bw.Write(cost);
                    bw.Write(currencyIndex);
                    bw.Write(gen);
                    bw.Write(parts.Length);
                    for (int i = 0; i < parts.Length; i++) bw.Write(parts[i]);
                    bw.Write(colors.Length);
                    for (int i = 0; i < colors.Length; i++) bw.Write(colors[i]);
                });

                byte[] payload = EncodeFacts(bw =>
                {
                    bw.Write(gen);
                    bw.Write(vessel.BoatIndex);
                });

                ushort boatIdx = vessel.BoatIndex;
                OperationReceiptMsg receipt = CommitAndReceipt(
                    WalOpKind.ShipyardRefit,
                    playerId,
                    requestGuid,
                    nowUtcMs,
                    facts,
                    payload,
                    opId => ApplyShipyardRefit(playerId, vesselId, cost, currencyIndex, gen, parts, colors, opId));
                NotifyCommittedEconomyOp(receipt, WalOpKind.ShipyardRefit, playerId, -1, -cost, currencyIndex, 0, boatIdx, nowUtcMs);
                return receipt;
            }
        }

        public OperationReceiptMsg SellTradeCargo(
            Guid sellerPlayerId,
            Guid requestGuid,
            int portId,
            int currencyIndex,
            uint[] itemIds,
            int payoutPerItem,
            long nowUtcMs)
        {
            lock (_txLock)
            {
                if (TryGetCachedReceipt(sellerPlayerId, requestGuid, nowUtcMs, out OperationReceiptMsg cached))
                    return cached;

                if (itemIds == null || itemIds.Length == 0 || payoutPerItem < 0 || currencyIndex < 0 || currencyIndex >= 4)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Invalid trade sale request.");

                if (!_db.Players.TryGetValue(sellerPlayerId, out PlayerRecord seller))
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Unknown seller.");

                var unique = new HashSet<uint>();
                for (int i = 0; i < itemIds.Length; i++)
                {
                    if (!unique.Add(itemIds[i]) ||
                        !_db.Items.TryGetValue(itemIds[i], out ItemRecord item) ||
                        item.Placement == ItemPlacementKind.Tombstone)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Cargo item missing or already consumed.");
                }

                long totalLong = (long)payoutPerItem * itemIds.Length;
                if (totalLong > int.MaxValue || (long)seller.Currencies[currencyIndex] + totalLong > int.MaxValue)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Payout currency overflow.");
                int totalPayout = (int)totalLong;

                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.TradeSale,
                        PlayerId = sellerPlayerId,
                        ActorNetId = seller.CurrentNetId,
                        PortId = portId,
                        TotalCostOrDelta = totalPayout,
                        CurrencyIndex = currencyIndex,
                        TargetItemId = itemIds[0],
                    });
                    if (verdict.IsDenied)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, verdict.Reason);
                }
                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)5);
                    bw.Write(sellerPlayerId.ToByteArray());
                    bw.Write(portId);
                    bw.Write(currencyIndex);
                    bw.Write(totalPayout);
                    bw.Write(itemIds.Length);
                    for (int i = 0; i < itemIds.Length; i++) bw.Write(itemIds[i]);
                });

                byte[] payload = EncodeFacts(bw =>
                {
                    bw.Write(totalPayout);
                    bw.Write(seller.Currencies[currencyIndex] + totalPayout);
                });

                OperationReceiptMsg receipt = CommitAndReceipt(
                    WalOpKind.TradeSale,
                    sellerPlayerId,
                    requestGuid,
                    nowUtcMs,
                    facts,
                    payload,
                    opId => ApplyTradeSale(sellerPlayerId, currencyIndex, totalPayout, itemIds, opId));
                NotifyCommittedEconomyOp(receipt, WalOpKind.TradeSale, sellerPlayerId, portId, totalPayout, currencyIndex, itemIds.Length, 0, nowUtcMs);
                return receipt;
            }
        }

        public OperationReceiptMsg AcceptMission(
            Guid playerId,
            Guid requestGuid,
            int originPortId,
            int destinationPortId,
            int goodPrefabIndex,
            int goodCount,
            int totalPrice,
            int currencyIndex,
            int dueDay,
            Vector3 dockPos,
            long nowUtcMs,
            out Guid contractId,
            out uint[] spawnedCargoIds)
        {
            contractId = Guid.Empty;
            spawnedCargoIds = Array.Empty<uint>();
            lock (_txLock)
            {
                if (TryGetCachedReceipt(playerId, requestGuid, nowUtcMs, out OperationReceiptMsg cached))
                {
                    if (cached.Status != (byte)OperationReceiptStatus.Rejected && cached.ResultPayload.Length >= 16)
                    {
                        byte[] cb = new byte[16];
                        Buffer.BlockCopy(cached.ResultPayload, 0, cb, 0, 16);
                        contractId = new Guid(cb);
                        if (cached.ResultPayload.Length >= 20)
                        {
                            int cnt = BitConverter.ToInt32(cached.ResultPayload, 16);
                            if (cnt > 0 && cached.ResultPayload.Length >= 20 + cnt * 4)
                            {
                                var cachedIds = new uint[cnt];
                                for (int i = 0; i < cnt; i++)
                                    cachedIds[i] = BitConverter.ToUInt32(cached.ResultPayload, 20 + i * 4);
                                spawnedCargoIds = cachedIds;
                            }
                        }
                    }
                    return cached;
                }

                if (goodCount <= 0 || goodCount > 64 || currencyIndex < 0 || currencyIndex >= 4 ||
                    !_db.Players.TryGetValue(playerId, out PlayerRecord player) ||
                    !_db.Crews.TryGetValue(player.CrewId, out CrewRecord crew))
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Invalid mission parameters.");

                if (crew.ActiveContracts.Count >= 5)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Crew contract limit (5) reached.");

                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.MissionAccept,
                        PlayerId = playerId,
                        ActorNetId = player.CurrentNetId,
                        PortId = originPortId,
                        TotalCostOrDelta = totalPrice,
                        CurrencyIndex = currencyIndex,
                    });
                    if (verdict.IsDenied)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, verdict.Reason);
                }

                contractId = Guid.NewGuid();
                Guid cid = contractId;
                uint[] ids = PeekNextItemIds(goodCount);
                spawnedCargoIds = ids;

                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)6);
                    bw.Write(playerId.ToByteArray());
                    bw.Write(player.CrewId.ToByteArray());
                    bw.Write(cid.ToByteArray());
                    bw.Write(originPortId);
                    bw.Write(destinationPortId);
                    bw.Write(goodPrefabIndex);
                    bw.Write(goodCount);
                    bw.Write(totalPrice);
                    bw.Write(currencyIndex);
                    bw.Write(dueDay);
                    bw.Write(dockPos.x);
                    bw.Write(dockPos.y);
                    bw.Write(dockPos.z);
                    for (int i = 0; i < goodCount; i++) bw.Write(ids[i]);
                });

                byte[] payload = EncodeFacts(bw =>
                {
                    bw.Write(cid.ToByteArray());
                    bw.Write(ids.Length);
                    for (int i = 0; i < ids.Length; i++) bw.Write(ids[i]);
                });

                OperationReceiptMsg receipt = CommitAndReceipt(
                    WalOpKind.MissionAccept,
                    playerId,
                    requestGuid,
                    nowUtcMs,
                    facts,
                    payload,
                    opId => ApplyMissionAccept(playerId, player.CrewId, cid, originPortId, destinationPortId, goodPrefabIndex, goodCount, totalPrice, currencyIndex, dueDay, dockPos, ids, opId));
                NotifyCommittedEconomyOp(receipt, WalOpKind.MissionAccept, playerId, originPortId, 0L, currencyIndex, goodCount, 0, nowUtcMs);
                return receipt;
            }
        }

        public OperationReceiptMsg DeliverMissionCargo(
            Guid playerId,
            Guid requestGuid,
            Guid contractId,
            uint cargoItemId,
            int portId,
            long nowUtcMs)
        {
            lock (_txLock)
            {
                if (TryGetCachedReceipt(playerId, requestGuid, nowUtcMs, out OperationReceiptMsg cached))
                    return cached;

                if (!_db.Players.TryGetValue(playerId, out PlayerRecord _) ||
                    !_db.Contracts.TryGetValue(contractId, out ContractRecord contract) ||
                    contract.Completed || contract.Abandoned)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Contract inactive or already completed.");

                if (contract.DestinationPortId != portId)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Wrong destination port.");

                if (!contract.CargoItemIds.Contains(cargoItemId) ||
                    !_db.Items.TryGetValue(cargoItemId, out ItemRecord cargo) ||
                    cargo.Placement == ItemPlacementKind.Tombstone)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Cargo item missing or already delivered.");

                bool finishesContract = contract.DeliveredCount + 1 >= contract.GoodCount;
                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.MissionDeliver,
                        PlayerId = playerId,
                        ActorNetId = GetPlayerNetIdLocked(playerId),
                        PortId = portId,
                        TotalCostOrDelta = finishesContract ? contract.TotalPrice : 0,
                        CurrencyIndex = contract.CurrencyIndex,
                        TargetItemId = cargoItemId,
                    });
                    if (verdict.IsDenied)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, verdict.Reason);
                }
                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)7);
                    bw.Write(playerId.ToByteArray());
                    bw.Write(contractId.ToByteArray());
                    bw.Write(cargoItemId);
                });

                byte[] payload = EncodeFacts(bw =>
                {
                    bw.Write(finishesContract);
                    bw.Write(finishesContract ? contract.TotalPrice : 0);
                });

                int contractCurrency = contract.CurrencyIndex;
                long contractPayout = finishesContract ? contract.TotalPrice : 0L;
                OperationReceiptMsg receipt = CommitAndReceipt(
                    WalOpKind.MissionDeliver,
                    playerId,
                    requestGuid,
                    nowUtcMs,
                    facts,
                    payload,
                    opId => ApplyMissionDeliver(playerId, contractId, cargoItemId, opId));
                NotifyCommittedEconomyOp(receipt, WalOpKind.MissionDeliver, playerId, portId, contractPayout, contractCurrency, 1, 0, nowUtcMs);
                return receipt;
            }
        }

        public OperationReceiptMsg ExecuteCompoundItemOp(
            Guid playerId,
            Guid requestGuid,
            uint[] consumedIds,
            int[] createdPrefabs,
            Vector3 spawnPos,
            long nowUtcMs,
            out uint[] createdIds)
        {
            createdIds = Array.Empty<uint>();
            lock (_txLock)
            {
                if (TryGetCachedReceipt(playerId, requestGuid, nowUtcMs, out OperationReceiptMsg cached))
                    return cached;

                uint[] consumed = consumedIds ?? Array.Empty<uint>();
                int[] prefabs = createdPrefabs ?? Array.Empty<int>();
                var seen = new HashSet<uint>();
                for (int i = 0; i < consumed.Length; i++)
                {
                    if (!seen.Add(consumed[i]) ||
                        !_db.Items.TryGetValue(consumed[i], out ItemRecord item) ||
                        item.Placement == ItemPlacementKind.Tombstone)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Input item unavailable.");
                }

                if (PluginHooks != null)
                {
                    uint primaryItemId = consumed.Length > 0 ? consumed[0] : 0u;
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeItemOp(new ItemOpHookContext
                    {
                        OpKind = WalOpKind.CompoundItemOp,
                        PlayerId = playerId,
                        ActorNetId = GetPlayerNetIdLocked(playerId),
                        ItemId = primaryItemId,
                        PrefabIndex = prefabs.Length > 0 ? prefabs[0] : 0,
                        VesselId = ResolveItemVesselIdLocked(primaryItemId),
                    });
                    if (verdict.IsDenied)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, verdict.Reason);
                }

                uint[] newIds = new uint[prefabs.Length];
                for (int i = 0; i < prefabs.Length; i++) newIds[i] = _db.AllocateItemId();
                createdIds = newIds;

                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)8);
                    bw.Write(playerId.ToByteArray());
                    bw.Write(consumed.Length);
                    for (int i = 0; i < consumed.Length; i++) bw.Write(consumed[i]);
                    bw.Write(prefabs.Length);
                    for (int i = 0; i < prefabs.Length; i++)
                    {
                        bw.Write(newIds[i]);
                        bw.Write(prefabs[i]);
                    }
                    bw.Write(spawnPos.x);
                    bw.Write(spawnPos.y);
                    bw.Write(spawnPos.z);
                });

                byte[] payload = EncodeFacts(bw =>
                {
                    bw.Write(newIds.Length);
                    for (int i = 0; i < newIds.Length; i++) bw.Write(newIds[i]);
                });

                return CommitAndReceipt(
                    WalOpKind.CompoundItemOp,
                    playerId,
                    requestGuid,
                    nowUtcMs,
                    facts,
                    payload,
                    opId => ApplyCompoundItemOp(consumed, newIds, prefabs, spawnPos, opId));
            }
        }

        public OperationReceiptMsg ApplyBalanceAdjustment(
            Guid playerId,
            Guid requestGuid,
            int currencyIndex,
            int deltaAmount,
            long nowUtcMs,
            WalOpKind opKind = WalOpKind.DiceSettle)
        {
            lock (_txLock)
            {
                if (TryGetCachedReceipt(playerId, requestGuid, nowUtcMs, out OperationReceiptMsg cached))
                    return cached;

                if (currencyIndex < 0 || currencyIndex >= 4 || !_db.Players.TryGetValue(playerId, out PlayerRecord p))
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Unknown player or currency.");
                long nextBalance = (long)p.Currencies[currencyIndex] + deltaAmount;
                if (nextBalance < 0 || nextBalance > int.MaxValue)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Insufficient or overflowing balance for stake.");

                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = opKind,
                        PlayerId = playerId,
                        ActorNetId = p.CurrentNetId,
                        TotalCostOrDelta = deltaAmount,
                        CurrencyIndex = currencyIndex,
                    });
                    if (verdict.IsDenied)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, verdict.Reason);
                }

                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)9);
                    bw.Write(playerId.ToByteArray());
                    bw.Write(currencyIndex);
                    bw.Write(deltaAmount);
                });

                byte[] payload = EncodeFacts(bw => bw.Write(p.Currencies[currencyIndex] + deltaAmount));

                int deltaAmountValue = deltaAmount;
                OperationReceiptMsg receipt = CommitAndReceipt(
                    opKind,
                    playerId,
                    requestGuid,
                    nowUtcMs,
                    facts,
                    payload,
                    opId => ApplyBalanceDelta(playerId, currencyIndex, deltaAmountValue, opId));
                NotifyCommittedEconomyOp(receipt, opKind, playerId, -1, deltaAmountValue, currencyIndex, 0, 0, nowUtcMs);
                return receipt;
            }
        }

        private uint GetPlayerNetIdLocked(Guid playerId)
        {
            if (playerId == Guid.Empty) return 0u;
            return _db.Players.TryGetValue(playerId, out PlayerRecord pr) ? pr.CurrentNetId : 0u;
        }

        private Guid ResolveItemVesselIdLocked(uint itemId)
        {
            if (itemId == 0u) return Guid.Empty;
            uint curId = itemId;
            HashSet<uint> visited = null;
            for (int depth = 0; depth < 16 && curId != 0u; depth++)
            {
                if (!_db.Items.TryGetValue(curId, out ItemRecord cur) || cur.Placement == ItemPlacementKind.Tombstone)
                    return Guid.Empty;
                if (cur.VesselId != Guid.Empty)
                    return cur.VesselId;
                if ((cur.Placement == ItemPlacementKind.PlayerHand || cur.Placement == ItemPlacementKind.PlayerBelt) &&
                    cur.HolderPlayerId != Guid.Empty &&
                    _db.Players.TryGetValue(cur.HolderPlayerId, out PlayerRecord pr) &&
                    pr.SupportKind == SupportAnchorKind.Vessel)
                    return pr.SupportVesselId;
                if (cur.ParentItemId == 0u)
                    return Guid.Empty;
                if (visited == null) visited = new HashSet<uint> { curId };
                if (!visited.Add(cur.ParentItemId)) return Guid.Empty;
                curId = cur.ParentItemId;
            }
            return Guid.Empty;
        }

        public PlayerRecord EnsurePlayerCreated(Guid playerId, string name, string avatar, long nowUtcMs, bool sharedTreasuryDefault = false)
        {
            lock (_txLock)
            {
                if (_db.Players.TryGetValue(playerId, out PlayerRecord existing))
                {
                    if (!string.IsNullOrEmpty(name)) existing.Name = name;
                    if (!string.IsNullOrEmpty(avatar)) existing.Avatar = avatar;
                    return existing;
                }

                ulong nextOpId = Math.Max(_wal.LastOperationId, _db.LastOperationId) + 1;
                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)10);
                    bw.Write(playerId.ToByteArray());
                    bw.Write(name ?? "");
                    bw.Write(avatar ?? "");
                    bw.Write(sharedTreasuryDefault);
                });
                _wal.Append(new WalRecord
                {
                    OperationId = nextOpId,
                    OpKind = (ushort)WalOpKind.PlayerCreate,
                    PlayerId = playerId,
                    ClientRequestGuid = Guid.Empty,
                    UtcMs = nowUtcMs,
                    Facts = facts,
                });

                PlayerRecord created = _db.GetOrCreatePlayer(playerId, name, avatar, sharedTreasuryDefault);
                AdvanceOp(nextOpId);
                return created;
            }
        }

        public void ApplyWalReplay(WalRecord record)
        {
            if (record == null) return;
            lock (_txLock)
            {
                if (record.OperationId <= _db.LastOperationId) return;
                if (record.Facts == null || record.Facts.Length == 0)
                {
                    _db.LastOperationId = record.OperationId;
                    _db.DomainRevision++;
                    return;
                }

                using (var ms = new MemoryStream(record.Facts, false))
                using (var br = new BinaryReader(ms, Encoding.UTF8, true))
                {
                    byte tag = br.ReadByte();
                    switch (tag)
                    {
                        case 1:
                        {
                            Guid fromId = new Guid(br.ReadBytes(16));
                            Guid toId = new Guid(br.ReadBytes(16));
                            int cur = br.ReadInt32();
                            int amt = br.ReadInt32();
                            ApplyWalletTransfer(fromId, toId, cur, amt, record.OperationId);
                            break;
                        }
                        case 2:
                        {
                            Guid buyerId = new Guid(br.ReadBytes(16));
                            int portId = br.ReadInt32();
                            string merchant = br.ReadString();
                            int slotKey = br.ReadInt32();
                            int price = br.ReadInt32();
                            int cur = br.ReadInt32();
                            uint itemId = br.ReadUInt32();
                            int prefab = br.ReadInt32();
                            Vector3 pos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                            ApplyShopBuy(buyerId, portId, merchant, slotKey, price, cur, itemId, prefab, pos, record.OperationId);
                            break;
                        }
                        case 3:
                        {
                            Guid buyerId = new Guid(br.ReadBytes(16));
                            int portId = br.ReadInt32();
                            int berth = br.ReadInt32();
                            Guid vesId = new Guid(br.ReadBytes(16));
                            ushort boatIdx = br.ReadUInt16();
                            int prefab = br.ReadInt32();
                            int price = br.ReadInt32();
                            int cur = br.ReadInt32();
                            Vector3 pos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                            ApplyBoatPurchase(buyerId, portId, berth, vesId, boatIdx, prefab, price, cur, pos, record.OperationId);
                            break;
                        }
                        case 4:
                        {
                            Guid pid = new Guid(br.ReadBytes(16));
                            Guid vid = new Guid(br.ReadBytes(16));
                            int cost = br.ReadInt32();
                            int cur = br.ReadInt32();
                            uint gen = br.ReadUInt32();
                            int pLen = ReadCheckedWalCount(br, ms, 4096, 4, "WAL case 4 parts");
                            int[] parts = new int[pLen];
                            for (int i = 0; i < pLen; i++) parts[i] = br.ReadInt32();
                            int cLen = ReadCheckedWalCount(br, ms, 4096, 4, "WAL case 4 colors");
                            int[] colors = new int[cLen];
                            for (int i = 0; i < cLen; i++) colors[i] = br.ReadInt32();
                            ApplyShipyardRefit(pid, vid, cost, cur, gen, parts, colors, record.OperationId);
                            break;
                        }
                        case 5:
                        {
                            Guid sellerId = new Guid(br.ReadBytes(16));
                            br.ReadInt32(); // portId
                            int cur = br.ReadInt32();
                            int payout = br.ReadInt32();
                            int count = ReadCheckedWalCount(br, ms, 4096, 4, "WAL case 5 items");
                            uint[] ids = new uint[count];
                            for (int i = 0; i < count; i++) ids[i] = br.ReadUInt32();
                            ApplyTradeSale(sellerId, cur, payout, ids, record.OperationId);
                            break;
                        }
                        case 6:
                        {
                            Guid pid = new Guid(br.ReadBytes(16));
                            Guid cid = new Guid(br.ReadBytes(16));
                            Guid contractId = new Guid(br.ReadBytes(16));
                            int origin = br.ReadInt32();
                            int dest = br.ReadInt32();
                            int prefab = br.ReadInt32();
                            int cnt = ReadCheckedWalCount(br, ms, 1024, 4, "WAL case 6 cargo");
                            int price = br.ReadInt32();
                            int cur = br.ReadInt32();
                            int due = br.ReadInt32();
                            Vector3 dock = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                            uint[] ids = new uint[cnt];
                            for (int i = 0; i < cnt; i++) ids[i] = br.ReadUInt32();
                            ApplyMissionAccept(pid, cid, contractId, origin, dest, prefab, cnt, price, cur, due, dock, ids, record.OperationId);
                            break;
                        }
                        case 7:
                        {
                            Guid pid = new Guid(br.ReadBytes(16));
                            Guid cid = new Guid(br.ReadBytes(16));
                            uint cargoId = br.ReadUInt32();
                            ApplyMissionDeliver(pid, cid, cargoId, record.OperationId);
                            break;
                        }
                        case 8:
                        {
                            br.ReadBytes(16);
                            int cCount = ReadCheckedWalCount(br, ms, 512, 4, "WAL case 8 consumed");
                            uint[] consumed = new uint[cCount];
                            for (int i = 0; i < cCount; i++) consumed[i] = br.ReadUInt32();
                            int nCount = ReadCheckedWalCount(br, ms, 512, 8, "WAL case 8 new");
                            uint[] newIds = new uint[nCount];
                            int[] prefabs = new int[nCount];
                            for (int i = 0; i < nCount; i++)
                            {
                                newIds[i] = br.ReadUInt32();
                                prefabs[i] = br.ReadInt32();
                            }
                            Vector3 spawn = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                            ApplyCompoundItemOp(consumed, newIds, prefabs, spawn, record.OperationId);
                            break;
                        }
                        case 9:
                        {
                            Guid pid = new Guid(br.ReadBytes(16));
                            int cur = br.ReadInt32();
                            int delta = br.ReadInt32();
                            ApplyBalanceDelta(pid, cur, delta, record.OperationId);
                            break;
                        }
                        case 10:
                        {
                            Guid pid = new Guid(br.ReadBytes(16));
                            string pName = br.ReadString();
                            string pAvatar = br.ReadString();
                            bool sharedTreasury = ms.Position < ms.Length && br.ReadBoolean();
                            _db.GetOrCreatePlayer(pid, pName, pAvatar, sharedTreasury);
                            AdvanceOp(record.OperationId);
                            break;
                        }
                    }
                }
            }
        }

        private static int ReadCheckedWalCount(BinaryReader br, Stream stream, int maxCount, int elemBytes, string context)
        {
            int count = br.ReadInt32();
            long remaining = stream.Length - stream.Position;
            if (count < 0 || count > maxCount || (long)count * elemBytes > remaining)
                throw new InvalidDataException(context + " count out of bounds: " + count);
            return count;
        }

        internal bool TryGetExternalCachedReceipt(Guid playerId, Guid requestGuid, long nowUtcMs, out OperationReceiptMsg cached)
            => TryGetCachedReceipt(playerId, requestGuid, nowUtcMs, out cached);

        internal OperationReceiptMsg CommitExternalWalTransaction(
            WalOpKind kind,
            Guid playerId,
            Guid requestGuid,
            long nowUtcMs,
            byte[] facts,
            byte[] resultPayload,
            Action<ulong> applyAction)
        {
            return CommitAndReceipt(kind, playerId, requestGuid, nowUtcMs, facts, resultPayload, applyAction);
        }

        internal void AdvanceExternalOp(ulong opId) => AdvanceOp(opId);

        private OperationReceiptMsg CommitAndReceipt(
            WalOpKind kind,
            Guid playerId,
            Guid requestGuid,
            long nowUtcMs,
            byte[] facts,
            byte[] resultPayload,
            Action<ulong> applyAction)
        {
            ulong nextOpId = Math.Max(_wal.LastOperationId, _db.LastOperationId) + 1;
            uint nextRev = _db.DomainRevision + 1;

            var walRec = new WalRecord
            {
                OperationId = nextOpId,
                OpKind = (ushort)kind,
                PlayerId = playerId,
                ClientRequestGuid = requestGuid,
                UtcMs = nowUtcMs,
                Facts = facts,
                Receipt = resultPayload ?? Array.Empty<byte>(),
            };
            _wal.Append(walRec);

            applyAction(nextOpId);

            var receiptRec = new OperationReceiptRecord
            {
                OperationId = nextOpId,
                PlayerId = playerId,
                ClientRequestGuid = requestGuid,
                OpKind = (ushort)kind,
                Status = (byte)OperationReceiptStatus.Applied,
                DomainRevision = nextRev,
                UtcMs = nowUtcMs,
                ResultPayload = resultPayload ?? Array.Empty<byte>(),
            };
            _receipts.Add(receiptRec);

            return new OperationReceiptMsg
            {
                OperationId = receiptRec.OperationId,
                ClientRequestGuid = receiptRec.ClientRequestGuid,
                Status = (byte)OperationReceiptStatus.Applied,
                DomainRevision = receiptRec.DomainRevision,
                ResultPayload = receiptRec.ResultPayload,
            };
        }

        private bool TryGetCachedReceipt(Guid playerId, Guid requestGuid, long nowUtcMs, out OperationReceiptMsg msg)
        {
            msg = null;
            if (!_receipts.TryGet(playerId, requestGuid, nowUtcMs, out OperationReceiptRecord rec))
                return false;
            msg = new OperationReceiptMsg
            {
                OperationId = rec.OperationId,
                ClientRequestGuid = rec.ClientRequestGuid,
                Status = (byte)OperationReceiptStatus.DuplicateCached,
                DomainRevision = rec.DomainRevision,
                ResultPayload = rec.ResultPayload ?? Array.Empty<byte>(),
            };
            return true;
        }

        private OperationReceiptMsg RejectedReceipt(Guid requestGuid, OperationReceiptStatus status, string message)
        {
            return new OperationReceiptMsg
            {
                OperationId = 0UL,
                ClientRequestGuid = requestGuid,
                Status = (byte)status,
                DomainRevision = _db.DomainRevision,
                ResultPayload = Encoding.UTF8.GetBytes(message ?? ""),
            };
        }

        private void ApplyWalletTransfer(Guid fromId, Guid toId, int currency, int amount, ulong opId)
        {
            if (_db.Players.TryGetValue(fromId, out PlayerRecord s) &&
                _db.Players.TryGetValue(toId, out PlayerRecord r))
            {
                s.Currencies[currency] -= amount;
                r.Currencies[currency] += amount;
            }
            AdvanceOp(opId);
        }

        private void ApplyShopBuy(Guid buyerId, int portId, string merchantKey, int slotKey, int price, int currency, uint itemId, int prefab, Vector3 pos, ulong opId)
        {
            if (_db.Players.TryGetValue(buyerId, out PlayerRecord buyer))
                buyer.Currencies[currency] -= price;
            if (_db.Markets.TryGetValue(portId, out PortMarketRecord port))
            {
                ShopShelfState shelf = FindShelf(port, merchantKey, slotKey);
                if (shelf != null) shelf.Sold = true;
                port.PortRevision++;
            }
            _db.Items[itemId] = new ItemRecord
            {
                ItemId = itemId,
                PrefabIndex = prefab,
                Placement = ItemPlacementKind.WorldShore,
                SceneKey = "Port_" + portId,
                LocalPos = pos,
                LastConfirmedKind = SupportAnchorKind.Shore,
                LastConfirmedSceneKey = "Port_" + portId,
                LastConfirmedPos = pos,
            };
            if (itemId >= _db.NextItemId) _db.NextItemId = itemId + 1u;
            AdvanceOp(opId);
        }

        private void ApplyBoatPurchase(Guid buyerId, int portId, int berthKey, Guid vesselId, ushort boatIdx, int prefab, int price, int currency, Vector3 pos, ulong opId)
        {
            Guid crewId = Guid.Empty;
            if (_db.Players.TryGetValue(buyerId, out PlayerRecord buyer))
            {
                buyer.Currencies[currency] -= price;
                crewId = buyer.CrewId;
            }
            if (_db.Markets.TryGetValue(portId, out PortMarketRecord port))
            {
                BoatListingRecord listing = FindBoatListing(port, berthKey);
                if (listing != null) listing.Purchased = true;
                port.PortRevision++;
            }
            var vessel = new VesselRecord
            {
                VesselId = vesselId,
                BoatIndex = boatIdx,
                Generation = 1,
                PrefabIndex = prefab,
                OwnerCrewId = crewId,
                RealPos = pos,
                SimState = VesselSimState.Parked,
            };
            _db.Vessels[vesselId] = vessel;
            _db.VesselByBoatIndex[boatIdx] = vesselId;
            if (boatIdx >= _db.NextBoatIndex) _db.NextBoatIndex = (ushort)(boatIdx + 1);
            if (crewId != Guid.Empty && _db.Crews.TryGetValue(crewId, out CrewRecord crew) && !crew.OwnedVesselIds.Contains(vesselId))
                crew.OwnedVesselIds.Add(vesselId);
            AdvanceOp(opId);
        }

        private void ApplyShipyardRefit(Guid playerId, Guid vesselId, int cost, int currency, uint generation, int[] parts, int[] colors, ulong opId)
        {
            if (_db.Players.TryGetValue(playerId, out PlayerRecord p))
                p.Currencies[currency] -= cost;
            if (_db.Vessels.TryGetValue(vesselId, out VesselRecord v))
            {
                v.Generation = generation;
                v.PartLayout = (int[])parts.Clone();
                v.HullColors = (int[])colors.Clone();
                v.ActiveYardVisitId = Guid.Empty;
            }
            AdvanceOp(opId);
        }

        private void ApplyTradeSale(Guid sellerId, int currency, int totalPayout, uint[] itemIds, ulong opId)
        {
            if (_db.Players.TryGetValue(sellerId, out PlayerRecord seller))
                seller.Currencies[currency] += totalPayout;
            for (int i = 0; i < itemIds.Length; i++)
            {
                if (_db.Items.TryGetValue(itemIds[i], out ItemRecord item))
                {
                    item.Placement = ItemPlacementKind.Tombstone;
                    item.TombstoneReason = "TradeSale";
                    item.LifecycleRevision++;
                }
            }
            AdvanceOp(opId);
        }

        private void ApplyMissionAccept(Guid playerId, Guid crewId, Guid contractId, int origin, int dest, int prefab, int count, int totalPrice, int currency, int dueDay, Vector3 dockPos, uint[] itemIds, ulong opId)
        {
            var contract = new ContractRecord
            {
                ContractId = contractId,
                OriginPortId = origin,
                DestinationPortId = dest,
                GoodPrefabIndex = prefab,
                GoodCount = count,
                TotalPrice = totalPrice,
                CurrencyIndex = currency,
                DueDay = dueDay,
                OwnerPlayerId = playerId,
                CrewId = crewId,
                IsCrewContract = true,
            };
            for (int i = 0; i < itemIds.Length; i++)
            {
                uint id = itemIds[i];
                contract.CargoItemIds.Add(id);
                _db.Items[id] = new ItemRecord
                {
                    ItemId = id,
                    PrefabIndex = prefab,
                    Placement = ItemPlacementKind.WorldShore,
                    SceneKey = "Port_" + origin,
                    LocalPos = dockPos,
                    LastConfirmedKind = SupportAnchorKind.Shore,
                    LastConfirmedSceneKey = "Port_" + origin,
                    LastConfirmedPos = dockPos,
                };
                if (id >= _db.NextItemId) _db.NextItemId = id + 1u;
            }
            _db.Contracts[contractId] = contract;
            if (_db.Crews.TryGetValue(crewId, out CrewRecord crew) && !crew.ActiveContracts.Contains(contractId))
                crew.ActiveContracts.Add(contractId);
            AdvanceOp(opId);
        }

        private void ApplyMissionDeliver(Guid playerId, Guid contractId, uint cargoItemId, ulong opId)
        {
            if (_db.Items.TryGetValue(cargoItemId, out ItemRecord cargo))
            {
                cargo.Placement = ItemPlacementKind.Tombstone;
                cargo.TombstoneReason = "MissionDeliver";
                cargo.LifecycleRevision++;
            }
            if (_db.Contracts.TryGetValue(contractId, out ContractRecord contract) && !contract.Completed)
            {
                contract.DeliveredCount++;
                if (contract.DeliveredCount >= contract.GoodCount)
                {
                    contract.Completed = true;
                    if (_db.Players.TryGetValue(playerId, out PlayerRecord p))
                    {
                        if (contract.CurrencyIndex >= 0 && contract.CurrencyIndex < 4)
                            p.Currencies[contract.CurrencyIndex] += contract.TotalPrice;
                        int repIdx = ((contract.DestinationPortId % 8) + 8) % 8;
                        p.Reputation[repIdx] += 10;
                    }
                    if (_db.Crews.TryGetValue(contract.CrewId, out CrewRecord crew))
                        crew.ActiveContracts.Remove(contractId);
                }
            }
            AdvanceOp(opId);
        }

        private void ApplyCompoundItemOp(uint[] consumedIds, uint[] newIds, int[] prefabs, Vector3 spawnPos, ulong opId)
        {
            for (int i = 0; i < consumedIds.Length; i++)
            {
                if (_db.Items.TryGetValue(consumedIds[i], out ItemRecord item))
                {
                    item.Placement = ItemPlacementKind.Tombstone;
                    item.TombstoneReason = "CompoundOp";
                    item.LifecycleRevision++;
                }
            }
            for (int i = 0; i < newIds.Length; i++)
            {
                uint id = newIds[i];
                _db.Items[id] = new ItemRecord
                {
                    ItemId = id,
                    PrefabIndex = prefabs[i],
                    Placement = ItemPlacementKind.WorldShore,
                    LocalPos = spawnPos,
                    LastConfirmedKind = SupportAnchorKind.Shore,
                    LastConfirmedPos = spawnPos,
                };
                if (id >= _db.NextItemId) _db.NextItemId = id + 1u;
            }
            AdvanceOp(opId);
        }

        private void ApplyBalanceDelta(Guid playerId, int currencyIndex, int deltaAmount, ulong opId)
        {
            if (_db.Players.TryGetValue(playerId, out PlayerRecord p))
                p.Currencies[currencyIndex] += deltaAmount;
            AdvanceOp(opId);
        }

        private void AdvanceOp(ulong opId)
        {
            _db.LastOperationId = opId;
            _db.DomainRevision++;
        }

        private void NotifyCommittedEconomyOp(
            OperationReceiptMsg receipt,
            WalOpKind opKind,
            Guid playerId,
            int portId,
            long amountOrDelta,
            int currencyIndex,
            int itemCount,
            ushort targetBoatIndex,
            long nowUtcMs)
        {
            if (PluginHooks == null || receipt == null || receipt.Status != (byte)OperationReceiptStatus.Applied)
                return;

            string playerName = "";
            if (playerId != Guid.Empty && _db.Players.TryGetValue(playerId, out PlayerRecord pr) && pr != null)
                playerName = SanitizePlayerName(pr.Name);

            PluginHooks.NotifyAfterEconomyOpCommitted(new EconomyOpCommittedContext
            {
                OperationId = receipt.OperationId,
                UtcMs = nowUtcMs,
                OpKind = opKind,
                PlayerId = playerId,
                PlayerName = playerName,
                PortId = portId,
                AmountOrDelta = amountOrDelta,
                CurrencyIndex = currencyIndex,
                ItemCount = itemCount,
                TargetBoatIndex = targetBoatIndex,
            });
        }

        private static string SanitizePlayerName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var sb = new System.Text.StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (ch >= 0x20 && ch != 0x7F)
                    sb.Append(ch);
            }
            string cleaned = sb.ToString().Trim();
            return cleaned.Length <= 64 ? cleaned : cleaned.Substring(0, 64);
        }

        private static ShopShelfState FindShelf(PortMarketRecord port, string merchantKey, int slotKey)
        {
            for (int i = 0; i < port.Shelves.Count; i++)
            {
                ShopShelfState s = port.Shelves[i];
                if (s.SlotKey == slotKey && string.Equals(s.MerchantKey, merchantKey ?? "", StringComparison.Ordinal))
                    return s;
            }
            return null;
        }

        private static BoatListingRecord FindBoatListing(PortMarketRecord port, int berthKey)
        {
            for (int i = 0; i < port.BoatListings.Count; i++)
            {
                if (port.BoatListings[i].BerthKey == berthKey)
                    return port.BoatListings[i];
            }
            return null;
        }

        private uint PeekNextItemId()
        {
            uint candidate = _db.NextItemId == 0 ? 1u : _db.NextItemId;
            while (_db.Items.ContainsKey(candidate) || candidate == 0) candidate++;
            return candidate;
        }

        private uint[] PeekNextItemIds(int count)
        {
            var result = new uint[count];
            uint candidate = _db.NextItemId == 0 ? 1u : _db.NextItemId;
            for (int i = 0; i < count; i++)
            {
                while (_db.Items.ContainsKey(candidate) || candidate == 0) candidate++;
                result[i] = candidate++;
            }
            return result;
        }

        private ushort PeekNextBoatIndex()
        {
            ushort candidate = _db.NextBoatIndex;
            if (candidate == 0 || candidate == ushort.MaxValue) candidate = 1;
            while (_db.VesselByBoatIndex.ContainsKey(candidate) || candidate == 0 || candidate == ushort.MaxValue)
            {
                candidate++;
                if (candidate == 0 || candidate == ushort.MaxValue) candidate = 1;
            }
            return candidate;
        }

        private static byte[] EncodeFacts(Action<BinaryWriter> write)
        {
            using (var ms = new MemoryStream(128))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                write(bw);
                return ms.ToArray();
            }
        }
    }
}
