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
        public const double TwoPiD = 2.0 * Math.PI;
        public const float Deg2Rad = 0.0174532924f;
        public const double Deg2RadD = Math.PI / 180.0;
        public const float DefaultMaxSlewRadPerSec = 0.35f;

        internal static double RepeatPositiveD(double value, double length)
        {
            if (!(length > 0.0) || double.IsNaN(value) || double.IsInfinity(value)) return 0.0;
            double r = value - Math.Floor(value / length) * length;
            if (r < 0.0 || r >= length) r = 0.0;
            return r;
        }

        // x_local = x_real + origin, so k·x_local + phi_local = k·x_real + (phi_local + k·origin).
        // World-space phase is therefore origin-invariant across floating-origin shifts.
        internal static double ComputeWorldPhase(float sourcePhase, float wavelength,
            float windDirAngleDeg, float componentAngleDeg, float sourceOriginX, float sourceOriginZ)
        {
            if (!(wavelength > 1e-4f)) return RepeatPositiveD(sourcePhase, TwoPiD);
            double rad = ((double)windDirAngleDeg + componentAngleDeg) * Deg2RadD;
            double k = TwoPiD / wavelength;
            double kx = Math.Cos(rad) * k;
            double kz = Math.Sin(rad) * k;
            return RepeatPositiveD(sourcePhase + kx * sourceOriginX + kz * sourceOriginZ, TwoPiD);
        }

        internal static float ProjectWorldPhaseToLocal(double worldPhase, float wavelength,
            float windDirAngleDeg, float componentAngleDeg, float localOriginX, float localOriginZ)
        {
            if (!(wavelength > 1e-4f)) return (float)RepeatPositiveD(worldPhase, TwoPiD);
            double rad = ((double)windDirAngleDeg + componentAngleDeg) * Deg2RadD;
            double k = TwoPiD / wavelength;
            double kx = Math.Cos(rad) * k;
            double kz = Math.Sin(rad) * k;
            return (float)RepeatPositiveD(worldPhase - kx * localOriginX - kz * localOriginZ, TwoPiD);
        }

        internal static double ComputeGpuTemporalFrequency(float wavelength, float oceanGravity,
            float spectrumGravity, float octaveGravity)
        {
            if (!(wavelength > 1e-4f && oceanGravity > 0f && spectrumGravity > 0f && octaveGravity > 0f))
                return 0.0;
            double k = TwoPiD / wavelength;
            return k * Math.Sqrt(wavelength * ((double)oceanGravity * spectrumGravity) * octaveGravity / TwoPiD);
        }

        internal static double ComputeMergeContinuityWorldPhase(double prevWorldPhase,
            double gpuOmega, double prevWaveTime, double newWaveTime)
        {
            return RepeatPositiveD(prevWorldPhase + gpuOmega * (prevWaveTime - newWaveTime), TwoPiD);
        }

        internal static bool HasCompletePrewarmPhaseLayout(int received, int expected, bool missingBoundary)
            => !missingBoundary && expected > 0 && received == expected;

        // A single low-error frame (or one long hitch) is not evidence of convergence.
        internal static bool PrewarmConverged(ref float stableSec, float dt,
            float phaseErrorRad, float weightError, float clockErrorSec)
        {
            if (!(dt > 0f && dt <= float.MaxValue && Math.Abs(phaseErrorRad) < 0.01f &&
                  Math.Abs(weightError) < 0.002f && Math.Abs(clockErrorSec) < 0.05f))
                stableSec = 0f;
            else
                stableSec += Math.Min(0.1f, dt);
            return stableSec >= 0.75f;
        }

        internal static bool CanUseExtendedPrewarm(bool configured, bool supported, bool unifiedReplayInstalled) =>
            configured && supported && !unifiedReplayInstalled;

        internal static uint VisualLayoutFingerprint(float[] wavelengths, float[] angles, int count)
        {
            if (count <= 0 || wavelengths == null || angles == null ||
                wavelengths.Length < count || angles.Length < count) return 0u;
            uint h = unchecked((2166136261u ^ (uint)count) * 16777619u);
            for (int i = 0; i < count; i++)
            {
                float w = wavelengths[i], a = angles[i];
                if (!(w > 0f && w <= 100000f) || !(Math.Abs(a) <= 1440f)) return 0u;
                h = unchecked((h ^ (uint)(int)Math.Round(w * 10000d)) * 16777619u);
                h = unchecked((h ^ (uint)(int)Math.Round(a * 10000d)) * 16777619u);
            }
            return h == 0u ? 1u : h;
        }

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

        internal static void FindOriginStepDeltaFromWindPhases(
            float[] initialPhases,
            float[] remoteWindPhases,
            float[] wavelengths,
            float[] angleDegs,
            float windDirAngleDeg,
            float baseOffX,
            float baseOffZ,
            float step,
            out float deltaX,
            out float deltaZ)
        {
            deltaX = 0f;
            deltaZ = 0f;

            float zeroMaxErr = MeasureWindPhaseError(initialPhases, remoteWindPhases, wavelengths, angleDegs, windDirAngleDeg, baseOffX, baseOffZ);
            if (zeroMaxErr <= 0.05f) return;

            int bestSx = 0;
            int bestSz = 0;
            float bestMaxErr = zeroMaxErr;
            for (int sx = -3; sx <= 3; sx++)
            {
                for (int sz = -3; sz <= 3; sz++)
                {
                    if (sx == 0 && sz == 0) continue;
                    float err = MeasureWindPhaseError(
                        initialPhases, remoteWindPhases, wavelengths, angleDegs, windDirAngleDeg,
                        baseOffX + sx * step, baseOffZ + sz * step);
                    if (err < bestMaxErr)
                    {
                        bestMaxErr = err;
                        bestSx = sx;
                        bestSz = sz;
                    }
                }
            }

            if (bestMaxErr <= 0.1f && bestMaxErr < zeroMaxErr * 0.25f)
            {
                deltaX = bestSx * step;
                deltaZ = bestSz * step;
            }
        }

        // Native CPU buoyancy uses g=9.81, while Crest's render batches use
        // OceanRenderer.Gravity times the spectrum and octave multipliers.
        // A shared phase offset is only safe if their accumulated difference
        // over this translation is within the phase convergence tolerance.
        internal static bool TrySharedTimeFrequency(float wavelength, float oceanGravity,
            float spectrumGravity, float octaveGravity, double timeOffset, out float frequency)
        {
            frequency = 0f;
            if (!(wavelength > 0.0001f && wavelength <= 100000f && oceanGravity > 0f &&
                  spectrumGravity > 0f && octaveGravity > 0f && Math.Abs(timeOffset) <= 86400d))
                return false;
            float k = TwoPi / wavelength;
            float cpu = k * (float)Math.Sqrt(9.81f / k);
            float gpu = k * (float)Math.Sqrt(wavelength * (oceanGravity * spectrumGravity) * octaveGravity * (1f / TwoPi));
            if (!(cpu > 0f && cpu <= float.MaxValue && gpu > 0f && gpu <= float.MaxValue &&
                  Math.Abs((gpu - (double)cpu) * timeOffset) <= .005d))
                return false;
            frequency = cpu;
            return true;
        }

        internal static float ComputeTimeOriginAdjustedTargetPhase(float leaderPhase, float wavelength,
            float windDirAngleDeg, float componentAngleDeg, float deltaOriginX, float deltaOriginZ,
            float frequency, double timeOffset)
        {
            ComputeWaveVectorXZ(wavelength, windDirAngleDeg, componentAngleDeg, out float kx, out float kz);
            double phase = leaderPhase + (double)kx * deltaOriginX + (double)kz * deltaOriginZ + frequency * timeOffset;
            return (float)(phase - Math.Floor(phase / TwoPi) * TwoPi);
        }

        private static float MeasureWindPhaseError(
            float[] initialPhases,
            float[] remoteWindPhases,
            float[] wavelengths,
            float[] angleDegs,
            float windDirAngleDeg,
            float offX,
            float offZ)
        {
            float maxErr = 0f;
            for (int i = 0; i < initialPhases.Length; i++)
            {
                // Candidate offset is host minus initial origin. Predict the remote phase
                // from the initial sample using the inverse translation, initial minus host.
                float predicted = ComputeOriginAdjustedTargetPhase(
                    initialPhases[i], wavelengths[i], windDirAngleDeg, angleDegs[i], -offX, -offZ);
                float err = Math.Abs(ShortestPhaseError(remoteWindPhases[i], predicted));
                if (err > maxErr) maxErr = err;
                if (maxErr > 0.5f) return maxErr;
            }
            return maxErr;
        }

        public static float ShortestPhaseError(float targetRad, float currentRad)
        {
            float err = RepeatPositive(targetRad - currentRad + (float)Math.PI, TwoPi) - (float)Math.PI;
            return err;
        }

        // An ordinary snapshot has no spectrum frequency metadata. Use its
        // spatial basis only; never inject even a valid raw phase in one step
        // into a set which formerly used an atomic time projection.
        internal static bool SlewLegacySet(float[] local, float[] raw, float[] wavelengths, float[] angles,
            float direction, float dx, float dz, float dt, out bool settled)
        {
            settled = false;
            if (local == null || raw == null || local.Length == 0 || local.Length != raw.Length ||
                !(dt > 0f && dt <= float.MaxValue) ||
                !(Math.Abs(dx) <= 20000000f && Math.Abs(dz) <= 20000000f)) return false;

            bool shift = dx != 0f || dz != 0f;
            if (shift && (wavelengths == null || wavelengths.Length < raw.Length ||
                angles == null || angles.Length < raw.Length || !(Math.Abs(direction) <= 1440f))) return false;

            for (int i = 0; i < raw.Length; i++)
            {
                if (!(Math.Abs(raw[i]) <= 100000000f && Math.Abs(local[i]) <= 100000000f) ||
                    (shift && (!(wavelengths[i] > 0.0001f && wavelengths[i] <= 100000f) ||
                        !(Math.Abs(angles[i]) <= 1440f)))) return false;
            }
            float step = Math.Min(dt, .1f);
            float maxDelta = DefaultMaxSlewRadPerSec * step;
            settled = true;
            for (int i = 0; i < raw.Length; i++)
            {
                float dest = shift
                    ? ComputeTimeOriginAdjustedTargetPhase(raw[i], wavelengths[i], direction, angles[i], dx, dz, 0f, 0d)
                    : RepeatPositive(raw[i], TwoPi);
                if (Math.Abs(ShortestPhaseError(dest, local[i])) <= maxDelta) local[i] = dest;
                else
                {
                    local[i] = SlewPhase(local[i], dest, step);
                    settled = false;
                }
            }
            return true;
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
            out float maxAbsErrorRad) => SlewPhaseArray(localPhases, leaderPhases, leaderOffset, count,
                wavelengths, angleDegs, windDirAngleDeg, deltaOriginX, deltaOriginZ, dt, maxSlewRadPerSec,
                null, 0d, out maxAbsErrorRad);

        internal static int SlewPhaseArray(float[] localPhases, float[] leaderPhases, int leaderOffset, int count,
            float[] wavelengths, float[] angleDegs, float windDirAngleDeg, float deltaOriginX, float deltaOriginZ,
            float dt, float maxSlewRadPerSec, float[] frequencies, double timeOffset, out float maxAbsErrorRad)
        {
            maxAbsErrorRad = 0f;
            if (localPhases == null || leaderPhases == null || wavelengths == null || angleDegs == null || count <= 0)
                return 0;

            int usable = Math.Min(count, Math.Min(localPhases.Length, Math.Min(wavelengths.Length, angleDegs.Length)));
            if (leaderOffset < 0 || leaderOffset >= leaderPhases.Length) return 0;
            usable = Math.Min(usable, leaderPhases.Length - leaderOffset);

            if (frequencies != null && frequencies.Length < usable) return 0;
            for (int i = 0; i < usable; i++)
            {
                float target = frequencies == null
                    ? ComputeOriginAdjustedTargetPhase(leaderPhases[leaderOffset + i], wavelengths[i],
                        windDirAngleDeg, angleDegs[i], deltaOriginX, deltaOriginZ)
                    : ComputeTimeOriginAdjustedTargetPhase(leaderPhases[leaderOffset + i], wavelengths[i],
                        windDirAngleDeg, angleDegs[i], deltaOriginX, deltaOriginZ, frequencies[i], timeOffset);

                float current = localPhases[i];
                float absErr = Math.Abs(ShortestPhaseError(target, current));
                if (absErr > maxAbsErrorRad) maxAbsErrorRad = absErr;

                localPhases[i] = SlewPhase(current, target, dt, maxSlewRadPerSec);
            }
            return usable;
        }
    }
}
