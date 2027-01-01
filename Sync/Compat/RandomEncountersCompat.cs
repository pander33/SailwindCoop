using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// RandomEncounters (com.raddude.randomencounters) runs independent RNG encounter timers and
    /// restores encounters from GameState.modData on load.
    /// In co-op:
    /// - Guests suppress EncounterGenerator.Generate() and LoadEncounter().
    /// - Standard flotsam items replicate naturally via ItemSync. Asset-bundle wreckage (SmallWreck/Hull)
    ///   is spawned without SaveablePrefab.RegisterToSave and relayed via EncounterStateMsg.
    /// - Host relays DenseFog flags/density, FishingBonanza active state (giving guests both seagulls
    ///   and the catch-rate boost), IntenseStorm local Crest wave/lightning/rain parameters (so Crest
    ///   wave heights match the host), and SeaLifeMod whale spawns.
    /// </summary>
    public static class RandomEncountersCompat
    {
        public const string Guid = "com.raddude.randomencounters";
        private const string AssemblyName = "RandomEncounters";

        private static bool Host => SessionGateway.IsHostOrBubbleLeader();
        // True during world load (when SaveLoadManager.LoadModData triggers LoadEncounter before PlayingCoop flips true).
        private static bool ClientInSession => SyncEnabled && SessionGateway.IsDedicatedActive && !Host;
        private static bool ClientActive => SyncEnabled && SessionGateway.CanReceiveModState() &&
            !Host && SessionGateway.HasRemoteModFeature(ModFeatures.RandomEncounters);
        private static bool Active => SyncEnabled && SessionGateway.CanReceiveModState() &&
            (Host || SessionGateway.HasRemoteModFeature(ModFeatures.RandomEncounters));

        private static readonly Crest.SampleHeightHelper _heightHelper = new Crest.SampleHeightHelper();

        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled { get => _syncEnabled && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _syncEnabled = value; }
        private static bool _syncEnabled;

        private static Type _genType;
        private static Type _regType;
        private static Type _fogType;
        private static Type _bonanzaType;
        private static Type _stormType;
        private static Type _flotsamType;
        private static Type _seaLifeType;

        private static MethodInfo _mGenerate;
        private static MethodInfo _mLoadEncounter;
        private static MethodInfo _mGetByName;
        private static MethodInfo _mEncounterRunner;
        private static MethodInfo _mStormTrigger;
        private static PropertyInfo _pGenInstance;
        private static PropertyInfo _pIsActive;
        private static PropertyInfo _pTimeRemaining;

        // DenseFog
        private static FieldInfo _fClearFog;
        private static FieldInfo _fFogCleared;
        private static FieldInfo _fCurFogDensity;
        private static FieldInfo _fOrigFogDensity;
        private static FieldInfo _fWaveAudioSources;
        private static FieldInfo _fWindAudioSource;
        private static MethodInfo _mFogSpawn;
        private static MethodInfo _mFogClear;

        // FishingBonanza
        private static FieldInfo _fSeagulls;

        // IntenseStorm
        private static FieldInfo _fOceanUpdaterCrest;
        private static FieldInfo _fWindSpeedMult;
        private static FieldInfo _fSmallWavesMult;
        private static FieldInfo _fLightningInterval;
        private static FieldInfo _fCurrentTargetRegion;

        // Flotsam / AssetLoader
        private static MethodInfo _mSpawnItem;
        private static Func<GameObject> _assetHull, _assetSmallWreck;

        // SeaLifeMod
        private static MethodInfo _mInstantiateWhales;
        private static MethodInfo _mSpawnWhale;
        private static MethodInfo _mCheckWhaleDistance;
        private static MethodInfo _mTriggerEntrance;
        private static FieldInfo _fWhaleSpawns;
        private static PropertyInfo _pActiveWhales;
        private static PropertyInfo _pWhalesReady;

        // Host polling state
        private static float _nextHostPoll;
        private static bool _hostFogActive;
        private static bool _hostFogClearing;
        private static bool _hostBonanzaActive;
        private static int _encounterEpoch;
        private static Vector3 _originalStormWind;
        private static bool _savedStormWind;
        private static byte _hostStormPhase;
        private static bool _sendFullEffects;
        // Whales can have overlapping runs and never set IsActive.
        private sealed class EncounterRun
        {
            internal object Encounter;
            internal IEnumerator Routine;
            internal MonoBehaviour Generator;
            internal GameObject Gulls;
        }
        private static readonly List<EncounterRun> _runs = new List<EncounterRun>();

        // Client applied state
        private static GameObject _clientSeagulls;
        private static bool _clientBonanzaActive;
        private static bool _savedCrest;
        private static bool _savedLightning;
        private static bool _savedRegion;
        private static byte _clientStormPhase;
        private static float _origInertiaWindScale;
        private static float _origWindSpeedMult;
        private static float _origSmallWavesMult;
        private static float _origLightningInterval;
        private static float _origRainDensity;
        private static WanderingStormLightning _clientStormLightning;
        private static Region _clientStormRegion;
        private static OceanUpdaterCrest _clientCrest;
        private static bool _clientFogMuted;
        private static readonly EncounterWreckageSet<GameObject> _wreckage = new EncounterWreckageSet<GameObject>();
        private static readonly EncounterWhaleInbox _pendingWhales = new EncounterWhaleInbox();
        private static readonly HashSet<byte> _publishedWhales = new HashSet<byte>();
        private static bool _whaleCensusPending = true;

        public static void Init()
        {
            IsInstalled = false;
            _syncEnabled = false;
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info == null)
                    return;
                IsInstalled = true;
                var asm = info.Instance != null ? info.Instance.GetType().Assembly : null;
                asm = asm ?? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == AssemblyName);
                if (asm == null) return;

                _genType = asm.GetType("RandomEncounters.EncounterGenerator");
                _regType = asm.GetType("RandomEncounters.API.EncounterRegistry");
                var encType = asm.GetType("RandomEncounters.Encounter");
                _fogType = asm.GetType("RandomEncounters.DenseFogEncounter");
                _bonanzaType = asm.GetType("RandomEncounters.FishingBonanzaEncounter");
                _stormType = asm.GetType("RandomEncounters.IntenseStormEncounter");
                _flotsamType = asm.GetType("RandomEncounters.Flotsam");
                var assetType = asm.GetType("RandomEncounters.AssetLoader");
                _seaLifeType = asm.GetType("RandomEncounters.SeaLifeMod");

                if (_genType == null || _regType == null || encType == null) return;

                _mGenerate = AccessTools.Method(_genType, "Generate");
                _mLoadEncounter = AccessTools.Method(_genType, "LoadEncounter");
                _pGenInstance = AccessTools.Property(_genType, "Instance");
                _mGetByName = AccessTools.Method(_regType, "GetByName", new[] { typeof(string) });
                _mEncounterRunner = AccessTools.Method(encType, "Runner", new[] { typeof(IEnumerator) });
                _mStormTrigger = _stormType != null ? AccessTools.Method(_stormType, "Trigger", Type.EmptyTypes) : null;
                _pIsActive = AccessTools.Property(encType, "IsActive");
                _pTimeRemaining = AccessTools.Property(encType, "TimeRemaining");

                if (_fogType != null)
                {
                    _fClearFog = AccessTools.Field(_fogType, "_clearFog");
                    _fFogCleared = AccessTools.Field(_fogType, "_fogCleared");
                    _fCurFogDensity = AccessTools.Field(_fogType, "_currentFogDensity");
                    _fOrigFogDensity = AccessTools.Field(_fogType, "_originalFogDensity");
                    _fWaveAudioSources = AccessTools.Field(_fogType, "_waveAudioSources");
                    _fWindAudioSource = AccessTools.Field(_fogType, "_windAudioSource");
                    _mFogSpawn = AccessTools.Method(_fogType, "Spawn", Type.EmptyTypes);
                    _mFogClear = AccessTools.Method(_fogType, "ClearFog", Type.EmptyTypes);
                }
                if (_bonanzaType != null) _fSeagulls = AccessTools.Field(_bonanzaType, "_seagulls");
                if (_stormType != null) _fOceanUpdaterCrest = AccessTools.Field(_stormType, "_oceanUpdaterCrest");
                _fWindSpeedMult = AccessTools.Field(typeof(OceanUpdaterCrest), "windSpeedMult");
                _fSmallWavesMult = AccessTools.Field(typeof(OceanUpdaterCrest), "smallWavesMult");
                _fLightningInterval = AccessTools.Field(typeof(WanderingStormLightning), "lightningInterval");
                _fCurrentTargetRegion = AccessTools.Field(typeof(RegionBlender), "currentTargetRegion");

                if (_flotsamType != null)
                    _mSpawnItem = AccessTools.Method(_flotsamType, "SpawnItem",
                        new[] { typeof(Vector3), typeof(GameObject), typeof(float), typeof(bool) });
                _assetHull = ResolveWreckageAsset(assetType, "Hull");
                _assetSmallWreck = ResolveWreckageAsset(assetType, "SmallWreck");
                if (_seaLifeType != null)
                {
                    _mInstantiateWhales = AccessTools.Method(_seaLifeType, "InstantiateWhales", Type.EmptyTypes);
                    _mSpawnWhale = AccessTools.Method(_seaLifeType, "SpawnWhale", new[] { typeof(int), typeof(Vector3) });
                    _mCheckWhaleDistance = AccessTools.Method(_seaLifeType, "CheckWhaleDistance", Type.EmptyTypes);
                    _mTriggerEntrance = AccessTools.Method(_seaLifeType, "TriggerEntranceAnimation", Type.EmptyTypes);
                    _fWhaleSpawns = AccessTools.Field(_seaLifeType, "_whaleSpawns");
                    _pActiveWhales = AccessTools.Property(_seaLifeType, "ActiveWhales");
                    _pWhalesReady = AccessTools.Property(_seaLifeType, "WhalesReady");
                }

                _syncEnabled = _mGenerate != null && _mLoadEncounter != null && _mGetByName != null && _pIsActive != null;
                if (_syncEnabled)
                    Plugin.Logger.LogInfo("[RandomEncountersCompat] RandomEncounters detected; host-authoritative sync enabled.");
                else
                    Plugin.Logger.LogWarning("[RandomEncountersCompat] RandomEncounters detected, but required members did not resolve.");
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[RandomEncountersCompat] Detection threw: " + e.Message);
            }
        }

        public static void ApplyPatches(Harmony harmony)
        {
            if (!_syncEnabled) return;
            try
            {
                harmony.Patch(_mGenerate, prefix: new HarmonyMethod(typeof(RandomEncountersCompat), nameof(PreClientSkip)));
                harmony.Patch(_mLoadEncounter, prefix: new HarmonyMethod(typeof(RandomEncountersCompat), nameof(PreClientLoadEncounter)));
                if (_mSpawnItem != null)
                    harmony.Patch(_mSpawnItem, prefix: new HarmonyMethod(typeof(RandomEncountersCompat), nameof(PreFlotsamSpawnItem)));
                if (_mSpawnWhale != null)
                    harmony.Patch(_mSpawnWhale, postfix: new HarmonyMethod(typeof(RandomEncountersCompat), nameof(PostSpawnWhale)));
                if (_mCheckWhaleDistance != null)
                    harmony.Patch(_mCheckWhaleDistance, prefix: new HarmonyMethod(typeof(RandomEncountersCompat), nameof(PreCheckWhaleDistance)));
                if (_mTriggerEntrance != null)
                    harmony.Patch(_mTriggerEntrance, postfix: new HarmonyMethod(typeof(RandomEncountersCompat), nameof(PostTriggerEntrance)));
                var loader = AccessTools.Method(_genType, "EncounterLoader", Type.EmptyTypes);
                if (loader != null)
                    harmony.Patch(loader, postfix: new HarmonyMethod(typeof(RandomEncountersCompat), nameof(PostEncounterLoader)));
                if (_mEncounterRunner != null)
                    harmony.Patch(_mEncounterRunner, prefix: new HarmonyMethod(typeof(RandomEncountersCompat), nameof(PreEncounterRunner)));
                if (_mStormTrigger != null)
                    harmony.Patch(_mStormTrigger, prefix: new HarmonyMethod(typeof(RandomEncountersCompat), nameof(PreStormTrigger)));
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[RandomEncountersCompat] Patching threw: " + e.Message);
            }
        }

        public static void Reset()
        {
            _nextHostPoll = 0f;
            _hostFogActive = false;
            _hostFogClearing = false;
            _hostBonanzaActive = false;
            _hostStormPhase = 0;

            _sendFullEffects = false;
            StopHostEncountersOnAuthorityLoss();
            RestoreClientOverrides();
            ClearWhales();
            ClearWreckage();
        }

        private static void ClearWhales()
        {
            _pendingWhales.Clear();
            _publishedWhales.Clear();
            _whaleCensusPending = true;
            try
            {
                if (!(_fWhaleSpawns?.GetValue(null) is IList pool)) return;
                _pActiveWhales?.SetValue(null, 0, null);
                foreach (GameObject whale in pool)
                    if (whale != null && whale.activeSelf) whale.SetActive(false);
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[RandomEncountersCompat] Clear whales: " + e.Message); }
        }

        internal static void OnBootSceneReloaded()
        {
            if (!SyncEnabled) return;
            try
            {
                PruneWaveSources();
                if (SeaLifeCompat.ReleasedFromRandomEncounters) return;
                // RE's generator persists, but its five pooled children of shiftingWorld do not.
                // Its own initializer waits for the replacement world and audio to be available.
                if (_mInstantiateWhales == null || _pWhalesReady?.GetValue(null, null) as bool? != true ||
                    !(_fWhaleSpawns?.GetValue(null) is IList pool) || pool.Count == 0) return;
                foreach (GameObject whale in pool) if (whale != null) return;
                var generator = _pGenInstance?.GetValue(null, null) as MonoBehaviour;
                if (generator == null) return;
                _pWhalesReady.SetValue(null, false, null);
                generator.StartCoroutine((IEnumerator)_mInstantiateWhales.Invoke(null, null));
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[RandomEncountersCompat] Reload: " + e.Message); }
        }

        private static void ClearWreckage() => _wreckage.Clear(RetireWreckage);
        private static void RetireWreckage(GameObject wreck)
        {
            if (wreck == null) return;
            wreck.SetActive(false); // Destroy is deferred, but the replacement can arrive this frame.
            UnityEngine.Object.Destroy(wreck);
        }

        private static void RestoreClientOverrides()
        {
            try
            {
                // Gaining the role must not strip the effects of an encounter this machine is running itself.
                if (!OwnsRunningEncounter("Dense Fog") &&
                    (_clientFogMuted || (_fFogCleared != null && !(bool)_fFogCleared.GetValue(null))))
                    ApplyClientFog(active: false, clearing: true, density: 0f);
                if (_clientBonanzaActive || _clientSeagulls != null)
                    ApplyClientBonanza(active: false, remainingSec: 0f);
                if (!OwnsRunningEncounter("Intense Storm") &&
                    (_savedCrest || _savedLightning || _savedRegion || _savedStormWind || _clientStormPhase != 0))
                    ApplyClientStorm(phase: 0);
            }
            catch { }
            _clientFogMuted = false;
        }

        public static void OnAuthorityChanged()
        {
            if (CoopBehaviour.Instance?.PlayingCoop != true || !SessionGateway.IsConnected() || GameState.currentlyLoading)
            {
                Reset();
                _sendFullEffects = true;
                return;
            }
            if (!Host)
                StopHostEncountersOnAuthorityLoss();
            _pendingWhales.Clear();
            _publishedWhales.Clear();
            _whaleCensusPending = true;
            // Restore client fog/bonanza/storm overrides on role change while keeping live wreckage in the world.
            RestoreClientOverrides();
            _sendFullEffects = true; // a neutral replacement leader must retire the previous leader's effects
            _nextHostPoll = 0f;
            _hostFogActive = false;
            _hostFogClearing = false;
            _hostBonanzaActive = false;
            _hostStormPhase = 0;
        }

        // LoadEncounter starts a separate WaitUntil before it writes TimeRemaining or calls Trigger.
        // Invalidate that wait on departure, including a loss followed by a quick re-election.
        private static void PostEncounterLoader(ref IEnumerator __result)
        {
            try { if (__result != null) __result = GuardLoader(__result, _encounterEpoch); }
            catch (Exception e) { Plugin.Logger?.LogWarning("[RandomEncountersCompat] Loader: " + e.Message); }
        }

        private static IEnumerator GuardLoader(IEnumerator loader, int epoch)
        {
            while (epoch == _encounterEpoch && !ClientInSession && loader.MoveNext())
                yield return loader.Current;
        }

        private static bool PreEncounterRunner(object __instance, ref IEnumerator __0)
        {
            if (ClientInSession) return false;
            if (!SyncEnabled || __0 == null) return true;
            try
            {
                if (_fogType?.IsInstanceOfType(__instance) == true) PruneWaveSources();
                var generator = _pGenInstance?.GetValue(null, null) as MonoBehaviour;
                if (generator == null) return true;
                var run = new EncounterRun { Encounter = __instance, Generator = generator };
                run.Routine = TrackRun(run, __0);
                _runs.Add(run);
                __0 = run.Routine;
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[RandomEncountersCompat] Runner: " + e.Message); }
            return true;
        }

        private static IEnumerator TrackRun(EncounterRun run, IEnumerator native)
        {
            bool fishing = _bonanzaType?.IsInstanceOfType(run.Encounter) == true;
            bool finished = false;
            try
            {
                while (_runs.Contains(run) && !ClientInSession)
                {
                    // FishingBonanza dereferences currentBoat every frame. Guard that read directly,
                    // without inferring a crash from wall time during a pause, sleep or loading.
                    if (fishing && GameState.currentBoat == null)
                    {
                        if (GameState.currentlyLoading || GameState.sleeping || Time.timeScale <= 0f)
                        {
                            yield return null;
                            continue;
                        }
                        yield break;
                    }
                    if (!native.MoveNext()) { finished = true; break; }
                    if (fishing && run.Gulls == null)
                    {
                        // Only retire the object this iterator created. Other mods also clone Seagulls.
                        foreach (var field in native.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
                            if (field.FieldType == typeof(GameObject) && field.Name.IndexOf("seagulls", StringComparison.OrdinalIgnoreCase) >= 0)
                                run.Gulls = field.GetValue(native) as GameObject;
                    }
                    yield return native.Current;
                }
            }
            finally
            {
                if (_runs.Remove(run))
                {
                    if (!finished) RetireRun(run);
                    else if (_stormType?.IsInstanceOfType(run.Encounter) == true) ApplyClientStorm(0);
                }
            }
        }

        private static void PreStormTrigger()
        {
            try
            {
                if (ClientInSession || !SyncEnabled) return;
                CaptureStormBaselineIfNeeded();
                if (!_savedStormWind)
                {
                    _originalStormWind = Wind.currentBaseWind;
                    _savedStormWind = true;
                }
            }
            catch { }
        }

        private static void RetireRun(EncounterRun run)
        {
            try
            {
                if (run.Gulls != null) UnityEngine.Object.Destroy(run.Gulls);
                _pIsActive?.SetValue(run.Encounter, false, null);
                _pTimeRemaining?.SetValue(run.Encounter, 0f, null);
                if (_stormType?.IsInstanceOfType(run.Encounter) == true) ApplyClientStorm(0);
                if (_fogType?.IsInstanceOfType(run.Encounter) == true) ApplyClientFog(false, true, 0f);
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[RandomEncountersCompat] Retire: " + e.Message); }
        }

        private static void StopHostEncountersOnAuthorityLoss()
        {
            _encounterEpoch++;
            var runs = _runs.ToArray();
            _runs.Clear();
            foreach (var run in runs)
            {
                try { if (run.Generator != null) run.Generator.StopCoroutine(run.Routine); }
                catch (Exception e) { Plugin.Logger?.LogWarning("[RandomEncountersCompat] Stop: " + e.Message); }
                RetireRun(run);
            }
        }

        private static bool OwnsRunningEncounter(string name)
        {
            var encounter = Host ? GetEncounter(name) : null;
            return encounter != null && _runs.Exists(run => ReferenceEquals(run.Encounter, encounter));
        }

        // Native Generate can start fishing, loot and weather logic, not only
        // visuals. A missing remote producer must not turn a follower into a
        // second owner of mutable encounters.
        private static bool PreClientSkip() => !ClientInSession;
        private static bool PreClientLoadEncounter() => !ClientInSession;
        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        // Assets load after detection. Cache the accessor, never the initial null prefab.
        private static Func<GameObject> ResolveWreckageAsset(Type loader, string name)
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var getter = loader?.GetProperty(name, flags)?.GetGetMethod(true);
            if (getter != null && getter.ReturnType == typeof(GameObject) && getter.GetParameters().Length == 0)
                return (Func<GameObject>)Delegate.CreateDelegate(typeof(Func<GameObject>), getter);
            Plugin.Logger?.LogWarning("[RandomEncountersCompat] Missing static GameObject property AssetLoader." + name);
            return null;
        }

        // Intercept asset-bundle wreckage on host so it is NOT registered as a SaveablePrefab
        // (which is absent from PrefabsDirectory and would confuse ItemSync) and relay it explicitly.
        private static bool PreFlotsamSpawnItem(Vector3 __0, GameObject __1, float __2, bool __3)
        {
            if (ClientInSession) return false;
            if (!__3 || !Active || !Host || __1 == null) return true;
            try
            {
                bool isHull = __1 == _assetHull?.Invoke();
                if (!isHull && __1 != _assetSmallWreck?.Invoke()) return true; // not one of our two transient assets
                Vector3 pos = __0;
                pos.y = OceanHeight.GetHeight(_heightHelper, pos);
                Quaternion rot = Quaternion.Euler(
                    UnityEngine.Random.Range(0, 360),
                    UnityEngine.Random.Range(0, 360),
                    UnityEngine.Random.Range(0, 360));
                Vector3 real = CoordSpace.LocalToReal(pos);
                var msg = new EncounterStateMsg
                {
                    Kind = EncounterSyncKind.WreckageSpawn,
                    Flag = isHull,
                    X = real.x, Y = real.y, Z = real.z,
                    Rx = rot.x, Ry = rot.y, Rz = rot.z, Rw = rot.w,
                };
                if (PlaceWreckage(msg, __1, pos, rot, __2))
                    SessionGateway.SendMod(msg, ModFeatures.RandomEncounters, DeliveryMethod.ReliableOrdered);
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[RandomEncountersCompat] PreFlotsamSpawnItem: " + e.Message);
                return false; // never register a managed asset with the native save directory on failure
            }
        }

        // RE checks distance from the local observer every frame. A follower that
        // retires a slot early cannot recover it until the next complete census.
        private static bool PreCheckWhaleDistance() => !ClientActive;

        // For a leader that keeps its role under another bubble ID. The server holds no encounters for that
        // bubble, or those of the leader that led it before, and the crew has just been given them.
        internal static void RequestEncounterCensus()
        {
            _whaleCensusPending = true;
            _sendFullEffects = true;
        }

        private static void PostSpawnWhale(int __0)
        {
            try
            {
                if (!Active || !Host || _fWhaleSpawns == null || !SessionGateway.HasRemoteModFeature(ModFeatures.RandomEncounters)) return;
                var list = _fWhaleSpawns.GetValue(null) as IList;
                if (list == null || __0 < 0 || __0 >= list.Count || __0 >= 255) return;
                var go = list[__0] as GameObject;
                if (go != null && go.activeSelf) PublishWhale((byte)__0, go);
                // Overlapping runs reuse slots starting at zero. RE increments its saved
                // count even when the slot was already active, unlike the receiving peer.
                if (_pActiveWhales != null)
                {
                    int count = 0;
                    foreach (GameObject whale in list)
                        if (whale != null && whale.activeSelf) count++;
                    _pActiveWhales.SetValue(null, count, null);
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[RandomEncountersCompat] PostSpawnWhale: " + e.Message); }
        }

        private static void PublishWhale(byte slot, GameObject go)
        {
            Vector3 real = CoordSpace.LocalToReal(go.transform.position);
            SessionGateway.SendMod(new EncounterStateMsg
            {
                Kind = EncounterSyncKind.WhaleSpawn,
                Index = slot,
                FloatArg = go.transform.localScale.x,
                X = real.x, Y = real.y, Z = real.z,
                Ry = go.transform.eulerAngles.y,
            }, ModFeatures.RandomEncounters, DeliveryMethod.ReliableOrdered);
            _publishedWhales.Add(slot);
        }

        // The vendor recycles its whale pool through CheckWhaleDistance, not Destroy.
        // Observe actual active slots rather than asking peers to clear unrelated encounters.
        private static void ReconcileHostWhales()
        {
            if (SeaLifeCompat.ReleasedFromRandomEncounters ||
                !SessionGateway.HasRemoteModFeature(ModFeatures.RandomEncounters) ||
                _pWhalesReady?.GetValue(null, null) as bool? != true ||
                !(_fWhaleSpawns?.GetValue(null) is IList list)) return;
            bool full = _whaleCensusPending;
            for (int i = 0; i < list.Count && i < 255; ++i)
            {
                byte slot = (byte)i;
                var go = list[i] as GameObject;
                if (go == null) continue;
                if (go.activeSelf)
                {
                    if (full || !_publishedWhales.Contains(slot)) PublishWhale(slot, go);
                }
                else if (full || _publishedWhales.Contains(slot))
                {
                    _publishedWhales.Remove(slot);
                    SessionGateway.SendMod(new EncounterStateMsg { Kind = EncounterSyncKind.WhaleRetired, Index = slot },
                        ModFeatures.RandomEncounters, DeliveryMethod.ReliableOrdered);
                }
            }
            _whaleCensusPending = false;
        }
        private static void PostTriggerEntrance()
        {
            try
            {
                if (!Active || !Host) return;
                SessionGateway.SendMod(new EncounterStateMsg
                {
                    Kind = EncounterSyncKind.WhaleSpawn,
                    Index = 255,
                    Flag = true,
                }, ModFeatures.RandomEncounters, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[RandomEncountersCompat] PostTriggerEntrance: " + e.Message);
            }
        }

        public static void Tick()
        {
            if (!Active || !GameState.playing || GameState.currentlyLoading) return;
            if (Host) TickHost();
            else TickClient();
        }

        private static void TickHost()
        {
            if (Time.unscaledTime < _nextHostPoll) return;
            _nextHostPoll = Time.unscaledTime + 0.25f;
            try
            {
                // 1. Dense Fog
                bool fogCleared = _fFogCleared == null || (bool)_fFogCleared.GetValue(null);
                bool fogClearing = _fClearFog != null && (bool)_fClearFog.GetValue(null);
                bool fogActive = !fogCleared;
                if (_sendFullEffects || fogActive != _hostFogActive || (fogActive && fogClearing != _hostFogClearing))
                {
                    _hostFogActive = fogActive;
                    _hostFogClearing = fogClearing;
                    float density = _fCurFogDensity != null ? (float)_fCurFogDensity.GetValue(null) : 0f;
                    SessionGateway.SendMod(new EncounterStateMsg
                    {
                        Kind = EncounterSyncKind.DenseFog,
                        Flag = fogActive,
                        Flag2 = fogClearing,
                        FloatArg = density,
                    }, ModFeatures.RandomEncounters, DeliveryMethod.ReliableOrdered);
                }

                // 2. Fishing Bonanza
                var bonanza = GetEncounter("Fishing Bonanza");
                bool bonanzaActive = bonanza != null && (bool)_pIsActive.GetValue(bonanza, null);
                float rem = bonanza != null && _pTimeRemaining != null ? (float)_pTimeRemaining.GetValue(bonanza, null) : 0f;
                if (_sendFullEffects || bonanzaActive != _hostBonanzaActive)
                {
                    _hostBonanzaActive = bonanzaActive;
                    SessionGateway.SendMod(new EncounterStateMsg
                    {
                        Kind = EncounterSyncKind.FishingBonanza,
                        Flag = bonanzaActive,
                        FloatArg = rem,
                    }, ModFeatures.RandomEncounters, DeliveryMethod.ReliableOrdered);
                }

                // 3. Intense Storm
                byte stormPhase = ReadHostStormPhase();
                if (stormPhase == 0 && (_savedCrest || _savedLightning || _savedRegion))
                {
                    // Upstream restores Weather.currentRegion, which may have changed mid-storm.
                    ApplyClientStorm(0);
                }
                if (_sendFullEffects || stormPhase != _hostStormPhase)
                {
                    _hostStormPhase = stormPhase;
                    SessionGateway.SendMod(new EncounterStateMsg
                    {
                        Kind = EncounterSyncKind.IntenseStorm,
                        Index = stormPhase,
                    }, ModFeatures.RandomEncounters, DeliveryMethod.ReliableOrdered);
                }
                ReconcileHostWhales();
                _sendFullEffects = false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[RandomEncountersCompat] TickHost: " + e.Message);
            }
        }

        private static byte ReadHostStormPhase()
        {
            var storm = GetEncounter("Intense Storm");
            if (storm == null || !(bool)_pIsActive.GetValue(storm, null)) return 0;
            var crest = _fOceanUpdaterCrest?.GetValue(null) as OceanUpdaterCrest;
            if (crest != null && Mathf.Abs(crest.inertiaWindScale - 0.22f) < 0.01f) return 2;
            return 1;
        }

        private static void TickClient()
        {
            try
            {
                _pendingWhales.Retry(TryApplyClientWhale);
                if (_clientBonanzaActive && _clientSeagulls != null && GameState.currentBoat != null)
                {
                    Vector3 target = GameState.currentBoat.position + GameState.currentBoat.up * 40f;
                    _clientSeagulls.transform.position = Vector3.Lerp(_clientSeagulls.transform.position, target, 0.2f * Time.deltaTime);
                    Vector3 euler = _clientSeagulls.transform.eulerAngles;
                    euler.y = Mathf.LerpAngle(euler.y, GameState.currentBoat.eulerAngles.y - 90f, 0.2f * Time.deltaTime);
                    _clientSeagulls.transform.rotation = Quaternion.Euler(euler);
                }
            }
            catch { }
        }

        public static void OnRemote(EncounterStateMsg msg)
        {
            if (!SyncEnabled || msg == null) return;
            bool serverPush = SessionGateway.IsServerPushInDedicated();
            bool producer = SessionGateway.HasRemoteModFeature(ModFeatures.RandomEncounters);
            try
            {
                // Authoritative scoped clear remains valid even when the new producer does not
                // support RE. Non-clear snapshots require the negotiated producer as before.
                if (serverPush && msg.Kind == EncounterSyncKind.ClearAll)
                {
                    ClearWreckage();
                    if (!Host) ClearWhales();
                    if (!producer) { RestoreClientOverrides(); return; }
                }
                if (!ClientActive && !(serverPush && producer)) return;
                if (serverPush && Host && msg.Kind != EncounterSyncKind.WreckageSpawn) return;
                switch (msg.Kind)
                {
                    case EncounterSyncKind.ClearAll:
                        ApplyClientFog(false, true, 0f);
                        ApplyClientBonanza(false, 0f);
                        ApplyClientStorm(0);
                        break;
                    case EncounterSyncKind.DenseFog:
                        ApplyClientFog(msg.Flag, msg.Flag2, msg.FloatArg);
                        break;
                    case EncounterSyncKind.FishingBonanza:
                        ApplyClientBonanza(msg.Flag, msg.FloatArg);
                        break;
                    case EncounterSyncKind.IntenseStorm:
                        ApplyClientStorm(msg.Index);
                        break;
                    case EncounterSyncKind.WreckageSpawn:
                        ApplyClientWreckage(msg);
                        break;
                    case EncounterSyncKind.WhaleSpawn:
                        _pendingWhales.Receive(msg, TryApplyClientWhale);
                        break;
                    case EncounterSyncKind.WhaleRetired:
                        _pendingWhales.Retire(msg.Index);
                        RetireClientWhale(msg.Index);
                        break;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[RandomEncountersCompat] OnRemote: " + e.Message);
            }
        }

        private static object GetEncounter(string name)
        {
            if (_mGetByName == null) return null;
            return _mGetByName.Invoke(null, new object[] { name });
        }

        private static void ApplyClientFog(bool active, bool clearing, float density)
        {
            if (_fFogCleared == null || _fClearFog == null) return;
            float clampedDensity = IsFinite(density) ? Mathf.Clamp(density, 0f, 0.06f) : 0f;
            if (active && !clearing)
            {
                // Avoid calling Spawn() while audio is already muted: Spawn() snapshots current
                // AudioSource volumes as the originals, which would permanently overwrite them with 0.
                if (!_clientFogMuted)
                {
                    PruneWaveSources();
                    _mFogSpawn?.Invoke(null, null);
                }
                else
                {
                    _fFogCleared.SetValue(null, false);
                    _fClearFog.SetValue(null, false);
                }
                if (clampedDensity > 0f && _fCurFogDensity != null) _fCurFogDensity.SetValue(null, clampedDensity);
                SetWaveVolumes(mute: true);
                _clientFogMuted = true;
            }
            else if (active && clearing)
            {
                bool alreadyCleared = (bool)_fFogCleared.GetValue(null);
                if (alreadyCleared && clampedDensity > 0f)
                {
                    // Late join during fade-out: seed fog density so the client observes it clearing.
                    _fFogCleared.SetValue(null, false);
                    _fClearFog.SetValue(null, true);
                    _fCurFogDensity?.SetValue(null, clampedDensity);
                }
                else
                {
                    _mFogClear?.Invoke(null, null);
                }
                SetWaveVolumes(mute: false);
                _clientFogMuted = false;
            }
            else
            {
                bool wasFoggy = !(bool)_fFogCleared.GetValue(null);
                _fFogCleared.SetValue(null, true);
                _fClearFog.SetValue(null, false);
                _fCurFogDensity?.SetValue(null, 0f);
                _fOrigFogDensity?.SetValue(null, 0f);
                if (_clientFogMuted || wasFoggy) SetWaveVolumes(mute: false);
                _clientFogMuted = false;
            }
        }

        private static void PruneWaveSources()
        {
            // The plugin's static dictionary survives a scene reload. Spawn reads every volume.
            if (!(_fWaveAudioSources?.GetValue(null) is IDictionary sources)) return;
            var dead = new List<object>();
            foreach (object key in sources.Keys)
                if ((key as AudioSource) == null) dead.Add(key);
            foreach (object key in dead) sources.Remove(key);
        }

        private static void SetWaveVolumes(bool mute)
        {
            if (_fWaveAudioSources != null)
            {
                var dict = _fWaveAudioSources.GetValue(null) as IDictionary;
                if (dict != null)
                {
                    foreach (DictionaryEntry e in dict)
                    {
                        var src = e.Key as AudioSource;
                        if (src == null) continue;
                        src.volume = mute ? 0f : (float)e.Value;
                    }
                }
            }
            if (_fWindAudioSource != null)
            {
                object tuple = _fWindAudioSource.GetValue(null);
                if (tuple != null)
                {
                    var t = tuple.GetType();
                    var src = t.GetField("Item1")?.GetValue(tuple) as AudioSource;
                    var orig = t.GetField("Item2")?.GetValue(tuple);
                    if (src != null && orig is float origVol)
                        src.volume = mute ? 0.0001f : origVol;
                }
            }
        }

        private static void ApplyClientBonanza(bool active, float remainingSec)
        {
            float safeRemaining = IsFinite(remainingSec) && remainingSec > 0f ? remainingSec : 0f;
            var bonanza = GetEncounter("Fishing Bonanza");
            if (bonanza != null)
            {
                _pIsActive.SetValue(bonanza, active, null);
                if (_pTimeRemaining != null) _pTimeRemaining.SetValue(bonanza, active ? Math.Max(1f, safeRemaining) : 0f, null);
            }
            _clientBonanzaActive = active;
            if (!active)
            {
                if (_clientSeagulls != null)
                {
                    UnityEngine.Object.Destroy(_clientSeagulls);
                    _clientSeagulls = null;
                }
                return;
            }
            if (_clientSeagulls != null || Refs.shiftingWorld == null) return;
            var template = _fSeagulls?.GetValue(null) as Seagulls;
            if (template == null) template = Refs.shiftingWorld.GetComponentInChildren<Seagulls>(true);
            if (template == null) return;
            _fSeagulls?.SetValue(null, template);
            _clientSeagulls = UnityEngine.Object.Instantiate(template.gameObject, Refs.shiftingWorld);
            _clientSeagulls.SetActive(true);
            if (GameState.currentBoat != null)
                _clientSeagulls.transform.position = GameState.currentBoat.position + GameState.currentBoat.up * 40f;
            var audio = _clientSeagulls.GetComponent<AudioSource>();
            if (audio != null && audio.clip != null) audio.PlayOneShot(audio.clip);
            var ps = _clientSeagulls.GetComponent<ParticleSystem>();
            if (ps != null)
            {
                var main = ps.main;
                main.maxParticles = 25;
                main.startLifetime = Mathf.Max(5f, safeRemaining > 0f ? safeRemaining : 300f);
                var em = ps.emission;
                em.enabled = true;
            }
        }

        private static void CaptureStormBaselineIfNeeded()
        {
            var crest = _fOceanUpdaterCrest?.GetValue(null) as OceanUpdaterCrest;
            if (crest == null) crest = UnityEngine.Object.FindObjectOfType<OceanUpdaterCrest>();
            var ws = WeatherStorms.instance;
            var storm = ws != null ? ws.GetCurrentStorm() : null;
            var lightning = storm != null && storm.transform.childCount > 3
                ? storm.transform.GetChild(3).GetComponent<WanderingStormLightning>() : null;
            var region = RegionBlender.instance != null && _fCurrentTargetRegion != null
                ? _fCurrentTargetRegion.GetValue(RegionBlender.instance) as Region : null;

            if (!_savedCrest && crest != null)
            {
                _clientCrest = crest;
                _origInertiaWindScale = crest.inertiaWindScale;
                _origWindSpeedMult = _fWindSpeedMult != null ? (float)_fWindSpeedMult.GetValue(crest) : 1f;
                _origSmallWavesMult = _fSmallWavesMult != null ? (float)_fSmallWavesMult.GetValue(crest) : 1f;
                _savedCrest = true;
            }
            if (!_savedLightning && lightning != null && _fLightningInterval != null)
            {
                _clientStormLightning = lightning;
                _origLightningInterval = (float)_fLightningInterval.GetValue(lightning);
                _savedLightning = true;
            }
            if (!_savedRegion && region != null && region.stormWeather != null && region.stormWeather.particles != null)
            {
                _clientStormRegion = region;
                _origRainDensity = region.stormWeather.particles.rainDensity;
                _savedRegion = true;
            }
        }

        private static void ApplyClientStorm(byte phase)
        {
            _clientStormPhase = phase;
            if (phase == 0)
            {
                if (_savedStormWind) Wind.currentBaseWind = _originalStormWind;
                _savedStormWind = false;
                if (_savedLightning && _clientStormLightning != null && _fLightningInterval != null)
                    _fLightningInterval.SetValue(_clientStormLightning, _origLightningInterval);
                if (_savedRegion && _clientStormRegion != null && _clientStormRegion.stormWeather != null && _clientStormRegion.stormWeather.particles != null)
                    _clientStormRegion.stormWeather.particles.rainDensity = _origRainDensity;
                if (_savedCrest && _clientCrest != null)
                {
                    _clientCrest.inertiaWindScale = _origInertiaWindScale;
                    _fWindSpeedMult?.SetValue(_clientCrest, _origWindSpeedMult);
                    _fSmallWavesMult?.SetValue(_clientCrest, _origSmallWavesMult);
                }
                _savedCrest = false;
                _savedLightning = false;
                _savedRegion = false;
                _clientStormLightning = null;
                _clientStormRegion = null;
                _clientCrest = null;
                return;
            }

            CaptureStormBaselineIfNeeded();
            var lightning = _clientStormLightning;
            var region = _clientStormRegion;
            var crest = _clientCrest;
            if (lightning != null && _fLightningInterval != null)
                _fLightningInterval.SetValue(lightning, 5f);
            if (region != null && region.stormWeather != null && region.stormWeather.particles != null)
                region.stormWeather.particles.rainDensity = 70f;
            if (phase >= 2 && crest != null)
            {
                crest.inertiaWindScale = 0.22f;
                _fWindSpeedMult?.SetValue(crest, 5f);
                _fSmallWavesMult?.SetValue(crest, 0.4f);
            }
        }

        private static void ApplyClientWreckage(EncounterStateMsg msg)
        {
            if (!IsFinite(msg.X) || !IsFinite(msg.Y) || !IsFinite(msg.Z) ||
                !IsFinite(msg.Rx) || !IsFinite(msg.Ry) || !IsFinite(msg.Rz) || !IsFinite(msg.Rw)) return;
            var prefab = (msg.Flag ? _assetHull : _assetSmallWreck)?.Invoke();
            if (prefab == null) return;
            Vector3 pos = CoordSpace.RealToLocal(new Vector3(msg.X, msg.Y, msg.Z));
            Quaternion rot = new Quaternion(msg.Rx, msg.Ry, msg.Rz, msg.Rw);
            PlaceWreckage(msg, prefab, pos, rot, null);
        }

        private static bool PlaceWreckage(EncounterStateMsg msg, GameObject prefab, Vector3 pos, Quaternion rot, float? amount)
        {
            if (_wreckage.Contains(msg)) return false;
            var go = UnityEngine.Object.Instantiate(prefab, pos, rot);
            bool retained = false;
            try
            {
                var item = go.GetComponent<ShipItem>();
                if (item != null)
                {
                    item.sold = true;
                    if (amount.HasValue) item.health = item.amount = amount.Value;
                    item.unclickable = true;
                }
                if (Refs.shiftingWorld != null) go.transform.parent = Refs.shiftingWorld;
                return retained = _wreckage.Add(msg, go, RetireWreckage);
            }
            finally { if (!retained) RetireWreckage(go); }
        }

        private static bool TryApplyClientWhale(EncounterStateMsg msg)
        {
            if (SeaLifeCompat.ReleasedFromRandomEncounters) return true;
            if (_pWhalesReady == null || !(bool)_pWhalesReady.GetValue(null, null)) return false;
            if (msg.Flag && msg.Index == 255)
            {
                _mTriggerEntrance?.Invoke(null, null);
                return true;
            }
            var list = _fWhaleSpawns?.GetValue(null) as IList;
            if (list == null || msg.Index >= list.Count) return false;
            var go = list[msg.Index] as GameObject;
            if (go == null) return false;
            if (!IsFinite(msg.X) || !IsFinite(msg.Y) || !IsFinite(msg.Z) || !IsFinite(msg.Ry) || !IsFinite(msg.FloatArg)) return true;
            bool wasActive = go.activeSelf;
            go.transform.position = CoordSpace.RealToLocal(new Vector3(msg.X, msg.Y, msg.Z));
            go.transform.rotation = Quaternion.Euler(0f, msg.Ry, 0f);
            float scale = msg.FloatArg > 0.1f ? msg.FloatArg : 1f;
            go.transform.localScale = new Vector3(scale, scale, scale);
            go.SetActive(true);
            if (!wasActive && _pActiveWhales != null)
            {
                int count = (int)_pActiveWhales.GetValue(null, null);
                _pActiveWhales.SetValue(null, count + 1, null);
            }
            return true;
        }
        private static void RetireClientWhale(byte slot)
        {
            if (!(_fWhaleSpawns?.GetValue(null) is IList list) || slot >= list.Count) return;
            var go = list[slot] as GameObject;
            if (go == null || !go.activeSelf) return;
            go.SetActive(false);
            if (_pActiveWhales != null)
            {
                int count = (int)_pActiveWhales.GetValue(null, null);
                _pActiveWhales.SetValue(null, Math.Max(0, count - 1), null);
            }
        }
    }
}
