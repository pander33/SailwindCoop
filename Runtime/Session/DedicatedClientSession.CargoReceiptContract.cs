using System;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        // The store receives only display values. It owns scope, deep copying, the native
        // twelve slots plus one current scribe draft, and publication after the atomic write.
        internal bool TryProjectTradeReceipt(Guid requestId,
            Func<TradeReceipt[], TradeReceipt, TradeReceipt> project, out bool first)
        {
            bool ok = false;
            first = false;
            ProjectTradeReceiptCore(requestId, project, ref first, ref ok);
            return ok;
        }

        private partial void ProjectTradeReceiptCore(Guid requestId, Func<TradeReceipt[], TradeReceipt, TradeReceipt> project,
            ref bool first, ref bool ok);
    }
}
