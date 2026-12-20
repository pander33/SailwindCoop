using System;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private AtomicMissionHandInClient _stagedLeaderFreightPickup;
        private ScopedJoinKey _stagedFreightJoin;
        private uint _stagedFreightBubble, _stagedFreightEpoch;
        private Guid _stagedFreightCookie;

        // Isolated client harness boundary only. No ordinary session constructs
        // or attaches this controller. Rebinding requires its fresh server cookie.
        internal bool TryAttachStagedLeaderFreightPickup(AtomicMissionHandInClient client)
        {
            Guid cookie = CurrentStagedFreightPickupCookie(client);
            if (cookie == Guid.Empty) return false;
            _stagedLeaderFreightPickup = client;
            _stagedFreightJoin = _scopedJoin;
            _stagedFreightBubble = _authority.ActiveBubbleId;
            _stagedFreightEpoch = _authority.ActiveBubbleEpoch;
            _stagedFreightCookie = cookie;
            return true;
        }

        internal bool CanCaptureStagedLeaderFreightPickup =>
            _stagedLeaderFreightPickup != null && _stagedFreightJoin.Equals(_scopedJoin) &&
            _stagedFreightBubble == _authority.ActiveBubbleId && _stagedFreightEpoch == _authority.ActiveBubbleEpoch &&
            CurrentStagedFreightPickupCookie(_stagedLeaderFreightPickup) == _stagedFreightCookie;

        private Guid CurrentStagedFreightPickupCookie(AtomicMissionHandInClient client) =>
            client != null && State == DedicatedClientState.Playing && IsConnected && _joinCommitted && _scopedLiveReceived &&
            SupportsScopedAuthorityV1 && SupportsBoundMissionCargo && SupportsReleasedMissionDelivery &&
            _scopedJoin.IsValid && _authority.HasBubbleAssignment && _authority.IsBubbleLeader &&
            _authority.ActiveBubbleId != 0 && _authority.ActiveBubbleEpoch != 0 && AssignedNetId != 0 &&
            Guid.TryParse(WorldId, out var world)
                ? client.OwnFreightPickupCookie(world, WorldEpoch, PlayerId, _scopedJoin.Run) : Guid.Empty;

        private void ResetStagedLeaderFreightPickup()
        {
            _stagedLeaderFreightPickup = null;
            _stagedFreightJoin = default;
            _stagedFreightBubble = _stagedFreightEpoch = 0;
            _stagedFreightCookie = Guid.Empty;
        }

        internal bool TrySendStagedLeaderFreightPickup(ItemStateMsg state, int item, int prefab)
        {
            if (!CanCaptureStagedLeaderFreightPickup || state == null ||
                !AtomicMissionHandInClient.MatchesOwnFreightPickupIdentity(item, prefab, AssignedNetId,
                    state.InstanceId, state.PrefabIndex, state.HolderNetId) || state.Revision == 0 ||
                !state.Sold || state.Attached || state.Nailed || state.InventorySlot >= 0 || state.CrateId != 0 || state.CargoPort >= 0 ||
                !CanSendScopedMessage(state) || ItemSync.Instance?.BlockHandoverItemMessage(state) == true ||
                ScopedItemStreams.IsStream(state.Type) || PeerExt.ChannelFor(state.Type) != PeerExt.InteractiveChannel)
                return false;
            return SendStagedLeaderProof(AtomicLeaderMissionProofWire.Phase.Hand, state.Revision, state, out _);
        }

        internal bool TrySendStagedLeaderFreightRelease(ItemStateMsg state, out Guid route)
        {
            route = Guid.Empty;
            return state != null && state.Sold && state.Frame == CoordFrame.World && state.HolderNetId == 0 &&
                !state.Attached && !state.Nailed && state.InventorySlot < 0 && state.CrateId == 0 && state.CargoPort < 0 &&
                ItemSync.Instance?.BlockHandoverItemMessage(state) != true &&
                SendStagedLeaderProof(AtomicLeaderMissionProofWire.Phase.Loose, state.Revision, state, out route);
        }

        internal bool TrySendStagedLeaderFreightPort(MissionDeliverMsg message, Guid route, uint releaseRevision) =>
            route != Guid.Empty && route == _stagedFreightCookie && message != null && message.PrepareOnly &&
            message.PortIndex == AtomicBoundMissionPresentation.DestinationPort &&
            SendStagedLeaderProof(AtomicLeaderMissionProofWire.Phase.Port, releaseRevision, message, out _);

        private bool SendStagedLeaderProof(AtomicLeaderMissionProofWire.Phase phase, uint revision, INetMessage native, out Guid route)
        {
            route = Guid.Empty;
            if (!CanCaptureStagedLeaderFreightPickup || !CanSendScopedMessage(native)) return false;
            var bound = _stagedFreightCookie;
            var packet = AtomicLeaderMissionProofWire.Pack(new AtomicLeaderMissionProofWire.Stamp(bound, phase, revision), native);
            if (packet == null || !CanSendScopedMessage(packet)) return false;
            // Deliberately one ordered lane for current authority's real native
            // hand/free/port facts. Passive raw state still projects normally.
            PeerExt.Send(_serverPeer, packet, DeliveryMethod.ReliableOrdered);
            route = bound;
            return true;
        }
    }
}
