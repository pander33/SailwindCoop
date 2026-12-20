using System;
using System.Diagnostics;
using SailwindCoop.Net;
using J = SailwindCoop.Sync.AtomicOperationPendingJournal;
using W = SailwindCoop.Net.AtomicIntentWire;
using T = SailwindCoop.Net.AtomicBoundMissionTransport;
using P = SailwindCoop.Net.AtomicBoundMissionPresentation;

namespace SailwindCoop.Runtime
{
    // One opt-in adapter on the verified session loop. No registration, automatic
    // send, native delivery, inventory edit or wallet projection belongs here.
    internal sealed class AtomicMissionHandInClient
    {
        internal sealed class Observation
        {
            internal readonly Guid Witness;
            internal readonly P.Cargo Cargo;
            internal readonly long Deadline;
            internal Observation(Guid witness, P.Cargo cargo, long deadline)
            { Witness = witness; Cargo = cargo; Deadline = deadline; }
        }

        internal sealed class Confirmation
        {
            internal readonly W.Key Key;
            internal readonly P.Cargo Cargo;
            internal readonly P.Quote Terms;
            private readonly byte[] _displayed;
            internal Confirmation(W.Key key, P.Cargo cargo, P.Quote terms, byte[] displayed)
            { Key = key; Cargo = cargo; Terms = terms; _displayed = displayed; }
            internal byte[] CopyDisplayedTerms() => (byte[])_displayed.Clone();
        }

        internal sealed class Recovery
        {
            internal readonly W.Key Key;
            internal readonly P.Cargo Cargo;
            internal Recovery(W.Key key, P.Cargo cargo) { Key = key; Cargo = cargo; }
        }

        private readonly Guid _world, _actor;
        private readonly ulong _epoch;
        private readonly Func<bool> _currentPlayingGrant;
        private readonly Func<W.Scope, Guid, Func<bool>, AtomicCheckoutClient> _bindCheckout;
        private readonly Func<long> _milliseconds;
        private T.Binding _binding;
        private Guid _bindNonce;
        private bool _ended, _bootstrapped, _needsRebind;
        private AtomicCheckoutClient _checkout;
        private Observation _observed;
        private Guid _lastWitness;
        private P.Cargo _lastWitnessCargo;
        private Confirmation _confirmation;
        private long _preparedObservationDeadline;
        private Recovery _recovery;
        private W.Key? _pending;
        private bool _archivePending;
        private string _message = "";

        // The owner supplies the same checkout/journal for this actor's stream
        // through its active local slot, and includes the staged grant in the route predicate.
        internal AtomicMissionHandInClient(Guid world, ulong epoch, Guid actor, Func<bool> currentPlayingGrant,
            Func<W.Scope, Guid, Func<bool>, AtomicCheckoutClient> bindCheckout, Func<long> monotonicMilliseconds = null)
        {
            if (world == Guid.Empty || epoch == 0 || actor == Guid.Empty || currentPlayingGrant == null || bindCheckout == null)
                throw new ArgumentException("Atomic delivery needs an authenticated scoped Playing context.");
            _world = world; _epoch = epoch; _actor = actor;
            _currentPlayingGrant = currentPlayingGrant; _bindCheckout = bindCheckout;
            var timer = Stopwatch.StartNew(); _milliseconds = monotonicMilliseconds ?? (() => timer.ElapsedMilliseconds);
        }

        private bool Current => !_ended && _currentPlayingGrant();
        private bool Bound => Current && _checkout?.RouteIsCurrent == true;
        internal bool Visible => Bound && _bootstrapped && (_observed != null || _confirmation != null || _pending.HasValue ||
            _recovery != null || _message.Length != 0);
        internal bool CanDrawPanel(bool explicitlyOpen) => Visible || explicitlyOpen && Bound && _bootstrapped;
        internal W.Scope BoundScope => Bound ? _binding.Scope : default(W.Scope);
        internal bool NeedsRebind => Current && _needsRebind;
        internal Guid BoundRun => Bound ? _binding.Run : Guid.Empty;
        internal string Message => Bound ? _message : "";
        internal Observation Ready => Bound && _bootstrapped && _observed != null && !_pending.HasValue &&
            _milliseconds() < _observed.Deadline ? _observed : null;
        internal bool CanRequestQuote => Ready != null && _checkout.CanStartNewIntent;
        internal bool HeadHasOpenIntent => Bound && _checkout.HeadHasOpenIntent;
        internal bool AwaitingHead => Bound && _checkout.AwaitingHead;
        internal bool ObservationExpired => Bound && _observed != null && _milliseconds() >= _observed.Deadline;
        internal Confirmation Quote => Bound && _confirmation != null && _milliseconds() < _preparedObservationDeadline &&
            _checkout.QuoteIsCurrent(_confirmation.Key)
            ? _confirmation : null;
        internal bool QuoteExpired => Bound && _confirmation != null && Quote == null;
        internal Recovery RecoveredOpen => Bound && _bootstrapped && !_pending.HasValue ? _recovery : null;
        internal W.Key? Pending => Bound ? _pending : null;
        internal bool NeedsSnapshot => Bound && _archivePending;

