using System;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Origin-invariant Gerstner wave phase math verified against Crest.ShapeGerstnerBatched.SetOrigin
    /// and FloatingOriginManager.RealPosToShiftingPos (x_local = x_real + outCurrentOffset).
    /// Pure C# (no Crest or Unity scene dependencies) for direct RuntimeSmoke verification.
    /// </summary>
    public static class CrestPhaseMath
    {
        public const float TwoPi = 6.2831853f;
        public const float Deg2Rad = 0.0174532924f;
        public const float DefaultMaxSlewRadPerSec = 0.35f;

        public static float RepeatPositive(float value, float length)
        {
            if (length <= 0f) return 0f;
            float r = value - (float)Math.Floor(value / length) * length;
            if (r < 0f || r >= length) r = 0f;
            return r;
        }

        public static void ComputeWaveVectorXZ(
            float wavelength,
            float windDirAngleDeg,
            float componentAngleDeg,
            out float kx,
            out float kz)
        {
            if (wavelength <= 1e-4f)
            {
                kx = 0f;
                kz = 0f;
                return;
            }
            float rad = (windDirAngleDeg + componentAngleDeg) * Deg2Rad;
            float k = TwoPi / wavelength;
            kx = (float)Math.Cos(rad) * k;
            kz = (float)Math.Sin(rad) * k;
        }

        public static float ComputeOriginAdjustedTargetPhase(
            float leaderPhase,
            float wavelength,
            float windDirAngleDeg,
            float componentAngleDeg,
            float deltaOriginX,
            float deltaOriginZ)
        {
            ComputeWaveVectorXZ(wavelength, windDirAngleDeg, componentAngleDeg, out float kx, out float kz);
            return RepeatPositive(leaderPhase + kx * deltaOriginX + kz * deltaOriginZ, TwoPi);
        }

        public static float ShortestPhaseError(float targetRad, float currentRad)
        {
            float err = RepeatPositive(targetRad - currentRad + (float)Math.PI, TwoPi) - (float)Math.PI;
            return err;
        }

        public static float SlewPhase(
            float currentRad,
            float targetRad,
            float dt,
            float maxSlewRadPerSec = DefaultMaxSlewRadPerSec)
        {
            if (dt <= 0f || maxSlewRadPerSec <= 0f) return RepeatPositive(currentRad, TwoPi);
            float maxStep = maxSlewRadPerSec * dt;
            float err = ShortestPhaseError(targetRad, currentRad);
            float step = err > maxStep ? maxStep : (err < -maxStep ? -maxStep : err);
            return RepeatPositive(currentRad + step, TwoPi);
        }

        public static int SlewPhaseArray(
            float[] localPhases,
            float[] leaderPhases,
            int leaderOffset,
            int count,
            float[] wavelengths,
            float[] angleDegs,
            float windDirAngleDeg,
            float deltaOriginX,
            float deltaOriginZ,
            float dt,
            float maxSlewRadPerSec,
            out float maxAbsErrorRad)
        {
            maxAbsErrorRad = 0f;
            if (localPhases == null || leaderPhases == null || wavelengths == null || angleDegs == null || count <= 0)
                return 0;

            int usable = Math.Min(count, Math.Min(localPhases.Length, Math.Min(wavelengths.Length, angleDegs.Length)));
            if (leaderOffset < 0 || leaderOffset >= leaderPhases.Length) return 0;
            usable = Math.Min(usable, leaderPhases.Length - leaderOffset);

            for (int i = 0; i < usable; i++)
            {
                float target = ComputeOriginAdjustedTargetPhase(
                    leaderPhases[leaderOffset + i],
                    wavelengths[i],
                    windDirAngleDeg,
                    angleDegs[i],
                    deltaOriginX,
                    deltaOriginZ);

                float current = localPhases[i];
                float absErr = Math.Abs(ShortestPhaseError(target, current));
                if (absErr > maxAbsErrorRad) maxAbsErrorRad = absErr;

                localPhases[i] = SlewPhase(current, target, dt, maxSlewRadPerSec);
            }
            return usable;
        }
    }
}
