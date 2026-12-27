using System;
using System.Linq;
using System.Collections.Generic;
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
            registry.AddRead(AdminObjectEditWire.Surface,SubmitEditorSurface,AdminWorkbenchRole.Tester,labOnly:true);
            registry.AddWrite(AdminObjectEditWire.Move,true,PrepareEditorMove,ApplyAdminQuarantine,StatusAdminQuarantine,AdminWorkbenchRole.Tester,receiptOnly:true);
            registry.AddWrite(AdminObjectEditWire.Duplicate,true,PrepareEditorDuplicate,ApplyEditorDuplicate,StatusEditorDuplicate,AdminWorkbenchRole.Tester,receiptOnly:true);
        }
        private AdminTargetRef EditorTarget(WorldClientSession actor,AdminQuarantineVault.Plan p)
        {
            var row=Database.Items[p.Item];
            Clusterer.CurrentBubbles.TryGetValue(actor.Routing.BubbleId,out var bubble);
            Database.Vessels.TryGetValue(p.Source.VesselId,out var vessel);
            return new AdminTargetRef(AdminTargetKind.Item,Guid.Parse(Database.WorldId),Database.WorldEpoch,
                numericId:row.ItemId,prefabIndex:p.Source.PrefabIndex,boatIndex:vessel?.BoatIndex??0,
                revision:row.ItemRevision,lifecycleRevision:row.LifecycleRevision,vesselId:p.Source.VesselId,generation:p.Generation,
                bubbleId:actor.Routing.BubbleId,bubbleEpoch:actor.Routing.BubbleEpoch,leaderNetId:bubble?.LeaderNetId??0,poseEpoch:actor.PlayerPoseEpoch);
        }
        private AdminWorkbenchReply InspectEditorTarget(WorldClientSession actor,AdminWorkbenchRequest req)
        {
            if(req.Payload.Length!=4||!Guid.TryParse(Database.WorldId,out _))return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Enter a canonical item ID.");
            uint id=BitConverter.ToUInt32(req.Payload,0);
            lock(WalTx.SyncRoot){
                if(id==0)return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Select a test item first.");
                if(!AdminQuarantineVault.TryInspectPlan(Database,actor.PlayerId,id,AdminQuarantineVault.Contains(Database,id),out var p,out var e))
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
        private sealed class EditorSurfaceWitness
        {
            internal AdminObjectEditWire.Challenge Challenge;
            internal WeakReference<WorldClientSession> Actor;
            internal uint Subscription,PoseEpoch;
            internal ScopedJoinKey Join;
            internal long Until,ProvenUntil;
            internal bool Proved,Consumed;
            internal AdminQuarantineVault.Plan Plan;
            internal void Release(){Consumed=true;Plan=null;Actor=null;}
        }
        // Bounded transient validation only, never persisted or exposed as history.
        private readonly Dictionary<Guid,EditorSurfaceWitness> _editorWitnesses=new Dictionary<Guid,EditorSurfaceWitness>();
        private long _nextEditorWitnessSweep;
        private void TickAdminObjectEditor(long now)
        {
            // No scans or allocations in ordinary worlds (no LAB editor witnesses).
            if(_editorWitnesses.Count==0||now<_nextEditorWitnessSweep)return;
            _nextEditorWitnessSweep=now+250;
            SweepEditorWitnesses(now);
        }
        private void SweepEditorWitnesses(long now)
        {
            List<Guid> retired=null;
            foreach(var pair in _editorWitnesses){
                var w=pair.Value;
                if(!w.Consumed&&now<w.Until&&(!w.Proved||now<w.ProvenUntil)&&w.Actor!=null&&w.Actor.TryGetTarget(out var actor)&&
                    _sessionsById.TryGetValue(actor.SessionId,out var current)&&ReferenceEquals(current,actor))continue;
                w.Release();(retired??=new List<Guid>()).Add(pair.Key);
            }
            if(retired!=null)foreach(var nonce in retired)_editorWitnesses.Remove(nonce);
        }
        private bool EditorWitnessCurrent(WorldClientSession actor,EditorSurfaceWitness w)
        {
            return w!=null&&!w.Consumed&&w.Plan!=null&&ClockMs<w.Until&&w.Actor!=null&&w.Actor.TryGetTarget(out var origin)&&ReferenceEquals(origin,actor)&&
                actor.SubscriptionId==w.Subscription&&actor.PlayerPoseEpoch==w.PoseEpoch&&actor.ScopedJoin.Equals(w.Join)&&
                EditorRefMatches(actor,w.Plan,w.Challenge.Pose.Target)&&EligibleEditorDestination(actor,w.Plan,out _);
        }
        internal AdminWorkbenchReply SubmitEditorSurface(WorldClientSession actor,AdminWorkbenchRequest req)
        {
            if(!AdminObjectEditWire.ReadProof(req.Payload,out var proof)||proof.Challenge.Run!=req.RunId)
                return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Invalid geometry witness.");
            lock(WalTx.SyncRoot){
                SweepEditorWitnesses(ClockMs);
                if(!_editorWitnesses.TryGetValue(proof.Challenge.Nonce,out var w)||w.Proved||!EditorWitnessCurrent(actor,w)||
                    !AdminObjectEditWire.EncodeChallenge(w.Challenge).SequenceEqual(AdminObjectEditWire.EncodeChallenge(proof.Challenge)))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Geometry challenge expired or does not match the current leader and target.");
                var p=w.Plan;
                if(proof.Support!=(p.Source.VesselId==Guid.Empty?1:2)||!EconomyEngine.ValidSpawnPosition(proof.Hit)||
                    (proof.Hit-p.Destination).sqrMagnitude>9f||proof.Normal.y<.7f||
                    p.Source.VesselId==Guid.Empty&&(!WorldPortCatalog.FindNearestPort(proof.Hit,out _,out float d)||d>300f))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Supporting surface does not match the destination frame.");
                if(!AdminQuarantineVault.TryMovePlan(Database,actor.PlayerId,p.Item,p.Destination,p.DestinationRot,out var live,out _)||!AdminQuarantineVault.Same(live,p))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Target or placement changed during the surface check.");
                w.Proved=true;w.ProvenUntil=Math.Min(w.Until,ClockMs+2500);
                return new AdminWorkbenchReply(AdminWorkbenchCode.Ok,"Current leader confirmed support and clearance.",AdminObjectEditWire.EncodeChallenge(w.Challenge));
            }
        }
        private bool ConsumeEditorSurface(WorldClientSession actor,AdminVaultPreview preview,AdminWorkbenchRequest req)
        {
            var w=preview.Witness;
            if(w==null||!w.Proved||ClockMs>=w.ProvenUntil||w.Challenge.Run!=req.RunId||w.Challenge.Operation!=req.OperationId||
                !_editorWitnesses.TryGetValue(w.Challenge.Nonce,out var registered)||!ReferenceEquals(registered,w)||!EditorWitnessCurrent(actor,w))return false;
            w.Release();_editorWitnesses.Remove(w.Challenge.Nonce);return true;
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
                SweepEditorWitnesses(ClockMs);if(_editorWitnesses.Count>=64)return RejectSpawn(AdminWorkbenchCode.Expired,"Too many open surface checks. Try again shortly.");
                var challenge=new AdminObjectEditWire.Challenge(input,req.RunId,req.OperationId,Guid.NewGuid());
                var witness=new EditorSurfaceWitness{Challenge=challenge,Actor=new WeakReference<WorldClientSession>(actor),Subscription=actor.SubscriptionId,Join=actor.ScopedJoin,
                    PoseEpoch=actor.PlayerPoseEpoch,Plan=p,Until=ClockMs+15000};
                _editorWitnesses.Add(challenge.Nonce,witness);
                return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,
                    "Restore same ID at the selected pose. Confirm the native surface within 15 seconds.",AdminObjectEditWire.EncodeChallenge(challenge)),
                    new AdminVaultPreview{Bubble=actor.Routing.BubbleId,Epoch=actor.Routing.BubbleEpoch,Witness=witness});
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
                    "Create one fresh personal item with factory defaults near you. The source remains unchanged.",AdminObjectEditWire.EncodeDuplicatePreview(t,prep.Reply.Payload)),
                    new AdminDuplicatePreview{Source=source,SpawnRequest=spawnReq,SpawnState=prep.State,Target=t});
            }
        }
        internal AdminWorkbenchReply ApplyEditorDuplicate(WorldClientSession actor,AdminWorkbenchRequest req,object state)
        {
            if(!(state is AdminDuplicatePreview p))return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Missing duplicate preview.");
            lock(WalTx.SyncRoot){
                if(AdminSpawnLedger.TryGet(Database,req.OperationId,out _))return StatusEditorDuplicate(actor,req);
                if(!AdminQuarantineVault.TryPlan(Database,actor.PlayerId,p.Source.Item,false,out var live,out var e)||
                    !AdminQuarantineVault.Same(live,p.Source)||!EditorRefMatches(actor,live,p.Target)||!EligibleQuarantineScope(actor,live,out e))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,string.IsNullOrEmpty(e)?"Source changed. Inspect again.":e);
                return ApplyAdminItemSpawn(actor,p.SpawnRequest,p.SpawnState);
            }
        }
        private AdminWorkbenchReply StatusEditorDuplicate(WorldClientSession actor,AdminWorkbenchRequest req)
        {
            lock(WalTx.SyncRoot){
                if(!AdminSpawnLedger.TryGet(Database,req.OperationId,out var receipt))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Unknown,"No durable factory receipt; do not retry blindly.");
                if(receipt.Actor!=actor.PlayerId||receipt.RunId!=req.RunId)
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Operation identity conflict.");
                // The old A2 durable receipt has no action discriminator. Never label
                // it an Applied duplicate. Exact IDs identify only a factory transaction.
                return new AdminWorkbenchReply(AdminWorkbenchCode.Unknown,"A factory receipt exists, but its original action is not recorded. Inspect the returned item ID.",AdminSpawnWire.EncodeIds(receipt.Ids));
            }
        }
    }
}
