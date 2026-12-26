using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // At this boundary use actual vendor records and stable database entities, not synthetic bubble labels.
    private static byte[] PetWorld(int ship, int food, int catShip = -1)
    {
        using var buffer = new MemoryStream(); using var w = new BinaryWriter(buffer);
        w.Write((byte)1); w.Write(1234L); w.Write(""); // homes
        w.Write(ship < 0 ? "" : "v1|" + ship + "|1|2|3|0|0|1|Heel"); w.Write(ship < 0 ? "0" : "17"); w.Write((float)food); w.Write(1);
        w.Write(catShip < 0 ? "" : "v1|" + catShip + "|4|5|6|0|0|1"); w.Write(catShip < 0 ? "0" : "23");
        w.Write(0f); w.Write(false); w.Write(false);
        w.Write(0); w.Write(-1); w.Write(0); w.Write(0f); w.Write(1f); w.Flush(); return buffer.ToArray();
    }
    private static string TarpShape(int ship, int x, string colour) =>
        "{\"ship\":" + ship + ",\"corners\":[" + x + ",0,0," + (x+1) + ",0,0," + (x+1) + ",0,1," + x +
        ",0,1],\"turns\":[0,0,0,1,0,0,0,1,0,0,0,1,0,0,0,1],\"wear\":0.5,\"colour\":\"" + colour + "\",\"nailed\":true}";
    private static string TarpWorld(params string[] records) =>
        "{\"cargo\":[],\"otherTarps\":[],\"removedCargo\":[],\"savedHour\":0,\"tarps\":[" + string.Join(",", records) + "],\"version\":1}";
    private static byte[] LegacyBlob(Action<BinaryWriter> write)
    {
        using var buffer = new MemoryStream(); using var w = new BinaryWriter(buffer);
        w.Write(0x534D4331u); write(w); w.Flush(); return buffer.ToArray();
    }

    private static void TestStableCompatRestart(bool pet)
    {
        var db = new WorldDatabase();
        var cfg = new ServerConfig { WorldId = "reversed-crew-fixture" };
        var coords = new[] { Vector3.zero, new Vector3(10000, 0, 0) };
        var players = new ModCompatSenderContext[2];
        var vessels = new VesselRecord[2];
        var features = pet ? ModFeatures.FurstMate : ModFeatures.TentandPlank;
        for (int i = 0; i < 2; ++i)
        {
            var id = Guid.NewGuid(); var crew = Guid.NewGuid(); ushort ship = (ushort)(31+i);
            db.Crews[crew] = new CrewRecord { CrewId = crew };
            db.Players[id] = new PlayerRecord { PlayerId = id, CrewId = crew };
            var v = vessels[i] = new VesselRecord { VesselId = Guid.NewGuid(), OwnerCrewId = crew, BoatIndex = ship, RealPos = coords[i] };
            db.Vessels.Add(v.VesselId, v); db.VesselByBoatIndex[ship] = v.VesselId;
            players[i] = new ModCompatSenderContext { PlayerId = id, NetId = (uint)(10+i), SessionId = (uint)(21+i),
                ModFeatures = features, IsPlaying = true, IsBubbleLeader = true, RealPos = coords[i] };
        }
        var c = new ServerModCompatCoordinator(db,cfg); var wire = new ModApiSmokeTransport();
        void Arrange(BubbleClusterer clusters, params int[] order)
        {
            var inputs = order.Select(i => new ClusterPlayerInput { NetId = players[i].NetId, PlayerId=players[i].PlayerId,
                CrewId=vessels[i].OwnerCrewId, RealPos=coords[i], AboardBoatIndex=vessels[i].BoatIndex }).ToArray();
            var ships = order.Select(i => new ClusterVesselInput { VesselId=vessels[i].VesselId, OwnerCrewId=vessels[i].OwnerCrewId,
                RealPos=coords[i], BoatIndex=vessels[i].BoatIndex }).ToArray();
            var step = clusters.Step(order.Length*1000L, inputs, ships);
            foreach (var i in order)
            {
                var p=players[i]; p.BubbleId=step.PlayerToBubbleId[p.NetId]; p.RealPos=coords[i];
                p.BubbleEpoch=step.Bubbles.Single(b=>b.BubbleId==p.BubbleId).BubbleEpoch;
                vessels[i].AssignedBubbleId=step.BoatToBubbleId[vessels[i].BoatIndex];
            }
            c.OnActiveBubblesChanged(step.Bubbles.Select(b => b.BubbleId).ToArray(),
                step.Bubbles.ToDictionary(b=>b.BubbleId,b=>b.LeaderNetId),wire,order.Select(i=>players[i]).ToArray(),boatRoutes:step.BoatToBubbleId);
        }
        byte[][] dogs = { PetWorld(31,65), PetWorld(32,66) };
        string[] tarps = { TarpWorld(TarpShape(31,1,"sail-A"),TarpShape(-1,15,"shore-A")),
                           TarpWorld(TarpShape(32,2,"sail-B"),TarpShape(-1,10015,"shore-B")) };
        void Check(int i)
        {
            var p=players[i];
            var baseline=c.BuildBaselineMessages(features,p.PlayerId,p.BubbleId).Select(e=>e.Message);
            bool ok;
            if(pet) ok=baseline.OfType<PetStateMsg>().Any(m=>m.Data.SequenceEqual(dogs[i])) &&
                !baseline.OfType<PetStateMsg>().Any(m=>m.Data.SequenceEqual(dogs[1-i]));
            else { string data=string.Join("",baseline.OfType<TarpStateMsg>().Select(m=>m.Payload));
                ok=data.Contains(i==0?"sail-A":"sail-B") && data.Contains(i==0?"shore-A":"shore-B") &&
                    !data.Contains(i==0?"sail-B":"sail-A") && !data.Contains(i==0?"shore-B":"shore-A"); }
            Assert(ok, (pet?"FurstMate":"Tarp")+" after restart must follow the actual vessel/shore, not reassigned bubble "+p.BubbleId);
        }

        var first=new BubbleClusterer(); Arrange(first,0); Arrange(first,0,1);
        uint firstBubble=players[0].BubbleId;
        for(int i=0;i<2;++i)
            Assert(c.HandleModMessage(pet ? (INetMessage)new PetStateMsg { Data=dogs[i] } : new TarpStateMsg { Payload=tarps[i] },
                       players[i],wire,players),"fixture publication");
        Arrange(first); // No connected players is not an instruction to erase persisted state.
        const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Static;
        var pack=(byte[])typeof(CheckpointWriter).GetMethod("SerializeSidecars",flags).Invoke(null,new object[]{db.Sidecars});
        var restored=(Dictionary<string,byte[]>)typeof(CheckpointWriter).GetMethod("DeserializeSidecars",flags).Invoke(null,new object[]{pack,true});
        db.Sidecars.Clear(); foreach(var row in restored) db.Sidecars.Add(row.Key,row.Value);
        c=new ServerModCompatCoordinator(db,cfg); var second=new BubbleClusterer();
        Arrange(second,1); Assert(players[1].BubbleId==firstBubble,"test must reverse real BubbleClusterer allocation"); Check(1);
        Arrange(second,1,0); Check(0); Check(1);
        coords[1]=coords[0]; Arrange(second,0,1);
        Assert(players[0].BubbleId==players[1].BubbleId,"fixture must merge");
        if(pet)
        {
            var mixed=PetWorld(31,99,32);
            Assert(c.HandleModMessage(new PetStateMsg {Data=mixed},players[0],wire,players),"mixed pet aggregate can be relayed live");
        }
        else
        {
            string joined=string.Join("",c.BuildBubbleScopedMessages(features,players[0].BubbleId).Select(e=>e.Message)
                .OfType<TarpStateMsg>().Select(m=>m.Payload));
            Assert(joined.Contains("sail-A") && joined.Contains("sail-B"),"merged scope exposes both vessel tarp sets");
        }
        coords[1]=new Vector3(10000,0,0); c=new ServerModCompatCoordinator(db,cfg); var split=new BubbleClusterer();
        Arrange(split,1); Arrange(split,1,0); Check(0); Check(1);
        if (pet)
        {
            db.VesselByBoatIndex.Remove(31);
            vessels[0].BoatIndex=71; db.VesselByBoatIndex.Add(71,vessels[0].VesselId);
            Arrange(new BubbleClusterer(),1,0);
            var remapped=c.BuildBaselineMessages(features,players[0].PlayerId,players[0].BubbleId)
                .Select(m=>m.Message).OfType<PetStateMsg>().Single();
            Assert(remapped.Data.SequenceEqual(PetWorld(71,65)),
                "a durable vessel GUID must not direct an old pet frame at a reused scene index");
        }
        else
        {
            // The producer names the physical record that was actually untied. A stale copy
            // of B in the vendor's list must neither update nor remove B from A's bubble.
            string bBefore=TarpWorld(TarpShape(32,2,"sail-B"),TarpShape(-1,10015,"shore-B"));
            string drift=TarpShape(31,1,"sail-A").Replace("[1,0,0","[1.01,0,0");
            Assert(c.HandleModMessage(new TarpStateMsg{Payload=TarpSnapshotShape.MarkRemovals(null,TarpWorld(drift,TarpShape(-1,15,"shore-A")))},
                players[0],wire,players),"native floating point drift is not a new tarp");
            var driftResult=c.BuildBubbleScopedMessages(features,players[0].BubbleId).Select(m=>m.Message).OfType<TarpStateMsg>().Single();
            Assert(TarpSnapshotShape.TryRead(driftResult.Payload,out var shapes) && shapes.Rows.Count==2,"no duplicate after anchor drift");
            string after=TarpWorld(TarpShape(31,1,"sail-A"),TarpShape(32,2,"wrong-B"));
            string explicitUntie=TarpSnapshotShape.MarkRemovals(tarps[0],after);
            Assert(c.HandleModMessage(new TarpStateMsg{Payload=explicitUntie},players[0],wire,players),"explicit untie");
            string read=string.Join("",c.BuildBubbleScopedMessages(features,players[0].BubbleId)
                .Select(m=>m.Message).OfType<TarpStateMsg>().Select(m=>m.Payload));
            Assert(read.Contains("sail-A") && !read.Contains("shore-A") && !read.Contains("wrong-B"),"only the proven shore tarp was removed");
            Assert(c.HandleModMessage(new TarpStateMsg{Payload=TarpSnapshotShape.MarkRemovals(bBefore,TarpWorld())},
                players[0],wire,players),"foreign removal cannot erase the remote island"); Check(1);
        }
    }

    private static void TestLegacyCompatQuarantine()
    {
        var db=new WorldDatabase(); var cfg=new ServerConfig();
        byte[] local=PetWorld(31,15); byte[] token=new byte[25]; token[0]=7; Buffer.BlockCopy(Guid.NewGuid().ToByteArray(),0,token,9,16);
        byte[] pets=LegacyBlob(w=> {w.Write(-2);w.Write(1);w.Write(1u);w.Write(local.Length);w.Write(local);
            w.Write(token.Length);w.Write(token);});
        byte[] tarps=LegacyBlob(w=> {w.Write("__TARP_V2__");w.Write(1);w.Write(1u);w.Write(TarpWorld(TarpShape(31,1,"legacy")));});
        db.Sidecars["compat:pet"]=(byte[])pets.Clone(); db.Sidecars["compat:tarps"]=(byte[])tarps.Clone();
        var c=new ServerModCompatCoordinator(db,cfg);
        var msgs=c.BuildBaselineMessages(ModFeatures.TentandPlank|ModFeatures.FurstMate,1).Select(e=>e.Message);
        Assert(!msgs.OfType<TarpStateMsg>().Any() && msgs.OfType<PetStateMsg>().All(m=>m.Data[0]!=1),
            "old BubbleId has no owner and must never be treated as a durable identity");
        Assert(msgs.OfType<PetStateMsg>().Single().Data.SequenceEqual(token),"only explicitly global purchase world may pass");
        var p=new ModCompatSenderContext {NetId=2,SessionId=4,IsPlaying=true,IsBubbleLeader=true,BubbleId=1};
        var fresh=(byte[])token.Clone(); fresh[9]^=1;
        c.HandleModMessage(new PetStateMsg{Data=fresh},p,null,new[]{p});
        c.HandleModMessage(new TarpStateMsg{Payload=TarpWorld()},p,null,new[]{p});
        Assert(db.Sidecars["compat:pet"].SequenceEqual(pets) && db.Sidecars["compat:tarps"].SequenceEqual(tarps),
            "even after new writes both quarantined blobs must remain byte-identical");
    }

    private static void TestScopedProjectionCorrections(int scenario)
    {
        var db=new WorldDatabase(); var cfg=new ServerConfig();
        var wire=new ModApiSmokeTransport(); var c=new ServerModCompatCoordinator(db,cfg);
        var vessels=new[]{new VesselRecord{VesselId=Guid.NewGuid(),BoatIndex=31},
                          new VesselRecord{VesselId=Guid.NewGuid(),BoatIndex=32}};
        foreach(var v in vessels) { db.Vessels.Add(v.VesselId,v); db.VesselByBoatIndex[v.BoatIndex]=v.VesselId; }
        var a=ClimateWriter(1); var b=ClimateWriter(2);
        foreach(var p in new[]{a,b}) { p.ModFeatures=ModFeatures.FurstMate|ModFeatures.TentandPlank; p.BubbleEpoch=7; }
        void Route(uint boatA,uint boatB,uint spectator)
        {
            a.BubbleId=1; b.BubbleId=spectator; b.IsBubbleLeader=spectator!=1;
            var routes=new Dictionary<ushort,uint>{{vessels[0].BoatIndex,boatA},{vessels[1].BoatIndex,boatB}};
            var peers=new[]{a,b};
            var leaders=peers.Where(p=>p.IsBubbleLeader).ToDictionary(p=>p.BubbleId,p=>p.NetId);
            c.OnActiveBubblesChanged(leaders.Keys.ToArray(),leaders,wire,peers,boatRoutes:routes);
        }
        byte[][] Pets(uint scope)=>c.BuildBubbleScopedMessages(ModFeatures.FurstMate,scope).Select(m=>m.Message)
            .OfType<PetStateMsg>().Select(m=>m.Data).ToArray();
        void Publish(ModCompatSenderContext p,int scene)=>Assert(c.HandleModMessage(new PetStateMsg {Data=PetWorld(scene,33)},
            p,wire,new[]{a,b}),"fixture pet publication");
        if(scenario==1)
        {
            Route(1,1,1); Publish(a,31); Publish(a,32);
            Assert(Pets(1).Any(x=>x.SequenceEqual(PetWorld(32,33))),"one live pet moving with its simulator must not become two durable occupants");
            c=new ServerModCompatCoordinator(db,cfg); Route(1,2,2);
            Assert(Pets(1).Length==0 && Pets(2).Single().SequenceEqual(PetWorld(32,33)),
                "after restart the original vessel must not replay a duplicate of the pet that moved");
            c=new ServerModCompatCoordinator(db,cfg); Route(1,2,2);
            Publish(a,31); Publish(b,32); c=new ServerModCompatCoordinator(db,cfg); Route(1,2,2);
            Assert(Pets(1).Length==1 && Pets(2).Length==1,"same runtime generation from different sessions is never a pet identity");
        }
        else if(scenario==2)
        {
            Route(1,2,2); Publish(a,31); Publish(a,-1); Publish(b,32);
            c=new ServerModCompatCoordinator(db,cfg); Route(1,1,1);
            Assert(Pets(1).SingleOrDefault()?.SequenceEqual(PetWorld(32,33))==true,"an empty known vessel must not suppress the only named pet");
        }
        else if(scenario==3)
        {
            Route(1,1,1); Publish(a,31); wire.Sent.Clear(); Route(1,1,2);
            var clears=wire.Sent.Where(p=>p.SessionId==b.SessionId).Select(p=>p.Msg).OfType<PetStateMsg>().ToArray();
            Assert(clears.Length==1 && clears[0].Data[0]==1 && Pets(1).Single().SequenceEqual(PetWorld(31,33)) && Pets(2).Length==0,
                "departing observer gets an empty vendor world, without clearing the previous crew's checkpoint");
            wire.Sent.Clear(); Route(1,1,2);
            Assert(!wire.Sent.Any(p=>p.Msg is PetStateMsg),"clear is edge-triggered");
        }
        else
        {
            Route(1,1,1);
            Assert(c.HandleModMessage(new TarpStateMsg{Payload=TarpWorld(TarpShape(31,1,"1"))},a,wire,new[]{a,b}),"fixture tarp");
            wire.Sent.Clear(); db.VesselByBoatIndex.Remove(31); vessels[0].BoatIndex=71; db.VesselByBoatIndex[71]=vessels[0].VesselId; Route(1,1,1);
            var frame=wire.Sent.Where(p=>p.SessionId==b.SessionId).Select(p=>p.Msg).OfType<TarpStateMsg>().SingleOrDefault();
            Assert(frame!=null && TarpSnapshotShape.TryRead(frame.Payload,out var rows) && rows.Rows.Single().Ship==71,
                "already-connected viewer must receive changed scene address, not just new joins");
            wire.Sent.Clear(); Route(1,1,1); Assert(!wire.Sent.Any(p=>p.Msg is TarpStateMsg),"no steady-state resend");
        }
    }

    private static void TestAmbiguousPetJourney()
    {
        foreach(bool mixedLive in new[]{false,true})
        {
            var db=new WorldDatabase(); var cfg=new ServerConfig();
            var wire=new ModApiSmokeTransport(); var c=new ServerModCompatCoordinator(db,cfg);
            var positions=new[]{Vector3.zero,new Vector3(10000,0,0),new Vector3(0,0,4)};
            var peers=new[]{ClimateWriter(1),ClimateWriter(2),ClimateWriter(3)};
            var boats=Enumerable.Range(0,2).Select(i=>new VesselRecord{VesselId=Guid.NewGuid(),OwnerCrewId=Guid.NewGuid(),BoatIndex=(ushort)(31+i)}).ToArray();
            foreach(var p in peers) p.ModFeatures=ModFeatures.FurstMate;
            foreach(var v in boats) { db.Vessels.Add(v.VesselId,v); db.VesselByBoatIndex[v.BoatIndex]=v.VesselId; }
            var clusterer=new BubbleClusterer(); long t=0;
            void Route()
            {
                var input=peers.Select((p,i)=>new ClusterPlayerInput{NetId=p.NetId,PlayerId=p.PlayerId,RealPos=positions[i],
                    CrewId=i<2?boats[i].OwnerCrewId:Guid.Empty,AboardBoatIndex=i<2?boats[i].BoatIndex:(ushort)0,CannotLead=false}).ToArray();
                var vessels=boats.Select((v,i)=>new ClusterVesselInput{VesselId=v.VesselId,BoatIndex=v.BoatIndex,
                    OwnerCrewId=v.OwnerCrewId,RealPos=positions[i]}).ToArray();
                var step=clusterer.Step(t+=30000,input,vessels);
                for(int i=0;i<peers.Length;i++)
                {
                    var p=peers[i]; p.BubbleId=step.PlayerToBubbleId[p.NetId]; p.RealPos=positions[i];
                    var b=step.Bubbles.Single(b=>b.BubbleId==p.BubbleId); p.IsBubbleLeader=b.LeaderNetId==p.NetId; p.BubbleEpoch=b.BubbleEpoch;
                }
                c.OnActiveBubblesChanged(step.Bubbles.Select(b=>b.BubbleId).ToArray(),
                    step.Bubbles.ToDictionary(b=>b.BubbleId,b=>b.LeaderNetId),wire,peers,boatRoutes:step.BoatToBubbleId);
            }
            byte[][] PetFrames(uint scope)=>c.BuildBubbleScopedMessages(ModFeatures.FurstMate,scope).Select(x=>x.Message)
                .OfType<PetStateMsg>().Select(m=>m.Data).ToArray();
            void Publish(ModCompatSenderContext p,byte[] field)=>
                Assert(c.HandleModMessage(new PetStateMsg {Data=field},p,wire,peers),"fixture live pet");
            Route();
            var observer=peers[2]; var a=peers.Single(p=>p.BubbleId==observer.BubbleId && p.IsBubbleLeader);
            Publish(a,PetWorld(31,11)); Publish(peers[1],PetWorld(32,22));
            Assert(wire.Sent.Any(p=>p.SessionId==observer.SessionId && p.Msg is PetStateMsg m && m.Data.SequenceEqual(PetWorld(31,11))) || a==observer,
                "observer has seen living pet A");
            positions[1]=new Vector3(5,0,0); wire.Sent.Clear(); Route();
            Assert(peers.All(p=>p.BubbleId==observer.BubbleId) && PetFrames(observer.BubbleId).Length==0 &&
                !wire.Sent.Any(p=>p.SessionId==observer.SessionId && p.Msg is PetStateMsg),
                "ambiguity cannot arbitrarily replace the viewer's live pet");
            if(mixedLive) Publish(peers.Single(p=>p.IsBubbleLeader),PetWorld(31,99,32));
            wire.Sent.Clear(); positions[2]=new Vector3(20000,0,0); Route(); Route();
            var clear=wire.Sent.Where(p=>p.SessionId==observer.SessionId).Select(p=>p.Msg).OfType<PetStateMsg>().SingleOrDefault();
            static bool IsClear(byte[] data)
            {
                if(data==null) return false;
                using var r=new BinaryReader(new MemoryStream(data));
                if(r.ReadByte()!=1) return false; r.ReadInt64();
                if(r.ReadString()!="" || r.ReadString()!="" || r.ReadString()!="0") return false;
                r.ReadSingle(); r.ReadInt32();
                if(r.ReadString()!="" || r.ReadString()!="0") return false;
                r.ReadSingle(); r.ReadBoolean(); r.ReadBoolean(); return r.ReadInt32()==0;
            }
            Assert(observer.BubbleId!=peers[0].BubbleId && PetFrames(observer.BubbleId).Length==0 &&
                IsClear(clear?.Data),
                "pet A (or mixed live aggregate) must clear after leaving an ambiguous merged bubble");
            positions[1]=new Vector3(10000,0,0); Route(); Route();
            Assert(PetFrames(peers[0].BubbleId).SingleOrDefault()?.SequenceEqual(PetWorld(31,11))==true &&
                PetFrames(peers[1].BubbleId).SingleOrDefault()?.SequenceEqual(PetWorld(32,22))==true,
                "viewer clearing never deletes either crew's durable record");
        }
    }

    private static void TestClimatePendingCalendarRoundTrip()
    {
        var db=new WorldDatabase{GameDay=21}; var c=new ServerModCompatCoordinator(db,new ServerConfig());
        var writer=ClimateWriter(1); writer.ModFeatures=ClimateStateMsg.LeaseFeature;
        c.SetPrimaryEconomyLeader(writer.NetId);
        ulong lease=0; int day=-1; ClimateStateMsg pending=null; long observed=long.MinValue;
        bool AcceptGrant()=>c.ClimateWriterGrant(writer.NetId,writer.SessionId,writer.ModFeatures).AcceptWriterGrant(ref lease,ref day,ref pending,ref observed);
        Assert(AcceptGrant(),"initial elected writer grant");
        var offer=Weather(21,1,77); offer.LeaseOp=2; offer.WriterLease=lease;
        Assert(c.HandleModMessage(offer,writer,null,new[]{writer}),"accepted day21 field");
        pending=WeatherField(c);
        c.SetPrimaryEconomyLeader(2); c.SetPrimaryEconomyLeader(1);
        Assert(AcceptGrant() && pending!=null,"same-day promotion retains accepted baseline");
        db.GameDay=22; c.OnClimateCalendarChanged(21); Assert(AcceptGrant(),"first calendar transition grant");
        db.GameDay=21; c.OnClimateCalendarChanged(22); Assert(AcceptGrant() && WeatherField(c)==null,"server retires old-day snapshot on rewind");
        Assert(pending==null && day==21,"a 21→22→21 sequence between Unity ticks cannot apply the old day21 sample and silence the writer");
        var fresh=Weather(day,2,88); fresh.LeaseOp=2; fresh.WriterLease=lease;
        Assert(c.HandleModMessage(fresh,writer,null,new[]{writer}) && WeatherField(c).PressureSystems[0].x==88,
            "fresh publication under the final grant is exportable");
        pending=WeatherField(c);
        c.SetPrimaryEconomyLeader(2);
        // This time the retired intermediate day was never observed by the previous writer.
        db.GameDay=22; c.OnClimateCalendarChanged(21); db.GameDay=21; c.OnClimateCalendarChanged(22);
        c.SetPrimaryEconomyLeader(1);
        Assert(AcceptGrant() && pending==null,"revision floor also retires a stale matching-day baseline upon promotion without an intermediate grant");
    }

    private static void TestClimateLateFieldAfterCalendarGrant()
    {
        var db=new WorldDatabase{GameDay=21}; var c=new ServerModCompatCoordinator(db,new ServerConfig());
        var old=ClimateWriter(1); var writer=ClimateWriter(2); writer.ModFeatures=ClimateStateMsg.LeaseFeature;
        c.SetPrimaryEconomyLeader(old.NetId);
        Assert(c.HandleModMessage(Weather(21,40,44),old,null,new[]{old,writer}),"fixture previous field sent on interactive lane");
        // The field was sent to writer, but remains in the network while grants use the market lane.
        var delayed=WeatherField(c);
        ulong lease=0; int day=-1; ClimateStateMsg pending=null; long observed=long.MinValue;
        ClimateStateMsg Grant() => c.ClimateWriterGrant(writer.NetId,writer.SessionId,writer.ModFeatures);
        void ReceiveGrant(ClimateStateMsg g)=>
            Assert(g.AcceptWriterGrant(ref lease,ref day,ref pending,ref observed),"new grant must be accepted");
        c.SetPrimaryEconomyLeader(writer.NetId);
        ReceiveGrant(Grant());
        db.GameDay=22; c.OnClimateCalendarChanged(21); ReceiveGrant(Grant());
        db.GameDay=21; c.OnClimateCalendarChanged(22); var final=Grant(); ReceiveGrant(final);
        Assert(pending==null && delayed.Tick==final.Tick-1 && !delayed.CanReceiveAfter(observed,true,true),
            "delayed old matching-day sample arriving AFTER the market calendar grants must not enter the Unity pending state");
        Assert(delayed.CanReceiveAfter(observed,false,true),"legacy pre-grant server's authenticated pushes remain supported");
        var fresh=Weather(day,1,55); fresh.LeaseOp=2; fresh.WriterLease=lease;
        Assert(c.HandleModMessage(fresh,writer,null,new[]{old,writer}),"final lease accepts new publication");
        var accepted=WeatherField(c);
        Assert(accepted.Tick==final.Tick && accepted.CanReceiveAfter(observed,true,true),"the inclusive floor admits the first fresh accepted revision");
        observed=accepted.Tick;
        Assert(!accepted.CanReceiveAfter(observed,true,true),"duplicate accepted revision is still a replay");
    }

    private static ModCompatSenderContext ClimateWriter(uint id) => new ModCompatSenderContext { NetId=id, SessionId=id+100,
        PlayerId=Guid.NewGuid(), BubbleId=id, BubbleEpoch=1, IsPlaying=true, IsBubbleLeader=true, ModFeatures=ModFeatures.Climate };
    private static ClimateStateMsg Weather(int day,long tick,int marker) => new ClimateStateMsg { Day=day,Tick=tick,
        PressureSystems=new[]{new Vector3(marker,0,0)},Cells=Array.Empty<ClimateCellState>() };
    private static ClimateStateMsg WeatherField(ServerModCompatCoordinator c) =>
        c.BuildBaselineMessages(ModFeatures.Climate).Select(b=>b.Message).OfType<ClimateStateMsg>().SingleOrDefault();
    private static void TestClimateCalendarRevision()
    {
        var db=new WorldDatabase{GameDay=42}; var c=new ServerModCompatCoordinator(db,new ServerConfig()); var writer=ClimateWriter(1);
        c.SetPrimaryEconomyLeader(writer.NetId);
        bool Publish(int day,long tick,int marker)=>c.HandleModMessage(Weather(day,tick,marker),writer,null,new[]{writer});
        Assert(Publish(42,100,11),"current day must publish");
        long rev=WeatherField(c).Tick;
        Assert(!Publish(41,101,12) && !Publish(43,102,13),"neither a newer uptime nor a different day can change the authoritative calendar");
        Assert(!Publish(42,99,14) && !Publish(42,100,15),"a replay from this writer is fenced");
        db.GameDay=41; // legal administrative rewind
        Assert(WeatherField(c)==null && Publish(41,104,16),"rewind follows WorldServer, not monotonic day numbers");
        Assert(WeatherField(c).PressureSystems[0].x==16 && WeatherField(c).Tick>rev && !Publish(42,105,17),
            "late joins get current-day accepted field after rewind, not the abandoned day");
        int old=db.GameDay; db.GameDay=42; c.OnClimateCalendarChanged(old);
        old=db.GameDay; db.GameDay=41; c.OnClimateCalendarChanged(old);
        c=new ServerModCompatCoordinator(db,new ServerConfig()); c.SetPrimaryEconomyLeader(writer.NetId);
        Assert(WeatherField(c)==null && Publish(41,1,18) && WeatherField(c).Tick>rev+1,
            "returning to the same calendar number before a new publication cannot resurrect a retired field, even after restart");
        db.GameDay=42; c=new ServerModCompatCoordinator(db,new ServerConfig()); // mismatched legacy checkpoint
        db.GameDay=41; c.OnClimateCalendarChanged(42);
        Assert(WeatherField(new ServerModCompatCoordinator(db,new ServerConfig()))==null,
            "a stale field observed on load must not resurrect on a later rewind and restart");
    }
    private static void TestClimateWriterFence()
    {
        var db = new WorldDatabase {GameDay=22};
        var c = new ServerModCompatCoordinator(db,new ServerConfig());
        var a=ClimateWriter(1); var b=ClimateWriter(2);
        a.ModFeatures |= ModFeatures.ClimateWriterLease;
        var wire=new ModApiSmokeTransport(); var peers=new[]{a,b};
        ClimateStateMsg Grant(ModCompatSenderContext p) => c.ClimateWriterGrant(p.NetId,p.SessionId,p.ModFeatures);
        bool Submit(ModCompatSenderContext p,int day,long seq,int marker,ulong lease=0)
        {
            var field=Weather(day,seq,marker);
            if (lease!=0) { field.LeaseOp=2; field.WriterLease=lease; }
            return c.HandleModMessage(field,p,wire,peers);
        }
        c.SetPrimaryEconomyLeader(a.NetId);
        ulong first=Grant(a).WriterLease;
        Assert(first!=0 && Grant(b)==null && Submit(a,22,44,1,first),"only the elected upgraded writer has a grant");
        c.SetPrimaryEconomyLeader(b.NetId);
        Assert(Grant(a)==null && Grant(b)==null && !Submit(a,22,99,2,first) && Submit(b,22,140,3),
            "legacy successor can publish a plain field, but never gets a grant");
        c.SetPrimaryEconomyLeader(a.NetId);
        ulong next=Grant(a).WriterLease;
        Assert(next!=0 && next!=first && Grant(a).WriterLease==next && !Submit(a,22,9000,88,first) &&
            !Submit(a,22,9001,89) && Submit(a,22,1,4,next) && !Submit(a,22,1,9,next),
            "delayed unseen A->B->A packet, missing proof and replay each fail; re-elected A can start at 1");
        db.GameDay=21; c.OnClimateCalendarChanged(22);
        ulong rewind=Grant(a).WriterLease;
        Assert(rewind!=next && !Submit(a,21,2,5,next) && !Submit(a,22,2,6,rewind) && Submit(a,21,1,7,rewind),
            "authorized rewind opens a new grant without accepting the previous day or previous proof");
        c.OnClimateCalendarChanged(21); c.SetPrimaryEconomyLeader(a.NetId);
        Assert(Grant(a).WriterLease==rewind && WeatherField(c).PressureSystems[0].x==7 &&
            WeatherField(c).LeaseOp==0 && WeatherField(c).WriterLease==0 &&
            wire.Sent.Select(p=>p.Msg).OfType<ClimateStateMsg>().All(m=>m.LeaseOp==0),
            "same-day refresh does not regrant; both plain viewers and stored baselines see only the server revision");
        c.SetPrimaryEconomyLeader(b.NetId);
        Assert(!Submit(b,21,140,8) && Submit(b,21,141,8),
            "unfenced legacy cannot replay previously accepted uptime on the same physical socket across reelections");
    }
    private static void TestClimateNegotiation(string root)
    {
        const string climateGuid = "com.raddude.climate";
        var wire=new CapturingTransport();
        var cfg=new ServerConfig {WorldId="climate-wire-negotiation",Port=0,RequireScopedAuthorityV1=true,PinFirstClientMods=true};
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),wire,cfg);
        host.Tick(50);
        var active=host; var activeCfg=cfg; var packets=wire;
        WorldClientSession Join(uint sid,int x,bool upgraded)
        {
            ModFeatures expected=upgraded ? ClimateStateMsg.LeaseFeature : ModFeatures.Climate;
            var caps=new[]{new ModCapabilityEntry {Guid=climateGuid,Version="1.5.1",FeatureFlags=(ulong)expected}};
            var key=ScopedBegin(active,activeCfg,packets,sid,new Vector3(x,0,10),extraFeatures:HelloExtClientFeatures.BubbleModProducers,
                reuseIdentity:IdentityCrypto.GenerateIdentity(),capabilities:caps);
            ScopedSceneReady(active,key);
            ScopedSend(active,sid,ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied,ScopedFence(packets,key)));
            var ack=packets.Sent.Where(p=>p.SessionId==sid).Select(p=>p.Msg).OfType<HelloExtAckMsg>().Single(m=>m.Mode==1);
            Assert(active.Sessions.TryGetBySessionId(sid,out var session) && session.Stage==PeerJoinStage.Playing &&
                (session.ModFeatures & ClimateStateMsg.LeaseFeature)==expected &&
                ((ModFeatures)ack.EffectiveModFeatures & ClimateStateMsg.LeaseFeature)==expected,
                "mode 1 negotiates Climate writer proof strictly per peer, independently of first client pin");
            return session;
        }
        var old=Join(71,10,false);
        var upgraded=Join(72,10000,true);
        var view=Weather(host.Database.GameDay,3,111);
        ScopedSend(host,old.SessionId,view);
        Assert(WeatherField(host.ModCompat)?.PressureSystems[0].x==111 &&
            !wire.Sent.Where(p=>p.SessionId==old.SessionId).Select(p=>p.Msg).OfType<ClimateStateMsg>().Any(m=>m.LeaseOp!=0),
            "older current leader publishes unchanged p149 body and never receives a tagged extension");
        host.OnPeerDisconnected(old.SessionId,"fixture mixed succession"); host.Tick(1100);
        var grant=wire.Sent.Where(p=>p.SessionId==upgraded.SessionId && p.Channel==PeerExt.MarketChannel &&
            p.Method==DeliveryMethod.ReliableOrdered).Select(p=>p.Msg).OfType<ClimateStateMsg>().LastOrDefault(m=>m.LeaseOp==1);
        Assert(grant!=null && grant.WriterLease!=0 && grant.Day==host.Database.GameDay,"promoted upgraded session receives a negotiated grant");
        var offer=Weather(grant.Day,1,222); offer.LeaseOp=2; offer.WriterLease=grant.WriterLease;
        ScopedSend(host,upgraded.SessionId,offer);
        var stored=WeatherField(host.ModCompat);
        Assert(stored?.PressureSystems[0].x==222 && stored.LeaseOp==0,"actual packet routing strips proof before persistence/late join");
        Assert(host.ModCompat.GetPinnedCapabilities().Where(e=>e.Guid==climateGuid).All(e=>
            (e.FeatureFlags & (ulong)ModFeatures.ClimateWriterLease)==0),"the optional transport feature is never persisted as a world pin");
        // Legacy server / current client: no bilateral bit means a byte-for-byte ordinary old publication.
        var oldShape=new NetDataWriter(); oldShape.Put(view.Tick); oldShape.Put(view.Day); oldShape.Put((byte)0); oldShape.Put((byte)1);
        oldShape.Put(111f); oldShape.Put(0f); oldShape.Put(0f);
        var current=new NetDataWriter(); view.Serialize(current);
        Assert(current.CopyData().SequenceEqual(oldShape.CopyData()) &&
            Protocol.ReadBody(MsgType.ClimateState,new NetDataReader(oldShape.CopyData())) is ClimateStateMsg decoded &&
            decoded.LeaseOp==0 && decoded.PressureSystems[0].x==111,"p149 plain frame decodes identically in both directions");
        var extended=new NetDataWriter(); grant.Serialize(extended); var corrupt=extended.CopyData(); corrupt[corrupt.Length-13]^=0x40;
        Assert(Protocol.ReadBody(MsgType.ClimateState,new NetDataReader(corrupt))==null,
            "unknown suffix tag must be rejected rather than processed as an old frame");
        Assert(view.CanReceiveAfter(999,false,true) && !view.CanReceiveAfter(999,true,true) &&
            !view.CanReceiveAfter(999,false,false),"old server authenticated reset of writer uptime is supported without relaxing negotiated revisions");
        activeCfg=new ServerConfig {WorldId="climate-upgraded-first",Port=0,RequireScopedAuthorityV1=true,PinFirstClientMods=true};
        packets=new CapturingTransport();
        using var upgradedFirst=new WorldServerHost(Path.Combine(root,activeCfg.WorldId),packets,activeCfg);
        active=upgradedFirst; active.Tick(50); Join(81,10,true); var legacy=Join(82,10000,false);
        Assert(active.ModCompat.GetPinnedCapabilities().Any(e=>e.Guid==climateGuid && e.FeatureFlags==(ulong)ModFeatures.Climate) &&
            !packets.Sent.Where(p=>p.SessionId==legacy.SessionId).Select(p=>p.Msg).OfType<ClimateStateMsg>().Any(m=>m.LeaseOp!=0),
            "upgraded first client never pins writer proof or leaks a tagged packet to an older joining observer");
    }
    private static void TestClimateAuthorityRestart()
    {
        var db=new WorldDatabase{GameDay=15}; var cfg=new ServerConfig(); var active=ClimateWriter(11); var next=ClimateWriter(22);
        var peers=new[]{active,next}; var wire=new ModApiSmokeTransport();
        var c=new ServerModCompatCoordinator(db,cfg); c.SetPrimaryEconomyLeader(active.NetId);
        Assert(c.HandleModMessage(Weather(15,3600000,11),active,wire,peers),"initial snapshot");
        long rev=WeatherField(c).Tick;
        c=new ServerModCompatCoordinator(db,cfg); c.SetPrimaryEconomyLeader(active.NetId);
        Assert(c.HandleModMessage(Weather(15,1000,22),active,wire,peers),"same-day restart must not compare sender uptime with old process");
        long second=WeatherField(c).Tick;
        Assert(second>rev && WeatherField(c).PressureSystems[0].x==22 && !c.HandleModMessage(Weather(15,999,44),active,wire,peers),
            "the persisted revision advances; local sender ordering still holds");
        c.SetPrimaryEconomyLeader(next.NetId);
        Assert(!c.HandleModMessage(Weather(15,1001,33),active,wire,peers) &&
            c.HandleModMessage(Weather(15,1,55),next,wire,peers),"new authority may start lower; former writer cannot publish");
        var published=wire.Sent.Last(p=>p.Msg is ClimateStateMsg).Msg as ClimateStateMsg;
        Assert(WeatherField(c).Tick>second && published.Tick==WeatherField(c).Tick && published.PressureSystems[0].x==55,
            "live and late-join fields use the same persistent revision");
    }
}
