using System;
using System.Linq;
using System.IO;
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
                host.Database.WorldEpoch, 21, 0, 1, pot.ItemId, 1, 2, 4, NativeConsumeBefore, new[] {.125f,.125f});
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
            !NativeSoupSlice.ValidFrames(Enumerable.Repeat(.01f, 17).ToArray()), "invalid sequences refused");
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
