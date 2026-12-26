using SailwindCoop.Net;

namespace SailwindCoop.ModApi
{
    internal static partial class ModApiRuntime
    {
        internal static bool HasNegotiatedKemyBelt()
        {
            lock (Sync) return Endpoints.TryGetNegotiated(KemyNavigationWire.ModId, out var entry) &&
                KemyNavigationWire.AllowsImport(new[] { entry });
        }
    }
}
