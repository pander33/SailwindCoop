using System;
using System.IO;
using System.Linq;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void M5FencedDeliveryRecoverAfterPublish(string root)
    {
        var f = new M5OwnedPackFixture(root);
        var original = M4FileSnapshot(f.Source);
        string destination;
        using (var area = StoppedWorldPackDeliveryArea.CreateUnder(f.Root))
        using (var preparation = M5PrepareDelivery(f, area))
        {
            destination = preparation.Preview.Destination;
            preparation.AfterFencedDestinationLeaseForTest = _ =>
                throw new IOException("simulated interruption before delivery response");
            M5StageRefuses(() => preparation.DeliverFenced(area, preparation.Preview), "failed verification");
        }

        // All original process objects are gone. Derive only a read-only outcome from the
        // selected durable source, target, owner and cut; neither lookup changes any file.
        var published = M4FileSnapshot(destination);
        Guid first = StoppedWorldPackRetirement.ReadDeliveredId(f.Source, destination, f.Fingerprint, f.OwnerKey);
        Guid again = StoppedWorldPackRetirement.ReadDeliveredId(f.Source, destination, f.Fingerprint, f.OwnerKey);
        Assert(first != Guid.Empty && first == again && M4SameFiles(f.Source, original) &&
            M4SameFiles(destination, published), "Repeated recovery returns one durable ID and changes neither world.");
        using (var checkedTarget = CheckpointWriter.OpenExistingStoppedWorld(destination))
            Assert(StoppedWorldPackProof.Read(checkedTarget, retired: false).DeliveryId == first,
                "The ID is the original receipt published with the payload.");
        M5StageRefuses(() => StoppedWorldPackRetirement.ReadDeliveredId(f.Source, destination,
            f.Fingerprint, f.OtherKey), "matching Embedded origin");
        M5StageRefuses(() => StoppedWorldPackRetirement.ReadDeliveredId(f.Source, destination,
            new string('A', 64), f.OwnerKey), "does not match the recorded delivery");
        using (var next = StoppedWorldPackRetirement.Prepare(f.Source, destination, first, f.Fingerprint, f.OwnerKey))
            Assert(next.Preview.DeliveryId == first, "A new retirement preview can use the recovered delivery ID.");
        Assert(!File.Exists(Path.Combine(f.Source, StoppedWorldPackProof.RetirementMarker)),
            "Recovery and a new preview do not close the source.");
        M5StageRefuses(() => CheckpointWriter.RequireUnstagedForHosting(destination), "staged offline");
        File.WriteAllText(Path.Combine(destination, "foreign-entry"), "unrelated");
        M5StageRefuses(() => StoppedWorldPackRetirement.ReadDeliveredId(f.Source, destination,
            f.Fingerprint, f.OwnerKey), "unexpected entry");
    }

    private static void M5FencedDeliveryRecoverBeforePublish(string root)
    {
        var f = new M5OwnedPackFixture(root);
        var original = M4FileSnapshot(f.Source);
        using var area = StoppedWorldPackDeliveryArea.CreateUnder(f.Root);
        using var preparation = M5PrepareDelivery(f, area);
        string destination = preparation.Preview.Destination;
        string mirror = null;
        preparation.BeforeFencedDeliveryRenameForTest = _ =>
        {
            mirror = Directory.EnumerateDirectories(area.DirectoryPath, CheckpointWriter.WorldPackStagePrefix + "*")
                .Single(p => p != preparation.Preview.Stage);
            Assert(File.Exists(Path.Combine(mirror, StoppedWorldPackProof.DeliveryMarker)),
                "The sealed sibling already contains its destination-bound WDP1 receipt.");
            throw new IOException("simulated interruption before directory rename");
        };
        bool interrupted = false;
        try { preparation.DeliverFenced(area, preparation.Preview); }
        catch (IOException e) when (e.Message.Contains("simulated interruption")) { interrupted = true; }
        Assert(interrupted && mirror != null && !Directory.Exists(destination), "No partial destination was published.");
        M5StageRefuses(() => StoppedWorldPackRetirement.ReadDeliveredId(f.Source, mirror,
            f.Fingerprint, f.OwnerKey), "does not match the recorded delivery");
        Assert(M4SameFiles(f.Source, original) && !Directory.Exists(destination),
            "An unpublished private mirror cannot cause retirement, repair or implicit publication.");
    }
}