        // The native pickup hook does not open a hand-in: it can only send a
        // normally held replica on the already bootstrapped private route.
        internal Guid OwnFreightPickupCookie(Guid world, ulong epoch, Guid actor, Guid serverRun) =>
            Bound && _bootstrapped && _binding.Run == serverRun && _binding.Scope.World == world &&
            _binding.Scope.Epoch == epoch && _binding.Scope.Actor == actor ? _binding.Route : Guid.Empty;

        internal static bool IsOwnFreightNativeRelease(bool hasNativePointer, bool pointerStillHolds, bool itemStillHeld) =>
            hasNativePointer && !pointerStillHolds && !itemStillHeld;

        internal static bool MatchesOwnFreightPickupIdentity(int item, int prefab, uint holder,
            int actualItem, int actualPrefab, uint actualHolder) =>
            item > 0 && prefab > 0 && holder != 0 && item == actualItem && prefab == actualPrefab && holder == actualHolder;

        internal WorldAdminEnvelopeMsg BindRequest()
        {
            if (!Current || _checkout != null) return null;
            if (_bindNonce == Guid.Empty) _bindNonce = Guid.NewGuid();
            return T.PackBind(_bindNonce);
        }

        internal void EndRoute()
        {
            _ended = true;
            ResetBinding();
            _needsRebind = false;
        }

        private void ResetBinding()
        {
            _checkout?.EndRoute(); _checkout = null;
            _bindNonce = Guid.Empty; _binding = default(T.Binding);
            _observed = null; _confirmation = null; _recovery = null; _lastWitness = Guid.Empty;
            _pending = null; _archivePending = false; _bootstrapped = false;
            _preparedObservationDeadline = 0; _message = "";
        }

        internal void ScopeResynced(W.Scope scope, Guid run, ulong cut)
        {
            if (!Bound || !scope.Equals(_binding.Scope) || run != _binding.Run) return;
            var notice = _checkout.ScopeResynced(scope, run, cut);
            if (notice == AtomicCheckoutClient.Notice.Ignored) return;
            _bootstrapped = true;
            if (notice == AtomicCheckoutClient.Notice.ArchivedUnknown)
                _message = "The original delivery outcome is unavailable. The current world has been refreshed.";
            RefreshPending();
        }

        // The session must supply only its actual authenticated ReliableOrdered
        // Market ingress; this helper does not serve as a transport authority.
        internal bool ObservePrivate(WorldAdminEnvelopeMsg envelope, bool fromCurrentAuthenticatedMarket)
        {
            if (!Current || !fromCurrentAuthenticatedMarket || envelope == null || !T.IsOurSubtype(envelope.SubType))
                return false;
            if (envelope.SubType == T.BindingReply)
            {
                if (!T.TryReadBinding(envelope, out var bound) || bound.Scope.World != _world ||
                    bound.Scope.Epoch != _epoch || bound.Scope.Actor != _actor) return false;
                if (_checkout != null)
                {
                    if (bound.Nonce != _binding.Nonce || bound.Route == _binding.Route ||
                        bound.Run != _binding.Run || !bound.Scope.Equals(_binding.Scope)) return false;
                    // A current server revocation invalidates the old route at once,
                    // but a replacement cookie needs this client's fresh Bind nonce.
                    ResetBinding();
                    _needsRebind = true;
                    return true;
                }
                if (_bindNonce == Guid.Empty || bound.Nonce != _bindNonce) return false;
                var checkout = _bindCheckout(bound.Scope, bound.Run, () => Current && _binding.Route == bound.Route);
                if (checkout == null || !Current) return false;
                _binding = bound; _checkout = checkout; _bindNonce = Guid.Empty; _needsRebind = false;
                RefreshPending();
                return true;
            }
            if (!Bound) return false;
            if (envelope.SubType == T.ReadyNotice)
            {
                if (!T.TryReadReady(envelope, out var ready) || ready.Route != _binding.Route) return false;
                // A duplicate must not restart the lifetime. Accepting an observation
                // never opens a journal entry, even after rejoin.
                if (_lastWitness == ready.Witness)
                    return _lastWitnessCargo.Equals(new P.Cargo(ready.Freight, ready.Item));
                long now = _milliseconds();
                if (now < 0 || now > long.MaxValue - ready.RemainingMs) return false;
                _lastWitness = ready.Witness; _lastWitnessCargo = new P.Cargo(ready.Freight, ready.Item);
                _observed = new Observation(ready.Witness, _lastWitnessCargo, now + ready.RemainingMs);
                if (!_pending.HasValue) _message = "";
                return true;
            }
            if (envelope.SubType != T.IntentReply ||
                !T.TryReadReply(envelope, out var route, out var reply) || route != _binding.Route ||
                !reply.K.Stream.Equals(_binding.Scope) || reply.Run != _binding.Run) return false;
            return ObserveReply(reply);
        }

