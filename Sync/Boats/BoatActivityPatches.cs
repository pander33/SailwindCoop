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
            var hooks = new PatchHookCatalog();

            hooks.Install(typeof(BoatHorizonPerformanceSwitcher), "SetHidden",
                new[] { typeof(BoatHorizon), typeof(bool) },
                m => harmony.Patch(m,
                    prefix: new HarmonyMethod(typeof(BoatActivityPatches), nameof(PreSetHidden)),
                    postfix: new HarmonyMethod(typeof(BoatActivityPatches), nameof(PostSetHidden))));

            var horizonBody = typeof(BoatHorizon).GetField("rigidbody", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (horizonBody?.FieldType == typeof(Rigidbody))
                hooks.Install(typeof(BoatHorizon), "DistanceCheck", Type.EmptyTypes,
                    m => harmony.Patch(m, postfix: new HarmonyMethod(typeof(BoatActivityPatches), nameof(PostDistanceCheck))));
            else
                hooks.InspectType(null, "BoatHorizon.rigidbody");

            hooks.InstallAny(typeof(BoatMass), new[] { "FixedUpdate", "Update" }, Type.EmptyTypes,
                m => harmony.Patch(
                    m,
                    prefix: new HarmonyMethod(typeof(BoatActivityPatches), nameof(PreBoatMassUpdate)),
                    postfix: new HarmonyMethod(typeof(BoatActivityPatches), nameof(PostBoatMassUpdate))));

            hooks.Install(typeof(ReefEffectAnimUniversal), "RefreshCloth", Type.EmptyTypes,
                m => harmony.Patch(m, postfix: new HarmonyMethod(typeof(BoatActivityPatches), nameof(PostReefRefreshCloth))));

            hooks.Install(typeof(ReefEffectAnimUniversal), "Update", Type.EmptyTypes,
                m => harmony.Patch(m, prefix: new HarmonyMethod(typeof(BoatActivityPatches), nameof(PreReefUpdate))));

            PatchHealth.Report("BoatActivity", hooks);
        }

        private static bool HasLiveBoatAssignment(CoopBehaviour runtime) =>
            runtime?.Authority?.HasBubbleAssignment == true && SessionGateway.IsGameplayConnected() &&
            runtime.Authority.LocalNetId != 0 && runtime.Authority.LocalNetId == runtime.Dedicated.AssignedNetId;

        // A Join vessel target or an already driven replica can stay visible to a follower.
        // Neither visual hint grants permission to run BoatMass on the underlying body.
        private static bool WantsHullVisible(CoopBehaviour runtime, ushort boat, Transform hull)
        {
            if (boat == BoatLocator.NoBoat || !HasLiveBoatAssignment(runtime)) return false;
            if (runtime.Authority.SimulatesBoat(boat) ||
                (runtime.Authority.DrivesRemoteBoat(boat) && runtime.Boats?.Drives(hull) == true) ||
                (!ReferenceEquals(hull, null) && runtime.Dedicated?.FarBoats?.DrivesHull(hull) == true)) return true;
            var teleport = runtime.Teleport;
            if (teleport?.JoiningCrewVessel != true && runtime.Dedicated.HasAdminDeckProjection != true) return false;
            return
                runtime.Dedicated.Bubbles.TryGetKnownVesselState(boat, out var target) && target != null &&
                (teleport?.WakingForJoin(boat,target.VesselId)==true || runtime.Dedicated.WakingForAdminDeck(boat,target.VesselId,target.Generation));
        }

        private static bool ShouldKeepHorizonAwake(CoopBehaviour runtime, Transform root)
        {
            if (!HasLiveBoatAssignment(runtime)) return false;
            var boats = BoatLocator.FindAllBoats();
            for (int i = 0; i < boats.Count; i++)
            {
                Transform hull = boats[i];
                if (hull == null || (hull != root && !hull.IsChildOf(root) && !root.IsChildOf(hull))) continue;
                if (WantsHullVisible(runtime, BoatLocator.IndexOf(hull), hull)) return true;
            }
            return false;
        }

        private static bool CanAuthorHullPhysics(CoopBehaviour runtime, ushort boat)
        {
            if (boat == BoatLocator.NoBoat || !HasLiveBoatAssignment(runtime) || !runtime.Dedicated.SupportsScopedAuthorityV1 ||
                !runtime.Authority.TryGetActiveScopedLease(boat, out var lease) || lease.Vessel == Guid.Empty ||
                lease.Boat != boat || lease.Transfer == 0 || lease.Generation == 0 ||
                BoatGenerationBook.Session.Get(boat) != lease.Generation ||
                !runtime.Dedicated.Bubbles.TryGetKnownVesselState(boat, out var vessel) || vessel == null ||
                vessel.BoatIndex != boat || vessel.VesselId != lease.Vessel || vessel.Generation != lease.Generation)
                return false;
            return !BoatSync.IsHandoverAwaitingSnapshot(boat);
        }

        // Denial is sticky: one body can carry multiple independently registered hulls.
        // An unregistered geometric sub-hull can only borrow its proven same-body, same-Saveable root.
        private struct BodyCoverage
        {
            private bool _seen, _denied;
            internal bool Granted => _seen && !_denied;

            internal bool Include(CoopBehaviour runtime, ushort hull, ushort sameBodyRoot, bool hullRefit, bool rootRefit)
            {
                if (_denied) return false;
                _seen = true;
                bool worldSlot = runtime?.Dedicated?.Bubbles?.IsIndependentWorldVesselIndex(hull) == true ||
                    BoatSync.IsHandoverAwaitingSnapshot(hull);
                _denied = hull == BoatLocator.NoBoat || hullRefit || (!worldSlot && rootRefit) ||
                    !CanAuthorHullPhysics(runtime, worldSlot ? hull : sameBodyRoot);
                return !_denied;
            }
        }

        internal static bool CanAuthorBodyPhysics(CoopBehaviour runtime, Rigidbody body)
        {
            if (body == null || !HasLiveBoatAssignment(runtime) || !runtime.Authority.IsBubbleLeader ||
                runtime.Boats?.DrivesBody(body) == true) return false;
            var coverage = new BodyCoverage();
            var rig = body.transform;
            var boats = BoatLocator.FindAllBoats();
            for (int i = 0; i < boats.Count; i++)
            {
                Transform hull = boats[i];
                if (hull == null || (hull != rig && !hull.IsChildOf(rig)) || BoatSync.FindBody(hull) != body) continue;
                ushort boat = BoatLocator.LocalHullId(hull);
                if (boat == BoatLocator.NoBoat) return false;
                ushort root = BoatLocator.NoBoat;
                if (BoatLocator.FindByIndex(boat) != hull)
                {
                    if (!BoatLocator.TryGetSameSaveableRoot(boat, out var rootId, out var rootHull) ||
                        BoatSync.FindBody(rootHull) != body) return false;
                    root = rootId;
                }
                if (!coverage.Include(runtime, boat, root, ShipyardSync.Suspended(boat),
                    root != BoatLocator.NoBoat && ShipyardSync.Suspended(root))) return false;
            }
            return coverage.Granted;
        }

        private static void PreSetHidden(BoatHorizon horizon, ref bool newState, out bool __state)
        {
            __state = true;
            try
            {
                Transform parent = horizon != null ? horizon.transform.parent : null;
                __state = parent != null && parent.gameObject.activeSelf;
                var runtime = CoopBehaviour.Instance;
                if (runtime == null || horizon == null || GameState.currentlyLoading || !GameState.playing)
                    return;

                // Evaluate NPC remote-proximity wake even when newState is already true so a
                // 1000-3000m NPC clears its 10-20s native DistanceCheck cooldown immediately.
                NpcBoatPatches.UpdateNpcHorizonVisibility(horizon, ref newState);
                if (newState) return;

                Transform root = parent != null ? parent : horizon.transform;
                if (ShouldKeepHorizonAwake(runtime, root)) newState = true;
            }
            catch (Exception e)
            {
                try { Plugin.Logger?.ReportError("[BoatActivity] PreSetHidden failed", e, ref _errors); } catch { }
            }
        }

        private static void PostSetHidden(BoatHorizon horizon, bool __state)
        {
            try
            {
                if (__state || horizon == null) return;
                Transform parent = horizon.transform.parent;
                if (parent != null && parent.gameObject.activeInHierarchy)
                {
                    var body = parent.GetComponent<Rigidbody>();
                    ShowroomBoatGuard.EnsureHeldIfShowroom(CoopBehaviour.Instance, parent, body);
                    MooringSpringRebinder.RebindForBody(body);
                }
            }
            catch (Exception e)
            {
                try { Plugin.Logger?.ReportError("[BoatActivity] PostSetHidden failed", e, ref _errors); } catch { }
            }
        }

        private static bool CanStageCargoWake(CoopBehaviour runtime, Rigidbody body)
        {
            if (body == null || !HasLiveBoatAssignment(runtime) || !runtime.Authority.IsBubbleLeader ||
                !runtime.Dedicated.SupportsScopedAuthorityV1) return false;
            // Only wake BoatLocalItems beyond 1000m when this exact body is positively pinned in Staging.
            if (!VesselBodyHoldTable.Instance.IsPinnedForStaging(body)) return false;
            var rig = body.transform;
            var boats = BoatLocator.FindAllBoats();
            for (int i = 0; i < boats.Count; i++)
            {
                Transform hull = boats[i];
                if (hull == null || (hull != rig && !hull.IsChildOf(rig)) || BoatSync.FindBody(hull) != body) continue;
                ushort boat = BoatLocator.IndexOf(hull);
                if (boat != BoatLocator.NoBoat && runtime.Authority.IsScopedLeasePending(boat) &&
                    VesselBodyHoldTable.Instance.IsPinnedForStaging(body, boat))
                    return true;
            }
            return false;
        }

        private static void PostDistanceCheck(BoatHorizon __instance, Rigidbody ___rigidbody)
        {
            try
            {
                var runtime = CoopBehaviour.Instance;
                if (runtime == null || __instance == null || __instance.closeToPlayer || !GameState.playing ||
                    GameState.currentlyLoading) return;
                // The native UpdateKinematic reads this flag and can make its cached body dynamic.
                // A teleport or a visible replica may wake SetActive, never this physics flag.
                // Staging cargo wake is permitted only while VesselBodyHoldTable positively pins the body.
                if (CanAuthorBodyPhysics(runtime, ___rigidbody) || CanStageCargoWake(runtime, ___rigidbody))
                {
                    __instance.closeToPlayer = true;
                    NpcBoatPatches.ClearCooldown(__instance);
                }
            }
            catch (Exception e)
            {
                try { Plugin.Logger?.ReportError("[BoatActivity] PostDistanceCheck failed", e, ref _errors); } catch { }
            }
        }

        /// <summary>
        /// In a WorldServer world, unpurchased showroom boats are not synced by
        /// BoatSync, so running vanilla BoatMass.FixedUpdate() (Update() on earlier builds) only on the peer whose GameState.lastBoat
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
                if (runtime == null || !SessionGateway.IsConnected())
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
                if (!HasLiveBoatAssignment(runtime) || !runtime.Authority.IsBubbleLeader || BoatMassUpdateMassMethod == null)
                    return;
                int id = __instance.GetInstanceID();
                float now = Time.unscaledTime;
                if (_lastMassUpdate.TryGetValue(id, out float prev) && now - prev < 0.1f)
                    return;
                if (_lastMassUpdate.Count > 64) _lastMassUpdate.Clear();
                _lastMassUpdate[id] = now;

                Rigidbody rb = __instance.GetComponent<Rigidbody>();
                if (rb == null || rb.isKinematic)
                    return;

                if (!CanAuthorBodyPhysics(runtime, rb)) return;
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
