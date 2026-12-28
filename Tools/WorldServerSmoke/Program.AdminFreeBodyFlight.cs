using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestFreeFlightDirectedGuest(string root)
    {
        using var f=new M4EmbeddedGuestHarness(root,"free-flight-directed-deck",maximum:3){OfferAdminWorkbench=true};
        var a=f.PublishFirstOwner(out _);var owner=f.Host.Database.Players[f.A.PlayerId];
        var crew=f.Host.Database.Crews[owner.CrewId];
        var deck=new Vector3(2f,3f,-1.5f);
        var vr=new VesselRecord{VesselId=Guid.NewGuid(),PrefabIndex=10,BoatIndex=10,Generation=1,
            OwnerCrewId=crew.CrewId,OriginalOwnerPlayerId=owner.PlayerId,
            RealPos=new Vector3(-43626f,4f,-44073f),Rot=Quaternion.identity};
        f.Host.Database.Vessels.Add(vr.VesselId,vr);f.Host.Database.VesselByBoatIndex.Add(vr.BoatIndex,vr.VesselId);crew.OwnedVesselIds.Add(vr.VesselId);
        a.Routing.RealPos=vr.RealPos;
        var pose=new PlayerStateMsg{NetId=a.NetId,Frame=CoordFrame.Boat,BoatIndex=vr.BoatIndex,Pos=deck,Rot=Quaternion.identity,
            PoseEpoch=a.PlayerPoseEpoch,PoseSequence=10};
        Assert(f.Host.UpdatePlayerPoseFromStateExternal(a,pose)==WorldServerHost.PoseResult.Accepted&&owner.SupportBoatIndex==vr.BoatIndex,"actual initial deck support");
        AdminWorkbenchReply Request(AdminWorkbenchRequest req)
        {
            req.RequestId=Guid.NewGuid();f.Send(a,AdminWorkbenchWire.PackRequest(req));
            foreach(var m in f.Sent<WorldAdminEnvelopeMsg>(a.SessionId))
                if(AdminWorkbenchWire.TryReadReply(m,out var r)&&r.RequestId==req.RequestId)return r;
            throw new Exception("No owner reply");
        }
        var grant=Request(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover});
        Assert(grant.Role==AdminWorkbenchRole.Owner&&grant.Actions.Contains(AdminFreeBodyFlightWire.Fly),"real verified Embedded owner without AdminIds");
        var op=AdminWorkbenchWire.NewOperationId(grant.RunId);
        var p=Request(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,RunId=grant.RunId,OperationId=op,ActionId=AdminFreeBodyFlightWire.Fly});
        var result=Request(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,RunId=grant.RunId,OperationId=op,PreviewId=p.PreviewId,ActionId=AdminFreeBodyFlightWire.Fly});
        Assert(result.Code==AdminWorkbenchCode.Applied,"actual native deck entry authorization");
        pose.PoseSequence++;pose.Frame=CoordFrame.World;pose.BoatIndex=ushort.MaxValue;pose.Pos=vr.RealPos+Vector3.up*100;
        Assert(f.Host.UpdatePlayerPoseFromStateExternal(a,pose)==WorldServerHost.PoseResult.Accepted&&a.AboardBoatIndex==0&&
            owner.SupportKind==SupportAnchorKind.Vessel&&owner.SupportPos==deck,"actual detached world pose and safe retained deck");
        var b=f.Hello(2,f.B);f.Apply(b,f.ReachFence(b));
        var guest=f.Host.Database.Players[f.B.PlayerId];
        Assert(b.Stage==PeerJoinStage.Playing&&a.AdminFreeBodyFlight?.Token==op&&a.Routing.RealPos==pose.Pos&&
            guest.SupportBoatIndex==vr.BoatIndex&&guest.SupportPos==deck,"ordinary first-attempt guest spawn on last safe host deck, not in sky");
        Assert(!f.Sent<WorldAdminEnvelopeMsg>(a.SessionId).Any(x=>x.SubType==AdminBodyFlightWire.ReturnNotice),"guest does not recall owner");
    }
    private static void TestAdminFreeBodyFlight(string root,bool embedded)
    {
        var cfg=new ServerConfig{WorldId=embedded?"admin-free-embedded":"admin-free-dedicated",Port=0,
            UseRealStarterWorld=false,ShareMods=false,RequireScopedAuthorityV1=true};
        var admin=IdentityCrypto.GenerateIdentity();var guest=IdentityCrypto.GenerateIdentity();
        cfg.AdminIds.Add(admin.PlayerId.ToString("N"));
        var wire=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),wire,cfg);
        var shore=new Vector3(15,9,6);
        WorldClientSession Join(uint sid,ClientIdentity who)
        {
            var p=host.Database.GetOrCreatePlayer(who.PlayerId,"Shore","");p.SupportKind=SupportAnchorKind.Shore;
            p.SupportPos=shore;p.HasCompletedInitialSpawn=true;
            void FinishScopedJoin()
            {
                BubbleControlEnvelopeMsg Received(ScopedAuthorityOp op)=>wire.Sent.Where(x=>x.SessionId==sid).Select(x=>x.Msg)
                    .OfType<BubbleControlEnvelopeMsg>().Last(e=>e.SubType==(ushort)op);
                Assert(ScopedAuthorityWire.TryKey(Received(ScopedAuthorityOp.JoinBegin),out var join),"real scoped baseline");
                ScopedSceneReady(host,join);
                Assert(ScopedAuthorityWire.TryFence(Received(ScopedAuthorityOp.JoinFence),out var fence),"real scoped barrier");
                ScopedSend(host,sid,ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied,fence));
            }
            AuthenticateModClient(host,wire,sid,who,"Shore",new[]{MakeModRec("com.smoke.optional",ModRequirementPolicy.ClientOptional,prefabFp:0)},out var denied,
                coreFeatures:HelloExtClientFeatures.CargoStorageAge|ScopedTestFeatures,
                configureSignedHello:(h,o)=>h.AdminWorkbenchV1=o.AdminWorkbenchV1,finishScopedBootstrap:FinishScopedJoin);
            Assert(!denied,"ordinary signed join first attempt");
            var s=host.SessionsByIdInternal[sid];
            Assert(s.Stage==PeerJoinStage.Playing&&s.ScopedGrantSent,"ordinary scoped grant");
            return s;
        }
        AdminWorkbenchReply Request(WorldClientSession s,AdminWorkbenchRequest req)
        {
            req.RequestId=Guid.NewGuid();wire.Sent.Clear();s.AdminWorkbenchBudgetCount=0;
            SendModWireMsg(host,s.SessionId,AdminWorkbenchWire.PackRequest(req));
            foreach(var m in wire.Sent.Select(x=>x.Msg).OfType<WorldAdminEnvelopeMsg>())
                if(AdminWorkbenchWire.TryReadReply(m,out var r)&&r.RequestId==req.RequestId)return r;
            throw new Exception("No reply: "+req.Phase+" "+req.ActionId);
        }
        var pilot=Join(73,admin);
        if(embedded)host.EmbeddedOwnerPlayerId=admin.PlayerId;
        var grant=Request(pilot,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover});
        const string flight="body.live.free",noclip="body.live.freenoclip";
        Assert(grant.Role==(embedded?AdminWorkbenchRole.Owner:AdminWorkbenchRole.Operator)&&grant.Actions.Contains(flight)&&grant.Actions.Contains(noclip),
            "signed LIVE administrator has unrestricted solid and noclip character actions");
        var op=AdminWorkbenchWire.NewOperationId(grant.RunId);
        var preview=Request(pilot,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,RunId=grant.RunId,OperationId=op,ActionId=flight});
        Assert(preview.Code==AdminWorkbenchCode.Prepared,"no ground/peer/mod/leader qualification "+preview.Message);
        var applied=Request(pilot,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,RunId=grant.RunId,OperationId=op,PreviewId=preview.PreviewId,ActionId=flight});
        Assert(applied.Code==AdminWorkbenchCode.Applied,"actual admin grant");
        var player=host.Database.Players[pilot.PlayerId];
        var pose=new PlayerStateMsg{NetId=pilot.NetId,Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,Pos=shore+Vector3.up*100,Rot=Quaternion.identity,PoseEpoch=pilot.PlayerPoseEpoch,PoseSequence=200};
        Assert(host.UpdatePlayerPoseFromStateExternal(pilot,pose)==WorldServerHost.PoseResult.Accepted&&pilot.Routing.RealPos==pose.Pos&&player.SupportPos==shore,
            "ordinary accepted physical route, not a projected marker or airborne saved support");
        var other=Join(74,guest);
        var otherGrant=Request(other,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover});
        Assert(!otherGrant.Actions.Contains(flight)&&!otherGrant.Actions.Contains(noclip),"ordinary guest never receives admin flight");
        pose.PoseSequence++;pose.Pos+=Vector3.up*100;
        Assert(host.UpdatePlayerPoseFromStateExternal(pilot,pose)==WorldServerHost.PoseResult.Accepted&&pilot.Routing.RealPos==pose.Pos&&player.SupportPos==shore,
            "guest admission does not recall or interrupt body flight");
        var wallet=player.Currencies;wallet[0]=100;
        ScopedSend(host,pilot.SessionId,new WalletDeltaMsg{Seq=1,Delta=new[]{-3,0,0,0}},channel:PeerExt.MarketChannel);
        Assert(wallet[0]==97,"ordinary personal mutation while authorized");

        // A forged guest witness or an unrelated operation cannot update safety support.
        SendModWireMsg(host,other.SessionId,AdminFreeBodyFlightWire.Support(op,pilot.SessionId,pilot.PlayerPoseEpoch,pose.PoseSequence,0,true));
        SendModWireMsg(host,pilot.SessionId,AdminFreeBodyFlightWire.Support(Guid.NewGuid(),pilot.SessionId,pilot.PlayerPoseEpoch,pose.PoseSequence,0,true));
        Assert(pilot.AdminFreeBodyFlight?.Token==op&&player.SupportPos==shore,"another peer or stale token cannot settle");
        // Delivery order: reliable support witness first, then the ordinary pose
        // accepted by native pose validation. No client coordinates in control.
        pose.Pos=shore+Vector3.right*90;pose.PoseSequence++;
        SendModWireMsg(host,pilot.SessionId,AdminFreeBodyFlightWire.Support(op,pilot.SessionId,pilot.PlayerPoseEpoch,pose.PoseSequence,0,true));
        Assert(pilot.AdminFreeBodyFlight!=null&&player.SupportPos==shore,"future witness cannot settle until exact accepted pose");
        Assert(host.UpdatePlayerPoseFromStateExternal(pilot,pose)==WorldServerHost.PoseResult.Accepted&&
            pilot.AdminFreeBodyFlight==null&&player.SupportPos==pose.Pos,"chosen landing, not original departure, persists and releases the grant");
        Assert(wire.Sent.Any(x=>x.SessionId==pilot.SessionId&&x.Msg is WorldAdminEnvelopeMsg ack&&
            ack.SubType==AdminBodyFlightWire.Released&&AdminBodyFlightWire.IsRelease(ack.Payload,op,pilot.SessionId,pilot.PlayerPoseEpoch)),"exact release receipt");

        // Take off again with the other player already in the world. The role,
        // not leadership, peer count, optional mod profile or collision mode,
        // is the only privilege gate.
        var op2=AdminWorkbenchWire.NewOperationId(grant.RunId);
        preview=Request(pilot,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,RunId=grant.RunId,OperationId=op2,ActionId=noclip});
        applied=Request(pilot,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,RunId=grant.RunId,OperationId=op2,PreviewId=preview.PreviewId,ActionId=noclip});
        Assert(applied.Code==AdminWorkbenchCode.Applied&&pilot.AdminFreeBodyFlight?.Noclip==true,"noclip with existing guest");
        SendModWireMsg(host,pilot.SessionId,AdminFreeBodyFlightWire.Support(op,pilot.SessionId,pilot.PlayerPoseEpoch,pose.PoseSequence,0,true));
        Assert(pilot.AdminFreeBodyFlight?.Token==op2,"old landing receipt cannot clear newer grant");
        var durable=player.SupportPos;
        pose.PoseSequence++;pose.Pos+=new Vector3(3300,100,0);
        Assert(host.UpdatePlayerPoseFromStateExternal(pilot,pose)==WorldServerHost.PoseResult.Accepted&&player.SupportPos==durable,
            "no departure radius for ordinary routing; last safe support retained");
        host.StepClustering(host.ClockMs+6000,true);
        Assert(pilot.AdminFreeBodyFlight?.Token==op2,"ordinary split/leader election leaves flight grant");
        host.Identity.RevokeAdmin(admin.PlayerId.ToString("N"));
        host.Tick(host.ClockMs+6500);
        Assert(pilot.AdminFreeBodyFlight?.Recalled==true&&wire.Sent.Any(x=>x.SessionId==pilot.SessionId&&x.Msg is WorldAdminEnvelopeMsg returned&&
            returned.SubType==AdminBodyFlightWire.ReturnNotice&&new Guid(returned.Payload)==op2),"actual ACL revocation notifies pilot");
        pose.PoseSequence++;pose.Pos=durable+Vector3.right*5;
        Assert(host.UpdatePlayerPoseFromStateExternal(pilot,pose)==WorldServerHost.PoseResult.Accepted,"ordinary movement survives revocation");
        SendModWireMsg(host,pilot.SessionId,AdminFreeBodyFlightWire.Support(op2,pilot.SessionId,pilot.PlayerPoseEpoch,pose.PoseSequence,0,true));
        Assert(pilot.AdminFreeBodyFlight==null&&player.SupportPos==pose.Pos,"revoked flight can settle its own ordinary pose without regrant");
    }
}
