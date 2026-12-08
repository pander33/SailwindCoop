using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Keeps simulated bubble boats active past the vanilla 1000 m distance cutoff and ensures
    /// multi-boat BubbleLeaders compute BoatMass for all locally simulated hulls.
    /// </summary>
    internal static class BoatActivityPatches
    {
        private static CoopLog.Repeat _errors;
        private static readonly MethodInfo BoatMassUpdateMassMethod =
            typeof(BoatMass).GetMethod("UpdateMass", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly Dictionary<int, float> _lastMassUpdate = new Dictionary<int, float>();

        public static void Apply(Harmony harmony)
        {
            int patched = 0;

            var setHidden = typeof(BoatHorizonPerformanceSwitcher).GetMethod("SetHidden", BindingFlags.NonPublic | BindingFlags.Instance);
            if (setHidden != null)
            {
                harmony.Patch(setHidden, prefix: new HarmonyMethod(typeof(BoatActivityPatches), nameof(PreSetHidden)));
                patched++;
            }

            var distCheck = typeof(BoatHorizon).GetMethod("DistanceCheck", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (distCheck != null)
            {
                harmony.Patch(distCheck, postfix: new HarmonyMethod(typeof(BoatActivityPatches), nameof(PostDistanceCheck)));
                patched++;
            }

            var massUpdate = typeof(BoatMass).GetMethod("Update", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (massUpdate != null)
            {
                harmony.Patch(massUpdate, postfix: new HarmonyMethod(typeof(BoatActivityPatches), nameof(PostBoatMassUpdate)));
                patched++;
            }

            PatchHealth.Report("BoatActivity", patched, 3);
        }

        private static bool TryResolveBoatIndex(Transform target, out ushort boatIndex)
        {
            boatIndex = BoatLocator.NoBoat;
            if (target == null) return false;
            var boats = BoatLocator.FindAllBoats();
            for (int i = 0; i < boats.Count; i++)
            {
                Transform boat = boats[i];
                if (boat == null) continue;
                if (boat == target || boat.IsChildOf(target) || target.IsChildOf(boat))
                {
                    boatIndex = BoatLocator.IndexOf(boat);
                    return boatIndex != BoatLocator.NoBoat;
                }
            }
            return false;
        }

        private static void PreSetHidden(BoatHorizon horizon, ref bool newState)
        {
            try
            {
                var runtime = CoopBehaviour.Instance;
                if (runtime == null || horizon == null || newState || GameState.currentlyLoading || !GameState.playing)
                    return;

                bool legacyHost = runtime.Net != null && runtime.Net.Role == Role.Host && runtime.Net.State == LinkState.Connected;
                bool hasBubble = runtime.Authority != null && runtime.Authority.HasBubbleAssignment;
                if (!legacyHost && !hasBubble) return;

                Transform root = horizon.transform.parent != null ? horizon.transform.parent : horizon.transform;
                if (TryResolveBoatIndex(root, out ushort boatIndex))
                {
                    if (hasBubble && runtime.Authority.SimulatesBoat(boatIndex))
                    {
                        newState = true;
                        return;
                    }
                    Transform boat = BoatLocator.FindByIndex(boatIndex);
                    if (legacyHost && boat != null && (BoatAuthority.Instance?.AnyActorNear(boat, horizon.fullySunkDistance) ?? false))
                        newState = true;
                }
            }
            catch (Exception e)
            {
                try { Plugin.Logger?.ReportError("[BoatActivity] PreSetHidden failed", e, ref _errors); } catch { }
            }
        }

        private static void PostDistanceCheck(BoatHorizon __instance)
        {
            try
            {
                var runtime = CoopBehaviour.Instance;
                if (runtime == null || __instance == null || !GameState.playing || GameState.currentlyLoading) return;
                if (runtime.Authority == null || !runtime.Authority.HasBubbleAssignment) return;

                if (runtime.Boats != null && runtime.Boats.Drives(__instance.transform))
                {
                    __instance.closeToPlayer = true;
                    return;
                }

                Transform root = __instance.transform.parent != null ? __instance.transform.parent : __instance.transform;
                if (TryResolveBoatIndex(root, out ushort boatIndex) && runtime.Authority.SimulatesBoat(boatIndex))
                    __instance.closeToPlayer = true;
            }
            catch (Exception e)
            {
                try { Plugin.Logger?.ReportError("[BoatActivity] PostDistanceCheck failed", e, ref _errors); } catch { }
            }
        }

        private static void PostBoatMassUpdate(BoatMass __instance)
        {
            try
            {
                var runtime = CoopBehaviour.Instance;
                if (runtime == null || __instance == null || !GameState.playing || GameState.currentlyLoading) return;
                if (GameState.lastBoat == __instance.transform) return;
                if (runtime.Authority == null || !runtime.Authority.HasBubbleAssignment) return;
                if (BoatMassUpdateMassMethod == null) return;

                if (!TryResolveBoatIndex(__instance.transform, out ushort boatIndex) || !runtime.Authority.SimulatesBoat(boatIndex))
                    return;

                int id = __instance.GetInstanceID();
                float now = Time.unscaledTime;
                if (_lastMassUpdate.TryGetValue(id, out float prev) && now - prev < 0.1f)
                    return;
                if (_lastMassUpdate.Count > 64) _lastMassUpdate.Clear();
                _lastMassUpdate[id] = now;

                BoatMassUpdateMassMethod.Invoke(__instance, null);
            }
            catch (Exception e)
            {
                try { Plugin.Logger?.ReportError("[BoatActivity] PostBoatMassUpdate failed", e, ref _errors); } catch { }
            }
        }
    }
}
