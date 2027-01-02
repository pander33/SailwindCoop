using System;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private bool BlocksLegacyManagedCarrier(ItemRecord item, int proposedCarrier = -1) =>
            _carrierFeeCatalog != null && (_carrierFeeCatalog.ContainsCarrier(proposedCarrier) ||
                _carrierFeeCatalog.ContainsCarrier(CargoCarrierIndex(item)));

        private bool IsManagedCarrierItem(int instanceId) =>
            instanceId > 0 && Database.Items.TryGetValue((uint)instanceId, out var item) && BlocksLegacyManagedCarrier(item);

        private bool BlocksLegacyManagedOperation(ItemOperationBody operation)
        {
            if (_carrierFeeCatalog == null) return false;
            foreach (var id in operation.Consumed) if (IsManagedCarrierItem(id)) return true;
            foreach (var state in operation.Changed)
                if (IsManagedCarrierItem(state.InstanceId) || BlocksLegacyManagedCarrier(null, state.CargoPort)) return true;
            foreach (var created in operation.Created)
                if (IsManagedCarrierItem(created.State.InstanceId) || BlocksLegacyManagedCarrier(null, created.State.CargoPort)) return true;
            if (operation is ItemOperationRequestMsg request)
                foreach (var change in request.Changes)
                    if (IsManagedCarrierItem(change.Values.InstanceId) ||
                        (change.Has(ItemOperationFields.Cargo) && BlocksLegacyManagedCarrier(null, change.Values.CargoPort))) return true;
            return false;
        }

        internal void ManagedCarrierPacket(in PacketDispatchContext context)
        {
            var sender = context.Session;
            if (sender == null || sender.Stage != PeerJoinStage.Playing || sender.PlayerId == Guid.Empty ||
                context.Method != DeliveryMethod.ReliableOrdered)
                return;
            var catalog = sender.SupportsAuthoritativeCargoCarrierFees ? _carrierFeeCatalog : null;
            if (catalog == null) return;
            bool IsAuthorizedItem(ItemRecord item) =>
                Clusterer.CurrentBubbles.TryGetValue(sender.Routing.BubbleId, out var bubble) &&
                bubble.MemberNetIds.Contains(sender.NetId) && IsItemInBubbleScope(item, bubble) &&
                ModCompat?.IsLoanLocked(item.ItemId) != true;
            switch (context.Message)
            {
                case CarrierQuoteRequestMsg request:
                    SendCargoReply(sender, Economy.QuoteManagedCarrier(IsPaused ? null : catalog, sender.PlayerId,
                        sender.SessionId, sender.Routing.RealPos, request, context.WallNowMs, IsAuthorizedItem));
                    break;
                case CarrierCommitMsg commit:
                {
                    var receipt = Economy.CommitManagedCarrier(IsPaused ? null : catalog, sender.PlayerId, sender.SessionId,
                        sender.Routing.RealPos, commit, context.WallNowMs, IsAuthorizedItem, out bool applied);
                    if (applied) BroadcastWalletStateToCrew(sender.PlayerId);
                    if (receipt.Code == CargoTxCode.Ok) PublishManagedCarrierPlacement(receipt, sender, applied);
                    SendCargoReply(sender, receipt);
                    break;
                }
                case CarrierStatusMsg status:
                {
                    var receipt = Economy.ManagedCarrierStatus(sender.PlayerId, status.WorldEpoch, status.RequestId, context.WallNowMs);
                    if (receipt.Code == CargoTxCode.Ok) PublishManagedCarrierPlacement(receipt, sender, broadcast: false);
                    SendCargoReply(sender, receipt);
                    break;
                }
            }
        }

        private void PublishManagedCarrierPlacement(CarrierReceiptMsg receipt, WorldClientSession actor, bool broadcast)
        {
            if (receipt.WorldEpoch != Database.WorldEpoch || !Database.Items.TryGetValue(receipt.ItemId, out var item) ||
                item.ItemRevision != receipt.ItemRevision ||
                (item.CargoStorageStayRevision != 0 && item.CargoStorageStayRevision != item.ItemRevision)) return;
            int carrier = CargoCarrierIndex(item);
            bool hand = item.Placement == ItemPlacementKind.PlayerHand && item.HolderPlayerId == actor.PlayerId;
            if (!hand && !_carrierFeeCatalog.ContainsCarrier(carrier)) return;
            // Do not resurrect old placement on status/reconnect. Archived success
            // can still be returned with no new projection after another move.
            if (!Clusterer.CurrentBubbles.TryGetValue(actor.Routing.BubbleId, out var bubble) || !IsItemInBubbleScope(item, bubble)) return;
            var spawn = BuildDirectItemSpawnMsg(item, null);
            spawn.Tick = ClockMs;
            spawn.CargoPort = carrier;
            spawn.HolderNetId = hand ? actor.NetId : 0;
            var placement = new CarrierPlacementMsg { WorldEpoch = Database.WorldEpoch, ActorNetId = actor.NetId, Item = spawn };
            var age = new CargoStorageAgeMsg { Rows = new[] { CargoAgeRow(item, carrier) } };
            void Send(WorldClientSession peer)
            {
                if (!peer.SupportsAuthoritativeCargoCarrierFees) return;
                SendItemMessageToPeer(peer, placement, BuildOwnershipMessage(item));
                SendCargoAge(peer, age);
            }

            Send(actor);
            if (broadcast)
            {
                var removal = !hand ? new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = spawn.InstanceId } : null;
                Replication.SendWithinHorizontalRadius(item.LocalPos, ScopedReplicationService.DefaultShoreItemRadiusMeters,
                    peer =>
                    {
                        if (ReferenceEquals(peer, actor)) return;
                        if (hand || CargoCarrierOwnership.IsVisibleTo(item, peer.PlayerId))
                            Send(peer);
                        else if (removal != null)
                            SendItemMessageToPeer(peer, removal, null);
                    }, includeJoiningPeers: true);
            }
        }
    }
}
