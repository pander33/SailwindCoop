using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private Guid _tradeWorld;
        private float _nextTradeRetry;
        private bool _tradeProfileDirty;

        private bool CanSendTradeSales => IsClientSession &&
            _tradeWorld != Guid.Empty && (BetterTradeBookCompat.Ready || (EconomyOverhaulCompat.TradeSalesOn &&
            (SessionGateway.IsDedicatedPlaying || (_net.HostModFeatures & ModFeatures.EconomyTradeSales) != 0)));

        private bool PeerTrades(NetPeer peer) => SessionGateway.IsDedicatedPlaying ||
            (_net.FeaturesOf(peer) & ModFeatures.VirtualCrewTrade) != 0 ||
            (EconomyOverhaulCompat.TradeSalesOn && (_net.FeaturesOf(peer) & ModFeatures.EconomyTradeSales) != 0);

        private static Guid HostTradeWorld()
        {
            if (GameState.modData == null) GameState.modData = new Dictionary<string, string>();
            if (SessionGateway.IsDedicatedPlaying)
                return TradeWorldIdentity.Derive(Runtime.CoopBehaviour.Instance.Dedicated.WorldId);
            return DiceJournal.Associate(GameState.modData);
        }

        internal void PrepareTradeSaleWorld(NetPeer peer)
        {
            if (PeerTrades(peer)) HostTradeWorld();
        }

        internal void SendTradeSaleBaseline(NetPeer peer)
        {
            if (SessionGateway.IsBubbleLeader(_net) && PeerTrades(peer))
                SessionGateway.Send(_net, peer, new TradeSaleReceiptMsg { World = HostTradeWorld() }, DeliveryMethod.ReliableOrdered);
        }

        private void EnsureDedicatedTradeWorld()
        {
            if (_tradeWorld == Guid.Empty && SessionGateway.IsDedicatedPlaying && GameState.playing && !GameState.currentlyLoading)
                _tradeWorld = HostTradeWorld();
        }

        private void ClearTradeSaleSession()
        {
            _tradeWorld = Guid.Empty;
            _nextTradeRetry = 0f;
            _tradeProfileDirty = false;
            _sentCargoTrades.Clear();
            _appliedCargoTrades.Clear();
            _unsavedCargoTrades.Clear();
            foreach (var preparation in _cargoPreparations.Values) DiscardCargoPreparation(preparation);
            _cargoPreparations.Clear();
            _rejectedCargoTrades.Clear();
            _deferredCargoSpawns.Clear();
            _nextCargoTradeRetry = 0f;
            _nextCargoSave = 0f;
            _cargoTradeDirty = false;
        }

        private void TombstoneClientSoldInstance(int instanceId)
        {
            if (instanceId <= 0) return;
            _tombstones.Add(instanceId);
            _deferredCargoSpawns.Remove(instanceId);
            _pendingSpawns.Remove(instanceId);
            _pendingStates.Remove(instanceId);
            _spawnWait.Remove(instanceId);
            RemoveCachedLocalItem(instanceId);
        }

        private void QueueTradeSale(int instance, int prefab, Guid author, bool flush)
        {
            TombstoneClientSoldInstance(instance);
            CoopProfile.TradeSales.Pending.Add(Guid.NewGuid(), new TradeSaleJournal.Sale
            {
                World = _tradeWorld, Author = author, Instance = instance, Prefab = prefab,
            });
            _tradeProfileDirty = true;
            if (flush) FlushTradeSales();
        }

        internal void FlushTradeSales()
        {
            EnsureDedicatedTradeWorld();
            if (_tradeProfileDirty && CanSendTradeSales) SendPendingTradeSales();
        }

        private void TickTradeSales()
        {
            EnsureDedicatedTradeWorld();
            if (CanSendTradeSales && Time.unscaledTime >= _nextTradeRetry) SendPendingTradeSales();
            TickCargoTrades();
        }

        private void SendPendingTradeSales()
        {
            // Write local proceeds and the outgoing sale together in the profile.
            if (_tradeProfileDirty) _tradeProfileDirty = !CoopProfile.SaveFromGame();
            _nextTradeRetry = Time.unscaledTime + 3f;
            foreach (var entry in CoopProfile.TradeSales.Pending)
            {
                var sale = entry.Value;
                if (sale.World != _tradeWorld) continue;
                TombstoneClientSoldInstance(sale.Instance);
                var saleMsg = new TradeSaleMsg
                {
                    World = sale.World, Sale = entry.Key, Author = sale.Author,
                    Instance = sale.Instance, Prefab = sale.Prefab,
                };
                if (SessionGateway.IsDedicatedPlaying)
                    SessionGateway.Send(_net, saleMsg, DeliveryMethod.ReliableOrdered);
                else
                    _net.SendMod(saleMsg, (_net.HostModFeatures & ModFeatures.EconomyTradeSales) != 0 && EconomyOverhaulCompat.TradeSalesOn
                        ? ModFeatures.EconomyTradeSales : ModFeatures.VirtualCrewTrade, DeliveryMethod.ReliableOrdered);
            }
        }

        internal void OnTradeSale(TradeSaleMsg msg, NetPeer peer)
        {
            if (!SessionGateway.IsBubbleLeader(_net) || (!SessionGateway.IsDedicatedPlaying && !PeerTrades(peer)) || msg.Sale == Guid.Empty) return;
            Guid world = HostTradeWorld();
            if (msg.World != world) return;
            var data = GameState.modData;
            if (!TradeSaleJournal.IsComplete(data, world, msg.Sale))
            {
                int id = msg.Author != Guid.Empty ? TradeSaleJournal.FindAuthor(data, world, msg.Author) : msg.Instance;
                if (id > 0 && (!ItemOwnership.CanSellFor(SessionGateway.SenderNetId(_net, peer), id) || !ConsumeTradedItem(id, msg.Prefab))) return;
                if (msg.Author != Guid.Empty) TradeSaleJournal.RecordAuthor(data, world, msg.Author, -1);
                TradeSaleJournal.Complete(data, world, msg.Sale);
            }
            SessionGateway.Send(_net, peer, new TradeSaleReceiptMsg { World = world, Sale = msg.Sale }, DeliveryMethod.ReliableOrdered);
        }

        private bool ConsumeTradedItem(int id, int prefab)
        {
            var item = HostFindItem(id, prefab);
            if (item == null)
            {
                if (!TryRemoveCachedLocalItem(id, prefab, out bool removed)) return false;
                if (removed)
                    SessionGateway.Send(_net, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = id }, DeliveryMethod.ReliableOrdered);
                return true;
            }
            if (_destroyingItems.Contains(item)) return true;
            var previous = _consumingItem;
            _consumingItem = item;
            try { item.DestroyItem(); }
            catch (Exception e) { Plugin.Logger.LogWarning("[ItemSync] Trade sale consume: " + e.Message); }
            finally { _consumingItem = previous; }
            if (item != null && !_destroyingItems.Contains(item)) return false;
            _consumeRefresh = true;
            if (!_receivingBatch) FlushReceivedItems();
            return true;
        }

        internal void OnTradeSaleReceipt(TradeSaleReceiptMsg msg, NetPeer fromPeer)
        {
            bool allowEconomyOverhaul = EconomyOverhaulCompat.TradeSalesOn &&
                (SessionGateway.IsDedicatedPlaying || (_net.HostModFeatures & ModFeatures.EconomyTradeSales) != 0);
            if (!SessionGateway.IsBubbleMember(_net) || msg.World == Guid.Empty ||
                (!HostCargoTrade && !allowEconomyOverhaul)) return;
            if (msg.Sale == Guid.Empty)
            {
                _tradeWorld = msg.World;
                _nextTradeRetry = 0f;
                _nextCargoTradeRetry = 0f;
                return;
            }
            if (ReceiveCargoTradeReceipt(msg, fromPeer)) return;
            var pending = CoopProfile.TradeSales.Pending;
            if (msg.World == _tradeWorld && pending.TryGetValue(msg.Sale, out var sale) && sale.World == _tradeWorld)
                _tradeProfileDirty |= pending.Remove(msg.Sale);
        }
    }
}
