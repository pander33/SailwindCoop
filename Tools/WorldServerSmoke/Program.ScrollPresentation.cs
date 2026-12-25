using System;
using System.IO;
using System.Linq;

using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestHeraldScrollPresentation(string root, bool mixed)
    {
        const int prefab = 24640;
        const ItemAction action = (ItemAction)14; // existing v147 ItemRequest body, only for negotiated peers
        string dir = Path.Combine(root, "scroll-presentation-" + mixed);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, WorldContentCatalog.FileName), @"{""schema"":3,""mods"":[{""guid"":""com.pander33.sailwind.heraldchat.content"",
            ""version"":""1.0.0"",""schema"":1,""configFingerprint"":""418e40f0"",""prefabFingerprint"":""418c2b69"",
            ""products"":[{""kind"":""item"",""key"":""herald-scroll"",""boxPrefab"":24640,""capacity"":1,
            ""category"":""tools"",""starterBelt"":true}],""offers"":[]}]}");
        var catalog = WorldContentCatalog.Read(Path.Combine(dir, WorldContentCatalog.FileName), ItemCatalogService.Default);
        var mod = catalog.Mods.Values.Single().Registration;
        var cfg = new ServerConfig { WorldId="scroll-presentation-" + mixed, Port=0, ShareMods=false, UseRealStarterWorld=true };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(dir,tx,cfg);
        var shore = host.Database.DefaultSpawnPos + new Vector3(.3f, 0, 0);
        // Routing cases exercise the real Mode 0 offer / Mode 1 proof, including a deliberately old observer.
        WorldClientSession Player(uint sid, bool cap)
        {
            uint net=AuthenticateModClient(host,tx,sid,IdentityCrypto.GenerateIdentity(),"Scroll"+sid,new[]{mod},out bool denied,
                extraMode:HelloExtMsg.ModeFlagWorldContent, coreFeatures:HelloExtClientFeatures.BubbleModProducers,
                configureSignedHello:(signed,challenge)=>
                    signed.WorldContentScrollPresentation=cap && challenge.OffersWorldContentScrollPresentation);
            Assert(!denied && host.Sessions.TryGetByNetId(net,out _),"catalog admitted");
            host.Sessions.TryGetByNetId(net,out var s);
            Assert(s.SupportsWorldContentScrollPresentation==cap,"actual negotiated feature matches peer");
            SendModWireMsg(host,sid,new PlayerStateMsg{NetId=net,Frame=CoordFrame.World,Pos=shore,Rot=Quaternion.identity});
            return s;
        }
        var a=Player(131,true); var b=Player(132,true);
        long now=host.ClockMs+6000;
        host.StepClustering(now,true);
        var bubble=host.Clusterer.CurrentBubbles[a.Routing.BubbleId];
        var leader=a.NetId==bubble.LeaderNetId?a:b;
        var actor=leader==a?b:a;
        var item=new ItemRecord{ItemId=host.Database.AllocateItemId(), PrefabIndex=prefab, Amount=1, Health=42,
            Placement=ItemPlacementKind.WorldShore, LocalPos=shore, ItemRevision=11, LifecycleRevision=2};
        host.Database.Items[item.ItemId]=item;
        uint next=10;
        ItemRequestMsg Request(bool open) => new ItemRequestMsg { Action=action, IsInteraction=true, RequestId=next++,
            KnownRevision=item.ItemRevision, InstanceId=(int)item.ItemId, PrefabIndex=prefab, Tick=bubble.BubbleEpoch,
            CrateId=unchecked((int)bubble.BubbleId), Details=new ItemDetails{HasScroll=true, ScrollOpen=open} };
        void Send(WorldClientSession s, ItemRequestMsg msg, byte channel=PeerExt.InteractiveChannel,
            DeliveryMethod method=DeliveryMethod.ReliableOrdered)
        {
            tx.Sent.Clear();
            var w=new NetDataWriter(); msg.Serialize(w);
            host.OnPacketReceived(s.SessionId, channel, method, MsgType.ItemRequest, new ArraySegment<byte>(w.CopyData()));
        }
        ItemRequestMsg[] Bits(WorldClientSession s) => tx.Sent.Where(x=>x.SessionId==s.SessionId &&
            x.Channel==PeerExt.InteractiveChannel && x.Method==DeliveryMethod.ReliableOrdered)
            .Select(x=>x.Msg).OfType<ItemRequestMsg>().Where(x=>x.Action==action && x.InstanceId>0).ToArray();
        void NoRelays() => Assert(!tx.Sent.Any(x=>x.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType==MsgType.ItemRequest),
            "scroll presentation intent/receipt must never be relayed as a peer item/pose command");
        void NoOpen() { NoRelays(); Assert(!tx.Sent.Any(x=>x.Msg is ItemRequestMsg m && m.Action==action && m.Details.ScrollOpen), "cannot open"); }
        var first=Request(true); Send(actor,first);
        var ack=Bits(actor).SingleOrDefault(); var seen=Bits(leader).SingleOrDefault();
        Assert(ack!=null && seen!=null && !ack.IsInteraction && !seen.IsInteraction &&
            ack.RequestId==first.RequestId && seen.RequestId==0 && ack.Tick>0 && seen.Tick==ack.Tick &&
            ack.KnownRevision==11 && seen.KnownRevision==11 && ack.Details.HasScroll && ack.Details.ScrollOpen &&
            ack.Sold && unchecked((uint)ack.CrateId)==bubble.BubbleId && unchecked((uint)ack.CargoIndex)==bubble.BubbleEpoch,
            "server must directly acknowledge the requester and project the same open bit to the leader");
        NoRelays();
        Assert(item.Placement==ItemPlacementKind.WorldShore && item.LocalPos==shore && item.ItemRevision==11 &&
            item.LifecycleRevision==2 && item.Amount==1 && item.Health==42, "presentation never mutates physics, custody or scalars");
        if (mixed)
        {
            tx.Sent.Clear();
            var legacy=Player(133,false);
            var late=Player(134,true);
            now+=1000; host.StepClustering(now,true);
            bubble=host.Clusterer.CurrentBubbles[actor.Routing.BubbleId];
            Assert(Bits(late).Any(x=>x.Details.ScrollOpen && x.KnownRevision==11) && Bits(legacy).Length==0,
                "assignment/join replays an open scroll to new compatible observer only (leader="+bubble.LeaderNetId+
                ", epoch="+bubble.BubbleEpoch+", lateRoute="+late.Routing.BubbleId+"/"+late.Routing.BubbleEpoch+
                ", latePublic="+Bits(late).Length+", oldPublic="+Bits(legacy).Length+")");
            var lateFrames=tx.Sent.Where(x=>x.SessionId==late.SessionId).Select(x=>x.Msg).OfType<ItemRequestMsg>().Where(x=>x.Action==action).ToArray();
            Assert(lateFrames.Length>=2 && lateFrames[0].InstanceId==0 && !lateFrames[0].Details.HasScroll &&
                lateFrames[0].Details.ScrollOpen && lateFrames[0].Tick>0 && lateFrames[0].RequestId==0 &&
                lateFrames[0].KnownRevision==0 && lateFrames[0].CrateId==(int)bubble.BubbleId &&
                lateFrames[0].CargoIndex==(int)bubble.BubbleEpoch && !tx.Sent.Any(p=>p.SessionId==legacy.SessionId && p.Msg is ItemRequestMsg m && m.Action==action),
                "negotiated route status precedes replay; old observer never sees status or an item");
            var close=Request(false); Send(actor,close);
            Assert(Bits(legacy).Length==0,"legacy observer gets no unrecognized action");
            var opened=Request(true); Send(legacy,opened); NoOpen();
            leader.SupportsWorldContentScrollPresentation=false; Send(actor,Request(true)); NoOpen();
            leader.SupportsWorldContentScrollPresentation=true;
            var oldBubble=Request(true); oldBubble.CrateId++; Send(actor,oldBubble); NoOpen();
            var oldEpoch=Request(true); oldEpoch.Tick--; Send(actor,oldEpoch); NoOpen();
            Send(actor,Request(true)); Assert(Bits(actor).Any(x=>x.Details.ScrollOpen),"current route can open");
            var id=bubble.BubbleId;
            tx.Sent.Clear(); host.OnPeerDisconnected(leader.SessionId,"rotate simulator");
            now+=1000; host.StepClustering(now,true);
            bubble=host.Clusterer.CurrentBubbles[actor.Routing.BubbleId];
            Assert(bubble.BubbleId==id && bubble.LeaderNetId!=leader.NetId &&
                Bits(actor).Any(x=>x.Details.ScrollOpen && x.RequestId==0) && Bits(legacy).Length==0,
                "new leader/remaining member receives open bit even when bubble id is unchanged");
            // Leave an actual legacy simulator in charge, then connect a modern reader. Its local-only
            // status must prevent requests on this route. Re-electing the modern reader may restore the bit.
            host.OnPeerDisconnected(actor.SessionId,"legacy takeover"); host.OnPeerDisconnected(late.SessionId,"legacy takeover");
            now+=1000; host.StepClustering(now,true);
            tx.Sent.Clear();
            var modern=Player(135,true); now+=1000; host.StepClustering(now,true);
            bubble=host.Clusterer.CurrentBubbles[modern.Routing.BubbleId];
            Assert(bubble.LeaderNetId==legacy.NetId && Bits(modern).Length==0 &&
                tx.Sent.Any(p=>p.SessionId==modern.SessionId && p.Msg is ItemRequestMsg m && m.Action==action &&
                    m.InstanceId==0 && !m.Details.ScrollOpen && !m.Details.HasScroll) &&
                !tx.Sent.Any(p=>p.SessionId==legacy.SessionId && p.Msg is ItemRequestMsg m && m.Action==action),
                "legacy simulator never receives a new action; modern reader receives local-only status and no open bits");
            Send(modern,Request(false)); Assert(tx.Sent.Count==0,"legacy lease cannot change public state");
            tx.Sent.Clear(); host.OnPeerDisconnected(legacy.SessionId,"eligible simulator resumes"); now+=1000; host.StepClustering(now,true);
            Assert(Bits(modern).Any(x=>x.Details.ScrollOpen && x.RequestId==0),"compatible authority resumes in-session bit");
            return;
        }
        // A later official hydration, not just the join/assignment, restores the open visual
        // after the client had no native item for more than its deferred projection window.
        tx.Sent.Clear(); now+=20000; host.StepClustering(now,true);
        bubble=host.Clusterer.CurrentBubbles[actor.Routing.BubbleId];
        var visual=tx.Sent.Where(x=>x.SessionId==actor.SessionId).Select(x=>x.Msg).ToList();
        int loaded=visual.FindIndex(x=>x is SpawnObjectMsg s && s.InstanceId==(int)item.ItemId && s.IsSnapshot);
        Assert(loaded>=0 && visual.Skip(loaded+1).OfType<ItemRequestMsg>().Any(m=>m.Action==action &&
            m.InstanceId==(int)item.ItemId && m.RequestId==0 && m.Details.ScrollOpen && m.KnownRevision==11),
            "authoritative late hydration of the same scroll is followed by its public bit");
        uint captureBubble=bubble.BubbleId, captureEpoch=bubble.BubbleEpoch;
        actor.Routing.RealPos=shore+new Vector3(205,0,0); // outside 120m hydration radius, still same bubble
        now+=1000; host.StepClustering(now,true); bubble=host.Clusterer.CurrentBubbles[actor.Routing.BubbleId];
        Assert(bubble.BubbleId==captureBubble && bubble.BubbleEpoch==captureEpoch,
            "observer moves out of native hydration range without changing route");
        var closeMsg=Request(false); Send(leader,closeMsg);
        long closedAt=Bits(actor).Single().Tick;
        Assert(!Bits(actor).Single().Details.ScrollOpen && closedAt>ack.Tick && Bits(leader).Single().RequestId==closeMsg.RequestId,
            "leader also uses same server path; second reader can close once");
        Send(actor,first);
        Assert(Bits(actor).Single().RequestId==first.RequestId && !Bits(actor).Single().Details.ScrollOpen &&
            Bits(actor).Single().Tick==closedAt && Bits(leader).Length==0,"duplicate can only acknowledge current closed state");
        var stale=Request(true); stale.KnownRevision--; Send(actor,stale);
        Assert(Bits(actor).Single().KnownRevision==11 && Bits(actor).Single().Tick==closedAt && !Bits(actor).Single().Details.ScrollOpen,
            "stale item revision cannot advance serial");
        // An observer can miss applying Closed to a temporarily absent/retained Unity entry.
        // An exact canonical shore spawn on reacquisition must restore CLOSED as well as OPEN,
        // without relying on a bubble/epoch change clearing that observer's page cache.
        tx.Sent.Clear(); now+=20000; uint reacquireBubble=bubble.BubbleId, reacquireEpoch=bubble.BubbleEpoch;
        actor.Routing.RealPos=shore;
        host.StepClustering(now,true); bubble=host.Clusterer.CurrentBubbles[actor.Routing.BubbleId];
        Assert(bubble.BubbleId==reacquireBubble && bubble.BubbleEpoch==reacquireEpoch,"closed hydration is tested within unchanged route");
        var reentry=tx.Sent.Where(x=>x.SessionId==actor.SessionId).Select(x=>x.Msg).ToList();
        int reloaded=reentry.FindIndex(x=>x is SpawnObjectMsg s && s.InstanceId==(int)item.ItemId && s.IsSnapshot);
        Assert(reloaded>=0 && reentry.Skip(reloaded+1).OfType<ItemRequestMsg>().Any(m=>m.Action==action &&
            m.InstanceId==(int)item.ItemId && m.RequestId==0 && !m.Details.ScrollOpen && m.KnownRevision==11 &&
            m.Tick>closedAt && m.Tick>ack.Tick && m.CrateId==(int)reacquireBubble && m.CargoIndex==(int)reacquireEpoch),
            "authoritative reacquisition must replay current CLOSED with fresh serial instead of retaining a previous OPEN");
        var invalid=Request(true); invalid.PrefabIndex--; Send(actor,invalid); NoOpen();
        invalid=Request(true); invalid.InstanceId++; Send(actor,invalid); NoOpen();
        invalid=Request(true); invalid.Details.HasScroll=false; Send(actor,invalid); NoOpen();
        invalid=Request(true); invalid.IsInteraction=false; Send(leader,invalid); NoOpen();
        invalid=Request(true); invalid.Details.Hammock="not scroll data"; Send(leader,invalid); NoOpen();
        var nested=new NetDataWriter(); nested.Put(leader.NetId); nested.Put((byte)MsgType.ItemRequest); invalid.Serialize(nested);
        tx.Sent.Clear(); long rejected=host.RejectedByDirectionGateCount;
        SendModWireMsg(host,leader.SessionId,new BubbleControlEnvelopeMsg{SubType=WorldServerHost.BubbleRelayExcludeSenderSubType,Payload=nested.CopyData()});
        Assert(tx.Sent.Count==0 && host.RejectedByDirectionGateCount>rejected,"exclude-sender envelope cannot smuggle extension or a fake server response");
        Send(actor,Request(true),PeerExt.BulkStateChannel); NoOpen();
        Send(actor,Request(true),method:DeliveryMethod.Unreliable); NoOpen();
        // The authorized client checks pointer/range in its own current Unity physics frame. Its
        // reliable click can arrive before an unreliable pose sample catches the actor up.
        actor.Routing.RealPos=shore+new Vector3(20,0,0);
        var delayed=Request(true); delayed.Pos=shore+new Vector3(99,0,0); Send(actor,delayed);
        Assert(Bits(actor).Single().Details.ScrollOpen && Bits(leader).Single().Details.ScrollOpen,
            "trusted desk click in the same scope must not race a delayed unreliable player pose");
        var rapid=Request(false); Send(actor,rapid);
        Assert(!Bits(actor).Single().Details.ScrollOpen && !Bits(leader).Single().Details.ScrollOpen,
            "a rapid next click can close before the unreliable player pose arrives");
        Send(actor,delayed);
        Assert(!Bits(actor).Single().Details.ScrollOpen && Bits(leader).Length==0, "delayed duplicate cannot undo second click");
        actor.Routing.RealPos=shore;
        // Client trust does not grant authority over an unrelated bubble, even with exact revision/prefab.
        item.LocalPos=shore+new Vector3(9000,0,0); Send(actor,Request(true)); NoOpen(); item.LocalPos=shore;
        item.Nailed=true; Send(actor,Request(true)); NoOpen(); item.Nailed=false;
        item.ParentItemId=10; Send(actor,Request(true)); NoOpen(); item.ParentItemId=0;
        item.SceneKey="inv:100"; Send(actor,Request(true)); NoOpen(); item.SceneKey="";
        item.Placement=ItemPlacementKind.Fixture; Send(actor,Request(true)); NoOpen(); item.Placement=ItemPlacementKind.WorldShore;
        var native=new ItemRecord{ItemId=host.Database.AllocateItemId(), PrefabIndex=91, ItemRevision=11, LocalPos=shore};
        host.Database.Items[native.ItemId]=native;
        var ordinary=Request(true); ordinary.InstanceId=(int)native.ItemId; ordinary.PrefabIndex=native.PrefabIndex;
        Send(actor,ordinary); NoOpen();
        var held=Request(true); Send(actor,held);
        Assert(Bits(actor).Single().Details.ScrollOpen,"setup reopens");
        void State(uint holder,uint rev)
        {
            SendModWireMsg(host,leader.SessionId,new ItemStateMsg{InstanceId=(int)item.ItemId,PrefabIndex=prefab,
                Revision=rev,Tick=110+rev,HolderNetId=holder,Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,Pos=shore,
                Rot=Quaternion.identity,Sold=true,Amount=1,Health=42,Details=new ItemDetails{HasScroll=true,ScrollOpen=true}});
        }
        State(actor.NetId,12); Assert(item.Placement==ItemPlacementKind.PlayerHand,"authoritative pickup");
        Send(actor,Request(true)); NoOpen();
        State(0,13); Assert(item.Placement==ItemPlacementKind.WorldShore,"authoritative release");
        Send(actor,held);
        Assert(Bits(actor).Single().KnownRevision==13 && !Bits(actor).Single().Details.ScrollOpen,
            "pickup/release clears public ground lease; stale free serial cannot resurrect it");

        // Deck reach remains local; the authoritative vessel scope does not use a stale
        // sailor pose or the supplied request's body/hull coordinates.
        var deck=new VesselRecord{VesselId=Guid.NewGuid(),BoatIndex=1554,PrefabIndex=10,AssignedBubbleId=bubble.BubbleId,
            SimState=VesselSimState.Simulated,RealPos=shore+new Vector3(150,0,-300),Rot=new Quaternion(0,.7071068f,0,.7071068f)};
        host.Database.Vessels[deck.VesselId]=deck; bubble.SimulatedBoatIndices.Add(deck.BoatIndex);
        var hull=new Vector3(7,.5f,-3); WorldPortCatalog.ConvertHullLocalToBodyLocal(deck.PrefabIndex,hull,Quaternion.identity,
            out var body,out var bodyRotation);
        var player=host.Database.Players[actor.PlayerId];
        actor.AboardBoatIndex=deck.BoatIndex; player.SupportKind=SupportAnchorKind.Vessel;
        player.SupportVesselId=deck.VesselId; player.SupportPos=hull;
        item.VesselId=deck.VesselId; item.LocalPos=body; item.LocalRot=bodyRotation; item.Placement=ItemPlacementKind.VesselDeck;
        item.ItemRevision=14; var actual=Request(true); actual.Amount=250; actual.Health=-19; actual.Pos=new Vector3(900,40,-999);
        Send(actor,actual); var deckOpen=Bits(actor).Single();
        Assert(deckOpen.Details.ScrollOpen && deckOpen.KnownRevision==14 && item.LocalPos==body && item.Amount==1 && item.Health==42,
            "moving vessel ignores all supplied pose, amount and health fields");
        player.SupportPos=hull+new Vector3(10,0,0); Send(actor,Request(false));
        Assert(!Bits(actor).Single().Details.ScrollOpen && Bits(actor).Single().Tick>deckOpen.Tick && Bits(leader).Length==1,
            "same-scope deck click does not wait for the next unreliable local support pose");
        deck.AssignedBubbleId++; Send(actor,Request(true)); NoOpen(); deck.AssignedBubbleId--;
        Send(actor,Request(true)); var previousOpen=Bits(actor).Single();
        Assert(previousOpen.Details.ScrollOpen,"setup reopens on exact vessel scope");
        player.SupportPos=hull; item.LifecycleRevision++;
        var obsolete=Request(true); obsolete.KnownRevision--; Send(actor,obsolete);
        var closed=Bits(actor).Single(); var closedAtLeader=Bits(leader).SingleOrDefault();
        Assert(!closed.Details.ScrollOpen && closed.Tick>previousOpen.Tick && closed.RequestId==obsolete.RequestId &&
            closedAtLeader!=null && closedAtLeader.Tick==closed.Tick && !closedAtLeader.Details.ScrollOpen &&
            closedAtLeader.RequestId==0 && closed.KnownRevision==item.ItemRevision &&
            closedAtLeader.KnownRevision==item.ItemRevision,
            "incarnation rollover must publish a NEWER closed serial to everyone; an old open cannot survive stale intent");
        Send(actor,obsolete);
        Assert(!Bits(actor).Single().Details.ScrollOpen && Bits(actor).Single().Tick==closed.Tick && Bits(leader).Length==0,
            "duplicate rejected old intent cannot advance the invalidation or broadcast again");
        var nextOpen=Request(true); Send(actor,nextOpen);
        Assert(Bits(actor).Single().Details.ScrollOpen && Bits(actor).Single().Tick>closed.Tick &&
            Bits(actor).Single().RequestId==nextOpen.RequestId && Bits(leader).Single().Details.ScrollOpen,
            "the new incarnation can open through a fresh canonical intent");
    }
}
