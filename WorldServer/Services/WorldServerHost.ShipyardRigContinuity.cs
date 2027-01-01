using System;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private void RejectRefit(WorldClientSession requester, ushort boat, uint id) =>
            SendRefitFailure(requester, requester.NetId, boat, id, RefitOutcome.PartialFault);

        private void SendRefitFailure(WorldClientSession recipient, uint actor, ushort boat, uint id, RefitOutcome outcome) =>
            _transport.SendToPeer(recipient.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new RefitStateMsg { BoatIndex = boat, Requester = actor, RequestId = id,
                    Outcome = outcome == RefitOutcome.MissingObject ? outcome : RefitOutcome.PartialFault });

        private bool TryCanonicalRefitBaseline(VesselRecord vessel, uint requester, uint id, out RefitStateMsg result)
        {
            result = new RefitStateMsg
            {
                BoatIndex = vessel.BoatIndex, Generation = vessel.Generation, Requester = requester, RequestId = id,
                Outcome = RefitOutcome.Applied, Baseline = true, Parts = vessel.PartLayout ?? Array.Empty<int>(),
                CustomColors = vessel.HullColors ?? Array.Empty<int>(), Sails = vessel.Sails ?? Array.Empty<NetSailConfiguration>(),
                ModRig = vessel.ModRig ?? "", HullDamage = vessel.HullDamage, WaterLevel = vessel.WaterLevel,
            };
            return ShipyardRigContinuity.ValidLayout(result);
        }

        private void CancelRefitLease(ulong key, RefitOutcome outcome = RefitOutcome.PartialFault)
        {
            if (!_authorizedRefitLeases.TryGetValue(key, out var lease)) return;
            _authorizedRefitLeases.Remove(key);
            ushort boat = (ushort)key;
            if (_sessionsById.TryGetValue(lease.RequesterSession, out var peer) &&
                peer.NetId == lease.Requester && peer.Stage == PeerJoinStage.Playing)
                SendRefitFailure(peer, lease.Requester, boat, lease.RequestId, outcome);
            if (_sessionsById.TryGetValue(lease.HolderSession, out var holder) &&
                holder.NetId == lease.Holder && holder.Stage == PeerJoinStage.Playing && holder.SessionId != lease.RequesterSession)
            {
                // In preview the native order may still be queued. If it already ran locally,
                // the correlated cancellation releases its provisional result instead.
                SendRefitFailure(holder, lease.Requester, boat, lease.RequestId, outcome);
                if (Database.TryGetVesselByBoatIndex(boat, out var vessel) && vessel.VesselId == lease.VesselId &&
                    vessel.OwnerCrewId == lease.OwnerCrewId && vessel.HasCustomRig &&
                    TryCanonicalRefitBaseline(vessel, lease.Requester, lease.RequestId, out var canonical))
                    _transport.SendToPeer(holder.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, canonical);
            }
        }

        // A member's order must be complete and currently delegatable before the holder
        // ever sees it. In particular, do not let an old/failed capture run a native order.
        private void RouteRefitRequest(WorldClientSession sender, ActiveBubble bubble, ArraySegment<byte> payload, DeliveryMethod method)
        {
            var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
            if (!(Protocol.ReadBody(MsgType.RefitRequest, reader) is RefitRequestMsg req) || !reader.EndOfData) return;
            if (Config.AtomicNativeShipyard || req.BoatIndex == 0 || !bubble.SimulatedBoatIndices.Contains(req.BoatIndex) ||
                !Database.Players.TryGetValue(sender.PlayerId, out var player) ||
                !Database.TryGetVesselByBoatIndex(req.BoatIndex, out var vessel) || vessel.IsStored ||
                !Config.IsSingleCrewMode && vessel.OwnerCrewId != Guid.Empty &&
                    (vessel.OwnerCrewId != player.CrewId || !vessel.AllowsControls(sender.PlayerId)))
            {
                RejectedByDirectionGateCount++;
                if (!Config.AtomicNativeShipyard) RejectRefit(sender, req.BoatIndex, req.RequestId);
                return;
            }
            if (req.Baseline && vessel.HasCustomRig)
            {
                if (TryCanonicalRefitBaseline(vessel, sender.NetId, req.RequestId, out var baseline))
                    _transport.SendToPeer(sender.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, baseline);
                else RejectRefit(sender, req.BoatIndex, req.RequestId);
                return;
            }

            ulong key = RefitLeaseKey(bubble.BubbleId, req.BoatIndex);
            if (!req.Baseline)
            {
                if (req.Outcome != RefitOutcome.Applied || !ShipyardRigContinuity.ValidLayout(req) ||
                    !ShipyardRigGeneration.CanPersistRefit(Database, vessel, req) ||
                    !_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var holder) ||
                    !ShipyardRigContinuity.CompleteCapture(vessel, req, ShipyardRigContinuity.HasAdapter(sender)) ||
                    !string.IsNullOrEmpty(req.ModRig) && (!ShipyardRigContinuity.HasAdapter(sender) || !ShipyardRigContinuity.HasAdapter(holder)) ||
                    RequiresScopedAuthorityV1 && (req.Generation != vessel.Generation || Economy.BlocksNativeSocketVessel(vessel.VesselId) ||
                        sender.Routing.BubbleEpoch != bubble.BubbleEpoch || !bubble.MemberNetIds.Contains(sender.NetId) ||
                        sender.NetId == holder.NetId || !CanPublishScopedVessel(holder, req.BoatIndex)))
                {
                    RejectedByDirectionGateCount++;
                    RejectRefit(sender, req.BoatIndex, req.RequestId);
                    return;
                }
                if (_authorizedRefitLeases.TryGetValue(key, out var previous))
                {
                    if (previous.ExpiryLogicMs < CurrentLogicMs()) CancelRefitLease(key);
                    else
                    {
                        // Never forward the same order twice or displace another in-flight order.
                        if (previous.RequesterSession != sender.SessionId || previous.RequestId != req.RequestId)
                            RejectRefit(sender, req.BoatIndex, req.RequestId);
                        return;
                    }
                }
                _authorizedRefitLeases[key] = new AuthorizedRefitLease {
                    ExpiryLogicMs = CurrentLogicMs() + 15000L, VesselId = vessel.VesselId, OwnerCrewId = vessel.OwnerCrewId,
                    Generation = vessel.Generation, HolderSession = holder.SessionId, Holder = holder.NetId, RequesterSession = sender.SessionId,
                    Requester = sender.NetId, RequestId = req.RequestId,
                };
            }
            if (!Router.ForwardToBubbleLeader(sender.Routing, bubble, _routingByNetId, MsgType.RefitRequest, payload, method))
            {
                if (req.Baseline) RejectRefit(sender, req.BoatIndex, req.RequestId);
                else CancelRefitLease(key);
            }
        }

        // A failed native order cancels each party's matching local work, never publishing
        // unverified damage, colors, sails or generation to the bubble.
        private bool TryCommitRefitState(WorldClientSession holder, ActiveBubble bubble, ref ArraySegment<byte> payload, out uint directRequester)
        {
            directRequester = 0u;
            if (Config.AtomicNativeShipyard) return false;
            var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
            if (!(Protocol.ReadBody(MsgType.RefitState, reader) is RefitStateMsg msg) || !reader.EndOfData ||
                !bubble.SimulatedBoatIndices.Contains(msg.BoatIndex) ||
                !Database.TryGetVesselByBoatIndex(msg.BoatIndex, out var vessel)) return false;

            ulong key = RefitLeaseKey(bubble.BubbleId, msg.BoatIndex);
            bool delegated = _authorizedRefitLeases.TryGetValue(key, out var lease) && lease.HolderSession == holder.SessionId &&
                lease.Holder == holder.NetId && lease.Requester == msg.Requester && lease.RequestId == msg.RequestId;
            if (msg.Outcome != RefitOutcome.Applied)
            {
                if (delegated) CancelRefitLease(key, msg.Outcome);
                return false;
            }
            if (msg.Baseline)
            {
                if (msg.Generation != vessel.Generation || !ShipyardRigContinuity.ValidLayout(msg)) return false;
                if (vessel.HasCustomRig && !TryCanonicalRefitBaseline(vessel, msg.Requester, msg.RequestId, out msg)) return false;
            }
            else
            {
                if (!delegated && msg.Requester != 0 && msg.Requester != holder.NetId)
                {
                    // A late local apply after expiry cannot acquire a new generation. Respond
                    // only to the actual sender, never to the unverified claimed requester.
                    SendRefitFailure(holder, msg.Requester, msg.BoatIndex, msg.RequestId, RefitOutcome.PartialFault);
                    return false;
                }
                bool allowed = !vessel.IsStored && CanPublishScopedVessel(holder, msg.BoatIndex) &&
                    (string.IsNullOrEmpty(msg.ModRig) || ShipyardRigContinuity.HasAdapter(holder)) &&
                    msg.Generation == ShipyardRigContinuity.NextGeneration(vessel.Generation) &&
                    ShipyardRigContinuity.CompleteCapture(vessel, msg, ShipyardRigContinuity.HasAdapter(holder));
                if (delegated)
                    allowed &= CurrentLogicMs() <= lease.ExpiryLogicMs && lease.VesselId == vessel.VesselId &&
                        lease.OwnerCrewId == vessel.OwnerCrewId && lease.Generation == vessel.Generation &&
                        _sessionsById.TryGetValue(lease.RequesterSession, out var requester) && requester.NetId == lease.Requester &&
                        (Config.IsSingleCrewMode || vessel.OwnerCrewId == Guid.Empty ||
                         Database.Players.TryGetValue(requester.PlayerId, out var player) &&
                         player.CrewId == vessel.OwnerCrewId && vessel.AllowsControls(requester.PlayerId));
                else if (!Config.IsSingleCrewMode && vessel.OwnerCrewId != Guid.Empty)
                    allowed &= Database.Players.TryGetValue(holder.PlayerId, out var owner) &&
                        owner.CrewId == vessel.OwnerCrewId && vessel.AllowsControls(holder.PlayerId);
                if (!allowed || !Economy.ApplyVesselRefit(holder.PlayerId, msg, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                {
                    if (delegated) CancelRefitLease(key);
                    return false;
                }
                if (delegated)
                {
                    _authorizedRefitLeases.Remove(key);
                    // The payment and this authorization belong to sessions, not locations.
                    // A crew member may have sailed into another bubble before the order
                    // completed. Never rely on the original interest group for settlement.
                    _transport.SendToPeer(lease.RequesterSession, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
                    if (lease.HolderSession != lease.RequesterSession)
                        _transport.SendToPeer(lease.HolderSession, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
                    directRequester = lease.Requester; // already delivered; other local observers still see the refit
                }
            }
            var corrected = new NetDataWriter();
            msg.Serialize(corrected);
            payload = new ArraySegment<byte>(corrected.CopyData());
            return true;
        }
    }
}
