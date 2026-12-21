using System;
using System.IO;
using System.Text;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;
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
            internal AtomicCheckoutClient.Notice RetainTerminal(AtomicCheckoutClient checkout, W.Frame reply,
                out AtomicCheckoutClient.RetainedTerminal retained) => _binding.RetainTerminal(checkout, reply, out retained);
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
            internal readonly ExperimentalAtomicAuthorOperation Source;
            internal readonly AtomicCheckoutClient.RetainedTerminal Terminal;
            internal readonly RecordedOutcome Outcome;
            private Receipt(ExperimentalAtomicAuthorOperation source, AtomicCheckoutClient.RetainedTerminal terminal,
                RecordedOutcome outcome)
            { Source = source; Terminal = terminal; Outcome = outcome; }

            internal static Receipt TryBind(ExperimentalAtomicAuthorOperation source,
                AtomicCheckoutClient.RetainedTerminal terminal, RecordedOutcome outcome) =>
                source != null && outcome != null && outcome.MatchesTerminal(terminal) ?
                    new Receipt(source, terminal, outcome) : null;
        }

        // Stable history, not the route envelope: Run/Cut/LastClosed can change during Status
        // recovery. The precise terminal operation, result and complete request do not.
        internal sealed class RecordedOutcome
        {
            internal readonly Handle Operation;
            internal readonly ulong OperationId;
            internal readonly Ex.Receipt? Purchase;
            internal readonly ushort NoEffectReason;
            readonly byte[] body;

            private RecordedOutcome(Handle operation, ulong operationId, Ex.Receipt? purchase, ushort reason, byte[] body)
            { Operation = operation; OperationId = operationId; Purchase = purchase; NoEffectReason = reason; this.body = body; }

            internal static RecordedOutcome Decode(Handle operation, W.Tag tag, ulong id, ushort reason, byte[] body)
            {
                if (operation == null || id == 0) return null;
                if (tag == W.Tag.Applied && reason == 0 && Ex.TryReceipt(body, out var paid) &&
                    paid.Native.Debit == operation.DisplayedDebit)
                    return new RecordedOutcome(operation, id, paid, 0, (byte[])body.Clone());
                if (tag == W.Tag.NoEffect && reason > 0 && reason <= 3 && body.Length == 0)
                    return new RecordedOutcome(operation, id, null, reason, Array.Empty<byte>());
                return null;
            }

            internal bool MatchesTerminal(AtomicCheckoutClient.RetainedTerminal terminal) =>
                terminal != null && terminal.MatchesOperation(Operation.Key, Ex.Domain, Ex.Request(Operation.DisplayedDebit)) &&
                terminal.Reply.Type == (Purchase.HasValue ? W.Tag.Applied : W.Tag.NoEffect) &&
                terminal.Reply.Operation == OperationId && terminal.Reply.Reason == NoEffectReason && terminal.Reply.BodyEquals(body);

            internal void Write(BinaryWriter writer)
            {
                W.WriteKey(writer, Operation.Key);
                writer.Write(Ex.Domain);
                W.WriteBytes(writer, Ex.Request(Operation.DisplayedDebit));
                writer.Write((byte)(Purchase.HasValue ? W.Tag.Applied : W.Tag.NoEffect));
                writer.Write(OperationId);
                writer.Write(NoEffectReason);
                W.WriteBytes(writer, body);
            }
        }

        // Disposable, author-owned single business record. Never consulted by the server or used
        // to make a new operation. Missing/invalid/conflicting storage never acknowledges the slot.
        internal sealed class ReceiptFile
        {
            const uint Magic = 0x3152414D; // MAR1; sample only, not a game/profile or SDK format.
            const int MaxFile = W.MaxRequest + W.MaxResult + 128;
            readonly string path;
            readonly Handle operation;
            readonly Action afterPublishBeforeReadBackForTest;

            internal ReceiptFile(string filename, Handle operation, Action afterPublishBeforeReadBackForTest = null)
            {
                path = Path.GetFullPath(filename);
                this.operation = operation ?? throw new ArgumentNullException(nameof(operation));
                this.afterPublishBeforeReadBackForTest = afterPublishBeforeReadBackForTest;
            }

            internal bool TryRead(out RecordedOutcome outcome)
            {
                outcome = null;
                try
                {
                    using var stream = File.OpenRead(path);
                    if (stream.Length > MaxFile) return false;
                    using var reader = new BinaryReader(stream);
                    if (reader.ReadUInt32() != Magic || !W.ReadKey(reader).Equals(operation.Key) ||
                        reader.ReadUInt16() != Ex.Domain ||
                        !W.ReadBytes(reader, W.MaxRequest).AsSpan().SequenceEqual(Ex.Request(operation.DisplayedDebit)))
                        return false;
                    var result = RecordedOutcome.Decode(operation, (W.Tag)reader.ReadByte(), reader.ReadUInt64(),
                        reader.ReadUInt16(), W.ReadBytes(reader, W.MaxResult));
                    if (result == null || stream.Position != stream.Length) return false;
                    outcome = result; return true;
                }
                catch (Exception e) when (StorageFailure(e)) { return false; }
            }

            internal bool PersistAndVerify(RecordedOutcome outcome)
            {
                if (outcome == null || !operation.Matches(outcome.Operation)) return false;
                using var buffer = new MemoryStream();
                using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
                {
                    writer.Write(Magic);
                    outcome.Write(writer);
                }
                byte[] expected = buffer.ToArray();
                try
                {
                    try { return ExactBytes(expected); }
                    catch (FileNotFoundException)
                    {
                        AtomicSaveFile.WriteNew(path, stream => stream.Write(expected, 0, expected.Length));
                        afterPublishBeforeReadBackForTest?.Invoke(); // Only disposable fixture fault injection; outside the AOJ lease.
                        return ExactBytes(expected);
                    }
                }
                catch (Exception e) when (StorageFailure(e)) { return false; }
            }

            bool ExactBytes(byte[] expected)
            {
                using var stream = File.OpenRead(path);
                if (stream.Length != expected.Length) return false;
                foreach (byte value in expected) if (stream.ReadByte() != value) return false;
                return stream.ReadByte() == -1;
            }

            static bool StorageFailure(Exception e) => e is IOException || e is UnauthorizedAccessException ||
                e is InvalidDataException;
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
            if (quote && (reply.Kind != Ex.Domain || !Ex.MatchesQuotedTerms(reply.CopyBody(), source.Operation.DisplayedDebit)))
            {
                _checkout.DisarmQuote(); _offer = null;
                return AtomicCheckoutClient.Notice.Ignored;
            }
            if (reply.Type == W.Tag.Applied || reply.Type == W.Tag.NoEffect)
            {
                var history = RecordedOutcome.Decode(source.Operation, reply.Type, reply.Operation, reply.Reason, reply.CopyBody());
                if (history == null)
                {
                    _checkout.DisarmQuote(); _offer = null;
                    return AtomicCheckoutClient.Notice.Ignored;
                }
                var staged = source.Operation.RetainTerminal(_checkout, reply, out var terminal);
                if (staged == AtomicCheckoutClient.Notice.ReceiptPending)
                {
                    _offer = null;
                    receipt = Receipt.TryBind(this, terminal, history);
                    if (receipt == null) return AtomicCheckoutClient.Notice.Ignored;
                }
                return staged;
            }
            var notice = _checkout.Observe(reply);
            if (notice == AtomicCheckoutClient.Notice.Quoted) _offer = new Offer(source.Operation, reply);
            else if (notice != AtomicCheckoutClient.Notice.Ignored) _offer = null;
            return notice;
        }

        // Author persistence is outside the AOJ lease. Lost acknowledgment is harmless:
        // the next exact Status can compare with already persisted history, then close.
        internal AtomicCheckoutClient.Notice Acknowledge(Receipt receipt, ReceiptFile collector)
        {
            if (Gate() != Decision.Ready || receipt == null || !ReferenceEquals(receipt.Source, this) ||
                collector == null || !_checkout.CanAcknowledge(receipt.Terminal)) return AtomicCheckoutClient.Notice.Ignored;
            if (!collector.PersistAndVerify(receipt.Outcome)) return AtomicCheckoutClient.Notice.ReceiptPending;
            return Gate() == Decision.Ready ? _checkout.AcknowledgePersistedTerminal(receipt.Terminal) :
                AtomicCheckoutClient.Notice.Ignored;
        }

        private Decision Pack(Handle operation, W.Frame frame, out Attempt request)
        {
            request = frame == null ? null : new Attempt(this, operation, frame);
            return request == null ? Decision.Refused : Decision.Ready;
        }
    }
}
