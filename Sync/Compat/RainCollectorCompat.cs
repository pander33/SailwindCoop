using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// ISA_RainCollector (1.0.2):
    /// 1. Its SceneLoaded handler guards on a static `patched` flag, so after a guest reconnect or
    ///    scene reload ("the ocean") its cached `rainAudioSources` and `swUISoundPlayer` become
    ///    destroyed Unity objects (throwing MissingReferenceException every frame per bottle) and
    ///    its custom Al'Nilem well collider under `_shifting world` is never recreated. Rebind those
    ///    references and restore the collider idempotently on scene load.
    /// 2. Rain collection (`BarrelRainCollection`) mutates bottle health/amount every frame from local
    ///    rain audio volumes. In co-op only the bubble leader collects, and the water goes into the bottle
    ///    in small steps: a drink or a pour is accepted only while its level equals the one the server knows.
    /// 3. Well refills (`MouseButtonPointer.LateUpdate` prefix) mutate `heldBottle.health` directly
    ///    without calling `ShipItemBottle.OnItemClick`. Bracket `MouseButtonPointer.LateUpdate` to
    ///    refresh look text/mass and immediately report the refill via ItemSync.
    /// </summary>
    internal static class RainCollectorCompat
    {
        internal const string Guid = "ISA_RainCollector";
        private const string OceanSceneName = "the ocean";
        private const string ShiftingWorldName = "_shifting world";
        private const string AlNilemWellName = "building_arab_well";

        internal static bool IsInstalled { get; private set; }
        internal static bool SyncEnabled { get => _syncEnabled && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _syncEnabled = value; }
        private static bool _syncEnabled;

        private static MethodInfo _barrelRainCollection;
        private static FieldInfo _fPatched;
        private static FieldInfo _fRainSoundObject;
        private static FieldInfo _fRainAudioSources;
        private static FieldInfo _fUiSoundPlayer;
        private static bool _sceneHooked;
        private static int _lastFailedRebindSceneHandle = int.MinValue;

        private struct WellClickState
        {
            public ShipItemBottle Bottle;
            public float BeforeAmount;
            public float BeforeHealth;
        }

        private static CoopLog.Repeat _rainFailures;
        private const float PourHoldSeconds = 6f;   // the server forgets an unanswered pour after 5 s

        private struct RainState
        {
            public bool Ran;
            public float Amount;
            public float Health;
        }

        private static ConditionalWeakTable<ShipItem, RainWater> _water = new ConditionalWeakTable<ShipItem, RainWater>();

        internal static void Init(Harmony harmony)
        {
            IsInstalled = false;
            SyncEnabled = false;
            _barrelRainCollection = null;
            _fPatched = _fRainSoundObject = _fRainAudioSources = _fUiSoundPlayer = null;
            _lastFailedRebindSceneHandle = int.MinValue;

            if (harmony == null) return;
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info?.Instance == null)
                return;

            IsInstalled = true;
            try
            {
                var asm = info.Instance.GetType().Assembly;
                var pluginType = asm.GetType("ISA_RainCollector.Plugin", false);
                if (pluginType == null)
                {
                    Plugin.Logger?.LogWarning("[RainCollectorCompat] ISA_RainCollector detected, but Plugin type was not found.");
                    return;
                }

                var fPatched = AccessTools.Field(pluginType, "patched");
                var fRainObj = AccessTools.Field(pluginType, "rainSoundObject");
                var fRainSources = AccessTools.Field(pluginType, "rainAudioSources");
                var fUiSound = AccessTools.Field(pluginType, "swUISoundPlayer");
                _fPatched = fPatched?.IsStatic == true && fPatched.FieldType == typeof(bool) ? fPatched : null;
                _fRainSoundObject = fRainObj?.IsStatic == true && fRainObj.FieldType == typeof(GameObject) ? fRainObj : null;
                _fRainAudioSources = fRainSources?.IsStatic == true && fRainSources.FieldType == typeof(AudioSource[]) ? fRainSources : null;
                _fUiSoundPlayer = fUiSound?.IsStatic == true && fUiSound.FieldType == typeof(UISoundPlayer) ? fUiSound : null;
                _barrelRainCollection = pluginType
                    .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
                    .FirstOrDefault(m => m.Name == "BarrelRainCollection" &&
                        m.GetParameters().Length == 2 &&
                        m.GetParameters()[0].ParameterType == typeof(ShipItemBottle));

                if (_barrelRainCollection == null || _fRainAudioSources == null)
                {
                    Plugin.Logger?.LogWarning("[RainCollectorCompat] ISA_RainCollector detected, but expected rain members did not resolve.");
                    return;
                }

                var preRain = AccessTools.DeclaredMethod(typeof(RainCollectorCompat), nameof(PreBarrelRainCollection));
                var postRain = AccessTools.DeclaredMethod(typeof(RainCollectorCompat), nameof(PostBarrelRainCollection));
                var existingRain = Harmony.GetPatchInfo(_barrelRainCollection);
                if (existingRain?.Prefixes.Any(p => p.owner == harmony.Id && Equals(p.PatchMethod, preRain)) != true)
                    harmony.Patch(_barrelRainCollection, prefix: new HarmonyMethod(preRain), postfix: new HarmonyMethod(postRain));

                var pointerLateUpdate = AccessTools.DeclaredMethod(typeof(MouseButtonPointer), "LateUpdate", Type.EmptyTypes);
                var preWell = AccessTools.DeclaredMethod(typeof(RainCollectorCompat), nameof(PreWellClick));
                var postWell = AccessTools.DeclaredMethod(typeof(RainCollectorCompat), nameof(PostWellClick));
                if (pointerLateUpdate != null && preWell != null && postWell != null)
                {
                    var existingWell = Harmony.GetPatchInfo(pointerLateUpdate);
                    bool hasPre = existingWell?.Prefixes.Any(p => p.owner == harmony.Id && Equals(p.PatchMethod, preWell)) == true;
                    bool hasPost = existingWell?.Postfixes.Any(p => p.owner == harmony.Id && Equals(p.PatchMethod, postWell)) == true;
                    if (!hasPre || !hasPost)
                        harmony.Patch(pointerLateUpdate,
                            prefix: hasPre ? null : new HarmonyMethod(preWell) { priority = Priority.First },
                            postfix: hasPost ? null : new HarmonyMethod(postWell) { priority = Priority.Last });
                }
                else
                {
                    Plugin.Logger?.LogWarning("[RainCollectorCompat] MouseButtonPointer.LateUpdate did not resolve; well refill relay stays off.");
                }

                if (!_sceneHooked)
                {
                    SceneManager.sceneLoaded += OnSceneLoaded;
                    _sceneHooked = true;
                }

                SyncEnabled = true;
                if (IsPatched() && string.Equals(SceneManager.GetActiveScene().name, OceanSceneName, StringComparison.Ordinal))
                    RebindSceneObjects();

                Plugin.Logger?.LogInfo("[RainCollectorCompat] ISA_RainCollector " + info.Metadata?.Version +
                    " detected; scene reload rebind, leader-owned rain, and well sync enabled.");
            }
            catch (Exception e)
            {
                SyncEnabled = false;
                Plugin.Logger?.LogWarning("[RainCollectorCompat] Init threw: " + e.Message);
            }
        }

        internal static void Reset()
        {
            _water = new ConditionalWeakTable<ShipItem, RainWater>();
            _lastFailedRebindSceneHandle = int.MinValue;
        }

        private static bool IsPatched()
        {
            try { return _fPatched != null && _fPatched.GetValue(null) is bool b && b; }
            catch { return false; }
        }

        private static bool HasLiveRainSources()
        {
            try
            {
                var sources = _fRainAudioSources?.GetValue(null) as AudioSource[];
                return sources != null && sources.Length >= 3 &&
                    sources[0] != null && sources[1] != null && sources[2] != null;
            }
            catch { return false; }
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            try
            {
                if (!SyncEnabled || !string.Equals(scene.name, OceanSceneName, StringComparison.Ordinal))
                    return;
                _lastFailedRebindSceneHandle = int.MinValue;
                if (!IsPatched()) return;
                RebindSceneObjects();
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[RainCollectorCompat] OnSceneLoaded threw: " + e.Message);
            }
        }

        private static bool RebindSceneObjects()
        {
            try
            {
                var rainObj = _fRainSoundObject?.GetValue(null) as GameObject;
                if (rainObj == null || !HasLiveRainSources())
                {
                    rainObj = GameObject.Find("rain");
                    _fRainSoundObject?.SetValue(null, rainObj);
                    _fRainAudioSources?.SetValue(null, rainObj != null ? rainObj.GetComponents<AudioSource>() : null);
                }

                if (_fUiSoundPlayer != null)
                {
                    var player = _fUiSoundPlayer.GetValue(null) as UISoundPlayer;
                    if (player == null)
                    {
                        var uiAudio = GameObject.Find("UI light & audio");
                        _fUiSoundPlayer.SetValue(null, uiAudio != null ? uiAudio.GetComponent<UISoundPlayer>() : null);
                    }
                }

                EnsureAlNilemWellCollider();
                bool ok = HasLiveRainSources();
                if (ok) _lastFailedRebindSceneHandle = int.MinValue;
                return ok;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[RainCollectorCompat] RebindSceneObjects threw: " + e.Message);
                return false;
            }
        }

        private static void EnsureAlNilemWellCollider()
        {
            var shiftingObj = GameObject.Find(ShiftingWorldName);
            if (shiftingObj == null) return;
            var shifting = shiftingObj.transform;
            if (shifting.Find(AlNilemWellName) != null) return;

            var well = GameObject.CreatePrimitive(PrimitiveType.Cube);
            well.name = AlNilemWellName;
            well.transform.SetParent(shifting, false);
            well.transform.localPosition = new Vector3(-49013.2f, 6.25f, -42843.95f);
            well.transform.localRotation = Quaternion.Euler(0f, -24.137f, 0f);
            well.transform.localScale = new Vector3(3f, 2f, 3f);
            var col = well.GetComponent<BoxCollider>();
            if (col != null) col.isTrigger = true;
            var renderer = well.GetComponent<MeshRenderer>();
            if (renderer != null) renderer.enabled = false;
        }

        /// <summary>A pour from this bottle is on its way to the server: its level must not move until the
        /// answer. No rain is collected meanwhile.</summary>
        internal static void HoldForPour(ShipItem bottle)
        {
            if (SyncEnabled && bottle != null) _water.GetOrCreateValue(bottle).Hold(Time.time + PourHoldSeconds);
        }

        private static bool PreBarrelRainCollection(ShipItemBottle __0, out RainState __state)
        {
            __state = default(RainState);
            try
            {
                if (!SyncEnabled) return true;
                bool inCoop = SessionGateway.IsDedicatedActive;
                if (inCoop)
                {
                    bool owns = ItemSync.Instance?.OwnsRainwater(__0) == true;
                    bool paused = CoopBehaviour.Instance?.WorldGameplayPaused == true;
                    if (!RainCollectorPolicy.ShouldRunRainCollection(inCoop, owns, paused)) return false;
                }
                if (!HasLiveRainSources())
                {
                    var scene = SceneManager.GetActiveScene();
                    if (!string.Equals(scene.name, OceanSceneName, StringComparison.Ordinal) ||
                        _lastFailedRebindSceneHandle == scene.handle)
                        return false;
                    if (!RebindSceneObjects())
                    {
                        _lastFailedRebindSceneHandle = scene.handle;
                        return false;
                    }
                }

                if (!inCoop) return true;
                // A mug takes whole units and can change its drink, so it must not run at all during a pour or a sip.
                if (_water.TryGetValue(__0, out var water) && water.Held(Time.time) ||
                    NativeConsumptionPatches.BlocksPendingItem(__0)) return false;
                __state = new RainState { Ran = true, Amount = __0.amount, Health = __0.health };
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void PostBarrelRainCollection(ShipItemBottle __0, RainState __state)
        {
            try
            {
                if (!__state.Ran || (__0.amount.Equals(__state.Amount) && __0.health.Equals(__state.Health))) return;
                var water = _water.GetOrCreateValue(__0);
                __0.health = water.Step(__state.Amount, __state.Health, __0.amount, __0.health,
                    __0.GetCapacity(), Time.time, out bool publish);
                if (!publish) return;
                RefreshBottle(__0);
                ItemSync.Instance?.NotifyItemStateChanged(__0, "rain-collector-rain");
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[RainCollectorCompat] rain step", e.Message, ref _rainFailures);
            }
        }

        private static void RefreshBottle(ShipItemBottle bottle)
        {
            try { bottle.UpdateLookText(); } catch { }
            try
            {
                var irb = bottle.itemRigidbodyC;
                if (irb != null && irb.GetBody() != null) irb.UpdateMass();
            }
            catch { }
        }

        private static void PreWellClick(MouseButtonPointer __instance, out WellClickState __state)
        {
            __state = default(WellClickState);
            try
            {
                if (!SyncEnabled || __instance == null || !Input.GetMouseButtonDown(0)) return;
                var pointer = __instance.linkedPointer;
                var held = pointer != null ? pointer.GetHeldItem() : null;
                var bottle = held != null ? held.GetComponent<ShipItemBottle>() : null;
                if (bottle == null) return;
                __state = new WellClickState
                {
                    Bottle = bottle,
                    BeforeAmount = bottle.amount,
                    BeforeHealth = bottle.health,
                };
            }
            catch { }
        }

        private static void PostWellClick(WellClickState __state, bool __runOriginal)
        {
            try
            {
                // ISA_RainCollector's well prefix returns false when it handles a well refill.
                // Skip when the original MouseButtonPointer.LateUpdate ran (vanilla pours are
                // already relayed by ItemPatches.PostBottleItemClick).
                if (__runOriginal) return;
                var bottle = __state.Bottle;
                if (bottle == null) return;
                if (!RainCollectorPolicy.DidBottleScalarChange(__state.BeforeAmount, __state.BeforeHealth,
                    bottle.amount, bottle.health))
                    return;

                var coop = CoopBehaviour.Instance;
                bool paused = coop != null && coop.WorldGameplayPaused;
                // Nobody would hear of this refill, so the bottle must not keep it here either.
                if (paused || NativeConsumptionPatches.BlocksPendingItem(bottle))
                {
                    bottle.amount = __state.BeforeAmount;
                    bottle.health = __state.BeforeHealth;
                }
                RefreshBottle(bottle);
                if (coop != null && coop.PlayingCoop && !paused)
                    ItemSync.Instance?.NotifyItemStateChanged(bottle, "rain-collector-well");
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[RainCollectorCompat] PostWellClick threw: " + e.Message);
            }
        }
    }
}
