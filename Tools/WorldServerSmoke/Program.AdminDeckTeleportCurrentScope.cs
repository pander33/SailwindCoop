using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminDeckTeleportCurrentScope(string root)
    {
        var cfg=new ServerConfig{WorldId="admin-deck-current-scope",Port=0,RequireScopedAuthorityV1=true,
            UseRealStarterWorld=false,ShareMods=false,CheckpointIntervalSeconds=3600};
        var a=IdentityCrypto.GenerateIdentity();var src=IdentityCrypto.GenerateIdentity();var dst=IdentityCrypto.GenerateIdentity();
        cfg.AdminIds.Add(a.PlayerId.ToString("N"));
        var wire=new CapturingTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),wire,cfg);
        var shore=new Vector3(1500,8,1500);var far=new Vector3(12000,8,1500);
        var local=new Vector3(2,1,2);var near=local+Vector3.right*2f;
        var sourceBoat=host.Database.AddStarterVessel(101,shore+Vector3.right*8);sourceBoat.PrefabIndex=90;
        var targetBoat=host.Database.AddStarterVessel(102,far);targetBoat.PrefabIndex=90;
        WorldClientSession Join(uint sid,ClientIdentity id,Vector3 position,VesselRecord vessel=null,bool admin=false)
        {
            var key=ScopedBegin(host,cfg,wire,sid,position,vessel,reuseIdentity:id,workbench:admin);
            ScopedSceneReady(host,key);
            ScopedSend(host,sid,ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied,ScopedFence(wire,key)));
            var player=host.Sessions.ById[sid];
            Assert(player.Stage==PeerJoinStage.Playing&&player.ScopedGrantSent,"signed current scope connected");
            if(admin)ScopedSend(host,sid,AdminSupportWire.Hello());
            return player;
        }
        var source=Join(90,src,local,sourceBoat);
        var sourceLease=AcquireScopedLease(host,wire,90,sourceBoat.BoatIndex);
        var target=Join(92,dst,local,targetBoat);
        var targetLease=AcquireScopedLease(host,wire,92,targetBoat.BoatIndex);
        var actor=Join(91,a,shore,null,true);
        Assert(actor.AdminSupportReady&&actor.SupportsAdminWorkbenchV1,"explicit signed operator negotiation");
        var actorRecord=host.Database.Players[actor.PlayerId];var sourceRecord=host.Database.Players[source.PlayerId];var targetRecord=host.Database.Players[target.PlayerId];
        sourceBoat.OwnerCrewId=sourceRecord.CrewId;targetBoat.OwnerCrewId=targetRecord.CrewId;
        sourceBoat.OriginalOwnerPlayerId=source.PlayerId;targetBoat.OriginalOwnerPlayerId=target.PlayerId;
        long tick=10000;
        void Pose(WorldClientSession s,Vector3 p,VesselRecord v=null)
        {
            ScopedSend(host,s.SessionId,new PlayerStateMsg{NetId=s.NetId,Frame=v==null?CoordFrame.World:CoordFrame.Boat,
                BoatIndex=v?.BoatIndex??0,Pos=p,Rot=Quaternion.identity,HeadRot=Quaternion.identity,Tick=++tick,
                PoseSequence=s.LastPlayerPoseSequence+1,PoseEpoch=s.PlayerPoseEpoch});
        }
        void Motion(WorldClientSession p,VesselRecord v,ScopedLease lease)
        {
            ScopedSend(host,p.SessionId,new BoatStateMsg{BoatIndex=v.BoatIndex,Tick=++tick,RealPos=v.RealPos,Rot=v.Rot},stamps:new[]{new ScopedPoseStamp(lease)});
            ScopedSend(host,p.SessionId,new FarBoatStateMsg{BoatIndex=v.BoatIndex,Generation=v.Generation,Tick=++tick,RealPos=v.RealPos,Rot=v.Rot,RealVel=v.LinearVel},stamps:new[]{new ScopedPoseStamp(lease)});
            Assert(host.CanPublishScopedVessel(p,v.BoatIndex),"producer remains current for exact vessel");
        }
        void Refresh()
        {
            Pose(actor,shore);Pose(source,local,sourceBoat);Pose(target,local,targetBoat);
            Motion(source,sourceBoat,sourceLease);Motion(target,targetBoat,targetLease);
        }
        host.StepClustering(host.ClockMs+500,true);Refresh();
        var origSource=host.Clusterer.CurrentBubbles[source.Routing.BubbleId];var origDest=host.Clusterer.CurrentBubbles[target.Routing.BubbleId];
        Assert(actor.Routing.BubbleId==origSource.BubbleId&&origSource.LeaderNetId==source.NetId&&origDest.LeaderNetId==target.NetId&&
            origSource.BubbleId!=origDest.BubbleId,"independent source and target simulators");
        var sourceEpoch=origSource.BubbleEpoch;var destEpoch=origDest.BubbleEpoch;
        int Index()=>wire.Sent.Count;
        WorldAdminEnvelopeMsg[] Since(int start,uint sid)=>wire.Sent.Skip(start).Where(p=>p.SessionId==sid).Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>().ToArray();
        Guid run=Guid.Empty;
        AdminWorkbenchReply Request(AdminWorkbenchPhase phase,string action="",Guid op=default,Guid preview=default,byte[] payload=null)
        {
            int before=Index();actor.AdminWorkbenchBudgetCount=0;
            ScopedSend(host,actor.SessionId,AdminWorkbenchWire.PackRequest(new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=phase,
                RunId=phase==AdminWorkbenchPhase.Discover?Guid.Empty:run,ActionId=action,OperationId=op,PreviewId=preview,Payload=payload??Array.Empty<byte>()}));
            return Since(before,actor.SessionId).Where(m=>m.SubType==AdminWorkbenchWire.ReplySubtype).Select(m=>AdminWorkbenchWire.TryReadReply(m,out var r)?r:null).Single();
        }
        var grant=Request(AdminWorkbenchPhase.Discover);run=grant.RunId;
        Assert(grant.Actions.Contains(AdminDeckTeleportWire.Action),"remote action advertised after exact authorization");
        void Pump()=>typeof(WorldServerHost).GetMethod("TickAdminDeckTeleports",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)
            .Invoke(host,new object[]{host.ClockMs});
        (Guid op,AdminDeckTeleportWire.Directive move) Start(Action priorMarket=null)
        {
            Guid op=AdminWorkbenchWire.NewOperationId(run);
            var p=Request(AdminWorkbenchPhase.Prepare,AdminDeckTeleportWire.Action,op,payload:target.PlayerId.ToByteArray());
            Assert(p.Code==AdminWorkbenchCode.Prepared,"scoped remote preview: "+p.Message);
            int before=Index();
            var applied=Request(AdminWorkbenchPhase.Apply,AdminDeckTeleportWire.Action,op,p.PreviewId);
            Assert(applied.Code==AdminWorkbenchCode.Pending,"remote phase one");
            var env=Since(before,actor.SessionId).Single(e=>e.SubType==AdminDeckTeleportWire.DirectiveSubtype);
            Assert(AdminDeckTeleportWire.ReadDirective(env,out var d)&&d.Remote&&d.Phase==1,"native source only before ordered barriers");
            priorMarket?.Invoke();
            ScopedSend(host,actor.SessionId,AdminDeckTeleportWire.Drain(d.Token),PeerExt.MarketChannel);
            Assert(actor.AdminDeckTravelBoatIndex==0,"market alone insufficient");
            ScopedSend(host,actor.SessionId,AdminDeckTeleportWire.Drain(d.Token),PeerExt.InteractiveChannel);
            Assert(actor.AdminDeckTravelBoatIndex==targetBoat.BoatIndex&&actor.AdminDeckTravelFence&&actor.Routing.RealPos==shore&&
                actorRecord.SupportPos==shore&&actor.Routing.BubbleId==target.Routing.BubbleId,"cluster-only interest leaves true shore position");
            Assert(!Since(before,actor.SessionId).Any(e=>AdminDeckTeleportWire.ReadDirective(e,out var next)&&next.Phase==2),
                "no native displacement before new stamped producer sample and target pose");
            return(op,d);
        }
        var cargoS=new ItemRecord{ItemId=8994,PrefabIndex=1,Placement=ItemPlacementKind.VesselDeck,VesselId=sourceBoat.VesselId,
            OwnerPlayerId=source.PlayerId,LocalPos=new Vector3(1,1,2)};
        var cargoT=new ItemRecord{ItemId=8995,PrefabIndex=1,Placement=ItemPlacementKind.VesselDeck,VesselId=targetBoat.VesselId,
            OwnerPlayerId=target.PlayerId,LocalPos=new Vector3(2,1,1)};
        host.Database.Items.Add(cargoS.ItemId,cargoS);host.Database.Items.Add(cargoT.ItemId,cargoT);
        var sourcePos=sourceBoat.RealPos;var destPos=targetBoat.RealPos;
        var sourceCargoPos=cargoS.LocalPos;var destCargoPos=cargoT.LocalPos;
        int freezeCount=wire.Sent.Count(p=>p.Msg is VesselHandoverFreezeMsg);
        var gates=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        bool Gate(string name,params object[] args)=>(bool)typeof(WorldServerHost).GetMethod(name,gates).Invoke(host,args);
        Assert(Gate("DeckActorClear",actor,true,false),"current scoped actor preconditions: mirror="+actor.HasMirrorPose);
        Assert(Gate("TryDeckAnchor",target,null,Vector3.zero),"current scoped target anchor: mirror="+target.HasMirrorPose+" vessel="+target.MirrorPoseVessel+
            " generation="+target.MirrorPoseGeneration+" support="+targetRecord.SupportKind+" handover="+host.Handovers.HasActiveHandover(targetBoat.BoatIndex));
        Assert(Gate("StableDeckLeader",source,source.Routing.BubbleId,true),"scoped source holder is ready: boats="+string.Join(",",origSource.SimulatedBoatIndices)+" degraded="+source.DegradedHost+" fenced="+string.Join(",",origSource.SimulatedBoatIndices.Select(b=>Gate("IsDeckAuthorityPending",b,0u,0u))));
        Assert(Gate("StableDeckLeader",target,target.Routing.BubbleId,true),"scoped destination holder is ready: boats="+string.Join(",",origDest.SimulatedBoatIndices)+" degraded="+target.DegradedHost+" fenced="+string.Join(",",origDest.SimulatedBoatIndices.Select(b=>Gate("IsDeckAuthorityPending",b,0u,0u))));
        Assert(Gate("SourceDeckIndependent",origSource,source),"scoped source hull independently retained");
        Assert(Gate("FreshDeckMotion",targetBoat,target),"actual current motion receipt");
        actorRecord.Currencies[0]=100;
        var cancelled=Start(()=>{
            ScopedSend(host,actor.SessionId,new WalletDeltaMsg{Seq=1,Delta=new[]{-7,0,0,0}},PeerExt.MarketChannel);
            Assert(actorRecord.Currencies[0]==93&&actor.Routing.RealPos==shore&&!actor.AdminDeckTravelFence,
                "earlier ordered Market debit settles once at the true source before staging");
        });
        Assert(host.CanPublishScopedVessel(source,sourceBoat.BoatIndex)&&host.CanPublishScopedVessel(target,targetBoat.BoatIndex)&&
            source.Routing.BubbleEpoch==sourceEpoch&&target.Routing.BubbleEpoch==destEpoch,"ordinary follower interest preserves leader epochs and stamped leases");
        var motionTest=sourceBoat.RealPos+Vector3.right*.5f;
        ScopedSend(host,source.SessionId,new FarBoatStateMsg{BoatIndex=sourceBoat.BoatIndex,Generation=sourceBoat.Generation,
            Tick=++tick,RealPos=motionTest,Rot=sourceBoat.Rot},stamps:new[]{new ScopedPoseStamp(sourceLease)});
        Assert(sourceBoat.RealPos==motionTest,"the source producer keeps writing genuine motion while the admin is staged");
        ScopedSend(host,source.SessionId,new FarBoatStateMsg{BoatIndex=sourceBoat.BoatIndex,Generation=sourceBoat.Generation,
            Tick=++tick,RealPos=sourcePos,Rot=sourceBoat.Rot},stamps:new[]{new ScopedPoseStamp(sourceLease)});
        ScopedSend(host,actor.SessionId,new WalletDeltaMsg{Seq=2,Delta=new[]{-3,0,0,0}},PeerExt.MarketChannel);
        Assert(actorRecord.Currencies[0]==93,"staged actor market packet declined");
        ScopedSend(host,actor.SessionId,AdminDeckTeleportWire.Ack(cancelled.move.Token,false,Vector3.zero,Quaternion.identity));
        Assert(actor.AdminDeckTravelFence,"return remains fenced");Pump();
        Assert(!actor.AdminDeckTravelFence&&!actor.AdminDirectTeleportPending&&actor.Routing.BubbleId==source.Routing.BubbleId&&
            actorRecord.SupportPos==shore&&actor.Routing.RealPos==shore,"exact source assignment restored before Result");
        ScopedSend(host,actor.SessionId,new WalletDeltaMsg{Seq=2,Delta=new[]{-3,0,0,0}},PeerExt.MarketChannel);
        Assert(actorRecord.Currencies[0]==90,"normal Market debit works after cancellation");
        int poseStart=Index();Pose(actor,shore);
        Assert(wire.Sent.Skip(poseStart).Any(x=>x.SessionId==source.SessionId&&x.Msg is PlayerStateMsg ps&&ps.NetId==actor.NetId)&&
            !wire.Sent.Skip(poseStart).Any(x=>x.SessionId==target.SessionId&&x.Msg is PlayerStateMsg ps&&ps.NetId==actor.NetId),
            "first normal pose after rollback is published only to the actual source bubble");
        Refresh();
        var premature=Start();
        ScopedSend(host,actor.SessionId,AdminDeckTeleportWire.Ack(premature.move.Token,true,near,Quaternion.identity));Pump();
        Assert(!actor.AdminDeckTravelFence&&actorRecord.SupportKind==SupportAnchorKind.Shore&&actorRecord.SupportPos==shore,
            "even a signed positive proof cannot overtake the current authority phase");
        Refresh();
        var metadata=Start();
        actorRecord.LastVisitedPort=7;
        Pump();Pump();
        Assert(!actor.AdminDeckTravelFence&&actorRecord.LastVisitedPort==7&&actor.Routing.RealPos==shore&&actor.Routing.BubbleId==source.Routing.BubbleId,
            "unrelated changed canonical metadata cancels and restores source without undoing metadata");
        Refresh();
        // A distant hull connected only through the travelling actor cannot
        // be parked by staging. This preflight rejects the bridge topology.
        var bridge=host.Database.AddStarterVessel(103,shore+Vector3.right*1600);bridge.PrefabIndex=90;
        bridge.OwnerCrewId=sourceRecord.CrewId;
        Pose(actor,shore+Vector3.right*800);
        host.StepClustering(host.ClockMs+500,true);
        var bridgeLease=AcquireScopedLease(host,wire,90,bridge.BoatIndex);
        Motion(source,bridge,bridgeLease);
        Pose(actor,shore+Vector3.right*800);Pose(source,local,sourceBoat);Pose(target,local,targetBoat);Motion(target,targetBoat,targetLease);
        Assert(host.CanPublishScopedVessel(source,bridge.BoatIndex)&&bridge.SimState==VesselSimState.Simulated,
            "bridge fixture had a real independently stamped leader");
        Guid bridgeOp=AdminWorkbenchWire.NewOperationId(run);
        Assert(Request(AdminWorkbenchPhase.Prepare,AdminDeckTeleportWire.Action,bridgeOp,payload:target.PlayerId.ToByteArray()).Code==AdminWorkbenchCode.Conflict&&
            !actor.AdminDeckTravelFence&&bridge.SimState==VesselSimState.Simulated&&host.CanPublishScopedVessel(source,bridge.BoatIndex),
            "source bridge cannot lose a hull through admin staging");
        bridge.IsStored=true;Pose(actor,shore);host.StepClustering(host.ClockMs+500,true);Refresh();
        freezeCount=wire.Sent.Count(p=>p.Msg is VesselHandoverFreezeMsg);
        var success=Start();
        var beforeLanding=Index();
        // A fresh target pose alone cannot authorize move; a scoped sample
        // from the original destination producer still has to advance.
        Pose(target,local,targetBoat);Pump();
        Assert(!Since(beforeLanding,actor.SessionId).Any(e=>AdminDeckTeleportWire.ReadDirective(e,out var next)&&next.Phase==2),"old motion head cannot authorize new physical landing");
        Motion(source,sourceBoat,sourceLease);Motion(target,targetBoat,targetLease);Pump();
        Assert(Since(beforeLanding,actor.SessionId).Any(e=>AdminDeckTeleportWire.ReadDirective(e,out var next)&&next.Phase==2&&next.Token==success.move.Token),
            "signed current stamped producer and target authorize phase 2");
        ScopedSend(host,actor.SessionId,AdminDeckTeleportWire.Ack(success.move.Token,true,near,Quaternion.identity));
        Assert(!actor.AdminDeckTravelFence&&actorRecord.SupportKind==SupportAnchorKind.Vessel&&actorRecord.SupportVesselId==targetBoat.VesselId&&
            actorRecord.SupportPos==near&&targetRecord.SupportPos==local,"only operator's exact hull-local pose committed, normal save boundary");
        Assert(host.CanPublishScopedVessel(source,sourceBoat.BoatIndex)&&host.CanPublishScopedVessel(target,targetBoat.BoatIndex)&&
            source.Routing.BubbleEpoch==sourceEpoch&&target.Routing.BubbleEpoch==destEpoch&&
            sourceBoat.RealPos==sourcePos&&targetBoat.RealPos==destPos&&cargoS.LocalPos==sourceCargoPos&&cargoT.LocalPos==destCargoPos&&
            cargoS.VesselId==sourceBoat.VesselId&&cargoT.VesselId==targetBoat.VesselId&&
            wire.Sent.Count(p=>p.Msg is VesselHandoverFreezeMsg)==freezeCount,"both original scopes, hulls and cargo continued without handover");
        Assert(Request(AdminWorkbenchPhase.Status,AdminDeckTeleportWire.Action,success.op).Code==AdminWorkbenchCode.Applied,"run-local result only");
    }
}