        internal WorldAdminEnvelopeMsg ReadStatus()
        {
            if (!Bound || !_bootstrapped) return null;
            _confirmation = null; _recovery = null;
            // Do not request or consume a different operation kind from this UI.
            return Pack(TryPending(out _, out _) ? _checkout.Status() : _checkout.GetHead());
        }

        internal WorldAdminEnvelopeMsg PrepareDisplayed(Observation displayed)
        {
            if (displayed == null || !CanRequestQuote || !ReferenceEquals(displayed, Ready)) return null;
            var frame = _checkout.Prepare(P.Kind, displayed.Cargo.Encode());
            if (frame == null)
            {
                _message = "Could not request delivery. Check the current connection and pending delivery first.";
                RefreshPending();
                return null;
            }
            _observed = null; _recovery = null; _pending = frame.K;
            _preparedObservationDeadline = displayed.Deadline; // A quote can shorten, never extend the original observation.
            _message = "Waiting for the server to quote this crate. It has not been handed in.";
            return Pack(frame, displayed.Witness);
        }

        internal WorldAdminEnvelopeMsg ConfirmDisplayed(Confirmation displayed)
        {
            if (displayed == null || !ReferenceEquals(displayed, Quote)) return null;
            var frame = _checkout.ConfirmExplicit(displayed.Key, displayed.CopyDisplayedTerms());
            _confirmation = null;
            _message = frame == null
                ? "No confirmation was sent. Check the delivery status before retrying."
                : "Waiting for the server's receipt. Do not hand in the same crate again.";
            return Pack(frame);
        }

        internal WorldAdminEnvelopeMsg CancelDisplayed(W.Key displayed)
        {
            if (!Bound || !_bootstrapped || _archivePending || !_pending.HasValue || !_pending.Value.Equals(displayed) ||
                !TryPending(out var before, out _) || !before.K.Equals(displayed)) return null;
            var frame = _checkout.CancelExplicit(displayed);
            if (frame == null) { _message = "Could not cancel. Check the current delivery status."; return null; }
            _message = "Checking whether this delivery can still be cancelled.";
            _confirmation = null;
            return Pack(frame);
        }

        internal bool AdoptDisplayed(Recovery displayed)
        {
            if (displayed == null || !ReferenceEquals(displayed, RecoveredOpen) ||
                !_checkout.AdoptServerOpenAfterReview(displayed.Key)) return false;
            _recovery = null; _confirmation = null;
            _message = "The previous delivery was recovered for status or cancellation only.";
            RefreshPending();
            return true;
        }

        internal void ReportSendUncertain()
        {
            if (!Bound) return;
            _confirmation = null;
            _checkout.DisarmQuote();
            _message = "Could not send reliably. Check the delivery status before trying again.";
        }

        private WorldAdminEnvelopeMsg Pack(W.Frame frame, Guid witness = default(Guid)) =>
            Bound && frame != null ? T.PackRequest(_binding.Route, witness, frame) : null;

        private bool TryPending(out J.State state, out P.Cargo cargo)
        {
            cargo = default(P.Cargo); state = null;
            return _checkout.TryReadCurrentJournal(out state) && state?.Pending == true &&
                state.Kind == P.Kind && P.Cargo.TryRead(state.Command, out cargo);
        }

        private void RefreshPending()
        {
            if (TryPending(out var state, out _))
            { _pending = state.K; _archivePending = state.Phase == J.Stage.ArchivedNeedsSnapshot; }
            else { _pending = null; _archivePending = false; }
        }

