using System;
using System.Diagnostics;
using J = SailwindCoop.Sync.AtomicOperationPendingJournal;
using W = SailwindCoop.Net.AtomicIntentWire;

namespace SailwindCoop.Runtime
{
    // One instance, one verified Playing route, called by the session's serialized update loop.
    // Returns a request for the private transport; never sends, retries or replays gameplay effects.
    internal sealed class AtomicCheckoutClient
    {
        internal enum Notice { Ignored, HeadReady, Retained, Quoted, Applied, NoEffect, ArchivedNeedsSnapshot, ArchivedUnknown, LocalJournalUnavailable, AuthorityDiagnostic, ReceiptPending }

        // Memory-only proof of a terminal reply admitted on this exact route.
        // It is not a storage acknowledgment or an action ticket.
        internal sealed class RetainedTerminal
        {
            internal readonly AtomicCheckoutClient Source;
            internal readonly W.Frame Reply;
            readonly ushort kind;
            readonly byte[] command;

            internal RetainedTerminal(AtomicCheckoutClient source, W.Frame reply, ushort kind, byte[] command)
            { Source = source; Reply = reply; this.kind = kind; this.command = (byte[])command.Clone(); }

            internal bool MatchesOperation(W.Key key, ushort expectedKind, byte[] request) =>
                Reply.K.Equals(key) && expectedKind == kind && SameCommand(command, request);

            internal bool Matches(J.State state) => CanCloseAt(state, Reply) &&
                MatchesOperation(state.K, state.Kind, state.Command);
        }
        readonly J journal;
        readonly W.Scope scope;
        readonly Guid run;
        readonly Func<bool> admitted;
        readonly Func<long> milliseconds;
        readonly Guid restoreParent;
        readonly ulong parentCut;
        W.Frame head, quote;
        Guid headNonce;
        W.Key preparedHere;
        long deadline;
        bool snapshot, invalid, uncertainLocal, needsHealthyHead;
        ulong snapshotCut, headRequestCut, headRequestClosed, verifiedHeadCut, verifiedHeadClosed;

        internal AtomicCheckoutClient(J journal, W.Scope verifiedScope, Guid serverRun, Func<bool> isCurrentPlayingRoute,
            Guid verifiedRestoreParent = default(Guid), ulong verifiedParentCut = 0, Func<long> monotonicMilliseconds = null)
        {
            if (journal == null || !verifiedScope.Valid || serverRun == Guid.Empty || isCurrentPlayingRoute == null)
                throw new ArgumentException("Atomic checkout requires a verified session.");
            this.journal = journal; scope = verifiedScope; run = serverRun; admitted = isCurrentPlayingRoute;
            restoreParent = verifiedRestoreParent; parentCut = verifiedParentCut;
            var timer = Stopwatch.StartNew(); milliseconds = monotonicMilliseconds ?? (() => timer.ElapsedMilliseconds);
        }
        bool Current => !invalid && admitted();
        internal bool RouteIsCurrent => Current;
        // Internal projections for a domain presenter. Never export its action ticket
        // or let the presenter alter the live journal without the exact core transition.
        internal bool TryReadCurrentJournal(out J.State state)
        {
            state = null;
            return Current && journal.TryRead(out state) && (state == null || state.Stream.Equals(scope));
        }
        internal bool QuoteIsCurrent(W.Key key) => Current && quote != null && quote.K.Equals(key) && milliseconds() < deadline;
        internal void DisarmQuote() => ForgetQuote();
        internal void EndRoute() { invalid = true; ForgetQuote(); head = null; headNonce = Guid.Empty; }
        void ForgetQuote() { preparedHere = default(W.Key); quote = null; deadline = 0; }
        internal W.Frame GetHead()
        {
            if (!Current) return null;
            // Re-poll the one live query. A slower valid reply must not be invalidated by every UI timer tick.
            if (headNonce == Guid.Empty)
            {
                headNonce = Guid.NewGuid(); headRequestCut = verifiedHeadCut; headRequestClosed = verifiedHeadClosed;
                if (journal.TryRead(out var known) && known != null && known.Stream.Equals(scope))
                {
                    headRequestCut = Math.Max(headRequestCut, known.Cut);
                    headRequestClosed = Math.Max(headRequestClosed, known.Closed);
                }
            }
            return new W.Frame(W.Tag.GetHead, run, new W.Key(scope, 0, headNonce));
        }

