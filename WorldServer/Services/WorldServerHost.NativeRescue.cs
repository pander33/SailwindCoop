using System;
using System.IO;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    internal sealed class NativeRescuePeer
    {
        internal ulong AppliedOperation;
        internal uint PoseSequence, CharacterSequence, PendingPoseSequence;
        internal bool HasPose, WaitingForShore, HoldingWallet;
        internal Guid PendingTicket;
        internal long PoseAtMs, NextPrepareMs, VisitAtMs;
        internal short VisitCandidate = -1;
        internal Vector3 IncidentReal, AcceptedShore;
    }

    public sealed partial class WorldServerHost
    {
        private const long NativePoseFreshnessMs = 4500;
        private const float NearVesselMeters = 250f;
        private const float ArrivalMeters = 20f;
        private readonly bool _qualifyNativeRescueForTests;
        private readonly DurableIntentTickets<NativeRecoveryTerms> _nativeRescueIntents =
            new DurableIntentTickets<NativeRecoveryTerms>(128, 15000L);

        private readonly struct NativeRecoveryTerms
        {
            internal readonly uint Session;
            internal readonly Guid Crew, Vessel;
            internal readonly ushort Boat;
            internal readonly uint Generation, Bubble, BubbleEpoch;
            internal readonly ScopedLease? Lease;
            internal readonly long ExpiresAtMs;
            internal readonly NativeRecoveryCatalog.Site Site;
            internal readonly Vector3 Incident;
            internal readonly bool CanMoveVessel;

            internal NativeRecoveryTerms(WorldClientSession session, PlayerRecord actor, NativeRescueWire.RequestBody request,
                NativeRecoveryCatalog.Site site, Vector3 incident, uint bubble, uint bubbleEpoch, ScopedLease? lease, bool canMoveVessel,
                long expiresAtMs)
            {
                Session = session.SessionId; Crew = actor.CrewId; Vessel = request.Vessel; Boat = request.Boat;
                Generation = request.Generation; Site = site; Incident = incident; Bubble = bubble; BubbleEpoch = bubbleEpoch;
                Lease = lease; CanMoveVessel = canMoveVessel; ExpiresAtMs = expiresAtMs;
            }
        }

        // Test harness only. Public standalone and Embedded still refuse to start a rescue-required layout.
        private bool NativeRescueAdapterActive => _qualifyNativeRescueForTests &&
            Wal.CanWriteDurableFeature(DurableWorldFeatures.RescueV1 | DurableWorldFeatures.RescueNativeEffectsV1);

        private static bool AllowsNativeRescueClient(HelloExtMsg hello)
        {
            if ((hello.CoreFeatures & HelloExtClientFeatures.NativeRescueV2) == 0 ||
                !NativeRecoveryCatalog.MatchesGame(hello.GameBuild, hello.NativeRescueGameAssembly, hello.NativeRescueSceneDigest))
                return false;

            foreach (var cap in hello.Capabilities ?? Array.Empty<ModCapabilityEntry>())
                if (cap != null && !string.IsNullOrEmpty(cap.Guid) &&
                    (ModCapabilityMap.ClampClientFlags(cap.Guid, cap.FeatureFlags) &
                        (ModFeatures.SharedMarkets | ModFeatures.EconomyOverhaul | ModFeatures.BetterTradeBook |
                         ModFeatures.BetterPorts | ModFeatures.VirtualCrewTrade)) != 0)
                    return false;
            return true;
        }

        private bool TryGetNativeRescueActor(WorldClientSession s, ulong epoch, out PlayerRecord actor)
        {
            actor = null;
            return NativeRescueAdapterActive && s?.NativeRescue != null && s.Stage == PeerJoinStage.Playing &&
                (!RequiresScopedAuthorityV1 || s.ScopedGrantSent) && epoch == Database.WorldEpoch &&
                _sessionsById.TryGetValue(s.SessionId, out var active) && ReferenceEquals(active, s) &&
                _onlineSessionByPlayerId.TryGetValue(s.PlayerId, out uint bound) && s.SessionId == bound &&
                Database.Players.TryGetValue(s.PlayerId, out actor);
        }

        private bool TryHandleNativeRescueEnvelope(WorldClientSession s, byte channel, DeliveryMethod delivery, ArraySegment<byte> payload)
        {
            if (payload.Array == null || payload.Count < 2) return false;
            ushort subtype = (ushort)(payload.Array[payload.Offset] | payload.Array[payload.Offset + 1] << 8);
            if (!NativeRescueWire.IsEnvelope(subtype)) return false;
            if (subtype != NativeRescueWire.RequestSubtype || s.NativeRescue == null || s.Stage != PeerJoinStage.Playing ||
                payload.Count > NativeRescueWire.MaxEnvelopeBytes)
                return true; // Consume reserved core messages even if the lane is disabled.
            var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
            var incoming = Protocol.ReadBody(MsgType.BubbleControlEnvelope, reader) as BubbleControlEnvelopeMsg;
            if (!reader.EndOfData || !NativeRescueWire.TryRequest(incoming, out var request)) return true;

            if(s.AdminBodyFlight!=null && !(request.Sample is PlayerStateMsg))return true;
            long logic = CurrentLogicMs(), utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (WalTx.SyncRoot)
            {
                if (!TryGetNativeRescueActor(s, request.Epoch, out var actor)) return true;
                var state = s.NativeRescue;
                if (request.Sample != null)
                {
                    if (channel != PeerExt.InteractiveChannel || state.AppliedOperation != request.AppliedOperation)
                        return true;
                    if (request.Sample is PlayerStateMsg pose)
                    {
                        if (delivery != DeliveryMethod.Unreliable || !IsNewRescueSample(request.Sequence, state.PoseSequence)) return true;
                        // The envelope owns this stream. Relays must order the same samples as the host.
                        pose.PoseSequence = request.Sequence;
                        state.PendingPoseSequence = request.Sequence;
                    }
                    else
                    {
                        if (delivery != DeliveryMethod.ReliableOrdered || state.WaitingForShore ||
                            !IsNewRescueSample(request.Sequence, state.CharacterSequence)) return true;
                        if (ApplyPlayerCharacterState(s, (PlayerCharacterStateMsg)request.Sample, logic, utc,
                            ignoreThrottle: false, stampedNativeRescue: true))
                            state.CharacterSequence = request.Sequence;
                        return true;
                    }
                    var ctx = new PacketDispatchContext(s, channel, delivery, request.Sample.Type, request.Sample, default, logic, utc);
                    try { Dispatcher.TryDispatchDecoded(in ctx); }
                    finally { state.PendingPoseSequence = 0; }
                    return true;
                }
                // WalletDelta uses this same ordered stream. All older submitted balance changes
                // have been applied before confirming, and the fresh absolute wallet precedes the reply.
                if (channel != PeerExt.MarketChannel || delivery != DeliveryMethod.ReliableOrdered) return true;
                if (request.Kind == NativeRescueRequest.Applied)
                {
                    if (state.AppliedOperation == request.AppliedOperation && state.PendingTicket == request.Id)
                        state.HoldingWallet = false; // Before any subsequent wallet diff on this Market channel.
                    return true;
                }
                if (request.Kind == NativeRescueRequest.Prepare)
                {
                    if (s.PendingWalletDeltas.Count != 0) EconomyService.DrainWalletDeltas(s, utc);
                    bool allowed = !state.WaitingForShore && !state.HoldingWallet && s.PendingWalletDeltas.Count == 0;
                    if (_nativeRescueIntents.TryReadPending(actor.PlayerId, request.Epoch, request.Id, logic,
                        out Guid ticket, out var frozen))
                    {
                        // Reliable retries have the same client terms. The server snapshot,
                        // including the deadline, must not be recaptured or extended.
                        allowed &= frozen.Session == s.SessionId && frozen.Crew == actor.CrewId &&
                            frozen.Vessel == request.Vessel && frozen.Boat == request.Boat &&
                            frozen.Generation == request.Generation;
                    }
                    else
                    {
                        allowed = allowed && logic >= state.NextPrepareMs &&
                            TryCaptureRescueTerms(s, actor, request, logic, out var terms) &&
                            _nativeRescueIntents.TryIssue(actor.PlayerId, request.Epoch, request.Id, terms, logic, out ticket);
                        if (logic >= state.NextPrepareMs) state.NextPrepareMs = logic + 500;
                    }
                    SendNativeRescueReply(s, request, allowed ? NativeRescueResult.Prepared : NativeRescueResult.Refused,
                        allowed ? ticket : Guid.Empty);
                    return true;
                }
                if (Receipts.TryGet(actor.PlayerId, request.Id, utc, out var saved))
                {
                    if (saved.Status == (byte)OperationReceiptStatus.Applied && saved.OperationId != 0 &&
                        saved.OpKind == (ushort)WalOpKind.DurableRescueV1 &&
                        NativeRescueWire.TryResult(saved.ResultPayload, out var currentResult))
                    {
                        bool apply = state.WaitingForShore && state.AppliedOperation == saved.OperationId &&
                            actor.SupportKind == SupportAnchorKind.Shore && actor.SupportPos == currentResult.Pos;
                        SendNativeRescueReply(s, request, NativeRescueResult.Committed, operation: saved.OperationId,
                            result: saved.ResultPayload, wallet: apply ? BuildNativeRescueWallet(s, actor, currentResult) : null);
                    }
                    else SendNativeRescueReply(s, request, NativeRescueResult.Refused);
                    return true;
                }
                if (s.PendingWalletDeltas.Count != 0) EconomyService.DrainWalletDeltas(s, utc);
                if (request.Kind == NativeRescueRequest.Status || state.WaitingForShore || state.HoldingWallet ||
                    s.PendingWalletDeltas.Count != 0 ||
                    !_nativeRescueIntents.TryConsume(actor.PlayerId, request.Epoch, request.Id, logic, out var accepted))
                {
                    SendNativeRescueReply(s, request, NativeRescueResult.Unknown);
                    return true;
                }
                FinishNativeRescue(s, request, accepted, logic, utc);
            }
            return true;
        }

        internal bool ApplyFinalCharacterState(WorldClientSession session, PlayerCharacterStateMsg snapshot, bool departing)
            => TryApplyFinalCharacterState(session, snapshot, departing, out _);

        private bool TryApplyFinalCharacterState(WorldClientSession session, PlayerCharacterStateMsg snapshot,
            bool departing, out EmbeddedOwnerSaveRefusal refusal)
        {
            refusal = EmbeddedOwnerSaveRefusal.CharacterRecovery;
            if (snapshot == null) return false;
            lock (WalTx.SyncRoot)
            {
                var cursor = session.NativeRescue;
                if (cursor != null)
                {
                    if (!TryGetNativeRescueActor(session, snapshot.RecoveryEpoch, out _) ||
                        snapshot.RecoverySession != session.SessionId || snapshot.RecoveryOperation != cursor.AppliedOperation ||
                        cursor.WaitingForShore || cursor.HoldingWallet ||
                        !IsNewRescueSample(snapshot.RecoverySequence, cursor.CharacterSequence)) return false;
                }
                else if (snapshot.RecoveryEpoch != 0) return false;
                if (!ReducePlayerCharacterState(session, snapshot, CurrentLogicMs(),
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ignoreThrottle: true, out refusal,
                    skipReputation: departing, stampedNativeRescue: cursor != null)) return false;
                if (cursor != null) cursor.CharacterSequence = snapshot.RecoverySequence;
                return true;
            }
        }

        private static bool IsNewRescueSample(uint candidate, uint current) =>
            candidate != 0 && (current == 0 || unchecked((int)(candidate - current)) > 0);

        private void SendNativeRescueReply(WorldClientSession s, NativeRescueWire.RequestBody request, NativeRescueResult status,
            Guid ticket = default, ulong operation = 0, byte[] result = null, WalletStateMsg wallet = null)
            => _transport.SendToPeer(s.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                NativeRescueWire.Reply(request.Kind, status, request.Epoch, request.Id, ticket, operation, result, wallet));

        private WalletStateMsg BuildNativeRescueWallet(WorldClientSession s, PlayerRecord actor, NativeRescueWire.ResultBody result)
        {
            if (actor.SupportKind != SupportAnchorKind.Shore || actor.SupportPos != result.Pos) return null;
            int[] visible = Economy.ResolveActiveWallet(actor, out CrewRecord crew);
            bool shared = crew != null;
            int[] affected = shared ? actor.PersonalReserve : visible;
            if (shared != (result.Account == (byte)RescueWalletAccount.PersonalReserve) ||
                visible == null || visible.Length != 4 || affected == null || affected.Length != 4) return null;
            for (int i = 0; i < affected.Length; i++)
                if (affected[i] != result.Balances[i]) return null; // Another policy moved this account: only a fresh bootstrap may project it.
            return new WalletStateMsg { Shared = shared, AckSeq = s.LastWalletDeltaSeq, Currency = (int[])visible.Clone() };
        }

        private bool TryCaptureRescueTerms(WorldClientSession s, PlayerRecord actor, NativeRescueWire.RequestBody request,
            long logic, out NativeRecoveryTerms terms)
        {
            terms = default;
            var state = s.NativeRescue;
            if (!state.HasPose || logic < state.PoseAtMs || logic - state.PoseAtMs > NativePoseFreshnessMs ||
                s.PendingTeleportVesselId != Guid.Empty || s.PendingTeleportGuardUntilMs > logic ||
                !NativeRecoveryCatalog.TryFind(Ports, actor.LastVisitedPort, state.IncidentReal, out var site) ||
                !TryDescribeRescueVessel(s, actor, request.Vessel, request.Boat, request.Generation,
                    state.IncidentReal, out _, out uint bubble, out uint bubbleEpoch, out ScopedLease? lease, out bool canMove))
                return false;
            terms = new NativeRecoveryTerms(s, actor, request, site, state.IncidentReal, bubble, bubbleEpoch, lease, canMove,
                checked(logic + 15000L));
            return true;
        }

        private bool TryDescribeRescueVessel(WorldClientSession session, PlayerRecord actor, Guid vesselId, ushort boat, uint generation,
            Vector3 incident, out VesselRecord vessel, out uint bubbleId, out uint bubbleEpoch, out ScopedLease? transfer, out bool canMove)
        {
            vessel = null; bubbleId = bubbleEpoch = 0; transfer = null; canMove = false;
            if (vesselId == Guid.Empty) return boat == 0 && generation == 0;
            if (!TryResolveDurableRescueVessel(actor,
                new DurableRescueIntent(RecoverVesselRequestMsg.ModePlayerAndVessel, boat, vesselId, generation, 0), out vessel) ||
                (vessel.RealPos - incident).sqrMagnitude > NearVesselMeters * NearVesselMeters ||
                (session.AboardBoatIndex > 0 && session.AboardBoatIndex != boat) || Handovers.HasActiveHandover(boat))
                return false;

            bubbleId = vessel.AssignedBubbleId;
            // Do not relocate hulls in typed fixture worlds until a native rebind is qualified.
            // Recheck this condition after every policy callback, not just at admission.
            if (Database.RequiresNativeLampSockets) return true;
            if (bubbleId == 0)
            {
                // A genuinely parked boat has no separate simulator sending old layout poses.
                canMove = vessel.SimState == VesselSimState.Parked;
                return true;
            }
            if (!Clusterer.CurrentBubbles.TryGetValue(bubbleId, out var bubble)) return false;
            bubbleEpoch = bubble.BubbleEpoch;
            if (RequiresScopedAuthorityV1 && ScopedLeaseStillOwns(vessel, bubble) && _scopedLeases.TryGetValue(boat, out var lease))
            {
                transfer = lease;
                canMove = true;
            }
            // In legacy physics mode an active vessel can continue simulating. Rescue the sailor
            // only; a timer or owning the deck alone cannot revoke stream authority reliably.
            return true;
        }

        private bool RecheckNativeRescue(WorldClientSession s, ulong epoch, NativeRecoveryTerms terms, long logic,
            out PlayerRecord actor, out VesselRecord vessel)
        {
            vessel = null;
            logic = Math.Max(logic, CurrentLogicMs());
            if (!TryGetNativeRescueActor(s, epoch, out actor) || logic >= terms.ExpiresAtMs || s.SessionId != terms.Session || actor.CrewId != terms.Crew ||
                !s.NativeRescue.HasPose || s.NativeRescue.WaitingForShore || s.NativeRescue.HoldingWallet ||
                logic < s.NativeRescue.PoseAtMs || logic - s.NativeRescue.PoseAtMs > NativePoseFreshnessMs ||
                (s.NativeRescue.IncidentReal - terms.Incident).sqrMagnitude > ArrivalMeters * ArrivalMeters ||
                s.PendingTeleportVesselId != Guid.Empty || s.PendingTeleportGuardUntilMs > logic ||
                !NativeRecoveryCatalog.TryFind(Ports, actor.LastVisitedPort, s.NativeRescue.IncidentReal, out var site) ||
                site.Port.PortIndex != terms.Site.Port.PortIndex ||
                NativeRescueEffects.PercentageFor(s.NativeRescue.IncidentReal, site.RealPos) !=
                    NativeRescueEffects.PercentageFor(terms.Incident, terms.Site.RealPos))
                return false;
            return TryDescribeRescueVessel(s, actor, terms.Vessel, terms.Boat, terms.Generation, terms.Incident,
                out vessel, out uint bubble, out uint bubbleEpoch, out ScopedLease? lease, out bool canMove) &&
                bubble == terms.Bubble && bubbleEpoch == terms.BubbleEpoch && Nullable.Equals(lease, terms.Lease) && canMove == terms.CanMoveVessel;
        }

        private void FinishNativeRescue(WorldClientSession s, NativeRescueWire.RequestBody req, NativeRecoveryTerms accepted, long logic, long utc)
        {
            if (!RecheckNativeRescue(s, req.Epoch, accepted, logic, out var actor, out var vessel))
            { SendNativeRescueReply(s, req, NativeRescueResult.Refused); return; }

            var shore = new RecoveryShorePlacement(accepted.Site.Port, accepted.Site.RealPos);
            VesselRecoveryPlan movement = null;
            DurableRescueOutcome outcome = DurableRescueOutcome.ShoreOnly;
            if (vessel != null && accepted.CanMoveVessel)
            {
                if (!CanRunDurableVesselRecovery(s, vessel, accepted.Site.Port) ||
                    !RecheckNativeRescue(s, req.Epoch, accepted, logic, out actor, out vessel))
                { SendNativeRescueReply(s, req, NativeRescueResult.Refused); return; }
                if (FindSessionAboardBoat(vessel.BoatIndex, vessel.VesselId, s.SessionId) != null)
                    outcome = DurableRescueOutcome.ShoreOnlyOccupied;
                else
                {
                    var placement = VesselRecoveryPlanner.PlanAnchorage(Database, accepted.Site.Port, vessel, Ports, VesselCatalog);
                    if (!Economy.TryRunVesselSpawnPlanningHook(ref placement, vessel.PrefabIndex, isStarterSpawn: false, out _) ||
                        !RecheckNativeRescue(s, req.Epoch, accepted, logic, out actor, out vessel) ||
                        FindSessionAboardBoat(vessel.BoatIndex, vessel.VesselId, s.SessionId) != null)
                    { SendNativeRescueReply(s, req, NativeRescueResult.Refused); return; }
                    movement = VesselRecoveryPlanner.PlanMovement(Database, shore, vessel, placement);
                    outcome = DurableRescueOutcome.VesselAndShore;
                }
            }

            OperationReceiptMsg receipt;
            try
            {
                var facts = DurableRescueFacts.CaptureNative(Economy, Database, actor, shore, accepted.Site.Rotation,
                    accepted.Incident, movement, outcome);
                receipt = new RescueWal(WalTx).Commit(actor.PlayerId, req.Id, utc, facts);
            }
            catch (InvalidDataException)
            { SendNativeRescueReply(s, req, NativeRescueResult.Refused); return; }
            catch (WalRecoveryRequiredException)
            { SendNativeRescueReply(s, req, NativeRescueResult.Uncertain); return; }

            // Ingress fences precede post-commit fanout. Old snapshot generations are never
            // admitted again on this socket, even if the client dropped the confirmation.
            var peer = s.NativeRescue;
            peer.AppliedOperation = receipt.OperationId;
            peer.PendingTicket = req.Id;
            peer.WaitingForShore = peer.HoldingWallet = true;
            peer.AcceptedShore = shore.RealPos;
            peer.HasPose = false;
            try
            {
                ApplyPlayerShoreRecovery(s, shore, logic);
                // Old timed guards cannot override the proof of entering the exact new shore frame.
                s.PendingTeleportGuardUntilMs = 0L;
                if (movement != null)
                {
                    InvalidateRecoveredVesselRuntime(vessel, logic);
                    ForgetScopedLease(vessel.BoatIndex);
                }
            }
            catch (Exception ex) { EmitLog("[Rescue] Committed operation " + receipt.OperationId + " needs projection recovery: " + ex.Message); }
            var rebase = TryGetNativeRescueActor(s, req.Epoch, out var currentActor) &&
                NativeRescueWire.TryResult(receipt.ResultPayload, out var result) ? BuildNativeRescueWallet(s, currentActor, result) : null;
            SendNativeRescueReply(s, req, NativeRescueResult.Committed, operation: receipt.OperationId,
                result: receipt.ResultPayload, wallet: rebase);
            try
            {
                // Let the recovering client detach and apply the personal receipt first.
                // Its hull notification is queued on the same ordered lane; observers see
                // the ordinary hull projection without receiving anyone's private receipt.
                if (movement != null) PublishDurableVesselRecovery(vessel, shore.PortIndex, actorOnMarket: s.SessionId);
                StepClustering(logic, forceRun: true);
                BroadcastCrewRosterToAllPlaying();
            }
            catch (Exception ex) { EmitLog("[Rescue] Committed operation " + receipt.OperationId + " needs replica recovery: " + ex.Message); }
        }

        private bool TryObserveNativeRescuePose(WorldClientSession s, PlayerStateMsg state, Vector3 acceptedReal, long logic)
        {
            var peer = s.NativeRescue;
            if (peer == null) return true;
            if (peer.PendingPoseSequence == 0) return false;
            if (peer.WaitingForShore)
            {
                if (state.Frame != CoordFrame.World || (acceptedReal - peer.AcceptedShore).sqrMagnitude > ArrivalMeters * ArrivalMeters)
                    return false;
                peer.WaitingForShore = false;
            }
            else
            {
                // Derive incident evidence from accepted server routing. Require continuity with
                // the admitted spawn/last sample, rather than trusting a fresh arbitrary port hint.
                long dt = peer.HasPose ? Math.Max(0L, logic - peer.PoseAtMs) : 0L;
                float allowed = 40f + Math.Min(200f, dt * 0.06f);
                if ((acceptedReal - s.Routing.RealPos).sqrMagnitude > allowed * allowed)
                    return false;
            }
            peer.PoseSequence = peer.PendingPoseSequence;
            peer.HasPose = true;
            peer.PoseAtMs = logic;
            peer.IncidentReal = acceptedReal;
            if (Database.Players.TryGetValue(s.PlayerId, out var actor) &&
                NativeRecoveryCatalog.TryFind(Ports, -1, acceptedReal, out var nearby) &&
                (nearby.RealPos - acceptedReal).sqrMagnitude <= NativeRecoveryCatalog.VisitRadiusMeters * NativeRecoveryCatalog.VisitRadiusMeters)
            {
                short port = (short)nearby.Port.PortIndex;
                if (peer.VisitCandidate == port && logic - peer.VisitAtMs <= NativePoseFreshnessMs)
                    actor.LastVisitedPort = port; // independently witnessed twice, persisted in the existing player record.
                peer.VisitCandidate = port;
                peer.VisitAtMs = logic;
            }
            else peer.VisitCandidate = -1;
            return true;
        }
    }
}
