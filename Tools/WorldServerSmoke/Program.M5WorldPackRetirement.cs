using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunM5WorldPackRetirementTests(string root)
    {
        if (!StoppedWorldPackDeliveryArea.SupportsLocalVolume(root))
        {
            Console.WriteLine("SKIP M5 source retirement: requires a local fixed Windows test volume.");
            return;
        }
        Test("M5 operator plans a fresh fenced Dedicated delivery without writes and recovers its one immutable attempt",
            () => M5OperatorCliDelivery(root));
        Test("M5 operator delivers into a free game-profile UUID and Dedicated retirement precedes ordinary Owned Continue",
            () => M5OperatorCliEmbeddedDelivery(root));
        Test("M5 read-only locator recovery verifies a real pair, not an attempt or a new mutation",
            () => M5OperatorCliLostReply(root));
        Test("M5 operator CLI reopens exact stopped evidence and requires separate action-specific confirmations",
            () => M5OperatorCli(root));
        Test("M5 one exact retirement retains the original read-only image and rejects a competing attempt",
            () => M5RetirementKeepsImage(root));
        Test("M5 foreign delivery, owner, stale preview and changed cut cannot retire a source",
            () => M5RetirementRejectsAmbiguous(root));
        Test("M5 a fault before the durable retirement boundary leaves the source playable and the copy fenced",
            () => M5RetirementFault(root, afterCommit: false));
        Test("M5 a fault after durable retirement leaves both worlds fenced across reopen",
            () => M5RetirementFault(root, afterCommit: true));
        Test("M5 the delivery proof independently prevents hosting an incomplete restored copy",
            () => M5DeliveryReceiptIsAlsoFence(root));
    }

    private sealed class M5RetirementFixture
    {
        internal readonly M5OwnedPackFixture World;
        internal readonly string Destination;
        internal readonly Guid Delivery;

        internal M5RetirementFixture(string root, M5OwnedPackFixture shared = null)
        {
            World = shared ?? new M5OwnedPackFixture(root);
            using var area = StoppedWorldPackDeliveryArea.CreateUnder(World.Root);
            using var copy = M5PrepareDelivery(World, area);
            Destination = copy.Preview.Destination;
            Delivery = copy.DeliverFenced(area, copy.Preview);
            Assert(Delivery != Guid.Empty, "A completed delivery supplies its exact durable ID without retiring anything.");
        }

        internal StoppedWorldPackRetirement Prepare() =>
            StoppedWorldPackRetirement.Prepare(World.Source, Destination, Delivery, World.Fingerprint, World.OwnerKey);
    }

    private static void M5RetirementKeepsImage(string root)
    {
        var f = new M5RetirementFixture(root);
        var beforeSource = M4FileSnapshot(f.World.Source);
        var beforeDestination = M4FileSnapshot(f.Destination);
        Assert(!File.Exists(Path.Combine(f.World.Source, StoppedWorldPackProof.RetirementMarker)),
            "Delivery alone leaves the original playable.");
        using (var pending = f.Prepare())
        {
            var preview = pending.Preview;
            Assert(preview.DeliveryId == f.Delivery && preview.PendingRecipient == f.World.Recipient &&
                preview.Epoch == f.World.Epoch && preview.LastOperation == f.World.LastOperation,
                "The retirement intent names the exact delivery, cut and original private recipient.");

            bool competing = Task.Run(() =>
            {
                try { using var other = f.Prepare(); return false; }
                catch (IOException) { return true; }
            }).GetAwaiter().GetResult();
            Assert(competing, "Only one stopped lease holder can prepare retirement while the first attempt is open.");
            pending.BeforeFencePublicationForTest = () =>
            {
                M5ExpectExistingWorldBusy(f.World.Source);
                M5ExpectExistingWorldBusy(f.Destination);
                M5FencedDeliveryRefusesReentry(pending.Dispose);
                M5FencedDeliveryRefusesReentry(() => pending.Retire(preview));
            };
            pending.AfterFencePublicationForTest = () =>
            {
                M5ExpectExistingWorldBusy(f.World.Source);
                M5ExpectExistingWorldBusy(f.Destination);
            };
            pending.Retire(preview);
        }
        M5CheckRetiredSource(f, beforeSource, beforeDestination);
        M5StageRefuses(() =>
        {
            using var refused = f.Prepare();
        }, "retired for transfer");
    }

    private static void M5RetirementRejectsAmbiguous(string root)
    {
        var f = new M5RetirementFixture(root);
        var other = new M5RetirementFixture(root, f.World);
        var before = M4FileSnapshot(f.World.Source);
        M5StageRefuses(() =>
        {
            using var refused = StoppedWorldPackRetirement.Prepare(f.World.Source, f.Destination,
                other.Delivery, f.World.Fingerprint, f.World.OwnerKey);
        }, "does not match the recorded delivery");
        M5StageRefuses(() =>
        {
            using var refused = StoppedWorldPackRetirement.Prepare(f.World.Source, f.Destination,
                f.Delivery, f.World.Fingerprint, f.World.OtherKey);
        }, "matching Embedded origin");

        string receiptFile = Path.Combine(f.Destination, StoppedWorldPackProof.DeliveryMarker);
        byte[] receiptBytes = File.ReadAllBytes(receiptFile);
        File.Copy(Path.Combine(other.Destination, StoppedWorldPackProof.DeliveryMarker), receiptFile, overwrite: true);
        M5StageRefuses(() =>
        {
            using var refused = StoppedWorldPackRetirement.Prepare(f.World.Source, f.Destination,
                other.Delivery, f.World.Fingerprint, f.World.OwnerKey);
        }, "does not match the recorded delivery");
        File.WriteAllBytes(receiptFile, receiptBytes);
        Assert(M4SameFiles(f.World.Source, before),
            "Even an authentic receipt for the same source and cut cannot change which destination it names.");

        StoppedWorldPackRetirement.Intent expired;
        using (var previous = f.Prepare()) expired = previous.Preview;
        using (var current = f.Prepare())
            M5StageRefuses(() => current.Retire(expired), "exact World Pack retirement preview");

        string segment = Path.Combine(f.World.Source, "operations", WalJournal.ListClosedTransferSegments(f.World.Source)[0]);
        using (var pending = f.Prepare())
        {
            pending.BeforeFencePublicationForTest = () => File.Delete(segment);
            M5StageRefuses(() => pending.Retire(pending.Preview), "journal differs");
        }
        Assert(!File.Exists(segment) && !File.Exists(Path.Combine(f.World.Source, StoppedWorldPackProof.RetirementMarker)) &&
            before.Where(p => !p.Key.EndsWith(Path.GetFileName(segment), StringComparison.Ordinal))
                .All(p => CheckpointWriter.ComputeSha256Hex(File.ReadAllBytes(Path.Combine(f.World.Source, p.Key))) == p.Value),
            "No refusal rewrites the original or retires it based on a mismatched journal.");
        Assert(M5DestinationStillFenced(f) && M5DestinationStillFenced(other), "No ambiguity ever activates a copy.");
    }

    private static void M5RetirementFault(string root, bool afterCommit)
    {
        var f = new M5RetirementFixture(root);
        var beforeSource = M4FileSnapshot(f.World.Source);
        var beforeDestination = M4FileSnapshot(f.Destination);
        bool fired = false;
        using (var pending = f.Prepare())
        {
            Action fault = () => throw new IOException("synthetic retirement boundary fault");
            if (afterCommit) pending.AfterFencePublicationForTest = fault;
            else pending.BeforeFencePublicationForTest = fault;
            try { pending.Retire(pending.Preview); }
            catch (IOException ex) when (ex.Message == "synthetic retirement boundary fault") { fired = true; }
        }
        Assert(fired, "The harness reached the requested durable boundary.");
        if (afterCommit) M5CheckRetiredSource(f, beforeSource, beforeDestination);
        else
        {
            Assert(M4SameFiles(f.World.Source, beforeSource) && M4SameFiles(f.Destination, beforeDestination),
                "A pre-publication fault changes neither world, including the absence of the retirement fence.");
            var old = PlayableWorldStartup.PrepareDedicated(Path.Combine(f.World.Source, "server.config.json"),
                f.World.Source, f.World.Source, worldOnly: true);
            Assert(old.WorldDirectory == f.World.Source && !old.CreatedNewConfig && M5DestinationStillFenced(f),
                "A fresh ordinary source can proceed before the commit, never its delivered copy.");
        }
    }

    private static void M5DeliveryReceiptIsAlsoFence(string root)
    {
        var f = new M5RetirementFixture(root);
        var source = M4FileSnapshot(f.World.Source);
        var destination = M4FileSnapshot(f.Destination);
        string incomplete = Path.Combine(f.World.Root, "incomplete-copy", f.World.WorldId.ToString("N"));
        // Model an incomplete recovery in a different synthetic directory.
        // Do not remove protection from the actual delivered fixture.
        using (var locked = CheckpointWriter.OpenExistingStoppedWorld(f.Destination))
        {
            foreach (string file in Directory.EnumerateFiles(locked.RequireStoppedWorldLease(), "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(f.Destination, file);
                if (relative == CheckpointWriter.WorldPackStageMarker) continue;
                string output = Path.Combine(incomplete, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(output));
                if (relative == "world.lock") File.WriteAllBytes(output, Array.Empty<byte>());
                else File.Copy(file, output);
            }
        }
        var copyBefore = M4FileSnapshot(incomplete);
        Assert(File.Exists(Path.Combine(incomplete, StoppedWorldPackProof.DeliveryMarker)) &&
            !File.Exists(Path.Combine(incomplete, CheckpointWriter.WorldPackStageMarker)),
            "Only the durable delivery proof bars this incomplete copy.");
        M5StageRefuses(() => PlayableWorldStartup.PrepareDedicated(Path.Combine(incomplete, "server.config.json"),
            incomplete, incomplete, worldOnly: true), "staged offline");
        M5StageRefuses(() => EmbeddedOwnedWorld.SelectCurrent(Path.GetDirectoryName(incomplete), f.World.WorldId,
            f.World.OwnerKey), "staged offline");
        M5StageRefuses(() => { using var writer = new CheckpointWriter(incomplete); }, "staged offline");
        Assert(M4SameFiles(incomplete, copyBefore) && M4SameFiles(f.World.Source, source) &&
            M4SameFiles(f.Destination, destination), "Refusal never changes any of the three inventories.");
        var original = PlayableWorldStartup.PrepareDedicated(Path.Combine(f.World.Source, "server.config.json"),
            f.World.Source, f.World.Source, worldOnly: true);
        Assert(original.WorldDirectory == f.World.Source && !original.CreatedNewConfig, "An original has not retired implicitly.");
    }

    private static void M5CheckRetiredSource(M5RetirementFixture f,
        System.Collections.Generic.Dictionary<string, string> expectedSource,
        System.Collections.Generic.Dictionary<string, string> expectedDestination)
    {
        var actual = M4FileSnapshot(f.World.Source);
        Assert(actual.Remove(StoppedWorldPackProof.RetirementMarker) && actual.Count == expectedSource.Count &&
            expectedSource.All(p => actual.TryGetValue(p.Key, out string hash) && hash == p.Value) &&
            M4SameFiles(f.Destination, expectedDestination),
            "Only the new retirement marker changes: payload, profiles, receiving copy and original lock bytes stay identical.");

        // Fresh readers see the same primary and the exact durable proof, not
        // a success inferred from an exception, timestamp, or stale handle.
        using (var source = CheckpointWriter.OpenExistingStoppedWorld(f.World.Source))
        using (var delivered = CheckpointWriter.OpenExistingStoppedWorld(f.Destination))
        {
            Assert(StoppedWorldPackProof.Read(source, retired: true).SameDelivery(StoppedWorldPackProof.Read(delivered, retired: false)) &&
                CheckpointWriter.TryLoadCurrentValidReadOnly(source.RequireStoppedWorldLease(), out var db, out _, out var current) &&
                db.WorldEpoch == f.World.Epoch && current.DurableFingerprint() == f.World.Fingerprint,
                "A reopened retired source is still fully readable with its exact same cut and delivery receipt.");
        }
        const string retired = "retired for transfer";
        M5StageRefuses(() => PlayableWorldStartup.PrepareDedicated(Path.Combine(f.World.Source, "server.config.json"),
            f.World.Source, f.World.Source, worldOnly: true), retired);
        M5StageRefuses(() => EmbeddedOwnedWorld.SelectCurrent(Path.GetDirectoryName(f.World.Source), f.World.WorldId,
            f.World.OwnerKey), retired);
        M5StageRefuses(() =>
        {
            using var writer = new CheckpointWriter(f.World.Source);
        }, retired);
        Assert(M5DestinationStillFenced(f), "A successful retirement is never itself a permission to start the destination.");
    }

    private static bool M5DestinationStillFenced(M5RetirementFixture f)
    {
        M5StageRefuses(() => PlayableWorldStartup.PrepareDedicated(Path.Combine(f.Destination, "server.config.json"),
            f.Destination, f.Destination, worldOnly: true), "staged offline");
        return File.Exists(Path.Combine(f.Destination, CheckpointWriter.WorldPackStageMarker));
    }
}
