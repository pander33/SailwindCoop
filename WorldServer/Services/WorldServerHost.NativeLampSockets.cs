using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private const long LampIntentTimeoutMs = 5000, LampReachMaxAgeMs = 1500;
        private const float LampReachMeters = 4;
        private const int MaxLampTickets = 32;
        private readonly bool _qualifiedNativeLampRuntime;
        private readonly Dictionary<Guid, NativeSocketTicket> _nativeSocketTickets = new Dictionary<Guid, NativeSocketTicket>();

        private sealed class NativeSocketTicket
        {
            internal NativeLampSocketIntent Intent;
            internal NativeLampSocketChange Change;
            internal ScopedLease Holder;
            internal uint ActorNetId;
            internal Guid Player;
            internal long ExpiresAt;
        }

        internal bool NativeLampSocketRuntime => _qualifiedNativeLampRuntime && Database?.RequiresNativeLampSockets == true &&
            RequiresScopedAuthorityV1 && !_offlineMaintenanceMode;

        // The inverse of the pre-relay refit guard. A holder may already be
        // applying the approved refit locally, before its new generation arrives.
        private bool HasPendingFittingRefit(VesselRecord vessel, long nowMs) =>
            _authorizedRefitLeases.TryGetValue(RefitLeaseKey(vessel.AssignedBubbleId, vessel.BoatIndex), out var lease) &&
            lease.VesselId == vessel.VesselId && lease.OwnerCrewId == vessel.OwnerCrewId && nowMs <= lease.ExpiryLogicMs;

        private bool BlocksPendingNativeLampEndpoint(uint id)
        {
            if (BlocksPendingWallItem(id)) return true;
            if (_nativeSocketTickets.Count == 0) return false;
            foreach (var t in _nativeSocketTickets.Values)
                if (t.Intent.Item == id || t.Intent.Hook == id) return true;
            return false;
        }

        private void ObserveNativeLampActorPose(WorldClientSession session, VesselRecord vessel, Vector3 hullLocal, long sampleTick)
        {
            // Dispatch already ordered this pose by sequence. Clock corrections can lower Tick.
            if (!NativeLampSocketRuntime || sampleTick < 0) return;
            session.NativeLampPoseTick = sampleTick;
            session.NativeLampPoseBubble = session.Routing.BubbleId;
            session.NativeLampPoseEpoch = session.Routing.BubbleEpoch;
            session.NativeLampPoseVessel = vessel?.VesselId ?? Guid.Empty;
            session.NativeLampPoseGeneration = vessel?.Generation ?? 0;
            session.NativeLampPose = hullLocal;
            session.NativeLampPoseAt = CurrentLogicMs();
        }

        private bool IsNativeLampPeerInPlay(WorldClientSession session) =>
            session != null && session.Stage == PeerJoinStage.Playing && session.ScopedGrantSent &&
            session.NativeLampModeConfirmed && session.ScopedJoin.IsValid && session.PlayerId != Guid.Empty &&
            _onlineSessionByPlayerId.TryGetValue(session.PlayerId, out uint active) && active == session.SessionId;

        private bool HasAppliedNativeLampScope(WorldClientSession session) =>
            session.NativeLampBaselineApplied && session.NativeLampSnapshotBubble == session.Routing.BubbleId &&
            session.NativeLampSnapshotEpoch == session.Routing.BubbleEpoch &&
            session.NativeLampSnapshotBoatSet == CurrentBoatSetRevision(session.Routing.BubbleId);

        private static bool NeedsNativeLampBaselineForTransition(WorldClientSession session, uint bubbleId, uint epoch, uint boatSet) =>
            session.NativeLampSnapshotBubble != bubbleId || session.NativeLampSnapshotEpoch != epoch ||
            session.NativeLampSnapshotBoatSet != boatSet;

        private bool IsLiveNativeLampPeer(WorldClientSession session) =>
            IsNativeLampPeerInPlay(session) && HasAppliedNativeLampScope(session);

        private void HandleNativeLampSocketPacket(WorldClientSession session, byte channel, DeliveryMethod method,
            ArraySegment<byte> wire)
        {
            if (!NativeLampSocketRuntime || session == null || !session.SupportsNativeLampSocket ||
                channel != PeerExt.InteractiveChannel || method != DeliveryMethod.ReliableOrdered ||
                wire.Count < 8 || wire.Count > 256)
            {
                RejectedByDirectionGateCount++;
                return;
            }
            var reader = new NetDataReader(wire.Array, wire.Offset, wire.Offset + wire.Count);
            if (!(Protocol.ReadBody(MsgType.BubbleControlEnvelope, reader) is BubbleControlEnvelopeMsg env) ||
                !reader.EndOfData)
            {
                RejectedByDirectionGateCount++;
                return;
            }
            if (NativeLampSocketWire.TryMode(env, fromServer: false, out var mode, walls: Database.RequiresNativeWalls))
            {
                if (session.Stage != PeerJoinStage.LoadingBootstrap || session.NativeLampModeConfirmed ||
                    !session.ScopedJoin.Equals(mode) || session.ScopedResnapshotSent) return;
                if (!VerifyScopedJoinScope(session)) { RequestScopedResnapshot(session, "native-lamp-cut"); return; }
                TryProveScopedJoinJournal(session);
                session.NativeLampModeConfirmed = true;
                SendJoinBootstrapAtCut(session, session.ScopedJoin.Tick);
                return;
            }
            if (NativeLampSocketWire.TryBaselineApplied(env, session.ScopedJoin, out uint bubble, out uint epoch, out ulong cut))
            {
                if (session.NativeLampModeConfirmed &&
                    (session.Stage == PeerJoinStage.WaitingCatchUpAck || session.Stage == PeerJoinStage.Playing) &&
                    session.NativeLampSnapshotBubble == bubble && session.NativeLampSnapshotEpoch == epoch &&
                    session.NativeLampSnapshotCut == cut)
                {
                    if (session.NativeLampPendingBaselines > 0) session.NativeLampPendingBaselines--;
                    if (session.NativeLampStaleBaselines > 0)
                    {
                        session.NativeLampStaleBaselines--;
                        return;
                    }
                    if (session.NativeLampSnapshotBoatSet == CurrentBoatSetRevision(bubble) &&
                        session.Routing.BubbleId == bubble && session.Routing.BubbleEpoch == epoch)
                        session.NativeLampBaselineApplied = true;
                }
                return;
            }
            if (!IsLiveNativeLampPeer(session)) return;
            long nowMs = CurrentLogicMs();
            ExpireNativeLampTickets(nowMs);
            if (Database.RequiresNativeWalls && HandleNativeWallCommand(session, env, nowMs)) return;
            if (NativeLampSocketWire.TryIntent(env, out var intent))
            {
                if (!session.ScopedJoin.Equals(intent.Actor) || !TryPrepareLampIntent(session, intent, nowMs))
                    SendLampOutcome(session, intent.Request, false);
                return;
            }
            if (NativeLampSocketWire.TryWitness(env, out var lease, out uint actor, out Guid request, out var witness))
            {
                HandleNativeLampWitness(session, lease, actor, request, witness, nowMs);
                return;
            }
            RejectedByDirectionGateCount++;
        }

        private bool TryGetLampAuthority(WorldClientSession actor, NativeLampSocketIntent intent,
            out WorldClientSession holder, out ScopedLease lease, out VesselRecord vessel)
            => TryGetFittingAuthority(actor, intent.Actor, intent.Bubble, intent.Epoch, intent.Boat,
                intent.Vessel, intent.Generation, out holder, out lease, out vessel);

        private bool TryGetFittingAuthority(WorldClientSession actor, ScopedJoinKey key, uint bubbleId, uint epoch,
            ushort boat, Guid vesselId, uint generation, out WorldClientSession holder, out ScopedLease lease,
            out VesselRecord vessel)
        {
            holder = null; lease = default; vessel = null;
            return !IsPaused && !_draining && IsLiveNativeLampPeer(actor) && actor.ScopedJoin.Equals(key) &&
                Database.Players.TryGetValue(actor.PlayerId, out var profile) && profile.IsOnline && profile.CurrentNetId == actor.NetId &&
                actor.Routing.BubbleId == bubbleId && actor.Routing.BubbleEpoch == epoch &&
                Clusterer.CurrentBubbles.TryGetValue(bubbleId, out var bubble) && bubble.BubbleEpoch == epoch &&
                bubble.MemberNetIds.Contains(actor.NetId) && bubble.SimulatedBoatIndices.Contains(boat) &&
                Database.TryGetVesselByBoatIndex(boat, out vessel) && !vessel.IsStored &&
                vessel.VesselId == vesselId && vessel.Generation == generation &&
                _sessionsByNetId.TryGetValue(bubble.LeaderNetId, out holder) && IsLiveNativeLampPeer(holder) &&
                CanPublishScopedVessel(holder, boat) && _scopedLeases.TryGetValue(boat, out lease) &&
                lease.Holder.Equals(holder.ScopedJoin) && lease.Vessel == vessel.VesselId && lease.Generation == vessel.Generation &&
                lease.Bubble == bubbleId && lease.Epoch == epoch;
        }

        private static bool LampActorReach(WorldClientSession actor, VesselRecord vessel, ItemRecord hook, long nowMs) =>
            WorldPortCatalog.ConvertBodyLocalToHullLocal(vessel.PrefabIndex, hook.LocalPos, hook.LocalRot,
                out Vector3 hullLocal, out _) && FittingInReach(actor, vessel, hullLocal, nowMs);

        private static bool FittingInReach(WorldClientSession actor, VesselRecord vessel, Vector3 hullLocal, long nowMs)
        {
            if (actor.AboardBoatIndex != vessel.BoatIndex || actor.NativeLampPoseVessel != vessel.VesselId ||
                actor.NativeLampPoseGeneration != vessel.Generation ||
                actor.NativeLampPoseBubble != actor.Routing.BubbleId || actor.NativeLampPoseEpoch != actor.Routing.BubbleEpoch ||
                actor.NativeLampPoseAt > nowMs ||
                nowMs - actor.NativeLampPoseAt > LampReachMaxAgeMs || actor.PendingTeleportVesselId != Guid.Empty ||
                actor.PendingTeleportGuardUntilMs > nowMs || !IsFinite(actor.NativeLampPose)) return false;
            return IsFinite(hullLocal) && (actor.NativeLampPose - hullLocal).sqrMagnitude <= LampReachMeters * LampReachMeters;
        }

        private bool TryPrepareLampIntent(WorldClientSession actor, NativeLampSocketIntent intent, long nowMs)
        {
            if (!TryGetLampAuthority(actor, intent, out var holder, out var lease, out var vessel)) return false;
            long utcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // The namespace for request GUIDs is shared by durable transactions.
            // A retry can report an exact result, never reinterpret another request.
            if (Receipts.TryGet(actor.PlayerId, intent.Request, utcMs, out var existing))
            {
                if (existing.OpKind != (ushort)WalOpKind.NativeLampSocketV1 ||
                    !NativeLampSocketWal.TryReadReceipt(existing.ResultPayload, Database.WorldEpoch, out var confirmed) ||
                    confirmed.Item != intent.Item || confirmed.Hook != intent.Hook || confirmed.Vessel != intent.Vessel ||
                    confirmed.Generation != intent.Generation || confirmed.Action != intent.Action)
                    return false;
                SendNativeLampBaseline(actor, actor.Routing.BubbleId, actor.Routing.BubbleEpoch);
                // A receipt is not a new pickup. Resend the current hand
                // disposition only if nothing since the commit changed it.
                if (confirmed.Action == NativeLampSocketAction.DetachToHand &&
                    Database.Items.TryGetValue(confirmed.Item, out var current) && current != null &&
                    current.ItemRevision == confirmed.ItemRevision + 1 && current.LifecycleRevision == confirmed.ItemLife + 1 &&
                    current.Placement == ItemPlacementKind.PlayerHand && current.HolderPlayerId == actor.PlayerId &&
                    current.ParentItemId == 0 && current.PrefabIndex == confirmed.ItemPrefab)
                {
                    var projection = new NativeLampSocketBinding(NativeSocketDisposition.DetachedToHand, lease.Vessel,
                        lease.Boat, lease.Generation, current.ItemId, current.PrefabIndex, confirmed.Hook,
                        confirmed.HookPrefab, current.ItemRevision, current.LifecycleRevision, actor.NetId);
                    SendNativeLampPacket(actor, NativeLampSocketWire.Deliver(false, actor.ScopedJoin, lease.Bubble,
                        lease.Epoch, Database.LastOperationId, 0, 1, new[] { projection }));
                }
                SendLampOutcome(actor, intent.Request, true);
                return true;
            }
            if (HasPendingWall(actor.PlayerId, intent.Request)) return false;
            if (_nativeSocketTickets.TryGetValue(intent.Request, out var prior))
                return prior.Player == actor.PlayerId && prior.Intent.Equals(intent) && prior.Holder.Equals(lease);
            foreach (var ticket in _nativeSocketTickets.Values)
                if (ticket.Player == actor.PlayerId) return false;
            if (_nativeSocketTickets.Count >= MaxLampTickets || HasPendingFittingRefit(vessel, nowMs) ||
                BlocksPendingNativeLampEndpoint(intent.Hook) || BlocksPendingNativeLampEndpoint(intent.Item) ||
                !Database.Items.TryGetValue(intent.Item, out var item) || item == null || item.UnpaidPurchase ||
                !Database.Items.TryGetValue(intent.Hook, out var hook) || hook == null || hook.UnpaidPurchase ||
                !LampActorReach(actor, vessel, hook, nowMs))
                return false;
            var change = new NativeLampSocketChange(intent.Action, intent.Vessel, intent.Generation,
                item.ItemId, item.PrefabIndex, item.ItemRevision, item.LifecycleRevision,
                hook.ItemId, hook.PrefabIndex, hook.ItemRevision, hook.LifecycleRevision);
            if (!NativeLampSocketPlacement.TryPlan(Database, actor.PlayerId, change, out _)) return false;

            _nativeSocketTickets.Add(intent.Request, new NativeSocketTicket
            {
                Intent = intent, Change = change, Holder = lease, ActorNetId = actor.NetId,
                Player = actor.PlayerId, ExpiresAt = nowMs + LampIntentTimeoutMs,
            });
            SendNativeLampPacket(holder, NativeLampSocketWire.Probe(lease, actor.NetId, intent.Request, change));
            return true;
        }

        private bool IsLampTicketCurrent(NativeSocketTicket t, WorldClientSession allegedHolder, long nowMs,
            out WorldClientSession actor)
        {
            actor = null;
            return t.ExpiresAt > nowMs && _sessionsById.TryGetValue(t.Intent.Actor.Session, out actor) &&
                actor.NetId == t.ActorNetId && actor.PlayerId == t.Player &&
                TryGetLampAuthority(actor, t.Intent, out var holder, out var lease, out var vessel) &&
                ReferenceEquals(holder, allegedHolder) && lease.Equals(t.Holder) &&
                Database.Items.TryGetValue(t.Change.Hook, out var hook) && hook != null &&
                LampActorReach(actor, vessel, hook, nowMs);
        }

        private void HandleNativeLampWitness(WorldClientSession sender, ScopedLease lease, uint actorId,
            Guid request, NativeLampSocketChange witness, long nowMs)
        {
            if (!_nativeSocketTickets.TryGetValue(request, out var t) || !t.Holder.Equals(lease) ||
                lease.Holder.Session != sender.SessionId || actorId != t.ActorNetId || !t.Change.EqualsExact(witness))
                return;
            if (!IsLampTicketCurrent(t, sender, nowMs, out var actor))
            {
                FinishNativeLampTicket(t, false);
                return;
            }

            var wal = new NativeLampSocketWal(WalTx);
            bool applied = wal.TryCommit(t.Player, request, Database.WorldEpoch, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                t.Change, () => WriteAndPruneCheckpoint(adminBaseline: true) != null &&
                    IsLampTicketCurrent(t, sender, CurrentLogicMs(), out _), out var receipt);
            if (applied)
            {
                var item = Database.Items[t.Change.Item];
                var binding = new NativeLampSocketBinding(t.Change.Action == NativeLampSocketAction.AttachFromHand
                    ? NativeSocketDisposition.Attached : NativeSocketDisposition.DetachedToHand, lease.Vessel,
                    lease.Boat, lease.Generation, item.ItemId, item.PrefabIndex, t.Change.Hook,
                    t.Change.HookPrefab, item.ItemRevision, item.LifecycleRevision,
                    t.Change.Action == NativeLampSocketAction.DetachToHand ? actor.NetId : 0u);
                if (Clusterer.CurrentBubbles.TryGetValue(lease.Bubble, out var bubble) && bubble.BubbleEpoch == lease.Epoch)
                    foreach (uint member in bubble.MemberNetIds)
                        if (_sessionsByNetId.TryGetValue(member, out var peer) && IsNativeLampPeerInPlay(peer) &&
                            peer.Routing.BubbleId == lease.Bubble && peer.Routing.BubbleEpoch == lease.Epoch)
                        {
                            if (Database.RequiresNativeWalls && binding.Disposition == NativeSocketDisposition.Attached)
                                SendNativeLampBaseline(peer, lease.Bubble, lease.Epoch);
                            else
                                SendNativeLampPacket(peer, NativeLampSocketWire.Deliver(false, peer.ScopedJoin,
                                    lease.Bubble, lease.Epoch, receipt.OperationId, 0, 1, new[] { binding }));
                        }
            }
            FinishNativeLampTicket(t, applied);
        }

        private void ExpireNativeLampTickets(long nowMs)
        {
            ExpireNativeWallTickets(nowMs);
            if (_nativeSocketTickets.Count == 0) return;
            var expired = new List<NativeSocketTicket>();
            foreach (var t in _nativeSocketTickets.Values)
                if (t.ExpiresAt <= nowMs) expired.Add(t);
            foreach (var t in expired) FinishNativeLampTicket(t, false);
        }

        private void FinishNativeLampTicket(NativeSocketTicket t, bool applied)
        {
            _nativeSocketTickets.Remove(t.Intent.Request);
            if (_sessionsById.TryGetValue(t.Intent.Actor.Session, out var actor) && actor.ScopedJoin.Equals(t.Intent.Actor))
                SendLampOutcome(actor, t.Intent.Request, applied);
            if (t.Holder.Holder.Session != t.Intent.Actor.Session &&
                _sessionsById.TryGetValue(t.Holder.Holder.Session, out var holder) && holder.ScopedJoin.Equals(t.Holder.Holder))
                SendLampOutcome(holder, t.Intent.Request, applied);
        }

        private void SendLampOutcome(WorldClientSession peer, Guid request, bool applied)
        {
            if (IsNativeLampPeerInPlay(peer))
                SendNativeLampPacket(peer, NativeLampSocketWire.Outcome(peer.ScopedJoin, request, applied));
        }

        private void SendNativeLampPacket(WorldClientSession peer, BubbleControlEnvelopeMsg packet) =>
            _transport.SendToPeer(peer.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, packet);

        private bool SendNativeLampBaseline(WorldClientSession recipient, uint bubbleId, uint epoch)
        {
            if (!NativeLampSocketRuntime || !recipient.NativeLampModeConfirmed ||
                !Clusterer.CurrentBubbles.TryGetValue(bubbleId, out var bubble) || bubble.BubbleEpoch != epoch)
                return false;
            ulong cut = Database.LastOperationId;
            uint boatSet = bubble.BoatSetRevision;
            bool sameCut = recipient.NativeLampSnapshotBubble == bubbleId && recipient.NativeLampSnapshotEpoch == epoch &&
                recipient.NativeLampSnapshotBoatSet == boatSet && recipient.NativeLampSnapshotCut == cut;
            bool priorApplied = sameCut && recipient.NativeLampBaselineApplied;
            recipient.NativeLampBaselineApplied = false;
            var rows = new List<NativeLampSocketBinding>();
            foreach (var item in Database.Items.Values)
            {
                if (item?.NativeSocket != NativeSocketKind.VanillaLamp ||
                    !Database.Vessels.TryGetValue(item.VesselId, out var vessel) || vessel.IsStored ||
                    !bubble.SimulatedBoatIndices.Contains(vessel.BoatIndex)) continue;
                if (!Database.Items.TryGetValue(item.ParentItemId, out var hook) ||
                    !NativeLampSocketPlacement.MatchesAttached(item, hook)) return false;
                rows.Add(new NativeLampSocketBinding(NativeSocketDisposition.Attached, vessel.VesselId, vessel.BoatIndex,
                    vessel.Generation, item.ItemId, item.PrefabIndex, hook.ItemId, hook.PrefabIndex,
                    item.ItemRevision, item.LifecycleRevision, 0));
            }
            rows.Sort((a, b) => a.Item.CompareTo(b.Item));
            int parts = Math.Max(1, (rows.Count + NativeLampSocketWire.MaxRows - 1) / NativeLampSocketWire.MaxRows);
            if (parts > NativeLampSocketWire.MaxParts) return false;
            var frames = new BubbleControlEnvelopeMsg[parts];
            try
            {
                // Validate *every* part before submitting a partial cut.
                for (int i = 0; i < parts; ++i)
                {
                    int offset = i * NativeLampSocketWire.MaxRows;
                    var batch = rows.GetRange(offset, Math.Min(rows.Count - offset, NativeLampSocketWire.MaxRows)).ToArray();
                    frames[i] = NativeLampSocketWire.Deliver(true, recipient.ScopedJoin, bubbleId,
                        epoch, cut, (ushort)i, (ushort)parts, batch);
                }
                List<BubbleControlEnvelopeMsg> seeds = null;
                if (Database.RequiresNativeWalls &&
                    !TryBuildFittingSeeds(recipient.ScopedJoin, bubble, bubbleId, epoch, cut, out seeds)) return false;
                bool sameWireKey = recipient.NativeLampSnapshotBubble == bubbleId &&
                    recipient.NativeLampSnapshotEpoch == epoch && recipient.NativeLampSnapshotCut == cut;
                if (sameWireKey)
                {
                    if (!sameCut) recipient.NativeLampStaleBaselines = recipient.NativeLampPendingBaselines;
                    recipient.NativeLampPendingBaselines++;
                }
                else
                {
                    recipient.NativeLampPendingBaselines = 1;
                    recipient.NativeLampStaleBaselines = 0;
                }
                recipient.NativeLampSnapshotBubble = bubbleId;
                recipient.NativeLampSnapshotEpoch = epoch;
                recipient.NativeLampSnapshotBoatSet = boatSet;
                recipient.NativeLampSnapshotCut = cut;
                if (seeds != null) foreach (var seed in seeds) SendNativeLampPacket(recipient, seed);
                foreach (var frame in frames) SendNativeLampPacket(recipient, frame);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is System.IO.IOException || ex is InvalidOperationException)
            {
                EmitLog("[NativeLampSocket] Mandatory snapshot could not be sent: " + ex.GetType().Name);
                recipient.NativeLampSnapshotBubble = recipient.NativeLampSnapshotEpoch = recipient.NativeLampSnapshotBoatSet = 0;
                recipient.NativeLampPendingBaselines = recipient.NativeLampStaleBaselines = 0;
                recipient.NativeLampSnapshotCut = 0;
                return false;
            }
            // The common transport can silently lose/decline sends. An
            // offered cut never admits a writer; only the exact peer's ack.
            recipient.NativeLampBaselineApplied |= priorApplied;
            return true;
        }
    }
}
