using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using W = SailwindCoop.Net.AtomicIntentWire;
using T = SailwindCoop.Net.AtomicBoundMissionTransport;
using P = SailwindCoop.Net.AtomicBoundMissionPresentation;
using J = SailwindCoop.Sync.AtomicOperationPendingJournal;
using Client = SailwindCoop.Runtime.AtomicMissionHandInClient;
using Checkout = SailwindCoop.Runtime.AtomicCheckoutClient;
using Panel = SailwindCoop.Runtime.AtomicMissionHandInPanel;
using Message = SailwindCoop.Net.WorldAdminEnvelopeMsg;

internal static partial class Program
{
    private sealed class MissionClientCase
    {
        private static int _nextDirectory;
        private readonly string _directory;
        internal readonly W.Scope Scope = new W.Scope(Guid.NewGuid(), 13, Guid.NewGuid(), Guid.NewGuid());
        internal readonly P.Cargo Cargo = new P.Cargo(Guid.NewGuid(), 147);
        internal readonly Guid Run = Guid.NewGuid();
        internal Guid Route, BoundNonce;
        internal long Now = 100;
        internal int HeldSlot = 3;
        internal bool Playing = true;
        internal J Journal;
        internal Client C;

        internal MissionClientCase(string root)
        {
            _directory = Path.Combine(root, "m" + (++_nextDirectory));
            NewLink();
        }

        internal void NewLink()
        {
            C?.EndRoute();
            Route = Guid.NewGuid();
            C = new Client(Scope.World, Scope.Epoch, Scope.Actor, () => Playing, (scope, serverRun, isCurrent) =>
            {
                Journal = new J(_directory, 3, scope, f => f(HeldSlot));
                return new Checkout(Journal, scope, serverRun, isCurrent, monotonicMilliseconds: () => Now);
            }, () => Now);
        }

        internal void Bind()
        {
            Assert(C.BoundRun == Guid.Empty && !C.Visible && C.ReadStatus() == null, "unbound staged adapter is invisible and idle");
            Assert(T.TryReadBind(C.BindRequest(), out var nonce), "explicit Bind request");
            BoundNonce = nonce;
            var wrong = new W.Scope(Scope.World, Scope.Epoch, Scope.Lineage, Guid.NewGuid());
            Assert(!C.ObservePrivate(T.PackBinding(new T.Binding(nonce, Run, Route, wrong)), true) &&
                !C.ObservePrivate(T.PackBinding(new T.Binding(Guid.NewGuid(), Run, Route, Scope)), true),
                "ignore other actor or unsolicited binding");
            var reply = T.PackBinding(new T.Binding(nonce, Run, Route, Scope));
            Assert(!C.ObservePrivate(reply, false) && C.ObservePrivate(reply, true) &&
                !C.ObservePrivate(reply, true) && C.BoundRun == Run && C.BoundScope.Equals(Scope), "exact private binding only");
        }

        internal bool Reply(W.Frame frame) => C.ObservePrivate(T.PackReply(Route, frame), true);
        internal void Head(ulong cut = 10, ulong closed = 0, Guid open = default(Guid))
        {
            var head = Request(C.ReadStatus(), W.Tag.GetHead, Guid.Empty);
            Assert(Reply(new W.Frame(W.Tag.Head, Run, head.K, cut, closed, kind: open == Guid.Empty ? (ushort)0 : P.Kind,
                payload: open == Guid.Empty ? null : Cargo.Encode(), handle: open)), "verified head");
        }

        internal Message ReadyMessage(Guid witness, int lease = 2000) =>
            T.PackReady(new T.Ready(Route, witness, Cargo.Freight, Cargo.Item, lease));

