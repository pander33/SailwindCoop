using System;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private sealed class AdminDuplicatePreview
        {
            internal AdminQuarantineVault.Plan Source;
            internal AdminWorkbenchRequest SpawnRequest;
            internal object SpawnState;
            internal AdminTargetRef Target;
        }
        partial void RegisterAdminObjectEdit(AdminWorkbenchRegistry registry)
        {
            registry.AddRead(AdminObjectEditWire.Inspect, InspectEditorTarget);
            registry.AddWrite(AdminObjectEditWire.Move,true,PrepareEditorMove,ApplyAdminQuarantine,StatusAdminQuarantine,AdminWorkbenchRole.Tester);
            registry.AddWrite(AdminObjectEditWire.Duplicate,true,PrepareEditorDuplicate,ApplyEditorDuplicate,StatusAdminItemSpawn,AdminWorkbenchRole.Tester);
        }
        private AdminTargetRef EditorTarget(WorldClientSession actor,AdminQuarantineVault.Plan p)
        {
            var row=Database.Items[p.Item];
            Clusterer.CurrentBubbles.TryGetValue(actor.Routing.BubbleId,out var bubble);
            Database.Vessels.TryGetValue(p.Source.VesselId,out var vessel);
            return new AdminTargetRef(AdminTargetKind.Item,Guid.Parse(Database.WorldId),Database.WorldEpoch,
                numericId:row.ItemId,prefabIndex:p.Source.PrefabIndex,boatIndex:vessel?.BoatIndex??0,
                revision:row.ItemRevision,lifecycleRevision:row.LifecycleRevision,vesselId:p.Source.VesselId,generation:p.Generation,
                bubbleId:actor.Routing.BubbleId,bubbleEpoch:actor.Routing.BubbleEpoch,leaderNetId:bubble?.LeaderNetId??0);
        }
        private AdminWorkbenchReply InspectEditorTarget(WorldClientSession actor,AdminWorkbenchRequest req)
        {
            if(req.Payload.Length!=4||!Guid.TryParse(Database.WorldId,out _))return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Enter a canonical item ID.");
            uint id=BitConverter.ToUInt32(req.Payload,0);
            lock(WalTx.SyncRoot){
                if(id==0)return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Select a test item first.");
                if(!AdminQuarantineVault.TryPlan(Database,actor.PlayerId,id,AdminQuarantineVault.Contains(Database,id),out var p,out var e))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,e);
                var t=EditorTarget(actor,p);
                if(!t.IsValid)return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Simulation scope unavailable.");
                return new AdminWorkbenchReply(AdminWorkbenchCode.Ok,QuarantineSummary(p),AdminObjectEditWire.Encode(
                    new AdminObjectEditWire.Pose(t,p.Source.LocalPos,p.Source.LocalRot,p.Restore)));
            }
        }
        private bool EditorRefMatches(WorldClientSession actor,AdminQuarantineVault.Plan p,AdminTargetRef t)
        {
            var live=EditorTarget(actor,p);
            return live.IsValid&&t.MatchesWorld(Database.WorldId,Database.WorldEpoch)&&t.Revision!=0&&t.LifecycleRevision!=0&&live.Encode().SequenceEqual(t.Encode());
        }
        private bool EligibleEditorDestination(WorldClientSession actor,AdminQuarantineVault.Plan p,out string e)
        {
            if(!p.Reposition){e="Invalid moved restore.";return false;}
            if(!EligibleQuarantineScope(actor,p,out e))return false;
            // The same Unity peer that observes the physical destination must be the current leader.
            // No camera-only or remote geometry claim can authorize this path.
            e="Stand near the destination as the active simulation leader.";
            if(!Clusterer.CurrentBubbles.TryGetValue(actor.Routing.BubbleId,out var bubble)||bubble.LeaderNetId!=actor.NetId||
                !TryAdminSpawnAnchor(actor,out _,out _,out var anchor,out _)||(anchor-p.Destination).sqrMagnitude>16f*16f)return false;
            e="";return true;
        }
        internal AdminWorkbenchPrepared PrepareEditorMove(WorldClientSession actor,AdminWorkbenchRequest req)
        {
            if(!AdminObjectEditWire.Read(req.Payload,out var input)||!input.Hidden||!input.Target.MatchesWorld(Database.WorldId,Database.WorldEpoch))
                return RejectSpawn(AdminWorkbenchCode.Invalid,"Quarantine the item, rejoin and inspect it first.");
            lock(WalTx.SyncRoot){
                if(AdminQuarantineVault.TryReceipt(Database,req.OperationId,out _)||AdminSpawnLedger.TryGet(Database,req.OperationId,out _))
                    return RejectSpawn(AdminWorkbenchCode.Conflict,"Operation already used. Check its receipt.");
                if(!AdminQuarantineVault.TryMovePlan(Database,actor.PlayerId,input.Target.NumericId,input.Position,input.Rotation,out var p,out var e)||
                    !EditorRefMatches(actor,p,input.Target)||!EligibleEditorDestination(actor,p,out e))
                    return RejectSpawn(AdminWorkbenchCode.Conflict,string.IsNullOrEmpty(e)?"Target changed. Inspect again.":e);
                return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,
                    "Restore same ID at the selected pose. Canonical placement checked; inspect physical result.",req.Payload),
                    new AdminVaultPreview{Plan=p,Bubble=actor.Routing.BubbleId,Epoch=actor.Routing.BubbleEpoch});
            }
        }
        internal AdminWorkbenchPrepared PrepareEditorDuplicate(WorldClientSession actor,AdminWorkbenchRequest req)
        {
            if(!AdminTargetRef.TryRead(req.Payload,out var t)||t.Kind!=AdminTargetKind.Item||!t.MatchesWorld(Database.WorldId,Database.WorldEpoch))
                return RejectSpawn(AdminWorkbenchCode.Invalid,"Inspect a test item first.");
            lock(WalTx.SyncRoot){
                if(!AdminQuarantineVault.TryPlan(Database,actor.PlayerId,t.NumericId,false,out var source,out var e)||
                    !EditorRefMatches(actor,source,t)||!EligibleQuarantineScope(actor,source,out e))
                    return RejectSpawn(AdminWorkbenchCode.Conflict,string.IsNullOrEmpty(e)?"Target changed. Inspect again.":e);
                var entry=CurrentAdminSpawnCatalog(actor).SingleOrDefault(x=>x.Provider=="vanilla"&&x.NativeId==source.Source.PrefabIndex&&x.CanSpawn);
                if(entry==null)return RejectSpawn(AdminWorkbenchCode.Unsupported,"This factory is not qualified.");
                var spawnReq=new AdminWorkbenchRequest{ActionId=AdminSpawnWire.Spawn,RunId=req.RunId,OperationId=req.OperationId,
                    Payload=AdminSpawnWire.EncodeSpawn(new AdminSpawnInput{Key=entry.Key,Count=1,Owner=AdminSpawnOwner.Personal})};
                var prep=PrepareAdminItemSpawn(actor,spawnReq);
                if(prep.Reply.Code!=AdminWorkbenchCode.Prepared)return prep;
                return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,
                    "Create one fresh personal item with factory defaults near you. The source remains unchanged.",prep.Reply.Payload),
                    new AdminDuplicatePreview{Source=source,SpawnRequest=spawnReq,SpawnState=prep.State,Target=t});
            }
        }
        internal AdminWorkbenchReply ApplyEditorDuplicate(WorldClientSession actor,AdminWorkbenchRequest req,object state)
        {
            if(!(state is AdminDuplicatePreview p))return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Missing duplicate preview.");
            lock(WalTx.SyncRoot){
                if(AdminSpawnLedger.TryGet(Database,req.OperationId,out _))return StatusAdminItemSpawn(actor,req);
                if(!AdminQuarantineVault.TryPlan(Database,actor.PlayerId,p.Source.Item,false,out var live,out var e)||
                    !AdminQuarantineVault.Same(live,p.Source)||!EditorRefMatches(actor,live,p.Target)||!EligibleQuarantineScope(actor,live,out e))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,string.IsNullOrEmpty(e)?"Source changed. Inspect again.":e);
                return ApplyAdminItemSpawn(actor,p.SpawnRequest,p.SpawnState);
            }
        }
    }
}
