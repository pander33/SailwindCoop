using System;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Harmony patches capturing local player action sounds (drinking, eating loop, pipe exhale,
    /// elixir consumption, liquid pouring) and forwarding them to <see cref="PlayerActionSoundSync"/>.
    /// </summary>
    public static class PlayerSoundPatches
    {
        private const float LoopKeepaliveSec = 3.5f;
        private const float BroomSweepMinIntervalSec = 0.35f;
        private static readonly FieldInfo EatAudioField = AccessTools.Field(typeof(MouthCol), "eatAudio");
        private static readonly Type AxeType = typeof(ShipItem).Assembly.GetType("ShipItemAxe");
        private static readonly FieldInfo AxeSwingingBackField = AxeType != null ? AccessTools.Field(AxeType, "swingingBack") : null;
        private static readonly FieldInfo StoveCurrentFuelField = AccessTools.Field(typeof(StoveFuelTrigger), "currentFuel");
        private static readonly FieldInfo MissionListActiveField = AccessTools.Field(typeof(MissionListUI), "UIActive");
        private static readonly FieldInfo MissionPortDudeField = AccessTools.Field(typeof(MissionListUI), "currentPortDude");
        private static readonly FieldInfo EconomyUiActiveField = AccessTools.Field(typeof(EconomyUI), "uiActive");
        private static bool _wasEating;
        private static float _nextEatKeepaliveAt;
        private static bool _mouthUpdateWarned;
        private static bool _inLocalChop;
        private static bool _inMissionRefresh;
        private static float _lastBroomSweepAt = -1f;

        private struct LightToggleState
        {
            public bool Active;
            public bool WasOn;
        }

        public static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            TryPatch(harmony, hooks, typeof(MouthCol), "PlayDrinkSound", Type.EmptyTypes, postfixName: nameof(PostDrinkSound));
            TryPatch(harmony, hooks, typeof(MouthCol), "Update", Type.EmptyTypes, postfixName: nameof(PostMouthUpdate));
            TryPatch(harmony, hooks, typeof(PipeExhaleEffect), "Exhale", new[] { typeof(float) }, postfixName: nameof(PostPipeExhale));
            TryPatch(harmony, hooks, typeof(ShipItemElixir), "OnAltActivate", Type.EmptyTypes,
                prefixName: nameof(PreElixirAltActivate), postfixName: nameof(PostElixirAltActivate));
            TryPatch(harmony, hooks, typeof(ShipItemRandomElixir), "OnAltActivate", Type.EmptyTypes,
                prefixName: nameof(PreElixirAltActivate), postfixName: nameof(PostElixirAltActivate));
            TryPatch(harmony, hooks, typeof(UISoundPlayer), "PlayLiquidPourSound", Type.EmptyTypes, postfixName: nameof(PostLiquidPour));
            if (AxeType != null)
            {
                TryPatch(harmony, hooks, AxeType, "OnAltHeld", Type.EmptyTypes,
                    prefixName: nameof(PreAxeAltHeld), postfixName: nameof(PostAxeAltHeld));
                TryPatch(harmony, hooks, AxeType, "ChopItem", new[] { typeof(ShipItem) },
                    prefixName: nameof(PreAxeChop), finalizerName: nameof(FinalAxeChop));
            }
            TryPatch(harmony, hooks, typeof(ShipItem), "DestroyItem", Type.EmptyTypes, finalizerName: nameof(FinalItemDestroy));
            TryPatch(harmony, hooks, typeof(ShipItemKnife), "CutFood", new[] { typeof(FoodState) }, postfixName: nameof(PostCutFood));
            TryPatch(harmony, hooks, typeof(ShipItemTobaccoPack), "CutPack", Type.EmptyTypes, postfixName: nameof(PostCutPack));
            TryPatch(harmony, hooks, typeof(ShipItemLight), "OnAltActivate", Type.EmptyTypes,
                prefixName: nameof(PreLightAltActivate), postfixName: nameof(PostLightAltActivate));
            TryPatch(harmony, hooks, typeof(StoveFuelTrigger), "InsertFuel", new[] { typeof(ShipItem) },
                prefixName: nameof(PreInsertFuel), postfixName: nameof(PostInsertFuel));
            TryPatch(harmony, hooks, typeof(ShipItemScroll), "OnPickup", Type.EmptyTypes, postfixName: nameof(PostScrollOpen));
            TryPatch(harmony, hooks, typeof(ShipItemScroll), "OnDrop", Type.EmptyTypes, postfixName: nameof(PostScrollClose));
            TryPatch(harmony, hooks, typeof(ShipItemScroll), "FlipPage", new[] { typeof(int) }, postfixName: nameof(PostScrollRustle));
            TryPatch(harmony, hooks, typeof(ShipItemFoldable), "OnAltActivate", Type.EmptyTypes,
                prefixName: nameof(PreFoldableSound), postfixName: nameof(PostFoldableSound));
            TryPatch(harmony, hooks, typeof(MissionListUI), "RefreshList", Type.EmptyTypes,
                prefixName: nameof(PreMissionRefresh), finalizerName: nameof(FinalMissionRefresh));
            TryPatch(harmony, hooks, typeof(MissionListUI), "DisplayMissions", new[] { typeof(Mission[]) },
                prefixName: nameof(PreMissionWasOpen), postfixName: nameof(PostConditionalOpen));
            TryPatch(harmony, hooks, typeof(MissionListUI), "HideUI", Type.EmptyTypes,
                prefixName: nameof(PreMissionWasOpen), postfixName: nameof(PostConditionalClose));
            TryPatch(harmony, hooks, typeof(MissionListUI), "DisablePortMissionUI", Type.EmptyTypes,
                prefixName: nameof(PrePortMissionWasOpen), postfixName: nameof(PostConditionalClose));
            TryPatch(harmony, hooks, typeof(MissionListUI), "ChangePage", new[] { typeof(int) }, postfixName: nameof(PostParchmentRustle));
            TryPatch(harmony, hooks, typeof(MissionListUI), "ResetPage", Type.EmptyTypes, postfixName: nameof(PostParchmentRustle));
            TryPatch(harmony, hooks, typeof(MissionDetailsUI), "ClickMap", Type.EmptyTypes, postfixName: nameof(PostParchmentRustle));
            TryPatch(harmony, hooks, typeof(MissionDetailsUI), "InsertMissionData", new[] { typeof(Mission) }, postfixName: nameof(PostParchmentRustle));
            TryPatch(harmony, hooks, typeof(EconomyUI), "OpenUI", new[] { typeof(IslandMarket) },
                prefixName: nameof(PreEconomyWasOpen), postfixName: nameof(PostConditionalOpen));
            TryPatch(harmony, hooks, typeof(EconomyUI), "CloseUI", Type.EmptyTypes,
                prefixName: nameof(PreEconomyWasOpen), postfixName: nameof(PostConditionalClose));
            TryPatch(harmony, hooks, typeof(EconomyUI), "ChangeListPage", new[] { typeof(int) }, postfixName: nameof(PostParchmentRustle));
            TryPatch(harmony, hooks, typeof(MasterPainter), "PaintObject",
                new[] { typeof(CleanableObject), typeof(Vector2), typeof(Texture) }, postfixName: nameof(PostPaintObject));
            TryPatch(harmony, hooks, typeof(GPButtonRopeWinch), "OnActivate", new[] { typeof(GoPointer) }, postfixName: nameof(PostGearGrab));
            TryPatch(harmony, hooks, typeof(GPButtonSteeringWheel), "OnActivate", new[] { typeof(GoPointer) }, postfixName: nameof(PostGearGrab));
            PatchHealth.Report("PlayerSounds", hooks);
            Plugin.Logger.LogInfo("[PlayerSoundPatches] " + hooks.Detail);
        }

        internal static void Reset()
        {
            _wasEating = false;
            _nextEatKeepaliveAt = 0f;
            _mouthUpdateWarned = false;
            _inLocalChop = false;
            _inMissionRefresh = false;
            _lastBroomSweepAt = -1f;
        }

        private static bool TryPatch(Harmony harmony, PatchHookCatalog hooks,
            Type type, string method, Type[] args, string prefixName = null, string postfixName = null, string finalizerName = null)
        {
            bool ok = hooks.Install(type, method, args, target =>
            {
                HarmonyMethod prefix = prefixName == null ? null : Callback(prefixName);
                HarmonyMethod postfix = postfixName == null ? null : Callback(postfixName);
                HarmonyMethod finalizer = finalizerName == null ? null : Callback(finalizerName);
                harmony.Patch(target, prefix: prefix, postfix: postfix, finalizer: finalizer);
            });
            if (!ok) WarnPatch("[PlayerSoundPatches] role=initializing required hook " +
                PatchHookCatalog.Signature(type.Name, method, args) +
                " missing/failed; " + hooks.Detail);
            return ok;
        }

        private static HarmonyMethod Callback(string name)
        {
            var method = typeof(PlayerSoundPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
            if (method == null) throw new MissingMethodException(typeof(PlayerSoundPatches).Name, name);
            return new HarmonyMethod(method);
        }

        private static void WarnPatch(string message)
        {
            try { Plugin.Logger?.LogWarning(message); } catch { }
        }

        private static void PostDrinkSound()
        {
            try
            {
                PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.Drink);
            }
            catch (Exception e)
            {
                WarnPatch("[PlayerSoundPatches] PostDrinkSound: " + e.Message);
            }
        }

        private static void PostMouthUpdate(MouthCol __instance)
        {
            try
            {
                if (__instance == null || CoopBehaviour.Instance?.PlayingCoop != true)
                {
                    _wasEating = false;
                    return;
                }
                if (EatAudioField == null) return;
                var eatAudio = EatAudioField.GetValue(__instance) as AudioSource;
                bool eating = eatAudio != null && eatAudio.isPlaying;
                float now = Time.unscaledTime;
                if (!eating)
                {
                    _nextEatKeepaliveAt = 0f;
                    if (!_wasEating) return;
                    _wasEating = false;
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.EatLoop, 0);
                    return;
                }
                if (!_wasEating || now >= _nextEatKeepaliveAt)
                {
                    _wasEating = true;
                    _nextEatKeepaliveAt = now + LoopKeepaliveSec;
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.EatLoop, 1);
                }
            }
            catch (Exception e)
            {
                if (!_mouthUpdateWarned)
                {
                    _mouthUpdateWarned = true;
                    WarnPatch("[PlayerSoundPatches] PostMouthUpdate: " + e.Message);
                }
            }
        }

        private static void PostPipeExhale(float __0)
        {
            try
            {
                float scaled = float.IsNaN(__0) || float.IsInfinity(__0) ? 0f : __0 * 25f;
                byte param = (byte)Mathf.Clamp(Mathf.RoundToInt(scaled), 1, 255);
                PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.PipeExhale, 0, param);
            }
            catch (Exception e)
            {
                WarnPatch("[PlayerSoundPatches] PostPipeExhale: " + e.Message);
            }
        }

        private static void PreElixirAltActivate(ShipItem __instance, out bool __state)
        {
            __state = false;
            try
            {
                __state = __instance != null && __instance.sold && !InteractionContext.Suppressed;
            }
            catch (Exception e)
            {
                WarnPatch("[PlayerSoundPatches] PreElixirAltActivate: " + e.Message);
            }
        }

        private static void PostElixirAltActivate(bool __state)
        {
            try
            {
                if (__state)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.Elixir);
            }
            catch (Exception e)
            {
                WarnPatch("[PlayerSoundPatches] PostElixirAltActivate: " + e.Message);
            }
        }

        private static void PostLiquidPour()
        {
            try
            {
                if (CoopBehaviour.Instance?.PlayingCoop == true &&
                    !InteractionContext.Suppressed &&
                    ItemSync.Instance?.LocalHeldItem is ShipItemBottle)
                {
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.Pour);
                }
            }
            catch (Exception e)
            {
                WarnPatch("[PlayerSoundPatches] PostLiquidPour: " + e.Message);
            }
        }

        private static void PreAxeAltHeld(ShipItem __instance, out bool __state)
        {
            __state = false;
            try
            {
                if (__instance != null && AxeSwingingBackField != null)
                    __state = (bool)AxeSwingingBackField.GetValue(__instance);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PreAxeAltHeld: " + e.Message); }
        }

        private static void PostAxeAltHeld(ShipItem __instance, bool __state)
        {
            try
            {
                if (__instance == null || !__instance.sold || __instance.held == null ||
                    AxeSwingingBackField == null || InteractionContext.Suppressed || !InteractionContext.HasInput)
                    return;
                bool cur = (bool)AxeSwingingBackField.GetValue(__instance);
                if (cur && !__state)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.AxeSwing);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostAxeAltHeld: " + e.Message); }
        }

        private static void PreAxeChop()
        {
            try
            {
                _inLocalChop = !InteractionContext.Suppressed && InteractionContext.HasInput &&
                               CoopBehaviour.Instance?.PlayingCoop == true;
            }
            catch { _inLocalChop = false; }
        }

        private static Exception FinalAxeChop(Exception __exception)
        {
            _inLocalChop = false;
            return __exception;
        }

        private static Exception FinalItemDestroy(Exception __exception)
        {
            try
            {
                if (_inLocalChop)
                {
                    _inLocalChop = false;
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.AxeBreak);
                }
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] FinalItemDestroy: " + e.Message); }
            return __exception;
        }

        private static void PostCutFood(FoodState __0)
        {
            try
            {
                if (__0 != null && __0.slicePrefabIndex != 0 &&
                    !InteractionContext.Suppressed && InteractionContext.HasInput)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.KnifeCut);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostCutFood: " + e.Message); }
        }

        private static void PostCutPack(ShipItem __instance)
        {
            try
            {
                if (__instance != null && __instance.sold &&
                    !InteractionContext.Suppressed && InteractionContext.HasInput)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.KnifeCut);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostCutPack: " + e.Message); }
        }

        private static void PreLightAltActivate(ShipItem __instance, out LightToggleState __state)
        {
            __state = default(LightToggleState);
            try
            {
                if (__instance != null)
                {
                    __state.Active = __instance.sold && !InteractionContext.Suppressed && InteractionContext.HasInput;
                    __state.WasOn = __instance.amount >= 1f;
                }
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PreLightAltActivate: " + e.Message); }
        }

        private static void PostLightAltActivate(ShipItem __instance, LightToggleState __state)
        {
            try
            {
                if (!__state.Active || __instance == null) return;
                bool nowOn = __instance.amount >= 1f;
                if (nowOn != __state.WasOn)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.LightSpark, 0, (byte)(nowOn ? 1 : 0));
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostLightAltActivate: " + e.Message); }
        }

        private static void PreInsertFuel(StoveFuelTrigger __instance, out int __state)
        {
            __state = -1;
            try
            {
                if (__instance != null && StoveCurrentFuelField != null)
                    __state = (int)StoveCurrentFuelField.GetValue(__instance);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PreInsertFuel: " + e.Message); }
        }

        private static void PostInsertFuel(StoveFuelTrigger __instance, ShipItem __0, int __state)
        {
            try
            {
                if (__instance == null || __state < 0 || StoveCurrentFuelField == null ||
                    CoopBehaviour.Instance?.PlayingCoop != true || GameState.justStarted || InteractionContext.Suppressed)
                    return;
                if (PlayerActionSoundSync.Instance?.WasRecentlyHeldLocally(__0) != true)
                    return;
                int after = (int)StoveCurrentFuelField.GetValue(__instance);
                if (after > __state)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.LightSpark, 0, 2);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostInsertFuel: " + e.Message); }
        }

        private static bool CanSendLocalUiAudio()
        {
            var coop = CoopBehaviour.Instance;
            return coop != null && coop.PlayingCoop && !GameState.justStarted && !Time.inFixedTimeStep &&
                   !_inMissionRefresh && !InteractionContext.Suppressed && !coop.CoopMenuOpen &&
                   coop.GameMenu?.WorldMenuOpen != true;
        }

        private static void PostScrollOpen(ShipItemScroll __instance)
        {
            try
            {
                if (__instance != null && __instance.sold && !InteractionContext.Suppressed && InteractionContext.HasInput)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.ParchmentOpen);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostScrollOpen: " + e.Message); }
        }

        private static void PostScrollClose(ShipItemScroll __instance)
        {
            try
            {
                if (__instance != null && __instance.sold && !InteractionContext.Suppressed && InteractionContext.HasInput)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.ParchmentClose);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostScrollClose: " + e.Message); }
        }

        private static void PostScrollRustle(ShipItemScroll __instance)
        {
            try
            {
                if (__instance != null && __instance.sold && !InteractionContext.Suppressed && InteractionContext.HasInput)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.ParchmentRustle);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostScrollRustle: " + e.Message); }
        }

        private static void PreFoldableSound(ShipItemFoldable __instance, out Mesh __state)
        {
            __state = null;
            try
            {
                if (__instance != null)
                    __state = __instance.GetComponent<MeshFilter>()?.sharedMesh;
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PreFoldableSound: " + e.Message); }
        }

        private static void PostFoldableSound(ShipItemFoldable __instance, Mesh __state)
        {
            try
            {
                if (__instance == null || !__instance.sold || InteractionContext.Suppressed || !InteractionContext.HasInput)
                    return;
                Mesh after = __instance.GetComponent<MeshFilter>()?.sharedMesh;
                if (!ReferenceEquals(__state, after))
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.ParchmentRustle);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostFoldableSound: " + e.Message); }
        }

        private static void PreMissionWasOpen(MissionListUI __instance, out bool __state)
        {
            __state = false;
            try
            {
                if (__instance != null && MissionListActiveField != null)
                    __state = (bool)MissionListActiveField.GetValue(__instance);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PreMissionWasOpen: " + e.Message); }
        }

        private static void PrePortMissionWasOpen(MissionListUI __instance, out bool __state)
        {
            __state = false;
            try
            {
                if (__instance != null && MissionPortDudeField != null)
                    __state = MissionPortDudeField.GetValue(__instance) != null;
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PrePortMissionWasOpen: " + e.Message); }
        }

        private static void PreEconomyWasOpen(EconomyUI __instance, out bool __state)
        {
            __state = false;
            try
            {
                if (__instance != null && EconomyUiActiveField != null)
                    __state = (bool)EconomyUiActiveField.GetValue(__instance);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PreEconomyWasOpen: " + e.Message); }
        }

        private static void PreMissionRefresh()
        {
            _inMissionRefresh = true;
        }

        private static Exception FinalMissionRefresh(Exception __exception)
        {
            _inMissionRefresh = false;
            return __exception;
        }

        private static void PostParchmentRustle()
        {
            try { if (CanSendLocalUiAudio()) PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.ParchmentRustle); }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostParchmentRustle: " + e.Message); }
        }

        private static void PostConditionalOpen(bool __state)
        {
            try { if (!__state && CanSendLocalUiAudio()) PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.ParchmentOpen); }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostConditionalOpen: " + e.Message); }
        }

        private static void PostConditionalClose(bool __state)
        {
            try { if (__state && CanSendLocalUiAudio()) PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.ParchmentClose); }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostConditionalClose: " + e.Message); }
        }

        private static void PostPaintObject()
        {
            try
            {
                if (CoopBehaviour.Instance?.PlayingCoop != true || InteractionContext.Suppressed || !InteractionContext.HasInput)
                    return;
                if (!(ItemSync.Instance?.LocalHeldItem is ShipItemBroom)) return;
                float now = Time.unscaledTime;
                if (_lastBroomSweepAt >= 0f && now - _lastBroomSweepAt < BroomSweepMinIntervalSec) return;
                _lastBroomSweepAt = now;
                PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.BroomSweep);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostPaintObject: " + e.Message); }
        }

        private static void PostGearGrab()
        {
            try
            {
                if (!InteractionContext.Suppressed && InteractionContext.HasInput)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.GearGrab, 0, 0);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostGearGrab: " + e.Message); }
        }
    }
}
