using System;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Harmony prefix overriding <see cref="PlayerCrouching.Update"/> so the local camera lowers
    /// cleanly to full seated eye height without fighting vanilla's standing/crouch lerp.
    /// </summary>
    public static class PlayerSitPatches
    {
        private static readonly AccessTools.FieldRef<PlayerCrouching, bool> RefCrouching = InitSitFieldRef<PlayerCrouching, bool>("crouching");
        private static readonly AccessTools.FieldRef<PlayerCrouching, float> RefInitialHeight = InitSitFieldRef<PlayerCrouching, float>("initialHeight");
        private static readonly AccessTools.FieldRef<PlayerCrouching, float> RefCurrentHeadHeight = InitSitFieldRef<PlayerCrouching, float>("currentHeadHeight");
        private static readonly AccessTools.FieldRef<OVRPlayerController, Vector3> RefMoveThrottle = InitSitFieldRef<OVRPlayerController, Vector3>("MoveThrottle");

        private static AccessTools.FieldRef<T, TField> InitSitFieldRef<T, TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, TField>(name); }
            catch { return null; }
        }

        private static readonly FieldInfo FieldCrouching = AccessTools.Field(typeof(PlayerCrouching), "crouching");
        private static readonly FieldInfo FieldInitialHeight = AccessTools.Field(typeof(PlayerCrouching), "initialHeight");
        private static readonly FieldInfo FieldCurrentHeadHeight = AccessTools.Field(typeof(PlayerCrouching), "currentHeadHeight");
        private static readonly FieldInfo FieldMoveThrottle = AccessTools.Field(typeof(OVRPlayerController), "MoveThrottle");

        private static readonly object BoxedFalse = false;
        private static readonly object BoxedZero = Vector3.zero;
        private static CoopLog.Repeat _patchErrors;

        public static void Apply(Harmony harmony)
        {
            try
            {
                var hooks = new PatchHookCatalog();
                hooks.Install(typeof(PlayerCrouching), "Update", Type.EmptyTypes, m => harmony.Patch(m,
                    prefix: Callback(nameof(PreCrouchUpdate))));
                hooks.Install(typeof(PlayerEmbarkerNew), "ObserverTriggerEnter", new[] { typeof(Collider) }, m => harmony.Patch(m,
                    prefix: Callback(nameof(PreEmbarkerTriggerEnter))));
                hooks.Install(typeof(PlayerEmbarkerNew), "OnTriggerEnter", new[] { typeof(Collider) }, m => harmony.Patch(m,
                    prefix: Callback(nameof(PreEmbarkerTriggerEnter))));
                PatchHealth.Report("Player sit", hooks);
                Plugin.Logger?.LogInfo("[PlayerSitPatches] role=initializing " + hooks.Detail);
            }
            catch (Exception e)
            {
                PatchHealth.Set("Player sit", PatchHealthState.Failed, e.Message);
                Plugin.Logger?.LogWarning("[PlayerSitPatches] Apply failed: " + e);
            }
        }

        internal static void ClearMoveThrottle()
        {
            try
            {
                if (Refs.ovrController != null)
                {
                    if (RefMoveThrottle != null) RefMoveThrottle(Refs.ovrController) = Vector3.zero;
                    else if (FieldMoveThrottle != null) FieldMoveThrottle.SetValue(Refs.ovrController, BoxedZero);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.ReportError("[PlayerSitPatches] ClearMoveThrottle failed", e, ref _patchErrors);
            }
        }

        private static HarmonyMethod Callback(string name)
            => new HarmonyMethod(typeof(PlayerSitPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));

        private static bool PreEmbarkerTriggerEnter()
        {
            try
            {
                return PlayerSit.Instance?.Sitting != true;
            }
            catch (Exception e)
            {
                Plugin.Logger?.ReportError("[PlayerSitPatches] PreEmbarkerTriggerEnter failed", e, ref _patchErrors);
                return true;
            }
        }

        private static bool PreCrouchUpdate(PlayerCrouching __instance)
        {
            try
            {
                var sit = PlayerSit.Instance;
                if (sit == null || __instance == null) return true;

                if (!sit.Sitting)
                {
                    if (Time.frameCount == sit.IgnoreCrouchFrame)
                    {
                        if (RefCrouching != null) RefCrouching(__instance) = false;
                        else if (FieldCrouching != null) FieldCrouching.SetValue(__instance, BoxedFalse);
                        return false;
                    }
                    return true;
                }

                if ((RefCrouching == null && FieldCrouching == null) ||
                    (RefInitialHeight == null && FieldInitialHeight == null) ||
                    (RefCurrentHeadHeight == null && FieldCurrentHeadHeight == null))
                    return true;

                if (RefCrouching != null) RefCrouching(__instance) = false;
                else FieldCrouching.SetValue(__instance, BoxedFalse);
                float initH = RefInitialHeight != null ? RefInitialHeight(__instance) : (float)FieldInitialHeight.GetValue(__instance);
                float cur = __instance.GetCurrentHeadHeight();
                float target = sit.Leaning
                    ? SitGeometry.ComputeLeanHeadHeight(initH, sit.Lean)
                    : SitGeometry.ComputeSeatedHeadHeight(initH, sit.FeetOffset, sit.OnLedge);
                float nextH = Mathf.Lerp(cur, target, Time.deltaTime * 10f);
                if (RefCurrentHeadHeight != null) RefCurrentHeadHeight(__instance) = nextH;
                else FieldCurrentHeadHeight.SetValue(__instance, nextH);
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger?.ReportError("[PlayerSitPatches] PreCrouchUpdate failed", e, ref _patchErrors);
                return true;
            }
        }
    }
}
