using SailwindCoop.Net;

namespace SailwindCoop.ModApi
{
    internal static partial class ModApiRuntime
    {
        internal static bool IsSealCrateNegotiated()
        {
            lock(Sync) return Endpoints.TryGetNegotiated(SealCrateWire.ModId,out var entry)&&(entry.NegotiatedFlags&SealCrateWire.Flag)!=0;
        }
    }
}
