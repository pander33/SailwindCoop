using System;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public static class SleepPatches
    {
        private static SleepAddress _input;
        internal static bool NativeOnsenGuardReady { get; private set; }

        public static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            Install(harmony, hooks, typeof(global::Sleep), "FallAsleep", Type.EmptyTypes, nameof(PreFallAsleep), null);
            Install(harmony, hooks, typeof(global::Sleep), "WakeUp", Type.EmptyTypes, nameof(PreWakeUp), null);
            Install(harmony, hooks, typeof(global::Sleep), "LeaveBed", Type.EmptyTypes, nameof(PreLeaveBed), nameof(PostLeaveBed));
            hooks.Install(typeof(global::Sleep), "Update", Type.EmptyTypes, target => harmony.Patch(target,
                prefix: Callback(nameof(PreSleepLoop)), finalizer: Callback(nameof(EndSleepLoop))));
            hooks.Install(typeof(Tavern), "ClickSleepButton", Type.EmptyTypes, target => harmony.Patch(target,
                prefix: Callback(nameof(PreTavern)), postfix: Callback(nameof(PostInput)), finalizer: Callback(nameof(FinishInput))));
            bool entrance = Install(harmony, hooks, typeof(GPButtonOnsenEntrance), "OnActivate", Type.EmptyTypes, nameof(PreEntrance), nameof(PostEntrance));
            bool exit = Install(harmony, hooks, typeof(OnsenExitTrigger), "OnTriggerEnter", new[] { typeof(Collider) }, nameof(PreOnsenExit), nameof(PostOnsenExit));
            NativeOnsenGuardReady = entrance && exit;
            Install(harmony, hooks, typeof(PlayerNeeds), "LateUpdate", Type.EmptyTypes, nameof(PreNeeds), nameof(PostNeeds));
            Install(harmony, hooks, typeof(BoatDamage), "Impact", new[] { typeof(Collider), typeof(float) }, nameof(PreBoatHarm), nameof(PostImpact));
            Install(harmony, hooks, typeof(BoatDamage), "Overflow", new[] { typeof(float) }, nameof(PreBoatHarm), nameof(PostOverflow));
            Install(harmony, hooks, typeof(BoatImpactSounds), "Impact", new[] { typeof(Collision) }, null, nameof(PostStrongImpact));
            Install(harmony, hooks, typeof(BoatImpactSounds), "IsScraping", new[] { typeof(Transform) }, null, nameof(PostScrape));
            hooks.Inspect(typeof(GPButtonBed), "GPButtonBed", "OnActivate", Type.EmptyTypes, null);
            hooks.Inspect(typeof(GPButtonTavernSleep), "GPButtonTavernSleep", "OnActivate", Type.EmptyTypes, null);
            hooks.Inspect(typeof(ShipItemBed), "ShipItemBed", "OnAltActivate", Type.EmptyTypes, null);
            PatchHealth.Report("Sleep", hooks);
            Plugin.Logger.LogInfo("[SleepPatches] " + hooks.Detail);
        }

        private static bool Install(Harmony harmony, PatchHookCatalog hooks, Type type, string method,
            Type[] args, string prefix, string postfix)
        {
            return hooks.Install(type, method, args, target => harmony.Patch(target,
                prefix: prefix == null ? null : Callback(prefix), postfix: postfix == null ? null : Callback(postfix)));
        }

        private static HarmonyMethod Callback(string name)
            => new HarmonyMethod(typeof(SleepPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));

        private static bool Active => SleepSync.Instance?.Connected == true && !SleepSync.Instance.Applying;
        private static bool PreNeeds(PlayerNeeds __instance, out SleepSync.NeedsSnapshot __state)
        {
            __state = default(SleepSync.NeedsSnapshot);
            try
            {
                if (RecoveryPatches.PassingOutInPlace)
                    return false;
                if (Active && CoopBehaviour.Instance?.WorldGameplayPaused != true &&
                    SleepSync.Instance.AdjustsNeeds && !__instance.godMode && GameState.playing &&
                    !GameState.recovering && GameState.currentShipyard == null &&
                    !(EconomyUI.instance.uiActive && !Debugger.buildDebugModeOn) && !__instance.applyOverride)
                    __state = new SleepSync.NeedsSnapshot
                    {
                        Captured = true, Sleep = PlayerNeeds.sleep, Debt = PlayerNeeds.sleepDebt,
                        Food = PlayerNeeds.food, FoodDebt = PlayerNeeds.foodDebt, Water = PlayerNeeds.water,
                        Protein = PlayerNeeds.protein, Vitamins = PlayerNeeds.vitamins
                    };
            }
            catch (Exception error) { Warn(nameof(PreNeeds), error); }
            return true;
        }

        private static void PostNeeds(SleepSync.NeedsSnapshot __state)
        {
            try { if (__state.Captured && Active) SleepSync.Instance.AdjustNeeds(__state); }
            catch (Exception error) { Warn(nameof(PostNeeds), error); }
        }

        private static bool PreFallAsleep()
        {
            try
            {
                if (!Active) return true;
                SleepSync.Instance.FallAsleep(_input);
            }
            catch (Exception error) { Warn(nameof(PreFallAsleep), error); }
            return false;
        }

        private static bool PreWakeUp()
        {
            try
            {
                return !Active || !SleepSync.Instance.OwnsSleep;
            }
            catch (Exception error) { Warn(nameof(PreWakeUp), error); }
            return false;
        }

        /// <summary>A rested player lying in a shared sleep is not asleep for the game, so any key
        /// would take him out of bed with the screen still dark.</summary>
        private static bool PreLeaveBed()
        {
            try
            {
                if (Active && _inSleepLoop && SleepSync.Instance.BlockBedInput)
                    return false;
            }
            catch (Exception error) { Warn(nameof(PreLeaveBed), error); }
            return true;
        }

        private static void PostLeaveBed()
        {
            try { if (Active && GameState.inBed == null) SleepSync.Instance.LeftBed(_inSleepLoop); }
            catch (Exception error) { Warn(nameof(PostLeaveBed), error); }
        }

        // Keep the native sleep loop from forcing a player out of bed mid-fade.
        private static bool _inSleepLoop;
        private static void PreSleepLoop() { _inSleepLoop = true; }
        private static Exception EndSleepLoop(Exception __exception) { _inSleepLoop = false; return __exception; }

        // The game wakes its own sleeper from a hit that did damage and from water coming over the
        // side. A player asleep alone is not asleep for the game, so the host passes these on.
        private static void PreBoatHarm(BoatDamage __instance, out Vector2 __state)
        {
            __state = Vector2.zero;
            try { if (Active) __state = new Vector2(__instance.hullDamage, __instance.waterLevel); }
            catch (Exception error) { Warn(nameof(PreBoatHarm), error); }
        }

        private static void PostImpact(BoatDamage __instance, Vector2 __state)
        {
            try
            {
                if (!Active) return;
                if (__instance.hullDamage > __state.x) SleepSync.Instance.BoatAlarm(__instance.transform);
            }
            catch (Exception error) { Warn(nameof(PostImpact), error); }
        }

        private static void PostOverflow(BoatDamage __instance, Vector2 __state)
        {
            try
            {
                if (Active && __instance.waterLevel > __state.y && __instance.waterLevel > 0.1f)
                    SleepSync.Instance.BoatAlarm(__instance.transform);
            }
            catch (Exception error) { Warn(nameof(PostOverflow), error); }
        }

        // The game also wakes its sleeper when the hull strikes hard or drags over the bottom, neither of
        // which has to do damage. It ignores hits of a hull the local player is not aboard; the leader must not.
        private static void PostStrongImpact(BoatImpactSounds __instance, Collision __0, float ___strongImpactTreshold)
        {
            try
            {
                if (Active && __0 != null && __0.relativeVelocity.magnitude >= ___strongImpactTreshold)
                    SleepSync.Instance.ImpactAlarm(__instance.transform.parent);
            }
            catch (Exception error) { Warn(nameof(PostStrongImpact), error); }
        }

        private const float ScrapeSpeed = 0.3f;
        private static void PostScrape(Collider __result, Rigidbody ___boat)
        {
            try
            {
                if ((object)__result == null || !Active || ___boat == null) return;
                // A managed follower's Rigidbody exposes presentation speed scaled for its LOCAL
                // clock. Compare the native velocity of the exact rendered packet, not live EnvState.
                var coop = CoopBehaviour.Instance;
                if (___boat.isKinematic && coop?.Boats?.TryGetRenderedPhysicalVelocity(___boat, out Vector3 physical) == true)
                {
                    if (physical.sqrMagnitude > ScrapeSpeed * ScrapeSpeed) SleepSync.Instance.GroundingAlarm(___boat.transform);
                    return;
                }
                float speed = ScrapeSpeed * (___boat.isKinematic ? coop?.Env?.LeaderPhysicsRate ?? 1f : 1f);
                if (___boat.velocity.sqrMagnitude > speed * speed) SleepSync.Instance.GroundingAlarm(___boat.transform);
            }
            catch (Exception error) { Warn(nameof(PostScrape), error); }
        }

        private static void PreTavern(Tavern __instance)
        {
            try { if (Active) _input = SleepSync.AddressFor(__instance.transform, SleepSource.Tavern); }
            catch (Exception error) { Warn(nameof(PreTavern), error); }
        }

        private static void PostInput()
        {
            try { _input = null; }
            catch (Exception error) { Warn(nameof(PostInput), error); }
        }

        private static Exception FinishInput(Exception __exception)
        {
            try { _input = null; }
            catch (Exception error) { Warn(nameof(FinishInput), error); }
            return __exception;
        }

        private static bool PreEntrance(GPButtonOnsenEntrance __instance, out bool __state)
        {
            __state = false;
            var dedicated = CoopBehaviour.Instance?.Dedicated;
            bool serverOwned = SessionGateway.IsDedicatedActive && dedicated?.RequiresNativeOnsen == true;
            try
            {
                if (serverOwned)
                {
                    if (__instance?.cols != null && !__instance.cols.activeSelf)
                        NotificationUi.instance?.ShowNotification("Hot springs are already open.");
                    else
                        dedicated.RequestNativeOnsen(__instance);
                    return false;
                }
                if (Active && __instance != null && __instance.cols != null)
                {
                    if (!__instance.cols.activeSelf)
                    {
                        SleepSync.Instance.MarkEntranceSignOpen(__instance);
                        if (NotificationUi.instance != null)
                            NotificationUi.instance.ShowNotification("Hot springs are already open");
                        return false;
                    }
                    __state = true;
                }
            }
            catch (Exception error) { Warn(nameof(PreEntrance), error); }
            return !serverOwned;
        }

        private static void PostEntrance(GPButtonOnsenEntrance __instance, bool __state, bool __runOriginal)
        {
            if (!__runOriginal) return;
            try
            {
                if (Active && __state && __instance != null && __instance.cols != null && !__instance.cols.activeSelf)
                    SleepSync.Instance.EntranceCommitted(__instance);
            }
            catch (Exception error) { Warn(nameof(PostEntrance), error); }
        }

        private static void PreOnsenExit(OnsenExitTrigger __instance, out bool __state)
        {
            __state = false;
            try { if (Active && __instance != null && __instance.cols != null) __state = __instance.cols.activeSelf; }
            catch (Exception error) { Warn(nameof(PreOnsenExit), error); }
        }

        private static void PostOnsenExit(OnsenExitTrigger __instance, bool __state)
        {
            try
            {
                // Native local egress remains safe but may not turn into a
                // free worldwide purchase on an authoritative Dedicated world.
                if (SessionGateway.IsDedicatedActive && CoopBehaviour.Instance?.Dedicated?.RequiresNativeOnsen == true)
                    return;
                if (Active && __state && __instance != null && __instance.cols != null && !__instance.cols.activeSelf)
                    SleepSync.Instance.EntranceCommittedByCols(__instance.cols);
            }
            catch (Exception error) { Warn(nameof(PostOnsenExit), error); }
        }

        private static void Warn(string site, Exception error)
            => Plugin.Logger.LogWarning("[SleepPatches] " + site + " session=" + (CoopBehaviour.Instance?.Dedicated?.State.ToString() ?? "Solo") + ": " + error);
    }
}
