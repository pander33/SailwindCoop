using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestBetterFishingCombined(string root)
    {
        var cfg = NativeConsumeConfig("bf-combined-replay");
        string world = Path.Combine(root, cfg.WorldId);
        var fisher = Guid.NewGuid(); var sealer = Guid.NewGuid();
        const uint rod = 29000, lure = 29001;
        SwapLureWire.Request swap = default;
        SealCrateWire.Request seal = default;
        uint sealedId = 0;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            host.Database.GetOrCreatePlayer(fisher, "Fisher", "");
            host.Database.GetOrCreatePlayer(sealer, "Sealer", "");
            host.Database.Items[rod] = new ItemRecord { ItemId = rod, PrefabIndex = 95, IsSold = true, Health = 0 };
            host.Database.Items[lure] = HeldConsume(lure, 803, fisher, 1, .75f);
            host.Database.NextItemId = lure + 1;
            Assert(host.WriteEmbeddedCheckpoint() != null, "combined predecessor");
            swap = new SwapLureWire.Request(Guid.NewGuid(), host.Database.WorldEpoch, rod, 1, lure, 1, 0);
            var swapWal = new SwapLureWal(host.WalTx, host.Checkpoints.FenceOptionalFeature);
            Assert(swapWal.Commit(fisher, swap, 10, _ => true).Applied, "first promotion");
            seal = SeedSealFixture(host, sealer, 30000, Vector3.zero);
            var sealWal = new SealCrateWal(host.WalTx, host.Checkpoints.FenceOptionalFeature);
            sealedId = sealWal.Commit(sealer, seal, 11, _ => true).Output;
            Assert(sealedId != 0, "second promotion");
            var flags = host.Database.RequiredDurableFeatures;
            Assert((flags & (DurableWorldFeatures.SwapLureV1 | DurableWorldFeatures.SealCrateV1)) ==
                (DurableWorldFeatures.SwapLureV1 | DurableWorldFeatures.SealCrateV1), "joint durable marker");
            Assert(DurableWorldLayout.Decode(DurableWorldLayout.Encode(flags)) == flags, "joint marker roundtrip");
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(host.ReplayedWalRecords > 0, "combined WAL replay");
            var swapWal = new SwapLureWal(host.WalTx, host.Checkpoints.FenceOptionalFeature);
            var sealWal = new SealCrateWal(host.WalTx, host.Checkpoints.FenceOptionalFeature);
            Assert(swapWal.Commit(fisher, swap, 12, _ => false).Applied && swapWal.GetProjection(rod).LurePrefab == 803,
                "lure receipt restored");
            Assert(sealWal.Commit(sealer, seal, 13, _ => false).Output == sealedId &&
                host.Database.Items[seal.Nails.Id].Amount == 0 && host.Database.Items[sealedId].PrefabIndex == 9,
                "seal receipt restored");
            Assert(host.Database.Sidecars.Keys.Any(SwapLureWal.IsReserved) && host.Database.Sidecars.Keys.Any(SealCrateWal.IsReserved),
                "reserved sidecar namespaces remain separate");
        }
    }
}
