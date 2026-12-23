using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.ModApi
{
    internal static partial class ModApiRuntime
    {
        // Marked a Classic P2P item fixture provider. Reserved: a mod cannot set it for another meaning.
        private const uint RetiredFixtureRegistration = 0x100u;

        // Keep inbound data bounded even while startup defers callbacks. State, session and
        // transaction notifications do not consume the lossy packet/stream budget.
        private static readonly InboundDataCallbackBudget DataCallbackBudget =
            new InboundDataCallbackBudget(512, 4 * ModStreamInspector.MaxStreamTotalBytes);
        private const int MaxInboundStreamCount = 16;
        private const int MaxInboundStreamBytes = 8 * ModStreamInspector.MaxStreamTotalBytes;

        // Sum declared sizes, not MemoryStream.Length. The dictionary itself is bounded,
        // so completion, timeout, cancellation and detach automatically return their budget.
        private static bool CanOpenStreamLocked(uint sender, uint bytes, Dictionary<ulong, InboundStreamBuffer> streams)
        {
            if (streams.Count >= MaxInboundStreamCount) return false;
            long total = bytes;
            int bySender = 0;
            foreach (var active in streams.Values)
            {
                total += active.TotalBytes;
                if (active.SenderNetId == sender && ++bySender >= ModApiRouter.MaxInboundStreamsPerPeer)
                    return false;
            }
            return total <= MaxInboundStreamBytes;
        }

        private static void DropStreamLocked(Dictionary<ulong, InboundStreamBuffer> streams, ulong key)
        {
            if (streams.TryGetValue(key, out InboundStreamBuffer record))
            {
                streams.Remove(key);
                record.Buffer?.Dispose();
            }
        }

        private static void PruneStreamsLocked(float now)
        {
            List<ulong> dead = null;
            foreach (var entry in InboundStreams)
            {
                if (now - entry.Value.LastActivityRealtime <= ModApiRouter.StreamIdleTimeoutMs / 1000f) continue;
                if (dead == null) dead = new List<ulong>();
                dead.Add(entry.Key);
            }
            if (dead != null)
                for (int i = 0; i < dead.Count; i++) DropStreamLocked(InboundStreams, dead[i]);
        }
    }
}
