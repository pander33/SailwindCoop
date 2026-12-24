namespace SailwindCoop.Sync
{
    // A grant can wait for an empty native hand, but not outlive a newer canonical custody cut.
    internal static class SwapLureGrantFence
    {
        internal static bool IsPrivateHandGrant(bool negotiated,bool snapshot,bool baseline,uint local,uint holder,uint author,uint authorRequestId,bool lure,bool sold)
            => negotiated&&snapshot&&baseline&&local!=0&&holder==local&&author==local&&authorRequestId==0&&lure&&sold;
        internal static bool WaitForNativeReady(bool playing,bool baselineReady,bool coordinatesReady) => !playing||!baselineReady||!coordinatesReady;
        internal static bool Retire(uint grantRevision,uint observedRevision,bool retired,bool holderKnown,uint holder,uint intendedHolder,bool stored)
            => retired || grantRevision==0 || observedRevision>grantRevision ||
               observedRevision==grantRevision && (stored || holderKnown&&holder!=intendedHolder);
    }
}
