using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private readonly OperationLedger<ItemOperationResultMsg> _caulkReplies = new OperationLedger<ItemOperationResultMsg>();
        private sealed class AwaitingCaulk
        {
            internal ItemOperationResultMsg Proposal;
            internal ItemOperationResultMsg Committed;
        }
        private readonly Dictionary<ushort, AwaitingCaulk> _caulkAwaiting = new Dictionary<ushort, AwaitingCaulk>();
        private readonly List<ItemOperationResultMsg> _caulkProjectionRetries = new List<ItemOperationResultMsg>();

        // A native drop/placement may clear the pointer immediately, while canonical
        // custody remains held until the simulation leader has accepted and projected it.
        // Read-only, used only for admin entry; no wait/retry/ordinary gameplay change.
        internal bool HasUnsettledAdminBodyFlight
        {
            get
            {
                if(_caulkAwaiting.Count!=0||_caulkProjectionRetries.Count!=0||
                    _pendingPickupReassert.Count!=0||_deferredRejectedDrops.Count!=0)return true;
                uint actor=SessionGateway.LocalNetId();
                foreach(var e in _items)
                    if(e!=null&&(e.PendingInteraction!=null||e.PendingDrop||e.PendingDropHandover||
                        actor!=0&&e.HolderNetId==actor&&e.InventorySlot<0))return true;
                return false;
            }
        }
        internal bool AwaitingCaulkProjection(ushort boat)
        {
            if (!_caulkAwaiting.TryGetValue(boat, out var pending)) return false;
            var target = pending.Proposal.CaulkTarget;
            var coop = CoopBehaviour.Instance;
            // Keep a temporarily unloaded native endpoint pending; retire only when the exact lease is gone.
            if (BoatDamageSync.CurrentCaulkScope(target) && SessionGateway.SimulatesBoat(boat) &&
                (pending.Proposal.CaulkLease == 0 ||
                 coop.Authority.TryGetActiveScopedLease(boat, out var lease) && lease.Transfer == pending.Proposal.CaulkLease))
                return true;
            _caulkAwaiting.Remove(boat);
            return false;
        }

        internal bool TryGetCaulkHeldKey(ShipItemOakum oakum, out int item, out int prefab)
        {
            if (!SessionGateway.IsBubbleLeader()) return TryGetLocallyHeldKey(oakum, out item, out prefab);
            item = prefab = 0;
            RefreshItems(force: false);
            if (oakum == null || !_byItem.TryGetValue(oakum, out var entry) ||
                !_hostIds.Contains(entry.InstanceId) || entry.PrefabIndex != NativeCaulkCatalog.OakumPrefab || !IsCurrentItemEntry(entry) ||
                !IsCaulkHeldBy(entry, SessionGateway.LocalNetId())) return false;
            item = entry.InstanceId; prefab = entry.PrefabIndex;
            return true;
        }

        private bool IsCaulkHeldBy(ItemEntry entry, uint actor) =>
            actor != 0 && entry.InventorySlot < 0 && (actor == SessionGateway.LocalNetId()
                ? (entry.HolderNetId == 0 || entry.HolderNetId == actor) && LocalHand(entry.Item)
                : entry.HolderNetId == actor);

        internal void SendDedicatedCaulk(CaulkIntent target, float amount)
        {
            if (++_nextRequest == 0) ++_nextRequest;
            SessionGateway.Send(new ItemOperationRequestMsg
            {
                OperationId = _nextRequest, WorldEffects = ItemOperationBody.Caulk, CaulkTarget = target, CaulkAmount = amount
            }, DeliveryMethod.ReliableOrdered);
        }

        private void ApplyDedicatedCaulk(ItemOperationRequestMsg request)
        {
            var target = request.CaulkTarget;
            if (request.WorldEffects != ItemOperationBody.Caulk || !BoatDamageSync.CurrentCaulkScope(target) ||
                request.OperationId == 0 || target.Prefab != NativeCaulkCatalog.OakumPrefab || !CaulkMath.Positive(request.CaulkAmount)) return;
            if (_caulkReplies.TryGet(request.Actor, request.OperationId, out var previous))
            {
                if (previous != null && previous.CaulkTarget.Equals(target) && previous.CaulkLease == request.CaulkLease)
                    SessionGateway.Send(previous, DeliveryMethod.ReliableOrdered);
                return;
            }
            var result = new ItemOperationResultMsg
            {
                OperationId = request.OperationId, Actor = request.Actor, WorldEffects = ItemOperationBody.Caulk,
                CaulkTarget = target, CaulkLease = request.CaulkLease, Status = ItemOperationBody.MissingTarget
            };
            if (!_caulkReplies.TryBegin(request.Actor, request.OperationId, result, out _)) return;
            try
            {
                RefreshItems(force: true);
                var entry = HostLookup(target.Item, target.Prefab);
                var hull = BoatDamageSync.Instance?.DedicatedCaulkHull(target, request.CaulkLease);
                if (hull != null && !AwaitingCaulkProjection(target.Boat) &&
                    entry?.Item is ShipItemOakum oakum && oakum.GetType() == typeof(ShipItemOakum) &&
                    IsCaulkHeldBy(entry, request.Actor) && IsCurrentItemEntry(entry) &&
                    !_tombstones.Contains(target.Item) && oakum.sold && CaulkMath.Finite(oakum.maxAmount) &&
                    oakum.amount <= oakum.maxAmount + 1e-5f && CaulkMath.TrySpend(hull.hullDamage, hull.waterUnitsCapacity,
                        hull.oakum, oakum.amount, request.CaulkAmount, out float filled, out float remaining, out float accepted))
                {
                    // Compute a proposal from native state without touching either live object.
                    // A final checkpoint from a revoked simulator can never leak an unaccepted draft.
                    BoatDamageStateMsg hullState = BoatDamageSync.Instance.OperationState(target.Boat);
                    ItemStateMsg debit = BuildState(entry, _clock.ServerTick);
                    if (!target.NamesHull(hullState) || !target.NamesItem(debit))
                        throw new InvalidOperationException("Caulk identity changed.");
                    debit.Amount = remaining;
                    debit.Requester = request.Actor;
                    debit.RequestId = request.OperationId;
                    if (++debit.Revision == 0) ++debit.Revision;
                    hullState.Oakum = filled;
                    result.Changed = new[] { debit };
                    result.Hull = new[] { hullState };
                    result.CaulkAmount = accepted;
                    result.CaulkUnits = hull.waterUnitsCapacity;
                    _caulkAwaiting[target.Boat] = new AwaitingCaulk { Proposal = result };
                    result.Status = ItemOperationBody.Applied;
                }
            }
            catch (Exception e)
            {
                result.Status = ItemOperationBody.PartialFault;
                result.Changed = Array.Empty<ItemStateMsg>();
                result.Hull = Array.Empty<BoatDamageStateMsg>();
                result.CaulkAmount = 0f;
                result.CaulkUnits = 0f;
                Plugin.Logger?.LogWarning("[ItemSync] Dedicated caulk: " + e.Message);
            }
            SessionGateway.Send(result, DeliveryMethod.ReliableOrdered);
        }

        private void ProjectDedicatedCaulk(ItemOperationResultMsg result)
        {
            var target = result.CaulkTarget;
            if (!_caulkAwaiting.TryGetValue(target.Boat, out var plan) || !plan.Proposal.CaulkTarget.Equals(target) ||
                plan.Proposal.OperationId != result.OperationId || plan.Proposal.Actor != result.Actor ||
                plan.Proposal.CaulkLease != result.CaulkLease) return;
            if (result.Status != ItemOperationBody.Applied)
            { _caulkAwaiting.Remove(target.Boat); return; }
            if (!ReferenceEquals(plan.Committed, result)) plan.Committed = result;
            var hull = BoatDamageSync.Instance?.DedicatedCaulkHull(target, result.CaulkLease);
            if (hull == null || !_byInstanceId.TryGetValue(target.Item, out var entry) ||
                entry.PrefabIndex != target.Prefab || !IsCurrentItemEntry(entry) || !(entry.Item is ShipItemOakum oakum))
                return; // Retry both or neither while this is still the exact current simulator.
            hull.oakum = result.Hull[0].Oakum; // absolute accepted value; leave live damage and water untouched
            oakum.amount = result.Changed[0].Amount;
            if (unchecked((int)(result.Changed[0].Revision - entry.Revision)) > 0) entry.Revision = result.Changed[0].Revision;
            entry.ContentEpoch.Record(entry.Revision, SessionGateway.LocalNetId(), strict: true);
            _caulkAwaiting.Remove(target.Boat);
            try { oakum.UpdateLookText(); }
            catch (Exception e) { Plugin.Logger?.LogWarning("[ItemSync] Caulk source label: " + e.Message); }
            SessionGateway.Send(new ItemOperationResultMsg
            {
                Actor = result.Actor, OperationId = result.OperationId, WorldEffects = ItemOperationBody.Caulk,
                CaulkTarget = target, CaulkLease = result.CaulkLease, Status = ItemOperationBody.CaulkProjected,
                CaulkProjectionTick = _clock.ServerTick,
                CaulkHullRevision = result.Hull[0].Revision,
                CaulkSourceRevision = result.Changed[0].Revision,
            }, DeliveryMethod.ReliableOrdered);
            ShowDedicatedCaulk(result);
        }

        private void RetryDedicatedCaulkProjections()
        {
            if (_caulkAwaiting.Count == 0) return;
            foreach (var pending in _caulkAwaiting.Values)
                if (pending.Committed != null) _caulkProjectionRetries.Add(pending.Committed);
            try
            {
                foreach (var receipt in _caulkProjectionRetries)
                    if (AwaitingCaulkProjection(receipt.CaulkTarget.Boat))
                        ProjectDedicatedCaulk(receipt);
            }
            finally { _caulkProjectionRetries.Clear(); }
        }

        private bool CanReceiveDedicatedCaulk(ItemOperationResultMsg result, NetPeer peer)
        {
            if (result.WorldEffects != ItemOperationBody.Caulk || !SessionGateway.IsServerPushInDedicated(peer) ||
                !BoatDamageSync.CurrentCaulkScope(result.CaulkTarget) || result.Status == ItemOperationBody.CaulkProjected) return false;
            if (result.Status != ItemOperationBody.Applied)
                return result.Changed.Length == 0 && result.Hull.Length == 0 && result.CaulkAmount == 0f;
            return result.Changed.Length == 1 && result.Hull.Length == 1 &&
                result.CaulkTarget.NamesItem(result.Changed[0]) && result.CaulkTarget.NamesHull(result.Hull[0]) &&
                CaulkMath.Positive(result.CaulkAmount) && CaulkMath.Positive(result.CaulkUnits);
        }

        private void ShowDedicatedCaulk(ItemOperationResultMsg result)
        {
            if (result.Actor != SessionGateway.LocalNetId()) return;
            if (result.Status != ItemOperationBody.Applied)
                NotificationUi.instance?.ShowNotification("Caulking was not applied. No oakum was used.");
            else
            {
                UISoundPlayer.instance?.PlayUISound(UISounds.oakum, 1f, 1f);
                PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.OakumCaulk);
            }
        }
    }
}
