using System;
using System.IO;
using System.Linq;
using SailwindCoop.WorldServer;
using Ex = SailwindCoop.WorldServer.ModStateStore.AtomicModCounterExchange;
using C = SailwindCoop.Runtime.AtomicModOperationClient;
using Base = SailwindCoop.Runtime.AtomicCheckoutClient;
using J = SailwindCoop.Sync.AtomicOperationPendingJournal;
using M = SailwindCoop.Net.AtomicModCounterContract;
using W = SailwindCoop.Net.AtomicIntentWire;

internal static partial class Program
{
    static void RunM7ModOperationClient(string root)
    {
        Test("M7 client: lost Confirm and lost Status replies recover one exact receipt after restart", () => M7ClientLostConfirm(root));
        Test("M7 client: lost Prepare reply restores read-only key; only explicit Cancel may close it", () => M7ClientLostQuote(root, true));
        Test("M7 client: unsent Prepare is unknown, not authority to buy again; wrong owner and slot stay fenced", () => M7ClientLostQuote(root, false));
        Test("M7 client: late timeout and an acknowledged Prepare cannot disarm the next quote", () => M7ClientStaleTimeout(root));
        Test("M7 client: canonical v1 command bytes match the existing WAL grammar and reject noncanonical fields", M7ModCommandRoundTrip);
    }

    sealed class M7ClientFixture
    {
        internal readonly M7Fixture Server;
        internal readonly W.Scope Scope;
        internal readonly Guid Run, Route;
        internal readonly J Journal;
        internal readonly Base Checkout;
        internal readonly C Adapter;
        internal M7ClientFixture(M7Fixture server, string slots, int slot = 0, Func<bool> lease = null, M.Subject? subject = null)
        {
            Server = server; Run = server.Peer.ScopedJoin.Run; Route = server.Peer.CurrentAtomicIntentRoute();
            Scope = new W.Scope(Guid.Parse(server.Db.WorldId), server.Db.WorldEpoch, AtomicIntentWal.ReadLineage(server.Db), server.Actor);
            Journal = new J(slots, slot, Scope, f => (lease == null || lease()) && f(slot));
            Checkout = new Base(Journal, Scope, Run, () => Route != Guid.Empty && server.Peer.CurrentAtomicIntentRoute() == Route,
                monotonicMilliseconds: () => 100);
            Adapter = new C(Checkout, subject ?? server.D.Subject);
        }

        internal W.Frame Send(C.Attempt attempt, Ex.Definition definition = null, M.Command? asCommand = null)
        {
            Assert(attempt != null, "expected explicit request");
            Assert(W.TryDecode(W.Encode(attempt.Frame), true, out var request), "decode existing AtomicIntent frame");
            W.Frame raw;
            if (request.Type == W.Tag.GetHead)
            {
                // A trusted session head is not a mod RPC. It already lives in the same writer.
                var route = Server.Peer.CurrentAtomicIntentRoute();
                var query = new AtomicIntentKey(Scope.World, Scope.Epoch, Scope.Lineage, Scope.Actor, 0, request.K.Id);
                var result = Server.Tx.AtomicIntents.GetHead(Server.Actor, query, route);
                Assert(AtomicIntentWireAdapter.TryMap(Run, route, route, Scope, request, result, out raw), "exact authenticated head");
            }
            else
                Assert(Server.Op.TryHandleFrame(Server.Tx, Server.Sessions, Server.Peer, definition ?? Server.D,
                    Route, asCommand ?? attempt.Operation.Command, request, 120, 6000, out raw), "typed adapter uses actual current peer and WAL");
            Assert(W.TryDecode(W.Encode(raw), false, out var reply), "decode reply");
            return reply;
        }

        internal void Head()
        {
            var ask = Adapter.ReadHead();
            Assert(Adapter.Observe(ask, Send(ask), out _) == Base.Notice.HeadReady, "verified stream head");
            Assert(Checkout.ScopeResynced(Scope, Run, Server.Db.LastOperationId) != Base.Notice.Ignored, "authoritative current fixture snapshot");
        }
    }

