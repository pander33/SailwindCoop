using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{

    private sealed class MoveFaultTransport:IWorldServerTransport
    {
        internal readonly CapturingTransport Inner=new CapturingTransport();
        internal uint FailDecisionPeer;
        internal int FailureCount;
        public void SendToPeer(uint sid,byte channel,DeliveryMethod method,INetMessage msg)
        {
            if(FailDecisionPeer==sid&&msg is WorldAdminEnvelopeMsg e&&e.SubType==AdminPlayerMoveControl.Result&&
                AdminPlayerMoveControl.ReadDecision(e,out _,out bool committed,out _,out _,out _,out _)&&committed)
            {FailDecisionPeer=0;FailureCount++;throw new IOException("injected first committed peer decision failure");}
            Inner.SendToPeer(sid,channel,method,msg);
        }
        public void SendRawEnvelope(uint sid,byte channel,DeliveryMethod method,uint bubble,uint epoch,uint sender,MsgType inner,ArraySegment<byte> body)
            =>Inner.SendRawEnvelope(sid,channel,method,bubble,epoch,sender,inner,body);
        public void SendRawDirect(uint sid,byte channel,DeliveryMethod method,MsgType type,ArraySegment<byte> body)
            =>Inner.SendRawDirect(sid,channel,method,type,body);
        public void DisconnectPeer(uint sid,RejectReason reason,string detail)=>Inner.DisconnectPeer(sid,reason,detail);
    }
    private static void TestAdminPlayerVesselMoveLive(string root)=>TestAdminPlayerVesselMoveLiveCase(root,false);
    private static void TestAdminPlayerVesselMoveLateReplay(string root)=>TestAdminPlayerVesselMoveLiveCase(root,true);
    private static void TestAdminPlayerVesselMoveLiveCase(string root,bool lateReplay)
    {
        var cfg=new ServerConfig{WorldId=Guid.NewGuid().ToString("N"),Port=0,RequireScopedAuthorityV1=true,
            UseRealStarterWorld=false,ShareMods=false,CheckpointIntervalSeconds=3600};
        var a=IdentityCrypto.GenerateIdentity();var captain=IdentityCrypto.GenerateIdentity();var guest=IdentityCrypto.GenerateIdentity();
        var witness=IdentityCrypto.GenerateIdentity();cfg.AdminIds.Add(a.PlayerId.ToString("N"));
        var transport=new MoveFaultTransport();var wire=transport.Inner;
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),transport,cfg,prelockedCheckpoints:null,standardStandaloneWorlds:true);
        var port=host.Ports.GetAllPorts().First(p=>host.Ports.HasSurveyedAnchorage(p.PortIndex));
        var origin=new Vector3(1500,8,1500);var destination=new Vector3(port.X,3,port.Z);
        var boat=host.Database.AddStarterVessel(101,origin);boat.PrefabIndex=90;
        var sentinel=host.Database.AddStarterVessel(102,origin+Vector3.right*100);sentinel.PrefabIndex=90;
        sentinel.Moorings.Add(new MooringLinkDto{MooringIndex=0,IsVesselTarget=true,TargetBoatIndex=boat.BoatIndex,IsActive=true,SpringLength=20});
        var sentinelSource=sentinel.RealPos;uint sentinelGen=sentinel.Generation;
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
        var sentinelLease=AcquireScopedLease(host,wire,90,sentinel.BoatIndex);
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
        var chart=new ItemRecord{ItemId=8996,PrefabIndex=116,Placement=ItemPlacementKind.VesselDeck,VesselId=boat.VesselId,
            OwnerPlayerId=guestRecord.PlayerId,AccessMode=ItemAccessMode.Public,LocalPos=new Vector3(.77595f,1.698f,-3.64267f),LocalRot=Quaternion.identity,Health=98f,Amount=0f};
        host.Database.Items.Add(chart.ItemId,chart);
        var chartMark=new ChartMark{Id=91,Order=1,Point=true,X=2,Y=-4};
        var chartWitness=new DurableChartSnapshot.Witness(Guid.Parse(host.Database.WorldId),host.Database.WorldEpoch,chart.ItemId,
            chart.PrefabIndex,chart.LifecycleRevision,boat.VesselId,boat.Generation);
        Assert(DurableChartCheckpoint.TryRecordCommitted(host.Database,chartWitness,chart.PrefabIndex,5,new[]{chartMark}),"actual public chart marks committed");
        var chartBytes=(byte[])host.Database.Sidecars[DurableChartCheckpoint.Sidecar].Clone();
        AdminPlayerMoveControl.BoundChart ChartWitness(uint rev=0,Vector3? pos=null)=>new AdminPlayerMoveControl.BoundChart{
            ItemId=chart.ItemId,PrefabIndex=chart.PrefabIndex,Revision=rev==0?chart.ItemRevision:rev,
            LocalPos=pos??chart.LocalPos,LocalRot=chart.LocalRot,Health=chart.Health,Amount=chart.Amount};
        var sourceCargo=new ItemRecord{ItemId=8995,PrefabIndex=1,Placement=ItemPlacementKind.VesselDeck,VesselId=sentinel.VesselId,
            OwnerPlayerId=observer.PlayerId,LocalPos=new Vector3(1,1,1)};host.Database.Items.Add(sourceCargo.ItemId,sourceCargo);
        long tick=10000;
        void Pose(WorldClientSession s,Vector3 pos,VesselRecord vessel=null)
        {
            ScopedSend(host,s.SessionId,new PlayerStateMsg{NetId=s.NetId,Frame=vessel==null?CoordFrame.World:CoordFrame.Boat,
                BoatIndex=vessel?.BoatIndex??0,Pos=pos,Rot=Quaternion.identity,HeadRot=Quaternion.identity,Tick=++tick,
                PoseSequence=s.LastPlayerPoseSequence+1,PoseEpoch=s.PlayerPoseEpoch});
        }
        void Motion(WorldClientSession s,ScopedLease l,VesselRecord moving=null)
        {
            var v=moving??boat;
            ScopedSend(host,s.SessionId,new BoatStateMsg{BoatIndex=v.BoatIndex,Tick=++tick,RealPos=v.RealPos,Rot=v.Rot},
                stamps:new[]{new ScopedPoseStamp(l)});
            ScopedSend(host,s.SessionId,new FarBoatStateMsg{BoatIndex=v.BoatIndex,Generation=v.Generation,
                Tick=++tick,RealPos=v.RealPos,Rot=v.Rot,RealVel=v.LinearVel},stamps:new[]{new ScopedPoseStamp(l)});
        }
        void Refresh(){Pose(leader,local,boat);Pose(passenger,local2,boat);Pose(observer,origin+Vector3.right*50);Pose(actor,destination);Motion(leader,lease);Motion(leader,sentinelLease,sentinel);}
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
        void Pump(long? now=null)=>typeof(WorldServerHost).GetMethod("TickAdminPlayerMoves",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)
            .Invoke(host,new object[]{now??host.ClockMs});
        Guid expired=Start();Drain(leader,expired);Pump(host.ClockMs+9000);
        Assert(boat.Generation==gen&&boat.RealPos==source&&leader.AdminPlayerMoveToken==Guid.Empty&&passenger.AdminPlayerMoveToken==Guid.Empty,
            "bounded preparation expires without relocating either rider");
        int cancelledReplay=wire.Sent.Count;ScopedSend(host,passenger.SessionId,AdminPlayerMoveControl.QueryDecision(expired));
        Assert(wire.Sent.Skip(cancelledReplay).Any(q=>q.SessionId==passenger.SessionId&&q.Msg is WorldAdminEnvelopeMsg e&&e.SubType==AdminPlayerMoveControl.Result&&
            AdminPlayerMoveControl.ReadDecision(e,out _,out bool committed,out _,out _,out _,out _)&&!committed),
            "lost refusal reply replayed for exact operation");
        Guid cancel=Start();Drain(leader,cancel);
        ScopedSend(host,passenger.SessionId,AdminPlayerMoveControl.ReadyAt(cancel,false,Vector3.zero,Quaternion.identity,null));Pump();
        Assert(boat.Generation==gen&&boat.RealPos==source&&leader.AdminPlayerMoveToken==Guid.Empty,"native refusal leaves original ship and riders");
        Guid missing=Start();Drain(leader,missing);Drain(passenger,missing);
        ScopedSend(host,leader.SessionId,AdminPlayerMoveControl.ReadyAt(missing,true,local,Quaternion.identity,new VesselHandoverSnapshotMsg{BoatIndex=boat.BoatIndex,Generation=gen,Tick=++tick,RealPos=boat.RealPos,Rot=boat.Rot}));
        ScopedSend(host,passenger.SessionId,AdminPlayerMoveControl.ReadyAt(missing,true,local2,Quaternion.identity,null));Pump();
        Assert(boat.Generation==gen&&boat.RealPos==source&&leader.AdminPlayerMoveToken==Guid.Empty,"missing actual cargo source cut cannot move ship");
        var chartCodec=AdminPlayerMoveControl.ReadyAt(Guid.NewGuid(),true,local,Quaternion.identity,
            new VesselHandoverSnapshotMsg(),new[]{ChartWitness()});
        Assert(AdminPlayerMoveControl.ReadReady(chartCodec,out _,out bool codecOk,out _,out _,out _,out var decodedCharts)&&
            codecOk&&decodedCharts.Single().ItemId==chart.ItemId,"typed bound chart witness round-trip");
        var badCodec=new WorldAdminEnvelopeMsg{SubType=chartCodec.SubType,Payload=chartCodec.Payload.Take(chartCodec.Payload.Length-1).ToArray()};
        Assert(!AdminPlayerMoveControl.ReadReady(badCodec,out _,out _,out _,out _,out _,out _),"truncated chart witness refused");
        badCodec.Payload=chartCodec.Payload.Concat(new byte[]{0}).ToArray();
        Assert(!AdminPlayerMoveControl.ReadReady(badCodec,out _,out _,out _,out _,out _,out _),"trailing chart witness data refused");
        var duplicateCodec=AdminPlayerMoveControl.ReadyAt(Guid.NewGuid(),true,local,Quaternion.identity,
            new VesselHandoverSnapshotMsg(),new[]{ChartWitness(),ChartWitness()});
        Assert(!AdminPlayerMoveControl.ReadReady(duplicateCodec,out _,out _,out _,out _,out _,out _),"duplicate bound chart witness refused");
        Guid chartMissing=Start();Drain(leader,chartMissing);Drain(passenger,chartMissing);
        VesselHandoverSnapshotMsg Final()=>new VesselHandoverSnapshotMsg{BoatIndex=boat.BoatIndex,Generation=gen,Tick=++tick,RealPos=boat.RealPos,Rot=boat.Rot,
            Damage=new BoatDamageDto{HullDamage=.4f,WaterLevel=.2f},LiveItems=new[]{new DeckItemPoseDto{ItemId=cargo.ItemId,
                PrefabIndex=cargo.PrefabIndex,ItemRevision=cargo.ItemRevision,LocalPos=cargo.LocalPos,LocalRot=cargo.LocalRot}}};
        ScopedSend(host,leader.SessionId,AdminPlayerMoveControl.ReadyAt(chartMissing,true,local,Quaternion.identity,Final()));
        ScopedSend(host,passenger.SessionId,AdminPlayerMoveControl.ReadyAt(chartMissing,true,local2,Quaternion.identity,null));Pump();
        Assert(boat.Generation==gen&&boat.RealPos==source&&leader.AdminPlayerMoveToken==Guid.Empty,"omitted bound chart refuses entire source cut");
        Guid chartStale=Start();Drain(leader,chartStale);Drain(passenger,chartStale);
        ScopedSend(host,leader.SessionId,AdminPlayerMoveControl.ReadyAt(chartStale,true,local,Quaternion.identity,Final(),new[]{ChartWitness(chart.ItemRevision+1)}));
        ScopedSend(host,passenger.SessionId,AdminPlayerMoveControl.ReadyAt(chartStale,true,local2,Quaternion.identity,null));Pump();
        Assert(boat.Generation==gen&&boat.RealPos==source&&leader.AdminPlayerMoveToken==Guid.Empty,"stale bound chart revision refuses entire source cut");
        Guid chartForeign=Start();Drain(leader,chartForeign);Drain(passenger,chartForeign);
        ScopedSend(host,leader.SessionId,AdminPlayerMoveControl.ReadyAt(chartForeign,true,local,Quaternion.identity,Final(),new[]{ChartWitness(pos:chart.LocalPos+Vector3.right*.08f)}));
        ScopedSend(host,passenger.SessionId,AdminPlayerMoveControl.ReadyAt(chartForeign,true,local2,Quaternion.identity,null));Pump();
        Assert(boat.Generation==gen&&boat.RealPos==source&&leader.AdminPlayerMoveToken==Guid.Empty,"wrong chart-local pose refuses entire source cut");
        Guid chartChanged=Start();Drain(leader,chartChanged);Drain(passenger,chartChanged);
        var changedChart=ChartWitness();changedChart.Amount=1f;
        ScopedSend(host,leader.SessionId,AdminPlayerMoveControl.ReadyAt(chartChanged,true,local,Quaternion.identity,Final(),new[]{changedChart}));
        ScopedSend(host,passenger.SessionId,AdminPlayerMoveControl.ReadyAt(chartChanged,true,local2,Quaternion.identity,null));Pump();
        Assert(boat.Generation==gen&&boat.RealPos==source&&leader.AdminPlayerMoveToken==Guid.Empty,"changed chart fold/amount refuses entire source cut");
        Guid chartDuplicate=Start();Drain(leader,chartDuplicate);Drain(passenger,chartDuplicate);
        var duplicateFinal=Final();duplicateFinal.LiveItems=duplicateFinal.LiveItems.Concat(new[]{new DeckItemPoseDto{ItemId=chart.ItemId,
            PrefabIndex=chart.PrefabIndex,ItemRevision=chart.ItemRevision,LocalPos=chart.LocalPos,LocalRot=chart.LocalRot}}).ToArray();
        ScopedSend(host,leader.SessionId,AdminPlayerMoveControl.ReadyAt(chartDuplicate,true,local,Quaternion.identity,duplicateFinal,new[]{ChartWitness()}));
        ScopedSend(host,passenger.SessionId,AdminPlayerMoveControl.ReadyAt(chartDuplicate,true,local2,Quaternion.identity,null));Pump();
        Assert(boat.Generation==gen&&boat.RealPos==source&&leader.AdminPlayerMoveToken==Guid.Empty,"chart cannot appear in both native stationary witness and loose overlay");
        Guid token=Start();Drain(leader,token);
        // A rider may still be the bubble's simulator for a neighbouring ship
        // while their own move is preparing. Its ordinary producer traffic is unrelated.
        var anchorState=new AnchorStateMsg{BoatIndex=sentinel.BoatIndex,Generation=sentinel.Generation,
            AuthorityTransfer=sentinelLease.Transfer,Frame=CoordFrame.World,Rot=Quaternion.identity,Revision=8};
        var anchorWire=new LiteNetLib.Utils.NetDataWriter();
        Assert(ScopedItemStreams.TryWrite(anchorWire,sentinelLease.Bubble,sentinelLease.Epoch,leader.NetId,anchorState),
            "neighbour's current anchor snapshot serialized");
        int beforeAnchor=wire.Sent.Count;
        host.OnPacketReceived(leader.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
            MsgType.RelayStampedEnvelope,new ArraySegment<byte>(anchorWire.Data,1,anchorWire.Length-1));
        Assert(leader.AdminPlayerMoveToken==token&&passenger.AdminPlayerMoveToken==token,
            "ordinary other-ship anchor producer traffic must not cancel personal move");
        Assert(wire.Sent.Skip(beforeAnchor).Any(q=>q.SessionId==observer.SessionId&&q.Msg is RelayStampedEnvelopeMsg e&&
            e.InnerMsgType==MsgType.AnchorState&&e.TrueSenderNetId==leader.NetId),"other-ship anchor traffic remains on normal relay path");
        var final=new VesselHandoverSnapshotMsg{BoatIndex=boat.BoatIndex,Generation=gen,Tick=++tick,RealPos=boat.RealPos,Rot=boat.Rot,
            Damage=new BoatDamageDto{HullDamage=.4f,WaterLevel=.2f},LiveItems=new[]{new DeckItemPoseDto{ItemId=cargo.ItemId,
                PrefabIndex=cargo.PrefabIndex,ItemRevision=cargo.ItemRevision,LocalPos=cargo.LocalPos,LocalRot=cargo.LocalRot}}};
        ScopedSend(host,leader.SessionId,AdminPlayerMoveControl.ReadyAt(token,true,local,Quaternion.identity,final,new[]{ChartWitness(pos:chart.LocalPos+Vector3.right*.000012f)}));Pump();
        Assert(boat.Generation==gen,"leader alone cannot commit");
        Drain(passenger,token);
        var previousEpoch=leader.PlayerPoseEpoch;var previousGuestEpoch=passenger.PlayerPoseEpoch;transport.FailDecisionPeer=leader.SessionId;
        ScopedSend(host,passenger.SessionId,AdminPlayerMoveControl.ReadyAt(token,true,local2,Quaternion.identity,null));Pump();
        Assert(boat.Generation==gen+1&&boat.RealPos!=source&&boat.HullDamage==.4f&&boat.WaterLevel==.2f&&
            boat.NeedsInitialDockMooring&&!boat.AnchorSet,
            "exact streamed source cut commits once at pier berth");
        Assert(wire.Sent.Any(q=>q.SessionId==passenger.SessionId&&q.Msg is VesselLifecycleStateMsg m&&
            m.VesselId==boat.VesselId&&m.StayAboard&&m.UsedPierBerth),
            "live pier move projection carries UsedPierBerth=true");
        Assert(captainRecord.SupportPos==local&&guestRecord.SupportPos==local2&&captainRecord.SupportVesselId==boat.VesselId&&
            guestRecord.SupportVesselId==boat.VesselId&&cargo.LocalPos==new Vector3(3,1,1)&&cargo.OwnerPlayerId==guestRecord.PlayerId,
            "local anchors and foreign cargo preserved");
        Assert(chart.OwnerPlayerId==guestRecord.PlayerId&&chart.LocalPos==new Vector3(.77595f,1.698f,-3.64267f)&&
            chart.ItemRevision==chartWitness.Lifecycle&&chart.Health==98f&&chart.Amount==0f&&chartBytes.SequenceEqual(host.Database.Sidecars[DurableChartCheckpoint.Sidecar]),
            "bound chart remains same native deck identity, owner, local pose and exact marks bytes");
        var rebound=new DurableChartSnapshot.Witness(Guid.Parse(host.Database.WorldId),host.Database.WorldEpoch,chart.ItemId,
            chart.PrefabIndex,chart.LifecycleRevision,boat.VesselId,boat.Generation);
        Assert(DurableChartCheckpoint.TryRebind(host.Database,rebound,out var reboundBytes),"ordinary chart service can rebind after moved generation");
        host.Database.Sidecars[DurableChartCheckpoint.Sidecar]=reboundBytes;
        Assert(DurableChartCheckpoint.Read(host.Database,chart.ItemId,chart.PrefabIndex,out var markRev,out var marks)==DurableChartCheckpoint.ReadStatus.Available&&
            markRev==6&&marks.Single().Id==91&&marks.Single().Y==-4,"same committed marks follow exact chart, no new seed");
        Assert(observer.Routing.RealPos==origin+Vector3.right*50&&leader.Routing.BubbleId!=observer.Routing.BubbleId,"shore observer remains at source");
        Assert(transport.FailureCount==1&&leader.PlayerPoseEpoch!=previousEpoch&&passenger.PlayerPoseEpoch!=previousGuestEpoch&&leader.AdminPlayerMoveLanding&&passenger.AdminPlayerMoveLanding,
            "first failed projection cannot skip ANY rider's committed epoch/fence");
        Assert(sentinel.RealPos==sentinelSource&&sentinel.Generation==sentinelGen+1&&sentinel.Moorings.Count==0&&sourceCargo.VesselId==sentinel.VesselId&&sourceCargo.LocalPos==new Vector3(1,1,1),
            "incoming mooring detached; unrelated source hull and cargo unchanged");
        Assert(wire.Sent.Any(q=>q.SessionId==observer.SessionId&&q.Msg is VesselLifecycleStateMsg m&&m.VesselId==sentinel.VesselId&&m.Manifest?.Generation==sentinel.Generation&&m.ErrorReason=="admin-moorings"),
            "source observer receives fresh linked hull manifest");
        int replayStart=wire.Sent.Count;ScopedSend(host,leader.SessionId,AdminPlayerMoveControl.QueryDecision(token));
        Assert(wire.Sent.Skip(replayStart).Any(q=>q.SessionId==leader.SessionId&&q.Msg is WorldAdminEnvelopeMsg e&&e.SubType==AdminPlayerMoveControl.Result)&&
            wire.Sent.Skip(replayStart).Any(q=>q.SessionId==leader.SessionId&&q.Msg is VesselLifecycleStateMsg m&&m.PoseEpoch==leader.PlayerPoseEpoch&&m.StayAboard),
            "exact probe replays committed decision and per-rider lifecycle without second mutation");
        Assert(host.UpdatePlayerPoseFromStateExternal(passenger,new PlayerStateMsg{NetId=passenger.NetId,Frame=CoordFrame.World,Pos=source,Rot=Quaternion.identity,PoseEpoch=previousGuestEpoch,PoseSequence=passenger.LastPlayerPoseSequence+1})==WorldServerHost.PoseResult.WrongEpoch&&guestRecord.SupportVesselId==boat.VesselId,
            "old source pose cannot undo the committed rider anchor");
        ScopedSend(host,leader.SessionId,AdminPlayerMoveControl.Arrival(token,leader.PlayerPoseEpoch,true,local+new Vector3(4,0,0)));
        Assert(leader.AdminPlayerMoveLanding,"wrong destination native proof refused");
        Pump(host.ClockMs+50000);
        var workbench=(AdminWorkbenchController)typeof(WorldServerHost).GetField("_adminWorkbench",
            System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).GetValue(host);
        workbench.TickExpiry(host.ClockMs+50000);
        Assert(Request(actor,AdminWorkbenchPhase.Status,AdminPlayerMoveWire.Action,liveOperation).Code==AdminWorkbenchCode.Pending,
            "actual combined move registration retains pending exact receipt through bounded native reproof");
        Assert(leader.AdminPlayerMoveToken==token&&leader.AdminPlayerMoveLanding,"bounded native destination reproof remains authorized beyond 45 seconds");
        ScopedSend(host,leader.SessionId,AdminPlayerMoveControl.Arrival(token,leader.PlayerPoseEpoch,true,local));
        int settledProbe=wire.Sent.Count;ScopedSend(host,leader.SessionId,AdminPlayerMoveControl.QueryDecision(token));
        Assert(!wire.Sent.Skip(settledProbe).Any(q=>q.SessionId==leader.SessionId&&q.Msg is VesselLifecycleStateMsg),
            "settled rider probe cannot replay whole ship while another passenger is still pending");
        if(!lateReplay)ScopedSend(host,passenger.SessionId,AdminPlayerMoveControl.Arrival(token,passenger.PlayerPoseEpoch,true,local2));
        Assert(!leader.AdminPlayerMoveLanding&&passenger.AdminPlayerMoveLanding==lateReplay,"exact native arrivals accepted");
        Assert(!host.CanPublishScopedVessel(leader,boat.BoatIndex),"old source lease cannot publish moved generation");
        host.Tick(host.ClockMs+3500L);
        var destBubble=host.Clusterer.CurrentBubbles[boat.AssignedBubbleId];
        var newLeader=host.Sessions.ById.Values.Single(p=>p.NetId==destBubble.LeaderNetId);
        var newLease=AcquireScopedLease(host,wire,newLeader.SessionId,boat.BoatIndex);
        Assert(newLease.Generation==gen+1,"real new-generation destination lease");
        Motion(newLeader,newLease);Pump();
        if(lateReplay)
        {
            // The new scoped authority can legitimately sail while a late
            // rider's physical proof is still pending. Never send obsolete
            // original-berth lifecycle to either settled or unsettled peer.
            var sailed=boat.RealPos+Vector3.right*50;
            ScopedSend(host,newLeader.SessionId,new FarBoatStateMsg{BoatIndex=boat.BoatIndex,Generation=boat.Generation,
                Tick=++tick,RealPos=sailed,Rot=boat.Rot,RealVel=Vector3.right},stamps:new[]{new ScopedPoseStamp(newLease)});
            Assert(boat.RealPos==sailed,"current signed destination producer sailed same-generation ship");
            int before=wire.Sent.Count;ScopedSend(host,leader.SessionId,AdminPlayerMoveControl.QueryDecision(token));
            ScopedSend(host,passenger.SessionId,AdminPlayerMoveControl.QueryDecision(token));
            Assert(!wire.Sent.Skip(before).Any(q=>q.Msg is VesselLifecycleStateMsg m&&m.VesselId==boat.VesselId&&
                m.Kind==VesselLifecycleStateMsg.KindRecoveredVesselTeleport),"stale replay never rewinds the already sailing ship");
            Assert(!host.Sessions.ById.ContainsKey(passenger.SessionId)&&host.Sessions.ById.ContainsKey(leader.SessionId)&&
                host.Sessions.ById.ContainsKey(observer.SessionId)&&guestRecord.SupportVesselId==boat.VesselId&&guestRecord.SupportPos==local2&&
                boat.RealPos==sailed&&boat.Generation==gen+1&&cargo.OwnerPlayerId==guestRecord.PlayerId,
                "only unsettled rider reconnects to current committed support, hull and other participants untouched");
            return;
        }
        Assert(leader.AdminPlayerMoveToken==Guid.Empty&&passenger.AdminPlayerMoveToken==Guid.Empty,"native arrival and first fresh stamped destination motion settle");
        Assert(Request(actor,AdminWorkbenchPhase.Status,AdminPlayerMoveWire.Action,liveOperation).Code==AdminWorkbenchCode.Applied,"exact technical receipt terminal status");
    }
}
