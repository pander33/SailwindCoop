namespace SailwindCoop.Sync
{
    internal static class AdminDeckGeometryPolicy
    {
        internal const float FloorLift=.035f;
        internal static bool NativePhysicsEnvelope(bool directParent,bool bodyMatches,bool capsule,bool boatTag,bool namedLayer,bool ignoredByController)
            => directParent&&bodyMatches&&capsule&&boatTag&&namedLayer&&ignoredByController;
        internal static bool TargetGrounded(byte hands,bool exactFrame,bool closeRenderedRoot,double captureAgeMs,bool upright)
            => exactFrame&&closeRenderedRoot&&upright&&captureAgeMs>=-150&&captureAgeMs<=1500&&
                StepSignal.Ground(hands)!=StepGround.None&&StepSignal.Ground(hands)!=StepGround.Wet&&
                !StepSignal.Swims(hands)&&!StepSignal.IsKnockedDown(hands);
        internal static bool NativeSupportedDeck(bool sampleAvailable,bool targetStanding,bool sameFloor,bool normalAligned,float planeDistance,float rise)
            => !sampleAvailable&&targetStanding&&sameFloor&&normalAligned&&Finite(planeDistance)&&planeDistance>=0f&&planeDistance<=.06f&&
                Finite(rise)&&rise>=-FloorLift;
        // A physically proved deck is not shore: allow genuinely dry low
        // freeboard. Require actual sampled water and a positive 10cm margin.
        internal static bool DryBySample(float floor,float wave)
            => Finite(floor)&&Finite(wave)&&floor>wave+.10f;
        // A rider already standing on a native deck is not a new landing
        // candidate. Preserve the measured native root clearance (which can
        // differ from a synthetic capsule-floor correction), but only with
        // an actual grounded controller and current exact walk support.
        internal static bool ExistingRiderSupport(bool grounded,bool exactFrame,bool walkFloor,float rootGap,float maximumGap,float upDot)
            => grounded&&exactFrame&&walkFloor&&Finite(rootGap)&&Finite(maximumGap)&&Finite(upDot)&&
                maximumGap>0f&&maximumGap<=4.5f&&rootGap>=-.05f&&rootGap<=maximumGap&&upDot>=.85f&&upDot<=1.001f;
        internal static bool PreservedRiderSupport(bool sameCollider,float localFloorDistanceSq,float clearanceChange,float normalDot)
            => sameCollider&&Finite(localFloorDistanceSq)&&localFloorDistanceSq>=0f&&localFloorDistanceSq<=.15f*.15f&&
                Finite(clearanceChange)&&System.Math.Abs(clearanceChange)<=.10f&&Finite(normalDot)&&normalDot>=.985f&&normalDot<=1.001f;
        private static bool Finite(float value)=>!float.IsNaN(value)&&!float.IsInfinity(value);
    }
}