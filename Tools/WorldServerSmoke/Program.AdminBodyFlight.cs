using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminBodyFlightLease()
    {
        var a=new Vector3(12,5,13);
        var zeroEpoch=new AdminBodyFlightLease(10,11,12,Guid.NewGuid(),3,7,0,19,a,false,1000);
        Assert(zeroEpoch.SameScope(10,11,12,zeroEpoch.Player,3,7,0,19)&&
            !zeroEpoch.SameScope(10,11,12,zeroEpoch.Player,3,7,1,19),"fresh native pose epoch zero valid; relocation revokes");
        Assert(AdminBodyFlightWire.IsRelease(AdminBodyFlightWire.End(zeroEpoch.Token,10,0).Payload,zeroEpoch.Token,10,0)&&
            !AdminBodyFlightWire.IsRelease(AdminBodyFlightWire.End(zeroEpoch.Token,10,0).Payload,zeroEpoch.Token,10,1),"zero-epoch exact cleanup witness");
        var f=new AdminBodyFlightLease(10,11,12,Guid.NewGuid(),3,7,9,19,a,false,1000);
        Assert(!f.NoClip && f.ExpiresAt==1000+AdminBodyFlightWire.DurationMs,"flight bounded; collision on by default");
        Assert(f.SameScope(10,11,12,f.Player,3,7,9,19),"exact link/run/pose scope");
        Assert(!f.SameScope(11,11,12,f.Player,3,7,9,19)&&!f.SameScope(10,12,12,f.Player,3,7,9,19)&&
            !f.SameScope(10,11,13,f.Player,3,7,9,19)&&!f.SameScope(10,11,12,Guid.NewGuid(),3,7,9,19)&&
            !f.SameScope(10,11,12,f.Player,4,7,9,19)&&!f.SameScope(10,11,12,f.Player,3,8,9,19)&&
            !f.SameScope(10,11,12,f.Player,3,7,10,19)&&!f.SameScope(10,11,12,f.Player,3,7,9,20),"all stale authority witnesses refused");
        Assert(f.AcceptProjection(1010,19,1,a) && !f.AcceptProjection(1011,19,1,a) &&
            !f.AcceptProjection(1011,19,2,a),"replay and rate bounded");
        Assert(!f.AcceptProjection(1350,18,2,a) && !f.AcceptProjection(1350,19,2,new Vector3(float.NaN,0,0)) &&
            !f.AcceptProjection(1350,19,2,a+new Vector3(300,0,0))&&!f.AcceptProjection(1350,19,2,a+new Vector3(0,200,0)) &&
            !f.AcceptProjection(1350,19,2,a+new Vector3(32,0,0)),"expired serial, nonfinite, radius, altitude and flight-speed caps");
        Assert(f.AcceptProjection(1350,19,2,a+new Vector3(5,2,0))&&!f.AcceptProjection(f.ExpiresAt,19,3,a),"legitimate flight and TTL");
        Assert(f.Anchor==a,"visual samples never move return anchor");
    }


    // Exercise the real scoped flight actions + real pose/election reducers with signed host sessions.
    // The LAB proof/launch and non-privileged ingress are tested separately, not bypassed in production.
    private static void TestAdminBodyFlightReducers(string root,bool loseReplacement=false)
    {
        var cfg=new ServerConfig{WorldId="body-flight-reducers"+(loseReplacement?"-lost":""),Port=0,UseRealStarterWorld=false,ShareMods=false};
        var a=IdentityCrypto.GenerateIdentity();var b=IdentityCrypto.GenerateIdentity();
        cfg.AdminIds.Add(a.PlayerId.ToString("N"));cfg.AdminIds.Add(b.PlayerId.ToString("N"));
        var t=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),t,cfg);
        var shore=new Vector3(15,9,6);
        WorldClientSession Join(uint sid,ClientIdentity who)
        {
            var p=host.Database.GetOrCreatePlayer(who.PlayerId,"Shore","");p.SupportKind=SupportAnchorKind.Shore;p.SupportPos=shore;
            AuthenticateModClient(host,t,sid,who,"Shore",Array.Empty<ModRegistrationRecord>(),out var denied,
                coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(h,o)=>h.AdminWorkbenchV1=o.AdminWorkbenchV1);
            Assert(!denied,"signed test join");var s=host.SessionsByIdInternal[sid];
            var pose=new PlayerStateMsg{NetId=s.NetId,Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,Pos=shore,Rot=Quaternion.identity,PoseSequence=200,PoseEpoch=s.PlayerPoseEpoch};
            Assert(host.UpdatePlayerPoseFromStateExternal(s,pose)==WorldServerHost.PoseResult.Accepted,"shore seed");
            SendModWireMsg(host,sid,AdminBodyFlightWire.PeerHello());return s;
        }
        var first=Join(65,a);var second=Join(66,b);host.StepClustering(host.ClockMs+6000,true);
        var leader=first.Routing.IsBubbleLeader?first:second;var pilot=ReferenceEquals(leader,first)?second:first;
        t.Sent.Clear();SendModWireMsg(host,leader.SessionId,AdminWorkbenchWire.PackRequest(
            new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover,RequestId=Guid.NewGuid()}));
        var env=t.Sent.Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>().Single();Assert(AdminWorkbenchWire.TryReadReply(env,out var grant),"typed run");
        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var typ=typeof(WorldServerHost);
        Guid preparedOp=Guid.Empty;
        AdminWorkbenchPrepared Preview(WorldClientSession s,string act) => (AdminWorkbenchPrepared)typ.GetMethod("PrepareBodyFlight",flags)
            .Invoke(host,new object[]{s,new AdminWorkbenchRequest{OperationId=(preparedOp=AdminWorkbenchWire.NewOperationId(grant.RunId)),ActionId=act,Payload=AdminBodyFlightWire.Point(shore)}});
        AdminWorkbenchReply Apply(WorldClientSession s,string act,AdminWorkbenchPrepared preview) => (AdminWorkbenchReply)typ.GetMethod("ApplyBodyFlight",flags)
            .Invoke(host,new object[]{s,new AdminWorkbenchRequest{ActionId=act,RunId=grant.RunId,OperationId=preparedOp},preview.State});
        Assert(leader.Routing.IsBubbleLeader&&!pilot.Routing.IsBubbleLeader,"two peers share one stable leader");
        Assert(Preview(leader,AdminBodyFlightWire.Fly).Reply.Code==AdminWorkbenchCode.Conflict,"active leader cannot silently take flight");
        Assert(Preview(pilot,AdminBodyFlightWire.Noclip).Reply.Code==AdminWorkbenchCode.Conflict,"noclip is off independently of ordinary flight");
        leader.AdminBodyFlightReceiver=false;
        Assert(Preview(pilot,AdminBodyFlightWire.Fly).Reply.Code==AdminWorkbenchCode.Conflict,"unknown observer cannot receive or authorize special body poses");
        leader.AdminBodyFlightReceiver=true;
        var quote=new NativeShelfPreparedQuote(new NativeShelfCheckoutWire.Intent(Guid.NewGuid(),1,1,1,1),new NativeShelfOffer(1,0,1,1,1,shore,Quaternion.identity,"shore",1,1,false,0,1),1,long.MaxValue/2);
        pilot.PreparedNativeShelfQuote=quote;Assert(Preview(pilot,AdminBodyFlightWire.Fly).Reply.Code==AdminWorkbenchCode.Conflict,"waiting shelf quote not bypassed by fly");
        pilot.PreparedNativeShelfQuote=null;pilot.PendingCaulkOperation=4;
        Assert(Preview(pilot,AdminBodyFlightWire.Fly).Reply.Code==AdminWorkbenchCode.Conflict,"in-flight repair excludes flight");pilot.PendingCaulkOperation=0;
        pilot.PendingWalletDeltas.Enqueue(default);
        Assert(Preview(pilot,AdminBodyFlightWire.Fly).Reply.Code==AdminWorkbenchCode.Conflict&&pilot.PendingWalletDeltas.Count==1,"unsettled wallet receipt neither lost nor bypassed");pilot.PendingWalletDeltas.Clear();
        // The signed guest locally drops a loose item now, but the canonical leader
        // response is deliberately withheld until after both Preview and Apply.
        int itemId=(int)host.Database.AllocateItemId();
        SendModWireMsg(host,leader.SessionId,new SpawnObjectMsg{Kind=(byte)NetObjKind.Item,InstanceId=itemId,PrefabIndex=53,
            Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,Pos=shore,Rot=Quaternion.identity,Sold=true,Amount=1,Health=100,
            MissionIndex=-1,CargoPort=-1,InventorySlot=-1});
        var loose=host.Database.Items[(uint)itemId];
        ItemStateMsg Held(uint holder,uint rev,long tick)=>new ItemStateMsg{InstanceId=itemId,PrefabIndex=53,Frame=CoordFrame.World,
            BoatIndex=ushort.MaxValue,Pos=shore,Rot=Quaternion.identity,Tick=tick,Revision=rev,Sold=true,Amount=1,Health=100,
            HolderNetId=holder,CargoPort=-1,InventorySlot=-1};
        var preDrop=Preview(pilot,AdminBodyFlightWire.Fly);
        host.AuthorizeBodyControl(pilot,new WorldAdminEnvelopeMsg{SubType=AdminBodyFlightWire.MarketFence,Payload=preparedOp.ToByteArray()});
        SendModWireMsg(host,leader.SessionId,Held(pilot.NetId,1,100));
        Assert(loose.Placement==ItemPlacementKind.PlayerHand&&loose.HolderPlayerId==pilot.PlayerId,"signed leader commits guest hand custody");
        SendModWireMsg(host,pilot.SessionId,new ItemRequestMsg{Action=ItemAction.Drop,IsInteraction=true,RequestId=1,KnownRevision=loose.ItemRevision,
            InstanceId=itemId,PrefabIndex=53,Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,Rot=Quaternion.identity,Pos=shore,
            Sold=true,Amount=1,Health=100,CargoPort=-1,InventorySlot=-1});
        Assert(loose.Placement==ItemPlacementKind.PlayerHand,"delayed leader result leaves canonical hand occupied, despite native Drop");
        var attemptedOp=preparedOp;
        Assert(Apply(pilot,AdminBodyFlightWire.Fly,preDrop).Code==AdminWorkbenchCode.Conflict&&pilot.AdminBodyFlight==null,
            "canonical unfinished drop cannot be overtaken by Apply after Market fence");
        // Even an apparent failed reply is not a proof for the client. This may race a
        // response loss/retry. The same exact release works whether Apply committed or refused.
        pilot.AdminBodyControlNext=0;t.Sent.Clear();
        SendModWireMsg(host,pilot.SessionId,AdminBodyFlightWire.End(attemptedOp,pilot.SessionId,pilot.PlayerPoseEpoch));
        Assert(t.Sent.Any(p=>p.Msg is WorldAdminEnvelopeMsg ack&&ack.SubType==AdminBodyFlightWire.Released&&AdminBodyFlightWire.IsRelease(ack.Payload,attemptedOp,pilot.SessionId,pilot.PlayerPoseEpoch)),
            "uncertain failed Apply gets explicit no-lease closure witness");
        Assert(Preview(pilot,AdminBodyFlightWire.Fly).Reply.Code==AdminWorkbenchCode.Conflict,"canonical outstanding hand also refuses Prepare");
        var terminal=Held(0,2,101);terminal.RequestId=1;terminal.Requester=pilot.NetId;
        SendModWireMsg(host,leader.SessionId,terminal);
        Assert(loose.Placement==ItemPlacementKind.WorldShore&&loose.HolderPlayerId==Guid.Empty,"terminal leader drop restores canonical loose placement");
        var pplan=Preview(pilot,AdminBodyFlightWire.Fly);Assert(pplan.Reply.Code==AdminWorkbenchCode.Prepared,"flight can prepare only after terminal Drop: "+pplan.Reply.Message);
        pilot.AdminBodyControlNext=0; // elapsed separate per-link fence cooldown between confirmed previews
        host.AuthorizeBodyControl(pilot,new WorldAdminEnvelopeMsg{SubType=AdminBodyFlightWire.MarketFence,Payload=preparedOp.ToByteArray()});
        var ok=Apply(pilot,AdminBodyFlightWire.Fly,pplan);Assert(ok.Code==AdminWorkbenchCode.Applied,"flight applied: "+ok.Message);
        var saved=host.Database.Players[pilot.PlayerId];var anchor=saved.SupportPos;ulong wal=host.Wal.LastOperationId;
        var f=pilot.AdminBodyFlight;
        Assert(f!=null&&AdminBodyFlightWire.TryGrant(ok.Payload,out var token,out var serial,out var point,out var noclip)&&token==f.Token&&serial==f.Serial&&point==anchor&&!noclip,"exact flight grant");
        var evac=new System.Collections.Generic.Dictionary<string,object>{{"entity","player"},{"mode","preview"},{"action","evacuate"},{"id",pilot.PlayerId.ToString("N")},{"port",9}};
        var previewEvac=host.RunPanelRpc(evac);evac["mode"]="apply";evac["operationId"]=Guid.NewGuid().ToString("N");evac["fingerprint"]=SimpleJson.GetString(previewEvac,"fingerprint","");
        var blockedEvac=host.RunPanelRpc(evac);
        Assert(!SimpleJson.GetBool(blockedEvac,"applied",false)&&pilot.PlayerPoseEpoch==f.NormalEpoch&&saved.SupportPos==anchor&&
            previewEvac.TryGetValue("blocked",out var blocked)&&((string[])blocked).Contains("returnFromAdminFlightFirst"),"online panel evacuation cannot supersede active body or old shore");
        var msg=new PlayerStateMsg{NetId=pilot.NetId,Frame=CoordFrame.World,BoatIndex=AdminBodyFlightWire.ProjectionMarker,Pos=anchor+new Vector3(0,1,0),
            Rot=Quaternion.identity,HeadRot=Quaternion.identity,PoseSequence=201,PoseEpoch=f.Serial};
        t.Sent.Clear();SendModWireMsg(host,pilot.SessionId,msg);
        Assert(t.Sent.Any(p=>p.SessionId==leader.SessionId&&p.Msg is PlayerStateMsg ps&&AdminBodyFlightWire.Projected(ps)&&ps.Pos==msg.Pos),"peer gets actual visual pilot pose");
        Assert(saved.SupportPos==anchor&&pilot.Routing.RealPos==anchor&&host.Wal.LastOperationId==wal,"flight does not create WAL, alter support or routing");
        msg.BoatIndex=ushort.MaxValue;msg.PoseEpoch=pilot.PlayerPoseEpoch;msg.PoseSequence++;
        Assert(host.UpdatePlayerPoseFromStateExternal(pilot,msg)==WorldServerHost.PoseResult.Rejected,"ordinary state cannot bypass airborne isolation");
        var id=pilot.Routing.BubbleId;host.StepClustering(host.ClockMs+7000,true);
        Assert(pilot.Routing.BubbleId==id&&!pilot.Routing.IsBubbleLeader&&pilot.Routing.RealPos==anchor,"special pose does not form a bubble or elect pilot");
        SendModWireMsg(host,leader.SessionId,AdminBodyFlightWire.End(f.Token,pilot.SessionId,pilot.PlayerPoseEpoch));Assert(pilot.AdminBodyFlight==f,"another player cannot return someone else");
        SendModWireMsg(host,pilot.SessionId,AdminBodyFlightWire.End(Guid.NewGuid(),pilot.SessionId,pilot.PlayerPoseEpoch));Assert(pilot.AdminBodyFlight==f,"stale operation cannot release flight");
        SendModWireMsg(host,pilot.SessionId,AdminBodyFlightWire.End(f.Token,pilot.SessionId,pilot.PlayerPoseEpoch+1));Assert(pilot.AdminBodyFlight==f,"wrong pose epoch cannot release flight");
        host.Identity.RevokeAdmin(pilot.PlayerId.ToString("N"));host.Tick(host.ClockMs+8000);
        Assert(f.ReturnAt>=0&&saved.SupportPos==anchor,"revocation requests recovery, not an airborne save");
        SendModWireMsg(host,pilot.SessionId,AdminBodyFlightWire.End(f.Token,pilot.SessionId,pilot.PlayerPoseEpoch));Assert(pilot.AdminBodyFlight==null,"revoked actor can release exact own lease");
        pilot.AdminWorkbenchBudgetCount=99;pilot.AdminBodyControlNext=0;t.Sent.Clear();
        SendModWireMsg(host,pilot.SessionId,AdminBodyFlightWire.End(f.Token,pilot.SessionId,pilot.PlayerPoseEpoch));
        Assert(t.Sent.Any(p=>p.Msg is WorldAdminEnvelopeMsg ack&&ack.SubType==AdminBodyFlightWire.Released&&AdminBodyFlightWire.IsRelease(ack.Payload,f.Token,pilot.SessionId,pilot.PlayerPoseEpoch)),"lost release acknowledgment retry works despite saturated workbench budget");
        msg.BoatIndex=AdminBodyFlightWire.ProjectionMarker;msg.PoseEpoch=f.Serial;
        Assert(host.UpdatePlayerPoseFromStateExternal(pilot,msg)==WorldServerHost.PoseResult.Rejected,"late airborne frames dropped after return");
        var hp=Preview(leader,AdminBodyFlightWire.Yield);
        Assert(hp.Reply.Code==AdminWorkbenchCode.Prepared&&Apply(leader,AdminBodyFlightWire.Yield,hp).Code==AdminWorkbenchCode.Applied,"handover is a separate confirmation");
        if(loseReplacement)host.OnPeerDisconnected(pilot.SessionId,"replacement left before the election");
        host.StepClustering(host.ClockMs+10000,true);
        if(loseReplacement)Assert(leader.Routing.IsBubbleLeader&&leader.AdminBodyYieldUntil==0&&leader.AdminBodyFlight==null,"last candidate remains leader if replacement disconnects before election");
        else Assert(!leader.Routing.IsBubbleLeader&&pilot.Routing.IsBubbleLeader&&leader.AdminBodyFlight==null,"normal election transfers leadership before flight; no auto-takeoff");
    }

    private static void TestAdminBodyFlightPeerRoute(string root)
    {
        var cfg=new ServerConfig{WorldId="admin-bodyflight-live",Port=0,UseRealStarterWorld=false,ShareMods=false};
        var signed=IdentityCrypto.GenerateIdentity(); cfg.AdminIds.Add(signed.PlayerId.ToString("N"));
        var transport=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),transport,cfg);
        AuthenticateModClient(host,transport,67,signed,"Flyer",Array.Empty<ModRegistrationRecord>(),out var rejected,
            coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(h,a)=>h.AdminWorkbenchV1=a.AdminWorkbenchV1);
        Assert(!rejected,"connected");var s=host.SessionsByIdInternal[67];
        SendModWireMsg(host,67,AdminBodyFlightWire.PeerHello());
        Assert(s.AdminBodyFlightReceiver,"A6 presentation negotiation binds the playing link");
        transport.Sent.Clear();
        SendModWireMsg(host,67,AdminWorkbenchWire.PackRequest(new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=AdminWorkbenchPhase.Discover}));
        var env=transport.Sent.Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>().Single();
        Assert(AdminWorkbenchWire.TryReadReply(env,out var grant)&&!grant.IsLab&&!grant.Actions.Contains("body.fly")&&
            !grant.Actions.Contains("body.noclip")&&!grant.Actions.Contains("body.yield"),"live operator cannot start physical flight, noclip or handover");
        var p=host.Database.Players[s.PlayerId];var anchor=p.SupportPos;var routing=s.Routing.RealPos;
        var forged=new PlayerStateMsg{NetId=s.NetId,Frame=CoordFrame.World,BoatIndex=AdminBodyFlightWire.ProjectionMarker,Pos=anchor+new Vector3(1,7,0),
            Rot=Quaternion.identity,HeadRot=Quaternion.identity,PoseSequence=123,PoseEpoch=s.PlayerPoseEpoch};
        Assert(host.UpdatePlayerPoseFromStateExternal(s,forged)==WorldServerHost.PoseResult.Rejected&&p.SupportPos==anchor&&
            s.Routing.RealPos==routing,"unleased projection cannot become gameplay pose or saved support");
        var normal=new PlayerStateMsg{NetId=s.NetId,Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,Pos=new Vector3(15,9,6),Rot=Quaternion.identity,PoseSequence=124,PoseEpoch=s.PlayerPoseEpoch};
        Assert(host.UpdatePlayerPoseFromStateExternal(s,normal)==WorldServerHost.PoseResult.Accepted&&p.SupportPos==normal.Pos,
            "regular player movement unchanged");
    }
}
