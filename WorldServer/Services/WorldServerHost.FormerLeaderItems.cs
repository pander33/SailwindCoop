using System.Collections.Generic;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // A leader keeps creating items until it learns that the bubble has a new leader, and it never sends
        // them again. For a short time after the change the server accepts its new items, each id once.
        private const long FormerLeaderGraceMs = 10000;
        // An unanswered handover is retried, so a frozen deck can outlast the grace time.
        private const long FormerLeaderDeckWaitMs = 60000;
        private const int MaxFormerLeaderSpawns = 256;

        private struct FormerLeaderSpawn
        {
            public WorldClientSession Creator;
            public SpawnObjectMsg Item;
            public long DeadlineMs;
        }

        private readonly List<FormerLeaderSpawn> _formerLeaderSpawns = new List<FormerLeaderSpawn>();

        /// <summary>True when the packet belongs to the change of leader and needs no other handling.</summary>
        private bool TryReceiveFormerLeaderSpawn(WorldClientSession session, System.ArraySegment<byte> payload)
        {
            long nowMs = CurrentLogicMs();
            if (session.LostLeaderAtMs == 0 || nowMs - session.LostLeaderAtMs > FormerLeaderGraceMs ||
                session.Stage != PeerJoinStage.Playing || session.Routing.IsBubbleLeader) return false;
            var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
            if (!(Protocol.ReadBody(MsgType.SpawnObject, reader) is SpawnObjectMsg item) || item.IsSnapshot ||
                item.Kind != (byte)NetObjKind.Item || item.InstanceId <= 0) return false;

            var late = new FormerLeaderSpawn { Creator = session, Item = item, DeadlineMs = nowMs + FormerLeaderDeckWaitMs };
            // Keep the order in which the creator sent them.
            if ((_formerLeaderSpawns.Count > 0 || !TryApplyFormerLeaderSpawn(late)) &&
                _formerLeaderSpawns.Count < MaxFormerLeaderSpawns)
                _formerLeaderSpawns.Add(late);
            return true;
        }

        /// <summary>The creator removed an item that still waits here: it must not appear afterwards.</summary>
        private void ForgetRemovedFormerLeaderSpawn(WorldClientSession session, MsgType type, System.ArraySegment<byte> payload)
        {
            var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
            INetMessage message = Protocol.ReadBody(type, reader);
            int id = message is ItemRequestMsg request && request.Action == ItemAction.Consume ? request.InstanceId
                : message is DespawnObjectMsg despawn && despawn.Kind == (byte)NetObjKind.Item ? despawn.InstanceId : 0;
            if (id > 0) _formerLeaderSpawns.RemoveAll(late => ReferenceEquals(late.Creator, session) && late.Item.InstanceId == id);
        }

        private void FlushFormerLeaderSpawns(long nowMs)
        {
            for (int i = 0; i < _formerLeaderSpawns.Count; i++)
            {
                var late = _formerLeaderSpawns[i];
                if (!TryApplyFormerLeaderSpawn(late) && nowMs < late.DeadlineMs) continue;
                _formerLeaderSpawns.RemoveAt(i--);
            }
        }

        /// <summary>False while the item has to wait for its crate or for its deck to finish changing hands.</summary>
        private bool TryApplyFormerLeaderSpawn(FormerLeaderSpawn late)
        {
            var creator = late.Creator;
            var item = late.Item;
            uint id = (uint)item.InstanceId;
            if (Database.Items.ContainsKey(id) ||
                !Clusterer.CurrentBubbles.TryGetValue(creator.Routing.BubbleId, out ActiveBubble bubble)) return true;

            // The player it was made for leads now and publishes the original: only this copy has to go.
            if (item.AuthorRequester != 0 && item.AuthorRequester != creator.NetId && item.AuthorRequester == bubble.LeaderNetId)
            {
                TakeBackFormerLeaderItem(creator, item);
                return true;
            }
            if (IsDeckAuthorityPending(item.Frame == CoordFrame.Boat ? item.BoatIndex : (ushort)0, id,
                (uint)System.Math.Max(0, item.CrateId)) ||
                item.CrateId > 0 && !Database.Items.ContainsKey((uint)item.CrateId)) return false;
            if (!HandleBubbleLeaderSpawnObject(bubble, creator, item, System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) ||
                !Database.Items.TryGetValue(id, out ItemRecord row))
            {
                // A crate the mission does not count could never be handed in.
                if (item.FreightId != System.Guid.Empty) TakeBackFormerLeaderItem(creator, item);
                return true;
            }
            item.FreightId = System.Guid.Empty; // the mission tag is private to its creator

            foreach (uint netId in bubble.MemberNetIds)
            {
                if (netId == creator.NetId || netId == bubble.LeaderNetId ||
                    !_sessionsByNetId.TryGetValue(netId, out WorldClientSession peer)) continue;
                SendItemMessageToPeer(peer, item, null);
            }
            if (bubble.LeaderNetId != creator.NetId && _sessionsByNetId.TryGetValue(bubble.LeaderNetId, out WorldClientSession leader))
                SendFormerLeaderItem(leader, bubble, row);
            // An F8 debug item made after the demotion looks the same, and its author waits for this answer.
            if (IsOperatorDebugSession(creator)) SendFormerLeaderItem(creator, bubble, row);
            return true;
        }

        private void TakeBackFormerLeaderItem(WorldClientSession creator, SpawnObjectMsg item) =>
            SendItemMessageToPeer(creator, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = item.InstanceId }, null);

        /// <summary>A leader ignores another player's ordinary spawn, so it gets the server's own forms.</summary>
        private void SendFormerLeaderItem(WorldClientSession peer, ActiveBubble bubble, ItemRecord row)
        {
            if (row.Placement == ItemPlacementKind.PlayerBelt) return;
            if (row.Placement == ItemPlacementKind.PlayerHand)
            {
                foreach (WorldClientSession holder in _sessionsByNetId.Values)
                    if (holder.PlayerId == row.HolderPlayerId && holder != peer && holder.PublicHands != null)
                        foreach (var hand in holder.PublicHands)
                            if ((uint)hand.State.InstanceId == row.ItemId &&
                                TryBuildPublicHandSnapshot(bubble, holder, hand, out var held, out var owner))
                                SendItemMessageToPeer(peer, held, owner);
                return;
            }
            VesselRecord vessel = null;
            if (row.VesselId != System.Guid.Empty) Database.Vessels.TryGetValue(row.VesselId, out vessel);
            SpawnObjectMsg direct = BuildDirectItemSpawnMsg(row, vessel);
            direct.Tick = Database.ServerTick;
            SendItemMessageToPeer(peer, direct, BuildOwnershipMessage(row));
        }
    }
}
