using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        internal bool IsSessionActive => IsConnectedSession;
        internal bool IsRemoteSimulationItem(ShipItem item)
        {
            if (!IsClientSession || item == null) return false;
            if (_byItem.TryGetValue(item, out var entry)) return _hostIds.Contains(entry.InstanceId);
            return _hostIds.Contains(InstanceIdOf(item));
        }
        /// <summary>Rain fills a shared bottle on one machine only, the bubble leader's. A bottle on a belt
        /// belongs to its player, and one on a deck being handed over still has the previous leader's level.</summary>
        internal bool OwnsRainwater(ShipItem item) =>
            IsHostSession && item != null && item.GetCurrentInventorySlot() < 0 && !DeckAuthorityHeld(item) &&
            (!HeldByRemotePlayer(item) || IsRemoteInHand(item));
        internal void NotifyPipeUse(ShipItem item)
        {
            // The same mark as a pot: the state after the last puff must go out too.
            if (InteractionContext.Suppressed) return;
            _drainItem = item;
        }
        /// <summary>Client: the item in the local hand is simulated here (a pipe smoked, a pot
        /// emptied) and its state is reported to the host. The host's copy is older than the hand
        /// by a round trip, so <see cref="TryApplyItemState"/> takes only the world's values from it.</summary>
        private void SendHolderReport(ItemEntry entry)
        {
            var request = BuildRequest(entry, ItemAction.State, _clock.ServerTick);
            request.IsInteraction = false;
            entry.HolderReport = request.RequestId;
            SessionGateway.Send(request, LiteNetLib.DeliveryMethod.ReliableOrdered);
        }
        internal void PrepareHostItemAction(ShipItem first, ShipItem second = null)
        {
            if (!IsClientSession) return;
            ClearPendingHolderReport(first);
            if (!ReferenceEquals(second, first)) ClearPendingHolderReport(second);
        }
        private void ClearPendingHolderReport(ShipItem item)
        {
            if (item == null) return;
            if (ReferenceEquals(_drainItem, item)) _drainItem = null;
            if (_byItem.TryGetValue(item, out var entry)) entry.HolderReport = 0;
        }
        private bool HasUnfinishedOperationResult(int instanceId)
        {
            if (instanceId == 0 || _unfinishedResults.Count == 0) return false;
            for (int i = 0; i < _unfinishedResults.Count; i++)
            {
                var changed = _unfinishedResults[i]?.Message?.Changed;
                if (changed == null) continue;
                for (int j = 0; j < changed.Length; j++)
                    if (changed[j].InstanceId == instanceId) return true;
            }
            return false;
        }
        private const float DrainSendInterval = 0.2f;
        private ShipItem _drainItem;
        private float _lastDrainSent;
        /// <summary>A tilted pot is emptied by one machine: the one whose player holds it, or the host
        /// for a pot in nobody's hand. The game itself runs the spill wherever the pot is seen tilted.</summary>
        internal bool OwnsDrain(ShipItem item)
        {
            if (LocalHand(item)) return true;
            if (!_byItem.TryGetValue(item, out var entry)) return true; // not a shared item
            if (SessionGateway.IsBubbleMember()) return !_hostIds.Contains(entry.InstanceId);
            return entry.HolderNetId == 0;
        }
        /// <summary>The pot's level changed here. The host's change goes out with its item state
        /// stream; a client reports its own a few times a second (<see cref="TickDrain"/>).</summary>
        internal void NotifyDrain(ShipItem item)
        {
            if (InteractionContext.Suppressed || ItemOperationCapture.Absorb() || !IsClientSession) return;
            _drainItem = item;
        }
        private void TickDrain()
        {
            var item = _drainItem;
            if (item == null) { _drainItem = null; return; }
            // The mark stays until it is sent, so the level after the last sip always goes out.
            if (UnityEngine.Time.unscaledTime - _lastDrainSent < DrainSendInterval) return;
            _drainItem = null;
            // A pot already dropped went out with its level in the Drop; a State after it would
            // put the falling pot back at the hand. One put on the belt is still this player's,
            // and the request that put it there carries no level.
            if (!LocalHand(item) && !InPersonalInventory(item)) return;
            if (!_byItem.TryGetValue(item, out var entry) || !_hostIds.Contains(entry.InstanceId)) return;
            _lastDrainSent = UnityEngine.Time.unscaledTime;
            SendHolderReport(entry);
        }
        private bool _operationApplying;
        private readonly HashSet<ShipItem> _destroyingItems = new HashSet<ShipItem>();
        private sealed class PendingItemResult
        {
            internal ItemOperationResultMsg Message;
            internal readonly ItemResultProgress Progress = new ItemResultProgress();
        }
        private readonly Dictionary<ulong, PendingItemResult> _receivedOperations = new Dictionary<ulong, PendingItemResult>();
        private readonly List<PendingItemResult> _unfinishedResults = new List<PendingItemResult>();
        internal void MarkOperationDestroy(ShipItem item) { if (item != null) _destroyingItems.Add(item); }
        internal bool IsOperationDestroying(ShipItem item) => item != null && _destroyingItems.Contains(item);
        private const float OperationRetryInterval = 0.1f;
        private const float WaitingOperationTimeoutSeconds = 20f;
        private sealed class WaitingOperation
        {
            internal ItemOperationRequestMsg Request;
            internal float Waited;
            internal ShipItem[] StagedCrateItems;

            internal void DiscardStagedItems()
            {
                if (StagedCrateItems == null) return;
                foreach (var item in StagedCrateItems)
                    if (item != null) UnityEngine.Object.Destroy(item.gameObject);
                StagedCrateItems = null;
            }
        }
        private const int MaxCompletedOperations = 1024;
        private readonly HashSet<ulong> _completedOperationResults = new HashSet<ulong>();
        private readonly Queue<ulong> _completedOperationOrder = new Queue<ulong>();
        private readonly OperationLedger<byte[]> _operationResults = new OperationLedger<byte[]>();
        private sealed class LocalOperation
        {
            internal Dictionary<int, ShipItem> Created;
            internal int DeferredTarget;
        }
        private readonly Dictionary<uint, LocalOperation> _localOperations = new Dictionary<uint, LocalOperation>();
        private readonly Dictionary<ulong, WaitingOperation> _waitingOperations = new Dictionary<ulong, WaitingOperation>();
        private readonly List<WaitingOperation> _waitingOperationScratch = new List<WaitingOperation>();
        private float _nextOperationRetry;

        private bool IsOperationCreated(ShipItem item)
        {
            foreach (var operation in _localOperations.Values)
                if (operation.Created.ContainsValue(item)) return true;
            return IsPendingChopOutput(item);
        }
        internal bool IsPendingChopOutput(ShipItem item)
        {
            if (!IsClientSession || item == null || _localOperations.Count == 0) return false;
            int id = InstanceIdOf(item);
            if (_hostIds.Contains(id)) return false;
            foreach (var operation in _localOperations.Values)
                if (operation.DeferredTarget != 0 &&
                    (operation.Created.ContainsKey(id) || operation.Created.ContainsValue(item))) return true;
            return false;
        }

        internal bool IsPendingConversionTarget(ShipItem item)
        {
            if (!IsClientSession || item == null || _localOperations.Count == 0) return false;
            int id = InstanceIdOf(item);
            if (id == 0) return false;
            foreach (var operation in _localOperations.Values)
                if (operation.DeferredTarget == id) return true;
            return false;
        }

        internal bool IsAwaitingChopIdentity(ShipItem item)
            => IsClientSession && HasStableIdentity(item) &&
                (_pendingClientItems.Contains(item) || _pendingBeltWithdrawals.Contains(item) ||
                 !_baselineReady || (_baselineItems.Contains(item) && !_hostIds.Contains(InstanceIdOf(item))));

        // A member reports a delta. Comparing its before/after images (sometimes
        // of every item in the registry) must not mint simulator revisions.
        private ItemStateMsg CaptureOperationState(ItemEntry entry)
            => BuildStateInto(entry, _clock.ServerTick, new ItemStateMsg(), allowReuse: false,
                authorRevision: IsHostSession);

        internal Dictionary<ShipItem, ItemStateMsg> CaptureOperationItems()
        {
            RefreshItems(force: true);
            var result = new Dictionary<ShipItem, ItemStateMsg>();
            foreach (var e in _items)
                if (e.Item != null && (SessionGateway.IsBubbleLeader() || _hostIds.Contains(e.InstanceId))) result[e.Item] = CaptureOperationState(e);
            return result;
        }
        internal Dictionary<ShipItem, ItemStateMsg> CaptureOperationParticipants(ShipItem first, ShipItem second)
        {
            var result = new Dictionary<ShipItem, ItemStateMsg>(2);
            CaptureOperationParticipant(result, first);
            if (second != first) CaptureOperationParticipant(result, second);
            return result;
        }

        private void CaptureOperationParticipant(Dictionary<ShipItem, ItemStateMsg> into, ShipItem item)
        {
            if (item == null || !HasStableIdentity(item) || _destroyingItems.Contains(item)) return;
            if (!_byItem.TryGetValue(item, out var entry) || entry.InstanceId != InstanceIdOf(item))
            {
                RefreshItems(force: true);
                if (!_byItem.TryGetValue(item, out entry)) return;
            }
            if (SessionGateway.IsBubbleLeader() || _hostIds.Contains(entry.InstanceId))
                into[item] = CaptureOperationState(entry);
        }

        internal ItemStateMsg CaptureOperationItem(ShipItem item, bool created = false)
        {
            ItemEntry e;
            if (!_byItem.TryGetValue(item, out e)) e = new ItemEntry { Item = item, InstanceId = InstanceIdOf(item), PrefabIndex = PrefabIndexOf(item) };
            return created ? BuildState(e, _clock.ServerTick) : CaptureOperationState(e);
        }
        internal void SendOperation(Dictionary<ShipItem, ItemStateMsg> before, HashSet<int> consumed,
            HashSet<int> originalObjects, List<DamageRequestMsg> damage, string label, byte worldEffects, float totemAttraction,
            ItemStateMsg creationFrame, ShipItemLight refuelLamp = null, ShipItemLanternFuel refuelSource = null,
            ShipItemFood soupIngredient = null, ShipItemSalt saltSource = null, ShipItemFood saltTarget = null, NativeChopBatch<UnityEngine.GameObject> nativeChop = null)
        {
            if (!SessionGateway.IsConnected()) return;
            var changed = new List<ItemStateMsg>();
            var changes = new List<ItemOperationChange>();
            foreach (var pair in before)
            {
                if (consumed.Contains(pair.Value.InstanceId)) continue;
                if (pair.Key == null) { consumed.Add(pair.Value.InstanceId); continue; }
                var after = CaptureOperationItem(pair.Key);
                if (!IsClientSession)
                {
                    if (!ItemSemanticState.Equal(pair.Value, after)) changed.Add(after);
                    continue;
                }
                var change = ItemOperationChange.Between(pair.Value, after);
                if (ReferenceEquals(pair.Key, saltSource) && after.Amount < pair.Value.Amount)
                {
                    change.Fields = (change.Fields & ~ItemOperationFields.Amount) | ItemOperationFields.AmountSpent;
                    change.Values.Amount = pair.Value.Amount - after.Amount;
                    if (saltTarget != null && before.TryGetValue(saltTarget, out var food))
                    {
                        change.SaltTargetId = food.InstanceId;
                        change.SaltTargetPrefab = food.PrefabIndex;
                    }
                }
                else if (ReferenceEquals(pair.Key, saltTarget) && saltSource != null && before.ContainsKey(saltSource))
                    change.Fields &= ~ItemOperationFields.Salted;
                if (pair.Key == refuelLamp && refuelSource != null && refuelSource.oilBottle &&
                    before.TryGetValue(refuelSource, out var source))
                {
                    change.Fields &= ~ItemOperationFields.Health;
                    if (after.Health > pair.Value.Health)
                    {
                        change.Fields |= ItemOperationFields.LampFuel;
                        change.Values.Health = after.Health - pair.Value.Health;
                        change.OilSourceId = source.InstanceId;
                        change.OilSourcePrefab = source.PrefabIndex;
                    }
                }
                else if (ReferenceEquals(pair.Key, refuelLamp) && !ReferenceEquals(refuelSource, null) &&
                    before.TryGetValue(refuelSource, out var candle) && consumed.Contains(candle.InstanceId))
                    change.Fields = (change.Fields & ~ItemOperationFields.Health) | ItemOperationFields.ReplaceCandle;
                else if (ReferenceEquals(pair.Key, refuelSource) && refuelSource.oilBottle && before.ContainsKey(refuelLamp))
                    change.Fields &= ~ItemOperationFields.Health;
                if (label == "ShipItemSoup.DrinkOrSpill" && pair.Value.Details.Water > after.Details.Water)
                {
                    change.Fields &= ~(ItemOperationFields.Water | ItemOperationFields.Energy |
                        ItemOperationFields.UncookedEnergy | ItemOperationFields.Vitamins | ItemOperationFields.Protein);
                    change.Fields |= ItemOperationFields.SoupDrink;
                    change.Values.Details.Water = pair.Value.Details.Water - after.Details.Water;
                }
                if (pair.Key is ShipItemSoup && !ReferenceEquals(soupIngredient, null) &&
                    before.TryGetValue(soupIngredient, out var ingredient) && consumed.Contains(ingredient.InstanceId))
                {
                    change.Fields |= ItemOperationFields.SoupIngredient;
                    change.IngredientId = ingredient.InstanceId;
                    change.IngredientPrefab = ingredient.PrefabIndex;
                }
                if (change.Fields != ItemOperationFields.None) changes.Add(change);
            }
            var created = new List<CreatedItemState>();
            var localCreated = new Dictionary<int, ShipItem>();
            var sourceBoat = creationFrame?.Frame == CoordFrame.Boat ? BoatLocator.FindByIndex(creationFrame.BoatIndex) : null;
            if (nativeChop != null || originalObjects != null)
                foreach (var item in OperationProducts(originalObjects, nativeChop))
                    if (item != null && HasStableIdentity(item))
                    {
                        var state = CaptureOperationItem(item, created: true);
                        // ChopItem instantiates unparented wood. Until embark detection runs,
                        // it still needs to travel in the source item's moving deck frame.
                        if (state.Frame == CoordFrame.World && sourceBoat != null)
                        {
                            state.Frame = CoordFrame.Boat;
                            state.BoatIndex = creationFrame.BoatIndex;
                            state.Pos = sourceBoat.InverseTransformPoint(item.transform.position);
                            state.Rot = UnityEngine.Quaternion.Inverse(sourceBoat.rotation) * item.transform.rotation;
                            state.Vel = sourceBoat.InverseTransformDirection(state.Vel);
                        }
                        created.Add(new CreatedItemState { LocalId = state.InstanceId, State = state });
                        localCreated[state.InstanceId] = item;
                    }
            if (changed.Count == 0 && changes.Count == 0 && consumed.Count == 0 && created.Count == 0 && damage.Count == 0 && worldEffects == 0) return;
            if (++_nextRequest == 0) ++_nextRequest;
            uint operation = _nextRequest;
            foreach (var state in changed)
            {
                state.RequestId = operation;
                if (_byInstanceId.TryGetValue(state.InstanceId, out var entry))
                { entry.LastLocalRequest = operation; entry.Gate.Begin(operation); }
            }
            var dead = new List<int>(consumed).ToArray();
            if (SessionGateway.IsBubbleMember())
            {
                foreach (var change in changes)
                {
                    if (_byInstanceId.TryGetValue(change.Values.InstanceId, out var entry))
                    { entry.LastLocalRequest = operation; entry.Gate.Begin(operation); }
                    if (change.SaltTargetId != 0 && _byInstanceId.TryGetValue(change.SaltTargetId, out var food))
                    { food.LastLocalRequest = operation; food.Gate.Begin(operation); }
                }
                _localOperations[operation] = new LocalOperation {
                    Created = localCreated,
                    DeferredTarget = creationFrame != null && consumed.Contains(creationFrame.InstanceId) ? creationFrame.InstanceId : 0
                };
                SessionGateway.Send(new ItemOperationRequestMsg {
                    OperationId = operation, WorldEffects = worldEffects, TotemAttraction = totemAttraction, Changes = changes.ToArray(), Created = created.ToArray(),
                    Consumed = dead, Damage = damage.ToArray()
                }, LiteNetLib.DeliveryMethod.ReliableOrdered);
            }
            else
            {
                uint myNetId = SessionGateway.LocalNetId();
                foreach (int id in dead) _tombstones.Add(id);
                foreach (var state in changed)
                {
                    state.Requester = myNetId;
                    state.RequestId = operation;
                    if (_byInstanceId.TryGetValue(state.InstanceId, out var entry))
                    {
                        if (state.Revision == 0)
                        {
                            if (++entry.Revision == 0) ++entry.Revision;
                            state.Revision = entry.Revision;
                        }
                        entry.AckRequester = myNetId;
                        entry.AckRequest = operation;
                        entry.ContentEpoch.Record(state.Revision, myNetId);
                        ZeroInactiveStateVelocity(entry, state);
                        RecordHostSentPose(entry, state, clearDeferredFar: true);
                    }
                }
                foreach (var creation in created)
                {
                    if (creation.State != null && _byInstanceId.TryGetValue(creation.State.InstanceId, out var createdEntry))
                    {
                        ZeroInactiveStateVelocity(createdEntry, creation.State);
                        RecordHostSentPose(createdEntry, creation.State, clearDeferredFar: true);
                    }
                }
                var hull = new List<BoatDamageStateMsg>();
                foreach (var request in damage)
                { var state = BoatDamageSync.Instance?.OperationState(request.BoatIndex); if (state != null) hull.Add(state); }
                SessionGateway.Send(new ItemOperationResultMsg {
                    Actor = myNetId, OperationId = operation, WorldEffects = worldEffects, TotemAttraction = totemAttraction,
                    WeatherRevision = WeatherStormSync.Instance?.CaptureAttraction() ?? 0, WorldTick = _clock.ServerTick,
                    Hull = hull.ToArray(), Changed = changed.ToArray(),
                    Created = created.ToArray(), Consumed = dead
                }, LiteNetLib.DeliveryMethod.ReliableOrdered);
            }
            Remember("out operation " + label + " #" + operation);
        }

        public void OnOperationRequest(ItemOperationRequestMsg msg, LiteNetLib.NetPeer peer)
        {
            if (!SessionGateway.IsBubbleLeader()) return;
            uint actor = SessionGateway.SenderNetId();
            if (actor == 0) return;
            if ((msg.WorldEffects & ItemOperationBody.SealCrate) != 0 &&
                (msg.Changes.Length != 0 || msg.SealNailsId == 0 || msg.Created.Length != 1 || msg.Consumed.Length < 2)) return;
            msg.Actor = actor; // never trust a packet's claimed author.
            if (msg.HasCaulk) { ApplyDedicatedCaulk(msg); return; }
            if ((msg.WorldEffects & ItemOperationRequestMsg.KemySinkPair) != 0) { ApplyKemySink(msg, peer); return; }
            // Do not debit a source from an older post-mutation request without a paired live hull intent.
            if (SessionGateway.IsDedicatedActive && Array.Exists(msg.Damage, d => d.Action == DamageAction.AddOakum))
            { FinishMissingTarget(msg, ((ulong)actor << 32) | msg.OperationId, "Dedicated caulk requires a paired intent"); return; }
            ApplyOperation(msg, peer);
        }
        private void ApplyOperation(ItemOperationRequestMsg msg, LiteNetLib.NetPeer peer, bool refreshItems = true)
        {
            ulong key = ((ulong)msg.Actor << 32) | msg.OperationId;
            if (_operationResults.TryGet(msg.Actor, msg.OperationId, out var retained))
            {
                if (retained != null && SessionGateway.IsDedicatedPlaying && IsNativeChop(msg)) ReplayNativeChopReceipt(retained);
                else if (peer != null && retained != null) peer.Send(retained, LiteNetLib.DeliveryMethod.ReliableOrdered);
                return;
            }
            _waitingOperations.TryGetValue(key, out var waiting);
            // A retry reuses the admitted payload and the objects staged for that payload.
            if (waiting != null) msg = waiting.Request;
            bool sealingCrate = (msg.WorldEffects & ItemOperationBody.SealCrate) != 0;
            if (refreshItems) RefreshItems(force: true);
            bool refueling = Array.Exists(msg.Changes, c => c.Has(ItemOperationFields.LampFuel | ItemOperationFields.ReplaceCandle));
            ItemEntry lampEntry = null, fuelEntry = null;
            if (refueling)
            {
                if (!ReadLegacyLampFuel(msg, out var fuelChange, out int sourceId) ||
                    _tombstones.Contains(sourceId) || _tombstones.Contains(fuelChange.Values.InstanceId) ||
                    BlocksNativeLampLegacyItem(fuelChange.Values.InstanceId) || BlocksNativeLampLegacyItem(sourceId))
                { FinishMissingTarget(msg, key, "invalid or retired legacy lamp fuel pair"); return; }
                lampEntry = HostLookup(fuelChange.Values.InstanceId, fuelChange.Values.PrefabIndex);
                if (fuelChange.Fields == ItemOperationFields.LampFuel)
                    fuelEntry = HostLookup(sourceId, fuelChange.OilSourcePrefab);
                else
                    _byInstanceId.TryGetValue(sourceId, out fuelEntry);
                if (lampEntry?.Item == null || fuelEntry?.Item == null ||
                    DeckAuthorityHeld(lampEntry) || DeckAuthorityHeld(fuelEntry))
                { WaitForOperation(msg, peer, key); return; }
                if (!(lampEntry.Item is ShipItemLight lamp) || !(fuelEntry.Item is ShipItemLanternFuel fuel) ||
                    !lamp.sold || !fuel.sold || lamp.usesOil != fuel.oilBottle ||
                    fuel.oilBottle != (fuelChange.Fields == ItemOperationFields.LampFuel) ||
                    fuelEntry.HolderNetId != msg.Actor || fuelEntry.InventorySlot >= 0 ||
                    _destroyingItems.Contains(fuel) || !FiniteLampFuel(lamp.health) || lamp.health < 0f ||
                    !FiniteLampFuel(fuel.health) || fuel.health < 0f || !FiniteLampFuel(LampFull(lampEntry)) ||
                    LampFull(lampEntry) <= 0f)
                { FinishMissingTarget(msg, key, "lamp source is incompatible or no longer in the actor's hand"); return; }
            }
            // Distinct actions can consume the same object. Once it is gone, a second
            // conversion must not create another set of products from it.
            if ((msg.Created.Length != 0 || Array.Exists(msg.Changes, change =>
                    change.Has(ItemOperationFields.SoupIngredient | ItemOperationFields.ReplaceCandle))) &&
                Array.Exists(msg.Consumed, _tombstones.Contains))
            {
                FinishMissingTarget(msg, key, "conversion source already consumed");
                return;
            }
            if (sealingCrate && _tombstones.Contains(msg.SealNailsId))
            {
                FinishMissingTarget(msg, key, "sealing nails already removed");
                return;
            }
            // Bind all existing targets before applying any effects; loading is a technical wait.
            if (sealingCrate && HostLookup(msg.SealNailsId, msg.SealNailsPrefab)?.Item == null)
            { WaitForOperation(msg, peer, key); return; }
            foreach (var change in msg.Changes)
                if (!_tombstones.Contains(change.Values.InstanceId))
                {
                    var state = change.Values;
                    var item = HostLookup(state.InstanceId, state.PrefabIndex)?.Item;
                    if (change.SaltTargetId != 0 && _tombstones.Contains(change.SaltTargetId))
                    { FinishMissingTarget(msg, key, "food already consumed"); return; }
                    var binding = change.Has(ItemOperationFields.CookBinding | ItemOperationFields.FuelInserted | ItemOperationFields.FuelStove);
                    if (binding)
                    {
                        state.Details.HasCookable = change.Has(ItemOperationFields.CookBinding);
                        state.Details.HasFuel = change.Has(ItemOperationFields.FuelInserted | ItemOperationFields.FuelStove);
                    }
                    if (item == null ||
                        (binding && !ItemComponents.BindingsReady(item, state.Details)) ||
                        (change.Has(ItemOperationFields.Crate | ItemOperationFields.Cargo) && !MembershipTargetsReady(item, state)) ||
                        (change.SaltTargetId != 0 && HostLookup(change.SaltTargetId, change.SaltTargetPrefab)?.Item == null) ||
                        (change.Has(ItemOperationFields.SoupIngredient) && HostLookup(change.IngredientId, change.IngredientPrefab)?.Item == null))
                    { WaitForOperation(msg, peer, key); return; }
                }
            foreach (var damage in msg.Damage)
                if (BoatGenerationBook.Session.Compare(damage.BoatIndex, damage.Generation) != GenerationOrder.Past &&
                    !OperationHullReady(damage.BoatIndex, damage.Generation))
                { WaitForOperation(msg, peer, key); return; }
            foreach (int id in msg.Consumed)
                if (!_tombstones.Contains(id) && (!_byInstanceId.TryGetValue(id, out var target) || target.Item == null))
                { WaitForOperation(msg, peer, key); return; }
            foreach (var creation in msg.Created)
            {
                var state = creation.State;
                if (!CanCreateOperationItem(state) || !ItemComponents.BindingsReady(PrefabsDirectory.instance.directory[state.PrefabIndex].GetComponent<ShipItem>(), state.Details) ||
                    !CreationMembershipTargetsReady(state))
                { WaitForOperation(msg, peer, key); return; }
            }
            if ((msg.WorldEffects & 1) != 0 && Rainbow.instance == null)
            { WaitForOperation(msg, peer, key); return; }
            bool nativeChop = IsNativeChop(msg);
            if (!nativeChop && !PrepareCreatedCrateItems(msg, peer, key, ref waiting)) return;
            var result = new ItemOperationResultMsg
            {
                Actor = msg.Actor,
                OperationId = msg.OperationId,
                WorldEffects = sealingCrate ? ItemOperationBody.SealCrate : (byte)0,
            };
            if (!_operationResults.TryBegin(msg.Actor, msg.OperationId, null, out _)) return;
            _waitingOperations.Remove(key);
            var changed = new List<ItemStateMsg>(); var created = new List<CreatedItemState>();
            var consumed = new List<int>(); var hull = new List<BoatDamageStateMsg>();
            _operationApplying = true;
            try
            {
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    if (nativeChop && !CommitNativeChop(msg, created, consumed))
                        result.Status = ItemOperationBody.MissingTarget;
                    if (sealingCrate && !CommitSealedCrate(msg, changed, created, consumed))
                        result.Status = ItemOperationBody.MissingTarget;
                    if (refueling) CommitLegacyLampFuel(lampEntry, fuelEntry, msg, changed, consumed);
                    foreach (var change in msg.Changes)
                    {
                        if (nativeChop || sealingCrate || refueling) break;
                        var state = change.Values;
                        var e = HostLookup(state.InstanceId, state.PrefabIndex);
                        if (e?.Item == null) { result.Status = ItemOperationBody.MissingTarget; continue; }
                        try
                        {
                            ApplyOperationChange(change, e, msg, changed);
                        }
                        finally
                        {
                            RecordOperationChanged(e, msg.Actor, msg.OperationId, changed);
                        }
                    }
                    for (int i = 0; !nativeChop && !sealingCrate && i < msg.Created.Length; i++)
                    {
                        var creation = msg.Created[i];
                        var item = waiting?.StagedCrateItems?[i];
                        if (item != null)
                        {
                            // Its Start already ran. Publish it only now, at the operation's commit.
                            RegisterOperationItem(item, creation.State);
                            waiting.StagedCrateItems[i] = null;
                        }
                        else item = CreateOperationItem(creation.State);
                        if (item == null)
                        {
                            result.Status = ItemOperationBody.MissingTarget;
                            continue;
                        }
                        try
                        {
                            ApplyCreatedOperationState(item, creation.State);
                        }
                        finally
                        {
                            RefreshItems(force: true);
                            var createdEntry = _byItem[item];
                            var state = BuildState(createdEntry, _clock.ServerTick);
                            ZeroInactiveStateVelocity(createdEntry, state);
                            RecordHostSentPose(createdEntry, state, clearDeferredFar: true);
                            created.Add(new CreatedItemState { LocalId = creation.LocalId, State = state });
                        }
                    }
                    foreach (int id in msg.Consumed)
                    {
                        if (nativeChop || sealingCrate || refueling) break;
                        if (_byInstanceId.TryGetValue(id, out var e) && e.Item != null)
                        { e.Item.DestroyItem(); _destroyingItems.Add(e.Item); }
                        _tombstones.Add(id); consumed.Add(id);
                    }
                    foreach (var damage in msg.Damage)
                    {
                        if (BoatGenerationBook.Session.Compare(damage.BoatIndex, damage.Generation) == GenerationOrder.Past)
                        { result.Status = ItemOperationBody.MissingTarget; continue; }
                        try { BoatDamageSync.Instance.ApplyOperationDamage(damage); }
                        finally
                        {
                            var state = BoatDamageSync.Instance.OperationState(damage.BoatIndex);
                            if (state != null) hull.Add(state);
                        }
                    }
                    if ((msg.WorldEffects & 1) != 0)
                    { Rainbow.instance.ForceShowRainbow(); result.WorldEffects |= 1; }
                    if ((msg.WorldEffects & 2) != 0)
                    {
                        WeatherStorms.totemAttraction = msg.TotemAttraction;
                        result.TotemAttraction = msg.TotemAttraction; result.WorldTick = _clock.ServerTick;
                        result.WeatherRevision = WeatherStormSync.Instance?.CaptureAttraction() ?? 0;
                        result.WorldEffects |= 2;
                    }
                }
            }
            catch (Exception e)
            { result.Status = ItemOperationBody.PartialFault; Plugin.Logger.LogWarning("[ItemSync] Partial operation actor=" + msg.Actor + " id=" + msg.OperationId + ": " + e); }
            finally
            {
                // Ledger retains exactly what succeeded, including after an exception; retry cannot rerun effects.
                result.Hull = hull.ToArray(); result.Changed = changed.ToArray(); result.Created = created.ToArray(); result.Consumed = consumed.ToArray();
                _operationApplying = false;
                waiting?.DiscardStagedItems();
            }
            // Keep the exact reply without retaining the message and its object graph.
            var reply = Protocol.Write(result);
            var retainedReply = new byte[reply.Length];
            Buffer.BlockCopy(reply.Data, 0, retainedReply, 0, reply.Length);
            _operationResults.Replace(msg.Actor, msg.OperationId, retainedReply);
            SessionGateway.Send(result, LiteNetLib.DeliveryMethod.ReliableOrdered);
            Remember("in operation #" + msg.OperationId + " actor=" + msg.Actor + " status=" + result.Status);
        }

        private void RecordOperationChanged(ItemEntry entry, uint actor, uint operationId, List<ItemStateMsg> changed,
            bool strictContent = false)
        {
            entry.AckRequester = actor;
            entry.AckRequest = operationId;
            uint oldRevision = entry.Revision;
            var updated = BuildState(entry, _clock.ServerTick);
            if (strictContent && updated.Revision == oldRevision)
            {
                // Advance even for a no-op so a pre-receipt Drop cannot invent the
                // contents its sender expected to see; pose remains independently applicable.
                if (++entry.Revision == 0) ++entry.Revision;
                updated.Revision = entry.Revision;
                entry.LastSemantic = updated;
            }
            ZeroInactiveStateVelocity(entry, updated);
            RecordHostSentPose(entry, updated, clearDeferredFar: true);
            RecordContentEpoch(entry, updated, actor, strictContent);
            changed.Add(updated);
        }

        private static void RecordContentEpoch(ItemEntry entry, ItemStateMsg state, uint author, bool strict = false)
        {
            if (state.Revision == 0)
            {
                if (++entry.Revision == 0) ++entry.Revision;
                state.Revision = entry.Revision;
            }
            entry.ContentEpoch.Record(state.Revision, author, strict);
        }

        private void ApplyOperationChange(ItemOperationChange change, ItemEntry entry,
            ItemOperationRequestMsg request, List<ItemStateMsg> changed)
        {
            var item = entry.Item;
            float previousWater = item is ShipItemSoup prevSoup ? prevSoup.currentWater : 0f;
            var state = BuildState(entry, _clock.ServerTick);
            change.Merge(state);
            if (change.SaltTargetId != 0)
            {
                var target = HostLookup(change.SaltTargetId, change.SaltTargetPrefab);
                if (!(item is ShipItemSalt) || !(target?.Item?.GetComponent<FoodState>() is FoodState food))
                    throw new InvalidOperationException("Salting target is unavailable");
                float required = food.GetRequiredSalt();
                float spent = Math.Min(Math.Max(0f, item.amount), Math.Max(0f, required));
                state.Amount = item.amount - spent;
                if (spent > 0f)
                {
                    var targetState = BuildState(target, _clock.ServerTick);
                    targetState.Details.Salted = spent / required;
                    ItemComponents.ApplyOperation(target.Item, targetState.Details,
                        new ItemOperationChange { Fields = ItemOperationFields.Salted });
                }
                RecordOperationChanged(target, request.Actor, request.OperationId, changed);
            }
            if (change.Has(ItemOperationFields.SoupIngredient) &&
                HostLookup(change.IngredientId, change.IngredientPrefab)?.Item is ShipItemFood ingredient)
            {
                var food = ingredient.GetComponent<FoodState>();
                if (food != null) state.Details.SoupSpoiled += food.spoiled * ingredient.GetEnergyPerBite();
            }
            // Generic item changes may carry a toggle from an old client, but only
            // the isolated fuel operation (or native leader simulation) writes lamp fuel.
            if (item is ShipItemLight) state.Health = item.health;
            bool lampChange = item is ShipItemLight && change.Has(ItemOperationFields.LightOn |
                ItemOperationFields.Health | ItemOperationFields.Amount);
            if (lampChange || change.Has(ItemOperationFields.Amount | ItemOperationFields.AmountSpent |
                ItemOperationFields.Health | ItemOperationFields.Sold | ItemOperationFields.Nailed))
                ApplyScalarState(item, state.Amount, state.Health, state.Sold, state.Nailed,
                    item is ShipItemLight ? (bool?)state.LightOn : null);
            if (change.Has(ItemOperationChange.DetailsFields)) ItemComponents.ApplyOperation(item, state.Details, change);
            VittlesCompat.SyncHostOperationChange(item, previousWater, change);
            if (change.Has(ItemOperationFields.Crate))
            {
                CancelCrateRequest(entry.InstanceId);
                if (TryApplyCrateMembership(item, state.CrateId) != ItemApplyStatus.Applied)
                    throw new InvalidOperationException("Crate membership was not applied");
            }
            if (change.Has(ItemOperationFields.Cargo) && TryApplyCargoMembership(item, state.CargoPort) != ItemApplyStatus.Applied)
                throw new InvalidOperationException("Cargo membership was not applied");
            if ((change.Has(ItemOperationFields.Crate) && state.CrateId == 0) ||
                (change.Has(ItemOperationFields.Cargo) && state.CargoPort < 0))
                ReleaseNativeContainerReplica(entry);
        }

        private bool CommitSealedCrate(ItemOperationRequestMsg msg, List<ItemStateMsg> changed,
            List<CreatedItemState> created, List<int> consumed)
        {
            var nails = HostLookup(msg.SealNailsId, msg.SealNailsPrefab);
            if (nails?.Item == null) return false;
            var inputs = new List<ItemEntry>(msg.Consumed.Length + 1);
            foreach (int id in msg.Consumed)
            {
                if (!_byInstanceId.TryGetValue(id, out var input) || input.Item == null) return false;
                inputs.Add(input);
            }

            var output = PrepareSealedCrate(msg.Created[0]);
            if (output == null) return false;
            float previousAmount = nails.Item.amount;
            float remaining = previousAmount + msg.SealNailsDelta;
            if (remaining <= 0f) inputs.Add(nails);
            else
            {
                uint previousRequester = nails.AckRequester;
                uint previousRequest = nails.AckRequest;
                try
                {
                    nails.Item.amount = remaining;
                    nails.AckRequester = msg.Actor;
                    nails.AckRequest = msg.OperationId;
                    var nailState = BuildState(nails, _clock.ServerTick);
                    ZeroInactiveStateVelocity(nails, nailState);
                    RecordHostSentPose(nails, nailState, clearDeferredFar: true);
                    RecordContentEpoch(nails, nailState, msg.Actor);
                    changed.Add(nailState);
                }
                catch
                {
                    nails.Item.amount = previousAmount;
                    nails.AckRequester = previousRequester;
                    nails.AckRequest = previousRequest;
                    var stagedItem = _byInstanceId[output.State.InstanceId].Item;
                    _destroyingItems.Add(stagedItem);
                    DestroySealingInput(stagedItem);
                    throw;
                }
            }

            // Commit the entire input set before running Unity or mod callbacks. Even a failed
            // DestroyItem must leave all ingredients consumed in the authoritative result.
            foreach (var input in inputs)
                if (_tombstones.Add(input.InstanceId))
                {
                    _destroyingItems.Add(input.Item);
                    consumed.Add(input.InstanceId);
                }
            foreach (var input in inputs) DestroySealingInput(input.Item);
            created.Add(output);
            return true;
        }

        private static void DestroySealingInput(ShipItem item)
        {
            if (item == null) return;
            try { item.DestroyItem(); }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[ItemSync] Seal input destruction failed; removing it directly: " + error);
                var saveable = item.GetComponent<SaveablePrefab>();
                try { if (saveable != null) saveable.Unregister(); }
                catch (Exception unregisterError)
                {
                    Plugin.Logger.LogWarning("[ItemSync] Seal input unregister failed: " + unregisterError);
                    Runtime.PatchGuard.Run(() => SaveLoadManager.instance?.RemovePrefab(saveable), fallbackError =>
                        Plugin.Logger.LogWarning("[ItemSync] Seal input could not be removed from the save: " + fallbackError));
                }
                finally { UnityEngine.Object.Destroy(item.gameObject); }
            }
        }

        private CreatedItemState PrepareSealedCrate(CreatedItemState creation)
        {
            ShipItem item = CreateOperationItem(creation.State, register: false);
            if (item == null) return null;
            bool registering = false;
            try
            {
                item.GetComponent<Good>()?.RegisterAsMissionless();
                ApplyCreatedOperationState(item, creation.State);
                registering = true;
                RegisterOperationItem(item, creation.State);
                if (creation.State.Frame == CoordFrame.Boat)
                    EnsureBoatParentState(item, creation.State.BoatIndex);
                RefreshItems(force: true);
                var sealedEntry = _byItem[item];
                var sealedState = BuildState(sealedEntry, _clock.ServerTick);
                ZeroInactiveStateVelocity(sealedEntry, sealedState);
                RecordHostSentPose(sealedEntry, sealedState, clearDeferredFar: true);
                return new CreatedItemState { LocalId = creation.LocalId, State = sealedState };
            }
            catch
            {
                _destroyingItems.Add(item);
                try
                {
                    ItemComponents.RemoveBindings(item);
                    if (registering) item.GetComponent<SaveablePrefab>()?.Unregister();
                }
                finally { UnityEngine.Object.Destroy(item.gameObject); }
                throw;
            }
        }

        private void ApplyCreatedOperationState(ShipItem item, ItemStateMsg state)
        {
            ApplyScalarState(item, state.Amount, state.Health, state.Sold, state.Nailed, state.LightOn);
            ItemComponents.Apply(item, state.Details);
            if (ItemComponents.HasPendingBinding(item)) throw new InvalidOperationException("Created item binding remains pending");
            if (TryApplyCrateMembership(item, state.CrateId) != ItemApplyStatus.Applied ||
                TryApplyCargoMembership(item, state.CargoPort) != ItemApplyStatus.Applied)
                throw new InvalidOperationException("Created item membership was not applied");
        }
        private WaitingOperation WaitForOperation(ItemOperationRequestMsg msg, LiteNetLib.NetPeer peer, ulong key)
        {
            if (!_waitingOperations.TryGetValue(key, out var existing))
                _waitingOperations[key] = existing = new WaitingOperation { Request = msg, Waited = 0f };
            if (peer != null) peer.Send(new ItemOperationResultMsg {
                Actor = msg.Actor, OperationId = msg.OperationId, Status = ItemOperationBody.WaitingTarget
            }, LiteNetLib.DeliveryMethod.ReliableOrdered);
            return existing;
        }

        private bool PrepareCreatedCrateItems(ItemOperationRequestMsg msg, LiteNetLib.NetPeer peer, ulong key,
            ref WaitingOperation waiting)
        {
            if ((msg.WorldEffects & ItemOperationBody.SealCrate) != 0) return true;
            bool ready = true;
            for (int i = 0; i < msg.Created.Length; i++)
            {
                var state = msg.Created[i].State;
                if (state.CrateId == 0) continue;
                waiting ??= WaitForOperation(msg, peer, key);
                waiting.StagedCrateItems ??= new ShipItem[msg.Created.Length];
                var item = waiting.StagedCrateItems[i];
                if (item == null)
                    item = waiting.StagedCrateItems[i] = CreateOperationItem(state, stageCrateItem: true);
                if (item == null || item.itemRigidbodyC?.GetBody() == null) ready = false;
            }
            return ready;
        }
        private void FinishMissingTarget(ItemOperationRequestMsg msg, ulong key, string reason)
        {
            if (_waitingOperations.TryGetValue(key, out var waiting)) waiting.DiscardStagedItems();
            _waitingOperations.Remove(key);
            if (!_operationResults.TryBegin(msg.Actor, msg.OperationId, null, out _)) return;
            var result = new ItemOperationResultMsg
            {
                Actor = msg.Actor,
                OperationId = msg.OperationId,
                Status = ItemOperationBody.MissingTarget,
                Hull = Array.Empty<BoatDamageStateMsg>(),
                Changed = Array.Empty<ItemStateMsg>(),
                Created = Array.Empty<CreatedItemState>(),
                Consumed = Array.Empty<int>(),
            };
            var reply = Protocol.Write(result);
            var retainedReply = new byte[reply.Length];
            Buffer.BlockCopy(reply.Data, 0, retainedReply, 0, reply.Length);
            _operationResults.Replace(msg.Actor, msg.OperationId, retainedReply);
            SessionGateway.Send(result, LiteNetLib.DeliveryMethod.ReliableOrdered);
            Plugin.Logger.LogWarning("[ItemSync] Missing operation target actor=" + msg.Actor + " id=" + msg.OperationId + ": " + reason);
            Remember("missing target for operation #" + msg.OperationId + " actor=" + msg.Actor);
        }
        /// <summary>Host: a request still waiting for its targets must not change the world after its
        /// author left. Results already applied stay in the ledger.</summary>
        private void ForgetWaitingOperations(uint actor)
        {
            if (_waitingOperations.Count == 0) return;
            int previous = _waitingOperations.Count;
            foreach (var waiting in _waitingOperations.Values)
                if (waiting.Request.Actor == actor) waiting.DiscardStagedItems();
            ItemOperationWaiting.RemoveActor(_waitingOperations, actor);
            int dropped = previous - _waitingOperations.Count;
            if (dropped != 0)
                Plugin.Logger.LogInfo("[ItemSync] dropped " + dropped + " waiting operation(s) of player " + actor);
        }
        private ShipItem CreateOperationItem(ItemStateMsg state, bool stageCrateItem = false, bool register = true)
        {
            var directory = PrefabsDirectory.instance?.directory;
            if (directory == null || state.PrefabIndex < 0 || state.PrefabIndex >= directory.Length || directory[state.PrefabIndex] == null) return null;
            if (!WireToWorld(state.Frame, state.BoatIndex, state.Pos, state.Rot, out var pos, out var rot)) return null;
            // Use the game's unseal staging offset so the proxy can initialize away from the deck.
            if (stageCrateItem) pos += UnityEngine.Vector3.up * 100.5f;
            UnityEngine.Transform boat = !stageCrateItem && state.Frame == CoordFrame.Boat ? BoatLocator.FindByIndex(state.BoatIndex) : null;
            UnityEngine.Transform spawnParent = boat != null
                ? boat
                : (!stageCrateItem && FloatingOriginManager.instance != null ? FloatingOriginManager.instance.transform : null);
            var go = spawnParent != null
                ? UnityEngine.Object.Instantiate(directory[state.PrefabIndex], pos, rot, spawnParent)
                : UnityEngine.Object.Instantiate(directory[state.PrefabIndex], pos, rot);
            ShipItem item;
            try
            {
                item = go.GetComponent<ShipItem>();
                if (item == null || go.GetComponent<SaveablePrefab>() == null)
                {
                    UnityEngine.Object.Destroy(go);
                    return null;
                }
                DisableTemplateMeshCollider(item);
            }
            catch
            {
                UnityEngine.Object.Destroy(go);
                throw;
            }
            if (stageCrateItem)
            {
                item.sold = false;
                return item;
            }
            if (!register) return item;
            RegisterOperationItem(item, state);
            if (boat != null && state.CrateId == 0 && state.CargoPort < 0)
                EnsureBoatParentState(item, state.BoatIndex);
            return item;
        }
        private static void RegisterOperationItem(ShipItem item, ItemStateMsg state)
        {
            var saveable = item.GetComponent<SaveablePrefab>();
            item.sold = state.Sold; saveable.prefabIndex = state.PrefabIndex; saveable.RegisterToSave();
        }
        private bool CreationMembershipTargetsReady(ItemStateMsg state)
        {
            var carriers = CargoCarrier.carriers;
            var crate = CrateInventoryFor(state.CrateId);
            return (state.CrateId == 0 || (crate != null && CrateBodyReady(crate))) &&
                (state.CargoPort < 0 || (carriers != null && state.CargoPort < carriers.Length &&
                    carriers[state.CargoPort] != null && carriers[state.CargoPort].cargo != null));
        }
        private static bool CanCreateOperationItem(ItemStateMsg state)
        {
            var directory = PrefabsDirectory.instance?.directory;
            return directory != null && state.PrefabIndex > 0 && state.PrefabIndex < directory.Length &&
                directory[state.PrefabIndex] != null && WireToWorld(state.Frame, state.BoatIndex, state.Pos, state.Rot, out _, out _);
        }
        public void OnOperationResult(ItemOperationResultMsg msg, LiteNetLib.NetPeer peer)
        {
            if (msg.HasCaulk)
            {
                if (!CanReceiveDedicatedCaulk(msg, peer)) return;
                if (SessionGateway.IsBubbleLeader())
                {
                    ProjectDedicatedCaulk(msg);
                    if (msg.Status != ItemOperationBody.Applied) ShowDedicatedCaulk(msg);
                    return;
                }
            }
            if (!SessionGateway.IsBubbleMember() || BlocksNativeLampLegacyResult(msg)) return;
            if (msg.Status == ItemOperationBody.WaitingTarget) return;
            ulong key = ((ulong)msg.Actor << 32) | msg.OperationId;
            if (_completedOperationResults.Contains(key)) return;
            if (!_receivedOperations.TryGetValue(key, out var pending))
            {
                pending = new PendingItemResult { Message = msg };
                _receivedOperations.Add(key, pending);
                if (msg.Status != 0) Plugin.Logger.LogWarning("[ItemSync] Operation result actor=" + msg.Actor + " id=" + msg.OperationId + " status=" + msg.Status);
                ApplyOperationResult(pending);
                if (!pending.Progress.Completed) _unfinishedResults.Add(pending);
                return;
            }
            ApplyOperationResult(pending);
        }
        private void ApplyOperationResult(PendingItemResult pending)
        {
            var progress = pending.Progress;
            if (!progress.Begin()) return;
            var msg = pending.Message;
            bool complete = true;
            bool finished = false;
            Action<Exception> fault = error => Plugin.Logger.LogWarning("[ItemSync] Result apply actor=" + msg.Actor + " id=" + msg.OperationId + ": " + error);
            try
            {
                // A previously deferred result cannot finish against a different hull authority.
                if (msg.HasCaulk)
                {
                    if (!BoatDamageSync.CurrentCaulkScope(msg.CaulkTarget)) { finished = true; return; }
                    if (msg.Status == ItemOperationBody.Applied &&
                        !OperationHullReady(msg.CaulkTarget.Boat, msg.CaulkTarget.Generation)) return;
                }
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    Dictionary<int, ShipItem> local = null;
                    bool chop = false;
                    uint myNetId = SessionGateway.LocalNetId();
                    LegacyRefuelFlight refuel = null;
                    if (msg.Actor == myNetId) _legacyRefuelHistory.TryGet(msg.Actor, msg.OperationId, out refuel);
                    if (msg.Actor == myNetId && _localOperations.TryGetValue(msg.OperationId, out var operation))
                    {
                        local = operation.Created;
                        chop = operation.DeferredTarget != 0;
                    }
                    for (int index = 0; index < msg.Created.Length; index++)
                    {
                        var creation = msg.Created[index];
                        complete &= progress.TryApply(ItemResultSection.Identity, index, () => {
                            var state = creation.State;
                            bool consumed = _tombstones.Contains(state.InstanceId);
                            if (consumed)
                            {
                                if (chop && local.TryGetValue(creation.LocalId, out var predicted))
                                    DiscardOperationCreation(creation.LocalId, FindChopOutput(creation.LocalId, predicted));
                                return true;
                            }
                            if (!_baselineReady) return false;
                            if (local != null && local.TryGetValue(creation.LocalId, out var item))
                            {
                                if (chop) item = FindChopOutput(creation.LocalId, item);
                                if (item != null)
                                {
                                    RemapLocalItem(item, state.InstanceId);
                                    RecordHostSharedId(state.InstanceId);
                                    RefreshItems(force: true);
                                }
                                else if (chop) RemoveCachedLocalItem(creation.LocalId);
                            }
                            var resolved = ResolveClient(state.InstanceId, state.PrefabIndex, state.Frame, state.BoatIndex,
                                state.Pos, state.Amount, state.Health, state.Sold, state.Nailed, true)?.Item;
                            if (resolved == null) return false;
                            if ((msg.WorldEffects & ItemOperationBody.SealCrate) != 0)
                                resolved.GetComponent<Good>()?.RegisterAsMissionless();
                            return true;
                        }, fault);
                    }
                    if (!complete) return;
                    for (int index = 0; index < msg.Created.Length; index++)
                    {
                        var state = msg.Created[index].State;
                        complete &= progress.TryApply(ItemResultSection.CreatedState, index, () => ApplyResultItemState(state), fault);
                    }
                    for (int index = 0; index < msg.Changed.Length; index++)
                    {
                        var state = msg.Changed[index];
                        complete &= progress.TryApply(ItemResultSection.Changed, index, () => refuel != null
                            ? ApplyLegacyRefuelAfterImage(refuel, state) : ApplyResultItemState(state), fault);
                    }
                    // Do not retire the candle before the successful after-image has reached
                    // both the lamp and (for oil) the source. A temporarily unloaded endpoint retries.
                    if (refuel != null && !complete) return;
                    for (int index = 0; index < msg.Hull.Length; index++)
                    {
                        var state = msg.Hull[index];
                        complete &= progress.TryApply(ItemResultSection.Hull, index, () => {
                            if (BoatGenerationBook.Session.Compare(state.BoatIndex, state.Generation) == GenerationOrder.Past) return true;
                            if (!OperationHullReady(state.BoatIndex, state.Generation)) return false;
                            BoatDamageSync.Instance.ApplyOperationState(state); return true;
                        }, fault);
                    }
                    if (msg.Actor != myNetId && (msg.WorldEffects & 1) != 0)
                        complete &= progress.TryApply(ItemResultSection.Rainbow, 0, () => {
                            if (Rainbow.instance == null) return false;
                            Rainbow.instance.ForceShowRainbow(); return true;
                        }, fault);
                    if ((msg.WorldEffects & 2) != 0)
                        complete &= progress.TryApply(ItemResultSection.Weather, 0, () => {
                            if (WeatherStormSync.Instance == null) return false;
                            WeatherStormSync.Instance.ApplyAttraction(msg.TotemAttraction, msg.WeatherRevision, msg.WorldTick); return true;
                        }, fault);
                    for (int index = 0; index < msg.Consumed.Length; index++)
                    {
                        int id = msg.Consumed[index];
                        complete &= progress.TryApply(ItemResultSection.Consumed, index, () => {
                            OnDespawnObject(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = id }, null); return true;
                        }, fault);
                    }
                    if (complete && msg.Actor == myNetId)
                    {
                        if (msg.Status != ItemOperationBody.Applied && local != null)
                        {
                            foreach (var pair in local)
                            {
                                bool committed = false;
                                foreach (var creation in msg.Created)
                                    if (creation.LocalId == pair.Key) { committed = true; break; }
                                if (!committed)
                                    complete &= progress.TryApply(ItemResultSection.RejectedCreation, pair.Key, () => {
                                        var item = chop ? FindChopOutput(pair.Key, pair.Value) : pair.Value;
                                        DiscardOperationCreation(pair.Key, item);
                                        return true;
                                    }, fault);
                            }
                        }
                        if (!complete) return;
                        _localOperations.Remove(msg.OperationId);
                        if (refuel != null) ReleaseLegacyRefuel(msg.OperationId);
                        if (msg.Status != 0)
                            foreach (var entry in _items) entry.Gate.Cancel(msg.Actor, msg.OperationId, myNetId);
                    }
                    finished = complete;
                    if (finished && msg.HasCaulk) ShowDedicatedCaulk(msg);
                }
            }
            finally
            {
                progress.End(finished);
                if (finished)
                {
                    ulong key = ((ulong)msg.Actor << 32) | msg.OperationId;
                    if (_completedOperationResults.Add(key))
                    {
                        _completedOperationOrder.Enqueue(key);
                        while (_completedOperationResults.Count > MaxCompletedOperations && _completedOperationOrder.Count > 0)
                            _completedOperationResults.Remove(_completedOperationOrder.Dequeue());
                    }
                    _receivedOperations.Remove(key);
                    pending.Message = null;
                }
            }
        }
        private bool ApplyResultItemState(ItemStateMsg state)
        {
            if (_tombstones.Contains(state.InstanceId)) return true;
            if (!_hostIds.Contains(state.InstanceId) || !_byInstanceId.TryGetValue(state.InstanceId, out var entry) || entry.Item == null) return false;
            if (entry.PrefabIndex != state.PrefabIndex) return false;
            uint myNetId = SessionGateway.LocalNetId();
            if (entry.Gate.HasState && unchecked((int)(state.Revision - entry.Gate.Version)) < 0)
            { entry.Gate.Cancel(state.Requester, state.RequestId, myNetId); return true; }
            if (entry.Gate.Pending && (state.Requester != myNetId || state.RequestId != entry.Gate.PendingRequest))
                return unchecked((int)(entry.Gate.PendingRequest - state.RequestId)) > 0 && state.Requester == myNetId;
            if (TryApplyItemState(state, operationResult: true) != ItemApplyStatus.Applied) return false;
            if (entry.Gate.Pending) return false;
            var details = state.Details;
            if (details != null && details.HasCookable && details.CookStoveId != 0)
            {
                var cook = entry.Item.GetComponent<CookableFood>();
                var trigger = cook != null ? cook.GetCurrentCookTrigger() : null;
                if (trigger == null || trigger != ItemComponents.FindCookSlot(details.CookStoveId, details.CookSlot)) return false;
            }
            if (details != null && details.HasFuel && details.FuelStoveId != 0)
            {
                var fuel = entry.Item.GetComponent<StoveFuel>();
                var trigger = fuel != null ? ItemComponents.Read<StoveFuelTrigger>(fuel, "fuelTrigger") : null;
                var stove = trigger != null ? trigger.GetComponentInParent<ShipItemStove>() : null;
                if (stove == null || InstanceIdOf(stove) != details.FuelStoveId) return false;
            }
            return true;
        }
        private static bool OperationHullReady(ushort boat, uint generation)
        {
            if (generation == 0) generation = BoatGenerationBook.Session.Get(boat);
            if (BoatDamageSync.Instance == null || BoatGenerationBook.Session.Compare(boat, generation) != GenerationOrder.Current ||
                ShipyardSync.Suspended(boat)) return false;
            var hull = BoatLocator.FindByIndex(boat);
            return hull != null && (hull.GetComponent<BoatDamage>() != null || hull.GetComponentInParent<BoatDamage>() != null ||
                hull.GetComponentInChildren<BoatDamage>(true) != null);
        }
        private void TickOperations(float dt)
        {
            ExpireLegacyRefuelFlights();
            RetryDedicatedCaulkProjections();
            if (SessionGateway.IsBubbleMember())
            {
                TickDrain();
                if (_unfinishedResults.Count == 0) return;
                float clientNow = UnityEngine.Time.unscaledTime;
                if (clientNow < _nextOperationRetry) return;
                _nextOperationRetry = clientNow + OperationRetryInterval;
                // Only results still waiting for a target need progress and a payload.
                for (int i = _unfinishedResults.Count - 1; i >= 0; i--)
                {
                    var result = _unfinishedResults[i];
                    ApplyOperationResult(result);
                    if (result.Progress.Completed) _unfinishedResults.RemoveAt(i);
                }
                return;
            }
            if (!SessionGateway.IsBubbleLeader()) return;
            if (_waitingOperations.Count == 0) return;
            bool unpaused = UnityEngine.Time.timeScale > 0f && !GameState.currentlyLoading;
            if (unpaused && dt > 0f)
            {
                foreach (var waiting in _waitingOperations.Values)
                    if (waiting != null) waiting.Waited += dt;
            }
            float now = UnityEngine.Time.unscaledTime;
            if (now < _nextOperationRetry) return;
            _nextOperationRetry = now + OperationRetryInterval;
            RefreshItems(force: true);
            _waitingOperationScratch.Clear();
            _waitingOperationScratch.AddRange(_waitingOperations.Values);
            try
            {
                for (int i = 0; i < _waitingOperationScratch.Count; i++)
                {
                    var waiting = _waitingOperationScratch[i];
                    if (waiting?.Request == null) continue;
                    ulong key = ((ulong)waiting.Request.Actor << 32) | waiting.Request.OperationId;
                    if (!_waitingOperations.ContainsKey(key)) continue;
                    if (unpaused && waiting.Waited >= WaitingOperationTimeoutSeconds)
                    {
                        FinishMissingTarget(waiting.Request, key, "waited " + WaitingOperationTimeoutSeconds + "s");
                        continue;
                    }
                    ApplyOperation(waiting.Request, null, refreshItems: false);
                }
            }
            finally { _waitingOperationScratch.Clear(); }
        }
        private static IEnumerable<ShipItem> OperationProducts(HashSet<int> original, NativeChopBatch<UnityEngine.GameObject> chop)
        {
            if (chop != null)
            {
                foreach (var go in chop.Products)
                    if (go != null) yield return go.GetComponent<ShipItem>();
                yield break;
            }
            foreach (var item in ShipItemRegistry.Active())
                if (item != null && !original.Contains(item.GetInstanceID())) yield return item;
        }

        internal static int ChopProductId(UnityEngine.GameObject product)
        {
            if (product == null) return 0;
            var item = product.GetComponent<ShipItem>();
            var save = product.GetComponent<SaveablePrefab>();
            if (item == null || !HasStableIdentity(item, save)) return 0;
            return NativeChopRegistration.HasLiveRegistration(save, save.instanceId,
                SaveLoadManager.instance?.GetCurrentPrefabs(), SaveablePrefab.existingInstanceIds) ? save.instanceId : 0;
        }

        internal static void DiscardInterruptedChop(UnityEngine.GameObject product)
        {
            if (product == null) return;
            // Do not publish a second, independent despawn while rolling back this call.
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                try
                {
                    var item = product.GetComponent<ShipItem>();
                    if (item != null) Instance?._destroyingItems.Add(item);
                    var save = product.GetComponent<SaveablePrefab>();
                    if (save != null && save.instanceId > 0) save.Unregister();
                }
                catch (Exception ex) { Plugin.Logger?.LogWarning("[ItemSync] Interrupted hatchet unregister: " + ex.Message); }
                finally
                {
                    // Cleanup of a single missing native object must not stop the rest of the batch.
                    Runtime.PatchGuard.Run(() => UnityEngine.Object.Destroy(product),
                        e => Plugin.Logger?.LogWarning("[ItemSync] Interrupted hatchet destroy: " + e.Message));
                }
            }
        }

        private ShipItem FindChopOutput(int provisionalId, ShipItem item)
        {
            // A boat or house can unload and reload before the operation completes.
            if (item != null || _hostIds.Contains(provisionalId)) return item;
            foreach (var candidate in ShipItemRegistry.Active())
                if (candidate != null && InstanceIdOf(candidate) == provisionalId) return candidate;
            return null;
        }

        private void DiscardOperationCreation(int provisionalId, ShipItem item)
        {
            RemoveCachedLocalItem(provisionalId);
            if (item == null || _destroyingItems.Contains(item)) return;
            ItemComponents.RemoveBindings(item);
            item.GetComponent<SaveablePrefab>()?.Unregister();
            _destroyingItems.Add(item);
            UnityEngine.Object.Destroy(item.gameObject);
        }

        private void ClearOperations()
        {
            foreach (var waiting in _waitingOperations.Values) waiting.DiscardStagedItems();
            // A disconnected actor may stay in its copy of the world. An unconfirmed chop
            // left its source intact, so its predicted output must not become a local duplicate.
            foreach (var operation in _localOperations.Values)
                if (operation.DeferredTarget != 0)
                    foreach (var pair in operation.Created)
                        if (pair.Value == null || !_hostIds.Contains(InstanceIdOf(pair.Value)))
                            Runtime.PatchGuard.Run(() => DiscardOperationCreation(pair.Key, FindChopOutput(pair.Key, pair.Value)), error =>
                                Plugin.Logger.LogWarning("[ItemSync] Discarding unconfirmed firewood: " + error.Message));
            _drainItem = null; _lastDrainSent = 0f; _operationApplying = false; _operationResults.Clear(); _waitingOperations.Clear(); _waitingOperationScratch.Clear(); _nextOperationRetry = 0f; _localOperations.Clear();
            _receivedOperations.Clear(); _completedOperationResults.Clear(); _completedOperationOrder.Clear(); _unfinishedResults.Clear(); _destroyingItems.Clear();
            ClearLegacyRefuelFlights();
            _caulkReplies.Clear();
            _caulkAwaiting.Clear();
            ItemOperationCapture.Clear();
        }
    }
}
