using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private sealed class HostCarrierOrder
        {
            internal ClassicCarrierMessage Offer;
            internal ItemEntry Entry;
            internal uint Actor, Revision;
            internal ulong Steam;
            internal float Expires;
            internal string SaveKey;
        }

        private readonly Dictionary<uint, float> _classicCarrierRate = new Dictionary<uint, float>();
        private readonly Dictionary<uint, HostCarrierOrder> _classicCarrierOffers = new Dictionary<uint, HostCarrierOrder>();
        private readonly Dictionary<Guid, HostCarrierOrder> _classicCarrierSaving = new Dictionary<Guid, HostCarrierOrder>();
        private readonly List<Guid> _classicCarrierSaved = new List<Guid>();
        private ClassicCarrierMessage _classicCarrierClient;
        private float _nextClassicCarrierStatus, _nextClassicCarrierSave;

        internal static bool AdvertiseClassicCarrier(CoopNet net) =>
            net != null && net.OverSteam && !SessionGateway.IsDedicatedActive && SessionGateway.IsP2PHost(net) &&
            PaidCartNativeHooks.ClassicReady && SavePatches.CargoSaveReady && SavePatches.StagedLoadReady &&
            Plugin.Cfg.ClassicHostCarrierTransactions.Value && Plugin.Cfg.SharedWallet.Value;

        private bool ClassicCarrierHostReady => AdvertiseClassicCarrier(_net) && WalletSync.Instance?.Shared == true &&
            WalletSync.Ready && !GameState.currentlyLoading && !GameState.inBed && !GameState.currentShipyard &&
            SaveLoadManager.instance != null && SaveLoadManager.readyToSave;

        internal bool HandleClassicCarrierClick(CargoCarrier carrier, ShipItem item, bool withdraw)
        {
            if (InteractionContext.Suppressed || !IsClientSession || !_net.OverSteam || SessionGateway.IsDedicatedActive ||
                (_net.HostModFeatures & ClassicCarrierMessage.Feature) == 0) return false;
            if (carrier == null || item == null || _tradeWorld == Guid.Empty || WalletSync.Instance?.Shared != true ||
                !TrySharedIdentity(item, out int id, out int prefab) || !CanUseClassicCarrierStock(item))
            {
                Runtime.CoopBehaviour.Notice("Shared cart checkout is available for synced, sealed trade crates. No fee was charged.");
                return true;
            }
            var active = _classicCarrierClient;
            if (active?.Step == ClassicCarrierStep.Confirm || active?.Step == ClassicCarrierStep.Saving)
            {
                Runtime.CoopBehaviour.Notice("The previous cart order is still being confirmed. No new fee was charged.");
                return true;
            }
            if (active?.Step == ClassicCarrierStep.Offer && active.World == _tradeWorld &&
                active.Item == id && active.Prefab == prefab && active.Carrier == carrier.portIndex && active.Withdraw == withdraw &&
                Time.unscaledTime < _nextClassicCarrierStatus)
            {
                _classicCarrierClient = active.Copy(ClassicCarrierStep.Confirm);
                _nextClassicCarrierStatus = Time.unscaledTime + 2f;
                SessionGateway.Send(_net, _classicCarrierClient.Encode(), DeliveryMethod.ReliableOrdered);
                return true;
            }
            var order = new ClassicCarrierMessage
            {
                Step = ClassicCarrierStep.Quote, World = _tradeWorld, Order = Guid.NewGuid(), Item = id,
                Prefab = prefab, Carrier = carrier.portIndex, Withdraw = withdraw
            };
            if (!order.Valid) return true;
            _classicCarrierClient = order;
            _nextClassicCarrierStatus = Time.unscaledTime + 3f;
            SessionGateway.Send(_net, order.Encode(), DeliveryMethod.ReliableOrdered);
            return true;
        }

        private static bool CanUseClassicCarrierStock(ShipItem item)
        {
            if (!(item is ShipItemCrate) || !item.sold || !(item.amount > 0) || item.nailed) return false;
            var good = item.GetComponent<Good>();
            return good != null && good.GetMissionIndex() < 0 && !EconomyOverhaulCompat.LocalFinanced(item);
        }

        internal void OnClassicCarrier(WorldAdminEnvelopeMsg envelope, NetPeer peer)
        {
            if (SessionGateway.IsDedicatedActive || !(_net?.OverSteam ?? false)) return;
            var order = ClassicCarrierMessage.Decode(envelope);
            if (order == null) return;
            if (SessionGateway.IsP2PHost(_net))
            {
                if (!_net.CanPeerExchangeItems(peer) || (_net.FeaturesOf(peer) & ClassicCarrierMessage.Feature) == 0 ||
                    (order.Step != ClassicCarrierStep.Quote && order.Step != ClassicCarrierStep.Confirm &&
                     order.Step != ClassicCarrierStep.Status)) return;
                uint actor = _net.PlayerNetIdForPeer(peer);
                ulong steam = _net.AuthenticatedClassicSteamId(actor);
                if (steam == 0 || order.World != HostTradeWorld()) return;
                try { ReceiveClassicCarrierOrder(order, actor, steam, peer); }
                catch (Exception error) { Plugin.Logger.LogWarning("[Classic cart] " + error.Message); }
            }
            else if (IsClientSession && SessionGateway.IsFromServerOrHost(_net, peer) &&
                (_net.HostModFeatures & ClassicCarrierMessage.Feature) != 0 && order.World == _tradeWorld)
                ReceiveClassicCarrierReply(order);
        }

        private void ReceiveClassicCarrierReply(ClassicCarrierMessage reply)
        {
            if (!reply.SameOrder(_classicCarrierClient))
            {
                if (_classicCarrierClient == null && reply.Step == ClassicCarrierStep.Committed)
                    Runtime.CoopBehaviour.Notice("The previous shared cart order was saved (" + reply.Fee + " coins).");
                return;
            }
            if (reply.Step == ClassicCarrierStep.Offer && _classicCarrierClient.Step == ClassicCarrierStep.Quote)
            {
                _classicCarrierClient = reply;
                _nextClassicCarrierStatus = Time.unscaledTime + 8f;
                string unit = PlayerGold.GetCurrencyName(reply.Coin);
                Runtime.CoopBehaviour.Notice("Cart fee: " + reply.Fee + " " + unit + ". Repeat the cart action to confirm.");
            }
            else if (reply.Step == ClassicCarrierStep.Saving)
            {
                if (_classicCarrierClient.Step == ClassicCarrierStep.Confirm)
                {
                    ReleaseConfirmedClassicDeposit(reply);
                    Runtime.CoopBehaviour.Notice("Cart order accepted. Waiting for the host to save it.");
                }
                _classicCarrierClient = reply;
                _nextClassicCarrierStatus = Time.unscaledTime + 2f;
            }
            else if (reply.Step == ClassicCarrierStep.Committed || reply.Step == ClassicCarrierStep.Declined)
            {
                if (reply.Step == ClassicCarrierStep.Committed && _classicCarrierClient.Step == ClassicCarrierStep.Confirm)
                    ReleaseConfirmedClassicDeposit(reply);
                _classicCarrierClient = null;
                Runtime.CoopBehaviour.Notice(reply.Step == ClassicCarrierStep.Declined
                    ? "The host declined the cart order. No fee was charged."
                    : reply.Withdraw ? "Cart order saved. Pick up the crate beside the cart." : "Crate stored and cart order saved.");
            }
        }

        private void ReleaseConfirmedClassicDeposit(ClassicCarrierMessage order)
        {
            if (order.Withdraw) return;
            var item = FindSharedItem(order.Item, order.Prefab);
            if (item != null && item.held != null && item.held.GetHeldItem() == item)
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                    ReleaseHeldFromPointer(item.held, item);
        }

        private void ReceiveClassicCarrierOrder(ClassicCarrierMessage order, uint actor, ulong steam, NetPeer peer)
        {
            var paid = ClassicCarrierJournal.Find(GameState.modData, order.World, steam, order.Order);
            if (paid != null)
            {
                if (paid.SameOrder(order))
                    SendClassicCarrierReply(peer, paid.Copy(_classicCarrierSaving.ContainsKey(order.Order) ?
                        ClassicCarrierStep.Saving : ClassicCarrierStep.Committed));
                return;
            }
            if (!ClassicCarrierHostReady || order.Step == ClassicCarrierStep.Status)
            {
                SendClassicCarrierReply(peer, order.Copy(ClassicCarrierStep.Declined));
                return;
            }
            if (order.Step == ClassicCarrierStep.Quote)
            {
                float now = Time.unscaledTime;
                if (_classicCarrierRate.TryGetValue(actor, out float next) && now < next) return;
                _classicCarrierRate[actor] = now + .25f;
                if (!TryQuoteClassicCarrier(order, actor, out var quote, out var entry, out _))
                {
                    SendClassicCarrierReply(peer, order.Copy(ClassicCarrierStep.Declined));
                    return;
                }
                _classicCarrierOffers[actor] = new HostCarrierOrder
                {
                    Offer = quote, Actor = actor, Steam = steam, Entry = entry, Revision = GetTrackedRevision(entry.InstanceId),
                    Expires = Time.unscaledTime + 10f,
                };
                SendClassicCarrierReply(peer, quote);
                return;
            }
            if (!_classicCarrierOffers.TryGetValue(actor, out var pending) || pending.Steam != steam ||
                !pending.Offer.SameOrder(order) || pending.Offer.Token != order.Token ||
                Time.unscaledTime >= pending.Expires)
            {
                SendClassicCarrierReply(peer, order.Copy(ClassicCarrierStep.Declined));
                return;
            }
            _classicCarrierOffers.Remove(actor);
            if (SavePatches.WorldSaveBusy || !ClassicCarrierJournal.CanAppend(GameState.modData, steam, order) ||
                _classicCarrierSaving.Count != 0 ||
                !TryQuoteClassicCarrier(order, actor, out var current, out var actual, out var carrier) ||
                !ReferenceEquals(actual, pending.Entry) || GetTrackedRevision(actual.InstanceId) != pending.Revision ||
                current.Coin != pending.Offer.Coin || current.Fee != pending.Offer.Fee || PlayerGold.currency[current.Coin] < current.Fee)
            {
                SendClassicCarrierReply(peer, order.Copy(ClassicCarrierStep.Declined));
                return;
            }
            CommitClassicCarrier(pending, carrier, peer);
        }

        private bool TryQuoteClassicCarrier(ClassicCarrierMessage request, uint actor, out ClassicCarrierMessage quote,
            out ItemEntry entry, out CargoCarrier carrier)
        {
            quote = null; carrier = null;
            RefreshItems(force: true);
            entry = HostLookup(request.Item, request.Prefab);
            if (!IsCurrentItemEntry(entry) || !CanUseClassicCarrierStock(entry.Item) || LocalHand(entry.Item) ||
                entry.InventorySlot >= 0 || CrateIdOf(entry) != 0 || _pendingCargoRequests.ContainsKey(entry.InstanceId) ||
                ItemComponents.InStove(entry.Item) || entry.Item.itemRigidbodyC?.GetBody() == null) return false;
            var carriers = CargoCarrier.carriers;
            if (carriers == null || request.Carrier >= carriers.Length ||
                (carrier = carriers[request.Carrier]) == null || carrier.cargo == null ||
                !carrier.gameObject.activeInHierarchy || carrier.portIndex != request.Carrier || !CoordSpace.Ready) return false;
            var players = Runtime.CoopBehaviour.Instance?.Players;
            if (players == null || !players.IsRemoteAvatarPlaced(actor) ||
                !players.TryGetModPlayerInfo(actor, out var avatar, out _, out _) || avatar == null ||
                (avatar.position - carrier.transform.position).sqrMagnitude > 35f * 35f) return false;
            int slot = carrier.cargo.IndexOf(entry.Item);
            if (request.Withdraw
                ? (entry.HolderNetId != 0 || slot < 0 || !CargoMembershipMatches(entry.Item, request.Carrier))
                : (entry.HolderNetId != actor || slot >= 0 || !CargoMembershipMatches(entry.Item, -1))) return false;
            int coin = (int)carrier.currency;
            int fee = request.Withdraw ? Mathf.RoundToInt(carrier.GetWithdrawPrice(slot)) : carrier.GetTransportPrice(entry.Item);
            if (coin < 0 || coin >= PlayerGold.currency.Length || fee < 0) return false;
            quote = request.Copy(ClassicCarrierStep.Offer);
            quote.Token = Guid.NewGuid(); quote.Fee = fee; quote.Coin = coin;
            return quote.Valid;
        }

        private void CommitClassicCarrier(HostCarrierOrder pending, CargoCarrier carrier, NetPeer peer)
        {
            var order = pending.Offer;
            var e = pending.Entry;
            int source = order.Withdraw ? order.Carrier : -1;
            int target = order.Withdraw ? -1 : order.Carrier;
            if (TryApplyCargoMembership(e.Item, target, reportFault: false) != ItemApplyStatus.Applied)
            {
                TryApplyCargoMembership(e.Item, source, reportFault: false);
                SendClassicCarrierReply(peer, order.Copy(ClassicCarrierStep.Declined));
                return;
            }
            CancelCrateRequest(e.InstanceId);
            CancelPendingDynamic(e.Item);
            ClearClientHeldPose(e);
            SetHolder(e, 0);
            _localHeld.Remove(e.Item);
            // The committed item must be persistent even if the guest disconnects before
            // picking it up. Save a loose dockside item or the native carrier slot.
            Vector3 local = carrier.transform.position + (order.Withdraw ? carrier.transform.forward * 10f + Vector3.up * .25f : Vector3.zero);
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                e.Item.held = null;
                EnsureWorldParentState(e.Item);
                e.Item.transform.SetPositionAndRotation(local, carrier.transform.rotation);
                if (order.Withdraw) EnterFreeDynamic(e.Item, CoordFrame.World, Vector3.zero, "confirmed cart checkout");
                else
                {
                    RestoreHiddenVisualsOnly(e.Item, restoreScale: false);
                    MoveProxyToItem(e.Item, kinematic: true, Vector3.zero);
                }
            }
            e.Item.daysInStorage = 0;
            pending.SaveKey = ClassicCarrierJournal.Put(GameState.modData, pending.Steam, order);
            PlayerGold.currency[order.Coin] -= order.Fee;
            _classicCarrierSaving[order.Order] = pending;
            if (order.Fee > 0) Runtime.PatchGuard.Run(() =>
                DayLogs.instance?.dayLogs[order.Coin].LogTransaction(-order.Fee, TransactionCategory.other), CargoTradeCapture.Report);
            _nextClassicCarrierSave = 0f;
            SendClassicCarrierReply(peer, order.Copy(ClassicCarrierStep.Saving));
            var state = BuildState(e, _net.Clock.ServerTick);
            RecordHostSentPose(e, state, clearDeferredFar: true);
            SessionGateway.Send(_net, state, DeliveryMethod.ReliableOrdered);
        }

        private void SendClassicCarrierReply(NetPeer peer, ClassicCarrierMessage reply) =>
            SessionGateway.Send(_net, peer, reply.Encode(), DeliveryMethod.ReliableOrdered);

        private void TickClassicCarrier()
        {
            if (SessionGateway.IsDedicatedActive) return;
            if (IsClientSession && _classicCarrierClient != null && Time.unscaledTime >= _nextClassicCarrierStatus)
            {
                if (_classicCarrierClient.Step == ClassicCarrierStep.Confirm || _classicCarrierClient.Step == ClassicCarrierStep.Saving)
                {
                    _nextClassicCarrierStatus = Time.unscaledTime + 2f;
                    SessionGateway.Send(_net, _classicCarrierClient.Copy(ClassicCarrierStep.Status).Encode(), DeliveryMethod.ReliableOrdered);
                }
                else _classicCarrierClient = null;
            }
            if (!SessionGateway.IsP2PHost(_net) || _classicCarrierSaving.Count == 0 || !GameState.playing ||
                GameState.currentlyLoading || Time.unscaledTime < _nextClassicCarrierSave || SavePatches.WorldSaveBusy) return;
            _nextClassicCarrierSave = Time.unscaledTime + 3f;
            Guid world = HostTradeWorld();
            foreach (var pair in _classicCarrierSaving)
                if (pair.Value.Offer.World != world || !ClassicCarrierJournal.IsSaved(GameState.modData, pair.Value.SaveKey))
                    _classicCarrierSaved.Add(pair.Key); // slot/world rollback removed the in-memory operation
            foreach (var id in _classicCarrierSaved) _classicCarrierSaving.Remove(id);
            _classicCarrierSaved.Clear();
            if (_classicCarrierSaving.Count != 0)
                Runtime.PatchGuard.Run(SavePatches.SaveCargoCheckpoint, CargoTradeCapture.Report);
        }

        private void AfterClassicCarrierSave(Dictionary<string, string> saved)
        {
            if (_classicCarrierSaving.Count == 0) return;
            foreach (var pair in _classicCarrierSaving)
            {
                var order = pair.Value;
                if (!ClassicCarrierJournal.IsSaved(saved, order.SaveKey)) continue;
                _classicCarrierSaved.Add(pair.Key);
                foreach (uint player in _net.ReadyClientIds(ClassicCarrierMessage.Feature))
                    if (_net.AuthenticatedClassicSteamId(player) == order.Steam)
                        _net.SendToPlayer(player, order.Offer.Copy(ClassicCarrierStep.Committed).Encode(), DeliveryMethod.ReliableOrdered);
            }
            foreach (var id in _classicCarrierSaved) _classicCarrierSaving.Remove(id);
            _classicCarrierSaved.Clear();
        }

        private bool AllowsLegacyClassicCarrier(NetPeer peer, ItemRequestMsg msg, ItemEntry entry)
        {
            bool negotiated = !SessionGateway.IsDedicatedActive && (_net.FeaturesOf(peer) & ClassicCarrierMessage.Feature) != 0;
            return !negotiated || ClassicCarrierMessage.AllowsLegacyMovement(negotiated, msg.Action,
                CargoPortOf(entry.Item), msg.CargoPort);
        }

        private void SendLatestClassicCarrier(NetPeer peer, Guid world)
        {
            if (SessionGateway.IsDedicatedActive || (_net.FeaturesOf(peer) & ClassicCarrierMessage.Feature) == 0) return;
            ulong steam = _net.AuthenticatedClassicSteamId(_net.PlayerNetIdForPeer(peer));
            var recent = ClassicCarrierJournal.Latest(GameState.modData, world, steam);
            if (recent != null && !_classicCarrierSaving.ContainsKey(recent.Order))
                SendClassicCarrierReply(peer, recent);
        }

        private void ForgetClassicCarrierActor(uint actor)
        {
            _classicCarrierOffers.Remove(actor);
            _classicCarrierRate.Remove(actor);
        }

        private void ClearClassicCarrier()
        {
            _classicCarrierOffers.Clear();
            _classicCarrierRate.Clear();
            // Hosting can stop and restart without reloading the same live world.
            // Retain the unsaved barrier so the next connection cannot receive a
            // committed result for a row that still exists only in live modData.
            _classicCarrierClient = null;
            _nextClassicCarrierSave = _nextClassicCarrierStatus = 0f;
        }
    }
}
