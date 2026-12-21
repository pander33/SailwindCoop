using System;
using System.IO;
using SailwindCoop.WorldServer;
using Preparation = SailwindCoop.WorldServer.StoppedWorldPackPreparation;

internal static partial class Program
{
    private static void RunM5StoppedPackPreparationTests(string root)
    {
        Test("M5 confirms only the exact stopped preparation and never publishes a destination",
            () => M5PrepareCopyExact(root));
        Test("M5 a stale preview or a changed staged cut cannot confirm a stopped copy",
            () => M5PrepareCopyStale(root));
        Test("M5 a destination collision aborts before any writes and releases both leases",
            () => M5PrepareCopyCollision(root));
        Test("M5 a busy stage releases the source lease even when opening the stage failed",
            () => M5PrepareCopyBusy(root));
        Test("M5 replacing the current source cut revokes the exact preparation without recovery fallback",
            () => M5PrepareCopySourceChanged(root));
        Test("M5 Embedded preparation requires an ordinary target name and no standalone plugins",
            () => M5PrepareCopyShellPolicy(root));
        Test("M5 a partial world ancestor with only its durable marker cannot contain the destination",
            () => M5PrepareCopyIncompleteAncestor(root));
    }

    private sealed class M5PreparationFixture
    {
        internal readonly M5OwnedPackFixture World;
        internal readonly string Stage, Destination;

        internal M5PreparationFixture(string root, Preparation.TargetShell shell)
        {
            World = new M5OwnedPackFixture(root);
            string parent = Path.Combine(World.Root, "proposed-worlds");
            Directory.CreateDirectory(parent);
            Stage = Path.Combine(parent, ".world-pack-stage-" + Guid.NewGuid().ToString("N"));
            Destination = Path.Combine(parent, shell == Preparation.TargetShell.Embedded
                ? World.WorldId.ToString("N") : "dedicated-destination");
            using var source = CheckpointWriter.OpenExistingStoppedWorld(World.Source);
            M5OwnedPackFixture.CopyFixture(source, Stage);
        }

        internal Preparation Prepare(Preparation.TargetShell shell, string destination = null)
            => Preparation.Prepare(World.Source, Stage, destination ?? Destination, shell, World.Fingerprint, World.OwnerKey);

        internal void CanStillLockBoth()
        {
            using var a = CheckpointWriter.OpenExistingStoppedWorld(World.Source);
            using var b = CheckpointWriter.OpenExistingStoppedWorld(Stage);
        }
    }

    private static void M5PrepareCopyExact(string root)
    {
        var f = new M5PreparationFixture(root, Preparation.TargetShell.Embedded);
        // A generic directory on a parent is not evidence that it is a world.
        string ordinaryOperations = Path.Combine(f.World.Root, "operations");
        Directory.CreateDirectory(ordinaryOperations);
        File.WriteAllText(Path.Combine(ordinaryOperations, "notes.txt"), "not world data");
        var ordinaryBefore = M4FileSnapshot(ordinaryOperations);
        var sourceBefore = M4FileSnapshot(f.World.Source);
        var stageBefore = M4FileSnapshot(f.Stage);
        using var prepared = f.Prepare(Preparation.TargetShell.Embedded);
        var intent = prepared.Preview;
        Assert(intent.Source == f.World.Source && intent.Stage == f.Stage && intent.Destination == f.Destination &&
            intent.Shell == Preparation.TargetShell.Embedded && intent.WorldId == f.World.WorldId &&
            intent.WorldEpoch == f.World.Epoch && intent.OwnerPlayerId == f.World.Owner &&
            intent.Fingerprint == f.World.Fingerprint && intent.Generation == f.World.Generation &&
            intent.OperationId == f.World.LastOperation && intent.PendingRecipient == f.World.Recipient && !Directory.Exists(f.Destination),
            "Preview pins the actual owner, separate import recipient, durable cut and exact uncreated destination.");
        M5ExpectExistingWorldBusy(f.World.Source);
        M5ExpectExistingWorldBusy(f.Stage);
        prepared.ConfirmPreparation(intent);
        f.CanStillLockBoth();
        Assert(!Directory.Exists(f.Destination) && M4SameFiles(f.World.Source, sourceBefore) &&
            M4SameFiles(f.Stage, stageBefore) && M4SameFiles(ordinaryOperations, ordinaryBefore),
            "Confirmation only reads and releases the two leases; it never creates or moves the destination.");
        try { prepared.ConfirmPreparation(intent); }
        catch (InvalidOperationException) { return; }
        throw new Exception("A consumed preparation cannot be confirmed again.");
    }

