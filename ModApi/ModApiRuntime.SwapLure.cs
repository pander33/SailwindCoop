using SailwindCoop.Net;

namespace SailwindCoop.ModApi
{
    internal static partial class ModApiRuntime
    {
        internal static bool IsSwapLureNegotiated()
        {
            lock(Sync) return Endpoints.TryGetNegotiated(SwapLureWire.ModId,out var entry)&&(entry.NegotiatedFlags&SwapLureWire.Flag)!=0;
        }
    }
}
