using System;
using System.IO;
using System.Linq;
using Client = SailwindCoop.Runtime.AtomicCheckoutClient;
using J = SailwindCoop.Sync.AtomicOperationPendingJournal;

using SailwindCoop.WorldServer;
using W = SailwindCoop.Net.AtomicIntentWire;

internal static partial class Program
{
    // Tests traverse the real coordinator/WAL and both sides of the binary codec. No live message
    // registration, dispatcher or broadcast is installed by this fixture.
    static void RunAtomicWireBridgeTests(string root)
    {
        Test("Paid intent two-slot recovery: unsent Prepare, different closed key, no outcome disclosure or second purchase", () =>
        {
            RecoverOccupiedSequence(root, paid: false);
            RecoverOccupiedSequence(root, paid: true);
        });

        Test("Paid intent private bridge: actor Head nonce, immutable current quote, secret-free Status and one terminal", () =>
        {
            using var s = new IntentFixture(NewIntentPath(root));
            var scope = new W.Scope(s.World, s.Db.WorldEpoch, s.Lineage, s.Actor);
            var run = Guid.NewGuid(); var k = s.K(1);
            var wk = new W.Key(scope, k.Sequence, k.IntentId);
            W.Frame Ask(W.Tag t) => new W.Frame(t, run, wk);
            W.Frame Round(W.Frame request, AtomicIntentReply result)
            {
                Assert(W.TryDecode(W.Encode(request), true, out var read), "request decodes");
                Assert(AtomicIntentWireAdapter.TryMap(run, s.Route, s.Route, scope, read, result, out var sent), "admitted response maps");
                Assert(W.TryDecode(W.Encode(sent), false, out var received) && received.K.Equals(request.K), "wire-private response correlated");
                return received;
            }
            var emptyQuery = s.K(0); var askEmpty = new W.Frame(W.Tag.GetHead, run, new W.Key(scope, 0, emptyQuery.IntentId));
            var empty = Round(askEmpty, s.Core.GetHead(s.Actor, emptyQuery, s.Route));
            Assert(empty.Handle == Guid.Empty && empty.K.Id == emptyQuery.IntentId && empty.LastClosed == 0, "empty actor head");
            var prepare = new W.Frame(W.Tag.Prepare, run, wk, kind: 37, payload: new byte[] { 4 });
            var open = s.Open(k); var quoted = Round(prepare, open);
            Assert(quoted.Type == W.Tag.Quoted && quoted.Handle == open.Ticket && quoted.BodyEquals(new byte[] { 7 }) &&
                quoted.LifetimeMs == 1000 && quoted.Operation == 0, "only exact original Prepare carries live quote");
            Assert(!AtomicIntentWireAdapter.TryMap(run, s.Route, s.Route, scope, Ask(W.Tag.Status), open, out _),
                "a status response cannot acquire a Prepare ticket");
            Assert(!AtomicIntentWireAdapter.TryMap(run, s.Route, Guid.NewGuid(), scope, prepare, open, out _), "superseded same-actor session");

            var query = s.K(0); var ask = new W.Frame(W.Tag.GetHead, run, new W.Key(scope, 0, query.IntentId));
            var dto = s.Core.GetHead(s.Actor, query, s.Route);
            Assert(dto.Key.Equals(k) && dto.Terms.Length > 0 && dto.OperationId > 0, "coordinator replaces its key with the Open");
            var head = Round(ask, dto);
            Assert(head.Type == W.Tag.Head && head.K.Sequence == 0 && head.K.Id == query.IntentId && head.Handle == wk.Id &&
                head.Kind == 37 && head.BodyEquals(new byte[] { 4 }) && head.Operation == 0 && head.LifetimeMs == 0,
                "Head carries only original nonce, open identity and normalized request, never ticket or terms");
            var pending = Round(Ask(W.Tag.Status), s.Status(k));
            Assert(pending.Type == W.Tag.Pending && pending.Handle == Guid.Empty && pending.Kind == 0 &&
                pending.BodySize == 0 && pending.Operation == 0, "read-only status strips quoted terms, raw request and open op id");
            var consent = new W.Frame(W.Tag.Confirm, run, wk, kind: 37, payload: quoted.CopyBody(), handle: quoted.Handle);
            var done = s.Confirm(k, consent.Handle);
            var terminal = Round(consent, done); var duplicate = Round(Ask(W.Tag.CancelOrGetResult), s.Core.CancelOrGetResult(s.Actor, k, s.Route, 5700));
            Assert(terminal.Type == W.Tag.Applied && duplicate.Type == W.Tag.Applied && terminal.Operation == 2 &&
                duplicate.Operation == terminal.Operation && terminal.LastClosed == 1 && terminal.BodyEquals(new byte[] { 7 }) &&
                s.Db.Players[s.Actor].Currencies[0] == 93, "one debit, same immutable receipt for explicit cancel after commit");
            done.Result[0] = 88; Assert(terminal.BodyEquals(new byte[] { 7 }), "wire result detached from coordinator array");
        });

        Test("Paid intent private bridge: source/recipient identity, invalid/nonterminal results and archived result stay distinct", () =>
        {
            using var s = new IntentFixture(NewIntentPath(root));
            var run = Guid.NewGuid(); var scope = new W.Scope(s.World, s.Db.WorldEpoch, s.Lineage, s.Actor);
            var k = s.K(1); var w = new W.Key(scope, 1, k.IntentId); var st = new W.Frame(W.Tag.Status, run, w);
            W.Frame Map(W.Frame request, AtomicIntentReply dto)
            {
                Assert(AtomicIntentWireAdapter.TryMap(run, s.Route, s.Route, scope, request, dto, out var mapped), "valid mapping " + dto.Status);
                Assert(W.TryDecode(W.Encode(mapped), false, out var verified), "bounded body roundtrip"); return verified;
            }
            Assert(Map(st, s.Status(k)).Type == W.Tag.NotOpenAtCut, "not terminal");
            var canceled = Map(new W.Frame(W.Tag.CancelOrGetResult, run, w), s.Core.CancelOrGetResult(s.Actor, k, s.Route, 6000));
            Assert(canceled.Type == W.Tag.NoEffect && canceled.Operation == 1 && canceled.Reason == (ushort)AtomicNoEffect.Cancelled, "cancel original");
            var k2 = s.K(2); s.Open(k2); Guid departed = s.Route; s.Reconnect();
            var st2 = new W.Frame(W.Tag.Status, run, new W.Key(scope, 2, k2.IntentId));
            var retired = s.Core.GetStatus(s.Actor, k2, departed, 200);
            Assert(retired.Status == AtomicIntentStatus.Refused &&
                !AtomicIntentWireAdapter.TryMap(run, departed, s.Route, scope, st2, retired, out _),
                "a retired authenticated request cannot be redirected to a successor");
            Assert(Map(st2, s.Status(k2)).Type == W.Tag.PendingNoLiveTicket, "newly authenticated route sees no old ticket");
            s.Core.CancelOrGetResult(s.Actor, k2, s.Route, 6100);
            var archived = Map(st, s.Status(k)); Assert(archived.Type == W.Tag.Archived && archived.Operation == 0 &&
                archived.LastClosed == 2 && archived.BodySize == 0, "compaction invents no outcome");
            var mismatch = s.K(2);
            var losing = Map(new W.Frame(W.Tag.Status, run, new W.Key(scope, 2, mismatch.IntentId)), s.Status(mismatch));
            Assert(losing.Type == W.Tag.Archived && losing.K.Id == mismatch.IntentId && losing.BodySize == 0 &&
                losing.Handle == Guid.Empty && losing.Operation == 0 && losing.Reason == 0, "no details of the occupied sequence");

            var noScope = new AtomicIntentReply { Status = AtomicIntentStatus.Unavailable, Cut = 77, LastClosed = 11,
                Result = new byte[] { 4 }, Terms = new byte[] { 8 }, Ticket = Guid.NewGuid(), OperationId = 9 };
            var diag = Map(st, noScope);
            Assert(diag.Type == W.Tag.Unavailable && diag.K.Equals(w) && diag.Cut == 0 && diag.LastClosed == 0 &&
                diag.Operation == 0 && diag.Handle == Guid.Empty && diag.BodySize == 0, "uncertain store cannot expose an alleged cut or result");
            var stale = new W.Scope(scope.World, scope.Epoch, Guid.NewGuid(), scope.Actor);
            var wrongRequest = new W.Frame(W.Tag.Status, run, new W.Key(stale, 1, k.IntentId));
            var wrongKey = new AtomicIntentKey(scope.World, scope.Epoch, stale.Lineage, scope.Actor, 1, k.IntentId);
            Assert(Map(wrongRequest, s.Status(wrongKey)).Type == W.Tag.WrongLineage, "original stale key only for its own admitted actor/world");
            var stranger = new W.Scope(scope.World, scope.Epoch, scope.Lineage, Guid.NewGuid());
            Assert(!AtomicIntentWireAdapter.TryMap(run, s.Route, s.Route, stranger, st, noScope, out _) &&
                !AtomicIntentWireAdapter.TryMap(Guid.NewGuid(), s.Route, s.Route, scope, st, noScope, out _) &&
                !AtomicIntentWireAdapter.TryMap(run, s.Route, s.Route, scope, st, s.Status(k2), out _),
                "no private replies for another actor, run, or different purchase even if K's sequence is nearby");
        });
    }

