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
