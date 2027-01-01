using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminSupportMalformedCodec()
    {
        Guid target=Guid.NewGuid();
        var frame=AdminSupportWire.Pack(AdminSupportWire.Kind.Invite,target,"Harbour ☃");
        var notice=AdminSupportWire.Notice(target,"Harbour ☃",false,false);
        Assert(AdminSupportWire.TryRead(frame,out var parsed)&&parsed.Token==target&&parsed.Text=="Harbour ☃","valid invite roundtrip");
        Assert(AdminSupportWire.ReadNotice(notice,out var id,out var message,out var all,out var warning)&&id==target&&message=="Harbour ☃"&&!all&&!warning,"valid notice roundtrip");
        bool ReadFrame(byte[] body)=>AdminSupportWire.TryRead(new WorldAdminEnvelopeMsg{SubType=AdminSupportWire.Subtype,Payload=body},out _);
        bool ReadNotice(byte[] body)=>AdminSupportWire.ReadNotice(body,out _,out _,out _,out _);
        for(int i=0;i<frame.Payload.Length;i++)Assert(!ReadFrame(frame.Payload.Take(i).ToArray()),"frame truncation "+i);
        for(int i=0;i<notice.Length;i++)Assert(!ReadNotice(notice.Take(i).ToArray()),"notice truncation "+i);
        void BadText(byte[] original,int lengthOffset,Func<byte[],bool> reader)
        {
            foreach(var bad in new[]{new byte[]{0xC0,0xAF},new byte[]{0xE2,0x82},new byte[]{0xED,0xA0,0x80},
                new byte[]{(byte)'<'},new byte[]{(byte)'>'},new byte[]{0},new byte[]{10},Enumerable.Repeat((byte)'x',AdminSupportWire.MaxText+1).ToArray(),
                Enumerable.Repeat((byte)'x',AdminSupportWire.MaxText*4+1).ToArray()}) {
                byte[] malformed=new byte[lengthOffset+2+bad.Length];
                Array.Copy(original,malformed,lengthOffset);
                malformed[lengthOffset]=(byte)bad.Length;malformed[lengthOffset+1]=(byte)(bad.Length>>8);
                Array.Copy(bad,0,malformed,lengthOffset+2,bad.Length);
                Assert(!reader(malformed),"invalid text: "+bad.Length+" "+bad[0]);
            }
            byte[] oversized=(byte[])original.Clone();oversized[lengthOffset]=255;oversized[lengthOffset+1]=255;
            Assert(!reader(oversized),"declared oversized text rejected even when short buffer");
            Assert(!reader(original.Concat(new byte[]{1}).ToArray()),"trailing bytes rejected");
        }
        BadText(frame.Payload,17,ReadFrame);
        BadText(notice,18,ReadNotice);
    }



    private static void TestAdminSupportReceiptWithoutAudit(string root)
    {
        var cfg=new ServerConfig{WorldId="admin-technical-receipt",Port=0,UseRealStarterWorld=false,ShareMods=false};
        var a=IdentityCrypto.GenerateIdentity();cfg.AdminIds.Add(a.PlayerId.ToString("N"));
        var tx=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),tx,cfg);
        Assert(AuthenticateModClient(host,tx,91,a,"Admin",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,
            configureSignedHello:(hello,offer)=>hello.AdminWorkbenchV1=offer.AdminWorkbenchV1)>1,"signed admin");
        var logs=new System.Collections.Generic.List<string>();host.LogSink=logs.Add;
        SendModWireMsg(host,91,AdminSupportWire.Hello());
        var run=Guid.Empty;
        AdminWorkbenchReply Send(AdminWorkbenchPhase phase,string action="",Guid op=default,Guid preview=default,byte[] payload=null)
        {
            tx.Sent.Clear();
            SendModWireMsg(host,91,AdminWorkbenchWire.PackRequest(new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=phase,
                RunId=run,OperationId=op,ActionId=action,PreviewId=preview,Payload=payload??Array.Empty<byte>()}));
            return tx.Sent.Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>().Where(p=>p.SubType==AdminWorkbenchWire.ReplySubtype)
                .Select(p=>AdminWorkbenchWire.TryReadReply(p,out var r)?r:null).Single();
        }
        run=Send(AdminWorkbenchPhase.Discover).RunId;
        Guid baseline=AdminWorkbenchWire.NewOperationId(run),op=AdminWorkbenchWire.NewOperationId(run);
        var pause=Send(AdminWorkbenchPhase.Prepare,"env.pause",baseline,payload:new byte[]{1});
        Assert(pause.Code==AdminWorkbenchCode.Prepared&&Send(AdminWorkbenchPhase.Apply,"env.pause",baseline,pause.PreviewId).Code==AdminWorkbenchCode.Applied,"unchanged V1 action applied");
        const string text="Private QA notice";
        var notice=Send(AdminWorkbenchPhase.Prepare,"support.notice",op,payload:AdminSupportWire.Notice(a.PlayerId,text,false,false));
        int Notices()=>tx.Sent.Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>().Count(p=>AdminSupportWire.TryRead(p,out var f)&&f.Type==AdminSupportWire.Kind.Notice);
        Assert(notice.Code==AdminWorkbenchCode.Prepared&&Send(AdminWorkbenchPhase.Apply,"support.notice",op,notice.PreviewId).Code==AdminWorkbenchCode.Applied&&Notices()==1,"V2 action delivered");
        Assert(Send(AdminWorkbenchPhase.Apply,"support.notice",op,notice.PreviewId).Code==AdminWorkbenchCode.Applied&&Notices()==0&&
            Send(AdminWorkbenchPhase.Status,"support.notice",op).Code==AdminWorkbenchCode.Applied,"V2 apply is one-shot and its technical receipt remains queryable");
        var audit=Send(AdminWorkbenchPhase.Query,"workbench.audit");
        Assert(audit.Code==AdminWorkbenchCode.Ok&&audit.Message.Contains(baseline.ToString("N"))&&logs.Any(l=>l.Contains(baseline.ToString("N"))),"legacy audit and ordinary log keep V1 entry");
        Assert(!audit.Message.Contains(op.ToString("N"))&&!audit.Message.Contains("support.notice")&&!logs.Any(l=>l.Contains(op.ToString("N"))||l.Contains("support.notice")||l.Contains(text)),
            "V2 receipt must not add an operation-history row or log the notice");

        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var controller=(AdminWorkbenchController)typeof(WorldServerHost).GetField("_adminWorkbench",flags).GetValue(host);
        var registry=(AdminWorkbenchRegistry)typeof(AdminWorkbenchController).GetField("_registry",flags).GetValue(controller);
        var expected=new[]{AdminObjectEditWire.Move,AdminObjectEditWire.Duplicate,AdminWeatherWire.VerifiedStorm,AdminWeatherWire.WindSeed,
            "support.notice","support.visit","support.bring","support.return",AdminPlayerTeleportWire.Action,AdminDeckTeleportWire.Action,AdminRosterWire.TeleportToVessel,AdminFreeBodyFlightWire.Fly,AdminFreeBodyFlightWire.Noclip,AdminPlayerMoveWire.Action,AdminPlayerGiftWire.Wallet,AdminPlayerGiftWire.Item,AdminGiveVesselWire.GiveAction}.OrderBy(s=>s,StringComparer.Ordinal);
        Assert(registry.Entries.Values.Where(e=>e.ReceiptOnly).Select(e=>e.ActionId).OrderBy(s=>s,StringComparer.Ordinal).SequenceEqual(expected),
            "V2 and LIVE flight writes use technical receipts only; all legacy V1 writers retain their existing audit policy");
    }

    private static void TestAdminSupportIdleExpiry(string root)
    {
        var cfg=new ServerConfig{WorldId="admin-support-idle",Port=0,UseRealStarterWorld=false,ShareMods=false};
        var a=IdentityCrypto.GenerateIdentity();var g=IdentityCrypto.GenerateIdentity();
        cfg.AdminIds.Add(a.PlayerId.ToString("N"));
        var tx=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),tx,cfg);
        uint adminId=AuthenticateModClient(host,tx,91,a,"Admin",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,
            configureSignedHello:(hello,offer)=>hello.AdminWorkbenchV1=offer.AdminWorkbenchV1);
        uint guestId=AuthenticateModClient(host,tx,92,g,"Guest",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,
            configureSignedHello:(hello,offer)=>hello.AdminWorkbenchV1=offer.AdminWorkbenchV1);
        Assert(adminId>1&&guestId>1,"signed peers");
        SendModWireMsg(host,91,AdminSupportWire.Hello());SendModWireMsg(host,92,AdminSupportWire.Hello());
        var admin=host.Sessions.ByNetId[adminId];
        host.ExecuteAdminCommand("pause on");
        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var controller=(AdminWorkbenchController)typeof(WorldServerHost).GetMethod("AdminWorkbenchController",flags).Invoke(host,null);
        // Model the previews already being 30 s and 15 s old at the next host tick.
        // No wall-clock sleeps or dependency on the scheduler's private fields.
        long now=host.ClockMs-AdminWorkbenchController.PreviewLifetimeMs;
        ulong acl=host.Identity.WorkbenchAclRevision;
        AdminWorkbenchReply Do(AdminWorkbenchRequest r,long at)=>controller.Handle(admin,AdminWorkbenchRole.Operator,false,acl,at,r);
        Guid run=Do(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover,RequestId=Guid.NewGuid()},now).RunId;
        AdminWorkbenchRequest Request(Guid op,AdminWorkbenchPhase phase,byte[] payload=null,Guid preview=default)=>
            new AdminWorkbenchRequest{Phase=phase,RequestId=Guid.NewGuid(),OperationId=op,ActionId="support.notice",RunId=run,
                Payload=payload??Array.Empty<byte>(),PreviewId=preview};
        Guid old=AdminWorkbenchWire.NewOperationId(run),fresh=AdminWorkbenchWire.NewOperationId(run);
        var abandonedIntent=AdminSupportWire.Notice(Guid.Empty,"Unsent announcement",true,false);
        var abandoned=Do(Request(old,AdminWorkbenchPhase.Prepare,abandonedIntent),now);
        var valid=Do(Request(fresh,AdminWorkbenchPhase.Prepare,AdminSupportWire.Notice(a.PlayerId,"Still current",false,false)),
            now+AdminWorkbenchController.PreviewLifetimeMs/2);
        Assert(abandoned.Code==AdminWorkbenchCode.Prepared&&valid.Code==AdminWorkbenchCode.Prepared,"genuine audience previews prepared");
        var ops=(System.Collections.IDictionary)typeof(AdminWorkbenchController).GetField("_operations",flags).GetValue(controller);
        object Field(Guid id,string field){var op=ops[id];return op.GetType().GetField(field).GetValue(op);}
        Assert(Field(old,"State")!=null&&Field(old,"Session")!=null&&((AdminWorkbenchRequest)Field(old,"Request")).Payload.Length!=0,
            "in-flight request retains information needed only for confirmation");
        host.OnPeerDisconnected(92,"test-disconnect");
        tx.Sent.Clear();
        host.Tick(host.ClockMs+120000); // frozen game, simulated logical clock advances far beyond both TTLs
        Assert(host.IsPaused&&Field(old,"State")==null&&Field(old,"Session")==null&&Field(old,"PreviewReply")==null&&
            ((AdminWorkbenchRequest)Field(old,"Request")).Payload.Length==0,"paused idle tick must release expired game notice text and disconnected audience");
        Assert(Field(fresh,"State")!=null&&Field(fresh,"Session")!=null,"real monotonic expiry must not use advanced simulation time");
        int Notices()=>tx.Sent.Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>().Count(p=>AdminSupportWire.TryRead(p,out var f)&&f.Type==AdminSupportWire.Kind.Notice);
        Assert(Notices()==0&&Do(Request(old,AdminWorkbenchPhase.Status),host.ClockMs).Code==AdminWorkbenchCode.Expired&&
            Do(Request(old,AdminWorkbenchPhase.Prepare,abandonedIntent),host.ClockMs).Code==AdminWorkbenchCode.Expired&&
            Do(Request(old,AdminWorkbenchPhase.Apply,preview:abandoned.PreviewId),host.ClockMs).Code==AdminWorkbenchCode.Expired&&Notices()==0,
            "expiry retains ID fence without replaying the abandoned notice");
        var apply=Request(fresh,AdminWorkbenchPhase.Apply,preview:valid.PreviewId);
        Assert(Do(apply,host.ClockMs).Code==AdminWorkbenchCode.Applied&&Do(apply,host.ClockMs).Code==AdminWorkbenchCode.Applied&&Notices()==1,
            "live preview still delivers once across retry");
    }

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
            var sess=host.Sessions.ByNetId.Values.Single(p=>p.SessionId==sid); sess.NextAdminSupportConsentAt=0; sess.NextAdminSupportControlAt=0;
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
        Assert(Frames(92).Any(f=>f.Type==AdminSupportWire.Kind.HelpClosed)&&!host.Sessions.ByNetId[g].AdminSupportHelp&&Frames(93).Length==0,"cancel immediately closes only own help");
        for(int i=0;i<4;i++){
            // Even bypassing the short per-packet throttle, the active identity cooldown prevents fan-out.
            Peer(92,AdminSupportWire.Kind.Help);
            Assert(Frames(91).Length==0&&!host.Sessions.ByNetId[g].AdminSupportHelp,"help reopen cooldown prevents alert spam");
        }
        var injected=AdminSupportWire.Pack(AdminSupportWire.Kind.Help,Guid.Empty,"x");
        injected.Payload[19]=(byte)'<';transport.Sent.Clear();
        SendModWireMsg(host,92,injected);
        Assert(Frames(91).Length==0&&!host.Sessions.ByNetId[g].AdminSupportHelp,"malformed ordinary authenticated packet ignored");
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
        Assert(prepared.Code==AdminWorkbenchCode.Prepared&&prepared.Message.Contains("#"+g)&&prepared.Message.Contains(gi.PlayerId.ToString("N"))&&
            prepared.Message.Contains("Crew:")&&Frames(92).Length==0,"private notice preview disambiguates exact recipient without delivery");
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
        // A finite cached routing coordinate alone is not evidence of a current pose.
        third.PlayerName=guest.PlayerName;host.Database.Players[third.PlayerId].Name=host.Database.Players[guest.PlayerId].Name;
        bool mirror=third.HasMirrorPose;third.HasMirrorPose=false;
        var listReply=Request(91,AdminWorkbenchPhase.Query,"support.players",grant.RunId,payload:AdminRosterWire.EncodeQuery(0,4));
        var list=AdminRosterWire.ReadPlayers(listReply.Payload).Rows;
        var shownGuest=list.Single(p=>p.Id==guest.PlayerId);var shownThird=list.Single(p=>p.Id==third.PlayerId);
        Assert(shownGuest.Name==shownThird.Name&&shownGuest.NetId==g&&shownThird.NetId==t&&shownGuest.HasPose&&
            !shownThird.HasPose&&shownThird.RealPos==Vector3.zero,"same name disambiguator and stale pose excluded");
        third.HasMirrorPose=mirror;
        var originA=admin.Routing.RealPos;var originG=guest.Routing.RealPos;var originT=third.Routing.RealPos;var thirdEpoch=third.PlayerPoseEpoch;
        (Guid id,AdminWorkbenchReply prep) Prepare(string action,Guid target) {
            Guid id=AdminWorkbenchWire.NewOperationId(grant.RunId);
            return (id,Request(91,AdminWorkbenchPhase.Prepare,action,grant.RunId,id,payload:target.ToByteArray()));
        }
        var bring=Prepare("support.bring",guest.PlayerId);
        Assert(bring.prep.Code==AdminWorkbenchCode.Prepared,"bring preview on surveyed pier: "+bring.prep.Message);
        var sent=Request(91,AdminWorkbenchPhase.Apply,"support.bring",grant.RunId,bring.id,bring.prep.PreviewId);
        var invite=Frames(92).Single(f=>f.Type==AdminSupportWire.Kind.Invite);
        Assert(sent.Code==AdminWorkbenchCode.Applied&&guest.Routing.RealPos==originG&&invite.Token!=Guid.Empty&&invite.Text.Contains("#"+a)&&invite.Text.Contains("pier #"+ports[0].PortIndex),"bring sends exact invitation context, no early mutation");
        Peer(93,AdminSupportWire.Kind.Accept,invite.Token);
        Assert(guest.Routing.RealPos==originG&&third.Routing.RealPos==originT,"third player cannot consent for guest");
        Peer(92,AdminSupportWire.Kind.Decline,invite.Token);
        Assert(guest.Routing.RealPos==originG&&Frames(92).Any(f=>f.Type==AdminSupportWire.Kind.Result&&f.Token==invite.Token),"decline never moves and resolves only its token");
        // A second authorization is independent of the previous token and must
        // succeed even when a stale token just consumed the invalid-response budget.
        var second=Prepare("support.bring",guest.PlayerId);
        Assert(second.prep.Code==AdminWorkbenchCode.Prepared,"new independent invitation after decline");
        Request(91,AdminWorkbenchPhase.Apply,"support.bring",grant.RunId,second.id,second.prep.PreviewId);
        Guid secondToken=Frames(92).Single(f=>f.Type==AdminSupportWire.Kind.Invite).Token;
        Assert(secondToken!=invite.Token,"new invitation has independent token");
        transport.Sent.Clear();SendModWireMsg(host,92,AdminSupportWire.Pack(AdminSupportWire.Kind.Accept,invite.Token,""));
        Assert(guest.Routing.RealPos==originG,"consumed invitation cannot be applied");
        transport.Sent.Clear();SendModWireMsg(host,92,AdminSupportWire.Pack(AdminSupportWire.Kind.Decline,secondToken,""));
        Assert(guest.Routing.RealPos==originG&&Frames(92).Any(f=>f.Token==secondToken&&f.Type==AdminSupportWire.Kind.Result&&f.Text.Contains("declined")),
            "valid consecutive token is handled despite preceding stale token, no resetting consent budget");
        System.Threading.Thread.Sleep(1100); // independent AWB per-second limit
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
        // The extra review query exceeded the ordinary 12/s AWB ingress budget
        // in a fast smoke run. Wait a real window; never weaken production limits.
        System.Threading.Thread.Sleep(1100);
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
        Assert(guest.Routing.RealPos==originA&&guest.PlayerPoseEpoch!=guestEpoch&&admin.Routing.RealPos==originA&&third.Routing.RealPos==originT&&
            Frames(92).Any(f=>f.Type==AdminSupportWire.Kind.Result&&f.Token==token&&f.Text.Contains("committed")),"consent moves only recipient and returns matching result");
        var committedEpoch=guest.PlayerPoseEpoch; Peer(92,AdminSupportWire.Kind.Accept,token);
        Assert(guest.PlayerPoseEpoch==committedEpoch,"duplicate consent not a second move");
        // Guest relocation may change the admin's bubble epoch. Obtain new
        // accepted poses in the current assignment before preparing another transfer.
        Pose(admin,originA);Pose(guest,originA);Pose(third,originT);
        host.StepClustering(host.ClockMs+6000,true);
        Pose(admin,originA);Pose(guest,originA);Pose(third,originT);
        // Third makes a legitimate help request and immediately accepts their own
        // new invitation. Help traffic must not consume the consent lane.
        var rapid=Prepare("support.bring",third.PlayerId);
        Assert(rapid.prep.Code==AdminWorkbenchCode.Prepared,"new third invitation: "+rapid.prep.Message);
        Request(91,AdminWorkbenchPhase.Apply,"support.bring",grant.RunId,rapid.id,rapid.prep.PreviewId);
        Guid rapidToken=Frames(93).Single(f=>f.Type==AdminSupportWire.Kind.Invite).Token;
        Peer(93,AdminSupportWire.Kind.Help);
        Assert(third.AdminSupportHelp&&Frames(93).Any(f=>f.Type==AdminSupportWire.Kind.HelpOpen),"third help opens");
        transport.Sent.Clear();SendModWireMsg(host,93,AdminSupportWire.Pack(AdminSupportWire.Kind.Accept,rapidToken,""));
        Assert(third.Routing.RealPos==originA&&Frames(93).Any(f=>f.Type==AdminSupportWire.Kind.Result&&f.Token==rapidToken),"rapid Help then Accept uses independent consent lane");
        var announceOp=AdminWorkbenchWire.NewOperationId(grant.RunId);
        var announcement=Request(91,AdminWorkbenchPhase.Prepare,"support.notice",grant.RunId,announceOp,payload:AdminSupportWire.Notice(Guid.Empty,"Notice to all",true,false));
        Assert(announcement.Code==AdminWorkbenchCode.Prepared,"explicit audience prepared");
        third.AdminSupportReady=false;
        Assert(Request(91,AdminWorkbenchPhase.Apply,"support.notice",grant.RunId,announceOp,announcement.PreviewId).Code==AdminWorkbenchCode.Conflict&&Frames(92).Length==0,
            "changed or incompatible audience does not partially deliver");
        third.AdminSupportReady=true;
        var panelPreview=host.SupportPanelPrepareNotice(gi.PlayerId,false,true,"Warning",out object panelState);
        Assert(panelPreview.Code==AdminWorkbenchCode.Prepared&&host.SupportPanelNoticeDetails(panelState,out int count,out string label)&&count==1&&label.Contains("#"+g),"separate panel principal prepares exact target witness");
        transport.Sent.Clear();
        Assert(host.SupportPanelApplyNotice(panelState).Code==AdminWorkbenchCode.Applied&&Frames(92).Any(f=>f.Type==AdminSupportWire.Kind.Warning&&f.Text=="Server: Warning")&&Frames(93).Length==0,"panel uses server identity, exact target, no fake player");
        var offlineOp=AdminWorkbenchWire.NewOperationId(grant.RunId);
        var offline=Request(91,AdminWorkbenchPhase.Prepare,"support.notice",grant.RunId,offlineOp,payload:AdminSupportWire.Notice(gi.PlayerId,"Must not broadcast",false,false));
        Assert(offline.Code==AdminWorkbenchCode.Prepared,"recipient was online at preview");
        host.OnPeerDisconnected(guest.SessionId,"test-disconnect");
        Assert(Request(91,AdminWorkbenchPhase.Apply,"support.notice",grant.RunId,offlineOp,offline.PreviewId).Code==AdminWorkbenchCode.Conflict&&Frames(93).Length==0&&Frames(91).Length==0,
            "departed recipient is not broadcast or redirected");
        uint rejoined=AuthenticateModClient(host,transport,94,gi,"Guest",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,
            configureSignedHello:(hello,ack)=>hello.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        SendModWireMsg(host,94,AdminSupportWire.Hello());
        var fresh=host.Sessions.ByNetId[rejoined];
        Assert(fresh.AdminSupportReady&&fresh.NextAdminSupportControlAt==0,"new connection negotiated support");
        Peer(94,AdminSupportWire.Kind.Help);
        Assert(!fresh.AdminSupportHelp&&Frames(91).Length==0,"identity help cooldown survives reconnect");
    }

    private static void TestSupportReportControlWindow(string root)
    {
        var cfg = new ServerConfig { WorldId = "support-report-window", Port = 0, ShareMods = false, UseRealStarterWorld = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg);
        host.SupportTickets = new SupportTicketStore(Path.Combine(root, cfg.WorldId + "-tickets"));
        var firstIdentity = IdentityCrypto.GenerateIdentity();
        var secondIdentity = IdentityCrypto.GenerateIdentity();
        WorldClientSession Join(uint sid, ClientIdentity identity)
        {
            uint netId = AuthenticateModClient(host, tx, sid, identity, "Guest", Array.Empty<ModRegistrationRecord>(), out _,
                coreFeatures: HelloExtClientFeatures.CargoStorageAge, configureSignedHello: (h, offer) =>
                    h.AdminWorkbenchV1=offer.AdminWorkbenchV1);
            SendModWireMsg(host, sid, AdminSupportWire.Hello());
            return host.Sessions.ByNetId[netId];
        }
        void Begin(uint sid, Guid id)
        {
            var msg = SupportReportWire.PackBegin(id, "Help with the dock", "Thunderstore", "0.20.2", false, 0, null);
            var writer = new LiteNetLib.Utils.NetDataWriter();
            msg.Serialize(writer);
            host.OnPacketReceived(sid, PeerExt.FileTransferChannel, LiteNetLib.DeliveryMethod.ReliableOrdered,
                msg.Type, new ArraySegment<byte>(writer.CopyData()));
        }
        SupportReportWire.Frame[] Acks(uint sid) => tx.Sent.Where(p => p.SessionId == sid)
            .Select(p => p.Msg).OfType<WorldAdminEnvelopeMsg>()
            .Select(m => SupportReportWire.TryRead(m, out var f) ? f : null)
            .Where(f => f != null && f.Type == SupportReportWire.Kind.Ack).ToArray();

        var a = Join(97, firstIdentity);
        var b = Join(98, secondIdentity);
        host.ExecuteAdminCommand("pause on");
        SendModWireMsg(host, 97, AdminSupportWire.Pack(AdminSupportWire.Kind.Help, Guid.Empty, ""));
        SendModWireMsg(host, 98, AdminSupportWire.Pack(AdminSupportWire.Kind.Help, Guid.Empty, ""));
        SendModWireMsg(host, 97, AdminSupportWire.Pack(AdminSupportWire.Kind.CancelHelp, Guid.Empty, ""));
        tx.Sent.Clear();
        Guid latest = Guid.NewGuid(), departed = Guid.NewGuid();
        for (int i = 0; i < 5; i++) Begin(97, Guid.NewGuid());
        Begin(97, latest);
        Begin(98, departed);
        Assert(Acks(97).Length <= 1, "overlapping Begin requests cannot trigger a reply per packet");
        long due = Math.Max(a.NextAdminSupportControlAt, b.NextAdminSupportControlAt);
        host.OnPeerDisconnected(98, "test-reconnect");
        Join(98, secondIdentity); // same wire/session id, new authenticated connection

        Assert(System.Threading.SpinWait.SpinUntil(() => host.ClockMs >= due, 2000), "support control deadline elapsed");
        host.Tick(host.ClockMs);
        host.Tick(host.ClockMs);
        var replies = Acks(97);
        Assert(replies.Length == 1 && replies[0].ReportId == latest && replies[0].Status == SupportReportWire.AckCode.RateLimited,
            "a legitimate Begin after Help is answered once on idle tick with its current report ID, not after the client timeout");
        Assert(host.IsPaused && Acks(98).Length == 0 && !a.AdminSupportHelp && host.SupportTickets.CountOpenTickets() == 0,
            "a refusal cannot create a ticket, reopen help or reach a reconnected peer");
    }

    private static void TestBasicHelpCancellationKeepsPriorReport(string root)
    {
        var cfg = new ServerConfig { WorldId = "support-basic-cancel", Port = 0, ShareMods = false, UseRealStarterWorld = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg);
        string dir = Path.Combine(root, cfg.WorldId + "-tickets");
        host.SupportTickets = new SupportTicketStore(dir);
        var identity = IdentityCrypto.GenerateIdentity();
        Assert(host.SupportTickets.SaveTicket(new SupportTicketRecord
        {
            PlayerId = identity.PlayerId.ToString("N"), Description = "Previous connection's report",
        }, null, out var ticketId), "the saved previous report remains available to the admins");
        string path = Path.Combine(dir, ticketId + ".json");
        string before = File.ReadAllText(path);
        uint net = AuthenticateModClient(host, tx, 99, identity, "Guest", Array.Empty<ModRegistrationRecord>(), out _,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge, configureSignedHello: (h, offer) => h.AdminWorkbenchV1=offer.AdminWorkbenchV1);
        SendModWireMsg(host, 99, AdminSupportWire.Hello());
        SendModWireMsg(host, 99, AdminSupportWire.Pack(AdminSupportWire.Kind.Help, Guid.Empty, ""));
        Assert(host.Sessions.ByNetId[net].AdminSupportHelp, "basic help on a fresh connection is open");
        SendModWireMsg(host, 99, AdminSupportWire.Pack(AdminSupportWire.Kind.CancelHelp, Guid.Empty, ""));
        Assert(!host.Sessions.ByNetId[net].AdminSupportHelp && File.ReadAllText(path) == before,
            "cancel only closes the current basic request, not the previously submitted report");
    }

    private static void TestSupportReportTicketsAndLogs(string root)
    {
        // 1. Wire codec roundtrip and malformed validation
        Guid rid = Guid.NewGuid();
        byte[] sampleZip;
        using (var ms = new MemoryStream())
        {
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
            {
                var entry = zip.CreateEntry("coop-report.txt");
                using (var sw = new StreamWriter(entry.Open()))
                    sw.Write("test report line 1\ntest report line 2\n");
                var logEntry = zip.CreateEntry("BepInEx-LogOutput.log");
                using (var sw2 = new StreamWriter(logEntry.Open()))
                    sw2.Write(new string('A', 40000));
            }
            sampleZip = ms.ToArray();
        }
        byte[] sha;
        using (var s = System.Security.Cryptography.SHA256.Create()) sha = s.ComputeHash(sampleZip);

        Assert(SupportReportWire.TryRead(SupportReportWire.Ready(), out var readyFrame) && readyFrame.Type == SupportReportWire.Kind.Ready, "support report ready roundtrip");
        var beginPacket = SupportReportWire.PackBegin(rid, "Boat stuck near dock\nNeed help", "Full", "0.20.2", true, sampleZip.Length, sha);
        Assert(SupportReportWire.TryRead(beginPacket, out var parsedBegin) &&
            parsedBegin.Type == SupportReportWire.Kind.Begin &&
            parsedBegin.ReportId == rid &&
            parsedBegin.Description == "Boat stuck near dock\nNeed help" &&
            parsedBegin.HasLogs &&
            parsedBegin.TotalLogBytes == sampleZip.Length &&
            parsedBegin.ChunkCount == SupportReportWire.ComputeChunkCount(sampleZip.Length),
            "support report begin roundtrip");
        Assert(!SupportReportWire.ValidDescription("") && !SupportReportWire.ValidDescription("   ") &&
            !SupportReportWire.ValidDescription("<b>bad</b>") &&
            !SupportReportWire.ValidDescription(new string('x', SupportReportWire.MaxDescriptionChars + 1)),
            "support report description validation rejects empty, markup, and oversized text");
        string emojiAtLimit = new string('x', SupportReportWire.MaxDescriptionChars - 1) + "\U0001F600";
        Assert(SupportReportWire.ValidDescription(SupportReportWire.NormalizeDescription(emojiAtLimit)) &&
            SupportReportWire.NormalizeDescription("ok\uD83D") == "ok" &&
            SupportReportWire.NormalizeDescription("ok \U0001F600") == "ok \U0001F600",
            "support report description never keeps half a surrogate pair");

        // 2. End-to-end server reception, chunk assembly, persistence, and status count
        var cfg = new ServerConfig { WorldId = "support-tickets-test", Port = 0, ShareMods = false, UseRealStarterWorld = false };
        var adminId = IdentityCrypto.GenerateIdentity();
        var guest1 = IdentityCrypto.GenerateIdentity();
        var guest2 = IdentityCrypto.GenerateIdentity();
        cfg.AdminIds.Add(adminId.PlayerId.ToString("N"));
        string ticketDir = Path.Combine(root, cfg.WorldId + "-tickets");
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg);
        host.SupportTickets = new SupportTicketStore(ticketDir);

        uint aNet = AuthenticateModClient(host, tx, 81, adminId, "Admin", Array.Empty<ModRegistrationRecord>(), out _,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge, configureSignedHello: (h, ack) => h.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        uint g1Net = AuthenticateModClient(host, tx, 82, guest1, "SailorOne", Array.Empty<ModRegistrationRecord>(), out _,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge, configureSignedHello: (h, ack) => h.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        uint g2Net = AuthenticateModClient(host, tx, 83, guest2, "SailorTwo", Array.Empty<ModRegistrationRecord>(), out _,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge, configureSignedHello: (h, ack) => h.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        Assert(aNet > 1 && g1Net > 1 && g2Net > 1, "support report test peers authenticated");

        SupportReportWire.Frame[] ReportFrames(uint sid) => tx.Sent
            .Where(p => p.SessionId == sid)
            .Select(p => p.Msg)
            .OfType<WorldAdminEnvelopeMsg>()
            .Select(m => SupportReportWire.TryRead(m, out var f) ? f : null)
            .Where(f => f != null)
            .ToArray();

        foreach (uint sid in new uint[] { 81, 82, 83 })
        {
            tx.Sent.Clear();
            SendModWireMsg(host, sid, AdminSupportWire.Hello());
            Assert(ReportFrames(sid).Any(f => f.Type == SupportReportWire.Kind.Ready), "support hello negotiates SupportReportWire.Ready");
        }

        void SendFileChannel(uint sid, INetMessage msg)
        {
            var w = new LiteNetLib.Utils.NetDataWriter();
            msg.Serialize(w);
            byte[] b = w.CopyData();
            host.OnPacketReceived(sid, PeerExt.FileTransferChannel, LiteNetLib.DeliveryMethod.ReliableOrdered,
                msg.Type, new ArraySegment<byte>(b, 0, b.Length));
        }

        // Guest 1: text-only report (e.g. Thunderstore)
        tx.Sent.Clear();
        Guid r1 = Guid.NewGuid();
        SendFileChannel(82, SupportReportWire.PackBegin(r1, "Cannot moor at Dragon Cliffs", "Thunderstore", "0.20.2", false, 0, null));
        var ack1 = ReportFrames(82).Single(f => f.Type == SupportReportWire.Kind.Ack);
        Assert(ack1.ReportId == r1 && ack1.Status == SupportReportWire.AckCode.Accepted, "text-only support report accepted");
        Assert(host.Sessions.ByNetId[g1Net].AdminSupportHelp, "text-only report opens AdminSupportHelp");
        Assert(host.SupportTickets.CountOpenTickets() == 1, "ticket store persists text-only ticket");

        // Guest 1 cancels help: ticket stays on disk with playerCancelled=true
        SendModWireMsg(host, 82, AdminSupportWire.Pack(AdminSupportWire.Kind.CancelHelp, Guid.Empty, ""));
        Assert(!host.Sessions.ByNetId[g1Net].AdminSupportHelp, "cancel clears in-game help flag");
        string firstJson = Directory.GetFiles(ticketDir, "*.json").Single();
        var parsedFirst = SimpleJson.ParseObject(File.ReadAllText(firstJson));
        Assert(SimpleJson.GetBool(parsedFirst, "playerCancelled", false), "cancel marks persisted ticket as playerCancelled");

        // A replay of this exact accepted ID (even after Cancel) returns its original terminal result.
        tx.Sent.Clear();
        SendFileChannel(82, SupportReportWire.PackBegin(r1, "Cannot moor at Dragon Cliffs", "Thunderstore", "0.20.2", false, 0, null));
        long replayWindow = host.Sessions.ByNetId[g1Net].NextAdminSupportControlAt;
        Assert(System.Threading.SpinWait.SpinUntil(() => host.ClockMs >= replayWindow, 2000), "replay control deadline elapsed");
        host.Tick(host.ClockMs);
        var replay = ReportFrames(82).Single(f => f.Type == SupportReportWire.Kind.Ack);
        Assert(replay.ReportId == r1 && replay.Status == ack1.Status && replay.Message == ack1.Message &&
            !host.Sessions.ByNetId[g1Net].AdminSupportHelp && Directory.GetFiles(ticketDir, "*.json").Length == 1 &&
            !tx.Sent.Select(p => p.Msg).OfType<WorldAdminEnvelopeMsg>().Any(m =>
                AdminSupportWire.TryRead(m, out var op) && (op.Type == AdminSupportWire.Kind.HelpOpen || op.Type == AdminSupportWire.Kind.Result)),
            "replayed receipt is identical and cannot reopen help, create a second ticket or notify admins again");

        // Guest 2: report with multi-chunk ZIP log archive (Full edition)
        // Make sure payload spans at least 2 chunks (> 32 KB)
        byte[] largeZip;
        using (var ms = new MemoryStream())
        {
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
            {
                var rng = new Random(42);
                byte[] noise = new byte[40000];
                rng.NextBytes(noise);
                var entry = zip.CreateEntry("BepInEx-LogOutput.log", System.IO.Compression.CompressionLevel.NoCompression);
                using var es = entry.Open();
                es.Write(noise, 0, noise.Length);
            }
            largeZip = ms.ToArray();
        }
        Assert(largeZip.Length > SupportReportWire.MaxChunkBytes, "test zip spans multiple chunks");
        byte[] largeSha;
        using (var s = System.Security.Cryptography.SHA256.Create()) largeSha = s.ComputeHash(largeZip);

        tx.Sent.Clear();
        Guid r2 = Guid.NewGuid();
        var upload = SupportReportWire.PackBegin(r2, "Inventory desync after trade", "Full", "0.20.2", true, largeZip.Length, largeSha);
        SendFileChannel(83, upload);
        Guid competing = Guid.NewGuid();
        SendFileChannel(83, SupportReportWire.PackBegin(competing, "Second report", "Full", "0.20.2", false, 0, null));
        SendFileChannel(83, upload); // same ID: do not refuse or replace the active transfer
        long uploadWindow = host.Sessions.ByNetId[g2Net].NextAdminSupportControlAt;
        Assert(System.Threading.SpinWait.SpinUntil(() => host.ClockMs >= uploadWindow, 2000), "upload control deadline elapsed");
        host.Tick(host.ClockMs);
        var competingAck = ReportFrames(83).Single(f => f.Type == SupportReportWire.Kind.Ack);
        Assert(competingAck.ReportId == competing && competingAck.Status == SupportReportWire.AckCode.RateLimited,
            "a competing Begin receives a bounded refusal; the existing upload receives no premature terminal Ack");
        tx.Sent.Clear();
        ushort chunks = SupportReportWire.ComputeChunkCount(largeZip.Length);
        int off = 0;
        for (ushort idx = 0; idx < chunks; idx++)
        {
            int len = Math.Min(SupportReportWire.MaxChunkBytes, largeZip.Length - off);
            SendFileChannel(83, SupportReportWire.PackChunk(r2, idx, largeZip, off, len));
            off += len;
        }
        var ack2 = ReportFrames(83).Single(f => f.Type == SupportReportWire.Kind.Ack);
        Assert(ack2.ReportId == r2 && ack2.Status == SupportReportWire.AckCode.Accepted, "multi-chunk log report accepted");
        Assert(Directory.GetFiles(ticketDir, "*.zip").Length == 1, "log zip saved alongside ticket json");
        Assert(Directory.GetFiles(ticketDir, "*.json").Length == 2, "two tickets saved");
        var statusObj = host.BuildPanelStatusObject("running", 7777, 10, "0.20.2");
        Assert(SimpleJson.GetInt(statusObj, "openSupportTickets", 0) == 2, "panel status reports openSupportTickets");

        // Guest 2 retry while help is already open is rejected without creating a duplicate ticket
        tx.Sent.Clear();
        Guid r3 = Guid.NewGuid();
        host.Sessions.ByNetId[g2Net].NextAdminSupportControlAt = 0;
        SendFileChannel(83, SupportReportWire.PackBegin(r3, "Duplicate while open", "Full", "0.20.2", false, 0, null));
        var ack3 = ReportFrames(83).Single(f => f.Type == SupportReportWire.Kind.Ack);
        Assert(ack3.Status == SupportReportWire.AckCode.Rejected, "duplicate help ticket while open is rejected");
        Assert(Directory.GetFiles(ticketDir, "*.json").Length == 2, "duplicate open attempt does not create a third ticket");

        // After cancelling help, immediate retry is still rate-limited by the 20s identity cooldown
        SendModWireMsg(host, 83, AdminSupportWire.Pack(AdminSupportWire.Kind.CancelHelp, Guid.Empty, ""));
        tx.Sent.Clear();
        Guid r4 = Guid.NewGuid();
        host.Sessions.ByNetId[g2Net].NextAdminSupportControlAt = 0;
        SendFileChannel(83, SupportReportWire.PackBegin(r4, "Spam retry after cancel", "Full", "0.20.2", false, 0, null));
        var ack4 = ReportFrames(83).Single(f => f.Type == SupportReportWire.Kind.Ack);
        Assert(ack4.Status == SupportReportWire.AckCode.RateLimited, "rapid second help ticket after cancel is rate-limited");

        // Fresh guest: aborted Begin(hasLogs=true) triggers short Begin cooldown against rapid retry spam
        var guest3 = IdentityCrypto.GenerateIdentity();
        uint g3Net = AuthenticateModClient(host, tx, 84, guest3, "SailorThree", Array.Empty<ModRegistrationRecord>(), out _,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge, configureSignedHello: (h, ack) => h.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        Assert(g3Net > 1, "guest3 authenticated");
        SendModWireMsg(host, 84, AdminSupportWire.Hello());
        tx.Sent.Clear();
        Guid r5 = Guid.NewGuid();
        SendFileChannel(84, SupportReportWire.PackBegin(r5, "Started but aborted", "Full", "0.20.2", true, largeZip.Length, largeSha));
        host.Sessions.ByNetId[g3Net].NextAdminSupportControlAt = 0;
        Guid r6 = Guid.NewGuid();
        SendFileChannel(84, SupportReportWire.PackBegin(r6, "Immediate second begin", "Full", "0.20.2", true, largeZip.Length, largeSha));
        var ack6 = ReportFrames(84).Single(f => f.Type == SupportReportWire.Kind.Ack);
        Assert(ack6.ReportId == r6 && ack6.Status == SupportReportWire.AckCode.RateLimited, "rapid Begin spam is rate-limited");
        Assert(Directory.GetFiles(ticketDir, "*.json").Length == 2, "aborted begins do not create tickets");

        // A teleport that starts mid-upload must not break the chunk sequence; a new report then gets an answer.
        var guest4 = IdentityCrypto.GenerateIdentity();
        uint g4Net = AuthenticateModClient(host, tx, 86, guest4, "SailorFour", Array.Empty<ModRegistrationRecord>(), out _,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge, configureSignedHello: (h, ack) => h.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        SendModWireMsg(host, 86, AdminSupportWire.Hello());
        var g4 = host.Sessions.ByNetId[g4Net];
        tx.Sent.Clear();
        g4.AdminDirectTeleportPending = true;
        SendFileChannel(86, SupportReportWire.PackBegin(Guid.NewGuid(), "Sent during teleport", "Full", "0.20.2", false, 0, null));
        Assert(ReportFrames(86).Single(f => f.Type == SupportReportWire.Kind.Ack).Status == SupportReportWire.AckCode.Rejected,
            "report begun during a teleport is answered, not dropped");
        g4.AdminDirectTeleportPending = false;
        tx.Sent.Clear();
        Guid r7 = Guid.NewGuid();
        var nextUpload = SupportReportWire.PackBegin(r7, "Teleported mid-upload", "Full", "0.20.2", true, largeZip.Length, largeSha);
        SendFileChannel(86, nextUpload); // still inside the previous Begin's control window
        long teleportWindow = g4.NextAdminSupportControlAt;
        Assert(System.Threading.SpinWait.SpinUntil(() => host.ClockMs >= teleportWindow, 2000), "teleport control deadline elapsed");
        SendFileChannel(86, nextUpload); // retry reaches the server before its next idle tick
        host.Tick(host.ClockMs);
        g4.AdminDirectTeleportPending = true;
        off = 0;
        for (ushort idx = 0; idx < chunks; idx++)
        {
            int len = Math.Min(SupportReportWire.MaxChunkBytes, largeZip.Length - off);
            SendFileChannel(86, SupportReportWire.PackChunk(r7, idx, largeZip, off, len));
            off += len;
        }
        g4.AdminDirectTeleportPending = false;
        Assert(ReportFrames(86).Single(f => f.Type == SupportReportWire.Kind.Ack).Status == SupportReportWire.AckCode.Accepted,
            "teleport during upload keeps the report");

        // A report remains for admins after disconnect. A fresh, basic Help on the new
        // connection has no durable ticket, even though the same player owns the earlier report.
        string earlierReport = Directory.GetFiles(ticketDir, "*.json").Single(file =>
            SimpleJson.GetString(SimpleJson.ParseObject(File.ReadAllText(file)), "reportId", "") == r7.ToString("N"));
        string earlierBytes = File.ReadAllText(earlierReport);
        host.OnPeerDisconnected(86, "ordinary reconnect");
        uint rejoined = AuthenticateModClient(host, tx, 86, guest4, "SailorFour", Array.Empty<ModRegistrationRecord>(), out _,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge, configureSignedHello: (h, offer) =>
                h.AdminWorkbenchV1=offer.AdminWorkbenchV1);
        SendModWireMsg(host, 86, AdminSupportWire.Hello());
        var cooldowns = (System.Collections.Generic.Dictionary<Guid, long>)typeof(WorldServerHost)
            .GetField("_nextSupportHelpByPlayer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .GetValue(host);
        cooldowns[guest4.PlayerId] = host.ClockMs; // model expiry without a 20-second sleep
        SendModWireMsg(host, 86, AdminSupportWire.Pack(AdminSupportWire.Kind.Help, Guid.Empty, ""));
        Assert(host.Sessions.ByNetId[rejoined].AdminSupportHelp, "the fresh basic help request is open");
        SendModWireMsg(host, 86, AdminSupportWire.Pack(AdminSupportWire.Kind.CancelHelp, Guid.Empty, ""));
        Assert(!host.Sessions.ByNetId[rejoined].AdminSupportHelp && File.ReadAllText(earlierReport) == earlierBytes,
            "cancelling a new basic request must not mark the previous connection's detailed report cancelled");

        // The ticket store itself: refused writes, stale cancels, and changes made by the panel process.
        string storeDir = Path.Combine(root, "support-store");
        var store = new SupportTicketStore(storeDir);
        Guid pid = Guid.NewGuid();
        SupportTicketRecord Ticket() => new SupportTicketRecord { PlayerId = pid.ToString("N"), Description = "store" };
        Assert(store.SaveTicket(Ticket(), largeZip, out string keptId), "store saves a ticket");
        string keptPath = Path.Combine(storeDir, keptId + ".json");
        string keptBytes = File.ReadAllText(keptPath);
        store.MarkPlayerCancelled(Guid.NewGuid(), keptId);
        Assert(File.ReadAllText(keptPath) == keptBytes, "an exact ticket still belongs to the player who submitted it");
        if (OperatingSystem.IsWindows())
        {
            using (new FileStream(keptPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                store.MarkPlayerCancelled(pid, keptId);
            Assert(File.Exists(keptPath) && Directory.GetFiles(storeDir, "*.tmp").Length == 0,
                "a ticket that another process holds open survives a refused update");
        }
        Assert(store.CountOpenTickets() == 1, "store counts one open ticket");
        // Pruning goes by name order: names of the same second differ only by a random suffix.
        var small = new SupportTicketStore(Path.Combine(root, "support-store-small"), null, maxTickets: 1);
        var older = Ticket(); older.CreatedUtcMs = 1798700000000;
        var newer = Ticket(); newer.CreatedUtcMs = 1798700100000;
        small.SaveTicket(older, largeZip, out _);
        small.SaveTicket(newer, largeZip, out string newerId);
        Assert(Directory.GetFiles(small.DirectoryPath).Select(Path.GetFileNameWithoutExtension).Distinct().Single() == newerId,
            "pruning removes both files of the older ticket");

        // Nothing can be written: the player and the log are told the truth, and no earlier ticket is touched.
        var guest5 = IdentityCrypto.GenerateIdentity();
        uint g5Net = AuthenticateModClient(host, tx, 87, guest5, "SailorFive", Array.Empty<ModRegistrationRecord>(), out _,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge, configureSignedHello: (h, ack) => h.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        SendModWireMsg(host, 87, AdminSupportWire.Hello());
        Assert(g5Net > 1, "guest5 authenticated");
        string blocked = Path.Combine(root, "support-store-blocked");
        File.WriteAllText(blocked, "a file where the directory should be");
        var goodStore = host.SupportTickets;
        host.SupportTickets = new SupportTicketStore(blocked);
        tx.Sent.Clear();
        SendFileChannel(87, SupportReportWire.PackBegin(Guid.NewGuid(), "Disk is full", "Thunderstore", "0.20.2", false, 0, null));
        host.SupportTickets = goodStore;
        Assert(ReportFrames(87).Single(f => f.Type == SupportReportWire.Kind.Ack).Message.Contains("could not be saved"),
            "a text-only report that was not saved is not reported as sent");

        // 3. Server without SupportTickets (e.g. Embedded Host) must NOT advertise SupportReportWire.Ready
        var noStoreCfg = new ServerConfig { WorldId = "support-tickets-nostore", Port = 0, ShareMods = false, UseRealStarterWorld = false };
        var txNoStore = new ModApiSmokeTransport();
        using var noStoreHost = new WorldServerHost(Path.Combine(root, noStoreCfg.WorldId), txNoStore, noStoreCfg);
        uint nsNet = AuthenticateModClient(noStoreHost, txNoStore, 85, guest1, "SailorOne", Array.Empty<ModRegistrationRecord>(), out _,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge, configureSignedHello: (h, ack) => h.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        Assert(nsNet > 1, "no-store peer authenticated");
        txNoStore.Sent.Clear();
        SendModWireMsg(noStoreHost, 85, AdminSupportWire.Hello());
        bool gotSupportReady = txNoStore.Sent.Where(p => p.SessionId == 85).Select(p => p.Msg).OfType<WorldAdminEnvelopeMsg>()
            .Any(m => AdminSupportWire.TryRead(m, out var f) && f.Type == AdminSupportWire.Kind.Ready);
        bool gotReportReady = txNoStore.Sent.Where(p => p.SessionId == 85).Select(p => p.Msg).OfType<WorldAdminEnvelopeMsg>()
            .Any(m => SupportReportWire.TryRead(m, out var f) && f.Type == SupportReportWire.Kind.Ready);
        Assert(gotSupportReady && !gotReportReady, "server without SupportTickets advertises AdminSupport but not SupportReportWire.Ready");
    }

    private static void TestSupportTicketAdminRepliesAndResolve(string root)
    {
        // 1. SplitReplyForNotice covers short, long multi-part, sanitization, and UTF-16 surrogate boundaries.
        var shortParts = SupportTicketStore.SplitReplyForNotice("  <Fixed>\n\tyour\r\nboat!  ");
        Assert(shortParts.Count == 1 && shortParts[0] == "Admin: Fixed your boat!" && AdminSupportWire.ValidText(shortParts[0]),
            "short reply sanitized into one valid notice");

        string longRussian = string.Join(" ", Enumerable.Repeat("Привет, перенесли шлюп в порт Fort Aestrin!", 10));
        var longParts = SupportTicketStore.SplitReplyForNotice(longRussian);
        Assert(longParts.Count >= 2 && longParts.Count <= SupportTicketStore.MaxReplyNoticeParts,
            "long reply splits into bounded multi-part notices");
        Assert(longParts[0].StartsWith("[1/" + longParts.Count + "] Admin: ", StringComparison.Ordinal),
            "first multi-part notice carries index and Admin prefix");
        foreach (string p in longParts)
            Assert(AdminSupportWire.ValidText(p) && p.Length <= AdminSupportWire.MaxText, "every reply part is wire-valid");

        string emojiRun = new string('a', 82) + "⛵⛵⛵⛵⛵⛵⛵⛵⛵⛵";
        var emojiParts = SupportTicketStore.SplitReplyForNotice(emojiRun);
        Assert(emojiParts.Count == 2 && emojiParts.All(AdminSupportWire.ValidText),
            "splitting never breaks a UTF-16 surrogate pair");

        // 2. End-to-end delivery: online reply+resolve, online resolve-only, offline login delivery, world isolation.
        var cfg = new ServerConfig { WorldId = "support-replies-world", Port = 0, ShareMods = false, UseRealStarterWorld = false };
        var tx = new ModApiSmokeTransport();
        string ticketDir = Path.Combine(root, "support-replies-tickets");
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg)
        {
            SupportTickets = new SupportTicketStore(ticketDir),
        };

        var onlinePlayer = IdentityCrypto.GenerateIdentity();
        var offlinePlayer = IdentityCrypto.GenerateIdentity();
        var resolveOnlyPlayer = IdentityCrypto.GenerateIdentity();

        uint onlineNet = AuthenticateModClient(host, tx, 201, onlinePlayer, "OnlineCaptain", Array.Empty<ModRegistrationRecord>(), out _,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge, configureSignedHello: (h, ack) => h.AdminWorkbenchV1 = ack.AdminWorkbenchV1);
        uint resolveNet = AuthenticateModClient(host, tx, 202, resolveOnlyPlayer, "ResolveOnly", Array.Empty<ModRegistrationRecord>(), out _,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge, configureSignedHello: (h, ack) => h.AdminWorkbenchV1 = ack.AdminWorkbenchV1);
        Assert(onlineNet > 1 && resolveNet > 1, "online test players authenticated");

        SendModWireMsg(host, 201, AdminSupportWire.Hello());
        SendModWireMsg(host, 202, AdminSupportWire.Hello());

        var sOnline = host.Sessions.ByNetId[onlineNet];
        var sResolve = host.Sessions.ByNetId[resolveNet];
        // Model sessions having been ready past the 2 s join fade-in delay.
        sOnline.AdminSupportReadyAt = host.ClockMs - 5000;
        sResolve.AdminSupportReadyAt = host.ClockMs - 5000;

        // Both players open detailed tickets.
        SendModWireMsg(host, 201, SupportReportWire.PackBegin(Guid.NewGuid(), "Stuck on reef", "Full", "0.21.0", false, 0, null));
        SendModWireMsg(host, 202, SupportReportWire.PackBegin(Guid.NewGuid(), "Need unstuck", "Full", "0.21.0", false, 0, null));
        Assert(sOnline.AdminSupportHelp && !string.IsNullOrEmpty(sOnline.ActiveSupportTicketId), "online ticket active");
        Assert(sResolve.AdminSupportHelp && !string.IsNullOrEmpty(sResolve.ActiveSupportTicketId), "resolve-only ticket active");
        string onlineTicketId = sOnline.ActiveSupportTicketId;
        string resolveTicketId = sResolve.ActiveSupportTicketId;

        // Panel resolves resolveTicketId without a reply, and replies + resolves onlineTicketId.
        string resolveJsonPath = Path.Combine(ticketDir, resolveTicketId + ".json");
        var resolveObj = SimpleJson.ParseObject(File.ReadAllText(resolveJsonPath));
        resolveObj["status"] = "resolved";
        File.WriteAllText(resolveJsonPath, SimpleJson.SerializeObject(resolveObj, false));

        string onlineJsonPath = Path.Combine(ticketDir, onlineTicketId + ".json");
        string replyId1 = Guid.NewGuid().ToString("N");
        var onlineObj = SimpleJson.ParseObject(File.ReadAllText(onlineJsonPath));
        onlineObj["status"] = "resolved";
        onlineObj["replies"] = new System.Collections.Generic.List<object>
        {
            new System.Collections.Generic.Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["id"] = replyId1,
                ["text"] = "Moved your boat to Fort Aestrin pier!",
                ["createdUtcMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            },
        };
        string panelWrittenJson = SimpleJson.SerializeObject(onlineObj, false);
        File.WriteAllText(onlineJsonPath, panelWrittenJson);

        // Also seed a pending reply for the offline player, plus a reply from a DIFFERENT world that must NOT deliver.
        string offlineTicketId = "20270101-120000-off00001";
        string offlineReplyId = Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(ticketDir, offlineTicketId + ".json"), SimpleJson.SerializeObject(
            new System.Collections.Generic.Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["id"] = offlineTicketId,
                ["status"] = "resolved",
                ["worldId"] = cfg.WorldId,
                ["playerId"] = offlinePlayer.PlayerId.ToString("N"),
                ["description"] = "Offline bug report",
                ["replies"] = new System.Collections.Generic.List<object>
                {
                    new System.Collections.Generic.Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["id"] = offlineReplyId,
                        ["text"] = "Fixed while you were away!",
                        ["createdUtcMs"] = 1798800000000L,
                    },
                },
            }, false));

        string otherWorldTicketId = "20270101-120001-oth00001";
        string otherWorldReplyId = Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(ticketDir, otherWorldTicketId + ".json"), SimpleJson.SerializeObject(
            new System.Collections.Generic.Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["id"] = otherWorldTicketId,
                ["status"] = "resolved",
                ["worldId"] = "different-world-id",
                ["playerId"] = offlinePlayer.PlayerId.ToString("N"),
                ["description"] = "Other world bug",
                ["replies"] = new System.Collections.Generic.List<object>
                {
                    new System.Collections.Generic.Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["id"] = otherWorldReplyId,
                        ["text"] = "Should never cross worlds",
                        ["createdUtcMs"] = 1798800001000L,
                    },
                },
            }, false));

        System.Collections.Generic.List<AdminSupportWire.Frame> SupportFrames(uint sid) =>
            tx.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<WorldAdminEnvelopeMsg>()
                .Select(m => AdminSupportWire.TryRead(m, out var f) ? f : null).Where(f => f != null).ToList();

        // Force tick delivery check.
        var nextCheckField = typeof(WorldServerHost).GetField("_nextSupportDeliveryCheckAt",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var tickMethod = typeof(WorldServerHost).GetMethod("TickSupportTicketDeliveries",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        tx.Sent.Clear();
        nextCheckField.SetValue(host, 0L);
        tickMethod.Invoke(host, new object[] { host.ClockMs });

        var onlineFrames = SupportFrames(201);
        Assert(onlineFrames.Count == 2 &&
            onlineFrames[0].Type == AdminSupportWire.Kind.HelpClosed && onlineFrames[0].Text == "" &&
            onlineFrames[1].Type == AdminSupportWire.Kind.Notice && onlineFrames[1].Text == "Admin: Moved your boat to Fort Aestrin pier!",
            "online player gets silent HelpClosed followed by admin reply banner");
        Assert(!sOnline.AdminSupportHelp && sOnline.ActiveSupportTicketId == null, "online ticket state cleared");
        Assert(File.ReadAllText(onlineJsonPath) == panelWrittenJson, "server ack sidecar never overwrites panel json");
        Assert(File.Exists(Path.Combine(ticketDir, onlineTicketId + ".ack")), "server wrote .ack sidecar");

        var resolveFrames = SupportFrames(202);
        Assert(resolveFrames.Count == 1 &&
            resolveFrames[0].Type == AdminSupportWire.Kind.HelpClosed &&
            resolveFrames[0].Text == "Help request resolved.",
            "resolve without reply notifies online player with HelpClosed toast");
        Assert(!sResolve.AdminSupportHelp, "resolve-only ticket state cleared");

        // Second tick must NOT re-deliver the already acknowledged reply.
        tx.Sent.Clear();
        nextCheckField.SetValue(host, 0L);
        tickMethod.Invoke(host, new object[] { host.ClockMs });
        Assert(SupportFrames(201).Count == 0 && SupportFrames(202).Count == 0, "no duplicate deliveries on repeat ticks");

        // Offline player joins: nothing delivered before 2 s delay, then exact world reply delivered once.
        uint offNet = AuthenticateModClient(host, tx, 203, offlinePlayer, "OfflineCaptain", Array.Empty<ModRegistrationRecord>(), out _,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge, configureSignedHello: (h, ack) => h.AdminWorkbenchV1 = ack.AdminWorkbenchV1);
        Assert(offNet > 1, "offline player joined");
        SendModWireMsg(host, 203, AdminSupportWire.Hello());
        tx.Sent.Clear();
        tickMethod.Invoke(host, new object[] { host.ClockMs });
        Assert(SupportFrames(203).Count == 0, "reply waits until join delay passes");

        var sOff = host.Sessions.ByNetId[offNet];
        sOff.AdminSupportReadyAt = host.ClockMs - 3000;
        tickMethod.Invoke(host, new object[] { host.ClockMs });
        var offFrames = SupportFrames(203);
        Assert(offFrames.Count == 1 && offFrames[0].Type == AdminSupportWire.Kind.Notice &&
            offFrames[0].Text == "Admin: Fixed while you were away!",
            "offline player receives pending reply on login and ignores other-world tickets");
        Assert(File.Exists(Path.Combine(ticketDir, offlineTicketId + ".ack")), "offline reply ack written");
        Assert(!File.Exists(Path.Combine(ticketDir, otherWorldTicketId + ".ack")), "other-world reply untouched");
    }

    private static void TestSupportTicketPlayerHistory(string root)
    {
        // 1. Wire round-trip and malformed rejection for HistoryReady / HistoryRequest / HistoryResponse.
        var readyFrame = SupportReportWire.HistoryReady();
        Assert(SupportReportWire.TryRead(readyFrame, out var parsedReady) &&
            parsedReady.Type == SupportReportWire.Kind.HistoryReady, "HistoryReady round-trip");

        Guid reqId = Guid.NewGuid();
        var reqFrame = SupportReportWire.PackHistoryRequest(reqId);
        Assert(SupportReportWire.TryRead(reqFrame, out var parsedReq) &&
            parsedReq.Type == SupportReportWire.Kind.HistoryRequest && parsedReq.ReportId == reqId,
            "HistoryRequest round-trip");

        var sample = new[]
        {
            new SupportReportWire.HistoryTicket
            {
                Id = "20270101-120000-hist0001",
                CreatedUtcMs = 1798800000000L,
                ResolvedUtcMs = 1798800100000L,
                IsResolved = true,
                PlayerCancelled = false,
                HasLogs = true,
                Description = "Boat stuck on reef\nLine 2",
                Replies = new[]
                {
                    new SupportReportWire.HistoryReply { CreatedUtcMs = 1798800050000L, Text = "Checking logs" },
                    new SupportReportWire.HistoryReply { CreatedUtcMs = 1798800100000L, Text = "Moved your boat to pier!" },
                },
            },
        };
        var respFrame = SupportReportWire.PackHistoryResponse(reqId, sample);
        Assert(SupportReportWire.TryRead(respFrame, out var parsedResp) &&
            parsedResp.Type == SupportReportWire.Kind.HistoryResponse &&
            parsedResp.ReportId == reqId &&
            parsedResp.Tickets.Length == 1 &&
            parsedResp.Tickets[0].Id == "20270101-120000-hist0001" &&
            parsedResp.Tickets[0].IsResolved &&
            parsedResp.Tickets[0].HasLogs &&
            parsedResp.Tickets[0].Replies.Length == 2 &&
            parsedResp.Tickets[0].Replies[1].Text == "Moved your boat to pier!",
            "HistoryResponse round-trip");

        // Truncation and trailing bytes must be rejected.
        for (int i = 0; i < respFrame.Payload.Length; i++)
            Assert(!SupportReportWire.TryRead(new WorldAdminEnvelopeMsg
            {
                SubType = SupportReportWire.Subtype,
                Payload = respFrame.Payload.Take(i).ToArray(),
            }, out _), "truncated HistoryResponse rejected at " + i);
        Assert(!SupportReportWire.TryRead(new WorldAdminEnvelopeMsg
        {
            SubType = SupportReportWire.Subtype,
            Payload = respFrame.Payload.Concat(new byte[] { 0 }).ToArray(),
        }, out _), "trailing byte on HistoryResponse rejected");

        // 2. WorldServer serves ONLY the requesting player's tickets from THIS world, newest first,
        // never leaks another player's tickets or internal-only adminNote, and rate-limits rapid requests.
        var cfg = new ServerConfig { WorldId = "support-history-world", Port = 0, ShareMods = false, UseRealStarterWorld = false };
        var tx = new ModApiSmokeTransport();
        string ticketDir = Path.Combine(root, "support-history-tickets");
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg)
        {
            SupportTickets = new SupportTicketStore(ticketDir),
        };

        var p1 = IdentityCrypto.GenerateIdentity();
        var p2 = IdentityCrypto.GenerateIdentity();
        uint p1Net = AuthenticateModClient(host, tx, 211, p1, "HistPlayerOne", Array.Empty<ModRegistrationRecord>(), out _,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge, configureSignedHello: (h, ack) => h.AdminWorkbenchV1 = ack.AdminWorkbenchV1);
        uint p2Net = AuthenticateModClient(host, tx, 212, p2, "HistPlayerTwo", Array.Empty<ModRegistrationRecord>(), out _,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge, configureSignedHello: (h, ack) => h.AdminWorkbenchV1 = ack.AdminWorkbenchV1);
        Assert(p1Net > 1 && p2Net > 1, "history test peers authenticated");

        tx.Sent.Clear();
        SendModWireMsg(host, 211, AdminSupportWire.Hello());
        SendModWireMsg(host, 212, AdminSupportWire.Hello());
        bool gotHistoryReady = tx.Sent.Where(p => p.SessionId == 211).Select(p => p.Msg).OfType<WorldAdminEnvelopeMsg>()
            .Any(m => SupportReportWire.TryRead(m, out var f) && f.Type == SupportReportWire.Kind.HistoryReady);
        Assert(gotHistoryReady, "server with SupportTickets advertises HistoryReady");

        Directory.CreateDirectory(ticketDir);
        void WriteTicket(string id, string playerId, string worldId, long createdMs, string status, string desc, string adminNote, params (long ts, string text)[] replies)
        {
            var dict = new System.Collections.Generic.Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["id"] = id,
                ["createdUtcMs"] = createdMs,
                ["status"] = status,
                ["worldId"] = worldId,
                ["playerId"] = playerId,
                ["description"] = desc,
                ["adminNote"] = adminNote ?? "",
                ["hasLogs"] = true,
            };
            if (replies != null && replies.Length > 0)
            {
                var list = new System.Collections.Generic.List<object>();
                foreach (var r in replies)
                {
                    list.Add(new System.Collections.Generic.Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["id"] = Guid.NewGuid().ToString("N"),
                        ["createdUtcMs"] = r.ts,
                        ["text"] = r.text,
                    });
                }
                dict["replies"] = list;
            }
            File.WriteAllText(Path.Combine(ticketDir, id + ".json"), SimpleJson.SerializeObject(dict, false));
        }

        WriteTicket("20270101-100000-p1old001", p1.PlayerId.ToString("N"), cfg.WorldId, 1798800001000L, "resolved",
            "Older bug", "Private internal note", (1798800002000L, "Public admin reply"));
        WriteTicket("20270101-110000-p1new002", p1.PlayerId.ToString("N"), cfg.WorldId, 1798800005000L, "open",
            "Newer bug", "Internal note only");
        WriteTicket("20270101-115000-p1oth003", p1.PlayerId.ToString("N"), "other-world-id", 1798800009000L, "open",
            "Other world bug", "");
        WriteTicket("20270101-120000-p2sec004", p2.PlayerId.ToString("N"), cfg.WorldId, 1798800010000L, "open",
            "Player two secret bug", "", (1798800011000L, "Secret reply to p2"));

        tx.Sent.Clear();
        Guid r1 = Guid.NewGuid();
        SendModWireMsg(host, 211, SupportReportWire.PackHistoryRequest(r1));
        var responses = tx.Sent.Where(p => p.SessionId == 211).Select(p => p.Msg).OfType<WorldAdminEnvelopeMsg>()
            .Select(m => SupportReportWire.TryRead(m, out var f) ? f : null)
            .Where(f => f != null && f.Type == SupportReportWire.Kind.HistoryResponse).ToList();
        Assert(responses.Count == 1 && responses[0].ReportId == r1, "single HistoryResponse received");
        var tickets = responses[0].Tickets;
        Assert(tickets.Length == 2, "player 1 sees only own 2 tickets in this world");
        Assert(tickets[0].Id == "20270101-110000-p1new002" && tickets[0].Replies.Length == 0,
            "newest ticket first and internal-only adminNote is never exposed as a reply");
        Assert(tickets[1].Id == "20270101-100000-p1old001" && tickets[1].IsResolved &&
            tickets[1].Replies.Length == 1 && tickets[1].Replies[0].Text == "Public admin reply",
            "older ticket includes explicit admin reply");

        // Immediate second request within 1s cooldown is ignored.
        tx.Sent.Clear();
        SendModWireMsg(host, 211, SupportReportWire.PackHistoryRequest(Guid.NewGuid()));
        Assert(!tx.Sent.Any(p => p.SessionId == 211), "rapid history request is rate-limited");
    }
}

