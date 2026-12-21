using System;
using System.IO;
using System.Linq;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestEmbeddedStartCandidate(string root)
    {
        using var owner = new EmbeddedStartCandidates();
        using var other = new EmbeddedStartCandidates();
        string abandoned = Path.Combine(root, "candidate-abandoned");
        string fresh = Path.Combine(root, "candidate-fresh");
        using (var legacy = owner.TryAcquireLegacyStart())
        {
            Assert(legacy != null && owner.TryAcquireLegacyStart() == null &&
                !owner.TryPrepare(abandoned, PlayableWorldSelection.New, out _) && !Directory.Exists(abandoned),
                "exclusive legacy reservation fences candidate startup even during reentrant prep");
        }
        Assert(owner.TryPrepare(abandoned, PlayableWorldSelection.New, out var stale) && owner.TryAcquireLegacyStart() == null &&
            !Directory.Exists(abandoned) && !owner.TryPrepare(fresh, PlayableWorldSelection.New, out _) &&
            owner.TryCancelCurrent() && !owner.HasCandidate && !Directory.Exists(abandoned), "pending preparation is no-write and single-owner");
        Assert(owner.TryPrepare(fresh, PlayableWorldSelection.New, out var candidate) &&
            candidate.WorldDirectory == Path.GetFullPath(fresh) &&
            !other.TryOpen(candidate) && !owner.TryOpen(stale) && !owner.TryCancel(stale) &&
            !Directory.Exists(fresh), "foreign, retired and duplicate-ticket callbacks cannot touch the candidate");
        Assert(owner.TryOpen(candidate) && !owner.TryOpen(candidate), "matching ticket opens common factory at most once");
        bool collision = false;
        try { using var writer = new CheckpointWriter(fresh); writer.AcquireWorldLock(); }
        catch (IOException) { collision = true; }
        Assert(collision && owner.TryCancel(candidate), "actual writer lock belongs solely to the staged candidate");
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(fresh, out var expected, out _, out var cut) &&
            expected.SchemaVersion == 8 && expected.RequiredDurableFeatures == DedicatedWorldProfile.RequiredFeatures,
            "opened New candidate can be continued after cancellation");
        var selected = PlayableWorldSelection.Continue(expected.WorldId, expected.WorldEpoch, cut.Generation);
        string manifest = Path.Combine(fresh, "current.manifest");
        byte[] before = File.ReadAllBytes(manifest);
        Assert(owner.TryPrepare(fresh, selected, out candidate) &&
            owner.TryCancel(candidate) && File.ReadAllBytes(manifest).SequenceEqual(before),
            "cancelled Continue before Open does not advance the manifest");

        // A competing all-or-nothing startup must not take ownership of any
        // live host or write under its lock, even with the same world choice.
        Assert(owner.TryPrepare(fresh, selected, out candidate), "prepare the expected Continue cut");
        var externalStartup = PlayableWorldStartup.PrepareEmbedded(fresh, selected);
        using (var external = externalStartup.Open(new NullTransport()))
        {
            collision = false;
            try { owner.TryOpen(candidate); }
            catch (IOException) { collision = true; }
            Assert(collision && !owner.TryOpen(candidate) && !owner.TryCancel(candidate) &&
                !external.IsDraining && external.Database.WorldId == expected.WorldId &&
                File.ReadAllBytes(manifest).SequenceEqual(before),
                "failed candidate Open releases itself only, preserving the already-running world and checkpoint");
            Assert(owner.TryPrepare(fresh, selected, out candidate), "owner can prepare a fresh attempt");
            Assert(external.TryFinalizeShutdown(out var error), "advance external selection cut: " + error);
        }
        byte[] winner = File.ReadAllBytes(manifest);
        bool staleCut = false;
        try { owner.TryOpen(candidate); }
        catch (InvalidDataException) { staleCut = true; }
        Assert(staleCut && File.ReadAllBytes(manifest).SequenceEqual(winner),
            "Continue revalidates the frozen generation under lock and does not replace the changed world");
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(fresh, out _, out _, out var latest),
            "read the current Continue generation");
        selected = PlayableWorldSelection.Continue(expected.WorldId, expected.WorldEpoch, latest.Generation);
        var retained = Directory.EnumerateFiles(fresh, "*", SearchOption.AllDirectories)
            .Where(p => Path.GetFileName(p) != "world.lock").OrderBy(p => p, StringComparer.Ordinal).ToArray();
        var contents = retained.Select(File.ReadAllBytes).ToArray();
        Assert(owner.TryPrepare(fresh, selected, out candidate) && owner.TryOpen(candidate) && owner.TryCancel(candidate) &&
            CheckpointWriter.TryLoadLatestValidReadOnly(fresh, out var continued, out _, out var reopened) &&
            continued.WorldId == expected.WorldId && continued.WorldEpoch == expected.WorldEpoch &&
            reopened.Generation == latest.Generation && reopened.LastOperationId == latest.LastOperationId,
            "unpublished Continue release preserves the same generation and operation");
        var after = Directory.EnumerateFiles(fresh, "*", SearchOption.AllDirectories)
            .Where(p => Path.GetFileName(p) != "world.lock").OrderBy(p => p, StringComparer.Ordinal);
        Assert(retained.SequenceEqual(after) && retained.Select(File.ReadAllBytes)
            .Zip(contents, (a, b) => a.SequenceEqual(b)).All(equal => equal),
            "clean Continue cancellation leaves both manifests, retained generations, config and WAL byte-identical");
        // Even an otherwise matching cut cannot use the suppression path if
        // its transport is live, or if our recorded tick no longer matches.
        using (var transport = new LiteNetLibWorldTransport())
        using (var active = PlayableWorldStartup.PrepareEmbedded(fresh, selected).Open(transport))
        {
            long tick = active.Database.ServerTick;
            ulong opId = active.Wal.LastOperationId;
            long generation = active.Checkpoints.CurrentGeneration;
            Assert(!active.TrySuppressExtraUnpublishedContinueCheckpoint(transport, tick - 1, opId, generation) &&
                transport.Start("127.0.0.1", 0, 1) &&
                !active.TrySuppressExtraUnpublishedContinueCheckpoint(transport, tick, opId, generation),
                "advanced cuts and bound transports can never skip normal shutdown");
            Assert(active.TryFinalizeShutdown(out var error), "bound isolated host still saves normally: " + error);
        }
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(fresh, out _, out _, out var normallySaved) &&
            normallySaved.Generation > latest.Generation, "ordinary active host finalization still advances checkpoint");
        using var check = new CheckpointWriter(fresh);
        check.AcquireWorldLock();
    }
}
