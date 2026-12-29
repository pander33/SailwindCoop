using System;
using System.IO;
using System.Linq;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestCloneRollbackCatalog(string root, string catalogFile)
    {
        string name = "clone-" + (catalogFile ?? "vanilla");
        string world = Path.Combine(root, name);
        Directory.CreateDirectory(world);
        var cfg = new ServerConfig
        {
            WorldId = name, Port = 0, ShareMods = false, PauseWhenEmpty = false,
            AuthoritativeCargoTrade = catalogFile == CargoTradeCatalog.FileName,
            AuthoritativeCargoCarrierFees = catalogFile == CargoCarrierFeeCatalog.FileName
        };
        string catalog = catalogFile == null ? null : Path.Combine(world, catalogFile);
        if (cfg.AuthoritativeCargoTrade) WriteTradeBackupFixture(catalog);
        else if (cfg.AuthoritativeCargoCarrierFees) WriteCarrierBackupFixture(world);
        else if (catalog != null) File.WriteAllText(catalog, HeraldStarterCatalog);
        File.WriteAllText(Path.Combine(world, "operator-notes.private"), "not checkpoint data");
        Guid vessel = Guid.NewGuid();
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            host.Database.Vessels.Add(vessel, new VesselRecord { VesselId = vessel, BoatIndex = 1000, PrefabIndex = 10,
                RealPos = new Vector3(50, 0, 50), Rot = Quaternion.identity });
            host.Database.VesselByBoatIndex[1000] = vessel;
            Assert(host.TryFinalizeShutdown(out var error), "source shutdown: " + error);
        }
        byte[] expected = catalog == null ? null : File.ReadAllBytes(catalog);
        if (catalogFile == WorldContentCatalog.FileName)
        {
            // Neither a missing catalog nor different bytes may be certified or allow migration.
            foreach (bool missing in new[] {true, false})
            {
                if (missing) File.Delete(catalog); else File.WriteAllText(catalog, "wrong bytes");
                bool refused = false;
                try { using var unexpected = new WorldServerHost(world, new NullTransport(), cfg); }
                catch (Exception e) when (e is IOException || e is InvalidDataException) { refused = true; }
                Assert(refused && Directory.GetDirectories(root, name + ".before-clone-slots-*").Length == 0 &&
                    CheckpointWriter.TryLoadLatestValidReadOnly(world, out var saved, out _, out _) &&
                    saved.Vessels[vessel].BoatIndex == 1000, "missing or changed pin: source not migrated");
            }
            File.WriteAllBytes(catalog, expected);
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out _, out _, out var current), "original cut");
            WorldStorageService.BackupBeforeUpgrade(world, current, "repeat");
            var first = Directory.GetDirectories(root, name + ".before-repeat-*").Single();
            File.WriteAllText(Path.Combine(first, catalogFile), "damaged backup");
            WorldStorageService.BackupBeforeUpgrade(world, current, "repeat");
            Assert(Directory.GetDirectories(root, name + ".before-repeat-*")
                .Where(x => x != first).Count(x => File.ReadAllBytes(Path.Combine(x, catalogFile)).SequenceEqual(expected)) == 1,
                "a once-valid but now corrupted rollback catalog is not reused");
        }
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
            Assert(host.Database.Vessels[vessel].BoatIndex == 10000, "migration completed in original");
        string backup = Directory.GetDirectories(root, name + ".before-clone-slots-*").Single();
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(backup, out var data, out _, out _) &&
            data.Vessels[vessel].BoatIndex == 1000, "backup retains the pre-migration state");
        Assert(!File.Exists(Path.Combine(backup, "operator-notes.private")), "do not copy arbitrary operator files");
        if (catalogFile != null)
            Assert(File.ReadAllBytes(Path.Combine(backup, catalogFile)).SequenceEqual(expected), "exact pinned catalog bytes");
        using var restored = new WorldServerHost(backup, new NullTransport(), cfg);
        Assert(restored.Database.Vessels[vessel].BoatIndex == 10000, "backup opens and upgrades on its own");
    }

    private static GenerationManifest SeedRollbackPacks(string world, out GenerationManifest old)
    {
        var db = WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        db.InitializeDurableCommandWorld(CatalogClosureFeatures);
        using var writer = new CheckpointWriter(world);
        writer.AcquireWorldLock();
        writer.CreateFreshDurableCommandLayout(CatalogClosureFeatures);
        var one = MakeClosurePack(1);
        var two = MakeClosurePack(2);
        AtomicCatalogPackStore.Stage(world, one);
        AtomicCatalogPackStore.Stage(world, two);
        AtomicCatalogPackStore.Stage(world, MakeClosurePack(3)); // staged only, never pinned
        db.Sidecars[AtomicCatalogCheckpoint.SidecarKey] = AtomicCatalogCheckpoint.Encode(1, Ref(one));
        old = writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        db.Sidecars[AtomicCatalogCheckpoint.SidecarKey] = AtomicCatalogCheckpoint.Encode(2, Ref(two));
        return writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
    }

    private static void TestRollbackCacheFallback(string root, bool damageGeneration)
    {
        string world = Path.Combine(root, "rollback-cache-" + (damageGeneration ? "generation" : "pointer"));
        var current = SeedRollbackPacks(world, out var old);
        string pattern = Path.GetFileName(world) + ".before-reuse-*";
        string[] Copies() => Directory.GetDirectories(root, pattern);
        WorldStorageService.BackupBeforeUpgrade(world, current, "reuse");
        string first = Copies().Single();
        string damaged = damageGeneration
            ? Path.Combine(first, "generations", old.Generation.ToString("D6"), "markets.bin")
            : Path.Combine(first, "previous.manifest");
        File.Delete(damaged);
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(first, out _, out _, out var live) &&
            live.DurableFingerprint() == current.DurableFingerprint() &&
            Directory.GetFiles(Path.Combine(first, "content")).Length == 2, "current and both packs are still available");
        WorldStorageService.BackupBeforeUpgrade(world, current, "reuse");
        Assert(Copies().Length == 2, "do not reuse a copy with a lost independently verified fallback");
        string good = Copies().Single(path => path != first);
        WorldStorageService.BackupBeforeUpgrade(world, current, "reuse");
        Assert(Copies().Length == 2, "a repeated retry should reuse the verified replacement, not recopy indefinitely");
        File.Delete(Path.Combine(good, "current.manifest"));
        File.Delete(Path.Combine(good, "current.manifest.bak"));
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(good, out _, out _, out var previous) &&
            previous.DurableFingerprint() == old.DurableFingerprint(), "the replacement really opens on its independent old cut");
    }

    private static void TestRollbackAtomicFallback(string root)
    {
        string world = Path.Combine(root, "rollback-packs");
        var current = SeedRollbackPacks(world, out var old);
        WorldStorageService.BackupBeforeUpgrade(world, current, "packs");
        string backup = Directory.GetDirectories(root, "rollback-packs.before-packs-*").Single();
        Assert(Directory.GetFiles(Path.Combine(backup, "content")).Select(Path.GetFileName)
            .OrderBy(x => x).SequenceEqual(new[] { "1.pack", "2.pack" }), "keep both reachable cuts, but no unrelated staged pack");
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(backup, out _, out _, out var main) &&
            main.Generation == current.Generation, "independent current cut");
        File.Delete(Path.Combine(backup, "current.manifest"));
        File.Delete(Path.Combine(backup, "current.manifest.bak"));
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(backup, out _, out _, out var previous) &&
            previous.Generation == old.Generation, "the rollback's independent previous cut also opens");
    }
}
