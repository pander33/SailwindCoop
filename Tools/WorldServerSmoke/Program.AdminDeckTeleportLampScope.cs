using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminDeckTeleportLampScope(string root)
    {
        const string worldId="admin-deck-native-lamp";
        var features=DurableWorldFeatures.NativeLampSocketsV1;
        string world=Path.Combine(root,worldId);
        using(var seed=new CheckpointWriter(world)){
            seed.AcquireWorldLock();seed.CreateFreshDurableCommandLayout(features);seed.EnsureTemplate();
            var db=WorldDatabase.CreateDefault(worldId);db.InitializeDurableCommandWorld(features);
            seed.WriteAdminBaseline(db.CloneSnapshot(),Array.Empty<OperationReceiptRecord>());
        }
        var a=IdentityCrypto.GenerateIdentity();var src=IdentityCrypto.GenerateIdentity();var dst=IdentityCrypto.GenerateIdentity();
        var cfg=new ServerConfig{WorldId=worldId,Port=0,RequireScopedAuthorityV1=true,DurableCommandWorld=true,
            UseRealStarterWorld=false,ShareMods=false,CheckpointIntervalSeconds=3600};
        cfg.AdminIds.Add(a.PlayerId.ToString("N"));
        var wire=new CapturingTransport();
        using var host=new WorldServerHost(world,wire,cfg,prelockedCheckpoints:null,qualifyNativeLampLayoutForTests:true);
        Assert(host.NativeLampSocketRuntime,"test uses actual native fitting layout");
        var shore=new Vector3(1500,8,1500);var far=new Vector3(12000,8,1500);
        var local=new Vector3(2,1,2);var near=local+Vector3.right*2f;
        var sourceBoat=host.Database.AddStarterVessel(101,shore+Vector3.right*8);sourceBoat.PrefabIndex=10;
        var targetBoat=host.Database.AddStarterVessel(102,far);targetBoat.PrefabIndex=10;
        ulong LatestCut(WorldClientSession s)
        {
            var frame=wire.Sent.Where(p=>p.SessionId==s.SessionId).Select(p=>p.Msg).OfType<BubbleControlEnvelopeMsg>()
                .Last(e=>NativeLampSocketWire.TryDelivery(e,true,s.ScopedJoin,s.Routing.BubbleId,s.Routing.BubbleEpoch,out _,out ushort part,out ushort total,out _)&&part+1==total);
            Assert(NativeLampSocketWire.TryDelivery(frame,true,s.ScopedJoin,s.Routing.BubbleId,s.Routing.BubbleEpoch,out ulong cut,out _,out _,out _),"actual complete lamp baseline");
            return cut;
        }
        void AckLamp(WorldClientSession s)
        {
            if(s.NativeLampBaselineApplied&&s.NativeLampPendingBaselines==0)return;
            ulong cut=LatestCut(s);
            for(int i=0;i<8&&(!s.NativeLampBaselineApplied||s.NativeLampPendingBaselines!=0);i++)
                ScopedSend(host,s.SessionId,NativeLampSocketWire.BaselineApplied(s.ScopedJoin,s.Routing.BubbleId,s.Routing.BubbleEpoch,cut),PeerExt.InteractiveChannel);
            Assert(s.NativeLampBaselineApplied&&s.NativeLampPendingBaselines==0,"current exact baseline acknowledged");
        }
        WorldClientSession Join(uint sid,ClientIdentity id,Vector3 position,VesselRecord vessel=null,bool admin=false)
        {
            var key=ScopedBegin(host,cfg,wire,sid,position,vessel,
                extraFeatures:HelloExtClientFeatures.NativeLampSocketsV1,reuseIdentity:id,workbench:admin);
            ScopedSend(host,sid,NativeLampSocketWire.Mode(key,confirmed:true),PeerExt.InteractiveChannel);
            ScopedSceneReady(host,key);var peer=host.Sessions.ById[sid];
            AckLamp(peer);
            ScopedSend(host,sid,ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied,ScopedFence(wire,key)));
            Assert(peer.Stage==PeerJoinStage.Playing&&peer.NativeLampModeConfirmed,"real authenticated lamp peer");
            AckLamp(peer);
            if(admin)ScopedSend(host,sid,AdminSupportWire.Hello());
            return peer;
        }
        ScopedLease Lease(WorldClientSession s,VesselRecord v)
        {
            bool Match(BubbleControlEnvelopeMsg e)=>ScopedAuthorityWire.TryLease(e,out var l)&&l.Boat==v.BoatIndex;
            for(int i=0;i<12&&!ScopedSent(wire,s.SessionId,ScopedAuthorityOp.LeasePrepare).Any(Match);i++)host.Tick(host.ClockMs+250);
            AckLamp(s);Assert(ScopedAuthorityWire.TryLease(ScopedSent(wire,s.SessionId,ScopedAuthorityOp.LeasePrepare).Last(Match),out var lease),"actual scoped lamp hull lease");
            ScopedSend(host,s.SessionId,ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady,lease));
            Assert(host.CanPublishScopedVessel(s,v.BoatIndex),"leader's current lamp lease");
            return lease;
        }
        var source=Join(90,src,local,sourceBoat);var sourceLease=Lease(source,sourceBoat);
        var target=Join(92,dst,local,targetBoat);var targetLease=Lease(target,targetBoat);
        var actor=Join(91,a,shore,null,true);
        var record=host.Database.Players[actor.PlayerId];
        long tick=10000;
        void Pose(WorldClientSession s,Vector3 pos,VesselRecord v=null)=>
            ScopedSend(host,s.SessionId,new PlayerStateMsg{NetId=s.NetId,Frame=v==null?CoordFrame.World:CoordFrame.Boat,
                BoatIndex=v?.BoatIndex??0,Pos=pos,Rot=Quaternion.identity,HeadRot=Quaternion.identity,Tick=++tick,
                PoseSequence=s.LastPlayerPoseSequence+1,PoseEpoch=s.PlayerPoseEpoch});
        void Motion(WorldClientSession p,VesselRecord v,ScopedLease lease)
        {
            ScopedSend(host,p.SessionId,new BoatStateMsg{BoatIndex=v.BoatIndex,Tick=++tick,RealPos=v.RealPos,Rot=v.Rot},stamps:new[]{new ScopedPoseStamp(lease)});
            ScopedSend(host,p.SessionId,new FarBoatStateMsg{BoatIndex=v.BoatIndex,Generation=v.Generation,Tick=++tick,RealPos=v.RealPos,Rot=v.Rot},stamps:new[]{new ScopedPoseStamp(lease)});
        }
        void Refresh()
        {
            Pose(actor,shore);Pose(source,local,sourceBoat);Pose(target,local,targetBoat);
            Motion(source,sourceBoat,sourceLease);Motion(target,targetBoat,targetLease);
        }
        host.StepClustering(host.ClockMs+500,true);AckLamp(actor);Refresh();
        int Count()=>wire.Sent.Count;
        WorldAdminEnvelopeMsg[] Since(int n)=>wire.Sent.Skip(n).Where(p=>p.SessionId==actor.SessionId).Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>().ToArray();
        Guid run=Guid.Empty;
        AdminWorkbenchReply Request(AdminWorkbenchPhase phase,string action="",Guid op=default,Guid preview=default,byte[] payload=null)
        {
            int before=Count();actor.AdminWorkbenchBudgetCount=0;
            ScopedSend(host,actor.SessionId,AdminWorkbenchWire.PackRequest(new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=phase,
                RunId=phase==AdminWorkbenchPhase.Discover?Guid.Empty:run,ActionId=action,OperationId=op,PreviewId=preview,Payload=payload??Array.Empty<byte>()}));
            return Since(before).Where(m=>m.SubType==AdminWorkbenchWire.ReplySubtype).Select(m=>AdminWorkbenchWire.TryReadReply(m,out var r)?r:null).Single();
        }
        run=Request(AdminWorkbenchPhase.Discover).RunId;
        void Pump()=>typeof(WorldServerHost).GetMethod("TickAdminDeckTeleports",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)
            .Invoke(host,new object[]{host.ClockMs});
        AdminDeckTeleportWire.Directive Stage()
        {
            Guid op=AdminWorkbenchWire.NewOperationId(run);
            var p=Request(AdminWorkbenchPhase.Prepare,AdminDeckTeleportWire.Action,op,payload:target.PlayerId.ToByteArray());
            Assert(p.Code==AdminWorkbenchCode.Prepared,"native-enabled deck preview: "+p.Message);
            int before=Count();Assert(Request(AdminWorkbenchPhase.Apply,AdminDeckTeleportWire.Action,op,p.PreviewId).Code==AdminWorkbenchCode.Pending,"phase1");
            var env=Since(before).Single(e=>e.SubType==AdminDeckTeleportWire.DirectiveSubtype);
            Assert(AdminDeckTeleportWire.ReadDirective(env,out var d)&&d.Phase==1,"native source only");
            ScopedSend(host,actor.SessionId,AdminDeckTeleportWire.Drain(d.Token),PeerExt.MarketChannel);
            ScopedSend(host,actor.SessionId,AdminDeckTeleportWire.Drain(d.Token),PeerExt.InteractiveChannel);
            Assert(actor.AdminDeckTravelFence&&actor.Routing.RealPos==shore&&!actor.NativeLampBaselineApplied,"new scope baseline pending while motor/ingress held");
            ulong cut=LatestCut(actor);
            ScopedSend(host,actor.SessionId,NativeLampSocketWire.BaselineApplied(actor.ScopedJoin,actor.Routing.BubbleId,actor.Routing.BubbleEpoch,cut+1),PeerExt.InteractiveChannel);
            Assert(!actor.NativeLampBaselineApplied,"wrong cut cannot pass native authority");
            return d;
        }
        var cancelled=Stage();
        AckLamp(actor);Assert(actor.AdminDeckTravelFence&&actor.NativeLampBaselineApplied,"exact harmless baseline ACK passes staged fence");
        ScopedSend(host,actor.SessionId,AdminDeckTeleportWire.Ack(cancelled.Token,false,Vector3.zero,Quaternion.identity));
        Pump();Assert(actor.AdminDeckTravelFence&&actor.Routing.BubbleId==source.Routing.BubbleId&&!actor.NativeLampBaselineApplied,
            "return waits for actual source scope baseline");
        AckLamp(actor);Pump();Assert(!actor.AdminDeckTravelFence&&actor.NativeLampBaselineApplied&&record.SupportPos==shore,"native source scope released after exact ACK");
        Refresh();
        var done=Stage();
        int beforeLanding=Count();Pose(target,local,targetBoat);Motion(target,targetBoat,targetLease);Pump();
        Assert(!Since(beforeLanding).Any(e=>AdminDeckTeleportWire.ReadDirective(e,out var q)&&q.Phase==2),"fitting baseline itself is a native landing precondition");
        // An ordinary fitting intent, even with exact route, must NOT pass
        // through the exception permitting only baseline acknowledgements.
        AckLamp(actor);Assert(actor.AdminDeckTravelFence&&actor.NativeLampBaselineApplied,"baseline ready but personal ingress still frozen");
        var premature=new NativeLampSocketIntent(actor.ScopedJoin,Guid.NewGuid(),targetLease.Vessel,NativeLampSocketAction.AttachFromHand,
            targetLease.Boat,targetLease.Generation,targetLease.Bubble,targetLease.Epoch,4013,4012);
        int beforeIntent=Count();ScopedSend(host,actor.SessionId,NativeLampSocketWire.Intent(premature),PeerExt.InteractiveChannel);
        Assert(!wire.Sent.Skip(beforeIntent).Select(x=>x.Msg).OfType<BubbleControlEnvelopeMsg>()
            .Any(e=>(NativeLampSocketWire.TryProbe(e,out _,out _,out Guid request,out _)&&request==premature.Request)||
                (NativeLampSocketWire.TryOutcome(e,actor.ScopedJoin,false,out Guid refused)&&refused==premature.Request)),"ordinary fitting intent remains blocked even with baseline ready");
        Pump();Assert(Since(beforeLanding).Any(e=>AdminDeckTeleportWire.ReadDirective(e,out var q)&&q.Phase==2&&q.Token==done.Token),"exact fitting ACK permits phase2");
        ScopedSend(host,actor.SessionId,AdminDeckTeleportWire.Ack(done.Token,true,near,Quaternion.identity));
        Assert(!actor.AdminDeckTravelFence&&actor.NativeLampBaselineApplied&&record.SupportVesselId==targetBoat.VesselId,"current fitting scope survives actual accepted landing");
        Pose(actor,near,targetBoat);
        Assert(WorldPortCatalog.ConvertHullLocalToBodyLocal(targetBoat.PrefabIndex,near,Quaternion.identity,out Vector3 hookLocal,out _),"known fitting geometry");
        var hook=new ItemRecord{ItemId=4012,PrefabIndex=NativeLampSocketCatalog.LampHook,Placement=ItemPlacementKind.VesselDeck,
            Nailed=true,VesselId=targetBoat.VesselId,LocalPos=hookLocal};
        var lamp=new ItemRecord{ItemId=4013,PrefabIndex=110,Placement=ItemPlacementKind.PlayerHand,VesselId=targetBoat.VesselId,
            HolderPlayerId=actor.PlayerId,OwnerPlayerId=actor.PlayerId,Amount=.6f};
        host.Database.Items.Add(hook.ItemId,hook);host.Database.Items.Add(lamp.ItemId,lamp);
        var attach=new NativeLampSocketIntent(actor.ScopedJoin,Guid.NewGuid(),targetLease.Vessel,NativeLampSocketAction.AttachFromHand,
            targetLease.Boat,targetLease.Generation,targetLease.Bubble,targetLease.Epoch,lamp.ItemId,hook.ItemId);
        ScopedSend(host,actor.SessionId,NativeLampSocketWire.Intent(attach),PeerExt.InteractiveChannel);
        var probe=wire.Sent.Where(x=>x.SessionId==target.SessionId).Select(x=>x.Msg).OfType<BubbleControlEnvelopeMsg>()
            .Last(e=>NativeLampSocketWire.TryProbe(e,out _,out _,out Guid request,out _)&&request==attach.Request);
        Assert(NativeLampSocketWire.TryProbe(probe,out var actualLease,out uint netId,out _,out var change)&&actualLease.Equals(targetLease)&&netId==actor.NetId,
            "ordinary fitting resumed through exact target leader");
        ScopedSend(host,target.SessionId,NativeLampSocketWire.Witness(targetLease,actor.NetId,attach.Request,change),PeerExt.InteractiveChannel);
        Assert(host.Database.Items[lamp.ItemId].NativeSocket==NativeSocketKind.VanillaLamp&&host.Database.Items[lamp.ItemId].ParentItemId==hook.ItemId,
            "ordinary lamp attach accepted again after admin travel");
    }
}
