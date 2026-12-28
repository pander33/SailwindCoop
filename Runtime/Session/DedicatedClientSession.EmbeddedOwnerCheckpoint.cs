using System;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private readonly struct EmbeddedPendingMutation
        {
            internal readonly Guid Id;
            internal readonly NetPeer Peer;
            internal readonly long Ticket;
            internal readonly ulong Session, Epoch;

            internal EmbeddedPendingMutation(Guid id, NetPeer peer, long ticket, ulong session, ulong epoch)
            { Id = id; Peer = peer; Ticket = ticket; Session = session; Epoch = epoch; }
        }

        private EmbeddedPendingMutation _embeddedShelfMutation, _embeddedHandMutation;

        // A successful send only queues a mutation. A loaded journal ticket or
        // read-only status request is not work submitted by this connection.
        private void ObserveEmbeddedMutationQueued(ref EmbeddedPendingMutation pending, Guid id)
        {
            if (id != Guid.Empty && HasPublishedWorldSession && IsConnected)
                pending = new EmbeddedPendingMutation(id, _serverPeer, JoinTicket, SessionId, WorldEpoch);
        }

        private void ObserveEmbeddedMutationSettled(ref EmbeddedPendingMutation pending, Guid id)
        {
            if (pending.Id == id && IsCurrentEmbeddedMutation(pending)) pending = default;
        }

        private bool IsCurrentEmbeddedMutation(EmbeddedPendingMutation pending) =>
            pending.Id != Guid.Empty && IsConnected && ReferenceEquals(pending.Peer, _serverPeer) &&
            pending.Ticket == JoinTicket && pending.Session == SessionId && pending.Epoch == WorldEpoch;

        private bool HasUnsettledEmbeddedOwnerMutation =>
            IsCurrentEmbeddedMutation(_embeddedShelfMutation) || IsCurrentEmbeddedMutation(_embeddedHandMutation) ||
            RequiresNativeOnsen && _pendingNativeOnsen.Id != Guid.Empty && _pendingNativeOnsen.Epoch == WorldEpoch;

        // This is a capture, not a send. Both Embedded callers present this exact pair
        // once to the authenticated WorldServer session. Normal Dedicated traffic is unchanged.
        internal bool TryCaptureEmbeddedOwnerCheckpoint(out BubbleCheckpointMsg vessels, out PlayerCharacterStateMsg character,
            out EmbeddedWallDeckRetention[] retainedWalls,out EmbeddedFreeFlightPose flightPose)
        {
            flightPose=null;
            vessels = null;
            character = null;
            retainedWalls = null;
            var peer = _serverPeer;
            long ticket = JoinTicket;
            var scope = _scopedJoin;
            string world = WorldId;
            Guid player = PlayerId;
            uint bubble = _authority.ActiveBubbleId, epoch = _authority.ActiveBubbleEpoch;
            ulong rescued = _appliedNativeRescueOperation, consumed = _consumeOperation, dose = _mushroomOperation;

            bool Current() => !_disposed && !_stopping && ticket > 0 && IsPublishedJoin(ticket) && ReferenceEquals(peer, _serverPeer) &&
                player != Guid.Empty && player == PlayerId && !string.IsNullOrEmpty(world) && world == WorldId &&
                SupportsScopedAuthorityV1 && scope.Equals(_scopedJoin) && MatchesScopedSession(scope) &&
                _authority.HasBubbleAssignment && bubble == _authority.ActiveBubbleId && epoch == _authority.ActiveBubbleEpoch &&
                rescued == _appliedNativeRescueOperation && consumed == _consumeOperation && dose == _mushroomOperation;

            if (!Current() || Bubbles == null || !CanCaptureEmbeddedOwnerCharacter()||
                CoopBehaviour.Instance?.PrepareAdminFreeBodySave()==false) return false;
            var checkpoint = Bubbles.CaptureEmbeddedOwnerCheckpoint(_clock?.ServerTick ?? ServerTick, out var walls);
            if (!Current() || !Bubbles.HasCompleteOwnerCheckpoint(checkpoint) ||
                (checkpoint != null && !TryStampCurrentCheckpoint(checkpoint)) || !CanCaptureEmbeddedOwnerCharacter())
                return false;

            // CaptureCharacterState writes the negotiated consumption stamp exactly once.
            // Terminal sampling retains the last witnessed mushroom zero, not a guessed dose.
            var sample = CaptureCharacterState(force: true, departing: true);
            if (sample == null || !Current() || !CanCaptureEmbeddedOwnerCharacter()) return false;
            if (SupportsNativeRescueV2) StampNativeRescueCharacter(sample);
            if(CoopBehaviour.Instance?.NeedsAdminFlightOwnerPose(this)==true)
            {
                if(!CoopBehaviour.Instance.Players.TryCaptureOwnerFlightPose(out var actual)||!Current())return false;
                uint nativeSequence=0;ulong nativeOperation=0;
                if(SupportsNativeRescueV2)
                {
                    if(!NativeRescueCanProject||_nativeRecoveryHeld)return false;
                    nativeSequence=NextNativeRescueSequence(ref _nativePoseSequence);
                    nativeOperation=_appliedNativeRescueOperation;
                }
                flightPose=new EmbeddedFreeFlightPose(actual,nativeSequence,nativeOperation);
            }
            vessels = checkpoint;
            character = sample;
            retainedWalls = walls;
            return true;
        }

        // Do not save speculative survival state or drop frames queued by vanilla input.
        // This only gates a confirmable Embedded save; recovery/forced teardown stays independent.
        private bool CanCaptureEmbeddedOwnerCharacter() =>
            GameState.playing && !GameState.currentlyLoading && !GameState.recovering && !_nativeRecoveryHeld && !AdminTeleportInFlight &&
            _awaitConsume.Id == Guid.Empty && !_soupFrames.HasFrames && _pendingMushroomOperation == 0 &&
            (_mushroomOperation == 0 || PlayerTobacco.instance != null) && !HasUnsettledEmbeddedOwnerMutation;
    }
}
