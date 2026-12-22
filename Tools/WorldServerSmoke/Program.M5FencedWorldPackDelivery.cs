using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.WorldServer;
using Preparation = SailwindCoop.WorldServer.StoppedWorldPackPreparation;

internal static partial class Program
{
    private static void RunM5FencedPackDeliveryTests(string root)
    {
        if (!StoppedWorldPackDeliveryArea.SupportsLocalVolume(root))
        {
            Console.WriteLine("SKIP M5 fenced delivery: requires a local fixed Windows test volume.");
            return;
        }

        Test("M5 the published image already has its original delivery ID after a lost response",
            () => M5FencedDeliveryRecoverAfterPublish(root));
        Test("M5 a sealed but unpublished delivery cannot be adopted before the directory rename",
            () => M5FencedDeliveryRecoverBeforePublish(root));
        Test("M5 delivers a distinct, still fenced payload while all authoritative leases remain live",
            () => M5FencedDeliverySuccess(root));
        Test("M5 no-overwrite delivery refuses a destination created at the atomic move",
            () => M5FencedDeliveryLateCollision(root));
        Test("M5 a post-move verification failure keeps the delivered fence and both originals",
            () => M5FencedDeliveryVerificationFailure(root));
        Test("M5 fenced delivery requires the exact preview and its own live destination area",
            () => M5FencedDeliveryExactChoice(root));
        Test("M5 the final pre-rename check rejects a changed mirror fence without moving the payload",
            () => M5FencedDeliveryMirrorTamper(root));
    }

    private static Preparation M5PrepareDelivery(M5OwnedPackFixture f, StoppedWorldPackDeliveryArea area)
    {
        string stage = area.CreateEmptyStage();
        string destination = Path.Combine(area.DirectoryPath, f.WorldId.ToString("N"));
        return Preparation.CreateVerifiedStage(f.Source, stage, destination, Preparation.TargetShell.Embedded,
            f.Fingerprint, f.OwnerKey);
    }

