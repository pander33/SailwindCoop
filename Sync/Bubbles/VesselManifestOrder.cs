using System;

namespace SailwindCoop.Sync
{
    // Layout epochs order one persistent vessel, not every occupant of its reusable slot.
    // Use the same unsigned wrap order as BoatGenerationBook.
    internal static class VesselManifestOrder
    {
        internal static bool IsPast(Guid vessel, uint generation, Guid observedVessel, uint observedGeneration) =>
            vessel != Guid.Empty && vessel == observedVessel &&
            unchecked((int)(Math.Max(1u, generation) - Math.Max(1u, observedGeneration))) < 0;

        internal static bool ExactLease(Guid vessel, uint generation, Guid grantedVessel, uint grantedGeneration) =>
            vessel != Guid.Empty && vessel == grantedVessel && Math.Max(1u, generation) == grantedGeneration;
    }
}