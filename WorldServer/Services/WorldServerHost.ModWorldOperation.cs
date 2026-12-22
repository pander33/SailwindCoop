using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private void HandleModWorldOperation(WorldClientSession session,uint mod,Wire.Request q)
        {
            if (session?.Stage != PeerJoinStage.Playing || q==null || q.Attempt==Guid.Empty) return;
            var elected=Array.Find(session.EffectiveModApis,m=>m!=null && m.ModId==mod && (m.NegotiatedFlags&Wire.NegotiatedFlag)!=0);
            if(elected==null) return;
            Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId,out var bubble);
            bool Active() => session.Stage==PeerJoinStage.Playing && _sessionsById.TryGetValue(session.SessionId,out var live) &&
                ReferenceEquals(live,session) && Array.Exists(session.ModApis,m=>m!=null && m.ModId==mod) &&
                (q.StatusOnly || !IsPaused && !IsDraining && bubble!=null &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId,out var current) && ReferenceEquals(bubble,current) &&
                    session.PendingTeleportVesselId==Guid.Empty && session.PendingTeleportGuardUntilMs<=CurrentLogicMs());
            bool Busy(uint id)
            {
                if(IsDeckAuthorityPending(itemId:id) || BlocksNativeLampPlacement(id) || IsManagedCarrierItem((int)id)) return true;
                foreach(var who in _sessionsById.Values)
                    if(who.BeltWithdrawal?.ItemId==id || who.WaterBeltIntents?.Exists(x=>x.Item==id && x.Until>CurrentLogicMs())==true)
                        return true;
                return false;
            }
            var result=Economy.TransactModWorldOperation(ModApi,session.PlayerId,session.NetId,bubble,mod,elected.SchemaVersion,
                q,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),Active,Busy,out var change);
            result.Attempt=q.Attempt; // In-memory reply only; stored terminals never contain transport correlation.
            _transport.SendToPeer(session.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                new ModPacketReliableMsg {RoutingTarget=ModRoutingTarget.ToSpecificPlayer,PeerNetId=1u,ModId=mod,MessageId=Wire.ResponseId,Payload=Wire.Encode(result)});
            if(change==null)return; // A duplicate or read-only query does not re-send effects.
            if(q.ChargeAmount>0) BroadcastWalletStateToCrew(session.PlayerId);
            foreach(var x in q.Consumed) PublishItemUpdate(new DespawnObjectMsg{Kind=(byte)NetObjKind.Item,InstanceId=(int)x.Id});
            foreach(var x in q.Updated)
            {
                var item=Database.Items[x.Id];
                var projection=NativeConsumptionWire.EncodeItem(NativeConsumptionWal.Project(Database.WorldEpoch,change.Operation,item));
                foreach(var target in new List<WorldClientSession>(_sessionsById.Values))
                {
                    if(!target.SupportsNativeConsumption) continue;
                    if(target==session || (Clusterer.CurrentBubbles.TryGetValue(target.Routing.BubbleId,out var group) &&
                        IsItemInBubbleScope(item,group)) || target.ScopedJoinItems?.Contains(item.ItemId)==true)
                        SendItemMessageToPeer(target,projection,null);
                }
            }
            foreach(uint id in result.Created)
            {
                var item=Database.Items[id];Database.Vessels.TryGetValue(item.VesselId,out var v);
                PublishScopedPluginItemSpawn(item,v,BuildDirectItemSpawnMsg(item,null));
            }
            BroadcastModDeltas(session.NetId,change.Deltas);
            // A compound update can change the shared wallet as well as a private holder. Until the scoped
            // join journal can prove every audience, an overlapping join takes its normal fresh snapshot.
        }
    }
}
