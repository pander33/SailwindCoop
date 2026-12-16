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

        private struct ReefRefreshWatch
        {
            public float StartedAt;
            public int FramesSeen;
            public bool Retried;
        }

        private const float StuckReefRefreshSeconds = 0.5f;
        private const int StuckReefRefreshMinFrames = 15;
        private static readonly FieldInfo ReefRefreshingField =
            typeof(ReefEffectAnimUniversal).GetField("refreshing", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo ReefSailField =
            typeof(ReefEffectAnimUniversal).GetField("sail", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo ReefAnimField =
            typeof(ReefEffectAnimUniversal).GetField("anim", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo SailClothField =
            typeof(Sail).GetField("cloth", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly Dictionary<int, ReefRefreshWatch> _reefRefreshWatch = new Dictionary<int, ReefRefreshWatch>();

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
                harmony.Patch(
                    massUpdate,
                    prefix: new HarmonyMethod(typeof(BoatActivityPatches), nameof(PreBoatMassUpdate)),
                    postfix: new HarmonyMethod(typeof(BoatActivityPatches), nameof(PostBoatMassUpdate)));
                patched++;
            }

            var reefRefresh = typeof(ReefEffectAnimUniversal).GetMethod("RefreshCloth", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (reefRefresh != null)
            {
                harmony.Patch(reefRefresh, postfix: new HarmonyMethod(typeof(BoatActivityPatches), nameof(PostReefRefreshCloth)));
                patched++;
            }

            var reefUpdate = typeof(ReefEffectAnimUniversal).GetMethod("Update", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (reefUpdate != null)
            {
                harmony.Patch(reefUpdate, prefix: new HarmonyMethod(typeof(BoatActivityPatches), nameof(PreReefUpdate)));
                patched++;
            }

            PatchHealth.Report("BoatActivity", patched, 5);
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
                    if (hasBubble && (runtime.Authority.SimulatesBoat(boatIndex) || runtime.Teleport?.WakingForJoin(boatIndex) == true))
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
                if (TryResolveBoatIndex(root, out ushort boatIndex) && (runtime.Authority.SimulatesBoat(boatIndex) || runtime.Teleport?.WakingForJoin(boatIndex) == true))
                    __instance.closeToPlayer = true;
            }
            catch (Exception e)
            {
                try { Plugin.Logger?.ReportError("[BoatActivity] PostDistanceCheck failed", e, ref _errors); } catch { }
            }
        }

        /// <summary>
        /// In multiplayer (Dedicated/Embedded and P2P), unpurchased showroom boats are not synced by
        /// BoatSync, so running vanilla BoatMass.Update() only on the peer whose GameState.lastBoat
        /// matches that hull adds +1100–1300 kg locally and shifts waterline depth relative to other
        /// players. Keep stock hull mass uniform across all peers until the boat is purchased.
        /// </summary>
        private static bool PreBoatMassUpdate(BoatMass __instance)
        {
            try
            {
                if (!GameState.playing || __instance == null || GameState.lastBoat != __instance.transform)
                    return true;
                var runtime = CoopBehaviour.Instance;
                if (runtime == null || !SessionGateway.IsConnected(runtime.Net))
                    return true;
                SaveableObject so = __instance.GetComponent<SaveableObject>();
                if (so == null || so.extraSetting)
                    return true;
                PurchasableBoat pb = __instance.GetComponent<PurchasableBoat>();
                if (pb != null && !pb.isHouse)
                    return false;
            }
            catch (Exception e)
            {
                try { Plugin.Logger?.ReportError("[BoatActivity] PreBoatMassUpdate failed", e, ref _errors); } catch { }
            }
            return true;
        }

        private static void PostBoatMassUpdate(BoatMass __instance)
        {
            try
            {
                var runtime = CoopBehaviour.Instance;
                if (runtime == null || __instance == null || !GameState.playing || GameState.currentlyLoading) return;
                if (GameState.lastBoat == __instance.transform) return;
                bool hasBubble = runtime.Authority != null && runtime.Authority.HasBubbleAssignment;
                bool p2pHost = !hasBubble && SessionGateway.IsP2PHost(runtime.Net);
                if (!hasBubble && !p2pHost) return;
                if (BoatMassUpdateMassMethod == null) return;

                int id = __instance.GetInstanceID();
                float now = Time.unscaledTime;
                if (_lastMassUpdate.TryGetValue(id, out float prev) && now - prev < 0.1f)
                    return;
                if (_lastMassUpdate.Count > 64) _lastMassUpdate.Clear();
                _lastMassUpdate[id] = now;

                Rigidbody rb = __instance.GetComponent<Rigidbody>();
                if (rb == null || rb.isKinematic)
                    return;

                if (!TryResolveBoatIndex(__instance.transform, out ushort boatIndex))
                    return;
                if (hasBubble)
                {
                    if (!runtime.Authority.SimulatesBoat(boatIndex)) return;
                }
                else
                {
                    if (BoatLocator.FindByIndex(boatIndex, out bool unowned) == null || unowned)
                        return;
                    SaveableObject so = __instance.GetComponent<SaveableObject>();
                    if (so != null && !so.extraSetting)
                        return;
                }

                BoatMassUpdateMassMethod.Invoke(__instance, null);
            }
            catch (Exception e)
            {
                try { Plugin.Logger?.ReportError("[BoatActivity] PostBoatMassUpdate failed", e, ref _errors); } catch { }
            }
        }

        private static void PostReefRefreshCloth(ReefEffectAnimUniversal __instance)
        {
            try
            {
                if (__instance == null) return;
                int id = __instance.GetInstanceID();
                float now = Time.unscaledTime;
                bool retried = _reefRefreshWatch.TryGetValue(id, out ReefRefreshWatch prev) && prev.Retried;
                if (_reefRefreshWatch.Count >= 512)
                    PruneStaleReefWatches(now);
                _reefRefreshWatch[id] = new ReefRefreshWatch { StartedAt = now, FramesSeen = 0, Retried = retried };
            }
            catch (Exception e)
            {
                try { Plugin.Logger?.ReportError("[BoatActivity] PostReefRefreshCloth failed", e, ref _errors); } catch { }
            }
        }

        private static void PruneStaleReefWatches(float now)
        {
            var stale = new List<int>();
            foreach (var kv in _reefRefreshWatch)
                if (now - kv.Value.StartedAt > 60f)
                    stale.Add(kv.Key);
            for (int i = 0; i < stale.Count; i++)
                _reefRefreshWatch.Remove(stale[i]);
            if (_reefRefreshWatch.Count >= 512)
                _reefRefreshWatch.Clear();
        }

        /// <summary>
        /// Recovers <see cref="ReefEffectAnimUniversal"/> when its 2-frame <c>ReenableCloth</c> coroutine
        /// was aborted by a <c>SetActive(false)</c> toggle (horizon switch, clone init, or part refresh),
        /// leaving <c>refreshing = true</c> permanently and freezing the sail visually unfurled even at
        /// <c>currentUnroll == 0</c>.
        /// </summary>
        private static bool PreReefUpdate(ReefEffectAnimUniversal __instance)
        {
            try
            {
                // Zero reflection / zero boxing in steady state once RefreshCloth finishes.
                if (_reefRefreshWatch.Count == 0 || __instance == null || ReefRefreshingField == null)
                    return true;

                int id = __instance.GetInstanceID();
                if (!_reefRefreshWatch.TryGetValue(id, out ReefRefreshWatch watch))
                    return true;

                bool refreshing = (bool)ReefRefreshingField.GetValue(__instance);
                if (!refreshing)
                {
                    _reefRefreshWatch.Remove(id);
                    return true;
                }

                if (Time.timeScale <= 0.01f)
                    return true;

                float now = Time.unscaledTime;
                watch.FramesSeen++;
                _reefRefreshWatch[id] = watch;

                // Require both real elapsed time and consecutive Update frames so loading hitches or
                // sleep fast-forward (timeScale=9) cannot interrupt a healthy 2-frame ReenableCloth().
                if (watch.FramesSeen < StuckReefRefreshMinFrames || now - watch.StartedAt < StuckReefRefreshSeconds)
                    return true;

                Sail sail = ReefSailField?.GetValue(__instance) as Sail;
                Animator anim = ReefAnimField?.GetValue(__instance) as Animator;
                if (sail == null || anim == null)
                    return true;

                Behaviour cloth = SailClothField?.GetValue(sail) as Behaviour;
                if (cloth != null && !cloth.enabled && !watch.Retried)
                {
                    _reefRefreshWatch[id] = new ReefRefreshWatch { StartedAt = now, FramesSeen = 0, Retried = true };
                    __instance.RefreshCloth();
                    return true;
                }

                if (cloth != null && !cloth.enabled)
                    cloth.enabled = true;
                ReefRefreshingField.SetValue(__instance, false);
                _reefRefreshWatch.Remove(id);
            }
            catch (Exception e)
            {
                try { Plugin.Logger?.ReportError("[BoatActivity] PreReefUpdate failed", e, ref _errors); } catch { }
            }
            return true;
        }
    }
}