    private static Dictionary<string, string> M5FencedPhysicalImage(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(p => Path.GetFileName(p) != "world.lock" && Path.GetFileName(p) != StoppedWorldPackProof.DeliveryMarker)
            .ToDictionary(p => Path.GetRelativePath(directory, p),
                p => CheckpointWriter.ComputeSha256Hex(File.ReadAllBytes(p)), StringComparer.Ordinal);

    private static bool M5SameFencedPhysicalImage(string directory, Dictionary<string, string> expected)
    {
        var current = M5FencedPhysicalImage(directory);
        return expected.Count == current.Count && expected.All(p => current.TryGetValue(p.Key, out string hash) && hash == p.Value);
    }

    private static void M5FencedDeliverySuccess(string root)
    {
        var f = new M5OwnedPackFixture(root);
        var source = M4FileSnapshot(f.Source);
        using var area = StoppedWorldPackDeliveryArea.CreateUnder(f.Root);
        using var copy = M5PrepareDelivery(f, area);
        var preview = copy.Preview;
        var stage = M5FencedPhysicalImage(preview.Stage);
        bool checkedBefore = false, checkedAfter = false;
        copy.BeforeFencedDeliveryRenameForTest = destination =>
        {
            Assert(destination == preview.Destination && !Directory.Exists(destination), "No destination existed at final authorization.");
            M5ExpectExistingWorldBusy(preview.Source);
            M5ExpectExistingWorldBusy(preview.Stage);
            M5FencedDeliveryRefusesReentry(copy.Dispose);
            M5FencedDeliveryRefusesReentry(() => copy.ConfirmPreparation(preview));
            M5FencedDeliveryRefusesReentry(() => copy.DeliverFenced(area, preview));
            M5FencedDeliveryRefusesReentry(area.Dispose);
            M5FencedDeliveryRefusesReentry(() => area.WithExactDestination(preview.Stage, destination,
                (_, slot) => throw new Exception("An inner reservation must not allocate another payload.")));
            M5ExpectExistingWorldBusy(preview.Source);
            M5ExpectExistingWorldBusy(preview.Stage);
            string key = CheckpointWriter.ComputeSha256Hex(Encoding.UTF8.GetBytes(Path.GetFileName(destination).ToUpperInvariant()));
            string reservation = Path.Combine(area.DirectoryPath, ".delivery-target-" + key + ".lease");
            bool alreadyReserved = false;
            try
            {
                using var second = new FileStream(reservation, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { alreadyReserved = true; }
            Assert(alreadyReserved, "The exact destination has an independent CreateNew reservation during the move.");
            string payload = Directory.EnumerateDirectories(area.DirectoryPath, CheckpointWriter.WorldPackStagePrefix + "*")
                .Single(p => p != preview.Stage);
            Assert(M5SameFencedPhysicalImage(payload, stage) &&
                File.Exists(Path.Combine(payload, CheckpointWriter.WorldPackStageMarker)),
                "Only a distinct, byte-pinned, already fenced payload can move.");
            checkedBefore = true;
        };
        copy.AfterFencedDestinationLeaseForTest = destination =>
        {
            M5ExpectExistingWorldBusy(preview.Source);
            M5ExpectExistingWorldBusy(preview.Stage);
            M5ExpectExistingWorldBusy(destination);
            M5FencedDeliveryRefusesReentry(copy.Dispose);
            M5FencedDeliveryRefusesReentry(area.Dispose);
            M5ExpectExistingWorldBusy(preview.Source);
            M5ExpectExistingWorldBusy(preview.Stage);
            M5ExpectExistingWorldBusy(destination);
            checkedAfter = true;
        };
        Guid deliveryId = copy.DeliverFenced(area, preview);
        Assert(deliveryId != Guid.Empty && checkedBefore && checkedAfter &&
            M5SameFencedPhysicalImage(preview.Destination, stage) && M5SameFencedPhysicalImage(preview.Stage, stage) &&
            M4SameFiles(f.Source, source) && Directory.Exists(preview.Stage),
            "Delivery does not rename, alter or unlock both originals to make the move succeed.");
        using (var stopped = CheckpointWriter.OpenExistingStoppedWorld(preview.Destination))
        {
            Assert(StoppedWorldPackProof.Read(stopped, retired: false).DeliveryId == deliveryId &&
                CheckpointWriter.TryLoadCurrentValidReadOnly(stopped.RequireStoppedWorldLease(), out var db, out _, out var current) &&
                db.WorldEpoch == f.Epoch && f.Fingerprint == current.DurableFingerprint() &&
                VanillaOwnerImport.ReadPendingPrivateRecipientForTransfer(db) == f.Recipient,
                "The exact delivered checkpoint and recipient are independently readable under the destination lease.");
        }
        M5StageRefuses(() => PlayableWorldStartup.PrepareDedicated(Path.Combine(preview.Destination, "server.config.json"),
            preview.Destination, preview.Destination, worldOnly: true), "staged offline");
        M5StageRefuses(() => EmbeddedOwnedWorld.SelectCurrent(area.DirectoryPath, f.WorldId, f.OwnerKey), "staged offline");
        bool consumed = false;
        try { copy.DeliverFenced(area, preview); }
        catch (InvalidOperationException) { consumed = true; }
        Assert(consumed, "A delivered authorization cannot be replayed.");
    }

    private static void M5FencedDeliveryRefusesReentry(Action attempt)
    {
        bool refused = false;
        try { attempt(); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("active operation")) { refused = true; }
        Assert(refused, "A nested release or consuming action must not run inside the active attempt.");
    }

    private static void M5FencedDeliveryLateCollision(string root)
    {
        var f = new M5OwnedPackFixture(root);
        var source = M4FileSnapshot(f.Source);
        using var area = StoppedWorldPackDeliveryArea.CreateUnder(f.Root);
        using var copy = M5PrepareDelivery(f, area);
        var preview = copy.Preview;
        var stage = M5FencedPhysicalImage(preview.Stage);
        string sentinel = Path.Combine(preview.Destination, "do-not-replace.txt");
        copy.BeforeFencedDeliveryRenameForTest = destination =>
        {
            Directory.CreateDirectory(destination);
            File.WriteAllText(sentinel, "late external destination");
        };
        bool refused = false;
        try { copy.DeliverFenced(area, preview); }
        catch (IOException ex) when (ex.Message.Contains("non-overwriting World Pack move")) { refused = true; }
        Assert(refused && File.ReadAllText(sentinel) == "late external destination" &&
            Directory.EnumerateFileSystemEntries(preview.Destination).Single() == sentinel &&
            M5SameFencedPhysicalImage(preview.Stage, stage) && M4SameFiles(f.Source, source),
            "The atomic move preserves a competing destination even after the earlier absence check.");
        string pending = Directory.EnumerateDirectories(area.DirectoryPath, CheckpointWriter.WorldPackStagePrefix + "*")
            .Single(p => p != preview.Stage);
        Assert(File.Exists(Path.Combine(pending, CheckpointWriter.WorldPackStageMarker)) &&
            !Directory.EnumerateFiles(area.DirectoryPath, ".delivery-target-*").Any(),
            "The original payload remains fenced and the exact reservation releases.");
    }

    private static void M5FencedDeliveryVerificationFailure(string root)
    {
        var f = new M5OwnedPackFixture(root);
        var source = M4FileSnapshot(f.Source);
        using var area = StoppedWorldPackDeliveryArea.CreateUnder(f.Root);
        using var copy = M5PrepareDelivery(f, area);
        var preview = copy.Preview;
        var stage = M5FencedPhysicalImage(preview.Stage);
        copy.AfterFencedDestinationLeaseForTest = destination =>
        {
            M5ExpectExistingWorldBusy(preview.Source);
            M5ExpectExistingWorldBusy(preview.Stage);
            M5ExpectExistingWorldBusy(destination);
            File.AppendAllText(Path.Combine(destination, "current.manifest"), "\nchanged after the move");
        };
        M5StageRefuses(() => copy.DeliverFenced(area, preview), "failed verification");
        Assert(File.Exists(Path.Combine(preview.Destination, CheckpointWriter.WorldPackStageMarker)) &&
            M5SameFencedPhysicalImage(preview.Stage, stage) && M4SameFiles(f.Source, source),
            "Refusal leaves the moved copy fenced; it never repairs, starts or deletes it.");
        using (CheckpointWriter.OpenExistingStoppedWorld(preview.Source))
        using (CheckpointWriter.OpenExistingStoppedWorld(preview.Stage))
        using (CheckpointWriter.OpenExistingStoppedWorld(preview.Destination)) { }
        M5StageRefuses(() =>
        {
            using var refused = new CheckpointWriter(preview.Destination);
        }, "staged offline");
    }

    private static void M5FencedDeliveryMirrorTamper(string root)
    {
        var f = new M5OwnedPackFixture(root);
        var source = M4FileSnapshot(f.Source);
        using var area = StoppedWorldPackDeliveryArea.CreateUnder(f.Root);
        using var copy = M5PrepareDelivery(f, area);
        var preview = copy.Preview;
        var stage = M5FencedPhysicalImage(preview.Stage);
        string changedMarker = null;
        copy.BeforeFencedDeliveryRenameForTest = _ =>
        {
            string payload = Directory.EnumerateDirectories(area.DirectoryPath, CheckpointWriter.WorldPackStagePrefix + "*")
                .Single(p => p != preview.Stage);
            changedMarker = Path.Combine(payload, CheckpointWriter.WorldPackStageMarker);
            File.WriteAllText(changedMarker, "unverified replacement during the callback");
        };
        M5StageRefuses(() => copy.DeliverFenced(area, preview), "World Pack file changed");
        Assert(changedMarker != null && File.ReadAllText(changedMarker) == "unverified replacement during the callback" &&
            !Directory.Exists(preview.Destination) && M4SameFiles(f.Source, source) && M5SameFencedPhysicalImage(preview.Stage, stage),
            "The original scopes stay read-only and a changed marker is not moved or repaired.");
    }

    private static void M5FencedDeliveryExactChoice(string root)
    {
        var f = new M5OwnedPackFixture(root);
        using var area = StoppedWorldPackDeliveryArea.CreateUnder(f.Root);
        using var other = StoppedWorldPackDeliveryArea.CreateUnder(f.Root);
        Preparation.Intent expired;
        using (var previous = M5PrepareDelivery(f, area)) expired = previous.Preview;

        using (var fresh = M5PrepareDelivery(f, area))
            M5StageRefuses(() => fresh.DeliverFenced(area, expired), "exact stopped transfer preview");
        using (var fresh = M5PrepareDelivery(f, area))
            M5StageRefuses(() => fresh.DeliverFenced(other, fresh.Preview), "exact siblings in this owned delivery area");
        Assert(!Directory.Exists(expired.Destination) && !Directory.EnumerateDirectories(other.DirectoryPath).Any(),
            "A fresh area or stale authorization cannot deliver any bytes to a destination.");
    }
}