        void RememberVerifiedHead(W.Frame f)
        {
            // Diagnostics may revoke permission to use a head; they cannot lower its known numeric floor.
            verifiedHeadCut = Math.Max(verifiedHeadCut, f.Cut);
            verifiedHeadClosed = Math.Max(verifiedHeadClosed, f.LastClosed);
        }

        internal W.Frame Preview(ushort kind, byte[] command)
        {
            if (!Current || !ValidCommand(kind, command)) return null;
            return new W.Frame(W.Tag.Preview, run, new W.Key(scope, 0, Guid.NewGuid()), kind: kind, payload: command);
        }

        static bool ValidCommand(ushort kind, byte[] cmd) => kind != 0 && cmd != null && cmd.Length > 0 && cmd.Length <= W.MaxRequest;
        // A foreign actor's control-only WAL advances the global head without any relevant projection.
        // Ordinary prepare/adoption requires completed authenticated bootstrap, not a snapshot for every world cut.
        bool BoundHead => Current && head != null && snapshot;
        bool FreshHead => BoundHead && !uncertainLocal && !needsHealthyHead;
        internal bool CanStartNewIntent => FreshHead && head.Handle == Guid.Empty && head.LastClosed != ulong.MaxValue;
        internal bool HeadHasOpenIntent => BoundHead && head.Handle != Guid.Empty;
        internal bool AwaitingHead => Current && headNonce != Guid.Empty;
        static bool Active(J.State s, W.Key k) => s != null && s.Pending && s.K.Equals(k);

        // Only a *current authoritative snapshot* of the required scopes may call this, never a receipt/balance delta.
        internal Notice ScopeResynced(W.Scope verifiedScope, Guid verifiedRun, ulong cut)
        {
            if (!Current || verifiedRun != run || !scope.Equals(verifiedScope) || (snapshot && cut < snapshotCut)) return Notice.Ignored;
            snapshot = true; snapshotCut = cut;
            if (needsHealthyHead) return Notice.Retained;
            if (!journal.TryRead(out var s) || s == null || !s.Stream.Equals(scope) ||
                s.Phase != J.Stage.ArchivedNeedsSnapshot || cut < s.ArchiveCut) return Notice.Retained;
            bool cleared = journal.Change(old => Active(old, s.K) && old.Phase == J.Stage.ArchivedNeedsSnapshot && cut >= old.ArchiveCut
                ? J.State.Clear(scope, Math.Max(cut, old.Cut), old.Closed) : null);
            if (!cleared) return Notice.Retained;
            head = null; ForgetQuote(); return Notice.ArchivedUnknown;
        }

        internal W.Frame Prepare(ushort kind, byte[] normalizedCommand)
        {
            if (!CanStartNewIntent || !ValidCommand(kind, normalizedCommand))
                return null;
            return SavePrepare(new W.Key(scope, head.LastClosed + 1, Guid.NewGuid()), kind, normalizedCommand);
        }

        // Proposes the exact next key for a caller-owned durable record. It is
        // not an allocation, permission to submit, or an instruction to retry.
        internal bool TryPlanNextKey(Guid operationId, out W.Key key)
        {
            key = default;
            if (operationId == Guid.Empty || !CanStartNewIntent) return false;
            key = new W.Key(scope, head.LastClosed + 1, operationId);
            return true;
        }

        internal W.Frame PrepareExact(W.Key key, ushort kind, byte[] normalizedCommand)
        {
            if (!TryPlanNextKey(key.Id, out var latest) || !key.Equals(latest) || !ValidCommand(kind, normalizedCommand))
                return null;
            return SavePrepare(key, kind, normalizedCommand);
        }

        private W.Frame SavePrepare(W.Key k, ushort kind, byte[] normalizedCommand)
        {
            var request = new W.Frame(W.Tag.Prepare, run, k, kind: kind, payload: normalizedCommand);
            bool saved = journal.Change(old => old != null &&
                (old.Pending || !old.Stream.Equals(scope) || old.Cut > head.Cut || old.Closed > head.LastClosed) ? null :
                new J.State { Stream = scope, Cut = head.Cut, Closed = head.LastClosed, K = k, Phase = J.Stage.Preparing,
                    Kind = kind, Command = request.CopyBody() });
            if (!saved) return null;
            ForgetQuote(); if (!Current) return null;
            preparedHere = k; return request;
        }

