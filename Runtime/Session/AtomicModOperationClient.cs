using System;
using J = SailwindCoop.Sync.AtomicOperationPendingJournal;
using M = SailwindCoop.Net.AtomicModCounterContract;
using W = SailwindCoop.Net.AtomicIntentWire;

namespace SailwindCoop.Runtime
{
    // Dormant typed view of the existing per-slot, per-actor AtomicCheckoutClient.
    // The verified session owns that checkout and the transport loop. This class
    // returns frames only for explicit calls; no timers, send, projection or retry.
    internal sealed class AtomicModOperationClient
    {
        internal readonly struct Handle : IEquatable<Handle>
        {
            internal readonly W.Key Key;
            internal readonly M.Command Command;
            internal Handle(W.Key key, M.Command command) { Key = key; Command = command; }
            public bool Equals(Handle other) => Key.Equals(other.Key) && Command.Equals(other.Command);
            public override bool Equals(object obj) => obj is Handle other && Equals(other);
            public override int GetHashCode() => Key.GetHashCode() ^ Command.GetHashCode();
        }

        // An internal binding for the compiled-only author sample. Copy immutable
        // canonical bytes, retain the whole scoped key, and share the same checkout
        // and slot journal. Restoring this value grants neither consent nor authority.
        internal sealed class AuthorOperation
        {
            internal readonly W.Key Key;
            internal readonly ushort Kind;
            private readonly byte[] _request;
            private readonly AtomicCheckoutClient _draftOwner;

            private AuthorOperation(W.Key key, ushort kind, byte[] request, AtomicCheckoutClient draftOwner)
            { Key = key; Kind = kind; _request = (byte[])request.Clone(); _draftOwner = draftOwner; }

            private static bool Valid(W.Key key, ushort kind, byte[] request) =>
                key.Stream.Valid && key.Sequence != 0 && key.Id != Guid.Empty && kind != 0 &&
                request != null && request.Length > 0 && request.Length <= W.MaxRequest;

            internal static AuthorOperation Restore(W.Key key, ushort kind, byte[] canonicalRequest) =>
                Valid(key, kind, canonicalRequest) ? new AuthorOperation(key, kind, canonicalRequest, null) : null;

            internal static AuthorOperation DescribeNew(AtomicCheckoutClient checkout, Guid callerOperationId,
                ushort kind, byte[] canonicalRequest)
            {
                if (!checkout.TryPlanNextKey(callerOperationId, out var key) ||
                    !checkout.TryReadCurrentJournal(out var current) || current?.Pending == true) return null;
                return Valid(key, kind, canonicalRequest) ? new AuthorOperation(key, kind, canonicalRequest, checkout) : null;
            }

            internal bool MatchesPending(AtomicCheckoutClient checkout) =>
                checkout.HasExactPending(Key, Kind, _request);
            internal W.Frame PrepareExplicit(AtomicCheckoutClient checkout) =>
                checkout != null && ReferenceEquals(checkout, _draftOwner) ? checkout.PrepareExact(Key, Kind, _request) : null;
            internal W.Frame StatusOnly(AtomicCheckoutClient checkout) => checkout.StatusExact(Key, Kind, _request);
            internal AtomicCheckoutClient.Notice RetainTerminal(AtomicCheckoutClient checkout, W.Frame reply,
                out AtomicCheckoutClient.RetainedTerminal retained) =>
                checkout.RetainTerminal(reply, Key, Kind, _request, out retained);
        }

        // Status / Cancel use the existing empty-body W.Frame. The typed command is
        // supplied separately to the private domain adapter for exact binding.
        // No new public wire or room endpoint is registered by this sample.
        internal sealed class Attempt
        {
            internal readonly W.Frame Frame;
            internal readonly Handle Operation;
            internal readonly AtomicModOperationClient Source;
            internal Attempt(AtomicModOperationClient source, W.Frame frame, Handle operation)
            { Source = source; Frame = frame; Operation = operation; }
        }

        internal sealed class Offer
        {
            internal readonly Handle Operation;
            internal readonly M.Counters Prior;
            internal Offer(Handle operation, M.Counters prior) { Operation = operation; Prior = prior; }
        }

        internal sealed class Receipt
        {
            internal readonly Handle Operation;
            internal readonly ulong OperationId;
            internal readonly M.Counters? After;
            internal readonly ushort NoEffectReason;
            internal Receipt(Handle operation, ulong id, M.Counters? after, ushort reason)
            { Operation = operation; OperationId = id; After = after; NoEffectReason = reason; }
        }

        private readonly AtomicCheckoutClient _checkout;
        private readonly M.Subject _subject;
        private Offer _offer;

        internal AtomicModOperationClient(AtomicCheckoutClient checkout, M.Subject acceptedSubject)
        {
            _checkout = checkout ?? throw new ArgumentNullException(nameof(checkout));
            if (!acceptedSubject.Valid) throw new ArgumentException("Invalid mod counter endpoint.");
            _subject = acceptedSubject;
        }

        internal bool TryPending(out Handle operation) => TryPending(out operation, out _);
        private bool TryPending(out Handle operation, out J.State state)
        {
            operation = default;
            if (!_checkout.TryReadCurrentJournal(out state) || state?.Pending != true || state.Kind != M.Kind ||
                !M.Command.TryRead(state.Command, out var saved) || !saved.Subject.Equals(_subject)) return false;
            operation = new Handle(state.K, saved); return true;
        }

