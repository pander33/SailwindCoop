using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminDirectTeleport(string root)
    {
        var cfg=new ServerConfig{WorldId="admin-direct-player-teleport",Port=0,ShareMods=false,UseRealStarterWorld=false};
        var a=IdentityCrypto.GenerateIdentity();var b=IdentityCrypto.GenerateIdentity();var c=IdentityCrypto.GenerateIdentity();
        cfg.AdminIds.Add(a.PlayerId.ToString("N"));
        var tx=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),tx,cfg);
        uint an=AuthenticateModClient(host,tx,91,a,"Admin",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(h,o)=>h.AdminWorkbenchV1=o.AdminWorkbenchV1);
        uint bn=AuthenticateModClient(host,tx,92,b,"Target",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(h,o)=>h.AdminWorkbenchV1=o.AdminWorkbenchV1);
        // A pre-Workbench peer in the same scene keeps its normal pose path.
        uint cn=AuthenticateModClient(host,tx,93,c,"Third",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(h,o)=>h.AdminWorkbenchV1=false);
        Assert(an>1&&bn>1&&cn>1,"signed peers playing");
        foreach(uint sid in new uint[]{91,92,93})SendModWireMsg(host,sid,AdminSupportWire.Hello());
        var admin=host.Sessions.ByNetId[an];var target=host.Sessions.ByNetId[bn];var third=host.Sessions.ByNetId[cn];
        Vector3 ap=new Vector3(1500,8,1500),bp=ap+new Vector3(6,0,0),cp=ap+new Vector3(0,0,6);
        void Pose(WorldClientSession s,Vector3 pos){
            var player=host.Database.Players[s.PlayerId];player.HasCompletedInitialSpawn=true;player.SupportSceneKey="AlAnkh";
            SendModWireMsg(host,s.SessionId,new PlayerStateMsg{NetId=s.NetId,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity,Tick=s.MirrorPoseTick==long.MinValue?1:s.MirrorPoseTick+1,PoseSequence=s.LastPlayerPoseSequence+1,PoseEpoch=s.PlayerPoseEpoch});
        }
        Pose(admin,ap);Pose(target,bp);Pose(third,cp);host.StepClustering(host.ClockMs+6000,true);Pose(admin,ap);Pose(target,bp);Pose(third,cp);
        Guid run=Guid.Empty;
        AdminWorkbenchReply Request(uint sid,AdminWorkbenchPhase phase,string action="",Guid op=default,Guid preview=default,byte[] payload=null){
            tx.Sent.Clear();
            var peer=host.Sessions.ByNetId.Values.Single(p=>p.SessionId==sid);peer.AdminWorkbenchBudgetCount=0; // fixtures exercise authority, not ingress rate
            SendModWireMsg(host,sid,AdminWorkbenchWire.PackRequest(new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=phase,ActionId=action,RunId=phase==AdminWorkbenchPhase.Discover?Guid.Empty:run,OperationId=op,PreviewId=preview,Payload=payload??Array.Empty<byte>()}));
            return tx.Sent.Where(p=>p.SessionId==sid).Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>().Where(p=>p.SubType==AdminWorkbenchWire.ReplySubtype).Select(p=>AdminWorkbenchWire.TryReadReply(p,out var r)?r:null).Single();
        }
        var grant=Request(91,AdminWorkbenchPhase.Discover);run=grant.RunId;
        Assert(grant.Actions.Contains(AdminPlayerTeleportWire.Action),"actual operator discovers direct self-teleport");
        var listed=Request(91,AdminWorkbenchPhase.Query,"support.players",payload:AdminRosterWire.EncodeQuery(0,4));
        Assert(AdminRosterWire.ReadPlayers(listed.Payload).Rows.Any(row=>row.Id==c.PlayerId),"old negotiated peer listed as passive target");
        Assert(Request(91,AdminWorkbenchPhase.Prepare,"support.notice",AdminWorkbenchWire.NewOperationId(run),
            payload:AdminSupportWire.Notice(c.PlayerId,"Test",false,false)).Code==AdminWorkbenchCode.Conflict,
            "old passive target has not gained support messaging capability");
        Assert(Request(92,AdminWorkbenchPhase.Prepare,AdminPlayerTeleportWire.Action,AdminWorkbenchWire.NewOperationId(run),payload:a.PlayerId.ToByteArray()).Code==AdminWorkbenchCode.Denied,"ordinary guest cannot request direct teleport");
        (Guid op,AdminWorkbenchReply prep) Prepare(Guid id){
            Guid op=AdminWorkbenchWire.NewOperationId(run);return (op,Request(91,AdminWorkbenchPhase.Prepare,AdminPlayerTeleportWire.Action,op,payload:id.ToByteArray()));
        }
        (Guid op,AdminPlayerTeleportWire.Directive move) Start(){
            var p=Prepare(target.PlayerId);
            Assert(p.prep.Code==AdminWorkbenchCode.Prepared,"direct local shore preview: "+p.prep.Message);
            var apply=Request(91,AdminWorkbenchPhase.Apply,AdminPlayerTeleportWire.Action,p.op,p.prep.PreviewId);
            Assert(apply.Code==AdminWorkbenchCode.Pending,"commit waits for native safe landing: "+apply.Message);
            var packet=tx.Sent.Where(x=>x.SessionId==91).Select(x=>x.Msg).OfType<WorldAdminEnvelopeMsg>().Single(m=>m.SubType==AdminPlayerTeleportWire.DirectiveSubtype);
            Assert(AdminPlayerTeleportWire.ReadDirective(packet,out var d)&&d.TargetNetId==bn&&d.Target==bp,"exact target witness");
            Assert(!tx.Sent.Any(x=>x.SessionId!=91&&x.Msg is WorldAdminEnvelopeMsg m&&m.SubType==AdminPlayerTeleportWire.DirectiveSubtype),"only actor receives directive");
            Assert(admin.Routing.RealPos==ap&&target.Routing.RealPos==bp&&third.Routing.RealPos==cp,"preview and apply do not move anyone");
            return (p.op,d);
        }
        // Combined flight/teleport handoff: a normal chosen landing survives,
        // pending flight and native relocation cannot own the body concurrently.
        (Guid op,AdminWorkbenchReply prep) FlightPreview(){
            Guid op=AdminWorkbenchWire.NewOperationId(run);
            return(op,Request(91,AdminWorkbenchPhase.Prepare,AdminFreeBodyFlightWire.Fly,op,payload:AdminBodyFlightWire.Point(admin.Routing.RealPos)));
        }
        var flight=FlightPreview();
        var staleTravel=Prepare(target.PlayerId);
        Assert(flight.prep.Code==AdminWorkbenchCode.Prepared&&staleTravel.prep.Code==AdminWorkbenchCode.Prepared,"independent previews do not acquire native control");
        Assert(Request(91,AdminWorkbenchPhase.Apply,AdminFreeBodyFlightWire.Fly,flight.op,flight.prep.PreviewId).Code==AdminWorkbenchCode.Applied,"flight acquired");
        Assert(Prepare(target.PlayerId).prep.Code==AdminWorkbenchCode.Conflict&&
            Request(91,AdminWorkbenchPhase.Apply,AdminPlayerTeleportWire.Action,staleTravel.op,staleTravel.prep.PreviewId).Code==AdminWorkbenchCode.Conflict,
            "active or settling character flight blocks direct teleport, including stale travel preview");
        var chosen=ap+Vector3.right;Pose(admin,chosen);
        SendModWireMsg(host,91,AdminFreeBodyFlightWire.Support(flight.op,admin.SessionId,admin.PlayerPoseEpoch,admin.LastPlayerPoseSequence,0,true));
        Assert(admin.AdminFreeBodyFlight==null&&admin.Routing.RealPos==chosen&&host.Database.Players[admin.PlayerId].SupportPos==chosen,
            "Home settles at chosen support, not departure");
        ap=chosen;
        var staleFlight=FlightPreview();Assert(staleFlight.prep.Code==AdminWorkbenchCode.Prepared,"flight preview after touchdown");
        var travelWhileBlockingFlight=Start();
        tx.Sent.Clear();
        foreach(var req in new[]{
            new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,ActionId=AdminFreeBodyFlightWire.Fly,RunId=run,OperationId=AdminWorkbenchWire.NewOperationId(run),RequestId=Guid.NewGuid(),Payload=AdminBodyFlightWire.Point(chosen)},
            new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,ActionId=AdminFreeBodyFlightWire.Fly,RunId=run,OperationId=staleFlight.op,PreviewId=staleFlight.prep.PreviewId,RequestId=Guid.NewGuid()}})
            SendModWireMsg(host,91,AdminWorkbenchWire.PackRequest(req));
        Assert(admin.AdminFreeBodyFlight==null&&admin.AdminDirectTeleportPending&&!tx.Sent.Any(p=>p.Msg is WorldAdminEnvelopeMsg m&&m.SubType==AdminWorkbenchWire.ReplySubtype),
            "native travel ingress ignores new or previously previewed flight");
        SendModWireMsg(host,91,AdminPlayerTeleportWire.Ack(travelWhileBlockingFlight.move.Token,false,Vector3.zero));
        Assert(!admin.AdminDirectTeleportPending&&FlightPreview().prep.Code==AdminWorkbenchCode.Prepared&&admin.Routing.RealPos==chosen,
            "native refusal returns chosen support and releases flight interlock");
        // Explicit direct action has no automatic pier fallback, does not
        // change normal vessel join eligibility and cannot name an unloaded pose.
        Pose(target,bp+new Vector3(100,0,0));
        Assert(Prepare(target.PlayerId).prep.Code==AdminWorkbenchCode.Conflict,"distant target refused");
        Pose(target,bp);
        target.AboardBoatIndex=10;host.Database.Players[target.PlayerId].SupportKind=SupportAnchorKind.Vessel;
        Assert(Prepare(target.PlayerId).prep.Code==AdminWorkbenchCode.Conflict,"deck target refused, ordinary crew rule untouched");
        Pose(target,bp);
        var first=Start();
        Vector3 near=bp+new Vector3(2,0,0);
        SendModWireMsg(host,92,AdminPlayerTeleportWire.Ack(first.move.Token,true,near));
        Assert(admin.Routing.RealPos==ap,"target cannot acknowledge actor relocation");
        target.AdvancePlayerPoseEpoch();Pose(target,bp);
        SendModWireMsg(host,91,AdminPlayerTeleportWire.Ack(first.move.Token,true,near));
        Assert(admin.Routing.RealPos==ap&&host.Database.Players[admin.PlayerId].SupportPos==ap,"changed target refused before WAL");
        var second=Start();
        SendModWireMsg(host,91,AdminPlayerTeleportWire.Ack(second.move.Token,true,bp+new Vector3(30,0,0)));
        Assert(admin.Routing.RealPos==ap,"far candidate refused");
        var noNative=Start();
        SendModWireMsg(host,91,AdminPlayerTeleportWire.Ack(noNative.move.Token,false,Vector3.zero));
        Assert(admin.Routing.RealPos==ap&&host.Database.Players[admin.PlayerId].SupportPos==ap,"native refusal leaves original anchor");
        var revoked=Start();
        host.Identity.RevokeAdmin(a.PlayerId.ToString("N"));host.Identity.GrantAdmin(a.PlayerId.ToString("N"));
        SendModWireMsg(host,91,AdminPlayerTeleportWire.Ack(revoked.move.Token,true,near));
        Assert(admin.Routing.RealPos==ap,"role revoke/regrant cannot restore a previous native authorization");
        run=Request(91,AdminWorkbenchPhase.Discover).RunId;
        var dropped=Start();
        host.OnPeerDisconnected(target.SessionId,"teleport-test-target-left");
        SendModWireMsg(host,91,AdminPlayerTeleportWire.Ack(dropped.move.Token,true,near));
        Assert(admin.Routing.RealPos==ap,"disconnected target abandons actor move");
        bn=AuthenticateModClient(host,tx,94,b,"Target",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(h,o)=>h.AdminWorkbenchV1=o.AdminWorkbenchV1);
        SendModWireMsg(host,94,AdminSupportWire.Hello());target=host.Sessions.ByNetId[bn];
        Pose(admin,ap);Pose(target,bp);Pose(third,cp);host.StepClustering(host.ClockMs+6000,true);Pose(admin,ap);Pose(target,bp);Pose(third,cp);
        var timeout=Start();
        System.Threading.Thread.Sleep(5200);host.Tick(host.ClockMs+100);
        SendModWireMsg(host,91,AdminPlayerTeleportWire.Ack(timeout.move.Token,true,near));
        Assert(admin.Routing.RealPos==ap&&!admin.AdminDirectTeleportPending,"timeout abandons actor move, no late commit");
        Pose(admin,ap);Pose(target,bp);Pose(third,cp);host.StepClustering(host.ClockMs+6000,true);Pose(admin,ap);Pose(target,bp);Pose(third,cp);
        var occupied=Start();
        Pose(third,near);
        SendModWireMsg(host,91,AdminPlayerTeleportWire.Ack(occupied.move.Token,true,near));
        Assert(admin.Routing.RealPos==ap&&!admin.AdminDirectTeleportPending,"fresh third avatar occupies otherwise valid landing");
        Pose(third,cp);
        // Both independently authorized operators nominate the same currently
        // clear point near an old passive target. First commits; second sees
        // committed routing even before the first publishes fresh mirror pose.
        host.Identity.GrantAdmin(b.PlayerId.ToString("N"));
        run=Request(91,AdminWorkbenchPhase.Discover).RunId;
        host.Database.Players[third.PlayerId].SupportSceneKey="Aestrin"; // stale join hint, native witness is current
        var pa=Prepare(third.PlayerId);
        Assert(pa.prep.Code==AdminWorkbenchCode.Prepared,"old player and stale saved region are valid passive target");
        var ob=AdminWorkbenchWire.NewOperationId(run);
        var pb= Request(94,AdminWorkbenchPhase.Prepare,AdminPlayerTeleportWire.Action,ob,payload:c.PlayerId.ToByteArray());
        Assert(pb.Code==AdminWorkbenchCode.Prepared,"other admin independently previewed same target");
        Assert(Request(91,AdminWorkbenchPhase.Apply,AdminPlayerTeleportWire.Action,pa.op,pa.prep.PreviewId).Code==AdminWorkbenchCode.Pending,"first native stage waiting");
        var da=tx.Sent.Where(x=>x.SessionId==91).Select(x=>x.Msg).OfType<WorldAdminEnvelopeMsg>().Single(m=>m.SubType==AdminPlayerTeleportWire.DirectiveSubtype);
        Assert(AdminPlayerTeleportWire.ReadDirective(da,out var ma),"first exact directive");
        Assert(Request(94,AdminWorkbenchPhase.Apply,AdminPlayerTeleportWire.Action,ob,pb.PreviewId).Code==AdminWorkbenchCode.Pending,"second native stage waiting");
        var db=tx.Sent.Where(x=>x.SessionId==94).Select(x=>x.Msg).OfType<WorldAdminEnvelopeMsg>().Single(m=>m.SubType==AdminPlayerTeleportWire.DirectiveSubtype);
        Assert(AdminPlayerTeleportWire.ReadDirective(db,out var mb),"second exact directive");
        Vector3 common=cp+new Vector3(2,0,0);
        SendModWireMsg(host,94,AdminPlayerTeleportWire.Ack(mb.Token,true,common));
        Assert(target.Routing.RealPos==common&&!target.HasMirrorPose,"first arrival committed before pose broadcast");
        SendModWireMsg(host,91,AdminPlayerTeleportWire.Ack(ma.Token,true,common));
        Assert(admin.Routing.RealPos==ap,"second simultaneous landing does not overlap first");
        // A lossy transport may drop every early new-epoch pose. The
        // bounded fence expires, but a stale previous epoch cannot clear it.
        target.AdminDirectLandingUntil=0;tx.Sent.Clear();
        SendModWireMsg(host,94,new PlayerStateMsg{NetId=bn,Frame=CoordFrame.World,Pos=bp,Rot=Quaternion.identity,Tick=target.MirrorPoseTick+1,PoseSequence=target.LastPlayerPoseSequence+1,PoseEpoch=mb.OldPoseEpoch});
        Assert(target.AwaitingAdminDirectLanding&&target.Routing.RealPos==common&&!tx.Sent.Any(p=>p.Msg is PlayerStateMsg),
            "expired landing fence still refuses old epoch");
        Pose(target,bp);
        Assert(!target.AwaitingAdminDirectLanding&&target.Routing.RealPos==bp&&target.HasMirrorPose&&tx.Sent.Any(p=>p.Msg is PlayerStateMsg pose&&pose.NetId==bn),
            "first lost snapshots cannot permanently wedge new-epoch player poses");
        var layoutBefore=host.Database.RequiredDurableFeatures;
        var actorRecord=host.Database.Players[admin.PlayerId];
        actorRecord.LastVisitedPort=7;
        var wallet=(int[])actorRecord.Currencies.Clone();var belt=(uint[])actorRecord.BeltItemIds.Clone();
        var food=actorRecord.Food;var water=actorRecord.Water;var sleep=actorRecord.Sleep;
        var thirdMove=Start();
        var epoch=admin.PlayerPoseEpoch;var te=target.PlayerPoseEpoch;var ce=third.PlayerPoseEpoch;
        var grantWire=AdminPlayerTeleportWire.PackDirective(thirdMove.move);
        for(int i=0;i<grantWire.Payload.Length;i++)Assert(!AdminPlayerTeleportWire.ReadDirective(new WorldAdminEnvelopeMsg{SubType=grantWire.SubType,Payload=grantWire.Payload.Take(i).ToArray()},out _),"truncated directive "+i);
        var ackWire=AdminPlayerTeleportWire.Ack(thirdMove.move.Token,true,near);
        for(int i=0;i<ackWire.Payload.Length;i++)Assert(!AdminPlayerTeleportWire.ReadAck(new WorldAdminEnvelopeMsg{SubType=ackWire.SubType,Payload=ackWire.Payload.Take(i).ToArray()},out _,out _,out _),"truncated ack "+i);
        SendModWireMsg(host,91,AdminPlayerTeleportWire.Ack(thirdMove.move.Token,true,new Vector3(float.NaN,0,0)));
        Assert(admin.Routing.RealPos==ap&&admin.AdminDirectTeleportPending,"malformed native landing neither commits nor consumes valid lease");
        // Pending actor cannot bypass protocol by submitting a new ordinary pose.
        Pose(admin,near);
        Assert(admin.Routing.RealPos==ap,"pending relocation fences actor's ordinary stale pose");
        tx.Sent.Clear();
        SendModWireMsg(host,91,AdminPlayerTeleportWire.Ack(thirdMove.move.Token,true,near));
        Assert(admin.Routing.RealPos==near&&admin.PlayerPoseEpoch!=epoch&&host.Database.Players[admin.PlayerId].SupportPos==near,"native confirmation commits exact actor point");
        var result=tx.Sent.Where(x=>x.SessionId==91).Select(x=>x.Msg).OfType<WorldAdminEnvelopeMsg>().Single(m=>m.SubType==AdminPlayerTeleportWire.ResultSubtype);
        Assert(AdminPlayerTeleportWire.ReadResult(result,out var token,out var outcome,out var newEpoch)&&token==thirdMove.move.Token&&outcome==1&&newEpoch==admin.PlayerPoseEpoch,
            "only exact actor token receives success and current pose epoch");
        Assert(!tx.Sent.Any(x=>x.SessionId!=91&&x.Msg is WorldAdminEnvelopeMsg m&&m.SubType==AdminPlayerTeleportWire.ResultSubtype),
            "old client and target receive no private projection result");
        for(int i=0;i<result.Payload.Length;i++)Assert(!AdminPlayerTeleportWire.ReadResult(new WorldAdminEnvelopeMsg{SubType=result.SubType,Payload=result.Payload.Take(i).ToArray()},out _,out _,out _),"truncated result "+i);
        Assert(host.Database.RequiredDurableFeatures==layoutBefore,"existing evacuation WAL does not elect a new durable format");
        Assert(target.Routing.RealPos==bp&&target.PlayerPoseEpoch==te&&third.Routing.RealPos==cp&&third.PlayerPoseEpoch==ce,"target and unrelated peer unchanged");
        Assert(actorRecord.LastVisitedPort==7&&actorRecord.Currencies.SequenceEqual(wallet)&&actorRecord.BeltItemIds.SequenceEqual(belt)&&
            actorRecord.Food==food&&actorRecord.Water==water&&actorRecord.Sleep==sleep,"direct teleport is support-only, not paid recovery or inventory mutation");
        var pier=new System.Collections.Generic.Dictionary<string,object>{{"portId",0}};
        Assert(admin.AwaitingAdminDirectLanding&&!admin.AdminDirectTeleportPending&&
            Blocked(PanelCall(host,"preview","evacuate",admin.PlayerId,pier),"waitForAdminTeleportFirst"),
            "native landing ACK no longer grants a second external move before first accepted pose");
        // The native ACK already proves the landing. The first NEW epoch
        // close pose must publish immediately, not become RoutingOnly for 2.5s.
        tx.Sent.Clear();
        SendModWireMsg(host,91,new PlayerStateMsg{NetId=an,Frame=CoordFrame.World,Pos=ap,Rot=Quaternion.identity,Tick=admin.MirrorPoseTick+1,PoseSequence=admin.LastPlayerPoseSequence+1,PoseEpoch=epoch});
        Assert(admin.Routing.RealPos==near&&!tx.Sent.Any(p=>p.Msg is PlayerStateMsg),"old epoch still refused after native confirmation");
        Pose(admin,near+new Vector3(30,0,0));
        Assert(admin.Routing.RealPos==near&&!tx.Sent.Any(p=>p.Msg is PlayerStateMsg),"unrelated first new-epoch pose does not overwrite the proven landing");
        tx.Sent.Clear();Pose(admin,near);
        Assert(admin.HasMirrorPose&&tx.Sent.Any(p=>p.SessionId==93&&p.Msg is PlayerStateMsg pose&&pose.NetId==an&&pose.Pos==near),
            "first close new-epoch pose is published to ordinary observer");
        Assert(!admin.AwaitingAdminDirectLanding&&!Blocked(PanelCall(host,"preview","evacuate",admin.PlayerId,pier),"waitForAdminTeleportFirst"),
            "real ordinary new-epoch pose releases the external relocation fence");
        var boat=new VesselRecord{VesselId=Guid.NewGuid(),BoatIndex=1555,PrefabIndex=90,RealPos=near,Rot=Quaternion.identity,Generation=1};
        host.Database.Vessels[boat.VesselId]=boat;host.Database.VesselByBoatIndex[boat.BoatIndex]=boat.VesselId;
        SendModWireMsg(host,91,new PlayerStateMsg{NetId=an,Frame=CoordFrame.Boat,BoatIndex=boat.BoatIndex,Pos=Vector3.zero,Rot=Quaternion.identity,Tick=admin.MirrorPoseTick+1,PoseSequence=admin.LastPlayerPoseSequence+1,PoseEpoch=admin.PlayerPoseEpoch});
        Assert(admin.AboardBoatIndex==boat.BoatIndex&&actorRecord.SupportKind==SupportAnchorKind.Vessel,
            "ordinary immediate nearby embark is no longer blocked by shore recovery timer");
        Pose(admin,near);
        var resumedFlight=FlightPreview();
        Assert(resumedFlight.prep.Code==AdminWorkbenchCode.Prepared&&
            Request(91,AdminWorkbenchPhase.Apply,AdminFreeBodyFlightWire.Fly,resumedFlight.op,resumedFlight.prep.PreviewId).Code==AdminWorkbenchCode.Applied,
            "flight starts afresh from successfully teleported current epoch");
        Pose(admin,near);
        SendModWireMsg(host,91,AdminFreeBodyFlightWire.Support(resumedFlight.op,admin.SessionId,admin.PlayerPoseEpoch,admin.LastPlayerPoseSequence,0,true));
        Assert(admin.AdminFreeBodyFlight==null&&actorRecord.SupportPos==near,"post-teleport Home still preserves chosen support");
        var committed=admin.PlayerPoseEpoch;SendModWireMsg(host,91,AdminPlayerTeleportWire.Ack(thirdMove.move.Token,true,near));
        Assert(admin.PlayerPoseEpoch==committed,"duplicate ack not a second move");
        Assert(Request(91,AdminWorkbenchPhase.Status,AdminPlayerTeleportWire.Action,thirdMove.op).Code==AdminWorkbenchCode.Applied,"technical receipt confirmed");
        var oldTarget=host.Database.Players[target.PlayerId].SupportPos;
        Pose(third,cp+Vector3.right);
        Assert(third.Routing.RealPos==cp+Vector3.right&&host.Database.Players[target.PlayerId].SupportPos==oldTarget,"ordinary unrelated old-client pose stream unchanged");
        // Crash before a new checkpoint: the existing evacuation reducer must
        // replay the exact shore anchor and retain old layout/receipt semantics.
        host.SimulateCrashDispose();
        using var reopened=new WorldServerHost(Path.Combine(root,cfg.WorldId),new NullTransport(),cfg);
        Assert(reopened.ReplayedWalRecords>=1&&reopened.Database.RequiredDurableFeatures==layoutBefore&&
            reopened.Database.Players[a.PlayerId].SupportPos==near&&reopened.Database.Players[a.PlayerId].LastVisitedPort==7,
            "existing layout replays exact accepted relocation");
    }
}