        // Head returns at most one Open. A lost local record is recovered for STATUS/CANCEL only, by explicit UI review.
        internal bool AdoptServerOpenAfterReview(W.Key displayed)
        {
            if (!FreshHead || head.Handle == Guid.Empty || !displayed.Equals(new W.Key(scope, head.LastClosed + 1, head.Handle)))
                return false;
            bool saved = journal.Change(old => old != null && (old.Pending || !old.Stream.Equals(scope) ||
                old.Cut > head.Cut || old.Closed > head.LastClosed) ? null :
                new J.State { Stream = scope, K = displayed, Phase = J.Stage.Recovered, Cut = head.Cut,
                    Closed = head.LastClosed, Kind = head.Kind, Command = head.CopyBody() });
            if (saved) ForgetQuote();
            return saved;
        }

        internal W.Frame Status()
        {
            if (!Current) return null;
            // Do not turn a response arriving after timeout/recovery into another chance to auto-confirm.
            ForgetQuote();
            if (needsHealthyHead || !journal.TryRead(out var s) || s == null || !s.Pending || !s.Stream.Equals(scope)) return GetHead();
            return new W.Frame(W.Tag.Status, run, s.K);
        }

        // Private typed adapters can refuse foreign/uncertain state without falling back
        // to an unrelated head query. Legacy presenters still use Status() above.
        internal W.Frame StatusExact(W.Key key, ushort kind, byte[] command)
        {
            if (needsHealthyHead || !HasExactPending(key, kind, command)) return null;
            ForgetQuote();
            return new W.Frame(W.Tag.Status, run, key);
        }

        internal bool HasExactPending(W.Key key, ushort kind, byte[] command) =>
            TryReadCurrentJournal(out var state) && Active(state, key) && state.Kind == kind &&
            SameCommand(state.Command, command);

        private static bool SameCommand(byte[] saved, byte[] command)
        {
            if (command == null || saved.Length != command.Length) return false;
            for (int i = 0; i < saved.Length; ++i) if (saved[i] != command[i]) return false;
            return true;
        }

        internal W.Frame ConfirmExplicit(W.Key displayed, byte[] displayedTerms)
        {
            if (!Current || quote == null || !quote.K.Equals(displayed) || !quote.BodyEquals(displayedTerms)) return null;
            if (milliseconds() >= deadline) { ForgetQuote(); return null; }
            var q = quote;
            var request = new W.Frame(W.Tag.Confirm, run, displayed, kind: q.Kind, payload: q.CopyBody(), handle: q.Handle);
            bool saved = journal.Change(s =>
            {
                if (!Active(s, displayed) || s.Phase != J.Stage.Preparing || s.Kind != q.Kind ||
                    !q.BodyEquals(s.Terms) || s.Closed >= displayed.Sequence) return null;
                s.Phase = J.Stage.ConfirmRecorded; return s;
            });
            if (!saved) return null;
            ForgetQuote(); return Current ? request : null;
        }

        internal W.Frame CancelExplicit(W.Key displayed)
        {
            if (!Current || uncertainLocal || needsHealthyHead || !displayed.Stream.Equals(scope)) return null;
            bool saved = journal.Change(s =>
            {
                if (!Active(s, displayed) || s.Closed >= displayed.Sequence || s.Phase == J.Stage.ArchivedNeedsSnapshot) return null;
                s.Phase = J.Stage.CancelRecorded; return s;
            });
            if (!saved) return null;
            ForgetQuote(); return Current ? new W.Frame(W.Tag.CancelOrGetResult, run, displayed) : null;
        }

        internal Notice Observe(W.Frame reply) => Observe(reply, 0, null, out _);

        // Only the dormant exact author path elects this. The dispatcher has already authenticated
        // the reply, and its presenter validates the domain result before using this entry point.
        internal Notice RetainTerminal(W.Frame reply, W.Key exactKey, ushort kind, byte[] command,
            out RetainedTerminal retained)
        {
            retained = null;
            if (reply == null || !IsTerminal(reply.Type) || !reply.K.Equals(exactKey) || !ValidCommand(kind, command))
                return Notice.Ignored;
            return Observe(reply, kind, command, out retained);
        }

        internal bool CanAcknowledge(RetainedTerminal retained) => retained != null && ReferenceEquals(retained.Source, this) &&
            Current && !needsHealthyHead && journal.TryRead(out var state) && retained.Matches(state) && Current && !needsHealthyHead;

        // The opted-in caller must finish its durable read-back before calling here. No
        // caller/file callback runs under the journal lease; compare the exact state again.
        internal Notice AcknowledgePersistedTerminal(RetainedTerminal retained)
        {
            if (!CanAcknowledge(retained)) return Notice.Ignored;
            return ClearTerminal(retained.Reply, retained) ? TerminalNotice(retained.Reply) : Notice.LocalJournalUnavailable;
        }