        internal W.Frame Prepare(int observationMs = 2000)
        {
            Bind();
            var token = Guid.NewGuid();
            Assert(C.ObservePrivate(ReadyMessage(token, observationMs), true) && C.Ready == null && !C.Visible && C.ReadStatus() == null,
                "observation before authenticated bootstrap cannot open a hand-in");
            C.ScopeResynced(Scope, Run, 10); Head();
            Assert(C.Ready?.Witness == token, "only authenticated/bootstrap-ready observation is shown");
            var prepare = Request(C.PrepareDisplayed(C.Ready), W.Tag.Prepare, token);
            Assert(prepare.Kind == P.Kind && prepare.BodyEquals(Cargo.Encode()) && Read().Phase == J.Stage.Preparing &&
                Read().Command.SequenceEqual(Cargo.Encode()) && !ContainsJournal(token), "exact crate recorded before first dispatch");
            Assert(C.ObservePrivate(ReadyMessage(token), true) && C.Ready == null, "a duplicate ready cannot restart the action");
            return prepare;
        }

        internal W.Frame Request(Message envelope, W.Tag expected, Guid witness)
        {
            Assert(T.TryReadRequest(envelope, out var route, out var seen, out var frame) &&
                route == Route && seen == witness && frame.Type == expected && frame.Run == Run &&
                frame.K.Stream.Equals(Scope), "exact route and witness for " + expected);
            return frame;
        }

        internal W.Frame Quote(W.Frame prepare, byte[] body = null, int lifetime = 1500) =>
            new W.Frame(W.Tag.Quoted, Run, prepare.K, cut: 11, kind: P.Kind,
                payload: body ?? BoundMissionTerms(), handle: Guid.NewGuid(), lifetimeMs: lifetime);

        internal J.State Read()
        {
            Assert(Journal.TryRead(out var state) && state != null, "delivery journal readable");
            return state;
        }

        internal void DamageJournal() => File.WriteAllBytes(
            Directory.GetFiles(_directory, "*.pending", SearchOption.AllDirectories).Single(), new byte[] { 1, 2, 3 });

        internal bool ContainsJournal(Guid token)
        {
            byte[] needle = token.ToByteArray();
            byte[] bytes = File.ReadAllBytes(Directory.GetFiles(_directory, "*.pending", SearchOption.AllDirectories).Single());
            return Enumerable.Range(0, bytes.Length - needle.Length + 1)
                .Any(i => bytes.Skip(i).Take(needle.Length).SequenceEqual(needle));
        }
    }

    private static byte[] BoundMissionTerms(int amount = 46)
    {
        // Frozen Kind-2 terms: vanilla journal row plus pinned presentation facts.
        using (var buffer = new MemoryStream())
        using (var w = new BinaryWriter(buffer))
        {
            w.Write((byte)1); w.Write(new Guid("f29d1c25-41bf-4c70-8b64-28d0c9780cfc").ToByteArray());
            w.Write(4u); w.Write(12u);
            w.Write((byte)1); w.Write(9); w.Write(0); w.Write(26); w.Write(2); w.Write(103);
            w.Write(0f); w.Write(10f); w.Write(0); w.Write(5); w.Write(0); w.Write((byte)0);
            w.Write(0); w.Write((byte)0); w.Write((byte)0); w.Write("");
            w.Write(7); w.Write(false); w.Write(1); w.Write(30);
            w.Write((byte)0); w.Write(51); w.Write(amount); w.Write(9);
            return buffer.ToArray();
        }
    }

    private static byte[] BoundMissionReceipt(P.Cargo cargo, int amount = 46)
    {
        using (var buffer = new MemoryStream())
        using (var w = new BinaryWriter(buffer))
        {
            w.Write((byte)1); w.Write(cargo.Freight.ToByteArray()); w.Write(cargo.Item);
            w.Write((byte)1); w.Write(1); w.Write(2); w.Write((byte)0); w.Write(amount); w.Write(9);
            return buffer.ToArray();
        }
    }


    // Exercise the same button/dispatch control flow as the staged Unity panel.
    private static Message PressMissionPanel(Client client, bool explicitlyOpen, string pressed, out string[] choices)
    {
        var buttons = new List<string>();
        Message sent = null;
        Panel.Render(client, explicitlyOpen, packet =>
        {
            Assert(sent == null, "one UI action emits at most one frame");
            sent = packet;
            return true;
        }, _ => { }, text => { buttons.Add(text); return text == pressed; });
        choices = buttons.ToArray();
        return sent;
    }

