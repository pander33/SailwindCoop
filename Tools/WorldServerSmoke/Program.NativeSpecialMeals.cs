using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestMushroomSampleCadence()
    {
        var cadence = new NativeMushroomSampleCadence();
        cadence.Sent(0, 0f, 0f); // Standard 12-second task or manual flush immediately before eating.
        Assert(!cadence.TryPlan(0, 0f, .5f) && !cadence.TryPlan(42, 69f, 1.24f) &&
            cadence.TryPlan(42, 61f, 1.25f), "observe promptly, but leave at least the server's one-second gap");
        cadence.Sent(42, 61f, 1.25f);
        Assert(!cadence.TryPlan(42, 61f, 2.5f), "a paused or unchanged native queue does not generate traffic");
        Assert(cadence.TryPlan(42, 40f, 2.5f) && !cadence.TryPlan(42, 39f, 2.51f),
            "even a failed scene/transport attempt schedules a bounded retry");
        Assert(cadence.TryPlan(42, 30f, 3.75f), "unsent progress can retry");
        cadence.Sent(42, 30f, 3.75f);
        Assert(!cadence.TryPlan(42, 0, 4.99f) && cadence.TryPlan(42, 0f, 5f),
            "the last native slice schedules one explicit zero at the same bounded cadence");
        var terminal = new PlayerCharacterStateMsg();
        cadence.StampDepartureCompletion(terminal, 0);
        Assert(terminal.MushroomOperation == 0, "positive progress is not a completion witness");
        cadence.Sent(42, 0f, 5f);
        cadence.Sent(0, 0f, 15f);
        cadence.StampDepartureCompletion(terminal, 43);
        Assert(terminal.MushroomOperation == 0, "an older zero cannot substitute for a newer active operation");
        cadence.StampDepartureCompletion(terminal, 0);
        Assert(terminal.MushroomOperation == 42 && terminal.MushroomRemaining == 0,
            "a quiet ordinary packet does not discard the exact departure completion");
        Assert(!cadence.TryPlan(42, 0f, 20f) && cadence.TryPlan(43, 69f, 20f),
            "normal packets do not rearm the completed dose, but a new committed operation can");
    }

    private static void TestMushroomFinalDepartureUdp(string tempRoot)
    {
        foreach (bool delivered in new[] { false, true })
        {
            var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = false, ShareMods = false };
            using var tx = new LiteNetLibWorldTransport(10, 10000);
            Assert(tx.Start("127.0.0.1", 0, 4), "bind isolated mushroom-departure UDP");
            using var host = new WorldServerHost(Path.Combine(tempRoot, "mushroom-departure-" + delivered), tx, cfg,
                prelockedCheckpoints: null, standardStandaloneWorlds: true);
            using var eater = new TestUdpClient
            {
                PendingCompleteNativeConsumption = true, PendingDeckCharts = true, PendingGameBuild = "1.0.4",
                PendingCoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                    HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.HandTransfersV1 |
                    HelloExtClientFeatures.ExactMoneyOffers | HelloExtClientFeatures.ScopedItemStreamsV1,
            };
            var player = host.Database.GetOrCreatePlayer(eater.Identity.PlayerId, "Sailor", "");
            player.HasCompletedInitialSpawn = true;
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = WorldServerHost.GoldRockHandInCenter;
            BubbleControlEnvelopeMsg Event(ScopedAuthorityOp op) => eater.ReceivedAll.OfType<BubbleControlEnvelopeMsg>()
                .LastOrDefault(e => e.SubType == (ushort)op);
            void Wait(Func<bool> done) => PumpUntilAll(done, 6000, host, eater);
            void Send(INetMessage msg) =>
                eater.Peer.Send(Protocol.WriteShared(msg), PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);

            eater.Connect(tx.BoundPort, cfg.WorldId, "Sailor");
            Wait(() => eater.Peer?.ConnectionState == ConnectionState.Connected);
            eater.SendHello(cfg.WorldId, "Sailor", host.Checkpoints.TemplateSha256);
            Wait(() => eater.BootstrapEnds == 1 && Event(ScopedAuthorityOp.JoinBegin) != null);
            Assert(ScopedAuthorityWire.TryKey(Event(ScopedAuthorityOp.JoinBegin), out var key), "scope key");
            eater.Send(new ClientBootstrapReadyMsg { SessionId = key.Session, SceneLoadOk = true, AppliedBaselineTick = key.Tick });
            Wait(() => Event(ScopedAuthorityOp.JoinFence) != null);
            Assert(ScopedAuthorityWire.TryFence(Event(ScopedAuthorityOp.JoinFence), out var fence) && key.Equals(fence.Key),
                "exact departure fixture join fence");
            eater.Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            Wait(() => Event(ScopedAuthorityOp.LiveGranted) != null);
            var actor = host.Sessions.ById.Values.Single(p => p.PlayerId == player.PlayerId);
            Wait(() => host.Clusterer.CurrentBubbles.Values.Any(b => b.MemberNetIds.Contains(actor.NetId)));

            ulong epoch = host.Database.WorldEpoch;
            var mushroom = HeldConsume(12109, 48, player.PlayerId, 1, 3f);
            host.Database.Items[mushroom.ItemId] = mushroom;
            var intent = EatDrink(NativeEatDrinkKind.StrangeMushroom, epoch, actor.SessionId, 0, 1, mushroom);
            Send(ConsumeIntent(intent));
            Wait(() => ReadConsumeReceipt(eater, intent.Id, out _, out _));
            Assert(ReadConsumeReceipt(eater, intent.Id, out var status, out ulong op) &&
                status == NativeConsumptionWire.Outcome.Applied && op != 0, "playable mushroom committed on the native lane");

            var progress = ConsumeSample(epoch, actor.SessionId, op, 1);
            progress.MushroomOperation = op;
            progress.MushroomRemaining = 7f;
            Send(NativeConsumptionWire.EncodeSample(progress));
            Wait(() => host.Database.ReadMushroomDose(player.PlayerId).Remaining == 7f);
            var finalPeriodic = ConsumeSample(epoch, actor.SessionId, op, 2);
            finalPeriodic.MushroomOperation = op;
            var cadence = new NativeMushroomSampleCadence();
            cadence.Sent(op, progress.MushroomRemaining, 1.25f);
            cadence.Sent(op, finalPeriodic.MushroomRemaining, 2.5f);
            if (delivered)
            {
                Send(NativeConsumptionWire.EncodeSample(finalPeriodic));
                Wait(() => !host.Database.ReadMushroomDose(player.PlayerId).IsActive);
            }
            // Otherwise no periodic packet reaches the host: only LiteNetLib's
            // immediate terminal datagram survives the close.
            ulong before = host.Database.LastOperationId;
            var terminal = ConsumeSample(epoch, actor.SessionId, op, 3, 73f, 64f);
            terminal.TobaccoGreen = 17f;
            terminal.TobaccoBlack = 23f;
            cadence.StampDepartureCompletion(terminal, 0);
            eater.Peer.Disconnect(CharacterDepartureWire.Write(terminal));
            eater.Net.Stop(sendDisconnectMessages: false);
            Wait(() => host.PlayingCount == 0);

            Assert(!host.Database.ReadMushroomDose(player.PlayerId).IsActive &&
                !JoinBootstrapCodec.Decode(host.Database.BuildJoinBootstrapRaw(player.PlayerId, 100)).MushroomDose.IsActive,
                "terminal clears only the matching dose and does not restore it after rejoin");
            Assert(player.Food == 73f && player.Water == 64f &&
                player.TobaccoGreen == 17f && player.TobaccoBlack == 23f &&
                host.Database.LastOperationId == before + (delivered ? 0u : 1u),
                "terminal always saves normal private needs; already delivered completion does not journal twice");
        }
    }

    private static void TestStrangeMushroomLostResult(string tempRoot)
    {
        Guid actor = Guid.NewGuid();
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = false, ShareMods = false };
        string world = Path.Combine(tempRoot, "lost-mushroom-result");
        // Qualify the staged bit without changing the shipped RequiredFeatures.
        var features = DurableWorldFeatures.NativeConsumptionV1 | DurableWorldFeatures.CompleteNativeConsumptionV1 |
            DurableWorldFeatures.StrangeMushroomDeliveryV1;
        using (var seed = new CheckpointWriter(world))
        {
            seed.AcquireWorldLock();
            seed.CreateFreshDurableCommandLayout(features);
            seed.EnsureTemplate();
            var db = WorldDatabase.CreateDefault(cfg.WorldId);
            db.InitializeDurableCommandWorld(features);
            seed.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        }
        WorldServerHost Open() => new WorldServerHost(world, new NullTransport(), cfg);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long committedAt = now - 10 * 60 * 1000L; // An undelivered result survived a long load/restart.
        ulong committed = 0;
        NativeConsumptionWire.Request request = default;
        var mushroom = HeldConsume(12108, 48, actor, 1, 3f);
        using (var host = Open())
        {
            var player = host.Database.GetOrCreatePlayer(actor, "Mushroom", "");
            player.TobaccoGreen = 4;
            player.TobaccoBlack = 8;
            host.Database.Items[mushroom.ItemId] = mushroom;
            Assert(host.WriteEmbeddedCheckpoint() != null, "before the player's use");
            request = EatDrink(NativeEatDrinkKind.StrangeMushroom, host.Database.WorldEpoch, 21, 0, 1, mushroom);
            var store = new NativeConsumptionWal(host.WalTx);
            Assert(store.TryCommit(actor, request, mushroom, committedAt, out committed, out _, out _, out var reply) &&
                NativeConsumptionWire.GetMushroomChange(reply) == 2, "commit even though the result will not get to the player");
            host.SimulateCrashDispose();
        }
        using (var host = Open())
        {
            var player = host.Database.Players[actor];
            Assert(host.ReplayedWalRecords > 0 && host.Database.Items[mushroom.ItemId].Placement == ItemPlacementKind.Tombstone &&
                player.Food == 49 && player.Protein == 52 && player.Vitamins == 53,
                "the ordinary meal effects survive independently of result delivery");
            var dose = host.Database.ReadMushroomDose(actor);
            Assert(dose.Operation == committed && dose.Remaining == 69 && !dose.HasBeenObserved &&
                dose.RecoverAt(now).IsActive && player.TobaccoGreen == 4 && player.TobaccoBlack == 8,
                "after ten minutes, a lost result and server restart leave the full unobserved queue recoverable");
            Assert(host.Receipts.TryGet(actor, request.Id, now, out var cached) &&
                NativeConsumptionWal.TryRecall(cached, request, out var recalled) &&
                NativeConsumptionWire.TryResult(recalled, out _, out _, out _, out var item, out _) &&
                item.Operation == committed && host.Database.ReadMushroomDose(actor).Remaining == 69,
                "the original receipt is acknowledged without creating another dose");
            var bootstrap = JoinBootstrapCodec.Decode(host.Database.BuildJoinBootstrapRaw(actor, 100));
            Assert(bootstrap.MushroomDose.Operation == committed && bootstrap.MushroomDose.Remaining == 69 &&
                !bootstrap.MushroomDose.HasBeenObserved && !host.Database.ReadMushroomDose(actor).HasBeenObserved,
                "publishing a private bootstrap does not mark its pending dose as delivered");
            Assert(!JoinBootstrapCodec.Decode(host.Database.BuildJoinBootstrapRaw(Guid.NewGuid(), 100)).MushroomDose.IsActive,
                "an observer cannot see the owner's pending effect");
            Assert(host.WriteEmbeddedCheckpoint() != null &&
                CheckpointWriter.TryLoadLatestValidReadOnly(world, out var savedUnobserved, out _, out _) &&
                savedUnobserved.GetRecoverableMushroom(actor, now).Remaining == 69 &&
                !savedUnobserved.ReadMushroomDose(actor).HasBeenObserved,
                "a verified backup retains the unobserved flag and the exact still-pending amount");

            var progress = ConsumeSample(host.Database.WorldEpoch, 23, 0, 1);
            ulong unobservedHead = host.Database.LastOperationId;
            int playerReceipts = host.Receipts.Count;
            Assert(!host.AcceptMushroomProgress(actor, progress, now) && !host.Database.ReadMushroomDose(actor).HasBeenObserved,
                "a snapshot without the authenticated dose id cannot expire or acknowledge an undelivered operation");
            progress.MushroomOperation = committed + 1;
            progress.MushroomRemaining = 69;
            Assert(!host.AcceptMushroomProgress(actor, progress, now) && host.Database.LastOperationId == unobservedHead,
                "a different operation cannot mark the dose as observed");
            progress.MushroomOperation = committed;
            progress.TobaccoGreen = 4; progress.TobaccoBlack = 8; progress.Sleep = 40;
            Assert(host.AcceptMushroomProgress(actor, progress, now) &&
                host.Database.LastOperationId == unobservedHead + 1 &&
                host.Database.ReadMushroomDose(actor).RecoverUntilUtcMs == now + NativeMushroomDose.RecoveryGraceMs + 6900 &&
                host.AcceptMushroomProgress(actor, progress, now + 1000) && host.Database.LastOperationId == unobservedHead + 1,
                "the first unchanged owner sample starts the timer once; duplicates do not extend it");
            progress.MushroomRemaining = 49;
            var bytes = NativeConsumptionWire.EncodeSample(progress).Payload;
            Assert(NativeConsumptionWire.TrySample(bytes, out var decoded) &&
                decoded.MushroomOperation == committed && decoded.MushroomRemaining == 49, "ordered sample carries private progress");
            var departure = new LiteNetLib.Utils.NetDataReader(CharacterDepartureWire.Write(progress));
            Assert(CharacterDepartureWire.TryRead(departure, out var terminal) &&
                terminal.MushroomOperation == committed && terminal.MushroomRemaining == 49, "terminal preserves the same progress");
            decoded.TobaccoGreen = 23; decoded.TobaccoBlack = 27; decoded.Sleep = 39.29f; // Native ramp + both decays.
            host.Economy.ObserveScopedPrivateJoin();
            ulong before = host.Database.LastOperationId;
            uint revision = host.Database.DomainRevision;
            Assert(host.AcceptMushroomProgress(actor, decoded, now + 2000) &&
                host.Database.LastOperationId == before + 1 &&
                host.AcceptMushroomProgress(actor, decoded, now + 2010) &&
                host.Database.LastOperationId == before + 1 && host.Receipts.Count == playerReceipts,
                "same progress commits a private queue+meter row only once without evicting gameplay receipts");
            Assert(host.Economy.TryAdvanceScopedPrivateJoinCut(Guid.NewGuid(), ref before, ref revision),
                "accepted progress does not invalidate another actor's immutable bootstrap");
            Assert(host.Database.CloneSnapshot().ReadMushroomDose(actor).Remaining == 49,
                "checkpoint clones retain the private queue");
            // Power loss before a new checkpoint, with only the verified progress WAL row durable.
            host.SimulateCrashDispose();
        }
        using (var host = Open())
        {
            var partial = JoinBootstrapCodec.Decode(host.Database.BuildJoinBootstrapRaw(actor, 101));
            var again = JoinBootstrapCodec.Decode(host.Database.BuildJoinBootstrapRaw(actor, 102));
            var dose = host.Database.ReadMushroomDose(actor);
            Assert(partial.Player.TobaccoGreen == 23 && partial.Player.TobaccoBlack == 27 &&
                partial.MushroomDose.Remaining == 49 && again.MushroomDose.Remaining == 49 &&
                partial.MushroomDose.RecoverUntilUtcMs == now + NativeMushroomDose.RecoveryGraceMs + 6900 &&
                partial.MushroomDose.RecoverUntilUtcMs == again.MushroomDose.RecoverUntilUtcMs,
                "rejoins only replace the remaining queue and never renew its fixed deadline");
            Assert(host.Receipts.Snapshot().Count(r => r.OpKind == (ushort)WalOpKind.NativeConsumptionV1) == 1 &&
                host.Receipts.TryGet(actor, request.Id, now, out _),
                "replaying server progress retains only the original client-facing receipt");
            Assert(host.WriteEmbeddedCheckpoint() != null &&
                CheckpointWriter.TryLoadLatestValidReadOnly(world, out var saved, out _, out _) &&
                saved.ReadMushroomDose(actor).Remaining == 49 && saved.Players[actor].TobaccoGreen == 23,
                "checkpoint and backup reader retain the exact atomic progress pair");
            var forged = ConsumeSample(host.Database.WorldEpoch, 24, 0, 1);
            forged.MushroomOperation = committed; forged.MushroomRemaining = 69;
            Assert(!host.AcceptMushroomProgress(actor, forged, now + 3000) &&
                !host.Database.GetRecoverableMushroom(actor, dose.RecoverUntilUtcMs).IsActive,
                "stale queue cannot grow and expiry is a hard cutoff");
            var ordinary = ConsumeSample(host.Database.WorldEpoch, 24, 0, 2);
            Assert(!host.IsMushroomQueueCompletion(actor, ordinary) &&
                !host.AcceptMushroomProgress(actor, ordinary, now + 3000) &&
                host.AcceptMushroomProgress(actor, ordinary, dose.RecoverUntilUtcMs) &&
                host.Database.ReadMushroomDose(actor).Remaining == 49,
                "an ordinary character packet cannot clear or fast-forward a pending mushroom, even after expiry");
            forged.MushroomRemaining = 0;
            Assert(host.IsMushroomQueueCompletion(actor, forged) &&
                !host.IsMushroomQueueCompletion(Guid.NewGuid(), forged), "the final admission predicate is owner-specific");
            var playing = new WorldClientSession { SessionId = 24, NetId = 24, PlayerId = actor,
                Stage = PeerJoinStage.Playing, SupportsNativeConsumption = true, LastCharStateLogicMs = 5000L };
            host.Sessions.ById.Add(24, playing);
            host.Sessions.OnlineByPlayerId.Add(actor, 24);
            ordinary.ConsumeSequence = 1;
            host.HandlePlayerCharacterStateExternal(playing, ordinary, 5100L, now + 8000);
            Assert(playing.CharStatesApplied == 0 && host.Database.ReadMushroomDose(actor).Remaining == 49,
                "ordinary character traffic remains throttled");
            forged.ConsumeSequence = 2;
            forged.Sleep = -.01f; forged.TobaccoGreen = 201.25f; forged.TobaccoBlack = float.NaN;
            host.HandlePlayerCharacterStateExternal(playing, forged, 5100L, now + 8000);
            forged.ConsumeSequence++;
            host.HandlePlayerCharacterStateExternal(playing, forged, 5101L, now + 8001);
            Assert(playing.CharStatesApplied == 1 && !host.IsMushroomQueueCompletion(actor, forged) &&
                !host.Database.ReadMushroomDose(actor).IsActive &&
                !JoinBootstrapCodec.Decode(host.Database.BuildJoinBootstrapRaw(actor, 103)).MushroomDose.IsActive,
                "only a matching final zero can bypass a bunched ordinary sample, and only once");
            var owner = host.Database.Players[actor];
            Assert(owner.Sleep == 0f && owner.TobaccoGreen == 200f && owner.TobaccoBlack == 27f,
                "matching progress journals the same clamped values as the ordinary needs path instead of dropping the whole sample");
            ordinary.ConsumeSequence = 4;
            ordinary.Food = 77;
            host.HandlePlayerCharacterStateExternal(playing, ordinary, 6500L, now + 9000);
            Assert(playing.CharStatesApplied == 2 && owner.Food == 77,
                "after the ordered final zero ordinary needs are accepted without a completed operation stamp");
        }
    }

    private static void TestStackedMushroomReplay(string tempRoot)
    {
        Guid actor = Guid.NewGuid();
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = false, ShareMods = false };
        string world = Path.Combine(tempRoot, "stacked-native-mushroom");
        WorldServerHost Open() => new WorldServerHost(world, new NullTransport(), cfg, prelockedCheckpoints: null,
            offlineMaintenanceMode: false, standardStandaloneWorlds: true);
        var first = HeldConsume(12128, 48, actor, 1, 3f);
        var second = HeldConsume(12129, 48, actor, .875f, 3f);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        ulong previousOp = 0, stackedOp = 0;
        NativeConsumptionWire.Request stackedRequest = default;
        using (var host = Open())
        {
            host.Database.GetOrCreatePlayer(actor, "Mushroom", "");
            host.Database.Items[first.ItemId] = first;
            host.Database.Items[second.ItemId] = second;
            Assert(host.WriteEmbeddedCheckpoint() != null, "checkpoint predates both mushroom uses");
            var store = new NativeConsumptionWal(host.WalTx);
            var input = EatDrink(NativeEatDrinkKind.StrangeMushroom, host.Database.WorldEpoch, 21, 0, 1, first);
            Assert(store.TryCommit(actor, input, first, now, out previousOp, out _, out _, out var initial) &&
                NativeConsumptionWire.GetMushroomChange(initial) == 2, "first receipt starts the queue");
            var progress = ConsumeSample(host.Database.WorldEpoch, 21, previousOp, 1);
            progress.MushroomOperation = previousOp; progress.MushroomRemaining = 49;
            progress.TobaccoGreen = 23; progress.TobaccoBlack = 27; progress.Sleep = 39;
            Assert(host.AcceptMushroomProgress(actor, progress, now + 2000), "first dose partially applied");
            stackedRequest = EatDrink(NativeEatDrinkKind.StrangeMushroom, host.Database.WorldEpoch, 21, previousOp, 2, second);
            Assert(store.TryCommit(actor, stackedRequest, second, now + 2100, out stackedOp, out _, out _, out var stacked) &&
                NativeConsumptionWire.GetMushroomChange(stacked) == 1 &&
                host.Database.ReadMushroomDose(actor).Remaining == 83.5f,
                "second receipt adds 34.5 to the explicitly witnessed remaining 49, not to the full 69");
            Assert(!host.AcceptMushroomProgress(actor, progress, now + 2200), "the previous operation cannot reduce the new stacked dose");
            host.SimulateCrashDispose();
        }
        using (var host = Open())
        {
            var dose = JoinBootstrapCodec.Decode(host.Database.BuildJoinBootstrapRaw(actor, 100)).MushroomDose;
            Assert(host.ReplayedWalRecords == 3 && dose.Operation == stackedOp && dose.Remaining == 83.5f &&
                !dose.HasBeenObserved && host.Receipts.TryGet(actor, stackedRequest.Id, now + 3000, out var saved) &&
                NativeConsumptionWal.TryRecall(saved, stackedRequest, out var replay) &&
                NativeConsumptionWire.GetMushroomChange(replay) == 1,
                "v6 replay validates the prior observation and reconstructs the exact stacked dose and live receipt");
        }
    }

    private static void TestNativeSpecialMeals(string tempRoot)
    {
        Guid actor = Guid.NewGuid();
        var mushroom = HeldConsume(12101, 48, actor, .875f, 3f);
        var req = EatDrink(NativeEatDrinkKind.StrangeMushroom, 1, 21, 0, 1, mushroom);
        Assert(NativeConsumptionRules.TrySettle(req, actor, mushroom, out var gone, out var meal) &&
            gone.Placement == ItemPlacementKind.Tombstone && Math.Abs(meal.Food - 48.46f) < .001f &&
            meal.Protein == 52 && meal.Vitamins == 53 && NativeConsumptionRules.StrangeDose(mushroom.Amount) == 34.5f &&
            NativeConsumptionRules.StrangeDose(.5f) == 0 && NativeConsumptionRules.StrangeDose(1.75f) == 69,
            "mushroom cooking controls both food and exact native gradual dose");
        var energy = HeldConsume(12102, 96, actor, 0, 0);
        var sleep = HeldConsume(12103, 97, actor, 0, 0);
        var random = HeldConsume(12104, 98, actor, 0, 0);
        NativeConsumptionWire.Request Drink(ItemRecord item) => EatDrink(NativeEatDrinkKind.Elixir, 1, 21, 0, 1, item);
        Assert(NativeConsumptionRules.TrySettle(Drink(energy), actor, energy, out gone, out meal) &&
            meal.Sleep == 90 && meal.Water == 50 && meal.Food == 55 && gone.Placement == ItemPlacementKind.Tombstone &&
            NativeConsumptionRules.TrySettle(Drink(sleep), actor, sleep, out _, out meal) &&
            meal.Sleep == 0 && meal.Water == 50 && meal.Food == 73,
            "original energy and sleep bottles are sold zero-health single-use items");
        float[] f = { 40, 40, 100, 0, 40, 40, 40 }, w = { 40, 40, 100, 40, 40, 40, 40 },
            s = { 100, 0, 40, 40, 40, 40, 40 }, a = { 0, 0, 0, 0, 50, 0, 0 };
        for (byte roll = 1; roll <= 7; roll++)
        {
            Assert(NativeConsumptionRules.TrySettle(Drink(random), actor, random, out gone, out meal, roll) &&
                meal.Food == f[roll - 1] && meal.Water == w[roll - 1] && meal.Sleep == s[roll - 1] && meal.Alcohol == a[roll - 1],
                "random roll " + roll + " applies base hydration after native outcome");
            var row = NativeConsumptionWal.Project(1, 1, gone);
            byte[] receipt = NativeConsumptionWire.EncodeResult(Drink(random), NativeConsumptionWire.Outcome.Applied, row, meal, roll).Payload;
            Assert(NativeConsumptionWire.TryResult(receipt, out _, out _, out _, out _, out _) &&
                !NativeConsumptionWire.TryResult(receipt.Take(receipt.Length - 1).ToArray(), out _, out _, out _, out _, out _),
                "random actor receipt must contain its recorded roll");
            var live = NativeConsumptionWire.EncodeItem(row, liveRainbow: roll == 7).Payload;
            Assert(NativeConsumptionWire.TryItem(live, out _) && NativeConsumptionWire.HasLiveRainbow(live) == (roll == 7),
                "only a live public rainbow projection carries the world visual");
        }
        Assert(!NativeConsumptionRules.TrySettle(Drink(random), actor, random, out _, out _, 8) &&
            !NativeConsumptionRules.TrySettle(Drink(energy), actor, energy, out _, out _, 1) &&
            !NativeConsumptionRules.TrySettle(Drink(random), Guid.NewGuid(), random, out _, out _, 5),
            "invalid roll, type and custody fail closed");
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = false, ShareMods = false };
        string world = Path.Combine(tempRoot, "special-native-" + cfg.WorldId);
        WorldServerHost Open() => new WorldServerHost(world, new NullTransport(), cfg, prelockedCheckpoints: null,
            offlineMaintenanceMode: false, standardStandaloneWorlds: true);
        NativeConsumptionWire.Request input = default;
        using (var host = Open())
        {
            host.Database.GetOrCreatePlayer(actor, "Tester", "");
            host.Database.Items[random.ItemId] = random;
            Assert(host.WriteEmbeddedCheckpoint() != null, "before special consume");
            var store = new NativeConsumptionWal(host.WalTx, () => 6);
            input = EatDrink(NativeEatDrinkKind.Elixir, host.Database.WorldEpoch, 21, 0, 1, random);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert(store.TryCommit(actor, input, random, now, out _, out _, out _, out var reply) && reply[reply.Length - 1] == 6 &&
                host.Receipts.TryGet(actor, input.Id, now, out var cached) && NativeConsumptionWal.TryRecall(cached, input, out var recalled) &&
                reply.SequenceEqual(recalled) && !store.TryCommit(actor, input, random, now, out _, out _, out _, out _),
                "the server picks once and cached bytes preserve the exact outcome");
            host.SimulateCrashDispose();
        }
        using (var host = Open())
            Assert(host.ReplayedWalRecords > 0 && host.Database.Items[random.ItemId].Placement == ItemPlacementKind.Tombstone &&
                host.Database.Players[actor].Water == 40 && host.Receipts.TryGet(actor, input.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out var cached) &&
                NativeConsumptionWal.TryRecall(cached, input, out var recovered) && recovered[recovered.Length - 1] == 6,
                "WAL restores the exact roll-six receipt even though several rolls have the same hydration");
    }
}
