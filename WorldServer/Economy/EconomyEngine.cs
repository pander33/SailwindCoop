using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Single-writer WAL-backed transactional engine for wallets, shops, markets, missions,
    /// boat purchases, shipyard refits, and compound item conversions.
    /// Zero Unity dependencies.
    /// </summary>
    public sealed partial class EconomyEngine
    {
        private readonly object _txLock = new object();
        private readonly WorldDatabase _db;
        private readonly WalJournal _wal;
        private readonly ReceiptCache _receipts;
        private bool _replayingWal;
        internal ServerPluginHost PluginHooks;

        public bool IsSingleCrewMode { get; set; }

        internal object TxSyncRoot => _txLock;

        public EconomyEngine(WorldDatabase db, WalJournal wal, ReceiptCache receipts, bool isSingleCrewMode = false)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _wal = wal ?? throw new ArgumentNullException(nameof(wal));
            _receipts = receipts ?? throw new ArgumentNullException(nameof(receipts));
            IsSingleCrewMode = isSingleCrewMode;
        }

        internal EconomyEngine(WorldDatabase db, ReceiptCache receipts, bool isSingleCrewMode, bool readOnlyMode)
        {
            if (!readOnlyMode)
                throw new ArgumentException("Use public constructor when WAL writer is active.", nameof(readOnlyMode));
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _wal = null;
            _receipts = receipts ?? throw new ArgumentNullException(nameof(receipts));
            IsSingleCrewMode = isSingleCrewMode;
        }

        public int[] ResolveActiveWallet(PlayerRecord player, out CrewRecord sharedCrew)
        {
            sharedCrew = null;
            if (player == null) return null;
            if (_db.Crews.TryGetValue(player.CrewId, out CrewRecord crew) && crew != null &&
                ((!_replayingWal && IsSingleCrewMode && crew.IsGlobalSingleCrew) || (crew.UseSharedTreasury &&
                 (crew.IsGlobalSingleCrew || crew.IsExplicitTeam || crew.MemberPlayerIds.Count > 1))))
            {
                sharedCrew = crew;
                return crew.Treasury;
            }
            return player.Currencies;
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

                int[] senderWallet = ResolveActiveWallet(sender, out _);
                int[] receiverWallet = ResolveActiveWallet(receiver, out _);
                if (ReferenceEquals(senderWallet, receiverWallet))
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Both players share one wallet.");
                if (senderWallet[currencyIndex] < amount)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Insufficient funds.");
                if ((long)receiverWallet[currencyIndex] + amount > int.MaxValue)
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
                    bw.Write(senderWallet[currencyIndex] - amount);
                    bw.Write(receiverWallet[currencyIndex] + amount);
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
                int[] buyerWallet = ResolveActiveWallet(buyer, out _);
                if (buyerWallet[shelf.CurrencyIndex] < shelf.Price)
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
                    bw.Write(buyerWallet[shelf.CurrencyIndex] - shelf.Price);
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
                int[] buyerWallet = ResolveActiveWallet(buyer, out _);
                if (buyerWallet[listing.CurrencyIndex] < listing.Price)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Insufficient funds.");

                ushort boatIdx = PeekNextBoatIndex();
                if (boatIdx == 0)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "No free boat index available.");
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
                    bw.Write(buyerWallet[listing.CurrencyIndex] - listing.Price);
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
                    !_db.Vessels.TryGetValue(vesselId, out VesselRecord vessel) ||
                    vessel == null ||
                    vessel.IsStored)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Unknown or stored vessel.");

                if (vessel.ActiveYardVisitId != Guid.Empty && vessel.ActiveYardVisitId != yardVisitId)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Vessel is currently being refitted.");

                int[] refitWallet = ResolveActiveWallet(player, out _);
                if (cost < 0 || currencyIndex < 0 || currencyIndex >= 4 || refitWallet[currencyIndex] < cost)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Insufficient funds.");

                int[] parts = newParts ?? Array.Empty<int>();
                int[] colors = newColors ?? Array.Empty<int>();
                newGeneration = vessel.Generation + 1u;
                uint gen = newGeneration;
                int refitPortId = ResolveNearestPortIdOrNone(vessel.RealPos, 650f);

                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.ShipyardRefit,
                        PlayerId = playerId,
                        ActorNetId = player.CurrentNetId,
                        PortId = refitPortId,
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
                NotifyCommittedEconomyOp(receipt, WalOpKind.ShipyardRefit, playerId, refitPortId, -cost, currencyIndex, 0, boatIdx, nowUtcMs);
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
                    if (!CanSellCargo(seller, item))
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Cargo belongs to another player or mission.");
                }

                long totalLong = (long)payoutPerItem * itemIds.Length;
                int[] sellerWallet = ResolveActiveWallet(seller, out _);
                if (totalLong > int.MaxValue || (long)sellerWallet[currencyIndex] + totalLong > int.MaxValue)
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
                    bw.Write(sellerWallet[currencyIndex] + totalPayout);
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
                int[] wallet = ResolveActiveWallet(p, out _);
                long nextBalance = (long)wallet[currencyIndex] + deltaAmount;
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

                byte[] payload = EncodeFacts(bw => bw.Write(SaturatingAdd(wallet[currencyIndex], deltaAmount)));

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

        public OperationReceiptMsg ApplyWalletDeltaExplicit(
            Guid playerId,
            Guid requestGuid,
            int currencyIndex,
            int deltaAmount,
            bool deltaWasShared,
            long nowUtcMs)
        {
            lock (_txLock)
            {
                if (TryGetCachedReceipt(playerId, requestGuid, nowUtcMs, out OperationReceiptMsg cached))
                    return cached;

                if (currencyIndex < 0 || currencyIndex >= 4 || !_db.Players.TryGetValue(playerId, out PlayerRecord p))
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Unknown player or currency.");

                byte targetMode = deltaWasShared ? (byte)2 : (byte)1;
                int[] wallet = TryResolveExplicitWalletTarget(p, targetMode);
                if (wallet == null)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Shared crew treasury is no longer active for this player.");
                long nextBalance = (long)wallet[currencyIndex] + deltaAmount;
                if (nextBalance < 0 || nextBalance > int.MaxValue)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Insufficient or overflowing balance for wallet delta.");

                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.WalletDelta,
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
                    bw.Write(targetMode);
                });

                byte[] payload = EncodeFacts(bw => bw.Write((int)nextBalance));
                int deltaAmountValue = deltaAmount;
                OperationReceiptMsg receipt = CommitAndReceipt(
                    WalOpKind.WalletDelta,
                    playerId,
                    requestGuid,
                    nowUtcMs,
                    facts,
                    payload,
                    opId => ApplyBalanceDelta(playerId, currencyIndex, deltaAmountValue, opId, targetMode));
                NotifyCommittedEconomyOp(receipt, WalOpKind.WalletDelta, playerId, -1, deltaAmountValue, currencyIndex, 0, 0, nowUtcMs);
                return receipt;
            }
        }

        public bool IsPlayerUsingSharedWallet(Guid playerId)
        {
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord p))
                    return false;
                ResolveActiveWallet(p, out CrewRecord sharedCrew);
                return sharedCrew != null;
            }
        }

        private int[] TryResolveExplicitWalletTarget(PlayerRecord p, byte targetMode)
        {
            if (targetMode == 2)
            {
                if (_db.Crews.TryGetValue(p.CrewId, out CrewRecord crew) && crew != null &&
                    ((!_replayingWal && IsSingleCrewMode && crew.IsGlobalSingleCrew) || (crew.UseSharedTreasury && (crew.IsGlobalSingleCrew || crew.IsExplicitTeam || crew.MemberPlayerIds.Count > 1))))
                {
                    return crew.Treasury;
                }
                return null;
            }
            if (targetMode == 1)
            {
                int[] active = ResolveActiveWallet(p, out _);
                if (!object.ReferenceEquals(active, p.Currencies))
                    return p.PersonalReserve;
                return p.Currencies;
            }
            return ResolveActiveWallet(p, out _);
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

        public PlayerRecord EnsurePlayerCreated(
            Guid playerId,
            string name,
            string avatar,
            long nowUtcMs,
            bool sharedTreasuryDefault = false,
            bool deferStarterGrant = false)
        {
            PlayerRecord created;
            PlayerCrewChangedContext crewChange = null;
            lock (_txLock)
            {
                if (_db.Players.TryGetValue(playerId, out PlayerRecord existing))
                {
                    if (!string.IsNullOrEmpty(name)) existing.Name = name;
                    if (!string.IsNullOrEmpty(avatar)) existing.Avatar = avatar;
                    return existing;
                }

                Guid deterministicCrewId = Guid.Empty;
                if (sharedTreasuryDefault)
                {
                    foreach (var existingCrew in _db.Crews.Values)
                    {
                        if (existingCrew.IsGlobalSingleCrew)
                        {
                            deterministicCrewId = existingCrew.CrewId;
                            break;
                        }
                    }
                }
                if (deterministicCrewId == Guid.Empty)
                    deterministicCrewId = Guid.NewGuid();

                ulong nextOpId = Math.Max(_wal.LastOperationId, _db.LastOperationId) + 1;
                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)10);
                    bw.Write(playerId.ToByteArray());
                    bw.Write(name ?? "");
                    bw.Write(avatar ?? "");
                    bw.Write(sharedTreasuryDefault);
                    bw.Write(deferStarterGrant);
                    bw.Write(deterministicCrewId.ToByteArray());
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

                created = _db.GetOrCreatePlayerWithOptions(playerId, name, avatar, sharedTreasuryDefault, deferStarterGrant, deterministicCrewId);
                AdvanceOp(nextOpId);
                if (created != null && created.CrewId != Guid.Empty)
                {
                    crewChange = BuildCrewChangedContext(playerId, created.Name ?? name, Guid.Empty, "", created.CrewId, "player_created");
                }
            }
            if (crewChange != null)
                PluginHooks?.NotifyPlayerCrewChanged(crewChange);
            return created;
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

                _replayingWal = true;
                try
                {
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
                            byte targetMode = ms.Position < ms.Length ? br.ReadByte() : (byte)0;
                            ApplyBalanceDelta(pid, cur, delta, record.OperationId, targetMode);
                            break;
                        }
                        case 10:
                        {
                            Guid pid = new Guid(br.ReadBytes(16));
                            string pName = br.ReadString();
                            string pAvatar = br.ReadString();
                            bool sharedTreasury = ms.Position < ms.Length && br.ReadBoolean();
                            bool deferStarter = ms.Position < ms.Length && br.ReadBoolean();
                            Guid explicitCrewId = (ms.Position + 16 <= ms.Length) ? new Guid(br.ReadBytes(16)) : Guid.Empty;
                            _db.GetOrCreatePlayerWithOptions(pid, pName, pAvatar, sharedTreasury, deferStarter, explicitCrewId);
                            AdvanceOp(record.OperationId);
                            break;
                        }
                        case 11:
                        {
                            ReplayCrewMutation(br, ms, record.OperationId);
                            break;
                        }
                        case 12:
                        {
                            ReplayCrewMissionMutation(br, record.OperationId);
                            break;
                        }
                    }
                }
                }
                finally
                {
                    _replayingWal = false;
                }
            }
        }

        private static int ReadCheckedWalCount(BinaryReader br, Stream stream, int maxCount, int elemBytes, string context)
        {
            if (stream.Length - stream.Position < sizeof(int))
                throw new InvalidDataException("Truncated " + context + " count.");
            int count = br.ReadInt32();
            long remaining = stream.Length - stream.Position;
            if (count < 0 || count > maxCount || (long)count * elemBytes > remaining)
                throw new InvalidDataException(context + " count out of bounds: " + count);
            return count;
        }

        private static bool IsFiniteFloat(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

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
                int[] sw = ResolveActiveWallet(s, out _);
                int[] rw = ResolveActiveWallet(r, out _);
                if (!ReferenceEquals(sw, rw) && currency >= 0 && currency < 4)
                {
                    sw[currency] = Math.Max(0, SaturatingAdd(sw[currency], -amount));
                    rw[currency] = SaturatingAdd(rw[currency], amount);
                }
            }
            AdvanceOp(opId);
        }

        private void ApplyShopBuy(Guid buyerId, int portId, string merchantKey, int slotKey, int price, int currency, uint itemId, int prefab, Vector3 pos, ulong opId)
        {
            if (_db.Players.TryGetValue(buyerId, out PlayerRecord buyer))
                ResolveActiveWallet(buyer, out _)[currency] -= price;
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
            AssignPurchase(_db.Items[itemId], buyerId, false);
            if (itemId >= _db.NextItemId) _db.NextItemId = itemId + 1u;
            AdvanceOp(opId);
        }

        private void ApplyBoatPurchase(Guid buyerId, int portId, int berthKey, Guid vesselId, ushort boatIdx, int prefab, int price, int currency, Vector3 pos, ulong opId)
        {
            Guid crewId = Guid.Empty;
            Guid originalOwner = buyerId;
            if (_db.Players.TryGetValue(buyerId, out PlayerRecord buyer))
            {
                ResolveActiveWallet(buyer, out CrewRecord sharedCrew)[currency] -= price;
                crewId = buyer.CrewId;
                if (sharedCrew != null) originalOwner = Guid.Empty;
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
                OriginalOwnerPlayerId = originalOwner,
                RealPos = pos,
                SimState = VesselSimState.Parked,
            };
            _db.Vessels[vesselId] = vessel;
            _db.VesselByBoatIndex[boatIdx] = vesselId;
            if (boatIdx < WorldDatabase.FirstClonedBoatIndex && boatIdx >= _db.NextBoatIndex)
                _db.NextBoatIndex = (ushort)(boatIdx + 1);
            if (crewId != Guid.Empty && _db.Crews.TryGetValue(crewId, out CrewRecord crew) && !crew.OwnedVesselIds.Contains(vesselId))
                crew.OwnedVesselIds.Add(vesselId);
            AdvanceOp(opId);
        }

        private void ApplyShipyardRefit(Guid playerId, Guid vesselId, int cost, int currency, uint generation, int[] parts, int[] colors, ulong opId)
        {
            if (_db.Players.TryGetValue(playerId, out PlayerRecord p))
                ResolveActiveWallet(p, out _)[currency] -= cost;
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
            if (currency >= 0 && currency < 4 && _db.Players.TryGetValue(sellerId, out PlayerRecord seller))
            {
                int[] w = ResolveActiveWallet(seller, out _);
                w[currency] = Math.Max(0, SaturatingAdd(w[currency], totalPayout));
            }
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
                AssignPurchase(_db.Items[id], playerId, true);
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
                        {
                            int[] w = ResolveActiveWallet(p, out _);
                            w[contract.CurrencyIndex] = SaturatingAdd(w[contract.CurrencyIndex], contract.TotalPrice);
                        }
                        int repIdx = ((contract.DestinationPortId % 8) + 8) % 8;
                        p.Reputation[repIdx] = SaturatingAdd(p.Reputation[repIdx], 10);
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
                foreach (uint source in consumedIds)
                {
                    if (!_db.Items.TryGetValue(source, out ItemRecord input) || input.AccessMode == ItemAccessMode.Public) continue;
                    SetAccess(_db.Items[id], input.AccessMode, input.AccessMode == ItemAccessMode.Crew ? input.OwnerCrewId : input.OwnerPlayerId);
                    break;
                }
                if (id >= _db.NextItemId) _db.NextItemId = id + 1u;
            }
            AdvanceOp(opId);
        }

        private static int SaturatingAdd(int a, int b)
        {
            long sum = (long)a + b;
            if (sum > int.MaxValue) return int.MaxValue;
            if (sum < int.MinValue) return int.MinValue;
            return (int)sum;
        }

        private void ApplyBalanceDelta(Guid playerId, int currencyIndex, int deltaAmount, ulong opId, byte targetMode = 0)
        {
            if (currencyIndex >= 0 && currencyIndex < 4 && _db.Players.TryGetValue(playerId, out PlayerRecord p))
            {
                int[] target = TryResolveExplicitWalletTarget(p, targetMode);
                if (target != null && currencyIndex < target.Length)
                    target[currencyIndex] = Math.Max(0, SaturatingAdd(target[currencyIndex], deltaAmount));
            }
            AdvanceOp(opId);
        }

        // ------------------------------------------------------------------
        // Crews, Spawn Allocation, Personal Reserve & Crew Mission WAL Ops
        // ------------------------------------------------------------------

        private enum CrewMutationSubOp : byte
        {
            CompleteInitialSpawn = 1,
            CreateOrRename = 2,
            JoinCrew = 3,
            LeaveToSolo = 4,
            PromoteLeader = 5,
            SetSharedTreasury = 6,
            DepositToTreasury = 7,
            AssignVesselToCrew = 8,
            TeleportPlayerToVessel = 9,
            ReconcileSingleCrewPlayer = 10,
            RegisterSceneVessel = 11,
            DemoteGlobalSingleCrew = 12,
            ResetPlayer = 13,
            SyncPlayerReputation = 14,
            ClaimStarterSet = 15,
            PurchaseHouse = 16,
            SellVessel = 17,
            RenameVessel = 18,
            WithdrawFromTreasury = 19,
            ApplyCrewReputation = 20,
            PurchaseCloneVessel = 21,
            ApplyVesselRefit = 22,
            TransferVesselToCrew = 23,
            UnlockOnsen = 24,
            ClaimStarterBoat = 25,
            StoreIdleStarterVessel = 26,
            RestoreStoredVessel = 27,
            CreditMissionReward = 28,
            TeamPolicy = 29,
            TeamApplication = 30,
            ItemAccess = 31,
            JoinAndCancel = 32,
            LeaveAndDisband = 33,
            VesselAccess = 34,
            AdminVessel = 35,
        }

        public bool ReconcileWorldForSoloTeamsMode(long nowUtcMs)
        {
            lock (_txLock)
            {
                if (IsSingleCrewMode) return false;
                var globalCrewIds = new List<Guid>();
                foreach (var c in _db.Crews.Values)
                {
                    if (c != null && c.IsGlobalSingleCrew)
                        globalCrewIds.Add(c.CrewId);
                }
                if (globalCrewIds.Count == 0) return false;

                for (int i = 0; i < globalCrewIds.Count; i++)
                {
                    Guid gcid = globalCrewIds[i];
                    CommitCrewMutation(Guid.Empty, CrewMutationSubOp.DemoteGlobalSingleCrew, nowUtcMs, bw =>
                    {
                        bw.Write(gcid.ToByteArray());
                    }, () => ApplyDemoteGlobalSingleCrew(gcid));
                }
                return true;
            }
        }

        public bool ReconcilePlayerForSingleCrewMode(Guid playerId, long nowUtcMs)
        {
            PlayerCrewChangedContext crewChange = null;
            lock (_txLock)
            {
                if (!IsSingleCrewMode || !_db.Players.TryGetValue(playerId, out PlayerRecord pr))
                    return false;
                CrewRecord global = _db.GetOrCreateGlobalSingleCrew();
                if (pr.CrewId == global.CrewId && global.UseSharedTreasury)
                    return false;
                Guid prevCrewId = pr.CrewId;
                string prevCrewName = _db.Crews.TryGetValue(prevCrewId, out CrewRecord prevCrewObj) ? (prevCrewObj?.Name ?? "") : "";
                CommitCrewMutation(playerId, CrewMutationSubOp.ReconcileSingleCrewPlayer, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(global.CrewId.ToByteArray());
                }, () => ApplyReconcileSingleCrewPlayer(playerId, global.CrewId));
                if (prevCrewId != pr.CrewId)
                {
                    crewChange = BuildCrewChangedContext(playerId, pr.Name, prevCrewId, prevCrewName, pr.CrewId, "reconcile_single_crew");
                }
            }
            if (crewChange != null)
                PluginHooks?.NotifyPlayerCrewChanged(crewChange);
            return true;
        }

        public bool CompleteInitialPlayerSpawn(
            Guid playerId,
            int kind,
            int region,
            Guid requestedVesselId,
            long nowUtcMs,
            out bool createdNewVessel,
            out VesselRecord affectedVessel,
            bool preserveExistingWorldSpawn = false)
        {
            createdNewVessel = false;
            affectedVessel = null;
            PlayerCrewChangedContext crewChange = null;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr))
                    return false;
                if (pr.HasCompletedInitialSpawn)
                {
                    if (pr.SupportVesselId != Guid.Empty)
                        _db.Vessels.TryGetValue(pr.SupportVesselId, out affectedVessel);
                    return true;
                }

                int clampedRegion = Math.Max(0, Math.Min(2, region));
                WorldDatabase.GetRegionStarterSpec(
                    clampedRegion,
                    out ushort primaryBoatIndex,
                    out Vector3 boatPos,
                    out Quaternion boatRot,
                    out Vector3 dockPos,
                    out Quaternion dockRot,
                    out int[] starterCurrency,
                    out string sceneKey,
                    out _,
                    out _,
                    out _);

                bool isSingle = IsSingleCrewMode;
                Guid allocatedVesselId = Guid.NewGuid();
                ushort allocatedBoatIndex = 0;
                int prefabIdx = primaryBoatIndex;
                Vector3 vesselPos = boatPos;
                Quaternion vesselRot = boatRot;
                bool createVessel = false;
                bool replaceUntouchedStarter = false;
                Guid removeUntouchedStarterId = Guid.Empty;
                bool anchorSet = false;
                float anchorLength = 0f;
                bool needsInitialDockMooring = false;
                bool claimExistingUnowned = false;
                Guid claimVesselId = Guid.Empty;
                bool spawnAboardVessel = false;
                Guid spawnVesselId = Guid.Empty;
                ushort spawnBoatIdx = 0;
                Vector3 spawnPos = dockPos;
                Quaternion spawnRot = dockRot;
                bool claimAllUnowned = false;
                bool markImportedClaimed = false;
                bool grantStarterBoat = false;
                var starterRep = new int[4];
                int[] chosenCurrency = (int[])starterCurrency.Clone();

                int anyOtherSpawned = 0;
                foreach (var other in _db.Players.Values)
                {
                    if (other.PlayerId != playerId && other.HasCompletedInitialSpawn)
                    {
                        anyOtherSpawned = 1;
                        break;
                    }
                }

                bool hasImportedValues = false;
                if (!_db.IsNewWorld && !_db.ImportedCurrencyClaimed)
                {
                    if (_db.ImportedPlayerCurrency != null)
                    {
                        for (int i = 0; i < 4; i++)
                            if (_db.ImportedPlayerCurrency[i] != 0) { hasImportedValues = true; break; }
                    }
                    if (!hasImportedValues && _db.ImportedPlayerReputation != null)
                    {
                        for (int i = 0; i < 4; i++)
                            if (_db.ImportedPlayerReputation[i] != 0) { hasImportedValues = true; break; }
                    }
                }

                if (!_db.IsNewWorld && preserveExistingWorldSpawn && _db.Vessels.Count > 0)
                {
                    bool reclaimingOrphanedImport = !isSingle && HasOrphanedImportedAssetsLocked();
                    if (!_db.ImportedCurrencyClaimed && (anyOtherSpawned == 0 || reclaimingOrphanedImport))
                    {
                        if (hasImportedValues)
                        {
                            for (int i = 0; i < 4; i++)
                            {
                                chosenCurrency[i] = _db.ImportedPlayerCurrency != null ? _db.ImportedPlayerCurrency[i] : 0;
                                starterRep[i] = _db.ImportedPlayerReputation != null ? _db.ImportedPlayerReputation[i] : 0;
                            }
                        }
                        markImportedClaimed = true;
                    }
                    if (_db.DefaultSpawnPos != Vector3.zero)
                    {
                        spawnPos = _db.DefaultSpawnPos;
                        spawnRot = _db.DefaultSpawnRot;
                    }
                    if (kind == 1 && requestedVesselId != Guid.Empty &&
                        _db.Vessels.TryGetValue(requestedVesselId, out VesselRecord joinImpVessel) &&
                        joinImpVessel != null && !joinImpVessel.IsStored)
                    {
                        spawnAboardVessel = true;
                        spawnVesselId = joinImpVessel.VesselId;
                        spawnBoatIdx = joinImpVessel.BoatIndex;
                        spawnPos = new Vector3(0f, 1.8f, 0f);
                        spawnRot = Quaternion.identity;
                        affectedVessel = joinImpVessel;
                    }
                    else if (!isSingle && (anyOtherSpawned == 0 || reclaimingOrphanedImport))
                    {
                        claimAllUnowned = true;
                        grantStarterBoat = true;
                        if (!_db.ImportedCurrencyClaimed)
                            markImportedClaimed = true;
                    }
                }
                else
                {
                    VesselRecord singleUntouchedStarter = null;
                    bool starterAlreadyClaimed = isSingle && _db.GetOrCreateGlobalSingleCrew().StarterGrantClaimed;
                    if (_db.IsNewWorld && anyOtherSpawned == 0 && _db.Vessels.Count == 1 && !starterAlreadyClaimed)
                    {
                        foreach (var v in _db.Vessels.Values)
                        {
                            if (!v.IsStored && (v.OwnerCrewId == Guid.Empty || (isSingle && v.BoatIndex != primaryBoatIndex)))
                                singleUntouchedStarter = v;
                        }
                    }

                    if (isSingle)
                    {
                        _db.GetOrCreateGlobalSingleCrew();
                        if (kind == 1 && requestedVesselId != Guid.Empty &&
                            _db.Vessels.TryGetValue(requestedVesselId, out VesselRecord joinVessel) &&
                            joinVessel != null && !joinVessel.IsStored)
                        {
                            spawnAboardVessel = true;
                            spawnVesselId = joinVessel.VesselId;
                            spawnBoatIdx = joinVessel.BoatIndex;
                            spawnPos = new Vector3(0f, 1.8f, 0f);
                            spawnRot = Quaternion.identity;
                            affectedVessel = joinVessel;
                        }
                        else if (singleUntouchedStarter != null && singleUntouchedStarter.BoatIndex != primaryBoatIndex)
                        {
                            replaceUntouchedStarter = true;
                            claimVesselId = singleUntouchedStarter.VesselId;
                            allocatedBoatIndex = primaryBoatIndex;
                            prefabIdx = primaryBoatIndex;
                            vesselPos = boatPos;
                            vesselRot = boatRot;
                            needsInitialDockMooring = true;
                            grantStarterBoat = true;
                            affectedVessel = singleUntouchedStarter;
                        }
                    }
                    else if (kind == 1 && requestedVesselId != Guid.Empty &&
                             _db.Vessels.TryGetValue(requestedVesselId, out VesselRecord guestJoinVessel) &&
                             guestJoinVessel != null && !guestJoinVessel.IsStored)
                    {
                        // SoloTeams: join an online player's active boat as a guest without creating a starter boat
                        // or consuming the player's one-time starter boat grant.
                        spawnAboardVessel = true;
                        spawnVesselId = guestJoinVessel.VesselId;
                        spawnBoatIdx = guestJoinVessel.BoatIndex;
                        spawnPos = new Vector3(0f, 1.8f, 0f);
                        spawnRot = Quaternion.identity;
                        grantStarterBoat = false;
                        affectedVessel = guestJoinVessel;
                    }
                    else
                    {
                        if (singleUntouchedStarter != null && singleUntouchedStarter.BoatIndex != primaryBoatIndex)
                            removeUntouchedStarterId = singleUntouchedStarter.VesselId;

                        _db.TryGetVesselByBoatIndex(primaryBoatIndex, out VesselRecord existingPrimary);
                        bool nearRegionPier = existingPrimary != null &&
                            !existingPrimary.IsStored &&
                            (existingPrimary.RealPos - boatPos).sqrMagnitude <= 250f * 250f;
                        bool assignNewStarterPose = false;
                        if (existingPrimary == null || existingPrimary.VesselId == removeUntouchedStarterId)
                        {
                            createVessel = true;
                            createdNewVessel = true;
                            allocatedBoatIndex = primaryBoatIndex;
                            prefabIdx = primaryBoatIndex;
                            grantStarterBoat = true;
                            assignNewStarterPose = true;
                        }
                        else if (existingPrimary.OwnerCrewId == Guid.Empty && nearRegionPier)
                        {
                            claimExistingUnowned = true;
                            claimVesselId = existingPrimary.VesselId;
                            needsInitialDockMooring = existingPrimary.Moorings.Count == 0 && !existingPrimary.AnchorSet;
                            grantStarterBoat = true;
                            affectedVessel = existingPrimary;
                        }
                        else
                        {
                            createVessel = true;
                            createdNewVessel = true;
                            allocatedBoatIndex = _db.AllocateClonedBoatIndex();
                            if (allocatedBoatIndex < WorldDatabase.FirstClonedBoatIndex)
                            {
                                createdNewVessel = false;
                                return false;
                            }
                            prefabIdx = primaryBoatIndex;
                            grantStarterBoat = true;
                            assignNewStarterPose = true;
                        }

                        if (assignNewStarterPose)
                        {
                            if (_db.TryFindFreeStarterPierBerth(clampedRegion, out WorldDatabase.StarterPierBerth pierBerth))
                            {
                                vesselPos = pierBerth.BoatPos;
                                vesselRot = pierBerth.BoatRot;
                                anchorSet = false;
                                anchorLength = 0f;
                                needsInitialDockMooring = true;
                                spawnAboardVessel = false;
                                spawnVesselId = Guid.Empty;
                                spawnBoatIdx = 0;
                                spawnPos = pierBerth.PlayerDockPos;
                                spawnRot = pierBerth.PlayerDockRot;
                            }
                            else
                            {
                                vesselPos = _db.FindHarbourAnchoragePose(clampedRegion);
                                vesselRot = boatRot;
                                anchorSet = true;
                                anchorLength = 0.35f;
                                needsInitialDockMooring = false;
                                spawnAboardVessel = true;
                                spawnVesselId = allocatedVesselId;
                                spawnBoatIdx = allocatedBoatIndex;
                                spawnPos = new Vector3(0f, 1.8f, 0f);
                                spawnRot = Quaternion.identity;
                            }
                        }
                    }
                }

                Guid prevCrewId = pr.CrewId;
                string prevCrewName = _db.Crews.TryGetValue(prevCrewId, out CrewRecord prevCrewObj) ? (prevCrewObj?.Name ?? "") : "";
                if ((_db.Vessels.TryGetValue(claimVesselId, out var held) && held.AdminStored) ||
                    (_db.Vessels.TryGetValue(removeUntouchedStarterId, out var removed) && removed.AdminStored)) return false;
                CommitCrewMutation(playerId, CrewMutationSubOp.CompleteInitialSpawn, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(isSingle);
                    bw.Write(clampedRegion);
                    bw.Write(sceneKey);
                    for (int i = 0; i < 4; i++) bw.Write(chosenCurrency[i]);
                    bw.Write(removeUntouchedStarterId.ToByteArray());
                    bw.Write(replaceUntouchedStarter);
                    bw.Write(claimExistingUnowned);
                    bw.Write(claimVesselId.ToByteArray());
                    bw.Write(createVessel);
                    bw.Write(allocatedVesselId.ToByteArray());
                    bw.Write(allocatedBoatIndex);
                    bw.Write(prefabIdx);
                    bw.Write(vesselPos.x); bw.Write(vesselPos.y); bw.Write(vesselPos.z);
                    bw.Write(vesselRot.x); bw.Write(vesselRot.y); bw.Write(vesselRot.z); bw.Write(vesselRot.w);
                    bw.Write(anchorSet);
                    bw.Write(anchorLength);
                    bw.Write(needsInitialDockMooring);
                    bw.Write(spawnAboardVessel);
                    bw.Write(spawnVesselId.ToByteArray());
                    bw.Write(spawnBoatIdx);
                    bw.Write(spawnPos.x); bw.Write(spawnPos.y); bw.Write(spawnPos.z);
                    bw.Write(spawnRot.x); bw.Write(spawnRot.y); bw.Write(spawnRot.z); bw.Write(spawnRot.w);
                    bw.Write(claimAllUnowned);
                    bw.Write(markImportedClaimed);
                    for (int i = 0; i < 4; i++) bw.Write(starterRep[i]);
                    bw.Write(grantStarterBoat);
                }, () => ApplyCompleteInitialSpawn(
                    playerId, isSingle, clampedRegion, sceneKey, chosenCurrency,
                    removeUntouchedStarterId, replaceUntouchedStarter, claimExistingUnowned, claimVesselId,
                    createVessel, allocatedVesselId, allocatedBoatIndex, prefabIdx,
                    vesselPos, vesselRot, anchorSet, anchorLength, needsInitialDockMooring,
                    spawnAboardVessel, spawnVesselId, spawnBoatIdx, spawnPos, spawnRot,
                    claimAllUnowned, markImportedClaimed, starterRep, grantStarterBoat));

                if (createVessel && _db.Vessels.TryGetValue(allocatedVesselId, out VesselRecord createdV))
                    affectedVessel = createdV;
                else if (replaceUntouchedStarter && _db.Vessels.TryGetValue(claimVesselId, out VesselRecord replacedV))
                    affectedVessel = replacedV;
                if (prevCrewId != pr.CrewId)
                {
                    crewChange = BuildCrewChangedContext(playerId, pr.Name, prevCrewId, prevCrewName, pr.CrewId, "initial_spawn");
                }
            }
            if (crewChange != null)
                PluginHooks?.NotifyPlayerCrewChanged(crewChange);
            return true;
        }

        public bool CreateOrRenameCrew(Guid actorPlayerId, string rawName, bool enableSharedTreasury, long nowUtcMs, out string error)
        {
            error = null;
            lock (_txLock)
            {
                if (IsSingleCrewMode)
                {
                    error = "Teams cannot be edited in single_crew mode.";
                    return false;
                }
                if (!_db.Players.TryGetValue(actorPlayerId, out PlayerRecord actor) ||
                    !_db.Crews.TryGetValue(actor.CrewId, out CrewRecord crew))
                {
                    error = "Player crew not found.";
                    return false;
                }
                if (crew.IsExplicitTeam && crew.MemberPlayerIds.Count > 1 &&
                    crew.LeaderPlayerId != Guid.Empty && crew.LeaderPlayerId != actorPlayerId)
                {
                    error = "Only the crew leader can rename the team.";
                    return false;
                }

                string clean = (rawName ?? "").Trim();
                if (clean.Length == 0) clean = (actor.Name ?? "Sailor") + "'s Crew";
                if (clean.Length > 40) clean = clean.Substring(0, 40);

                CommitCrewMutation(actorPlayerId, CrewMutationSubOp.CreateOrRename, nowUtcMs, bw =>
                {
                    bw.Write(crew.CrewId.ToByteArray());
                    bw.Write(actorPlayerId.ToByteArray());
                    bw.Write(clean);
                    bw.Write(enableSharedTreasury);
                }, () => ApplyCreateOrRenameCrew(crew.CrewId, actorPlayerId, clean, enableSharedTreasury));
                return true;
            }
        }

        public bool JoinCrew(Guid playerId, Guid targetCrewId, long nowUtcMs, out string error)
        {
            error = null;
            PlayerCrewChangedContext crewChange = null;
            lock (_txLock)
            {
                if (IsSingleCrewMode)
                {
                    error = "All players already belong to the server crew.";
                    return false;
                }
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord player) ||
                    !_db.Crews.TryGetValue(targetCrewId, out CrewRecord targetCrew))
                {
                    error = "Target crew no longer exists.";
                    return false;
                }
                if (player.CrewId == targetCrewId)
                    return true;

                Guid prevCrewId = player.CrewId;
                string prevCrewName = _db.Crews.TryGetValue(prevCrewId, out CrewRecord prevCrewObj) ? (prevCrewObj?.Name ?? "") : "";
                if (targetCrew.MemberPlayerIds.Count >= CrewRosterStateMsg.MaxMembers)
                {
                    error = "Team is full.";
                    return false;
                }
                CommitCrewMutation(playerId, CrewMutationSubOp.JoinAndCancel, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(targetCrewId.ToByteArray());
                }, () => ApplyJoinCrew(playerId, targetCrewId, true));
                if (prevCrewId != player.CrewId)
                {
                    crewChange = BuildCrewChangedContext(playerId, player.Name, prevCrewId, prevCrewName, player.CrewId, "join_crew");
                }
            }
            if (crewChange != null)
                PluginHooks?.NotifyPlayerCrewChanged(crewChange);
            return true;
        }

        public bool LeaveCrewToSolo(Guid actorPlayerId, Guid departingPlayerId, bool bypassLeaderCheck, long nowUtcMs, out string error)
        {
            error = null;
            PlayerCrewChangedContext crewChange = null;
            lock (_txLock)
            {
                if (IsSingleCrewMode && !bypassLeaderCheck)
                {
                    error = "Cannot leave the global crew in single_crew mode.";
                    return false;
                }
                if (!_db.Players.TryGetValue(departingPlayerId, out PlayerRecord departing) ||
                    !_db.Crews.TryGetValue(departing.CrewId, out CrewRecord oldCrew))
                {
                    error = "Crew member not found.";
                    return false;
                }
                if (oldCrew.IsGlobalSingleCrew)
                {
                    error = "Cannot leave the global crew in single_crew mode.";
                    return false;
                }
                bool isKick = actorPlayerId != departingPlayerId;
                if (isKick && !bypassLeaderCheck)
                {
                    if (actorPlayerId == Guid.Empty ||
                        !_db.Players.TryGetValue(actorPlayerId, out PlayerRecord actor) ||
                        actor.CrewId != oldCrew.CrewId ||
                        (oldCrew.LeaderPlayerId != Guid.Empty && oldCrew.LeaderPlayerId != actorPlayerId))
                    {
                        error = "Only the crew leader can kick members.";
                        return false;
                    }
                }
                if (!oldCrew.IsExplicitTeam && oldCrew.MemberPlayerIds.Count <= 1)
                {
                    error = "Player is already solo.";
                    return false;
                }

                Guid prevCrewId = departing.CrewId;
                string prevCrewName = oldCrew.Name ?? "";
                Guid newSoloCrewId = Guid.NewGuid();
                string soloName = (departing.Name ?? "Sailor") + "'s Crew";
                CommitCrewMutation(actorPlayerId, CrewMutationSubOp.LeaveAndDisband, nowUtcMs, bw =>
                {
                    bw.Write(departingPlayerId.ToByteArray());
                    bw.Write(newSoloCrewId.ToByteArray());
                    bw.Write(soloName);
                }, () => ApplyLeaveCrewToSolo(departingPlayerId, newSoloCrewId, soloName, true));
                if (prevCrewId != departing.CrewId)
                {
                    string reason = actorPlayerId == Guid.Empty ? "admin_leave" : (isKick ? "kick_crew" : "leave_crew");
                    crewChange = BuildCrewChangedContext(departingPlayerId, departing.Name, prevCrewId, prevCrewName, departing.CrewId, reason);
                }
            }
            if (crewChange != null)
                PluginHooks?.NotifyPlayerCrewChanged(crewChange);
            return true;
        }

        public bool PromoteCrewLeader(Guid actorPlayerId, Guid targetPlayerId, bool bypassLeaderCheck, long nowUtcMs, out string error)
        {
            error = null;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(targetPlayerId, out PlayerRecord target) ||
                    !_db.Crews.TryGetValue(target.CrewId, out CrewRecord crew))
                {
                    error = "Target member not found.";
                    return false;
                }
                if (!bypassLeaderCheck &&
                    (actorPlayerId == Guid.Empty ||
                     !_db.Players.TryGetValue(actorPlayerId, out PlayerRecord actor) ||
                     actor.CrewId != crew.CrewId ||
                     (crew.LeaderPlayerId != Guid.Empty && crew.LeaderPlayerId != actorPlayerId)))
                {
                    error = "Only the crew leader can promote a member.";
                    return false;
                }

                CommitCrewMutation(targetPlayerId, CrewMutationSubOp.PromoteLeader, nowUtcMs, bw =>
                {
                    bw.Write(crew.CrewId.ToByteArray());
                    bw.Write(targetPlayerId.ToByteArray());
                }, () => ApplyPromoteLeader(crew.CrewId, targetPlayerId));
                return true;
            }
        }

        public bool SetCrewSharedTreasury(Guid actorPlayerId, Guid crewId, bool sharedTreasury, bool bypassLeaderCheck, long nowUtcMs, out string error)
        {
            error = null;
            lock (_txLock)
            {
                if (IsSingleCrewMode && !sharedTreasury)
                {
                    error = "Single crew mode requires shared treasury.";
                    return false;
                }
                if (!_db.Crews.TryGetValue(crewId, out CrewRecord crew))
                {
                    error = "Crew not found.";
                    return false;
                }
                if (sharedTreasury && !crew.IsExplicitTeam && !crew.IsGlobalSingleCrew && crew.MemberPlayerIds.Count <= 1)
                {
                    error = "Solo non-team crews cannot enable shared treasury.";
                    return false;
                }
                if (!bypassLeaderCheck)
                {
                    if (actorPlayerId == Guid.Empty ||
                        !_db.Players.TryGetValue(actorPlayerId, out PlayerRecord actor) ||
                        actor.CrewId != crewId ||
                        (crew.LeaderPlayerId != Guid.Empty && crew.LeaderPlayerId != actorPlayerId))
                    {
                        error = "Only the crew leader can toggle shared treasury.";
                        return false;
                    }
                }

                CommitCrewMutation(actorPlayerId != Guid.Empty ? actorPlayerId : crew.LeaderPlayerId, CrewMutationSubOp.SetSharedTreasury, nowUtcMs, bw =>
                {
                    bw.Write(crew.CrewId.ToByteArray());
                    bw.Write(sharedTreasury);
                }, () => ApplySetCrewSharedTreasury(crew.CrewId, sharedTreasury));
                return true;
            }
        }

        public bool ResetPlayer(Guid playerId, long nowUtcMs, out string summary, out string error)
            => ResetPlayer(playerId, null, nowUtcMs, out summary, out error);

        public bool ResetPlayer(Guid playerId, Predicate<ushort> isBoatBusyExternal, long nowUtcMs, out string summary, out string error)
        {
            summary = "";
            error = null;
            if (playerId == Guid.Empty)
            {
                error = "Invalid player ID.";
                return false;
            }

            PlayerCrewChangedContext crewChange = null;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr))
                {
                    error = "Player record not found.";
                    return false;
                }

                var removeVessels = new List<Guid>();
                var unclaimVessels = new List<Guid>();
                bool disbandsCrew = false;
                if (_db.Crews.TryGetValue(pr.CrewId, out CrewRecord crew) && crew != null && !crew.IsGlobalSingleCrew)
                {
                    int otherMembers = 0;
                    for (int i = 0; i < crew.MemberPlayerIds.Count; i++)
                    {
                        if (crew.MemberPlayerIds[i] != playerId)
                            otherMembers++;
                    }
                    disbandsCrew = otherMembers == 0;
                }
                foreach (var vessel in _db.Vessels.Values)
                    if (vessel.AdminStored && (vessel.OriginalOwnerPlayerId == playerId ||
                        (disbandsCrew && vessel.OwnerCrewId == crew.CrewId)))
                    {
                        error = "Restore the administratively stored vessel before resetting this profile.";
                        return false;
                    }
                if (disbandsCrew)
                {
                    {
                        var ownedCandidates = new List<Guid>(crew.OwnedVesselIds.Count);
                        for (int i = 0; i < crew.OwnedVesselIds.Count; i++)
                        {
                            Guid vid = crew.OwnedVesselIds[i];
                            if (vid != Guid.Empty && !ownedCandidates.Contains(vid))
                                ownedCandidates.Add(vid);
                        }
                        foreach (VesselRecord dvr in _db.Vessels.Values)
                        {
                            if (dvr != null && dvr.OwnerCrewId == crew.CrewId && !ownedCandidates.Contains(dvr.VesselId))
                                ownedCandidates.Add(dvr.VesselId);
                        }

                        for (int i = 0; i < ownedCandidates.Count; i++)
                        {
                            Guid vid = ownedCandidates[i];
                            if (!_db.Vessels.TryGetValue(vid, out VesselRecord vr))
                                continue;

                            bool inUse = vr.SimState != VesselSimState.Parked ||
                                         vr.AssignedBubbleId != 0 ||
                                         (isBoatBusyExternal != null && isBoatBusyExternal(vr.BoatIndex));
                            if (!inUse)
                            {
                                foreach (var other in _db.Players.Values)
                                {
                                    if (other.PlayerId != playerId &&
                                        other.SupportKind == SupportAnchorKind.Vessel &&
                                        other.SupportVesselId == vid)
                                    {
                                        inUse = true;
                                        break;
                                    }
                                }
                            }

                            if (!inUse && vr.BoatIndex >= WorldDatabase.FirstClonedBoatIndex)
                            {
                                if (!removeVessels.Contains(vid)) removeVessels.Add(vid);
                            }
                            else
                            {
                                if (!unclaimVessels.Contains(vid)) unclaimVessels.Add(vid);
                            }
                        }
                    }
                }

                Guid prevCrewId = pr.CrewId;
                string prevCrewName = (prevCrewId != Guid.Empty && _db.Crews.TryGetValue(prevCrewId, out CrewRecord prevCrewObj))
                    ? (prevCrewObj?.Name ?? "")
                    : "";
                string targetName = string.IsNullOrWhiteSpace(pr.Name) ? playerId.ToString("N") : SanitizePlayerName(pr.Name);
                CommitCrewMutation(playerId, CrewMutationSubOp.ResetPlayer, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(removeVessels.Count);
                    for (int i = 0; i < removeVessels.Count; i++) bw.Write(removeVessels[i].ToByteArray());
                    bw.Write(unclaimVessels.Count);
                    for (int i = 0; i < unclaimVessels.Count; i++) bw.Write(unclaimVessels[i].ToByteArray());
                }, () => ApplyResetPlayer(playerId, removeVessels, unclaimVessels));

                if (prevCrewId != Guid.Empty)
                {
                    crewChange = new PlayerCrewChangedContext
                    {
                        PlayerId = playerId,
                        PlayerName = targetName,
                        PreviousCrewId = prevCrewId,
                        PreviousCrewName = prevCrewName,
                        NewCrewId = Guid.Empty,
                        NewCrewName = "",
                        Reason = "reset_player",
                    };
                }

                summary = "Reset character \"" + targetName + "\" (" + playerId.ToString("N") + ")" +
                          ", removedClonedBoats=" + removeVessels.Count +
                          ", unclaimedBoats=" + unclaimVessels.Count + ".";
            }
            if (crewChange != null)
                PluginHooks?.NotifyPlayerCrewChanged(crewChange);
            return true;
        }

        private PlayerCrewChangedContext BuildCrewChangedContext(
            Guid playerId,
            string fallbackPlayerName,
            Guid prevCrewId,
            string prevCrewName,
            Guid newCrewId,
            string reason)
        {
            string pName = fallbackPlayerName ?? "";
            if (_db.Players.TryGetValue(playerId, out PlayerRecord pRec) && pRec != null && !string.IsNullOrWhiteSpace(pRec.Name))
                pName = pRec.Name;
            string oldName = prevCrewName ?? "";
            if (string.IsNullOrEmpty(oldName) && prevCrewId != Guid.Empty && _db.Crews.TryGetValue(prevCrewId, out CrewRecord oldC) && oldC != null)
                oldName = oldC.Name ?? "";
            string newName = "";
            if (newCrewId != Guid.Empty && _db.Crews.TryGetValue(newCrewId, out CrewRecord newC) && newC != null)
                newName = newC.Name ?? "";

            return new PlayerCrewChangedContext
            {
                PlayerId = playerId,
                PlayerName = pName,
                PreviousCrewId = prevCrewId,
                PreviousCrewName = oldName,
                NewCrewId = newCrewId,
                NewCrewName = newName,
                Reason = reason ?? "",
            };
        }

        public bool DepositReserveToTreasury(Guid playerId, int currencyRegion, int amount, long nowUtcMs, out int depositedAmount, out string error)
        {
            depositedAmount = 0;
            error = null;
            lock (_txLock)
            {
                if (currencyRegion < 0 || currencyRegion >= 4 || amount <= 0)
                {
                    error = "Invalid deposit amount.";
                    return false;
                }
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr) ||
                    !_db.Crews.TryGetValue(pr.CrewId, out CrewRecord crew))
                {
                    error = "Player or crew not found.";
                    return false;
                }
                if (!((IsSingleCrewMode && crew.IsGlobalSingleCrew) || (crew.UseSharedTreasury && (crew.IsExplicitTeam || crew.IsGlobalSingleCrew || crew.MemberPlayerIds.Count > 1))))
                {
                    error = "Join or enable shared crew treasury before depositing.";
                    return false;
                }
                int available = pr.PersonalReserve != null && currencyRegion < pr.PersonalReserve.Length ? pr.PersonalReserve[currencyRegion] : 0;
                if (available <= 0)
                {
                    error = "No personal reserve in this currency.";
                    return false;
                }
                int dep = Math.Min(amount, available);
                if ((long)crew.Treasury[currencyRegion] + dep > int.MaxValue)
                    dep = Math.Max(0, int.MaxValue - crew.Treasury[currencyRegion]);
                if (dep <= 0)
                {
                    error = "Treasury cannot hold more currency.";
                    return false;
                }
                depositedAmount = dep;

                CommitCrewMutation(playerId, CrewMutationSubOp.DepositToTreasury, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(currencyRegion);
                    bw.Write(dep);
                }, () => ApplyDepositReserve(playerId, currencyRegion, dep));
                return true;
            }
        }

        public bool WithdrawFromTreasury(Guid actorPlayerId, int currencyRegion, int amount, long nowUtcMs, out int withdrawnAmount, out string error)
        {
            withdrawnAmount = 0;
            error = null;
            lock (_txLock)
            {
                if (IsSingleCrewMode)
                {
                    error = "Cannot withdraw to personal reserve in single_crew mode.";
                    return false;
                }
                if (currencyRegion < 0 || currencyRegion >= 4 || amount <= 0)
                {
                    error = "Invalid withdraw amount.";
                    return false;
                }
                if (!_db.Players.TryGetValue(actorPlayerId, out PlayerRecord actor) ||
                    !_db.Crews.TryGetValue(actor.CrewId, out CrewRecord crew))
                {
                    error = "Player or crew not found.";
                    return false;
                }
                bool sharedActive = crew.UseSharedTreasury && (crew.IsExplicitTeam || crew.MemberPlayerIds.Count > 1);
                if (!sharedActive)
                {
                    error = "Crew is not using a shared treasury.";
                    return false;
                }
                if (crew.LeaderPlayerId != Guid.Empty && crew.LeaderPlayerId != actorPlayerId)
                {
                    error = "Only the crew leader can withdraw from shared treasury.";
                    return false;
                }
                int treasuryAvail = crew.Treasury != null && currencyRegion < crew.Treasury.Length ? crew.Treasury[currencyRegion] : 0;
                if (treasuryAvail <= 0)
                {
                    error = "No funds available in crew treasury for this currency.";
                    return false;
                }
                if (actor.PersonalReserve == null || actor.PersonalReserve.Length < 4)
                    actor.PersonalReserve = new int[4];
                int amt = Math.Min(amount, treasuryAvail);
                if ((long)actor.PersonalReserve[currencyRegion] + amt > int.MaxValue)
                    amt = Math.Max(0, int.MaxValue - actor.PersonalReserve[currencyRegion]);
                if (amt <= 0)
                {
                    error = "Personal reserve cannot hold more currency.";
                    return false;
                }
                withdrawnAmount = amt;

                CommitCrewMutation(actorPlayerId, CrewMutationSubOp.WithdrawFromTreasury, nowUtcMs, bw =>
                {
                    bw.Write(actorPlayerId.ToByteArray());
                    bw.Write(crew.CrewId.ToByteArray());
                    bw.Write(currencyRegion);
                    bw.Write(amt);
                }, () => ApplyWithdrawFromTreasury(actorPlayerId, crew.CrewId, currencyRegion, amt));
                return true;
            }
        }

        public bool RenameCrewVessel(
            Guid actorPlayerId,
            Guid targetVesselId,
            ushort targetBoatIndex,
            string rawName,
            bool bypassAuth,
            long nowUtcMs,
            out VesselRecord renamedVessel,
            out string error)
        {
            renamedVessel = null;
            error = null;
            lock (_txLock)
            {
                VesselRecord vr = null;
                if (targetVesselId != Guid.Empty)
                    _db.Vessels.TryGetValue(targetVesselId, out vr);
                else if (targetBoatIndex > 0)
                    _db.TryGetVesselByBoatIndex(targetBoatIndex, out vr);
                if (vr == null)
                {
                    error = "Vessel not found.";
                    return false;
                }
                if (vr.IsStored)
                {
                    error = "Stored vessel cannot be renamed until restored.";
                    return false;
                }

                if (!bypassAuth)
                {
                    if (!_db.Players.TryGetValue(actorPlayerId, out PlayerRecord actor) ||
                        !_db.Crews.TryGetValue(actor.CrewId, out CrewRecord crew))
                    {
                        error = "Player or crew not found.";
                        return false;
                    }
                    if (!IsSingleCrewMode)
                    {
                        if (vr.OwnerCrewId != crew.CrewId || !vr.AllowsControls(actorPlayerId))
                        {
                            error = "Your crew does not own this vessel.";
                            return false;
                        }
                        bool isTeam = crew.IsExplicitTeam || crew.MemberPlayerIds.Count > 1;
                        if (isTeam && crew.LeaderPlayerId != Guid.Empty && crew.LeaderPlayerId != actorPlayerId)
                        {
                            error = "Only the crew leader can rename a team vessel.";
                            return false;
                        }
                    }
                }

                string clean = SanitizeVesselName(rawName);
                CommitCrewMutation(actorPlayerId, CrewMutationSubOp.RenameVessel, nowUtcMs, bw =>
                {
                    bw.Write(vr.VesselId.ToByteArray());
                    bw.Write(clean);
                }, () => ApplyRenameVessel(vr.VesselId, clean));
                renamedVessel = vr;
                return true;
            }
        }

        public bool TransferCrewVessel(
            Guid actorPlayerId,
            Guid targetVesselId,
            ushort targetBoatIndex,
            Guid targetCrewId,
            Guid targetPlayerId,
            long nowUtcMs,
            out VesselRecord transferredVessel,
            out string error)
            => TransferCrewVessel(
                actorPlayerId,
                targetVesselId,
                targetBoatIndex,
                targetCrewId,
                targetPlayerId,
                hasOnlineAboard: null,
                nowUtcMs,
                out transferredVessel,
                out error);

        public bool TransferCrewVessel(
            Guid actorPlayerId,
            Guid targetVesselId,
            ushort targetBoatIndex,
            Guid targetCrewId,
            Guid targetPlayerId,
            Func<ushort, bool> hasOnlineAboard,
            long nowUtcMs,
            out VesselRecord transferredVessel,
            out string error)
        {
            transferredVessel = null;
            error = null;
            lock (_txLock)
            {
                if (IsSingleCrewMode)
                {
                    error = "Cannot transfer vessels between crews in single_crew mode.";
                    return false;
                }
                if (!_db.Players.TryGetValue(actorPlayerId, out PlayerRecord actor) ||
                    !_db.Crews.TryGetValue(actor.CrewId, out CrewRecord sourceCrew))
                {
                    error = "Player or crew not found.";
                    return false;
                }
                VesselRecord vr = null;
                if (targetVesselId != Guid.Empty)
                    _db.Vessels.TryGetValue(targetVesselId, out vr);
                else if (targetBoatIndex > 0)
                    _db.TryGetVesselByBoatIndex(targetBoatIndex, out vr);
                if (vr == null)
                {
                    error = "Vessel not found.";
                    return false;
                }
                if (vr.IsStored)
                {
                    error = "Stored vessel cannot be transferred until restored.";
                    return false;
                }
                if (vr.OwnerCrewId != sourceCrew.CrewId || !vr.AllowsControls(actorPlayerId))
                {
                    error = "Your crew does not own this vessel.";
                    return false;
                }
                bool isTeam = sourceCrew.IsExplicitTeam || sourceCrew.MemberPlayerIds.Count > 1;
                if (isTeam && sourceCrew.LeaderPlayerId != Guid.Empty && sourceCrew.LeaderPlayerId != actorPlayerId)
                {
                    error = "Only the crew leader can transfer a team vessel.";
                    return false;
                }
                if (vr.ActiveYardVisitId != Guid.Empty)
                {
                    error = "Complete or cancel active shipyard work before transferring.";
                    return false;
                }
                if (hasOnlineAboard != null && hasOnlineAboard(vr.BoatIndex))
                {
                    error = "Disembark all online players from the vessel first.";
                    return false;
                }
                foreach (var op in _db.Players.Values)
                {
                    if (op != null && op.IsOnline && op.SupportKind == SupportAnchorKind.Vessel && op.SupportVesselId == vr.VesselId)
                    {
                        error = "Disembark all online players from the vessel first.";
                        return false;
                    }
                }

                int liveSourceCount = 0;
                Guid fallbackVesselId = Guid.Empty;
                for (int i = 0; i < sourceCrew.OwnedVesselIds.Count; i++)
                {
                    Guid vid = sourceCrew.OwnedVesselIds[i];
                    if (_db.Vessels.TryGetValue(vid, out VesselRecord lv) && lv != null && !lv.IsStored)
                    {
                        liveSourceCount++;
                        if (vid != vr.VesselId && fallbackVesselId == Guid.Empty)
                            fallbackVesselId = vid;
                    }
                }
                if (liveSourceCount < 2)
                {
                    error = "Cannot transfer your last vessel.";
                    return false;
                }

                CrewRecord destCrew = null;
                if (targetCrewId != Guid.Empty)
                    _db.Crews.TryGetValue(targetCrewId, out destCrew);
                else if (targetPlayerId != Guid.Empty && _db.Players.TryGetValue(targetPlayerId, out PlayerRecord targetPlayer))
                    _db.Crews.TryGetValue(targetPlayer.CrewId, out destCrew);

                if (destCrew == null)
                {
                    error = "Target crew not found.";
                    return false;
                }
                if (destCrew.CrewId == sourceCrew.CrewId)
                {
                    error = "Target crew already owns this vessel.";
                    return false;
                }

                Guid newOrigOwner = (!destCrew.UseSharedTreasury && destCrew.MemberPlayerIds.Count == 1)
                    ? destCrew.MemberPlayerIds[0]
                    : Guid.Empty;
                Guid sourceCrewId = sourceCrew.CrewId;

                CommitCrewMutation(actorPlayerId, CrewMutationSubOp.TransferVesselToCrew, nowUtcMs, bw =>
                {
                    bw.Write(vr.VesselId.ToByteArray());
                    bw.Write(destCrew.CrewId.ToByteArray());
                    bw.Write(newOrigOwner.ToByteArray());
                    bw.Write(sourceCrewId.ToByteArray());
                    bw.Write(fallbackVesselId.ToByteArray());
                }, () => ApplyTransferVesselToCrew(vr.VesselId, destCrew.CrewId, newOrigOwner, sourceCrewId, fallbackVesselId));
                transferredVessel = vr;
                return true;
            }
        }

        public bool AssignVesselToCrew(ushort boatIndex, Guid targetCrewId, long nowUtcMs, out string error)
        {
            error = null;
            lock (_txLock)
            {
                if (!_db.TryGetVesselByBoatIndex(boatIndex, out VesselRecord vr))
                {
                    error = "Vessel #" + boatIndex + " not found.";
                    return false;
                }
                if (targetCrewId != Guid.Empty && !_db.Crews.ContainsKey(targetCrewId))
                {
                    error = "Target crew not found.";
                    return false;
                }

                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.AssignVesselToCrew, nowUtcMs, bw =>
                {
                    bw.Write(vr.VesselId.ToByteArray());
                    bw.Write(targetCrewId.ToByteArray());
                }, () => ApplyAssignVesselToCrew(vr.VesselId, targetCrewId));
                return true;
            }
        }

        internal int RecoverVesselsFromMissingCrews(long nowUtcMs)
        {
            lock (_txLock)
            {
                int recovered = 0;
                foreach (var vessel in _db.Vessels.Values)
                {
                    if (vessel.OwnerCrewId == Guid.Empty || _db.Crews.ContainsKey(vessel.OwnerCrewId) ||
                        vessel.OriginalOwnerPlayerId == Guid.Empty ||
                        !_db.Players.TryGetValue(vessel.OriginalOwnerPlayerId, out var owner) ||
                        !_db.Crews.TryGetValue(owner.CrewId, out var crew) || !crew.MemberPlayerIds.Contains(owner.PlayerId))
                        continue;

                    // This is the same durable reassignment used by the panel.
                    CommitCrewMutation(owner.PlayerId, CrewMutationSubOp.AssignVesselToCrew, nowUtcMs, bw =>
                    {
                        bw.Write(vessel.VesselId.ToByteArray());
                        bw.Write(crew.CrewId.ToByteArray());
                    }, () => ApplyAssignVesselToCrew(vessel.VesselId, crew.CrewId));
                    recovered++;
                }
                return recovered;
            }
        }

        public VesselRecord ClaimOrRegisterPurchasedSceneVessel(ushort boatIndex, Guid buyerPlayerId, Vector3 pos, long nowUtcMs)
        {
            if (boatIndex == 0 || boatIndex >= WorldDatabase.FirstClonedBoatIndex || boatIndex == ushort.MaxValue) return null;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(buyerPlayerId, out PlayerRecord buyer))
                    return null;
                Guid targetCrewId = buyer.CrewId;
                bool buyerInSharedTeam = IsSingleCrewMode ||
                    (_db.Crews.TryGetValue(targetCrewId, out CrewRecord buyerCrew) &&
                     buyerCrew.UseSharedTreasury &&
                     (buyerCrew.IsExplicitTeam || buyerCrew.IsGlobalSingleCrew || buyerCrew.MemberPlayerIds.Count > 1));
                Guid originalOwner = buyerInSharedTeam ? Guid.Empty : buyerPlayerId;

                if (_db.TryGetVesselByBoatIndex(boatIndex, out VesselRecord existing))
                {
                    if (existing == null || existing.IsStored)
                        return null;
                    if (existing.OwnerCrewId != Guid.Empty && existing.OwnerCrewId != targetCrewId)
                        return null;
                    if (existing.OwnerCrewId == Guid.Empty)
                    {
                        CommitCrewMutation(buyerPlayerId, CrewMutationSubOp.RegisterSceneVessel, nowUtcMs, bw =>
                        {
                            bw.Write(existing.VesselId.ToByteArray());
                            bw.Write(boatIndex);
                            bw.Write(targetCrewId.ToByteArray());
                            bw.Write(originalOwner.ToByteArray());
                            bw.Write(existing.RealPos.x); bw.Write(existing.RealPos.y); bw.Write(existing.RealPos.z);
                        }, () => ApplyRegisterSceneVessel(existing.VesselId, boatIndex, targetCrewId, originalOwner, existing.RealPos));
                    }
                    return existing;
                }

                Guid newVesselId = Guid.NewGuid();
                CommitCrewMutation(buyerPlayerId, CrewMutationSubOp.RegisterSceneVessel, nowUtcMs, bw =>
                {
                    bw.Write(newVesselId.ToByteArray());
                    bw.Write(boatIndex);
                    bw.Write(targetCrewId.ToByteArray());
                    bw.Write(originalOwner.ToByteArray());
                    bw.Write(pos.x); bw.Write(pos.y); bw.Write(pos.z);
                }, () => ApplyRegisterSceneVessel(newVesselId, boatIndex, targetCrewId, originalOwner, pos));
                return _db.Vessels.TryGetValue(newVesselId, out VesselRecord created) ? created : null;
            }
        }

        public bool SetPlayerVesselSupport(Guid playerId, VesselRecord targetVessel, long nowUtcMs)
        {
            if (targetVessel == null) return false;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(playerId, out _)) return false;
                CommitCrewMutation(playerId, CrewMutationSubOp.TeleportPlayerToVessel, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(targetVessel.VesselId.ToByteArray());
                    bw.Write(targetVessel.BoatIndex);
                }, () => ApplyTeleportPlayerToVessel(playerId, targetVessel.VesselId, targetVessel.BoatIndex));
                return true;
            }
        }

        public void SyncCrewMissions(Guid actorPlayerId, Guid crewId, MissionEntry[] entries, long nowUtcMs)
        {
            lock (_txLock)
            {
                if (!_db.Crews.TryGetValue(crewId, out CrewRecord crew))
                    return;
                MissionEntry[] safe = entries ?? Array.Empty<MissionEntry>();
                int count = Math.Min(5, safe.Length);
                var cleaned = new MissionEntry[count];
                for (int i = 0; i < count; i++) cleaned[i] = safe[i];

                ulong nextOpId = Math.Max(_wal.LastOperationId, _db.LastOperationId) + 1;
                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)12);
                    bw.Write(crewId.ToByteArray());
                    bw.Write(count);
                    for (int i = 0; i < count; i++)
                        WorldDatabase.WriteSavedMission(bw, cleaned[i]);
                });
                _wal.Append(new WalRecord
                {
                    OperationId = nextOpId,
                    OpKind = (ushort)WalOpKind.CrewMissionMutation,
                    PlayerId = actorPlayerId,
                    ClientRequestGuid = Guid.Empty,
                    UtcMs = nowUtcMs,
                    Facts = facts,
                });
                crew.SavedMissions.Clear();
                for (int i = 0; i < count; i++) crew.SavedMissions.Add(cleaned[i]);
                AdvanceOp(nextOpId);
            }
        }

        private ulong CommitCrewMutation(
            Guid playerId,
            CrewMutationSubOp subOp,
            long nowUtcMs,
            Action<BinaryWriter> writeSubFacts,
            Action applyAction)
        {
            ulong nextOpId = Math.Max(_wal.LastOperationId, _db.LastOperationId) + 1;
            byte[] facts = EncodeFacts(bw =>
            {
                bw.Write((byte)11);
                bw.Write((byte)subOp);
                writeSubFacts(bw);
            });
            _wal.Append(new WalRecord
            {
                OperationId = nextOpId,
                OpKind = (ushort)WalOpKind.CrewMutation,
                PlayerId = playerId,
                ClientRequestGuid = Guid.Empty,
                UtcMs = nowUtcMs,
                Facts = facts,
            });
            applyAction();
            AdvanceOp(nextOpId);
            return nextOpId;
        }

        private void ReplayCrewMutation(BinaryReader br, Stream stream, ulong opId)
        {
            var subOp = (CrewMutationSubOp)br.ReadByte();
            switch (subOp)
            {
                case CrewMutationSubOp.CompleteInitialSpawn:
                {
                    Guid playerId = new Guid(br.ReadBytes(16));
                    bool isSingle = br.ReadBoolean();
                    int region = br.ReadInt32();
                    string sceneKey = br.ReadString();
                    int[] starterCur = new[] { br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32() };
                    Guid removeStarter = new Guid(br.ReadBytes(16));
                    bool replaceStarter = br.ReadBoolean();
                    bool claimUnowned = br.ReadBoolean();
                    Guid claimId = new Guid(br.ReadBytes(16));
                    bool createV = br.ReadBoolean();
                    Guid newVid = new Guid(br.ReadBytes(16));
                    ushort newBIdx = br.ReadUInt16();
                    int prefabIdx = br.ReadInt32();
                    var vPos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    var vRot = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    bool aSet = br.ReadBoolean();
                    float aLen = br.ReadSingle();
                    bool needsMoor = br.ReadBoolean();
                    bool aboard = br.ReadBoolean();
                    Guid sVid = new Guid(br.ReadBytes(16));
                    ushort sBIdx = br.ReadUInt16();
                    var sPos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    var sRot = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    bool claimAll = false;
                    bool markImp = false;
                    int[] rep = null;
                    bool grantStarter = createV || replaceStarter || claimUnowned;
                    if (br.BaseStream.Position + 18 <= br.BaseStream.Length)
                    {
                        claimAll = br.ReadBoolean();
                        markImp = br.ReadBoolean();
                        rep = new[] { br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32() };
                        if (claimAll) grantStarter = true;
                        if (br.BaseStream.Position + 1 <= br.BaseStream.Length)
                            grantStarter = br.ReadBoolean();
                    }
                    ApplyCompleteInitialSpawn(
                        playerId, isSingle, region, sceneKey, starterCur,
                        removeStarter, replaceStarter, claimUnowned, claimId,
                        createV, newVid, newBIdx, prefabIdx, vPos, vRot, aSet, aLen, needsMoor,
                        aboard, sVid, sBIdx, sPos, sRot, claimAll, markImp, rep, grantStarter);
                    break;
                }
                case CrewMutationSubOp.CreateOrRename:
                {
                    Guid cid = new Guid(br.ReadBytes(16));
                    Guid lid = new Guid(br.ReadBytes(16));
                    string name = br.ReadString();
                    bool shared = br.ReadBoolean();
                    ApplyCreateOrRenameCrew(cid, lid, name, shared);
                    break;
                }
                case CrewMutationSubOp.TeamPolicy:
                    ApplyPolicy(new Guid(br.ReadBytes(16)), (CrewJoinPolicy)br.ReadByte());
                    break;
                case CrewMutationSubOp.TeamApplication:
                    ApplyApplication(new Guid(br.ReadBytes(16)), new Guid(br.ReadBytes(16)), br.ReadBoolean());
                    break;
                case CrewMutationSubOp.VesselAccess:
                {
                    Guid vesselId = new Guid(br.ReadBytes(16));
                    bool restricted = br.ReadBoolean();
                    if (_db.Vessels.TryGetValue(vesselId, out var vessel)) vessel.PrivateControls = restricted;
                    break;
                }
                case CrewMutationSubOp.ItemAccess:
                    ApplyAccess(br.ReadUInt32(), (ItemAccessMode)br.ReadByte(), new Guid(br.ReadBytes(16)));
                    break;
                case CrewMutationSubOp.JoinAndCancel:
                    ApplyJoinCrew(new Guid(br.ReadBytes(16)), new Guid(br.ReadBytes(16)), true);
                    break;
                case CrewMutationSubOp.JoinCrew:
                {
                    Guid pid = new Guid(br.ReadBytes(16));
                    Guid cid = new Guid(br.ReadBytes(16));
                    ApplyJoinCrew(pid, cid);
                    break;
                }
                case CrewMutationSubOp.LeaveAndDisband:
                case CrewMutationSubOp.LeaveToSolo:
                {
                    Guid pid = new Guid(br.ReadBytes(16));
                    Guid ncid = new Guid(br.ReadBytes(16));
                    string sname = br.ReadString();
                    ApplyLeaveCrewToSolo(pid, ncid, sname, subOp == CrewMutationSubOp.LeaveAndDisband);
                    break;
                }
                case CrewMutationSubOp.PromoteLeader:
                {
                    Guid cid = new Guid(br.ReadBytes(16));
                    Guid lid = new Guid(br.ReadBytes(16));
                    ApplyPromoteLeader(cid, lid);
                    break;
                }
                case CrewMutationSubOp.SetSharedTreasury:
                {
                    Guid cid = new Guid(br.ReadBytes(16));
                    bool shared = br.ReadBoolean();
                    ApplySetCrewSharedTreasury(cid, shared);
                    break;
                }
                case CrewMutationSubOp.DepositToTreasury:
                {
                    Guid pid = new Guid(br.ReadBytes(16));
                    int cur = br.ReadInt32();
                    int dep = br.ReadInt32();
                    ApplyDepositReserve(pid, cur, dep);
                    break;
                }
                case CrewMutationSubOp.AssignVesselToCrew:
                {
                    Guid vid = new Guid(br.ReadBytes(16));
                    Guid cid = new Guid(br.ReadBytes(16));
                    ApplyAssignVesselToCrew(vid, cid);
                    break;
                }
                case CrewMutationSubOp.TeleportPlayerToVessel:
                {
                    Guid pid = new Guid(br.ReadBytes(16));
                    Guid vid = new Guid(br.ReadBytes(16));
                    ushort bIdx = br.ReadUInt16();
                    ApplyTeleportPlayerToVessel(pid, vid, bIdx);
                    break;
                }
                case CrewMutationSubOp.ReconcileSingleCrewPlayer:
                {
                    Guid pid = new Guid(br.ReadBytes(16));
                    Guid gcid = new Guid(br.ReadBytes(16));
                    ApplyReconcileSingleCrewPlayer(pid, gcid);
                    break;
                }
                case CrewMutationSubOp.RegisterSceneVessel:
                {
                    Guid vid = new Guid(br.ReadBytes(16));
                    ushort bIdx = br.ReadUInt16();
                    Guid cid = new Guid(br.ReadBytes(16));
                    Guid ownerPid = new Guid(br.ReadBytes(16));
                    var vPos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    ApplyRegisterSceneVessel(vid, bIdx, cid, ownerPid, vPos);
                    break;
                }
                case CrewMutationSubOp.DemoteGlobalSingleCrew:
                {
                    if (stream.Length - stream.Position < 16)
                        throw new InvalidDataException("Truncated DemoteGlobalSingleCrew WAL record.");
                    Guid gcid = new Guid(br.ReadBytes(16));
                    ApplyDemoteGlobalSingleCrew(gcid);
                    break;
                }
                case CrewMutationSubOp.ResetPlayer:
                {
                    if (stream.Length - stream.Position < 16 + 8)
                        throw new InvalidDataException("Truncated ResetPlayer WAL record.");
                    Guid pid = new Guid(br.ReadBytes(16));
                    int remCount = ReadCheckedWalCount(br, stream, 4096, 16, "ResetPlayer.removeVessels");
                    var remList = new List<Guid>(remCount);
                    for (int i = 0; i < remCount; i++) remList.Add(new Guid(br.ReadBytes(16)));
                    if (stream.Length - stream.Position < 4)
                        throw new InvalidDataException("Truncated ResetPlayer.unclaimVessels count.");
                    int unclCount = ReadCheckedWalCount(br, stream, 4096, 16, "ResetPlayer.unclaimVessels");
                    var unclList = new List<Guid>(unclCount);
                    for (int i = 0; i < unclCount; i++) unclList.Add(new Guid(br.ReadBytes(16)));
                    ApplyResetPlayer(pid, remList, unclList);
                    break;
                }
                case CrewMutationSubOp.SyncPlayerReputation:
                {
                    if (stream.Length - stream.Position < 16 + 32)
                        throw new InvalidDataException("Truncated SyncPlayerReputation WAL record.");
                    Guid pid = new Guid(br.ReadBytes(16));
                    var rep = new int[8];
                    for (int i = 0; i < 8; i++) rep[i] = br.ReadInt32();
                    ApplySyncPlayerReputation(pid, rep);
                    break;
                }
                case CrewMutationSubOp.ApplyCrewReputation:
                {
                    if (stream.Length - stream.Position < 16 + 1 + 4)
                        throw new InvalidDataException("Truncated ApplyCrewReputation WAL record.");
                    Guid cid = new Guid(br.ReadBytes(16));
                    byte reg = br.ReadByte();
                    int delta = br.ReadInt32();
                    ApplyCrewReputationInternal(cid, reg, delta);
                    break;
                }
                case CrewMutationSubOp.ClaimStarterSet:
                {
                    if (stream.Length - stream.Position < 16)
                        throw new InvalidDataException("Truncated ClaimStarterSet WAL record.");
                    Guid vid = new Guid(br.ReadBytes(16));
                    if (_db.Vessels.TryGetValue(vid, out VesselRecord cvr) && cvr != null)
                        cvr.StarterSetPending = false;
                    break;
                }
                case CrewMutationSubOp.PurchaseHouse:
                {
                    if (stream.Length - stream.Position < 38)
                        throw new InvalidDataException("Truncated PurchaseHouse WAL record.");
                    Guid pid = new Guid(br.ReadBytes(16));
                    Guid cid = new Guid(br.ReadBytes(16));
                    ushort houseIdx = br.ReadUInt16();
                    int price = br.ReadInt32();
                    bool? useTreasury = null;
                    Guid walletCrewId = Guid.Empty;
                    if (stream.Length - stream.Position >= 17)
                    {
                        useTreasury = br.ReadBoolean();
                        walletCrewId = new Guid(br.ReadBytes(16));
                    }
                    ApplyPurchaseHouse(pid, cid, houseIdx, price, useTreasury, walletCrewId);
                    break;
                }
                case CrewMutationSubOp.PurchaseCloneVessel:
                {
                    if (stream.Length - stream.Position < 86)
                        throw new InvalidDataException("Truncated PurchaseCloneVessel WAL record.");
                    Guid pid = new Guid(br.ReadBytes(16));
                    Guid cid = new Guid(br.ReadBytes(16));
                    Guid vid = new Guid(br.ReadBytes(16));
                    ushort boatIdx = br.ReadUInt16();
                    int prefabIdx = br.ReadInt32();
                    int price = br.ReadInt32();
                    Vector3 pos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    Quaternion rot = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    bool? useTreasury = null;
                    Guid walletCrewId = Guid.Empty;
                    Guid? explicitOrigOwner = null;
                    if (stream.Length - stream.Position >= 33)
                    {
                        useTreasury = br.ReadBoolean();
                        walletCrewId = new Guid(br.ReadBytes(16));
                        explicitOrigOwner = new Guid(br.ReadBytes(16));
                    }
                    ApplyPurchaseCloneVessel(pid, cid, vid, boatIdx, prefabIdx, price, pos, rot, useTreasury, walletCrewId, explicitOrigOwner);
                    break;
                }
                case CrewMutationSubOp.SellVessel:
                {
                    if (stream.Length - stream.Position < 68)
                        throw new InvalidDataException("Truncated SellVessel WAL record.");
                    Guid pid = new Guid(br.ReadBytes(16));
                    Guid cid = new Guid(br.ReadBytes(16));
                    Guid vid = new Guid(br.ReadBytes(16));
                    int refund = br.ReadInt32();
                    Guid fallbackVid = new Guid(br.ReadBytes(16));
                    bool? useTreasury = null;
                    Guid walletCrewId = Guid.Empty;
                    Vector3? soldShorePos = null;
                    if (stream.Length - stream.Position >= 29)
                    {
                        useTreasury = br.ReadBoolean();
                        walletCrewId = new Guid(br.ReadBytes(16));
                        soldShorePos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    }
                    ApplySellVessel(pid, cid, vid, refund, fallbackVid, useTreasury, walletCrewId, soldShorePos);
                    break;
                }
                case CrewMutationSubOp.ApplyVesselRefit:
                {
                    if (stream.Length - stream.Position < 24)
                        throw new InvalidDataException("Truncated ApplyVesselRefit WAL record.");
                    ushort boatIdx = br.ReadUInt16();
                    bool repair = br.ReadBoolean();
                    float hullDmg = br.ReadSingle();
                    float waterLvl = br.ReadSingle();
                    int pLen = ReadCheckedWalCount(br, stream, VesselManifestDto.MaxParts, 4, "ApplyVesselRefit.parts");
                    int[] parts = pLen == 0 ? Array.Empty<int>() : new int[pLen];
                    for (int i = 0; i < pLen; i++) parts[i] = br.ReadInt32();
                    int cLen = ReadCheckedWalCount(br, stream, VesselManifestDto.MaxColors, 4, "ApplyVesselRefit.colors");
                    int[] colors = cLen == 0 ? Array.Empty<int>() : new int[cLen];
                    for (int i = 0; i < cLen; i++) colors[i] = br.ReadInt32();
                    int sLen = ReadCheckedWalCount(br, stream, VesselManifestDto.MaxSails, 36, "ApplyVesselRefit.sails");
                    var sails = sLen == 0 ? Array.Empty<NetSailConfiguration>() : new NetSailConfiguration[sLen];
                    for (int i = 0; i < sLen; i++)
                    {
                        sails[i] = new NetSailConfiguration
                        {
                            Prefab = br.ReadInt32(),
                            Mast = br.ReadInt32(),
                            Color = br.ReadInt32(),
                            Height = br.ReadSingle(),
                            MinAngle = br.ReadSingle(),
                            MaxAngle = br.ReadSingle(),
                            Health = br.ReadSingle(),
                            ScaleY = br.ReadSingle(),
                            ScaleZ = br.ReadSingle(),
                        };
                    }
                    if (stream.Position >= stream.Length)
                        throw new InvalidDataException("Truncated ApplyVesselRefit.modRig.");
                    string modRig = br.ReadString();
                    ApplyVesselRefitInternal(boatIdx, repair, hullDmg, waterLvl, parts, colors, sails, modRig);
                    break;
                }
                case CrewMutationSubOp.RenameVessel:
                {
                    if (stream.Length - stream.Position < 17)
                        throw new InvalidDataException("Truncated RenameVessel WAL record.");
                    Guid vid = new Guid(br.ReadBytes(16));
                    string customName = br.ReadString();
                    ApplyRenameVessel(vid, customName);
                    break;
                }
                case CrewMutationSubOp.TransferVesselToCrew:
                {
                    if (stream.Length - stream.Position < 48)
                        throw new InvalidDataException("Truncated TransferVesselToCrew WAL record.");
                    Guid vid = new Guid(br.ReadBytes(16));
                    Guid destCrewId = new Guid(br.ReadBytes(16));
                    Guid newOrigOwner = new Guid(br.ReadBytes(16));
                    Guid oldCrewId = Guid.Empty;
                    Guid fallbackVid = Guid.Empty;
                    if (stream.Length - stream.Position >= 32)
                    {
                        oldCrewId = new Guid(br.ReadBytes(16));
                        fallbackVid = new Guid(br.ReadBytes(16));
                    }
                    ApplyTransferVesselToCrew(vid, destCrewId, newOrigOwner, oldCrewId, fallbackVid);
                    break;
                }
                case CrewMutationSubOp.WithdrawFromTreasury:
                {
                    if (stream.Length - stream.Position < 40)
                        throw new InvalidDataException("Truncated WithdrawFromTreasury WAL record.");
                    Guid pid = new Guid(br.ReadBytes(16));
                    Guid cid = new Guid(br.ReadBytes(16));
                    int cur = br.ReadInt32();
                    int amt = br.ReadInt32();
                    ApplyWithdrawFromTreasury(pid, cid, cur, amt);
                    break;
                }
                case CrewMutationSubOp.UnlockOnsen:
                {
                    if (stream.Position >= stream.Length)
                        throw new InvalidDataException("Truncated UnlockOnsen WAL record.");
                    string onsenPath = br.ReadString();
                    ApplyUnlockOnsenInternal(onsenPath);
                    break;
                }
                case CrewMutationSubOp.ClaimStarterBoat:
                {
                    if (stream.Length - stream.Position < 16 + 4 + 1 + 16 + 1 + 16 + 2 + 4 + 12 + 16 + 1 + 4 + 1)
                        throw new InvalidDataException("Truncated ClaimStarterBoat WAL record.");
                    Guid pid = new Guid(br.ReadBytes(16));
                    int reg = br.ReadInt32();
                    bool claimUnowned = br.ReadBoolean();
                    Guid claimVid = new Guid(br.ReadBytes(16));
                    bool createV = br.ReadBoolean();
                    Guid newVid = new Guid(br.ReadBytes(16));
                    ushort newBIdx = br.ReadUInt16();
                    int prefabIdx = br.ReadInt32();
                    var vPos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    var vRot = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    bool aSet = br.ReadBoolean();
                    float aLen = br.ReadSingle();
                    bool needsMoor = br.ReadBoolean();
                    ApplyClaimStarterBoat(pid, reg, claimUnowned, claimVid, createV, newVid, newBIdx, prefabIdx, vPos, vRot, aSet, aLen, needsMoor);
                    break;
                }
                case CrewMutationSubOp.AdminVessel:
                    ApplyAdminVessel(br);
                    break;
                case CrewMutationSubOp.StoreIdleStarterVessel:
                {
                    if (stream.Length - stream.Position < 16 + 8)
                        throw new InvalidDataException("Truncated StoreIdleStarterVessel WAL record.");
                    Guid vid = new Guid(br.ReadBytes(16));
                    long storedAt = br.ReadInt64();
                    ApplyStoreIdleStarterVessel(vid, storedAt);
                    break;
                }
                case CrewMutationSubOp.RestoreStoredVessel:
                {
                    if (stream.Length - stream.Position < 16 + 12 + 16 + 1 + 4 + 1)
                        throw new InvalidDataException("Truncated RestoreStoredVessel WAL record.");
                    Guid vid = new Guid(br.ReadBytes(16));
                    var vPos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    var vRot = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    bool aSet = br.ReadBoolean();
                    float aLen = br.ReadSingle();
                    bool needsMoor = br.ReadBoolean();
                    ApplyRestoreStoredVessel(vid, vPos, vRot, aSet, aLen, needsMoor);
                    break;
                }
                case CrewMutationSubOp.CreditMissionReward:
                {
                    Guid actorId = new Guid(br.ReadBytes(16));
                    Guid treasuryId = new Guid(br.ReadBytes(16));
                    int currency = br.ReadInt32();
                    int actorAmount = br.ReadInt32();
                    int each = br.ReadInt32();
                    int count = br.ReadInt32();
                    if (currency < 0 || currency >= 4 || count < 0 || count > (stream.Length - stream.Position) / 16)
                        throw new InvalidDataException("Invalid CreditMissionReward WAL record.");
                    var recipients = new Guid[count];
                    for (int i = 0; i < count; i++) recipients[i] = new Guid(br.ReadBytes(16));
                    ApplyMissionReward(actorId, treasuryId, currency, actorAmount, each, recipients);
                    break;
                }
            }
            AdvanceOp(opId);
        }

        public bool ClaimStarterSet(Guid playerId, Guid vesselId, long nowUtcMs)
        {
            if (vesselId == Guid.Empty) return false;
            lock (_txLock)
            {
                if (!_db.Vessels.TryGetValue(vesselId, out VesselRecord vr) || vr == null || !vr.StarterSetPending)
                    return false;
                CommitCrewMutation(playerId, CrewMutationSubOp.ClaimStarterSet, nowUtcMs, bw =>
                {
                    bw.Write(vesselId.ToByteArray());
                }, () => vr.StarterSetPending = false);
                return true;
            }
        }

        public bool ClaimStarterBoatLater(
            Guid playerId,
            int region,
            long nowUtcMs,
            out VesselRecord claimedVessel,
            out string error)
        {
            claimedVessel = null;
            error = null;
            lock (_txLock)
            {
                if (IsSingleCrewMode)
                {
                    error = "Starter boats are shared in single_crew mode.";
                    return false;
                }
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr) || pr == null)
                {
                    error = "Player record not found.";
                    return false;
                }
                if (!pr.HasCompletedInitialSpawn)
                {
                    error = "Complete initial spawn first.";
                    return false;
                }
                if (pr.StarterBoatGranted)
                {
                    error = "You have already claimed your free starter boat in this world.";
                    return false;
                }

                int clampedRegion = Math.Max(0, Math.Min(2, region));
                WorldDatabase.GetRegionStarterSpec(
                    clampedRegion,
                    out ushort primaryBoatIndex,
                    out Vector3 boatPos,
                    out Quaternion boatRot,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _);

                bool claimExistingUnowned = false;
                Guid claimVesselId = Guid.Empty;
                bool createVessel = false;
                Guid allocatedVesselId = Guid.NewGuid();
                ushort allocatedBoatIndex = 0;
                int prefabIdx = primaryBoatIndex;
                Vector3 vesselPos = boatPos;
                Quaternion vesselRot = boatRot;
                bool anchorSet = false;
                float anchorLength = 0f;
                bool needsInitialDockMooring = false;

                _db.TryGetVesselByBoatIndex(primaryBoatIndex, out VesselRecord existingPrimary);
                bool nearRegionPier = existingPrimary != null &&
                    !existingPrimary.IsStored &&
                    (existingPrimary.RealPos - boatPos).sqrMagnitude <= 250f * 250f;
                bool assignNewStarterPose = false;
                if (existingPrimary == null)
                {
                    createVessel = true;
                    allocatedBoatIndex = primaryBoatIndex;
                    assignNewStarterPose = true;
                }
                else if (existingPrimary.OwnerCrewId == Guid.Empty && nearRegionPier)
                {
                    claimExistingUnowned = true;
                    claimVesselId = existingPrimary.VesselId;
                    needsInitialDockMooring = existingPrimary.Moorings.Count == 0 && !existingPrimary.AnchorSet;
                }
                else
                {
                    createVessel = true;
                    allocatedBoatIndex = _db.AllocateClonedBoatIndex();
                    if (allocatedBoatIndex < WorldDatabase.FirstClonedBoatIndex)
                    {
                        error = "No free vessel slots available.";
                        return false;
                    }
                    assignNewStarterPose = true;
                }

                if (assignNewStarterPose)
                {
                    if (_db.TryFindFreeStarterPierBerth(clampedRegion, out WorldDatabase.StarterPierBerth pierBerth))
                    {
                        vesselPos = pierBerth.BoatPos;
                        vesselRot = pierBerth.BoatRot;
                        anchorSet = false;
                        anchorLength = 0f;
                        needsInitialDockMooring = true;
                    }
                    else
                    {
                        vesselPos = _db.FindHarbourAnchoragePose(clampedRegion);
                        vesselRot = boatRot;
                        anchorSet = true;
                        anchorLength = 0.35f;
                        needsInitialDockMooring = false;
                    }
                }

                CommitCrewMutation(playerId, CrewMutationSubOp.ClaimStarterBoat, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(clampedRegion);
                    bw.Write(claimExistingUnowned);
                    bw.Write(claimVesselId.ToByteArray());
                    bw.Write(createVessel);
                    bw.Write(allocatedVesselId.ToByteArray());
                    bw.Write(allocatedBoatIndex);
                    bw.Write(prefabIdx);
                    bw.Write(vesselPos.x); bw.Write(vesselPos.y); bw.Write(vesselPos.z);
                    bw.Write(vesselRot.x); bw.Write(vesselRot.y); bw.Write(vesselRot.z); bw.Write(vesselRot.w);
                    bw.Write(anchorSet);
                    bw.Write(anchorLength);
                    bw.Write(needsInitialDockMooring);
                }, () => ApplyClaimStarterBoat(
                    playerId, clampedRegion, claimExistingUnowned, claimVesselId,
                    createVessel, allocatedVesselId, allocatedBoatIndex, prefabIdx,
                    vesselPos, vesselRot, anchorSet, anchorLength, needsInitialDockMooring));

                Guid resultVid = createVessel ? allocatedVesselId : claimVesselId;
                _db.Vessels.TryGetValue(resultVid, out claimedVessel);
                return claimedVessel != null;
            }
        }

        public bool StoreIdleStarterVessel(Guid vesselId, long nowUtcMs, out VesselRecord storedVessel)
        {
            storedVessel = null;
            if (vesselId == Guid.Empty) return false;
            lock (_txLock)
            {
                if (!_db.Vessels.TryGetValue(vesselId, out VesselRecord vr) || vr == null || vr.IsStored)
                    return false;
                if (!vr.IsStarterVessel || vr.HasLeftStarterHarbour || vr.OwnerCrewId == Guid.Empty || vr.ActiveYardVisitId != Guid.Empty)
                    return false;

                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.StoreIdleStarterVessel, nowUtcMs, bw =>
                {
                    bw.Write(vesselId.ToByteArray());
                    bw.Write(nowUtcMs);
                }, () => ApplyStoreIdleStarterVessel(vesselId, nowUtcMs));

                storedVessel = vr;
                return true;
            }
        }

        public bool RestoreStoredVesselsForPlayer(Guid playerId, long nowUtcMs, out List<VesselRecord> restoredVessels)
        {
            restoredVessels = new List<VesselRecord>();
            if (playerId == Guid.Empty) return false;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr) || pr == null)
                    return false;

                var toRestore = new List<VesselRecord>();
                foreach (var v in _db.Vessels.Values)
                {
                    if (v == null || v.StorageKind != 1) continue;
                    bool matchesOwner = (pr.CrewId != Guid.Empty && v.OwnerCrewId == pr.CrewId) ||
                        (v.OwnerCrewId == Guid.Empty && v.OriginalOwnerPlayerId == playerId);
                    if (matchesOwner)
                        toRestore.Add(v);
                }
                if (toRestore.Count == 0)
                    return false;

                toRestore.Sort((a, b) => a.BoatIndex.CompareTo(b.BoatIndex));
                for (int i = 0; i < toRestore.Count; i++)
                {
                    VesselRecord vr = toRestore[i];
                    int region = Math.Max(0, Math.Min(2, (int)vr.StarterRegion));
                    WorldDatabase.GetRegionStarterSpec(region, out _, out _, out Quaternion defaultRot, out _, out _, out _, out _, out _, out _, out _);

                    Vector3 targetPos;
                    Quaternion targetRot;
                    bool anchorSet;
                    float anchorLen;
                    bool needsMoor;
                    if (_db.TryFindFreeStarterPierBerth(region, out WorldDatabase.StarterPierBerth pierBerth))
                    {
                        targetPos = pierBerth.BoatPos;
                        targetRot = pierBerth.BoatRot;
                        anchorSet = false;
                        anchorLen = 0f;
                        needsMoor = true;
                    }
                    else
                    {
                        targetPos = _db.FindHarbourAnchoragePose(region);
                        targetRot = defaultRot;
                        anchorSet = true;
                        anchorLen = 0.35f;
                        needsMoor = false;
                    }

                    Guid vid = vr.VesselId;
                    CommitCrewMutation(playerId, CrewMutationSubOp.RestoreStoredVessel, nowUtcMs, bw =>
                    {
                        bw.Write(vid.ToByteArray());
                        bw.Write(targetPos.x); bw.Write(targetPos.y); bw.Write(targetPos.z);
                        bw.Write(targetRot.x); bw.Write(targetRot.y); bw.Write(targetRot.z); bw.Write(targetRot.w);
                        bw.Write(anchorSet);
                        bw.Write(anchorLen);
                        bw.Write(needsMoor);
                    }, () => ApplyRestoreStoredVessel(vid, targetPos, targetRot, anchorSet, anchorLen, needsMoor));

                    restoredVessels.Add(vr);
                }
                return restoredVessels.Count > 0;
            }
        }

        public bool RecordOnsenUnlock(Guid actorPlayerId, string path, long nowUtcMs)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 1024)
                return false;
            lock (_txLock)
            {
                HashSet<string> current = ReadOnsenSetFromSidecar();
                if (current.Contains(path) || current.Count >= 64)
                    return false;
                CommitCrewMutation(actorPlayerId, CrewMutationSubOp.UnlockOnsen, nowUtcMs, bw =>
                {
                    bw.Write(path);
                }, () => ApplyUnlockOnsenInternal(path));
                return true;
            }
        }

        private HashSet<string> ReadOnsenSetFromSidecar()
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (_db.Sidecars.TryGetValue("world_onsen", out byte[] bytes) && bytes != null && bytes.Length >= 4)
            {
                try
                {
                    using (var ms = new MemoryStream(bytes, false))
                    using (var br = new BinaryReader(ms, Encoding.UTF8))
                    {
                        int count = br.ReadInt32();
                        if (count >= 0 && count <= 64)
                        {
                            for (int i = 0; i < count; i++)
                            {
                                string p = br.ReadString();
                                if (!string.IsNullOrWhiteSpace(p) && p.Length <= 1024)
                                    set.Add(p);
                            }
                        }
                    }
                }
                catch { }
            }
            return set;
        }

        private void ApplyUnlockOnsenInternal(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 1024)
                return;
            HashSet<string> set = ReadOnsenSetFromSidecar();
            if (set.Count >= 64 && !set.Contains(path))
                return;
            if (!set.Add(path))
                return;
            var sorted = new List<string>(set);
            sorted.Sort(StringComparer.Ordinal);
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8))
            {
                bw.Write(sorted.Count);
                for (int i = 0; i < sorted.Count; i++)
                    bw.Write(sorted[i] ?? "");
                bw.Flush();
                _db.Sidecars["world_onsen"] = ms.ToArray();
            }
        }

        public bool PurchaseExclusiveHouse(Guid playerId, ushort houseSceneIdx, int goldPrice, long nowUtcMs, out string error)
        {
            error = "";
            if (!WorldPortCatalog.IsHouseSceneIndex(houseSceneIdx) || goldPrice < 0)
            {
                error = "Invalid house.";
                return false;
            }
            ulong opId;
            int portId;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord buyer) || buyer == null)
                {
                    error = "Unknown player.";
                    return false;
                }
                if (_db.OwnedHouses.TryGetValue(houseSceneIdx, out Guid existingOwnerCrew) &&
                    existingOwnerCrew != Guid.Empty &&
                    _db.Crews.ContainsKey(existingOwnerCrew))
                {
                    error = "This house is already owned by another crew.";
                    return false;
                }
                int[] wallet = ResolveActiveWallet(buyer, out CrewRecord sharedCrew);
                if (wallet == null || wallet[3] < goldPrice)
                {
                    error = "Not enough Gold Lions (" + goldPrice + " required).";
                    return false;
                }
                portId = ResolvePlayerShorePortIdOrNone(buyer, 1200f);
                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.BoatPurchase,
                        PlayerId = playerId,
                        ActorNetId = buyer.CurrentNetId,
                        PortId = portId,
                        TotalCostOrDelta = -goldPrice,
                        CurrencyIndex = 3,
                        TargetBoatIndex = houseSceneIdx,
                    });
                    if (verdict.IsDenied)
                    {
                        error = string.IsNullOrWhiteSpace(verdict.Reason) ? "Operation denied by server plugin." : verdict.Reason;
                        return false;
                    }
                }
                Guid crewId = buyer.CrewId;
                bool usedSharedTreasury = sharedCrew != null;
                Guid walletCrewId = sharedCrew != null ? sharedCrew.CrewId : Guid.Empty;
                opId = CommitCrewMutation(playerId, CrewMutationSubOp.PurchaseHouse, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(crewId.ToByteArray());
                    bw.Write(houseSceneIdx);
                    bw.Write(goldPrice);
                    bw.Write(usedSharedTreasury);
                    bw.Write(walletCrewId.ToByteArray());
                }, () => ApplyPurchaseHouse(playerId, crewId, houseSceneIdx, goldPrice, usedSharedTreasury, walletCrewId));
            }
            NotifyCommittedCrewEconomyOp(opId, WalOpKind.BoatPurchase, playerId, portId, -goldPrice, 3, houseSceneIdx, nowUtcMs);
            return true;
        }

        public bool PurchaseCloneVessel(
            Guid playerId,
            int prefabSceneIdx,
            ushort cloneBoatIdx,
            int goldPrice,
            Vector3 berthPos,
            Quaternion spawnRot,
            long nowUtcMs,
            out VesselRecord spawned,
            out string error)
        {
            spawned = null;
            error = "";
            if (prefabSceneIdx <= 0 || cloneBoatIdx < WorldDatabase.FirstClonedBoatIndex || goldPrice < 0)
            {
                error = "Invalid vessel purchase request.";
                return false;
            }
            ulong opId;
            int portId;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord buyer) || buyer == null)
                {
                    error = "Unknown player.";
                    return false;
                }
                if (!_db.Crews.TryGetValue(buyer.CrewId, out CrewRecord crew) || crew == null)
                {
                    error = "Crew not found.";
                    return false;
                }
                int[] wallet = ResolveActiveWallet(buyer, out CrewRecord sharedCrew);
                if (wallet == null || wallet[3] < goldPrice)
                {
                    error = "Not enough Gold Lions (" + goldPrice + " required).";
                    return false;
                }
                if (_db.VesselByBoatIndex.ContainsKey(cloneBoatIdx))
                {
                    error = "Boat index already allocated.";
                    return false;
                }
                portId = ResolveNearestPortIdOrNone(berthPos, 650f);
                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.BoatPurchase,
                        PlayerId = playerId,
                        ActorNetId = buyer.CurrentNetId,
                        PortId = portId,
                        TotalCostOrDelta = -goldPrice,
                        CurrencyIndex = 3,
                        TargetBoatIndex = cloneBoatIdx,
                    });
                    if (verdict.IsDenied)
                    {
                        error = string.IsNullOrWhiteSpace(verdict.Reason) ? "Operation denied by server plugin." : verdict.Reason;
                        return false;
                    }
                }
                Guid vid = Guid.NewGuid();
                bool usedSharedTreasury = sharedCrew != null;
                Guid walletCrewId = sharedCrew != null ? sharedCrew.CrewId : Guid.Empty;
                Guid origOwner = (IsSingleCrewMode || usedSharedTreasury) ? Guid.Empty : playerId;
                opId = CommitCrewMutation(playerId, CrewMutationSubOp.PurchaseCloneVessel, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    bw.Write(crew.CrewId.ToByteArray());
                    bw.Write(vid.ToByteArray());
                    bw.Write(cloneBoatIdx);
                    bw.Write(prefabSceneIdx);
                    bw.Write(goldPrice);
                    bw.Write(berthPos.x); bw.Write(berthPos.y); bw.Write(berthPos.z);
                    bw.Write(spawnRot.x); bw.Write(spawnRot.y); bw.Write(spawnRot.z); bw.Write(spawnRot.w);
                    bw.Write(usedSharedTreasury);
                    bw.Write(walletCrewId.ToByteArray());
                    bw.Write(origOwner.ToByteArray());
                }, () => ApplyPurchaseCloneVessel(playerId, crew.CrewId, vid, cloneBoatIdx, prefabSceneIdx, goldPrice, berthPos, spawnRot, usedSharedTreasury, walletCrewId, origOwner));
                _db.Vessels.TryGetValue(vid, out spawned);
                if (spawned == null)
                    return false;
            }
            NotifyCommittedCrewEconomyOp(opId, WalOpKind.BoatPurchase, playerId, portId, -goldPrice, 3, cloneBoatIdx, nowUtcMs);
            return true;
        }

        public bool SellCrewVessel(
            Guid actorPlayerId,
            Guid targetVesselId,
            ushort targetBoatIndex,
            Func<ushort, bool> hasOnlineAboard,
            Func<Guid, bool> hasMissionCargoAboard,
            long nowUtcMs,
            out VesselRecord soldSnapshot,
            out int refundGold,
            out string error)
        {
            soldSnapshot = null;
            refundGold = 0;
            error = "";
            ulong sellOpId;
            int portId;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(actorPlayerId, out PlayerRecord actor) || actor == null)
                {
                    error = "Unknown player.";
                    return false;
                }
                if (!_db.Crews.TryGetValue(actor.CrewId, out CrewRecord crew) || crew == null)
                {
                    error = "Crew not found.";
                    return false;
                }
                VesselRecord vr = null;
                if (targetVesselId != Guid.Empty)
                    _db.Vessels.TryGetValue(targetVesselId, out vr);
                else if (targetBoatIndex > 0)
                    _db.TryGetVesselByBoatIndex(targetBoatIndex, out vr);
                if (vr == null)
                {
                    error = "Vessel not found.";
                    return false;
                }
                if (vr.IsStored)
                {
                    error = "Stored vessel cannot be sold until restored.";
                    return false;
                }
                if (!IsSingleCrewMode)
                {
                    if (vr.OwnerCrewId != crew.CrewId || !vr.AllowsControls(actorPlayerId))
                    {
                        error = "Your crew does not own this vessel.";
                        return false;
                    }
                    bool isTeam = crew.IsExplicitTeam || crew.MemberPlayerIds.Count > 1;
                    if (isTeam && crew.LeaderPlayerId != actorPlayerId)
                    {
                        error = "Only the crew leader can sell a vessel.";
                        return false;
                    }
                }

                int liveCrewVesselCount = 0;
                Guid fallbackVesselId = Guid.Empty;
                for (int i = 0; i < crew.OwnedVesselIds.Count; i++)
                {
                    Guid vid = crew.OwnedVesselIds[i];
                    if (_db.Vessels.TryGetValue(vid, out VesselRecord lv) && lv != null && !lv.IsStored)
                    {
                        liveCrewVesselCount++;
                        if (vid != vr.VesselId && fallbackVesselId == Guid.Empty)
                            fallbackVesselId = vid;
                    }
                }
                if (liveCrewVesselCount < 2 || fallbackVesselId == Guid.Empty)
                {
                    error = "Cannot sell your last vessel.";
                    return false;
                }

                if (!WorldPortCatalog.FindNearestPort(vr.RealPos, out PortCatalogEntry nearestPort, out float distMeters) ||
                    distMeters > WorldPortCatalog.SellProximityMeters)
                {
                    error = "Move vessel within " + (int)WorldPortCatalog.SellProximityMeters + "m of a port to sell it.";
                    return false;
                }

                if (vr.LinearVel.sqrMagnitude >= 2.5f * 2.5f)
                {
                    error = "Stop the vessel (< 2.5 m/s) before selling.";
                    return false;
                }

                if (hasOnlineAboard != null && hasOnlineAboard(vr.BoatIndex))
                {
                    error = "Disembark all online players from the vessel first.";
                    return false;
                }

                foreach (var p in _db.Players.Values)
                {
                    if (p != null && p.IsOnline && p.SupportKind == SupportAnchorKind.Vessel && p.SupportVesselId == vr.VesselId)
                    {
                        error = "Disembark all online players from the vessel first.";
                        return false;
                    }
                }

                if (vr.ActiveYardVisitId != Guid.Empty)
                {
                    error = "Finish or cancel the active shipyard visit before selling this vessel.";
                    return false;
                }

                if (hasMissionCargoAboard != null && hasMissionCargoAboard(vr.VesselId))
                {
                    error = "Unload mission cargo from the vessel before selling.";
                    return false;
                }

                portId = nearestPort.PortIndex;
                int calcRefund = WorldPortCatalog.GetSellRefundGold(vr.PrefabIndex, vr.PurchasePriceGold);
                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.BoatPurchase,
                        PlayerId = actorPlayerId,
                        ActorNetId = actor.CurrentNetId,
                        PortId = portId,
                        TotalCostOrDelta = calcRefund,
                        CurrencyIndex = 3,
                        TargetBoatIndex = vr.BoatIndex,
                    });
                    if (verdict.IsDenied)
                    {
                        error = string.IsNullOrWhiteSpace(verdict.Reason) ? "Operation denied by server plugin." : verdict.Reason;
                        return false;
                    }
                }
                refundGold = calcRefund;
                soldSnapshot = vr.Clone();
                ResolveActiveWallet(actor, out CrewRecord sharedCrew);
                bool usedSharedTreasury = sharedCrew != null;
                Guid walletCrewId = sharedCrew != null ? sharedCrew.CrewId : Guid.Empty;
                Vector3 soldShorePos = new Vector3(nearestPort.X, 1.5f, nearestPort.Z);

                sellOpId = CommitCrewMutation(actorPlayerId, CrewMutationSubOp.SellVessel, nowUtcMs, bw =>
                {
                    bw.Write(actorPlayerId.ToByteArray());
                    bw.Write(crew.CrewId.ToByteArray());
                    bw.Write(vr.VesselId.ToByteArray());
                    bw.Write(calcRefund);
                    bw.Write(fallbackVesselId.ToByteArray());
                    bw.Write(usedSharedTreasury);
                    bw.Write(walletCrewId.ToByteArray());
                    bw.Write(soldShorePos.x); bw.Write(soldShorePos.y); bw.Write(soldShorePos.z);
                }, () => ApplySellVessel(actorPlayerId, crew.CrewId, vr.VesselId, calcRefund, fallbackVesselId, usedSharedTreasury, walletCrewId, soldShorePos));
            }
            NotifyCommittedCrewEconomyOp(sellOpId, WalOpKind.BoatPurchase, actorPlayerId, portId, refundGold, 3, soldSnapshot.BoatIndex, nowUtcMs);
            return true;
        }

        public bool ApplyVesselRefit(Guid actorPlayerId, RefitStateMsg refit, long nowUtcMs)
        {
            if (refit == null || refit.BoatIndex == 0 || refit.Baseline || refit.Outcome != RefitOutcome.Applied)
                return false;
            if (!IsFiniteFloat(refit.HullDamage) || !IsFiniteFloat(refit.WaterLevel))
                return false;
            if (refit.Parts != null && refit.Parts.Length > VesselManifestDto.MaxParts)
                return false;
            if (refit.CustomColors != null && refit.CustomColors.Length > VesselManifestDto.MaxColors)
                return false;
            if (refit.Sails != null && refit.Sails.Length > VesselManifestDto.MaxSails)
                return false;
            if (refit.Sails != null)
            {
                for (int i = 0; i < refit.Sails.Length; i++)
                {
                    NetSailConfiguration sc = refit.Sails[i];
                    if (sc == null) continue;
                    if (!IsFiniteFloat(sc.Height) || !IsFiniteFloat(sc.MinAngle) || !IsFiniteFloat(sc.MaxAngle) ||
                        !IsFiniteFloat(sc.Health) || !IsFiniteFloat(sc.ScaleY) || !IsFiniteFloat(sc.ScaleZ))
                        return false;
                }
            }
            ulong refitOpId;
            int portId;
            lock (_txLock)
            {
                if (!_db.TryGetVesselByBoatIndex(refit.BoatIndex, out VesselRecord vr) || vr == null || vr.IsStored)
                    return false;
                portId = ResolveNearestPortIdOrNone(vr.RealPos, 650f);
                if (PluginHooks != null)
                {
                    uint actorNetId = actorPlayerId != Guid.Empty &&
                                      _db.Players.TryGetValue(actorPlayerId, out PlayerRecord actorPr) &&
                                      actorPr != null
                        ? actorPr.CurrentNetId
                        : 0u;
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.ShipyardRefit,
                        PlayerId = actorPlayerId,
                        ActorNetId = actorNetId,
                        PortId = portId,
                        TotalCostOrDelta = 0,
                        CurrencyIndex = 0,
                        TargetBoatIndex = refit.BoatIndex,
                    });
                    if (verdict.IsDenied)
                        return false;
                }
                int[] parts = (int[])(refit.Parts ?? Array.Empty<int>()).Clone();
                int[] colors = (int[])(refit.CustomColors ?? Array.Empty<int>()).Clone();
                NetSailConfiguration[] sails = VesselRecord.CloneSails(refit.Sails);
                string modRig = refit.ModRig ?? "";
                if (modRig.Length > RefitBody.MaxModRigChars) modRig = "";
                bool repair = refit.Repair;
                float hullDmg = refit.HullDamage;
                float waterLvl = refit.WaterLevel;

                refitOpId = CommitCrewMutation(actorPlayerId, CrewMutationSubOp.ApplyVesselRefit, nowUtcMs, bw =>
                {
                    bw.Write(refit.BoatIndex);
                    bw.Write(repair);
                    bw.Write(hullDmg);
                    bw.Write(waterLvl);
                    bw.Write(parts.Length);
                    for (int i = 0; i < parts.Length; i++) bw.Write(parts[i]);
                    bw.Write(colors.Length);
                    for (int i = 0; i < colors.Length; i++) bw.Write(colors[i]);
                    bw.Write(sails.Length);
                    for (int i = 0; i < sails.Length; i++)
                    {
                        NetSailConfiguration sc = sails[i] ?? new NetSailConfiguration();
                        bw.Write(sc.Prefab); bw.Write(sc.Mast); bw.Write(sc.Color);
                        bw.Write(sc.Height); bw.Write(sc.MinAngle); bw.Write(sc.MaxAngle);
                        bw.Write(sc.Health); bw.Write(sc.ScaleY); bw.Write(sc.ScaleZ);
                    }
                    bw.Write(modRig);
                }, () => ApplyVesselRefitInternal(refit.BoatIndex, repair, hullDmg, waterLvl, parts, colors, sails, modRig));
            }
            NotifyCommittedCrewEconomyOp(refitOpId, WalOpKind.ShipyardRefit, actorPlayerId, portId, 0L, 0, refit.BoatIndex, nowUtcMs);
            return true;
        }

        private static int ResolveNearestPortIdOrNone(Vector3 realPos, float maxDistanceMeters = 650f)
        {
            if (realPos == Vector3.zero)
                return -1;
            if (!WorldPortCatalog.FindNearestPort(realPos, out PortCatalogEntry port, out float distMeters))
                return -1;
            return distMeters <= maxDistanceMeters ? port.PortIndex : -1;
        }

        private int ResolvePlayerShorePortIdOrNone(PlayerRecord player, float maxDistanceMeters = 1200f)
        {
            if (player == null)
                return -1;
            if (player.SupportKind != SupportAnchorKind.Vessel && player.SupportPos != Vector3.zero)
            {
                int p = ResolveNearestPortIdOrNone(player.SupportPos, maxDistanceMeters);
                if (p >= 0) return p;
            }
            if (player.SupportVesselId != Guid.Empty &&
                _db.Vessels.TryGetValue(player.SupportVesselId, out VesselRecord vr) &&
                vr != null)
            {
                return ResolveNearestPortIdOrNone(vr.RealPos, maxDistanceMeters);
            }
            return -1;
        }

        private int[] ResolveRecordedWallet(Guid playerId, bool? useTreasury, Guid walletCrewId, out bool effectiveUsedTreasury)
        {
            effectiveUsedTreasury = false;
            if (useTreasury.HasValue)
            {
                effectiveUsedTreasury = useTreasury.Value;
                if (useTreasury.Value)
                {
                    return walletCrewId != Guid.Empty && _db.Crews.TryGetValue(walletCrewId, out CrewRecord wc) && wc != null
                        ? wc.Treasury
                        : null;
                }
                return playerId != Guid.Empty && _db.Players.TryGetValue(playerId, out PlayerRecord wp) && wp != null
                    ? wp.Currencies
                    : null;
            }
            if (playerId != Guid.Empty && _db.Players.TryGetValue(playerId, out PlayerRecord legacyP) && legacyP != null)
            {
                int[] w = ResolveActiveWallet(legacyP, out CrewRecord sharedCrew);
                effectiveUsedTreasury = sharedCrew != null;
                return w;
            }
            return null;
        }

        private void ApplyPurchaseHouse(
            Guid playerId,
            Guid crewId,
            ushort houseIdx,
            int goldPrice,
            bool? useTreasury = null,
            Guid walletCrewId = default(Guid))
        {
            int[] wallet = ResolveRecordedWallet(playerId, useTreasury, walletCrewId, out bool usedSharedTreasury);
            if (wallet != null && wallet[3] >= goldPrice)
                wallet[3] -= goldPrice;
            _db.OwnedHouses[houseIdx] = crewId;
            if (!usedSharedTreasury && playerId != Guid.Empty && (useTreasury.HasValue || !IsSingleCrewMode))
                _db.OwnedHouseOriginalBuyers[houseIdx] = playerId;
            else
                _db.OwnedHouseOriginalBuyers.Remove(houseIdx);
            _db.PersistHousesSidecar();
        }

        private void ApplyPurchaseCloneVessel(
            Guid playerId,
            Guid crewId,
            Guid vesselId,
            ushort boatIdx,
            int prefabIdx,
            int goldPrice,
            Vector3 berthPos,
            Quaternion spawnRot,
            bool? useTreasury = null,
            Guid walletCrewId = default(Guid),
            Guid? explicitOrigOwner = null)
        {
            int[] wallet = ResolveRecordedWallet(playerId, useTreasury, walletCrewId, out bool usedSharedTreasury);
            if (wallet != null && wallet[3] >= goldPrice)
                wallet[3] -= goldPrice;

            Guid origOwner = explicitOrigOwner.HasValue
                ? explicitOrigOwner.Value
                : ((_replayingWal ? usedSharedTreasury : IsSingleCrewMode) ? Guid.Empty : playerId);

            var vessel = new VesselRecord
            {
                VesselId = vesselId,
                BoatIndex = boatIdx,
                Generation = 1,
                PrefabIndex = prefabIdx,
                OwnerCrewId = crewId,
                OriginalOwnerPlayerId = origOwner,
                PurchasePriceGold = goldPrice,
                RealPos = berthPos,
                Rot = spawnRot,
                AnchorSet = true,
                AnchorLength = 0.35f,
                NeedsInitialDockMooring = false,
                SimState = VesselSimState.Parked,
            };
            _db.Vessels[vesselId] = vessel;
            _db.VesselByBoatIndex[boatIdx] = vesselId;
            if (_db.Crews.TryGetValue(crewId, out CrewRecord crew) && crew != null && !crew.OwnedVesselIds.Contains(vesselId))
                crew.OwnedVesselIds.Add(vesselId);
        }

        private void ApplySellVessel(
            Guid actorPlayerId,
            Guid crewId,
            Guid vesselId,
            int refundGold,
            Guid fallbackVesselId,
            bool? useTreasury = null,
            Guid walletCrewId = default(Guid),
            Vector3? soldShorePos = null)
        {
            int[] wallet = ResolveRecordedWallet(actorPlayerId, useTreasury, walletCrewId, out _);
            if (wallet != null && refundGold > 0)
                wallet[3] = SaturatingAdd(wallet[3], refundGold);

            Vector3 vesselPos = _db.DefaultSpawnPos;
            ushort soldBoatIdx = 0;
            if (_db.Vessels.TryGetValue(vesselId, out VesselRecord vr) && vr != null)
            {
                soldBoatIdx = vr.BoatIndex;
                vesselPos = vr.RealPos;
                if (_db.VesselByBoatIndex.TryGetValue(vr.BoatIndex, out Guid mapped) && mapped == vesselId)
                    _db.VesselByBoatIndex.Remove(vr.BoatIndex);
                _db.Vessels.Remove(vesselId);
            }

            Vector3 shoreFallback = soldShorePos ?? (WorldPortCatalog.FindNearestPort(vesselPos, out PortCatalogEntry port, out _)
                ? new Vector3(port.X, 1.5f, port.Z)
                : _db.DefaultSpawnPos);

            foreach (var c in _db.Crews.Values)
                c?.OwnedVesselIds.Remove(vesselId);

            if (soldBoatIdx > 0)
            {
                foreach (VesselRecord surviving in _db.Vessels.Values)
                {
                    if (surviving?.Moorings == null || surviving.Moorings.Count == 0) continue;
                    for (int m = surviving.Moorings.Count - 1; m >= 0; m--)
                    {
                        MooringLinkDto link = surviving.Moorings[m];
                        if (link != null && link.IsVesselTarget && link.TargetBoatIndex == soldBoatIdx)
                            surviving.Moorings.RemoveAt(m);
                    }
                }
            }

            ushort fallbackIdx = 0;
            if (fallbackVesselId != Guid.Empty && _db.Vessels.TryGetValue(fallbackVesselId, out VesselRecord fb) && fb != null)
                fallbackIdx = fb.BoatIndex;

            foreach (var p in _db.Players.Values)
            {
                if (p == null || p.SupportKind != SupportAnchorKind.Vessel || p.SupportVesselId != vesselId)
                    continue;
                if (fallbackIdx != 0 && p.CrewId == crewId)
                {
                    p.SupportVesselId = fallbackVesselId;
                    p.SupportBoatIndex = fallbackIdx;
                    p.SupportPos = new Vector3(0f, 1.8f, 0f);
                    p.SupportRot = Quaternion.identity;
                }
                else
                {
                    p.SupportKind = SupportAnchorKind.Shore;
                    p.SupportVesselId = Guid.Empty;
                    p.SupportBoatIndex = 0;
                    p.SupportPos = shoreFallback;
                }
            }

            List<ItemRecord> toTombstone = null;
            foreach (var item in _db.Items.Values)
            {
                if (item == null || item.Placement == ItemPlacementKind.Tombstone) continue;
                if (_db.IsItemAttachedToVessel(item, vesselId))
                    (toTombstone ?? (toTombstone = new List<ItemRecord>())).Add(item);
            }
            if (toTombstone != null)
            {
                for (int i = 0; i < toTombstone.Count; i++)
                {
                    ItemRecord item = toTombstone[i];
                    item.Placement = ItemPlacementKind.Tombstone;
                    item.TombstoneReason = "VesselSold";
                    item.LifecycleRevision++;
                }
            }
        }

        private void ApplyVesselRefitInternal(
            ushort boatIndex,
            bool repair,
            float hullDamage,
            float waterLevel,
            int[] parts,
            int[] colors,
            NetSailConfiguration[] sails,
            string modRig)
        {
            if (!_db.TryGetVesselByBoatIndex(boatIndex, out VesselRecord vr) || vr == null)
                return;
            vr.Generation++;
            vr.HasCustomRig = true;
            vr.PartLayout = (int[])(parts ?? Array.Empty<int>()).Clone();
            vr.HullColors = (int[])(colors ?? Array.Empty<int>()).Clone();
            vr.Sails = VesselRecord.CloneSails(sails);
            vr.ModRig = modRig ?? "";
            if (repair)
            {
                vr.HullDamage = hullDamage;
                vr.WaterLevel = waterLevel;
            }
        }

        private void ReleaseOwnedHousesForCrew(Guid crewId)
        {
            if (crewId == Guid.Empty || _db.OwnedHouses.Count == 0)
                return;
            List<ushort> toRemove = null;
            foreach (var kv in _db.OwnedHouses)
            {
                if (kv.Value == crewId)
                    (toRemove ?? (toRemove = new List<ushort>())).Add(kv.Key);
            }
            if (toRemove != null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                {
                    _db.OwnedHouses.Remove(toRemove[i]);
                    _db.OwnedHouseOriginalBuyers.Remove(toRemove[i]);
                }
                _db.PersistHousesSidecar();
            }
        }

        private void MigrateOwnedHousesOnMembershipChange(
            Guid fromCrewId,
            Guid toCrewId,
            Guid actingPlayerId,
            bool transferAllFromCrew,
            bool assignBuyerWhenAllTransferred)
        {
            if (fromCrewId == Guid.Empty || toCrewId == Guid.Empty || fromCrewId == toCrewId || _db.OwnedHouses.Count == 0)
                return;
            List<ushort> toMove = null;
            foreach (var kv in _db.OwnedHouses)
            {
                if (kv.Value != fromCrewId) continue;
                bool move = transferAllFromCrew ||
                            (_db.OwnedHouseOriginalBuyers.TryGetValue(kv.Key, out Guid origBuyer) &&
                             origBuyer != Guid.Empty &&
                             origBuyer == actingPlayerId);
                if (move)
                    (toMove ?? (toMove = new List<ushort>())).Add(kv.Key);
            }
            if (toMove == null)
                return;
            for (int i = 0; i < toMove.Count; i++)
            {
                ushort hk = toMove[i];
                _db.OwnedHouses[hk] = toCrewId;
                if (assignBuyerWhenAllTransferred &&
                    actingPlayerId != Guid.Empty &&
                    !_db.OwnedHouseOriginalBuyers.ContainsKey(hk))
                {
                    _db.OwnedHouseOriginalBuyers[hk] = actingPlayerId;
                }
            }
            _db.PersistHousesSidecar();
        }

        public bool SyncPlayerReputation(Guid playerId, int[] reputation, long nowUtcMs)
        {
            if (playerId == Guid.Empty || reputation == null) return false;
            lock (_txLock)
            {
                if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr) || pr == null)
                    return false;
                if (pr.Reputation == null || pr.Reputation.Length < 8)
                {
                    var expanded = new int[8];
                    if (pr.Reputation != null)
                        Array.Copy(pr.Reputation, expanded, Math.Min(8, pr.Reputation.Length));
                    pr.Reputation = expanded;
                }

                var normalized = new int[8];
                bool changed = false;
                for (int i = 0; i < 8; i++)
                {
                    normalized[i] = i < reputation.Length ? reputation[i] : pr.Reputation[i];
                    if (pr.Reputation[i] != normalized[i])
                        changed = true;
                }
                if (!changed) return false;

                CommitCrewMutation(playerId, CrewMutationSubOp.SyncPlayerReputation, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    for (int i = 0; i < 8; i++) bw.Write(normalized[i]);
                }, () => ApplySyncPlayerReputation(playerId, normalized));
                return true;
            }
        }

        public void ApplyCrewMissionReputation(Guid actorPlayerId, Guid crewId, byte repRegion, int repAmount, long nowUtcMs)
        {
            if (repAmount == 0 || crewId == Guid.Empty) return;
            byte safeRegion = repRegion < 4 ? repRegion : (byte)0;
            lock (_txLock)
            {
                if (!_db.Crews.ContainsKey(crewId)) return;
                CommitCrewMutation(actorPlayerId, CrewMutationSubOp.ApplyCrewReputation, nowUtcMs, bw =>
                {
                    bw.Write(crewId.ToByteArray());
                    bw.Write(safeRegion);
                    bw.Write(repAmount);
                }, () => ApplyCrewReputationInternal(crewId, safeRegion, repAmount));
            }
        }

        internal bool CreditCrewMissionReward(Guid actorId, int currency, int amount,
            IReadOnlyList<Guid> onlineCrewmates, long nowUtcMs, out int each, out int actorAmount, out bool shared)
        {
            each = actorAmount = 0;
            shared = false;
            lock (_txLock)
            {
                if (currency < 0 || currency >= 4 || amount < 0 || !_db.Players.TryGetValue(actorId, out var actor))
                    return false;
                ResolveActiveWallet(actor, out CrewRecord treasury);
                shared = treasury != null;
                Guid treasuryId = shared ? treasury.CrewId : Guid.Empty;
                IReadOnlyList<Guid> recipients = shared ? Array.Empty<Guid>() : onlineCrewmates;
                int count = recipients.Count + 1;
                int perRecipient = WalletShare.Each(amount, count);
                int actorShare = WalletShare.HostKeeps(amount, count);
                each = perRecipient;
                actorAmount = actorShare;
                if (amount == 0) return true;

                // Store each wallet's recipient and split in one WAL record so replay uses
                // the membership and wallet mode decided at delivery time.
                CommitCrewMutation(actorId, CrewMutationSubOp.CreditMissionReward, nowUtcMs, writer =>
                {
                    writer.Write(actorId.ToByteArray());
                    writer.Write(treasuryId.ToByteArray());
                    writer.Write(currency);
                    writer.Write(actorShare);
                    writer.Write(perRecipient);
                    writer.Write(recipients.Count);
                    foreach (Guid recipient in recipients) writer.Write(recipient.ToByteArray());
                }, () => ApplyMissionReward(actorId, treasuryId, currency, actorShare, perRecipient, recipients));
                return true;
            }
        }

        private void ApplyMissionReward(Guid actorId, Guid treasuryId, int currency, int actorAmount, int each,
            IReadOnlyList<Guid> recipients)
        {
            if (treasuryId != Guid.Empty)
            {
                if (_db.Crews.TryGetValue(treasuryId, out CrewRecord crew))
                    crew.Treasury[currency] = SaturatingAdd(crew.Treasury[currency], actorAmount);
                return;
            }

            if (_db.Players.TryGetValue(actorId, out PlayerRecord actor))
                actor.Currencies[currency] = SaturatingAdd(actor.Currencies[currency], actorAmount);
            foreach (Guid recipient in recipients)
                if (_db.Players.TryGetValue(recipient, out PlayerRecord teammate))
                    teammate.Currencies[currency] = SaturatingAdd(teammate.Currencies[currency], each);
        }

        private void ApplySyncPlayerReputation(Guid playerId, int[] rep)
        {
            if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr) || pr == null) return;
            if (pr.Reputation == null || pr.Reputation.Length < 8)
            {
                var expanded = new int[8];
                if (pr.Reputation != null)
                    Array.Copy(pr.Reputation, expanded, Math.Min(8, pr.Reputation.Length));
                pr.Reputation = expanded;
            }
            if (rep == null) return;
            for (int i = 0; i < 8 && i < rep.Length; i++)
                pr.Reputation[i] = rep[i];
        }

        private void ApplyCrewReputationInternal(Guid crewId, byte safeRegion, int repAmount)
        {
            if (!_db.Crews.TryGetValue(crewId, out CrewRecord crew) || crew == null) return;
            int idx = safeRegion < 8 ? safeRegion : 0;
            for (int i = 0; i < crew.MemberPlayerIds.Count; i++)
            {
                if (!_db.Players.TryGetValue(crew.MemberPlayerIds[i], out PlayerRecord member) || member == null)
                    continue;
                if (member.Reputation == null || member.Reputation.Length < 8)
                {
                    var expanded = new int[8];
                    if (member.Reputation != null)
                        Array.Copy(member.Reputation, expanded, Math.Min(8, member.Reputation.Length));
                    member.Reputation = expanded;
                }
                int updated = SaturatingAdd(member.Reputation[idx], repAmount);
                member.Reputation[idx] = Math.Max(0, Math.Min(999999, updated));
            }
        }

        private void ApplyDemoteGlobalSingleCrew(Guid globalCrewId)
        {
            if (!_db.Crews.TryGetValue(globalCrewId, out CrewRecord crew) || crew == null) return;
            crew.IsGlobalSingleCrew = false;
            if (crew.MemberPlayerIds.Count == 0)
            {
                for (int i = 0; i < crew.OwnedVesselIds.Count; i++)
                {
                    if (_db.Vessels.TryGetValue(crew.OwnedVesselIds[i], out VesselRecord vr) && vr != null)
                    {
                        vr.OwnerCrewId = Guid.Empty;
                        vr.OriginalOwnerPlayerId = Guid.Empty;
                        vr.ActiveYardVisitId = Guid.Empty;
                    }
                }
                foreach (VesselRecord dvr in _db.Vessels.Values)
                {
                    if (dvr != null && dvr.OwnerCrewId == globalCrewId)
                    {
                        dvr.OwnerCrewId = Guid.Empty;
                        dvr.OriginalOwnerPlayerId = Guid.Empty;
                        dvr.ActiveYardVisitId = Guid.Empty;
                    }
                }
                crew.OwnedVesselIds.Clear();
                if (_db.Contracts.Count > 0)
                {
                    var remContracts = new List<Guid>();
                    foreach (var kv in _db.Contracts)
                    {
                        if (kv.Value != null && kv.Value.CrewId == globalCrewId)
                            remContracts.Add(kv.Key);
                    }
                    for (int i = 0; i < remContracts.Count; i++)
                        _db.Contracts.Remove(remContracts[i]);
                }
                _db.Crews.Remove(globalCrewId);
                if (_db.IsNewWorld || _db.ImportedCurrencyClaimed)
                    ReleaseOwnedHousesForCrew(globalCrewId);
                return;
            }
            if (crew.MemberPlayerIds.Count == 1)
            {
                Guid soleMemberId = crew.MemberPlayerIds[0];
                crew.IsExplicitTeam = false;
                crew.UseSharedTreasury = false;
                crew.LeaderPlayerId = soleMemberId;
                if (_db.Players.TryGetValue(soleMemberId, out PlayerRecord pr) && pr != null)
                {
                    if (pr.Currencies == null || pr.Currencies.Length < 4) pr.Currencies = new int[4];
                    for (int c = 0; c < 4; c++)
                    {
                        if (crew.Treasury != null && c < crew.Treasury.Length && crew.Treasury[c] > 0)
                        {
                            pr.Currencies[c] = SaturatingAdd(pr.Currencies[c], crew.Treasury[c]);
                            crew.Treasury[c] = 0;
                        }
                        if (pr.PersonalReserve != null && c < pr.PersonalReserve.Length && pr.PersonalReserve[c] > 0)
                        {
                            pr.Currencies[c] = SaturatingAdd(pr.Currencies[c], pr.PersonalReserve[c]);
                            pr.PersonalReserve[c] = 0;
                        }
                    }
                    crew.Name = (pr.Name ?? "Sailor") + "'s Crew";
                }
            }
            else
            {
                crew.IsExplicitTeam = true;
            }
        }

        private void ReplayCrewMissionMutation(BinaryReader br, ulong opId)
        {
            Guid crewId = new Guid(br.ReadBytes(16));
            int count = br.ReadInt32();
            if (_db.Crews.TryGetValue(crewId, out CrewRecord crew))
            {
                crew.SavedMissions.Clear();
                for (int i = 0; i < count && i < 5; i++)
                    crew.SavedMissions.Add(WorldDatabase.ReadSavedMission(br));
            }
            AdvanceOp(opId);
        }

        private void ApplyReconcileSingleCrewPlayer(Guid playerId, Guid globalCrewId)
        {
            if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr)) return;
            if (!_db.Crews.TryGetValue(globalCrewId, out CrewRecord global))
            {
                global = _db.GetOrCreateGlobalSingleCrewWithId("Server Crew", globalCrewId);
            }
            global.IsGlobalSingleCrew = true;
            global.IsExplicitTeam = true;
            global.UseSharedTreasury = true;
            if (global.LeaderPlayerId == Guid.Empty)
                global.LeaderPlayerId = playerId;

            int foldedAmount = 0;
            Guid oldCrewId = pr.CrewId;
            if (oldCrewId != global.CrewId && _db.Crews.TryGetValue(oldCrewId, out CrewRecord oldCrew))
            {
                oldCrew.MemberPlayerIds.Remove(playerId);
                for (int i = 0; i < 4; i++)
                {
                    int addCur = pr.Currencies != null && i < pr.Currencies.Length ? pr.Currencies[i] : 0;
                    if (addCur > 0)
                    {
                        global.Treasury[i] = SaturatingAdd(global.Treasury[i], addCur);
                        foldedAmount += addCur;
                        pr.Currencies[i] = 0;
                    }
                    int addRes = pr.PersonalReserve != null && i < pr.PersonalReserve.Length ? pr.PersonalReserve[i] : 0;
                    if (addRes > 0)
                    {
                        global.Treasury[i] = SaturatingAdd(global.Treasury[i], addRes);
                        foldedAmount += addRes;
                        pr.PersonalReserve[i] = 0;
                    }
                }
                foreach (Guid vid in oldCrew.OwnedVesselIds)
                {
                    if (_db.Vessels.TryGetValue(vid, out VesselRecord v))
                    {
                        v.OwnerCrewId = global.CrewId;
                        v.OriginalOwnerPlayerId = Guid.Empty;
                    }
                    if (!global.OwnedVesselIds.Contains(vid))
                        global.OwnedVesselIds.Add(vid);
                }
                oldCrew.OwnedVesselIds.Clear();

                if (oldCrew.MemberPlayerIds.Count == 0 && !oldCrew.IsGlobalSingleCrew)
                {
                    if (oldCrew.Treasury != null)
                    {
                        for (int i = 0; i < 4 && i < oldCrew.Treasury.Length; i++)
                        {
                            if (oldCrew.Treasury[i] > 0)
                            {
                                global.Treasury[i] = SaturatingAdd(global.Treasury[i], oldCrew.Treasury[i]);
                                foldedAmount += oldCrew.Treasury[i];
                                oldCrew.Treasury[i] = 0;
                            }
                        }
                    }
                    TransferCrewMissionsOnDisband(oldCrew, global);
                    _db.Crews.Remove(oldCrew.CrewId);
                }
                MigrateOwnedHousesOnMembershipChange(oldCrew.CrewId, global.CrewId, playerId, transferAllFromCrew: true, assignBuyerWhenAllTransferred: false);
            }
            else
            {
                for (int i = 0; i < 4; i++)
                {
                    int addCur = pr.Currencies != null && i < pr.Currencies.Length ? pr.Currencies[i] : 0;
                    if (addCur > 0)
                    {
                        global.Treasury[i] = SaturatingAdd(global.Treasury[i], addCur);
                        foldedAmount += addCur;
                        pr.Currencies[i] = 0;
                    }
                    int addRes = pr.PersonalReserve != null && i < pr.PersonalReserve.Length ? pr.PersonalReserve[i] : 0;
                    if (addRes > 0)
                    {
                        global.Treasury[i] = SaturatingAdd(global.Treasury[i], addRes);
                        foldedAmount += addRes;
                        pr.PersonalReserve[i] = 0;
                    }
                }
            }

            if (pr.HasCompletedInitialSpawn || foldedAmount > 0)
            {
                global.StarterGrantClaimed = true;
            }
            pr.CrewId = global.CrewId;
            if (!global.MemberPlayerIds.Contains(playerId))
                global.MemberPlayerIds.Add(playerId);
            foreach (var v in _db.Vessels.Values)
            {
                if (!v.AdminStored && v.OwnerCrewId == Guid.Empty)
                {
                    v.OwnerCrewId = global.CrewId;
                    v.OriginalOwnerPlayerId = Guid.Empty;
                    if (!global.OwnedVesselIds.Contains(v.VesselId))
                        global.OwnedVesselIds.Add(v.VesselId);
                }
            }
        }

        private void ApplyCompleteInitialSpawn(
            Guid playerId,
            bool isSingle,
            int region,
            string sceneKey,
            int[] starterCurrency,
            Guid removeUntouchedStarterId,
            bool replaceUntouchedStarter,
            bool claimExistingUnowned,
            Guid claimVesselId,
            bool createVessel,
            Guid allocatedVesselId,
            ushort allocatedBoatIndex,
            int prefabIdx,
            Vector3 vesselPos,
            Quaternion vesselRot,
            bool anchorSet,
            float anchorLength,
            bool needsInitialDockMooring,
            bool spawnAboardVessel,
            Guid spawnVesselId,
            ushort spawnBoatIdx,
            Vector3 spawnPos,
            Quaternion spawnRot,
            bool claimAllUnowned = false,
            bool markImportedClaimed = false,
            int[] starterReputation = null,
            bool grantStarterBoat = true)
        {
            if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr)) return;

            CrewRecord crew;
            if (isSingle)
            {
                crew = _db.GetOrCreateGlobalSingleCrew();
                crew.UseSharedTreasury = true;
                if (crew.LeaderPlayerId == Guid.Empty) crew.LeaderPlayerId = playerId;
                pr.CrewId = crew.CrewId;
                if (!crew.MemberPlayerIds.Contains(playerId)) crew.MemberPlayerIds.Add(playerId);
                if (!crew.StarterGrantClaimed || replaceUntouchedStarter || markImportedClaimed)
                {
                    for (int i = 0; i < 4; i++) crew.Treasury[i] = starterCurrency[i];
                    crew.StarterGrantClaimed = true;
                }
                else
                {
                    bool anyOtherSpawned = false;
                    foreach (var op in _db.Players.Values)
                    {
                        if (op.PlayerId != playerId && op.HasCompletedInitialSpawn)
                        {
                            anyOtherSpawned = true;
                            break;
                        }
                    }
                    bool treasuryEmpty = (crew.Treasury[0] | crew.Treasury[1] | crew.Treasury[2] | crew.Treasury[3]) == 0;
                    if (!anyOtherSpawned && crew.OwnedVesselIds.Count == 0 && treasuryEmpty)
                    {
                        for (int i = 0; i < 4; i++) crew.Treasury[i] = starterCurrency[i];
                        crew.StarterGrantClaimed = true;
                    }
                }
                pr.Currencies = new int[4];
                pr.CurrentCurrency = region;
            }
            else
            {
                if (!_db.Crews.TryGetValue(pr.CrewId, out crew) || crew == null)
                {
                    crew = new CrewRecord
                    {
                        CrewId = pr.CrewId != Guid.Empty ? pr.CrewId : Guid.NewGuid(),
                        Name = (pr.Name ?? "Sailor") + "'s Crew",
                        LeaderPlayerId = playerId,
                    };
                    crew.MemberPlayerIds.Add(playerId);
                    _db.Crews[crew.CrewId] = crew;
                    pr.CrewId = crew.CrewId;
                }
                pr.Currencies = (int[])starterCurrency.Clone();
                pr.PersonalReserve = new int[4];
                pr.CurrentCurrency = region;
            }

            if (starterReputation != null)
            {
                if (pr.Reputation == null || pr.Reputation.Length < 4)
                    pr.Reputation = new int[4];
                for (int i = 0; i < 4 && i < starterReputation.Length; i++)
                    pr.Reputation[i] = SaturatingAdd(pr.Reputation[i], starterReputation[i]);
            }
            if (markImportedClaimed)
            {
                _db.ImportedCurrencyClaimed = true;
                _db.PersistSpawnSidecar();
            }

            if (removeUntouchedStarterId != Guid.Empty &&
                _db.Vessels.TryGetValue(removeUntouchedStarterId, out VesselRecord removed))
            {
                _db.Vessels.Remove(removeUntouchedStarterId);
                if (_db.VesselByBoatIndex.TryGetValue(removed.BoatIndex, out Guid rid) && rid == removeUntouchedStarterId)
                    _db.VesselByBoatIndex.Remove(removed.BoatIndex);
                foreach (var c in _db.Crews.Values) c.OwnedVesselIds.Remove(removeUntouchedStarterId);
            }

            if (replaceUntouchedStarter && _db.Vessels.TryGetValue(claimVesselId, out VesselRecord replaced))
            {
                if (_db.VesselByBoatIndex.TryGetValue(replaced.BoatIndex, out Guid rid) && rid == replaced.VesselId)
                    _db.VesselByBoatIndex.Remove(replaced.BoatIndex);
                replaced.BoatIndex = allocatedBoatIndex;
                replaced.PrefabIndex = prefabIdx;
                replaced.RealPos = vesselPos;
                replaced.Rot = vesselRot;
                replaced.NeedsInitialDockMooring = needsInitialDockMooring;
                replaced.StarterSetPending = true;
                replaced.IsStarterVessel = true;
                replaced.StarterRegion = (byte)Math.Max(0, Math.Min(2, region));
                replaced.HasLeftStarterHarbour = false;
                replaced.IsStored = false;
                replaced.StoredAtUtcMs = 0;
                if (replaced.PurchasePriceGold <= 0) replaced.PurchasePriceGold = 2500;
                replaced.OwnerCrewId = crew.CrewId;
                _db.VesselByBoatIndex[allocatedBoatIndex] = replaced.VesselId;
                if (!crew.OwnedVesselIds.Contains(replaced.VesselId))
                    crew.OwnedVesselIds.Add(replaced.VesselId);
            }
            else if (claimExistingUnowned && _db.Vessels.TryGetValue(claimVesselId, out VesselRecord claimed))
            {
                claimed.OwnerCrewId = crew.CrewId;
                if (!isSingle && claimed.OriginalOwnerPlayerId == Guid.Empty)
                    claimed.OriginalOwnerPlayerId = playerId;
                claimed.NeedsInitialDockMooring = needsInitialDockMooring;
                claimed.IsStarterVessel = true;
                claimed.StarterRegion = (byte)Math.Max(0, Math.Min(2, region));
                claimed.HasLeftStarterHarbour = false;
                claimed.IsStored = false;
                claimed.StoredAtUtcMs = 0;
                if (!crew.OwnedVesselIds.Contains(claimed.VesselId))
                    crew.OwnedVesselIds.Add(claimed.VesselId);
            }
            else if (createVessel)
            {
                var vessel = new VesselRecord
                {
                    VesselId = allocatedVesselId,
                    BoatIndex = allocatedBoatIndex,
                    Generation = allocatedBoatIndex < WorldDatabase.FirstClonedBoatIndex ? 2u : 1u,
                    PrefabIndex = prefabIdx,
                    OwnerCrewId = crew.CrewId,
                    OriginalOwnerPlayerId = isSingle ? Guid.Empty : playerId,
                    RealPos = vesselPos,
                    Rot = vesselRot,
                    AnchorSet = anchorSet,
                    AnchorLength = anchorLength,
                    NeedsInitialDockMooring = needsInitialDockMooring,
                    StarterSetPending = true,
                    IsStarterVessel = true,
                    StarterRegion = (byte)Math.Max(0, Math.Min(2, region)),
                    HasLeftStarterHarbour = false,
                    PurchasePriceGold = 2500,
                    SimState = VesselSimState.Parked,
                };
                _db.Vessels[vessel.VesselId] = vessel;
                _db.VesselByBoatIndex[vessel.BoatIndex] = vessel.VesselId;
                if (!crew.OwnedVesselIds.Contains(vessel.VesselId))
                    crew.OwnedVesselIds.Add(vessel.VesselId);
            }

            if (isSingle || claimAllUnowned)
            {
                foreach (var v in _db.Vessels.Values)
                {
                    if (!v.AdminStored && (v.OwnerCrewId == Guid.Empty || (claimAllUnowned && !_db.Crews.ContainsKey(v.OwnerCrewId))))
                    {
                        v.OwnerCrewId = crew.CrewId;
                        if (claimAllUnowned && !isSingle && v.OriginalOwnerPlayerId == Guid.Empty)
                            v.OriginalOwnerPlayerId = playerId;
                        if (!crew.OwnedVesselIds.Contains(v.VesselId))
                            crew.OwnedVesselIds.Add(v.VesselId);
                    }
                }
                if (_db.OwnedHouses.Count > 0)
                {
                    bool houseMoved = false;
                    var keys = new List<ushort>(_db.OwnedHouses.Keys);
                    for (int i = 0; i < keys.Count; i++)
                    {
                        ushort hk = keys[i];
                        Guid ownerCid = _db.OwnedHouses[hk];
                        if (ownerCid == Guid.Empty || !_db.Crews.ContainsKey(ownerCid))
                        {
                            _db.OwnedHouses[hk] = crew.CrewId;
                            if (!isSingle && !_db.OwnedHouseOriginalBuyers.ContainsKey(hk))
                                _db.OwnedHouseOriginalBuyers[hk] = playerId;
                            houseMoved = true;
                        }
                    }
                    if (houseMoved)
                        _db.PersistHousesSidecar();
                }
            }

            pr.SupportKind = spawnAboardVessel ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore;
            pr.SupportVesselId = spawnAboardVessel ? spawnVesselId : Guid.Empty;
            pr.SupportBoatIndex = spawnAboardVessel ? spawnBoatIdx : (ushort)0;
            pr.SupportSceneKey = sceneKey ?? "AlAnkh";
            pr.SupportPos = spawnPos;
            pr.SupportRot = spawnRot;
            pr.HasCompletedInitialSpawn = true;
            if (grantStarterBoat)
                pr.StarterBoatGranted = true;
        }

        private void ApplyClaimStarterBoat(
            Guid playerId,
            int region,
            bool claimExistingUnowned,
            Guid claimVesselId,
            bool createVessel,
            Guid allocatedVesselId,
            ushort allocatedBoatIndex,
            int prefabIdx,
            Vector3 vesselPos,
            Quaternion vesselRot,
            bool anchorSet,
            float anchorLength,
            bool needsInitialDockMooring)
        {
            if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr) || pr == null) return;
            if (!_db.Crews.TryGetValue(pr.CrewId, out CrewRecord crew) || crew == null)
            {
                crew = new CrewRecord
                {
                    CrewId = pr.CrewId != Guid.Empty ? pr.CrewId : Guid.NewGuid(),
                    Name = (pr.Name ?? "Sailor") + "'s Crew",
                    LeaderPlayerId = playerId,
                };
                crew.MemberPlayerIds.Add(playerId);
                _db.Crews[crew.CrewId] = crew;
                pr.CrewId = crew.CrewId;
            }

            byte clampedRegion = (byte)Math.Max(0, Math.Min(2, region));
            if (claimExistingUnowned && _db.Vessels.TryGetValue(claimVesselId, out VesselRecord claimed))
            {
                claimed.OwnerCrewId = crew.CrewId;
                if (claimed.OriginalOwnerPlayerId == Guid.Empty)
                    claimed.OriginalOwnerPlayerId = playerId;
                claimed.Generation = Math.Max(1u, claimed.Generation) + 1u;
                claimed.NeedsInitialDockMooring = needsInitialDockMooring;
                claimed.IsStarterVessel = true;
                claimed.StarterRegion = clampedRegion;
                claimed.HasLeftStarterHarbour = false;
                claimed.IsStored = false;
                claimed.StoredAtUtcMs = 0;
                if (!crew.OwnedVesselIds.Contains(claimed.VesselId))
                    crew.OwnedVesselIds.Add(claimed.VesselId);
            }
            else if (createVessel)
            {
                var vessel = new VesselRecord
                {
                    VesselId = allocatedVesselId,
                    BoatIndex = allocatedBoatIndex,
                    Generation = allocatedBoatIndex < WorldDatabase.FirstClonedBoatIndex ? 2u : 1u,
                    PrefabIndex = prefabIdx,
                    OwnerCrewId = crew.CrewId,
                    OriginalOwnerPlayerId = playerId,
                    RealPos = vesselPos,
                    Rot = vesselRot,
                    AnchorSet = anchorSet,
                    AnchorLength = anchorLength,
                    NeedsInitialDockMooring = needsInitialDockMooring,
                    StarterSetPending = true,
                    IsStarterVessel = true,
                    StarterRegion = clampedRegion,
                    HasLeftStarterHarbour = false,
                    PurchasePriceGold = 2500,
                    SimState = VesselSimState.Parked,
                };
                _db.Vessels[vessel.VesselId] = vessel;
                _db.VesselByBoatIndex[vessel.BoatIndex] = vessel.VesselId;
                if (!crew.OwnedVesselIds.Contains(vessel.VesselId))
                    crew.OwnedVesselIds.Add(vessel.VesselId);
            }

            pr.StarterBoatGranted = true;
        }

        private void ApplyStoreIdleStarterVessel(Guid vesselId, long storedAtUtcMs)
        {
            if (!_db.Vessels.TryGetValue(vesselId, out VesselRecord vr) || vr == null) return;
            vr.IsStored = true;
            vr.StoredAtUtcMs = storedAtUtcMs;
            vr.SimState = VesselSimState.Parked;
            vr.AssignedBubbleId = 0;
            vr.Moorings.Clear();
            vr.LinearVel = Vector3.zero;
            vr.AngularVel = Vector3.zero;
            foreach (var other in _db.Vessels.Values)
            {
                if (other == null || other.VesselId == vesselId || other.Moorings == null) continue;
                other.Moorings.RemoveAll(m => m != null && m.IsVesselTarget && m.TargetBoatIndex == vr.BoatIndex);
            }
            int region = Math.Max(0, Math.Min(2, (int)vr.StarterRegion));
            WorldDatabase.GetRegionStarterSpec(region, out _, out _, out _, out Vector3 dockPos, out Quaternion dockRot, out _, out string sceneKey, out _, out _, out _);
            foreach (var p in _db.Players.Values)
            {
                if (p == null || p.SupportKind != SupportAnchorKind.Vessel || p.SupportVesselId != vesselId)
                    continue;
                if (vr.OwnerCrewId != Guid.Empty && p.CrewId == vr.OwnerCrewId)
                    continue;
                p.SupportKind = SupportAnchorKind.Shore;
                p.SupportVesselId = Guid.Empty;
                p.SupportBoatIndex = 0;
                p.SupportSceneKey = sceneKey;
                p.SupportPos = dockPos;
                p.SupportRot = dockRot;
            }
        }

        private void ApplyRestoreStoredVessel(
            Guid vesselId,
            Vector3 realPos,
            Quaternion rot,
            bool anchorSet,
            float anchorLength,
            bool needsInitialDockMooring)
        {
            if (!_db.Vessels.TryGetValue(vesselId, out VesselRecord vr) || vr == null) return;
            vr.IsStored = false;
            vr.StoredAtUtcMs = 0;
            vr.Generation = Math.Max(1u, vr.Generation) + 1u;
            vr.SimState = VesselSimState.Parked;
            vr.AssignedBubbleId = 0;
            vr.RealPos = realPos;
            vr.Rot = rot;
            vr.LinearVel = Vector3.zero;
            vr.AngularVel = Vector3.zero;
            vr.AnchorSet = anchorSet;
            vr.AnchorHeld = false;
            vr.AnchorLength = anchorLength;
            vr.NeedsInitialDockMooring = needsInitialDockMooring;
            vr.Moorings.Clear();
        }

        private void ApplyCreateOrRenameCrew(Guid crewId, Guid leaderPlayerId, string cleanName, bool sharedTreasury)
        {
            if (!_db.Crews.TryGetValue(crewId, out CrewRecord crew)) return;
            bool wasUsingTreasury = crew.UseSharedTreasury && (crew.IsExplicitTeam || crew.IsGlobalSingleCrew || crew.MemberPlayerIds.Count > 1);
            PromoteToExplicitTeam(crew, leaderPlayerId);
            crew.Name = cleanName;
            if (crew.LeaderPlayerId == Guid.Empty) crew.LeaderPlayerId = leaderPlayerId;
            crew.UseSharedTreasury = sharedTreasury;
            bool nowUsingTreasury = crew.UseSharedTreasury && (crew.IsExplicitTeam || crew.IsGlobalSingleCrew || crew.MemberPlayerIds.Count > 1);
            if (!wasUsingTreasury && nowUsingTreasury)
                FreezeCrewMembersToReserve(crew);
            else if (wasUsingTreasury && !nowUsingTreasury)
                RestoreCrewMembersFromReserve(crew);
        }

        private void PromoteToExplicitTeam(CrewRecord crew, Guid founder)
        {
            if (crew.IsExplicitTeam) return;
            crew.IsExplicitTeam = true;
            if (founder == Guid.Empty) return;
            ClearApplications(founder);
            // The founder keeps the journal and its mission cargo becomes shared.
            foreach (var item in _db.Items.Values)
                if (item.MissionIndex >= 0 && item.OwnerPlayerId == founder &&
                    item.Placement != ItemPlacementKind.Tombstone)
                {
                    SetAccess(item, ItemAccessMode.Crew, crew.CrewId);
                    if (!_replayingWal) ReassignedCargo.Add(item);
                }
        }

        private void MoveVesselsOnCrewChange(CrewRecord source, CrewRecord target, Guid playerId)
        {
            // The per-vessel owner drives access. Repair the crew's fleet list from that record.
            source.OwnedVesselIds.RemoveAll(id => !_db.Vessels.TryGetValue(id, out var boat) ||
                                                   boat.OwnerCrewId != source.CrewId);
            bool moveWholeFleet = !source.IsExplicitTeam || source.MemberPlayerIds.Count == 0;
            foreach (var boat in _db.Vessels.Values)
            {
                if (boat.OwnerCrewId != source.CrewId) continue;
                if (!moveWholeFleet && boat.OriginalOwnerPlayerId != playerId)
                {
                    if (!source.OwnedVesselIds.Contains(boat.VesselId))
                        source.OwnedVesselIds.Add(boat.VesselId);
                    continue;
                }
                source.OwnedVesselIds.RemoveAll(id => id == boat.VesselId);
                boat.OwnerCrewId = target.CrewId;
                if (!target.OwnedVesselIds.Contains(boat.VesselId))
                    target.OwnedVesselIds.Add(boat.VesselId);
            }
        }

        private void ApplyJoinCrew(Guid playerId, Guid targetCrewId, bool cancel = false)
        {
            if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr) ||
                !_db.Crews.TryGetValue(targetCrewId, out CrewRecord targetCrew))
                return;

            Guid oldCrewId = pr.CrewId;
            if (oldCrewId == targetCrewId) return;
            if (_db.Crews.TryGetValue(oldCrewId, out CrewRecord oldCrew))
            {
                bool oldUsingTreasury = oldCrew.UseSharedTreasury && (oldCrew.IsExplicitTeam || oldCrew.IsGlobalSingleCrew || oldCrew.MemberPlayerIds.Count > 1);
                if (oldUsingTreasury) RestorePlayerReserve(pr);
                oldCrew.MemberPlayerIds.Remove(playerId);

                MoveVesselsOnCrewChange(oldCrew, targetCrew, playerId);

                bool disbandOldCrew = oldCrew.MemberPlayerIds.Count == 0 && !oldCrew.IsGlobalSingleCrew;
                MigrateOwnedHousesOnMembershipChange(
                    oldCrew.CrewId,
                    targetCrew.CrewId,
                    playerId,
                    transferAllFromCrew: disbandOldCrew,
                    assignBuyerWhenAllTransferred: false);

                if (disbandOldCrew)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        if (oldCrew.Treasury[c] > 0)
                        {
                            pr.Currencies[c] = SaturatingAdd(pr.Currencies[c], oldCrew.Treasury[c]);
                            oldCrew.Treasury[c] = 0;
                        }
                    }
                    if (cancel) CloseCrewAssets(oldCrew, playerId);
                    else TransferCrewMissionsOnDisband(oldCrew, targetCrew);
                    _db.Crews.Remove(oldCrew.CrewId);
                }
                else if (oldCrew.LeaderPlayerId == playerId && oldCrew.MemberPlayerIds.Count > 0)
                {
                    oldCrew.LeaderPlayerId = oldCrew.MemberPlayerIds[0];
                }
            }

            if (cancel) ClearApplications(playerId);
            if (targetCrew.LeaderPlayerId == Guid.Empty && targetCrew.MemberPlayerIds.Count > 0)
                targetCrew.LeaderPlayerId = targetCrew.MemberPlayerIds[0];
            if (!targetCrew.IsExplicitTeam)
            {
                bool alreadyUsingTreasury = targetCrew.IsGlobalSingleCrew || targetCrew.MemberPlayerIds.Count > 1;
                if (cancel)
                    PromoteToExplicitTeam(targetCrew, targetCrew.LeaderPlayerId);
                else
                    targetCrew.IsExplicitTeam = true;
                if (targetCrew.UseSharedTreasury && !alreadyUsingTreasury)
                    FreezeCrewMembersToReserve(targetCrew);
            }
            if (targetCrew.LeaderPlayerId == Guid.Empty)
                targetCrew.LeaderPlayerId = playerId;
            pr.CrewId = targetCrew.CrewId;
            if (!targetCrew.MemberPlayerIds.Contains(playerId))
                targetCrew.MemberPlayerIds.Add(playerId);

            if (targetCrew.UseSharedTreasury)
                FreezePlayerToReserve(pr);
        }

        private void ApplyLeaveCrewToSolo(Guid playerId, Guid newSoloCrewId, string soloCrewName, bool cancel)
        {
            if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr)) return;
            Guid oldCrewId = pr.CrewId;
            _db.Crews.TryGetValue(oldCrewId, out CrewRecord oldCrew);

            if (oldCrew != null && oldCrew.UseSharedTreasury)
                RestorePlayerReserve(pr);

            var soloCrew = new CrewRecord
            {
                CrewId = newSoloCrewId,
                Name = soloCrewName,
                LeaderPlayerId = playerId,
                UseSharedTreasury = false,
                IsExplicitTeam = false,
            };
            soloCrew.MemberPlayerIds.Add(playerId);
            _db.Crews[soloCrew.CrewId] = soloCrew;
            pr.CrewId = soloCrew.CrewId;

            if (oldCrew != null)
            {
                oldCrew.MemberPlayerIds.Remove(playerId);
                bool lastMember = oldCrew.MemberPlayerIds.Count == 0;
                MoveVesselsOnCrewChange(oldCrew, soloCrew, playerId);
                MigrateOwnedHousesOnMembershipChange(
                    oldCrew.CrewId,
                    soloCrew.CrewId,
                    playerId,
                    transferAllFromCrew: lastMember,
                    assignBuyerWhenAllTransferred: lastMember);
                if (lastMember)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        if (oldCrew.Treasury[c] > 0)
                        {
                            pr.Currencies[c] = SaturatingAdd(pr.Currencies[c], oldCrew.Treasury[c]);
                            oldCrew.Treasury[c] = 0;
                        }
                    }
                    if (!oldCrew.IsGlobalSingleCrew)
                    {
                        if (cancel) CloseCrewAssets(oldCrew, playerId);
                        else TransferCrewMissionsOnDisband(oldCrew, soloCrew);
                        _db.Crews.Remove(oldCrew.CrewId);
                    }
                    else
                    {
                        oldCrew.LeaderPlayerId = Guid.Empty;
                        oldCrew.StarterGrantClaimed = false;
                    }
                }
                else
                {
                    if (oldCrew.LeaderPlayerId == playerId)
                        oldCrew.LeaderPlayerId = oldCrew.MemberPlayerIds[0];
                    if (oldCrew.MemberPlayerIds.Count == 1 && oldCrew.IsExplicitTeam)
                    {
                        // Keep explicit team status so remaining solo leader can continue inviting.
                    }
                }
            }
        }

        private void TransferCrewMissionsOnDisband(CrewRecord oldCrew, CrewRecord targetCrew)
        {
            if (oldCrew == null || targetCrew == null) return;
            if (oldCrew.SavedMissions != null && oldCrew.SavedMissions.Count > 0)
            {
                for (int mi = 0; mi < oldCrew.SavedMissions.Count && targetCrew.SavedMissions.Count < 5; mi++)
                {
                    MissionEntry om = oldCrew.SavedMissions[mi];
                    bool usedSlot = false;
                    for (int gm = 0; gm < targetCrew.SavedMissions.Count; gm++)
                    {
                        if (targetCrew.SavedMissions[gm].MissionIndex == om.MissionIndex) { usedSlot = true; break; }
                    }
                    if (usedSlot)
                    {
                        byte freeSlot = 255;
                        for (byte s = 0; s < 5; s++)
                        {
                            bool busy = false;
                            for (int gm = 0; gm < targetCrew.SavedMissions.Count; gm++)
                            {
                                if (targetCrew.SavedMissions[gm].MissionIndex == s) { busy = true; break; }
                            }
                            if (!busy) { freeSlot = s; break; }
                        }
                        if (freeSlot == 255) continue;
                        om.MissionIndex = freeSlot;
                    }
                    targetCrew.SavedMissions.Add(om);
                }
                oldCrew.SavedMissions.Clear();
            }
            if (oldCrew.ActiveContracts != null && oldCrew.ActiveContracts.Count > 0)
            {
                for (int ci = 0; ci < oldCrew.ActiveContracts.Count; ci++)
                {
                    Guid contractId = oldCrew.ActiveContracts[ci];
                    if (_db.Contracts.TryGetValue(contractId, out ContractRecord cr) && cr != null)
                        cr.CrewId = targetCrew.CrewId;
                    if (!targetCrew.ActiveContracts.Contains(contractId))
                        targetCrew.ActiveContracts.Add(contractId);
                }
                oldCrew.ActiveContracts.Clear();
            }
        }

        private void ApplyPromoteLeader(Guid crewId, Guid leaderPlayerId)
        {
            if (_db.Crews.TryGetValue(crewId, out CrewRecord crew) &&
                crew.MemberPlayerIds.Contains(leaderPlayerId))
                crew.LeaderPlayerId = leaderPlayerId;
        }

        private void ApplySetCrewSharedTreasury(Guid crewId, bool sharedTreasury)
        {
            if (!_db.Crews.TryGetValue(crewId, out CrewRecord crew)) return;
            bool wasUsing = crew.UseSharedTreasury && (crew.IsExplicitTeam || crew.IsGlobalSingleCrew || crew.MemberPlayerIds.Count > 1);
            crew.UseSharedTreasury = sharedTreasury;
            bool nowUsing = crew.UseSharedTreasury && (crew.IsExplicitTeam || crew.IsGlobalSingleCrew || crew.MemberPlayerIds.Count > 1);
            if (!wasUsing && nowUsing) FreezeCrewMembersToReserve(crew);
            else if (wasUsing && !nowUsing) RestoreCrewMembersFromReserve(crew);
        }

        private void ApplyDepositReserve(Guid playerId, int currencyRegion, int amount)
        {
            if (currencyRegion < 0 || currencyRegion >= 4 || amount <= 0) return;
            if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr) ||
                !_db.Crews.TryGetValue(pr.CrewId, out CrewRecord crew))
                return;
            int dep = Math.Min(amount, pr.PersonalReserve[currencyRegion]);
            if (dep <= 0) return;
            pr.PersonalReserve[currencyRegion] -= dep;
            crew.Treasury[currencyRegion] = SaturatingAdd(crew.Treasury[currencyRegion], dep);
        }

        private void ApplyWithdrawFromTreasury(Guid playerId, Guid crewId, int currencyRegion, int amount)
        {
            if (currencyRegion < 0 || currencyRegion >= 4 || amount <= 0) return;
            if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr) ||
                !_db.Crews.TryGetValue(crewId, out CrewRecord crew))
                return;
            int w = crew.Treasury != null && currencyRegion < crew.Treasury.Length
                ? Math.Min(amount, crew.Treasury[currencyRegion])
                : 0;
            if (w <= 0) return;
            if (pr.PersonalReserve == null || pr.PersonalReserve.Length < 4)
                pr.PersonalReserve = new int[4];
            crew.Treasury[currencyRegion] -= w;
            pr.PersonalReserve[currencyRegion] = SaturatingAdd(pr.PersonalReserve[currencyRegion], w);
        }

        private void ApplyRenameVessel(Guid vesselId, string cleanName)
        {
            if (!_db.Vessels.TryGetValue(vesselId, out VesselRecord vr) || vr == null) return;
            vr.CustomName = SanitizeVesselName(cleanName);
        }

        private void ApplyTransferVesselToCrew(
            Guid vesselId,
            Guid targetCrewId,
            Guid newOrigOwner,
            Guid oldCrewId = default(Guid),
            Guid fallbackVesselId = default(Guid))
        {
            if (!_db.Vessels.TryGetValue(vesselId, out VesselRecord vr) || vr == null) return;
            Guid prevOwnerCrewId = vr.OwnerCrewId != Guid.Empty ? vr.OwnerCrewId : oldCrewId;
            if (vr.OwnerCrewId != Guid.Empty && _db.Crews.TryGetValue(vr.OwnerCrewId, out CrewRecord oldCrew))
                oldCrew.OwnedVesselIds.Remove(vesselId);
            vr.OwnerCrewId = targetCrewId;
            vr.OriginalOwnerPlayerId = newOrigOwner;
            vr.PrivateControls = false;
            if (targetCrewId != Guid.Empty && _db.Crews.TryGetValue(targetCrewId, out CrewRecord nextCrew))
            {
                if (!nextCrew.OwnedVesselIds.Contains(vesselId))
                    nextCrew.OwnedVesselIds.Add(vesselId);
            }
            if (prevOwnerCrewId != Guid.Empty && prevOwnerCrewId != targetCrewId)
            {
                VesselRecord fb = null;
                if (fallbackVesselId != Guid.Empty)
                    _db.Vessels.TryGetValue(fallbackVesselId, out fb);
                foreach (var p in _db.Players.Values)
                {
                    if (p == null || p.SupportKind != SupportAnchorKind.Vessel || p.SupportVesselId != vesselId)
                        continue;
                    if (p.CrewId != prevOwnerCrewId)
                        continue;
                    if (fb != null)
                    {
                        p.SupportVesselId = fb.VesselId;
                        p.SupportBoatIndex = fb.BoatIndex;
                        p.SupportPos = new Vector3(0f, 1.8f, 0f);
                        p.SupportRot = Quaternion.identity;
                    }
                    else
                    {
                        p.SupportKind = SupportAnchorKind.Shore;
                        p.SupportVesselId = Guid.Empty;
                        p.SupportBoatIndex = 0;
                        p.SupportPos = vr.RealPos;
                    }
                }
            }
        }

        private void ApplyAssignVesselToCrew(Guid vesselId, Guid targetCrewId)
        {
            if (!_db.Vessels.TryGetValue(vesselId, out VesselRecord vr)) return;
            if (vr.OwnerCrewId != Guid.Empty && _db.Crews.TryGetValue(vr.OwnerCrewId, out CrewRecord oldCrew))
                oldCrew.OwnedVesselIds.Remove(vesselId);
            vr.OwnerCrewId = targetCrewId;
            if (targetCrewId == Guid.Empty)
            {
                vr.OriginalOwnerPlayerId = Guid.Empty;
            }
            else if (_db.Crews.TryGetValue(targetCrewId, out CrewRecord nextCrew))
            {
                if (vr.OriginalOwnerPlayerId != Guid.Empty && !nextCrew.MemberPlayerIds.Contains(vr.OriginalOwnerPlayerId))
                    vr.OriginalOwnerPlayerId = Guid.Empty;
                if (!nextCrew.OwnedVesselIds.Contains(vesselId))
                    nextCrew.OwnedVesselIds.Add(vesselId);
            }
            if (vr.OriginalOwnerPlayerId == Guid.Empty)
                vr.PrivateControls = false;
        }

        private void ApplyRegisterSceneVessel(Guid vesselId, ushort boatIndex, Guid ownerCrewId, Guid originalOwnerPlayerId, Vector3 pos)
        {
            if (_db.VesselByBoatIndex.TryGetValue(boatIndex, out Guid existingId) &&
                _db.Vessels.TryGetValue(existingId, out VesselRecord existing))
            {
                ApplyAssignVesselToCrew(existing.VesselId, ownerCrewId);
                if (existing.OriginalOwnerPlayerId == Guid.Empty && originalOwnerPlayerId != Guid.Empty)
                    existing.OriginalOwnerPlayerId = originalOwnerPlayerId;
                return;
            }

            var vr = new VesselRecord
            {
                VesselId = vesselId,
                BoatIndex = boatIndex,
                Generation = 1,
                PrefabIndex = boatIndex,
                OwnerCrewId = ownerCrewId,
                OriginalOwnerPlayerId = originalOwnerPlayerId,
                RealPos = pos,
                Rot = Quaternion.identity,
                SimState = VesselSimState.Parked,
            };
            _db.Vessels[vr.VesselId] = vr;
            _db.VesselByBoatIndex[vr.BoatIndex] = vr.VesselId;
            if (ownerCrewId != Guid.Empty && _db.Crews.TryGetValue(ownerCrewId, out CrewRecord crew) &&
                !crew.OwnedVesselIds.Contains(vr.VesselId))
            {
                crew.OwnedVesselIds.Add(vr.VesselId);
            }
        }

        private void ApplyTeleportPlayerToVessel(Guid playerId, Guid vesselId, ushort boatIndex)
        {
            if (!_db.Players.TryGetValue(playerId, out PlayerRecord pr)) return;
            pr.SupportKind = SupportAnchorKind.Vessel;
            pr.SupportVesselId = vesselId;
            pr.SupportBoatIndex = boatIndex;
            pr.SupportPos = new Vector3(0f, 1.8f, 0f);
            pr.SupportRot = Quaternion.identity;
        }

        private void ApplyResetPlayer(Guid playerId, IList<Guid> removeVessels, IList<Guid> unclaimVessels)
        {
            _db.ReleaseDisconnectedPlayerHands(playerId);

            var removedItemIds = new HashSet<uint>();
            foreach (var kv in _db.Items)
            {
                ItemRecord item = kv.Value;
                if (item != null && item.HolderPlayerId == playerId && item.Placement == ItemPlacementKind.PlayerBelt)
                    removedItemIds.Add(kv.Key);
            }

            if (removeVessels != null && removeVessels.Count > 0)
            {
                var removedVesselSet = new HashSet<Guid>();
                var removedBoatIndices = new HashSet<ushort>();
                for (int i = 0; i < removeVessels.Count; i++)
                {
                    Guid vid = removeVessels[i];
                    if (vid == Guid.Empty) continue;
                    removedVesselSet.Add(vid);
                    if (_db.Vessels.TryGetValue(vid, out VesselRecord vr))
                    {
                        removedBoatIndices.Add(vr.BoatIndex);
                        if (_db.VesselByBoatIndex.TryGetValue(vr.BoatIndex, out Guid mapped) && mapped == vid)
                            _db.VesselByBoatIndex.Remove(vr.BoatIndex);
                        _db.Vessels.Remove(vid);
                    }
                    foreach (var crew in _db.Crews.Values)
                        crew.OwnedVesselIds.Remove(vid);
                }

                if (removedBoatIndices.Count > 0)
                {
                    foreach (VesselRecord surviving in _db.Vessels.Values)
                    {
                        if (surviving?.Moorings == null || surviving.Moorings.Count == 0)
                            continue;
                        for (int m = surviving.Moorings.Count - 1; m >= 0; m--)
                        {
                            MooringLinkDto link = surviving.Moorings[m];
                            if (link != null && link.IsVesselTarget && removedBoatIndices.Contains(link.TargetBoatIndex))
                                surviving.Moorings.RemoveAt(m);
                        }
                    }
                }

                if (removedVesselSet.Count > 0)
                {
                    foreach (var kv in _db.Items)
                    {
                        ItemRecord item = kv.Value;
                        if (item == null || item.Placement == ItemPlacementKind.Tombstone) continue;
                        bool attachedToRemoved = false;
                        foreach (Guid rv in removedVesselSet)
                        {
                            if (_db.IsItemAttachedToVessel(item, rv))
                            {
                                attachedToRemoved = true;
                                break;
                            }
                        }
                        if (attachedToRemoved)
                            removedItemIds.Add(kv.Key);
                    }
                }
            }

            if (unclaimVessels != null && unclaimVessels.Count > 0)
            {
                for (int i = 0; i < unclaimVessels.Count; i++)
                {
                    Guid vid = unclaimVessels[i];
                    if (vid == Guid.Empty) continue;
                    if (_db.Vessels.TryGetValue(vid, out VesselRecord vr))
                    {
                        vr.OwnerCrewId = Guid.Empty;
                        vr.OriginalOwnerPlayerId = Guid.Empty;
                        vr.ActiveYardVisitId = Guid.Empty;
                        vr.IsStored = false;
                        vr.StoredAtUtcMs = 0;
                    }
                    foreach (var crew in _db.Crews.Values)
                        crew.OwnedVesselIds.Remove(vid);
                }
            }

            foreach (VesselRecord surviving in _db.Vessels.Values)
            {
                if (surviving != null && surviving.OriginalOwnerPlayerId == playerId)
                    surviving.OriginalOwnerPlayerId = Guid.Empty;
            }

            if (_db.OwnedHouseOriginalBuyers.Count > 0)
            {
                List<ushort> buyerHouseKeys = null;
                foreach (var kv in _db.OwnedHouseOriginalBuyers)
                {
                    if (kv.Value == playerId)
                        (buyerHouseKeys ?? (buyerHouseKeys = new List<ushort>())).Add(kv.Key);
                }
                if (buyerHouseKeys != null)
                {
                    for (int i = 0; i < buyerHouseKeys.Count; i++)
                        _db.OwnedHouseOriginalBuyers.Remove(buyerHouseKeys[i]);
                    _db.PersistHousesSidecar();
                }
            }

            CrewRecord oldCrew = null;
            bool oldCrewRemoved = false;
            if (_db.Players.TryGetValue(playerId, out PlayerRecord target))
            {
                if (_db.Crews.TryGetValue(target.CrewId, out oldCrew) && oldCrew != null)
                {
                    oldCrew.MemberPlayerIds.Remove(playerId);
                    if (oldCrew.MemberPlayerIds.Count == 0)
                    {
                        if (!oldCrew.IsGlobalSingleCrew)
                        {
                            _db.Crews.Remove(oldCrew.CrewId);
                            ReleaseOwnedHousesForCrew(oldCrew.CrewId);
                            oldCrewRemoved = true;
                        }
                        else
                        {
                            oldCrew.LeaderPlayerId = Guid.Empty;
                            bool treasuryEmpty = (oldCrew.Treasury[0] | oldCrew.Treasury[1] | oldCrew.Treasury[2] | oldCrew.Treasury[3]) == 0;
                            if (oldCrew.OwnedVesselIds.Count == 0 && treasuryEmpty)
                                oldCrew.StarterGrantClaimed = false;
                        }
                    }
                    else if (oldCrew.LeaderPlayerId == playerId)
                    {
                        oldCrew.LeaderPlayerId = oldCrew.MemberPlayerIds[0];
                    }
                }
                _db.Players.Remove(playerId);
            }

            if (_db.Contracts.Count > 0)
            {
                var removeContracts = new List<Guid>();
                foreach (var kv in _db.Contracts)
                {
                    ContractRecord cr = kv.Value;
                    if (cr == null) continue;
                    if ((oldCrewRemoved && cr.CrewId == oldCrew.CrewId) ||
                        (cr.OwnerPlayerId == playerId && !cr.IsCrewContract))
                    {
                        removeContracts.Add(kv.Key);
                    }
                }
                for (int i = 0; i < removeContracts.Count; i++)
                {
                    Guid cid = removeContracts[i];
                    if (_db.Contracts.TryGetValue(cid, out ContractRecord removedCr) && removedCr?.CargoItemIds != null)
                    {
                        for (int k = 0; k < removedCr.CargoItemIds.Count; k++)
                        {
                            uint cargoIid = removedCr.CargoItemIds[k];
                            if (_db.Items.TryGetValue(cargoIid, out ItemRecord cargoItem) && cargoItem != null)
                            {
                                bool heldByOther = (cargoItem.Placement == ItemPlacementKind.PlayerHand ||
                                                    cargoItem.Placement == ItemPlacementKind.PlayerBelt) &&
                                                   cargoItem.HolderPlayerId != Guid.Empty &&
                                                   cargoItem.HolderPlayerId != playerId;
                                if (!heldByOther)
                                    removedItemIds.Add(cargoIid);
                            }
                        }
                    }
                    _db.Contracts.Remove(cid);
                    if (oldCrew != null && !oldCrewRemoved)
                        oldCrew.ActiveContracts.Remove(cid);
                }
            }

            if (removedItemIds.Count > 0)
            {
                bool addedChild;
                do
                {
                    addedChild = false;
                    foreach (var kv in _db.Items)
                    {
                        ItemRecord item = kv.Value;
                        if (item != null && item.ParentItemId != 0 &&
                            !removedItemIds.Contains(kv.Key) &&
                            removedItemIds.Contains(item.ParentItemId))
                        {
                            removedItemIds.Add(kv.Key);
                            addedChild = true;
                        }
                    }
                }
                while (addedChild);

                foreach (uint iid in removedItemIds)
                    _db.Items.Remove(iid);
            }
        }

        private void FreezeCrewMembersToReserve(CrewRecord crew)
        {
            for (int i = 0; i < crew.MemberPlayerIds.Count; i++)
            {
                if (_db.Players.TryGetValue(crew.MemberPlayerIds[i], out PlayerRecord member))
                    FreezePlayerToReserve(member);
            }
        }

        private void RestoreCrewMembersFromReserve(CrewRecord crew)
        {
            for (int i = 0; i < crew.MemberPlayerIds.Count; i++)
            {
                if (_db.Players.TryGetValue(crew.MemberPlayerIds[i], out PlayerRecord member))
                    RestorePlayerReserve(member);
            }
        }

        private static void FreezePlayerToReserve(PlayerRecord pr)
        {
            if (pr.PersonalReserve == null || pr.PersonalReserve.Length < 4)
                pr.PersonalReserve = new int[4];
            if (pr.Currencies == null || pr.Currencies.Length < 4)
                pr.Currencies = new int[4];
            for (int i = 0; i < 4; i++)
            {
                if (pr.Currencies[i] > 0)
                {
                    pr.PersonalReserve[i] = SaturatingAdd(pr.PersonalReserve[i], pr.Currencies[i]);
                    pr.Currencies[i] = 0;
                }
            }
        }

        private static void RestorePlayerReserve(PlayerRecord pr)
        {
            if (pr.PersonalReserve == null || pr.PersonalReserve.Length < 4) return;
            if (pr.Currencies == null || pr.Currencies.Length < 4)
                pr.Currencies = new int[4];
            for (int i = 0; i < 4; i++)
            {
                if (pr.PersonalReserve[i] > 0)
                {
                    pr.Currencies[i] = SaturatingAdd(pr.Currencies[i], pr.PersonalReserve[i]);
                    pr.PersonalReserve[i] = 0;
                }
            }
        }

        private void AdvanceOp(ulong opId)
        {
            _db.LastOperationId = opId;
            _db.DomainRevision++;
        }

        private void NotifyCommittedCrewEconomyOp(
            ulong opId,
            WalOpKind opKind,
            Guid playerId,
            int portId,
            long amountOrDelta,
            int currencyIndex,
            ushort targetBoatIndex,
            long nowUtcMs)
        {
            if (PluginHooks == null || opId == 0UL)
                return;

            string playerName = "";
            if (playerId != Guid.Empty && _db.Players.TryGetValue(playerId, out PlayerRecord pr) && pr != null)
                playerName = SanitizePlayerName(pr.Name);

            PluginHooks.NotifyAfterEconomyOpCommitted(new EconomyOpCommittedContext
            {
                OperationId = opId,
                UtcMs = nowUtcMs,
                OpKind = opKind,
                PlayerId = playerId,
                PlayerName = playerName,
                PortId = portId,
                AmountOrDelta = amountOrDelta,
                CurrencyIndex = currencyIndex,
                ItemCount = 0,
                TargetBoatIndex = targetBoatIndex,
            });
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

        private static string SanitizeVesselName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var sb = new System.Text.StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (!char.IsControl(ch) && ch != '\u2028' && ch != '\u2029')
                    sb.Append(ch);
            }
            string cleaned = sb.ToString().Trim();
            if (cleaned.Length <= VesselManifestDto.MaxCustomNameChars)
                return cleaned;
            int cut = VesselManifestDto.MaxCustomNameChars;
            if (char.IsHighSurrogate(cleaned[cut - 1]))
                cut--;
            return cleaned.Substring(0, cut);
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

        public bool HasOrphanedImportedAssets()
        {
            lock (_txLock)
            {
                return HasOrphanedImportedAssetsLocked();
            }
        }

        private bool HasOrphanedImportedAssetsLocked()
        {
            foreach (var v in _db.Vessels.Values)
            {
                if (v != null && !v.AdminStored && (v.OwnerCrewId == Guid.Empty || !_db.Crews.ContainsKey(v.OwnerCrewId)))
                    return true;
            }
            foreach (var kv in _db.OwnedHouses)
            {
                if (kv.Value == Guid.Empty || !_db.Crews.ContainsKey(kv.Value))
                    return true;
            }
            return false;
        }

        private ushort PeekNextBoatIndex()
        {
            ushort candidate = _db.NextBoatIndex;
            if (candidate == 0 || candidate >= WorldDatabase.FirstClonedBoatIndex || candidate == ushort.MaxValue)
                candidate = 1;
            int attempts = 0;
            while (attempts < WorldDatabase.FirstClonedBoatIndex)
            {
                bool reserved = candidate == 0 ||
                                candidate >= WorldDatabase.FirstClonedBoatIndex ||
                                candidate == ushort.MaxValue ||
                                _db.VesselByBoatIndex.ContainsKey(candidate) ||
                                WorldPortCatalog.IsHouseSceneIndex(candidate) ||
                                WorldPortCatalog.IsPurchasableShipSceneIndex(candidate);
                if (!reserved)
                    return candidate;
                candidate++;
                if (candidate == 0 || candidate >= WorldDatabase.FirstClonedBoatIndex || candidate == ushort.MaxValue)
                    candidate = 1;
                attempts++;
            }
            return 0;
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
