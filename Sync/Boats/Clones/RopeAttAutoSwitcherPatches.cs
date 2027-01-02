using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Guards vanilla RopeAttAutoSwitcher.Awake on cloned hulls (e.g. Brig prefab 50).
    /// On a stock hull, Start() reparents the serialized child transform `att` to
    /// transform.parent.parent, leaving childCount == 0 before prototypes are captured.
    /// When clones (or optional parts via BoatCustomParts.RefreshParts) later run Awake(),
    /// transform.GetChild(0) throws UnityException and leaves `pos` at Vector3.zero.
    /// </summary>
    internal static class RopeAttAutoSwitcherPatches
    {
        private static readonly FieldInfo AttField = AccessTools.Field(typeof(RopeAttAutoSwitcher), "att");
        private static readonly FieldInfo PosField = AccessTools.Field(typeof(RopeAttAutoSwitcher), "pos");
        private static readonly Dictionary<string, Vector3> StockLocalPosByKey = new Dictionary<string, Vector3>(StringComparer.Ordinal);
        private static bool _loggedMissingAtt;

        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(RopeAttAutoSwitcher), "Awake", Type.EmptyTypes,
                m => harmony.Patch(m, prefix: new HarmonyMethod(typeof(RopeAttAutoSwitcherPatches), nameof(PreAwake))));
            PatchHealth.Report("RopeAttAutoSwitcher", hooks);
        }

        private static string BuildKey(RopeAttAutoSwitcher sw, Transform att)
        {
            string swName = sw != null ? sw.name : "";
            string attName = att != null ? att.name : "";
            string otherName = sw != null && sw.otherParent != null ? sw.otherParent.name : "";
            return swName + "|" + attName + "|" + otherName;
        }

        private static bool PreAwake(RopeAttAutoSwitcher __instance)
        {
            if (__instance == null)
                return true;

            if (__instance.transform.childCount > 0)
            {
                try
                {
                    Transform child = __instance.transform.GetChild(0);
                    if (child != null)
                        StockLocalPosByKey[BuildKey(__instance, child)] = child.localPosition;
                }
                catch (Exception) { }
                return true;
            }

            try
            {
                if (AttField != null && PosField != null &&
                    AttField.GetValue(__instance) is Transform att && att != null)
                {
                    string key = BuildKey(__instance, att);
                    Vector3 restoredPos;
                    if (StockLocalPosByKey.TryGetValue(key, out var cachedPos))
                    {
                        restoredPos = cachedPos;
                    }
                    else
                    {
                        // If the prototype switcher was inactive when captured, OnDisable() had already
                        // positioned `att` relative to `otherParent` instead of `transform`.
                        Transform reference = __instance.transform;
                        if (__instance.otherParent != null)
                        {
                            float dSelf = (att.position - __instance.transform.position).sqrMagnitude;
                            float dOther = (att.position - __instance.otherParent.position).sqrMagnitude;
                            if (dOther < dSelf)
                                reference = __instance.otherParent;
                        }
                        restoredPos = reference.InverseTransformPoint(att.position);
                    }
                    PosField.SetValue(__instance, restoredPos);
                }
                else if (!_loggedMissingAtt)
                {
                    _loggedMissingAtt = true;
                    Plugin.Logger?.LogWarning("[BoatClone] RopeAttAutoSwitcher.Awake skipped: missing child and serialized `att` on " +
                        __instance.name + ".");
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[BoatClone] RopeAttAutoSwitcher.Awake guard failed: " + e.Message);
            }
            return false;
        }
    }
}
