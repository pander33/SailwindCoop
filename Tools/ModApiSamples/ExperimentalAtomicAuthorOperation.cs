using System;
using SailwindCoop.Runtime;
using Ex = SailwindCoop.WorldServer.ModStateStore.AtomicModCompassPurchase;
using Stored = SailwindCoop.Runtime.AtomicModOperationClient.AuthorOperation;
using W = SailwindCoop.Net.AtomicIntentWire;

namespace SailwindCoop.Experimental
{
    // Compiled exclusively into the managed smoke harness. This is not a
    // feature bit, a shipped SDK, a public RPC, or a new saved-profile format.
    internal sealed class ExperimentalAtomicAuthorOperation
    {
        internal enum Decision { Ready, Unsupported, Refused, StatusRequired }

        internal sealed class Handle
        {
            internal W.Key Key => _binding.Key;
            internal readonly int DisplayedDebit;
            private readonly Stored _binding;
            private Handle(Stored binding, int debit) { _binding = binding; DisplayedDebit = debit; }

            internal static Handle Restore(W.Key recordedKey, int recordedDebit) => recordedDebit <= 0 ? null :
                Wrap(Stored.Restore(recordedKey, Ex.Domain, Ex.Request(recordedDebit)), recordedDebit);

            internal static Handle Describe(AtomicCheckoutClient checkout, Guid callerOperationId, int displayedDebit) =>
                displayedDebit <= 0 ? null : Wrap(Stored.DescribeNew(checkout, callerOperationId, Ex.Domain,
                    Ex.Request(displayedDebit)), displayedDebit);

            private static Handle Wrap(Stored binding, int debit) => binding == null ? null : new Handle(binding, debit);
            internal bool Matches(Handle other) =>
                other != null && Key.Equals(other.Key) && DisplayedDebit == other.DisplayedDebit;
            internal bool MatchesPending(AtomicCheckoutClient checkout) => _binding.MatchesPending(checkout);
            internal W.Frame PrepareExplicit(AtomicCheckoutClient checkout) => _binding.PrepareExplicit(checkout);
            internal W.Frame StatusOnly(AtomicCheckoutClient checkout) => _binding.StatusOnly(checkout);
        }

        // A restored handle alone is not consent for Prepare. A draft belongs
        // to the current presenter and is consumed only by explicit Begin.
        internal sealed class Draft
        {
            internal readonly ExperimentalAtomicAuthorOperation Source;
            internal readonly Handle Operation;
            internal bool Used;
            internal Draft(ExperimentalAtomicAuthorOperation source, Handle operation)
            { Source = source; Operation = operation; }
        }

        internal sealed class Attempt
        {
            internal readonly ExperimentalAtomicAuthorOperation Source;
            internal readonly Handle Operation;
            internal readonly W.Frame Frame;
            internal Attempt(ExperimentalAtomicAuthorOperation source, Handle operation, W.Frame frame)
            { Source = source; Operation = operation; Frame = frame; }
        }

        internal sealed class Offer
        {
            internal readonly Handle Operation;
            internal readonly W.Frame Reply;
            internal Offer(Handle operation, W.Frame reply) { Operation = operation; Reply = reply; }
        }

        internal sealed class Receipt
        {
            internal readonly ulong OperationId;
            internal readonly Ex.Receipt? Purchase;
            internal readonly ushort NoEffectReason;
            internal Receipt(ulong operationId, Ex.Receipt? purchase, ushort noEffectReason)
            { OperationId = operationId; Purchase = purchase; NoEffectReason = noEffectReason; }
        }

        private readonly AtomicCheckoutClient _checkout;
        private readonly Func<bool> _verifiedFeature;
        private Offer _offer;

        // Only a verified session can elect support. An author's durable record
        // never supplies this signal, an actor binding, or authority to charge.
        internal ExperimentalAtomicAuthorOperation(AtomicCheckoutClient checkout, Func<bool> verifiedFeature)
        {
            _checkout = checkout ?? throw new ArgumentNullException(nameof(checkout));
            _verifiedFeature = verifiedFeature ?? throw new ArgumentNullException(nameof(verifiedFeature));
        }

        internal Offer CurrentOffer => _offer != null && Gate() == Decision.Ready &&
            _checkout.QuoteIsCurrent(_offer.Operation.Key) ? _offer : null;

