using System;
using System.Reflection;
using Crest;
using HarmonyLib;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Zero-latency CPU <see cref="ICollProvider"/> swapped onto <see cref="OceanRenderer"/> during
    /// <see cref="SleepFastForwardPhase.BlackoutCruise"/>. Eliminates the 1-3 frame GPU AsyncGPUReadback
    /// lag from <c>QueryDisplacements</c> and decouples buoyancy from Crest GPU rendering.
    /// Returns original providers intact on normal wake; explicitly releases detached resources if Crest tears down.
    /// </summary>
    internal sealed class SleepWaterCollProvider : ICollProvider
    {
        private static readonly FieldInfo CollBackingField =
            AccessTools.Field(typeof(OceanRenderer), "<CollisionProvider>k__BackingField");
        private static readonly FieldInfo FlowBackingField =
            AccessTools.Field(typeof(OceanRenderer), "<FlowProvider>k__BackingField");

        private OceanRenderer _swappedOcean;
        private ICollProvider _originalColl;
        private IFlowProvider _originalFlow;

        public bool Active
        {
            get
            {
                if (_swappedOcean == null) return false;
                var live = OceanRenderer.Instance;
                return live != null && ReferenceEquals(_swappedOcean, live) &&
                       ReferenceEquals(live.CollisionProvider, this);
            }
        }
        public static bool IsSupported => CollBackingField != null;

        public bool Activate()
        {
            if (Active) return true;
            if (!ReferenceEquals(_swappedOcean, null))
            {
                Restore();
                if (!ReferenceEquals(_swappedOcean, null)) return false;
            }
            if (!IsSupported) return false;
            try
            {
                var ocean = OceanRenderer.Instance;
                if (ocean == null) return false;
                var current = ocean.CollisionProvider;
                if (current == null || ReferenceEquals(current, this)) return false;
                var flow = ocean.FlowProvider;
                bool swapFlow = flow != null && !(flow is FlowProviderNull);
                if (swapFlow && FlowBackingField == null) return false;

                // Record custody before the first mutation so even a partial swap can be rolled back.
                _swappedOcean = ocean;
                _originalColl = current;
                CollBackingField.SetValue(ocean, this);

                if (swapFlow)
                {
                    _originalFlow = flow;
                    FlowBackingField.SetValue(ocean, FlowProviderNull.Instance);
                }
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[SleepWaterCollProvider] Activate failed: " + e.Message);
                Restore();
                return false;
            }
        }

        public void Restore()
        {
            // The captured renderer may still be alive even after Crest changes Instance.
            var ocean = _swappedOcean;
            try
            {
                var original = _originalColl;
                if (original != null)
                {
                    if (ocean != null && ReferenceEquals(ocean.CollisionProvider, this))
                        CollBackingField.SetValue(ocean, original);
                    // Do not overwrite another provider installed by native code or a mod.
                    bool detached = ocean == null || !ReferenceEquals(ocean.CollisionProvider, original);
                    _originalColl = null;
                    if (detached) DisposeCollision(original);
                }
            }
            catch (Exception e)
            {
                // Retain custody on an interrupted restoration, allowing a retry or native CleanUp.
                Plugin.Logger?.LogWarning("[SleepWaterCollProvider] Restore collision failed: " + e.Message);
            }
            try
            {
                var original = _originalFlow;
                if (original != null)
                {
                    if (ocean != null && ReferenceEquals(ocean.FlowProvider, FlowProviderNull.Instance))
                        FlowBackingField.SetValue(ocean, original);
                    bool detached = ocean == null || !ReferenceEquals(ocean.FlowProvider, original);
                    _originalFlow = null;
                    if (detached) DisposeFlow(original);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[SleepWaterCollProvider] Restore flow failed: " + e.Message);
            }
            if (_originalColl == null && _originalFlow == null) _swappedOcean = null;
        }

        private static void DisposeCollision(ICollProvider provider)
        {
            try { provider?.CleanUp(); }
            catch (Exception e) { Plugin.Logger?.LogWarning("[SleepWaterCollProvider] CleanUp collision failed: " + e.Message); }
        }

        private static void DisposeFlow(IFlowProvider provider)
        {
            try { provider?.CleanUp(); }
            catch (Exception e) { Plugin.Logger?.LogWarning("[SleepWaterCollProvider] CleanUp flow failed: " + e.Message); }
        }

        public int Query(int i_ownerHash, float i_minSpatialLength, Vector3[] i_queryPoints,
            Vector3[] o_resultDisps, Vector3[] o_resultNorms, Vector3[] o_resultVels)
        {
            if (o_resultDisps != null)
            {
                for (int i = 0; i < o_resultDisps.Length; i++)
                    o_resultDisps[i] = Vector3.zero;
            }
            if (o_resultNorms != null)
            {
                for (int i = 0; i < o_resultNorms.Length; i++)
                    o_resultNorms[i] = Vector3.up;
            }
            if (o_resultVels != null)
            {
                for (int i = 0; i < o_resultVels.Length; i++)
                    o_resultVels[i] = Vector3.zero;
            }
            return 0;
        }

        public int Query(int i_ownerHash, float i_minSpatialLength, Vector3[] i_queryPoints,
            float[] o_resultHeights, Vector3[] o_resultNorms, Vector3[] o_resultVels)
        {
            float seaLevel = OceanRenderer.Instance != null ? OceanRenderer.Instance.SeaLevel : 0f;
            if (o_resultHeights != null)
            {
                for (int i = 0; i < o_resultHeights.Length; i++)
                    o_resultHeights[i] = seaLevel;
            }
            if (o_resultNorms != null)
            {
                for (int i = 0; i < o_resultNorms.Length; i++)
                    o_resultNorms[i] = Vector3.up;
            }
            if (o_resultVels != null)
            {
                for (int i = 0; i < o_resultVels.Length; i++)
                    o_resultVels[i] = Vector3.zero;
            }
            return 0;
        }

        public bool RetrieveSucceeded(int queryStatus) => true;
        public void UpdateQueries() { }
        public void CleanUp()
        {
            // OceanRenderer.CleanUp calls only its current collision/flow providers, then clears them.
            // Since we substituted ourselves, Crest cannot reach the original QueryBase resources.
            // Transfer custody before disposing to keep repeated cleanup calls idempotent.
            var ocean = _swappedOcean;
            var coll = _originalColl;
            var flow = _originalFlow;
            _originalColl = null;
            _originalFlow = null;
            _swappedOcean = null;
            if (coll != null && (ocean == null || !ReferenceEquals(ocean.CollisionProvider, coll))) DisposeCollision(coll);
            if (flow != null && (ocean == null || !ReferenceEquals(ocean.FlowProvider, flow))) DisposeFlow(flow);
        }
    }
}
