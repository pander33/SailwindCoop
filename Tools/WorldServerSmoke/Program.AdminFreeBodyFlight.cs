using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestFreeFlightNativeRescue(string root)
    {
        const string world="free-flight-native-rescue";
        var dir=Path.Combine(root,world);var admin=IdentityCrypto.GenerateIdentity();
        var cfg=new ServerConfig{WorldId=world,UseRealStarterWorld=false};
        cfg.AdminIds.Add(admin.PlayerId.ToString("N"));
        var features=DurableWorldFeatures.RescueV1|DurableWorldFeatures.RescueNativeEffectsV1;
        var db=WorldDatabase.CreateDefault(world);db.InitializeDurableCommandWorld(features);
        Assert(NativeRecoveryCatalog.TryKnown(0,out var port),"verified shore");
        var p=db.GetOrCreatePlayer(admin.PlayerId,"Admin","npc:auto");p.SupportPos=port.RealPos;p.HasCompletedInitialSpawn=true;
        using(var seed=new CheckpointWriter(dir))
        {
            seed.AcquireWorldLock();seed.CreateFreshDurableCommandLayout(features);
            seed.WriteCheckpoint(db,Array.Empty<OperationReceiptRecord>());
        }
        var wire=new ModApiSmokeTransport();
        using var host=new WorldServerHost(dir,wire,cfg,prelockedCheckpoints:null,qualifyStagedRescueLayoutForTests:true);
        AuthenticateModClient(host,wire,52,admin,"Admin",Array.Empty<ModRegistrationRecord>(),out var denied,
            gameVersion:NativeRecoveryCatalog.CompatibleGameVersion,coreFeatures:HelloExtClientFeatures.NativeRescueV2|HelloExtClientFeatures.MissionPortPolicy,
            nativeRescueGame:NativeRecoveryCatalog.GameAssemblyDigest,nativeRescueScene:NativeRecoveryCatalog.GameSceneDigest,
            configureSignedHello:(h,o)=>h.AdminWorkbenchV1=o.AdminWorkbenchV1);
        Assert(!denied,"real negotiated native rescue actor");var s=host.Sessions.ById[52];
        Assert(s.NativeRescue!=null,"native envelope active");
        AdminWorkbenchReply Request(AdminWorkbenchRequest req)
        {
            req.RequestId=Guid.NewGuid();wire.Sent.Clear();
            SendModWireMsg(host,s.SessionId,AdminWorkbenchWire.PackRequest(req));
            foreach(var m in wire.Sent.Select(x=>x.Msg).OfType<WorldAdminEnvelopeMsg>())
                if(AdminWorkbenchWire.TryReadReply(m,out var r)&&r.RequestId==req.RequestId)return r;
            throw new Exception("No reply");
        }
        var grant=Request(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover});
        var op=AdminWorkbenchWire.NewOperationId(grant.RunId);string action=AdminFreeBodyFlightWire.Fly;
        var preview=Request(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,OperationId=op,RunId=grant.RunId,ActionId=action});
        Assert(Request(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,OperationId=op,RunId=grant.RunId,ActionId=action,PreviewId=preview.PreviewId}).Code==AdminWorkbenchCode.Applied,"native stream admin");
        var portTarget=new System.Collections.Generic.Dictionary<string,object>{{"portId",0}};
        Assert(Blocked(PanelCall(host,"preview","evacuate",s.PlayerId,portTarget),"waitForAdminLandingFirst"),
            "external relocation cannot replace a live flight granted through signed native negotiation");
        var durable=host.Database.Players[s.PlayerId];
        void Pose(uint seq,Vector3 position)
        {
            var body=new PlayerStateMsg{Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,Pos=position,Rot=Quaternion.identity,HeadRot=Quaternion.identity,
                PoseEpoch=s.PlayerPoseEpoch,PoseSequence=seq+1000}; // inner and outer counters deliberately differ
            var wrapped=NativeRescueWire.Sample(host.Database.WorldEpoch,s.NativeRescue.AppliedOperation,seq,body);
            var writer=new LiteNetLib.Utils.NetDataWriter();wrapped.Serialize(writer);
            host.OnPacketReceived(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.Unreliable,wrapped.Type,new ArraySegment<byte>(writer.CopyData()));
        }
        var chosen=port.RealPos+new Vector3(3,5,0);
        Pose(50,chosen);Pose(51,chosen+Vector3.right);
        Assert(s.LastPlayerPoseSequence==51&&durable.SupportPos==chosen+Vector3.right,"ordinary native rescue envelope sequence and actual support");
        SendModWireMsg(host,s.SessionId,AdminFreeBodyFlightWire.Support(op,s.SessionId,s.PlayerPoseEpoch,1050,0,true));
        Assert(s.AdminFreeBodyFlight!=null,"wrong inner sequence never proves an accepted landing");
        SendModWireMsg(host,s.SessionId,AdminFreeBodyFlightWire.Support(op,s.SessionId,s.PlayerPoseEpoch,50,0,true));
        Assert(s.AdminFreeBodyFlight==null&&durable.SupportPos==chosen+Vector3.right,
            "late reliable witness matches bounded exact outer sequence without replaying or rewriting player support");
        Assert(!Blocked(PanelCall(host,"preview","evacuate",s.PlayerId,portTarget),"waitForAdminLandingFirst"),
            "an exact accepted support witness releases the panel interlock");
    }
    private static void TestFreeFlightDirectedGuest(string root,bool foreignDeck,bool unknownDeparture=false,bool qaNeverdin=false)
    {
        using var f=new M4EmbeddedGuestHarness(root,"free-flight-directed-deck-"+foreignDeck+"-"+unknownDeparture+"-"+qaNeverdin,maximum:3){OfferAdminWorkbench=true};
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
        if(unknownDeparture)
        {
            pose.PoseSequence++;pose.Frame=CoordFrame.World;pose.BoatIndex=ushort.MaxValue;pose.Pos=vr.RealPos+Vector3.up*150;
            Assert(f.Host.UpdatePlayerPoseFromStateExternal(a,pose)==WorldServerHost.PoseResult.Accepted,"already ordinary airborne after reconnect");
        }
        var grant=Request(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover});
        Assert(grant.Role==AdminWorkbenchRole.Owner&&grant.Actions.Contains(AdminFreeBodyFlightWire.Fly),"real verified Embedded owner without AdminIds");
        var op=AdminWorkbenchWire.NewOperationId(grant.RunId);
        var p=Request(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,RunId=grant.RunId,OperationId=op,ActionId=AdminFreeBodyFlightWire.Fly,
            Payload=unknownDeparture?Array.Empty<byte>():AdminBodyFlightWire.Point(a.Routing.RealPos)});
        var result=Request(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,RunId=grant.RunId,OperationId=op,PreviewId=p.PreviewId,ActionId=AdminFreeBodyFlightWire.Fly});
        Assert(result.Code==AdminWorkbenchCode.Applied,"actual native deck entry authorization");
        // Actual native 1.0.7 QA host above Neverdin's dry player berth,
        // or the original fixture crossing from Al'Ankh to a different region.
        pose.PoseSequence++;pose.Frame=CoordFrame.World;pose.BoatIndex=ushort.MaxValue;
        pose.Pos=qaNeverdin?new Vector3(-48890.03f,24.4665012f,-45939.4f):new Vector3(42947,100,-41899);
        Assert(f.Host.UpdatePlayerPoseFromStateExternal(a,pose)==WorldServerHost.PoseResult.Accepted&&a.AboardBoatIndex==0&&
            owner.SupportKind==SupportAnchorKind.Shore&&owner.SupportPos==pose.Pos&&(unknownDeparture?a.AdminFreeBodyFlight.GuestSupport.Pos==Vector3.zero:a.AdminFreeBodyFlight.GuestSupport.Pos==deck),
            "actual detached world pose persisted, separate transient guest-safe deck");
        if(foreignDeck)vr.OwnerCrewId=Guid.Empty;
        if(unknownDeparture)
        {
            // Imported host defaults may be the previous airborne position.
            // A moved nearest vanilla port must not send the guest there.
            f.Host.Database.DefaultSpawnPos=pose.Pos+Vector3.up*100;
            if(!qaNeverdin)
            {
                f.Host.Ports.RegisterCustomPort(new CustomPortRegistration{PortIndex=9,Name="Moved port",Region=1,
                    Position=new Vector3(45000,0,-41000)},"fixture");
                Assert(NativeRecoveryCatalog.TryFindGuestFallback(f.Host.Ports,pose.Pos,out var safe)&&safe.Port.PortIndex!=9,
                    "the ordinary guest fallback selects a different eligible surveyed site");
            }
        }
        var b=f.Hello(2,f.B);f.Apply(b,f.ReachFence(b));
        var guest=f.Host.Database.Players[f.B.PlayerId];
        Assert(b.Stage==PeerJoinStage.Playing&&a.AdminFreeBodyFlight?.Token==op&&a.Routing.RealPos==pose.Pos&&
            owner.SupportPos==pose.Pos&&owner.SupportBoatIndex==0,"ordinary first-attempt guest; unchanged actual airborne owner");
        if(foreignDeck||unknownDeparture)
            Assert(guest.SupportKind==SupportAnchorKind.Shore&&guest.SupportBoatIndex==0&&guest.SupportPos!=pose.Pos&&guest.SupportPos!=f.Host.Database.DefaultSpawnPos&&guest.CurrentCurrency==(qaNeverdin?0:1),
                "ineligible/unproven old support uses current surveyed shore and correct starter region, not airborne point");
        else Assert(guest.SupportBoatIndex==vr.BoatIndex&&guest.SupportPos==deck&&guest.CurrentCurrency==0,
            "valid previous deck and its region/currency, not airborne host's new region");
        Assert(!f.Sent<WorldAdminEnvelopeMsg>(a.SessionId).Any(x=>x.SubType==AdminBodyFlightWire.ReturnNotice),"guest does not recall owner");
        if(qaNeverdin)
        {
            // In real Unity 1.0.7 the old recovery node (-48902.31,1.3348,-45946.73)
            // fell straight into water. The owner's native starter player dock
            // (-48890.03,2.63,-45939.4) actually settles grounded at Y1.854.
            var dry=new Vector3(-48890.03f,2.63f,-45939.4f);
            Assert(NativeRecoveryCatalog.TryKnown(2,out var recovery)&&recovery.RealPos!=dry&&
                guest.SupportPos==dry&&guest.SupportPos!=recovery.RealPos,
                "directed first guest uses surveyed player dock, not old native rescue point in water");
        }
        if(unknownDeparture)
        {
            var sites=WorldPortCatalog.Ports.SelectMany(p=>VesselSpawnService.GetAllPortPierBerths(p.PortIndex)
                .Where(berth=>berth.PlayerDockPos!=Vector3.zero)
                .Select(berth=>new NativeRecoveryCatalog.Site(p,berth.PlayerDockPos,berth.PlayerDockRot))).ToArray();
            var pair=(from x in sites from y in sites where x.RealPos!=y.RealPos
                orderby (x.RealPos-y.RealPos).sqrMagnitude select new[]{x,y}).First();
            var mid=(pair[0].RealPos+pair[1].RealPos)*.5f;
            var cleanPorts=new PortCatalogService();
            Assert(NativeRecoveryCatalog.TryFindGuestFallback(cleanPorts,mid,out var tie)&&
                NativeRecoveryCatalog.TryFindGuestFallback(cleanPorts,mid,out var repeat)&&tie.RealPos==repeat.RealPos&&
                pair.Any(p=>p.RealPos==tie.RealPos),"equally near surveyed player berths have deterministic safe newcomer fallback");
            Assert(!VesselSpawnService.GetAllPortPierBerths(33).Any(b=>b.PlayerDockPos!=Vector3.zero)&&
                NativeRecoveryCatalog.TryFindGuestFallback(cleanPorts,new Vector3(-37751.7f,30,-17208.1f),out var missing)&&
                missing.Port.PortIndex!=33&&missing.RealPos!=Vector3.zero,"absent player berth never becomes a water/hull spawn");
            foreach(var port in WorldPortCatalog.Ports)
                cleanPorts.RegisterCustomPort(new CustomPortRegistration{PortIndex=port.PortIndex,Name=port.Name,Region=port.Region,
                    Position=new Vector3(port.X+100,0,port.Z)},"fixture");
            Assert(!NativeRecoveryCatalog.TryFindGuestFallback(cleanPorts,mid,out _),"no eligible unmodified player berth never invents an anchor");
        }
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
        // Actual server expiration of a correlated, never-applied preview.
        // Shift only the preview's simulated time, not the live peer clock.
        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var controller=(AdminWorkbenchController)typeof(WorldServerHost).GetMethod("AdminWorkbenchController",flags).Invoke(host,null);
        var expiredOp=AdminWorkbenchWire.NewOperationId(grant.RunId);
        var expiredPreview=controller.Handle(pilot,grant.Role,false,host.Identity.WorkbenchAclRevision,
            host.ClockMs-AdminWorkbenchController.PreviewLifetimeMs-1,new AdminWorkbenchRequest{
                Phase=AdminWorkbenchPhase.Prepare,RequestId=Guid.NewGuid(),RunId=grant.RunId,OperationId=expiredOp,ActionId=flight});
        Assert(expiredPreview.Code==AdminWorkbenchCode.Prepared,"real stale-preview setup");
        var expired=Request(pilot,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,RunId=grant.RunId,
            OperationId=expiredOp,PreviewId=expiredPreview.PreviewId,ActionId=flight});
        Assert(expired.Code==AdminWorkbenchCode.Expired&&expired.OperationId==expiredOp&&expired.PreviewId==expiredPreview.PreviewId&&
            pilot.AdminFreeBodyFlight==null&&!pilot.AdminFreeBodyUsed,"expired LIVE Apply has no server flight or first-use save obligation");
        var op=AdminWorkbenchWire.NewOperationId(grant.RunId);
        var preview=Request(pilot,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,RunId=grant.RunId,OperationId=op,ActionId=flight});
        Assert(preview.Code==AdminWorkbenchCode.Prepared,"no ground/peer/mod/leader qualification "+preview.Message);
        var applied=Request(pilot,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,RunId=grant.RunId,OperationId=op,PreviewId=preview.PreviewId,ActionId=flight});
        Assert(applied.Code==AdminWorkbenchCode.Applied,"actual admin grant");
        var player=host.Database.Players[pilot.PlayerId];
        var pendingRestart=AdminWorkbenchWire.NewOperationId(grant.RunId);
        var oldPreview=controller.Handle(pilot,grant.Role,false,host.Identity.WorkbenchAclRevision,
            host.ClockMs-AdminWorkbenchController.PreviewLifetimeMs-1,new AdminWorkbenchRequest{
                Phase=AdminWorkbenchPhase.Prepare,RequestId=Guid.NewGuid(),RunId=grant.RunId,OperationId=pendingRestart,ActionId=flight});
        Assert(oldPreview.Code==AdminWorkbenchCode.Prepared,"restart while prior lease settling");
        var staleRestart=Request(pilot,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,RunId=grant.RunId,
            OperationId=pendingRestart,PreviewId=oldPreview.PreviewId,ActionId=flight});
        Assert(staleRestart.Code==AdminWorkbenchCode.Expired&&pilot.AdminFreeBodyFlight?.Token==op,
            "expired restart after Stop leaves old exact landing obligation unchanged");
        // New Apply actually succeeds while Stop is locally pending. The
        // client never captures the body; it settles using normal unchanged pose.
        var canceledOp=AdminWorkbenchWire.NewOperationId(grant.RunId);
        var canceledPreview=Request(pilot,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,RunId=grant.RunId,OperationId=canceledOp,ActionId=flight});
        var canceledGrant=Request(pilot,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,RunId=grant.RunId,
            OperationId=canceledOp,PreviewId=canceledPreview.PreviewId,ActionId=flight});
        Assert(canceledGrant.Code==AdminWorkbenchCode.Applied&&pilot.AdminFreeBodyFlight?.Token==canceledOp,"late success creates exact new token");
        var stationary=new PlayerStateMsg{NetId=pilot.NetId,Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,Pos=shore,
            Rot=Quaternion.identity,PoseEpoch=pilot.PlayerPoseEpoch,PoseSequence=199};
        Assert(host.UpdatePlayerPoseFromStateExternal(pilot,stationary)==WorldServerHost.PoseResult.Accepted,"ordinary stationary pose still accepted");
        SendModWireMsg(host,pilot.SessionId,AdminFreeBodyFlightWire.Support(op,pilot.SessionId,pilot.PlayerPoseEpoch,stationary.PoseSequence,0,true));
        Assert(pilot.AdminFreeBodyFlight?.Token==canceledOp,"old token does not release canceled new grant");
        SendModWireMsg(host,pilot.SessionId,AdminFreeBodyFlightWire.Support(canceledOp,pilot.SessionId,pilot.PlayerPoseEpoch,stationary.PoseSequence,0,true));
        Assert(pilot.AdminFreeBodyFlight==null&&player.SupportPos==shore,"exact new release at actual position, no native flight required");
        op=AdminWorkbenchWire.NewOperationId(grant.RunId);
        preview=Request(pilot,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,RunId=grant.RunId,OperationId=op,ActionId=flight});
        applied=Request(pilot,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,RunId=grant.RunId,OperationId=op,PreviewId=preview.PreviewId,ActionId=flight});
        Assert(applied.Code==AdminWorkbenchCode.Applied,"fresh uncanceled flight still allowed");
        var pose=new PlayerStateMsg{NetId=pilot.NetId,Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,Pos=shore+Vector3.up*100,Rot=Quaternion.identity,PoseEpoch=pilot.PlayerPoseEpoch,PoseSequence=200};
        Assert(host.UpdatePlayerPoseFromStateExternal(pilot,pose)==WorldServerHost.PoseResult.Accepted&&pilot.Routing.RealPos==pose.Pos&&player.SupportPos==pose.Pos,
            "ordinary accepted physical route and durable actual position, not a projected marker");
        var other=Join(74,guest);
        var otherGrant=Request(other,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover});
        Assert(!otherGrant.Actions.Contains(flight)&&!otherGrant.Actions.Contains(noclip),"ordinary guest never receives admin flight");
        var forged=Request(other,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,RunId=grant.RunId,
            OperationId=AdminWorkbenchWire.NewOperationId(grant.RunId),ActionId=noclip});
        Assert(forged.Code!=AdminWorkbenchCode.Prepared&&other.AdminFreeBodyFlight==null,"ordinary guest cannot manufacture a flight with an administrator's current run");
        pose.PoseSequence++;pose.Pos+=Vector3.up*100;
        Assert(host.UpdatePlayerPoseFromStateExternal(pilot,pose)==WorldServerHost.PoseResult.Accepted&&pilot.Routing.RealPos==pose.Pos&&player.SupportPos==pose.Pos,
            "guest admission does not recall or interrupt body flight");
        var wallet=player.Currencies;wallet[0]=100;
        ScopedSend(host,pilot.SessionId,new WalletDeltaMsg{Seq=1,Delta=new[]{-3,0,0,0}},channel:PeerExt.MarketChannel);
        Assert(wallet[0]==97,"ordinary personal mutation while authorized");

        // A forged guest witness or an unrelated operation cannot update safety support.
        SendModWireMsg(host,other.SessionId,AdminFreeBodyFlightWire.Support(op,pilot.SessionId,pilot.PlayerPoseEpoch,pose.PoseSequence,0,true));
        SendModWireMsg(host,pilot.SessionId,AdminFreeBodyFlightWire.Support(Guid.NewGuid(),pilot.SessionId,pilot.PlayerPoseEpoch,pose.PoseSequence,0,true));
        Assert(pilot.AdminFreeBodyFlight?.Token==op&&player.SupportPos==pose.Pos,"another peer or stale token cannot settle");
        // Delivery order: reliable support witness first, then the ordinary pose
        // accepted by native pose validation. No client coordinates in control.
        var beforeLanding=player.SupportPos;
        pose.Pos=shore+Vector3.right*90;pose.PoseSequence++;
        SendModWireMsg(host,pilot.SessionId,AdminFreeBodyFlightWire.Support(op,pilot.SessionId,pilot.PlayerPoseEpoch,pose.PoseSequence,0,true));
        Assert(pilot.AdminFreeBodyFlight!=null&&player.SupportPos==beforeLanding,"future witness cannot prematurely retire guest protection");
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
        Assert(host.UpdatePlayerPoseFromStateExternal(pilot,pose)==WorldServerHost.PoseResult.Accepted&&player.SupportPos==pose.Pos,
            "no departure radius for ordinary routing/support");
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
        if(embedded)
        {
            var nextEpoch=pilot.AdvancePlayerPoseEpoch();
            var relocated=new PlayerStateMsg{NetId=pilot.NetId,Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,
                Pos=new Vector3(170000,10,170000),Rot=Quaternion.identity,HeadRot=Quaternion.identity,PoseEpoch=nextEpoch,PoseSequence=pose.PoseSequence+1};
            Assert(host.UpdatePlayerPoseFromStateExternal(pilot,relocated)==WorldServerHost.PoseResult.Accepted,"ordinary relocated pose on same owner connection");
            host.StepClustering(host.ClockMs+7000,true);
            var final=new PlayerStateMsg{NetId=pilot.NetId,Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,
                Pos=relocated.Pos+Vector3.right*4,Rot=Quaternion.identity,HeadRot=Quaternion.identity,PoseEpoch=nextEpoch,PoseSequence=relocated.PoseSequence+1};
            var needs=new PlayerCharacterStateMsg();
            Assert(!host.ApplyDirectEmbeddedClientFlush(pilot.PlayerId,null,needs,pilot.SessionId),
                "ordinary same-connection relocation cannot discard the used-flight exact pose requirement");
            bool saved=host.TryApplyEmbeddedClientFlush(pilot.PlayerId,null,needs,pilot.SessionId,null,out var refusal,
                flightPose:new EmbeddedFreeFlightPose(final,0,0));
            // This fixture still owns a simulated vessel. The exact owner
            // pose has been accepted before the ordinary mandatory boat cut.
            Assert((saved||refusal==EmbeddedOwnerSaveRefusal.CheckpointPresence)&&player.SupportPos==final.Pos,
                "same-link current pose reaches the real save authority cut; no exemption for missing vessel sample: "+refusal);
        }
    }
}
