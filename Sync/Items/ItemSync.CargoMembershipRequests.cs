using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private sealed class PendingCargoRequest
        {
            internal ItemEntry Entry;
            internal ShipItem Item;
            internal ItemRequestMsg Message;
            internal uint Actor, Bubble, Epoch;
            internal NetPeer Peer;
            internal int OriginalPort;
            internal float Deadline;
            internal readonly OrderedCargoCompanions<ItemRequestMsg> Companions = new OrderedCargoCompanions<ItemRequestMsg>();
        }

        private readonly Dictionary<int, PendingCargoRequest> _pendingCargoRequests = new Dictionary<int, PendingCargoRequest>();
        private readonly List<int> _cargoRequestScratch = new List<int>();
        private float _nextCargoRetry;
        private float _nextCargoRejectLog;

        private void ApplyRemotePersonalCargo(ItemEntry entry, ItemRequestMsg msg, uint actor)
        {
            if (entry == null || entry.Item == null || !ItemCargoMembershipPolicy.ValidPort(msg.CargoPort))
                return;
            _pendingBootstrapMemberships.Remove(entry.InstanceId);
            _pendingCargoRequests.Remove(entry.InstanceId);
            CancelCrateRequest(entry.InstanceId);
            CancelPendingDynamic(entry.Item);
            ClearClientHeldPose(entry);
            if (msg.RequestId != 0 && (entry.AckRequester != actor ||
                unchecked((int)(msg.RequestId - entry.AckRequest)) >= 0))
            {
                entry.AckRequester = actor;
                entry.AckRequest = msg.RequestId;
            }

            if (msg.CargoPort >= 0)
            {
                // Individual port carts: never insert another player's cart item into the
                // bubble leader's own CargoCarrier. Keep it hidden until WorldServer evicts
                // non-owner copies and confirms storage to the depositor.
                if (CargoPortOf(entry.Item) >= 0)
                    TryApplyCargoMembership(entry.Item, -1, projectAge: false);
                if (entry.Item is ShipItemLampHook stowedHook) ReleaseLegacyHookOccupant(stowedHook);
                WakeSupportedItems(entry.Item);
                entry.InventorySlot = -1;
                SetHolder(entry, 0);
                _localHeld.Remove(entry.Item);
                EnterRemoteInventoryHidden(entry.Item, "host remote cargo in #" + entry.Index);
                var state = BuildState(entry, _clock.ServerTick);
                state.Requester = actor;
                state.RequestId = msg.RequestId;
                state.CargoPort = msg.CargoPort;
                state.HolderNetId = 0;
                state.CrateId = 0;
                state.InventorySlot = -1;
                state.Frame = CoordFrame.World;
                state.BoatIndex = BoatLocator.NoBoat;
                bool finitePos = !float.IsNaN(msg.Pos.sqrMagnitude) && !float.IsInfinity(msg.Pos.sqrMagnitude);
                bool finiteRot = !float.IsNaN(msg.Rot.x) && !float.IsNaN(msg.Rot.y) && !float.IsNaN(msg.Rot.z) && !float.IsNaN(msg.Rot.w);
                if (msg.Frame == CoordFrame.World && finitePos && msg.Pos != Vector3.zero)
                {
                    state.Pos = msg.Pos;
                    state.Rot = finiteRot ? msg.Rot : Quaternion.identity;
                    state.Vel = Vector3.zero;
                }
                RecordHostSentPose(entry, state, clearDeferredFar: true);
                entry.WasActive = false;
                SessionGateway.Send(state, DeliveryMethod.ReliableOrdered);
                Remember("in personal cargo #" + entry.Index + "->" + msg.CargoPort + " actor=" + actor);
            }
            else
            {
                if (CargoPortOf(entry.Item) >= 0)
                    TryApplyCargoMembership(entry.Item, -1, projectAge: false);
                entry.InventorySlot = -1;
                SetHolder(entry, actor);
                _localHeld[entry.Item] = actor;
                ReleaseNativeContainerReplica(entry);
                EnterRemoteHeldVisual(entry.Item, "host remote cargo out #" + entry.Index);
                ApplyWirePose(entry.Item, msg.Frame, msg.BoatIndex, msg.Pos, msg.Rot, Vector3.zero,
                    FoldableState.Capture(entry.Item), entry.Item.health, entry.Item.sold, entry.Item.nailed, held: true);
                var state = BuildState(entry, _clock.ServerTick);
                state.Requester = actor;
                state.RequestId = msg.RequestId;
                state.CargoPort = -1;
                state.HolderNetId = actor;
                RecordHostSentPose(entry, state, clearDeferredFar: true);
                entry.WasActive = false;
                SessionGateway.Send(state, DeliveryMethod.ReliableOrdered);
                Remember("in personal cargo out #" + entry.Index + " actor=" + actor);
            }
        }

        private void BeginCargoRequest(ItemEntry entry, ItemRequestMsg request, uint actor, NetPeer peer)
        {
            var auth = SessionGateway.IsDedicatedPlaying ? Runtime.CoopBehaviour.Instance?.Authority : null;
            var pending = new PendingCargoRequest
            {
                Entry = entry, Item = entry.Item, Message = request, Actor = actor, Peer = peer,
                Bubble = auth?.ActiveBubbleId ?? 0, Epoch = auth?.ActiveBubbleEpoch ?? 0,
                OriginalPort = CargoPortOf(entry.Item), Deadline = Time.unscaledTime + ItemCargoMembershipPolicy.RequestLifetime
            };
            // Neither a competing actor nor a duplicate can displace an
            // already accepted operation while its carrier is initializing.
            if (_pendingCargoRequests.TryGetValue(entry.InstanceId, out var previous))
            {
                if (ItemCargoMembershipPolicy.CompetingActor(previous.Actor, actor))
                {
                    pending.OriginalPort = previous.OriginalPort;
                    RejectCargoRequest(pending, "another cargo movement is still pending", allowRepair: false);
                    return;
                }
                if (request.RequestId == previous.Message.RequestId &&
                    request.CargoPort == previous.Message.CargoPort) return;
            }
            _pendingCargoRequests.Remove(entry.InstanceId);
            if (!ItemCargoMembershipPolicy.ValidPort(request.CargoPort))
            {
                RejectCargoRequest(pending, "invalid carrier");
                return;
            }
            if (_pendingCargoRequests.Count >= ItemCargoMembershipPolicy.MaxPending)
            {
                RejectCargoRequest(pending, "retry queue full");
                return;
            }
            CancelCrateRequest(entry.InstanceId);
            if (AdvanceCargoRequest(pending, Time.unscaledTime, freshEnvelope: true))
                _pendingCargoRequests[entry.InstanceId] = pending;
        }

        private bool AdvanceCargoRequest(PendingCargoRequest pending, float now, bool freshEnvelope = false)
        {
            var entry = pending.Entry;
            if (!_byInstanceId.TryGetValue(entry.InstanceId, out var live) || !ReferenceEquals(live, entry) ||
                !ReferenceEquals(entry.Item, pending.Item) || !IsCurrentItemEntry(entry) ||
                LocalHand(entry.Item) || entry.InventorySlot >= 0 ||
                (entry.HolderNetId != 0 && entry.HolderNetId != pending.Actor) ||
                !freshEnvelope && !CargoRequestActorCurrent(pending)) return false;

            // Do not run physical mutation after the sender's request has aged out.
            bool expired = now >= pending.Deadline || pending.Companions.Overflowed;
            if (!expired && pending.Message.CargoPort >= 0 && CargoPortOf(entry.Item) != pending.Message.CargoPort)
            {
                var targetCarrier = TargetCargoCarrier(pending.Message.CargoPort);
                if (targetCarrier != null && targetCarrier.cargo != null)
                    WakeSupportedItems(entry.Item);
            }
            ItemApplyStatus status = expired ? ItemApplyStatus.Pending :
                TryApplyCargoMembership(entry.Item, pending.Message.CargoPort, reportFault: false);
            var outcome = ItemCargoMembershipPolicy.Decide(true, expired, status);
            if (outcome == CargoMembershipRetryDecision.Retry)
            {
                // A native call can throw after touching carrier lists. Restore
                // the last committed placement before it can leak into snapshots.
                if (status == ItemApplyStatus.Fault)
                    TryApplyCargoMembership(entry.Item, pending.OriginalPort, reportFault: false);
                return true;
            }
            _pendingCargoRequests.Remove(entry.InstanceId);
            if (outcome == CargoMembershipRetryDecision.Confirm)
            {
                PublishCargoRequest(pending);
                pending.Companions.Complete(true, next => ApplyAcceptedItemRequest(next, pending.Peer, pending.Actor, replayOrdered: true));
            }
            else RejectCargoRequest(pending, pending.Companions.Overflowed ? "too many queued item moves" : "carrier did not become ready");
            return false;
        }

        private bool CargoRequestActorCurrent(PendingCargoRequest pending)
        {
            if (!SessionGateway.IsDedicatedPlaying) return false;
            var coop = Runtime.CoopBehaviour.Instance;
            var auth = coop?.Authority;
            return auth != null && pending.Bubble != 0 && auth.ActiveBubbleId == pending.Bubble &&
                auth.ActiveBubbleEpoch == pending.Epoch && coop.Dedicated.Bubbles.HasMember(pending.Actor);
        }

        private void RetryCargoRequests()
        {
            float now = Time.unscaledTime;
            if (_pendingCargoRequests.Count == 0 || now < _nextCargoRetry) return;
            _nextCargoRetry = now + ItemCargoMembershipPolicy.RetryInterval;
            _cargoRequestScratch.AddRange(_pendingCargoRequests.Keys);
            foreach (int id in _cargoRequestScratch)
                if (_pendingCargoRequests.TryGetValue(id, out var pending) && !AdvanceCargoRequest(pending, now))
                    _pendingCargoRequests.Remove(id);
            _cargoRequestScratch.Clear();
        }

        private void ForgetCargoActor(uint actor)
        {
            foreach (var pair in _pendingCargoRequests)
                if (pair.Value.Actor == actor) _cargoRequestScratch.Add(pair.Key);
            foreach (int id in _cargoRequestScratch) _pendingCargoRequests.Remove(id);
            _cargoRequestScratch.Clear();
        }

        private void PublishCargoRequest(PendingCargoRequest pending)
        {
            var entry = pending.Entry;
            var msg = pending.Message;
            _pendingBootstrapMemberships.Remove(entry.InstanceId);
            CancelPendingDynamic(entry.Item);
            ClearClientHeldPose(entry);
            if (msg.RequestId != 0 && (entry.AckRequester != pending.Actor ||
                unchecked((int)(msg.RequestId - entry.AckRequest)) >= 0))
            {
                entry.AckRequester = pending.Actor;
                entry.AckRequest = msg.RequestId;
            }
            if (msg.CargoPort >= 0)
            {
                SetHolder(entry, 0);
                _localHeld.Remove(entry.Item);
                RestoreHiddenVisualsOnly(entry.Item, restoreScale: false);
            }
            else
            {
                SetHolder(entry, pending.Actor);
                _localHeld[entry.Item] = pending.Actor;
                ReleaseNativeContainerReplica(entry);
                EnterRemoteHeldVisual(entry.Item, "host cargo out #" + entry.Index);
                ApplyWirePose(entry.Item, msg.Frame, msg.BoatIndex, msg.Pos, msg.Rot, Vector3.zero,
                    FoldableState.Capture(entry.Item), entry.Item.health, entry.Item.sold, entry.Item.nailed, held: true);
            }
            var state = BuildState(entry, _clock.ServerTick);
            RecordHostSentPose(entry, state, clearDeferredFar: true);
            entry.WasActive = false;
            SessionGateway.Send(state, DeliveryMethod.ReliableOrdered);
            Remember("in cargo #" + entry.Index + "->" + msg.CargoPort + " actor=" + pending.Actor);
        }

        private static void CargoWithdrawalLease(out uint bubble, out uint epoch)
        {
            var auth = SessionGateway.IsDedicatedPlaying ? Runtime.CoopBehaviour.Instance?.Authority : null;
            bubble = auth?.ActiveBubbleId ?? 0;
            epoch = auth?.ActiveBubbleEpoch ?? 0;
        }

        private static void CompleteCargoWithdrawal(ItemEntry entry, ItemStateMsg ack, uint local)
        {
            if (ack.RequestId == 0 || ack.Requester != local) return;
            CargoWithdrawalLease(out uint bubble, out uint epoch);
            entry.CargoWithdrawal.Complete(ack.RequestId, ack.Requester, local, bubble, epoch);
        }

        private bool ReleaseRejectedCargoHand(ItemEntry entry, ItemStateMsg state, uint local)
        {
            var pointer = entry.Item.held;
            CargoWithdrawalLease(out uint bubble, out uint epoch);
            uint pending = entry.Gate.PendingRequest;
            if (!ItemCargoMembershipPolicy.IsRejectedWithdrawal(entry.CargoWithdrawal.Current(pending, local, bubble, epoch),
                pending, state.RequestId, state.Requester, local, state.HolderNetId,
                state.CargoPort, state.InventorySlot, state.CrateId,
                pointer != null && pointer.GetHeldItem() == entry.Item)) return true;

            using (InteractionContext.Begin(InteractionSource.RemoteApply))
                ReleaseHeldFromPointer(pointer, entry.Item);
            return pointer == null || pointer.GetHeldItem() != entry.Item;
        }

        private void RejectCargoRequest(PendingCargoRequest pending, string reason, bool allowRepair = true)
        {
            if (Time.unscaledTime >= _nextCargoRejectLog)
            {
                _nextCargoRejectLog = Time.unscaledTime + 2f;
                Plugin.Logger.LogWarning("[ItemSync] Cargo request not completed: " + reason + ".");
            }
            SessionGateway.Send(new GameplayNoticeMsg
            {
                Kind = GameplayNoticeKind.ActionUnavailable, ActorNetId = pending.Actor,
                Detail = "Cargo movement was declined: " + reason + ". Check your cart and wallet."
            }, DeliveryMethod.ReliableOrdered);
            var entry = pending.Entry;
            // Only replay the unchanged authoritative state, never acknowledge a
            // half-applied mutation. The ordinary gate timeout handles that case.
            var lastRequest = pending.Companions.Last ?? pending.Message;
            pending.Companions.Complete(false, null);
            if (lastRequest.RequestId == 0 || _pendingBootstrapMemberships.TryGet(entry.InstanceId, out _) ||
                CargoPortOf(entry.Item) != pending.OriginalPort) return;
            if (allowRepair)
            {
                if (TryApplyCargoMembership(entry.Item, pending.OriginalPort, reportFault: false) != ItemApplyStatus.Applied) return;
            }
            else if (!CargoMembershipMatches(entry.Item, pending.OriginalPort)) return;
            var state = BuildState(entry, _clock.ServerTick);
            state.Requester = pending.Actor;
            state.RequestId = lastRequest.RequestId;
            SessionGateway.Send(state, DeliveryMethod.ReliableOrdered);
        }
    }
}