    private static void RecoverOccupiedSequence(string root, bool paid)
    {
        using var s = new IntentFixture(NewIntentPath(root));
        var run = Guid.NewGuid(); var scope = new W.Scope(s.World, s.Db.WorldEpoch, s.Lineage, s.Actor);
        string slots = Path.Combine(s.Path, "test-slots");
        Client Bind(int slot)
        {
            Guid route = s.Route;
            return new Client(new J(slots, slot, scope, f => f(slot)), scope, run, () => route == s.Route,
                monotonicMilliseconds: () => 100);
        }
        AtomicIntentKey Key(W.Frame f) => s.K(f.K.Sequence, f.K.Id);
        W.Frame Reply(W.Frame request, Func<W.Frame, AtomicIntentReply> handler)
        {
            Assert(W.TryDecode(W.Encode(request), true, out var received), "decode original private request");
            var dto = handler(received);
            Assert(AtomicIntentWireAdapter.TryMap(run, s.Route, s.Route, scope, received, dto, out var response),
                "private response maps to the admitted route");
            Assert(W.TryDecode(W.Encode(response), false, out var decoded), "client receives decoded frame"); return decoded;
        }
        void Head(Client client)
        {
            var h = Reply(client.GetHead(), f => s.Core.GetHead(s.Actor, Key(f), s.Route));
            Assert(client.Observe(h) == Client.Notice.HeadReady, "authenticated actor head");
        }

        byte[] command = { 4 };
        var a = Bind(0); Head(a); a.ScopeResynced(scope, run, 0);
        var lost = a.Prepare(37, command); // journaled but deliberately never delivered
        Assert(lost != null && s.Log.LastOperationId == 0, "A's local Prepare did not reach the server");
        a.EndRoute(); s.Reconnect();

        var b = Bind(1); Head(b); b.ScopeResynced(scope, run, 0);
        var other = b.Prepare(37, command);
        Assert(other.K.Sequence == lost.K.Sequence && other.K.Id != lost.K.Id, "distinct slots share an actor sequence, not intent IDs");
        var quote = Reply(other, f => s.Open(Key(f)));
        Assert(b.Observe(quote) == Client.Notice.Quoted, "B prepared");
        var aKey = Key(lost);
        Assert(s.Status(aKey).Status == AtomicIntentStatus.Conflict && s.Log.LastOperationId == 1, "another still-open K is not archived");
        var finish = paid ? b.ConfirmExplicit(other.K, quote.CopyBody()) : b.CancelExplicit(other.K);
        var result = Reply(finish, f => paid ? s.Confirm(Key(f), f.Handle) : s.Core.CancelOrGetResult(s.Actor, Key(f), s.Route, 6200));
        Assert(b.Observe(result) == (paid ? Client.Notice.Applied : Client.Notice.NoEffect), "B's exact outcome");
        b.EndRoute(); s.Reconnect();

        a = Bind(0); Head(a); a.ScopeResynced(scope, run, 2);
        Assert(a.Prepare(37, command) == null && a.CancelExplicit(lost.K) == null, "head/watermark alone cannot discard A");
        Assert(s.Core.GetCommandPreflight(s.Actor, aKey, s.Route, 200).Status == AtomicIntentStatus.Conflict &&
            s.Open(aKey).Status == AtomicIntentStatus.Conflict && s.Confirm(aKey, quote.Handle).Status == AtomicIntentStatus.Conflict &&
            s.Core.CancelOrGetResult(s.Actor, aKey, s.Route, 6300).Status == AtomicIntentStatus.Conflict,
            "commands, even a late A Prepare, cannot mutate the occupied sequence");
        var ask = a.Status();
        Assert(ask.Type == W.Tag.Status && ask.K.Equals(lost.K), "A asks about its own exact key after rejoining");
        var archived = Reply(ask, f => s.Status(Key(f)));
        Assert(W.Encode(archived).SequenceEqual(W.Encode(new W.Frame(W.Tag.Archived, run, lost.K, 2, 1))),
            "only A's K, committed cut and head watermark; no information about B's ID, price or outcome");
        string primary = Directory.GetFiles(Path.Combine(slots, "atomic-v1", "0"), "*.pending").Single();
        byte[] evidence = File.ReadAllBytes(primary);
        Assert(a.Observe(archived) == Client.Notice.ArchivedNeedsSnapshot &&
            a.ScopeResynced(scope, Guid.NewGuid(), 2) == Client.Notice.Ignored &&
            a.ScopeResynced(new W.Scope(scope.World, scope.Epoch, Guid.NewGuid(), scope.Actor), run, 2) == Client.Notice.Ignored &&
            a.ScopeResynced(scope, run, 1) == Client.Notice.Ignored &&
            a.Prepare(37, command) == null && a.ConfirmExplicit(lost.K, quote.CopyBody()) == null, "no action or release on a stale/foreign snapshot");
        Assert(a.ScopeResynced(scope, run, 2) == Client.Notice.ArchivedUnknown &&
            a.Prepare(37, command) == null, "exact new projection releases A as unknown, not as paid or unpaid; still needs a fresh head");
        Head(a);
        Assert(s.Log.LastOperationId == 2 && s.Db.Players[s.Actor].Currencies[0] == (paid ? 93 : 100),
            "recovery never buys, refunds or replays B's effect");
        var next = a.Prepare(37, command);
        Assert(next != null && next.K.Sequence == 2 && next.K.Id != lost.K.Id && next.K.Id != other.K.Id,
            "a later explicit purchase can proceed without anyone else buying first");
        string archive = Directory.GetFiles(Path.GetDirectoryName(primary), "*.archived-unknown").Single();
        Assert(File.ReadAllBytes(archive).SequenceEqual(evidence), "exact local intent survives head/backup rotations");
    }
}
