using System;
using System.Linq;
using System.IO;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestSoupWal(string tempRoot)
    {
        Guid actor = Guid.NewGuid(); string id = Guid.NewGuid().ToString("N");
        string dir = Path.Combine(tempRoot, "soup-crash");
        var cfg = new ServerConfig { WorldId = id, Port = 0, ShareMods = false };
        WorldServerHost Open() => new WorldServerHost(dir, new NullTransport(), cfg,
            prelockedCheckpoints: null, standardStandaloneWorlds: true);
        NativeConsumptionWire.Request request;
        using (var host = Open())
        {
            var player = host.Database.GetOrCreatePlayer(actor, "Soup", "");
            player.Food = NativeConsumeBefore.Food; player.Water = NativeConsumeBefore.Water;
            Assert(host.WriteEmbeddedCheckpoint() != null, "pre-action checkpoint");
            var pot = HeldConsume(10156, 156, actor, 2, 4);
            pot.ExtraValues = new float[] { 2, 0, .1f, 4, 8 }; host.Database.Items[pot.ItemId] = pot;
            request = new NativeConsumptionWire.Request(NativeEatDrinkKind.Soup, Guid.NewGuid(),
                host.Database.WorldEpoch, 21, 0, 1, pot.ItemId, 1, 2, 4, NativeConsumeBefore,
                Enumerable.Repeat(1f / 1024, NativeSoupSlice.MaxFrames).ToArray());
            var store = new NativeConsumptionWal(host.WalTx);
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
            Assert(host.ReplayedWalRecords > 0 && row.Health == 3.5f && row.Amount == 1.75f &&
                row.ExtraValues.SequenceEqual(new[]{1.75f,0,.1f,3.5f,7}) && player.Water == 40f &&
                player.Food == 40.421875f, "crash replays all recipe fields and the owner's needs");
            Assert(host.Receipts.TryGet(actor, request.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out var receipt) &&
                NativeConsumptionWal.TryRecall(receipt, request, out var raw) &&
                NativeConsumptionWire.TryResult(raw, out _, out _, out _, out var pr, out _) &&
                pr.SoupExtras.SequenceEqual(row.ExtraValues), "replay retained exact request and acknowledgement");
        }
    }

    private static void TestWideSoupUdp(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = false, ShareMods = false };
        using var tx = new LiteNetLibWorldTransport(10, 10000);
        Assert(tx.Start("127.0.0.1", 0, 4), "bind isolated UDP");
        using var host = new WorldServerHost(Path.Combine(tempRoot, "wide-soup-udp"), tx, cfg,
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
        player.SupportPos = WorldServerHost.GoldRockHandInCenter;
        BubbleControlEnvelopeMsg Event(ScopedAuthorityOp op) => eater.ReceivedAll.OfType<BubbleControlEnvelopeMsg>()
            .LastOrDefault(e => e.SubType == (ushort)op);
        void Wait(Func<bool> done) => PumpUntilAll(done, 6000, host, eater);
        eater.Connect(tx.BoundPort, cfg.WorldId, "Sailor");
        Wait(() => eater.Peer?.ConnectionState == ConnectionState.Connected);
        eater.SendHello(cfg.WorldId, "Sailor", host.Checkpoints.TemplateSha256);
        Wait(() => eater.BootstrapEnds == 1 && Event(ScopedAuthorityOp.JoinBegin) != null);
        Assert(ScopedAuthorityWire.TryKey(Event(ScopedAuthorityOp.JoinBegin), out var key), "scope key");
        eater.Send(new ClientBootstrapReadyMsg { SessionId = key.Session, SceneLoadOk = true, AppliedBaselineTick = key.Tick });
        Wait(() => Event(ScopedAuthorityOp.JoinFence) != null);
        Assert(ScopedAuthorityWire.TryFence(Event(ScopedAuthorityOp.JoinFence), out var fence) && key.Equals(fence.Key), "exact join fence");
        eater.Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
        Wait(() => Event(ScopedAuthorityOp.LiveGranted) != null);
        var actor = host.Sessions.ById.Values.Single(p => p.PlayerId == eater.Identity.PlayerId);
        Wait(() => host.Clusterer.CurrentBubbles.Values.Any(b => b.MemberNetIds.Contains(actor.NetId)));

        var pot = HeldConsume(12156, 156, actor.PlayerId, 2, 4);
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
        var intent = new NativeConsumptionWire.Request(NativeEatDrinkKind.Soup, Guid.NewGuid(), host.Database.WorldEpoch,
            actor.SessionId, 0, 2, pot.ItemId, 1, 2, 4, NativeConsumeBefore,
            Enumerable.Repeat(1f / 1024, NativeSoupSlice.MaxFrames).ToArray());
        var envelope = ConsumeIntent(intent);
        eater.Peer.Send(Protocol.WriteShared(envelope), PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
        Wait(() => ReadConsumeReceipt(eater, intent.Id, out _, out _));
        Assert(ReadConsumeReceipt(eater, intent.Id, out var status, out ulong op) &&
            status == NativeConsumptionWire.Outcome.Applied && op != 0 &&
            host.Database.Items[pot.ItemId].ItemRevision == 2 && host.Database.Items[pot.ItemId].Health == 3.5f &&
            player.Water == 40f && actor.LastSoupSampleMs != 0 && actor.SoupBudgetSeconds == .75,
            "a maximum-frame soup intent commits once and charges only the confirmed batch over the real numbered lane");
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