    private static void RunAtomicMissionHandInTests(string root)
    {
        Test("Atomic freight own pickup requires the live bootstrapped private cookie and exact held identity", () =>
        {
            var f = new MissionClientCase(root);
            Guid Cookie() => f.C.OwnFreightPickupCookie(f.Scope.World, f.Scope.Epoch, f.Scope.Actor, f.Run);
            Assert(Cookie() == Guid.Empty, "ordinary unbound client has no staged pickup authorization");
            f.Bind();
            Assert(Cookie() == Guid.Empty, "no custody fast path before scoped bootstrap");
            f.C.ScopeResynced(f.Scope, f.Run, 10);
            Assert(Cookie() == f.Route &&
                f.C.OwnFreightPickupCookie(f.Scope.World, f.Scope.Epoch + 1, f.Scope.Actor, f.Run) == Guid.Empty &&
                f.C.OwnFreightPickupCookie(f.Scope.World, f.Scope.Epoch, Guid.NewGuid(), f.Run) == Guid.Empty &&
                f.C.OwnFreightPickupCookie(f.Scope.World, f.Scope.Epoch, f.Scope.Actor, Guid.NewGuid()) == Guid.Empty,
                "only the current authenticated actor, world/epoch and server run can capture the real held state");
            Assert(Client.MatchesOwnFreightPickupIdentity(17, 26, 3, 17, 26, 3) &&
                !Client.MatchesOwnFreightPickupIdentity(17, 26, 3, 18, 26, 3) &&
                !Client.MatchesOwnFreightPickupIdentity(17, 26, 3, 17, 27, 3) &&
                !Client.MatchesOwnFreightPickupIdentity(17, 26, 3, 17, 26, 4) &&
                !Client.MatchesOwnFreightPickupIdentity(17, 26, 3, 17, 26, 0), "mismatched cargo or local holder cannot authorize a replica");
            Assert(Client.IsOwnFreightNativeRelease(true, false, false) &&
                !Client.IsOwnFreightNativeRelease(false, false, false) &&
                !Client.IsOwnFreightNativeRelease(true, true, false) &&
                !Client.IsOwnFreightNativeRelease(true, false, true), "a cancelled native Drop cannot publish a synthetic loose projection");
            Guid next = Guid.NewGuid();
            Assert(f.C.ObservePrivate(T.PackBinding(new T.Binding(f.BoundNonce, f.Run, next, f.Scope)), true) &&
                f.C.NeedsRebind && Cookie() == Guid.Empty, "a revocation removes the pickup gate before fresh bind");
            f.Route = next; f.Bind();
                        Assert(Cookie() == Guid.Empty, "the fresh binding also waits for scoped bootstrap");
            f.C.ScopeResynced(f.Scope, f.Run, 11);
            Assert(Cookie() == next, "a freshly bootstrapped route has a different cookie");
            f.Playing = false;
            Assert(Cookie() == Guid.Empty, "loss of Playing authority closes pickup without creating an intent");
        });
        Test("Atomic freight first contact shows the read-only status check before offering a quote", () =>
        {
            var f = new MissionClientCase(root);
            f.Bind();
            f.C.ScopeResynced(f.Scope, f.Run, 10);
            Guid witness = Guid.NewGuid();
            Assert(f.C.ObservePrivate(f.ReadyMessage(witness), true) && f.C.Ready != null && !f.C.CanRequestQuote,
                "a native observation cannot replace the correlated head");
            Assert(PressMissionPanel(f.C, true, "Get delivery quote", out var initial) == null &&
                initial.SequenceEqual(new[] { "Check server before quoting" }) &&
                f.C.PrepareDisplayed(f.C.Ready) == null, "correct first action is discoverable on a clean client without any pre-poll");
            var query = f.Request(PressMissionPanel(f.C, true, "Check server before quoting", out _), W.Tag.GetHead, Guid.Empty);
            Assert(f.C.AwaitingHead && f.Journal.TryRead(out var before) && before == null,
                "the first click is a read-only query, not a local intent");
            Assert(f.Reply(new W.Frame(W.Tag.Head, f.Run, query.K, 10)) && f.C.CanRequestQuote &&
                !f.C.AwaitingHead && !f.Read().Pending, "a clean current head does not prepare or confirm automatically");
            Assert(PressMissionPanel(f.C, true, "no click", out var quoteButtons) == null &&
                quoteButtons.Contains("Get delivery quote") && !quoteButtons.Contains("Hand in this crate") &&
                !f.Read().Pending, "the fresh CTA requires a separate click");
            var prepare = f.Request(PressMissionPanel(f.C, true, "Get delivery quote", out _), W.Tag.Prepare, witness);
            Assert(prepare.Kind == P.Kind && prepare.BodyEquals(f.Cargo.Encode()) && f.Read().Phase == J.Stage.Preparing,
                "only explicit second click records and requests the exact observed crate");
        });
        Test("Atomic freight private wire waits for bootstrap and keeps exact displayed consent before send", () =>
        {
            var f = new MissionClientCase(root);
            var p = f.Prepare();
            var q = f.Quote(p);
            var message = T.PackReply(f.Route, q);
            Assert(!f.C.ObservePrivate(message, false) && f.C.Quote == null, "non-Market route cannot arm confirmation");
            Assert(f.Reply(q) && f.C.Quote != null && f.C.Quote.Terms.Amount == 46 &&
                f.C.Quote.Terms.Nominal == 51 && f.C.Quote.Terms.Reputation == 9 &&
                f.C.Quote.Terms.Next == 1 && f.C.Quote.Terms.Total == 2, "server amounts shown without local price math");
            var exact = f.C.Quote;
            var alternate = new Client.Confirmation(exact.Key, exact.Cargo, exact.Terms, exact.CopyDisplayedTerms());
            Assert(f.C.ConfirmDisplayed(alternate) == null && f.Read().Phase == J.Stage.Preparing,
                "only the presented prompt can confirm");
            var confirm = f.Request(f.C.ConfirmDisplayed(exact), W.Tag.Confirm, Guid.Empty);
            Assert(confirm.K.Equals(p.K) && confirm.Handle == q.Handle && confirm.BodyEquals(q.CopyBody()) &&
                f.Read().Phase == J.Stage.ConfirmRecorded && !f.ContainsJournal(q.Handle) && !f.ContainsJournal(f.Route) &&
                f.C.ConfirmDisplayed(exact) == null, "exact consent is durable, volatile proof has not been persisted or reused");
        });

        Test("Atomic freight reconnect checks the existing exact result and never resends consent", () =>
        {
            var f = new MissionClientCase(root);
            var p = f.Prepare(); var q = f.Quote(p);
            Assert(f.Reply(q), "quote armed");
            var shown = f.C.Quote; var oldReply = T.PackReply(f.Route, q);
            Assert(f.C.ConfirmDisplayed(shown) != null, "original consent recorded once");
            f.NewLink(); f.Bind();
            f.C.ScopeResynced(f.Scope, f.Run, 12);
            Assert(f.C.Pending?.Equals(p.K) == true && f.C.ConfirmDisplayed(shown) == null &&
                !f.C.ObservePrivate(oldReply, true) && !f.Reply(q) && f.C.Quote == null, "neither previous route nor current replay arms a quote");
            Assert(f.Request(f.C.ReadStatus(), W.Tag.Status, Guid.Empty).K.Equals(p.K), "rejoin queries the same exact K");
            Assert(f.Reply(new W.Frame(W.Tag.PendingNoLiveTicket, f.Run, p.K, 12)) && f.Read().Pending &&
                f.C.Message.Contains("cannot be replayed"), "nonterminal status cannot clear or reauthorise");
            var bad = new W.Frame(W.Tag.Applied, f.Run, p.K, 15, 1, 13,
                payload: BoundMissionReceipt(new P.Cargo(f.Cargo.Freight, f.Cargo.Item + 1)));
            Assert(!f.Reply(bad) && f.Read().Pending, "a mismatched receipt cannot clear the consent");
            Assert(!f.Reply(new W.Frame(W.Tag.Applied, f.Run, p.K, 15, 1, 13, payload: BoundMissionReceipt(f.Cargo, 23))) &&
                f.Read().Pending, "the terminal receipt must match the shown committed terms");
            var receipt = new W.Frame(W.Tag.Applied, f.Run, p.K, 15, 1, 13, payload: BoundMissionReceipt(f.Cargo));
            Assert(f.Reply(receipt) && !f.Read().Pending && f.C.Message.Contains("46 Gold Lions") &&
                !f.Reply(receipt) && f.C.Pending == null, "existing private receipt shown once; not a new local payout");
            var rotated = new MissionClientCase(root);
            p = rotated.Prepare(); q = rotated.Quote(p);
            Assert(rotated.Reply(q), "original route has a reviewable quote");
            shown = rotated.C.Quote;
            Guid originalNonce = rotated.BoundNonce;
            var superseded = T.PackBinding(new T.Binding(originalNonce, rotated.Run, Guid.NewGuid(), rotated.Scope));
            Assert(rotated.C.ObservePrivate(superseded, true) && rotated.C.NeedsRebind &&
                rotated.C.ConfirmDisplayed(shown) == null && rotated.C.BoundRun == Guid.Empty &&
                !rotated.C.ObservePrivate(superseded, true), "a scope move revokes approval and needs a fresh bind nonce");
            rotated.Route = T.TryReadBinding(superseded, out var rotatedBinding) ? rotatedBinding.Route : Guid.Empty;
            rotated.Bind();
            Assert(rotated.BoundNonce != originalNonce && !rotated.C.NeedsRebind, "new locally correlated bind");
            rotated.C.ScopeResynced(rotated.Scope, rotated.Run, 12);
            Assert(rotated.Request(rotated.C.ReadStatus(), W.Tag.Status, Guid.Empty).K.Equals(p.K) &&
                rotated.C.Quote == null, "same unresolved intent after scope change; no automatic confirmation");
        });

        Test("Atomic freight expires without extending a duplicate and refuses writes without the active slot", () =>
        {
            var f = new MissionClientCase(root);
            var p = f.Prepare();
            var bad = BoundMissionTerms(); bad[0] = 2;
            Assert(!P.TryReadQuote(bad, out _) &&
                !P.TryReadQuote(BoundMissionTerms().Concat(new byte[] { 0 }).ToArray(), out _) &&
                !P.TryReadReceipt(BoundMissionReceipt(f.Cargo).Take(38).ToArray(), out _), "reject malformed V1 terms/result");
            Assert(!f.Reply(f.Quote(p, body: bad)) && f.C.Quote == null && f.Read().Pending, "no consent armed by unreadable terms");
            Assert(f.C.ConfirmDisplayed(null) == null, "no command without a displayed quote");

            var next = new MissionClientCase(root);
            p = next.Prepare(); var q = next.Quote(p, lifetime: 20);
            Assert(next.Reply(q), "real quote");
            var shown = next.C.Quote;
            next.Now += 19;
            Assert(!next.Reply(q) && next.C.Quote == shown, "duplicate cannot extend the window");
            next.Now += 1;
            Assert(next.C.QuoteExpired && next.C.ConfirmDisplayed(shown) == null && next.Read().Phase == J.Stage.Preparing,
                "expired quote emits nothing");
            next.HeldSlot = 4;
            Assert(next.C.CancelDisplayed(p.K) == null, "wrong local slot cannot cancel");
            next.HeldSlot = 3;
            Assert(next.C.ConfirmDisplayed(shown) == null &&
                next.C.CancelDisplayed(p.K) != null && next.Read().Phase == J.Stage.CancelRecorded,
                "only a separate cancellation with the original slot can leave");
            var late = new MissionClientCase(root);
            p = late.Prepare(observationMs: 20);
            var arrivesLate = late.Quote(p, lifetime: 100);
            late.Now += 20;
            Assert(late.Reply(arrivesLate) && late.C.Quote == null && late.C.QuoteExpired && late.Read().Pending,
                "a received quote cannot renew the original observed crate lifetime");
            next.Playing = false;
            Assert(!next.C.Visible && next.C.ReadStatus() == null, "invalidated staged authority is offline");
        });

        Test("Atomic freight recovered server open needs explicit review and archived results wait for a fresh scope", () =>
        {
            var f = new MissionClientCase(root);
            f.Bind(); f.C.ScopeResynced(f.Scope, f.Run, 22);
            Guid open = Guid.NewGuid();
            Assert(!f.C.Visible && PressMissionPanel(f.C, false, "Check delivery status", out var hidden) == null &&
                hidden.Length == 0, "do not globally open the staged panel on an idle client");
            var head = f.Request(PressMissionPanel(f.C, true, "Check delivery status", out var opened), W.Tag.GetHead, Guid.Empty);
            Assert(opened.SequenceEqual(new[] { "Check delivery status" }), "explicitly opened, no event or local record still exposes read-only recovery");
            Assert(f.Reply(new W.Frame(W.Tag.Head, f.Run, head.K, 22, kind: P.Kind, payload: f.Cargo.Encode(), handle: open)) &&
                f.C.RecoveredOpen?.Cargo.Equals(f.Cargo) == true && !f.Read().Pending, "head alone does not adopt");
            Assert(PressMissionPanel(f.C, true, "Review previous hand-in", out var reviewButtons) == null &&
                reviewButtons.Contains("Review previous hand-in") && !reviewButtons.Contains("Hand in this crate") &&
                f.Read().Phase == J.Stage.Recovered && f.C.Quote == null, "explicit adoption is only for status and cancellation");
            var status = f.Request(PressMissionPanel(f.C, true, "Check delivery status", out _), W.Tag.Status, Guid.Empty);
            Assert(status.K.Id == open && f.C.ConfirmDisplayed(null) == null, "same unresolved intent, no new submission");
            var archived = new W.Frame(W.Tag.Archived, f.Run, status.K, 27, 1);
            Assert(f.Reply(archived) && f.C.NeedsSnapshot && f.C.CancelDisplayed(status.K) == null, "an archive is neither applied nor cancelled");
            f.C.ScopeResynced(f.Scope, f.Run, 26);
            Assert(f.Read().Pending && f.C.NeedsSnapshot, "earlier snapshot cannot resolve archive");
            f.C.ScopeResynced(f.Scope, f.Run, 27);
            Assert(!f.Read().Pending && f.C.Message.Contains("outcome is unavailable"), "no fabricated negative or positive receipt");
            var corrupt = new MissionClientCase(root);
            var unresolved = corrupt.Prepare();
            corrupt.DamageJournal();
            corrupt.NewLink(); corrupt.Bind();
            corrupt.C.ScopeResynced(corrupt.Scope, corrupt.Run, 12);
            head = corrupt.Request(PressMissionPanel(corrupt.C, true, "Check delivery status", out var damagedButtons),
                W.Tag.GetHead, Guid.Empty);
            Assert(damagedButtons.SequenceEqual(new[] { "Check delivery status" }) &&
                corrupt.Reply(new W.Frame(W.Tag.Head, corrupt.Run, head.K, 12, kind: P.Kind,
                    payload: corrupt.Cargo.Encode(), handle: unresolved.K.Id)) &&
                corrupt.C.Message.Contains("outcome is unknown") && corrupt.C.RecoveredOpen == null &&
                corrupt.C.ConfirmDisplayed(null) == null,
                "a damaged journal still has a safe read-only entry point; no consent is recovered");
        });
    }
}
