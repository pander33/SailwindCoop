using System;
using System.Collections.Generic;
using Crest;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// CPU Gerstner evaluator with reusable wave buffers, lazy per-island depth
    /// readback and per-boat wave samples for distant visual alignment.
    /// </summary>
    internal static class OceanSurfaceEvaluator
    {
        private const int MaxPrecomputedWaves = 512;
        private const int DepthGridSize = 64;

        private static OceanRenderer _fadeOcean;
        private static float _blackPoint, _whitePoint;
        private static Runtime.CoopLog.Repeat _readbackError;

        private static readonly PrecomputedGerstnerWave[] _waves = new PrecomputedGerstnerWave[MaxPrecomputedWaves];
        private static int _waveCount;
        private static float _precomputedFixedTime = -1f;
        private static int _precomputedFrame = -1;
        private static int _precomputedWaveVersion = -1;
        private static OceanRenderer _precomputedOcean;

        private static readonly Dictionary<ushort, float> _lastSimWaveY = new Dictionary<ushort, float>();

        // Lazy static depth-cache grids per island (all 37 OceanDepthCache in level24 are OnStart).
        private sealed class DepthGrid
        {
            public OceanDepthCache Cache;
            public RenderTexture Pending;
            public float RetryAfter;
            public bool Ready;
            public float[] Samples; // DepthGridSize * DepthGridSize (seaLevel - terrainY)
            public int Width;
            public int Height;

            public void Complete(AsyncGPUReadbackRequest req)
            {
                try
                {
                    if (req.hasError) return;
                    var data = req.GetData<float>();
                    if (!data.IsCreated || data.Length != DepthGridSize * DepthGridSize) return;
                    var samples = new float[data.Length];
                    data.CopyTo(samples);
                    Samples = samples;
                    Width = Height = DepthGridSize;
                    Ready = true;
                }
                catch { /* Retry after a failed or invalidated readback. */ }
                finally
                {
                    if (!Ready) RetryAfter = Time.unscaledTime + 2f;
                    ReleasePending();
                }
            }

            public void ReleasePending()
            {
                var tmp = Pending;
                Pending = null;
                if (tmp != null) RenderTexture.ReleaseTemporary(tmp);
            }
        }

        private static readonly List<DepthGrid> _depthGrids = new List<DepthGrid>();
        private static OceanRenderer _depthScanOcean;
        private static bool _depthScanned;

        internal static void Clear()
        {
            _lastSimWaveY.Clear();
            _depthGrids.Clear();
            _depthScanned = false;
            _depthScanOcean = null;
            _waveCount = 0;
            _precomputedFixedTime = -1f;
            _precomputedFrame = -1;
            _precomputedWaveVersion = -1;
            _precomputedOcean = null;
            _fadeOcean = null;
        }

        internal static void SetLastSimWaveY(ushort boatIndex, float waveY)
        {
            if (boatIndex == 0 || boatIndex == BoatLocator.NoBoat) return;
            if (float.IsNaN(waveY) || float.IsInfinity(waveY)) return;
            _lastSimWaveY[boatIndex] = waveY;
        }

        internal static float GetLastSimWaveY(ushort boatIndex) =>
            boatIndex != 0 && _lastSimWaveY.TryGetValue(boatIndex, out float y) ? y : 0f;

        internal static float ComputeVisualLod5Alpha(OceanRenderer ocean, Vector3 worldPos)
        {
            if (ocean == null || ocean.Viewpoint == null) return 0f;
            int lodCount = ocean.CurrentLodCount;
            if (lodCount < 2) return 0f;
            Vector3 vp = ocean.Viewpoint.position;
            float chebyshev = Mathf.Max(Mathf.Abs(worldPos.x - vp.x), Mathf.Abs(worldPos.z - vp.z));
            float lod4Scale = ocean.CalcLodScale(lodCount - 2);
            if (_fadeOcean != ocean)
            {
                _fadeOcean = ocean;
                _blackPoint = OceanSurfaceMath.DefaultLodAlphaBlackPointFade;
                _whitePoint = OceanSurfaceMath.DefaultLodAlphaWhitePointFade;
                try
                {
                    var black = AccessTools.FieldRefAccess<OceanRenderer, float>("_lodAlphaBlackPointFade");
                    var white = AccessTools.FieldRefAccess<OceanRenderer, float>("_lodAlphaBlackPointWhitePointFade");
                    _blackPoint = black(ocean);
                    _whitePoint = white(ocean);
                }
                catch (Exception ex) { Plugin.Logger?.LogWarning("[Crest] Using default LOD fade: " + ex.Message); }
            }
            return OceanSurfaceMath.ComputeVisualLod5Alpha(
                chebyshev,
                lod4Scale,
                ocean.ViewerAltitudeLevelAlpha,
                ocean.ScaleCouldDecrease,
                _blackPoint,
                _whitePoint);
        }

        internal static float ComputeVisualYOffset(Vector3 worldPos, float simWaveY, bool isLocalBoat)
        {
            if (isLocalBoat || Mathf.Abs(simWaveY) < 1e-4f) return 0f;
            var ocean = OceanRenderer.Instance;
            if (ocean == null || ocean.Viewpoint == null) return 0f;
            float alpha = ComputeVisualLod5Alpha(ocean, worldPos);
            if (alpha <= 1e-4f) return 0f;
            return -alpha * simWaveY;
        }

        internal static bool EnsurePrecomputed(OceanRenderer ocean, CrestWaterSync waterSync)
        {
            if (ocean == null || ocean._lodTransform == null || ocean.CurrentLodCount < 2) return false;
            int waveVersion = CrestWaterSync.AppliedWaveVersion;
            if (_precomputedOcean == ocean &&
                _precomputedFrame == Time.frameCount &&
                _precomputedWaveVersion == waveVersion &&
                Mathf.Approximately(_precomputedFixedTime, Time.fixedTime))
                return _waveCount > 0;

            _precomputedOcean = ocean;
            _precomputedFrame = Time.frameCount;
            _precomputedWaveVersion = waveVersion;
            _precomputedFixedTime = Time.fixedTime;
            _waveCount = 0;

            ShapeGerstnerBatched[] sets = waterSync != null ? waterSync.TryGetWaveSets() : null;
            if (sets == null || sets.Length == 0) return false;

            float oceanGravity = ocean.Gravity;
            float currentTime = CrestWaterSync.ResolveWaveEvaluationTime(ocean);
            float firstBand = ocean._lodTransform.MaxWavelength(0) * 0.5f;
            if (!(firstBand > 0f)) return false;
            const float TwoPi = 2f * Mathf.PI;

            for (int s = 0; s < sets.Length; s++)
            {
                ShapeGerstnerBatched set = sets[s];
                if (set == null || !set.isActiveAndEnabled || set._weight <= 1e-4f) continue;
                OceanWaveSpectrum spectrum = set._spectrum;
                float[] wls = set._wavelengths;
                float[] amps = set._amplitudes;
                float[] angles = set._angleDegs;
                float[] phases = set._phases;
                if (spectrum == null || wls == null || amps == null || angles == null || phases == null) continue;

                int n = Math.Min(Math.Min(wls.Length, amps.Length), Math.Min(angles.Length, phases.Length));
                int cpo = Math.Max(1, set._componentsPerOctave);
                float windAngle = set._windDirectionAngle;
                float baseGravity = oceanGravity * spectrum._gravityScale;
                float[] gravScales = spectrum._gravityScales;
                float[] chopScales = spectrum._chopScales;
                float baseChop = spectrum._chop;
                int batchStart = _waveCount;
                float band = firstBand;

                for (int i = 0; i < n && _waveCount < MaxPrecomputedWaves; i++)
                {
                    float amp = amps[i];
                    float wl = wls[i];
                    if (!(amp >= 0.001f && wl >= firstBand && wl < firstBand * 32768f)) continue;
                    // ShapeGerstnerBatched submits 15 wavelength octaves per set,
                    // packing up to eight float4s after removing inactive components.
                    if (wl >= 2f * band)
                    {
                        OceanSurfaceMath.FinishBatch(_waves, batchStart, _waveCount);
                        batchStart = _waveCount;
                        do { band *= 2f; } while (wl >= 2f * band);
                    }
                    if (_waveCount - batchStart >= 32) continue;

                    int oct = i / cpo;
                    float gScale = (gravScales != null && oct < gravScales.Length) ? gravScales[oct] : 1f;
                    float cScale = (chopScales != null && oct < chopScales.Length) ? chopScales[oct] : 1f;
                    float gEff = baseGravity * gScale;
                    if (gEff < 0f) continue;

                    float k = TwoPi / wl;
                    float omega = k * Mathf.Sqrt(wl * baseGravity * gScale * (1f / TwoPi));
                    float rad = (windAngle + angles[i]) * Mathf.Deg2Rad;
                    float dirX = Mathf.Cos(rad);
                    float dirZ = Mathf.Sin(rad);

                    _waves[_waveCount++] = new PrecomputedGerstnerWave
                    {
                        Kx = k * dirX,
                        Kz = k * dirZ,
                        PhaseAtT = Mathf.Repeat(phases[i] + omega * currentTime, TwoPi),
                        Amp = amp,
                        ChopAmp = amp * baseChop * cScale,
                        Omega = omega,
                        Wavelength = wl,
                    };
                }
                OceanSurfaceMath.FinishBatch(_waves, batchStart, _waveCount);
            }
            return _waveCount > 0;
        }

        internal static void SampleMissingWaves(
            OceanRenderer ocean,
            Vector3 queryWorldPos,
            float minSpatialLength,
            float blend,
            out Vector3 disp,
            out Vector3 vel)
        {
            disp = Vector3.zero;
            vel = Vector3.zero;
            if (ocean == null || _waveCount <= 0) return;

            // LodTransform.UpdateTransforms spans four times the renderer's LOD scale.
            float lod0TexelWidth = 4f * ocean.CalcGridSize(0);
            int minLod = OceanSurfaceMath.ComputeMinLodForSpatialLength(
                minSpatialLength, lod0TexelWidth, ocean.MinTexelsPerWave, ocean.CurrentLodCount);
            float minWavelength = ocean._lodTransform.MaxWavelength(minLod) * 0.5f;
            float lod5Min = ocean._lodTransform.MaxWavelength(ocean.CurrentLodCount - 1) * 0.5f;
            float longWeight = blend * OceanSurfaceMath.MissingLongWaveFraction(
                ocean.ViewerAltitudeLevelAlpha, ocean.ScaleCouldDecrease);

            float attenInShallows = ocean._simSettingsAnimatedWaves != null
                ? ocean._simSettingsAnimatedWaves.AttenuationInShallows
                : OceanSurfaceMath.DefaultAttenuationInShallows;
            bool hasDepth = TrySampleWaterDepth(ocean, queryWorldPos, out float waterDepth);

            OceanSurfaceMath.EvaluateGerstner(
                _waves,
                _waveCount,
                queryWorldPos.x,
                queryWorldPos.z,
                minWavelength,
                hasDepth,
                waterDepth,
                attenInShallows,
                out float dx, out float dy, out float dz,
                out float vx, out float vy, out float vz, lod5Min, blend, longWeight);

            disp = new Vector3(dx, dy, dz);
            vel = new Vector3(vx, vy, vz);
        }

        private static bool TrySampleWaterDepth(OceanRenderer ocean, Vector3 worldPos, out float depth)
        {
            depth = 1000f;
            if (!_depthScanned || _depthScanOcean != ocean)
            {
                _depthGrids.Clear();
                _depthScanOcean = ocean;
                _depthScanned = true;
                try
                {
                    var caches = UnityEngine.Object.FindObjectsOfType<OceanDepthCache>();
                    for (int i = 0; i < caches.Length; i++)
                    {
                        if (caches[i] != null)
                            _depthGrids.Add(new DepthGrid { Cache = caches[i] });
                    }
                }
                catch { }
            }

            bool found = false;
            float minDepth = float.MaxValue;
            for (int i = 0; i < _depthGrids.Count; i++)
            {
                DepthGrid grid = _depthGrids[i];
                OceanDepthCache cache = grid.Cache;
                if (cache == null || !cache.isActiveAndEnabled) continue;

                Transform t = cache.transform;
                Vector3 scale = t.lossyScale;
                if (scale.x <= 1f || scale.z <= 1f) continue;

                // Convert query XZ into the depth cache's local UV [0..1]
                Vector3 local = t.InverseTransformPoint(worldPos);
                float u = local.x + 0.5f;
                float v = local.z + 0.5f;
                if (u < 0f || u > 1f || v < 0f || v > 1f) continue;

                if (!grid.Ready)
                {
                    if (grid.Pending == null && Time.unscaledTime >= grid.RetryAfter)
                        StartDepthReadback(grid, cache);
                    continue;
                }

                float d = BilinearSample(grid, u, v);
                if (d < minDepth)
                {
                    minDepth = d;
                    found = true;
                }
            }

            if (found)
            {
                depth = minDepth;
                return true;
            }
            return false;
        }

        private static void StartDepthReadback(DepthGrid grid, OceanDepthCache cache)
        {
            grid.RetryAfter = Time.unscaledTime + 2f;
            bool submitted = false;
            try
            {
                Texture src = cache.Type == OceanDepthCache.OceanDepthCacheType.Baked
                    ? (Texture)cache.SavedCache
                    : cache.CacheTexture;
                if (src == null) return;

                if (src is Texture2D tex2d && tex2d.isReadable)
                {
                    DownsampleTexture2D(grid, tex2d);
                    return;
                }

                if (!SystemInfo.supportsAsyncGPUReadback) return;
                grid.Pending = RenderTexture.GetTemporary(DepthGridSize, DepthGridSize, 0, RenderTextureFormat.RFloat);
                var previous = RenderTexture.active;
                try { Graphics.Blit(src, grid.Pending); }
                finally { RenderTexture.active = previous; }
                AsyncGPUReadback.Request(grid.Pending, 0, TextureFormat.RFloat, grid.Complete);
                submitted = true;
            }
            catch (Exception ex)
            {
                Plugin.Logger?.ReportError("[Crest] Depth readback unavailable, retrying", ex, ref _readbackError);
            }
            finally
            {
                // Once submitted, the callback owns the texture even across scene teardown.
                if (!submitted) grid.ReleasePending();
            }
        }

        private static void DownsampleTexture2D(DepthGrid grid, Texture2D tex)
        {
            float[] arr = new float[DepthGridSize * DepthGridSize];
            for (int y = 0; y < DepthGridSize; y++)
            {
                float v = (y + 0.5f) / DepthGridSize;
                for (int x = 0; x < DepthGridSize; x++)
                {
                    float u = (x + 0.5f) / DepthGridSize;
                    arr[y * DepthGridSize + x] = tex.GetPixelBilinear(u, v).r;
                }
            }
            grid.Samples = arr;
            grid.Width = DepthGridSize;
            grid.Height = DepthGridSize;
            grid.Ready = true;
        }

        private static float BilinearSample(DepthGrid grid, float u, float v)
        {
            float fx = Mathf.Clamp(u * grid.Width - 0.5f, 0f, grid.Width - 1);
            float fy = Mathf.Clamp(v * grid.Height - 0.5f, 0f, grid.Height - 1);
            int x0 = (int)fx;
            int y0 = (int)fy;
            int x1 = Math.Min(x0 + 1, grid.Width - 1);
            int y1 = Math.Min(y0 + 1, grid.Height - 1);
            float tx = fx - x0;
            float ty = fy - y0;

            float[] s = grid.Samples;
            int w = grid.Width;
            float d00 = s[y0 * w + x0];
            float d10 = s[y0 * w + x1];
            float d01 = s[y1 * w + x0];
            float d11 = s[y1 * w + x1];
            float d0 = d00 + (d10 - d00) * tx;
            float d1 = d01 + (d11 - d01) * tx;
            return d0 + (d1 - d0) * ty;
        }
    }
}