    static void M7ClientLostConfirm(string root)
    {
        string world = NewIntentPath(root), slots = Path.Combine(world, "private-slots");
        Guid actor;
        C.Handle operation;
        C.Attempt oldConfirm;
        C.Offer oldOffer;
        W.Frame lostReceipt;
        using var cp = new CheckpointWriter(world);
        cp.AcquireWorldLock(); cp.CreateFreshDurableCommandLayout(IntentFixture.Features); cp.EnsureTemplate();
        using (var s = new M7Fixture(world))
        {
            s.Checkpoint(cp); s.Seed(); actor = s.Actor;
            var client = new M7ClientFixture(s, slots); client.Head();
            var ask = client.Adapter.PrepareExplicit(3, 1); Assert(ask != null, "explicit quote request");
            operation = ask.Operation;
            ulong priorCut = s.Db.LastOperationId;
            Assert(!s.Op.TryHandleFrame(s.Tx, s.Sessions, s.Peer, s.D, Guid.NewGuid(), operation.Command, ask.Frame, 120, 6000, out _) &&
                s.Db.LastOperationId == priorCut, "same-run old route cannot dispatch a Prepare on the current peer");
            Assert(client.Journal.TryRead(out var preparing) && preparing.Phase == J.Stage.Preparing &&
                preparing.K.Equals(operation.Key) && preparing.Command.SequenceEqual(operation.Command.Encode()), "key and exact request fsynced before Prepare");
            Assert(client.Adapter.Observe(ask, client.Send(ask), out _) == Base.Notice.Quoted, "client exposes a typed offer");
            oldOffer = client.Adapter.CurrentOffer;
            oldConfirm = client.Adapter.ConfirmExplicit(oldOffer);
            Assert(oldConfirm != null && client.Journal.TryRead(out var consent) && consent.Phase == J.Stage.ConfirmRecorded &&
                consent.Terms.SequenceEqual(oldOffer.Prior.Encode()), "exact displayed terms and confirmation consent written before send");
            lostReceipt = client.Send(oldConfirm);
            Assert(lostReceipt.Type == W.Tag.Applied && s.Counters() == (9u, 1u), "server committed but receipt is lost");
            Assert(client.Adapter.ReportSendUncertain(oldConfirm), "correlate current Confirm timeout");
            Assert(client.Adapter.ConfirmExplicit(oldOffer) == null && client.Adapter.PrepareExplicit(3, 1) == null,
                "same-route timeout does not retry Confirm, generate another purchase or acquire a ticket");
            client.Checkout.EndRoute();
        }

        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var baseline, out _, out _) &&
            baseline.LastOperationId == 0, "restart from checkpoint predating the effect");
        using var s2 = new M7Fixture(world, baseline, actor);
        var rejoin = new M7ClientFixture(s2, slots); rejoin.Head();
        Assert(rejoin.Adapter.TryPending(out var recovered) && recovered.Equals(operation) &&
            rejoin.Adapter.ConfirmExplicit(oldOffer) == null && rejoin.Adapter.PrepareExplicit(3, 1) == null,
            "new route & process, same durable handle, no second write or revived consent");
        Assert(rejoin.Adapter.Observe(oldConfirm, lostReceipt, out _) == Base.Notice.Ignored, "expired attempt cannot clear the new route");
        var firstStatus = rejoin.Adapter.ReadStatus(recovered); Assert(firstStatus?.Frame.Type == W.Tag.Status, "read-only recovery");
        var droppedStatus = rejoin.Send(firstStatus); // no local Observe; this reply is lost too
        var secondStatus = rejoin.Adapter.ReadStatus(recovered);
        Assert(secondStatus.Frame.Type == W.Tag.Status && W.Encode(firstStatus.Frame).SequenceEqual(W.Encode(secondStatus.Frame)) &&
            !W.Encode(oldConfirm.Frame).SequenceEqual(W.Encode(secondStatus.Frame)), "a repeated status is the same key and request, not another Confirm");
        var differentPrice = new M.Command(s2.D.Subject, 4, 1);
        Assert(rejoin.Send(secondStatus, asCommand: differentPrice).Type == W.Tag.Conflict, "server verifies exact parameters even on Status");
        // Current price can change, but a status must echo the historic price unchanged.
        var repriced = new Ex.Definition(s2.D.Owner, s2.D.Schema, s2.D.CreditKey, s2.D.TokenKey, 4);
        var verified = rejoin.Send(secondStatus, definition: repriced);
        Assert(verified.Operation == lostReceipt.Operation && verified.Operation == droppedStatus.Operation &&
            verified.BodyEquals(lostReceipt.CopyBody()) && s2.Counters() == (9u, 1u) &&
            s2.Db.LastOperationId == lostReceipt.Operation, "exact durable receipt and no extra effect on either mod key");

        byte[] wrong = new M.Counters(10, 3, 1, 4).Encode();
        var wrongProjection = new W.Frame(W.Tag.Applied, rejoin.Run, recovered.Key, verified.Cut, verified.LastClosed, verified.Operation, payload: wrong);
        Assert(rejoin.Adapter.Observe(secondStatus, wrongProjection, out _) == Base.Notice.Ignored &&
            rejoin.Adapter.TryPending(out _), "plausible-looking but inconsistent result cannot clear saved consent");
        Assert(rejoin.Adapter.Observe(secondStatus, verified, out var receipt) == Base.Notice.Applied &&
            receipt.Operation.Equals(operation) && receipt.OperationId == lostReceipt.Operation &&
            receipt.After.HasValue && receipt.After.Value.Credits == 9 && receipt.After.Value.Tokens == 1 &&
            !rejoin.Adapter.TryPending(out _) && rejoin.Adapter.ReadStatus(recovered) == null, "only exact terminal reply resolves the journal");
    }

    static void M7ClientLostQuote(string root, bool delivered)
    {
        string world = NewIntentPath(root), slots = Path.Combine(world, "private-slots");
        var db = WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        db.InitializeDurableCommandWorld(IntentFixture.Features);
        var actor = Guid.NewGuid(); db.GetOrCreatePlayer(actor, "QA", "").Currencies[0] = 100;
        C.Handle operation;
        using (var s = new M7Fixture(world, db.CloneSnapshot(), actor))
        {
            s.Seed();
            bool leased = true;
            var client = new M7ClientFixture(s, slots, lease: () => leased); client.Head();
            leased = false;
            Assert(client.Adapter.PrepareExplicit(3, 1) == null, "never return an outbound Prepare without current slot lease");
            leased = true;
            var ask = client.Adapter.PrepareExplicit(3, 1); operation = ask.Operation;
            if (delivered)
            {
                var lateQuote = client.Send(ask);
                Assert(client.Adapter.ReportSendUncertain(ask), "correlate current Prepare timeout");
                Assert(client.Adapter.Observe(ask, lateQuote, out _) == Base.Notice.Ignored && client.Adapter.CurrentOffer == null,
                    "an uncertain send disarms even the late first quote on the same connection");
            }
            client.Checkout.EndRoute();
        }

        using var again = new M7Fixture(world, db.CloneSnapshot(), actor);
        var next = new M7ClientFixture(again, slots); next.Head();
        Assert(next.Adapter.TryPending(out var recovered) && recovered.Equals(operation), "saved Prepare survives restart");
        var wrongOwner = new C(next.Checkout, new M.Subject("another.plugin", 1, again.D.CreditKey, again.D.TokenKey));
        var wrongSlot = new M7ClientFixture(again, slots, slot: 1);
        var differentArgs = new C.Handle(recovered.Key, new M.Command(again.D.Subject, 3, 2));
        Assert(!wrongOwner.TryPending(out _) && !wrongSlot.Adapter.TryPending(out _) &&
            next.Adapter.ReadStatus(differentArgs) == null && next.Adapter.CancelExplicit(differentArgs) == null,
            "owner, slot and exact canonical parameters cannot be substituted");
        ulong cut = again.Db.LastOperationId;
        var check = next.Adapter.ReadStatus(recovered);
        var reply = next.Send(check);
        Assert(reply.Type == (delivered ? W.Tag.PendingNoLiveTicket : W.Tag.NotOpenAtCut) &&
            next.Adapter.Observe(check, reply, out _) == Base.Notice.Retained &&
            next.Adapter.PrepareExplicit(3, 1) == null && again.Db.LastOperationId == cut && again.Counters() == (12u, 0u),
            "nonterminal observation never permits repurchase or makes an old ticket");
        if (delivered)
        {
            var cancel = next.Adapter.CancelExplicit(recovered);
            Assert(cancel.Frame.Type == W.Tag.CancelOrGetResult && next.Journal.TryRead(out var saved) &&
                saved.Phase == J.Stage.CancelRecorded, "explicit cancellation saved before send");
            var done = next.Send(cancel);
            Assert(next.Adapter.Observe(cancel, done, out var terminal) == Base.Notice.NoEffect && terminal.After == null &&
                terminal.NoEffectReason == (ushort)AtomicNoEffect.Cancelled && again.Counters() == (12u, 0u) &&
                !next.Adapter.TryPending(out _), "explicit close affects no counters");
        }
    }

    static void M7ClientStaleTimeout(string root)
    {
        string world = NewIntentPath(root);
        using var s = new M7Fixture(world); s.Seed();
        var c = new M7ClientFixture(s, Path.Combine(world, "private-slots")); c.Head();
        var a = c.Adapter.PrepareExplicit(3, 1);
        Assert(c.Adapter.Observe(a, c.Send(a), out _) == Base.Notice.Quoted, "first quote");
        var confirm = c.Adapter.ConfirmExplicit(c.Adapter.CurrentOffer);
        Assert(c.Adapter.Observe(confirm, c.Send(confirm), out _) == Base.Notice.Applied, "first user-authorized operation closed");
        c.Head();
        var b = c.Adapter.PrepareExplicit(3, 1);
        Assert(c.Adapter.Observe(b, c.Send(b), out _) == Base.Notice.Quoted, "new explicit purchase has its own quote");
        var current = c.Adapter.CurrentOffer;
        Assert(!c.Adapter.ReportSendUncertain(a) && !c.Adapter.ReportSendUncertain(confirm) &&
            !c.Adapter.ReportSendUncertain(b) && ReferenceEquals(c.Adapter.CurrentOffer, current) &&
            c.Adapter.ConfirmExplicit(current) != null && s.Counters() == (9u, 1u),
            "stale failures and already proven delivery leave the exact current quote confirmable, with no auto-send");
    }

    static void M7ModCommandRoundTrip()
    {
        var subject = new M.Subject("mod", 0x0201, 0x0403, 0x0605);
        var command = new M.Command(subject, 0x0807, 0x0a09);
        byte[] canonical = { 1, 3, (byte)'m', (byte)'o', (byte)'d', 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
        Assert(command.Encode().SequenceEqual(canonical) && M.Command.TryRead(canonical, out var parsed) && parsed.Equals(command),
            "exact version 1 bytes retained from server-only preview");
        byte[] invalid = (byte[])canonical.Clone(); invalid[2] = 0xff;
        Assert(!M.Command.TryRead(invalid, out _) && !M.Command.TryRead(canonical.Take(canonical.Length - 1).ToArray(), out _),
            "non-ASCII owner or truncated command is not canonical");
    }
}
