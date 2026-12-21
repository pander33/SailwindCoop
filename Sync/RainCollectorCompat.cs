using System;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Net;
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
    ///    rain audio volumes. Keep rain simulation host-authoritative in co-op so clients do not fight
    ///    ItemSync's host snapshots.
    /// 3. Well refills (`MouseButtonPointer.LateUpdate` prefix) mutate `heldBottle.health` directly
    ///    without calling `ShipItemBottle.OnItemClick`. Bracket `MouseButtonPointer.LateUpdate` to
    ///    refresh look text/mass and immediately forward client refills to the host via ItemSync.
    /// </summary>
    internal static class RainCollectorCompat
    {
        internal const string Guid = "ISA_RainCollector";
        private const string OceanSceneName = "the ocean";
        private const string ShiftingWorldName = "_shifting world";
        private const string AlNilemWellName = "building_arab_well";

        internal static bool IsInstalled { get; private set; }
        internal static bool SyncEnabled { get; private set; }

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
                if (preRain != null)
                {
                    var existingRain = Harmony.GetPatchInfo(_barrelRainCollection);
                    if (existingRain?.Prefixes.Any(p => p.owner == harmony.Id && Equals(p.PatchMethod, preRain)) != true)
                        harmony.Patch(_barrelRainCollection, prefix: new HarmonyMethod(preRain));
                }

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
                    " detected; scene reload rebind, host-authoritative rain, and well sync enabled.");
            }
            catch (Exception e)
            {
                SyncEnabled = false;
                Plugin.Logger?.LogWarning("[RainCollectorCompat] Init threw: " + e.Message);
            }
        }

        internal static void Reset()
        {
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

        private static bool PreBarrelRainCollection(ShipItemBottle __0)
        {
            try
            {
                if (!SyncEnabled) return true;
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

                var coop = CoopBehaviour.Instance;
                bool playingCoop = coop != null && coop.PlayingCoop;
                bool isClient = playingCoop && coop.Net?.Role == Role.Client;
                bool worldPaused = playingCoop && coop.WorldGameplayPaused;
                return RainCollectorPolicy.ShouldRunRainCollection(playingCoop, isClient, worldPaused);
            }
            catch
            {
                return false;
            }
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

                try { bottle.UpdateLookText(); } catch { }
                try
                {
                    var irb = bottle.itemRigidbodyC;
                    if (irb != null && irb.GetBody() != null) irb.UpdateMass();
                }
                catch { }

                var coop = CoopBehaviour.Instance;
                if (coop != null && coop.PlayingCoop && !coop.WorldGameplayPaused)
                    ItemSync.Instance?.NotifyItemStateChanged(bottle, "rain-collector-well");
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[RainCollectorCompat] PostWellClick threw: " + e.Message);
            }
        }
    }
}
