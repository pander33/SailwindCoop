using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminInspectCurrent(string root)
    {
        Guid world=Guid.NewGuid();
        var cfg=new ServerConfig{WorldId=world.ToString("N"),Port=0,UseRealStarterWorld=false,ShareMods=false};
        var adminIdentity=IdentityCrypto.GenerateIdentity();var guestIdentity=IdentityCrypto.GenerateIdentity();
        cfg.AdminIds.Add(adminIdentity.PlayerId.ToString("N"));
        var transport=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),transport,cfg);
        var pos=EconomyEngine.MerchantAnchor(0);
        var admin=host.Database.GetOrCreatePlayer(adminIdentity.PlayerId,"Inspector","");
        var guest=host.Database.GetOrCreatePlayer(guestIdentity.PlayerId,"Other","");
        admin.SupportKind=guest.SupportKind=SupportAnchorKind.Shore;admin.SupportPos=guest.SupportPos=pos;
        var boat=host.Database.AddStarterVessel(10,pos+new Vector3(3,0,0));
        var item=new ItemRecord {ItemId=9001,PrefabIndex=166,Placement=ItemPlacementKind.VesselDeck,
            VesselId=boat.VesselId,LocalPos=new Vector3(1,2,3),LifecycleRevision=2,ItemRevision=8,OwnerPlayerId=adminIdentity.PlayerId};
        host.Database.Items.Add(item.ItemId,item);
        uint an=AuthenticateModClient(host,transport,91,adminIdentity,"Inspector",Array.Empty<ModRegistrationRecord>(),out bool reject,
            coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,ack)=>hello.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        Assert(!reject&&an>1,"inspector connected");
        uint gn=AuthenticateModClient(host,transport,92,guestIdentity,"Other",Array.Empty<ModRegistrationRecord>(),out reject,
            coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,ack)=>hello.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        Assert(!reject&&gn>1,"guest connected");
        var a=host.Sessions.ByNetId[an];var g=host.Sessions.ByNetId[gn];
        ulong epoch=host.Database.WorldEpoch;
        long op=unchecked((long)host.Database.LastOperationId);uint rev=host.Database.DomainRevision;
        AdminWorkbenchReply Request(uint sid,AdminWorkbenchPhase phase,Guid run=default,byte[] payload=null)
        {
            transport.Sent.Clear();
            var req=new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=phase,RunId=run,
                ActionId=phase==AdminWorkbenchPhase.Discover?"":"inspect.target",Payload=payload??Array.Empty<byte>()};
            SendModWireMsg(host,sid,AdminWorkbenchWire.PackRequest(req));
            var envelope=transport.Sent.Where(p=>p.SessionId==sid).Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>()
                .Single(m=>m.SubType==AdminWorkbenchWire.ReplySubtype);
            Assert(AdminWorkbenchWire.TryReadReply(envelope,out var reply)&&reply.RequestId==req.RequestId,"correlated response");
            Assert(!transport.Sent.Any(p=>p.SessionId!=sid),"snapshot not broadcast");
            return reply;
        }
        var grant=Request(91,AdminWorkbenchPhase.Discover);
        Assert(grant.Code==AdminWorkbenchCode.Ok&&grant.Actions.Contains("inspect.target"),"real inspect capability");
        AdminWorkbenchReply Query(AdminTargetRef target)=>Request(91,AdminWorkbenchPhase.Query,grant.RunId,target.Encode());
        var key=new AdminTargetRef(AdminTargetKind.Item,world,epoch,numericId:item.ItemId,prefabIndex:item.PrefabIndex);
        Assert(Request(92,AdminWorkbenchPhase.Query,grant.RunId,key.Encode()).Code==AdminWorkbenchCode.Denied,"guest cannot guess inspector scope");
        var reply=Query(key);
        Assert(reply.Code==AdminWorkbenchCode.Ok,"item read "+reply.Message);
        Assert(reply.Payload.Length<AdminInspectWire.MaxBytes&&AdminInspectWire.TryRead(reply.Payload,out var snap)&&
            AdminInspectWire.SameTarget(key,snap.Target),"bounded canonical item response");
        AdminInspectWire.TryRead(reply.Payload,out snap);
        Assert(snap.Target.LifecycleRevision==2&&snap.Target.Revision==8&&snap.Frame==InspectFrame.VesselBody&&
            snap.Target.VesselId==boat.VesselId&&snap.Target.Generation==boat.Generation&&snap.X==1&&snap.Y==2&&snap.Z==3,
            "body-local frame and exact identity from durable record");
        Assert(snap.AgeMs==-1&&snap.AgeBasis==InspectAgeBasis.Unknown,"cold record has no receipt or producer age");
        for(int i=0;i<reply.Payload.Length;i++)Assert(!AdminInspectWire.TryRead(reply.Payload.Take(i).ToArray(),out _),"truncation "+i);
        Assert(!AdminInspectWire.TryRead(reply.Payload.Concat(new byte[]{1}).ToArray(),out _),"trailing extension must be explicit");
        var wrongLife=new AdminTargetRef(AdminTargetKind.Item,world,epoch,numericId:item.ItemId,prefabIndex:item.PrefabIndex,lifecycleRevision:1);
        Assert(Query(wrongLife).Code==AdminWorkbenchCode.Conflict,"old lifecycle is not current identity");
        var otherWorld=new AdminTargetRef(AdminTargetKind.Item,Guid.NewGuid(),epoch,numericId:item.ItemId,prefabIndex:item.PrefabIndex);
        Assert(Query(otherWorld).Code==AdminWorkbenchCode.Conflict,"wrong world rejected");
        var vk=new AdminTargetRef(AdminTargetKind.Vessel,world,epoch,id:boat.VesselId,boatIndex:boat.BoatIndex,generation:boat.Generation);
        reply=Query(vk);
        Assert(reply.Code==AdminWorkbenchCode.Ok&&AdminInspectWire.TryRead(reply.Payload,out var vr)&&vr.Frame==InspectFrame.Real&&
            vr.Source!=AdminObservationSource.LocalLive&&vr.Source!=AdminObservationSource.RemoteLive,"vessel membership is not proof of fresh pose");
        var pk=new AdminTargetRef(AdminTargetKind.Player,world,epoch,id:guestIdentity.PlayerId,numericId:gn);
        reply=Query(pk);
        Assert(reply.Code==AdminWorkbenchCode.Ok&&AdminInspectWire.TryRead(reply.Payload,out var pr)&&pr.Target.Id==guestIdentity.PlayerId&&
            pr.Writer==gn,"player owns its own pose stream");
        var bk=new AdminTargetRef(AdminTargetKind.Bubble,world,epoch,numericId:a.Routing.BubbleId,bubbleId:a.Routing.BubbleId,bubbleEpoch:a.Routing.BubbleEpoch);
        reply=Query(bk);
        Assert(reply.Code==AdminWorkbenchCode.Ok&&AdminInspectWire.TryRead(reply.Payload,out var br)&&br.AgeBasis==InspectAgeBasis.Metadata&&
            br.MemberCount>=1,"current bubble metadata is not a physics receipt");
        var staleBubble=new AdminTargetRef(AdminTargetKind.Bubble,world,epoch,numericId:a.Routing.BubbleId,bubbleId:a.Routing.BubbleId,bubbleEpoch:a.Routing.BubbleEpoch+1);
        Assert(Query(staleBubble).Code==AdminWorkbenchCode.Conflict,"old bubble generation rejected");
        Assert(host.ReadInspectTarget(bk).Code==AdminWorkbenchCode.Ok&&AdminInspectWire.TryRead(host.ReadInspectTarget(bk).Payload,out var metadata)&&
            metadata.Source==AdminObservationSource.RemoteLive,"panel domain never invents local game view");
        Assert(host.ReadInspectTarget(pk).Code==AdminWorkbenchCode.Ok,"non-player panel read uses same identity resolver");
        Assert(op==unchecked((long)host.Database.LastOperationId)&&rev==host.Database.DomainRevision&&item.ItemRevision==8&&item.LocalPos==new Vector3(1,2,3),
            "queries did not change world or append an operation");
        // A fresh hull-local player packet is only one leg of a composed real-space pose.
        // Regress the actual state handler, not a manually set snapshot field.
        host.Database.Players[g.PlayerId].HasCompletedInitialSpawn=true;
        host.Database.Players[a.PlayerId].HasCompletedInitialSpawn=true;
        void Pose(WorldClientSession peer,CoordFrame frame,Vector3 position,ushort hull=0)
        {
            SendModWireMsg(host,peer.SessionId,new PlayerStateMsg { NetId=peer.NetId,Frame=frame,
                BoatIndex=hull,Pos=position,Rot=Quaternion.identity,PoseEpoch=peer.PlayerPoseEpoch,
                PoseSequence=peer.LastPlayerPoseSequence+1,Tick=host.ClockMs+100L });
        }
        Pose(a,CoordFrame.World,pos); Pose(g,CoordFrame.World,pos);
        host.Tick(host.ClockMs+6500L);
        Pose(g,CoordFrame.World,pos);
        Assert(g.HasMirrorPose&&g.MirrorPoseVessel==Guid.Empty,"fresh shore pose accepted");
        var shoreSnapshot=host.ReadInspectTarget(pk,a);
        Assert(shoreSnapshot.Code==AdminWorkbenchCode.Ok&&AdminInspectWire.TryRead(shoreSnapshot.Payload,out var shore)&&
            shore.AgeBasis==InspectAgeBasis.Receipt&&shore.Writer==gn&&shore.Producer==gn,
            "direct shore pose retains the observed player receipt and writer");

        Pose(g,CoordFrame.Boat,new Vector3(1,2,3),boat.BoatIndex);
        Assert(g.HasMirrorPose&&g.MirrorPoseVessel==boat.VesselId&&g.AboardBoatIndex==boat.BoatIndex,
            "fresh hull-local pose was accepted by real reducer: boat="+boat.BoatIndex+" actual="+g.AboardBoatIndex+" distance="+(boat.RealPos-g.Routing.RealPos).magnitude+" mirror="+g.MirrorPoseVessel+" stage="+g.Stage+" guard="+g.PendingTeleportGuardUntilMs);
        void RequireComposed(string phase)
        {
            var answer=host.ReadInspectTarget(pk,a);
            Assert(answer.Code==AdminWorkbenchCode.Ok&&AdminInspectWire.TryRead(answer.Payload,out var composed)&&
                composed.Frame==InspectFrame.Real&&composed.Source==AdminObservationSource.LastKnown&&
                composed.AgeMs==-1&&composed.AgeBasis==InspectAgeBasis.Unknown&&composed.Writer==0&&composed.Producer==0&&
                composed.Target.VesselId==boat.VesselId&&composed.Target.Generation==boat.Generation&&composed.Target.BoatIndex==boat.BoatIndex,
                phase+": fresh player receipt must not certify composed world pose/producer");
        }
        RequireComposed("missing vessel motion");
        host.StepClustering(host.ClockMs+6500L,true);
        var owner=host.Clusterer.CurrentBubbles.Values.Single(x=>x.SimulatedBoatIndices.Contains(boat.BoatIndex));
        uint leader=host.Sessions.ByNetId[owner.LeaderNetId].SessionId;
        Vector3 start=boat.RealPos;
        void Far(long tick,Vector3 position)
        {
            SendModWireMsg(host,leader,new FarBoatStateMsg { BoatIndex=boat.BoatIndex,Generation=boat.Generation,
                Tick=tick,RealPos=position,Rot=Quaternion.identity });
            Assert(boat.RealPos==position,"real vessel motion accepted by reducer");
        }
        Far(1,start+new Vector3(1,0,0)); // deliberately old producer timestamp
        Pose(g,CoordFrame.Boat,new Vector3(1,2,3),boat.BoatIndex);
        RequireComposed("stale vessel motion");
        Vector3 before=g.Routing.RealPos;
        Far(host.ClockMs+6500L,start+new Vector3(2,0,0));
        Assert(g.Routing.RealPos!=before,"fresh vessel motion recomposed routing without a new player packet");
        RequireComposed("current vessel motion is still composed, without a shared receipt clock");
        Pose(g,CoordFrame.World,pos);
        var disembarked=host.ReadInspectTarget(pk,a);
        Assert(disembarked.Code==AdminWorkbenchCode.Ok&&AdminInspectWire.TryRead(disembarked.Payload,out var direct)&&
            direct.AgeBasis==InspectAgeBasis.Receipt&&direct.Writer==gn,"return to shore restores direct witness");

    }
}