        static bool IsTerminal(W.Tag type) => type == W.Tag.Applied || type == W.Tag.NoEffect;
        static Notice TerminalNotice(W.Frame reply) => reply.Type == W.Tag.Applied ? Notice.Applied : Notice.NoEffect;

        static bool CanCloseAt(J.State state, W.Frame reply) => Active(state, reply.K) &&
            state.Phase != J.Stage.ArchivedNeedsSnapshot && state.Cut <= reply.Cut && state.Closed <= reply.LastClosed;

        bool ClearTerminal(W.Frame reply, RetainedTerminal retained = null)
        {
            // The input loop is serialized; the lease may still observe a local route fence
            // while acquiring the file. Do not call the external route predicate under it.
            if (!journal.Change(old => (retained == null ? CanCloseAt(old, reply) :
                !invalid && !needsHealthyHead && retained.Matches(old)) ?
                J.State.Clear(scope, reply.Cut, reply.LastClosed) : null)) return false;
            ForgetQuote(); head = null; return true;
        }

        Notice Observe(W.Frame reply, ushort retainedKind, byte[] retainedCommand, out RetainedTerminal retained)
        {
            retained = null;
            // The caller supplies only replies received privately on this authenticated route.
            if (!Current || reply == null || W.IsRequest(reply.Type) || !reply.K.Stream.Equals(scope) || reply.Run != run)
                return Notice.Ignored;
            // Unbound diagnostics carry NO authoritative cut or fence. Passing them through
            // monotonic state filtering would ignore a failed store and leave an old quote armed.
            if (reply.Cut == 0 && reply.LastClosed == 0 &&
                (reply.Type == W.Tag.Unavailable || reply.Type == W.Tag.Refused || reply.Type == W.Tag.WrongLineage))
            {
                bool exactQuery = reply.K.Sequence == 0 && headNonce != Guid.Empty && reply.K.Id == headNonce;
                bool exactIntent = reply.K.Sequence != 0 && (preparedHere.Equals(reply.K) ||
                    (journal.TryRead(out var s) && Active(s, reply.K)));
                if (!exactQuery && !exactIntent) return Notice.Ignored;
                ForgetQuote(); head = null; headNonce = Guid.Empty; needsHealthyHead = true;
                return Notice.AuthorityDiagnostic;
            }
            if (needsHealthyHead && reply.Type != W.Tag.Head) return Notice.Ignored;
            if (reply.Type == W.Tag.Head)
            {
                if (headNonce == Guid.Empty || reply.K.Id != headNonce) return Notice.Ignored;
                headNonce = Guid.Empty;
                // Earlier than the minimum already known WHEN THIS QUERY LEFT means continuity failed.
                // A reply merely overtaken by an in-flight local commit is stale, not a rolled-back world.
                if (reply.Cut < headRequestCut || reply.LastClosed < headRequestClosed)
                { EndRoute(); return Notice.Ignored; }
                if (head != null && (reply.Cut < head.Cut || reply.LastClosed < head.LastClosed)) return Notice.Ignored;
                if (!journal.TryRead(out var existing))
                {
                    head = reply; RememberVerifiedHead(reply); needsHealthyHead = false; uncertainLocal = true;
                    ForgetQuote(); return Notice.LocalJournalUnavailable;
                }
                uncertainLocal = false;
                if (existing != null && existing.Stream.Equals(scope) &&
                    (reply.Cut < existing.Cut || reply.LastClosed < existing.Closed))
                    return Notice.Ignored; // journal advanced after this query was issued
                // Track the observed fence while retaining an unresolved exact K. The head alone cannot report its outcome.
                if (existing == null || existing.Stream.Equals(scope))
                {
                    if (!journal.Change(s =>
                    {
                        if (s == null || !s.Pending) return J.State.Clear(scope, reply.Cut, reply.LastClosed);
                        s.Cut = reply.Cut; s.Closed = reply.LastClosed; return s;
                    })) return Notice.Ignored;
                    if (existing != null && existing.Pending && (reply.LastClosed >= existing.K.Sequence ||
                        (reply.Handle != Guid.Empty && (reply.Handle != existing.K.Id || reply.Kind != existing.Kind ||
                        !reply.BodyEquals(existing.Command))) || (quote != null && reply.Handle == Guid.Empty))) ForgetQuote();
                }
                head = reply; RememberVerifiedHead(reply); needsHealthyHead = false; return Notice.HeadReady;
            }
            if (!journal.TryRead(out var current) || !Active(current, reply.K) ||
                current.Closed > reply.LastClosed) return Notice.Ignored;
            bool knownOpen = reply.Type == W.Tag.Quoted && head != null && head.Cut == current.Cut &&
                head.Handle == current.K.Id && head.Kind == current.Kind && head.BodyEquals(current.Command) &&
                current.K.Sequence > current.Closed;
            if (current.Cut > reply.Cut && !knownOpen) return Notice.Ignored;
            if (reply.Type == W.Tag.Quoted) return AcceptQuote(reply);
            if (IsTerminal(reply.Type))
            {
                // Receipt contains history only. No assignment to live wallet, items, or vessel state here.
                if (retainedCommand == null)
                    return ClearTerminal(reply) ? TerminalNotice(reply) : Notice.Ignored;
                if (!CanCloseAt(current, reply) || current.Kind != retainedKind || !SameCommand(current.Command, retainedCommand))
                    return Notice.Ignored;
                ForgetQuote(); head = null;
                retained = new RetainedTerminal(this, reply, retainedKind, retainedCommand);
                return Notice.ReceiptPending; // A lost local handoff still leaves the exact Status key on disk.
            }
            if (reply.Type == W.Tag.Archived)
            {
                ForgetQuote();
                if (!journal.RecordArchived(reply)) return Notice.Retained;
                return Notice.ArchivedNeedsSnapshot;
            }
            if (current.Phase == J.Stage.ArchivedNeedsSnapshot) return Notice.Ignored;
            if (reply.Type != W.Tag.Pending && reply.Type != W.Tag.PendingNoLiveTicket && reply.Type != W.Tag.NotOpenAtCut &&
                reply.Type != W.Tag.Conflict && reply.Type != W.Tag.Unavailable && reply.Type != W.Tag.Refused &&
                reply.Type != W.Tag.WrongLineage) return Notice.Ignored;
            // A nonterminal response, even one whose head has advanced, cannot close this K.
            ForgetQuote();
            if (!journal.Change(old =>
            {
                if (!Active(old, reply.K) || old.Phase == J.Stage.ArchivedNeedsSnapshot) return null;
                old.Cut = reply.Cut; old.Closed = reply.LastClosed; return old;
            })) return Notice.Ignored;
            return Notice.Retained;
        }