        private Decision Gate() => !_verifiedFeature() ? Decision.Unsupported :
            _checkout.RouteIsCurrent ? Decision.Ready : Decision.Refused;

        internal Decision DescribeNew(Guid callerOperationId, int displayedDebit, out Draft draft)
        {
            draft = null;
            var gate = Gate();
            if (gate != Decision.Ready) return gate;
            var handle = Handle.Describe(_checkout, callerOperationId, displayedDebit);
            if (handle == null) return Decision.Refused;
            draft = new Draft(this, handle);
            return Decision.Ready;
        }

        // A caller first saves the whole draft handle in its own durable record.
        // Only then may explicit user consent enter the original slot journal.
        internal Decision PrepareExplicit(Draft draft, Handle recorded, out Attempt request)
        {
            request = null;
            var gate = Gate();
            if (gate != Decision.Ready) return gate;
            if (recorded == null) return Decision.Refused;
            if (recorded.MatchesPending(_checkout)) return Decision.StatusRequired;
            if (draft == null || !ReferenceEquals(draft.Source, this) || draft.Used ||
                !draft.Operation.Matches(recorded)) return Decision.Refused;
            draft.Used = true;
            return Pack(draft.Operation, draft.Operation.PrepareExplicit(_checkout), out request);
        }

        internal Decision ReadStatusOnly(Handle recorded, out Attempt request)
        {
            request = null;
            var gate = Gate();
            if (gate != Decision.Ready) return gate;
            if (recorded == null) return Decision.Refused;
            var frame = recorded.StatusOnly(_checkout);
            if (frame != null) _offer = null;
            // Do not fall back to Prepare, an unrelated Head, or a second key.
            return Pack(recorded, frame, out request);
        }

        internal Decision ConfirmExplicit(Offer displayed, out Attempt request)
        {
            request = null;
            var gate = Gate();
            if (gate != Decision.Ready) return gate;
            if (displayed == null || !ReferenceEquals(displayed, CurrentOffer) ||
                !displayed.Operation.MatchesPending(_checkout)) return Decision.Refused;
            _offer = null;
            return Pack(displayed.Operation,
                _checkout.ConfirmExplicit(displayed.Operation.Key, displayed.Reply.CopyBody()), out request);
        }

        internal AtomicCheckoutClient.Notice Observe(Attempt source, W.Frame reply, out Receipt receipt)
        {
            receipt = null;
            if (Gate() != Decision.Ready || source == null || !ReferenceEquals(source.Source, this) ||
                reply == null || reply.Run != source.Frame.Run || !reply.K.Equals(source.Frame.K) ||
                !source.Operation.MatchesPending(_checkout)) return AtomicCheckoutClient.Notice.Ignored;
            bool quote = reply.Type == W.Tag.Quoted;
            if (quote ? source.Frame.Type != W.Tag.Prepare :
                reply.Type < W.Tag.Pending || reply.Type > W.Tag.Refused) return AtomicCheckoutClient.Notice.Ignored;
            Ex.Receipt result = default;
            if ((quote && (reply.Kind != Ex.Domain || !Ex.MatchesQuotedTerms(reply.CopyBody(), source.Operation.DisplayedDebit))) ||
                (reply.Type == W.Tag.Applied && (!Ex.TryReceipt(reply.CopyBody(), out result) ||
                    result.Native.Debit != source.Operation.DisplayedDebit)))
            {
                _checkout.DisarmQuote(); _offer = null;
                return AtomicCheckoutClient.Notice.Ignored;
            }
            var notice = _checkout.Observe(reply);
            if (notice == AtomicCheckoutClient.Notice.Quoted) _offer = new Offer(source.Operation, reply);
            else if (notice != AtomicCheckoutClient.Notice.Ignored)
            {
                _offer = null;
                if (notice == AtomicCheckoutClient.Notice.Applied || notice == AtomicCheckoutClient.Notice.NoEffect)
                    receipt = new Receipt(reply.Operation, notice == AtomicCheckoutClient.Notice.Applied ? result : (Ex.Receipt?)null,
                        reply.Reason);
            }
            return notice;
        }

        private Decision Pack(Handle operation, W.Frame frame, out Attempt request)
        {
            request = frame == null ? null : new Attempt(this, operation, frame);
            return request == null ? Decision.Refused : Decision.Ready;
        }
    }
}
