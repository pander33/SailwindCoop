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
    /// Never calls <c>CleanUp()</c> on the original provider so recovery is instant and allocation-free.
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
        private bool _flowSwapped;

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
            if (_swappedOcean != null) Restore();
            if (!IsSupported) return false;
            try
            {
                var ocean = OceanRenderer.Instance;
                if (ocean == null) return false;
                var current = ocean.CollisionProvider;
                if (current == null || ReferenceEquals(current, this)) return false;

                _originalColl = current;
                CollBackingField.SetValue(ocean, this);

                if (FlowBackingField != null && ocean.FlowProvider != null &&
                    !(ocean.FlowProvider is FlowProviderNull))
                {
                    _originalFlow = ocean.FlowProvider;
                    FlowBackingField.SetValue(ocean, FlowProviderNull.Instance);
                    _flowSwapped = true;
                }

                _swappedOcean = ocean;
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
            if (_swappedOcean == null && _originalColl == null && !_flowSwapped) return;
            try
            {
                var live = OceanRenderer.Instance;
                if (_swappedOcean != null && live != null && ReferenceEquals(_swappedOcean, live))
                {
                    if (_originalColl != null && ReferenceEquals(live.CollisionProvider, this))
                        CollBackingField?.SetValue(live, _originalColl);
                    if (_flowSwapped && _originalFlow != null && ReferenceEquals(live.FlowProvider, FlowProviderNull.Instance))
                        FlowBackingField?.SetValue(live, _originalFlow);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[SleepWaterCollProvider] Restore failed: " + e.Message);
            }
            finally
            {
                _swappedOcean = null;
                _originalColl = null;
                _originalFlow = null;
                _flowSwapped = false;
            }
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
        public void CleanUp() { }
    }
}