    private static void M5PrepareCopyStale(string root)
    {
        var f = new M5PreparationFixture(root, Preparation.TargetShell.Dedicated);
        Preparation.Intent expired;
        using (var previous = f.Prepare(Preparation.TargetShell.Dedicated)) expired = previous.Preview;
        using (var fresh = f.Prepare(Preparation.TargetShell.Dedicated))
            M5StageRefuses(() => fresh.ConfirmPreparation(expired), "exact stopped transfer preview");
        f.CanStillLockBoth();

        var sourceBefore = M4FileSnapshot(f.World.Source);
        var stageBefore = M4FileSnapshot(f.Stage);
        using (var prepared = f.Prepare(Preparation.TargetShell.Dedicated))
        {
            const string configFile = "server.config.json";
            string stageConfig = Path.Combine(f.Stage, configFile);
            File.AppendAllText(stageConfig, " ");
            stageBefore[configFile] = CheckpointWriter.ComputeSha256Hex(File.ReadAllBytes(stageConfig));
            M5StageRefuses(() => prepared.ConfirmPreparation(prepared.Preview), "stage's primary configuration changed");
        }
        f.CanStillLockBoth();
        Assert(!Directory.Exists(f.Destination) && M4SameFiles(f.World.Source, sourceBefore) && M4SameFiles(f.Stage, stageBefore),
            "A rejected stale cut remains staged and all filesystem changes belong only to the fixture editor.");
    }

    private static void M5PrepareCopyCollision(string root)
    {
        var f = new M5PreparationFixture(root, Preparation.TargetShell.Dedicated);
        var sourceBefore = M4FileSnapshot(f.World.Source);
        var stageBefore = M4FileSnapshot(f.Stage);
        using (var prepared = f.Prepare(Preparation.TargetShell.Dedicated))
        {
            Directory.CreateDirectory(f.Destination);
            string sentinel = Path.Combine(f.Destination, "competing.txt");
            File.WriteAllText(sentinel, "An unrelated owner reserved this path.");
            try
            {
                prepared.ConfirmPreparation(prepared.Preview);
                throw new Exception("A destination taken after preview cannot be confirmed.");
            }
            catch (IOException ex) { Assert(ex.Message.Contains("destination already exists"), "Unexpected collision: " + ex.Message); }
            Assert(File.ReadAllText(sentinel) == "An unrelated owner reserved this path." &&
                Directory.GetFileSystemEntries(f.Destination).Length == 1, "The competing directory was not altered.");
        }
        f.CanStillLockBoth();
        Assert(M4SameFiles(f.World.Source, sourceBefore) && M4SameFiles(f.Stage, stageBefore),
            "An unusable destination cannot trigger stage cleanup or alter the source.");
    }

    private static void M5PrepareCopyBusy(string root)
    {
        var f = new M5PreparationFixture(root, Preparation.TargetShell.Dedicated);
        var sourceBefore = M4FileSnapshot(f.World.Source);
        var stageBefore = M4FileSnapshot(f.Stage);
        using (var stage = CheckpointWriter.OpenExistingStoppedWorld(f.Stage))
        {
            try
            {
                using var refused = f.Prepare(Preparation.TargetShell.Dedicated);
                throw new Exception("A busy stage may not produce a preview.");
            }
            catch (IOException) { }
            using var source = CheckpointWriter.OpenExistingStoppedWorld(f.World.Source);
        }
        f.CanStillLockBoth();
        Assert(!Directory.Exists(f.Destination) && M4SameFiles(f.World.Source, sourceBefore) && M4SameFiles(f.Stage, stageBefore),
            "A failure after opening source can't retain either lease or change the files.");
    }

