using System;
using System.Linq;
using System.IO;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestNativeVittlesDirectFields()
    {
        var db=WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        db.Items[42]=new ItemRecord{ItemId=42,PrefabIndex=32708,Health=1,Amount=18,ExtraValues=new[]{1f,2f,3f,.25f,.75f}};
        db.Items[43]=new ItemRecord{ItemId=43,PrefabIndex=100,Health=1,Amount=16,ExtraValues=new[]{4f,5f,6f,.5f,.125f}};
        db.Items[44]=new ItemRecord{ItemId=44,PrefabIndex=32709,Health=0,Amount=0,ExtraValues=new float[5]};
        var native=new System.Collections.Generic.Dictionary<string,string>{{"StirFry.vittles","42=fish:2"},{"Vittles.heated",""}};
        var ids=VittlesNativeSave.Index(db.Items.Values.Select(i=>new System.Collections.Generic.KeyValuePair<int,int>((int)i.ItemId,i.PrefabIndex)));
        VittlesNativeSave.Seed(db,native,ids);
        var scoped=new ModStateStore(db);
        foreach(var id in ids.Keys)
        {
            Assert(scoped.TryGetItem(id,GalleyScopedItem.ModId,GalleyScopedItem.Key,out byte[] value,out _),"direct component in real binding");
            byte[] body=GalleyScopedItem.Unpack(value.Skip(9).ToArray(),db.Items[id].PrefabIndex,out _,out _);
            Assert((BitConverter.ToInt32(body,0)&(1<<(id==43?2:1)))!=0,"component bit");
        }
        var final=VittlesNativeSave.Project(db,native,ids);
        Assert(final.SetEquals(ids.Keys),"all direct native fields have proof");
        foreach(var row in db.Items.Values)VittlesNativeSave.VerifyProjectedComponent(db,row.ItemId,row.PrefabIndex,row.Health,row.Amount,row.ExtraValues);
        bool failed=false;try{VittlesNativeSave.VerifyProjectedComponent(db,42,32708,1,18,new[]{1f,2f,3f,.25f,.74f});}catch(InvalidDataException){failed=true;}
        Assert(failed,"a late native overlay cannot erase a retained drink");
        db.Items[42].Amount=17;failed=false;try{VittlesNativeSave.RequireExportable(db);}catch(InvalidDataException){failed=true;}
        Assert(failed,"dynamic packed slice map must not be guessed from the prefab id");
    }

    private static void TestNativeVittlesProjection()
    {
        var type=typeof(WorldDatabase).Assembly.GetType("SailwindCoop.WorldServer.VittlesNativeSave");
        Assert(type!=null,"native Vittles recipe import/export still has no qualified codec");
        var db=WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        db.Items[42]=new ItemRecord{ItemId=42,PrefabIndex=156,Health=4,Amount=2};
        db.Items[43]=new ItemRecord{ItemId=43,PrefabIndex=156,Health=2,Amount=3};
        var native=new System.Collections.Generic.Dictionary<string,string>{
            ["StirFry.vittles"]="42=rice:2.5,fish:3.25;43=fruit:1",["Vittles.drinks"]="42=water:0.625",
            ["Vittles.heated"]="42",["Vittles.thin"]="43",["Vittles.pies"]="43:1.75",["Vittles.cure"]="42:0.125:2.5",["Vittles.flour"]="43=7.5",
            ["Vittles.bake"]="42=0.25:0s,1,3s",["Vittles.jars"]="42=1,2,3,4,0.5,6,1,0,2,0.25",
            ["Vittles.hens"]="43=4,2,5,6,7,8",["Vittles.casks"]="42=1,9",["Vittles.sealed"]="42=1,0.25,2,3,4,salted fish",
            ["Vittles.meat"]="42=4,2.5,3.75",["Vittles.brine"]="42",["OtherMod.keep"]="original"};
        var access=System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic;
        void Call(string method,params object[] args)
        {
            try{type.GetMethod(method,access).Invoke(null,args);}
            catch(System.Reflection.TargetInvocationException ex){throw ex.InnerException;}
        }
        var sourceIds=new System.Collections.Generic.Dictionary<uint,int>{{42,156},{43,156}};
        Call("Seed",db,native,sourceIds);
        Assert((db.RequiredDurableFeatures&DurableWorldFeatures.VittlesScopedItemsV1)!=0,"seed promotes durable layout");
        var store=new ModStateStore(db);
        Assert(store.TryGetItem(42,GalleyScopedItem.ModId,GalleyScopedItem.Key,out var value,out uint rev)&&value.Length>13&&rev>0,"actual scoped row seeded");
        var nativeIds=new System.Collections.Generic.Dictionary<uint,int>{{42,156}};
        var projected=db.CloneSnapshot(); projected.Items.Remove(43);
        var result=new System.Collections.Generic.Dictionary<string,string>(native);
        Call("Project",projected,result,nativeIds);
        Assert(result["StirFry.vittles"]=="42=fish:3.25,rice:2.5"&&result["Vittles.drinks"]=="42=water:0.625"&&
            result["Vittles.heated"]=="42"&&result["Vittles.cure"]=="42:0.125:2.5"&&result["Vittles.pies"]==""&&
            result["Vittles.thin"]==""&&result["Vittles.hens"]==""&&
            new[]{"Vittles.bake","Vittles.jars","Vittles.casks","Vittles.sealed","Vittles.meat","Vittles.brine"}.All(k=>result[k]==native[k])&&result["OtherMod.keep"]=="original","owner-native projection leaked guest data or lost recipe");
        var cold=WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));cold.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        cold.Items[42]=db.Items[42];Call("Seed",cold,result,nativeIds);var next=new ModStateStore(cold);
        Assert(next.TryGetItem(42,GalleyScopedItem.ModId,GalleyScopedItem.Key,out var second,out _)&&second.SequenceEqual(value),"native roundtrip changed canonical bytes");
        bool Reject(Action action){try{action();return false;}catch(InvalidDataException){return true;}}
        Assert(Reject(()=>Call("Project",projected,new System.Collections.Generic.Dictionary<string,string>(native),new System.Collections.Generic.Dictionary<uint,int>{{42,155}})),"wrong prefab/ID native row refused");
        var invalid=new System.Collections.Generic.Dictionary<string,string>(native){{"Vittles.unknown","42=unqualified"}};
        Assert(Reject(()=>Call("Seed",cold,invalid,nativeIds)),"unknown native records cannot overwrite partial state");
        Assert(Reject(()=>Call("Project",projected,invalid,nativeIds))&&invalid["Vittles.unknown"]=="42=unqualified",
            "late native overlay cannot erase an unsupported record");
        var extraNative=new System.Collections.Generic.Dictionary<string,string>(native){{"Vittles.baked","44"}};
        var allocated=new System.Collections.Generic.Dictionary<uint,int>(nativeIds){{44,156}};
        Assert(Reject(()=>Call("Project",projected,extraNative,allocated))&&extraNative["Vittles.baked"]=="44",
            "retained but unbound native item must not lose state");
    }

    private static void TestGalleyItemCodec()
    {

        byte[] source = Enumerable.Range(0, 8192).Select(i => (byte)(i % 95)).ToArray();
        byte[] raw = GalleyScopedItem.Pack(156, 4f, 19u, source);
        Assert(GalleyScopedItem.Unpack(raw, 156, out float water, out uint rev).SequenceEqual(source) && water == 4f && rev == 19u && raw.Length <= 8183, "maximum captured recipe, water and revision survive the real v5 limit");
        try { GalleyScopedItem.Unpack(raw, 44, out _, out _); throw new Exception("old prefab accepted"); }
        catch (InvalidDataException) { }
    }

    private static void TestBigPotCodec()
    {
        Assert(NativeWaterWal.Capacity(156) == 10f && NativeWaterWal.Capacity(157) == 20f, "actual two native pot capacities");
        foreach (byte mode in new byte[]{1,2,3})
        {
            var profile = new GalleyPotProfile(mode, 0, 0, 0, 0, 0);
            foreach (var payload in new[]{ new byte[]{1,2}, Enumerable.Repeat((byte)42,8192).ToArray() })
            {
                var raw = GalleyScopedItem.Pack(157, 17.5f, 19, payload, profile);
                var actual = GalleyScopedItem.Unpack(raw,157,out float water,out uint cut,out var serving);
                Assert(actual.SequenceEqual(payload) && water == 17.5f && cut == 19 && serving.HasValue && serving.Value.SameServing(profile),
                    "large pot retains full native capacity and serving for both raw and compressed details");
                var stamp = new byte[9+raw.Length]; stamp[0]=1; raw.CopyTo(stamp,9);
                Assert(GalleyScopedItem.VerifiedServing(stamp,157,17.5f,profile) && !GalleyScopedItem.VerifiedServing(stamp,156,17.5f,profile), "large-pot source can confirm its typed serving");
            }
        }
        try { GalleyScopedItem.Pack(32707, 1, 0, null, new GalleyPotProfile(1,0,0,0,0,0)); throw new Exception("skillet accepted as ordinary pot"); }
        catch (InvalidDataException) { }
    }

    private static void TestSoupWal(string tempRoot, bool galley = false, int prefab = 156)
    {
        Guid actor = Guid.NewGuid(); string id = Guid.NewGuid().ToString("N");
        string dir = Path.Combine(tempRoot, galley ? "galley-crash" : "soup-crash");
        if (prefab != 156) dir += "-" + prefab;
        var cfg = new ServerConfig { WorldId = id, Port = 0, ShareMods = false };
        WorldServerHost Open() => new WorldServerHost(dir, new NullTransport(), cfg,
            prelockedCheckpoints: null, standardStandaloneWorlds: true);
        NativeConsumptionWire.Request request;
        using (var host = Open())
        {
            var player = host.Database.GetOrCreatePlayer(actor, "Soup", "");
            player.Food = NativeConsumeBefore.Food; player.Water = NativeConsumeBefore.Water;
            Assert(host.WriteEmbeddedCheckpoint() != null, "pre-action checkpoint");
            var pot = HeldConsume(10156, prefab, actor, 2, 4);
            pot.ExtraValues = new float[] { 2, 0, .1f, 4, 8 }; host.Database.Items[pot.ItemId] = pot;
            request = new NativeConsumptionWire.Request(galley ? NativeEatDrinkKind.GalleySoup : NativeEatDrinkKind.Soup, Guid.NewGuid(),
                host.Database.WorldEpoch, 21, 0, 1, pot.ItemId, 1, 2, 4, NativeConsumeBefore,
                Enumerable.Repeat(1f / 1024, NativeSoupSlice.MaxFrames).ToArray(),
                prefab == 157 ? new GalleyPotProfile(1,0,0,0,0,0,7) : default);
            var store = new NativeConsumptionWal(host.WalTx, fence: host.Checkpoints.FenceOptionalFeature);
            bool interrupted = false;
            host.Wal.AfterFrameFlushForTest = () => throw new IOException("injected soup crash before apply");
            try { store.TryCommit(actor, request, pot, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    out _, out _, out _, out _); }
            catch (IOException) { interrupted = true; }
            Assert(interrupted && player.Water == 35 && host.Database.Items[pot.ItemId].Health == 4,
                "no recipe or needs projected after unknown flush");
            host.SimulateCrashDispose();
        }
        using (var host = Open())
        {
            var row = host.Database.Items[10156]; var player = host.Database.Players[actor];
            if (galley) Assert((host.Database.RequiredDurableFeatures & DurableWorldFeatures.GalleyPotV1) != 0 && DurableWorldLayout.Encode(host.Database.RequiredDurableFeatures).Length <= 256, "physical downgrade fence survived uncertain append");
            Assert(host.ReplayedWalRecords > 0 && row.Health == 3.5f && row.Amount == 1.75f &&
                row.ExtraValues.SequenceEqual(new[]{1.75f,0,.1f,3.5f,7}) && player.Water == 40f &&
                player.Food == 40.421875f, "crash replays all recipe fields and the owner's needs");
            Assert(host.Receipts.TryGet(actor, request.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out var receipt) &&
                NativeConsumptionWal.TryRecall(receipt, request, out var raw) &&
                NativeConsumptionWire.TryResult(raw, out _, out _, out _, out var pr, out _) &&
                pr.SoupExtras.SequenceEqual(row.ExtraValues), "replay retained exact request and acknowledgement");
            if (galley) Assert(host.WriteEmbeddedCheckpoint() != null, "checkpoint the committed typed receipt and remaining pot");
        }
        if (galley)
        {
            using var cold = Open();
            byte[] marker = CheckpointWriter.ReadVerifiedDurableCommandMarker(dir);
            Assert((DurableWorldLayout.Decode(marker) & DurableWorldFeatures.GalleyPotV1) != 0 &&
                (cold.Database.RequiredDurableFeatures & DurableWorldFeatures.GalleyPotV1) != 0 && cold.Database.Items[10156].Health == 3.5f &&
                cold.Receipts.TryGet(actor, request.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out var receipt) &&
                NativeConsumptionWal.TryRecall(receipt, request, out _), "the physical gate, exact serving and receipt survive a full cold checkpoint");
        }
    }

    private static void TestGalleyProfiles()
    {
        var before = new ConsumeVitals(10,10,30,30,30,10); const float water0=4, energy0=2;
        float[] recipe = {0,0,0,4,8}, dt={.5f};
        float w=water0, e=energy0;
        var mix=new GalleyPotProfile(1,.5f,4f,-4f,.1f,.5f,71);
        var req = new NativeConsumptionWire.Request(NativeEatDrinkKind.GalleySoup,Guid.NewGuid(),1,12,0,1,123,1,e,w,before,dt,mix);
        Assert(NativeConsumptionWire.TryRequest(req.Encode(),out var read)&&read.Galley.StateRevision==71&&read.Galley.Mode==1,"explicit distinct schema with projected source revision");
        Assert(NativeSoupSlice.Drain(ref w,ref e,recipe,before,dt,out var served,mix)&&w==3&&e==1.5f&&served.Water==18&&served.Alcohol==12&&
            Math.Abs(served.Food-11.0125f)<.00001f&&Math.Abs(served.Protein-32.7f)<.0001f,"Vittles mixed drink and culinary bonuses apply once per committed sip");
        w=.5f;e=0;recipe=new float[]{0,0,7900,0,0};
        Assert(NativeSoupSlice.Drain(ref w,ref e,recipe,before,dt,out served,new GalleyPotProfile(3,0,0,0,0,0))&&
            w==0&&recipe[2]==0&&served.Alcohol==12.25f&&served.Water==14&&served.Vitamins==30.5f,"empty grog clears salted sentinel and projects water, alcohol, lime");
        byte[] raw=req.Encode();raw[NativeConsumptionWire.IntentBytes]=200;
        Assert(!NativeConsumptionWire.TryRequest(raw,out _),"unknown schema does not become vanilla");
    }

    private static void TestWideSoupUdp(string tempRoot, bool galley = false, bool vittles = false, int prefab = 156)
    {
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = false, ShareMods = false };
        using var tx = new LiteNetLibWorldTransport(10, 10000);
        Assert(tx.Start("127.0.0.1", 0, 4), "bind isolated UDP");
        using var host = new WorldServerHost(Path.Combine(tempRoot, (vittles ? "wide-vittles-udp" : galley ? "wide-galley-udp" : "wide-soup-udp") + "-" + prefab), tx, cfg,
            prelockedCheckpoints: null, standardStandaloneWorlds: true);
        using var eater = new TestUdpClient
        {
            PendingCompleteNativeConsumption = true, PendingDeckCharts = true, PendingGameBuild = "1.0.4",
            PendingClientModApis = vittles ? new[]{ new ModRegistrationRecord { ModGuid=GalleyScopedItem.Guid,ModId=GalleyScopedItem.ModId,ModVersion="1.0.80",SchemaVersion=1,Requirement=ModRequirementPolicy.ClientOptional,Flags=ModScopeWire.ScopeAwareRegistration } } : Array.Empty<ModRegistrationRecord>(),
            PendingCoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.HandTransfersV1 |
                HelloExtClientFeatures.ExactMoneyOffers | HelloExtClientFeatures.ScopedItemStreamsV1,
        };
        var player = host.Database.GetOrCreatePlayer(eater.Identity.PlayerId, "Sailor", "");
        player.HasCompletedInitialSpawn = true;
        player.SupportPos = WorldServerHost.GoldRockHandInCenter;
        BubbleControlEnvelopeMsg Event(ScopedAuthorityOp op) => eater.ReceivedAll.OfType<BubbleControlEnvelopeMsg>()
            .LastOrDefault(e => e.SubType == (ushort)op);
        void Wait(Func<bool> done) => PumpUntilAll(done, 6000, host, eater);
        eater.Connect(tx.BoundPort, cfg.WorldId, "Sailor");
        Wait(() => eater.Peer?.ConnectionState == ConnectionState.Connected);
        eater.SendHello(cfg.WorldId, "Sailor", host.Checkpoints.TemplateSha256, capabilities: galley ? new[] { new ModCapabilityEntry {
            Guid = "com.dixiecapt.sailwind.betterstoves", Version = "1.0.20", FeatureFlags = (ulong)(ModFeatures.BetterStoves | ModFeatures.GalleyPotV1 | (vittles ? ModFeatures.VittlesSoup : 0)) } } : null);
        Wait(() => eater.BootstrapEnds == 1 && Event(ScopedAuthorityOp.JoinBegin) != null);
        Assert(ScopedAuthorityWire.TryKey(Event(ScopedAuthorityOp.JoinBegin), out var key), "scope key");
        eater.Send(new ClientBootstrapReadyMsg { SessionId = key.Session, SceneLoadOk = true, AppliedBaselineTick = key.Tick });
        Wait(() => Event(ScopedAuthorityOp.JoinFence) != null);
        Assert(ScopedAuthorityWire.TryFence(Event(ScopedAuthorityOp.JoinFence), out var fence) && key.Equals(fence.Key), "exact join fence");
        eater.Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
        Wait(() => Event(ScopedAuthorityOp.LiveGranted) != null);
        var actor = host.Sessions.ById.Values.Single(p => p.PlayerId == eater.Identity.PlayerId);
        Wait(() => host.Clusterer.CurrentBubbles.Values.Any(b => b.MemberNetIds.Contains(actor.NetId)));

        if (galley) Assert((actor.ModFeatures & ModFeatures.GalleyPotV1) != 0, "scoped client negotiated the galley capability");
        var pot = HeldConsume(12156, prefab, actor.PlayerId, 2, 4);
        pot.ExtraValues = new float[] { 2, .5f, .1f, 4, 8 };
        host.Database.Items[pot.ItemId] = pot;
        var lastPublicCopy = new ItemStateMsg { InstanceId = (int)pot.ItemId, Revision = 1, Details = null };
        if (actor.PublicHands == null) actor.PublicHands = new System.Collections.Generic.List<PublicHandSample>();
        actor.PublicHands.Add(new PublicHandSample { State = lastPublicCopy });
        var stale = new NativeConsumptionWire.Request(NativeEatDrinkKind.Soup, Guid.NewGuid(), host.Database.WorldEpoch,
            actor.SessionId, 0, 1, pot.ItemId, 2, 2, 4, NativeConsumeBefore, new[] { .5f });
        eater.Peer.Send(Protocol.WriteShared(ConsumeIntent(stale)), PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
        Wait(() => ReadConsumeReceipt(eater, stale.Id, out _, out _));
        Assert(ReadConsumeReceipt(eater, stale.Id, out var refused, out _) &&
            refused == NativeConsumptionWire.Outcome.Refused && actor.LastSoupSampleMs == 0,
            "a stale-revision soup request does not reserve the player's legitimate input budget");
        if (!galley)
        {
            var unnegotiated = new NativeConsumptionWire.Request(NativeEatDrinkKind.GalleySoup, Guid.NewGuid(), host.Database.WorldEpoch,
                actor.SessionId, 0, 2, pot.ItemId, 1, 2, 4, NativeConsumeBefore, new[] { .1f });
            eater.Peer.Send(Protocol.WriteShared(ConsumeIntent(unnegotiated)), PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
            Wait(() => ReadConsumeReceipt(eater, unnegotiated.Id, out _, out _));
            Assert(ReadConsumeReceipt(eater, unnegotiated.Id, out var denied, out _) && denied == NativeConsumptionWire.Outcome.Refused &&
                pot.ItemRevision == 1 && pot.Health == 4 && actor.LastSoupSampleMs == 0 && (host.Database.RequiredDurableFeatures & DurableWorldFeatures.GalleyPotV1) == 0,
                "a peer without the negotiated capability cannot consume, spend a time budget or promote the world");
        }
        GalleyPotProfile profile = default;
        if (vittles)
        {
            Assert((actor.ModFeatures & ModFeatures.VittlesSoup) != 0, "client negotiated Vittles semantics");
            profile = new GalleyPotProfile(1, 0, 0, 0, 0, 0);
            if (prefab == 157)
            {
                var wrong = GalleyScopedItem.Pack(156, 4f, 0, new byte[]{1,5}, profile);
                var wrongStamp = new byte[9 + wrong.Length]; wrongStamp[0] = 1; wrong.CopyTo(wrongStamp,9);
                Assert(host.ModApi.TryWriteState(GalleyScopedItem.ModId,ModStateScope.Item,GalleyScopedItem.Key,Guid.Empty,pot.ItemId,"",wrongStamp,
                    ModVisibility.Public,ModWritePolicy.ScopeAuthorityOnly,true,false,out uint wrongRev), "install old, wrong-size recipe to check source identity");
                var wrongSize = new NativeConsumptionWire.Request(NativeEatDrinkKind.GalleySoup,Guid.NewGuid(),host.Database.WorldEpoch,actor.SessionId,
                    0,2,pot.ItemId,1,2,4,NativeConsumeBefore,new[]{.1f},profile.WithRevision(wrongRev));
                eater.Peer.Send(Protocol.WriteShared(ConsumeIntent(wrongSize)),PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered);
                Wait(()=>ReadConsumeReceipt(eater,wrongSize.Id,out _,out _));
                Assert(ReadConsumeReceipt(eater,wrongSize.Id,out var no,out _) && no == NativeConsumptionWire.Outcome.Refused &&
                    host.Database.Items[pot.ItemId].ItemRevision == 1 && actor.LastSoupSampleMs == 0, "another pot size cannot authorize any sip or charge time");
            }
            var model = GalleyScopedItem.Pack(prefab, 4f, 0, new byte[] { 1, 5 }, profile);
            var stamped = new byte[9+model.Length]; stamped[0]=1; model.CopyTo(stamped,9);
            Assert(host.ModApi.TryWriteState(GalleyScopedItem.ModId,ModStateScope.Item,GalleyScopedItem.Key,Guid.Empty,pot.ItemId,"",stamped,ModVisibility.Public,ModWritePolicy.ScopeAuthorityOnly,true,false,out uint v), "canonical held recipe");
            profile = profile.WithRevision(v);
            var other = new GalleyPotProfile(1, 0, 0, 0, .4f, 0, v);
            var mismatch = new NativeConsumptionWire.Request(NativeEatDrinkKind.GalleySoup,Guid.NewGuid(),host.Database.WorldEpoch,actor.SessionId,0,3,pot.ItemId,1,2,4,NativeConsumeBefore,new[] { .1f },other);
            eater.Peer.Send(Protocol.WriteShared(ConsumeIntent(mismatch)),PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered);
            Wait(() => ReadConsumeReceipt(eater,mismatch.Id,out _,out _));
            Assert(ReadConsumeReceipt(eater,mismatch.Id,out var mismatchStatus,out _) && mismatchStatus == NativeConsumptionWire.Outcome.Refused &&
                pot.ItemRevision == 1 && actor.LastSoupSampleMs == 0 && !GalleyScopedItem.VerifiedServing(stamped,prefab,3f,profile), "same revision with different serving or water basis cannot charge pot, actor or input budget");
        }
        var intent = new NativeConsumptionWire.Request(galley ? NativeEatDrinkKind.GalleySoup : NativeEatDrinkKind.Soup, Guid.NewGuid(), host.Database.WorldEpoch,
            actor.SessionId, 0, 4, pot.ItemId, 1, 2, 4, NativeConsumeBefore,
            Enumerable.Repeat(1f / 1024, NativeSoupSlice.MaxFrames).ToArray(), profile);
        if (galley) Assert(intent.IsValid, "negotiated ordinary-pot action must be encodable");
        var envelope = ConsumeIntent(intent);
        eater.Peer.Send(Protocol.WriteShared(envelope), PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
        Wait(() => ReadConsumeReceipt(eater, intent.Id, out _, out _));
        Assert(ReadConsumeReceipt(eater, intent.Id, out var status, out ulong op) &&
            status == NativeConsumptionWire.Outcome.Applied && op != 0 &&
            host.Database.Items[pot.ItemId].ItemRevision == 2 && host.Database.Items[pot.ItemId].Health == 3.5f &&
            player.Water == 40f && actor.LastSoupSampleMs != 0 && actor.SoupBudgetSeconds == .75,
            "a maximum-frame soup intent commits once and charges only the confirmed batch over the real numbered lane");
        if (galley) Assert(Math.Abs(host.Database.Items[pot.ItemId].ExtraValues[1] - .4375f) < 1e-5f, "a real Better Stoves drink keeps the same spoiled share");
        Assert(lastPublicCopy.Revision == 2 && lastPublicCopy.Details?.RecipeKind == 1 && lastPublicCopy.Details.Water == 3.5f,
            "a reconnecting observer's public hand retains the canonical soup ingredients even without an older details extension");
    }

    private static void TestSoupFrameBatch()
    {
        foreach (int fps in new[] { 60, 144, 240, 480 })
        foreach (int waitMs in new[] { 200, 350 })
        {
            var queue = new NativeSoupFrameBatch();
            var sent = new System.Collections.Generic.List<float>();
            var input = new System.Collections.Generic.List<float>();
            int ack = -1;
            for (int frame = 0; frame < 5 * fps; frame++)
            {
                bool holding = frame < 3 * fps;
                if (holding)
                {
                    float dt = (frame % 2 == 0 ? .9f : 1.1f) / fps;
                    Assert(queue.TryAppend(dt), "real input should fit while awaiting one ordered reply");
                    input.Add(dt);
                }
                if (frame >= ack && queue.ShouldFlush(holding))
                {
                    var batch = queue.Peek();
                    Assert(NativeSoupSlice.ValidFrames(batch), "every drained batch respects server bounds");
                    var req = new NativeConsumptionWire.Request(NativeEatDrinkKind.Soup, Guid.NewGuid(), 1, 21, 0,
                        1, 10156, 1, 2, 4, NativeConsumeBefore, batch);
                    var wire = new LiteNetLib.Utils.NetDataWriter();
                    NativeConsumptionWire.Wrap(NativeConsumptionWire.Intent, req.Encode()).Serialize(wire);
                    byte[] data = wire.CopyData();
                    Assert(NativeConsumptionWire.IsBoundedClientEnvelope(new ArraySegment<byte>(data)) &&
                        NativeConsumptionWire.TryRequest(req.Encode(), out var parsed) &&
                        parsed.SoupFrames.SequenceEqual(batch), "transport preserves all original time slices");
                    if (batch.Length > 16)
                    {
                        data[sizeof(ushort) + sizeof(int)] = (byte)NativeEatDrinkKind.Eat;
                        Assert(!NativeConsumptionWire.IsBoundedClientEnvelope(new ArraySegment<byte>(data)),
                            "other consumption kinds cannot use the soup envelope budget");
                    }
                    queue.Remove(batch.Length);
                    sent.AddRange(batch);
                    ack = frame + (int)Math.Ceiling(fps * waitMs / 1000d);
                }
            }
            Assert(!queue.HasFrames && sent.SequenceEqual(input), "no time slices lost or reordered at " + fps + "/" + waitMs);
        }

        var bounded = new NativeSoupFrameBatch();
        Assert(!bounded.TryAppend(float.NaN) && bounded.TryAppend(.4f) && bounded.TryAppend(.3f) &&
            !bounded.TryAppend(.31f) && bounded.Peek().SequenceEqual(new[] { .4f }),
            "exact next complete slices, no speculative time growth while a reply is stuck");
        bounded.Remove(1);
        Assert(bounded.Peek().SequenceEqual(new[] { .3f }), "deferred slices survive into the following batch");
    }

    private static void TestLegacySoupWal(string tempRoot)
    {
        Guid actor = Guid.NewGuid();
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = false, ShareMods = false };
        string world = Path.Combine(tempRoot, "legacy-soup-v2");
        using var host = new WorldServerHost(world, new NullTransport(), cfg,
            prelockedCheckpoints: null, standardStandaloneWorlds: true);
        host.Database.GetOrCreatePlayer(actor, "Legacy soup", "");
        var pot = HeldConsume(12116, 156, actor, 2, 4);
        pot.ExtraValues = new float[] { 2, 0, .1f, 4, 8 };
        var store = new NativeConsumptionWal(host.WalTx);
        WalRecord BuildV2(int frames)
        {
            var req = new NativeConsumptionWire.Request(NativeEatDrinkKind.Soup, Guid.NewGuid(), host.Database.WorldEpoch,
                21, 0, 1, pot.ItemId, 1, 2, 4, NativeConsumeBefore, Enumerable.Repeat(.125f / frames, frames).ToArray());
            byte[] raw = req.Encode();
            Assert(NativeConsumptionRules.TrySettle(req, actor, pot, out var item, out var vitals), "legacy fixture");
            byte[] reply = NativeConsumptionWire.EncodeResult(req, NativeConsumptionWire.Outcome.Applied,
                NativeConsumptionWal.Project(req.Epoch, 1, item), vitals).Payload;
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write((byte)2); writer.Write((byte)raw.Length); writer.Write(raw);
            WorldDatabase.WriteItem(writer, pot, 7);
            return new WalRecord { OperationId = 1, PlayerId = actor, ClientRequestGuid = req.Id,
                UtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Facts = stream.ToArray(),
                Receipt = raw.Concat(reply).ToArray() };
        }
        bool rejected = false;
        try { store.ApplyReplay(BuildV2(17)); }
        catch (InvalidDataException) { rejected = true; }
        Assert(rejected && !host.Database.Items.ContainsKey(pot.ItemId), "v2 cannot widen and apply a new-format request");
        store.ApplyReplay(BuildV2(16));
        Assert(host.Database.Items[pot.ItemId].Health == 3.75f, "v2 codec keeps supported existing soup rows readable");
    }

    private static void TestSoupRules()
    {
        Guid actor = Guid.NewGuid(); var pot = HeldConsume(10156, 156, actor, 2, 4);
        pot.ExtraValues = new float[] { 2, 0, .1f, 4, 8 };
        var req = new NativeConsumptionWire.Request(NativeEatDrinkKind.Soup, Guid.NewGuid(), 1, 21, 0, 1,
            pot.ItemId, 1, 2, 4, NativeConsumeBefore, new[] { .125f, .125f });
        Assert(NativeConsumptionWire.TryRequest(req.Encode(), out var decoded) &&
            decoded.SoupFrames.SequenceEqual(req.SoupFrames), "bounded typed frame durations round trip");
        Assert(!NativeConsumptionWire.TryRequest(req.Encode().Take(req.Encode().Length - 1).ToArray(), out _) &&
            !NativeSoupSlice.ValidFrames(new[] {.3f, .3f}) && !NativeSoupSlice.ValidFrames(new[] {float.NaN}) &&
            !NativeSoupSlice.ValidFrames(Enumerable.Repeat(.001f, NativeSoupSlice.MaxFrames + 1).ToArray()), "invalid sequences refused");
        Assert(NativeConsumptionRules.TrySettle(decoded, actor, pot, out var item, out var vitals) &&
            item.ItemRevision == 2 && item.Placement == ItemPlacementKind.PlayerHand && item.ExtraValues[2] == .1f &&
            pot.Health == 4 && item.Health == 3.5f && item.Amount == 1.75f && item.ExtraValues[0] == 1.75f &&
            item.ExtraValues[3] == 3.5f && item.ExtraValues[4] == 7f &&
            vitals.Water == 40f && vitals.Food == 40f + .25f * 1.5f * 1.125f &&
            vitals.Protein == 51.125f && vitals.Vitamins == 50.5625f, "verified recipe and needs changed together");
        var projection = NativeConsumptionWal.Project(1, 72, item);
        Assert(NativeConsumptionWire.TryItem(NativeConsumptionWire.EncodeItem(projection).Payload, out var pr) &&
            pr.SoupExtras.SequenceEqual(item.ExtraValues), "both playing and queued observers have the whole recipe");
        var reply = NativeConsumptionWire.EncodeResult(req, NativeConsumptionWire.Outcome.Applied, pr, vitals);
        Assert(NativeConsumptionWire.TryResult(reply.Payload, out _, out _, out _, out var potAck, out var ownerAck) &&
            potAck.SoupExtras.SequenceEqual(item.ExtraValues) && ownerAck.Food == vitals.Food,
            "private acknowledgement has complete recipe and private needs");
        Assert(!NativeConsumptionRules.TrySettle(decoded, Guid.NewGuid(), pot, out _, out _), "cannot drink another hand");
        float w = .1f, cooked = .3f; var extras = new[] { .1f, .39f, .1f, 2f, 3f };
        Assert(NativeSoupSlice.Drain(ref w, ref cooked, extras, NativeConsumeBefore, new[] {.4f}, out var last) &&
            w == 0 && cooked == 0 && extras[0] == 0 && last.Water == 36 && last.Food == 40.45f,
            "last sip retains empty vessel, evaluates cooked/spoiled ratio after draining, uses no zero denominator");
        w = 4; cooked = 1; extras = new[] {0f,1f,0f,0f,0f };
        Assert(NativeSoupSlice.Drain(ref w, ref cooked, extras, NativeConsumeBefore, new[] {.125f}, out var bad) &&
            bad.Food < NativeConsumeBefore.Food && bad.Water > NativeConsumeBefore.Water &&
            bad.Water < NativeConsumeBefore.Water + 2.5f, "verified spoiled recipe changes hydration and food");
    }
}
