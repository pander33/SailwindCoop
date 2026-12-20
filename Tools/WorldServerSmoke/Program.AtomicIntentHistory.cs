using System;
using System.IO;
using System.IO.Compression;
using SailwindCoop.Server;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    static partial void RunAtomicHistoricalRestoreCase(string root)
    {
        Test("Paid intent: verified archive restore forks one lineage; neither fallback nor stale route reopens old commission", () => AtomicFork(root));
    }
    private static void AtomicFork(string root)
    {
        string path = NewIntentPath(root), archive = path + ".zip", dest = path + "-restored";
        Guid actor, oldLineage; AtomicIntentKey old; GenerationManifest source;
        using (var cp = new CheckpointWriter(path))
        {
            cp.AcquireWorldLock(); cp.CreateFreshDurableCommandLayout(IntentFixture.Features); cp.EnsureTemplate();
            using var s = new IntentFixture(path); actor = s.Actor; old = s.K(1); oldLineage = s.Lineage;
            Assert(s.Core.CancelOrGetResult(actor, old, s.Route, 7000).Status == AtomicIntentStatus.NoEffect, "spent sequence before snapshot");
            source = cp.WriteAdminBaseline(s.Db.CloneSnapshot(), s.Receipts.Snapshot());
        }
        AtomicFixtureZip(path, archive, source.Generation);
        var published = WorldBackupRestoreCli.Restore(archive, dest);
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(dest, out var saved, out _, out var current), "new destination has a valid published checkpoint");
        Guid child = AtomicIntentWal.ReadLineage(saved);
        Assert(AtomicIntentWal.TryReadParent(saved, child, out var parent), "verified parent metadata exists");
        Assert(child != oldLineage && saved.WorldId == old.WorldId.ToString("N") && current.Generation == published.Generation &&
            parent.Generation == source.Generation &&
            parent.ParentLineage == oldLineage && parent.ParentCut == 1 && saved.Players[actor].Currencies[0] == 100,
            "new lineage with durable exact provenance; world/epoch and factual balances unchanged");
        using (var t = new IntentFixture(dest, saved, actor))
        {
            var fresh = t.K(1); var q = t.Core.GetHead(actor, t.K(0), t.Route);
            Assert(q.LastClosed == 0 && q.OperationId == 0 && q.Cut == 1 && t.Status(old).Status == AtomicIntentStatus.WrongLineage,
                "new stream starts at zero while historical K cannot be executed or relabeled");
            Assert(t.Core.CancelOrGetResult(actor, fresh, t.Route, 7501).Status == AtomicIntentStatus.NoEffect, "new explicit key permitted on new lineage");
        }
        // Directly inspect the verified fallback by corrupting the current private fixture pointer.
        File.WriteAllText(Path.Combine(dest, "current.manifest"), "bad");
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(dest, out var fallback, out _, out _) &&
            AtomicIntentWal.ReadLineage(fallback) == child && fallback.LastOperationId == parent.ParentCut,
            "fallback also belongs to the new lineage, not to the archived source");
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(path, out var untouched, out _, out _) &&
            AtomicIntentWal.ReadLineage(untouched) == oldLineage && untouched.LastOperationId == 1, "restore never mutates its source");
    }
    private static void AtomicFixtureZip(string world, string archive, long generation)
    {
        string prefix = "generations/" + generation.ToString("D6", System.Globalization.CultureInfo.InvariantCulture) + "/";
        using var zip = ZipFile.Open(archive, ZipArchiveMode.Create);
        foreach (string name in new[] { "current.manifest", "template.save", CheckpointWriter.DurableCommandArchiveMarker,
            prefix + "manifest.json", prefix + "profiles.bin", prefix + "markets.bin", prefix + "world-state.bin", prefix + "sidecars/sidecars.pack" })
            zip.CreateEntryFromFile(Path.Combine(world, name), name);
    }
}