    private static void M5PrepareCopySourceChanged(string root)
    {
        var f = new M5PreparationFixture(root, Preparation.TargetShell.Dedicated);
        const string currentFile = "current.manifest";
        const string backupFile = "current.manifest.bak";
        string current = Path.Combine(f.World.Source, currentFile);
        string backup = Path.Combine(f.World.Source, backupFile);
        File.Copy(current, backup, overwrite: true);
        var sourceBefore = M4FileSnapshot(f.World.Source);
        var stageBefore = M4FileSnapshot(f.Stage);
        using (var prepared = f.Prepare(Preparation.TargetShell.Dedicated))
        {
            File.WriteAllText(current, "bad fixture current");
            sourceBefore[currentFile] = CheckpointWriter.ComputeSha256Hex(File.ReadAllBytes(current));
            M5StageRefuses(() => prepared.ConfirmPreparation(prepared.Preview), "verify current world checkpoint");
        }
        f.CanStillLockBoth();
        Assert(!Directory.Exists(f.Destination) && M4SameFiles(f.World.Source, sourceBefore) && M4SameFiles(f.Stage, stageBefore),
            "An exact old backup cannot replace the selected source or trigger writes on refusal.");
    }

    private static void M5PrepareCopyShellPolicy(string root)
    {
        var f = new M5PreparationFixture(root, Preparation.TargetShell.Embedded);
        string parent = Path.GetDirectoryName(f.Destination);
        M5StageRefuses(() => f.Prepare(Preparation.TargetShell.Embedded, Path.Combine(parent, Guid.NewGuid().ToString("N"))),
            "selected world UUID");
        if (Path.DirectorySeparatorChar == (char)92)
        {
            try
            {
                using var invalid = f.Prepare(Preparation.TargetShell.Embedded, f.Destination + ".");
                throw new Exception("A Win32 trailing-dot alias must not become the explicit destination.");
            }
            catch (ArgumentException) { }
        }
        f.CanStillLockBoth();

        M5OwnedPackFixture.RewriteConfig(f.Stage, cfg => cfg.EnableServerPlugins = true);
        var sourceBefore = M4FileSnapshot(f.World.Source);
        var stageBefore = M4FileSnapshot(f.Stage);
        M5StageRefuses(() => f.Prepare(Preparation.TargetShell.Embedded), "requires server plugins and a Dedicated destination");
        f.CanStillLockBoth();
        // Keep this an exact known policy check, not a declaration that all
        // standalone dependencies were inspected or a request to start a server.
        using (var ready = f.Prepare(Preparation.TargetShell.Dedicated))
            ready.ConfirmPreparation(ready.Preview);
        Assert(!Directory.Exists(f.Destination) && M4SameFiles(f.World.Source, sourceBefore) && M4SameFiles(f.Stage, stageBefore),
            "Incompatible Embedded preparation never rewrites server settings or starts either shell.");
    }

    private static void M5PrepareCopyIncompleteAncestor(string root)
    {
        var f = new M5PreparationFixture(root, Preparation.TargetShell.Dedicated);
        // Deliberately use an ancestor above the staging parent: an incomplete
        // directory needs no discoverable lock or current/previous pointer.
        string ancestor = Path.GetDirectoryName(Path.GetDirectoryName(f.Destination));
        string marker = Path.Combine(ancestor, CheckpointWriter.DurableCommandArchiveMarker);
        Directory.CreateDirectory(Path.GetDirectoryName(marker));
        File.WriteAllBytes(marker, DurableWorldLayout.Encode(DedicatedWorldProfile.RequiredFeatures));
        Assert(!File.Exists(Path.Combine(ancestor, "world.lock")) && !File.Exists(Path.Combine(ancestor, "current.manifest")),
            "Only the durable layout fence identifies the incomplete ancestor.");
        var before = M4FileSnapshot(ancestor);
        M5StageRefuses(() => f.Prepare(Preparation.TargetShell.Dedicated), "outside existing world directories");
        f.CanStillLockBoth();
        Assert(!Directory.Exists(f.Destination) && M4SameFiles(ancestor, before),
            "No descendant is created and neither source, stage nor incomplete ancestor is changed.");
    }

    private static void M5ExpectExistingWorldBusy(string path)
    {
        try
        {
            using var refused = CheckpointWriter.OpenExistingStoppedWorld(path);
            throw new Exception("A preparation failed to keep both stopped-world leases active.");
        }
        catch (IOException) { }
    }
}
