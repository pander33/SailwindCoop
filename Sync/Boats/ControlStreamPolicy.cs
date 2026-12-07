namespace SailwindCoop.Sync
{
    /// <summary>
    /// Pure send policy for host boat control snapshots (<c>ControlStateMsg</c>):
    /// keeps control input/epoch updates immediate at full rate while damping gentle
    /// wave-driven hinge micro-oscillation and throttling distant/uncrewed boats.
    /// </summary>
    internal static class ControlStreamPolicy
    {
        internal const float ActiveRotEpsilonDeg = 0.25f;
        internal const float WakeRotEpsilonDeg = 0.90f;
        internal const float UncrewedWakeRotEpsilonDeg = 1.25f;
        internal const float UncrewedActiveRotEpsilonDeg = 0.50f;
        internal const float SustainStepDeg = 0.20f;
        internal const float ControlTailSec = 1.25f;
        internal const float NearbyUncrewedIntervalSec = 0.25f;
        internal const float ActiveCrewRadius = 250f;

        internal static bool EvaluatePeriodic(
            bool hasSentState,
            bool inputsOrEpochsChanged,
            bool inControlTail,
            bool isCrewed,
            bool anyPlayerNear,
            float maxDeltaFromSentDeg,
            float maxStepDeg,
            float timeSinceLastHingeEvalSec,
            ref bool hingesMoving,
            out bool deferHingeOnlyEval)
        {
            deferHingeOnlyEval = false;

            if (!hasSentState || inputsOrEpochsChanged)
            {
                hingesMoving = true;
                return true;
            }

            if (inControlTail)
            {
                if (maxDeltaFromSentDeg > ActiveRotEpsilonDeg)
                {
                    hingesMoving = true;
                    return true;
                }
                if (hingesMoving && maxStepDeg >= SustainStepDeg)
                {
                    deferHingeOnlyEval = true;
                    return false;
                }
                hingesMoving = false;
                return false;
            }

            if (!isCrewed && !anyPlayerNear)
            {
                hingesMoving = false;
                return false;
            }

            if (!isCrewed)
            {
                if (timeSinceLastHingeEvalSec < NearbyUncrewedIntervalSec)
                {
                    deferHingeOnlyEval = true;
                    return false;
                }

                if (hingesMoving)
                {
                    if (maxDeltaFromSentDeg > UncrewedActiveRotEpsilonDeg)
                        return true;
                    hingesMoving = false;
                    return false;
                }

                if (maxDeltaFromSentDeg > UncrewedWakeRotEpsilonDeg)
                {
                    hingesMoving = true;
                    return true;
                }

                return false;
            }

            if (hingesMoving)
            {
                if (maxDeltaFromSentDeg > ActiveRotEpsilonDeg)
                    return true;
                if (maxStepDeg >= SustainStepDeg)
                {
                    deferHingeOnlyEval = true;
                    return false;
                }
                hingesMoving = false;
                return false;
            }

            if (maxDeltaFromSentDeg > WakeRotEpsilonDeg)
            {
                hingesMoving = true;
                return true;
            }

            return false;
        }
    }
}
