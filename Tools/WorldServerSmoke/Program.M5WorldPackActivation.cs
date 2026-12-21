using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunM5WorldPackActivationTests(string root)
    {
        if (!StoppedWorldPackProof.SupportsActivationVolume(root))
        {
            Console.WriteLine("SKIP M5 destination activation: requires a local Windows NTFS test volume.");
            return;
        }
        Test("M5 only an explicit verified activation lets the retired world's destination reopen normally",
            () => M5ActivationPublishesOnlyDestination(root));
        Test("M5 activation refuses missing retirement, foreign proof, wrong cut and an expired preview",
            () => M5ActivationRejectsUnbound(root));
        Test("M5 a first-rename failure stays fenced and resumes only with fresh exact evidence",
            () => M5ActivationRestartsBeforeCommit(root));
        Test("M5 an interrupted activation cannot replace an occupied final audit",
            () => M5ActivationDoesNotOverwrite(root));
        Test("M5 a lost final activation result reconciles the exact committed cut without another write",
            () => M5ActivationReopensAfterCommit(root));
        Test("M5 committed activation reconciliation refuses changed proof, owner and delivered primary",
            () => M5ActivationRejectsChangedCommittedResult(root));
        Test("M5 incomplete or mismatched retained activation evidence cannot open a writer",
            () => M5ActivationGuardRejectsAmbiguousPairs(root));
        Test("M5 an activated path cannot host a valid checkpoint from a different world",
            () => M5ActivationRejectsForeignCheckpoint(root));
        Test("M5 an activated path cannot reopen a verified checkpoint earlier than its delivery cut",
            () => M5ActivationRejectsPreTransferCut(root));
        Test("M5 a missing literal primary or activation-only directory cannot become a new world",
            () => M5ActivationRejectsMarkerOnlyOrFallback(root));
        Test("M5 an activated writer verifies and never recreates or replaces its checkpoint template",
            () => M5ActivationTemplateMustMatch(root));
        Test("M5 ordinary Embedded Continue selects an already-activated destination without a source or admin grant",
            () => M5EmbeddedContinueUsesActivatedDestination(root));
        Test("M5 a selected transferred Continue cannot lose or replace its audit before opening",
            () => M5EmbeddedContinueRechecksActivationEvidence(root));
        Test("M5 transferred Continue pins the exact primary parsed by startup and rechecks it under the writer lock",
            () => M5EmbeddedContinuePinsPrimary(root));
    }

    private static StoppedWorldPackActivation M5PrepareActivation(M5RetirementFixture f) =>
        StoppedWorldPackActivation.Prepare(f.World.Source, f.Destination, f.Delivery, f.World.Fingerprint, f.World.OwnerKey);

    private static void M5RetireForActivation(M5RetirementFixture f)
    {
        using var retire = f.Prepare();
        retire.Retire(retire.Preview);
    }

    private static PlayableWorldStartup M5OrdinaryStartup(string directory) =>
        PlayableWorldStartup.PrepareDedicated(Path.Combine(directory, "server.config.json"), directory, directory, worldOnly: true);

    private static void M5ActivationOrdinaryHostsRemainBlocked(M5RetirementFixture f)
    {
        M5StageRefuses(() => M5OrdinaryStartup(f.World.Source), "retired for transfer");
        M5StageRefuses(() => M5OrdinaryStartup(f.Destination), "staged offline");
        M5StageRefuses(() => EmbeddedOwnedWorld.SelectCurrent(Path.GetDirectoryName(f.Destination), f.World.WorldId,
            f.World.OwnerKey), "staged offline");
    }

    private static void M5ActivationPublishesOnlyDestination(string root)
    {
        var f = new M5RetirementFixture(root);
        M5RetireForActivation(f);
        var source = M4FileSnapshot(f.World.Source);
        var destination = M4FileSnapshot(f.Destination);
        using (M5PrepareActivation(f)) { }
        Assert(M4SameFiles(f.World.Source, source) && M4SameFiles(f.Destination, destination),
            "An unconfirmed fresh preparation is read-only, including both exclusive lock files.");
        using (var activation = M5PrepareActivation(f))
        {
            var preview = activation.Preview;
            Assert(preview.Source == f.World.Source && preview.Destination == f.Destination && preview.WorldId == f.World.WorldId &&
                preview.Epoch == f.World.Epoch && preview.Generation == f.World.Generation && preview.LastOperation == f.World.LastOperation &&
                string.Equals(preview.Fingerprint, f.World.Fingerprint, StringComparison.OrdinalIgnoreCase) && preview.DeliveryId == f.Delivery &&
                preview.Owner == f.World.Owner && preview.PendingRecipient == f.World.Recipient,
                "The explicit, one-use preview names the same exact retired delivery and recipient.");
            M5ActivationOrdinaryHostsRemainBlocked(f);
            bool competing = Task.Run(() =>
            {
                try { using var other = M5PrepareActivation(f); return false; }
                catch (IOException) { return true; }
            }).GetAwaiter().GetResult();
            Assert(competing, "Only one offline attempt can hold both writers stopped.");

            activation.AfterFenceRetentionForTest = () =>
            {
                M5ExpectExistingWorldBusy(f.World.Source);
                M5ExpectExistingWorldBusy(f.Destination);
                M5ActivationOrdinaryHostsRemainBlocked(f);
                M5FencedDeliveryRefusesReentry(activation.Dispose);
                M5FencedDeliveryRefusesReentry(() => activation.Activate(preview));
            };
            activation.AfterFinalRenameForTest = () =>
            {
                // A common preflight can now recognize activation, but an
                // actual write-capable open cannot cut ahead of these leases.
                M5ExpectExistingWorldBusy(f.World.Source);
                M5ExpectExistingWorldBusy(f.Destination);
                M5StageRefuses(() => M5OrdinaryStartup(f.World.Source), "retired for transfer");
            };
            Assert(!preview.ConfirmsExistingActivation &&
                activation.Activate(preview) == StoppedWorldPackActivation.Outcome.Committed,
                "The first explicit cutover reports a new durable activation.");
        }
        M5ActivationCheckRenames(f, source, destination, committed: true);

        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(f.Destination, out var initial, out var receipts, out _),
            "An ordinary read-only reader can recover the newly activated proof's exact image.");
        var unmodified = M4FileSnapshot(f.Destination);
        using (var unlocked = new CheckpointWriter(f.Destination))
        {
            bool refused = false;
            try { unlocked.WriteCheckpoint(initial, receipts); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("ordinary verified writer lease")) { refused = true; }
            Assert(refused, "An activated image cannot save through an unlocked writer.");
        }
        Assert(M4SameFiles(f.Destination, unmodified), "The rejected unlocked save does not alter the copied image.");

        M5OpenActivatedDestination(f);
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(f.Destination, out _, out _, out var current) &&
            current.Generation > f.World.Generation, "An ordinary host can checkpoint after activation; the audit does not pin it forever.");
        M5OpenActivatedDestination(f);
        Assert(M4SameFiles(f.World.Source, source), "Running and saving the destination does not touch the retained source.");
    }

    private static void M5ActivationRejectsUnbound(string root)
    {
        var f = new M5RetirementFixture(root);
        var other = new M5RetirementFixture(root, f.World);
        var originalBeforeRetirement = M4FileSnapshot(f.World.Source);
        var destination = M4FileSnapshot(f.Destination);
        var otherDestination = M4FileSnapshot(other.Destination);
        M5StageRefuses(() => { using var missing = M5PrepareActivation(f); }, "no durable World Pack retirement proof");
        Assert(M4SameFiles(f.World.Source, originalBeforeRetirement), "A missing proof does not retire the source.");

        M5RetireForActivation(f);
        var source = M4FileSnapshot(f.World.Source);
        M5StageRefuses(() => { using var wrong = M5PrepareActivation(other); }, "does not match the recorded delivery");
        M5StageRefuses(() =>
        {
            string wrong = (f.World.Fingerprint[0] == '0' ? "1" : "0") + f.World.Fingerprint.Substring(1);
            using var invalid = StoppedWorldPackActivation.Prepare(f.World.Source, f.Destination, f.Delivery, wrong, f.World.OwnerKey);
        }, "does not match the recorded delivery");
        M5StageRefuses(() =>
        {
            using var invalid = StoppedWorldPackActivation.Prepare(f.World.Source, f.Destination, f.Delivery, f.World.Fingerprint, f.World.OtherKey);
        }, "matching Embedded origin");

        StoppedWorldPackActivation.Intent expired;
        using (var earlier = M5PrepareActivation(f)) expired = earlier.Preview;
        using (var fresh = M5PrepareActivation(f))
            M5StageRefuses(() => fresh.Activate(expired), "exact World Pack activation preview");
        M5ActivationOrdinaryHostsRemainBlocked(f);
        Assert(M4SameFiles(f.World.Source, source) && M4SameFiles(f.Destination, destination) &&
            M4SameFiles(other.Destination, otherDestination), "Refused intents do not edit any world.");
    }

    private static void M5ActivationRestartsBeforeCommit(string root)
    {
        var f = new M5RetirementFixture(root);
        M5RetireForActivation(f);
        var source = M4FileSnapshot(f.World.Source);
        var destination = M4FileSnapshot(f.Destination);
        M5ActivationBoundaryFault(f, afterCommit: false);
        M5ActivationCheckRenames(f, source, destination, committed: false);
        M5ActivationOrdinaryHostsRemainBlocked(f);

        string primary = Path.Combine(f.Destination, "server.config.json");
        byte[] bytes = File.ReadAllBytes(primary);
        File.AppendAllText(primary, " ");
        var changed = M4FileSnapshot(f.Destination);
        M5StageRefuses(() => { using var wrong = M5PrepareActivation(f); }, "primary configuration changed");
        Assert(M4SameFiles(f.Destination, changed), "Reopening an interrupted attempt never repairs a changed primary file.");
        M5ActivationOrdinaryHostsRemainBlocked(f);
        File.WriteAllBytes(primary, bytes);
        using (var resumed = M5PrepareActivation(f)) resumed.Activate(resumed.Preview);
        M5ActivationCheckRenames(f, source, destination, committed: true);
        M5OpenActivatedDestination(f);
    }

    private static void M5ActivationDoesNotOverwrite(string root)
    {
        var f = new M5RetirementFixture(root);
        M5RetireForActivation(f);
        var source = M4FileSnapshot(f.World.Source);
        var destination = M4FileSnapshot(f.Destination);
        string collision = Path.Combine(f.Destination, StoppedWorldPackProof.ActivatedMarker);
        using (var activation = M5PrepareActivation(f))
        {
            activation.BeforeFinalRenameForTest = () => File.WriteAllText(collision, "unrelated existing metadata");
            M5StageRefuses(() => activation.Activate(activation.Preview), "markers are incomplete or ambiguous");
        }
        M5ActivationOrdinaryHostsRemainBlocked(f);
        Assert(File.ReadAllText(collision) == "unrelated existing metadata", "A competing final file remains untouched.");
        File.Delete(collision); // the test removes only its own colliding file.
        M5ActivationCheckRenames(f, source, destination, committed: false);
    }

    private static void M5ActivationReopensAfterCommit(string root)
    {
        var f = new M5RetirementFixture(root);
        M5RetireForActivation(f);
        var source = M4FileSnapshot(f.World.Source);
        var destination = M4FileSnapshot(f.Destination);
        M5ActivationBoundaryFault(f, afterCommit: true);
        M5ActivationCheckRenames(f, source, destination, committed: true);
        var committed = M4FileSnapshot(f.Destination);
        StoppedWorldPackActivation.Intent stale;
        using (var readOnly = M5PrepareActivation(f)) stale = readOnly.Preview;
        Assert(stale.ConfirmsExistingActivation && M4SameFiles(f.Destination, committed),
            "A fresh preview can distinguish an already committed result without touching the destination.");
        using (var fresh = M5PrepareActivation(f))
            M5StageRefuses(() => fresh.Activate(stale), "Confirm this exact");
        using (var repeat = M5PrepareActivation(f))
        {
            M5ExpectExistingWorldBusy(f.World.Source);
            M5ExpectExistingWorldBusy(f.Destination);
            void UnexpectedWrite() => throw new InvalidOperationException("Reconciliation tried to change a durable marker.");
            repeat.AfterFenceRetentionForTest = UnexpectedWrite;
            repeat.BeforeFinalRenameForTest = UnexpectedWrite;
            repeat.AfterFinalRenameForTest = UnexpectedWrite;
            Assert(repeat.Preview.ConfirmsExistingActivation && repeat.Preview.DeliveryId == f.Delivery &&
                repeat.Preview.PendingRecipient == f.World.Recipient &&
                repeat.Activate(repeat.Preview) == StoppedWorldPackActivation.Outcome.AlreadyCommitted,
                "Retry of the exact committed delivery reports its result, not a second activation.");
        }
        Assert(M4SameFiles(f.World.Source, source) && M4SameFiles(f.Destination, committed),
            "Preparing and confirming an already committed result changes neither world nor its lock files.");

        M5OpenActivatedDestination(f, embedded: true);
        var successor = M4FileSnapshot(f.Destination);
        M5StageRefuses(() => { using var replayed = M5PrepareActivation(f); }, "closed checkpoint manifest or operation cut has changed");
        Assert(M4SameFiles(f.Destination, successor) && M4SameFiles(f.World.Source, source),
            "The historical operation cannot replace a successor after ordinary Continue.");
        M5OpenActivatedDestination(f);
    }

    private static void M5ActivationRejectsChangedCommittedResult(string root)
    {
        var f = new M5RetirementFixture(root);
        M5RetireForActivation(f);
        M5ActivationBoundaryFault(f, afterCommit: true);
        var source = M4FileSnapshot(f.World.Source);
        M5StageRefuses(() =>
        {
            using var wrong = StoppedWorldPackActivation.Prepare(f.World.Source, f.Destination,
                f.Delivery, f.World.Fingerprint, f.World.OtherKey);
        }, "matching Embedded origin");
        M5StageRefuses(() =>
        {
            using var wrong = StoppedWorldPackActivation.Prepare(f.World.Source, f.Destination,
                Guid.NewGuid(), f.World.Fingerprint, f.World.OwnerKey);
        }, "does not match the recorded delivery");

        // Exactly the same destination can contain a syntactically valid but
        // different recipient receipt. Never use it to reconstruct ownership.
        string final = Path.Combine(f.Destination, StoppedWorldPackProof.ActivatedMarker);
        byte[] proof = File.ReadAllBytes(final);
        byte[] changed = (byte[])proof.Clone();
        changed[sizeof(uint) + 3 * 16] ^= 1;
        File.WriteAllBytes(final, changed);
        var wrongAudit = M4FileSnapshot(f.Destination);
        M5StageRefuses(() => { using var wrong = M5PrepareActivation(f); }, "activated World Pack audit changed");
        Assert(M4SameFiles(f.Destination, wrongAudit), "An unrelated activation receipt must remain untouched.");
        File.WriteAllBytes(final, proof);

        string primary = Path.Combine(f.Destination, "server.config.json");
        var committed = M4FileSnapshot(f.Destination);
        using (var readOnly = M5PrepareActivation(f))
        {
            File.AppendAllText(primary, " ");
            string editedPrimary = CheckpointWriter.ComputeSha256Hex(File.ReadAllBytes(primary));
            Assert(editedPrimary != committed["server.config.json"],
                "The authorized preview was followed by an independent test edit.");
            committed["server.config.json"] = editedPrimary;
            M5StageRefuses(() => readOnly.Activate(readOnly.Preview), "primary configuration changed");
        }
        // Snapshot the lock file only after both read-only leases have closed.
        Assert(M4SameFiles(f.World.Source, source) && M4SameFiles(f.Destination, committed),
            "Refusing historical confirmation keeps the independent edit and changes nothing else.");
    }

    private static EmbeddedOwnedWorld M5SelectEmbeddedDestination(M5RetirementFixture f) =>
        EmbeddedOwnedWorld.SelectCurrent(Path.GetDirectoryName(f.Destination), f.World.WorldId, f.World.OwnerKey);

    private static PlayableWorldStartup M5PrepareEmbeddedDestination(EmbeddedOwnedWorld choice) =>
        PlayableWorldStartup.PrepareEmbedded(choice.WorldDirectory, PlayableWorldSelection.ForOwnedWorld(choice));

    private static void M5ActivateTestDestination(M5RetirementFixture f)
    {
        M5RetireForActivation(f);
        using var transaction = M5PrepareActivation(f);
        Assert(transaction.Activate(transaction.Preview) == StoppedWorldPackActivation.Outcome.Committed,
            "The fixture crosses the explicit activation boundary before selecting Continue.");
    }

    private static void M5EmbeddedContinueUsesActivatedDestination(string root)
    {
        var f = new M5RetirementFixture(root);
        M5StageRefuses(() => M5SelectEmbeddedDestination(f), "staged offline");
        M5ActivateTestDestination(f);
        var source = M4FileSnapshot(f.World.Source);
        var expected = M4FileSnapshot(f.Destination);
        M5StageRefuses(() => EmbeddedOwnedWorld.SelectCurrent(Path.GetDirectoryName(f.Destination),
            f.World.WorldId, f.World.OtherKey), "matching Embedded origin");

        using (CheckpointWriter.OpenExistingStoppedWorld(f.World.Source))
        {
            var choice = M5SelectEmbeddedDestination(f);
            Assert(!choice.IsNew && choice.WorldId == f.World.WorldId.ToString("N") &&
                choice.Generation == f.World.Generation && choice.WorldDirectory == f.Destination &&
                M4SameFiles(f.Destination, expected), "Selecting the existing transfer neither starts nor edits it.");
            M5StageRefuses(() => PlayableWorldStartup.PrepareEmbedded(f.World.Source,
                PlayableWorldSelection.ForOwnedWorld(choice)), "redirected outside its selected directory");
            using var server = M5PrepareEmbeddedDestination(choice).Open(new NullTransport());
            Assert(server.Database.WorldId == choice.WorldId && server.Database.WorldEpoch == f.World.Epoch &&
                server.Database.LastOperationId == f.World.LastOperation &&
                VanillaOwnerImport.ReadPendingPrivateRecipientForTransfer(server.Database) == f.World.Recipient &&
                server.Config.AdminIds.SequenceEqual(new[] { f.World.Recipient.ToString("D") }, StringComparer.OrdinalIgnoreCase),
                "The production storage entry reopens exactly one activated world and leaves its distinct recipient and ACL intact.");
            Assert(server.TryFinalizeShutdown(out var error), "Could not stop the synthetic transferred world: " + error);
        }

        Assert(M4SameFiles(f.World.Source, source), "Continue never reads a new stopped proof or writes the original world.");
        var successor = M5SelectEmbeddedDestination(f);
        Assert(successor.Generation > f.World.Generation && !successor.IsNew,
            "A new ordinary selection accepts a verified successor; it does not demand the original transfer cut forever.");
        M5OpenActivatedDestination(f, embedded: true);
    }

    private static void M5EmbeddedContinueRechecksActivationEvidence(string root)
    {
        var f = new M5RetirementFixture(root);
        M5ActivateTestDestination(f);
        var source = M4FileSnapshot(f.World.Source);
        string audit = Path.Combine(f.Destination, StoppedWorldPackProof.ActivatedMarker);
        string retained = Path.Combine(f.Destination, StoppedWorldPackProof.ActivationPendingMarker);

        var choice = M5SelectEmbeddedDestination(f);
        var prepared = M5PrepareEmbeddedDestination(choice);
        byte[] receipt = File.ReadAllBytes(audit);
        byte[] otherRecipient = (byte[])receipt.Clone();
        otherRecipient[sizeof(uint) + 3 * 16] ^= 1;
        File.WriteAllBytes(audit, otherRecipient); // Only this disposable, same-path fixture.
        var edited = M4FileSnapshot(f.Destination);
        M5StageRefuses(() => M5SelectEmbeddedDestination(f), "recorded private import recipient");
        M5StageRefuses(() => { using var other = prepared.Open(new NullTransport()); }, "activation evidence changed");
        Assert(M4SameFiles(f.Destination, edited), "A changed receipt does not update even the writer lock bytes.");
        File.WriteAllBytes(audit, receipt);

        prepared = M5PrepareEmbeddedDestination(choice);
        string savedAudit = Path.Combine(f.World.Root, "saved-test-activation");
        string savedFence = Path.Combine(f.World.Root, "saved-test-fence");
        File.Move(audit, savedAudit);
        File.Move(retained, savedFence);
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(f.Destination, out var db, out _, out var current) &&
            db.WorldId == choice.WorldId && current.Generation == choice.Generation,
            "The unchanged literal checkpoint is valid; absence of both markers alone must invalidate this existing choice.");
        var lost = M4FileSnapshot(f.Destination);
        M5StageRefuses(() => M5PrepareEmbeddedDestination(choice), "activation evidence changed");
        M5StageRefuses(() => { using var other = prepared.Open(new NullTransport()); }, "activation evidence changed");
        Assert(M4SameFiles(f.World.Source, source) && M4SameFiles(f.Destination, lost),
            "Refusing an incomplete transferred choice neither recreates its proof nor repairs its checkpoint.");
        File.Move(savedAudit, audit);
        File.Move(savedFence, retained);
        M5OpenActivatedDestination(f, embedded: true);
    }

    private static void M5EmbeddedContinuePinsPrimary(string root)
    {
        var f = new M5RetirementFixture(root);
        M5ActivateTestDestination(f);
        var source = M4FileSnapshot(f.World.Source);
        var choice = M5SelectEmbeddedDestination(f);
        string configPath = Path.Combine(f.Destination, "server.config.json");
        byte[] original = File.ReadAllBytes(configPath);

        // A syntactically valid same-world primary, even with no semantic
        // change, was not the file whose contents this operator selected.
        File.AppendAllText(configPath, " ");
        var changed = M4FileSnapshot(f.Destination);
        M5StageRefuses(() => M5PrepareEmbeddedDestination(choice), "primary configuration changed");
        Assert(M4SameFiles(f.Destination, changed), "Prepare never replaces a different primary with the selected one.");
        File.WriteAllBytes(configPath, original);

        var prepared = M5PrepareEmbeddedDestination(choice);
        Assert(prepared.Config.ExactPrimaryStartupDigest == CheckpointWriter.ComputeSha256Hex(original),
            "The actual strict parser exposes the immutable digest of the bytes it consumed.");
        File.AppendAllText(configPath, " ");
        changed = M4FileSnapshot(f.Destination);
        M5StageRefuses(() => { using var other = prepared.Open(new NullTransport()); }, "configuration changed during startup");
        Assert(M4SameFiles(f.World.Source, source) && M4SameFiles(f.Destination, changed),
            "The locked open revalidates the parsed primary before checkpoint or writer publication.");
        File.WriteAllBytes(configPath, original);
        M5OpenActivatedDestination(f, embedded: true);
    }

    private static void M5ActivationBoundaryFault(M5RetirementFixture f, bool afterCommit)
    {
        using var activation = M5PrepareActivation(f);
        const string sentinel = "synthetic activation boundary fault";
        Action fault = () =>
        {
            M5ExpectExistingWorldBusy(f.World.Source);
            M5ExpectExistingWorldBusy(f.Destination);
            throw new IOException(sentinel);
        };
        if (afterCommit) activation.AfterFinalRenameForTest = fault;
        else activation.AfterFenceRetentionForTest = fault;
        bool fired = false;
        try { activation.Activate(activation.Preview); }
        catch (IOException ex) when (ex.Message == sentinel) { fired = true; }
        Assert(fired, "The synthetic fault hit the selected boundary without simulating a power failure.");
    }

    private static void M5ActivationGuardRejectsAmbiguousPairs(string root)
    {
        var f = new M5RetirementFixture(root);
        M5RetireForActivation(f);
        var source = M4FileSnapshot(f.World.Source);
        using (var activation = M5PrepareActivation(f)) activation.Activate(activation.Preview);
        var actual = M4FileSnapshot(f.Destination);

        string other = Path.Combine(f.World.Root, "synthetic-foreign-copy", f.World.WorldId.ToString("N"));
        using (var stopped = CheckpointWriter.OpenExistingStoppedWorld(f.Destination))
            M5OwnedPackFixture.CopyFixture(stopped, other);
        var clone = M4FileSnapshot(other);
        M5StageRefuses(() => { using var refused = new CheckpointWriter(other); }, "names another destination");
        M5StageRefuses(() => M5OrdinaryStartup(other), "names another destination");
        Assert(M4SameFiles(other, clone), "Even a complete audit is not portable into a different pathname.");

        string retained = Path.Combine(other, StoppedWorldPackProof.ActivationPendingMarker);
        string final = Path.Combine(other, StoppedWorldPackProof.ActivatedMarker);
        byte[] savedAudit = File.ReadAllBytes(final);
        File.Delete(final); // Model an incomplete recovery in the synthetic clone only.
        M5StageRefuses(() => M5OrdinaryStartup(other), "activation evidence is incomplete");
        M5StageRefuses(() => { using var refused = new CheckpointWriter(other); }, "activation evidence is incomplete");
        File.WriteAllBytes(final, savedAudit);
        File.WriteAllText(retained, "unexpected retained fence");
        M5StageRefuses(() => M5OrdinaryStartup(other), "offline fence changed");
        File.Delete(retained);
        M5StageRefuses(() => M5OrdinaryStartup(other), "activation evidence is incomplete");
        Assert(M4SameFiles(f.World.Source, source) && M4SameFiles(f.Destination, actual),
            "Recovery/reopen refusal in the clone changes neither exact world.");
    }

    private static void M5ActivationRejectsForeignCheckpoint(string root)
    {
        var f = new M5RetirementFixture(root);
        M5RetireForActivation(f);
        var source = M4FileSnapshot(f.World.Source);
        using (var activation = M5PrepareActivation(f)) activation.Activate(activation.Preview);

        var foreign = new M5OwnedPackFixture(f.World.Root);
        string kept = M5MoveOnlySyntheticActivationTestDirectory(f);
        using (var stopped = CheckpointWriter.OpenExistingStoppedWorld(foreign.Source))
            M5OwnedPackFixture.CopyFixture(stopped, f.Destination);
        M5CopyTestActivationEvidence(kept, f.Destination);
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(f.Destination, out var db, out _, out _) &&
            db.WorldId == foreign.WorldId.ToString("N") && db.WorldEpoch == foreign.Epoch,
            "The replacement is a genuine readable checkpoint, not a malformed fixture that would already refuse.");
        var replacement = M4FileSnapshot(f.Destination);
        M5StageRefuses(() => M5OrdinaryStartup(f.Destination), "recorded world lineage");
        M5StageRefuses(() => EmbeddedOwnedWorld.SelectCurrent(Path.GetDirectoryName(f.Destination),
            f.World.WorldId, f.World.OwnerKey), "recorded world lineage");
        M5StageRefuses(() =>
        {
            using var refused = new CheckpointWriter(f.Destination);
            refused.AcquireWorldLock();
        }, "recorded world lineage");
        Assert(M4SameFiles(f.World.Source, source) && M4SameFiles(f.Destination, replacement),
            "Even a direct writer under the normal lock refuses the foreign checkpoint before updating the lock marker or payload.");
    }

    private static void M5ActivationRejectsPreTransferCut(string root)
    {
        var f = new M5RetirementFixture(root);
        M5RetireForActivation(f);
        var source = M4FileSnapshot(f.World.Source);
        using (var activation = M5PrepareActivation(f)) activation.Activate(activation.Preview);

        // These are two genuine generations inside the same disposable world.
        // Keep the exact activation, then substitute verified prior data with
        // the same UUID/origin so only the operation/generation floor rejects it.
        string old = Path.Combine(f.World.Source, "previous.manifest");
        byte[] pointer = File.ReadAllBytes(old);
        var manifest = GenerationManifest.FromJson(System.Text.Encoding.UTF8.GetString(pointer));
        Assert(manifest != null && manifest.Generation < f.World.Generation, "Expected a genuine earlier checkpoint in synthetic source history.");
        string genName = manifest.Generation.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        string from = Path.Combine(f.World.Source, "generations", genName);
        string to = Path.Combine(f.Destination, "generations", genName);
        using (CheckpointWriter.OpenExistingStoppedWorld(f.World.Source))
        {
            foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                string output = Path.Combine(to, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(output));
                File.Copy(file, output);
            }
        }
        File.WriteAllBytes(Path.Combine(f.Destination, "current.manifest"), pointer);
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(f.Destination, out var db, out _, out var current) &&
            db.WorldEpoch == f.World.Epoch && db.WorldId == f.World.WorldId.ToString("N") &&
            current.Generation == manifest.Generation, "The usual read-only loader can verify this earlier real generation.");
        var replacement = M4FileSnapshot(f.Destination);
        M5StageRefuses(() => M5OrdinaryStartup(f.Destination), "predates");
        M5StageRefuses(() => EmbeddedOwnedWorld.SelectCurrent(Path.GetDirectoryName(f.Destination), f.World.WorldId,
            f.World.OwnerKey), "predates");
        M5StageRefuses(() =>
        {
            using var refused = new CheckpointWriter(f.Destination);
            refused.AcquireWorldLock();
        }, "predates");
        Assert(M4SameFiles(f.World.Source, source) && M4SameFiles(f.Destination, replacement),
            "An earlier cut cannot replay the remainder through an activated pathname.");
    }

    private static void M5ActivationRejectsMarkerOnlyOrFallback(string root)
    {
        var f = new M5RetirementFixture(root);
        M5RetireForActivation(f);
        using (var activation = M5PrepareActivation(f)) activation.Activate(activation.Preview);
        M5OpenActivatedDestination(f);
        string current = Path.Combine(f.Destination, "current.manifest");
        string testOnlyStash = Path.Combine(f.World.Root, "synthetic-broken-primary");
        File.Move(current, testOnlyStash);
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(f.Destination, out _, out _, out _),
            "A prior ordinary checkpoint is available, so this is not a vacuous no-fallback result.");
        var fallbackOnly = M4FileSnapshot(f.Destination);
        M5StageRefuses(() => M5OrdinaryStartup(f.Destination), "literal current checkpoint");
        M5StageRefuses(() => EmbeddedOwnedWorld.SelectCurrent(Path.GetDirectoryName(f.Destination), f.World.WorldId,
            f.World.OwnerKey), "literal current checkpoint");
        Assert(M4SameFiles(f.Destination, fallbackOnly), "The exact activated destination is not silently rebound to a fallback.");
        File.Move(testOnlyStash, current);

        string kept = M5MoveOnlySyntheticActivationTestDirectory(f);
        Directory.CreateDirectory(f.Destination);
        M5CopyTestActivationEvidence(kept, f.Destination);
        var markerOnly = M4FileSnapshot(f.Destination);
        Assert(markerOnly.Count == 2 && DedicatedWorldProfile.IsInitializedOrIncomplete(f.Destination),
            "The two exact activation markers in their original path are not a blank New world.");
        M5StageRefuses(() => M5OrdinaryStartup(f.Destination), "literal current checkpoint");
        M5StageRefuses(() => EmbeddedOwnedWorld.SelectCurrent(Path.GetDirectoryName(f.Destination), f.World.WorldId,
            f.World.OwnerKey), "literal current checkpoint");
        M5StageRefuses(() => { using var refused = new CheckpointWriter(f.Destination); }, "literal current checkpoint");
        Assert(M4SameFiles(f.Destination, markerOnly) &&
            Directory.EnumerateFileSystemEntries(f.Destination).Count() == 2,
            "A missing activated payload creates no config, generations or lock.");
    }

    private static void M5ActivationTemplateMustMatch(string root)
    {
        var f = new M5RetirementFixture(root);
        M5RetireForActivation(f);
        var source = M4FileSnapshot(f.World.Source);
        using (var activation = M5PrepareActivation(f)) activation.Activate(activation.Preview);

        string path = CheckpointWriter.TemplatePath(f.Destination);
        byte[] template = File.ReadAllBytes(path);
        using (var ready = new CheckpointWriter(f.Destination))
        {
            ready.AcquireWorldLock();
            bool blocked = false;
            try { ready.EnsureTemplate(new byte[] { 1, 2 }, overwrite: true); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("cannot be created or replaced")) { blocked = true; }
            Assert(blocked && File.ReadAllBytes(path).SequenceEqual(template), "A legitimate writer cannot overwrite its activated template.");
        }

        File.Delete(path); // Disposable fixture only.
        M5AssertBadActivatedTemplateUnchanged(f, "checkpoint template must be an existing regular file");
        File.WriteAllBytes(path, new byte[] { 3, 5, 8, 13 });
        M5AssertBadActivatedTemplateUnchanged(f, "checksum mismatch");
        File.WriteAllBytes(path, template);
        M5OpenActivatedDestination(f);
        Assert(File.ReadAllBytes(path).SequenceEqual(template) && M4SameFiles(f.World.Source, source),
            "An ordinary successor retains the original template and never touches the retired world.");
    }

    private static void M5AssertBadActivatedTemplateUnchanged(M5RetirementFixture f, string reason)
    {
        var before = M4FileSnapshot(f.Destination);
        M5StageRefuses(() =>
        {
            using var refused = new CheckpointWriter(f.Destination);
            refused.AcquireWorldLock();
        }, reason);
        M5StageRefuses(() =>
        {
            using var refused = M5OrdinaryStartup(f.Destination).Open(new NullTransport());
        }, reason);
        Assert(M4SameFiles(f.Destination, before),
            "Refusal leaves even the prior lock bytes, literal pointer, and wrong/missing template unchanged.");
    }

    // Opt-in because it writes a genuinely large checkpoint. The ordinary
    // M5 suite never allocates this payload. No sockets or external I/O.
    private static int RunM5ActivationRuntimeBoundsOnly()
    {
        string temp = Path.GetFullPath(Path.GetTempPath());
        if (!StoppedWorldPackProof.SupportsActivationVolume(temp) ||
            new DriveInfo(Path.GetPathRoot(temp)).AvailableFreeSpace < 640L * 1024 * 1024)
        {
            Console.WriteLine("SKIP M5 activated runtime bounds: requires a local NTFS temp volume with at least 640 MiB free.");
            return 2;
        }
        string root = Path.Combine(temp, "sailwind-m5-activation-runtime-" + Guid.NewGuid().ToString("N"));
        if (Path.GetDirectoryName(root) != temp.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            throw new InvalidOperationException("The generated large fixture is not under the exact temp root.");
        Directory.CreateDirectory(root);
        try
        {
            Test("M5 accepts an ordinary large successor without weakening stopped-transfer bounds",
                () => M5ActivationLargeSuccessor(root));
            Console.WriteLine("M5 activated runtime bounds: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void M5ActivationLargeSuccessor(string root)
    {
        var f = new M5RetirementFixture(root);
        M5RetireForActivation(f);
        var source = M4FileSnapshot(f.World.Source);
        using (var activation = M5PrepareActivation(f)) activation.Activate(activation.Preview);
        GenerationManifest successor;
        // The inline WST8 reader caps individual sidecars at 16 MiB.
        const int rowSize = 16 * 1024 * 1024;
        const int rows = 8;
        const string sidecarPrefix = "fixture:m5-runtime-cap:";
        using (var writer = new CheckpointWriter(f.Destination))
        {
            writer.AcquireWorldLock();
            Assert(writer.TryLoadLatestValid(out var db, out var receipts, out _),
                "Ordinary activated writer loaded its exact current checkpoint.");
            var payload = new byte[rowSize];
            for (int i = 0; i < rows; ++i) db.Sidecars[sidecarPrefix + i] = payload;
            successor = writer.WriteCheckpoint(db, receipts);
        }

        string generation = successor.Generation.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        string pack = Path.Combine(f.Destination, "generations", generation, "sidecars", "sidecars.pack");
        Assert(new FileInfo(pack).Length > 128L * 1024 * 1024 && successor.Generation > f.World.Generation,
            "The genuine successor exceeds the offline byte budget, not the normal writer's accepted output.");
        Assert(!CheckpointWriter.TryLoadCurrentValidReadOnly(f.Destination, out _, out _, out _),
            "The stopped-transfer reader still enforces its existing byte budget.");
        Assert(M5OrdinaryStartup(f.Destination).WorldDirectory == f.Destination &&
            EmbeddedOwnedWorld.SelectCurrent(Path.GetDirectoryName(f.Destination), f.World.WorldId, f.World.OwnerKey) != null,
            "Both ordinary preflights accept the verified large successor without falling back.");

        using (var reopened = new CheckpointWriter(f.Destination))
        {
            reopened.AcquireWorldLock();
            Assert(reopened.TryLoadLatestValid(out var db, out _, out var current) && current.Generation == successor.Generation &&
                db.WorldEpoch == f.World.Epoch && db.Sidecars[sidecarPrefix + (rows - 1)].Length == rowSize,
                "The actual ordinary writer reopens the same literal large successor and its payload.");
        }
        Assert(M4SameFiles(f.World.Source, source), "Large successor and reopen leave the original stopped source intact.");
    }

    private static string M5MoveOnlySyntheticActivationTestDirectory(M5RetirementFixture f)
    {
        string root = Path.GetFullPath(f.World.Root) + Path.DirectorySeparatorChar;
        string original = Path.GetFullPath(f.Destination);
        string kept = Path.GetFullPath(Path.Combine(f.World.Root, "synthetic-held-image"));
        Assert(original.StartsWith(root, StringComparison.Ordinal) && kept.StartsWith(root, StringComparison.Ordinal) &&
            original != kept && !Directory.Exists(kept), "The moved test directory must be inside the exact disposable fixture only.");
        Directory.Move(original, kept);
        return kept;
    }

    private static void M5CopyTestActivationEvidence(string from, string to)
    {
        foreach (string name in new[] { StoppedWorldPackProof.ActivationPendingMarker, StoppedWorldPackProof.ActivatedMarker })
            File.Copy(Path.Combine(from, name), Path.Combine(to, name));
    }

    private static void M5ActivationCheckRenames(M5RetirementFixture f, Dictionary<string, string> source,
        Dictionary<string, string> oldDestination, bool committed)
    {
        var exact = new Dictionary<string, string>(oldDestination, StringComparer.Ordinal);
        exact.Add(StoppedWorldPackProof.ActivationPendingMarker, exact[CheckpointWriter.WorldPackStageMarker]);
        exact.Remove(CheckpointWriter.WorldPackStageMarker);
        if (committed)
        {
            exact.Add(StoppedWorldPackProof.ActivatedMarker, exact[StoppedWorldPackProof.DeliveryMarker]);
            exact.Remove(StoppedWorldPackProof.DeliveryMarker);
        }
        Assert(M4SameFiles(f.World.Source, source) && M4SameFiles(f.Destination, exact),
            "Only the exact metadata names changed; proof bytes and both world images were retained.");
        using var stopped = CheckpointWriter.OpenExistingStoppedWorld(f.World.Source);
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(stopped.RequireStoppedWorldLease(), out var db, out _, out var current) &&
            db.WorldEpoch == f.World.Epoch && current.DurableFingerprint() == f.World.Fingerprint,
            "The retired source still has its exact original readable cut.");
    }

    private static void M5OpenActivatedDestination(M5RetirementFixture f, bool embedded = false)
    {
        M5StageRefuses(() => M5OrdinaryStartup(f.World.Source), "retired for transfer");
        PlayableWorldStartup launch;
        if (embedded)
        {
            var owner = EmbeddedOwnedWorld.SelectCurrent(Path.GetDirectoryName(f.Destination), f.World.WorldId, f.World.OwnerKey);
            launch = PlayableWorldStartup.PrepareEmbedded(owner.WorldDirectory, PlayableWorldSelection.ForOwnedWorld(owner));
        }
        else launch = M5OrdinaryStartup(f.Destination);
        Assert(!launch.CreatedNewConfig, "An activated destination uses its ordinary existing self-contained config.");
        using var server = launch.Open(new NullTransport());
        Assert(server.Database.WorldId == f.World.WorldId.ToString("N") && server.Database.WorldEpoch == f.World.Epoch &&
            server.Database.LastOperationId == f.World.LastOperation && !server.Config.AdminIds.Contains(f.World.Owner.ToString("D")) &&
            VanillaOwnerImport.ReadPendingPrivateRecipientForTransfer(server.Database) == f.World.Recipient,
            "Only the destination hosts the same authoritative world and recipient without reissue or an admin grant.");
        Assert(server.TryFinalizeShutdown(out var error), "Could not stop the synthetic destination: " + error);
    }
}
