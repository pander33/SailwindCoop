using System;
using System.Collections.Generic;
using SailwindCoop.Runtime;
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
        private DedicatedTradeProfile _dedicatedTradeProfile;
        private float _nextTradeProfileOpen;
        private string _dedicatedTradeWorldId;
        private ulong _dedicatedTradeEpoch;
        private Guid _dedicatedTradePlayerId;
        private int _dedicatedTradeSlot = -1;

        private bool CanSendTradeSales => !AuthoritativeCargoTradePatches.RequiresAuthoritativeCargo &&
            IsClientSession && TradeProfileReady() &&
            _tradeWorld != Guid.Empty && (BetterTradeBookCompat.Ready || (EconomyOverhaulCompat.TradeSalesOn &&
            (SessionGateway.IsDedicatedPlaying || (_net.HostModFeatures & ModFeatures.EconomyTradeSales) != 0)));

        private bool PeerTrades(NetPeer peer) => SessionGateway.IsDedicatedPlaying ||
            (_net.FeaturesOf(peer) & (ModFeatures.VirtualCrewTrade | ClassicCarrierMessage.AnyCheckout | ClassicCarrierMessage.AnyRecovery)) != 0 ||
            (EconomyOverhaulCompat.TradeSalesOn && (_net.FeaturesOf(peer) & ModFeatures.EconomyTradeSales) != 0);

        private static Guid HostTradeWorld()
        {
            if (SessionGateway.IsDedicatedActive)
            {
                var dedicated = CoopBehaviour.Instance?.Dedicated;
                if (!SessionGateway.IsDedicatedPlaying || dedicated == null || dedicated.PlayerId == Guid.Empty)
                    return Guid.Empty;
                if (GameState.modData == null) GameState.modData = new Dictionary<string, string>();
                return TradeWorldIdentity.DeriveDedicated(dedicated.WorldId, dedicated.WorldEpoch);
            }
            if (GameState.modData == null) GameState.modData = new Dictionary<string, string>();
            return DiceJournal.Associate(GameState.modData);
        }

        internal void PrepareTradeSaleWorld(NetPeer peer)
        {
            if (PeerTrades(peer)) HostTradeWorld();
        }

        internal void SendTradeSaleBaseline(NetPeer peer)
        {
            if (!SessionGateway.IsBubbleLeader(_net) || !PeerTrades(peer)) return;
            Guid world = HostTradeWorld();
            if (world != Guid.Empty)
            {
                SessionGateway.Send(_net, peer, new TradeSaleReceiptMsg { World = world }, DeliveryMethod.ReliableOrdered);
                SendLatestClassicCarrier(peer, world);
            }
        }

        private bool TradeProfileReady() => !SessionGateway.IsDedicatedActive || EnsureDedicatedTradeWorld();

        private bool EnsureDedicatedTradeWorld()
        {
            if (!SessionGateway.IsDedicatedPlaying || !GameState.playing || GameState.currentlyLoading) return false;
            var dedicated = CoopBehaviour.Instance?.Dedicated;
            if (dedicated == null || dedicated.PlayerId == Guid.Empty) return false;
            int slot = LocalInstanceSlot.CurrentSlot;
            if (_dedicatedTradeProfile != null && _dedicatedTradePlayerId == dedicated.PlayerId &&
                _dedicatedTradeSlot == slot && _dedicatedTradeEpoch == dedicated.WorldEpoch &&
                string.Equals(_dedicatedTradeWorldId, dedicated.WorldId, StringComparison.Ordinal))
                return ObserveDedicatedTradeAuthority();
            Guid scope = TradeWorldIdentity.DeriveDedicated(dedicated.WorldId, dedicated.WorldEpoch);
            if (scope == Guid.Empty) return false;
            if (Time.unscaledTime < _nextTradeProfileOpen) return false;
            if (_dedicatedTradeProfile != null)
            {
                if ((_tradeProfileDirty || _cargoTradeDirty) && !PersistDedicatedTradeProfile()) return false;
                ClearTradeSaleSession();
            }
            var directory = Application.persistentDataPath;
            var baseWorld = TradeWorldIdentity.Derive(dedicated.WorldId);
            try
            {
                string slotFileName = LocalInstanceSlot.FormatSlotFileName("coop-trades", slot);
                string path = DedicatedTradeProfile.PathFor(directory, slotFileName, baseWorld, dedicated.PlayerId);
                _dedicatedTradeProfile = DedicatedTradeProfile.Open(path, baseWorld, scope,
                    () => CoopProfile.ReadLegacyTradeProfile(directory, slot));
                _tradeWorld = scope;
                _dedicatedTradeWorldId = dedicated.WorldId;
                _dedicatedTradeEpoch = dedicated.WorldEpoch;
                _dedicatedTradePlayerId = dedicated.PlayerId;
                _dedicatedTradeSlot = slot;
                _nextTradeRetry = _nextCargoTradeRetry = 0f;
                return ObserveDedicatedTradeAuthority();
            }
            catch (Exception e)
            {
                _nextTradeProfileOpen = Time.unscaledTime + 3f;
                Plugin.Logger?.LogWarning("[Cargo trade] Could not open Dedicated trade profile: " + e.Message);
                return false;
            }
        }

        private bool ObserveDedicatedTradeAuthority()
        {
            var authority = CoopBehaviour.Instance?.Authority;
            if (authority == null || !authority.HasBubbleAssignment || Time.unscaledTime < _nextTradeProfileOpen) return false;
            try
            {
                return _dedicatedTradeProfile.ObserveAuthority(authority.ActiveBubbleId, authority.ActiveBubbleEpoch,
                    authority.LeaderNetId);
            }
            catch (Exception e)
            {
                _nextTradeProfileOpen = Time.unscaledTime + 3f;
                Plugin.Logger?.LogWarning("[Cargo trade] Could not stage replaced authority trades for review: " + e.Message);
                return false;
            }
        }

        private TradeSaleJournal ActiveTradeSales => SessionGateway.IsDedicatedActive
            ? _dedicatedTradeProfile?.Sales : CoopProfile.TradeSales;
        private CargoTradeJournal ActiveCargoTrades => SessionGateway.IsDedicatedActive
            ? _dedicatedTradeProfile?.Cargo : CoopProfile.CargoTrades;

        private bool PersistTradeProfile() => !SessionGateway.IsDedicatedActive
            ? CoopProfile.SaveFromGame() : PersistDedicatedTradeProfile();

        private bool PersistDedicatedTradeProfile()
        {
            if (_dedicatedTradeProfile == null) return false;
            try
            {
                _dedicatedTradeProfile.Save();
                _tradeProfileDirty = _cargoTradeDirty = false;
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Cargo trade] Could not write Dedicated trade profile: " + e.Message);
                return false;
            }
        }

        private void ClearTradeSaleSession()
        {
            if (_dedicatedTradeProfile != null && (_tradeProfileDirty || _cargoTradeDirty))
                PersistDedicatedTradeProfile();
            _dedicatedTradeProfile = null;
            _dedicatedTradeWorldId = null;
            _dedicatedTradeEpoch = 0;
            _dedicatedTradePlayerId = Guid.Empty;
            _dedicatedTradeSlot = -1;
            _nextTradeProfileOpen = 0f;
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
            ClearClassicCarrier();
            _cargoTradeDirty = false;
            _notifiedClassicOrdersPaused = false;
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
            if (!TradeProfileReady() || ActiveTradeSales == null) return;
            TombstoneClientSoldInstance(instance);
            ActiveTradeSales.Pending.Add(Guid.NewGuid(), new TradeSaleJournal.Sale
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
            if (EnsureDedicatedTradeWorld() && _dedicatedTradeProfile.ReviewExpiredDispatches(Time.unscaledTime))
            {
                _tradeProfileDirty = _cargoTradeDirty = true;
                PersistDedicatedTradeProfile();
                CoopBehaviour.Notice("A cargo trade had no clear result. It was kept for review and will not be sent again.");
            }
            if (CanSendTradeSales && Time.unscaledTime >= _nextTradeRetry) SendPendingTradeSales();
            TickCargoTrades();
        }

        private void SendPendingTradeSales()
        {
            // Write local proceeds and the outgoing sale together in the profile.
            if (!TradeProfileReady() || ActiveTradeSales == null) return;
            _nextTradeRetry = Time.unscaledTime + 3f;
            if (_tradeProfileDirty)
            {
                _tradeProfileDirty = !PersistTradeProfile();
                if (_tradeProfileDirty && SessionGateway.IsDedicatedActive) return;
            }
            foreach (var entry in ActiveTradeSales.Pending)
            {
                var sale = entry.Value;
                if (sale.World != _tradeWorld) continue;
                if (SessionGateway.IsDedicatedPlaying && !_dedicatedTradeProfile.TryBeginDispatch(entry.Key, Time.unscaledTime)) continue;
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
            if (world == Guid.Empty || msg.World != world) return;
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
            if (!SessionGateway.IsBubbleMember(_net) || !SessionGateway.IsFromServerOrHost(_net, fromPeer) ||
                msg.World == Guid.Empty || (!HostCargoTrade && !allowEconomyOverhaul &&
                (_net.HostModFeatures & (ClassicCarrierMessage.AnyCheckout | ClassicCarrierMessage.AnyRecovery)) == 0)) return;
            if (!TradeProfileReady() || (SessionGateway.IsDedicatedActive && msg.World != _tradeWorld)) return;
            if (msg.Sale == Guid.Empty)
            {
                _tradeWorld = msg.World;
                BeginLanCart(fromPeer);
                _nextTradeRetry = 0f;
                _nextCargoTradeRetry = 0f;
                return;
            }
            if (ReceiveCargoTradeReceipt(msg, fromPeer)) return;
            var journal = ActiveTradeSales;
            if (journal != null && msg.World == _tradeWorld &&
                journal.Pending.TryGetValue(msg.Sale, out var sale) && sale.World == _tradeWorld)
            {
                // In Dedicated this is the leader's result, not a durable transaction receipt.
                if (SessionGateway.IsDedicatedActive)
                {
                    _dedicatedTradeProfile.CompleteDispatch(msg.Sale);
                    journal.NeedsReconciliation[msg.Sale] = sale;
                }
                _tradeProfileDirty |= journal.Pending.Remove(msg.Sale);
                if (SessionGateway.IsDedicatedActive) PersistDedicatedTradeProfile();
            }
        }
    }
}
