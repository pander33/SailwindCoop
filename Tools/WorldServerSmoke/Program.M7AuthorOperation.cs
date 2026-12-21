using System;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using Ex = SailwindCoop.WorldServer.ModStateStore.AtomicModCompassPurchase;
using Client = SailwindCoop.Runtime.AtomicCheckoutClient;
using J = SailwindCoop.Sync.AtomicOperationPendingJournal;
using W = SailwindCoop.Net.AtomicIntentWire;
using Sample = SailwindCoop.Experimental.ExperimentalAtomicAuthorOperation;

internal static partial class Program
{
    static void RunM7AuthorExample(string root)
    {
        Test("M7 author example: unsupported sessions and unapproved handles cannot allocate or send",
            () => M7AuthorUnsupported(root));
        Test("M7 author example: one existing A11 commit, exact Status and durable author handoff across restarts",
            () => M7AuthorLostReply(root));
        Test("M7 author example: a known no-effect receipt is persisted before the exact slot is cleared",
            () => M7AuthorNoEffectHandoff(root));
        Test("M7 author example: an ordinary legacy receipt does not resolve a pending typed key after restart",
            () => M7AuthorLegacyReceiptIsolated(root));
    }

    static void M7AuthorUnsupported(string root)
    {
        string path = NewIntentPath(root);
        var db = M7CompassWorld(100, out var buyer, out var other);
        using var s = new M7CompassFixture(path, db, buyer, other);
        uint revision = s.SetCounter(7);
        var client = s.OpenLocalJournal(Path.Combine(path, "private-slot"));
        bool negotiated = false;
        var sample = new Sample(client, () => negotiated);
        var id = Guid.NewGuid();
        var key = new W.Key(s.Scope, 1, id);
        var handle = Sample.Handle.Restore(key, M7CompassFixture.Price);
        ulong cut = db.LastOperationId;
        Assert(sample.DescribeNew(id, M7CompassFixture.Price, out var draft) == Sample.Decision.Unsupported && draft == null &&
            sample.ReadStatusOnly(handle, out var ask) == Sample.Decision.Unsupported && ask == null &&
            sample.PrepareExplicit(null, handle, out var prep) == Sample.Decision.Unsupported && prep == null,
            "a missing session capability cannot select a draft, queue a request or fall back to v4");
        negotiated = true;
        Assert(sample.DescribeNew(Guid.Empty, M7CompassFixture.Price, out _) == Sample.Decision.Refused &&
            sample.PrepareExplicit(null, handle, out _) == Sample.Decision.Refused &&
            handle.PrepareExplicit(client) == null &&
            sample.ReadStatusOnly(handle, out _) == Sample.Decision.Refused &&
            client.TryReadCurrentJournal(out var state) && !state.Pending && db.LastOperationId == cut &&
            db.Players[buyer].Currencies[0] == 100 && db.Items.Count == 0 &&
            s.Counter(out uint still) == 7 && still == revision,
            "a restored key alone cannot create a draft, send or change the real actor or WAL");
    }

