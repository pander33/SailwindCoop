using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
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

                MarketGoodsDto[] goodsOut = port.Goods.ToArray();
                if (MarketModifiers.Count > 0 && goodsOut.Length > 0)
                {
                    var adjusted = new MarketGoodsDto[goodsOut.Length];
                    for (int i = 0; i < goodsOut.Length; i++)
                    {
                        MarketGoodsDto g = goodsOut[i];
                        adjusted[i] = new MarketGoodsDto
                        {
                            GoodId = g.GoodId,
                            Supply = g.Supply,
                            BasePrice = g.BasePrice,
                            CurrentPrice = ApplyMarketPriceModifiers(port.PortId, g.GoodId, g.CurrentPrice),
                        };
                    }
                    goodsOut = adjusted;
                }

                return new MarketSnapshotMsg
                {
                    RequestId = query.RequestId,
                    PortId = port.PortId,
                    PortRevision = port.PortRevision,
                    Goods = goodsOut,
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
                if (TryGetWalletTransferReceipt(fromPlayerId, requestGuid, nowUtcMs, out OperationReceiptMsg cached))
                    return cached;

                if (currencyIndex < 0 || currencyIndex >= 4 || amount <= 0 || fromPlayerId == toPlayerId)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Invalid transfer arguments.");

                if (!_db.Players.TryGetValue(fromPlayerId, out PlayerRecord sender) ||
                    !_db.Players.TryGetValue(toPlayerId, out PlayerRecord receiver) ||
                    !receiver.IsOnline)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Recipient unavailable.");

                int[] senderWallet = ResolveActiveWallet(sender, out var senderShared);
                int[] receiverWallet = ResolveActiveWallet(receiver, out var receiverShared);
                if (senderWallet == null || senderWallet.Length <= currencyIndex ||
                    receiverWallet == null || receiverWallet.Length <= currencyIndex)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "A wallet is unavailable.");
                if (ReferenceEquals(senderWallet, receiverWallet))
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Both players share one wallet.");
                int senderBefore = senderWallet[currencyIndex], receiverBefore = receiverWallet[currencyIndex];
                if (senderBefore < amount)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Insufficient funds.");
                if ((long)receiverBefore + amount > int.MaxValue)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Recipient currency overflow.");

                ulong worldEpoch = _db.WorldEpoch;
                uint senderNetId = sender.CurrentNetId, receiverNetId = receiver.CurrentNetId;
                bool senderOnline = sender.IsOnline;
                Guid senderCrew = sender.CrewId, receiverCrew = receiver.CrewId;

                if (PluginHooks != null)
                {
                    ModHookVerdict verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.WalletTransfer,
                        PlayerId = fromPlayerId,
                        ActorNetId = senderNetId,
                        TotalCostOrDelta = amount,
                        CurrencyIndex = currencyIndex,
                    });
                    if (TryGetWalletTransferReceipt(fromPlayerId, requestGuid, nowUtcMs, out cached))
                        return cached; // a reentrant caller already observed the committed operation
                    if (verdict.IsDenied)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, verdict.Reason);
                }

                // Policies may re-enter the economy, move a member, or disconnect a
                // participant under this same lock. Commit only the wallet preimages
                // they actually approved, not fresh lookups or a clamped second debit.
                if (worldEpoch != _db.WorldEpoch ||
                    !_db.Players.TryGetValue(fromPlayerId, out var liveSender) || !ReferenceEquals(liveSender, sender) ||
                    !_db.Players.TryGetValue(toPlayerId, out var liveReceiver) || !ReferenceEquals(liveReceiver, receiver) ||
                    liveSender.IsOnline != senderOnline || !liveReceiver.IsOnline ||
                    liveSender.CurrentNetId != senderNetId || liveReceiver.CurrentNetId != receiverNetId ||
                    liveSender.CrewId != senderCrew || liveReceiver.CrewId != receiverCrew ||
                    !ReferenceEquals(ResolveActiveWallet(liveSender, out var liveSenderShared), senderWallet) ||
                    !ReferenceEquals(ResolveActiveWallet(liveReceiver, out var liveReceiverShared), receiverWallet) ||
                    !ReferenceEquals(liveSenderShared, senderShared) || !ReferenceEquals(liveReceiverShared, receiverShared) ||
                    senderWallet[currencyIndex] != senderBefore || receiverWallet[currencyIndex] != receiverBefore)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "A wallet or participant changed before payment.");

                int senderAfter = senderBefore - amount, receiverAfter = receiverBefore + amount;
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
                    bw.Write(senderAfter);
                    bw.Write(receiverAfter);
                });

                var commit = new PreparedExistingCommerce(WalOpKind.WalletTransfer, fromPlayerId, requestGuid,
                    facts, resultPayload, opId =>
                    {
                        senderWallet[currencyIndex] = senderAfter;
                        receiverWallet[currencyIndex] = receiverAfter;
                        AdvanceOp(opId);
                    });
                OperationReceiptMsg receipt = CommitExistingCommerce(commit, nowUtcMs);
                NotifyCommittedEconomyOp(receipt, WalOpKind.WalletTransfer, fromPlayerId, -1, amount, currencyIndex, 0, 0, nowUtcMs);
                return receipt;
            }
        }

        private bool TryGetWalletTransferReceipt(Guid actor, Guid request, long now, out OperationReceiptMsg receipt)
        {
            receipt = null;
            if (!_receipts.TryGet(actor, request, now, out var prior)) return false;
            // Legacy receipts may contain only the two resulting balances (or
            // none), not intent. Never mutate again or mislabel another operation.
            if (prior.OpKind != (ushort)WalOpKind.WalletTransfer)
            {
                receipt = RejectedReceipt(request, OperationReceiptStatus.Conflict, "Request ID already in use.");
                return true;
            }
            receipt = new OperationReceiptMsg
            {
                OperationId = prior.OperationId, ClientRequestGuid = request,
                DomainRevision = prior.DomainRevision, Status = (byte)OperationReceiptStatus.DuplicateCached,
                ResultPayload = prior.ResultPayload ?? Array.Empty<byte>(),
            };
            return true;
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

                uint previewItemId = PeekNextItemId();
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
                        TargetItemId = previewItemId,
                    });
                    if (verdict.IsDenied)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, verdict.Reason);

                    if (TryGetCachedReceipt(buyerPlayerId, requestGuid, nowUtcMs, out OperationReceiptMsg reentrantCached))
                    {
                        if (reentrantCached.Status != (byte)OperationReceiptStatus.Rejected && reentrantCached.ResultPayload.Length >= 4)
                            allocatedItemId = BitConverter.ToUInt32(reentrantCached.ResultPayload, 0);
                        return reentrantCached;
                    }
                    if (!_db.Players.TryGetValue(buyerPlayerId, out buyer) ||
                        !_db.Markets.TryGetValue(portId, out port))
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Shop state changed.");
                    shelf = FindShelf(port, merchantKey, slotKey);
                    if (shelf == null || shelf.Sold || shelf.CurrencyIndex < 0 || shelf.CurrencyIndex >= 4)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Shelf already sold.");
                    buyerWallet = ResolveActiveWallet(buyer, out _);
                    if (buyerWallet[shelf.CurrencyIndex] < shelf.Price)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Insufficient funds.");
                }
                if (!_db.AllowsPrefab(shelf.PrefabIndex))
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Unknown shop item prefab.");
                uint newItemId = PeekNextItemId();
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

                if (!_db.AllowsPrefab(goodPrefabIndex) || goodCount <= 0 || goodCount > 64 || currencyIndex < 0 || currencyIndex >= 4 ||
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
                {
                    if (cached.Status != (byte)OperationReceiptStatus.Rejected &&
                        cached.ResultPayload != null && cached.ResultPayload.Length >= 4)
                    {
                        int n = BitConverter.ToInt32(cached.ResultPayload, 0);
                        if (n >= 0 && n <= 512 && cached.ResultPayload.Length >= 4 + n * 4)
                        {
                            var restored = new uint[n];
                            for (int i = 0; i < n; i++)
                                restored[i] = BitConverter.ToUInt32(cached.ResultPayload, 4 + i * 4);
                            createdIds = restored;
                        }
                    }
                    return cached;
                }

                uint[] consumed = consumedIds ?? Array.Empty<uint>();
                int[] prefabs = createdPrefabs ?? Array.Empty<int>();
                if (Array.Exists(prefabs, id => !_db.AllowsPrefab(id)))
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Unknown created item prefab.");
                if (consumed.Length > 512 || prefabs.Length > 512)
                    return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Compound item operation exceeds limit.");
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

                    if (TryGetCachedReceipt(playerId, requestGuid, nowUtcMs, out OperationReceiptMsg reentrantCached))
                    {
                        if (reentrantCached.Status != (byte)OperationReceiptStatus.Rejected &&
                            reentrantCached.ResultPayload != null && reentrantCached.ResultPayload.Length >= 4)
                        {
                            int n = BitConverter.ToInt32(reentrantCached.ResultPayload, 0);
                            if (n >= 0 && n <= 512 && reentrantCached.ResultPayload.Length >= 4 + n * 4)
                            {
                                var restored = new uint[n];
                                for (int i = 0; i < n; i++)
                                    restored[i] = BitConverter.ToUInt32(reentrantCached.ResultPayload, 4 + i * 4);
                                createdIds = restored;
                            }
                        }
                        return reentrantCached;
                    }
                    for (int i = 0; i < consumed.Length; i++)
                    {
                        if (!_db.Items.TryGetValue(consumed[i], out ItemRecord item) ||
                            item.Placement == ItemPlacementKind.Tombstone)
                            return RejectedReceipt(requestGuid, OperationReceiptStatus.Conflict, "Input item unavailable.");
                    }
                }

                uint[] newIds = PeekNextItemIds(prefabs.Length);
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
            long nowUtcMs,
            bool allowDebt = false)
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
                if ((!allowDebt && nextBalance < 0) || nextBalance < int.MinValue || nextBalance > int.MaxValue)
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

                    if (TryGetCachedReceipt(playerId, requestGuid, nowUtcMs, out OperationReceiptMsg reentrantCached))
                        return reentrantCached;
                    if (!_db.Players.TryGetValue(playerId, out p))
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Unknown player or currency.");
                    wallet = TryResolveExplicitWalletTarget(p, targetMode);
                    if (wallet == null)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Shared crew treasury is no longer active for this player.");
                    nextBalance = (long)wallet[currencyIndex] + deltaAmount;
                    if ((!allowDebt && nextBalance < 0) || nextBalance < int.MinValue || nextBalance > int.MaxValue)
                        return RejectedReceipt(requestGuid, OperationReceiptStatus.Rejected, "Insufficient or overflowing balance for wallet delta.");
                }

                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)9);
                    bw.Write(playerId.ToByteArray());
                    bw.Write(currencyIndex);
                    bw.Write(deltaAmount);
                    bw.Write(targetMode);
                    if (allowDebt) bw.Write(true);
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
                    opId => ApplyBalanceDelta(playerId, currencyIndex, deltaAmountValue, opId, targetMode, allowDebt));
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


        private void ApplyShopBuy(Guid buyerId, int portId, string merchantKey, int slotKey, int price, int currency, uint itemId, int prefab, Vector3 pos, ulong opId)
        {
            if (currency >= 0 && currency < 4 && _db.Players.TryGetValue(buyerId, out PlayerRecord buyer))
            {
                int[] wallet = ResolveActiveWallet(buyer, out _);
                if (wallet != null && currency < wallet.Length)
                    wallet[currency] = Math.Max(0, wallet[currency] - price);
            }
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
                uint[] retired = CollectClosedLegacyFreight(crew, cleaned);

                ulong nextOpId = Math.Max(_wal.LastOperationId, _db.LastOperationId) + 1;
                byte[] facts = EncodeFacts(bw =>
                {
                    bw.Write((byte)12);
                    bw.Write(crewId.ToByteArray());
                    bw.Write(count);
                    for (int i = 0; i < count; i++)
                        WorldDatabase.WriteSavedMission(bw, cleaned[i]);
                    // Older facts end after the journal. Make the closure atomic
                    // with the observed set instead of inferring it again on replay.
                    if (retired.Length > 0)
                    {
                        bw.Write(retired.Length);
                        foreach (uint itemId in retired) bw.Write(itemId);
                    }
                });
                _wal.AppendAndApply(new WalRecord
                {
                    OperationId = nextOpId,
                    OpKind = (ushort)WalOpKind.CrewMissionMutation,
                    PlayerId = actorPlayerId,
                    ClientRequestGuid = Guid.Empty,
                    UtcMs = nowUtcMs,
                    Facts = facts,
                }, op =>
                {
                    crew.SavedMissions.Clear();
                    for (int i = 0; i < count; i++) crew.SavedMissions.Add(cleaned[i]);
                    LegacyMissionCargoFence.Record(_db, retired);
                    if (!_replayingWal)
                        foreach (uint id in retired) ReassignedCargo.Add(_db.Items[id]);
                    AdvanceOp(op);
                });
            }
        }

        private ulong CommitCrewMutation(
            Guid playerId,
            CrewMutationSubOp subOp,
            long nowUtcMs,
            Action<BinaryWriter> writeSubFacts,
            Action applyAction) => CommitCrewMutationWithId(playerId, subOp, nowUtcMs, writeSubFacts, _ => applyAction());

        private ulong CommitCrewMutationWithId(Guid playerId, CrewMutationSubOp subOp, long nowUtcMs,
            Action<BinaryWriter> writeSubFacts, Action<ulong> applyAction)
        {
            ulong nextOpId = Math.Max(_wal.LastOperationId, _db.LastOperationId) + 1;
            byte[] facts = EncodeFacts(bw =>
            {
                bw.Write((byte)11);
                bw.Write((byte)subOp);
                writeSubFacts(bw);
            });
            _wal.AppendAndApply(new WalRecord
            {
                OperationId = nextOpId,
                OpKind = (ushort)WalOpKind.CrewMutation,
                PlayerId = playerId,
                ClientRequestGuid = Guid.Empty,
                UtcMs = nowUtcMs,
                Facts = facts,
            }, op =>
            {
                applyAction(op);
                AdvanceOp(op);
            });
            return nextOpId;
        }


        public bool SyncPlayerReputation(Guid playerId, int[] reputation, long nowUtcMs) =>
            SyncPlayerReputationCore(playerId, reputation, nowUtcMs, authenticatedPrivate: false);

        internal bool SyncAuthenticatedPlayerReputation(Guid playerId, int[] reputation, long nowUtcMs) =>
            SyncPlayerReputationCore(playerId, reputation, nowUtcMs, authenticatedPrivate: true);

        private bool SyncPlayerReputationCore(Guid playerId, int[] reputation, long nowUtcMs, bool authenticatedPrivate)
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

                ulong op = CommitCrewMutation(playerId, CrewMutationSubOp.SyncPlayerReputation, nowUtcMs, bw =>
                {
                    bw.Write(playerId.ToByteArray());
                    for (int i = 0; i < 8; i++) bw.Write(normalized[i]);
                }, () => ApplySyncPlayerReputation(playerId, normalized));
                // No wallet, mission, plugin callback or visibility change is part
                // of this operation. Record only the exact, already-applied WAL cut.
                if (authenticatedPrivate && _scopedPrivateJoin != null && !_replayingWal &&
                    string.IsNullOrEmpty(AmbientPluginGuid) && _db.LastOperationId == op)
                    _scopedPrivateJoin.Record(op, _db.DomainRevision, playerId);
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

        // A confirmed vanilla hand-in is one commit. In particular, replay must not
        // need the transient route, the old bubble leader, or a separately saved item pose.
        internal sealed class PreparedDelivery
        {
            public Guid Crew;
            public uint Item, Lifecycle;
            public MissionEntry Before;
            public MissionEntry[] Journal;
            public int Origin, Destination, Reputation;
            public int HistoryDay;
            public string HistoryDestination;

            public void Write(BinaryWriter w)
            {
                w.Write(Crew.ToByteArray());
                w.Write(Item);
                w.Write(Lifecycle);
                WorldDatabase.WriteSavedMission(w, Before);
                w.Write(Origin);
                w.Write(Destination);
                w.Write(Reputation);
                w.Write(Journal.Length);
                foreach (var m in Journal) WorldDatabase.WriteSavedMission(w, m);
            }

            public static PreparedDelivery Read(BinaryReader r)
            {
                var value = new PreparedDelivery
                {
                    Crew = new Guid(r.ReadBytes(16)), Item = r.ReadUInt32(), Lifecycle = r.ReadUInt32(),
                    Before = WorldDatabase.ReadSavedMission(r),
                    Origin = r.ReadInt32(), Destination = r.ReadInt32(), Reputation = r.ReadInt32(),
                };
                int n = r.ReadInt32();
                if (n < 0 || n > CrewMissionRequestMsg.MaxMissions || value.Item == 0 || value.Crew == Guid.Empty ||
                    value.Destination < 0 || value.Destination >= 4 || value.Origin < -1 || value.Origin >= 4)
                    throw new InvalidDataException("Invalid prepared mission delivery.");
                value.Journal = new MissionEntry[n];
                for (int i = 0; i < n; i++) value.Journal[i] = WorldDatabase.ReadSavedMission(r);
                return value;
            }
        }

        private void ApplyPreparedDelivery(PreparedDelivery delivery) => ApplyPreparedDelivery(_db, delivery);

        private static void ApplyPreparedDelivery(WorldDatabase db, PreparedDelivery delivery)
        {
            var crew = db.Crews[delivery.Crew];
            crew.SavedMissions.Clear();
            crew.SavedMissions.AddRange(delivery.Journal);
            if (!crew.SavedMissions.Exists(x => x.MissionIndex == delivery.Before.MissionIndex))
                db.Sidecars.Remove(FreightKey(crew.CrewId, delivery.Before.MissionIndex));
            if (!db.Items.TryGetValue(delivery.Item, out var item))
            {
                item = new ItemRecord { ItemId = delivery.Item, PrefabIndex = delivery.Before.GoodPrefabIndex,
                    MissionIndex = delivery.Before.MissionIndex };
                db.Items.Add(delivery.Item, item);
            }
            item.Placement = ItemPlacementKind.Tombstone;
            item.TombstoneReason = "MissionDeliver";
            item.HolderPlayerId = Guid.Empty;
            item.LifecycleRevision = unchecked(delivery.Lifecycle + 1);
            if (delivery.Reputation == 0) return;
            ApplyCrewReputationInternal(db, delivery.Crew, (byte)delivery.Destination, delivery.Reputation);
            if (delivery.Origin >= 0)
                ApplyCrewReputationInternal(db, delivery.Crew, (byte)delivery.Origin, delivery.Reputation);
        }

        internal bool CreditCrewMissionReward(Guid actorId, int currency, int amount,
            IReadOnlyList<Guid> onlineCrewmates, long nowUtcMs, out int each, out int actorAmount, out bool shared,
            PreparedDelivery delivery = null)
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
                if (delivery == null && amount == 0) return true;
                if (delivery != null)
                {
                    if (actor.CrewId != delivery.Crew || !_db.Crews.TryGetValue(delivery.Crew, out var crew) ||
                        !_db.Items.TryGetValue(delivery.Item, out var item) || item.LifecycleRevision != delivery.Lifecycle ||
                        item.MissionIndex != delivery.Before.MissionIndex || !crew.SavedMissions.Contains(delivery.Before) ||
                        !CanDeliverCargo(actor, item, delivery.Before.GoodPrefabIndex, delivery.Before.DestinationPort))
                        return false;
                }

                // Store each wallet's recipient and split in one WAL record so replay uses
                // the membership and wallet mode decided at delivery time.
                var kind = delivery == null ? CrewMutationSubOp.CreditMissionReward : CrewMutationSubOp.PreparedMissionDelivery;
                CommitCrewMutationWithId(actorId, kind, nowUtcMs, writer =>
                {
                    delivery?.Write(writer);
                    writer.Write(actorId.ToByteArray());
                    writer.Write(treasuryId.ToByteArray());
                    writer.Write(currency);
                    writer.Write(actorShare);
                    writer.Write(perRecipient);
                    writer.Write(recipients.Count);
                    foreach (Guid recipient in recipients) writer.Write(recipient.ToByteArray());
                    if (delivery != null) WritePreparedHistoryFacts(writer, delivery);
                }, op =>
                {
                    if (delivery != null)
                    {
                        ApplyPreparedDelivery(delivery);
                        AppendPreparedHistory(op, delivery, actorId, currency, actorShare, perRecipient, recipients);
                    }
                    ApplyMissionReward(actorId, treasuryId, currency, actorShare, perRecipient, recipients);
                });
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

        private void ApplyCrewReputationInternal(Guid crewId, byte safeRegion, int repAmount) =>
            ApplyCrewReputationInternal(_db, crewId, safeRegion, repAmount);

        private static void ApplyCrewReputationInternal(WorldDatabase db, Guid crewId, byte safeRegion, int repAmount)
        {
            if (!db.Crews.TryGetValue(crewId, out CrewRecord crew) || crew == null) return;
            int idx = safeRegion < 8 ? safeRegion : 0;
            for (int i = 0; i < crew.MemberPlayerIds.Count; i++)
            {
                if (!db.Players.TryGetValue(crew.MemberPlayerIds[i], out PlayerRecord member) || member == null)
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


        private void ReplayCrewMissionMutation(BinaryReader br, ulong opId)
        {
            Guid crewId = new Guid(br.ReadBytes(16));
            int count = ReadCheckedWalCount(br, br.BaseStream, 5, 1, "crew mission count");
            var missions = new List<MissionEntry>(count);
            for (int i = 0; i < count; i++)
                missions.Add(WorldDatabase.ReadSavedMission(br));
            if (br.BaseStream.Position != br.BaseStream.Length)
            {
                int n = ReadCheckedWalCount(br, br.BaseStream, LegacyMissionCargoFence.MaxItems, sizeof(uint), "closed legacy freight count");
                if (n == 0 || br.BaseStream.Length - br.BaseStream.Position != n * (long)sizeof(uint))
                    throw new InvalidDataException("Invalid closed legacy freight batch.");
                var retired = new uint[n];
                for (int i = 0; i < n; i++)
                {
                    uint id = br.ReadUInt32();
                    if (id == 0 || i > 0 && id <= retired[i - 1])
                        throw new InvalidDataException("Invalid closed legacy freight identity.");
                    retired[i] = id;
                }
                LegacyMissionCargoFence.Record(_db, retired);
            }
            if (_db.Crews.TryGetValue(crewId, out CrewRecord crew))
            {
                crew.SavedMissions.Clear();
                crew.SavedMissions.AddRange(missions);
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
                    TransferCrewMissionsOnDisband(oldCrew, global, playerId);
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


    }
}
