using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using static SailwindCoop.Net.DeckChartWire;

internal static partial class Program
{
    private static void TestDeckChartUdp(string root)
    {
        string dir=Path.Combine(root,"deck-chart-udp");
        var cfg=new ServerConfig {WorldId=Guid.NewGuid().ToString("N"),Port=0,UseRealStarterWorld=false,ShareMods=false};
        var ia=IdentityCrypto.GenerateIdentity(); var ib=IdentityCrypto.GenerateIdentity();
        const uint id=8817;
        void Run(bool restart)
        {
            using var transport=new LiteNetLibWorldTransport(10,10000);
            Assert(transport.Start("127.0.0.1",0,16),"bind");
            using var host=new WorldServerHost(dir,transport,cfg,prelockedCheckpoints:null,standardStandaloneWorlds:true);
            Assert((host.Database.RequiredDurableFeatures & DurableWorldFeatures.DeckCharts) != 0 &&
                host.RequiresScopedAuthorityV1 && !cfg.RequireScopedAuthorityV1,
                "fresh standalone world requires charts and scoped authority without flags");
            var features = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.HandTransfersV1 |
                HelloExtClientFeatures.ExactMoneyOffers | HelloExtClientFeatures.ScopedItemStreamsV1;
            using var a = new TestUdpClient(ia) { PendingCompleteNativeConsumption = true, PendingDeckCharts = true, PendingGameBuild = "1.0.4", PendingCoreFeatures = features };
            using var b = new TestUdpClient(ib) { PendingCompleteNativeConsumption = true, PendingDeckCharts = true, PendingGameBuild = "1.0.4", PendingCoreFeatures = features };
            if (!restart)
            {
                // All other requirements are present; only the new native-effect capability is absent.
                using var obsolete = new TestUdpClient { PendingDeckCharts = true, PendingCompleteNativeConsumption = false,
                    PendingGameBuild = "1.0.4", PendingCoreFeatures = features };
                int playerCount = host.Database.Players.Count;
                ulong before = host.Database.LastOperationId;
                obsolete.Connect(transport.BoundPort, cfg.WorldId, "Earlier client");
                PumpUntilAll(() => obsolete.Peer?.ConnectionState == ConnectionState.Connected, 6000, host, obsolete);
                obsolete.SendHello(cfg.WorldId, "Earlier client", host.Checkpoints.TemplateSha256);
                PumpUntilAll(() => obsolete.WasDisconnected, 6000, host, obsolete);
                Assert(obsolete.LastRejectReason == RejectReason.ModVersionMismatch && obsolete.BootstrapEnds == 0 &&
                    !host.Database.Players.ContainsKey(obsolete.Identity.PlayerId) && host.Database.Players.Count == playerCount &&
                    host.Database.LastOperationId == before,
                    "an earlier same-protocol client must be refused without entering gameplay or changing the world");
            }
            var v = restart ? host.Database.Vessels[host.Database.Items[id].VesselId] :
                host.Database.AddStarterVessel(101, new Vector3(20, 0, 25000));
            if(!restart)foreach(var c in new[]{a,b}) {
                var player=host.Economy.EnsurePlayerCreated(c.Identity.PlayerId,"Sailor","",1000L);
                player.HasCompletedInitialSpawn=true;player.SupportKind=SupportAnchorKind.Vessel;player.SupportVesselId=v.VesselId;player.SupportBoatIndex=v.BoatIndex;player.SupportPos=v.RealPos;
            }
            void Wait(Func<bool> done,string reason) {
                try{PumpUntilAll(done,6000,host,a,b);}catch(Exception e){throw new Exception("Chart UDP: "+reason,e);}
            }
            BubbleControlEnvelopeMsg[] Events(TestUdpClient client, ScopedAuthorityOp op) =>
                client.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Where(e => e.SubType == (ushort)op).ToArray();
            void Join(TestUdpClient client, string name)
            {
                client.Connect(transport.BoundPort, cfg.WorldId, name);
                Wait(() => client.Peer?.ConnectionState == ConnectionState.Connected, name + " connect");
                client.SendHello(cfg.WorldId, name, host.Checkpoints.TemplateSha256);
                Wait(() => client.BootstrapEnds == 1 && Events(client, ScopedAuthorityOp.JoinBegin).Length == 1, name + " bootstrap");
                Assert(client.ReceivedAll.OfType<HelloExtAckMsg>().Any(m => m.Mode == 1 && m.DeckCharts),
                    "chart support must negotiate on the standard scoped join");
                Assert(ScopedAuthorityWire.TryKey(Events(client, ScopedAuthorityOp.JoinBegin).Single(), out var key), "scope key");
                client.Send(new ClientBootstrapReadyMsg { SessionId = key.Session, SceneLoadOk = true, AppliedBaselineTick = key.Tick });
                Wait(() => client.CatchUpBarriers == 3 && Events(client, ScopedAuthorityOp.JoinFence).Length == 1, name + " join fence");
                Assert(ScopedAuthorityWire.TryFence(Events(client, ScopedAuthorityOp.JoinFence).Single(), out var fence) &&
                    key.Equals(fence.Key), "exact signed join key");
                client.Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
                Wait(() => Events(client, ScopedAuthorityOp.LiveGranted).Length != 0, name + " live grant");
            }
            ScopedLease Grant(TestUdpClient client, uint after = 0)
            {
                bool Match(BubbleControlEnvelopeMsg envelope) => ScopedAuthorityWire.TryLease(envelope, out var l) &&
                    l.Boat == v.BoatIndex && l.Transfer > after;
                Wait(() => Events(client, ScopedAuthorityOp.LeasePrepare).Any(Match), "vessel prepare");
                ScopedAuthorityWire.TryLease(Events(client, ScopedAuthorityOp.LeasePrepare).Last(Match), out var lease);
                Wait(() => client.ReceivedAll.OfType<VesselHandoverSnapshotMsg>().Any(lease.MatchesSnapshot), "vessel snapshot");
                client.Send(ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease));
                Wait(() => Events(client, ScopedAuthorityOp.LeaseGranted).Any(e =>
                    ScopedAuthorityWire.TryLease(e, out var current) && current.Equals(lease)), "vessel grant");
                return lease;
            }
            var first = restart ? b : a;
            var second = restart ? a : b;
            Join(first, "First");
            var original = Grant(first);
            Join(second, "Second");
            Wait(() => host.PlayingCount == 2 && a.LeaderNetId != 0 && a.LeaderNetId == b.LeaderNetId, "shared bubble");
            VesselHandoverFreezeMsg[] Freezes() => first.ReceivedAll.OfType<VesselHandoverFreezeMsg>()
                .Where(f => f.HandoverId > original.Transfer && f.BoatIndices.Contains(v.BoatIndex)).ToArray();
            Wait(() => Freezes().Length != 0, "source freeze after roster change");
            var freeze = Freezes().Last();
            var target = freeze.NewLeaderNetId == a.AssignedNetId ? a : b;
            first.Send(new VesselHandoverSnapshotMsg
            {
                HandoverId = freeze.HandoverId, NewEpoch = freeze.NewEpoch, Generation = v.Generation,
                BoatIndex = v.BoatIndex, Tick = 20000, RealPos = v.RealPos, Rot = v.Rot
            });
            var currentLease = Grant(target, original.Transfer);
            var bubble=host.Clusterer.CurrentBubbles.Values.Single(x=>x.SimulatedBoatIndices.Contains(v.BoatIndex));
            var leader=bubble.LeaderNetId==a.AssignedNetId?a:b;var peer=leader==a?b:a;
            var query=new Frame {Op=Kind.Query,World=host.Database.WorldEpoch,Bubble=bubble.BubbleId,Epoch=bubble.BubbleEpoch,Leader=bubble.LeaderNetId,Item=id,Prefab=116};
            void Send(TestUdpClient c,Frame f) => c.Peer.Send(Protocol.WriteShared(f.Pack()),PeerExt.MarketChannel,DeliveryMethod.ReliableOrdered);
            Frame Received(TestUdpClient c,Kind k,ulong rev=0) => c.ReceivedAll.OfType<WorldAdminEnvelopeMsg>()
                .Select(x=>DeckChartWire.Read(x,out var f)?f:null).LastOrDefault(f=>f!=null && f.Op==k && f.Revision==rev);
            if(restart) {
                Send(leader,query);Send(peer,query);
                Wait(()=>Received(leader,Kind.State,3)!=null && Received(peer,Kind.State,3)!=null,"recover canonical empty on new UDP sessions from checkpoint+WAL");
                Assert(Received(peer,Kind.State,3).Marks.Length==0,"empty is committed, not absent");
				// Reuse the two fully admitted canonical UDP clients and their live lease.
				TestSameFrameWaterUdp(host, leader, peer, v);
                return;
            }
            host.Database.Items[id]=new ItemRecord {ItemId=id,PrefabIndex=116,Placement=ItemPlacementKind.VesselDeck,VesselId=v.VesselId};
            Send(peer,query);Wait(()=>Received(peer,Kind.Denied)!=null,"no guest authoring from absence");
            Send(leader,query);Wait(()=>Received(leader,Kind.New)!=null,"exact fresh grant");
            var seed=Received(leader,Kind.New).Copy(Kind.Seed);
            int chunks = 0;
            SendRows(seed, new ChartMark[4096], _ => chunks++);
            Assert(chunks == 32, "4096 marks fit exactly");
            SendRows(seed, new ChartMark[4097], _ => chunks++);
            Assert(chunks == 32, "oversized seeds must never be truncated");
            Send(leader, seed.Copy(Kind.Oversized));
            Wait(() => Received(leader, Kind.Oversized) != null && Received(peer, Kind.Oversized) != null,
                "leader and guest get read-only chart status");
            peer.ReceivedAll.Clear();
            Send(peer, query);
            Wait(() => Received(peer, Kind.Oversized) != null, "late guest gets read-only status");
            Send(leader,seed);
            Wait(()=>Received(peer,Kind.State,1)!=null,"committed empty initialization");
            var edit=Received(peer,Kind.State,1).Copy(Kind.Edit);
            edit.Marks=new[]{new ChartMark{Id=91,Point=true,X=1.5f,Y=-2.6f}};Send(peer,edit);
            Wait(()=>Received(leader,Kind.Edit,1)!=null,"member intent forwarded to current leader");
            var proposal=Received(leader,Kind.Edit,1).Copy(Kind.Propose);
            Send(peer,proposal);
            var stale=proposal.Copy(Kind.Propose);stale.Generation++;Send(leader,stale);
            PumpAllClients(host,new[]{a,b},5);
            Assert(Received(peer,Kind.State,2)==null,"nonleader and stale vessel proposals refused");
			using var third = new TestUdpClient { PendingCompleteNativeConsumption=true, PendingDeckCharts=true,
				PendingGameBuild="1.0.4", PendingCoreFeatures=features };
			var distant=host.Economy.EnsurePlayerCreated(third.Identity.PlayerId,"Third","",1000L);
			distant.HasCompletedInitialSpawn=true;
			distant.SupportKind=SupportAnchorKind.Shore;
			distant.SupportPos=new Vector3(110000,0,80000);
			third.Connect(transport.BoundPort,cfg.WorldId,"Third");
			void WaitThird(Func<bool> done)=>PumpUntilAll(done,6000,host,a,b,third);
			WaitThird(()=>third.Peer?.ConnectionState==ConnectionState.Connected);
			third.SendHello(cfg.WorldId,"Third",host.Checkpoints.TemplateSha256);
			WaitThird(()=>third.BootstrapEnds==1 && Events(third,ScopedAuthorityOp.JoinBegin).Length==1);
			ScopedAuthorityWire.TryKey(Events(third,ScopedAuthorityOp.JoinBegin).Single(),out var key3);
            Send(leader,proposal);
            Wait(()=>Received(peer,Kind.State,2)!=null && Received(leader,Kind.State,2)!=null,"edit durably echoed to both");
            Assert(Received(peer,Kind.State,2).Marks.Single().Y==-2.6f,"mark survived network");
			third.Send(new ClientBootstrapReadyMsg { SessionId=key3.Session, SceneLoadOk=true, AppliedBaselineTick=key3.Tick });
			WaitThird(()=>Events(third,ScopedAuthorityOp.JoinFence).Length!=0 || Events(third,ScopedAuthorityOp.Resnapshot).Length!=0);
			Assert(Events(third,ScopedAuthorityOp.Resnapshot).Length==0 &&
				!third.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().Any(m=>DeckChartWire.Read(m,out _)),
				"edits during bootstrap neither cancel admission nor disclose the document");
			ScopedAuthorityWire.TryFence(Events(third,ScopedAuthorityOp.JoinFence).Single(),out var thirdFence);
			third.Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied,thirdFence));
			WaitThird(()=>Events(third,ScopedAuthorityOp.LiveGranted).Length!=0);
			third.Peer.Disconnect();
			WaitThird(()=>host.PlayingCount==2);
            var item=host.Database.Items[id];item.HolderPlayerId=peer.Identity.PlayerId;item.Placement=ItemPlacementKind.PlayerHand;
            peer.ReceivedAll.Clear();Send(peer,query);Wait(()=>Received(peer,Kind.Denied)!=null,"held not readable");
            Assert(!peer.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().Any(x=>DeckChartWire.Read(x,out var f) && f.Marks.Length!=0),"no held marks");
            item.HolderPlayerId=Guid.Empty;item.Placement=ItemPlacementKind.VesselDeck;item.ParentItemId=78;
            peer.ReceivedAll.Clear();Send(peer,query);Wait(()=>Received(peer,Kind.Denied)!=null,"nested not readable");
            item.ParentItemId=0;item.AccessMode=ItemAccessMode.Personal;
            peer.ReceivedAll.Clear();Send(peer,query);Wait(()=>Received(peer,Kind.Denied)!=null,"private not readable");
            item.AccessMode=ItemAccessMode.Public;
            var cur = new ChartCursorMsg { DeckScope=Received(leader,Kind.State,2),InstanceId=(int)id,PrefabIndex=116,Flags=ChartCursorMsg.Active|ChartCursorMsg.OnPaper,X=.25f,Y=.5f };
            leader.Send(cur); Wait(()=>peer.ReceivedAll.OfType<ChartCursorMsg>().Any(m=>m.ActorNetId==leader.AssignedNetId && m.Y==.5f),"scoped transient cursor");
            peer.ReceivedAll.Clear(); item.AccessMode=ItemAccessMode.Personal;leader.Send(cur);PumpAllClients(host,new[]{a,b},5);
            Assert(!peer.ReceivedAll.OfType<ChartCursorMsg>().Any(),"private cursor refused");item.AccessMode=ItemAccessMode.Public;
            leader.Peer.Disconnect();
            Wait(()=>host.PlayingCount==1 && peer.LeaderNetId==peer.AssignedNetId,"leader handover");
            Grant(peer, currentLease.Transfer);
            peer.ReceivedAll.Clear();query.Bubble=peer.BubbleId;query.Epoch=peer.BubbleEpoch;query.Leader=peer.AssignedNetId;Send(peer,query);
            Wait(()=>Received(peer,Kind.State,2)!=null,"replacement leader receives committed mark before writing");
            var clear=Received(peer,Kind.State,2).Copy(Kind.Propose);clear.Remove=true;Send(peer,clear);
            Wait(()=>Received(peer,Kind.State,3)!=null,"last mark removed");
            Assert(Received(peer,Kind.State,3).Marks.Length==0,"complete empty commit");
            host.SimulateCrashDispose();
        }
        Run(false);Run(true);
        foreach (bool wst8 in new[]{false,true}) {
            var existing=new ServerConfig {WorldId=Guid.NewGuid().ToString("N"),Port=0,DurableCommandWorld=wst8,DurableNativeConsumptionV1=wst8};
            var oldDir=Path.Combine(root,"existing-chart-layout-"+wst8);
            using(var old=new WorldServerHost(oldDir,new NullTransport(),existing)) {
                Assert((old.Database.RequiredDurableFeatures & DurableWorldFeatures.DeckCharts)==0,"embedded / earlier world is unchanged");
            }
            AssertLayoutRefused(() => { using var host = new WorldServerHost(oldDir,new NullTransport(),existing,null,standardStandaloneWorlds:true); });
        }
        var named=new ServerConfig {WorldId="not-a-chart-uuid",Port=0};
        var invalidDir=Path.Combine(root,"chart-named");
        AssertLayoutRefused(() => { using var host = new WorldServerHost(invalidDir,new NullTransport(),named,null,standardStandaloneWorlds:true); });
        Assert(!Directory.Exists(invalidDir), "invalid explicit WorldId must fail before creating world files");
    }
}
