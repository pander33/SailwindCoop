using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static ServerConfig FishingConfig(string root, string name)
    {
        string path = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        File.WriteAllText(Path.Combine(path, ItemCatalogService.OverrideFileName),
            @"{""items"":[{""prefabIndex"":800,""name"":""Crate""},{""prefabIndex"":802,""name"":""Nails""},
              {""prefabIndex"":803,""name"":""Hook A""},{""prefabIndex"":804,""name"":""Hook B""},{""prefabIndex"":805,""name"":""Hook C""}]}");
        return NativeConsumeConfig(name);
    }

    private static void TestSwapLureWal(string tempRoot)
    {
        var cfg = FishingConfig(tempRoot, "swap-lure-wal");
        var world = Path.Combine(tempRoot, cfg.WorldId);
        var actor = Guid.NewGuid();
        const uint rod = 15000, incoming = 15001, next = 15002;
        SwapLureWire.Request first, second;
        uint returned;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            host.Database.GetOrCreatePlayer(actor, "Sailor", "");
            host.Database.Items[rod] = new ItemRecord { ItemId = rod, PrefabIndex = 95, IsSold = true,
                Health = 0, Placement = ItemPlacementKind.WorldShore, OwnerPlayerId = actor, AccessMode = ItemAccessMode.Personal };
            host.Database.Items[incoming] = HeldConsume(incoming, 803, actor, 2, 0.65f);
            host.Database.Items[next] = HeldConsume(next, 804, actor, 3, 0.35f);
            host.Database.NextItemId = next + 1;
            Assert(host.WriteEmbeddedCheckpoint() != null, "save predecessor");
            var wal = new SwapLureWal(host.WalTx, host.Checkpoints.FenceOptionalFeature);
            first = new SwapLureWire.Request(Guid.NewGuid(), host.Database.WorldEpoch, rod, 1, incoming, 1, 0);
            var rejected = wal.Commit(actor, first, 10, _ => false);
            Assert(!rejected.Applied && host.Database.Items[incoming].Placement == ItemPlacementKind.PlayerHand, "authority refusal changes nothing");
            first = new SwapLureWire.Request(Guid.NewGuid(), host.Database.WorldEpoch, rod, 1, incoming, 1, 0);
            var install = wal.Commit(actor, first, 11, _ => true);
            Assert(install.Applied && install.Projection.LurePrefab == 803 && install.Projection.Amount == 2 && install.Projection.Health == .65f && install.Returned == 0, "first install consumes and preserves exact slot properties");
            Assert(host.Database.Items[incoming].Placement == ItemPlacementKind.Tombstone, "incoming consumed once");
            second = new SwapLureWire.Request(Guid.NewGuid(), host.Database.WorldEpoch, rod, 2, next, 1, 1);
            var swap = wal.Commit(actor, second, 12, _ => true);
            returned = swap.Returned;
            Assert(swap.Applied && returned != 0 && host.Database.Items[returned].Health == .65f && host.Database.Items[returned].Amount == 2 && swap.Projection.LurePrefab == 804, "second install returns exact first lure");
            Assert(wal.Commit(actor, second, 13, _ => false).Returned == returned, "lost response retry recalls same receipt without authority or extra allocation");
            Assert(!wal.Commit(actor, new SwapLureWire.Request(Guid.NewGuid(), host.Database.WorldEpoch, rod, 2, next, 1, 1), 14, _ => true).Applied, "rapid stale swap rejected");
            Assert(!wal.Commit(actor, new SwapLureWire.Request(Guid.NewGuid(), host.Database.WorldEpoch, rod, 3, returned, 1, 2), 15, _ => false).Applied, "rod lost or authority changed rejects");
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var wal = new SwapLureWal(host.WalTx, host.Checkpoints.FenceOptionalFeature);
            Assert(host.ReplayedWalRecords == 5, "all five accepted decisions must be replayed from WAL, not checkpoint");
            Assert(wal.GetProjection(rod).LurePrefab == 804 && host.Database.Items[returned].Health == .65f && host.Database.Items[returned].Amount == 2, "cold replay restores both items and slot");
            Assert(wal.Commit(actor, second, 16, _ => false).Returned == returned, "cold retry returns same receipt");
        }
    }
    private static void TestSwapLureWireRoute(string tempRoot)
    {
        var cfg = FishingConfig(tempRoot, "swap-lure-route");
        var mod = MakeModRec(SwapLureWire.ModGuid, ModRequirementPolicy.ClientOptional, SwapLureWire.Schema, 0x21D1A590u, "1.7.2");
        mod.Flags |= SwapLureWire.Flag;
        var caps = new[] {new ModCapabilityEntry { Guid="com.raddude.betterfishing", Version="1.7.2", FeatureFlags=(ulong)ModFeatures.BetterFishing }};
        var a = IdentityCrypto.GenerateIdentity(); var b = IdentityCrypto.GenerateIdentity();
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot,cfg.WorldId), transport, cfg);
        Assert(host.ModCompat.SwapLureNativeReady, "product route enabled for live acceptance");
        var position = EconomyEngine.MerchantAnchor(0);
        var vessel=host.Database.AddStarterVessel(10,position);
        var owner=host.Database.GetOrCreatePlayer(a.PlayerId,"A","");
        var guest=host.Database.GetOrCreatePlayer(b.PlayerId,"B","");
        owner.SupportPos=guest.SupportPos=position;
        void OfferFishing(HelloExtMsg hello, HelloExtAckMsg _) => hello.ClientPrefabGroups = new[] {
            new ClientPrefabGroup { OwnerGuid = caps[0].Guid, PrefabIndices = new ushort[] { 800, 802, 803, 804, 805 } } };
        uint na=AuthenticateModClient(host,transport,70,a,"A",new[]{mod},out bool denied,capabilities:caps,gameVersion:"1.0.4",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1,configureSignedHello:OfferFishing);
        Assert(!denied,"qualified adapter joins");
        uint nb=AuthenticateModClient(host,transport,71,b,"B",new[]{mod},out denied,capabilities:caps,gameVersion:"1.0.4",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1,configureSignedHello:OfferFishing);
        Assert(!denied,"qualified observer joins");
        SendModWireMsg(host,70,new PlayerStateMsg{NetId=na,Frame=CoordFrame.World,Pos=position,Rot=Quaternion.identity});
        SendModWireMsg(host,71,new PlayerStateMsg{NetId=nb,Frame=CoordFrame.World,Pos=position,Rot=Quaternion.identity});
        host.Tick(host.ClockMs+500L);
        const uint rod=16000,source=16001;
        host.Database.Items[rod]=new ItemRecord{ItemId=rod,PrefabIndex=95,IsSold=true,Health=0,Placement=ItemPlacementKind.WorldShore,
            LocalPos=position,OwnerPlayerId=a.PlayerId,AccessMode=ItemAccessMode.Personal};
        host.Database.Items[source]=HeldConsume(source,803,a.PlayerId,1,.8f);
        host.Database.NextItemId=source+1;
        var q=new SwapLureWire.Request(Guid.NewGuid(),host.Database.WorldEpoch,rod,1,source,1,0);
        ModPacketReliableMsg Packet(uint sid,ushort op,byte[] payload,ModRoutingTarget target=ModRoutingTarget.ToWorldServer)
        {
            var session=host.SessionsByNetIdInternal.Values.Single(x=>x.SessionId==sid);
            return new ModPacketReliableMsg{ModId=SwapLureWire.ModId,MessageId=op,RoutingTarget=target,PeerNetId=session.NetId,
                BubbleEpoch=session.Routing.BubbleEpoch,Payload=SwapLureWire.WrapIngress(session.Routing.BubbleId,session.Routing.BubbleEpoch,payload)};
        }
        bool Body(ModPacketReliableMsg packet,uint netId,out byte[] body)
        {
            body=null;if(packet==null||packet.Payload==null||packet.Payload.Length<8)return false;
            var session=host.SessionsByNetIdInternal[netId];
            return packet.BubbleEpoch==session.Routing.BubbleEpoch&&SwapLureWire.TryUnwrapIngress(packet.Payload,session.Routing.BubbleId,session.Routing.BubbleEpoch,packet.Payload.Length-8,out body);
        }
        void Send(uint sid,ushort op,byte[] payload,ModRoutingTarget target=ModRoutingTarget.ToWorldServer)=>SendModWireMsg(host,sid,Packet(sid,op,payload,target));
        void RawSend(uint sid,ModPacketReliableMsg packet,byte channel,DeliveryMethod method)
        {
            var writer=new LiteNetLib.Utils.NetDataWriter();packet.Serialize(writer);
            host.OnPacketReceived(sid,channel,method,packet.Type,new ArraySegment<byte>(writer.CopyData()));
        }
        var c=IdentityCrypto.GenerateIdentity();var legacy=host.Database.GetOrCreatePlayer(c.PlayerId,"Legacy","");legacy.SupportPos=position;
        uint nc=AuthenticateModClient(host,transport,72,c,"Legacy",Array.Empty<ModRegistrationRecord>(),out denied,capabilities:caps,gameVersion:"1.0.4",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1,configureSignedHello:OfferFishing);
        Assert(!denied,"old v144 client can join before canonical slot exists");
        SendModWireMsg(host,72,new PlayerStateMsg{NetId=nc,Frame=CoordFrame.World,Pos=position,Rot=Quaternion.identity});host.Tick(host.ClockMs+500L);
        Send(70,SwapLureWire.RequestId,q.Encode());
        Assert(host.Database.Items[source].Placement==ItemPlacementKind.PlayerHand,"already-admitted old peer prevents first promotion");
        host.OnPeerDisconnected(72,"legacy leaves");host.Tick(host.ClockMs+500L);
        q=new SwapLureWire.Request(Guid.NewGuid(),host.Database.WorldEpoch,rod,1,source,1,0);
        transport.Sent.Clear();
        var invalid=Packet(70,SwapLureWire.RequestId,q.Encode()); invalid.PeerNetId=nb;
        RawSend(70,invalid,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered);
        invalid=Packet(70,SwapLureWire.RequestId,q.Encode());invalid.BubbleEpoch++;
        RawSend(70,invalid,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered);
        invalid=Packet(70,SwapLureWire.RequestId,q.Encode());invalid.Flags=0;
        RawSend(70,invalid,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered);
        invalid=Packet(70,SwapLureWire.RequestId,q.Encode());
        RawSend(70,invalid,PeerExt.MarketChannel,DeliveryMethod.ReliableOrdered);
        Assert(host.Database.Items[source].Placement==ItemPlacementKind.PlayerHand&&!transport.Sent.Any(s=>s.Msg is ModPacketReliableMsg m&&m.ModId==SwapLureWire.ModId),"forged actor, stale bubble, flags and wrong ordered lane are rejected before writer");
        transport.Sent.Clear();
        Send(71,SwapLureWire.ProjectionId,new byte[36],ModRoutingTarget.ToSpecificPlayer);
        Assert(!transport.Sent.Any(s=>s.Msg is ModPacketReliableMsg m&&m.ModId==SwapLureWire.ModId),"client cannot forge projection");
        Send(70,SwapLureWire.RequestId,q.Encode());
        var receipt=transport.Sent.Where(s=>s.SessionId==70).Select(s=>s.Msg).OfType<ModPacketReliableMsg>().FirstOrDefault(m=>m.MessageId==SwapLureWire.ResponseId);
        Assert(Body(receipt,na,out var receiptBody)&&SwapLureWire.TryRead(receiptBody,out SwapLureWire.Reply answer)&&answer.Applied,"actual server route writes receipt");
        Assert(transport.Sent.Any(s=>s.SessionId==71&&s.Msg is ModPacketReliableMsg m&&m.MessageId==SwapLureWire.ProjectionId),"observer receives absolute slot");
        var bubble=host.Clusterer.CurrentBubbles.Values.Single(x=>x.MemberNetIds.Contains(na));
        uint leaderSid=host.SessionsByNetIdInternal[bubble.LeaderNetId].SessionId;
        uint nonLeaderSid=leaderSid==70u?71u:70u;
        float amount=host.Database.Items[rod].Amount, health=0;
        host.PreserveSwapLureScalars(host.Database.Items[rod],bubble,3,ref amount,ref health);
        Assert(health==1,"stale higher-revision ordinary pose before swap ack cannot consume new lure");
        Send(nonLeaderSid,SwapLureWire.ProjectionAckId,SwapLureWire.EncodeProjectionAck(rod,1,2));
        health=0;host.PreserveSwapLureScalars(host.Database.Items[rod],bubble,3,ref amount,ref health);
        Assert(health==1,"nonleader cannot release scalar fence");
        Send(leaderSid,SwapLureWire.ProjectionAckId,SwapLureWire.EncodeProjectionAck(rod,1,2));
        health=0;host.PreserveSwapLureScalars(host.Database.Items[rod],bubble,2,ref amount,ref health);
        Assert(health==1,"pre-ack observed revision remains fenced after ack");
        health=.8f;host.PreserveSwapLureScalars(host.Database.Items[rod],bubble,3,ref amount,ref health);
        Assert(health==.8f,"new ordinary rod wear is permitted after exact authority ack");
        var newCut=new ActiveBubble{BubbleId=bubble.BubbleId,BubbleEpoch=bubble.BubbleEpoch+1,LeaderNetId=bubble.LeaderNetId};
        health=0;host.PreserveSwapLureScalars(host.Database.Items[rod],newCut,4,ref amount,ref health);
        Assert(health==1,"handover/new scope rearms canonical scalar fence");
        transport.Sent.Clear(); Send(70,SwapLureWire.RequestId,q.Encode());
        Assert(transport.Sent.Any(s=>s.SessionId==70&&s.Msg is ModPacketReliableMsg m&&m.MessageId==SwapLureWire.ResponseId)&&
            !transport.Sent.Any(s=>s.SessionId==71&&s.Msg is ModPacketReliableMsg m&&m.ModId==SwapLureWire.ModId),"retry sends only private receipt");
        transport.Sent.Clear();Send(71,SwapLureWire.QueryId,BitConverter.GetBytes(rod));
        Assert(transport.Sent.Any(s=>s.SessionId==71&&s.Msg is ModPacketReliableMsg m&&m.MessageId==SwapLureWire.ProjectionId&&
            Body(m,nb,out var projectionBody)&&SwapLureWire.TryRead(projectionBody,out SwapLureWire.Projection p)&&p.SlotRevision==1&&p.LurePrefab==803&&p.Health==.8f),"baseline query reads current durable slot");
        host.Database.Items[source+1]=HeldConsume(source+1,804,a.PlayerId,1,.4f);host.Database.NextItemId=source+2;
        var secondRequest=new SwapLureWire.Request(Guid.NewGuid(),host.Database.WorldEpoch,rod,2,source+1,1,1);
        transport.Sent.Clear();Send(70,SwapLureWire.RequestId,secondRequest.Encode());
        var privateGrant=transport.Sent.Where(s=>s.SessionId==70).Select(s=>s.Msg).OfType<SpawnObjectMsg>().Single(m=>m.PrefabIndex==803&&m.HolderNetId==na);
        var publicGrant=transport.Sent.Where(s=>s.SessionId==71).Select(s=>s.Msg).OfType<SpawnObjectMsg>().Single(m=>m.InstanceId==privateGrant.InstanceId);
        Assert(privateGrant.IsBaselineItem&&privateGrant.AuthorRequester==na&&PublicHandSnapshot.IsSnapshot(publicGrant)&&!publicGrant.IsBaselineItem,
            "return owner sees private hand grant; observer sees one public held identity, never a loose baseline copy");
        transport.Sent.Clear();Send(70,SwapLureWire.StatusId,q.Encode());
        var historical=transport.Sent.Where(s=>s.SessionId==70).Select(s=>s.Msg).OfType<ModPacketReliableMsg>().Single(m=>m.MessageId==SwapLureWire.ResponseId);
        var fresh=transport.Sent.Where(s=>s.SessionId==70).Select(s=>s.Msg).OfType<ModPacketReliableMsg>().Single(m=>m.MessageId==SwapLureWire.ProjectionId);
        Assert(Body(historical,na,out var historicalBody)&&SwapLureWire.TryRead(historicalBody,out SwapLureWire.Reply oldOutcome)&&oldOutcome.Projection.SlotRevision==1&&
            Body(fresh,na,out var freshBody)&&SwapLureWire.TryRead(freshBody,out SwapLureWire.Projection freshSlot)&&freshSlot.SlotRevision==2&&freshSlot.LurePrefab==804,
            "historical receipt remains immutable while scope publishes only current canonical slot projection");
        var returnedRow=host.Database.Items[(uint)privateGrant.InstanceId];returnedRow.Placement=ItemPlacementKind.WorldShore;returnedRow.HolderPlayerId=Guid.Empty;returnedRow.ItemRevision++;
        transport.Sent.Clear();Send(70,SwapLureWire.RequestId,secondRequest.Encode());
        var late=transport.Sent.Where(s=>s.SessionId==70).Select(s=>s.Msg).OfType<ModPacketReliableMsg>().Single(m=>m.MessageId==SwapLureWire.ResponseId);
        Assert(Body(late,na,out var lateBody)&&SwapLureWire.TryRead(lateBody,out SwapLureWire.Reply lateReply)&&lateReply.Applied&&lateReply.Returned==(uint)privateGrant.InstanceId&&!lateReply.GrantAvailable&&
            !transport.Sent.Any(s=>s.Msg is SpawnObjectMsg m&&m.InstanceId==privateGrant.InstanceId),"retained receipt terminates wait when current grant has left actor hand; never respawn it");
        AuthenticateModClient(host,transport,72,c,"Legacy",Array.Empty<ModRegistrationRecord>(),out denied,capabilities:caps,gameVersion:"1.0.4",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1,configureSignedHello:OfferFishing);
        Assert(denied,"old client is refused only after an authoritative lure slot exists");
        host.Database.Items[source+5]=HeldConsume(source+5,804,a.PlayerId,1,.4f);host.Database.NextItemId=source+6;
        var abandoned=new SwapLureWire.Request(Guid.NewGuid(),host.Database.WorldEpoch,rod,3,source+5,1,2);
        transport.Sent.Clear();Send(70,SwapLureWire.StatusId,abandoned.Encode());Send(70,SwapLureWire.RequestId,abandoned.Encode());
        Assert(host.Database.Items[source+5].Placement==ItemPlacementKind.PlayerHand&&host.Database.Items[rod].ItemRevision==3,"status-only old operation cannot execute later in a new route");
        // Unlike a pose packet, reliable checkpoints share the same reducer as the final Embedded capture.
        var liveBubble=host.Clusterer.CurrentBubbles.Values.Single(x=>x.MemberNetIds.Contains(na));
        Assert(liveBubble.SimulatedBoatIndices.Contains(vessel.BoatIndex),"fixture vessel is in exact settled checkpoint scope");
        var deckRod=host.Database.Items[rod];deckRod.Placement=ItemPlacementKind.VesselDeck;deckRod.VesselId=vessel.VesselId;deckRod.LocalPos=Vector3.zero;deckRod.ItemRevision=4;
        uint cpLeader=host.SessionsByNetIdInternal[liveBubble.LeaderNetId].SessionId;
        void Checkpoint(long tick,uint revision,float rodHealth)=>SendModWireMsg(host,cpLeader,new BubbleCheckpointMsg{BubbleId=liveBubble.BubbleId,BubbleEpoch=liveBubble.BubbleEpoch,Tick=tick,
            SettledItems=new[]{new SettledItemPoseDto{ItemId=rod,VesselId=vessel.VesselId,LocalPos=Vector3.zero,LocalRot=Quaternion.identity,ItemRevision=revision,Health=rodHealth,Amount=deckRod.Amount}}});
        long checkpointTick=host.Database.ServerTick+100;
        Checkpoint(checkpointTick,5,0);
        Assert(deckRod.ItemRevision==5&&deckRod.Health==1,"real newer settled checkpoint cannot undo atomic lure before leader acknowledgement");
        Send(cpLeader,SwapLureWire.ProjectionAckId,SwapLureWire.EncodeProjectionAck(rod,2,5));
        Checkpoint(checkpointTick+1,6,.7f);
        Assert(deckRod.ItemRevision==6&&deckRod.Health==.7f,"real subsequent settled checkpoint carries genuine wear after precise ack");
    }

    private static void TestDormantStockHookRoute(string tempRoot)
    {
        var cfg=FishingConfig(tempRoot, "dormant-stock-hook-route");
        var mod=MakeModRec(SwapLureWire.ModGuid,ModRequirementPolicy.ClientOptional,SwapLureWire.Schema,0x21D1A590u,"1.7.2");
        mod.Flags|=SwapLureWire.Flag;
        var caps=new[]{new ModCapabilityEntry{Guid="com.raddude.betterfishing",Version="1.7.2",FeatureFlags=(ulong)ModFeatures.BetterFishing}};
        var buyer=IdentityCrypto.GenerateIdentity();var plain=IdentityCrypto.GenerateIdentity();var old=IdentityCrypto.GenerateIdentity();
        var transport=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(tempRoot,cfg.WorldId),transport,cfg);
        var pos=EconomyEngine.MerchantAnchor(0);var vessel=host.Database.AddStarterVessel(10,pos);
        var db=host.Database;
        const uint rid=20600,sid=20601;
        var rod=new ItemRecord{ItemId=rid,PrefabIndex=95,IsSold=true,Health=1f,Amount=0f,Placement=ItemPlacementKind.VesselDeck,
            VesselId=vessel.VesselId,LocalPos=Vector3.zero,OwnerPlayerId=buyer.PlayerId,AccessMode=ItemAccessMode.Personal,
            ExtraValues=new float[5]};
        // The published host takes exactly the same private genesis sidecars as the real importer.
        var genesis=WorldDatabase.CreateDefault(cfg.WorldId);genesis.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        genesis.WorldEpoch=1;genesis.Items[rid]=rod.Clone();SwapLureWal.SeedNativeHostedSlots(genesis,true,new[]{rid});
        Assert(SwapLureWal.IsPrivateSoloGenesis(genesis)&&SwapLureWal.HasLiveDormantStockSlots(genesis)&&!SwapLureWal.HasLiveCanonicalSlots(genesis),
            "verified stock-only genesis is dormant, not an active modded slot");
        db.WorldEpoch=1;db.Items[rid]=rod;
        host.Checkpoints.FenceOptionalFeature(db,DurableWorldFeatures.SwapLureV1);
        foreach(var kv in genesis.Sidecars.Where(kv=>SwapLureWal.IsReserved(kv.Key)))db.Sidecars[kv.Key]=kv.Value;
        var wal=new SwapLureWal(host.WalTx,host.Checkpoints.FenceOptionalFeature);
        db.GetOrCreatePlayer(plain.PlayerId,"Plain","").SupportPos=pos;
        db.GetOrCreatePlayer(buyer.PlayerId,"Buyer","").SupportPos=pos;
        db.GetOrCreatePlayer(old.PlayerId,"Old BF","").SupportPos=pos;
        uint plainNet=AuthenticateModClient(host,transport,81,plain,"Plain",Array.Empty<ModRegistrationRecord>(),out bool denied,
            capabilities:Array.Empty<ModCapabilityEntry>(),gameVersion:"1.0.4",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1);
        Assert(!denied,"modless peer can still join the world carrying only witnessed native hook");
        SendModWireMsg(host,81,new PlayerStateMsg{NetId=plainNet,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity});host.Tick(host.ClockMs+500L);
        var oldBubble=host.Clusterer.CurrentBubbles.Values.Single(x=>x.MemberNetIds.Contains(plainNet));
        Assert(oldBubble.LeaderNetId==plainNet&&oldBubble.SimulatedBoatIndices.Contains(vessel.BoatIndex),"modless peer is elected leader of actual rod scope");
        SendModWireMsg(host,81,new BubbleCheckpointMsg{BubbleId=oldBubble.BubbleId,BubbleEpoch=oldBubble.BubbleEpoch,Tick=db.ServerTick+100,
            SettledItems=new[]{new SettledItemPoseDto{ItemId=rid,VesselId=vessel.VesselId,LocalPos=Vector3.zero,LocalRot=Quaternion.identity,
                ItemRevision=2,Health=.625f,Amount=0f}}});
        Assert(rod.Health==.625f&&rod.ItemRevision==2&&!wal.GetProjection(rid).Valid,"modless ordinary wear reaches canonical row without a lure ACK");
        AuthenticateModClient(host,transport,82,old,"Old BF",Array.Empty<ModRegistrationRecord>(),out denied,capabilities:caps,
            gameVersion:"1.0.4",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1);
        Assert(denied,"older Better Fishing client without exact transaction guard must not mutate proof");
        host.OnPeerDisconnected(82,"old BF denied");
        uint net=AuthenticateModClient(host,transport,80,buyer,"Buyer",new[]{mod},out denied,capabilities:caps,gameVersion:"1.0.4",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1);
        Assert(!denied,"matching adapter joins while stock witness is dormant");
        SendModWireMsg(host,80,new PlayerStateMsg{NetId=net,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity});host.Tick(host.ClockMs+500L);
        db.Items[sid]=HeldConsume(sid,803,buyer.PlayerId,12,0);db.NextItemId=sid+1;
        void Send(ushort op,byte[] raw)
        {
            var session=host.SessionsByNetIdInternal[net];
            SendModWireMsg(host,80,new ModPacketReliableMsg{ModId=SwapLureWire.ModId,MessageId=op,RoutingTarget=ModRoutingTarget.ToWorldServer,
                PeerNetId=net,BubbleEpoch=session.Routing.BubbleEpoch,Payload=SwapLureWire.WrapIngress(session.Routing.BubbleId,session.Routing.BubbleEpoch,raw)});
        }
        // Move the rod to shore before BOTH request attempts; the only active refusal
        // between these otherwise-identical attempts is the negotiated roster.
        rod.VesselId=Guid.Empty;rod.Placement=ItemPlacementKind.WorldShore;rod.LocalPos=pos;rod.ItemRevision++;
        SwapLureWire.Request Request()=>new SwapLureWire.Request(Guid.NewGuid(),db.WorldEpoch,rid,rod.ItemRevision,sid,1,0);
        transport.Sent.Clear();Send(SwapLureWire.QueryId,BitConverter.GetBytes(rid));
        Assert(!transport.Sent.Any(s=>s.Msg is ModPacketReliableMsg m&&m.ModId==SwapLureWire.ModId),"dormant proof publishes no projection or ack obligation");
        Send(SwapLureWire.RequestId,Request().Encode());
        Assert(db.Items[sid].Placement==ItemPlacementKind.PlayerHand&&SwapLureWal.HasLiveDormantStockSlots(db),"modless peer still connected blocks first real swap");
        host.OnPeerDisconnected(81,"plain leaves");host.Tick(host.ClockMs+500L);
        var apply=Request();transport.Sent.Clear();Send(SwapLureWire.RequestId,apply.Encode());
        var grant=db.Items.Values.SingleOrDefault(i=>i.PrefabIndex==99&&i.HolderPlayerId==buyer.PlayerId);
        Assert(grant!=null&&grant.Health==0f&&grant.Amount==12f&&db.Items[sid].Placement==ItemPlacementKind.Tombstone&&
            wal.GetProjection(rid).Valid&&wal.GetProjection(rid).SlotRevision==1&&wal.GetProjection(rid).LurePrefab==803&&
            SwapLureWal.HasLiveCanonicalSlots(db)&&!SwapLureWal.HasLiveDormantStockSlots(db),"first qualified swap atomically returns native hook and promotes active slot: rod="+rod.ItemRevision+"/"+rod.Health+
            " source="+db.Items[sid].Placement+" sessions="+string.Join(",",host.SessionsByNetIdInternal.Values.Select(x=>x.NetId+":"+x.Stage))+
            " dormant="+SwapLureWal.HasLiveDormantStockSlots(db)+" reply="+transport.Sent.Count(s=>s.Msg is ModPacketReliableMsg m&&m.MessageId==SwapLureWire.ResponseId));
        Send(SwapLureWire.RequestId,apply.Encode());
        Assert(db.Items.Values.Count(i=>i.PrefabIndex==99&&i.HolderPlayerId==buyer.PlayerId)==1,"promotion retry does not return a second native hook");
        AuthenticateModClient(host,transport,81,plain,"Plain",Array.Empty<ModRegistrationRecord>(),out denied,
            capabilities:Array.Empty<ModCapabilityEntry>(),gameVersion:"1.0.4",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1);
        Assert(denied,"only a real active slot, not a dormant stock proof, requires adapter for all peers");
    }

    private static void TestDormantStockHookOldWriterReplay(string root)
    {
        var cfg=FishingConfig(root, "dormant-stock-hook-old-wal");var path=Path.Combine(root,cfg.WorldId);
        var actor=Guid.NewGuid();const uint rid=20700,sid=20701,emptyRod=20702,nativeHook=20703;
        uint returned;
        using(var host=new WorldServerHost(path,new NullTransport(),cfg))
        {
            var db=host.Database;db.WorldEpoch=1;db.GetOrCreatePlayer(actor,"Buyer","");
            var seed=WorldDatabase.CreateDefault(cfg.WorldId);seed.WorldEpoch=1;seed.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
            seed.Items[rid]=new ItemRecord{ItemId=rid,PrefabIndex=95,IsSold=true,Health=1f,Placement=ItemPlacementKind.WorldShore,ExtraValues=new float[5]};
            SwapLureWal.SeedNativeHostedSlots(seed,true,new[]{rid});
            host.Checkpoints.FenceOptionalFeature(db,DurableWorldFeatures.SwapLureV1);
            db.Items[rid]=seed.Items[rid].Clone();db.Items[sid]=HeldConsume(sid,805,actor,12,0);
            db.Items[emptyRod]=new ItemRecord{ItemId=emptyRod,PrefabIndex=95,IsSold=true,Health=0f,Placement=ItemPlacementKind.WorldShore};
            db.Items[nativeHook]=HeldConsume(nativeHook,99,actor,12,0);db.NextItemId=nativeHook+1;
            foreach(var kv in seed.Sidecars.Where(kv=>SwapLureWal.IsReserved(kv.Key)))db.Sidecars[kv.Key]=kv.Value;
            var paired=db.Sidecars.Keys.Single(k=>k.StartsWith("bf_lure_v1_d_",StringComparison.Ordinal));
            // Corrupt/missing proof never relaxes admission. The old-format slot is a conservative fallback.
            var corrupted=seed.CloneSnapshot();corrupted.Sidecars[paired]=new byte[]{0};
            Assert(SwapLureWal.HasLiveCanonicalSlots(corrupted)&&!SwapLureWal.HasLiveDormantStockSlots(corrupted)&&
                !SwapLureWal.IsPrivateSoloGenesis(corrupted),"damaged provenance cannot create a dormant slot");
            Assert(host.WriteEmbeddedCheckpoint()!=null,"checkpoint retains the paired genesis proof");
            var wal=new SwapLureWal(host.WalTx,host.Checkpoints.FenceOptionalFeature);
            // The previous writer ignores the extra proof and exposes the ordinary slot at 1.
            // Remove it only in this test's live memory, *after* verifying its cold predecessor,
            // to produce its exact old-format q1 WAL operation from the same authoritative facts.
            db.Sidecars.Remove(paired);
            var q=new SwapLureWire.Request(Guid.NewGuid(),db.WorldEpoch,rid,1,sid,1,1);
            var applied=wal.Commit(actor,q,10,_=>true);returned=applied.Returned;
            Assert(applied.Applied&&returned!=0&&applied.Projection.SlotRevision==2,"old-format first swap has q1 predecessor");
            var nativeFirst=wal.Commit(actor,new SwapLureWire.Request(Guid.NewGuid(),db.WorldEpoch,emptyRod,1,nativeHook,1,0),11,_=>true);
            Assert(nativeFirst.Applied&&nativeFirst.Projection.LurePrefab==99&&nativeFirst.Projection.SlotRevision==1&&
                wal.GetProjection(emptyRod).Valid&&!SwapLureWal.HasLiveDormantStockSlots(db),"an actually equipped first hook at revision1 is not dormant");
            host.SimulateCrashDispose();
        }
        using var cold=new WorldServerHost(path,new NullTransport(),cfg);
        var reload=new SwapLureWal(cold.WalTx);
        Assert(cold.ReplayedWalRecords==2&&reload.GetProjection(rid).LurePrefab==805&&reload.GetProjection(rid).SlotRevision==2&&
            cold.Database.Items[returned].PrefabIndex==99&&reload.GetProjection(emptyRod).Valid&&reload.GetProjection(emptyRod).LurePrefab==99&&
            !SwapLureWal.HasLiveDormantStockSlots(cold.Database)&&SwapLureWal.HasLiveCanonicalSlots(cold.Database),
            "paired old-writer WAL replay keeps both active slots and the single native refund");
    }

    private static void TestSwapLurePolicy(string tempRoot)
    {
        var cfg=FishingConfig(tempRoot, "swap-lure-policy");
        using var host=new WorldServerHost(Path.Combine(tempRoot,cfg.WorldId),new NullTransport(),cfg);
        var actor=Guid.NewGuid();var other=Guid.NewGuid();host.Database.GetOrCreatePlayer(actor,"A","");host.Database.GetOrCreatePlayer(other,"B","");
        const uint rid=17000,sid=17001;
        var rod=new ItemRecord{ItemId=rid,PrefabIndex=95,Health=1,Placement=ItemPlacementKind.WorldShore};
        var lure=HeldConsume(sid,805,actor,1,.42f);
        host.Database.Items[rid]=rod;host.Database.Items[sid]=lure;
        var op=new SwapLureWal(host.WalTx,host.Checkpoints.FenceOptionalFeature);
        SwapLureWire.Request Q(uint rev=1)=>new SwapLureWire.Request(Guid.NewGuid(),host.Database.WorldEpoch,rid,rev,sid,1,0);
        Assert(!op.Commit(actor,Q(),20,_=>true).Applied&&lure.Placement==ItemPlacementKind.PlayerHand,"legacy equipped rod never fabricates unknown lure");
        rod.Health=0;rod.Placement=ItemPlacementKind.Tombstone;
        Assert(!op.Commit(actor,Q(),21,_=>true).Applied,"sold/retired rod cannot mutate hand");
        rod.Placement=ItemPlacementKind.WorldShore;rod.ItemRevision=2;
        Assert(!op.Commit(actor,Q(),22,_=>true).Applied,"moving rod invalidates stale revision");
        lure.HolderPlayerId=other;
        Assert(!op.Commit(actor,Q(2),23,_=>true).Applied,"hand transferred to another actor invalidates request");
        lure.HolderPlayerId=actor;
        var pending=Q(2);var accepted=op.Commit(actor,pending,24,_=>true);
        Assert(accepted.Applied&&op.Commit(actor,pending,25,_=>false).Applied,"exact retry accepts already committed outcome");
        var conflicting=new SwapLureWire.Request(pending.Id,pending.Epoch,pending.Rod,pending.RodRevision,pending.Incoming,pending.IncomingRevision+1,pending.SlotRevision);
        Assert(!op.Commit(actor,conflicting,26,_=>true).Applied,"same GUID with different terms is rejected");
        var p=accepted.Projection;var newer=new SwapLureWire.Projection(p.Epoch,p.Rod,p.RodRevision+1,p.SlotRevision+1,804,.7f,1,1);
        Assert(SwapLureWire.IsNewProjection(p.Epoch,p,newer)&&!SwapLureWire.IsNewProjection(p.Epoch,newer,p)&&
            !SwapLureWire.IsNewProjection(p.Epoch,p,p)&&!SwapLureWire.IsNewProjection(p.Epoch+1,p,newer),"late duplicate and previous-session absolute projections cannot reapply");
        Assert(!SwapLureWire.TryRead(new byte[43],out SwapLureWire.Request _)&&!SwapLureWire.TryRead(new byte[35],out SwapLureWire.Projection _),"invalid typed payload lengths rejected");
        byte[] outbound=SwapLureWire.WrapIngress(17,2,newer.Encode());
        Assert(SwapLureWire.TryUnwrapIngress(outbound,17,2,36,out _)&&!SwapLureWire.TryUnwrapIngress(outbound,18,2,36,out _)&&!SwapLureWire.TryUnwrapIngress(outbound,17,3,36,out _),"delayed outbound projection with equal epoch but different bubble is rejected");
    }
    private static void TestSwapLureWorldPack(string root)
    {
        var actor=Guid.NewGuid();const uint rod=19000,lure=19001;
        var fixture=new M5OwnedPackFixture(root,pending:false,beforeStop:host=>
        {
            host.Database.GetOrCreatePlayer(actor,"Lure user","");
            host.Database.Items[rod]=new ItemRecord{ItemId=rod,PrefabIndex=95,Health=0};
            host.Database.Items[lure]=HeldConsume(lure,803,actor,1,.75f);host.Database.NextItemId=lure+1;
            var wal=new SwapLureWal(host.WalTx,host.Checkpoints.FenceOptionalFeature);
            Assert(wal.Commit(actor,new SwapLureWire.Request(Guid.NewGuid(),host.Database.WorldEpoch,rod,1,lure,1,0),DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),_=>true).Applied,"real durable lure before pack preparation");
        });
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(fixture.Source,out var original,out _,out _),"original checkpoint loads");
        var expected=original.Sidecars.Where(kv=>SwapLureWal.IsReserved(kv.Key)).ToArray();
        Assert(expected.Length==2,"fixture includes slot sidecar and durable receipt bucket");
        string stage=M5EmptyPackStage(fixture.Root,"lure-dedicated");string target=Path.Combine(Path.GetDirectoryName(stage),"lure-target");
        using(var transfer=StoppedWorldPackPreparation.CreateVerifiedStage(fixture.Source,stage,target,StoppedWorldPackPreparation.TargetShell.Dedicated,fixture.Fingerprint,fixture.OwnerKey))transfer.ConfirmPreparation(transfer.Preview);
        string returned=M5EmptyPackStage(fixture.Root,"lure-embedded");string returnTarget=Path.Combine(Path.GetDirectoryName(returned),fixture.WorldId.ToString("N"));
        using(var transfer=StoppedWorldPackPreparation.CreateVerifiedStage(stage,returned,returnTarget,StoppedWorldPackPreparation.TargetShell.Embedded,fixture.Fingerprint,fixture.OwnerKey))transfer.ConfirmPreparation(transfer.Preview);
        foreach(string copy in new[]{stage,returned})
        {
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(copy,out var db,out _,out _)&&
                (db.RequiredDurableFeatures&DurableWorldFeatures.SwapLureV1)!=0&&expected.All(kv=>db.Sidecars.TryGetValue(kv.Key,out var value)&&value.SequenceEqual(kv.Value))&&
                db.Items[lure].Placement==ItemPlacementKind.Tombstone,"full copied WST must preserve exact slot/receipt bytes and item result in both directions");
        }
        string json=Path.Combine(fixture.Root,"lure-lossy.json");
        Refused(()=>SailwindCoop.Server.PortableWorldTransferCli.WriteWorldOnly(fixture.Source,json,ServerConfig.ReadRequiredPrimaryConfig(Path.Combine(fixture.Source,"server.config.json"),true,out _)),"lossy portable JSON must reject atomic lure world");
        Assert(!File.Exists(json),"portable refusal happens before publication");
    }

    private static void TestSwapLureOrderedFlushAndDormantQuery(string tempRoot)
    {
        var cfg = FishingConfig(tempRoot, "swap-lure-ordered-flush");
        var mod = MakeModRec(SwapLureWire.ModGuid, ModRequirementPolicy.ClientOptional, SwapLureWire.Schema, 0x21D1A590u, "1.7.2");
        mod.Flags |= SwapLureWire.Flag;
        var caps = new[] { new ModCapabilityEntry { Guid = "com.raddude.betterfishing", Version = "1.7.2", FeatureFlags = (ulong)ModFeatures.BetterFishing } };
        var leaderId = IdentityCrypto.GenerateIdentity();
        var observerId = IdentityCrypto.GenerateIdentity();
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), transport, cfg);
        Assert(PeerExt.ChannelFor(MsgType.ItemState) == PeerExt.InteractiveChannel &&
            PeerExt.ChannelFor(MsgType.ModPacketReliable) == PeerExt.InteractiveChannel,
            "ItemState and SwapLure ModPacketReliable must share InteractiveChannel for ordered flush");

        var position = EconomyEngine.MerchantAnchor(0);
        host.Database.AddStarterVessel(10, position);
        host.Database.GetOrCreatePlayer(leaderId.PlayerId, "Leader", "").SupportPos = position;
        host.Database.GetOrCreatePlayer(observerId.PlayerId, "Observer", "").SupportPos = position;
        void OfferFishing(HelloExtMsg hello, HelloExtAckMsg _) => hello.ClientPrefabGroups = new[] {
            new ClientPrefabGroup { OwnerGuid = caps[0].Guid, PrefabIndices = new ushort[] { 800, 802, 803, 804, 805 } } };
        uint nLeader = AuthenticateModClient(host, transport, 90, leaderId, "Leader", new[] { mod }, out bool denied,
            capabilities: caps, gameVersion: "1.0.4", coreFeatures: HelloExtClientFeatures.NativeConsumptionV1, configureSignedHello: OfferFishing);
        Assert(!denied, "qualified leader joins");
        uint nObserver = AuthenticateModClient(host, transport, 91, observerId, "Observer", new[] { mod }, out denied,
            capabilities: caps, gameVersion: "1.0.4", coreFeatures: HelloExtClientFeatures.NativeConsumptionV1, configureSignedHello: OfferFishing);
        Assert(!denied, "qualified observer joins");
        SendModWireMsg(host, 90, new PlayerStateMsg { NetId = nLeader, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
        SendModWireMsg(host, 91, new PlayerStateMsg { NetId = nObserver, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 500L);

        var bubble = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(nLeader));
        Assert(bubble.LeaderNetId == nLeader, "player A must be bubble leader");

        const uint rodId = 16500, lureId = 16501, secondLureId = 16502;
        host.Database.Items[rodId] = new ItemRecord
        {
            ItemId = rodId, PrefabIndex = SwapLureWire.RodPrefab, IsSold = true, Health = 1f, Amount = 0f,
            ItemRevision = 5u, Placement = ItemPlacementKind.WorldShore, LocalPos = position,
            OwnerPlayerId = leaderId.PlayerId, AccessMode = ItemAccessMode.Personal
        };
        host.Database.Items[lureId] = new ItemRecord
        {
            ItemId = lureId, PrefabIndex = 803, IsSold = true, Health = 0.75f, Amount = 1f,
            ItemRevision = 2u, Placement = ItemPlacementKind.WorldShore, LocalPos = position,
            OwnerPlayerId = leaderId.PlayerId, AccessMode = ItemAccessMode.Personal
        };
        host.Database.Items[secondLureId] = HeldConsume(secondLureId, 804, leaderId.PlayerId, 1f, 0.5f);
        host.Database.NextItemId = secondLureId + 1;

        void SendSwap(uint sid, ushort op, byte[] payload)
        {
            var session = host.SessionsByNetIdInternal.Values.Single(x => x.SessionId == sid);
            SendModWireMsg(host, sid, new ModPacketReliableMsg
            {
                ModId = SwapLureWire.ModId, MessageId = op, RoutingTarget = ModRoutingTarget.ToWorldServer,
                PeerNetId = session.NetId, BubbleEpoch = session.Routing.BubbleEpoch,
                Payload = SwapLureWire.WrapIngress(session.Routing.BubbleId, session.Routing.BubbleEpoch, payload)
            });
        }
        bool TryReadSwapBody(ModPacketReliableMsg packet, uint netId, out byte[] body)
        {
            body = null;
            if (packet == null || packet.Payload == null || packet.Payload.Length < 8) return false;
            var session = host.SessionsByNetIdInternal[netId];
            return packet.BubbleEpoch == session.Routing.BubbleEpoch &&
                SwapLureWire.TryUnwrapIngress(packet.Payload, session.Routing.BubbleId, session.Routing.BubbleEpoch, packet.Payload.Length - 8, out body);
        }

        // 0. Dormant stock rod (no canonical slot yet): QueryId emits no projection and SlotRevision=0 is permitted.
        transport.Sent.Clear();
        SendSwap(90, SwapLureWire.QueryId, BitConverter.GetBytes(rodId));
        Assert(!transport.Sent.Any(s => s.SessionId == 90 && s.Msg is ModPacketReliableMsg m && m.MessageId == SwapLureWire.ProjectionId),
            "dormant rod without canonical slot must not emit a ProjectionId on QueryId");

        // 1. Simulate lost Unreliable rod revision 6 after revision 5: WorldServer still holds rev 5 / health 1f.
        // Without the reliable rod flush, only flushing held (rev 3) before SwapLure(rodRev=6, incomingRev=3) fails.
        var heldFlush1 = new ItemStateMsg
        {
            InstanceId = (int)lureId, PrefabIndex = 803, Tick = host.Database.ServerTick + 1,
            Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = position, Rot = Quaternion.identity,
            HolderNetId = nLeader, Amount = 1f, Health = 0.75f, Sold = true, Revision = 3u,
            CargoPort = -1, InventorySlot = -1
        };
        transport.Sent.Clear();
        SendModWireMsg(host, 90, heldFlush1);
        Assert(host.Database.Items[lureId].ItemRevision == 3u &&
            host.Database.Items[lureId].Placement == ItemPlacementKind.PlayerHand &&
            host.Database.Items[rodId].ItemRevision == 5u,
            "held reached server at rev 3 while lost unreliable rod rev 6 left server at rev 5");

        var missingRodFlushReq = new SwapLureWire.Request(Guid.NewGuid(), host.Database.WorldEpoch, rodId, 6u, lureId, 3u, 0u);
        SendSwap(90, SwapLureWire.RequestId, missingRodFlushReq.Encode());
        var rejectedPacket = transport.Sent.Where(s => s.SessionId == 90).Select(s => s.Msg)
            .OfType<ModPacketReliableMsg>().LastOrDefault(m => m.MessageId == SwapLureWire.ResponseId);
        Assert(TryReadSwapBody(rejectedPacket, nLeader, out var rejBody) &&
            SwapLureWire.TryRead(rejBody, out SwapLureWire.Reply rejReply) && !rejReply.Applied &&
            host.Database.Items[lureId].Placement == ItemPlacementKind.PlayerHand &&
            host.Database.Items[rodId].ItemRevision == 5u,
            "omitting reliable rod flush after lost unreliable rev 6 rejects SwapLure without changing items");

        // 2. #27 fix: leader unconditionally sends TWO reliable ItemStateMsgs (rodState rev 6, then held rev 3)
        // on Interactive/ReliableOrdered right before SwapLure RequestId(rodRev=6, incomingRev=3, slotRev=0).
        var rodReliableFlush = new ItemStateMsg
        {
            InstanceId = (int)rodId, PrefabIndex = SwapLureWire.RodPrefab, Tick = host.Database.ServerTick + 2,
            Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = position, Rot = Quaternion.identity,
            HolderNetId = 0u, Amount = 0f, Health = 0f, Sold = true, Revision = 6u,
            CargoPort = -1, InventorySlot = -1
        };
        var heldReliableFlush = new ItemStateMsg
        {
            InstanceId = (int)lureId, PrefabIndex = 803, Tick = host.Database.ServerTick + 2,
            Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = position, Rot = Quaternion.identity,
            HolderNetId = nLeader, Amount = 1f, Health = 0.75f, Sold = true, Revision = 3u,
            CargoPort = -1, InventorySlot = -1
        };
        var opId = Guid.NewGuid();
        var swapReq = new SwapLureWire.Request(opId, host.Database.WorldEpoch, rodId, 6u, lureId, 3u, 0u);

        transport.Sent.Clear();
        SendModWireMsg(host, 90, rodReliableFlush);
        SendModWireMsg(host, 90, heldReliableFlush);
        SendSwap(90, SwapLureWire.RequestId, swapReq.Encode());

        var replyPacket = transport.Sent.Where(s => s.SessionId == 90).Select(s => s.Msg)
            .OfType<ModPacketReliableMsg>().Single(m => m.MessageId == SwapLureWire.ResponseId);
        Assert(TryReadSwapBody(replyPacket, nLeader, out var okBody) &&
            SwapLureWire.TryRead(okBody, out SwapLureWire.Reply okReply) &&
            okReply.Applied && okReply.Id == opId &&
            okReply.Projection.SlotRevision == 1u && okReply.Projection.RodRevision == 7u &&
            okReply.Projection.LurePrefab == 803 && okReply.Projection.Health == 0.75f &&
            host.Database.Items[rodId].ItemRevision == 7u && host.Database.Items[rodId].Health == 1f &&
            host.Database.Items[lureId].Placement == ItemPlacementKind.Tombstone,
            "two reliable Interactive flushes before SwapLure succeed once with exact revisions (6->7, 3->tombstone)");
        Assert(transport.Sent.Any(s => s.SessionId == 91 && s.Msg is ModPacketReliableMsg m && m.MessageId == SwapLureWire.ProjectionId),
            "observer receives canonical projection after ordered flush swap");

        // 3. Idempotent retry with the same GUID returns the exact committed receipt without a second mutation or observer broadcast.
        ulong opAfterCommit = host.Database.LastOperationId;
        transport.Sent.Clear();
        SendSwap(90, SwapLureWire.RequestId, swapReq.Encode());
        var retryPacket = transport.Sent.Where(s => s.SessionId == 90).Select(s => s.Msg)
            .OfType<ModPacketReliableMsg>().Single(m => m.MessageId == SwapLureWire.ResponseId);
        Assert(host.Database.LastOperationId == opAfterCommit &&
            TryReadSwapBody(retryPacket, nLeader, out var retryBody) &&
            SwapLureWire.TryRead(retryBody, out SwapLureWire.Reply retryReply) &&
            retryReply.Applied && retryReply.Id == opId && retryReply.Projection.RodRevision == 7u &&
            !transport.Sent.Any(s => s.SessionId == 91 && s.Msg is ModPacketReliableMsg m && m.ModId == SwapLureWire.ModId),
            "idempotent retry with same GUID recalls exact receipt without repeating mutation or observer projection");

        // 4. Stale slotRevision=0 against now-active slot revision 1 refuses without altering second lure or rod.
        transport.Sent.Clear();
        var staleSlotReq = new SwapLureWire.Request(Guid.NewGuid(), host.Database.WorldEpoch, rodId, 7u, secondLureId, 1u, 0u);
        SendSwap(90, SwapLureWire.RequestId, staleSlotReq.Encode());
        var staleSlotPacket = transport.Sent.Where(s => s.SessionId == 90).Select(s => s.Msg)
            .OfType<ModPacketReliableMsg>().Single(m => m.MessageId == SwapLureWire.ResponseId);
        Assert(TryReadSwapBody(staleSlotPacket, nLeader, out var staleBody) &&
            SwapLureWire.TryRead(staleBody, out SwapLureWire.Reply staleReply) && !staleReply.Applied &&
            host.Database.Items[secondLureId].Placement == ItemPlacementKind.PlayerHand &&
            host.Database.Items[rodId].ItemRevision == 7u,
            "stale slotRevision=0 against active slot must not mutate items");
    }
}
