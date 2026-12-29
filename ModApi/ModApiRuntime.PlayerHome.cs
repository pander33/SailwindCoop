using SailwindCoop.Net;

namespace SailwindCoop.ModApi
{
    internal static partial class ModApiRuntime
    {
        internal static bool HasPlayerHomeDeeds()
        {
            lock (Sync) return Endpoints.TryGetNegotiated(PlayerHomeDeed.Mod, out var entry) &&
                (entry.NegotiatedFlags & PlayerHomeDeed.Flag) != 0;
        }
    }
}
