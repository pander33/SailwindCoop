using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminDeckTeleport(string root)
    {
        var cfg=new ServerConfig{WorldId="admin-deck-teleport",Port=0,ShareMods=false,UseRealStarterWorld=false};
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
        Pose(admin,ap);Pose(target,local,true);Pose(third,cp);
        Guid run=Guid.Empty;
        AdminWorkbenchReply Request(uint sid,AdminWorkbenchPhase phase,string action="",Guid op=default,Guid preview=default,byte[] payload=null)
        {
            tx.Sent.Clear();
            host.Sessions.ById[sid].AdminWorkbenchBudgetCount=0;
            SendModWireMsg(host,sid,AdminWorkbenchWire.PackRequest(new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=phase,ActionId=action,RunId=phase==AdminWorkbenchPhase.Discover?Guid.Empty:run,OperationId=op,PreviewId=preview,Payload=payload??Array.Empty<byte>()}));
            return tx.Sent.Where(p=>p.SessionId==sid).Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>().Where(p=>p.SubType==AdminWorkbenchWire.ReplySubtype).Select(p=>AdminWorkbenchWire.TryReadReply(p,out var r)?r:null).Single();
        }
        var grant=Request(91,AdminWorkbenchPhase.Discover);run=grant.RunId;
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
            return(p.op,d);
        }
        vessel.PrivateControls=true;
        Assert(Prepare().prep.Code==AdminWorkbenchCode.Conflict,"private foreign vessel not accessible by operator teleport");
        vessel.PrivateControls=false;
        var record=host.Database.Players[admin.PlayerId];
        Vector3 near=local+Vector3.right*2f;
        var refused=Start();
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
    }
}
