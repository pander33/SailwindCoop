using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private sealed class CaulkProjectionFence
        {
            internal Guid Vessel;
            internal uint Producer, Session;
            internal ItemOperationResultMsg Receipt;
            internal bool Echoed;
            internal long ProjectionTick;
        }
        private readonly Dictionary<ushort, CaulkProjectionFence> _caulkProjection = new Dictionary<ushort, CaulkProjectionFence>();

        // Until the live authority projects an accepted pair, a pre-receipt
        // checkpoint/final sample cannot overwrite just its caulking component.
        private float CaulkOakumObservation(VesselRecord vessel, uint producer, long tick, float witnessed, uint revision = 0) =>
            _caulkProjection.TryGetValue(vessel.BoatIndex, out var fence) && fence.Producer == producer &&
            fence.Vessel == vessel.VesselId && fence.Receipt.CaulkTarget.Generation == vessel.Generation &&
            (!fence.Echoed || tick <= fence.ProjectionTick ||
              revision != 0 && unchecked((int)(revision - fence.Receipt.Hull[0].Revision)) <= 0)
            ? vessel.Oakum : witnessed;

        private bool FenceCaulkHullObservation(WorldClientSession leader, BoatDamageStateMsg snapshot)
        {
            if (_caulkProjection.Count == 0 || !Database.TryGetVesselByBoatIndex(snapshot.BoatIndex, out var vessel) ||
                snapshot.Generation != vessel.Generation) return false;
            float accepted = CaulkOakumObservation(vessel, leader.NetId, snapshot.Tick, snapshot.Oakum, snapshot.Revision);
            if (accepted.Equals(snapshot.Oakum)) return false;
            snapshot.Oakum = accepted;
            return true;
        }

        private readonly Dictionary<uint, CaulkProjectionFence> _caulkStacks = new Dictionary<uint, CaulkProjectionFence>();

        // All ordinary item observations can lag the paired receipt on other streams.
        // Keep only the accepted stack amount; otherwise valid placement may still advance.
        private float CaulkStackAmountObservation(WorldClientSession leader, uint id, int prefab,
            long tick, uint revision, float witnessed) =>
            _caulkStacks.TryGetValue(id, out var fence) && fence.Session == leader.SessionId &&
            fence.Receipt.CaulkTarget.Prefab == prefab &&
            (!fence.Echoed || tick <= fence.ProjectionTick ||
             unchecked((int)(revision - fence.Receipt.Changed[0].Revision)) <= 0) &&
            Database.Items.TryGetValue(id, out var item) &&
            item.PrefabIndex == prefab && item.Placement != ItemPlacementKind.Tombstone
                ? item.Amount : witnessed;

        private bool FenceCaulkStackObservation(WorldClientSession leader, ItemStateMsg snapshot)
        {
            if (snapshot.InstanceId <= 0) return false;
            float amount = CaulkStackAmountObservation(leader, (uint)snapshot.InstanceId, snapshot.PrefabIndex,
                snapshot.Tick, snapshot.Revision, snapshot.Amount);
            if (amount.Equals(snapshot.Amount)) return false;
            snapshot.Amount = amount;
            return true;
        }

        private bool FenceCaulkStackObservation(WorldClientSession leader, SpawnObjectMsg snapshot)
        {
            if (snapshot.Kind != (byte)NetObjKind.Item || snapshot.InstanceId <= 0) return false;
            float amount = CaulkStackAmountObservation(leader, (uint)snapshot.InstanceId, snapshot.PrefabIndex,
                snapshot.Tick, snapshot.Revision, snapshot.Amount);
            if (amount.Equals(snapshot.Amount)) return false;
            snapshot.Amount = amount;
            return true;
        }

        private static bool NamesCaulkReceipt(CaulkProjectionFence fence, WorldClientSession leader, ItemOperationResultMsg receipt) =>
            fence != null && fence.Session == leader.SessionId && fence.Receipt.Actor == receipt.Actor &&
            fence.Receipt.OperationId == receipt.OperationId && fence.Receipt.CaulkLease == receipt.CaulkLease &&
            fence.Receipt.CaulkTarget.Equals(receipt.CaulkTarget);

        private bool TryGetCaulkVesselRoute(ActiveBubble bubble, CaulkIntent target,
            WorldClientSession authority, out VesselRecord vessel)
        {
            vessel = null;
            return bubble != null && target.InScope(Database.WorldEpoch, bubble.BubbleId, bubble.BubbleEpoch) &&
                authority?.SupportsDedicatedCaulk == true && authority.Stage == PeerJoinStage.Playing &&
                authority.Routing.IsBubbleLeader && authority.NetId == bubble.LeaderNetId &&
                authority.Routing.BubbleId == target.Bubble && authority.Routing.BubbleEpoch == target.Epoch &&
                bubble.SimulatedBoatIndices.Contains(target.Boat) &&
                Database.TryGetVesselByBoatIndex(target.Boat, out vessel) && !vessel.IsStored &&
                vessel.AssignedBubbleId == target.Bubble && vessel.Generation == target.Generation;
        }

        private bool TryGetCaulkVessel(ActiveBubble bubble, CaulkIntent target,
            WorldClientSession authority, out VesselRecord vessel) =>
            TryGetCaulkVesselRoute(bubble, target, authority, out vessel) &&
            !IsDeckAuthorityPending(target.Boat, (uint)target.Item) && CanPublishScopedVessel(authority, target.Boat);

        // A proposal belongs to one exact actor route and vessel grant, not merely to
        // a connected actor or the latest requested boat. The pending marker also
        // fences several admin operations, so retire it even if no reply ever arrives.
        // Do not infer failure from time, paused gameplay or temporary item fences.
        private bool CaulkAdmissionRouteStillCurrent(WorldClientSession actor)
        {
            var target = actor.PendingCaulkTarget;
            return actor.SupportsDedicatedCaulk && actor.Stage == PeerJoinStage.Playing &&
                actor.Routing.BubbleId == target.Bubble && actor.Routing.BubbleEpoch == target.Epoch &&
                Clusterer.CurrentBubbles.TryGetValue(target.Bubble, out var bubble) && bubble.MemberNetIds.Contains(actor.NetId) &&
                _sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leader) &&
                actor.PendingCaulkLeader == leader.SessionId &&
                TryGetCaulkVesselRoute(bubble, target, leader, out var vessel) &&
                (RequiresScopedAuthorityV1
                    ? actor.ScopedGrantSent && ScopedLeaseStillOwns(vessel, bubble) &&
                        _scopedLeases[target.Boat].Transfer == actor.PendingCaulkTransfer
                    : actor.PendingCaulkTransfer == 0);
        }

        private void RetireInvalidCaulkAdmission(WorldClientSession actor)
        {
            if (actor.PendingCaulkOperation != 0 && !CaulkAdmissionRouteStillCurrent(actor))
                actor.PendingCaulkOperation = 0; // keep LastCaulkOperation; old operation IDs never become reusable.
        }

        private void RetireInvalidCaulkAdmissions(ushort? boat = null)
        {
            foreach (var actor in _sessionsById.Values)
                if (actor.PendingCaulkOperation != 0 && (!boat.HasValue || actor.PendingCaulkTarget.Boat == boat.Value))
                    RetireInvalidCaulkAdmission(actor);
        }

        private bool TryGetCaulkSource(WorldClientSession actor, ActiveBubble bubble, CaulkIntent target, out ItemRecord source)
        {
            source = null;
            return actor?.SupportsDedicatedCaulk == true && actor.Stage == PeerJoinStage.Playing &&
                actor.Routing.BubbleId == target.Bubble && actor.Routing.BubbleEpoch == target.Epoch &&
                bubble.MemberNetIds.Contains(actor.NetId) && actor.PlayerId != Guid.Empty &&
                Database.Items.TryGetValue((uint)target.Item, out source) && source.PrefabIndex == target.Prefab &&
                source.PrefabIndex == NativeCaulkCatalog.OakumPrefab && !IsManagedConsumablePrefab(actor, source.PrefabIndex) &&
                source.IsSold && source.Placement == ItemPlacementKind.PlayerHand && source.HolderPlayerId == actor.PlayerId &&
                source.ParentItemId == 0 && !BlocksNativeLampPlacement(source.ItemId) &&
                !Economy.IsCargoCreditCollateral(source.ItemId);
        }

        private void AdmitCaulkRequest(WorldClientSession actor, ActiveBubble bubble, ItemOperationRequestMsg request,
            ArraySegment<byte> payload, DeliveryMethod method)
        {
            var target = request.CaulkTarget;
            if (!actor.SupportsDedicatedCaulk || method != DeliveryMethod.ReliableOrdered ||
                !target.InScope(Database.WorldEpoch, bubble.BubbleId, bubble.BubbleEpoch) ||
                !CaulkMath.Positive(request.CaulkAmount) || request.OperationId == 0 || request.CaulkLease != 0) return;
            if (actor.LastCaulkOperation != 0 && unchecked((int)(request.OperationId - actor.LastCaulkOperation)) <= 0)
                return; // the authoritative actor's sequence is never restarted by a vessel transition
            actor.LastCaulkOperation = request.OperationId;

            void Reject() => _transport.SendToPeer(actor.SessionId, PeerExt.ChannelFor(MsgType.ItemOperationResult),
                DeliveryMethod.ReliableOrdered, new ItemOperationResultMsg
                {
                    OperationId = request.OperationId, Actor = actor.NetId, Status = ItemOperationBody.MissingTarget,
                    WorldEffects = ItemOperationBody.Caulk, CaulkTarget = target
                });

            if (IsPaused || !_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leader) ||
                !TryGetCaulkVessel(bubble, target, leader, out var vessel) ||
                !TryGetCaulkSource(actor, bubble, target, out var source) ||
                (actor.AboardBoatIndex != target.Boat &&
                    (!IsFinite(actor.Routing.RealPos) || !IsFinite(vessel.RealPos) ||
                     (actor.Routing.RealPos - vessel.RealPos).sqrMagnitude > 35f * 35f)))
            { Reject(); return; }

            uint transfer = RequiresScopedAuthorityV1 ? _scopedLeases[target.Boat].Transfer : 0u;
            // A paid refit can advance the hull generation while preserving the
            // same leader, bubble epoch and transfer. An old receipt cannot be
            // projected on that successor and must not bar its first caulk.
            if (_caulkProjection.TryGetValue(target.Boat, out var fenced) && !fenced.Echoed && fenced.Session == leader.SessionId &&
                fenced.Vessel == vessel.VesselId && fenced.Receipt.CaulkTarget.Generation == target.Generation &&
                fenced.Receipt.CaulkLease == transfer && fenced.Receipt.CaulkTarget.InScope(Database.WorldEpoch, target.Bubble, target.Epoch))
            { Reject(); return; }
            RetireInvalidCaulkAdmission(actor);
            if (actor.PendingCaulkOperation != 0)
            { Reject(); return; } // do not reserve or spend material for an unacknowledged second press

            actor.PendingCaulkOperation = request.OperationId;
            actor.PendingCaulkTarget = target;
            actor.PendingCaulkLife = source.LifecycleRevision;
            actor.PendingCaulkStack = source.Amount;
            actor.PendingCaulkItemRevision = source.ItemRevision;
            actor.PendingCaulkLeader = leader.SessionId;
            actor.PendingCaulkTransfer = transfer;
            actor.PendingCaulkAmount = request.CaulkAmount;
            // Reliable delivery or a new scope releases this admission. A timeout is not proof of failure.
            if (transfer != 0)
            {
                // A fresh grant can belong to the same leader and bubble epoch.
                // Only the server stamps that exact grant into the forwarded intent.
                request.CaulkLease = transfer;
                var writer = new NetDataWriter();
                request.Serialize(writer);
                payload = new ArraySegment<byte>(writer.CopyData());
            }
            // This exact paired protocol also admits the simulator's own held item.
            // Never enable self-routing in the generic relay: it remains prohibited for all other messages.
            if (actor.SessionId == leader.SessionId)
            {
                _transport.SendRawEnvelope(leader.SessionId, PeerExt.ChannelFor(request.Type), method,
                    bubble.BubbleId, bubble.BubbleEpoch, actor.NetId, request.Type, payload);
                return;
            }
            if (!Router.ForwardToBubbleLeader(actor.Routing, bubble, _routingByNetId, request.Type, payload, method))
            {
                actor.PendingCaulkOperation = 0;
                Reject();
            }
        }

        private void CommitCaulkResult(WorldClientSession leader, ActiveBubble bubble, ItemOperationResultMsg result,
            DeliveryMethod method)
        {
            var target = result.CaulkTarget;
            if (method != DeliveryMethod.ReliableOrdered || !TryGetCaulkVessel(bubble, target, leader, out var vessel) ||
                result.CaulkLease != (RequiresScopedAuthorityV1 ? _scopedLeases[target.Boat].Transfer : 0u)) return;
            _caulkProjection.TryGetValue(target.Boat, out var fence);
            if (result.Status == ItemOperationBody.CaulkProjected)
            {
                if (NamesCaulkReceipt(fence, leader, result) && result.Changed.Length == 0 && result.Hull.Length == 0 &&
                    result.CaulkAmount == 0f && result.CaulkUnits == 0f && !fence.Echoed &&
                    result.CaulkProjectionTick >= Math.Max(fence.Receipt.Hull[0].Tick, fence.Receipt.Changed[0].Tick) &&
                    result.CaulkHullRevision == fence.Receipt.Hull[0].Revision &&
                    result.CaulkSourceRevision == fence.Receipt.Changed[0].Revision)
                {
                    fence.ProjectionTick = result.CaulkProjectionTick;
                    fence.Echoed = true; // Keep the fence for checkpoints/streams already queued on other lanes.
                }
                return;
            }
            if (NamesCaulkReceipt(fence, leader, result))
            {
                _transport.SendToPeer(leader.SessionId, PeerExt.ChannelFor(result.Type), method, fence.Receipt);
                return;
            }
            bool matchesAdmission = _sessionsByNetId.TryGetValue(result.Actor, out var actor) &&
                actor.PendingCaulkOperation != 0 && actor.PendingCaulkOperation == result.OperationId &&
                actor.PendingCaulkTarget.Equals(target) && actor.PendingCaulkLeader == leader.SessionId &&
                actor.PendingCaulkTransfer == result.CaulkLease;
            if (!matchesAdmission || !actor.SupportsDedicatedCaulk || actor.Stage != PeerJoinStage.Playing ||
                actor.Routing.BubbleId != target.Bubble || actor.Routing.BubbleEpoch != target.Epoch)
            {
                if (matchesAdmission) actor.PendingCaulkOperation = 0;
                // The exact current simulator may still hold its native proposal when the
                // requester disconnects or leaves this route. No matching admission remains,
                // so return a terminal no-op to that simulator, not to an unrelated actor.
                // A committed receipt was already replayed above; do not clear another admission.
                _transport.SendToPeer(leader.SessionId, PeerExt.ChannelFor(result.Type), method,
                    new ItemOperationResultMsg
                    {
                        Actor = result.Actor, OperationId = result.OperationId, CaulkTarget = target,
                        CaulkLease = result.CaulkLease, Status = ItemOperationBody.MissingTarget,
                        WorldEffects = ItemOperationBody.Caulk
                    });
                return;
            }

            void DiscardProposal()
            {
                actor.PendingCaulkOperation = 0;
                var rejected = new ItemOperationResultMsg
                {
                    Actor = result.Actor, OperationId = result.OperationId, CaulkTarget = target, CaulkLease = result.CaulkLease,
                    Status = ItemOperationBody.MissingTarget, WorldEffects = ItemOperationBody.Caulk
                };
                _transport.SendToPeer(actor.SessionId, PeerExt.ChannelFor(result.Type), method, rejected);
                if (leader.SessionId != actor.SessionId)
                    _transport.SendToPeer(leader.SessionId, PeerExt.ChannelFor(result.Type), method, rejected);
            }

            if (result.Status != ItemOperationBody.Applied)
            {
                if (result.Changed.Length != 0 || result.Hull.Length != 0 || result.CaulkAmount != 0f) return;
                DiscardProposal();
                return;
            }
            if (!TryGetCaulkSource(actor, bubble, target, out var source) || source.LifecycleRevision != actor.PendingCaulkLife ||
                source.ItemRevision != actor.PendingCaulkItemRevision || !source.Amount.Equals(actor.PendingCaulkStack) ||
                result.Changed.Length != 1 || result.Hull.Length != 1 || !CaulkMath.Positive(result.CaulkAmount) ||
                result.CaulkAmount > actor.PendingCaulkAmount + 1e-5f) { DiscardProposal(); return; }
            ItemStateMsg debit = result.Changed[0];
            BoatDamageStateMsg hull = result.Hull[0];
            if (!target.NamesItem(debit) || !target.NamesHull(hull) || !debit.Sold ||
                debit.HolderNetId != actor.NetId || debit.Requester != actor.NetId || debit.RequestId != result.OperationId ||
                debit.InventorySlot >= 0 || debit.CrateId != 0 || debit.CargoPort >= 0 || debit.Revision == 0 ||
                unchecked((int)(debit.Revision - source.ItemRevision)) <= 0 || hull.Sunk || hull.Revision == 0 ||
                result.CaulkProjectionTick != 0 || result.CaulkHullRevision != 0 || result.CaulkSourceRevision != 0 ||
                !CaulkMath.TrySpend(hull.HullDamage, result.CaulkUnits, vessel.Oakum, source.Amount, actor.PendingCaulkAmount,
                    out float filled, out float remaining, out float spent) ||
                !debit.Amount.Equals(remaining) || !hull.Oakum.Equals(filled) || !result.CaulkAmount.Equals(spent))
            { DiscardProposal(); return; }

            actor.PendingCaulkOperation = 0;
            // Publish the hull and the same surviving stack from one simulation result.
            // Neither half is authored separately from a member's stale preview.
            source.Amount = debit.Amount;
            source.ItemRevision = debit.Revision;
            vessel.Oakum = hull.Oakum;
            _caulkStacks[source.ItemId] = _caulkProjection[target.Boat] = new CaulkProjectionFence
            { Vessel = vessel.VesselId, Producer = leader.NetId, Session = leader.SessionId, Receipt = result };
            _transport.SendToPeer(leader.SessionId, PeerExt.ChannelFor(result.Type), method, result);
            ItemOperationResultMsg legacy = null;
            foreach (uint member in bubble.MemberNetIds)
            {
                if (member == leader.NetId || !_sessionsByNetId.TryGetValue(member, out var peer) ||
                    peer.Stage != PeerJoinStage.Playing || peer.Routing.BubbleId != target.Bubble ||
                    peer.Routing.BubbleEpoch != target.Epoch) continue;
                // Older observers need the absolute world state, not the new intent or receipt.
                var output = peer.SupportsDedicatedCaulk ? result :
                    legacy ?? (legacy = new ItemOperationResultMsg
                    {
                        Actor = result.Actor, OperationId = result.OperationId, Hull = result.Hull, Changed = result.Changed
                    });
                _transport.SendToPeer(peer.SessionId, PeerExt.ChannelFor(output.Type), method, output);
            }
        }
    }
}
