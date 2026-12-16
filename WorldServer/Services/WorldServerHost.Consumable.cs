using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private static bool UsesConsumableCatalog(WorldClientSession session) =>
            session?.ModApis != null && Array.Exists(session.ModApis, ModConsumable.IsCompatible);

        private void HandleConsumableRequest(WorldClientSession sender, ModConsumable.Request request)
        {
            if (sender == null || sender.Stage != PeerJoinStage.Playing || request == null ||
                !UsesConsumableCatalog(sender)) return;
            bool applied = false;
            ModConsumable.Reply result;
            if (IsPaused || !Clusterer.CurrentBubbles.TryGetValue(sender.Routing.BubbleId, out ActiveBubble bubble) ||
                !bubble.MemberNetIds.Contains(sender.NetId) || !Array.Exists(ModCompat.GetPinnedModApisSnapshot(), ModConsumable.IsCompatible))
                result = new ModConsumable.Reply { Id = request.Id, Reason = "World or item catalog is not ready." };
            else if (request.Op == 2 && Database.Items.TryGetValue(request.SourceId, out var item) &&
                !IsItemInBubbleScope(item, bubble))
                result = new ModConsumable.Reply { Id = request.Id, Reason = "The box is outside your area." };
            else
                result = Economy.TransactConsumable(sender.PlayerId, sender.Routing.RealPos, request,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out applied);

            // Never project a grant from a relayed client packet. Only this host sends
            // server-authored replies after a successful durable transaction.
            _transport.SendToPeer(sender.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new ModPacketReliableMsg { RoutingTarget = ModRoutingTarget.ToSpecificPlayer, PeerNetId = 1u,
                    ModId = ModConsumable.ModId, MessageId = ModConsumable.ResponseId,
                    Payload = ModConsumable.Encode(result) });
            if (!applied || !result.Success) return;

            if (request.Op == 1) BroadcastWalletStateToCrew(sender.PlayerId);
            ItemRecord grant = result.GrantedId != 0 ? Database.Items[result.GrantedId] : null;
            SpawnObjectMsg spawn = null;
            INetMessage sourceChange = null;
            if (grant != null)
            {
                spawn = BuildDirectItemSpawnMsg(grant, null);
                spawn.AuthorRequester = spawn.HolderNetId = sender.NetId;
                spawn.Tick = Database.ServerTick;
                _transport.SendToPeer(sender.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                    BuildOwnershipMessage(grant));
            }
            if (request.Op == 1)
            {
                ModConsumable.TryGetShelfPosition(request, out var shelf);
                sourceChange = new ShopTakenMsg { PrefabIndex = request.PrefabIndex, Pos = shelf, RemainingMs = ModConsumable.RestockMs };
            }
            else if (request.Op == 2)
            {
                var box = Database.Items[request.SourceId];
                // Keep deck-local coordinates so a recipient missing the original
                // baseline restores it on the moving vessel, not in world space.
                VesselRecord vessel = null;
                if (box.Placement == ItemPlacementKind.VesselDeck)
                    Database.Vessels.TryGetValue(box.VesselId, out vessel);
                var snapshot = BuildDirectItemSpawnMsg(box, vessel);
                snapshot.AuthorRequester = sender.NetId;
                snapshot.Tick = Database.ServerTick;
                sourceChange = snapshot;
                SendItemMessageToPeer(sender, snapshot, null);
            }
            else
                sourceChange = new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)request.SourceId };

            foreach (var other in new List<WorldClientSession>(_sessionsById.Values))
            {
                if (other.SessionId == sender.SessionId || !UsesConsumableCatalog(other) ||
                    other.Routing.BubbleId != sender.Routing.BubbleId) continue;
                SendItemMessageToPeer(other, sourceChange, null);
                if (spawn != null) SendItemMessageToPeer(other, spawn, BuildOwnershipMessage(grant));
            }
        }

        // Restock expiry is persisted atomically with the purchase, not the volatile
        // live-shop cache. Never trust a stale shelf that appeared after reconnect.
        private void ReplayConsumableShelves(WorldClientSession session)
        {
            if (!UsesConsumableCatalog(session)) return;
            foreach (var shelf in Economy.PendingConsumableShelves(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                if ((shelf.Pos - session.Routing.RealPos).sqrMagnitude <= 3000f * 3000f)
                    SendItemMessageToPeer(session, shelf, null);
        }
    }
}