    static void M7AuthorLostReply(string root)
    {
        string path = NewIntentPath(root), local = Path.Combine(path, "private-slot");
        string record = Path.Combine(local, "fixture-business-operation.bin");
        var db = M7CompassWorld(100, out var buyer, out var other, CatalogClosureFeatures);
        using var cp = new CheckpointWriter(path);
        cp.AcquireWorldLock(); cp.CreateFreshDurableCommandLayout(db.RequiredDurableFeatures); cp.EnsureTemplate();
        M7CompassFixture.StageFixtureCatalog(path, db);
        W.Frame lostReply;
        Sample.Attempt oldConfirm = null;
        Sample.Draft oldDraft;
        ulong operation;
        uint item, revision;
        byte[] receipt;
        var authorId = Guid.NewGuid(); // The caller, not the checkout, supplies this ID once.

        using (var s = new M7CompassFixture(path, db, buyer, other))
        {
            cp.WriteAdminBaseline(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
            s.SetCounter(7);
            var original = s.OpenLocalJournal(local);
            var sample = new Sample(original, () => true);
            Assert(sample.DescribeNew(authorId, M7CompassFixture.Price, out oldDraft) == Sample.Decision.Ready &&
                oldDraft.Operation.Key.Id == authorId && oldDraft.Operation.Key.Stream.Equals(s.Scope) &&
                oldDraft.Operation.Key.Sequence == 1 && original.TryReadCurrentJournal(out var before) && !before.Pending,
                "describing a draft selects scope and sequence without recording consent");

            WriteM7AuthorRecord(record, oldDraft.Operation);
            var recorded = ReadM7AuthorRecord(record);
            var wrongBytes = Sample.Handle.Restore(recorded.Key, recorded.DisplayedDebit + 1);
            Assert(sample.PrepareExplicit(oldDraft, wrongBytes, out _) == Sample.Decision.Refused, "changed author bytes");
            Assert(sample.PrepareExplicit(oldDraft, recorded, out var prepare) == Sample.Decision.Ready &&
                prepare.Frame.K.Id == authorId && prepare.Frame.BodyEquals(Ex.Request(recorded.DisplayedDebit)),
                "exact caller-confirmed bytes are recorded and sent unchanged");
            var q = DeliverM7AuthorFrame(s, prepare);
            Assert(sample.Observe(prepare, q, out _) == Client.Notice.Quoted &&
                sample.ConfirmExplicit(sample.CurrentOffer, out oldConfirm) == Sample.Decision.Ready &&
                original.TryReadCurrentJournal(out var pending) && pending.K.Equals(recorded.Key) &&
                pending.Phase == J.Stage.ConfirmRecorded &&
                sample.PrepareExplicit(oldDraft, recorded, out var duplicate) == Sample.Decision.StatusRequired && duplicate == null,
                "the existing journal records one confirmed intent; another Begin cannot allocate a key");

            ulong priorCut = db.LastOperationId;
            lostReply = DeliverM7AuthorFrame(s, oldConfirm);
            Assert(lostReply.Type == W.Tag.Applied && lostReply.Operation == priorCut + 1, "one real commit");
            receipt = lostReply.CopyBody();
            Assert(Ex.TryReceipt(receipt, out var applied), "existing A11 receipt decoder");
            operation = lostReply.Operation; item = applied.Native.ItemId; revision = applied.ModRevision;
            AssertM7CompassPaid(s, s.From(recorded.Key), operation, item, revision, receipt, readStatus: false);
            // Deliberately never show this reply to the first client.
        }

        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(path, out var genesis, out _, out _) &&
            genesis.Items.Count == 0 && genesis.Players[buyer].Currencies[0] == 100, "recover commit from WAL, not checkpoint");
        var saved = ReadM7AuthorRecord(record);
        string history = Path.Combine(local, "fixture-business-result.bin");
        Sample.Receipt lostAck;
        ulong laterCut;
        W.Frame observed;
        using (var recovered = new M7CompassFixture(path, genesis, buyer, other))
        {
            var rejoin = recovered.OpenLocalJournal(local);
            bool negotiated = false;
            var restored = new Sample(rejoin, () => negotiated);
            Assert(restored.ReadStatusOnly(saved, out var unavailable) == Sample.Decision.Unsupported && unavailable == null &&
                rejoin.TryReadCurrentJournal(out var kept) && kept.K.Equals(saved.Key) && kept.Phase == J.Stage.ConfirmRecorded,
                "loss of capability after reconnect must keep the original unresolved consent without sending");
            negotiated = true;
            var scope = saved.Key.Stream;
            Sample.Handle OtherKey(Guid world, ulong epoch, Guid lineage, Guid actor) => Sample.Handle.Restore(
                new W.Key(new W.Scope(world, epoch, lineage, actor), saved.Key.Sequence, saved.Key.Id), saved.DisplayedDebit);
            ulong cut = recovered.Db.LastOperationId;
            Assert(saved.Key.Id == authorId && restored.CurrentOffer == null &&
                restored.PrepareExplicit(oldDraft, saved, out var retry) == Sample.Decision.StatusRequired && retry == null &&
                restored.ConfirmExplicit(null, out _) == Sample.Decision.Refused &&
                restored.ReadStatusOnly(Sample.Handle.Restore(saved.Key, saved.DisplayedDebit + 1), out _) == Sample.Decision.Refused &&
                restored.ReadStatusOnly(Sample.Handle.Restore(new W.Key(scope, saved.Key.Sequence, Guid.NewGuid()),
                    saved.DisplayedDebit), out _) == Sample.Decision.Refused &&
                restored.ReadStatusOnly(OtherKey(Guid.NewGuid(), scope.Epoch, scope.Lineage, scope.Actor), out _) == Sample.Decision.Refused &&
                restored.ReadStatusOnly(OtherKey(scope.World, scope.Epoch + 1, scope.Lineage, scope.Actor), out _) == Sample.Decision.Refused &&
                restored.ReadStatusOnly(OtherKey(scope.World, scope.Epoch, Guid.NewGuid(), scope.Actor), out _) == Sample.Decision.Refused &&
                restored.ReadStatusOnly(OtherKey(scope.World, scope.Epoch, scope.Lineage, other), out _) == Sample.Decision.Refused,
                "restored operation cannot execute or be relabeled as another actor/world/lineage or command");

            Assert(restored.ReadStatusOnly(saved, out var status) == Sample.Decision.Ready && status.Frame.Type == W.Tag.Status &&
                status.Frame.K.Equals(saved.Key) && status.Frame.BodySize == 0 &&
                restored.Observe(status, lostReply, out _) == Client.Notice.Ignored,
                "a current-route Status queries only the original key; the old route cannot resolve it");
            var result = DeliverM7AuthorFrame(recovered, status);
            var malformed = new W.Frame(W.Tag.Applied, result.Run, result.K, result.Cut, result.LastClosed,
                result.Operation, payload: new byte[] { 1 });
            Assert(restored.Observe(status, malformed, out _) == Client.Notice.Ignored &&
                rejoin.TryReadCurrentJournal(out var stillPending) && stillPending.Pending,
                "a malformed terminal reply cannot discard exact local recovery");
            var collector = new Sample.ReceiptFile(history, saved);
            Assert(restored.Observe(status, result, out var shown) == Client.Notice.ReceiptPending &&
                shown.Outcome.OperationId == operation && shown.Outcome.Purchase?.Native.ItemId == item &&
                shown.Outcome.Purchase?.ModRevision == revision && result.BodyEquals(receipt) &&
                rejoin.TryReadCurrentJournal(out var received) && received.K.Equals(saved.Key) && received.Pending &&
                !File.Exists(history), "verified Status alone does not clear local pending or pretend the caller stored the result");

            string corrupt = Path.Combine(local, "corrupt.bin");
            File.WriteAllBytes(corrupt, new byte[] { 117 });
            var corruptCollector = new Sample.ReceiptFile(corrupt, saved);
            var wrongCollector = new Sample.ReceiptFile(history, Sample.Handle.Restore(saved.Key, saved.DisplayedDebit + 1));
            string unusable = Path.Combine(local, "not-a-file");
            Directory.CreateDirectory(unusable);
            Assert(restored.Acknowledge(shown, corruptCollector) == Client.Notice.ReceiptPending &&
                !corruptCollector.TryRead(out _) && File.ReadAllBytes(corrupt).AsSpan().SequenceEqual(new byte[] { 117 }) &&
                restored.Acknowledge(shown, wrongCollector) == Client.Notice.ReceiptPending &&
                restored.Acknowledge(shown, new Sample.ReceiptFile(unusable, saved)) == Client.Notice.ReceiptPending &&
                rejoin.TryReadCurrentJournal(out var afterIo) && afterIo.K.Equals(saved.Key) && afterIo.Pending &&
                !File.Exists(history), "unreadable, conflicting or wrong-command author storage refuses without clearing");

            rejoin.EndRoute(); // Lose the first local receipt before its author stores it.
            Assert(restored.Acknowledge(shown, collector) == Client.Notice.Ignored && !File.Exists(history), "stale route cannot acknowledge");
            var reopenedLocal = recovered.OpenLocalJournal(local);
            var presenter = new Sample(reopenedLocal, () => true);
            Assert(presenter.ReadStatusOnly(saved, out var afterLostDelivery) == Sample.Decision.Ready &&
                afterLostDelivery.Frame.Type == W.Tag.Status, "only exact Status follows loss of local delivery");
            observed = DeliverM7AuthorFrame(recovered, afterLostDelivery);
            Assert(presenter.Observe(afterLostDelivery, observed, out lostAck) == Client.Notice.ReceiptPending &&
                collector.PersistAndVerify(lostAck.Outcome) && collector.TryRead(out var durable) && durable.OperationId == operation &&
                reopenedLocal.TryReadCurrentJournal(out var awaitingAck) && awaitingAck.K.Equals(saved.Key) && awaitingAck.Pending &&
                recovered.Db.LastOperationId == cut && recovered.Log.LastOperationId == cut,
                "simulate process interruption after durable author write but before the slot acknowledges");
            reopenedLocal.EndRoute();
            AssertM7CompassPaid(recovered, recovered.From(saved.Key), operation, item, revision, receipt, readStatus: true);

            // A later unrelated fact changes the current server cut, not the original receipt.
            recovered.SetCounter(99, key: Ex.Counter + 1);
            laterCut = recovered.Log.LastOperationId;
        }

        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(path, out var primary, out _, out _), "reopen original checkpoint");
        using var final = new M7CompassFixture(path, primary, buyer, other);
        var current = final.OpenLocalJournal(local);
        var resumed = new Sample(current, () => true);
        var exactFile = new Sample.ReceiptFile(history, ReadM7AuthorRecord(record));
        byte[] storedBytes = File.ReadAllBytes(history);
        Assert(exactFile.TryRead(out var alreadyRecorded) && alreadyRecorded.Operation.Key.Equals(saved.Key) &&
            alreadyRecorded.OperationId == operation && alreadyRecorded.Purchase?.Native.ItemId == item &&
            resumed.Acknowledge(lostAck, exactFile) == Client.Notice.Ignored &&
            !new Sample.ReceiptFile(history, Sample.Handle.Restore(saved.Key, saved.DisplayedDebit + 1)).TryRead(out _),
            "business history is readable after restart but cannot itself clear the journal on another route");
        Assert(resumed.ReadStatusOnly(saved, out var finalStatus) == Sample.Decision.Ready && finalStatus.Frame.Type == W.Tag.Status,
            "restart sends one ordinary exact Status even with stored business history");
        var freshResult = DeliverM7AuthorFrame(final, finalStatus);
        var staged = resumed.Observe(finalStatus, freshResult, out var fresh);
        Assert(freshResult.Run != observed.Run && freshResult.Cut == laterCut && laterCut > observed.Cut &&
            freshResult.BodyEquals(receipt) && staged == Client.Notice.ReceiptPending &&
            current.TryReadCurrentJournal(out var beforeAck) && beforeAck.K.Equals(saved.Key) && beforeAck.Pending &&
            resumed.Acknowledge(fresh, exactFile) == Client.Notice.Applied &&
            current.TryReadCurrentJournal(out var cleared) && !cleared.Pending &&
            resumed.Acknowledge(fresh, exactFile) == Client.Notice.Ignored &&
            resumed.ReadStatusOnly(saved, out _) == Sample.Decision.Refused &&
            File.ReadAllBytes(history).AsSpan().SequenceEqual(storedBytes) &&
            final.Db.LastOperationId == laterCut && final.Log.LastOperationId == laterCut,
            "same stable result matches a new route/cut; clear once only after the caller's exact receipt is verified");
        AssertM7CompassPaid(final, final.From(saved.Key), operation, item, revision, receipt, readStatus: true);

