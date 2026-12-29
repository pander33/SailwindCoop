using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using Crest;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Eliminates Crest LOD-5 flat-water physics desync when a BubbleLeader simulates a remote
    /// player's boat beyond 250 m from the leader's camera, and records each simulated boat's
    /// mean vertical wave displacement (<c>SimWaveY</c>) for distant LOD-5 visual alignment.
    /// </summary>
    internal static class CrestDistantBuoyancyPatches
    {
        private static readonly FieldInfo QueryPointsField =
            typeof(BoatProbes).GetField("_queryPoints", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo QueryDispsField =
            typeof(BoatProbes).GetField("_queryResultDisps", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo QueryVelsField =
            typeof(BoatProbes).GetField("_queryResultVels", BindingFlags.Instance | BindingFlags.NonPublic);

        private sealed class ProbeBoatCache
        {
            public Transform Hull;
            public ushort BoatIndex;
            public int LastResolveFrame;
            public Vector3[] RawDisps, RawVels;
            public bool Corrected;
        }

        private static readonly ConditionalWeakTable<BoatProbes, ProbeBoatCache> _boatCache =
            new ConditionalWeakTable<BoatProbes, ProbeBoatCache>();
        private static CoopLog.Repeat _errorLog;

        public static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            if (QueryPointsField != null && QueryDispsField != null && QueryVelsField != null)
            {
                hooks.Install(typeof(BoatProbes), nameof(BoatProbes.UpdateWaterQueries),
                    new[] { typeof(ICollProvider) },
                    m => harmony.Patch(m,
                        prefix: new HarmonyMethod(typeof(CrestDistantBuoyancyPatches), nameof(PreUpdateWaterQueries)),
                        postfix: new HarmonyMethod(typeof(CrestDistantBuoyancyPatches), nameof(PostUpdateWaterQueries))));
            }
            else
            {
                hooks.InspectType(null, "Crest.BoatProbes._query*");
            }
            PatchHealth.Report("CrestDistantBuoyancy", hooks);
        }

        // QueryBase can leave either result array untouched on a missing readback.
        // Restore the last native values so repeated misses cannot accumulate corrections.
        private static void PreUpdateWaterQueries(BoatProbes __instance)
        {
            try
            {
                if (!_boatCache.TryGetValue(__instance, out var cache) || !cache.Corrected) return;
                cache.Corrected = false;
                if (QueryDispsField.GetValue(__instance) is Vector3[] disps && disps.Length == cache.RawDisps.Length)
                    Array.Copy(cache.RawDisps, disps, disps.Length);
                if (QueryVelsField.GetValue(__instance) is Vector3[] vels && vels.Length == cache.RawVels.Length)
                    Array.Copy(cache.RawVels, vels, vels.Length);
            }
            catch (Exception e)
            {
                try { Plugin.Logger?.ReportError("[CrestDistantBuoyancy] PreUpdateWaterQueries failed", e, ref _errorLog); } catch { }
            }
        }

        private static void PostUpdateWaterQueries(BoatProbes __instance)
        {
            try
            {
                if (__instance == null || !GameState.playing || GameState.currentlyLoading) return;
                var coop = CoopBehaviour.Instance;
                if (coop == null || !SessionGateway.IsGameplayConnected()) return;
                var ocean = OceanRenderer.Instance;
                if (ocean == null || ocean.Viewpoint == null) return;

                if (!_boatCache.TryGetValue(__instance, out var cache))
                    cache = _boatCache.GetOrCreateValue(__instance);
                ushort boatIndex = ResolveBoatIndex(__instance, cache);
                if (boatIndex == BoatLocator.NoBoat || !SessionGateway.SimulatesBoat(boatIndex)) return;

                if (SleepFastForwardController.RenderSheddingActive || ocean.CollisionProvider is SleepWaterCollProvider)
                {
                    OceanSurfaceEvaluator.SetLastSimWaveY(boatIndex, 0f);
                    return;
                }

                var points = QueryPointsField.GetValue(__instance) as Vector3[];
                var disps = QueryDispsField.GetValue(__instance) as Vector3[];
                var vels = QueryVelsField.GetValue(__instance) as Vector3[];
                if (points == null || disps == null || vels == null || disps.Length == 0) return;

                int forceCount = __instance._forcePoints != null ? __instance._forcePoints.Length : Math.Max(0, disps.Length - 1);
                Vector3 vp = ocean.Viewpoint.position;
                int lodCount = ocean.CurrentLodCount;
                float scale = ocean.Scale;
                float spatialLen = __instance.ObjectWidth;
                int total = Math.Min(points.Length, Math.Min(disps.Length, vels.Length));
                for (int i = 0; i < total; i++)
                {
                    float distance = Mathf.Max(Mathf.Abs(points[i].x - vp.x), Mathf.Abs(points[i].z - vp.z));
                    float blend = OceanSurfaceMath.PhysicsLod5Blend(distance, scale, lodCount);
                    if (blend <= 0f) continue;
                    if (!cache.Corrected)
                    {
                        if (!OceanSurfaceEvaluator.EnsurePrecomputed(ocean, coop.CrestWater)) break;
                        if (cache.RawDisps == null || cache.RawDisps.Length != disps.Length) cache.RawDisps = new Vector3[disps.Length];
                        if (cache.RawVels == null || cache.RawVels.Length != vels.Length) cache.RawVels = new Vector3[vels.Length];
                        Array.Copy(disps, cache.RawDisps, disps.Length);
                        Array.Copy(vels, cache.RawVels, vels.Length);
                        cache.Corrected = true;
                    }
                    // The GPU already supplies the surviving part of both bands.
                    OceanSurfaceEvaluator.SampleMissingWaves(ocean, points[i], spatialLen, blend, out var disp, out var vel);
                    disps[i] += disp;
                    vels[i] += vel;
                }

                // Publish the leader's actual mean vertical wave displacement under this boat's
                // force points so remote viewers can align the distant hull with their LOD-5 mesh.
                int n = Math.Min(forceCount, disps.Length);
                if (n > 0)
                {
                    float sumY = 0f;
                    for (int i = 0; i < n; i++) sumY += disps[i].y;
                    OceanSurfaceEvaluator.SetLastSimWaveY(boatIndex, sumY / n);
                }
            }
            catch (Exception e)
            {
                try { Plugin.Logger?.ReportError("[CrestDistantBuoyancy] PostUpdateWaterQueries failed", e, ref _errorLog); } catch { }
            }
        }

        private static ushort ResolveBoatIndex(BoatProbes probes, ProbeBoatCache cache)
        {
            int frame = Time.frameCount;
            if (cache.Hull != null && frame - cache.LastResolveFrame < 30)
                return cache.BoatIndex;

            cache.LastResolveFrame = frame;
            Transform root = probes.transform;
            var boats = BoatLocator.FindAllBoats();
            for (int i = 0; i < boats.Count; i++)
            {
                Transform hull = boats[i];
                if (hull == null) continue;
                if (hull == root || hull.IsChildOf(root))
                {
                    ushort idx = BoatLocator.IndexOf(hull);
                    if (idx != BoatLocator.NoBoat)
                    {
                        cache.Hull = hull;
                        cache.BoatIndex = idx;
                        return idx;
                    }
                }
            }
            cache.Hull = null;
            cache.BoatIndex = BoatLocator.NoBoat;
            return BoatLocator.NoBoat;
        }
    }
}
