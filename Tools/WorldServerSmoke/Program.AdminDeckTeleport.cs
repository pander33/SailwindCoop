using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminDeckTeleport(string root,bool selectVessel=false)
    {
        var cfg=new ServerConfig{WorldId=selectVessel?"admin-vessel-teleport":"admin-deck-teleport",Port=0,ShareMods=false,UseRealStarterWorld=false};
        var a=IdentityCrypto.GenerateIdentity();var b=IdentityCrypto.GenerateIdentity();var c=IdentityCrypto.GenerateIdentity();
        cfg.AdminIds.Add(a.PlayerId.ToString("N"));
        var tx=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),tx,cfg);
        uint an=AuthenticateModClient(host,tx,91,a,"Admin",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(h,o)=>h.AdminWorkbenchV1=o.AdminWorkbenchV1);
        uint bn=AuthenticateModClient(host,tx,92,b,"Target",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(h,o)=>h.AdminWorkbenchV1=o.AdminWorkbenchV1);
        uint cn=AuthenticateModClient(host,tx,93,c,"Third",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(h,o)=>h.AdminWorkbenchV1=o.AdminWorkbenchV1);
        foreach(uint sid in new uint[]{91,92,93})SendModWireMsg(host,sid,AdminSupportWire.Hello());
        var admin=host.Sessions.ByNetId[an];var target=host.Sessions.ByNetId[bn];var third=host.Sessions.ByNetId[cn];
        Vector3 ap=new Vector3(1500,8,1500),bp=ap+new Vector3(6,0,0),cp=ap+new Vector3(0,0,6),local=new Vector3(2f,1f,2f);
        var vessel=host.Database.AddStarterVessel(101,bp);vessel.PrefabIndex=90;vessel.Rot=Quaternion.identity;
        var targetRecord=host.Database.Players[target.PlayerId];vessel.OwnerCrewId=targetRecord.CrewId;vessel.OriginalOwnerPlayerId=target.PlayerId;
        void Pose(WorldClientSession s,Vector3 pos,bool deck=false)
        {
            var player=host.Database.Players[s.PlayerId];player.HasCompletedInitialSpawn=true;player.SupportSceneKey="AlAnkh";
            SendModWireMsg(host,s.SessionId,new PlayerStateMsg{NetId=s.NetId,Frame=deck?CoordFrame.Boat:CoordFrame.World,BoatIndex=deck?vessel.BoatIndex:(ushort)0,
                Pos=pos,Rot=Quaternion.identity,HeadRot=Quaternion.identity,Tick=s.MirrorPoseTick==long.MinValue?1:s.MirrorPoseTick+1,PoseSequence=s.LastPlayerPoseSequence+1,PoseEpoch=s.PlayerPoseEpoch});
        }
        Pose(admin,ap);Pose(target,bp);Pose(third,cp);
        for(int i=1;i<=16;i++)host.StepClustering(host.ClockMs+6000L+i*500,true);
        Pose(admin,ap);Pose(target,selectVessel?bp:local,!selectVessel);Pose(third,cp);
        Guid run=Guid.Empty;
        AdminWorkbenchReply Request(uint sid,AdminWorkbenchPhase phase,string action="",Guid op=default,Guid preview=default,byte[] payload=null)
        {
            tx.Sent.Clear();
            host.Sessions.ById[sid].AdminWorkbenchBudgetCount=0;
            SendModWireMsg(host,sid,AdminWorkbenchWire.PackRequest(new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=phase,ActionId=action,RunId=phase==AdminWorkbenchPhase.Discover?Guid.Empty:run,OperationId=op,PreviewId=preview,Payload=payload??Array.Empty<byte>()}));
            return tx.Sent.Where(p=>p.SessionId==sid).Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>().Where(p=>p.SubType==AdminWorkbenchWire.ReplySubtype).Select(p=>AdminWorkbenchWire.TryReadReply(p,out var r)?r:null).Single();
        }
        var grant=Request(91,AdminWorkbenchPhase.Discover);run=grant.RunId;
        if(selectVessel)
        {
            const string action=AdminRosterWire.TeleportToVessel;
            Assert(grant.Actions.Contains(action),"operator discovers vessel boarding");
            byte[] Payload()=>AdminRosterWire.EncodeTarget(vessel.VesselId,vessel.Generation);
            AdminWorkbenchReply Preview(uint sid=91)=>Request(sid,AdminWorkbenchPhase.Prepare,action,AdminWorkbenchWire.NewOperationId(run),payload:Payload());
            AdminWorkbenchReply Apply(AdminWorkbenchReply p)=>Request(91,AdminWorkbenchPhase.Apply,action,p.OperationId,p.PreviewId);
            Assert(Preview(92).Code==AdminWorkbenchCode.Denied,"guest cannot board through admin actions");
            vessel.PrivateControls=true;
            Assert(Preview().Code==AdminWorkbenchCode.Conflict,"private foreign vessel is not available");
            vessel.PrivateControls=false;vessel.IsStored=true;
            Assert(Preview().Code==AdminWorkbenchCode.Conflict,"stored vessel is not available");
            vessel.IsStored=false;
            var stale=Preview();
            Assert(stale.Code==AdminWorkbenchCode.Prepared,"preview before vessel replacement: "+stale.Message);
            vessel.Generation++;
            Assert(Apply(stale).Code==AdminWorkbenchCode.Conflict&&admin.PendingTeleportVesselId==Guid.Empty,"generation changes invalidate preview");
            vessel.Generation--;
            var pilotRecord=host.Database.Players[admin.PlayerId];
            var priorCrew=pilotRecord.CrewId;var priorOwner=vessel.OwnerCrewId;
            SendModWireMsg(host,91,new CrewActionRequestMsg{Action=CrewActionKind.TeleportToCrewVessel,TargetVesselId=vessel.VesselId});
            Assert(priorCrew!=priorOwner&&admin.PendingTeleportVesselId==Guid.Empty,"ordinary crew action cannot access a different crew's boat");
            var cancelled=Preview();
            Assert(Apply(cancelled).Code==AdminWorkbenchCode.Pending,"begin cancellable vessel join");
            vessel.PrivateControls=true;
            Pose(admin,local,true);
            Assert(admin.PendingTeleportVesselId==Guid.Empty&&admin.PendingAdminVesselJoin==null&&pilotRecord.SupportKind==SupportAnchorKind.Shore&&
                Request(91,AdminWorkbenchPhase.Status,action,cancelled.OperationId).Code==AdminWorkbenchCode.Conflict,"privacy changed before landing cancels and clears the plan");
            vessel.PrivateControls=false;
            Pose(admin,ap);
            vessel.RealPos=bp+Vector3.right*4500;
            var priorPos=vessel.RealPos;
            var boarding=Preview();
            Assert(boarding.Code==AdminWorkbenchCode.Prepared&&AdminRosterWire.ReadPreview(boarding.Payload).Impact.Contains("#"+vessel.BoatIndex),"preview names selected empty boat: "+boarding.Message);
            Assert(Apply(boarding).Code==AdminWorkbenchCode.Pending&&tx.Sent.Count(p=>p.SessionId==91&&p.Msg is SpawnGrantMsg g&&
                g.VesselId==vessel.VesselId&&g.Generation==vessel.Generation&&g.BoatIndex==vessel.BoatIndex)==1,"one grant for the exact boat");
            Assert(Apply(boarding).Code==AdminWorkbenchCode.Pending&&!tx.Sent.Any(p=>p.Msg is SpawnGrantMsg),"replayed apply cannot move the player twice");
            Pose(admin,ap);
            Assert(pilotRecord.SupportKind==SupportAnchorKind.Shore&&admin.PendingTeleportVesselId==vessel.VesselId,"world pose cannot finish the join");
            Pose(admin,local,true);
            Assert(pilotRecord.SupportVesselId==vessel.VesselId&&admin.PendingAdminVesselJoin==null&&admin.PendingTeleportVesselId==Guid.Empty&&
                Request(91,AdminWorkbenchPhase.Status,action,boarding.OperationId).Code==AdminWorkbenchCode.Applied,"only actual deck pose confirms boarding");
            Assert(pilotRecord.CrewId==priorCrew&&vessel.OwnerCrewId==priorOwner&&vessel.RealPos==priorPos&&target.AboardBoatIndex==0,"crew, vessel and other players unchanged");
            return;
        }
        Assert(grant.Actions.Contains(AdminDeckTeleportWire.Action),"operator discovers deck travel");
        Assert(Request(92,AdminWorkbenchPhase.Prepare,AdminDeckTeleportWire.Action,AdminWorkbenchWire.NewOperationId(run),payload:a.PlayerId.ToByteArray()).Code==AdminWorkbenchCode.Denied,"guest denied");
        (Guid op,AdminWorkbenchReply prep) Prepare(){
            Guid op=AdminWorkbenchWire.NewOperationId(run);
            return (op,Request(91,AdminWorkbenchPhase.Prepare,AdminDeckTeleportWire.Action,op,payload:target.PlayerId.ToByteArray()));
        }
        (Guid op,AdminDeckTeleportWire.Directive move) Start(){
            var p=Prepare();
            Assert(p.prep.Code==AdminWorkbenchCode.Prepared,"deck prepare: "+p.prep.Message);
            var apply=Request(91,AdminWorkbenchPhase.Apply,AdminDeckTeleportWire.Action,p.op,p.prep.PreviewId);
            Assert(apply.Code==AdminWorkbenchCode.Pending,"native deck proof pending: "+apply.Message);
            var packet=tx.Sent.Where(x=>x.SessionId==91).Select(x=>x.Msg).OfType<WorldAdminEnvelopeMsg>().Single(m=>m.SubType==AdminDeckTeleportWire.DirectiveSubtype);
            Assert(AdminDeckTeleportWire.ReadDirective(packet,out var d)&&d.Vessel==vessel.VesselId&&d.Generation==vessel.Generation&&d.Target==local,"exact signed destination/deck frame");
            Assert(!tx.Sent.Any(x=>x.Msg is SpawnGrantMsg),"not a crew/spawn grant");
            if(d.Remote){
                Assert(d.Phase==1&&admin.AdminDeckTravelBoatIndex==0,"phase 1 is only source freeze/drain");
                var before=admin.Routing.RealPos;
                ScopedSend(host,91,AdminDeckTeleportWire.Drain(d.Token),PeerExt.InteractiveChannel);
                Assert(admin.AdminDeckTravelBoatIndex==0&&admin.Routing.RealPos==before,"one ordered barrier cannot move routing");
                ScopedSend(host,91,AdminDeckTeleportWire.Drain(d.Token),PeerExt.MarketChannel);
                Assert(admin.Routing.RealPos==before,"true player position remains source throughout staged interests");
            }
            return(p.op,d);
        }
        vessel.PrivateControls=true;
        Assert(Prepare().prep.Code==AdminWorkbenchCode.Conflict,"private foreign vessel not accessible by operator teleport");
        vessel.PrivateControls=false;
        var record=host.Database.Players[admin.PlayerId];
        Vector3 near=local+Vector3.right*2f;
        Guid flightOp=AdminWorkbenchWire.NewOperationId(run);
        var flightPreview=Request(91,AdminWorkbenchPhase.Prepare,AdminFreeBodyFlightWire.Fly,flightOp,payload:AdminBodyFlightWire.Point(admin.Routing.RealPos));
        Assert(flightPreview.Code==AdminWorkbenchCode.Prepared,"flight preview before deck travel");
        var deckPreview=Prepare();Assert(deckPreview.prep.Code==AdminWorkbenchCode.Prepared,"deck preview before flight");
        Assert(Request(91,AdminWorkbenchPhase.Apply,AdminFreeBodyFlightWire.Fly,flightOp,flightPreview.PreviewId).Code==AdminWorkbenchCode.Applied,"flight starts");
        Assert(Prepare().prep.Code==AdminWorkbenchCode.Conflict&&
            Request(91,AdminWorkbenchPhase.Apply,AdminDeckTeleportWire.Action,deckPreview.op,deckPreview.prep.PreviewId).Code==AdminWorkbenchCode.Conflict,
            "flight owns native body until chosen landing proof; deck prepare/stale apply blocked");
        Pose(admin,ap);
        SendModWireMsg(host,91,AdminFreeBodyFlightWire.Support(flightOp,admin.SessionId,admin.PlayerPoseEpoch,admin.LastPlayerPoseSequence,0,true));
        Assert(admin.AdminFreeBodyFlight==null&&record.SupportPos==ap,"actual chosen landing releases flight protection");
        flightOp=AdminWorkbenchWire.NewOperationId(run);
        flightPreview=Request(91,AdminWorkbenchPhase.Prepare,AdminFreeBodyFlightWire.Fly,flightOp,payload:AdminBodyFlightWire.Point(ap));
        Assert(flightPreview.Code==AdminWorkbenchCode.Prepared,"ready to fly after landing");
        var refused=Start();
        tx.Sent.Clear();
        foreach(var req in new[]{
            new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,ActionId=AdminFreeBodyFlightWire.Noclip,RunId=run,OperationId=AdminWorkbenchWire.NewOperationId(run),RequestId=Guid.NewGuid()},
            new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,ActionId=AdminFreeBodyFlightWire.Fly,RunId=run,OperationId=flightOp,PreviewId=flightPreview.PreviewId,RequestId=Guid.NewGuid()}})
            SendModWireMsg(host,91,AdminWorkbenchWire.PackRequest(req));
        Assert(admin.AdminFreeBodyFlight==null&&admin.AdminDirectTeleportPending&&!tx.Sent.Any(p=>p.Msg is WorldAdminEnvelopeMsg m&&m.SubType==AdminWorkbenchWire.ReplySubtype),
            "pending deck teleport ignores new noclip preview and stale flight apply");
        var wire=AdminDeckTeleportWire.PackDirective(refused.move);
        for(int i=0;i<wire.Payload.Length;i++)Assert(!AdminDeckTeleportWire.ReadDirective(new WorldAdminEnvelopeMsg{SubType=wire.SubType,Payload=wire.Payload.Take(i).ToArray()},out _),"truncated directive "+i);
        var ack=AdminDeckTeleportWire.Ack(refused.move.Token,true,near,Quaternion.identity);
        for(int i=0;i<ack.Payload.Length;i++)Assert(!AdminDeckTeleportWire.ReadAck(new WorldAdminEnvelopeMsg{SubType=ack.SubType,Payload=ack.Payload.Take(i).ToArray()},out _,out _,out _,out _),"truncated ack "+i);
        SendModWireMsg(host,91,AdminDeckTeleportWire.Ack(refused.move.Token,false,Vector3.zero,Quaternion.identity));
        Assert(record.SupportKind==SupportAnchorKind.Shore&&record.SupportPos==ap,"refusal leaves actor anchor");
        var wrong=Start();
        SendModWireMsg(host,92,AdminDeckTeleportWire.Ack(wrong.move.Token,true,near,Quaternion.identity));
        Assert(record.SupportKind==SupportAnchorKind.Shore&&admin.AdminDirectTeleportPending,"different actor ack ignored");
        SendModWireMsg(host,91,AdminDeckTeleportWire.Ack(wrong.move.Token,true,local+Vector3.right*40f,Quaternion.identity));
        Assert(record.SupportKind==SupportAnchorKind.Shore&&!admin.AdminDirectTeleportPending,"unbounded landing rejected");
        var occupied=Start();
        Pose(third,near,true);
        SendModWireMsg(host,91,AdminDeckTeleportWire.Ack(occupied.move.Token,true,near,Quaternion.identity));
        Assert(record.SupportKind==SupportAnchorKind.Shore&&!admin.AdminDirectTeleportPending,"other real avatar prevents overlapping deck landing");
        Pose(third,cp);
        var changed=Start();
        vessel.Generation++;
        SendModWireMsg(host,91,AdminDeckTeleportWire.Ack(changed.move.Token,true,near,Quaternion.identity));
        Assert(record.SupportKind==SupportAnchorKind.Shore&&!admin.AdminDirectTeleportPending,"new generation cannot reuse previous landing");
        Pose(target,local,true);
        var moved=Start();
        uint epoch=admin.PlayerPoseEpoch,te=target.PlayerPoseEpoch,ce=third.PlayerPoseEpoch;
        var crew=record.CrewId;var owner=vessel.OwnerCrewId;var required=host.Database.RequiredDurableFeatures;
        Pose(admin,near,true);Assert(record.SupportKind==SupportAnchorKind.Shore,"ordinary pose cannot bypass pending proof");
        SendModWireMsg(host,91,AdminDeckTeleportWire.Ack(moved.move.Token,true,near,Quaternion.identity));
        Assert(record.SupportKind==SupportAnchorKind.Vessel&&record.SupportVesselId==vessel.VesselId&&record.SupportPos==near&&admin.PlayerPoseEpoch!=epoch,"exact local actor-only arrival");
        Assert(record.CrewId==crew&&vessel.OwnerCrewId==owner&&targetRecord.SupportPos==local&&target.PlayerPoseEpoch==te&&third.PlayerPoseEpoch==ce,"no target, crew or ship mutation");
        Assert(host.Database.RequiredDurableFeatures==required,"no new durable layout");
        uint committed=admin.PlayerPoseEpoch;
        SendModWireMsg(host,91,AdminDeckTeleportWire.Ack(moved.move.Token,true,near,Quaternion.identity));
        Assert(admin.PlayerPoseEpoch==committed,"duplicate ack not a second move");
        Assert(Request(91,AdminWorkbenchPhase.Status,AdminDeckTeleportWire.Action,moved.op).Code==AdminWorkbenchCode.Applied,"technical run receipt resolves arrival");
        // Source is on the same real deck: the ordinary first new-epoch pose is
        // accepted immediately, and a second verified movement need not disembark.
        Pose(admin,near,true);Pose(target,local,true);
        var onDeck=Start();
        Assert(onDeck.move.SourceVessel==vessel.VesselId&&onDeck.move.Source==near,"deck source has exact hull-local anchor");
        SendModWireMsg(host,91,AdminDeckTeleportWire.Ack(onDeck.move.Token,true,local+Vector3.left*2f,Quaternion.identity));
        Assert(record.SupportPos==local+Vector3.left*2f,"same-hull movement accepted");
        Pose(admin,local+Vector3.left*2f,true);
        // Settle an independent source bubble. The actor never becomes its
        // simulation producer, and destination movement has a genuine current
        // vessel-motion head from the independently established target leader.
        var far=ap+new Vector3(8000,0,8000);
        long step=host.ClockMs+12000;
        void Settle(){for(int i=0;i<36;i++){step+=500;host.StepClustering(step,true);}}
        Pose(third,far);Settle();Pose(third,far);
        Pose(admin,far+Vector3.right*3f);Settle();
        Pose(admin,far+Vector3.right*3f);Pose(third,far);Pose(target,local,true);
        var source=host.Clusterer.CurrentBubbles[admin.Routing.BubbleId];var destination=host.Clusterer.CurrentBubbles[target.Routing.BubbleId];
        Assert(source.BubbleId!=destination.BubbleId&&destination.LeaderNetId==target.NetId,"separate destination bubble");
        if(source.LeaderNetId==admin.NetId)
        {
            Assert(Prepare().prep.Code==AdminWorkbenchCode.Conflict,"source leader cannot leave its own simulation");
            // Use the existing explicit volunteer-yield election seam to make
            // this fixture deterministic independently of previous bubble lineage.
            admin.AdminBodyYieldUntil=host.ClockMs+120000;third.AdminBodyFlightReceiver=true;
            Settle();admin.AdminBodyYieldUntil=0;
            Pose(admin,far+Vector3.right*3f);Pose(third,far);Pose(target,local,true);
        }
        source=host.Clusterer.CurrentBubbles[admin.Routing.BubbleId];destination=host.Clusterer.CurrentBubbles[target.Routing.BubbleId];
        Assert(source.BubbleId!=destination.BubbleId&&source.LeaderNetId==third.NetId&&destination.LeaderNetId==target.NetId,
            "two independently led bubbles for remote staging: source="+source.BubbleId+"/"+source.LeaderNetId+" dest="+destination.BubbleId+"/"+destination.LeaderNetId);
                // Create the destination hull under its established independent
        // leader, rather than leaving the previous simulated mock hull in a
        // handover whose client final snapshot this test cannot publish.
        Pose(target,bp);vessel.IsStored=true;
        vessel=host.Database.AddStarterVessel(103,bp);vessel.PrefabIndex=90;
        vessel.Rot=Quaternion.identity;vessel.OwnerCrewId=owner;vessel.OriginalOwnerPlayerId=target.PlayerId;
        Settle();Pose(admin,far+Vector3.right*3f);Pose(third,far);Pose(target,local,true);
        var motion=typeof(WorldServerHost).GetMethod("ApplyVesselPoseSample",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic);
        var sourceEnum=typeof(WorldServerHost).GetNestedType("VesselPoseSource",System.Reflection.BindingFlags.NonPublic);
        long motionTick=100;
        void Motion(){motion.Invoke(host,new object[]{vessel,target.NetId,++motionTick,Enum.Parse(sourceEnum,"Checkpoint"),
            vessel.RealPos,vessel.Rot,Vector3.zero,(Vector3?)null});}
        Motion();
        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        bool Gate(string name,params object[] args)=>(bool)typeof(WorldServerHost).GetMethod(name,flags).Invoke(host,args);
        Assert(Gate("DeckActorClear",admin,true,false),"remote source actor clear: mirror="+admin.HasMirrorPose+" yield="+admin.AdminBodyYieldUntil+" relocating="+admin.IsRelocating);
        Assert(Gate("TryDeckAnchor",target,null,Vector3.zero),"remote target deck anchor");
        Assert(Gate("StableDeckLeader",third,third.Routing.BubbleId,true),"remote source leader: degraded="+third.DegradedHost);
        Assert(Gate("StableDeckLeader",target,target.Routing.BubbleId,true),"remote destination leader: degraded="+target.DegradedHost);
        Assert(Gate("FreshDeckMotion",vessel,target),"remote target motion receipt");
        void PumpDeck()=>typeof(WorldServerHost).GetMethod("TickAdminDeckTeleports",flags).Invoke(host,new object[]{host.ClockMs});
        var original=record.SupportPos;
        var boatPosition=vessel.RealPos;var boatRotation=vessel.Rot;uint boatGeneration=vessel.Generation;
        var cargo=new ItemRecord{ItemId=8997,PrefabIndex=1,Placement=ItemPlacementKind.VesselDeck,VesselId=vessel.VesselId,OwnerCrewId=owner,
            OwnerPlayerId=target.PlayerId,LocalPos=new Vector3(3,1,1)};
        host.Database.Items.Add(cargo.ItemId,cargo);var cargoPosition=cargo.LocalPos;uint cargoRevision=cargo.ItemRevision;
        var remote=Start();
        Assert(remote.move.Remote&&admin.AdminDeckTravelBoatIndex==vessel.BoatIndex&&record.SupportKind==SupportAnchorKind.Shore&&
            record.SupportPos==original&&admin.Routing.BubbleId==target.Routing.BubbleId,"routing prewarm is not a canonical anchor write");
        record.Currencies[0]=100;
        ScopedSend(host,91,new WalletDeltaMsg{Seq=1,Delta=new[]{-7,0,0,0}},PeerExt.MarketChannel);
        Assert(record.Currencies[0]==100,"delayed personal market write is denied in temporary destination scope");
        SendModWireMsg(host,91,AdminDeckTeleportWire.Ack(remote.move.Token,false,Vector3.zero,Quaternion.identity));
        Assert(admin.AdminDeckTravelFence&&admin.AdminDirectTeleportPending,"return holds input and ingress until source membership is restored");
        PumpDeck();
        Assert(admin.AdminDeckTravelBoatIndex==0&&!admin.AdminDirectTeleportPending&&record.SupportPos==original&&admin.Routing.RealPos==original,
            "remote refusal restores original source routing and anchor");
        Assert(admin.Routing.BubbleId==third.Routing.BubbleId,"return completed in actual source bubble before result");
        ScopedSend(host,91,new WalletDeltaMsg{Seq=1,Delta=new[]{-7,0,0,0}},PeerExt.MarketChannel);
        Assert(record.Currencies[0]==93,"normal market mutation resumes after source authority returns");
        Settle();Pose(admin,original);Pose(third,far);Pose(target,local,true);Motion();
        var staleTarget=Start();
        Pose(target,local+Vector3.forward*3f,true);Motion();
        SendModWireMsg(host,91,AdminDeckTeleportWire.Ack(staleTarget.move.Token,true,near,Quaternion.identity));PumpDeck();
        Assert(admin.AdminDeckTravelBoatIndex==0&&!admin.AdminDirectTeleportPending&&record.SupportPos==original&&admin.Routing.RealPos==original,
            "remote target movement invalidates the grant and restores source");
        Settle();Pose(admin,original);Pose(third,far);Pose(target,local,true);Motion();
        var blockedCrew=Start();
        SendModWireMsg(host,91,new CrewActionRequestMsg{Action=CrewActionKind.TeleportToCrewVessel,TargetVesselId=vessel.VesselId});
        Assert(admin.PendingTeleportVesselId==Guid.Empty&&admin.AdminDeckTravelBoatIndex==vessel.BoatIndex,
            "ordinary crew command cannot supersede active admin travel");
        SendModWireMsg(host,91,AdminDeckTeleportWire.Ack(blockedCrew.move.Token,false,Vector3.zero,Quaternion.identity));PumpDeck();
        Settle();Pose(admin,original);Pose(third,far);Pose(target,local,true);Motion();
        var remoteOk=Start();
        Pose(target,local,true);Motion(); // fresh pose in post-membership epoch
        tx.Sent.Clear();PumpDeck();
        Assert(tx.Sent.Where(p=>p.SessionId==91).Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>()
            .Any(m=>AdminDeckTeleportWire.ReadDirective(m,out var projected)&&projected.Phase==2&&projected.Token==remoteOk.move.Token),
            "native landing authorized only after staged proof");
        SendModWireMsg(host,91,AdminDeckTeleportWire.Ack(remoteOk.move.Token,true,near,Quaternion.identity));
        Assert(record.SupportKind==SupportAnchorKind.Vessel&&record.SupportVesselId==vessel.VesselId&&record.SupportPos==near&&
            admin.AdminDeckTravelBoatIndex==0&&!admin.AdminDirectTeleportPending,"fresh remote native landing commits only actor exact deck anchor");
        Assert(host.Clusterer.CurrentBubbles[target.Routing.BubbleId].LeaderNetId==target.NetId&&
            host.Clusterer.CurrentBubbles[third.Routing.BubbleId].LeaderNetId==third.NetId&&vessel.OwnerCrewId==owner&&record.CrewId==crew,
            "remote travel preserves independent leaders and ownership");
        Assert(third.Routing.RealPos==far&&host.Database.Players[third.PlayerId].SupportPos==far&&
            vessel.RealPos==boatPosition&&vessel.Rot==boatRotation&&vessel.Generation==boatGeneration&&
            cargo.LocalPos==cargoPosition&&cargo.ItemRevision==cargoRevision&&cargo.VesselId==vessel.VesselId&&
            cargo.OwnerPlayerId==target.PlayerId,"source observer, boat and identified deck cargo unchanged");
        // A later operation with a target that actually disconnects must
        // discard the staged interest and reject any already queued proof.
        Pose(admin,original);Settle();Pose(admin,original);Pose(third,far);Pose(target,local,true);Motion();
        if(host.Clusterer.CurrentBubbles[admin.Routing.BubbleId].LeaderNetId==admin.NetId){
            admin.AdminBodyYieldUntil=host.ClockMs+120000;third.AdminBodyFlightReceiver=true;
            Settle();admin.AdminBodyYieldUntil=0;Pose(admin,original);Pose(third,far);Pose(target,local,true);Motion();
        }
        var departed=Start();
        host.OnPeerDisconnected(target.SessionId,"deck-teleport-target-left");
        SendModWireMsg(host,91,AdminDeckTeleportWire.Ack(departed.move.Token,true,near,Quaternion.identity));PumpDeck();
        Assert(admin.AdminDeckTravelBoatIndex==0&&!admin.AdminDirectTeleportPending&&record.SupportPos==original&&
            admin.Routing.RealPos==original&&record.SupportKind==SupportAnchorKind.Shore,"target disconnect restores original route and ignores late proof");
    }
}