        var headQuery = current.GetHead();
        var nextHead = final.Tx.AtomicIntents.GetHead(buyer, final.From(headQuery.K), final.Player.CurrentAtomicIntentRoute());
        Assert(current.Observe(final.Project(headQuery, nextHead)) == Client.Notice.HeadReady &&
            current.CanStartNewIntent && current.PrepareExact(saved.Key, Ex.Domain, Ex.Request(saved.DisplayedDebit)) == null &&
            resumed.DescribeNew(Guid.NewGuid(), saved.DisplayedDebit, out var nextDraft) == Sample.Decision.Ready &&
            resumed.PrepareExplicit(nextDraft, nextDraft.Operation, out var unsent) == Sample.Decision.Ready &&
            resumed.Acknowledge(fresh, exactFile) == Client.Notice.Ignored &&
            current.TryReadCurrentJournal(out var nextPending) && nextPending.Pending && nextPending.K.Equals(unsent.Frame.K) &&
            nextPending.K.Sequence == saved.Key.Sequence + 1 && final.Log.LastOperationId == laterCut,
            "old acknowledgement cannot relabel a key or clear a newer unsent action");
        current.EndRoute();
        var businessOnly = new Sample.ReceiptFile(history, ReadM7AuthorRecord(record));
        Assert(businessOnly.TryRead(out var afterClear) && afterClear.OperationId == operation &&
            afterClear.Purchase?.Native.ItemId == item && afterClear.Purchase?.ModRevision == revision,
            "caller can recover its exact recorded receipt even after the slot closed");
    }

    static void M7AuthorNoEffectHandoff(string root)
    {
        string path = NewIntentPath(root), local = Path.Combine(path, "private-slot");
        var db = M7CompassWorld(100, out var buyer, out var other);
        using var s = new M7CompassFixture(path, db, buyer, other);
        s.SetCounter(7);
        var client = s.OpenLocalJournal(local);
        var sample = new Sample(client, () => true);
        Assert(sample.DescribeNew(Guid.NewGuid(), M7CompassFixture.Price, out var draft) == Sample.Decision.Ready,
            "select the existing A11 command");
        string record = Path.Combine(local, "fixture-business-operation.bin");
        WriteM7AuthorRecord(record, draft.Operation);
        var saved = ReadM7AuthorRecord(record);
        Assert(sample.PrepareExplicit(draft, saved, out var prepare) == Sample.Decision.Ready, "record exact Prepare");
        Assert(sample.Observe(prepare, DeliverM7AuthorFrame(s, prepare), out _) == Client.Notice.Quoted, "admit the exact quote");
        Assert(sample.ConfirmExplicit(sample.CurrentOffer, out var confirm) == Sample.Decision.Ready, "record explicit confirmation");
        uint revision = s.SetCounter(7); // An ordinary mod CAS changes the quoted revision before Confirm.
        var reply = DeliverM7AuthorFrame(s, confirm);
        ulong cut = db.LastOperationId;
        var notice = sample.Observe(confirm, reply, out var terminal);
        Assert(reply.Type == W.Tag.NoEffect && reply.Reason == (ushort)AtomicNoEffect.Requote &&
            notice == Client.Notice.ReceiptPending && client.TryReadCurrentJournal(out var pending) &&
            pending.K.Equals(saved.Key) && pending.Pending, "known NoEffect awaits the same handoff as Applied");

        var wrongNoEffect = Sample.RecordedOutcome.Decode(saved, W.Tag.NoEffect, reply.Operation,
            (ushort)AtomicNoEffect.Cancelled, Array.Empty<byte>());
        var wrongCommand = Sample.RecordedOutcome.Decode(Sample.Handle.Restore(saved.Key, saved.DisplayedDebit + 1),
            W.Tag.NoEffect, reply.Operation, reply.Reason, Array.Empty<byte>());
        Assert(wrongNoEffect != null && wrongCommand != null &&
            Sample.Receipt.TryBind(sample, terminal.Terminal, wrongNoEffect) == null &&
            Sample.Receipt.TryBind(sample, terminal.Terminal, wrongCommand) == null,
            "even a valid outcome for the same key cannot substitute a different result or original request");

        string resultPath = Path.Combine(local, "fixture-business-result.bin");
        bool rebound = false;
        var collector = new Sample.ReceiptFile(resultPath, saved, afterPublishBeforeReadBackForTest: () =>
        {
            s.Player.ForgetAtomicIntentRoute();
            rebound = s.Tx.AtomicIntents.BindAuthenticatedRoute(buyer, s.Player.IssueAtomicIntentRoute());
        });
        Assert(!collector.TryRead(out _) && sample.Acknowledge(terminal, collector) == Client.Notice.Ignored && rebound &&
            !client.RouteIsCurrent && collector.TryRead(out var recorded) && recorded.OperationId == reply.Operation &&
            recorded.NoEffectReason == reply.Reason && recorded.Purchase == null,
            "a route replacement between publication and read-back leaves exact history but cannot close the old slot");

        Client duringLease = null;
        int leasesUntilFence = 0;
        duringLease = s.OpenLocalJournal(local, f =>
        {
            if (leasesUntilFence > 0 && --leasesUntilFence == 0) duringLease.EndRoute();
            return f(0);
        });
        var beforeClose = new Sample(duringLease, () => true);
        Assert(duringLease.TryReadCurrentJournal(out var retained) && retained.K.Equals(saved.Key) && retained.Pending,
            "new route still has the unresolved exact slot");
        Assert(beforeClose.ReadStatusOnly(saved, out var pendingStatus) == Sample.Decision.Ready,
            "request exact Status only");
        Assert(beforeClose.Observe(pendingStatus, DeliverM7AuthorFrame(s, pendingStatus), out var retainedReceipt) ==
            Client.Notice.ReceiptPending, "fresh Status returns the same saved no-effect result");
        leasesUntilFence = 3; // Sample preflight, checkout preflight, then AOJ compare-and-clear.
        Assert(beforeClose.Acknowledge(retainedReceipt, collector) == Client.Notice.LocalJournalUnavailable &&
            leasesUntilFence == 0 && !duringLease.RouteIsCurrent,
            "a local route fence during write-lease acquisition is rechecked before closing");

        var finalJournal = s.OpenLocalJournal(local);
        var resumed = new Sample(finalJournal, () => true);
        Assert(resumed.ReadStatusOnly(saved, out var status) == Sample.Decision.Ready && status.Frame.Type == W.Tag.Status,
            "the write-lease route loss leaves the original Status key");
        Assert(resumed.Observe(status, DeliverM7AuthorFrame(s, status), out var reread) == Client.Notice.ReceiptPending &&
            resumed.Acknowledge(reread, collector) == Client.Notice.NoEffect &&
            finalJournal.TryReadCurrentJournal(out var cleared) && !cleared.Pending &&
            resumed.Acknowledge(reread, collector) == Client.Notice.Ignored &&
            s.Db.LastOperationId == cut && s.Log.LastOperationId == cut && s.Db.Items.Count == 0 &&
            s.Db.Players[buyer].Currencies[0] == 100 && s.Counter(out uint still) == 7 && still == revision,
            "fresh exact acknowledgment after durable history clears once and does not execute NoEffect again");
    }

    static void M7AuthorLegacyReceiptIsolated(string root)
    {
        string path = NewIntentPath(root), local = Path.Combine(path, "private-slot");
        string record = Path.Combine(local, "fixture-business-operation.bin");
        var db = M7CompassWorld(100, out var buyer, out var other, CatalogClosureFeatures);
        using var cp = new CheckpointWriter(path);
        cp.AcquireWorldLock(); cp.CreateFreshDurableCommandLayout(db.RequiredDurableFeatures); cp.EnsureTemplate();
        M7CompassFixture.StageFixtureCatalog(path, db);
        var ordinaryRequestId = Guid.NewGuid();
        OperationReceiptMsg legacy;

        using (var s = new M7CompassFixture(path, db, buyer, other))
        {
            // One ordinary client CAS, zero prior revision, negotiated mod,
            // and its own private player row. Never submit the v2 request again.
            var message = new ModStateWriteMsg
            {
                ClientRequestGuid = ordinaryRequestId,
                ModId = s.Mod, WriteMode = ModStateWriteMode.DurableWalTransaction,
                Ops = new[] { new ModStateWriteOp
                {
                    Scope = ModStateScope.Player, EntityGuid = buyer, KeyId = Ex.Counter + 1,
                    Visibility = ModVisibility.OwnerOnly, WritePolicy = ModWritePolicy.EntityOwnerOnly,
                    OpFlags = ModStateOpFlags.CheckExpectedRevision | ModStateOpFlags.Persistent,
                    ExpectedRevision = 0, Value = new byte[] { 17 },
                } },
            };
            Assert(s.State.ApplyClientWrite(buyer, s.Player.NetId, null, false, 0,
                Array.Empty<ModCapabilityEntry>(), s.Player.ModApis, message, M7CompassFixture.At,
                out legacy, out _) && legacy.Status == (byte)OperationReceiptStatus.Applied &&
                legacy.OperationId != 0 && legacy.ClientRequestGuid == ordinaryRequestId,
                "successfully commit one ordinary authorized v2 operation");
            s.Checkpoint(cp);

            // The identical opaque GUID alone is not the full typed key. Record
            // an unsent fixture Prepare in the existing journal, not on the server.
            var baseClient = s.OpenLocalJournal(local);
            var sample = new Sample(baseClient, () => true);
            Assert(sample.DescribeNew(ordinaryRequestId, M7CompassFixture.Price, out var draft) == Sample.Decision.Ready,
                "use the verified typed world/actor/lineage and next sequence, not a legacy receipt");
            WriteM7AuthorRecord(record, draft.Operation);
            Assert(sample.PrepareExplicit(draft, ReadM7AuthorRecord(record), out var unsent) == Sample.Decision.Ready &&
                unsent.Frame.K.Id == ordinaryRequestId && s.Db.LastOperationId == legacy.OperationId,
                "the local typed journal contains an unexecuted operation");
        }

        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(path, out var checkpoint, out var savedReceipts, out _) &&
            checkpoint.LastOperationId == legacy.OperationId && savedReceipts.Count == 1 &&
            savedReceipts[0].OpKind == (ushort)WalOpKind.ModStateTransaction,
            "exercise a real persisted legacy receipt, not a mock cache record");
        using var reopened = new M7CompassFixture(path, checkpoint, buyer, other);
        foreach (var existing in savedReceipts) reopened.Cache.Add(existing); // ordinary checkpoint receipt load
        var client = reopened.OpenLocalJournal(local);
        var restored = new Sample(client, () => true);
        var recorded = ReadM7AuthorRecord(record);
        Assert(restored.ReadStatusOnly(recorded, out var status) == Sample.Decision.Ready &&
            status.Frame.Type == W.Tag.Status && status.Frame.K.Equals(recorded.Key), "only exact Status on the pending typed handle");
        var observed = DeliverM7AuthorFrame(reopened, status);
        Assert(observed.Type == W.Tag.NotOpenAtCut && observed.Operation == 0 && observed.BodySize == 0 &&
            restored.Observe(status, observed, out var resolved) == Client.Notice.Retained && resolved == null &&
            client.TryReadCurrentJournal(out var pending) && pending.K.Equals(recorded.Key) && pending.Phase == J.Stage.Preparing &&
            reopened.Cache.TryGet(buyer, ordinaryRequestId, M7CompassFixture.At, out var cached) &&
            cached.OpKind == (ushort)WalOpKind.ModStateTransaction && cached.OperationId == legacy.OperationId &&
            legacy.ResultPayload.AsSpan().SequenceEqual(cached.ResultPayload) &&
            reopened.Db.LastOperationId == legacy.OperationId && reopened.Log.LastOperationId == legacy.OperationId &&
            reopened.Db.Players[buyer].Currencies[0] == 100 && reopened.Db.Items.Count == 0,
            "a durable v2 result cannot resolve the typed operation; no new ledger entry or economic effect");
    }

    static void WriteM7AuthorRecord(string path, Sample.Handle handle)
    {
        // Caller business record for this disposable fixture, not a second
        // transaction log or a product serialization contract.
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        W.WriteKey(writer, handle.Key); writer.Write(handle.DisplayedDebit);
        writer.Flush(); output.Flush(true);
    }

    static Sample.Handle ReadM7AuthorRecord(string path)
    {
        using var input = File.OpenRead(path);
        using var reader = new BinaryReader(input);
        var selected = Sample.Handle.Restore(W.ReadKey(reader), reader.ReadInt32());
        Assert(selected != null && input.Position == input.Length, "read the exact disposable caller record");
        return selected;
    }

    static W.Frame DeliverM7AuthorFrame(M7CompassFixture s, Sample.Attempt attempt)
    {
        Assert(W.TryDecode(W.Encode(attempt.Frame), request: true, out var request) &&
            request.K.Equals(attempt.Operation.Key), "existing private request grammar");
        var key = s.From(request.K);
        int price = attempt.Operation.DisplayedDebit;
        switch (request.Type)
        {
            case W.Tag.Prepare:
                Assert(request.Kind == Ex.Domain && request.BodyEquals(Ex.Request(price)), "canonical A11 command");
                return s.Project(request, s.Call(key, Ex.Action.Prepare, price));
            case W.Tag.Confirm:
                Assert(request.Kind == Ex.Domain, "existing canonical confirmation");
                return s.Project(request, s.Call(key, Ex.Action.Confirm, price,
                    new AtomicIntentReply { Ticket = request.Handle, Terms = request.CopyBody() }));
            case W.Tag.Status:
                Assert(request.BodySize == 0, "existing private Status has no mutation payload");
                return s.Project(request, s.Call(key, Ex.Action.Status, price));
            default: throw new InvalidOperationException("The author sample has no other route.");
        }
    }
}
