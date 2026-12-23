using System;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.ModApi
{
    // One small ring for both producers of a mod handle. Contains only our own display text:
    // server/mod error strings can include player names, private keys/paths or rich text.
    internal sealed class ModDiagnosticHistory
    {
        internal const int Limit = 5;
        private readonly string[] _rows = new string[Limit];
        private int _next, _count;
        internal long Generation { get; private set; }
        internal string Last => _count == 0 ? "" : _rows[(_next + Limit - 1) % Limit];

        internal void Reset()
        {
            _next = _count = 0;
            Array.Clear(_rows, 0, Limit);
            ++Generation;
        }

        private void Add(string safeText)
        {
            _rows[_next] = safeText;
            _next = (_next + 1) % Limit;
            if (_count < Limit) ++_count;
        }

        internal void OversizedBinding() => Add("state payload exceeds " + ModStateBindingCore.MaxDataBytes + " bytes");
        internal void BindingResult(OperationReceiptStatus status, bool submitted)
        {
            if (!submitted) Add("state write was not sent");
            else if (status == OperationReceiptStatus.Conflict) Add("state revision conflict");
            else if (status == OperationReceiptStatus.Rejected) Add("state write refused by server");
            else Add("state write: no confirmed outcome");
        }

        internal void BuildFailed(long generation)
        {
            if (generation == Generation) Add("world operation could not be built");
        }

        internal void OperationTimedOut() => Add("world operation timed out; outcome unknown");

        internal void OperationReply(ModWorldOperationWire.Reply reply)
        {
            if (reply.Status == OperationReceiptStatus.Pending) return; // Normal progress, not a refusal.
            if (reply.Status == OperationReceiptStatus.UnknownOrArchived)
            {
                Add("world operation: no confirmed outcome");
                return;
            }
            if (reply.Status != OperationReceiptStatus.Conflict && reply.Status != OperationReceiptStatus.Rejected) return;
            string reason;
            switch (reply.Error) // Exact stable messages only. Never copy free text, even a shortened version.
            {
                case ModWorldOperationWire.KeyConflictError: reason = "request ID used for different terms"; break;
                case "Not enough money.": reason = "insufficient funds"; break;
                case "An item has changed.": reason = "item changed"; break;
                case "Mod state has changed.": reason = "mod state changed"; break;
                case "The player's area has changed.": reason = "player area changed"; break;
                case "The player is not responsible for this item.": reason = "no authority for the item"; break;
                case "The item is reserved by another operation.": reason = "item reserved"; break;
                case "Remove attached items first.": reason = "item has attachments"; break;
                case "The selected vessel is not available.": reason = "vessel unavailable"; break;
                case "This mod is not active in this world.": reason = "mod inactive"; break;
                case "No world rule is available for this operation.": reason = "world rule unavailable"; break;
                case "The world rule does not authorize these terms.": reason = "terms not permitted"; break;
                default: reason = reply.Status == OperationReceiptStatus.Conflict ? "operation conflict" : "operation declined"; break;
            }
            Add(reason + (reply.Durable ? " (recorded)" : " (no durable receipt)"));
        }

        internal void AppendTo(StringBuilder output)
        {
            if (_count == 0) return;
            output.Append("\n  Recent issues (newest first): ");
            for (int i = 0; i < _count; ++i)
            {
                if (i != 0) output.Append("; ");
                output.Append(_rows[(_next + Limit - 1 - i) % Limit]);
            }
        }
    }
}
