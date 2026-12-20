using System;
using System.IO;
using System.Linq;
using W = SailwindCoop.Net.AtomicIntentWire;
using J = SailwindCoop.Sync.AtomicOperationPendingJournal;
using Client = SailwindCoop.Runtime.AtomicCheckoutClient;

internal static partial class Program
{
    private sealed class AtomicCase
    {
        static int nextDirectory;
        internal readonly string Dir;
        internal W.Scope Scope = new W.Scope(Guid.NewGuid(), 1, Guid.NewGuid(), Guid.NewGuid());
        internal Guid Run = Guid.NewGuid();
        internal long Now = 100;
        internal int HeldSlot = 2;
        internal bool Playing = true;
        internal J Journal;
        internal Client C;
        internal static readonly byte[] Request = { 41, 5 }, Terms = { 41, 75 }, Result = { 77 };
        internal AtomicCase(string root)
        {
            Dir = Path.Combine(root, "a" + (++nextDirectory));
            Bind();
        }
        internal void Bind(Guid parent = default(Guid), ulong cut = 0)
        {
            Journal = new J(Dir, 2, Scope, f => f(HeldSlot));
            C = new Client(Journal, Scope, Run, () => Playing, parent, cut, () => Now);
        }
        internal W.Frame Head(ulong cut = 10, ulong closed = 0, Guid open = default(Guid))
        {
            var q = C.GetHead(); Assert(q != null, "head request");
            var r = new W.Frame(W.Tag.Head, Run, q.K, cut, closed, kind: (ushort)(open == Guid.Empty ? 0 : 7),
                payload: open == Guid.Empty ? null : Request, handle: open);
            Assert(C.Observe(r) == Client.Notice.HeadReady, "authenticated head");
            return r;
        }
        internal W.Frame Ready()
        {
            Head(); C.ScopeResynced(Scope, Run, 10);
            var p = C.Prepare(7, Request); Assert(p != null && p.Type == W.Tag.Prepare, "prepare dispatched"); return p;
        }
        internal W.Frame Quote(W.Frame p, ulong cut = 11)
        {
            var q = new W.Frame(W.Tag.Quoted, Run, p.K, cut: cut, kind: 7, payload: Terms,
                handle: Guid.NewGuid(), lifetimeMs: 200);
            Assert(C.Observe(q) == Client.Notice.Quoted, "live original prepare arms quote"); return q;
        }
        internal J.State Read() { Assert(Journal.TryRead(out var s) && s != null, "journal readable"); return s; }
    }

