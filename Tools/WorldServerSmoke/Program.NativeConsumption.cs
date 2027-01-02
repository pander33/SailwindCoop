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
    private static void RunNativeConsumptionTests(string tempRoot)
    {
        Test("Standalone gameplay accepts only the current complete profile; old worlds remain untouched", () => TestStandardStandaloneConsumption(tempRoot));
        Test("Galley pot: first sip promotes the disk, survives post-flush crash and gives one receipt", () => TestSoupWal(tempRoot, true));
        Test("Galley pot: Vittles recipe, grog and legacy feature absence keep their own semantics", TestGalleyProfiles);
        Test("Galley big pot: #157 typed serving preserves native ingredient data and excludes special cookware", TestBigPotCodec);
        Test("Galley big pot: #157 serves across real UDP only with its own recipe", () => TestWideSoupUdp(tempRoot, true, true, 157));
        Test("Galley big pot: #157 survives uncertain WAL flush and retains exactly one receipt", () => TestSoupWal(tempRoot, true, 157));
        Test("Soup survives an uncertain flush as one recipe and one private effect", () => TestSoupWal(tempRoot));
        Test("Soup input keeps real frames under 200-350ms acknowledgements at 60-480 FPS", TestSoupFrameBatch);
        Test("Galley hand scope: lone holder and same-bubble peer retain exact server recipe authority and revision", () => TestGalleyDirectHandOwner(tempRoot));
        Test("Vittles item binding follows two distant groups through handoff, restart and late join", () => TestGalleyItemGroups(tempRoot));
        Test("Vittles item binding has an exact prefab-checked portable codec for late joins", TestGalleyItemCodec);
        Test("Vittles native recipes: stable native IDs, real scoped rows, owner projection and native reimport", TestNativeVittlesProjection);
        Test("Vittles native recipes: direct bowl and mug extra fields; changed overlay and packed slices fail closed",TestNativeVittlesDirectFields);
        Test("Vittles item binding excludes legacy authorities before or after a recipe-only restart", () => TestGalleyAdmission(tempRoot));
        string oldVittlesReader = Environment.GetEnvironmentVariable("SAILWIND_VITTLES_BASELINE_DLL");
        if (!string.IsNullOrEmpty(oldVittlesReader)) Test("Vittles item binding fences the previous actual server before WAL replay and after checkpoint", () => TestGalleyOldBinary(tempRoot, oldVittlesReader));
        Test("Galley pot: portable JSON cannot drop a scoped Vittles recipe or serving receipt; full pack preserves both", () => TestGalleyPortablePolicy(tempRoot));
        Test("Galley pot: negotiated consumption over scoped UDP preserves the remaining spoiled share", () => TestWideSoupUdp(tempRoot, true));
        Test("Galley pot: a live Vittles client must match the persisted serving profile, not just its revision", () => TestWideSoupUdp(tempRoot, true, true));
        Test("A full soup batch commits over real scoped Dedicated UDP", () => TestWideSoupUdp(tempRoot));
        Test("Soup replays the original 16-frame WAL and rejects a wide v2 row", () => TestLegacySoupWal(tempRoot));
        Test("Strange mushroom lost reply, partial restart, private projection and fixed expiry", () => TestStrangeMushroomLostResult(tempRoot));
        Test("Strange mushroom sampling is bounded, change-driven and submits its final zero", TestMushroomSampleCadence);
        Test("Real loopback: mushroom departure keeps exact completion and ordinary needs with or without the last periodic packet",
            () => TestMushroomFinalDepartureUdp(tempRoot));
        Test("A second mushroom replies with the increment and replays its exact typed preimage", () => TestStackedMushroomReplay(tempRoot));
        Test("Soup uses verified per-frame vanilla effects, bounded recipe wire and no side effects on refusal", TestSoupRules);
        Test("Native consumption negotiation, exact vanilla recipes and stamped departure", TestNativeConsumptionWire);
        Test("Vanilla strange mushroom and elixirs: pinned recipes, seven outcomes, receipt and replay", () => TestNativeSpecialMeals(tempRoot));
        Test("Real loopback: either order of consume and departure preserves one atomic pair", () => TestNativeConsumptionUdp(tempRoot));
        Test("Native food uses salting from the ordered operation result before consuming", () => TestNativeSaltBeforeEat(tempRoot));
        Test("Crate sausage: a correlated refusal repairs 17 vs 16 with or without a leader", () =>
        {
            TestNativeRevisionRepair(tempRoot, false);
            TestNativeRevisionRepair(tempRoot, true);
        });
        Test("Leader hand and its intent must name one tracked revision", () =>
        {
            TestLeaderHandRevisionPair(tempRoot, 10, 11, 12, false); // entry behind the gate
            TestLeaderHandRevisionPair(tempRoot, 10, 6, 10, false);  // entry behind the server seed
            TestLeaderHandRevisionPair(tempRoot, 10, 12, 12, true);  // entry raised, unchanged scalars
            TestLeaderHandRevisionPair(tempRoot, 10, 13, 13, true);  // entry raised, then a semantic change
        });
        Test("Native coconut must be registered before Eat; stale and duplicate pickups never replace items", () => TestFirstCoconutPickup(tempRoot));
        Test("Native consumption WAL recovers both effects, including an uncheckpointed bottle", () => TestNativeConsumptionCrash(tempRoot));
        Test("Native consumption replay clears the exact stale belt slot for food and a surviving bottle", () => TestNativeConsumeBeltReplay(tempRoot));
        Test("Native consumption diagnostics report exact WAL/rule refusal reasons and throttle server logs", () => TestNativeConsumptionDiagnostics(tempRoot));
    }

    private static readonly ConsumeVitals NativeConsumeBefore = new ConsumeVitals(40, 35, 40, 50, 50, 0);

    private static ServerConfig NativeConsumeConfig(string world) => new ServerConfig
    {
        WorldId = world, Port = 0, UseRealStarterWorld = false, ShareMods = false,
        DurableCommandWorld = true, DurableNativeConsumptionV1 = true, CheckpointIntervalSeconds = 600,
    };

    private static NativeConsumptionWire.Request EatDrink(NativeEatDrinkKind kind, ulong epoch,
        ulong session, ulong observed, uint seq, ItemRecord item) =>
        new NativeConsumptionWire.Request(kind, Guid.NewGuid(), epoch, session, observed, seq,
            item.ItemId, item.ItemRevision, item.Amount, item.Health, NativeConsumeBefore);

    private static ItemRecord HeldConsume(uint id, int prefab, Guid actor, float amount, float health) => new ItemRecord
    {
        ItemId = id, PrefabIndex = prefab, HolderPlayerId = actor, Placement = ItemPlacementKind.PlayerHand, IsSold = true,
        AccessMode = ItemAccessMode.Personal, OwnerPlayerId = actor, Amount = amount, Health = health,
        LocalPos = WorldServerHost.GoldRockHandInCenter, LastConfirmedPos = WorldServerHost.GoldRockHandInCenter,
    };

    private static PlayerCharacterStateMsg ConsumeSample(ulong world, uint session, ulong op, uint seq,
        float food = 40, float water = 35) => new PlayerCharacterStateMsg
    {
        ConsumeEpoch = world, ConsumeSession = session, ConsumeOperation = op, ConsumeSequence = seq,
        Food = food, Water = water, Sleep = 40, Protein = 50, Vitamins = 50, ReputationGeneration = 42,
    };

    private static BubbleControlEnvelopeMsg ConsumeIntent(NativeConsumptionWire.Request req) =>
        NativeConsumptionWire.Wrap(NativeConsumptionWire.Intent, req.Encode());

    private static void TestNativeConsumptionWire()
    {
        AssertLayoutRefused(() => DurableWorldLayout.Encode(DurableWorldFeatures.RescueV1 | DurableWorldFeatures.NativeConsumptionV1));
        byte[] marker = DurableWorldLayout.Encode(DurableWorldFeatures.NativeConsumptionV1);
        Assert(System.Text.Encoding.ASCII.GetString(marker) == "WST8\nNATIVE-CONSUMPTION-1\n" &&
            DurableWorldLayout.Decode(marker) == DurableWorldFeatures.NativeConsumptionV1 &&
            WalJournal.RequiredFeatureFor(WalOpKind.NativeConsumptionV1) == DurableWorldFeatures.NativeConsumptionV1,
            "required WAL kind cannot be written against a legacy or featureless WST8 marker");
        foreach (byte mode in new byte[] { 0, 1 })
        {
            var ack = new HelloExtAckMsg { Mode = mode, WorldEpoch = 1, NativeConsumptionV1 = true, HandTransfersV1 = true };
            Assert(Protocol.ReadBody(MsgType.HelloExtAck, new NetDataReader(WriteBare(ack))) is HelloExtAckMsg parsed &&
                parsed.NativeConsumptionV1 && parsed.HandTransfersV1,
                "CAP1 announces support in the challenge and confirms it in the authenticated acknowledgement");
        }

        Assert(!NativeConsumptionWire.IsRequestItemReady(10001, 0) &&
            !NativeConsumptionWire.IsRequestItemReady(0, 1) &&
            !NativeConsumptionWire.IsRequestItemReady(int.MaxValue, 1) &&
            !NativeConsumptionWire.IsRequestItemReady(10001, uint.MaxValue) &&
            NativeConsumptionWire.IsRequestItemReady(10001, 1),
            "an unconfirmed belt or crate identity cannot start a consume the wire would refuse");
        Assert(NativeConsumptionWire.CanApplyHolderScalars(0, 0) &&
            !NativeConsumptionWire.CanApplyHolderScalars(2, 0) &&
            !NativeConsumptionWire.CanApplyHolderScalars(2, 1) &&
            NativeConsumptionWire.CanApplyHolderScalars(2, 2) &&
            NativeConsumptionWire.CanApplyHolderScalars(2, 3),
            "legacy State/Drop scalar gate requires the server's consume revision without fencing placement");
        float dropAmount = 10f, dropHealth = 1f;
        Assert(NativeConsumptionWire.MaskReplicaScalars(2, 2, 0f, 0f, ref dropAmount, ref dropHealth) &&
            dropAmount == 0f && dropHealth == 0f,
            "an equal-revision Drop preserves the emptied cup while normal item ordering can still confirm placement");
        dropAmount = 1f; dropHealth = 3f;
        Assert(!NativeConsumptionWire.MaskReplicaScalars(2, 3, 0f, 0f, ref dropAmount, ref dropHealth) &&
            dropAmount == 1f && dropHealth == 3f, "a genuinely newer refill can update cup scalars again");
        var queuedCup = new SpawnObjectMsg { InstanceId = 10119, PrefabIndex = 101, Revision = 8, NativeConsumeRevision = 8 };
        var laterPose = new SpawnObjectMsg { InstanceId = 10119, PrefabIndex = 101, Revision = 8, Tick = 2, Amount = 1, Health = 1 };
        NativeConsumptionWire.CarryPendingSpawnScalarFence(queuedCup, laterPose);
        Assert(laterPose.Amount == 0 && laterPose.Health == 0 && laterPose.NativeConsumeRevision == 8 && laterPose.Tick == 2,
            "a newer pose for a pending public cup cannot restore pre-drink scalars");
        var refill = new SpawnObjectMsg { InstanceId = 10119, PrefabIndex = 101, Revision = 9, Amount = 1, Health = 3 };
        NativeConsumptionWire.CarryPendingSpawnScalarFence(laterPose, refill);
        Assert(refill.Amount == 1 && refill.Health == 3 && refill.NativeConsumeRevision == 8,
            "a newer real refill can replace the queued scalar values");
        var different = new SpawnObjectMsg { InstanceId = 10119, PrefabIndex = 102, Revision = 8, Amount = 1, Health = 1 };
        NativeConsumptionWire.CarryPendingSpawnScalarFence(queuedCup, different);
        Assert(different.Amount == 1 && different.Health == 1 && different.NativeConsumeRevision == 0,
            "pending metadata must stay keyed to the exact prefab identity");
        Assert(Protocol.ReadBody(MsgType.SpawnObject, new NetDataReader(WriteBare(laterPose))) is SpawnObjectMsg readCup &&
            readCup.NativeConsumeRevision == 0 && readCup.Revision == 8, "the pending fence changes no wire format");

        Guid actor = Guid.NewGuid();
        var bread = HeldConsume(10120, 43, actor, 1f, 2f);
        var eat = EatDrink(NativeEatDrinkKind.Eat, 1, 21, 0, 1, bread);
        byte[] bytes = eat.Encode();
        Assert(NativeConsumptionWire.TryRequest(bytes, out var decoded) && decoded.Id == eat.Id &&
            !NativeConsumptionWire.TryRequest(bytes.Take(bytes.Length - 1).ToArray(), out _) &&
            !NativeConsumptionWire.TryRequest(bytes.Concat(new byte[] { 0 }).ToArray(), out _),
            "native input has exact bounded wire length");
        Assert(NativeConsumptionRules.TrySettle(decoded, actor, bread, out var gone, out var afterMeal, out string okReason) &&
            okReason == null &&
            gone.Placement == ItemPlacementKind.Tombstone && gone.ItemRevision == 2 && afterMeal.Food == 67 &&
            afterMeal.Water == 35 && bread.Health == 2 && bread.Placement == ItemPlacementKind.PlayerHand,
            "bread native calories and retirement are planned without side effects");
        var inCrate = bread.Clone(); inCrate.Placement = ItemPlacementKind.Container; inCrate.ParentItemId = 999u;
        Assert(!NativeConsumptionRules.TrySettle(decoded, actor, inCrate, out _, out _, out string placeReason) &&
            placeReason == "not-in-hand(place=Container)",
            "TrySettle reports exact placement refusal reason");
        var staleRev = bread.Clone(); staleRev.ItemRevision = 9;
        Assert(!NativeConsumptionRules.TrySettle(decoded, actor, staleRev, out _, out _, out string revReason) &&
            revReason == "rev-mismatch(srv=9,req=1)",
            "TrySettle reports exact revision mismatch reason");
        var burnt = HeldConsume(10128, 46, actor, 2.2f, 2f);
        Assert(NativeConsumptionRules.TrySettle(EatDrink(NativeEatDrinkKind.Eat, 1, 21, 0, 1, burnt), actor, burnt,
                out var burntGone, out var afterBurnt, out string burntReason) &&
            burntReason == null && burntGone.Placement == ItemPlacementKind.Tombstone && burntGone.Health == 0f &&
            afterBurnt.Food == NativeConsumeBefore.Food && afterBurnt.Water == NativeConsumeBefore.Water &&
            afterBurnt.Protein == NativeConsumeBefore.Protein && afterBurnt.Vitamins == NativeConsumeBefore.Vitamins,
            "fully burnt food at vanilla CookableFood 2.2 clamp is edible with zero nutritional gain");
        var overCook = HeldConsume(10130, 46, actor, 2.21f, 2f);
        Assert(!NativeConsumptionRules.TrySettle(EatDrink(NativeEatDrinkKind.Eat, 1, 21, 0, 1, overCook), actor, overCook, out _, out _, out string overReason) &&
            overReason == "invalid-cook-amount(2.21)",
            "TrySettle still rejects cook amounts above vanilla 2.2 clamp");
        var badCook = HeldConsume(10129, 41, actor, 2.5f, 3f);
        Assert(!NativeConsumptionRules.TrySettle(EatDrink(NativeEatDrinkKind.Eat, 1, 21, 0, 1, badCook), actor, badCook, out _, out _, out string cookReason) &&
            cookReason == "invalid-cook-amount(2.5)",
            "TrySettle reports exact invariant cook-amount refusal reason");
        var salted = HeldConsume(10121, 31, actor, 1f, 2f);
        salted.ExtraValues[2] = 1;
        Assert(NativeConsumptionRules.TrySettle(EatDrink(NativeEatDrinkKind.Eat, 1, 21, 0, 2, salted), actor, salted,
            out _, out var fish) && fish.Food == 62.5f && fish.Protein == 62 && fish.Water == 20,
            "fish and salt use the verified native coefficients");

        var cup = HeldConsume(10122, 101, actor, 10f, 1f);
        Assert(NativeConsumptionRules.TrySettle(EatDrink(NativeEatDrinkKind.Drink, 1, 21, 0, 3, cup), actor, cup,
            out var empty, out var coffee) && empty.Amount == 0 && empty.Health == 0 && coffee.Water == 45 &&
            coffee.Sleep == 50 && empty.Placement == ItemPlacementKind.PlayerHand, "last coffee unit empties rather than retires cup");
        // Exact hydration, wakefulness and alcohol effects from Sailwind 1.0.4 Liquids.
        (int Water, int Sleep, int Alcohol)[] liquidEffects =
        {
            (10, 0, 0), (4, 0, 18), (6, 0, 12), (6, 0, 12), (6, 0, 12),
            (8, 0, 6), (8, 0, 6), (8, 0, 6), (-10, 0, 0),
            (10, 10, 0), (10, 4, 0), (10, 6, 0), (10, -4, 0),
        };
        for (int liquid = 1; liquid <= liquidEffects.Length; liquid++)
        {
            var bottle = HeldConsume((uint)(10200 + liquid), 101, actor, liquid, 2f);
            var expected = liquidEffects[liquid - 1];
            Assert(NativeConsumptionRules.TrySettle(EatDrink(NativeEatDrinkKind.Drink, 1, 21, 3, 4, bottle),
                    actor, bottle, out var remaining, out var hydrated) &&
                remaining.Health == 1 && remaining.Amount == liquid && remaining.HolderPlayerId == actor &&
                hydrated.Food == NativeConsumeBefore.Food &&
                hydrated.Water == NativeConsumeBefore.Water + expected.Water &&
                hydrated.Sleep == NativeConsumeBefore.Sleep + expected.Sleep &&
                hydrated.Alcohol == NativeConsumeBefore.Alcohol + expected.Alcohol,
                "one serving of vanilla liquid " + liquid + " keeps its flavour and the exact native effects");
        }
        var mushroom = HeldConsume(10123, 48, actor, 1, 2);
        Assert(!NativeConsumptionRules.TrySettle(EatDrink(NativeEatDrinkKind.Eat, 1, 21, 0, 4, mushroom), actor, mushroom,
            out _, out _), "strange mushroom's tobacco effect is not guessed");
        var terminal = ConsumeSample(1, 21, 72, 12);
        Assert(CharacterDepartureWire.TryRead(new NetDataReader(CharacterDepartureWire.Write(terminal)), out var departure) &&
            departure.ConsumeEpoch == 1 && departure.ConsumeSession == 21 && departure.ConsumeOperation == 72 &&
            departure.ConsumeSequence == 12 && departure.RecoveryEpoch == 0 && departure.ReputationGeneration == 0,
            "terminal wire preserves only the typed needs fence, not a reputation override");
        Assert(NativeConsumptionWire.TrySample(NativeConsumptionWire.EncodeSample(terminal).Payload, out var periodic) &&
            periodic.ReputationGeneration == 42 && periodic.ConsumeOperation == 72,
            "periodic fence preserves existing reputation generation");
    }

    private static byte[] WriteBare(INetMessage msg)
    {
        var writer = new NetDataWriter();
        msg.Serialize(writer);
        return writer.CopyData();
    }

    private static void TestNativeConsumptionUdp(string tempRoot)
    {
        var cfg = NativeConsumeConfig("native-consumption-udp");
        string world = Path.Combine(tempRoot, cfg.WorldId);
        using var tx = new LiteNetLibWorldTransport(10, 10000);
        Assert(tx.Start("127.0.0.1", 0, 4), "bind isolated native consumption UDP");
        using var host = new WorldServerHost(world, tx, cfg);
        using var consumer = NewConsumer();
        using var observer = NewConsumer();
        SpawnSelectMsg Pick(SpawnOptionsMsg _) => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 };
        JoinInteractiveClient(host, tx.BoundPort, cfg, consumer, "Eater", Pick);
        JoinInteractiveClient(host, tx.BoundPort, cfg, observer, "Observer", Pick, consumer);
        PumpUntilAll(() => host.PlayingCount == 2 &&
            host.Clusterer.CurrentBubbles.Values.Any(b => b.MemberNetIds.Count == 2), 5000, host, consumer, observer);
        Assert(consumer.ReceivedAll.OfType<HelloExtAckMsg>().Count(a => a.NativeConsumptionV1) == 2,
            "real 1.0.4 capability negotiation completes");
        WorldClientSession Actor() => host.Sessions.ById.Values.Single(p => p.PlayerId == consumer.Identity.PlayerId);
        var actor = Actor();
        var record = host.Database.Players[actor.PlayerId];
        ulong epoch = host.Database.WorldEpoch;
        var bread = HeldConsume(10940, 43, record.PlayerId, 1f, 2f);
        host.Database.Items[bread.ItemId] = bread;

        void Send(TestUdpClient client, INetMessage msg) =>
            client.Peer.Send(Protocol.WriteShared(msg), PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
        void Depart(TestUdpClient c, PlayerCharacterStateMsg terminal)
        {
            c.Peer.Disconnect(CharacterDepartureWire.Write(terminal));
            c.Net.Stop(sendDisconnectMessages: false);
        }

        // Periodic sample and terminal both arrive before the (now orphaned) intent.
        var lost = EatDrink(NativeEatDrinkKind.Eat, epoch, actor.SessionId, 0, 1, bread);
        Send(consumer, NativeConsumptionWire.EncodeSample(ConsumeSample(epoch, actor.SessionId, 0, 1)));
        PumpUntilAll(() => record.Food == 40, 2000, host, consumer, observer);
        uint firstSession = actor.SessionId;
        Depart(consumer, ConsumeSample(epoch, firstSession, 0, 2, 39, 34));
        PumpUntilAll(() => host.PlayingCount == 1, 5000, host, observer);
        SendConsumeOnMock(host, firstSession, ConsumeIntent(lost));
        Assert(record.Food == 39 && record.Water == 34 && bread.Health == 2 &&
            bread.Placement != ItemPlacementKind.Tombstone && !host.Receipts.TryGet(actor.PlayerId, lost.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out _),
            "departed pre-action snapshot retained, with no phantom eaten food");

        using var resumed = NewConsumer(consumer.Identity);
        JoinReturningClient(host, tx.BoundPort, cfg, resumed, "Eater", observer);
        PumpUntilAll(() => host.PlayingCount == 2 &&
            host.Clusterer.CurrentBubbles.Values.Any(b => b.MemberNetIds.Count == 2), 5000, host, resumed, observer);
        actor = Actor();
        bread.Placement = ItemPlacementKind.PlayerHand;
        bread.HolderPlayerId = record.PlayerId;
        var committed = EatDrink(NativeEatDrinkKind.Eat, epoch, actor.SessionId, 0, 1, bread);
        var stale = ConsumeSample(epoch, actor.SessionId, 0, 1, 40, 35);
        Send(resumed, ConsumeIntent(committed));
        Send(resumed, NativeConsumptionWire.EncodeSample(stale));
        PumpUntilAll(() => host.Database.Items[bread.ItemId].Placement == ItemPlacementKind.Tombstone &&
            ReadConsumeReceipt(resumed, committed.Id, out _, out _), 5000, host, resumed, observer);
        Assert(ReadConsumeReceipt(resumed, committed.Id, out var status, out ulong op) &&
            status == NativeConsumptionWire.Outcome.Applied && op != 0 && record.Food == 67 && record.Water == 35,
            "the late pre-action periodic packet cannot undo either side of one commit");
        PumpUntilAll(() => observer.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Any(e =>
            e.SubType == NativeConsumptionWire.PublicItem && NativeConsumptionWire.TryItem(e.Payload, out var item) &&
            item.Item == bread.ItemId && item.Retired), 3000, host, resumed, observer);
        Assert(observer.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().All(e => e.SubType != NativeConsumptionWire.Result),
            "observers receive only the scoped item delta");
        ulong after = host.Database.LastOperationId;
        int previous = resumed.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Count(e => e.SubType == NativeConsumptionWire.Result);
        Send(resumed, ConsumeIntent(committed));
        PumpUntilAll(() => resumed.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Count(e => e.SubType == NativeConsumptionWire.Result) > previous,
            5000, host, resumed, observer);
        Assert(host.Database.LastOperationId == after && record.Food == 67, "an exact duplicate returns the receipt, never another effect");

        // A terminal with the pre-receipt fence can travel after the consume
        // frame even if the Unity thread never projected its acknowledgement.
        Depart(resumed, ConsumeSample(epoch, actor.SessionId, 0, 2));
        PumpUntilAll(() => host.PlayingCount == 1, 5000, host, observer);
        Assert(record.Food == 67 && host.Database.Items[bread.ItemId].Placement == ItemPlacementKind.Tombstone,
            "commit precedes terminal; disconnect must retain both effects");
        host.DrainAndSave();
        host.Dispose();
        using var restart = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(restart.Database.RequiresNativeConsumption && restart.Database.Players[record.PlayerId].Food == 67 &&
            restart.Database.Items[bread.ItemId].Placement == ItemPlacementKind.Tombstone,
            "restart after a stale terminal reads the paired outcome");
    }

    private static TestUdpClient NewConsumer(ClientIdentity identity = null) =>
        new TestUdpClient(identity) { PendingCoreFeatures = HelloExtClientFeatures.NativeConsumptionV1, PendingGameBuild = "1.0.4" };

    private static bool ReadConsumeReceipt(TestUdpClient client, Guid id, out NativeConsumptionWire.Outcome status, out ulong op)
    {
        foreach (var e in client.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Where(e => e.SubType == NativeConsumptionWire.Result))
            if (NativeConsumptionWire.TryResult(e.Payload, out Guid read, out _, out status, out var item, out _) && read == id)
            { op = item.Operation; return true; }
        status = default; op = 0; return false;
    }

    private static void SendConsumeOnMock(WorldServerHost host, uint session, BubbleControlEnvelopeMsg env) =>
        host.OnPacketReceived(session, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, env.Type,
            new ArraySegment<byte>(WriteBare(env)));

    private static void TestNativeRevisionRepair(string tempRoot, bool leaderless)
    {
        var cfg = NativeConsumeConfig("native-revision-" + (leaderless ? "vacant" : "active"));
        var identity = IdentityCrypto.GenerateIdentity();
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), tx, cfg);
        const uint sid = 31, id = 986926305;
        var player = host.Database.GetOrCreatePlayer(identity.PlayerId, "Sailor", "");
        var shore = player.SupportPos = WorldServerHost.GoldRockHandInCenter;
        uint net = AuthenticateModClient(host, tx, sid, identity, "Sailor", null, out bool rejected,
            gameVersion: "1.0.4", coreFeatures: HelloExtClientFeatures.NativeConsumptionV1);
        Assert(!rejected && net != 0, "native admission");
        host.Tick(host.ClockMs + 2000);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(net));
        var source = host.Database.Items[id] = HeldConsume(id, 41, identity.PlayerId, 1, 2);
        source.HolderPlayerId = Guid.Empty;
        source.Placement = ItemPlacementKind.Container;
        source.ParentItemId = 1008;
        source.ItemRevision = 15;
        host.Database.Items[1008] = new ItemRecord { ItemId = 1008, PrefabIndex = 91,
            Placement = ItemPlacementKind.WorldShore, LocalPos = shore, LocalRot = Quaternion.identity, IsSold = true };
        ulong epoch = host.Database.WorldEpoch;
        var proposed = source.Clone();
        proposed.ItemRevision = 17;
        NativeConsumptionWire.ItemProjection Refuse(NativeConsumptionWire.Request request)
        {
            tx.Sent.Clear();
            SendConsumeOnMock(host, sid, ConsumeIntent(request));
            var result = tx.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg)
                .OfType<BubbleControlEnvelopeMsg>().Single(m => m.SubType == NativeConsumptionWire.Result);
            Assert(NativeConsumptionWire.TryResult(result.Payload, out var key, out var session, out var status,
                out var hint, out _) && status == NativeConsumptionWire.Outcome.Refused && key == request.Id && session == sid &&
                result.Payload.Length == NativeConsumptionWire.EncodeResult(request, status).Payload.Length,
                "ordinary protocol-156 refusal has no committed operation");
            return hint;
        }
        Assert(Refuse(EatDrink(NativeEatDrinkKind.Eat, epoch, sid, 0, 1, proposed)).Item == 0,
            "a container is not a hand and cannot supply a revision repair");
        SendModWireMsg(host, sid, new ItemStateMsg { InstanceId = (int)id, PrefabIndex = 41,
            Revision = 16, Tick = 60, HolderNetId = net, Frame = CoordFrame.World,
            BoatIndex = ushort.MaxValue, Pos = shore, Rot = Quaternion.identity, Sold = true,
            Amount = 1, Health = 2, Details = new ItemDetails { HasFood = true } });
        Assert(source.Placement == ItemPlacementKind.PlayerHand && source.ParentItemId == 0 &&
            source.ItemRevision == 16 && source.HolderPlayerId == identity.PlayerId, "leader publishes withdrawal");
        if (leaderless)
        {
            bubble.LeaderNetId = 0;
            host.Sessions.TryGetByNetId(net, out var session);
            session.Routing.IsBubbleLeader = false;
        }
        uint seq = 2;
        source.ItemRevision = 18;
        Assert(Refuse(EatDrink(NativeEatDrinkKind.Eat, epoch, sid, 0, seq++, proposed)).Item == 0,
            "a server hand ahead of the client must not emit an upward revision hint");
        source.ItemRevision = 16;

        source.Nailed = true;
        Assert(Refuse(EatDrink(NativeEatDrinkKind.Eat, epoch, sid, 0, seq++, proposed)).Item == 0,
            "a nailed hand cannot emit a revision repair hint");
        source.Nailed = false;

        source.MissionIndex = 2;
        Assert(Refuse(EatDrink(NativeEatDrinkKind.Eat, epoch, sid, 0, seq++, proposed)).Item == 0,
            "a mission-bound hand cannot emit a revision repair hint");
        source.MissionIndex = -1;

        source.NativeSocket = NativeSocketKind.VanillaLamp;
        Assert(Refuse(EatDrink(NativeEatDrinkKind.Eat, epoch, sid, 0, seq++, proposed)).Item == 0,
            "a socket-mounted hand cannot emit a revision repair hint");
        source.NativeSocket = NativeSocketKind.None;

        source.NativeWall = new NativeWallMountMark();
        Assert(Refuse(EatDrink(NativeEatDrinkKind.Eat, epoch, sid, 0, seq++, proposed)).Item == 0,
            "a wall-mounted hand cannot emit a revision repair hint");
        source.NativeWall = null;

        var stale = EatDrink(NativeEatDrinkKind.Eat, epoch, sid, 0, seq++, proposed);
        float food = player.Food;
        var repair = Refuse(stale);
        bool Accept(uint tracked, uint gate, uint seed, uint consumed, int prefab = 41) =>
            NativeConsumptionWire.CanReconcileHand(stale, repair, prefab, tracked, seed, gate, consumed);
        var upwardHint = new NativeConsumptionWire.ItemProjection(epoch, 0, id, 18, 41, 1, 2, false);
        var equalHint = new NativeConsumptionWire.ItemProjection(epoch, 0, id, 17, 41, 1, 2, false);
        Assert(!NativeConsumptionWire.CanReconcileHand(stale, upwardHint, 41, 17, 15, 16, 0) &&
            !NativeConsumptionWire.CanReconcileHand(stale, equalHint, 41, 17, 15, 16, 0),
            "CanReconcileHand rejects upward (18 vs 17) and equal (17 vs 17) revision hints");
        Assert(repair.Revision == 16 && Accept(17, 16, 15, 0) && Accept(17, 17, 15, 0) && !Accept(18, 16, 15, 0) &&
            !Accept(17, 18, 15, 0) && !Accept(17, 16, 17, 0) && !Accept(17, 16, 15, 17) &&
            !Accept(17, 16, 15, 0, 43) && !NativeConsumptionWire.CanReconcileHand(stale, default, 41, 17, 15, 16, 0) &&
            player.Food == food && source.Health == 2 && source.ItemRevision == 16,
            "only a still-current speculative revision is repairable, with no side effects on refusal");
        proposed.ItemRevision = repair.Revision;
        var retry = EatDrink(NativeEatDrinkKind.Eat, epoch, sid, 0, seq++, proposed);
        SendConsumeOnMock(host, sid, ConsumeIntent(retry));
        float fed = player.Food;
        SendConsumeOnMock(host, sid, ConsumeIntent(retry));
        Assert(fed > NativeConsumeBefore.Food && player.Food == fed &&
            host.Database.Items[id].Placement == ItemPlacementKind.Tombstone && host.Database.Items[id].ItemRevision == 17,
            "a new intent spends the committed hand once even when the acknowledgement is replayed");
    }

    // The leader publishes its hand and names a revision in the intent that follows.
    // Server custody accepts the pair only when both use the same tracked revision.
    private static void TestLeaderHandRevisionPair(string tempRoot, uint server, uint published, uint requested, bool accepted)
    {
        var cfg = NativeConsumeConfig("native-hand-pair-" + server + "-" + published + "-" + requested);
        var identity = IdentityCrypto.GenerateIdentity();
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), tx, cfg);
        const uint sid = 31, id = 986926306;
        var player = host.Database.GetOrCreatePlayer(identity.PlayerId, "Sailor", "");
        var shore = player.SupportPos = WorldServerHost.GoldRockHandInCenter;
        uint net = AuthenticateModClient(host, tx, sid, identity, "Sailor", null, out bool rejected,
            gameVersion: "1.0.4", coreFeatures: HelloExtClientFeatures.NativeConsumptionV1);
        Assert(!rejected && net != 0, "native admission");
        host.Tick(host.ClockMs + 2000);
        var loose = host.Database.Items[id] = HeldConsume(id, 41, identity.PlayerId, 1, 2);
        loose.HolderPlayerId = Guid.Empty;
        loose.Placement = ItemPlacementKind.WorldShore;
        loose.LocalPos = shore;
        loose.ItemRevision = server;
        SendModWireMsg(host, sid, new ItemStateMsg { InstanceId = (int)id, PrefabIndex = 41,
            Revision = published, Tick = 60, HolderNetId = net, Frame = CoordFrame.World,
            BoatIndex = ushort.MaxValue, Pos = shore, Rot = Quaternion.identity, Sold = true,
            Amount = 1, Health = 2, Details = new ItemDetails { HasFood = true } });
        var eaten = loose.Clone();
        eaten.ItemRevision = requested;
        SendConsumeOnMock(host, sid, ConsumeIntent(
            EatDrink(NativeEatDrinkKind.Eat, host.Database.WorldEpoch, sid, 0, 1, eaten)));
        Assert((host.Database.Items[id].Placement == ItemPlacementKind.Tombstone) == accepted,
            "hand at " + published + " and intent at " + requested + " over server revision " + server);
    }

    private static void TestNativeSaltBeforeEat(string tempRoot)
    {
        var cfg = NativeConsumeConfig("native-salted-consume");
        var identity = IdentityCrypto.GenerateIdentity();
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), tx, cfg);
        const uint sid = 31, id = 10049, op = 9;
        var player = host.Database.GetOrCreatePlayer(identity.PlayerId, "Sailor", "");
        var shore = WorldServerHost.GoldRockHandInCenter;
        player.SupportPos = shore;
        uint net = AuthenticateModClient(host, tx, sid, identity, "Sailor", null, out bool rejected,
            gameVersion: "1.0.4", coreFeatures: HelloExtClientFeatures.NativeConsumptionV1);
        Assert(!rejected && net != 0, "accepted native world");
        host.Tick(host.ClockMs + 2000);
        var source = HeldConsume(id, 31, identity.PlayerId, 1, 3);
        host.Database.Items[id] = source;
        var state = new ItemStateMsg
        {
            InstanceId = (int)id, PrefabIndex = source.PrefabIndex, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
            Pos = shore, Rot = Quaternion.identity, CargoPort = -1, InventorySlot = -1, HolderNetId = net,
            Amount = source.Amount, Health = source.Health, Sold = true, Revision = 2,
            Requester = net, RequestId = op, Details = new ItemDetails { HasFood = true, Salted = 1 }
        };
        var salt = new ItemOperationResultMsg { Actor = net, OperationId = op, Changed = new[] { state } };
        void Send(byte channel = PeerExt.InteractiveChannel) =>
            host.OnPacketReceived(sid, channel, DeliveryMethod.ReliableOrdered, salt.Type,
                new ArraySegment<byte>(WriteBare(salt)));

        salt.Status = ItemOperationBody.PartialFault;
        Send();
        salt.Status = ItemOperationBody.Applied;
        state.HolderNetId = 0;
        Send();
        state.HolderNetId = net;
        state.Health = 2;
        Send();
        state.Health = 3;
        Send(PeerExt.MarketChannel);
        Assert(source.ItemRevision == 1 && source.ExtraValues[2] == 0, "unconfirmed, wrong-lane, or custody-changing operations cannot advance salt");
        Send();
        Assert(source.ItemRevision == 2 && source.ExtraValues[2] == 1 && source.HolderPlayerId == identity.PlayerId,
            "verified salt result advances canonical recipe without a later item stream sample");
        state.Details.Salted = 0;
        Send();
        Assert(source.ExtraValues[2] == 1, "same-revision echo cannot revert the canonical salt amount");
        ulong epoch = host.Database.WorldEpoch;
        SendConsumeOnMock(host, sid, NativeConsumptionWire.EncodeSample(ConsumeSample(epoch, sid, 0, 1)));
        SendConsumeOnMock(host, sid, ConsumeIntent(EatDrink(NativeEatDrinkKind.Eat, epoch, sid, 0, 1, source)));
        Assert(host.Database.Items[id].Placement == ItemPlacementKind.Tombstone && player.Food == 62.5f && player.Water == 20,
            "Eat after salting uses both verified changes rather than buffering or eating the unsalted recipe");
    }
    private static void TestFirstCoconutPickup(string tempRoot)
    {
        var cfg = NativeConsumeConfig("native-coconut-first-pickup");
        var identity = IdentityCrypto.GenerateIdentity();
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), tx, cfg);
        const uint sid = 31, id = 10049, other = 10050, rev = 5;
        var player = host.Database.GetOrCreatePlayer(identity.PlayerId, "Sailor", "");
        var shore = WorldServerHost.GoldRockHandInCenter;
        player.SupportPos = shore;
        uint net = AuthenticateModClient(host, tx, sid, identity, "Sailor", null, out bool rejected,
            gameVersion: "1.0.4", coreFeatures: HelloExtClientFeatures.NativeConsumptionV1);
        Assert(!rejected && net != 0, "accepted native world");
        host.Tick(host.ClockMs + 2000);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(net));
        Assert(bubble.LeaderNetId == net, "the native publisher is the current leader");
        ulong epoch = host.Database.WorldEpoch;
        SendConsumeOnMock(host, sid, NativeConsumptionWire.EncodeSample(ConsumeSample(epoch, sid, 0, 1)));
        var source = HeldConsume(id, 49, identity.PlayerId, 0, 3);
        source.ItemRevision = rev;
        SendConsumeOnMock(host, sid, ConsumeIntent(EatDrink(NativeEatDrinkKind.Eat, epoch, sid, 0, 1, source)));
        Assert(!host.Database.Items.ContainsKey(id) && player.Food == 40, "eat alone cannot create a missing source");

        void Pickup(uint item, uint bubbleEpoch, Vector3 pos) => SendConsumeOnMock(host, sid,
            NativeConsumptionWire.EncodeCoconutPickup(bubble.BubbleId, bubbleEpoch, item, rev, pos, Quaternion.identity));
        Pickup(id, bubble.BubbleEpoch + 1, shore);
        Pickup(id, bubble.BubbleEpoch, shore + new Vector3(30, 0, 0));
        Assert(!host.Database.Items.ContainsKey(id), "stale and far-away adoption cannot create a record");
        var foreign = HeldConsume(other, 49, Guid.NewGuid(), 0, 2);
        host.Database.Items[other] = foreign;
        Pickup(other, bubble.BubbleEpoch, shore);
        Assert(ReferenceEquals(host.Database.Items[other], foreign) && foreign.Health == 2,
            "a known coconut's holder and scalars are never overwritten");

        Pickup(id, bubble.BubbleEpoch, shore);
        Assert(host.Database.Items.TryGetValue(id, out var adopted) && adopted.PrefabIndex == 49 &&
            adopted.Placement == ItemPlacementKind.PlayerHand && adopted.HolderPlayerId == identity.PlayerId &&
            adopted.ItemRevision == rev && adopted.Health == 3, "the exact pickup creates a canonical held coconut");
        SendConsumeOnMock(host, sid, ConsumeIntent(EatDrink(NativeEatDrinkKind.Eat, epoch, sid, 0, 2, source)));
        Assert(host.Database.Items[id].Health < 3 && player.Food > 40,
            "native settlement accepts the actual pickup and changes both item and food");
        float remaining = host.Database.Items[id].Health;
        Pickup(id, bubble.BubbleEpoch, shore);
        Assert(host.Database.Items[id].Health == remaining, "duplicate adoption cannot refill or resurrect a coconut");
    }

    private static void TestNativeConsumeBeltReplay(string tempRoot)
    {
        var cfg = NativeConsumeConfig("native-consumption-belt-crash");
        var world = Path.Combine(tempRoot, cfg.WorldId);
        Guid actor = Guid.NewGuid(), priorOwner = Guid.NewGuid();
        const uint breadId = 10948, bottleId = 10949, anotherItem = 10950;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var player = host.Database.GetOrCreatePlayer(actor, "Sailor", "");
            var other = host.Database.GetOrCreatePlayer(priorOwner, "Other sailor", "");
            var bread = HeldConsume(breadId, 43, priorOwner, 1, 2);
            var bottle = HeldConsume(bottleId, 55, actor, 1, 2);
            var remaining = HeldConsume(anotherItem, 55, actor, 1, 2);
            bread.Placement = bottle.Placement = remaining.Placement = ItemPlacementKind.PlayerBelt;
            other.BeltItemIds[0] = breadId; bread.SlotKey = 0;
            player.BeltItemIds[0] = bottleId; bottle.SlotKey = 0;
            player.BeltItemIds[1] = anotherItem; remaining.SlotKey = 1;
            host.Database.Items[breadId] = bread;
            host.Database.Items[bottleId] = bottle;
            host.Database.Items[anotherItem] = remaining;
            Assert(host.WriteEmbeddedCheckpoint() != null, "save exact private belt preimages");
            bread.Placement = bottle.Placement = ItemPlacementKind.PlayerHand;
            bread.HolderPlayerId = actor; bread.OwnerPlayerId = actor;
            bread.SlotKey = bottle.SlotKey = 0;
            other.BeltItemIds[0] = player.BeltItemIds[0] = 0;

            var store = new NativeConsumptionWal(host.WalTx);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var eat = EatDrink(NativeEatDrinkKind.Eat, host.Database.WorldEpoch, 21, 0, 1, bread);
            Assert(store.TryCommit(actor, eat, bread, now, out ulong eaten, out _, out _, out _), "commit food after unsaved trade and withdrawal");
            var drink = EatDrink(NativeEatDrinkKind.Drink, host.Database.WorldEpoch, 21, eaten, 2, bottle);
            Assert(store.TryCommit(actor, drink, bottle, now + 1, out _, out _, out _, out _), "commit one sip while owning the bottle in hand");
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(world, new NullTransport(), cfg,
            prelockedCheckpoints: null, offlineMaintenanceMode: true))
        {
            Assert(host.ReplayedWalRecords == 2 &&
                host.Database.Players[actor].BeltItemIds[0] == 0 && host.Database.Players[priorOwner].BeltItemIds[0] == 0 &&
                host.Database.Players[actor].BeltItemIds[1] == anotherItem &&
                host.Database.Items[breadId].Placement == ItemPlacementKind.Tombstone &&
                host.Database.Items[bottleId].Placement == ItemPlacementKind.PlayerHand &&
                host.Database.Items[bottleId].HolderPlayerId == actor && host.Database.Items[bottleId].Health == 1,
                "replay changes only references to the consumed and still-held item, not unrelated belt cargo");
        }
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(host.Database.Players[actor].BeltItemIds[0] == 0 &&
                host.Database.Items[bottleId].Placement == ItemPlacementKind.WorldShore &&
                host.Database.Items[bottleId].HolderPlayerId == Guid.Empty && host.Database.Items[bottleId].Health == 1,
                "normal startup releases the offline hand at the last confirmed shore position without recreating a belt bottle");
        }
    }

    private static void TestNativeConsumptionCrash(string tempRoot)
    {
        var cfg = NativeConsumeConfig("native-consumption-crash");
        var supports = HelloExtClientFeatures.NativeConsumptionV1;
        string world = Path.Combine(tempRoot, cfg.WorldId);
        var identity = IdentityCrypto.GenerateIdentity();
        const uint sid = 31, bottleId = 10941, uncommittedFoodId = 10942;
        var tx = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(world, tx, cfg))
        {
            AuthenticateModClient(host, tx, 30, IdentityCrypto.GenerateIdentity(), "Old", null, out bool rejected, gameVersion: "1.0.4");
            Assert(rejected, "legacy consumers cannot mutate a required-feature world");
            AuthenticateModClient(host, tx, 29, IdentityCrypto.GenerateIdentity(), "Old game", null, out rejected,
                gameVersion: "1.0.3", coreFeatures: supports);
            Assert(rejected, "a known but different native game does not qualify");
            var player = host.Database.GetOrCreatePlayer(identity.PlayerId, "Sailor", "");
            player.SupportPos = WorldServerHost.GoldRockHandInCenter;
            uint netId = AuthenticateModClient(host, tx, sid, identity, "Sailor", null, out rejected,
                gameVersion: "1.0.4", coreFeatures: supports);
            Assert(!rejected && netId != 0, "qualify the new typed feature");
            host.Tick(host.ClockMs + 2000);
            ulong worldEpoch = host.Database.WorldEpoch;
            SendConsumeOnMock(host, sid, NativeConsumptionWire.EncodeSample(ConsumeSample(worldEpoch, sid, 0, 1)));
            Assert(player.Water == 35 && player.Food == 40, "baseline notes have no pending item effect");

            var uncommitted = HeldConsume(uncommittedFoodId, 43, identity.PlayerId, 1, 2);
            uncommitted.HolderPlayerId = Guid.Empty;
            uncommitted.Placement = ItemPlacementKind.WorldShore;
            host.Database.Items[uncommittedFoodId] = uncommitted;
            Assert(host.WriteEmbeddedCheckpoint() != null, "save the detached baseline before the bottle pickup");
            var refused = EatDrink(NativeEatDrinkKind.Eat, worldEpoch, sid, 0, 1, uncommitted);
            SendConsumeOnMock(host, sid, ConsumeIntent(refused));
            uncommitted.HolderPlayerId = identity.PlayerId;
            uncommitted.Placement = ItemPlacementKind.PlayerHand;
            SendConsumeOnMock(host, sid, ConsumeIntent(refused));
            Assert(player.Food == 40 && host.Database.Items[uncommittedFoodId].Health == 2,
                "the reliable retry of a refused action cannot eat after its placement later changes");

            var bottle = HeldConsume(bottleId, 55, identity.PlayerId, 1, 2);
            host.Database.Items[bottleId] = bottle; // This valid runtime pickup is newer than the checkpoint.
            var drink = EatDrink(NativeEatDrinkKind.Drink, worldEpoch, sid, 0, 2, bottle);
            host.Wal.AfterFrameFlushForTest = () => throw new IOException("injected termination before in-memory consume apply");
            SendConsumeOnMock(host, sid, ConsumeIntent(drink));
            Assert(host.RequiresStorageRecovery && player.Water == 35 && host.Database.Items[bottleId].Health == 2,
                "one flushed frame has not published either effect in memory");
            host.SimulateCrashDispose();
        }
        using (var restored = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(restored.ReplayedWalRecords > 0 && restored.Database.Players[identity.PlayerId].Water == 45 &&
                restored.Database.Items[bottleId].Health == 1 && restored.Database.Items[bottleId].Amount == 1 &&
                restored.Database.Items[uncommittedFoodId].Health == 2 && restored.Database.Players[identity.PlayerId].Food == 40,
                "replay restores only both confirmed effects, including an item absent from the previous checkpoint");
        }
        AssertLayoutRefused(() =>
        {
            using var invalid = new WorldServerHost(world, new NullTransport(), new ServerConfig
                { WorldId = cfg.WorldId, DurableNativeConsumptionV1 = false, UseRealStarterWorld = false });
        });
    }

    private static void TestNativeConsumptionDiagnostics(string tempRoot)
    {
        var cfg = NativeConsumeConfig("native-consume-diagnostics");
        var identity = IdentityCrypto.GenerateIdentity();
        var tx = new ModApiSmokeTransport();
        var logs = new System.Collections.Generic.List<string>();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), tx, cfg);
        host.LogSink = msg => logs.Add(msg);

        const uint sid = 41, itemId = 10991;
        var player = host.Database.GetOrCreatePlayer(identity.PlayerId, "Snook\nTest", "");
        player.SupportPos = WorldServerHost.GoldRockHandInCenter;
        uint net = AuthenticateModClient(host, tx, sid, identity, "Snook\nTest", null, out bool rejected,
            gameVersion: "1.0.4", coreFeatures: HelloExtClientFeatures.NativeConsumptionV1);
        Assert(!rejected && net != 0, "diagnostics client accepted");
        host.Tick(host.ClockMs + 2000);
        ulong epoch = host.Database.WorldEpoch;
        long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Direct NativeConsumptionWal.TryCommit refusal reasons.
        var wal = new NativeConsumptionWal(host.WalTx);
        var sausage = HeldConsume(itemId, 41, identity.PlayerId, 1f, 3f);
        host.Database.Items[itemId] = sausage;
        var req = EatDrink(NativeEatDrinkKind.Eat, epoch, sid, 0, 1, sausage);
        var wrongEpoch = EatDrink(NativeEatDrinkKind.Eat, epoch + 1, sid, 0, 1, sausage);
        Assert(!wal.TryCommit(identity.PlayerId, wrongEpoch, sausage, utc, out _, out _, out _, out _, out string rEpoch) &&
            rEpoch == "epoch-mismatch", "TryCommit reports epoch-mismatch");
        Assert(!wal.TryCommit(Guid.NewGuid(), req, sausage, utc, out _, out _, out _, out _, out string rPlayer) &&
            rPlayer == "missing-player", "TryCommit reports missing-player");
        var detachedClone = sausage.Clone();
        Assert(!wal.TryCommit(identity.PlayerId, req, detachedClone, utc, out _, out _, out _, out _, out string rInst) &&
            rInst == "item-instance-changed", "TryCommit reports item-instance-changed");
        var inCrate = sausage.Clone(); inCrate.Placement = ItemPlacementKind.Container; inCrate.ParentItemId = 777u;
        host.Database.Items[itemId] = inCrate;
        Assert(!wal.TryCommit(identity.PlayerId, req, inCrate, utc, out _, out _, out _, out _, out string rPlace) &&
            rPlace == "not-in-hand(place=Container)", "TryCommit propagates TrySettle placement refusal reason");
        host.Database.Items[itemId] = sausage;
        Assert(wal.TryCommit(identity.PlayerId, req, sausage, utc, out _, out _, out _, out _, out string rOk) && rOk == null,
            "TryCommit succeeds with null refusalReason on valid item");
        var freshCopy = HeldConsume(itemId, 41, identity.PlayerId, 1f, 3f);
        host.Database.Items[itemId] = freshCopy;
        Assert(!wal.TryCommit(identity.PlayerId, req, freshCopy, utc, out _, out _, out _, out _, out string rDup) &&
            rDup == "duplicate-receipt", "TryCommit reports duplicate-receipt");

        // WorldServerHost refusal logging + throttling + player-name sanitization.
        logs.Clear();
        host.Database.Items.Remove(itemId);
        var missingReq1 = EatDrink(NativeEatDrinkKind.Eat, epoch, sid, 0, 2, sausage);
        var missingReq2 = EatDrink(NativeEatDrinkKind.Eat, epoch, sid, 0, 3, sausage);
        SendConsumeOnMock(host, sid, ConsumeIntent(missingReq1));
        SendConsumeOnMock(host, sid, ConsumeIntent(missingReq2));
        int missingLogs = logs.Count(l => l.Contains("[Consumption] Refused") && l.Contains("missing-item"));
        Assert(missingLogs == 1, "repeat identical refusals within 2.5s are throttled to one log line");
        Assert(logs.Any(l => l.Contains("\"Snook Test\"") && !l.Contains('\n')),
            "refusal log sanitizes control characters in player name");
        host.Tick(host.CurrentLogicMsExternal() + 3000);
        var missingReq3 = EatDrink(NativeEatDrinkKind.Eat, epoch, sid, 0, 4, sausage);
        SendConsumeOnMock(host, sid, ConsumeIntent(missingReq3));
        Assert(logs.Count(l => l.Contains("[Consumption] Refused") && l.Contains("missing-item")) == 2,
            "same refusal logs again after 2.5s throttle window expires");
    }
}
