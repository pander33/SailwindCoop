using System;
using System.IO;
using System.Linq;
using System.Text;

internal static partial class Program
{
    // Use the real preparation, delivery, retirement and startup entry points with generated
    // save/key material only. No Unity, native profile reads or network transport.
    private static void M5SoloTransfersActivatedWorld(M5SoloFixture f)
    {
        var cut = M5SoloMakeDeliveryStage(f);
        using var nativeUnavailable = new FileStream(f.Primary, FileMode.Open, FileAccess.Read, FileShare.None);
        using (var deliver = M5SoloPrepareActivation(f, cut)) f.Deliver(deliver);
        using (var activate = M5SoloPrepareActivation(f, cut))
            Assert(M5SoloActivate(f, activate) == "Activated", "Explicitly elect the canonical Solo world.");
        // A newly activated genesis has no closed WAL yet. Do not invent a journal
        // or fall back to the original native save to satisfy the transfer.
        object genesis = f.Read(cut.Destination)[3];
        string initialFingerprint = (string)genesis.GetType().GetMethod("DurableFingerprint", M5SoloInstance).Invoke(genesis, null);
        IDisposable OpenSource() => (IDisposable)f.Core("CheckpointWriter").GetMethod("OpenExistingStoppedWorld", M5SoloStatic)
            .Invoke(null, new object[] { cut.Destination });
        object SelectForTransfer(IDisposable stopped, string chosen) =>
            f.Core("StoppedWorldCopyCut").GetMethod("CaptureForFullTransfer", M5SoloStatic)
                .Invoke(null, new object[] { stopped, chosen, f.Key, null });
        using (var stopped = OpenSource())
            M5SoloRefuses(() => SelectForTransfer(stopped, initialFingerprint), "checkpoint and stop");
        long generation;
        using (var owner = M5SoloOpenOrdinaryOwner(f, M5SoloPrepareOrdinaryOwner(f, cut)))
            generation = M5SoloFinalizeOwner(owner);
        Assert(generation > 1, "The selected source is an ordinary saved successor, not staged genesis.");
        object[] saved = f.Read(cut.Destination);
        string fingerprint = (string)saved[3].GetType().GetMethod("DurableFingerprint", M5SoloInstance).Invoke(saved[3], null);
        string proof = Path.Combine(cut.Destination, ".world-pack-activated");
        string fence = Path.Combine(cut.Destination, ".world-pack-staged");
        byte[] sourceProof = File.ReadAllBytes(proof), sourceFence = File.ReadAllBytes(fence);
        using (var stopped = OpenSource())
        {
            var authorized = SelectForTransfer(stopped, fingerprint);
            using var pins = (IDisposable)authorized.GetType().GetMethod("HoldSourceOriginForOperation", M5SoloInstance).Invoke(authorized, null);
            foreach (var path in new[] { fence, proof })
            {
                bool prevented = false;
                try { using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
                catch (IOException) { prevented = true; }
                Assert(prevented, "Neither source marker can be rewritten or replaced before the World Pack commit.");
            }
        }
        using var area = (IDisposable)f.Core("StoppedWorldPackDeliveryArea").GetMethod("CreateUnder", M5SoloStatic)
            .Invoke(null, new object[] { f.Root });
        string areaPath = (string)area.GetType().GetProperty("DirectoryPath", M5SoloInstance).GetValue(area, null);
        string destination = Path.Combine(areaPath, "server-world");
        object CreateStage() => area.GetType().GetMethod("CreateEmptyStage", M5SoloInstance).Invoke(area, null);
        var prepare = f.Core("StoppedWorldPackPreparation").GetMethod("CreateVerifiedStage", M5SoloStatic);
        var dedicated = Enum.Parse(f.Core("StoppedWorldPackPreparation+TargetShell"), "Dedicated");
        IDisposable Copy(string key) => (IDisposable)prepare.Invoke(null,
            new object[] { cut.Destination, CreateStage(), destination, dedicated, fingerprint, key });
        string wrongSlot = Path.Combine(Path.GetDirectoryName(f.Key), "coop_identity.8.key");
        File.Copy(f.Key, wrongSlot);
        M5SoloRefuses(() => { using var denied = Copy(wrongSlot); }, "originally selected Embedded owner profile");

        Guid id;
        using (var copy = Copy(f.Key))
        {
            object preview = f.Preview(copy);
            Assert((Guid)M5SoloField(preview, "PendingRecipient") == f.Owner && (long)M5SoloField(preview, "Generation") == generation,
                "The full portable cut keeps the original private recipient and exact successor generation.");
            id = (Guid)copy.GetType().GetMethod("DeliverFenced", M5SoloInstance).Invoke(copy, new[] { area, preview });
        }
        var retireType = f.Core("StoppedWorldPackRetirement");
        object[] selected = { cut.Destination, destination, id, fingerprint, f.Key };
        IDisposable PreparePhase(Type type) => (IDisposable)type.GetMethod("Prepare", M5SoloStatic).Invoke(null, selected);
        string Lookup() => retireType.GetMethod("ReadDeliveredId", M5SoloStatic)
            .Invoke(null, new object[] { cut.Destination, destination, fingerprint, f.Key }).ToString();
        Assert(Lookup() == id.ToString() && !File.Exists(Path.Combine(destination, ".world-pack-activated")) &&
            !File.Exists(Path.Combine(destination, ".world-pack-solo-import")),
            "The delivered World Pack binds the source proof, but does not publish its SWSO2 evidence.");

        // Even a well-formed alternate Solo receipt with the same world, owner and cut is
        // not interchangeable with the exact source proof included in this delivery.
        string[] fields = Encoding.ASCII.GetString(sourceProof).Split('\n');
        fields[5] = (fields[5][0] == '0' ? "1" : "0") + fields[5].Substring(1);
        File.WriteAllBytes(proof, Encoding.ASCII.GetBytes(string.Join("\n", fields)));
        try { M5SoloRefuses(() => Lookup(), "delivered image"); }
        finally { File.WriteAllBytes(proof, sourceProof); }

        void WithoutBothSourceMarkers(Action check)
        {
            File.Delete(proof); File.Delete(fence);
            try { check(); }
            finally { File.WriteAllBytes(fence, sourceFence); File.WriteAllBytes(proof, sourceProof); }
        }
        WithoutBothSourceMarkers(() => M5SoloRefuses(() => { using var denied = PreparePhase(retireType); }, "delivered image"));
        Assert(!File.Exists(Path.Combine(cut.Destination, ".world-pack-retired")), "A downgrade to an ordinary source cannot retire it.");
        using (var retire = PreparePhase(retireType))
            retire.GetType().GetMethod("Retire", M5SoloInstance).Invoke(retire, new[] { f.Preview(retire) });
        var activateType = f.Core("StoppedWorldPackActivation");
        WithoutBothSourceMarkers(() => M5SoloRefuses(() => { using var denied = PreparePhase(activateType); }, "delivered image"));
        using (var activation = PreparePhase(activateType))
            Assert(activation.GetType().GetMethod("Activate", M5SoloInstance).Invoke(activation, new[] { f.Preview(activation) }).ToString()
                == "Committed", "One proper cutover elects the destination.");
        M5SoloRefuses(() => M5SoloPrepareOrdinaryOwner(f, cut), "staged offline");
        Assert(File.Exists(Path.Combine(cut.Destination, ".world-pack-retired")) &&
            !sourceProof.SequenceEqual(File.ReadAllBytes(Path.Combine(destination, ".world-pack-activated"))),
            "The source stays retired; the Dedicated destination has its normal WDP1 audit, not the Solo receipt.");

        Directory.Move(cut.Destination, Path.Combine(f.Root, "withheld-source"));
        using (new FileStream(f.Key, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            object standalone = f.Core("PlayableWorldStartup").GetMethod("PrepareDedicated", M5SoloStatic).Invoke(null,
                new object[] { Path.Combine(destination, "server.config.json"), destination, destination, true, null });
            using var running = M5SoloOpenOrdinaryOwner(f, standalone);
            object db = running.GetType().GetProperty("Database", M5SoloInstance).GetValue(running, null);
            object remainder = f.Core("VanillaOwnerImport").GetMethod("ReadPendingPrivateRecipientForTransfer", M5SoloStatic)
                .Invoke(null, new[] { db });
            Assert((Guid)remainder == f.Owner && (string)M5SoloField(db, "WorldId") == cut.World.ToString("N") &&
                M5SoloFinalizeOwner(running) > generation, "Standalone succeeds without the source/key and preserves unpaid private state.");
        }
        nativeUnavailable.Dispose();
        f.AssertOriginals();
    }
}