        Notice AcceptQuote(W.Frame q)
        {
            if (!preparedHere.Equals(q.K)) return Notice.Ignored;
            if (quote != null)
            {
                if (quote.Handle == q.Handle && quote.Kind == q.Kind && q.BodyEquals(quote.CopyBody()))
                    return Notice.Ignored; // duplicate does not extend its deadline
                ForgetQuote(); return Notice.Ignored;
            }
            long now = milliseconds();
            if (now < 0 || now > long.MaxValue - q.LifetimeMs) return Notice.Ignored;
            if (!journal.Change(s =>
            {
                if (!Active(s, q.K) || s.Phase != J.Stage.Preparing || s.Kind != q.Kind ||
                    (s.Terms.Length != 0 && !q.BodyEquals(s.Terms))) return null;
                s.Cut = Math.Max(s.Cut, q.Cut); s.Terms = q.CopyBody(); return s;
            })) return Notice.Ignored;
            deadline = now + q.LifetimeMs; quote = q; return Notice.Quoted;
        }

        internal bool ReviewBackup(out W.Key pending)
        {
            pending = default(W.Key);
            if (!BoundHead || !uncertainLocal || !journal.TryReviewBackup(out var s) || s == null || !s.Pending) return false;
            pending = s.K; return true;
        }

        internal bool RecoverDamagedJournalAfterReview(W.Key displayed)
        {
            if (!BoundHead || !uncertainLocal || !journal.RecoverReviewed(displayed, head)) return false;
            ForgetQuote(); uncertainLocal = false; return true;
        }

        internal bool AcknowledgeRestoredHistory(W.Key displayedOld)
        {
            if (!BoundHead || snapshotCut < head.Cut || restoreParent == Guid.Empty || restoreParent == scope.Lineage ||
                parentCut > head.Cut || parentCut > snapshotCut || !displayedOld.Stream.SameActorWorld(scope) ||
                displayedOld.Stream.Lineage != restoreParent) return false;
            if (!journal.ArchiveOld(scope, displayedOld, head.Cut, head.LastClosed)) return false;
            ForgetQuote(); uncertainLocal = false; return true;
        }
    }
}
