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
            if(elected==null || mod == RadKnifeWood.Mod && ((elected.NegotiatedFlags & RadKnifeWood.Flag)==0 || !session.IsNativeBuild107) ||
                mod == PlayerHomeDeed.Mod && (elected.NegotiatedFlags & PlayerHomeDeed.Flag) == 0) return;
            Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId,out var bubble);
            bool Active() => session.Stage==PeerJoinStage.Playing && _sessionsById.TryGetValue(session.SessionId,out var live) &&
                ReferenceEquals(live,session) && Array.Exists(session.ModApis,m=>m!=null && m.ModId==mod) &&
                (q.StatusOnly || !IsPaused && !IsDraining && bubble!=null &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId,out var current) && ReferenceEquals(bubble,current) &&
                    session.PendingTeleportVesselId==Guid.Empty && session.PendingTeleportGuardUntilMs<=CurrentLogicMs());
            bool Busy(uint id)
            {
                if(IsDeckAuthorityPending(itemId:id) || BlocksNativeLampPlacement(id) || IsManagedCarrierItem((int)id)) return true;
                if(Database.Items.TryGetValue(id,out var item) && item!=null)
                {
                    if(HasNonWorldSceneMetadata(item.SceneKey)) return true;
                    if(item.VesselId!=Guid.Empty && Database.Vessels.TryGetValue(item.VesselId,out var vr) &&
                        vr!=null && Handovers.HasActiveHandover(vr.BoatIndex)) return true;
                }
                foreach(var who in _sessionsById.Values)
                    if(who.BeltWithdrawal?.ItemId==id || who.WaterBeltIntents?.Exists(x=>x.Item==id && x.Until>CurrentLogicMs())==true)
                        return true;
                return false;
            }
            bool VesselBusy(ushort boatIndex) => Handovers.HasActiveHandover(boatIndex);
            var result=Economy.TransactModWorldOperation(ModApi,session.PlayerId,session.NetId,bubble,mod,elected.SchemaVersion,
                q,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),Active,Busy,out var change,VesselBusy,Config?.RequireModWorldRecipes==true, row =>
                    bubble != null && IsItemInBubbleScope(row,bubble) && TryMissionCargoWorldPos(row,out var worldPos) &&
                    (session.Routing.RealPos-worldPos).sqrMagnitude <= 16f && !Busy(row.ItemId));
            result.Attempt=q.Attempt; // In-memory reply only; stored terminals never contain transport correlation.
            _transport.SendToPeer(session.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                new ModPacketReliableMsg {RoutingTarget=ModRoutingTarget.ToSpecificPlayer,PeerNetId=1u,ModId=mod,MessageId=Wire.ResponseId,Payload=Wire.Encode(result)});
            if(change==null)return; // A duplicate or read-only query does not re-send effects.
            if(q.ChargeAmount>0) BroadcastWalletStateToCrew(session.PlayerId);
            foreach(var held in change.ConsumedHolders) ForgetPublicHandSample(held.Value,held.Key);
            foreach(var x in q.Consumed) PublishItemUpdate(new DespawnObjectMsg{Kind=(byte)NetObjKind.Item,InstanceId=(int)x.Id});
            foreach(var held in change.UpdatedHolders)
            {
                if(Database.Items.TryGetValue(held.ItemId,out var updatedItem) && updatedItem!=null &&
                    _onlineSessionByPlayerId.TryGetValue(held.HolderPlayerId,out uint holderSid) &&
                    _sessionsById.TryGetValue(holderSid,out var holderSession) && holderSession?.PublicHands!=null)
                {
                    foreach(var sample in holderSession.PublicHands)
                        if(sample.State.InstanceId==(int)updatedItem.ItemId && sample.State.Revision==held.PreviousRevision)
                        {
                            sample.State.Revision=updatedItem.ItemRevision;
                            sample.State.Amount=updatedItem.Amount;
                            sample.State.Health=updatedItem.Health;
                            if(NativeSoupSlice.IsPot(updatedItem.PrefabIndex))
                            {
                                if(sample.State.Details==null) sample.State.Details=new ItemDetails();
                                NativeSoupSlice.CopyRecipe(sample.State.Details,updatedItem.Amount,updatedItem.Health,updatedItem.ExtraValues);
                            }
                        }
                }
            }
            foreach(var x in q.Updated)
            {
                var item=Database.Items[x.Id];
                ObserveOrderedNativeWaterChange(item);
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
                PublishScopedPluginItemSpawn(item,v,BuildDirectItemSpawnMsg(item,v));
            }
            BroadcastModDeltas(session.NetId,change.Deltas);
            // A compound update can change the shared wallet as well as a private holder. Until the scoped
            // join journal can prove every audience, an overlapping join takes its normal fresh snapshot.
        }
    }
}
