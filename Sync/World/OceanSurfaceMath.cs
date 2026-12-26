using System;

namespace SailwindCoop.Sync
{
    public struct PrecomputedGerstnerWave
    {
        public float Kx;
        public float Kz;
        public float PhaseAtT;
        public float Amp;
        public float ChopAmp;
        public float Omega;
        public float Wavelength;
        public float BatchWavelength;
    }

    /// <summary>
    /// Pure, zero-Unity math matching Sailwind's Crest GPU ocean shader and QueryDisplacements.compute.
    /// Compiled into both SailwindCoop and RuntimeSmoke for deterministic offline verification.
    /// </summary>
    public static class OceanSurfaceMath
    {
        public const float DefaultLodAlphaBlackPointFade = 0.05f;
        public const float DefaultLodAlphaWhitePointFade = 0.90f;
        public const float DefaultAttenuationInShallows = 0.66f;

        /// <summary>
        /// Exact LOD 4 -> LOD 5 blend factor used by disassembled QueryDisplacements.compute:
        /// lodFloat = log2(max(chebyshev / scale, 1)), alpha = saturate((lodFloat - (lodCount - 2 + 0.15)) / 0.70),
        /// scaled by the empty-LOD-5 factor (1 - val) or (1 - val^2) when ScaleCouldDecrease is true.
        /// </summary>
        public static float ComputePhysicsLod5Alpha(
            float chebyshevDist,
            float scale,
            int lodCount,
            float viewerAltitudeLevelAlpha,
            bool scaleCouldDecrease)
        {
            float t = PhysicsLod5Blend(chebyshevDist, scale, lodCount);
            return t * MissingLongWaveFraction(viewerAltitudeLevelAlpha, scaleCouldDecrease);
        }

        internal static float PhysicsLod5Blend(float chebyshevDist, float scale, int lodCount)
        {
            if (scale <= 0.001f || lodCount < 2 || chebyshevDist <= scale) return 0f;
            float lodFloat = (float)(Math.Log(chebyshevDist / scale) / Math.Log(2.0));
            return Clamp01((lodFloat - (lodCount - 2 + 0.15f)) / 0.70f);
        }

        internal static float MissingLongWaveFraction(float viewerAltitudeLevelAlpha, bool scaleCouldDecrease)
        {
            float val = Clamp01(viewerAltitudeLevelAlpha);
            float lod5Presence = scaleCouldDecrease ? val * val : val;
            return 1f - lod5Presence;
        }

        /// <summary>
        /// Exact linear LOD 4 -> LOD 5 blend factor used by Crest's Ocean.shader vertex stage
        /// (268.8m..499.2m when Scale=16, lodCount=6, lodRes=512, geoDown=2).
        /// </summary>
        public static float ComputeVisualLod5Alpha(
            float chebyshevDist,
            float lod4Scale,
            float viewerAltitudeLevelAlpha,
            bool scaleCouldDecrease,
            float blackPointFade = DefaultLodAlphaBlackPointFade,
            float whitePointFade = DefaultLodAlphaWhitePointFade)
        {
            if (lod4Scale <= 0.001f || chebyshevDist <= 0f || whitePointFade <= 0.0001f) return 0f;
            float norm = chebyshevDist / lod4Scale;
            float t = Clamp01((norm - 1f - blackPointFade) / whitePointFade);
            if (t <= 0f) return 0f;
            return t * MissingLongWaveFraction(viewerAltitudeLevelAlpha, scaleCouldDecrease);
        }

        /// <summary>
        /// Matches QueryDisplacements.compute minLod calculation for a given boat ObjectWidth.
        /// </summary>
        public static int ComputeMinLodForSpatialLength(
            float minSpatialLength,
            float lod0TexelWidth,
            float minTexelsPerWave,
            int lodCount)
        {
            if (lodCount <= 1 || lod0TexelWidth <= 0.0001f || minTexelsPerWave <= 0.0001f) return 0;
            float minGridSize = minSpatialLength / (2f * minTexelsPerWave);
            float ratio = minGridSize / lod0TexelWidth;
            if (ratio <= 1f) return 0;
            int minLod = (int)Math.Floor(Math.Log(ratio) / Math.Log(2.0));
            if (minLod < 0) return 0;
            if (minLod >= lodCount) return lodCount - 1;
            return minLod;
        }

