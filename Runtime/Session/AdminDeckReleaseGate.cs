using System;

namespace SailwindCoop.Runtime
{
    // One failed native restoration must not prevent release of the remaining
    // exact captured components. False means no new pose epoch may be adopted.
    internal static class AdminDeckReleaseGate
    {
        internal static bool CanReturnSource(bool moved,bool positiveAttempted,bool rejected,bool committed) => moved&&!committed&&(!positiveAttempted||rejected);
        internal static bool RefusalComplete(bool moved,bool restored,bool rejected) => rejected&&(!moved||restored);
        internal static bool CanSettle(bool exactLink,bool exactWorld,bool playReady,bool nativeUnlocked,bool exactBody,bool dryRequired,bool dry)
            => exactLink&&exactWorld&&playReady&&nativeUnlocked&&exactBody&&(!dryRequired||dry);
        internal static float RefusalResultDeadline(float now,float prior,bool remote)=>Math.Max(prior,now+(remote?8f:5f));
        internal static bool RawShoreSource(bool nativeGrounded,bool sameFloor,bool rawClear,bool correctedClear,float correctionSqr,float correctedDriftSqr)
            => nativeGrounded&&sameFloor&&rawClear&&correctedClear&&correctionSqr>=0f&&correctionSqr<=.45f*.45f&&
                correctedDriftSqr>=0f&&correctedDriftSqr<=.15f*.15f;
        internal static bool ExactSource(float correctionSquared,bool sameFloor) => sameFloor&&correctionSquared>=0f&&correctionSquared<=.15f*.15f;
        internal static bool TryAll(params Action[] releases)
        {
            bool restored=true;
            foreach(var release in releases)
                try{release?.Invoke();}catch{restored=false;}
            return restored;
        }
    }
}
