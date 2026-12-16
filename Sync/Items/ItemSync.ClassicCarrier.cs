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
            internal Vector3 WithdrawRealPosition, SourceRealPosition;
            internal Quaternion SourceRotation;
            internal int SourceAge;
            internal int[] Wallet;
        }

        private readonly Dictionary<uint, float> _classicCarrierRate = new Dictionary<uint, float>();
        private readonly Dictionary<uint, HostCarrierOrder> _classicCarrierOffers = new Dictionary<uint, HostCarrierOrder>();
        private readonly Dictionary<Guid, HostCarrierOrder> _classicCarrierSaving = new Dictionary<Guid, HostCarrierOrder>();
        private readonly List<Guid> _classicCarrierSaved = new List<Guid>();
        private ClassicCarrierMessage _classicCarrierClient;
        private float _nextClassicCarrierStatus, _nextClassicCarrierSave;

        internal static bool AdvertiseClassicCarrier(CoopNet net) =>
            net != null && net.OverSteam && !SessionGateway.IsDedicatedActive && SessionGateway.IsP2PHost(net) &&
            PaidCartNativeHooks.ClassicReady && ItemPatches.ClassicCarrierFenceReady && EconomyOverhaulCompat.ClassicCarrierGuardReady && SavePatches.CargoSaveReady && SavePatches.StagedLoadReady &&
            Plugin.Cfg.ClassicHostCarrierTransactions.Value && Plugin.Cfg.SharedWallet.Value;

        internal bool BlocksClassicNativeCartBulk =>
            !SessionGateway.IsDedicatedActive && _net.OverSteam &&
            (IsHostSession ? AdvertiseClassicCarrier(_net) :
             IsClientSession && (_net.HostModFeatures & ClassicCarrierMessage.Feature) != 0);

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
            if (!(item is ShipItemCrate) || !item.big || !item.sold || !(item.amount > 0) || item.nailed) return false;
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
            if (_classicCarrierSaving.TryGetValue(order.Order, out var saving))
            {
                if (saving.Steam == steam && saving.Offer.SameOrder(order))
                    SendClassicCarrierReply(peer, saving.Offer.Copy(ClassicCarrierStep.Saving));
                return;
            }
            var paid = ClassicCarrierJournal.Find(GameState.modData, order.World, steam, order.Order);
            if (paid != null)
            {
                if (paid.SameOrder(order))
                    SendClassicCarrierReply(peer, paid.Copy(ClassicCarrierStep.Committed));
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
                if (!TryQuoteClassicCarrier(order, actor, out var quote, out var entry, out _, out _))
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
                !TryQuoteClassicCarrier(order, actor, out var current, out var actual, out var carrier, out var landing) ||
                !ReferenceEquals(actual, pending.Entry) || GetTrackedRevision(actual.InstanceId) != pending.Revision ||
                current.Coin != pending.Offer.Coin || current.Fee != pending.Offer.Fee || PlayerGold.currency[current.Coin] < current.Fee)
            {
                SendClassicCarrierReply(peer, order.Copy(ClassicCarrierStep.Declined));
                return;
            }
            CommitClassicCarrier(pending, carrier, landing, peer);
        }

        private bool TryQuoteClassicCarrier(ClassicCarrierMessage request, uint actor, out ClassicCarrierMessage quote,
            out ItemEntry entry, out CargoCarrier carrier, out Vector3 landing)
        {
            quote = null; carrier = null; landing = default;
            RefreshItems(force: true);
            entry = HostLookup(request.Item, request.Prefab);
            if (!IsCurrentItemEntry(entry) || !CanUseClassicCarrierStock(entry.Item) || LocalHand(entry.Item) ||
                !HasClassicCarrierNativeRegistration(entry.Saveable, request.Item) ||
                entry.InventorySlot >= 0 || CrateIdOf(entry) != 0 || _pendingCargoRequests.ContainsKey(entry.InstanceId) ||
                _pendingBootstrapMemberships.TryGet(entry.InstanceId, out _) || ItemComponents.InStove(entry.Item) ||
                entry.Item.itemRigidbodyC?.GetBody() == null) return false;
            var carriers = CargoCarrier.carriers;
            if (carriers == null || request.Carrier >= carriers.Length ||
                (carrier = carriers[request.Carrier]) == null || carrier.cargo == null ||
                carrier.portIndex != request.Carrier || !CoordSpace.Ready) return false;
            var players = Runtime.CoopBehaviour.Instance?.Players;
            if (players == null || !players.TryGetPlacedPlayerRealPos(actor, out Vector3 actorPosition) ||
                FindClassicCarrierMerchant(request.Carrier, actorPosition) is not Transform merchant || merchant == null) return false;
            if (request.Withdraw && !TryClassicCarrierLanding(merchant, out landing)) return false;
            int slot = carrier.cargo.IndexOf(entry.Item);
            if (request.Withdraw
                ? (entry.HolderNetId != 0 || slot < 0 || !CargoMembershipMatches(entry.Item, request.Carrier))
                : (slot >= 0 || !CargoMembershipMatches(entry.Item, -1) ||
                   !ClassicCarrierDepositSource(entry, actor, actorPosition))) return false;
            int coin = (int)carrier.currency;
            int fee = request.Withdraw ? Mathf.RoundToInt(carrier.GetWithdrawPrice(slot)) : carrier.GetTransportPrice(entry.Item);
            if (coin < 0 || coin >= PlayerGold.currency.Length || fee < 0) return false;
            quote = request.Copy(ClassicCarrierStep.Offer);
            quote.Token = Guid.NewGuid(); quote.Fee = fee; quote.Coin = coin;
            return quote.Valid;
        }

        private static Transform FindClassicCarrierMerchant(int carrierIndex, Vector3 actorPosition)
        {
            Transform nearest = null;
            float best = float.MaxValue;
            // CargoStorageUI registers a nearby transport NPC, not the carrier's
            // bookkeeping transform. Honor the game's 180m cart-mode limit.
            foreach (var candidate in UnityEngine.Object.FindObjectsOfType<CargoTransportDude>())
            {
                if (candidate == null || !candidate.isActiveAndEnabled) continue;
                float distance = (CoordSpace.LocalToReal(candidate.transform.position) - actorPosition).sqrMagnitude;
                if (distance < best && ClassicCarrierAccess.Merchant(carrierIndex, candidate.carrierIndex, distance))
                {
                    nearest = candidate.transform;
                    best = distance;
                }
            }
            return nearest;
        }

        private static readonly Vector2[] ClassicLandingOffsets =
        {
            new Vector2(0f, 2.5f), new Vector2(2.5f, 0f), new Vector2(-2.5f, 0f), new Vector2(0f, -2.5f),
            new Vector2(2.6f, 2.6f), new Vector2(-2.6f, 2.6f), new Vector2(2.6f, -2.6f), new Vector2(-2.6f, -2.6f)
        };
        private static readonly Vector2[] ClassicLandingFootprint =
        {
            Vector2.zero, new Vector2(.58f, .58f), new Vector2(.58f, -.58f),
            new Vector2(-.58f, .58f), new Vector2(-.58f, -.58f)
        };

        private static bool TryClassicCarrierLanding(Transform merchant, out Vector3 landing)
        {
            landing = default;
            var ocean = Crest.OceanRenderer.Instance;
            if (ocean == null || merchant == null) return false;
            float sea = ocean.SeaLevel, wave = ocean.MaxVertDisplacement;
            var scenery = merchant.GetComponentInParent<IslandSceneryScene>();
            var horizon = merchant.GetComponentInParent<IslandHorizon>();
            foreach (var offset in ClassicLandingOffsets)
            {
                Vector3 center = merchant.position + new Vector3(offset.x, 0f, offset.y);
                float low = float.MaxValue, high = float.MinValue;
                foreach (var foot in ClassicLandingFootprint)
                {
                    Vector3 origin = center + new Vector3(foot.x, 2.5f, foot.y);
                    if (!Physics.Raycast(origin, Vector3.down, out var hit, 4f, Physics.DefaultRaycastLayers,
                            QueryTriggerInteraction.Ignore) ||
                        !ClassicLandingGround(hit.collider, merchant, scenery, horizon) ||
                        !ClassicCarrierAccess.DrySupport(hit.point.y, sea, wave, Vector3.Dot(hit.normal, Vector3.up)))
                    {
                        high = float.PositiveInfinity;
                        break;
                    }
                    low = Mathf.Min(low, hit.point.y);
                    high = Mathf.Max(high, hit.point.y);
                }
                if (!ClassicCarrierAccess.FootprintFits(low, high)) continue;
                var surface = new Vector3(center.x, high, center.z);
                if (Physics.CheckBox(surface + Vector3.up * .68f, new Vector3(.58f, .49f, .58f),
                    Quaternion.identity, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) continue;
                landing = surface + Vector3.up * .35f;
                return true;
            }
            return false;
        }

        private static bool ClassicLandingGround(Collider ground, Transform merchant, IslandSceneryScene scenery, IslandHorizon horizon)
        {
            if (ground == null || ground.attachedRigidbody != null ||
                ground.GetComponentInParent<ShipItem>() != null || ground.GetComponentInParent<SaveableObject>() != null ||
                ParentBoat(ground.transform) != null) return false;
            if (scenery != null && ground.GetComponentInParent<IslandSceneryScene>() == scenery) return true;
            if (horizon != null && ground.GetComponentInParent<IslandHorizon>() == horizon) return true;
            // Accept explicitly static scene terrain/dock geometry, not an
            // arbitrary collider from another loaded scenery instance.
            return ground.gameObject.scene == merchant.gameObject.scene && (ground.GetType().FullName == "UnityEngine.TerrainCollider" || ground.gameObject.isStatic);
        }

        private bool ClassicCarrierDepositSource(ItemEntry entry, uint actor, Vector3 actorPosition)
        {
            var item = entry.Item;
            bool actorHandOccupied = false;
            foreach (var held in _heldEntries)
                if (held.HolderNetId == actor && held.InventorySlot < 0)
                { actorHandOccupied = true; break; }
            var body = item.GetItemRigidbody();
            bool obstructed = body == null || body.GetCurrentInventorySlot() != null || body.GetCurrentBox() != null ||
                item.held != null || item.currentActualBoat != null || ParentBoat(item.transform) != null ||
                IsHanging(item) || IsProxyAttached(item) || RestingHouseOf(item) != null || !item.gameObject.activeInHierarchy;
            return ClassicCarrierAccess.LooseDeposit(actorHandOccupied, entry.HolderNetId, obstructed,
                (CoordSpace.LocalToReal(item.transform.position) - actorPosition).sqrMagnitude);
        }

        private static bool HasClassicCarrierNativeRegistration(SaveablePrefab expected, int instance)
        {
            var prefabs = SaveLoadManager.instance?.GetCurrentPrefabs();
            if (expected == null || prefabs == null) return false;
            // DoSaveGame enumerates this exact list, not the co-op item registry.
            bool found = false;
            foreach (var prefab in prefabs)
            {
                if (prefab == null || prefab.instanceId != instance) continue;
                if (found || !ReferenceEquals(prefab, expected)) return false;
                found = true;
            }
            return found;
        }

        private void CommitClassicCarrier(HostCarrierOrder pending, CargoCarrier carrier, Vector3 landing, NetPeer peer)
        {
            var order = pending.Offer;
            var e = pending.Entry;
            int target = order.Withdraw ? -1 : order.Carrier;
            pending.SourceRealPosition = CoordSpace.LocalToReal(e.Item.transform.position);
            pending.SourceRotation = e.Item.transform.rotation;
            pending.SourceAge = e.Item.daysInStorage;
            pending.Wallet = PlayerGold.currency;
            try
            {
                if (TryApplyCargoMembership(e.Item, target, projectAge: false, reportFault: false) != ItemApplyStatus.Applied)
                    throw new InvalidOperationException("Cart membership could not be applied.");

                CancelCrateRequest(e.InstanceId);
                CancelPendingDynamic(e.Item);
                ClearClientHeldPose(e);
                SetHolder(e, 0);
                _localHeld.Remove(e.Item);
                // The committed item must be persistent even if the guest disconnects before
                // picking it up. Save a loose dockside item or the native carrier slot.
                Vector3 local = order.Withdraw ? landing : carrier.transform.position;
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    e.Item.held = null;
                    EnsureWorldParentState(e.Item);
                    e.Item.transform.SetPositionAndRotation(local, order.Withdraw ? Quaternion.identity : carrier.transform.rotation);
                    if (!order.Withdraw) RestoreHiddenVisualsOnly(e.Item, restoreScale: false);
                    // A physics frame must not roll a loose crate off the dock before capture.
                    SetRootCollider(e.Item, false);
                    MoveProxyToItem(e.Item, kinematic: true, Vector3.zero);
                }
                e.Item.daysInStorage = 0;
                if (order.Withdraw) pending.WithdrawRealPosition = CoordSpace.LocalToReal(local);
                if (!ClassicCarrierPrefabRowMatches(e.Saveable?.PrepareSaveData(), pending))
                    throw new InvalidOperationException("This crate cannot be saved at the requested destination.");

            }
            catch (Exception error)
            {
                RestoreClassicCarrierSource(pending);
                Plugin.Logger?.LogWarning("[Classic cart] " + error.Message);
                SendClassicCarrierReply(peer, order.Copy(ClassicCarrierStep.Declined));
                return;
            }
            pending.Expires = Time.unscaledTime + 20f;
            _classicCarrierSaving[order.Order] = pending;
            _nextClassicCarrierSave = 0f;
            SendClassicCarrierReply(peer, order.Copy(ClassicCarrierStep.Saving));
        }

        private void RestoreClassicCarrierSource(HostCarrierOrder pending)
        {
            Runtime.PatchGuard.Run(() =>
            {
                var item = pending.Entry.Item;
                int source = pending.Offer.Withdraw ? pending.Offer.Carrier : -1;
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    if (TryApplyCargoMembership(item, source, projectAge: false) != ItemApplyStatus.Applied)
                        throw new InvalidOperationException("The unpaid cart placement could not be restored.");
                    item.transform.SetPositionAndRotation(CoordSpace.RealToLocal(pending.SourceRealPosition), pending.SourceRotation);
                    if (source < 0) EnterFreeDynamic(item, CoordFrame.World, Vector3.zero, "unpaid cart placement restored");
                    else MoveProxyToItem(item, kinematic: true, Vector3.zero);
                    item.daysInStorage = pending.SourceAge;
                }
            }, CargoTradeCapture.Report);
        }

        private void CancelClassicCarrierSave(HostCarrierOrder pending)
        {
            _classicCarrierSaving.Remove(pending.Offer.Order);
            if (pending.Offer.World != HostTradeWorld()) return;
            RestoreClassicCarrierSource(pending);
            SendClassicCarrierResult(pending, ClassicCarrierStep.Declined);
        }

        private void SendClassicCarrierResult(HostCarrierOrder order, ClassicCarrierStep step)
        {
            if (!SessionGateway.IsP2PHost(_net)) return;
            foreach (uint player in _net.ReadyClientIds(ClassicCarrierMessage.Feature))
                if (_net.AuthenticatedClassicSteamId(player) == order.Steam)
                    _net.SendToPlayer(player, order.Offer.Copy(step).Encode(), DeliveryMethod.ReliableOrdered);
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
                if (pair.Value.Offer.World != world || Time.unscaledTime >= pair.Value.Expires)
                    _classicCarrierSaved.Add(pair.Key);
            foreach (var id in _classicCarrierSaved) CancelClassicCarrierSave(_classicCarrierSaving[id]);
            _classicCarrierSaved.Clear();
            if (_classicCarrierSaving.Count != 0)
                Runtime.PatchGuard.Run(SavePatches.SaveCargoCheckpoint, CargoTradeCapture.Report);
        }

        internal bool HasClassicCarrierSavePending => _classicCarrierSaving.Count != 0;

        internal bool ClassicCarrierSaveProtects(ShipItem item)
        {
            if (!HasClassicCarrierSavePending || ReferenceEquals(item, null)) return false;
            foreach (var pending in _classicCarrierSaving.Values)
                if (ReferenceEquals(pending.Entry.Item, item))
                    return true;
            return false;
        }

        internal bool ClassicCarrierSaveProtects(int id)
        {
            if (!HasClassicCarrierSavePending) return false;
            foreach (var pending in _classicCarrierSaving.Values)
                if (pending.Offer.Item == id && pending.Offer.World == HostTradeWorld())
                    return true;
            return false;
        }

        internal void ValidateClassicCarrierSave(SaveContainer saved)
        {
            if (!HasClassicCarrierSavePending) return;
            // Exactly one staged Classic order at a time. No live wallet/journal
            // mutation occurs until the atomic native save has succeeded.
            HostCarrierOrder pending = null;
            foreach (var order in _classicCarrierSaving.Values) { pending = order; break; }
            var offer = pending.Offer;
            if (offer.World != HostTradeWorld())
            {
                CancelClassicCarrierSave(pending);
                return;
            }
            if (Time.unscaledTime >= pending.Expires || saved == null || saved.modData == null || pending.Wallet == null ||
                !ReferenceEquals(saved.playerCurrency, pending.Wallet) ||
                !ReferenceEquals(PlayerGold.currency, pending.Wallet) ||
                !ClassicCarrierAccess.CanPay(offer.Coin, offer.Fee, pending.Wallet) ||
                !ClassicCarrierJournal.CanAppend(saved.modData, pending.Steam, offer) ||
                !ClassicCarrierSnapshotMatches(saved, pending))
            {
                CancelClassicCarrierSave(pending);
                // The in-memory source was restored, but the already-captured
                // container can still contain the staged placement. Abort this
                // write once; the next normal save is not held by this order.
                throw new InvalidOperationException("The shared cart order was cancelled without fees. Save again to capture the restored world.");
            }
            saved.playerCurrency = (int[])saved.playerCurrency.Clone();
            saved.modData = new Dictionary<string, string>(saved.modData);
            saved.playerCurrency[offer.Coin] -= offer.Fee;
            ClassicCarrierJournal.Put(saved.modData, pending.Steam, offer);
        }

        private static bool ClassicCarrierSnapshotMatches(SaveContainer saved, HostCarrierOrder order)
        {
            if (saved?.savedPrefabs == null) return false;
            SavePrefabData found = null;
            foreach (var row in saved.savedPrefabs)
            {
                if (row == null || row.instanceId != order.Offer.Item) continue;
                if (found != null) return false; // conflicting native identity cannot prove this item
                found = row;
            }
            return ClassicCarrierPrefabRowMatches(found, order);
        }

        private static bool ClassicCarrierPrefabRowMatches(SavePrefabData found, HostCarrierOrder order)
        {
            if (found == null || found.instanceId != order.Offer.Item) return false;
            Vector3 position = found.position;
            return ClassicCarrierAccess.SavedPlacement(order.Offer.Prefab, order.Offer.Carrier, order.Offer.Withdraw,
                found.prefabIndex, found.inventorySlot, found.crateId, found.itemParentObject, found.isSold,
                found.isNailed, found.itemAmount, found.itemMissionIndex,
                (position - order.WithdrawRealPosition).sqrMagnitude);
        }

        private void AfterClassicCarrierSave(SaveContainer saved)
        {
            if (!HasClassicCarrierSavePending) return;
            try
            {
                foreach (var pair in _classicCarrierSaving)
                {
                    var order = pair.Value;
                    var receipt = ClassicCarrierJournal.Find(saved.modData, order.Offer.World, order.Steam, order.Offer.Order);
                    if (!order.Offer.SameOrder(receipt) || order.Offer.Token != receipt.Token ||
                        order.Offer.Fee != receipt.Fee || order.Offer.Coin != receipt.Coin) continue;
                    ClassicCarrierJournal.Put(GameState.modData, order.Steam, order.Offer);
                    order.Wallet[receipt.Coin] = saved.playerCurrency[receipt.Coin];
                    _classicCarrierSaved.Add(pair.Key);
                    if (receipt.Fee > 0) Runtime.PatchGuard.Run(() =>
                        DayLogs.instance?.dayLogs[receipt.Coin].LogTransaction(-receipt.Fee, TransactionCategory.other),
                        CargoTradeCapture.Report);
                    var e = order.Entry;
                    if (e.Item != null)
                        Runtime.PatchGuard.Run(() =>
                        {
                            if (order.Offer.Withdraw)
                                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                                    EnterFreeDynamic(e.Item, CoordFrame.World, Vector3.zero, "saved cart checkout");
                            if (!SessionGateway.IsP2PHost(_net)) return;
                            var state = BuildState(e, _net.Clock.ServerTick);
                            RecordHostSentPose(e, state, clearDeferredFar: true);
                            SessionGateway.Send(_net, state, DeliveryMethod.ReliableOrdered);
                        }, CargoTradeCapture.Report);
                    SendClassicCarrierResult(order, ClassicCarrierStep.Committed);
                }
            }
            finally
            {
                foreach (var id in _classicCarrierSaved) _classicCarrierSaving.Remove(id);
                _classicCarrierSaved.Clear();
            }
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
