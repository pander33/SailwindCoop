using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminSupportPeerAndNotice(string root)
    {
        var cfg = new ServerConfig { WorldId="admin-support", Port=0, ShareMods=false, UseRealStarterWorld=false };
        var ai=IdentityCrypto.GenerateIdentity(); var gi=IdentityCrypto.GenerateIdentity(); var ti=IdentityCrypto.GenerateIdentity();
        cfg.AdminIds.Add(ai.PlayerId.ToString("N"));
        var transport=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),transport,cfg);
        uint a=AuthenticateModClient(host,transport,91,ai,"Admin",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,ack)=>hello.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        uint g=AuthenticateModClient(host,transport,92,gi,"Guest",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,ack)=>hello.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        uint t=AuthenticateModClient(host,transport,93,ti,"Third",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,ack)=>hello.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        Assert(a>1 && g>1 && t>1,"support test peers authenticated");
        void Peer(uint sid, AdminSupportWire.Kind kind, Guid token=default)
        {
            var sess=host.Sessions.ByNetId.Values.Single(p=>p.SessionId==sid); sess.NextAdminSupportAt=0;
            transport.Sent.Clear();
            SendModWireMsg(host,sid,AdminSupportWire.Pack(kind,token,""));
        }
        AdminSupportWire.Frame[] Frames(uint sid) => transport.Sent.Where(p=>p.SessionId==sid).Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>()
            .Select(m=>AdminSupportWire.TryRead(m,out var f)?f:null).Where(f=>f!=null).ToArray();
        foreach(uint sid in new uint[]{91,92,93})
        {
            transport.Sent.Clear();
            SendModWireMsg(host,sid,AdminSupportWire.Hello());
            Assert(Frames(sid).Any(f=>f.Type==AdminSupportWire.Kind.Ready),"support hello acknowledged privately");
        }
        Peer(92,AdminSupportWire.Kind.Help);
        Assert(Frames(92).Any(f=>f.Type==AdminSupportWire.Kind.HelpOpen)
            && Frames(91).Any(f=>f.Type==AdminSupportWire.Kind.Result)
            && Frames(93).Length==0,"help alert only to operator and requesting peer");
        transport.Sent.Clear();
        SendModWireMsg(host,92,AdminSupportWire.Pack(AdminSupportWire.Kind.CancelHelp,Guid.Empty,""));
        Assert(Frames(92).Length==0&&host.Sessions.ByNetId[g].AdminSupportHelp,"normal help control is rate limited");
        Peer(92,AdminSupportWire.Kind.CancelHelp);
        Assert(Frames(92).Any(f=>f.Type==AdminSupportWire.Kind.HelpClosed) && Frames(93).Length==0,"cancel own help only");
        AdminWorkbenchReply Request(uint sid,AdminWorkbenchPhase phase,string action="", Guid run=default,Guid op=default,Guid preview=default,byte[] payload=null)
        {
            transport.Sent.Clear();
            SendModWireMsg(host,sid,AdminWorkbenchWire.PackRequest(new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=phase,ActionId=action,RunId=run,OperationId=op,PreviewId=preview,Payload=payload??Array.Empty<byte>()}));
            return transport.Sent.Where(p=>p.SessionId==sid).Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>()
                .Where(m=>m.SubType==AdminWorkbenchWire.ReplySubtype).Select(m=>AdminWorkbenchWire.TryReadReply(m,out var r)?r:null).Single();
        }
        Assert(Request(92,AdminWorkbenchPhase.Discover).Code==AdminWorkbenchCode.Denied,"guest support negotiation is not admin permission");
        var grant=Request(91,AdminWorkbenchPhase.Discover);
        var op=AdminWorkbenchWire.NewOperationId(grant.RunId);
        var intent=AdminSupportWire.Notice(gi.PlayerId,"Ready to help",false,false);
        var prepared=Request(91,AdminWorkbenchPhase.Prepare,"support.notice",grant.RunId,op,payload:intent);
        Assert(prepared.Code==AdminWorkbenchCode.Prepared && Frames(92).Length==0,"private notice preview no delivery");
        var applied=Request(91,AdminWorkbenchPhase.Apply,"support.notice",grant.RunId,op,prepared.PreviewId);
        Assert(applied.Code==AdminWorkbenchCode.Applied && Frames(92).Any(f=>f.Type==AdminSupportWire.Kind.Notice && f.Text.Contains("Ready to help"))
            && Frames(93).Length==0,"private notice delivered to exact recipient only");
        Assert(Request(91,AdminWorkbenchPhase.Apply,"support.notice",grant.RunId,op,prepared.PreviewId).Code==AdminWorkbenchCode.Applied && Frames(92).Length==0,"retry does not repeat notice");
        var malformed=AdminSupportWire.Pack(AdminSupportWire.Kind.Notice,Guid.Empty,"x"); malformed.Payload=malformed.Payload.Concat(new byte[]{1}).ToArray();
        Assert(!AdminSupportWire.TryRead(malformed,out _),"strict bounded codec");
        Assert(!AdminSupportWire.ValidText("<b>spoof</b>")&&!AdminSupportWire.ValidText("\uD800"),"reject markup and broken Unicode");
        var ports=host.Ports.GetAllPorts().Where(p=>host.Ports.HasSurveyedAnchorage(p.PortIndex)&&host.Ports.GetBerthsForPort(p.PortIndex).Count>0).Take(2).ToArray();
        Assert(ports.Length==2,"two surveyed test piers");
        Vector3 Pier(int i)=>host.Ports.GetBerthsForPort(ports[i].PortIndex)[0].ToBerth().PlayerDockPos+new Vector3(0,0.5f,0);
        var admin=host.Sessions.ByNetId[a];var guest=host.Sessions.ByNetId[g]; var third=host.Sessions.ByNetId[t];
        void Pose(WorldClientSession s,Vector3 pos){
            var player=host.Database.Players[s.PlayerId];player.HasCompletedInitialSpawn=true;
            SendModWireMsg(host,s.SessionId,new PlayerStateMsg{NetId=s.NetId,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity,Tick=s.MirrorPoseTick==long.MinValue?1:s.MirrorPoseTick+1,PoseEpoch=s.PlayerPoseEpoch,PoseSequence=s.LastPlayerPoseSequence+1});
        }
        foreach(var s in new[]{admin,guest,third})Pose(s,s==admin?Pier(0):Pier(1));
        host.StepClustering(host.ClockMs+6000,true);
        foreach(var s in new[]{admin,guest,third})Pose(s,s==admin?Pier(0):Pier(1));
        var originA=admin.Routing.RealPos;var originG=guest.Routing.RealPos;var originT=third.Routing.RealPos;var thirdEpoch=third.PlayerPoseEpoch;
        (Guid id,AdminWorkbenchReply prep) Prepare(string action,Guid target) {
            Guid id=AdminWorkbenchWire.NewOperationId(grant.RunId);
            return (id,Request(91,AdminWorkbenchPhase.Prepare,action,grant.RunId,id,payload:target.ToByteArray()));
        }
        var bring=Prepare("support.bring",guest.PlayerId);
        Assert(bring.prep.Code==AdminWorkbenchCode.Prepared,"bring preview on surveyed pier: "+bring.prep.Message);
        var sent=Request(91,AdminWorkbenchPhase.Apply,"support.bring",grant.RunId,bring.id,bring.prep.PreviewId);
        var invite=Frames(92).Single(f=>f.Type==AdminSupportWire.Kind.Invite);
        Assert(sent.Code==AdminWorkbenchCode.Applied&&guest.Routing.RealPos==originG&&invite.Token!=Guid.Empty,"bring sends only invitation, no early mutation");
        Peer(93,AdminSupportWire.Kind.Accept,invite.Token);
        Assert(guest.Routing.RealPos==originG&&third.Routing.RealPos==originT,"third player cannot consent for guest");
        Peer(92,AdminSupportWire.Kind.Decline,invite.Token);
        Assert(guest.Routing.RealPos==originG,"decline never moves");
        Peer(92,AdminSupportWire.Kind.Accept,invite.Token);
        Assert(guest.Routing.RealPos==originG,"consumed invitation cannot be applied");
        var stale=Prepare("support.visit",guest.PlayerId);
        Assert(stale.prep.Code==AdminWorkbenchCode.Prepared,"first visit preview");
        guest.AdvancePlayerPoseEpoch(); Pose(guest,Pier(1));
        Assert(Request(91,AdminWorkbenchPhase.Apply,"support.visit",grant.RunId,stale.id,stale.prep.PreviewId).Code==AdminWorkbenchCode.Conflict&&admin.Routing.RealPos==originA,
            "changed target pose epoch invalidates preview even at same location");
        var visit=Prepare("support.visit",guest.PlayerId);
        Assert(visit.prep.Code==AdminWorkbenchCode.Prepared,"visit preview: "+visit.prep.Message);
        var priorEpoch=admin.PlayerPoseEpoch;
        var moved=Request(91,AdminWorkbenchPhase.Apply,"support.visit",grant.RunId,visit.id,visit.prep.PreviewId);
        Assert(moved.Code==AdminWorkbenchCode.Applied,"visit commit: "+moved.Message);
        Assert(admin.Routing.RealPos==Pier(1)&&admin.PlayerPoseEpoch!=priorEpoch&&guest.Routing.RealPos==originG&&third.Routing.RealPos==originT,
            "visit commits only actor with new pose epoch");
        Assert(third.PlayerPoseEpoch==thirdEpoch&&host.Database.Players[admin.PlayerId].SupportPos==Pier(1),"third unaffected and persisted actor anchor");
        Assert(Request(91,AdminWorkbenchPhase.Apply,"support.visit",grant.RunId,visit.id,visit.prep.PreviewId).Code==AdminWorkbenchCode.Applied,
            "repeat returns technical receipt");
        // Arrival is a fresh pose, not merely a successful WAL write.
        Pose(admin,Pier(1));
        System.Threading.Thread.Sleep(2600);
        foreach(var s in new[]{admin,guest,third})Pose(s,Pier(1));
        host.StepClustering(host.ClockMs+6000,true);
        foreach(var s in new[]{admin,guest,third})Pose(s,Pier(1));
        var back=Prepare("support.return",Guid.Empty);
        Assert(back.prep.Code==AdminWorkbenchCode.Prepared,"verified return anchor: "+back.prep.Message);
        var returned=Request(91,AdminWorkbenchPhase.Apply,"support.return",grant.RunId,back.id,back.prep.PreviewId);
        Assert(returned.Code==AdminWorkbenchCode.Applied&&admin.Routing.RealPos==originA&&guest.Routing.RealPos==originG&&third.Routing.RealPos==originT,"return moves only admin");
        Pose(admin,Pier(0));System.Threading.Thread.Sleep(2600);Pose(admin,Pier(0));Pose(guest,Pier(1));Pose(third,Pier(1));
        host.StepClustering(host.ClockMs+6000,true);
        Pose(admin,Pier(0));Pose(guest,Pier(1));Pose(third,Pier(1));
        var accepted=Prepare("support.bring",guest.PlayerId);
        Assert(accepted.prep.Code==AdminWorkbenchCode.Prepared,"bring preview after return: "+accepted.prep.Message);
        Request(91,AdminWorkbenchPhase.Apply,"support.bring",grant.RunId,accepted.id,accepted.prep.PreviewId);
        Guid token=Frames(92).Single(f=>f.Type==AdminSupportWire.Kind.Invite).Token;
        var guestEpoch=guest.PlayerPoseEpoch;
        Peer(92,AdminSupportWire.Kind.Accept,token);
        Assert(guest.Routing.RealPos==originA&&guest.PlayerPoseEpoch!=guestEpoch&&admin.Routing.RealPos==originA&&third.Routing.RealPos==originT,"consent moves only recipient");
        var committedEpoch=guest.PlayerPoseEpoch; Peer(92,AdminSupportWire.Kind.Accept,token);
        Assert(guest.PlayerPoseEpoch==committedEpoch,"duplicate consent not a second move");
        var announceOp=AdminWorkbenchWire.NewOperationId(grant.RunId);
        var announcement=Request(91,AdminWorkbenchPhase.Prepare,"support.notice",grant.RunId,announceOp,payload:AdminSupportWire.Notice(Guid.Empty,"Notice to all",true,false));
        Assert(announcement.Code==AdminWorkbenchCode.Prepared,"explicit audience prepared");
        third.AdminSupportReady=false;
        Assert(Request(91,AdminWorkbenchPhase.Apply,"support.notice",grant.RunId,announceOp,announcement.PreviewId).Code==AdminWorkbenchCode.Conflict&&Frames(92).Length==0,
            "changed or incompatible audience does not partially deliver");
        third.AdminSupportReady=true;
        var panelPreview=host.SupportPanelPrepareNotice(gi.PlayerId,false,true,"Warning",out object panelState);
        Assert(panelPreview.Code==AdminWorkbenchCode.Prepared,"separate panel principal prepares");
        transport.Sent.Clear();
        Assert(host.SupportPanelApplyNotice(panelState).Code==AdminWorkbenchCode.Applied&&Frames(92).Any(f=>f.Type==AdminSupportWire.Kind.Warning&&f.Text=="Server: Warning")&&Frames(93).Length==0,"panel uses server identity, exact target, no fake player");
        var offlineOp=AdminWorkbenchWire.NewOperationId(grant.RunId);
        var offline=Request(91,AdminWorkbenchPhase.Prepare,"support.notice",grant.RunId,offlineOp,payload:AdminSupportWire.Notice(gi.PlayerId,"Must not broadcast",false,false));
        Assert(offline.Code==AdminWorkbenchCode.Prepared,"recipient was online at preview");
        host.OnPeerDisconnected(guest.SessionId,"test-disconnect");
        Assert(Request(91,AdminWorkbenchPhase.Apply,"support.notice",grant.RunId,offlineOp,offline.PreviewId).Code==AdminWorkbenchCode.Conflict&&Frames(93).Length==0&&Frames(91).Length==0,
            "departed recipient is not broadcast or redirected");

    }
}

