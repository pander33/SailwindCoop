using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // Independent wire construction: exercise actual authenticated router before implementing the endpoint.
    private static void TestHeraldMirrorRelay(string root)
    {
        const string guid = "com.pander33.sailwind.heraldchat.page-view";
        string dir=Path.Combine(root,"scroll-mirror");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir,WorldContentCatalog.FileName),@"{""schema"":3,""mods"":[{""guid"":""com.pander33.sailwind.heraldchat.content"",
            ""version"":""1.0.0"",""schema"":1,""configFingerprint"":""418e40f0"",""prefabFingerprint"":""418c2b69"",
            ""products"":[{""kind"":""item"",""key"":""herald-scroll"",""boxPrefab"":24640,""capacity"":1,
            ""category"":""tools"",""starterBelt"":true}],""offers"":[]}]}");
        var catalog=WorldContentCatalog.Read(Path.Combine(dir, WorldContentCatalog.FileName),ItemCatalogService.Default);
        var content=catalog.Mods.Values.Single().Registration;
        var view=new ModRegistrationRecord{ModId=ModIdHasher.ComputeModId(guid),ModGuid=guid,DisplayName="Page view",ModVersion="1",SchemaVersion=1,Requirement=ModRequirementPolicy.ClientOptional};
        var cfg=new ServerConfig{WorldId="scroll-mirror",Port=0,ShareMods=false,UseRealStarterWorld=true};
        var tx=new ModApiSmokeTransport();
        using var host=new WorldServerHost(dir,tx,cfg);
        var shore=host.Database.DefaultSpawnPos;
        WorldClientSession Player(uint sid, Vector3 pos, bool enabled=true)
        {
            uint net=AuthenticateModClient(host,tx,sid,IdentityCrypto.GenerateIdentity(),"Mirror"+sid,
                enabled?new[]{content,view}:new[]{content},out bool denied,
                extraMode:HelloExtMsg.ModeFlagWorldContent,coreFeatures:HelloExtClientFeatures.BubbleModProducers,
                configureSignedHello:(signed,challenge)=>signed.WorldContentScrollPresentation=challenge.OffersWorldContentScrollPresentation);
            Assert(!denied && host.Sessions.TryGetByNetId(net,out _),"mirror client admission");
            host.Sessions.TryGetByNetId(net,out var s);
            SendModWireMsg(host,sid,new PlayerStateMsg{NetId=net,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity,Tick=1,PoseSequence=1});
            return s;
        }
        var a=Player(156,shore);var b=Player(157,shore+new Vector3(1,0,0));var far=Player(158,shore+new Vector3(30,0,0));var old=Player(159,shore,false);
        host.StepClustering(host.ClockMs+6000,true);
        foreach(var p in new[]{a,b,far,old}) SendModWireMsg(host,p.SessionId,new PlayerStateMsg{NetId=p.NetId,Frame=CoordFrame.World,Pos=p.Routing.RealPos,Rot=Quaternion.identity,Tick=2,PoseSequence=2});
        var item=host.Database.Items.Values.First(x=>x.PrefabIndex==24640&&x.HolderPlayerId==a.PlayerId);
        item.Placement=ItemPlacementKind.PlayerHand;
        item.SlotKey=0;
        var bubble=host.Clusterer.CurrentBubbles[a.Routing.BubbleId];host.Sessions.TryGetByNetId(bubble.LeaderNetId,out var leader);
        void HeldPage(bool open,uint rev)
        {
            SendModWireMsg(host,leader.SessionId,new ItemStateMsg{InstanceId=(int)item.ItemId,PrefabIndex=item.PrefabIndex,
                Revision=rev,Tick=110+rev,HolderNetId=a.NetId,Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,Pos=shore,
                Rot=Quaternion.identity,Sold=true,Amount=1,Health=1,Details=new ItemDetails{HasScroll=true,ScrollOpen=open}});
        }
        HeldPage(true,item.ItemRevision+1);
        Assert(a.PublicHands!=null && a.PublicHands.Any(x=>x.State.InstanceId==item.ItemId && x.State.Details.ScrollOpen),"accepted native open hand fixture");
        byte[] Frame(byte op,ulong challenge,WorldClientSession peer=null,uint id=0,int prefab=0,uint revision=0,uint life=0,ulong token=0,uint seq=0,byte[] body=null)
        {
            body??=Array.Empty<byte>(); using var ms=new MemoryStream();using var w=new BinaryWriter(ms);
            w.Write((byte)1);w.Write(op);w.Write((ushort)body.Length);w.Write(peer==null?0UL:host.Database.WorldEpoch);w.Write(challenge);
            w.Write(peer==null?0u:peer.Routing.BubbleId);w.Write(peer==null?0u:peer.Routing.BubbleEpoch);
            w.Write(id);w.Write(prefab);w.Write(revision);w.Write(life);w.Write(token);w.Write(seq);w.Write(0u);w.Write(body);return ms.ToArray();
        }
        void Send(WorldClientSession s, byte[] bytes,ModRoutingTarget route=ModRoutingTarget.ToWorldServer)
        {
            tx.Sent.Clear();
            SendModWireMsg(host,s.SessionId,new ModPacketReliableMsg{ModId=view.ModId,MessageId=1,RoutingTarget=route,
                PeerNetId=s.NetId,BubbleEpoch=s.Routing.BubbleEpoch,Payload=bytes});
        }
        byte[][] Replies(WorldClientSession s,byte op)=>tx.Sent.Where(x=>x.SessionId==s.SessionId&&x.Msg is ModPacketReliableMsg r&&r.ModId==view.ModId&&r.MessageId==2&&r.Payload.Length>=60&&r.Payload[1]==op)
            .Select(x=>((ModPacketReliableMsg)x.Msg).Payload).ToArray();
        ulong Probe(WorldClientSession s,ulong nonce)
        {
            Send(s,Frame(0,nonce));var reply=Replies(s,1);
            Assert(reply.Length==1 && BitConverter.ToUInt64(reply[0],12)==nonce,"authenticated optional endpoint probe/ready");
            return BitConverter.ToUInt64(reply[0],44);
        }
        ulong ca=Probe(a,10),cb=Probe(b,11),cf=Probe(far,12);
        ulong before=host.Database.LastOperationId;
        Send(old,Frame(0,13));Assert(Replies(old,1).Length==0,"legacy registrations cannot activate mirror");
        Send(b,Frame(2,cb,b,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:1));Assert(Replies(b,3).Length==0,"nonholder cannot become source");
        Send(a,Frame(2,ca,a,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:1));
        var grant=Replies(a,3).Single();ulong reader=BitConverter.ToUInt64(grant,44);uint life=BitConverter.ToUInt32(grant,40);
        Send(far,Frame(4,cf,far,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:1));Assert(Replies(far,5).Length==0,"far same-bubble watcher cannot subscribe");
        Send(b,Frame(4,cb,b,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:2));ulong watch=BitConverter.ToUInt64(Replies(b,5).Single(),44);
        Assert(Replies(a,12).Length==1,"first watcher grants demand to reader");
        var secret=new byte[]{0x73,0x65,0x63,0x72,0x65,0x74};
        byte[] Snapshot(uint seq)=>Frame(6,ca,a,item.ItemId,item.PrefabIndex,item.ItemRevision,life,reader,seq,secret);
        Send(a,Snapshot(1),ModRoutingTarget.ToAllSessionPeers);
        Assert(!tx.Sent.Any(x=>x.Msg is ModPacketReliableMsg r&&r.ModId==view.ModId),"no broad/private resend route");
        Send(a,Snapshot(1));var received=Replies(b,6).Single();
        Assert(BitConverter.ToUInt64(received,44)==watch&&BitConverter.ToUInt32(received,56)==a.NetId&&received.Skip(60).SequenceEqual(secret),"only exact watcher gets authentic view");
        Assert(Replies(far,6).Length==0&&Replies(old,6).Length==0,"neither far nor legacy receives view");
        Send(a,Snapshot(2));Assert(Replies(b,6).Length==0,"one unacknowledged view per watcher");
        Send(b,Frame(8,cb,b,item.ItemId,item.PrefabIndex,item.ItemRevision,life,watch,1));
        // The ack drains one slot; paced delivery never exceeds five frames per second.
        host.Tick(host.ClockMs+250);
        Assert(Replies(b,6).Length==1 && BitConverter.ToUInt32(Replies(b,6)[0],52)==2,"ack advances only to newest coalesced state");
        Assert(host.Database.LastOperationId==before,"private page mirror must never write an operation or saved state");
        Send(a,Snapshot(2));Assert(Replies(b,6).Length==0,"duplicate or stale view sequence cannot replay");
        // A physically moved observer is withdrawn; an out-of-order old local pose cannot revive private reception.
        void Move(WorldClientSession s,Vector3 pos,long tick)=>SendModWireMsg(host,s.SessionId,new PlayerStateMsg{NetId=s.NetId,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity,Tick=tick,PoseSequence=(uint)tick});
        Move(b,shore+new Vector3(30,0,0),20);
        Send(a,Snapshot(3));Assert(Replies(b,6).Length==0&&Replies(b,11).Length==1,"movement invalidates watcher before private delivery");
        Move(b,shore,19);
        Send(b,Frame(4,cb,b,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:4));Assert(Replies(b,5).Length==0,"reordered pose cannot make departed observer eligible");
        Move(b,shore,21);
        Send(b,Frame(4,cb,b,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:5));Assert(Replies(b,5).Length==1,"fresh nearby pose may resubscribe");
        HeldPage(false,item.ItemRevision+1);
        Send(a,Snapshot(4));Assert(Replies(b,6).Length==0,"native fold retires private view lease");
        Send(a,Frame(2,ca,a,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:6));Assert(Replies(a,3).Length==0,"a rolled held scroll cannot publish a private page");
        HeldPage(true,item.ItemRevision+1);
        Send(a,Frame(2,ca,a,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:7));Assert(Replies(a,3).Length==1,"new exact native open can claim a fresh view");
        item.Placement=ItemPlacementKind.PlayerBelt;
        Send(a,Snapshot(5));Assert(Replies(b,6).Length==0,"custody loss blocks delayed private snapshot");
        // Ground read is only granted to the actual WSP1 opener, not to another nearby reader.
        var ground=new ItemRecord{ItemId=host.Database.AllocateItemId(),PrefabIndex=24640,ItemRevision=8,Health=1,Amount=1,LocalPos=shore,Placement=ItemPlacementKind.WorldShore};
        host.Database.Items[ground.ItemId]=ground;
        void Ground(bool open,uint request)=>SendModWireMsg(host,a.SessionId,new ItemRequestMsg{Action=ItemAction.ScrollPresentation,
            IsInteraction=true,InstanceId=(int)ground.ItemId,PrefabIndex=ground.PrefabIndex,Sold=true,KnownRevision=ground.ItemRevision,
            RequestId=request,Tick=a.Routing.BubbleEpoch,CrateId=unchecked((int)a.Routing.BubbleId),Details=new ItemDetails{HasScroll=true,ScrollOpen=open}});
        Ground(true,1);
        Send(b,Frame(2,cb,b,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,seq:8));Assert(Replies(b,3).Length==0,"only confirmed ground opener is reader");
        Send(a,Frame(2,ca,a,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,seq:8));var groundGrant=Replies(a,3).Single();
        ulong token=BitConverter.ToUInt64(groundGrant,44);uint glife=BitConverter.ToUInt32(groundGrant,40);
        Send(b,Frame(4,cb,b,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,seq:9));Assert(Replies(b,5).Length==1,"observer joins confirmed ground page");
        ulong groundWatch=BitConverter.ToUInt64(Replies(b,5).Single(),44);
        // Model advancing only the outbound pacing deadline, not the entire
        // server tick (which itself flushes pending snapshots).
        void SetPace(long value)
        {
            const System.Reflection.BindingFlags f=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.NonPublic;
            var writers=(System.Collections.IDictionary)typeof(WorldServerHost).GetField("_mirrorWriters",f).GetValue(host);
            var writer=writers[ground.ItemId];
            var watches=(System.Collections.IDictionary)writer.GetType().GetField("Watches",f).GetValue(writer);
            var watcher=watches[b.NetId];watcher.GetType().GetField("NextSend",f).SetValue(watcher,value);
        }
        void StagePending(uint inFlight,ulong watcherToken)
        {
            SetPace(long.MaxValue);
            Send(a,Frame(6,ca,a,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,glife,token,inFlight+1,secret));
            Send(b,Frame(8,cb,b,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,glife,watcherToken,inFlight));
            Assert(Replies(b,6).Length==0,"fixture holds coalesced latest private page before pacing deadline");
            SetPace(0);
        }
        var delayedPage=Frame(6,ca,a,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,glife,token,10000,secret);
        Send(a,delayedPage);Assert(Replies(b,6).Length==1,"old reader high sequence exists before local reset");
        Assert(Probe(a,10)==ca&&Replies(b,11).Length==0,"identical probe retries are idempotent");
        StagePending(10000,groundWatch);
        ulong resetCa=Probe(a,500);
        Assert(resetCa!=ca&&Replies(b,11).Length==1,"new nonce on same route cuts stale reader and observers without waiting for End");
        Assert(Replies(b,6).Length==0,"new Probe must not deliver the old pending page before retiring reader");
        ca=resetCa;Send(a,delayedPage);Assert(Replies(b,6).Length==0,"old source challenge not accepted after reset");
        Send(a,Frame(2,ca,a,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,seq:1));groundGrant=Replies(a,3).Single();
        token=BitConverter.ToUInt64(groundGrant,44);glife=BitConverter.ToUInt32(groundGrant,40);
        Send(b,Frame(4,cb,b,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,seq:10));
        var newGroundWatch=BitConverter.ToUInt64(Replies(b,5).Single(),44);
        Assert(newGroundWatch!=groundWatch&&Replies(b,6).Length==0,"new mirror lease has no private cached predecessor");
        Send(a,Frame(6,ca,a,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,glife,token,1,secret));
        Assert(Replies(b,6).Length==1,"same exact ground opener can publish sequence one after nonce reset");
        var delayedAck=Frame(8,cb,b,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,glife,newGroundWatch,1);
        StagePending(1,newGroundWatch);
        ulong resetCb=Probe(b,501);Assert(resetCb!=cb&&Replies(a,12).Length==1,"observer nonce reset retracts its old demand");
        Assert(Replies(b,6).Length==0,"new observer Probe must not deliver its queued predecessor");
        cb=resetCb;Send(b,delayedAck);Assert(Replies(b,6).Length==0,"stale ACK cannot revive a previous observer");
        Send(b,Frame(4,cb,b,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,seq:11));
        Assert(Replies(b,5).Length==1&&Replies(b,6).Length==0,"reset observer must resubscribe without stale private cache");
        newGroundWatch=BitConverter.ToUInt64(Replies(b,5).Single(),44);
        Send(a,Frame(6,ca,a,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,glife,token,3,secret));
        Assert(Replies(b,6).Length==1,"current watcher receives fresh page");
        StagePending(3,newGroundWatch);
        Send(b,Frame(10,cb,b,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,glife,newGroundWatch));
        Assert(Replies(b,6).Length==0&&Replies(b,11).Length==1,"Unwatch must retract before any queued private snapshot");
        Send(b,Frame(4,cb,b,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,seq:12));
        newGroundWatch=BitConverter.ToUInt64(Replies(b,5).Single(),44);
        Send(a,Frame(6,ca,a,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,glife,token,5,secret));
        Assert(Replies(b,6).Length==1,"resubscribed observer gets current page");
        StagePending(5,newGroundWatch);
        Send(a,Frame(9,ca,a,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,glife,token));
        Assert(Replies(b,6).Length==0&&Replies(b,11).Length==1,"End must retract before any queued private snapshot");
        Ground(false,2);
        Send(a,Frame(6,ca,a,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,glife,token,1,secret));Assert(Replies(b,6).Length==0,"ground close revokes delayed snapshots");
        // A watcher who stands still on a moving vessel has no new local pose sample.
        // Re-evaluate the authoritative vessel world transform before sharing any private data.
        bubble=host.Clusterer.CurrentBubbles[a.Routing.BubbleId];
        var observerBoat=new VesselRecord{VesselId=Guid.NewGuid(),BoatIndex=1555,PrefabIndex=90,AssignedBubbleId=bubble.BubbleId,
            SimState=VesselSimState.Simulated,RealPos=shore+new Vector3(1,0,0),Rot=Quaternion.identity,Generation=1};
        host.Database.Vessels[observerBoat.VesselId]=observerBoat;host.Database.VesselByBoatIndex[observerBoat.BoatIndex]=observerBoat.VesselId;bubble.SimulatedBoatIndices.Add(observerBoat.BoatIndex);
        SendModWireMsg(host,b.SessionId,new PlayerStateMsg{NetId=b.NetId,Frame=CoordFrame.Boat,BoatIndex=observerBoat.BoatIndex,Pos=Vector3.zero,Rot=Quaternion.identity,Tick=28,PoseSequence=28});
        Ground(true,3);
        Send(a,Frame(2,ca,a,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,seq:10));var movingGrant=Replies(a,3).Single();
        ulong movingToken=BitConverter.ToUInt64(movingGrant,44);uint movingLife=BitConverter.ToUInt32(movingGrant,40);
        Send(b,Frame(4,cb,b,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,seq:10));Assert(Replies(b,5).Length==1,"near watcher on vessel");
        observerBoat.RealPos=shore+new Vector3(30,0,0);
        Send(a,Frame(6,ca,a,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,movingLife,movingToken,1,secret));
        Assert(Replies(b,6).Length==0&&Replies(b,11).Length==1,"vessel movement without another player pose must withdraw watcher before private delivery");
        observerBoat.RealPos=shore+new Vector3(1,0,0);observerBoat.Generation++;
        Send(b,Frame(4,cb,b,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,seq:11));Assert(Replies(b,5).Length==0,"stale observer vessel generation cannot authorize view");
        Ground(false,4);
        // The vessel record stores the world pose of the body. #90 has both a rotated hull and offset.
        bubble=host.Clusterer.CurrentBubbles[a.Routing.BubbleId];host.Sessions.TryGetByNetId(bubble.LeaderNetId,out leader);
        var deck=new VesselRecord{VesselId=Guid.NewGuid(),BoatIndex=1554,PrefabIndex=90,AssignedBubbleId=bubble.BubbleId,
            SimState=VesselSimState.Simulated,RealPos=shore+new Vector3(3,0,-8),Rot=new Quaternion(0,.7071068f,0,.7071068f)};
        host.Database.Vessels[deck.VesselId]=deck;host.Database.VesselByBoatIndex[deck.BoatIndex]=deck.VesselId;bubble.SimulatedBoatIndices.Add(deck.BoatIndex);
        var hull=new Vector3(4,0,2);Assert(WorldPortCatalog.ConvertHullLocalToBodyLocal(deck.PrefabIndex,hull,Quaternion.identity,out var body,out var bodyRot),"known hull mapping");
        var actual=deck.RealPos+deck.Rot*body;var incorrect=deck.RealPos+deck.Rot*hull;var dirWrong=(incorrect-actual).normalized;
        ground.VesselId=deck.VesselId;ground.Placement=ItemPlacementKind.VesselDeck;ground.LocalPos=body;ground.LocalRot=bodyRot;ground.ItemRevision++;
        Move(a,actual,30);Move(b,actual-dirWrong*11.9f,30);
        tx.Sent.Clear();Ground(true,5);
        Assert(tx.Sent.Any(p=>p.SessionId==a.SessionId&&p.Msg is ItemRequestMsg ir&&ir.Action==ItemAction.ScrollPresentation&&ir.Details.ScrollOpen),"fixture authoritative offset deck opened");
        Send(a,Frame(2,ca,a,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,seq:10));Assert(Replies(a,3).Length==1,"exact rotated deck page reader");
        Send(b,Frame(4,cb,b,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,seq:11));Assert(Replies(b,5).Length==1,"near 11.9m measured from the saved body-local page");
        Move(b,actual+dirWrong*12.1f,31);
        Send(b,Frame(4,cb,b,ground.ItemId,ground.PrefabIndex,ground.ItemRevision,seq:12));Assert(Replies(b,5).Length==0,"far 12.1m must never see page because of offset body-local error");
        Ground(false,6);
        // Held page is hull-local and must map to the same world point as the saved page.
        item.VesselId=deck.VesselId;item.Placement=ItemPlacementKind.PlayerHand;item.HolderPlayerId=a.PlayerId;
        SendModWireMsg(host,leader.SessionId,new ItemStateMsg{InstanceId=(int)item.ItemId,PrefabIndex=item.PrefabIndex,
            Revision=item.ItemRevision+1,Tick=250,HolderNetId=a.NetId,Frame=CoordFrame.Boat,BoatIndex=deck.BoatIndex,Pos=hull,
            Rot=Quaternion.identity,Sold=true,Amount=1,Health=1,Details=new ItemDetails{HasScroll=true,ScrollOpen=true}});
        Assert(a.PublicHands!=null&&a.PublicHands.Any(x=>x.State.InstanceId==item.ItemId&&x.State.Frame==CoordFrame.Boat),"accepted rotated native hand sample");
        Move(a,actual-dirWrong*3.9f,31);
        Send(a,Frame(2,ca,a,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:13));Assert(Replies(a,3).Length==1,"hand within 3.9m of the converted deck position");
        Move(a,actual+dirWrong*4.1f,32);
        Send(a,Frame(2,ca,a,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:14));Assert(Replies(a,3).Length==0,"hand farther than 4m cannot source private page");
        Move(a,actual,33);Move(b,actual+new Vector3(1,0,0),33);
        Send(a,Frame(2,ca,a,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:15));var activeGrant=Replies(a,3).Single();
        ulong liveToken=BitConverter.ToUInt64(activeGrant,44);uint liveLife=BitConverter.ToUInt32(activeGrant,40);
        Send(b,Frame(4,cb,b,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:15));ulong liveWatch=BitConverter.ToUInt64(Replies(b,5).Single(),44);
        // A reordered same-revision CLOSE is not a new native hand state.
        SendModWireMsg(host,leader.SessionId,new ItemStateMsg{InstanceId=(int)item.ItemId,PrefabIndex=item.PrefabIndex,
            Revision=item.ItemRevision,Tick=249,HolderNetId=a.NetId,Frame=CoordFrame.Boat,BoatIndex=deck.BoatIndex,Pos=hull,
            Rot=Quaternion.identity,Sold=true,Amount=1,Health=1,Details=new ItemDetails{HasScroll=true,ScrollOpen=false}});
        Send(a,Frame(6,ca,a,item.ItemId,item.PrefabIndex,item.ItemRevision,liveLife,liveToken,1,secret));
        Assert(Replies(b,6).Length==1,"stale same-revision close must not revoke canonical open hand");
        // Test timeout with renewed pose and both leases, but no snapshot ACK. No durable or queued view survives.
        long advance=Math.Max(host.ClockMs,Math.Max(a.MirrorPoseAt,b.MirrorPoseAt));bool timedOut=false;
        for(int i=1;i<=5;i++)
        {
            Move(a,actual,33+i);Move(b,actual+new Vector3(1,0,0),33+i);
            Send(a,Frame(7,ca,a,item.ItemId,item.PrefabIndex,item.ItemRevision,liveLife,liveToken));
            Send(b,Frame(7,cb,b,item.ItemId,item.PrefabIndex,item.ItemRevision,liveLife,liveWatch));
            advance+=600;tx.Sent.Clear();host.Tick(advance);
            if(Replies(b,11).Length!=0) { timedOut=true;break; }
        }
        Assert(timedOut,"unacknowledged private snapshot times out despite fresh pose and touch");
        Send(b,Frame(8,cb,b,item.ItemId,item.PrefabIndex,item.ItemRevision,liveLife,liveWatch,1));Assert(Replies(b,6).Length==0,"late ACK cannot revive withdrawn slot");
        // Same physical row/revision after an epoch rollover does not revive old opaque display lease.
        bubble=host.Clusterer.CurrentBubbles[a.Routing.BubbleId];
        byte[] oldCut=Frame(6,ca,a,item.ItemId,item.PrefabIndex,item.ItemRevision,liveLife,liveToken,2,secret);
        bubble.BubbleEpoch++;
        foreach(var p in new[]{a,b,far,old}) if(p.Routing.BubbleId==bubble.BubbleId)p.Routing.BubbleEpoch=bubble.BubbleEpoch;
        Send(a,oldCut);Assert(Replies(b,6).Length==0,"old bubble envelope cannot reach observer");
        ulong newCa=Probe(a,99),newCb=Probe(b,100);Assert(newCa!=ca&&newCb!=cb,"route change issues a new endpoint challenge");
        Move(a,actual,40);Move(b,actual+new Vector3(1,0,0),40);
        Send(b,Frame(4,newCb,b,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:21));Assert(Replies(b,5).Length==0,"route probe cannot resurrect previous reader view");
        // Replacement row with reused ID and revision is a different incarnation.
        Send(a,Frame(2,newCa,a,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:22));
        var replacedGrant=Replies(a,3);Assert(replacedGrant.Length==1,"fresh route can start distinct reader incarnation");
        {
            ulong replaceToken=BitConverter.ToUInt64(replacedGrant[0],44);uint replaceLife=BitConverter.ToUInt32(replacedGrant[0],40);
            Send(b,Frame(4,newCb,b,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:23));Assert(Replies(b,5).Length==1,"fresh route observer");
            host.Database.Items[item.ItemId]=item.Clone();
            Send(a,Frame(6,newCa,a,item.ItemId,item.PrefabIndex,item.ItemRevision,replaceLife,replaceToken,1,secret));
            Assert(Replies(b,6).Length==0&&Replies(b,11).Length==1,"same ID/revision replacement retires exact row lease");
            Send(a,Frame(2,newCa,a,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:24));
            Assert(Replies(a,3).Length==0,"a replacement row cannot claim a reader lease from the old accepted native open sample");
            SendModWireMsg(host,leader.SessionId,new ItemStateMsg{InstanceId=(int)item.ItemId,PrefabIndex=item.PrefabIndex,
                Revision=item.ItemRevision,Tick=255,HolderNetId=a.NetId,Frame=CoordFrame.Boat,BoatIndex=deck.BoatIndex,Pos=hull,
                Rot=Quaternion.identity,Sold=true,Amount=1,Health=1,Details=new ItemDetails{HasScroll=true,ScrollOpen=true}});
            Send(a,Frame(2,newCa,a,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:25));
            Assert(Replies(a,3).Length==1,"fresh accepted native open proves the exact replacement row");
            Send(b,Frame(4,newCb,b,item.ItemId,item.PrefabIndex,item.ItemRevision,seq:26));
            Assert(Replies(b,5).Length==1,"replacement reader can accept a new observer");
        }
        host.OnPeerDisconnected(b.SessionId,"mirror fixture disconnect");
        Send(a,oldCut);Assert(Replies(b,6).Length==0,"closed observer connection cannot receive delayed snapshots");
    }
}