        private bool ObserveReply(W.Frame frame)
        {
            if (frame.Type == W.Tag.Head)
            {
                var response = _checkout.Observe(frame);
                if (response == AtomicCheckoutClient.Notice.Ignored) return false;
                _recovery = null;
                if (response == AtomicCheckoutClient.Notice.LocalJournalUnavailable)
                    _message = "The local delivery journal needs review. The previous delivery outcome is unknown.";
                else if (frame.Handle != Guid.Empty && frame.Kind == P.Kind &&
                    P.Cargo.TryRead(frame.CopyBody(), out var serverCargo))
                    _recovery = new Recovery(new W.Key(frame.K.Stream, frame.LastClosed + 1, frame.Handle), serverCargo);
                RefreshPending();
                return true;
            }

            // Sequence-zero diagnostics may answer the live GetHead, not an item
            // operation. The common coordinator still verifies the exact nonce.
            if (frame.K.Sequence == 0)
            {
                if (_checkout.Observe(frame) != AtomicCheckoutClient.Notice.AuthorityDiagnostic) return false;
                _message = Diagnostic(frame.Type);
                _confirmation = null; _recovery = null;
                return true;
            }

            if (!TryPending(out var pending, out var cargo) || !pending.K.Equals(frame.K)) return false;
            // Do not accept malformed domain material or clear a pending record on it.
            // Ignore obsolete replies before treating anything as a diagnostic.
            if (pending.Cut > frame.Cut && (frame.Cut != 0 || frame.LastClosed != 0) && frame.Type != W.Tag.Quoted) return false;
            byte[] body = frame.CopyBody();
            P.Quote quote = default(P.Quote);
            P.Receipt receipt = default(P.Receipt);
            if (frame.Type == W.Tag.Quoted && (frame.Kind != P.Kind || !P.TryReadQuote(body, out quote)) ||
                frame.Type == W.Tag.Applied && (!P.TryReadReceipt(body, out receipt) || !receipt.Cargo.Equals(cargo) ||
                    pending.Terms.Length != 0 && (!P.TryReadQuote(pending.Terms, out var exact) || !exact.Matches(receipt))))
            {
                _confirmation = null; _checkout.DisarmQuote();
                _message = "The server returned an unreadable or different delivery. Check the original delivery status.";
                return false;
            }

            var notice = _checkout.Observe(frame);
            switch (notice)
            {
                case AtomicCheckoutClient.Notice.Ignored:
                    return false;
                case AtomicCheckoutClient.Notice.Quoted:
                    _confirmation = new Confirmation(frame.K, cargo, quote, body);
                    _message = "";
                    break;
                case AtomicCheckoutClient.Notice.Applied:
                    _confirmation = null;
                    _message = "Receipt: " + receipt.Delivered + " / " + receipt.Total + " crates handed in. " +
                        receipt.Amount + " Gold Lions credited to the crew treasury." +
                        (receipt.Delivered == receipt.Total ? " Mission complete." : "");
                    break;
                case AtomicCheckoutClient.Notice.NoEffect:
                    _confirmation = null;
                    _message = frame.Reason == 1 ? "Delivery cancelled. No crate or reward changed." :
                        frame.Reason == 3 ? "The delivery quote expired. No crate or reward changed." :
                        "The delivery terms or custody changed. No crate or reward changed.";
                    break;
                case AtomicCheckoutClient.Notice.ArchivedNeedsSnapshot:
                    _confirmation = null;
                    _message = "The original result was archived. Awaiting current world state; do not retry yet.";
                    break;
                default:
                    _confirmation = null;
                    _message = Diagnostic(frame.Type);
                    break;
            }
            RefreshPending();
            return true;
        }

        private static string Diagnostic(W.Tag tag)
        {
            switch (tag)
            {
                case W.Tag.Archived: return "The archived delivery could not be recorded locally. Do not retry until its pending history is safe.";
                case W.Tag.PendingNoLiveTicket: return "This delivery is unresolved after reconnect. Check status or cancel; confirmation cannot be replayed.";
                case W.Tag.NotOpenAtCut: return "The server did not find an open delivery at its current checkpoint. Check status or cancel before starting again.";
                case W.Tag.Conflict: return "Another delivery already uses this position in the journal. Check the original result.";
                case W.Tag.WrongLineage: return "This world was restored. Review the original delivery before starting another.";
                case W.Tag.Unavailable: return "The server cannot verify the delivery outcome right now. Check again before retrying.";
                case W.Tag.Refused: return "The server refused this delivery or its route. Check the original status.";
                default: return "This delivery has no verified result yet. Check status or cancel.";
            }
        }
    }
}
