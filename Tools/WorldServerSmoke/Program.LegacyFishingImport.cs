using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestQualifiedNativeRodImport(string tempRoot)
    {
        var cfg = NativeConsumeConfig("legacy-rod-native-import");
        var dir = Path.Combine(tempRoot, cfg.WorldId);
        using var host = new WorldServerHost(dir, new NullTransport(), cfg);
        var genesis = WorldDatabase.CreateDefault(cfg.WorldId);
        genesis.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        genesis.WorldEpoch = 1;
        var db = genesis;
        const uint first = 19000;
        float[] values = { 1f, 2f, 3f, 0f, 4f, 1.5f, float.NaN, 1f, 2f, 0f };
        var stockProof = new[] { first + 3u };
        for (int i = 0; i < values.Length; i++)
            db.Items[first + (uint)i] = new ItemRecord { ItemId = first + (uint)i, PrefabIndex = 95,
                IsSold = true, Health = i == 7 ? 0f : 1f, ItemRevision = 1,
                Placement = i == 8 ? ItemPlacementKind.Tombstone : ItemPlacementKind.WorldShore,
                ExtraValues = new[] { values[i], 0f, 0f, 0f, 0f } };

        // This is a staged, private import before the first peer or WAL. The live WAL is not
        // used to guess missing slots for an already active world.
        SwapLureWal.SeedNativeHostedSlots(db, false, stockProof);
        Assert(!SwapLureWal.HasLiveCanonicalSlots(db), "untested release/data must not elect the adapter");
        SwapLureWal.SeedNativeHostedSlots(db, true, stockProof);
        Assert(SwapLureWal.IsPrivateSoloGenesis(genesis), "private writer must admit only certified initial slots");
        var missingTagged=genesis.CloneSnapshot();
        string existingTag=missingTagged.Sidecars.Keys.Single(k=>SwapLureWal.IsReserved(k)&&
            SwapLureWire.TryRead(missingTagged.Sidecars[k],out SwapLureWire.Projection slot)&&slot.Rod==first);
        missingTagged.Sidecars.Remove(existingTag);
        Assert(!SwapLureWal.IsPrivateSoloGenesis(missingTagged),"a stock witness cannot conceal a missing fitted-tag slot");
        // Seed the already-running test host from the stopped genesis just as the real private
        // staging writer creates the archive marker before the first playable checkpoint.
        db = host.Database;
        db.WorldEpoch = genesis.WorldEpoch;
        host.Checkpoints.FenceOptionalFeature(db, DurableWorldFeatures.SwapLureV1);
        foreach (var kv in genesis.Items) db.Items[kv.Key] = kv.Value.Clone();
        foreach (var kv in genesis.Sidecars.Where(kv => SwapLureWal.IsReserved(kv.Key))) db.Sidecars[kv.Key] = kv.Value;
        var wal = new SwapLureWal(host.WalTx, host.Checkpoints.FenceOptionalFeature);
        for (int i = 0; i < values.Length; i++)
        {
            var p = wal.GetProjection(first + (uint)i);
            Assert(i < 4 ? p.Valid && p.SlotRevision == 1 && p.LurePrefab == (i==3 ? 99 : 803 + i) &&
                p.RodRevision == 1 && p.Amount == 12f && p.Health == 0f : !p.Valid,
                "only exact native fitted tags and the independently witnessed stock hook become slots, case " + i);
        }

        // Grant is the exact prefab the native release would create, not a reconstruction of
        // a worn inventory item. The next incoming item retains its own live scalars as usual.
        Guid actor = Guid.NewGuid();
        db.GetOrCreatePlayer(actor, "Sailor", "");
        const uint source = first + 12;
        db.Items[source] = HeldConsume(source, 805, actor, 3f, .25f);
        uint stockIncoming=first+30u;
        db.Items[stockIncoming]=HeldConsume(stockIncoming,803,actor,12f,0f);db.NextItemId=stockIncoming+1;
        Assert(host.WriteEmbeddedCheckpoint() != null, "native predecessor checkpoint");
        var q = new SwapLureWire.Request(Guid.NewGuid(), db.WorldEpoch, first, 1, source, 1, 1);
        var applied = wal.Commit(actor, q, 10, _ => true);
        Assert(applied.Applied && db.Items[applied.Returned].PrefabIndex == 803 &&
            db.Items[applied.Returned].Health == 0f && db.Items[applied.Returned].Amount == 12f &&
            db.Items[applied.Returned].HolderPlayerId == actor && applied.Projection.Amount == 3f &&
            applied.Projection.Health == .25f, "exact native grant and incoming properties");
        Assert(wal.Commit(actor, q, 11, _ => true).Returned == applied.Returned, "identical retry");
        var replaceStock=new SwapLureWire.Request(Guid.NewGuid(),db.WorldEpoch,first+3u,1,stockIncoming,1,1);
        var stock=wal.Commit(actor,replaceStock,12,_=>true);
        Assert(stock.Applied&&db.Items[stock.Returned].PrefabIndex==99&&db.Items[stock.Returned].Health==0f&&
            db.Items[stock.Returned].Amount==12f&&db.Items[stock.Returned].HolderPlayerId==actor&&stock.Projection.LurePrefab==803,
            "verified stock hook yields exactly one native hook after the first real swap");
        Assert(wal.Commit(actor,replaceStock,13,_=>true).Returned==stock.Returned,"same stock swap retry");
        host.SimulateCrashDispose();
        using var recovered = new WorldServerHost(dir, new NullTransport(), cfg);
        Assert(recovered.ReplayedWalRecords == 2 &&
            recovered.Database.Items.Values.Count(row => row.PrefabIndex == 803 && row.OwnerPlayerId == actor && row.Placement != ItemPlacementKind.Tombstone) == 1 &&
            recovered.Database.Items[applied.Returned].Amount == 12f && recovered.Database.Items[applied.Returned].Health == 0f &&
            new SwapLureWal(recovered.WalTx).GetProjection(first).LurePrefab == 805 &&
            new SwapLureWal(recovered.WalTx).GetProjection(first+3u).LurePrefab==803 &&
            recovered.Database.Items.Values.Count(row=>row.PrefabIndex==99&&row.OwnerPlayerId==actor)==1,
            "cold replay count=" + recovered.ReplayedWalRecords + ", native grants=" +
            recovered.Database.Items.Values.Count(row => row.PrefabIndex == 803 && row.OwnerPlayerId == actor));
    }
}
