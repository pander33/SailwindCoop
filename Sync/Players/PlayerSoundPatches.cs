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
        private static readonly AccessTools.FieldRef<MouthCol, AudioSource> EatAudioRef = InitSoundFieldRef<MouthCol, AudioSource>("eatAudio");
        private static readonly AccessTools.FieldRef<StoveFuelTrigger, int> StoveCurrentFuelRef = InitSoundFieldRef<StoveFuelTrigger, int>("currentFuel");
        private static readonly AccessTools.FieldRef<MissionListUI, bool> MissionListActiveRef = InitSoundFieldRef<MissionListUI, bool>("UIActive");
        private static readonly AccessTools.FieldRef<MissionListUI, PortDude> MissionPortDudeRef = InitSoundFieldRef<MissionListUI, PortDude>("currentPortDude");
        private static readonly AccessTools.FieldRef<EconomyUI, bool> EconomyUiActiveRef = InitSoundFieldRef<EconomyUI, bool>("uiActive");
        private static readonly AccessTools.FieldRef<ShipItemOar, bool> OarIsRowingRef = InitSoundFieldRef<ShipItemOar, bool>("isRowing");
        private static readonly AccessTools.FieldRef<ShipItemOar, float> OarRowProgressRef = InitSoundFieldRef<ShipItemOar, float>("rowProgress");
        private static readonly AccessTools.FieldRef<ShipItemHammer, bool> HammerSwingingBackRef = InitSoundFieldRef<ShipItemHammer, bool>("swingingBack");

        private static AccessTools.FieldRef<T, TField> InitSoundFieldRef<T, TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, TField>(name); }
            catch { return null; }
        }

        private static readonly FieldInfo EatAudioField = AccessTools.Field(typeof(MouthCol), "eatAudio");
        private static readonly Type AxeType = typeof(ShipItem).Assembly.GetType("ShipItemAxe");
        private static readonly FieldInfo AxeSwingingBackField = AxeType != null ? AccessTools.Field(AxeType, "swingingBack") : null;
        private static readonly Func<ShipItem, bool> AxeSwingingBackGetter = InitAxeSwingingBackGetter();
        private static readonly FieldInfo StoveCurrentFuelField = AccessTools.Field(typeof(StoveFuelTrigger), "currentFuel");
        private static readonly FieldInfo MissionListActiveField = AccessTools.Field(typeof(MissionListUI), "UIActive");
        private static readonly FieldInfo MissionPortDudeField = AccessTools.Field(typeof(MissionListUI), "currentPortDude");
        private static readonly FieldInfo EconomyUiActiveField = AccessTools.Field(typeof(EconomyUI), "uiActive");
        private static readonly FieldInfo OarIsRowingField = AccessTools.Field(typeof(ShipItemOar), "isRowing");
        private static readonly FieldInfo OarRowProgressField = AccessTools.Field(typeof(ShipItemOar), "rowProgress");
        private static readonly FieldInfo HammerSwingingBackField = AccessTools.Field(typeof(ShipItemHammer), "swingingBack");

        private static Func<ShipItem, bool> InitAxeSwingingBackGetter()
        {
            if (AxeType == null || AxeSwingingBackField == null) return null;
            try
            {
                var p = System.Linq.Expressions.Expression.Parameter(typeof(ShipItem), "item");
                var cast = System.Linq.Expressions.Expression.Convert(p, AxeType);
                var field = System.Linq.Expressions.Expression.Field(cast, AxeSwingingBackField);
                return System.Linq.Expressions.Expression.Lambda<Func<ShipItem, bool>>(field, p).Compile();
            }
            catch { return null; }
        }
        private static bool _wasEating;
        private static float _nextEatKeepaliveAt;
        private static bool _mouthUpdateWarned;
        private static bool _inLocalChop;
        private static bool _inMissionRefresh;
        private static float _lastBroomSweepAt = -1f;
        private static float _lastOarRowAt = -1f;
        private static float _lastOarRowActiveAt = -1f;
        private static float _lastOarRowProgress;
        private static ShipItemOar _lastOarInstance;

        private struct MoveStartState
        {
            public bool Valid;
            public Vector3 Position;
        }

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
            TryPatch(harmony, hooks, typeof(BilgePump), "OnActivate", new[] { typeof(GoPointer) }, postfixName: nameof(PostGearGrab));
            TryPatch(harmony, hooks, typeof(ShipItemOar), "OnAltHeld", Type.EmptyTypes, postfixName: nameof(PostOarAltHeld));
            TryPatch(harmony, hooks, typeof(ShipItemHammer), "OnAltHeld", Type.EmptyTypes,
                prefixName: nameof(PreHammerAltHeld), postfixName: nameof(PostHammerAltHeld));
            TryPatch(harmony, hooks, typeof(ShipItemHammer), "NailItem", new[] { typeof(ShipItem) },
                prefixName: nameof(PreHammerNailItem), postfixName: nameof(PostHammerNailItem));
            TryPatch(harmony, hooks, typeof(ShipItemHammer), "OnAltActivate", Type.EmptyTypes,
                prefixName: nameof(PreHammerAltActivate), postfixName: nameof(PostHammerAltActivate));
            TryPatch(harmony, hooks, typeof(HullDamageButton), "OnItemClick", new[] { typeof(PickupableItem) },
                prefixName: nameof(PreHullOakum), postfixName: nameof(PostHullOakum));
            TryPatch(harmony, hooks, typeof(ShipItemOakum), "OnAltActivate", Type.EmptyTypes,
                prefixName: nameof(PreOakumActivate), postfixName: nameof(PostOakumActivate));
            TryPatch(harmony, hooks, typeof(GPButtonRatlines), "OnActivateHit", new[] { typeof(RaycastHit) },
                prefixName: nameof(PreRatlinesActivate), postfixName: nameof(PostRatlinesActivate));
            TryPatch(harmony, hooks, typeof(BoatLadder), "OnActivate", Type.EmptyTypes,
                prefixName: nameof(PreBoatLadderActivate), postfixName: nameof(PostBoatLadderActivate));
            TryPatch(harmony, hooks, typeof(MapTableCamera), "EnableMapCam",
                new[] { typeof(ShipItem), typeof(PickupableItem), typeof(int) }, postfixName: nameof(PostMapCamEnable));
            TryPatch(harmony, hooks, typeof(MapTableCamera), "DisableMapCam", Type.EmptyTypes,
                prefixName: nameof(PreMapCamDisable), postfixName: nameof(PostMapCamDisable));
            PatchHealth.Report("Player sounds", hooks);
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
            _lastOarRowAt = -1f;
            _lastOarRowActiveAt = -1f;
            _lastOarRowProgress = 0f;
            _lastOarInstance = null;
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

        private static bool HasLocalOrCoopSink()
        {
            var cb = CoopBehaviour.Instance;
            return cb != null && (cb.PlayingCoop || cb.Players?.LocalAvatarObject() != null);
        }

        private static void PostMouthUpdate(MouthCol __instance)
        {
            try
            {
                if (__instance == null || !HasLocalOrCoopSink())
                {
                    if (_wasEating)
                    {
                        _wasEating = false;
                        _nextEatKeepaliveAt = 0f;
                        CoopBehaviour.Instance?.Players?.NotifyLocalActionVisual(PlayerSoundKind.EatLoop, 0);
                    }
                    return;
                }
                if (EatAudioRef == null && EatAudioField == null) return;
                var eatAudio = EatAudioRef != null ? EatAudioRef(__instance) : EatAudioField.GetValue(__instance) as AudioSource;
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
                if (HasLocalOrCoopSink() &&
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
                if (__instance != null)
                {
                    if (AxeSwingingBackGetter != null) __state = AxeSwingingBackGetter(__instance);
                    else if (AxeSwingingBackField != null) __state = (bool)AxeSwingingBackField.GetValue(__instance);
                }
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PreAxeAltHeld: " + e.Message); }
        }

        private static void PostAxeAltHeld(ShipItem __instance, bool __state)
        {
            try
            {
                if (__instance == null || !__instance.sold || __instance.held == null ||
                    (AxeSwingingBackGetter == null && AxeSwingingBackField == null) ||
                    InteractionContext.Suppressed || !InteractionContext.HasInput)
                    return;
                bool cur = AxeSwingingBackGetter != null ? AxeSwingingBackGetter(__instance) : (bool)AxeSwingingBackField.GetValue(__instance);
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
                               HasLocalOrCoopSink();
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
                if (__instance != null)
                {
                    if (StoveCurrentFuelRef != null) __state = StoveCurrentFuelRef(__instance);
                    else if (StoveCurrentFuelField != null) __state = (int)StoveCurrentFuelField.GetValue(__instance);
                }
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PreInsertFuel: " + e.Message); }
        }

        private static void PostInsertFuel(StoveFuelTrigger __instance, ShipItem __0, int __state)
        {
            try
            {
                if (__instance == null || __state < 0 || (StoveCurrentFuelRef == null && StoveCurrentFuelField == null) ||
                    !HasLocalOrCoopSink() || GameState.justStarted || InteractionContext.Suppressed)
                    return;
                if (PlayerActionSoundSync.Instance?.WasRecentlyHeldLocally(__0) != true)
                    return;
                int after = StoveCurrentFuelRef != null ? StoveCurrentFuelRef(__instance) : (int)StoveCurrentFuelField.GetValue(__instance);
                if (after > __state)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.LightSpark, 0, 2);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostInsertFuel: " + e.Message); }
        }

        private static bool CanSendLocalUiAudio()
        {
            var coop = CoopBehaviour.Instance;
            return coop != null && HasLocalOrCoopSink() && !GameState.justStarted && !Time.inFixedTimeStep &&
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
                if (__instance != null)
                {
                    if (MissionListActiveRef != null) __state = MissionListActiveRef(__instance);
                    else if (MissionListActiveField != null) __state = (bool)MissionListActiveField.GetValue(__instance);
                }
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PreMissionWasOpen: " + e.Message); }
        }

        private static void PrePortMissionWasOpen(MissionListUI __instance, out bool __state)
        {
            __state = false;
            try
            {
                if (__instance != null)
                {
                    if (MissionPortDudeRef != null) __state = MissionPortDudeRef(__instance) != null;
                    else if (MissionPortDudeField != null) __state = MissionPortDudeField.GetValue(__instance) != null;
                }
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PrePortMissionWasOpen: " + e.Message); }
        }

        private static void PreEconomyWasOpen(EconomyUI __instance, out bool __state)
        {
            __state = false;
            try
            {
                if (__instance != null)
                {
                    if (EconomyUiActiveRef != null) __state = EconomyUiActiveRef(__instance);
                    else if (EconomyUiActiveField != null) __state = (bool)EconomyUiActiveField.GetValue(__instance);
                }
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
                if (!HasLocalOrCoopSink() || InteractionContext.Suppressed || !InteractionContext.HasInput)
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

        private static void PostOarAltHeld(ShipItemOar __instance)
        {
            try
            {
                if (__instance == null) return;
                PlayerActionAudioCatalog.CacheOarClip(__instance);
                if (InteractionContext.Suppressed || !InteractionContext.HasInput) return;

                bool isRowing = OarIsRowingRef != null ? OarIsRowingRef(__instance) : (OarIsRowingField != null && (bool)OarIsRowingField.GetValue(__instance));
                if (!isRowing) return;

                float progress = OarRowProgressRef != null ? OarRowProgressRef(__instance) : (OarRowProgressField != null ? (float)OarRowProgressField.GetValue(__instance) : 0f);
                float now = Time.unscaledTime;
                bool gapBreak = _lastOarRowActiveAt >= 0f && now - _lastOarRowActiveAt > 0.15f;
                bool newStroke = !ReferenceEquals(_lastOarInstance, __instance) || progress < _lastOarRowProgress - 0.05f || gapBreak;
                _lastOarRowActiveAt = now;
                if (newStroke || _lastOarRowAt < 0f || now - _lastOarRowAt >= 1.0f)
                {
                    _lastOarRowAt = now;
                    _lastOarInstance = __instance;
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.OarRow);
                }
                _lastOarRowProgress = progress;
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostOarAltHeld: " + e.Message); }
        }

        private static void PreHammerAltHeld(ShipItemHammer __instance, ref bool __state)
        {
            try
            {
                __state = __instance != null && (HammerSwingingBackRef != null ? HammerSwingingBackRef(__instance) : (HammerSwingingBackField != null && (bool)HammerSwingingBackField.GetValue(__instance)));
            }
            catch (Exception) { __state = false; }
        }

        private static void PostHammerAltHeld(ShipItemHammer __instance, bool __state)
        {
            try
            {
                if (__state || __instance == null || InteractionContext.Suppressed || !InteractionContext.HasInput) return;
                if (HammerSwingingBackRef != null ? HammerSwingingBackRef(__instance) : (HammerSwingingBackField != null && (bool)HammerSwingingBackField.GetValue(__instance)))
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.HammerTap, 0, 0);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostHammerAltHeld: " + e.Message); }
        }

        private static void PreHammerNailItem(ShipItem item, ref bool __state)
        {
            try { __state = item == null || item.nailed; }
            catch (Exception) { __state = true; }
        }

        private static void PostHammerNailItem(ShipItem item, bool __state)
        {
            try
            {
                if (!__state && item != null && item.nailed && !InteractionContext.Suppressed && InteractionContext.HasInput)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.HammerTap, 0, 1);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostHammerNailItem: " + e.Message); }
        }

        private static void PreHammerAltActivate(ShipItemHammer __instance, ref ShipItem __state)
        {
            __state = null;
            try
            {
                if (__instance == null || !__instance.sold || __instance.held == null || InteractionContext.Suppressed || !InteractionContext.HasInput)
                    return;
                ShipItem pointed = __instance.held.GetPointedAtItem();
                if (pointed != null && pointed.sold && ShipItemHammer.CanNail(pointed) && pointed.nailed)
                    __state = pointed;
            }
            catch (Exception) { __state = null; }
        }

        private static void PostHammerAltActivate(ShipItem __state)
        {
            try
            {
                if (__state != null && !__state.nailed && !InteractionContext.Suppressed && InteractionContext.HasInput)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.HammerTap, 0, 2);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostHammerAltActivate: " + e.Message); }
        }

        private static void PreHullOakum(PickupableItem heldItem, ref float __state)
        {
            try { __state = heldItem is ShipItemOakum oakum ? oakum.amount : -1f; }
            catch (Exception) { __state = -1f; }
        }

        private static void PostHullOakum(PickupableItem heldItem, float __state)
        {
            try
            {
                if (__state >= 0f && heldItem is ShipItemOakum oakum && oakum.amount < __state - 0.001f &&
                    !InteractionContext.Suppressed && InteractionContext.HasInput)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.OakumCaulk);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostHullOakum: " + e.Message); }
        }

        private static void PreOakumActivate(ShipItemOakum __instance, ref float __state)
        {
            try { __state = __instance != null ? __instance.amount : -1f; }
            catch (Exception) { __state = -1f; }
        }

        private static void PostOakumActivate(ShipItemOakum __instance, float __state)
        {
            try
            {
                if (__state >= 0f && __instance != null && __instance.amount < __state - 0.001f &&
                    !InteractionContext.Suppressed && InteractionContext.HasInput)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.OakumCaulk);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostOakumActivate: " + e.Message); }
        }

        private static void PreRatlinesActivate(ref MoveStartState __state)
        {
            __state = default;
            try
            {
                if (Refs.ovrController == null) return;
                __state.Valid = true;
                __state.Position = Refs.ovrController.transform.position;
            }
            catch (Exception) { __state = default; }
        }

        private static void PostRatlinesActivate(MoveStartState __state)
        {
            try
            {
                if (__state.Valid && Refs.ovrController != null &&
                    (Refs.ovrController.transform.position - __state.Position).sqrMagnitude > 0.01f &&
                    !InteractionContext.Suppressed && InteractionContext.HasInput)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.RiggingClimb, 0, 0);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostRatlinesActivate: " + e.Message); }
        }

        private static void PreBoatLadderActivate(ref MoveStartState __state)
        {
            __state = default;
            try
            {
                var ctrl = GameObject.FindWithTag("PlayerController");
                if (ctrl == null) return;
                __state.Valid = true;
                __state.Position = ctrl.transform.position;
            }
            catch (Exception) { __state = default; }
        }

        private static void PostBoatLadderActivate(MoveStartState __state)
        {
            try
            {
                if (!__state.Valid || InteractionContext.Suppressed || !InteractionContext.HasInput) return;
                var ctrl = GameObject.FindWithTag("PlayerController");
                if (ctrl != null && (ctrl.transform.position - __state.Position).sqrMagnitude > 0.01f)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.RiggingClimb, 0, 1);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostBoatLadderActivate: " + e.Message); }
        }

        private static void PostMapCamEnable(ShipItem lookAtMap)
        {
            try
            {
                if (lookAtMap != null && MapTableCamera.instance != null && MapTableCamera.instance.currentMap != null &&
                    !InteractionContext.Suppressed)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.ParchmentOpen);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostMapCamEnable: " + e.Message); }
        }

        private static void PreMapCamDisable(ref bool __state)
        {
            try { __state = MapTableCamera.instance != null && MapTableCamera.instance.currentMap != null; }
            catch (Exception) { __state = false; }
        }

        private static void PostMapCamDisable(bool __state)
        {
            try
            {
                if (__state && MapTableCamera.instance != null && MapTableCamera.instance.currentMap == null &&
                    !InteractionContext.Suppressed)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.ParchmentClose);
            }
            catch (Exception e) { WarnPatch("[PlayerSoundPatches] PostMapCamDisable: " + e.Message); }
        }
    }
}