        internal Offer CurrentOffer => _offer != null && _checkout.QuoteIsCurrent(_offer.Operation.Key) ? _offer : null;

        internal Attempt ReadHead() => Pack(_checkout.GetHead(), default);

        internal Attempt PrepareExplicit(ushort quotedPrice, ushort quantity)
        {
            var command = new M.Command(_subject, quotedPrice, quantity);
            if (!command.Valid) return null;
            var frame = _checkout.Prepare(M.Kind, command.Encode());
            if (frame == null) return null; // Another/unknown intent, disk or route blocks us.
            _offer = null;
            return Pack(frame, new Handle(frame.K, command));
        }

        // Reloaded handles authorize only another status or explicit cancel. They
        // are never used to regenerate the old ticket or a second write.
        internal Attempt ReadStatus(Handle operation)
        {
            if (!TryPending(out var pending) || !operation.Equals(pending)) return null;
            _offer = null;
            return Pack(_checkout.StatusExact(pending.Key, M.Kind, pending.Command.Encode()), pending);
        }

        internal Attempt CancelExplicit(Handle operation)
        {
            if (!TryPending(out var pending) || !operation.Equals(pending)) return null;
            _offer = null;
            return Pack(_checkout.CancelExplicit(pending.Key), pending);
        }

        internal Attempt ConfirmExplicit(Offer displayed)
        {
            if (displayed == null || !ReferenceEquals(displayed, CurrentOffer) ||
                !TryPending(out var pending) || !displayed.Operation.Equals(pending)) return null;
            _offer = null;
            return Pack(_checkout.ConfirmExplicit(pending.Key, displayed.Prior.Encode()), pending);
        }

        internal bool ReportSendUncertain(Attempt attempted)
        {
            // Late completion of N must not disarm a quote for N+1, an acknowledged
            // Prepare or another domain. Head and Status failures never mutate consent.
            if (attempted == null || !ReferenceEquals(attempted.Source, this) ||
                !TryPending(out var pending, out var saved) || !pending.Equals(attempted.Operation)) return false;
            switch (attempted.Frame.Type)
            {
                case W.Tag.Prepare:
                    if (saved.Phase != J.Stage.Preparing || saved.Terms.Length != 0) return false;
                    break;
                case W.Tag.Confirm:
                    if (saved.Phase != J.Stage.ConfirmRecorded) return false;
                    break;
                case W.Tag.CancelOrGetResult:
                    if (saved.Phase != J.Stage.CancelRecorded) return false;
                    break;
                default: return false;
            }
            Disarm();
            return true;
        }

        private void Disarm()
        {
            _checkout.DisarmQuote();
            _offer = null;
        }

        // The caller supplies only this Attempt's reply on its current, verified
        // route. No response handler calls Prepare or Confirm; receipts are history.
        internal AtomicCheckoutClient.Notice Observe(Attempt source, W.Frame reply, out Receipt receipt)
        {
            receipt = null;
            if (source == null || !ReferenceEquals(source.Source, this) || reply == null || reply.Run != source.Frame.Run ||
                !reply.K.Equals(source.Frame.K) || W.IsRequest(reply.Type) || !Accepts(source.Frame.Type, reply.Type))
                return AtomicCheckoutClient.Notice.Ignored;
            if (source.Frame.Type == W.Tag.GetHead)
            {
                var headNotice = _checkout.Observe(reply);
                if (headNotice == AtomicCheckoutClient.Notice.AuthorityDiagnostic ||
                    headNotice == AtomicCheckoutClient.Notice.LocalJournalUnavailable) _offer = null;
                return headNotice;
            }

            if (!TryPending(out var pending, out var state) || !pending.Equals(source.Operation))
                return AtomicCheckoutClient.Notice.Ignored;
            M.Counters counters = default;
            if (reply.Type == W.Tag.Quoted && (reply.Kind != M.Kind ||
                !M.Counters.TryRead(reply.CopyBody(), out counters) || !counters.CanExchange(pending.Command)) ||
                reply.Type == W.Tag.Applied && (!M.Counters.TryRead(reply.CopyBody(), out counters) ||
                !counters.IsPossibleResult(pending.Command) || state.Terms.Length != 0 &&
                (!M.Counters.TryRead(state.Terms, out var original) || !original.Matches(pending.Command, counters))))
            {
                Disarm(); // this exact malformed quote/result cannot resolve a stored intent
                return AtomicCheckoutClient.Notice.Ignored;
            }
            var notice = _checkout.Observe(reply);
            if (notice == AtomicCheckoutClient.Notice.Quoted) _offer = new Offer(pending, counters);
            else if (notice != AtomicCheckoutClient.Notice.Ignored)
            {
                _offer = null;
                if (notice == AtomicCheckoutClient.Notice.Applied || notice == AtomicCheckoutClient.Notice.NoEffect)
                    receipt = new Receipt(pending, reply.Operation, notice == AtomicCheckoutClient.Notice.Applied ? counters : (M.Counters?)null,
                        reply.Reason);
            }
            return notice;
        }

        private Attempt Pack(W.Frame frame, Handle operation) => frame == null ? null : new Attempt(this, frame, operation);

        private static bool Accepts(W.Tag sent, W.Tag received)
        {
            if (sent == W.Tag.GetHead) return received == W.Tag.Head || received >= W.Tag.Conflict && received <= W.Tag.Refused;
            if (received == W.Tag.Quoted) return sent == W.Tag.Prepare;
            return received >= W.Tag.Pending && received <= W.Tag.Refused;
        }
    }
}
