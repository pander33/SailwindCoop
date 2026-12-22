#if EMBEDDED_HOST_PREVIEW
using System;

namespace SailwindCoop.Net
{
    internal static class PreviewRelayReadBatch
    {
        // Every returned record must go back to Steam exactly once, even when a delivery stops the
        // session or throws. Dispatch releases the record. A record that is not wanted is dispatched
        // without delivery.
        internal static void Drain(int count, Func<int, bool> wanted, Action<int, bool> dispatch)
        {
            bool deliver = true;
            for (int i = 0; i < count; ++i)
            {
                bool mine = false;
                try { mine = deliver && wanted(i); }
                catch (Exception) { deliver = false; }
                try { dispatch(i, mine); }
                catch (Exception) { deliver = false; }
            }
        }
    }
}
#endif
