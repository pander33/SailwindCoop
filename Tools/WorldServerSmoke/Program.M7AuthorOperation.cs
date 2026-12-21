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
        Test("M7 author example: one existing A11 commit, durable caller handle, exact Status after both restarts",
            () => M7AuthorLostReply(root));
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
        using var recovered = new M7CompassFixture(path, genesis, buyer, other);
        var rejoin = recovered.OpenLocalJournal(local);
        bool negotiated = false;
        var restored = new Sample(rejoin, () => negotiated);
        var saved = ReadM7AuthorRecord(record);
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
        Assert(restored.Observe(status, result, out var shown) == Client.Notice.Applied &&
            shown.OperationId == operation && shown.Purchase?.Native.ItemId == item && shown.Purchase?.ModRevision == revision &&
            result.BodyEquals(receipt) && rejoin.TryReadCurrentJournal(out var cleared) && !cleared.Pending &&
            restored.ReadStatusOnly(saved, out _) == Sample.Decision.Refused &&
            recovered.Db.LastOperationId == cut && recovered.Log.LastOperationId == cut,
            "exact historical receipt closes only the original slot without another debit, item or revision");
        AssertM7CompassPaid(recovered, recovered.From(saved.Key), operation, item, revision, receipt, readStatus: true);

        var headQuery = rejoin.GetHead();
        var nextHead = recovered.Tx.AtomicIntents.GetHead(buyer, recovered.From(headQuery.K), recovered.Player.CurrentAtomicIntentRoute());
        Assert(rejoin.Observe(recovered.Project(headQuery, nextHead)) == Client.Notice.HeadReady &&
            rejoin.CanStartNewIntent && rejoin.PrepareExact(saved.Key, Ex.Domain, Ex.Request(saved.DisplayedDebit)) == null,
            "the exact caller key is not rebound to a later sequence, even under a fresh head");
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