    private static void RunAtomicCheckoutTests(string root)
    {
        RunAtomicMissionHandInTests(root);
        Test("Atomic private envelope round-trips every request and reply tag and rejects wrong direction/version/trailing data", () =>
        {
            var x = new AtomicCase(root);
            var q = new W.Key(x.Scope, 0, Guid.NewGuid()); var k = new W.Key(x.Scope, 1, Guid.NewGuid());
            var u = Guid.NewGuid(); byte[] b = { 1 };
            var frames = new[] {
                new W.Frame(W.Tag.GetHead, x.Run, q), new W.Frame(W.Tag.Preview, x.Run, q, kind: 1, payload: b),
                new W.Frame(W.Tag.Prepare, x.Run, k, kind: 2, payload: new byte[W.MaxRequest]),
                new W.Frame(W.Tag.Confirm, x.Run, k, kind: 2, payload: new byte[W.MaxTerms], handle: u),
                new W.Frame(W.Tag.Status, x.Run, k), new W.Frame(W.Tag.CancelOrGetResult, x.Run, k),
                new W.Frame(W.Tag.Head, x.Run, q), new W.Frame(W.Tag.Head, x.Run, q, kind: 1, payload: b, handle: u),
                new W.Frame(W.Tag.Previewed, x.Run, q, kind: 1, payload: b),
                new W.Frame(W.Tag.Quoted, x.Run, k, kind: 1, payload: b, handle: u, lifetimeMs: 10),
                new W.Frame(W.Tag.Pending, x.Run, k), new W.Frame(W.Tag.PendingNoLiveTicket, x.Run, k),
                new W.Frame(W.Tag.NotOpenAtCut, x.Run, k), new W.Frame(W.Tag.Applied, x.Run, k, 1, 1, 1, payload: new byte[W.MaxResult]),
                new W.Frame(W.Tag.NoEffect, x.Run, k, 1, 1, 1, reason: 1),
                new W.Frame(W.Tag.Archived, x.Run, k, 1, 1), new W.Frame(W.Tag.Conflict, x.Run, k, reason: 1),
                new W.Frame(W.Tag.WrongLineage, x.Run, k, reason: 1), new W.Frame(W.Tag.Unavailable, x.Run, q, reason: 1),
                new W.Frame(W.Tag.Refused, x.Run, k, reason: 1) };
            foreach (var f in frames)
            {
                bool request = W.IsRequest(f.Type); var packet = W.Encode(f);
                Assert(W.TryDecode(packet, request, out var decoded) && packet.SequenceEqual(W.Encode(decoded)), "roundtrip " + f.Type);
                Assert(!W.TryDecode(packet, !request, out _), "direction " + f.Type);
                Assert(!W.TryDecode(packet.Take(packet.Length - 1).ToArray(), request, out _), "incomplete " + f.Type);
                Assert(!W.TryDecode(packet.Concat(b).ToArray(), request, out _), "trailing " + f.Type);
                packet[4] = 2; Assert(!W.TryDecode(packet, request, out _), "version");
            }
            ExpectFailure(() => new W.Frame(W.Tag.Prepare, x.Run, k, kind: 1, payload: new byte[W.MaxRequest + 1]));
            ExpectFailure(() => new W.Frame(W.Tag.NoEffect, x.Run, k, 1, 0, 1, reason: 1));
            ExpectFailure(() => new W.Frame(W.Tag.Status, x.Run, q));
        });

        Test("Atomic prepare and consent precede dispatch; exact applied result clears journal only once", () =>
        {
            var x = new AtomicCase(root); var p = x.Ready();
            Assert(x.Read().Phase == J.Stage.Preparing && x.Read().Command.SequenceEqual(AtomicCase.Request), "prepared before send");
            Assert(x.C.Prepare(7, AtomicCase.Request) == null, "one unresolved intent");
            var q = x.Quote(p);
            Assert(x.C.ConfirmExplicit(q.K, new byte[] { 70 }) == null, "different displayed terms");
            var f = x.C.ConfirmExplicit(q.K, AtomicCase.Terms);
            Assert(f != null && f.Type == W.Tag.Confirm && f.Handle == q.Handle && x.Read().Phase == J.Stage.ConfirmRecorded &&
                x.Read().Terms.SequenceEqual(AtomicCase.Terms), "exact consent recorded before release");
            var bytes = File.ReadAllBytes(Directory.GetFiles(x.Dir, "*.pending", SearchOption.AllDirectories).Single());
            Assert(!Enumerable.Range(0, bytes.Length - 15).Any(i => bytes.Skip(i).Take(16).SequenceEqual(q.Handle.ToByteArray())), "no ticket on disk");
            Assert(x.C.ConfirmExplicit(q.K, AtomicCase.Terms) == null, "never return Confirm twice");
            var receipt = new W.Frame(W.Tag.Applied, x.Run, p.K, 19, 1, 15, payload: AtomicCase.Result);
            Assert(x.C.Observe(receipt) == Client.Notice.Applied && !x.Read().Pending && x.Read().Closed == 1, "terminal");
            Assert(x.C.Observe(receipt) == Client.Notice.Ignored && x.C.Prepare(7, AtomicCase.Request) == null, "late/need new head");
        });

        Test("Atomic journal/lease failure before prepare or confirm releases no mutating packet", () =>
        {
            var x = new AtomicCase(root); x.Head(); x.C.ScopeResynced(x.Scope, x.Run, 10);
            var locked = Directory.GetFiles(x.Dir, "*.pending.lock", SearchOption.AllDirectories).Single();
            using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            { Assert(x.C.Prepare(7, AtomicCase.Request) == null, "held writer lock: no prepare"); }
            Assert(!x.Read().Pending, "unchanged on write failure");
            var p = x.C.Prepare(7, AtomicCase.Request); var q = x.Quote(p);
            x.HeldSlot = 3;
            Assert(x.C.ConfirmExplicit(p.K, AtomicCase.Terms) == null && x.C.CancelExplicit(p.K) == null, "wrong slot: no confirm/cancel");
            x.HeldSlot = 2;
            Assert(x.Read().Phase == J.Stage.Preparing && x.C.ConfirmExplicit(q.K, AtomicCase.Terms) != null, "durable transitions");
        });

        Test("Atomic restart recovers only status or explicit cancel; immutable terminal wins cancel race", () =>
        {
            var x = new AtomicCase(root); var p = x.Ready(); var q = x.Quote(p);
            Assert(x.C.ConfirmExplicit(p.K, AtomicCase.Terms) != null, "original consent");
            x.C.EndRoute(); x.Run = Guid.NewGuid(); x.Bind();
            Assert(x.C.Status().Type == W.Tag.Status && x.C.ConfirmExplicit(p.K, AtomicCase.Terms) == null &&
                x.C.Observe(q) == Client.Notice.Ignored, "no recovered confirm");
            foreach (var t in new[] { W.Tag.NotOpenAtCut, W.Tag.PendingNoLiveTicket, W.Tag.Unavailable, W.Tag.Conflict, W.Tag.Refused })
            {
                var nonterminal = new W.Frame(t, x.Run, p.K, 20, reason: (ushort)(t >= W.Tag.Conflict ? 1 : 0));
                Assert(x.C.Observe(nonterminal) == Client.Notice.Retained && x.Read().Pending, "not terminal " + t);
            }
            Assert(x.C.CancelExplicit(p.K).Type == W.Tag.CancelOrGetResult && x.Read().Phase == J.Stage.CancelRecorded, "cancel recorded");
            var applied = new W.Frame(W.Tag.Applied, x.Run, p.K, 22, 1, 21, payload: AtomicCase.Result);
            Assert(x.C.Observe(applied) == Client.Notice.Applied && !x.Read().Pending, "cancel cannot reverse applied");
        });

        Test("Atomic scheduled/compacted results wait for exact new scoped snapshot; old identity never clears", () =>
        {
            var x = new AtomicCase(root); var p = x.Ready(); var wrong = new W.Key(x.Scope, p.K.Sequence, Guid.NewGuid());
            Assert(x.C.Observe(new W.Frame(W.Tag.NoEffect, x.Run, wrong, 12, 1, 12, reason: 1)) == Client.Notice.Ignored, "other UUID");
            var q = x.Quote(p); Assert(x.C.ConfirmExplicit(p.K, q.CopyBody()) != null, "local consent recorded");
            var primary = Directory.GetFiles(x.Dir, "*.pending", SearchOption.AllDirectories).Single();
            byte[] original = File.ReadAllBytes(primary);
            string archive;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                archive = Path.Combine(Path.GetDirectoryName(primary), BitConverter.ToString(sha.ComputeHash(original)).Replace("-", "") + ".archived-unknown");
            var a = new W.Frame(W.Tag.Archived, x.Run, p.K, 18, 3);
            // Simulate interruption after the evidence was written but before the primary was replaced.
            File.WriteAllBytes(archive, original);
            using (File.Open(archive, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert(x.C.Observe(a) == Client.Notice.Retained && x.Read().Phase == J.Stage.ConfirmRecorded &&
                    x.C.ScopeResynced(x.Scope, x.Run, 18) == Client.Notice.Retained, "cannot rotate away unarchived consent on I/O failure");
            Assert(x.C.Observe(a) == Client.Notice.ArchivedNeedsSnapshot && x.Read().Pending, "idempotent retry, no invented effect");
            x.C.EndRoute(); x.Run = Guid.NewGuid(); x.Bind();
            x.C.ScopeResynced(x.Scope, Guid.NewGuid(), 100); x.C.ScopeResynced(x.Scope, x.Run, 17);
            Assert(x.Read().Pending && x.C.CancelExplicit(p.K) == null, "stale snapshot, no cancel archived");
            Assert(x.C.ScopeResynced(x.Scope, x.Run, 18) == Client.Notice.ArchivedUnknown && !x.Read().Pending, "scope recovered");
            x.Head(19, 3);
            Assert(File.ReadAllBytes(archive).SequenceEqual(original), "retains original consent even after last-good backup rotates");
        });

        Test("Atomic ticket expires or is invalidated on recovery; late duplicates cannot re-arm", () =>
        {
            var x = new AtomicCase(root); var p = x.Ready(); var q = x.Quote(p);
            x.Now += 150; Assert(x.C.Observe(q) == Client.Notice.Ignored, "duplicate");
            x.Now += 50; Assert(x.C.ConfirmExplicit(p.K, AtomicCase.Terms) == null && x.C.Observe(q) == Client.Notice.Ignored, "expired");
            Assert(x.C.Status().Type == W.Tag.Status && x.C.CancelExplicit(p.K).Type == W.Tag.CancelOrGetResult, "explicit recovery");
            Assert(x.C.Observe(new W.Frame(W.Tag.NoEffect, x.Run, p.K, 12, 1, 12, reason: 1)) == Client.Notice.NoEffect,
                "cancel winner is exact durable no-effect");
        });

        Test("Atomic historical restore needs exact old key, parent, fresh head/scope, explicit archive; no relabel", () =>
        {
            var x = new AtomicCase(root); var p = x.Ready(); var old = x.Scope;
            var oldBytes = File.ReadAllBytes(Directory.GetFiles(x.Dir, "*.pending", SearchOption.AllDirectories).Single());
            x.Scope = new W.Scope(old.World, old.Epoch, Guid.NewGuid(), old.Actor);
            x.Run = Guid.NewGuid(); x.Bind(Guid.NewGuid(), 4); x.Head(6); x.C.ScopeResynced(x.Scope, x.Run, 6);
            Assert(!x.C.AcknowledgeRestoredHistory(p.K) && x.C.Prepare(7, AtomicCase.Request) == null, "wrong parent");
            x.Bind(old.Lineage, 4); x.Head(6);
            Assert(!x.C.AcknowledgeRestoredHistory(p.K), "no current scope");
            x.C.ScopeResynced(x.Scope, x.Run, 6);
            Assert(!x.C.AcknowledgeRestoredHistory(new W.Key(old, 1, Guid.NewGuid())), "wrong old key");
            Assert(x.C.AcknowledgeRestoredHistory(p.K) && !x.Read().Pending, "explicit accept");
            var archive = Directory.GetFiles(x.Dir, "*.previous-history-*", SearchOption.AllDirectories).Single();
            Assert(File.ReadAllBytes(archive).SequenceEqual(oldBytes), "original private bytes, not a relabeled purchase");
            var fresh = x.C.Prepare(7, AtomicCase.Request);
            Assert(fresh.K.Id != p.K.Id && fresh.K.Stream.Lineage != p.K.Stream.Lineage && fresh.K.Sequence == 1, "new lineage, explicit purchase");
        });

        Test("Atomic lost journal can adopt server open only after review; same-lineage rollback and obsolete route stay blocked", () =>
        {
            var x = new AtomicCase(root); Guid open = Guid.NewGuid(); x.Head(12, 3, open);
            var k = new W.Key(x.Scope, 4, open);
            Assert(!x.C.AdoptServerOpenAfterReview(k), "requires scope");
            x.C.ScopeResynced(x.Scope, x.Run, 12);
            Assert(x.C.Prepare(7, AtomicCase.Request) == null && x.C.AdoptServerOpenAfterReview(k), "adopt not replace");
            Assert(x.Read().Phase == J.Stage.Recovered && x.C.ConfirmExplicit(k, AtomicCase.Terms) == null && x.C.Status().K.Equals(k), "status only");
            x.Playing = false; Assert(x.C.CancelExplicit(k) == null, "revoked route");
            x.Playing = true; x.Bind(); var probe = x.C.GetHead();
            Assert(x.C.Observe(new W.Frame(W.Tag.Head, x.Run, probe.K, 11, 3)) == Client.Notice.Ignored &&
                x.C.GetHead() == null && x.Read().Pending, "fence rollback requires clarification");
        });

        Test("Atomic actor head may follow a foreign control-only cut; overlapping polls preserve correlation", () =>
        {
            var x = new AtomicCase(root);
            x.C.ScopeResynced(x.Scope, x.Run, 9);
            var first = x.C.GetHead(); var duplicate = x.C.GetHead();
            Assert(duplicate.K.Equals(first.K) && x.C.Status().K.Equals(first.K), "single outstanding query despite another timer");
            var head = new W.Frame(W.Tag.Head, x.Run, first.K, 10);
            Assert(x.C.Observe(head) == Client.Notice.HeadReady && x.C.Observe(head) == Client.Notice.Ignored, "delayed first reply accepted once");
            Assert(!x.C.GetHead().K.Equals(first.K) && x.C.Prepare(7, AtomicCase.Request) != null,
                "a foreign control cut needs no local re-projection for ordinary prepare");
            var y = new AtomicCase(root); y.C.ScopeResynced(y.Scope, y.Run, 9);
            var key = new W.Key(y.Scope, 4, Guid.NewGuid());
            y.Head(15, 3, key.Id);
            Assert(y.C.AdoptServerOpenAfterReview(key) && y.C.Status().K.Equals(key), "open adoption needs authenticated actor head, not global resnapshot");
        });

        Test("Atomic damaged journal keeps original evidence; last-good recovery cannot grant or repeat confirmation", () =>
        {
            var x = new AtomicCase(root); var p = x.Ready(); x.Quote(p);
            Assert(x.C.ConfirmExplicit(p.K, AtomicCase.Terms) != null, "original consent recorded");
            var file = Directory.GetFiles(x.Dir, "*.pending", SearchOption.AllDirectories).Single();
            Assert(File.Exists(file + ".bak"), "last validated journal staged");
            var damaged = new byte[] { 1, 2, 3 }; File.WriteAllBytes(file, damaged);
            x.C.EndRoute(); x.Run = Guid.NewGuid(); x.Bind();
            var ask = x.C.GetHead(); var h = new W.Frame(W.Tag.Head, x.Run, ask.K, 14,
                kind: 7, payload: AtomicCase.Request, handle: p.K.Id);
            Assert(x.C.Observe(h) == Client.Notice.LocalJournalUnavailable, "authorized server head available for read-only diagnosis");
            x.C.ScopeResynced(x.Scope, x.Run, 13);
            Assert(x.C.ReviewBackup(out var background) && background.Equals(p.K), "old key shown");
            Assert(x.C.Prepare(7, AtomicCase.Request) == null && !x.C.RecoverDamagedJournalAfterReview(new W.Key(x.Scope, 1, Guid.NewGuid())) &&
                x.C.RecoverDamagedJournalAfterReview(p.K), "explicit matching review only");
            var archived = Directory.GetFiles(x.Dir, "*.damaged-history", SearchOption.AllDirectories).Single();
            Assert(File.ReadAllBytes(archived).SequenceEqual(damaged) && x.Read().Phase == J.Stage.Recovered &&
                x.C.ConfirmExplicit(p.K, AtomicCase.Terms) == null && x.C.Status().K.Equals(p.K), "evidence preserved; only status/cancel");
            Assert(x.C.Observe(new W.Frame(W.Tag.Applied, x.Run, p.K, 16, 1, 15, payload: AtomicCase.Result)) == Client.Notice.Applied,
                "actual receipt from authority resolves repaired file");
        });

        Test("Atomic missing active file cannot silently erase a last-good unresolved key", () =>
        {
            var x = new AtomicCase(root); var p = x.Ready(); x.Quote(p);
            var file = Directory.GetFiles(x.Dir, "*.pending", SearchOption.AllDirectories).Single();
            File.Delete(file); // Only this fixture's disposable local journal.
            x.Bind(); var probe = x.C.GetHead();
            Assert(x.C.Observe(new W.Frame(W.Tag.Head, x.Run, probe.K, 15)) == Client.Notice.LocalJournalUnavailable, "empty server head is not a terminal result");
            x.C.ScopeResynced(x.Scope, x.Run, 10);
            Assert(x.C.Prepare(7, AtomicCase.Request) == null && x.C.RecoverDamagedJournalAfterReview(p.K) &&
                x.C.Status().K.Equals(p.K), "recover exact last-good K, not a new order");
        });

        Test("Atomic explicit fork acknowledgement preserves damaged/missing old primary and archives exact prior pending evidence", () =>
        {
            foreach (bool damaged in new[] { false, true })
            {
                var x = new AtomicCase(root); var p = x.Ready(); x.Quote(p);
                Assert(x.C.ConfirmExplicit(p.K, AtomicCase.Terms) != null, "saved original intent");
                var f = Directory.GetFiles(x.Dir, "*.pending", SearchOption.AllDirectories).Single();
                var good = File.ReadAllBytes(f + ".bak"); byte[] invalid = { 6, 9 };
                if (damaged) File.WriteAllBytes(f, invalid); else File.Delete(f);
                var old = x.Scope;
                x.Scope = new W.Scope(old.World, old.Epoch, Guid.NewGuid(), old.Actor);
                x.Run = Guid.NewGuid();
                Action reload = () =>
                {
                    var q = x.C.GetHead();
                    Assert(x.C.Observe(new W.Frame(W.Tag.Head, x.Run, q.K, 6)) == Client.Notice.LocalJournalUnavailable, "separate history");
                };
                x.Bind(Guid.NewGuid(), 4); reload(); x.C.ScopeResynced(x.Scope, x.Run, 6);
                Assert(!x.C.AcknowledgeRestoredHistory(p.K), "unverified parent");
                x.Bind(old.Lineage, 4); reload(); x.C.ScopeResynced(x.Scope, x.Run, 5);
                Assert(!x.C.AcknowledgeRestoredHistory(p.K), "new scope below required cut");
                x.C.ScopeResynced(x.Scope, x.Run, 6);
                Assert(x.C.ReviewBackup(out var shown) && shown.Equals(p.K) &&
                    !x.C.AcknowledgeRestoredHistory(new W.Key(old, 1, Guid.NewGuid())) &&
                    !x.C.RecoverDamagedJournalAfterReview(p.K), "old key cannot become active under new lineage");
                Assert(x.C.AcknowledgeRestoredHistory(p.K) && !x.Read().Pending && x.Read().Stream.Equals(x.Scope), "explicit archive only");
                Assert(File.ReadAllBytes(Directory.GetFiles(x.Dir, "*.previous-history-*", SearchOption.AllDirectories).Single())
                    .SequenceEqual(good), "immutable old last-good evidence");
                if (damaged) Assert(File.ReadAllBytes(Directory.GetFiles(x.Dir, "*.damaged-history", SearchOption.AllDirectories).Single())
                    .SequenceEqual(invalid), "damaged evidence preserved");
                Assert(x.C.Prepare(7, AtomicCase.Request).K.Id != p.K.Id, "new purchase requires explicit prepare");
            }
        });

        Test("Atomic head/quote reordering is not rollback; a newer closed fence never grants or relabels a purchase", () =>
        {
            var x = new AtomicCase(root); var p = x.Ready();
            var oldHead = x.C.GetHead(); x.Quote(p);
            Assert(x.C.Observe(new W.Frame(W.Tag.Head, x.Run, oldHead.K, 10)) == Client.Notice.Ignored, "overtaken query is stale");
            var newer = x.C.GetHead();
            Assert(newer != null && x.C.Observe(new W.Frame(W.Tag.Head, x.Run, newer.K, 13, kind: 7,
                payload: AtomicCase.Request, handle: p.K.Id)) == Client.Notice.HeadReady, "healthy route survives");
            Assert(x.C.ConfirmExplicit(p.K, AtomicCase.Terms) != null, "same live quote remains explicitly confirmable");
            var y = new AtomicCase(root); var py = y.Ready();
            var open = y.C.GetHead();
            Assert(y.C.Observe(new W.Frame(W.Tag.Head, y.Run, open.K, 14, kind: 7, payload: AtomicCase.Request,
                handle: py.K.Id)) == Client.Notice.HeadReady, "open snapshot arrives before its quote");
            y.Quote(py, 12);
            var done = y.C.GetHead();
            Assert(y.C.Observe(new W.Frame(W.Tag.Head, y.Run, done.K, 18, 1)) == Client.Notice.HeadReady &&
                y.Read().Pending && y.Read().Closed == 1 && y.C.ConfirmExplicit(py.K, AtomicCase.Terms) == null, "seen fence is not a receipt");
            Assert(y.C.Status().K.Equals(py.K) && y.C.Observe(new W.Frame(W.Tag.NoEffect, y.Run, py.K, 20, 1, 17,
                reason: 1)) == Client.Notice.NoEffect, "only exact terminal resolves");
        });

        Test("Atomic archived scope refresh uses its own required cut even if unrelated actor head advanced", () =>
        {
            var x = new AtomicCase(root); var p = x.Ready();
            Assert(x.C.Observe(new W.Frame(W.Tag.Archived, x.Run, p.K, 18, 2)) == Client.Notice.ArchivedNeedsSnapshot, "archive");
            x.Head(27, 2);
            Assert(x.C.ScopeResynced(x.Scope, x.Run, 18) == Client.Notice.ArchivedUnknown &&
                !x.Read().Pending && x.Read().Cut == 27, "original scoped cut suffices, later observed global fence survives");
        });

        Test("Atomic unbound store diagnosis after an Open revokes consent, preserves actual pending and requires a fresh healthy head", () =>
        {
            var x = new AtomicCase(root); var p = x.Ready(); var q = x.Quote(p);
            var prior = x.C.GetHead();
            Assert(x.C.Observe(new W.Frame(W.Tag.Unavailable, x.Run, new W.Key(x.Scope, 1, Guid.NewGuid()))) == Client.Notice.Ignored &&
                x.C.Observe(new W.Frame(W.Tag.Unavailable, Guid.NewGuid(), p.K)) == Client.Notice.Ignored, "unrelated identity/run");
            Assert(x.C.Observe(new W.Frame(W.Tag.Unavailable, x.Run, p.K)) == Client.Notice.AuthorityDiagnostic &&
                x.Read().Pending && x.Read().Cut == 11 && x.Read().Closed == 0, "counterless failure does not settle or roll back");
            Assert(x.C.ConfirmExplicit(q.K, AtomicCase.Terms) == null && x.C.CancelExplicit(q.K) == null &&
                x.C.Observe(new W.Frame(W.Tag.Applied, x.Run, p.K, 14, 1, 13)) == Client.Notice.Ignored &&
                x.C.Observe(new W.Frame(W.Tag.Head, x.Run, prior.K, 14)) == Client.Notice.Ignored, "old queued replies cannot rearm");
            var refresh = x.C.Status(); Assert(refresh.Type == W.Tag.GetHead && !refresh.K.Equals(prior.K), "only new read-only query");
            Assert(x.C.Observe(new W.Frame(W.Tag.Head, x.Run, refresh.K, 14, kind: 7, payload: AtomicCase.Request,
                handle: p.K.Id)) == Client.Notice.HeadReady && x.C.Status().K.Equals(p.K) &&
                x.C.ConfirmExplicit(q.K, AtomicCase.Terms) == null && x.C.CancelExplicit(p.K) != null, "healthy head permits explicit recovery, not old consent");
        });

        Test("Atomic zero-cut Head error matches outstanding nonce and cannot reuse a former clean head", () =>
        {
            var x = new AtomicCase(root); x.Head(); x.C.ScopeResynced(x.Scope, x.Run, 10);
            var request = x.C.GetHead();
            Assert(x.C.Observe(new W.Frame(W.Tag.Refused, x.Run, new W.Key(x.Scope, 0, Guid.NewGuid()))) == Client.Notice.Ignored,
                "foreign nonce");
            Assert(x.C.Observe(new W.Frame(W.Tag.Refused, x.Run, request.K)) == Client.Notice.AuthorityDiagnostic &&
                x.C.Prepare(7, AtomicCase.Request) == null && x.Read().Cut == 10 && !x.Read().Pending, "no Prepare from stale head");
            x.Head(12);
            Assert(x.C.Prepare(7, AtomicCase.Request) != null, "explicit new purchase after new authenticated head");
        });

        Test("Atomic diagnostic does not lower a verified head when the primary journal is already unreadable", () =>
        {
            var x = new AtomicCase(root); x.Ready();
            var file = Directory.GetFiles(x.Dir, "*.pending", SearchOption.AllDirectories).Single();
            File.WriteAllBytes(file, new byte[] { 1, 0 }); x.Bind();
            var first = x.C.GetHead();
            Assert(x.C.Observe(new W.Frame(W.Tag.Head, x.Run, first.K, 20, 2)) == Client.Notice.LocalJournalUnavailable,
                "healthy actor head known even while local evidence is damaged");
            var second = x.C.GetHead();
            Assert(x.C.Observe(new W.Frame(W.Tag.Unavailable, x.Run, second.K)) == Client.Notice.AuthorityDiagnostic,
                "zero-cut diagnosis revokes only head authority");
            var again = x.C.GetHead();
            Assert(x.C.Observe(new W.Frame(W.Tag.Head, x.Run, again.K, 19, 1)) == Client.Notice.Ignored &&
                x.C.GetHead() == null, "rollback below known healthy in-memory cut is not accepted");
        });
    }
}
