using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminPlayerVesselMoveLive(string root)
    {
        var cfg=new ServerConfig{WorldId=Guid.NewGuid().ToString("N"),Port=0,RequireScopedAuthorityV1=true,
            UseRealStarterWorld=false,ShareMods=false,CheckpointIntervalSeconds=3600};
        var a=IdentityCrypto.GenerateIdentity();var captain=IdentityCrypto.GenerateIdentity();var guest=IdentityCrypto.GenerateIdentity();
        var witness=IdentityCrypto.GenerateIdentity();cfg.AdminIds.Add(a.PlayerId.ToString("N"));
        var wire=new CapturingTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),wire,cfg,prelockedCheckpoints:null,standardStandaloneWorlds:true);
        var port=host.Ports.GetAllPorts().First(p=>host.Ports.HasSurveyedAnchorage(p.PortIndex));
        var origin=new Vector3(1500,8,1500);var destination=new Vector3(port.X,3,port.Z);
        var boat=host.Database.AddStarterVessel(101,origin);boat.PrefabIndex=90;
        var local=new Vector3(2,1,2);var local2=new Vector3(-2,1,2);
        WorldClientSession Join(uint sid,ClientIdentity id,Vector3 position,VesselRecord vessel=null)
        {
            var profile=host.Database.GetOrCreatePlayer(id.PlayerId,"Move "+sid,"npc:auto|scoped");
            profile.SupportKind=vessel==null?SupportAnchorKind.Shore:SupportAnchorKind.Vessel;
            profile.SupportPos=position;profile.SupportVesselId=vessel?.VesselId??Guid.Empty;profile.SupportBoatIndex=vessel?.BoatIndex??0;
            profile.HasCompletedInitialSpawn=true;
            var features=ScopedTestFeatures|HelloExtClientFeatures.NativeConsumptionV1|HelloExtClientFeatures.ScopedItemStreamsV1|
                HelloExtClientFeatures.ExactMoneyOffers|HelloExtClientFeatures.HandTransfersV1|HelloExtClientFeatures.AtomicNativeWaterV1;
            ScopedHello(host,host.Config,wire,sid,id,features,requiresScope:true,gameVersion:"1.0.7",interactiveSpawn:true,paidFixture:true,workbench:true);
            ScopedSend(host,sid,new TemplateRequestMsg{TemplateSha256=host.Checkpoints.TemplateSha256,ResumeChunkIndex=-1});
            var begin=ScopedSent(wire,sid,ScopedAuthorityOp.JoinBegin).SingleOrDefault();
            Assert(begin!=null,"real signed stock baseline "+sid+" features "+features);
            Assert(ScopedAuthorityWire.TryKey(begin,out var key),"scoped key");
            ScopedSceneReady(host,key);
            ScopedSend(host,sid,ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied,ScopedFence(wire,key)));
            var player=host.Sessions.ById[sid];
            ScopedSend(host,sid,AdminPlayerMoveControl.Hello());
            Assert(player.AdminPlayerMoveReady&&player.Stage==PeerJoinStage.Playing,"signed move participant negotiation");
            return player;
        }
        var leader=Join(90,captain,local,boat);var lease=AcquireScopedLease(host,wire,90,boat.BoatIndex);
        var passenger=Join(91,guest,local2,boat);
        var observer=Join(93,witness,origin+Vector3.right*50);
        var actor=Join(92,a,destination);
        Assert(observer.Routing.BubbleId==leader.Routing.BubbleId&&actor.Routing.BubbleId!=leader.Routing.BubbleId,"two actual scoped bubbles");
        var captainRecord=host.Database.Players[leader.PlayerId];var guestRecord=host.Database.Players[passenger.PlayerId];
        boat.OwnerCrewId=captainRecord.CrewId;boat.OriginalOwnerPlayerId=leader.PlayerId;
        boat.HullDamage=.4f;boat.WaterLevel=.2f;
        var cargo=new ItemRecord{ItemId=8994,PrefabIndex=1,Placement=ItemPlacementKind.VesselDeck,VesselId=boat.VesselId,
            OwnerPlayerId=guestRecord.PlayerId,LocalPos=new Vector3(3,1,1)};
        host.Database.Items.Add(cargo.ItemId,cargo);
        long tick=10000;
        void Pose(WorldClientSession s,Vector3 pos,VesselRecord vessel=null)
        {
            ScopedSend(host,s.SessionId,new PlayerStateMsg{NetId=s.NetId,Frame=vessel==null?CoordFrame.World:CoordFrame.Boat,
                BoatIndex=vessel?.BoatIndex??0,Pos=pos,Rot=Quaternion.identity,HeadRot=Quaternion.identity,Tick=++tick,
                PoseSequence=s.LastPlayerPoseSequence+1,PoseEpoch=s.PlayerPoseEpoch});
        }
        void Motion(WorldClientSession s,ScopedLease l)
        {
            ScopedSend(host,s.SessionId,new BoatStateMsg{BoatIndex=boat.BoatIndex,Tick=++tick,RealPos=boat.RealPos,Rot=boat.Rot},
                stamps:new[]{new ScopedPoseStamp(l)});
            ScopedSend(host,s.SessionId,new FarBoatStateMsg{BoatIndex=boat.BoatIndex,Generation=boat.Generation,
                Tick=++tick,RealPos=boat.RealPos,Rot=boat.Rot,RealVel=boat.LinearVel},stamps:new[]{new ScopedPoseStamp(l)});
        }
        void Refresh(){Pose(leader,local,boat);Pose(passenger,local2,boat);Pose(observer,origin+Vector3.right*50);Pose(actor,destination);Motion(leader,lease);}
        host.StepClustering(host.ClockMs+500,true);Refresh();
        var source=boat.RealPos;uint gen=boat.Generation;
        Guid run=Guid.Empty;
        AdminWorkbenchReply Request(WorldClientSession who,AdminWorkbenchPhase phase,string action="",Guid op=default,Guid preview=default,byte[] payload=null)
        {
            int before=wire.Sent.Count;who.AdminWorkbenchBudgetCount=0;
            ScopedSend(host,who.SessionId,AdminWorkbenchWire.PackRequest(new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=phase,
                RunId=phase==AdminWorkbenchPhase.Discover?Guid.Empty:run,ActionId=action,OperationId=op,PreviewId=preview,Payload=payload??Array.Empty<byte>()}));
            return wire.Sent.Skip(before).Where(x=>x.SessionId==who.SessionId).Select(x=>x.Msg).OfType<WorldAdminEnvelopeMsg>()
                .Where(x=>x.SubType==AdminWorkbenchWire.ReplySubtype).Select(x=>AdminWorkbenchWire.TryReadReply(x,out var r)?r:null).Single();
        }
        var grant=Request(actor,AdminWorkbenchPhase.Discover);run=grant.RunId;
        Assert(grant.Actions.Contains(AdminPlayerMoveWire.Action)&&!Request(passenger,AdminWorkbenchPhase.Discover).Actions.Contains(AdminPlayerMoveWire.Action),
            "operator-only combined action");
        var req=new AdminPlayerMoveTarget{PlayerId=leader.PlayerId,VesselId=boat.VesselId,Generation=gen,Port=port.PortIndex};
        Guid liveOperation=Guid.Empty;
        Guid Start()
        {
            Refresh();
            Guid op=AdminWorkbenchWire.NewOperationId(run);
            var p=Request(actor,AdminWorkbenchPhase.Prepare,AdminPlayerMoveWire.Action,op,payload:AdminPlayerMoveWire.Encode(req));
            Assert(p.Code==AdminWorkbenchCode.Prepared,"live preview: durable="+host.Database.IsDurableCommandWorld+" features="+host.Database.RequiredDurableFeatures+"; "+p.Code+" "+p.Message+" / "+string.Join(",",host.PrepareAdminPlayerMove(req,Guid.NewGuid()).Preview.Blocked));
            int before=wire.Sent.Count;
            var apply=Request(actor,AdminWorkbenchPhase.Apply,AdminPlayerMoveWire.Action,op,p.PreviewId);
            Assert(apply.Code==AdminWorkbenchCode.Pending,"live Apply pending, not committed: "+apply.Message);
            var starts=wire.Sent.Skip(before).Select(x=>x.Msg).OfType<WorldAdminEnvelopeMsg>().Where(x=>x.SubType==AdminPlayerMoveControl.Prepare)
                .Select(x=>AdminPlayerMoveControl.ReadStart(x,out var p0)?p0:null).ToArray();
            Assert(starts.Length==2&&starts.All(x=>x!=null&&x.Token==starts[0].Token),"all exact passengers must stage");
            Assert(boat.Generation==gen&&boat.RealPos==source,"no canonical move during prepare");
            liveOperation=op;return starts[0].Token;
        }
        void Drain(WorldClientSession s,Guid t)
        {
            ScopedSend(host,s.SessionId,AdminPlayerMoveControl.Drained(t),PeerExt.MarketChannel);
            ScopedSend(host,s.SessionId,AdminPlayerMoveControl.Drained(t));
        }
        void Pump()=>typeof(WorldServerHost).GetMethod("TickAdminPlayerMoves",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)
            .Invoke(host,new object[]{host.ClockMs});
        Guid cancel=Start();Drain(leader,cancel);
        ScopedSend(host,passenger.SessionId,AdminPlayerMoveControl.ReadyAt(cancel,false,Vector3.zero,Quaternion.identity,null));Pump();
        Assert(boat.Generation==gen&&boat.RealPos==source&&leader.AdminPlayerMoveToken==Guid.Empty,"native refusal leaves original ship and riders");
        Guid missing=Start();Drain(leader,missing);Drain(passenger,missing);
        ScopedSend(host,leader.SessionId,AdminPlayerMoveControl.ReadyAt(missing,true,local,Quaternion.identity,new VesselHandoverSnapshotMsg{BoatIndex=boat.BoatIndex,Generation=gen,Tick=++tick,RealPos=boat.RealPos,Rot=boat.Rot}));
        ScopedSend(host,passenger.SessionId,AdminPlayerMoveControl.ReadyAt(missing,true,local2,Quaternion.identity,null));Pump();
        Assert(boat.Generation==gen&&boat.RealPos==source&&leader.AdminPlayerMoveToken==Guid.Empty,"missing actual cargo source cut cannot move ship");
        Guid token=Start();Drain(leader,token);
        var final=new VesselHandoverSnapshotMsg{BoatIndex=boat.BoatIndex,Generation=gen,Tick=++tick,RealPos=boat.RealPos,Rot=boat.Rot,
            Damage=new BoatDamageDto{HullDamage=.4f,WaterLevel=.2f},LiveItems=new[]{new DeckItemPoseDto{ItemId=cargo.ItemId,
                PrefabIndex=cargo.PrefabIndex,ItemRevision=cargo.ItemRevision,LocalPos=cargo.LocalPos,LocalRot=cargo.LocalRot}}};
        ScopedSend(host,leader.SessionId,AdminPlayerMoveControl.ReadyAt(token,true,local,Quaternion.identity,final));Pump();
        Assert(boat.Generation==gen,"leader alone cannot commit");
        Drain(passenger,token);
        ScopedSend(host,passenger.SessionId,AdminPlayerMoveControl.ReadyAt(token,true,local2,Quaternion.identity,null));Pump();
        Assert(boat.Generation==gen+1&&boat.RealPos!=source&&boat.HullDamage==.4f&&boat.WaterLevel==.2f,
            "exact streamed source cut commits once");
        Assert(captainRecord.SupportPos==local&&guestRecord.SupportPos==local2&&captainRecord.SupportVesselId==boat.VesselId&&
            guestRecord.SupportVesselId==boat.VesselId&&cargo.LocalPos==new Vector3(3,1,1)&&cargo.OwnerPlayerId==guestRecord.PlayerId,
            "local anchors and foreign cargo preserved");
        Assert(observer.Routing.RealPos==origin+Vector3.right*50&&leader.Routing.BubbleId!=observer.Routing.BubbleId,"shore observer remains at source");
        Assert(leader.AdminPlayerMoveLanding&&passenger.AdminPlayerMoveLanding,"native arrival fences retained");
        ScopedSend(host,leader.SessionId,AdminPlayerMoveControl.Arrival(token,leader.PlayerPoseEpoch,true,local+new Vector3(4,0,0)));
        Assert(leader.AdminPlayerMoveLanding,"wrong destination native proof refused");
        ScopedSend(host,leader.SessionId,AdminPlayerMoveControl.Arrival(token,leader.PlayerPoseEpoch,true,local));
        ScopedSend(host,passenger.SessionId,AdminPlayerMoveControl.Arrival(token,passenger.PlayerPoseEpoch,true,local2));
        Assert(!leader.AdminPlayerMoveLanding&&!passenger.AdminPlayerMoveLanding,"exact native arrivals accepted");
        Assert(!host.CanPublishScopedVessel(leader,boat.BoatIndex),"old source lease cannot publish moved generation");
        host.Tick(host.ClockMs+3500L);
        var destBubble=host.Clusterer.CurrentBubbles[boat.AssignedBubbleId];
        var newLeader=host.Sessions.ById.Values.Single(p=>p.NetId==destBubble.LeaderNetId);
        var newLease=AcquireScopedLease(host,wire,newLeader.SessionId,boat.BoatIndex);
        Assert(newLease.Generation==gen+1,"real new-generation destination lease");
        Motion(newLeader,newLease);Pump();
        Assert(leader.AdminPlayerMoveToken==Guid.Empty&&passenger.AdminPlayerMoveToken==Guid.Empty,"native arrival and first fresh stamped destination motion settle");
        Assert(Request(actor,AdminWorkbenchPhase.Status,AdminPlayerMoveWire.Action,liveOperation).Code==AdminWorkbenchCode.Applied,"exact technical receipt terminal status");
    }
}
