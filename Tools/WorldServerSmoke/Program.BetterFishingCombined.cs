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
        foreach (bool sealFirst in new[] { false, true })
        {
            BetterFishingCombinedReplay(root, sealFirst);
            BetterFishingCombinedPack(root, sealFirst);
        }
    }

    private const DurableWorldFeatures BetterFishingFeatures =
        DurableWorldFeatures.SwapLureV1 | DurableWorldFeatures.SealCrateV1;
    private const uint CombinedRod = 29000, CombinedLure = 29001;

    private static void SeedCombinedRod(WorldServerHost host, Guid fisher)
    {
        host.Database.GetOrCreatePlayer(fisher, "Fisher", "");
        host.Database.Items[CombinedRod] = new ItemRecord { ItemId = CombinedRod, PrefabIndex = 95, IsSold = true, Health = 0 };
        host.Database.Items[CombinedLure] = HeldConsume(CombinedLure, 803, fisher, 1, .75f);
        host.Database.NextItemId = Math.Max(host.Database.NextItemId, CombinedLure + 1);
    }

    private static void ApplyCombined(WorldServerHost host, Guid fisher, Guid sealer, bool sealFirst,
        out SwapLureWire.Request swap, out SealCrateWire.Request seal, out uint sealedId)
    {
        var lureRequest = new SwapLureWire.Request(Guid.NewGuid(), host.Database.WorldEpoch, CombinedRod, 1, CombinedLure, 1, 0);
        SealCrateWire.Request sealRequest = default;
        uint output = 0;
        var swapWal = new SwapLureWal(host.WalTx, host.Checkpoints.FenceOptionalFeature);
        var sealWal = new SealCrateWal(host.WalTx, host.Checkpoints.FenceOptionalFeature);
        void Swap() => Assert(swapWal.Commit(fisher, lureRequest, 10, _ => true).Applied, "lure promotion");
        void Seal()
        {
            sealRequest = SeedSealFixture(host, sealer, 30000, Vector3.zero);
            output = sealWal.Commit(sealer, sealRequest, 11, _ => true).Output;
            Assert(output != 0, "seal promotion");
        }
        if (sealFirst)
        {
            Seal();
            Assert((host.Database.RequiredDurableFeatures & BetterFishingFeatures) == DurableWorldFeatures.SealCrateV1,
                "seal is the only promoted feature before the lure");
            Swap();
        }
        else
        {
            Swap();
            Assert((host.Database.RequiredDurableFeatures & BetterFishingFeatures) == DurableWorldFeatures.SwapLureV1,
                "lure is the only promoted feature before sealing");
            Seal();
        }
        swap = lureRequest; seal = sealRequest; sealedId = output;
        var flags = host.Database.RequiredDurableFeatures;
        Assert((flags & BetterFishingFeatures) == BetterFishingFeatures && DurableWorldLayout.Decode(DurableWorldLayout.Encode(flags)) == flags,
            "joint durable marker roundtrip");
    }

    private static void AssertCombinedItems(WorldDatabase db, SealCrateWire.Request seal, uint sealedId)
    {
        Assert((db.RequiredDurableFeatures & BetterFishingFeatures) == BetterFishingFeatures &&
            db.Items[CombinedRod].Health == 1f && db.Items[CombinedLure].Placement == ItemPlacementKind.Tombstone &&
            db.Items[seal.Nails.Id].Amount == 0 && db.Items[seal.Crate.Id].Placement == ItemPlacementKind.Tombstone &&
            seal.Fish.All(f => db.Items[f.Id].Placement == ItemPlacementKind.Tombstone) &&
            db.Items[sealedId].PrefabIndex == 9, "both operations remain applied, with no lost inputs or outputs");
    }

    private static void BetterFishingCombinedReplay(string root, bool sealFirst)
    {
        var cfg = NativeConsumeConfig(sealFirst ? "bf-combined-seal-first" : "bf-combined-lure-first");
        string world = Path.Combine(root, cfg.WorldId);
        var fisher = Guid.NewGuid(); var sealer = Guid.NewGuid();
        SwapLureWire.Request swap = default;
        SealCrateWire.Request seal = default;
        uint sealedId = 0;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            SeedCombinedRod(host, fisher);
            host.Database.GetOrCreatePlayer(sealer, "Sealer", "");
            Assert(host.WriteEmbeddedCheckpoint() != null, "combined predecessor");
            ApplyCombined(host, fisher, sealer, sealFirst, out swap, out seal, out sealedId);
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(host.ReplayedWalRecords > 0, "combined WAL replay");
            var swapWal = new SwapLureWal(host.WalTx, host.Checkpoints.FenceOptionalFeature);
            var sealWal = new SealCrateWal(host.WalTx, host.Checkpoints.FenceOptionalFeature);
            ulong cut = host.Database.LastOperationId;
            Assert(swapWal.Commit(fisher, swap, 12, _ => false).Applied && swapWal.GetProjection(CombinedRod).LurePrefab == 803,
                "lure receipt restored");
            Assert(sealWal.Commit(sealer, seal, 13, _ => false).Output == sealedId &&
                host.Database.LastOperationId == cut, "seal receipt restored; neither retry advances the WAL");
            AssertCombinedItems(host.Database, seal, sealedId);
            Assert(host.Database.Sidecars.Keys.Any(SwapLureWal.IsReserved) && host.Database.Sidecars.Keys.Any(SealCrateWal.IsReserved),
                "reserved sidecar namespaces remain separate");
        }
    }

    private static void BetterFishingCombinedPack(string root, bool sealFirst)
    {
        var sealer = Guid.NewGuid();
        SealCrateWire.Request seal = default;
        uint sealedId = 0;
        long stopGeneration = 0;
        var f = new M5OwnedPackFixture(root, pending: false, beforeStop: host =>
        {
            Assert(EmbeddedWorldOrigin.TryDecode(host.Database.Sidecars[EmbeddedWorldOrigin.SidecarKey], out var origin),
                "synthetic owner's recorded origin");
            SeedCombinedRod(host, origin.OwnerPlayerId);
            host.Database.GetOrCreatePlayer(sealer, "Sealer", "");
            ApplyCombined(host, origin.OwnerPlayerId, sealer, sealFirst, out _, out seal, out sealedId);
            // Model the controller's already-published owner without an actual Unity player.
            host.EmbeddedOwnerPlayerId = origin.OwnerPlayerId;
            Assert(host.TryPrepareMenuStop(), "ordinary save and stop preparation");
            Assert(host.TrySaveAndDrainEmbeddedForMenu(null, out string error), "both formats survive ordinary Save and Stop: " + error);
            Assert(host.HasSavedFinalDrain && host.IsDraining, "ordinary stop saved before drain");
            stopGeneration = host.Checkpoints.CurrentGeneration;
        });
        Assert(f.Generation == stopGeneration, "finalize shutdown does not replace the ordinary stop cut");
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(f.Source, out var original, out _, out _), "original stop checkpoint loads");
        AssertCombinedItems(original, seal, sealedId);
        var exact = original.Sidecars.Where(kv => SwapLureWal.IsReserved(kv.Key) || SealCrateWal.IsReserved(kv.Key)).ToArray();
        Assert(exact.Count(kv => SwapLureWal.IsReserved(kv.Key)) == 2 && exact.Count(kv => SealCrateWal.IsReserved(kv.Key)) == 1,
            "source contains a slot and independent terminal receipt namespaces");
        string stage = M5EmptyPackStage(f.Root, "bf-combined-dedicated");
        string target = Path.Combine(Path.GetDirectoryName(stage), "bf-combined-target");
        using (var transfer = StoppedWorldPackPreparation.CreateVerifiedStage(f.Source, stage, target,
            StoppedWorldPackPreparation.TargetShell.Dedicated, f.Fingerprint, f.OwnerKey))
            transfer.ConfirmPreparation(transfer.Preview);
        string returned = M5EmptyPackStage(f.Root, "bf-combined-embedded");
        string returnTarget = Path.Combine(Path.GetDirectoryName(returned), f.WorldId.ToString("N"));
        using (var transfer = StoppedWorldPackPreparation.CreateVerifiedStage(stage, returned, returnTarget,
            StoppedWorldPackPreparation.TargetShell.Embedded, f.Fingerprint, f.OwnerKey))
            transfer.ConfirmPreparation(transfer.Preview);
        foreach (string copy in new[] { stage, returned })
        {
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(copy, out var db, out _, out _), "copied checkpoint loads");
            AssertCombinedItems(db, seal, sealedId);
            Assert(exact.All(kv => db.Sidecars.TryGetValue(kv.Key, out var value) && value.SequenceEqual(kv.Value)) &&
                db.Sidecars.Count(kv => SwapLureWal.IsReserved(kv.Key) || SealCrateWal.IsReserved(kv.Key)) == exact.Length,
                "both exact receipt namespaces and the slot survive a full WorldPack roundtrip");
        }
        string json = Path.Combine(f.Root, "combined-lossy.json");
        Refused(() => SailwindCoop.Server.PortableWorldTransferCli.WriteWorldOnly(f.Source, json,
            ServerConfig.ReadRequiredPrimaryConfig(Path.Combine(f.Source, "server.config.json"), true, out _)), "combined lossy export refuses");
        Assert(!File.Exists(json), "portable refusal publishes nothing");
    }
}
