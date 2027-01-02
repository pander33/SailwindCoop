using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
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

        private static string NormalizeName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            int cloneMark = name.IndexOf("_CoopClone_", StringComparison.Ordinal);
            if (cloneMark >= 0) name = name.Substring(0, cloneMark);
            while (name.EndsWith("(Clone)", StringComparison.Ordinal))
                name = name.Substring(0, name.Length - "(Clone)".Length);
            return name;
        }

        private static string BuildKey(RopeAttAutoSwitcher sw, Transform att)
        {
            var sb = new StringBuilder(96);
            Transform cur = sw != null ? sw.transform : null;
            int depth = 0;
            while (cur != null && depth < 12)
            {
                if (sb.Length > 0) sb.Append('/');
                sb.Append(NormalizeName(cur.name));
                if (cur.GetComponent<BoatRefs>() != null || cur.GetComponent<SaveableObject>() != null)
                    break;
                cur = cur.parent;
                depth++;
            }
            sb.Append('|');
            sb.Append(NormalizeName(att != null ? att.name : ""));
            sb.Append('|');
            sb.Append(NormalizeName(sw != null && sw.otherParent != null ? sw.otherParent.name : ""));
            return sb.ToString();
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
                        // Fallback when the scene was loaded before this patch captured stock Awake:
                        // pick the reference transform that matches the switcher's active state / proximity.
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
                else
                {
                    __instance.enabled = false;
                    if (!_loggedMissingAtt)
                    {
                        _loggedMissingAtt = true;
                        Plugin.Logger?.LogWarning("[BoatClone] RopeAttAutoSwitcher.Awake disabled component: missing child and serialized `att` on " +
                            __instance.name + ".");
                    }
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
