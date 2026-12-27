using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;
using Wire = SailwindCoop.Net.SwapLureWire;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        // Internal smoke fixtures may exercise the unopened route; no public config or capability bypass.
        internal bool SwapLureNativeReady = Wire.NativeProjectionQualified;
    }
    public sealed partial class WorldServerHost
    {
        private sealed class LureScalarFence
        {
            internal uint Slot, Bubble, Epoch, Leader, Observed;
        }
        private readonly Dictionary<uint,LureScalarFence> _lureScalarFences=new Dictionary<uint,LureScalarFence>();
        private LureScalarFence ScalarFenceFor(ItemRecord rod, ActiveBubble bubble, Wire.Projection projection)
        {
            if(!_lureScalarFences.TryGetValue(rod.ItemId,out var state)||state.Slot!=projection.SlotRevision||state.Bubble!=bubble.BubbleId||state.Epoch!=bubble.BubbleEpoch||state.Leader!=bubble.LeaderNetId)
            {
                state=new LureScalarFence{Slot=projection.SlotRevision,Bubble=bubble.BubbleId,Epoch=bubble.BubbleEpoch,Leader=bubble.LeaderNetId};
                _lureScalarFences[rod.ItemId]=state;
            }
            return state;
        }
        // A higher ordinary pose revision alone cannot prove the leader has seen the new lure.
        // Keep canonical scalar values until that exact current leader acknowledges the slot.
        // Delayed pre-ack poses at or below its observed floor cannot undo the replacement.
        internal void PreserveSwapLureScalars(ItemRecord rod,ActiveBubble bubble,uint incomingRevision,ref float amount,ref float health)
        {
            if(rod==null||rod.PrefabIndex!=Wire.RodPrefab||ModCompat?.SwapLureNativeReady!=true)return;
            var p=new SwapLureWal(WalTx).GetProjection(rod.ItemId);if(!p.Valid)return;
            // Pure read: final drain preflight must not alter any authority fence.
            if(bubble==null||!_lureScalarFences.TryGetValue(rod.ItemId,out var state)||state.Slot!=p.SlotRevision||
                state.Bubble!=bubble.BubbleId||state.Epoch!=bubble.BubbleEpoch||state.Leader!=bubble.LeaderNetId||
                state.Observed==0||incomingRevision<=state.Observed){amount=rod.Amount;health=rod.Health;}
        }
        private void AcknowledgeLureProjection(WorldClientSession session,ActiveBubble bubble,byte[] payload,SwapLureWal wal)
        {
            if(session.NetId!=bubble.LeaderNetId)return;
            uint id=BitConverter.ToUInt32(payload,0),slot=BitConverter.ToUInt32(payload,4),observed=BitConverter.ToUInt32(payload,8);
            if(!Database.Items.TryGetValue(id,out var rod)||!IsItemInBubbleScope(rod,bubble))return;
            var p=wal.GetProjection(id);if(!p.Valid||slot!=p.SlotRevision)return;
            var fence=ScalarFenceFor(rod,bubble,p);if(fence.Observed!=0)return; // retries do not move the ordinary scalar floor
            if(observed<p.RodRevision||observed==uint.MaxValue){SendSwapLure(session,Wire.ProjectionId,p.Encode());return;}
            // The current leader already owns ordinary item revision sequencing. Use its exact
            // non-overflowing observed high water, rather than a guessed drift limit that can deadlock.
            fence.Observed=observed;
        }
        private bool SupportsSwapLure(WorldClientSession session) => ModCompat?.SwapLureNativeReady == true && session?.Stage == PeerJoinStage.Playing && session.SupportsNativeConsumption &&
            Array.Exists(session.EffectiveModApis ?? Array.Empty<NegotiatedModApiEntry>(), e => e != null && e.ModId == Wire.ModId && (e.NegotiatedFlags & Wire.Flag) != 0);
        private void SendSwapLure(WorldClientSession session, ushort opcode, byte[] payload) =>
            _transport.SendToPeer(session.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                new ModPacketReliableMsg {RoutingTarget=ModRoutingTarget.ToSpecificPlayer,PeerNetId=1,ModId=Wire.ModId,MessageId=opcode,BubbleEpoch=session.Routing.BubbleEpoch,Payload=Wire.WrapIngress(session.Routing.BubbleId,session.Routing.BubbleEpoch,payload)});
        private void HandleSwapLurePacket(WorldClientSession session, ModPacketReliableMsg msg)
        {
            if(!SupportsSwapLure(session)||!Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId,out var bubble)) return;
            int bytes=msg.MessageId==Wire.QueryId?4:msg.MessageId==Wire.ProjectionAckId?12:44;
            if(!Wire.TryUnwrapIngress(msg.Payload,bubble.BubbleId,bubble.BubbleEpoch,bytes,out var ingress))return;
            var wal=new SwapLureWal(WalTx,Checkpoints.FenceOptionalFeature);
            if(msg.MessageId==Wire.ProjectionAckId){AcknowledgeLureProjection(session,bubble,ingress,wal);return;}
            if(msg.MessageId==Wire.QueryId)
            {
                uint id=BitConverter.ToUInt32(ingress,0);
                if(Database.Items.TryGetValue(id,out var rod)&&IsItemInBubbleScope(rod,bubble))
                {var p=wal.GetProjection(id);if(p.Valid)SendSwapLure(session,Wire.ProjectionId,p.Encode());}
                return;
            }
            if(!Wire.TryRead(ingress,out Wire.Request q))return;
            bool AuthorizeRod(ItemRecord item)
            {
                if(msg.MessageId==Wire.StatusId||IsPaused||IsDraining||session.PendingTeleportVesselId!=Guid.Empty||session.PendingTeleportGuardUntilMs>CurrentLogicMs()||
                    !Database.Players.TryGetValue(session.PlayerId,out var player)||!Economy.CanUse(player,item)||!IsItemInBubbleScope(item,bubble)||
                    !Database.Items.TryGetValue(q.Incoming,out var incoming)||incoming.UnpaidPurchase||item.UnpaidPurchase||Economy.IsBoundFreightItem(incoming)||IsManagedCarrierItem((int)q.Incoming)||
                    IsDeckAuthorityPending(itemId:item.ItemId)||IsDeckAuthorityPending(itemId:q.Incoming)||BlocksNativeLampPlacement(item.ItemId)||
                    BlocksNativeLampPlacement(q.Incoming)||IsManagedCarrierItem((int)item.ItemId)||Economy.IsBoundFreightItem(item)||
                    !TryMissionCargoWorldPos(item,out Vector3 pos)||(pos-session.Routing.RealPos).sqrMagnitude>16f) return false;
                // The exact placed rod is under the elected scope authority. Do not authorize a remote
                // peer's raycast alone and never cross a handover in flight.

                if(item.VesselId!=Guid.Empty&&Database.Vessels.TryGetValue(item.VesselId,out var vessel)&&Handovers.HasActiveHandover(vessel.BoatIndex))return false;
                // Prior clients can join the same world but must not be sent an effect they cannot render.
                return _sessionsById.Values.Where(s=>s.Stage!=PeerJoinStage.Connected).All(s=>s.SupportsNativeConsumption&&Array.Exists(s.EffectiveModApis??Array.Empty<NegotiatedModApiEntry>(),e=>e!=null&&e.ModId==Wire.ModId&&(e.NegotiatedFlags&Wire.Flag)!=0));
            }
            ulong before=Database.LastOperationId;
            var reply=wal.Commit(session.PlayerId,q,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),AuthorizeRod);
            // Historical result and present custody are distinct. A late retry retains the
            // exact durable ID but must terminate a grant wait if custody already changed.
            reply.GrantAvailable=reply.Applied&&reply.Returned!=0&&Database.Items.TryGetValue(reply.Returned,out var currentGrant)&&
                currentGrant.Placement==ItemPlacementKind.PlayerHand&&currentGrant.HolderPlayerId==session.PlayerId;
            SendSwapLure(session,Wire.ResponseId,reply.Encode());
            if(!reply.Applied)return;
            if(before==Database.LastOperationId)
            {
                // A lost actor acknowledgement may be retried after the observer broadcast.
                // Reproject only current facts to that actor; never recreate a sold/moved old grant.
                if(Database.Items.TryGetValue(q.Incoming,out var consumed)&&consumed.Placement==ItemPlacementKind.Tombstone&&session.SupportsNativeConsumption)
                    SendItemMessageToPeer(session,NativeConsumptionWire.EncodeItem(NativeConsumptionWal.Project(Database.WorldEpoch,before,consumed)),null);
                if(reply.GrantAvailable&&Database.Items.TryGetValue(reply.Returned,out var existing))
                {
                    var existingSpawn=BuildDirectItemSpawnMsg(existing,null);existingSpawn.AuthorRequester=existingSpawn.HolderNetId=session.NetId;existingSpawn.Tick=Database.ServerTick;
                    SendItemMessageToPeer(session,existingSpawn,BuildOwnershipMessage(existing));
                }
                if(Database.Items.TryGetValue(q.Rod,out var currentRod)&&IsItemInBubbleScope(currentRod,bubble))
                {var current=wal.GetProjection(q.Rod);if(current.Valid)SendSwapLure(session,Wire.ProjectionId,current.Encode());}
                return;
            }
            ForgetPublicHandSample(session.PlayerId,q.Incoming);
            var removed=new DespawnObjectMsg{Kind=(byte)NetObjKind.Item,InstanceId=(int)q.Incoming};
            var rodRow=Database.Items[q.Rod];
            var projection=wal.GetProjection(q.Rod);
            var returned=reply.Returned==0?null:Database.Items[reply.Returned];
            SpawnObjectMsg spawn=returned==null?null:BuildDirectItemSpawnMsg(returned,null);
            SpawnObjectMsg publicSpawn=null;
            if(spawn!=null)
            {
                spawn.AuthorRequester=spawn.HolderNetId=session.NetId;spawn.Tick=Database.ServerTick;
                // The actor receives the private authoritative grant. Observers receive the
                // ordinary held identity, not a loose baseline restore of the same item.
                publicSpawn=BuildDirectItemSpawnMsg(returned,null);
                publicSpawn.IsBaselineItem=false;publicSpawn.HolderNetId=session.NetId;
                publicSpawn.Pos=session.Routing.RealPos;publicSpawn.Tick=Database.ServerTick;
                publicSpawn.InventorySlot=-1;publicSpawn.CargoPort=-1;
            }
            foreach(var target in new List<WorldClientSession>(_sessionsById.Values))
            {
                if(!SupportsSwapLure(target)||!Clusterer.CurrentBubbles.TryGetValue(target.Routing.BubbleId,out var scope)||!IsItemInBubbleScope(rodRow,scope))continue;
                if(target.SupportsNativeConsumption) SendItemMessageToPeer(target,NativeConsumptionWire.EncodeItem(NativeConsumptionWal.Project(Database.WorldEpoch,Database.LastOperationId,Database.Items[q.Incoming])),null);
                SendItemMessageToPeer(target,removed,null);
                if(spawn!=null)SendItemMessageToPeer(target,target==session?spawn:publicSpawn,BuildOwnershipMessage(returned));
                if(target.SupportsNativeConsumption) SendItemMessageToPeer(target,NativeConsumptionWire.EncodeItem(NativeConsumptionWal.Project(Database.WorldEpoch,Database.LastOperationId,rodRow)),null);
                SendSwapLure(target,Wire.ProjectionId,projection.Encode());
            }
        }
    }
}