        /// <summary>
        /// Crest shallow-water wave amplitude attenuation matching LodDataMgrAnimWaves / ShapeGerstner.
        /// </summary>
        public static float ComputeShallowAttenuation(float waterDepth, float wavelength, float attenuationInShallows)
        {
            if (attenuationInShallows <= 0f || wavelength <= 0.001f) return 1f;
            if (waterDepth <= 0f) return Clamp01(1f - attenuationInShallows);
            float halfWl = 0.5f * wavelength;
            if (waterDepth >= halfWl) return 1f;
            float shallowFactor = 1f - (waterDepth / halfWl);
            return Clamp01(1f - attenuationInShallows * shallowFactor);
        }

        /// <summary>
        /// Gerstner Batch Global reads _TwoPiOverWavelengths[_NumWaveVecs >> 1].x
        /// once for all amplitudes and chop in the packed batch.
        /// </summary>
        internal static void FinishBatch(PrecomputedGerstnerWave[] waves, int start, int end)
        {
            if (start >= end) return;
            int vectors = (end - start + 3) / 4;
            float wl = waves[start + (vectors / 2) * 4].Wavelength;
            for (int i = start; i < end; i++) waves[i].BatchWavelength = wl;
        }

        /// <summary>
        /// Invert full horizontal chop in four fixed-point steps. Optional band weights
        /// select the missing contribution after finding the undisplaced position.
        /// </summary>
        public static void EvaluateGerstner(
            PrecomputedGerstnerWave[] waves,
            int waveCount,
            float queryX,
            float queryZ,
            float minWavelength,
            bool hasWaterDepth,
            float waterDepth,
            float attenuationInShallows,
            out float dispX,
            out float dispY,
            out float dispZ,
            out float velX,
            out float velY,
            out float velZ,
            float lod5MinWavelength = 0f,
            float shortWeight = 1f,
            float longWeight = 1f)
        {
            dispX = dispY = dispZ = 0f;
            velX = velY = velZ = 0f;
            if (waves == null || waveCount <= 0) return;

            float ux = queryX;
            float uz = queryZ;
            for (int iter = 0; iter < 4; iter++)
            {
                float dx = 0f, dz = 0f;
                for (int i = 0; i < waveCount; i++)
                {
                    ref readonly var w = ref waves[i];
                    if (w.Wavelength < minWavelength) continue;
                    float atten = hasWaterDepth
                        ? ComputeShallowAttenuation(waterDepth, w.BatchWavelength > 0f ? w.BatchWavelength : w.Wavelength, attenuationInShallows)
                        : 1f;
                    float chop = w.ChopAmp * atten;
                    if (chop == 0f) continue;
                    float theta = w.Kx * ux + w.Kz * uz + w.PhaseAtT;
                    float sinT = (float)Math.Sin(theta);
                    // Horizontal displacement opposes wave travel direction by -sin(theta) * dir * chop
                    float kInv = w.Wavelength * (1f / (2f * (float)Math.PI));
                    float dirX = w.Kx * kInv;
                    float dirZ = w.Kz * kInv;
                    dx -= dirX * chop * sinT;
                    dz -= dirZ * chop * sinT;
                }
                ux -= (ux + dx) - queryX;
                uz -= (uz + dz) - queryZ;
            }

            float kInvFactor = 1f / (2f * (float)Math.PI);
            for (int i = 0; i < waveCount; i++)
            {
                ref readonly var w = ref waves[i];
                if (w.Wavelength < minWavelength) continue;
                float atten = hasWaterDepth
                    ? ComputeShallowAttenuation(waterDepth, w.BatchWavelength > 0f ? w.BatchWavelength : w.Wavelength, attenuationInShallows)
                    : 1f;
                atten *= w.Wavelength < lod5MinWavelength ? shortWeight : longWeight;
                float amp = w.Amp * atten;
                float chop = w.ChopAmp * atten;
                float theta = w.Kx * ux + w.Kz * uz + w.PhaseAtT;
                float cosT = (float)Math.Cos(theta);
                float sinT = (float)Math.Sin(theta);
                float kInv = w.Wavelength * kInvFactor;
                float dirX = w.Kx * kInv;
                float dirZ = w.Kz * kInv;

                dispX -= dirX * chop * sinT;
                dispY += amp * cosT;
                dispZ -= dirZ * chop * sinT;

                // Time derivatives of displacement (d/dt of phase = +omega):
                // d(-dir * chop * sin(theta))/dt = -dir * chop * omega * cos(theta)
                // d(amp * cos(theta))/dt = -amp * omega * sin(theta)
                float chopOmega = chop * w.Omega;
                velX -= dirX * chopOmega * cosT;
                velY -= amp * w.Omega * sinT;
                velZ -= dirZ * chopOmega * cosT;
            }
        }

        private static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);
    }
}
