using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Lazily resolves game audio clips for player actions (eating, drinking, pouring, pipe smoking, splashes)
    /// and synthesizes deterministic procedural fallback/social clips (splash, mug clink, clap).
    /// </summary>
    internal static class PlayerActionAudioCatalog
    {
        private const int ProceduralSampleRate = 22050;

        private static readonly AccessTools.FieldRef<MouthCol, AudioSource> MouthEatRef = InitAudioFieldRef<MouthCol, AudioSource>("eatAudio");
        private static readonly AccessTools.FieldRef<MouthCol, AudioSource> MouthDrinkRef = InitAudioFieldRef<MouthCol, AudioSource>("drinkAudio");
        private static readonly AccessTools.FieldRef<PipeExhaleEffect, AudioSource> ExhaleAudioRef = InitAudioFieldRef<PipeExhaleEffect, AudioSource>("audio");
        private static readonly AccessTools.FieldRef<UISoundPlayer, AudioClip> UiPourRef = InitAudioFieldRef<UISoundPlayer, AudioClip>("liquidPour");
        private static readonly AccessTools.FieldRef<UISoundPlayer, AudioClip> UiGoldRef = InitAudioFieldRef<UISoundPlayer, AudioClip>("gold");
        private static readonly AccessTools.FieldRef<BoatSplash, AudioSource> BoatSplashAudioRef = InitAudioFieldRef<BoatSplash, AudioSource>("audio");
        private static readonly AccessTools.FieldRef<ShipItemPipe, AudioSource> PipeInhaleRef = InitAudioFieldRef<ShipItemPipe, AudioSource>("inhaleAudio");
        private static readonly AccessTools.FieldRef<ShipItemPipe, AudioSource> PipeSparkRef = InitAudioFieldRef<ShipItemPipe, AudioSource>("sparkAudio");
        private static readonly AccessTools.FieldRef<UISoundPlayer, AudioClip[]> UiSoundsRef = InitAudioFieldRef<UISoundPlayer, AudioClip[]>("uiSounds");
        private static readonly AccessTools.FieldRef<UISoundPlayer, AudioClip[]> ParchmentSoundsRef = InitAudioFieldRef<UISoundPlayer, AudioClip[]>("parchmentSounds");
        private static readonly AccessTools.FieldRef<UISoundPlayer, AudioClip> ParchmentOpenRef = InitAudioFieldRef<UISoundPlayer, AudioClip>("parchmentOpen");
        private static readonly AccessTools.FieldRef<UISoundPlayer, AudioClip> ParchmentCloseRef = InitAudioFieldRef<UISoundPlayer, AudioClip>("parchmentClose");
        private static readonly AccessTools.FieldRef<UISoundPlayer, AudioClip[]> WritingSoundsRef = InitAudioFieldRef<UISoundPlayer, AudioClip[]>("writingSounds");
        private static readonly AccessTools.FieldRef<ShipItemFishingRod, AudioSource> RodReelAudioRef = InitAudioFieldRef<ShipItemFishingRod, AudioSource>("reelAudio");
        private static readonly AccessTools.FieldRef<ShipItemFishingRod, bool> RodThrowingRef = InitAudioFieldRef<ShipItemFishingRod, bool>("throwing");
        private static readonly AccessTools.FieldRef<Cleaner, AudioSource> CleanerAudioRef = InitAudioFieldRef<Cleaner, AudioSource>("audio");
        private static readonly AccessTools.FieldRef<WinchAudioPlayer, AudioSource[]> WinchAudiosRef = InitAudioFieldRef<WinchAudioPlayer, AudioSource[]>("audios");

        private static AccessTools.FieldRef<T, TField> InitAudioFieldRef<T, TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, TField>(name); }
            catch { return null; }
        }

        private static readonly FieldInfo MouthEatField = AccessTools.Field(typeof(MouthCol), "eatAudio");
        private static readonly FieldInfo MouthDrinkField = AccessTools.Field(typeof(MouthCol), "drinkAudio");
        private static readonly FieldInfo ExhaleAudioField = AccessTools.Field(typeof(PipeExhaleEffect), "audio");
        private static readonly FieldInfo UiPourField = AccessTools.Field(typeof(UISoundPlayer), "liquidPour");
        private static readonly FieldInfo UiGoldField = AccessTools.Field(typeof(UISoundPlayer), "gold");
        private static readonly FieldInfo BoatSplashAudioField = AccessTools.Field(typeof(BoatSplash), "audio");
        private static readonly FieldInfo PipeInhaleField = AccessTools.Field(typeof(ShipItemPipe), "inhaleAudio");
        private static readonly FieldInfo PipeSparkField = AccessTools.Field(typeof(ShipItemPipe), "sparkAudio");
        private static readonly FieldInfo UiSoundsField = AccessTools.Field(typeof(UISoundPlayer), "uiSounds");
        private static readonly FieldInfo ParchmentSoundsField = AccessTools.Field(typeof(UISoundPlayer), "parchmentSounds");
        private static readonly FieldInfo ParchmentOpenField = AccessTools.Field(typeof(UISoundPlayer), "parchmentOpen");
        private static readonly FieldInfo ParchmentCloseField = AccessTools.Field(typeof(UISoundPlayer), "parchmentClose");
        private static readonly FieldInfo WritingSoundsField = AccessTools.Field(typeof(UISoundPlayer), "writingSounds");
        private static readonly FieldInfo RodReelAudioField = AccessTools.Field(typeof(ShipItemFishingRod), "reelAudio");
        private static readonly FieldInfo RodThrowingField = AccessTools.Field(typeof(ShipItemFishingRod), "throwing");
        private static readonly FieldInfo CleanerAudioField = AccessTools.Field(typeof(Cleaner), "audio");
        private static readonly FieldInfo WinchAudiosField = AccessTools.Field(typeof(WinchAudioPlayer), "audios");

        private static readonly HashSet<string> Warned = new HashSet<string>();

        private static float _retryAt;
        private static bool _coreReady;
        private static bool _hasAnyCore;
        private static bool _splashChecked;
        private static bool _prefabOptionalScanned;
        private static bool _loggedReady;

        private static AudioClip _eatClip;
        private static AudioClip _drinkClip;
        private static AudioClip _pourClip;
        private static AudioClip _exhaleClip;
        private static AudioClip _splashClip;
        private static AudioClip _proceduralSplash;
        private static AudioClip _clinkClip;
        private static AudioClip _clapClip;
        private static AudioClip _pipeInhaleClip;
        private static AudioClip _pipeSparkClip;
        private static AudioClip[] _uiSounds;
        private static AudioClip[] _parchmentClips;
        private static AudioClip[] _writingClips;
        private static AudioClip _parchmentOpenClip;
        private static AudioClip _parchmentCloseClip;
        private static AudioClip _rodReelClip;
        private static AudioClip _broomClip;
        private static AudioClip _winchClip;
        private static AudioClip _oarClip;
        private static AudioClip _yawnClip;
        private static AudioClip _snoreClip;
        private static AudioClip _stomachGrowlClip;
        private static AudioClip _catchClip;
        private static AudioClip _goldClip;
        private static AudioSource _localSource;

        public static AudioSource EatSource { get; private set; }
        public static AudioSource DrinkSource { get; private set; }
        internal static float CrewVolume => Plugin.Cfg != null ? Mathf.Clamp01(Plugin.Cfg.CrewSoundsVolume.Value) : 1f;

        public static AudioClip EatClip
        {
            get
            {
                if (_eatClip == null) Ready();
                return _eatClip;
            }
        }

        public static AudioClip DrinkClip
        {
            get
            {
                if (_drinkClip == null) Ready();
                return _drinkClip;
            }
        }

        public static AudioClip PourClip
        {
            get
            {
                if (_pourClip == null) Ready();
                return _pourClip;
            }
        }

        public static AudioClip ExhaleClip
        {
            get
            {
                if (_exhaleClip == null) Ready();
                return _exhaleClip;
            }
        }

        public static AudioClip SplashClip
        {
            get
            {
                if (!_splashChecked && _splashClip == null) Ready();
                if (_splashClip != null) return _splashClip;
                return _proceduralSplash ?? (_proceduralSplash = BuildSplashClip());
            }
        }

        public static AudioClip ClinkClip => _clinkClip ?? (_clinkClip = BuildClinkClip());
        public static AudioClip ClapClip => _clapClip ?? (_clapClip = BuildClapClip());

        public static AudioClip PipeInhaleClip
        {
            get
            {
                if (_pipeInhaleClip == null) Ready();
                return _pipeInhaleClip;
            }
        }

        public static AudioClip PipeSparkClip
        {
            get
            {
                if (_pipeSparkClip == null) Ready();
                return _pipeSparkClip;
            }
        }

        public static AudioClip ParchmentOpenClip
        {
            get
            {
                if (_parchmentOpenClip == null) Ready();
                return _parchmentOpenClip;
            }
        }

        public static AudioClip ParchmentCloseClip
        {
            get
            {
                if (_parchmentCloseClip == null) Ready();
                return _parchmentCloseClip;
            }
        }

        public static AudioClip ParchmentRustleClip
        {
            get
            {
                if (_parchmentClips == null) Ready();
                return PickRandom(_parchmentClips);
            }
        }

        public static AudioClip WritingClip
        {
            get
            {
                if (_writingClips == null) Ready();
                return PickRandom(_writingClips);
            }
        }

        public static AudioClip RodReelClip
        {
            get
            {
                if (_rodReelClip == null) Ready();
                return _rodReelClip;
            }
        }

        public static AudioClip BroomClip
        {
            get
            {
                if (_broomClip == null) Ready();
                return _broomClip;
            }
        }

        public static AudioClip WinchClip
        {
            get
            {
                if (_winchClip == null) Ready();
                return _winchClip;
            }
        }

        public static AudioClip OarClip
        {
            get
            {
                if (_oarClip == null) Ready();
                return _oarClip;
            }
        }
        public static AudioClip YawnClip => _yawnClip ?? (_yawnClip = BuildYawnClip());
        public static AudioClip SnoreClip => _snoreClip ?? (_snoreClip = BuildSnoreClip());
        public static AudioClip StomachGrowlClip => _stomachGrowlClip ?? (_stomachGrowlClip = BuildStomachGrowlClip());
        public static AudioClip CatchClip => _catchClip ?? (_catchClip = BuildCatchClip());
        internal static AudioClip GoldClip
        {
            get
            {
                if (_goldClip == null) Ready();
                return _goldClip;
            }
        }

        internal static AudioClip UiClip(UISounds sound)
        {
            if (_uiSounds == null) Ready();
            int index = (int)sound;
            if (_uiSounds == null || index < 0 || index >= _uiSounds.Length) return null;
            return _uiSounds[index];
        }

        private static AudioClip PickRandom(AudioClip[] clips)
        {
            if (clips == null || clips.Length == 0) return null;
            return clips[UnityEngine.Random.Range(0, clips.Length)];
        }

        private static bool AllOptionalClipsCached()
        {
            return _uiSounds != null &&
                   _parchmentClips != null &&
                   _parchmentOpenClip != null &&
                   _parchmentCloseClip != null &&
                   _writingClips != null &&
                   _winchClip != null &&
                   _goldClip != null &&
                   (_splashChecked || !GameState.playing) &&
                   _pipeInhaleClip != null &&
                   _pipeSparkClip != null &&
                   _rodReelClip != null &&
                   _broomClip != null &&
                   _oarClip != null;
        }

        private static void ScanOptionalFromPrefabs()
        {
            var dir = PrefabsDirectory.instance?.directory;
            if (dir == null || dir.Length == 0) return;
            _prefabOptionalScanned = true;
            for (int i = 0; i < dir.Length; i++)
            {
                var go = dir[i];
                if (go == null) continue;
                if (_pipeInhaleClip == null || _pipeSparkClip == null)
                {
                    var pipe = go.GetComponent<ShipItemPipe>();
                    if (pipe != null) CachePipeClips(pipe);
                }
                if (_rodReelClip == null)
                {
                    var rod = go.GetComponent<ShipItemFishingRod>();
                    if (rod != null) CacheRodClip(rod);
                }
                if (_broomClip == null)
                {
                    var cleaner = go.GetComponentInChildren<Cleaner>(true);
                    if (cleaner != null) CacheCleanerClip(cleaner);
                }
                if (_oarClip == null)
                {
                    var oar = go.GetComponent<ShipItemOar>();
                    if (oar != null) CacheOarClip(oar);
                }
            }
        }

        /// <summary>Caches clips from scene singletons, retrying at most once every 2 seconds until ready.</summary>
        public static bool Ready()
        {
            if (EatSource == null || DrinkSource == null)
            {
                _coreReady = false;
                _loggedReady = false;
                _splashChecked = false;
            }
            else if (_coreReady && AllOptionalClipsCached())
            {
                return true;
            }

            if (Time.unscaledTime < _retryAt) return _hasAnyCore;
            _retryAt = Time.unscaledTime + 2f;

            try
            {
                if (Refs.playerMouthCol != null)
                {
                    if (EatSource == null)
                        EatSource = MouthEatRef != null ? MouthEatRef(Refs.playerMouthCol) : MouthEatField?.GetValue(Refs.playerMouthCol) as AudioSource;
                    if (EatSource != null && EatSource.clip != null)
                        _eatClip = EatSource.clip;

                    if (DrinkSource == null)
                        DrinkSource = MouthDrinkRef != null ? MouthDrinkRef(Refs.playerMouthCol) : MouthDrinkField?.GetValue(Refs.playerMouthCol) as AudioSource;
                    if (DrinkSource != null && DrinkSource.clip != null)
                        _drinkClip = DrinkSource.clip;
                }

                if (_exhaleClip == null && PipeExhaleEffect.instance != null)
                {
                    var exhaleSrc = ExhaleAudioRef != null ? ExhaleAudioRef(PipeExhaleEffect.instance) : ExhaleAudioField?.GetValue(PipeExhaleEffect.instance) as AudioSource;
                    if (exhaleSrc != null && exhaleSrc.clip != null) _exhaleClip = exhaleSrc.clip;
                }

                if (_pourClip == null && UISoundPlayer.instance != null)
                    _pourClip = UiPourRef != null ? UiPourRef(UISoundPlayer.instance) : UiPourField?.GetValue(UISoundPlayer.instance) as AudioClip;

                if (UISoundPlayer.instance != null)
                {
                    if (_uiSounds == null)
                        _uiSounds = UiSoundsRef != null ? UiSoundsRef(UISoundPlayer.instance) : UiSoundsField?.GetValue(UISoundPlayer.instance) as AudioClip[];
                    if (_parchmentClips == null)
                        _parchmentClips = ParchmentSoundsRef != null ? ParchmentSoundsRef(UISoundPlayer.instance) : ParchmentSoundsField?.GetValue(UISoundPlayer.instance) as AudioClip[];
                    if (_parchmentOpenClip == null)
                        _parchmentOpenClip = ParchmentOpenRef != null ? ParchmentOpenRef(UISoundPlayer.instance) : ParchmentOpenField?.GetValue(UISoundPlayer.instance) as AudioClip;
                    if (_parchmentCloseClip == null)
                        _parchmentCloseClip = ParchmentCloseRef != null ? ParchmentCloseRef(UISoundPlayer.instance) : ParchmentCloseField?.GetValue(UISoundPlayer.instance) as AudioClip;
                    if (_writingClips == null)
                        _writingClips = WritingSoundsRef != null ? WritingSoundsRef(UISoundPlayer.instance) : WritingSoundsField?.GetValue(UISoundPlayer.instance) as AudioClip[];
                    if (_goldClip == null)
                        _goldClip = UiGoldRef != null ? UiGoldRef(UISoundPlayer.instance) : UiGoldField?.GetValue(UISoundPlayer.instance) as AudioClip;
                }

                if (_winchClip == null && WinchAudioPlayer.instance != null)
                {
                    var audios = WinchAudiosRef != null ? WinchAudiosRef(WinchAudioPlayer.instance) : WinchAudiosField?.GetValue(WinchAudioPlayer.instance) as AudioSource[];
                    if (audios != null)
                    {
                        for (int i = 0; i < audios.Length; i++)
                        {
                            if (audios[i] != null && audios[i].clip != null)
                            {
                                _winchClip = audios[i].clip;
                                break;
                            }
                        }
                    }
                }

                if (!_splashChecked && GameState.playing)
                {
                    BoatSplash splash = UnityEngine.Object.FindObjectOfType<BoatSplash>();
                    if (splash != null)
                    {
                        var src = (BoatSplashAudioRef != null ? BoatSplashAudioRef(splash) : BoatSplashAudioField?.GetValue(splash) as AudioSource)
                                  ?? splash.GetComponent<AudioSource>();
                        if (src != null && src.clip != null)
                        {
                            _splashChecked = true;
                            if (!src.loop && src.clip.length <= 3.5f)
                                _splashClip = src.clip;
                        }
                    }
                }

                if (!_prefabOptionalScanned) ScanOptionalFromPrefabs();
                if (GameState.playing)
                {
                    if (_pipeInhaleClip == null || _pipeSparkClip == null)
                    {
                        ShipItemPipe pipe = UnityEngine.Object.FindObjectOfType<ShipItemPipe>();
                        if (pipe != null) CachePipeClips(pipe);
                    }
                    if (_rodReelClip == null)
                    {
                        ShipItemFishingRod rod = UnityEngine.Object.FindObjectOfType<ShipItemFishingRod>();
                        if (rod != null) CacheRodClip(rod);
                    }
                    if (_broomClip == null)
                    {
                        Cleaner cleaner = UnityEngine.Object.FindObjectOfType<Cleaner>();
                        if (cleaner != null) CacheCleanerClip(cleaner);
                    }
                    if (_oarClip == null)
                    {
                        ShipItemOar oar = UnityEngine.Object.FindObjectOfType<ShipItemOar>();
                        if (oar != null) CacheOarClip(oar);
                    }
                }

                _hasAnyCore = _eatClip != null || _drinkClip != null || _exhaleClip != null || _pourClip != null;
                _coreReady = EatSource != null && DrinkSource != null && _exhaleClip != null && _pourClip != null && _splashChecked;
                if (_coreReady && !_loggedReady)
                {
                    _loggedReady = true;
                    Plugin.Logger?.LogInfo("[PlayerActionAudio] clips cached: eat=" + (_eatClip != null) +
                                           " drink=" + (_drinkClip != null) + " pour=" + (_pourClip != null) +
                                           " exhale=" + (_exhaleClip != null) + " gameSplash=" + (_splashClip != null));
                }
                return _hasAnyCore;
            }
            catch (Exception error)
            {
                WarnOnce("ready", "[PlayerActionAudio] catalog load failed: " + error.Message);
                return _hasAnyCore;
            }
        }

        /// <summary>Caches <c>inhaleAudio</c> and <c>sparkAudio</c> clips from a held or scene pipe once.</summary>
        public static void CachePipeClips(ShipItemPipe pipe)
        {
            if (pipe == null) return;
            if (_pipeInhaleClip != null && _pipeSparkClip != null) return;
            try
            {
                if (_pipeInhaleClip == null && (PipeInhaleRef != null || PipeInhaleField != null))
                {
                    var src = PipeInhaleRef != null ? PipeInhaleRef(pipe) : PipeInhaleField.GetValue(pipe) as AudioSource;
                    if (src != null && src.clip != null) _pipeInhaleClip = src.clip;
                }
                if (_pipeSparkClip == null && (PipeSparkRef != null || PipeSparkField != null))
                {
                    var src = PipeSparkRef != null ? PipeSparkRef(pipe) : PipeSparkField.GetValue(pipe) as AudioSource;
                    if (src != null && src.clip != null) _pipeSparkClip = src.clip;
                }
            }
            catch (Exception error)
            {
                WarnOnce("pipe-clips", "[PlayerActionAudio] CachePipeClips failed: " + error.Message);
            }
        }

        internal static bool ReadPipeAudioState(ShipItemPipe pipe, out bool inhaling, out bool sparking)
        {
            inhaling = false;
            sparking = false;
            if (pipe == null) return false;
            try
            {
                if (PipeInhaleRef != null || PipeInhaleField != null)
                {
                    var inhaleSrc = PipeInhaleRef != null ? PipeInhaleRef(pipe) : PipeInhaleField.GetValue(pipe) as AudioSource;
                    inhaling = inhaleSrc != null && inhaleSrc.isPlaying && inhaleSrc.volume > 0.02f;
                }
                if (PipeSparkRef != null || PipeSparkField != null)
                {
                    var sparkSrc = PipeSparkRef != null ? PipeSparkRef(pipe) : PipeSparkField.GetValue(pipe) as AudioSource;
                    sparking = sparkSrc != null && sparkSrc.isPlaying;
                }
                return true;
            }
            catch (Exception error)
            {
                WarnOnce("pipe-state", "[PlayerActionAudio] ReadPipeAudioState failed: " + error.Message);
                return false;
            }
        }

        /// <summary>Caches <c>reelAudio.clip</c> from a fishing rod once.</summary>
        public static void CacheRodClip(ShipItemFishingRod rod)
        {
            if (rod == null || _rodReelClip != null) return;
            try
            {
                var src = (RodReelAudioRef != null ? RodReelAudioRef(rod) : RodReelAudioField?.GetValue(rod) as AudioSource)
                          ?? rod.GetComponentInChildren<AudioSource>(true);
                if (src != null && src.clip != null) _rodReelClip = src.clip;
            }
            catch (Exception error)
            {
                WarnOnce("rod-clip", "[PlayerActionAudio] CacheRodClip failed: " + error.Message);
            }
        }

        internal static void CacheCleanerClip(Cleaner cleaner)
        {
            if (cleaner == null || _broomClip != null) return;
            try
            {
                var src = (CleanerAudioRef != null ? CleanerAudioRef(cleaner) : CleanerAudioField?.GetValue(cleaner) as AudioSource)
                          ?? cleaner.GetComponentInChildren<AudioSource>(true);
                if (src != null && src.clip != null) _broomClip = src.clip;
            }
            catch (Exception error)
            {
                WarnOnce("broom-clip", "[PlayerActionAudio] CacheCleanerClip failed: " + error.Message);
            }
        }

        internal static void CacheOarClip(ShipItemOar oar)
        {
            if (oar == null || _oarClip != null) return;
            try
            {
                var src = oar.audio ?? oar.GetComponentInChildren<AudioSource>(true);
                if (src != null && src.clip != null) _oarClip = src.clip;
            }
            catch (Exception error)
            {
                WarnOnce("oar-clip", "[PlayerActionAudio] CacheOarClip failed: " + error.Message);
            }
        }

        internal static bool ReadRodAudioState(ShipItemFishingRod rod, out bool throwing, out bool reeling)
        {
            throwing = false;
            reeling = false;
            if (rod == null) return false;
            try
            {
                if (RodThrowingRef != null)
                    throwing = RodThrowingRef(rod);
                else if (RodThrowingField != null)
                    throwing = (bool)RodThrowingField.GetValue(rod);
                if (RodReelAudioRef != null || RodReelAudioField != null)
                {
                    var src = RodReelAudioRef != null ? RodReelAudioRef(rod) : RodReelAudioField.GetValue(rod) as AudioSource;
                    reeling = src != null && src.isPlaying && src.volume > 0.08f;
                }
                return true;
            }
            catch (Exception error)
            {
                WarnOnce("rod-state", "[PlayerActionAudio] ReadRodAudioState failed: " + error.Message);
                return false;
            }
        }

        internal static bool IsRemoteBroomAlreadyAudible(uint netId)
        {
            if (netId == 0) return false;
            try
            {
                var broom = ItemSync.Instance?.HeldItemOf(netId) as ShipItemBroom;
                var cleaner = broom != null ? broom.GetComponentInChildren<Cleaner>(true) : null;
                if (cleaner == null) return false;
                CacheCleanerClip(cleaner);
                var src = CleanerAudioRef != null ? CleanerAudioRef(cleaner) : CleanerAudioField?.GetValue(cleaner) as AudioSource;
                return src != null && src.isPlaying && src.volume > 0.15f;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Plays a 2D one-shot on a persistent AudioSource scaled by <c>CrewSoundsVolume</c>.</summary>
        public static void PlayLocalOneShot(PlayerSoundKind kind, float pitch = 1f, float volumeScale = 1f)
        {
            try
            {
                float master = CrewVolume;
                if (master <= 0.001f || volumeScale <= 0f) return;

                AudioClip clip = ClipFor(kind);
                if (clip == null) return;

                var src = EnsureLocalSource();
                src.pitch = Mathf.Clamp(pitch, 0.5f, 2f);
                src.PlayOneShot(clip, Mathf.Clamp01(volumeScale) * master);
            }
            catch (Exception error)
            {
                WarnOnce("local-oneshot", "[PlayerActionAudio] PlayLocalOneShot failed: " + error.Message);
            }
        }

        internal static void PlayLocalCatch(bool big)
        {
            try
            {
                AudioClip clip = CatchClip;
                if (clip == null) return;
                var src = EnsureLocalSource();
                src.pitch = big ? 0.80f : 1.08f;
                src.PlayOneShot(clip, big ? 0.58f : 0.45f);
            }
            catch (Exception error)
            {
                WarnOnce("local-catch", "[PlayerActionAudio] PlayLocalCatch failed: " + error.Message);
            }
        }

        internal static void PlayWorldGoldAt(Vector3 position, float maxDistance = 25f)
        {
            try
            {
                if (Time.timeScale <= 0f || CoopBehaviour.Instance?.WorldGameplayPaused == true) return;
                float master = CrewVolume;
                if (master <= 0.001f) return;
                var cam = CoopBehaviour.Instance?.Players?.PickRenderCamera() ?? Camera.main;
                if (cam == null || (cam.transform.position - position).sqrMagnitude > maxDistance * maxDistance) return;
                AudioClip clip = GoldClip;
                if (clip == null) return;

                var go = new GameObject("CoopWorldGoldAudio");
                go.transform.position = position;
                var src = go.AddComponent<AudioSource>();
                src.playOnAwake = false;
                src.loop = false;
                src.spatialBlend = 1f;
                src.rolloffMode = AudioRolloffMode.Linear;
                src.minDistance = 2f;
                src.maxDistance = maxDistance;
                src.dopplerLevel = 0f;
                if (StepSounds.StepTemplate != null)
                    src.outputAudioMixerGroup = StepSounds.StepTemplate.outputAudioMixerGroup;
                AudioLowPassFilter goldFilter = null;
                float occ = WorldAudioOcclusion.EvaluateInstant(position, null, maxDistance);
                src.volume = WorldAudioOcclusion.ApplyFilterAndGetGain(src, ref goldFilter, occ);
                src.PlayOneShot(clip, 0.75f * master);
                UnityEngine.Object.Destroy(go, Mathf.Max(0.5f, clip.length + 0.2f));
            }
            catch (Exception error)
            {
                WarnOnce("world-gold", "[PlayerActionAudio] PlayWorldGoldAt failed: " + error.Message);
            }
        }

        private static AudioSource EnsureLocalSource()
        {
            if (_localSource == null)
            {
                var go = new GameObject("CoopActionAudioLocal");
                UnityEngine.Object.DontDestroyOnLoad(go);
                _localSource = go.AddComponent<AudioSource>();
                _localSource.playOnAwake = false;
                _localSource.spatialBlend = 0f;
                _localSource.volume = 1f;
            }
            if (_localSource.outputAudioMixerGroup == null && StepSounds.StepTemplate != null)
                _localSource.outputAudioMixerGroup = StepSounds.StepTemplate.outputAudioMixerGroup;
            return _localSource;
        }

        internal static AudioClip ClipFor(PlayerSoundKind kind)
        {
            switch (kind)
            {
                case PlayerSoundKind.EatLoop: return EatClip;
                case PlayerSoundKind.Drink:
                case PlayerSoundKind.Elixir: return DrinkClip;
                case PlayerSoundKind.Pour: return PourClip;
                case PlayerSoundKind.PipeSpark: return PipeSparkClip;
                case PlayerSoundKind.PipeInhale: return PipeInhaleClip;
                case PlayerSoundKind.PipeExhale: return ExhaleClip;
                case PlayerSoundKind.CheersClink: return ClinkClip;
                case PlayerSoundKind.Clap: return ClapClip;
                case PlayerSoundKind.AxeSwing: return UiClip(UISounds.winchClick);
                case PlayerSoundKind.AxeBreak: return UiClip(UISounds.winchUnclick);
                case PlayerSoundKind.KnifeCut: return UiClip(UISounds.itemInventoryOut);
                case PlayerSoundKind.LightSpark: return PipeSparkClip ?? UiClip(UISounds.smallPop);
                case PlayerSoundKind.ParchmentOpen: return ParchmentOpenClip;
                case PlayerSoundKind.ParchmentClose: return ParchmentCloseClip;
                case PlayerSoundKind.ParchmentRustle: return ParchmentRustleClip;
                case PlayerSoundKind.ChartWrite: return UiClip(UISounds.write) ?? WritingClip;
                case PlayerSoundKind.RodCast: return UiClip(UISounds.itemInventoryOut);
                case PlayerSoundKind.RodReel: return RodReelClip;
                case PlayerSoundKind.GearGrab: return UiClip(UISounds.winchClick);
                case PlayerSoundKind.BroomSweep: return BroomClip ?? UiClip(UISounds.oakum);
                case PlayerSoundKind.SleepBreath: return SnoreClip;
                case PlayerSoundKind.OarRow: return OarClip ?? SplashClip;
                case PlayerSoundKind.HammerTap: return UiClip(UISounds.winchClick);
                case PlayerSoundKind.OakumCaulk: return UiClip(UISounds.oakum);
                case PlayerSoundKind.RiggingClimb: return UiClip(UISounds.oakum);
                case PlayerSoundKind.StomachGrowl: return StomachGrowlClip;
                case PlayerSoundKind.ItemCatch: return CatchClip;
                default: return null;
            }
        }

        private static AudioClip BuildSplashClip()
        {
            try
            {
                const float duration = 0.42f;
                int count = Mathf.RoundToInt(duration * ProceduralSampleRate);
                var samples = new float[count];
                var rng = new System.Random(1337);
                float lp1 = 0f, lp2 = 0f;

                for (int i = 0; i < count; i++)
                {
                    float t = i / (float)ProceduralSampleRate;
                    float white = (float)(rng.NextDouble() * 2.0 - 1.0);
                    float alpha = Mathf.Lerp(0.45f, 0.12f, t / duration);
                    lp1 += alpha * (white - lp1);
                    lp2 += (alpha * 0.85f) * (lp1 - lp2);

                    float attack = Mathf.Min(1f, t / 0.015f);
                    float tail = Mathf.Min(1f, (duration - t) / 0.015f);
                    float bubble = 0.72f + 0.28f * Mathf.Sin(t * 42f * Mathf.PI * 2f) * Mathf.Exp(-t / 0.18f);
                    float droplet = Mathf.Exp(-Mathf.Pow((t - 0.14f) / 0.045f, 2f)) * 0.35f;
                    float env = attack * tail * (Mathf.Exp(-t / 0.11f) * bubble + droplet);

                    samples[i] = Mathf.Clamp(lp2 * env * 1.45f, -0.95f, 0.95f);
                }

                AudioClip clip = AudioClip.Create("CoopSplash", count, 1, ProceduralSampleRate, false);
                clip.SetData(samples, 0);
                return clip;
            }
            catch (Exception error)
            {
                WarnOnce("build-splash", "[PlayerActionAudio] BuildSplashClip failed: " + error.Message);
                return null;
            }
        }

        private static AudioClip BuildClinkClip()
        {
            try
            {
                const float duration = 0.22f;
                int count = Mathf.RoundToInt(duration * ProceduralSampleRate);
                var samples = new float[count];
                var rng = new System.Random(4242);

                for (int i = 0; i < count; i++)
                {
                    float t = i / (float)ProceduralSampleRate;
                    float twoPiT = t * Mathf.PI * 2f;
                    float tone = Mathf.Sin(twoPiT * 1850f) * Mathf.Exp(-t / 0.065f) * 0.55f +
                                 Mathf.Sin(twoPiT * 2920f) * Mathf.Exp(-t / 0.042f) * 0.40f;
                    float noise = (float)(rng.NextDouble() * 2.0 - 1.0);
                    float click = noise * Mathf.Exp(-t / 0.0025f) * 0.32f;
                    float fadeIn = Mathf.Min(1f, t / 0.0004f);
                    float fadeOut = Mathf.Min(1f, (duration - t) / 0.006f);

                    samples[i] = Mathf.Clamp((tone + click) * fadeIn * fadeOut * 0.72f, -0.95f, 0.95f);
                }

                AudioClip clip = AudioClip.Create("CoopClink", count, 1, ProceduralSampleRate, false);
                clip.SetData(samples, 0);
                return clip;
            }
            catch (Exception error)
            {
                WarnOnce("build-clink", "[PlayerActionAudio] BuildClinkClip failed: " + error.Message);
                return null;
            }
        }

        private static AudioClip BuildClapClip()
        {
            try
            {
                const float duration = 0.08f;
                int count = Mathf.RoundToInt(duration * ProceduralSampleRate);
                var samples = new float[count];
                var rng = new System.Random(7777);
                float lp = 0f, prevLp = 0f, hp = 0f;

                for (int i = 0; i < count; i++)
                {
                    float t = i / (float)ProceduralSampleRate;
                    float white = (float)(rng.NextDouble() * 2.0 - 1.0);
                    lp += 0.45f * (white - lp);
                    hp = 0.82f * (hp + lp - prevLp);
                    prevLp = lp;

                    float slap1 = Mathf.Exp(-t / 0.015f);
                    float slap2 = t >= 0.011f ? 0.35f * Mathf.Exp(-(t - 0.011f) / 0.014f) : 0f;
                    float fadeOut = Mathf.Min(1f, (duration - t) / 0.005f);

                    samples[i] = Mathf.Clamp(hp * (slap1 + slap2) * fadeOut * 0.85f, -0.95f, 0.95f);
                }

                AudioClip clip = AudioClip.Create("CoopClap", count, 1, ProceduralSampleRate, false);
                clip.SetData(samples, 0);
                return clip;
            }
            catch (Exception error)
            {
                WarnOnce("build-clap", "[PlayerActionAudio] BuildClapClip failed: " + error.Message);
                return null;
            }
        }

        private static AudioClip BuildYawnClip()
        {
            try
            {
                const float duration = 0.85f;
                int count = Mathf.RoundToInt(duration * ProceduralSampleRate);
                var samples = new float[count];
                var rng = new System.Random(2025);
                float lp1 = 0f, lp2 = 0f;
                double phase = 0.0;

                for (int i = 0; i < count; i++)
                {
                    float t = i / (float)ProceduralSampleRate;
                    float progress = t / duration;
                    float freq = Mathf.Lerp(360f, 230f, progress);
                    phase += (freq * Math.PI * 2.0) / ProceduralSampleRate;

                    float breath = (float)(rng.NextDouble() * 2.0 - 1.0);
                    lp1 += 0.22f * (breath - lp1);
                    lp2 += 0.16f * (lp1 - lp2);

                    float atk = Mathf.Min(1f, t / 0.16f);
                    float rel = Mathf.Min(1f, (duration - t) / 0.28f);
                    float env = atk * rel;
                    float tone = Mathf.Sin((float)phase) * 0.22f + lp2 * 0.65f;

                    samples[i] = Mathf.Clamp(tone * env * 0.55f, -0.8f, 0.8f);
                }

                AudioClip clip = AudioClip.Create("CoopYawn", count, 1, ProceduralSampleRate, false);
                clip.SetData(samples, 0);
                return clip;
            }
            catch (Exception error)
            {
                WarnOnce("build-yawn", "[PlayerActionAudio] BuildYawnClip failed: " + error.Message);
                return null;
            }
        }

        private static AudioClip BuildSnoreClip()
        {
            try
            {
                const float duration = 1.05f;
                int count = Mathf.RoundToInt(duration * ProceduralSampleRate);
                var samples = new float[count];
                var rng = new System.Random(3031);
                float lp = 0f;
                double phase = 0.0;

                for (int i = 0; i < count; i++)
                {
                    float t = i / (float)ProceduralSampleRate;
                    float freq = 115f + 12f * Mathf.Sin(t * 7f);
                    phase += (freq * Math.PI * 2.0) / ProceduralSampleRate;

                    float air = (float)(rng.NextDouble() * 2.0 - 1.0);
                    lp += 0.14f * (air - lp);

                    float atk = Mathf.Min(1f, t / 0.22f);
                    float rel = Mathf.Min(1f, (duration - t) / 0.32f);
                    float pulse = 0.65f + 0.35f * Mathf.Sin((t / duration) * Mathf.PI);
                    float hum = (Mathf.Sin((float)phase) + 0.35f * Mathf.Sin((float)phase * 2f)) * 0.18f;

                    samples[i] = Mathf.Clamp((lp * 0.55f + hum) * atk * rel * pulse * 0.55f, -0.8f, 0.8f);
                }

                AudioClip clip = AudioClip.Create("CoopSnore", count, 1, ProceduralSampleRate, false);
                clip.SetData(samples, 0);
                return clip;
            }
            catch (Exception error)
            {
                WarnOnce("build-snore", "[PlayerActionAudio] BuildSnoreClip failed: " + error.Message);
                return null;
            }
        }

        private static AudioClip BuildStomachGrowlClip()
        {
            try
            {
                const float duration = 0.85f;
                int count = Mathf.RoundToInt(duration * ProceduralSampleRate);
                var samples = new float[count];
                var rng = new System.Random(4049);
                float lp1 = 0f;
                float lp2 = 0f;
                double phase = 0.0;

                for (int i = 0; i < count; i++)
                {
                    float t = i / (float)ProceduralSampleRate;
                    float u = t / duration;
                    float freq = 88f - 28f * u + 11f * Mathf.Sin(t * 22f);
                    phase += (freq * Math.PI * 2.0) / ProceduralSampleRate;

                    float n = (float)(rng.NextDouble() * 2.0 - 1.0);
                    lp1 += 0.06f * (n - lp1);
                    lp2 += 0.04f * (lp1 - lp2);

                    float bubble = 0.55f + 0.45f * Mathf.Sin(t * 17f) * Mathf.Cos(t * 7f);
                    float env = Mathf.Sin(u * Mathf.PI);
                    float sub = (Mathf.Sin((float)phase) + 0.4f * Mathf.Sin((float)phase * 2.05f)) * 0.28f;

                    samples[i] = Mathf.Clamp((lp2 * 0.9f + sub) * bubble * env * 0.50f, -0.8f, 0.8f);
                }

                AudioClip clip = AudioClip.Create("CoopStomachGrowl", count, 1, ProceduralSampleRate, false);
                clip.SetData(samples, 0);
                return clip;
            }
            catch (Exception error)
            {
                WarnOnce("build-growl", "[PlayerActionAudio] BuildStomachGrowlClip failed: " + error.Message);
                return null;
            }
        }

        private static AudioClip BuildCatchClip()
        {
            try
            {
                const float duration = 0.09f;
                int count = Mathf.RoundToInt(duration * ProceduralSampleRate);
                var samples = new float[count];
                var rng = new System.Random(5153);
                float lp = 0f;
                double phase = 0.0;

                for (int i = 0; i < count; i++)
                {
                    float t = i / (float)ProceduralSampleRate;
                    float freq = Mathf.Lerp(175f, 72f, t / duration);
                    phase += (freq * Math.PI * 2.0) / ProceduralSampleRate;

                    float n = (float)(rng.NextDouble() * 2.0 - 1.0);
                    lp += 0.32f * (n - lp);

                    float thud = Mathf.Sin((float)phase) * Mathf.Exp(-t / 0.022f) * 0.65f;
                    float palm = lp * Mathf.Exp(-t / 0.011f) * 0.55f;
                    float atk = Mathf.Min(1f, t / 0.0008f);
                    float tail = Mathf.Min(1f, (duration - t) / 0.008f);

                    samples[i] = Mathf.Clamp((thud + palm) * atk * tail * 0.90f, -0.95f, 0.95f);
                }

                AudioClip clip = AudioClip.Create("CoopCatch", count, 1, ProceduralSampleRate, false);
                clip.SetData(samples, 0);
                return clip;
            }
            catch (Exception error)
            {
                WarnOnce("build-catch", "[PlayerActionAudio] BuildCatchClip failed: " + error.Message);
                return null;
            }
        }

        private static void WarnOnce(string key, string message)
        {
            if (Warned.Add(key)) Plugin.Logger?.LogWarning(message);
        }
    }

    /// <summary>
    /// Spatial 3D audio playback attached to one remote player's avatar (one-shots, looped actions, water splash).
    /// </summary>
    internal sealed class AvatarActionAudio
    {
        private const float ActionMinDist = 1.0f;
        private const float ActionMaxDist = 14f;
        private const float CloseMinDist = 0.5f;
        private const float CloseMaxDist = 4.5f;
        private const float SplashMinDist = 2.0f;
        private const float SplashMaxDist = 24f;
        private const float LoopWatchdogSec = 6f;

        private AudioSource _oneShot;
        private AudioSource _closeOneShot;
        private AudioSource _loop;
        private AudioSource _splash;
        private AudioLowPassFilter _oneShotFilter;
        private AudioLowPassFilter _closeOneShotFilter;
        private AudioLowPassFilter _loopFilter;
        private AudioLowPassFilter _splashFilter;
        private float _occlusion;
        private float _loopUntil;
        private PlayerSoundKind _loopKind;

        public void SetOcclusion(float occlusion)
        {
            _occlusion = AudioOcclusionMath.Clamp01(occlusion);
        }

        public void Play(Transform anchor, PlayerSoundKind kind, byte flags, byte param, uint actorNetId = 0)
        {
            if (anchor == null) return;
            try
            {
                if (Time.timeScale <= 0f || CoopBehaviour.Instance?.WorldGameplayPaused == true)
                {
                    StopLoop();
                    return;
                }
                float master = PlayerActionAudioCatalog.CrewVolume;
                if (master <= 0.001f)
                {
                    StopLoop();
                    return;
                }

                switch (kind)
                {
                    case PlayerSoundKind.EatLoop:
                    case PlayerSoundKind.PipeInhale:
                    case PlayerSoundKind.RodReel:
                        HandleLoop(anchor, kind, (flags & 1) != 0, master, actorNetId);
                        break;

                    case PlayerSoundKind.Drink:
                        PlayOneShot(anchor, PlayerActionAudioCatalog.DrinkClip, 0.50f * master,
                            UnityEngine.Random.Range(0.95f, 1.05f));
                        break;

                    case PlayerSoundKind.Elixir:
                        PlayOneShot(anchor, PlayerActionAudioCatalog.DrinkClip, 0.55f * master, 1.12f);
                        break;

                    case PlayerSoundKind.Pour:
                        PlayOneShot(anchor, PlayerActionAudioCatalog.PourClip, 0.40f * master, 1f);
                        break;

                    case PlayerSoundKind.PipeSpark:
                        if (PlayerActionAudioCatalog.PipeSparkClip == null && actorNetId != 0 &&
                            ItemSync.Instance?.HeldItemOf(actorNetId) is ShipItemPipe sparkPipe)
                            PlayerActionAudioCatalog.CachePipeClips(sparkPipe);
                        PlayOneShot(anchor, PlayerActionAudioCatalog.PipeSparkClip, 0.40f * master, 1f);
                        break;

                    case PlayerSoundKind.PipeExhale:
                        PlayOneShot(anchor, PlayerActionAudioCatalog.ExhaleClip,
                            Mathf.Clamp(param / 100f, 0.25f, 0.7f) * master, 1f);
                        break;

                    case PlayerSoundKind.CheersClink:
                        PlayOneShot(anchor, PlayerActionAudioCatalog.ClinkClip, 0.65f * master,
                            UnityEngine.Random.Range(0.96f, 1.04f));
                        break;

                    case PlayerSoundKind.Clap:
                        PlayOneShot(anchor, PlayerActionAudioCatalog.ClapClip, 0.50f * master,
                            UnityEngine.Random.Range(0.94f, 1.06f));
                        break;

                    case PlayerSoundKind.AxeSwing:
                        PlayOneShot(anchor, PlayerActionAudioCatalog.UiClip(UISounds.winchClick), 0.52f * master, 0.70f);
                        break;

                    case PlayerSoundKind.AxeBreak:
                        PlayOneShot(anchor, PlayerActionAudioCatalog.UiClip(UISounds.winchUnclick), 0.65f * master, 0.32f);
                        break;

                    case PlayerSoundKind.KnifeCut:
                        PlayOneShot(anchor, PlayerActionAudioCatalog.UiClip(UISounds.itemInventoryOut), 0.42f * master, 1.45f);
                        break;

                    case PlayerSoundKind.LightSpark:
                    {
                        if (param == 0)
                            PlayOneShot(anchor, PlayerActionAudioCatalog.UiClip(UISounds.smallPop), 0.28f * master, 1.1f);
                        else if (param == 2)
                            PlayOneShot(anchor,
                                PlayerActionAudioCatalog.PipeSparkClip ?? PlayerActionAudioCatalog.UiClip(UISounds.itemDrop),
                                0.45f * master, 0.9f);
                        else
                            PlayOneShot(anchor,
                                PlayerActionAudioCatalog.PipeSparkClip ?? PlayerActionAudioCatalog.UiClip(UISounds.winchUnclick),
                                0.42f * master, 1.45f);
                        break;
                    }

                    case PlayerSoundKind.ParchmentOpen:
                        PlayOneShot(anchor, PlayerActionAudioCatalog.ParchmentOpenClip, 0.35f * master, 1f);
                        break;

                    case PlayerSoundKind.ParchmentClose:
                        PlayOneShot(anchor, PlayerActionAudioCatalog.ParchmentCloseClip, 0.35f * master, 1f);
                        break;

                    case PlayerSoundKind.ParchmentRustle:
                        PlayOneShot(anchor, PlayerActionAudioCatalog.ParchmentRustleClip, 0.35f * master, 1f);
                        break;

                    case PlayerSoundKind.ChartWrite:
                        PlayOneShot(anchor,
                            PlayerActionAudioCatalog.UiClip(UISounds.write) ?? PlayerActionAudioCatalog.WritingClip,
                            0.42f * master, UnityEngine.Random.Range(0.93f, 1.07f));
                        break;

                    case PlayerSoundKind.RodCast:
                        PlayOneShot(anchor, PlayerActionAudioCatalog.UiClip(UISounds.itemInventoryOut), 0.45f * master, 0.78f);
                        break;

                    case PlayerSoundKind.GearGrab:
                        PlayOneShot(anchor, PlayerActionAudioCatalog.UiClip(UISounds.winchClick),
                            (param == 1 ? 0.45f : 0.38f) * master, param == 1 ? 0.66f : 0.85f);
                        break;

                    case PlayerSoundKind.BroomSweep:
                        if (!PlayerActionAudioCatalog.IsRemoteBroomAlreadyAudible(actorNetId))
                            PlayOneShot(anchor,
                                PlayerActionAudioCatalog.BroomClip ?? PlayerActionAudioCatalog.UiClip(UISounds.oakum),
                                0.40f * master, UnityEngine.Random.Range(0.94f, 1.06f));
                        break;

                    case PlayerSoundKind.SleepBreath:
                        PlayOneShot(anchor,
                            param == 0 ? PlayerActionAudioCatalog.YawnClip : PlayerActionAudioCatalog.SnoreClip,
                            (param == 0 ? 0.25f : 0.18f) * master, 1f);
                        break;

                    case PlayerSoundKind.OarRow:
                    {
                        if (PlayerActionAudioCatalog.OarClip == null && actorNetId != 0 &&
                            ItemSync.Instance?.HeldItemOf(actorNetId) is ShipItemOar remoteOar)
                            PlayerActionAudioCatalog.CacheOarClip(remoteOar);
                        AudioClip oarClip = PlayerActionAudioCatalog.OarClip ?? StepSounds.PickClipForAction(true);
                        PlayOneShot(anchor, oarClip, 0.36f * master, UnityEngine.Random.Range(0.92f, 1.06f));
                        break;
                    }

                    case PlayerSoundKind.HammerTap:
                        if (param == 0)
                            PlayOneShot(anchor, PlayerActionAudioCatalog.UiClip(UISounds.winchClick), 0.55f * master, 0.7f);
                        else
                            PlayOneShot(anchor, PlayerActionAudioCatalog.UiClip(UISounds.winchUnclick), 0.62f * master, param == 1 ? 0.6f : 0.7f);
                        break;

                    case PlayerSoundKind.OakumCaulk:
                        PlayOneShot(anchor, PlayerActionAudioCatalog.UiClip(UISounds.oakum), 0.58f * master,
                            UnityEngine.Random.Range(0.95f, 1.05f));
                        break;

                    case PlayerSoundKind.RiggingClimb:
                    {
                        AudioClip stepClip = StepSounds.PickClipForAction(param == 1);
                        if (param == 0)
                        {
                            // Ratlines: share pitch on _oneShot so neither clip gets retuned mid-play.
                            PlayOneShot(anchor, PlayerActionAudioCatalog.UiClip(UISounds.oakum), 0.34f * master, 0.86f);
                            if (stepClip != null) PlayOneShot(anchor, stepClip, 0.30f * master, 0.86f);
                        }
                        else
                        {
                            PlayOneShot(anchor, PlayerActionAudioCatalog.UiClip(UISounds.winchClick), 0.30f * master, 0.62f);
                            if (stepClip != null)
                            {
                                _splash = EnsureSource(_splash, anchor, "CoopAvatarSplash", false, SplashMinDist, SplashMaxDist);
                                if (_splash != null && _splash.isActiveAndEnabled)
                                {
                                    _splash.volume = WorldAudioOcclusion.ApplyFilterAndGetGain(_splash, ref _splashFilter, _occlusion);
                                    _splash.pitch = 0.92f;
                                    _splash.PlayOneShot(stepClip, 0.38f * master);
                                }
                            }
                        }
                        break;
                    }

                    case PlayerSoundKind.StomachGrowl:
                        PlayCloseOneShot(anchor, PlayerActionAudioCatalog.StomachGrowlClip, 0.24f * master,
                            UnityEngine.Random.Range(0.95f, 1.05f));
                        break;

                    case PlayerSoundKind.ItemCatch:
                        PlayOneShot(anchor, PlayerActionAudioCatalog.CatchClip,
                            (param == 1 ? 0.62f : 0.48f) * master,
                            param == 1 ? UnityEngine.Random.Range(0.76f, 0.84f) : UnityEngine.Random.Range(1.02f, 1.12f));
                        break;
                }
            }
            catch (Exception error)
            {
                Plugin.Logger?.LogWarning("[PlayerActionAudio] Play failed: " + error.Message);
            }
        }

        public void PlaySplash(Transform avatarRoot, float intensity)
        {
            if (avatarRoot == null) return;
            try
            {
                if (Time.timeScale <= 0f || CoopBehaviour.Instance?.WorldGameplayPaused == true)
                {
                    StopLoop();
                    return;
                }
                float master = PlayerActionAudioCatalog.CrewVolume;
                float clamped = Mathf.Clamp01(intensity);
                if (master <= 0.001f || clamped <= 0.001f) return;

                AudioClip clip = PlayerActionAudioCatalog.SplashClip;
                if (clip == null) return;

                _splash = EnsureSource(_splash, avatarRoot, "CoopAvatarSplash", false, SplashMinDist, SplashMaxDist);
                if (_splash == null || !_splash.isActiveAndEnabled) return;

                _splash.volume = WorldAudioOcclusion.ApplyFilterAndGetGain(_splash, ref _splashFilter, _occlusion);
                _splash.pitch = Mathf.Lerp(1.15f, 0.85f, clamped);
                _splash.PlayOneShot(clip, clamped * 0.65f * master);
            }
            catch (Exception error)
            {
                Plugin.Logger?.LogWarning("[PlayerActionAudio] PlaySplash failed: " + error.Message);
            }
        }

        public void Tick(Transform avatarRoot)
        {
            try
            {
                RefreshOneShotOcclusion(_oneShot, ref _oneShotFilter);
                RefreshOneShotOcclusion(_closeOneShot, ref _closeOneShotFilter);
                RefreshOneShotOcclusion(_splash, ref _splashFilter);

                if (_loop == null || !_loop.isPlaying)
                {
                    if (_loop != null && _loopFilter != null && _loopFilter.enabled)
                        WorldAudioOcclusion.ApplyFilterAndGetGain(_loop, ref _loopFilter, 0f);
                    return;
                }
                if (Time.timeScale <= 0f || CoopBehaviour.Instance?.WorldGameplayPaused == true)
                {
                    StopLoop();
                    return;
                }
                float master = PlayerActionAudioCatalog.CrewVolume;
                if (master <= 0.001f || Time.unscaledTime >= _loopUntil)
                {
                    StopLoop();
                }
                else
                {
                    float occGain = WorldAudioOcclusion.ApplyFilterAndGetGain(_loop, ref _loopFilter, _occlusion);
                    float baseVol = _loopKind == PlayerSoundKind.RodReel ? 0.38f : 0.45f;
                    _loop.volume = baseVol * master * occGain;
                }
            }
            catch (Exception) { }
        }

        private void RefreshOneShotOcclusion(AudioSource src, ref AudioLowPassFilter filter)
        {
            if (src == null) return;
            if (src.isPlaying)
                src.volume = WorldAudioOcclusion.ApplyFilterAndGetGain(src, ref filter, _occlusion);
            else if (filter != null && filter.enabled)
                WorldAudioOcclusion.ApplyFilterAndGetGain(src, ref filter, 0f);
        }

        public void StopAll()
        {
            try
            {
                StopLoop();
                if (_oneShot != null && _oneShot.isPlaying) _oneShot.Stop();
                if (_closeOneShot != null && _closeOneShot.isPlaying) _closeOneShot.Stop();
                if (_splash != null && _splash.isPlaying) _splash.Stop();
                if (_oneShot != null && _oneShotFilter != null && _oneShotFilter.enabled)
                    WorldAudioOcclusion.ApplyFilterAndGetGain(_oneShot, ref _oneShotFilter, 0f);
                if (_closeOneShot != null && _closeOneShotFilter != null && _closeOneShotFilter.enabled)
                    WorldAudioOcclusion.ApplyFilterAndGetGain(_closeOneShot, ref _closeOneShotFilter, 0f);
                if (_splash != null && _splashFilter != null && _splashFilter.enabled)
                    WorldAudioOcclusion.ApplyFilterAndGetGain(_splash, ref _splashFilter, 0f);
                if (_loop != null && _loopFilter != null && _loopFilter.enabled)
                    WorldAudioOcclusion.ApplyFilterAndGetGain(_loop, ref _loopFilter, 0f);
            }
            catch (Exception) { }
        }

        private void HandleLoop(Transform anchor, PlayerSoundKind kind, bool start, float master, uint actorNetId)
        {
            if (!start)
            {
                if (_loopKind == kind || _loopKind == PlayerSoundKind.None) StopLoop();
                return;
            }

            if (kind == PlayerSoundKind.PipeInhale && PlayerActionAudioCatalog.PipeInhaleClip == null && actorNetId != 0 &&
                ItemSync.Instance?.HeldItemOf(actorNetId) is ShipItemPipe inhalePipe)
                PlayerActionAudioCatalog.CachePipeClips(inhalePipe);
            else if (kind == PlayerSoundKind.RodReel && PlayerActionAudioCatalog.RodReelClip == null && actorNetId != 0 &&
                     ItemSync.Instance?.HeldItemOf(actorNetId) is ShipItemFishingRod heldRod)
                PlayerActionAudioCatalog.CacheRodClip(heldRod);

            AudioClip clip = kind == PlayerSoundKind.EatLoop
                ? PlayerActionAudioCatalog.EatClip
                : (kind == PlayerSoundKind.RodReel
                    ? PlayerActionAudioCatalog.RodReelClip
                    : PlayerActionAudioCatalog.PipeInhaleClip);
            if (clip == null) return;

            _loop = EnsureSource(_loop, anchor, "CoopAvatarActionLoop", true, ActionMinDist, ActionMaxDist);
            if (_loop == null) return;

            if (_loop.clip != clip) _loop.clip = clip;
            _loop.loop = true;
            _loop.pitch = 1f;
            float occGain = WorldAudioOcclusion.ApplyFilterAndGetGain(_loop, ref _loopFilter, _occlusion);
            _loop.volume = (kind == PlayerSoundKind.RodReel ? 0.38f : 0.45f) * master * occGain;
            _loopUntil = Time.unscaledTime + LoopWatchdogSec;
            _loopKind = kind;
            if (!_loop.isPlaying && _loop.isActiveAndEnabled) _loop.Play();
        }

        private void PlayOneShot(Transform anchor, AudioClip clip, float volume, float pitch)
        {
            if (clip == null || volume <= 0.001f) return;
            _oneShot = EnsureSource(_oneShot, anchor, "CoopAvatarActionOneShot", false, ActionMinDist, ActionMaxDist);
            if (_oneShot == null || !_oneShot.isActiveAndEnabled) return;

            _oneShot.volume = WorldAudioOcclusion.ApplyFilterAndGetGain(_oneShot, ref _oneShotFilter, _occlusion);
            _oneShot.pitch = pitch;
            _oneShot.PlayOneShot(clip, volume);
        }

        private void PlayCloseOneShot(Transform anchor, AudioClip clip, float volume, float pitch)
        {
            if (clip == null || volume <= 0.001f) return;
            _closeOneShot = EnsureSource(_closeOneShot, anchor, "CoopAvatarCloseOneShot", false, CloseMinDist, CloseMaxDist);
            if (_closeOneShot == null || !_closeOneShot.isActiveAndEnabled) return;

            _closeOneShot.volume = WorldAudioOcclusion.ApplyFilterAndGetGain(_closeOneShot, ref _closeOneShotFilter, _occlusion);
            _closeOneShot.pitch = pitch;
            _closeOneShot.PlayOneShot(clip, volume);
        }

        private void StopLoop()
        {
            if (_loop != null && _loop.isPlaying) _loop.Stop();
            _loopKind = PlayerSoundKind.None;
        }

        private static AudioSource EnsureSource(AudioSource existing, Transform parent, string name, bool loop, float minDist, float maxDist)
        {
            if (existing == null)
            {
                var go = new GameObject(name);
                go.transform.SetParent(parent, false);
                existing = go.AddComponent<AudioSource>();
                existing.playOnAwake = false;
                existing.loop = loop;
                existing.spatialBlend = 1f;
                existing.rolloffMode = AudioRolloffMode.Linear;
                existing.minDistance = minDist;
                existing.maxDistance = maxDist;
                existing.dopplerLevel = 0f;
                existing.volume = 1f;
            }
            else if (existing.transform.parent != parent)
            {
                existing.transform.SetParent(parent, false);
                existing.transform.localPosition = Vector3.zero;
            }

            if (existing.outputAudioMixerGroup == null && StepSounds.StepTemplate != null)
                existing.outputAudioMixerGroup = StepSounds.StepTemplate.outputAudioMixerGroup;

            return existing;
        }
    }

    /// <summary>
    /// Broadcasts local player action sounds, polls held pipe audio edges, and relays remote sound events (F3).
    /// </summary>
    public sealed class PlayerActionSoundSync
    {
        private const float OneShotMinIntervalSec = 0.18f;
        private const float PipePollIntervalSec = 0.1f;
        private const float LoopKeepaliveSec = 3.5f;

        public static PlayerActionSoundSync Instance { get; private set; }

        private readonly CoopNet _net;
        private readonly float[] _lastSentAt = new float[32];
        private bool _wasPipeInhaling;
        private bool _wasPipeSparking;
        private float _pipeCheckAt;
        private float _nextPipeKeepaliveAt;
        private bool _wasRodReeling;
        private bool _wasRodThrowing;
        private float _nextRodKeepaliveAt;
        private bool _wasInBed;
        private float _nextSnoreAt;
        private float _nextAwakeYawnAt;
        private float _nextHungerGrowlAt;
        private bool _pipePollWarned;
        private ShipItem _lastHeldItem;
        private float _lastHeldItemAt = -999f;

        internal bool WasRecentlyHeldLocally(ShipItem item, float maxAgeSec = 5f)
            => item != null && ReferenceEquals(item, _lastHeldItem) && Time.unscaledTime - _lastHeldItemAt <= maxAgeSec;

        public PlayerActionSoundSync(CoopNet net)
        {
            _net = net;
            Instance = this;
            ResetCooldowns();
        }

        public void NotifyLocal(PlayerSoundKind kind, byte flags = 0, byte param = 0)
        {
            if (kind == PlayerSoundKind.None) return;
            CoopBehaviour.Instance?.Players?.NotifyLocalActionVisual(kind, flags, param);
            if (_net == null || CoopBehaviour.Instance?.PlayingCoop != true) return;

            int idx = (int)kind;
            if ((uint)idx >= (uint)_lastSentAt.Length) return;

            bool isLoop = IsLoop(kind);
            bool bypassDebounce = kind == PlayerSoundKind.HammerTap && param != 0;
            float now = Time.unscaledTime;
            if (!isLoop && !bypassDebounce && _lastSentAt[idx] >= 0f && now - _lastSentAt[idx] < OneShotMinIntervalSec)
                return;

            _lastSentAt[idx] = now;
            var msg = new PlayerSoundMsg
            {
                ActorNetId = _net.MyNetId,
                Kind = kind,
                Flags = flags,
                Param = param,
            };
            _net.Broadcast(msg, isLoop ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
        }

        public void OnMessage(PlayerSoundMsg msg, NetPeer fromPeer)
        {
            if (msg == null || _net == null) return;

            if (_net.Role == Role.Host)
            {
                uint actor = _net.PlayerNetIdForPeer(fromPeer);
                if (actor == 0) return;
                msg.ActorNetId = actor;
                DeliveryMethod method = IsLoop(msg.Kind) ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable;
                _net.RelayExcept(msg, fromPeer, method);
            }
            else if (!_net.IsHostPeer(fromPeer))
            {
                return;
            }

            if (msg.ActorNetId != _net.MyNetId)
                CoopBehaviour.Instance?.Players?.PlayRemoteActionSound(msg);
        }

        public void Tick()
        {
            try
            {
                if (CoopBehaviour.Instance?.PlayingCoop != true &&
                    CoopBehaviour.Instance?.Players?.LocalAvatarObject() == null)
                {
                    if (_wasPipeInhaling)
                        CoopBehaviour.Instance?.Players?.NotifyLocalActionVisual(PlayerSoundKind.PipeInhale, 0);
                    if (_wasRodReeling)
                        CoopBehaviour.Instance?.Players?.NotifyLocalActionVisual(PlayerSoundKind.RodReel, 0);
                    _wasPipeInhaling = false;
                    _wasPipeSparking = false;
                    _wasRodReeling = false;
                    _wasRodThrowing = false;
                    _wasInBed = false;
                    _nextPipeKeepaliveAt = 0f;
                    _nextRodKeepaliveAt = 0f;
                    _nextSnoreAt = 0f;
                    _nextAwakeYawnAt = 0f;
                    _nextHungerGrowlAt = 0f;
                    _lastHeldItem = null;
                    _lastHeldItemAt = -999f;
                    return;
                }

                float now = Time.unscaledTime;
                var curHeld = ItemSync.Instance?.LocalHeldItem;
                if (curHeld != null)
                {
                    _lastHeldItem = curHeld;
                    _lastHeldItemAt = now;
                }

                if (now < _pipeCheckAt) return;
                _pipeCheckAt = now + PipePollIntervalSec;

                var held = curHeld;
                var pipe = held as ShipItemPipe;
                if (pipe == null)
                {
                    if (_wasPipeInhaling)
                    {
                        _wasPipeInhaling = false;
                        _nextPipeKeepaliveAt = 0f;
                        NotifyLocal(PlayerSoundKind.PipeInhale, 0);
                    }
                    _wasPipeSparking = false;
                }
                else
                {
                    PlayerActionAudioCatalog.CachePipeClips(pipe);
                    if (PlayerActionAudioCatalog.ReadPipeAudioState(pipe, out bool inhaling, out bool sparking))
                    {
                        if (!inhaling)
                        {
                            _nextPipeKeepaliveAt = 0f;
                            if (_wasPipeInhaling)
                            {
                                _wasPipeInhaling = false;
                                NotifyLocal(PlayerSoundKind.PipeInhale, 0);
                            }
                        }
                        else if (!_wasPipeInhaling || now >= _nextPipeKeepaliveAt)
                        {
                            _wasPipeInhaling = true;
                            _nextPipeKeepaliveAt = now + LoopKeepaliveSec;
                            NotifyLocal(PlayerSoundKind.PipeInhale, 1);
                        }

                        if (sparking != _wasPipeSparking)
                        {
                            _wasPipeSparking = sparking;
                            if (sparking) NotifyLocal(PlayerSoundKind.PipeSpark);
                        }
                    }
                }

                var rod = held as ShipItemFishingRod;
                if (rod == null)
                {
                    if (_wasRodReeling)
                    {
                        _wasRodReeling = false;
                        _nextRodKeepaliveAt = 0f;
                        NotifyLocal(PlayerSoundKind.RodReel, 0);
                    }
                    _wasRodThrowing = false;
                }
                else
                {
                    PlayerActionAudioCatalog.CacheRodClip(rod);
                    if (PlayerActionAudioCatalog.ReadRodAudioState(rod, out bool throwing, out bool reeling))
                    {
                        if (throwing && !_wasRodThrowing)
                            NotifyLocal(PlayerSoundKind.RodCast);
                        _wasRodThrowing = throwing;

                        if (!reeling)
                        {
                            _nextRodKeepaliveAt = 0f;
                            if (_wasRodReeling)
                            {
                                _wasRodReeling = false;
                                NotifyLocal(PlayerSoundKind.RodReel, 0);
                            }
                        }
                        else if (!_wasRodReeling || now >= _nextRodKeepaliveAt)
                        {
                            _wasRodReeling = true;
                            _nextRodKeepaliveAt = now + LoopKeepaliveSec;
                            NotifyLocal(PlayerSoundKind.RodReel, 1);
                        }
                    }
                }

                bool down = CoopBehaviour.Instance?.Knockdown?.Down == true;
                bool paused = CoopBehaviour.Instance?.WorldGameplayPaused == true;
                bool inBed = !down && GameState.inBed != null;
                bool asleep = !down && !paused && (GameState.sleeping || SleepSync.Instance?.ClientAsleep == true);
                if (inBed)
                {
                    if (!_wasInBed)
                    {
                        _wasInBed = true;
                        if (PlayerNeeds.sleep < 90f)
                            NotifyLocal(PlayerSoundKind.SleepBreath, 0, 0);
                        _nextSnoreAt = now + UnityEngine.Random.Range(6f, 9f);
                    }
                }
                else
                {
                    _wasInBed = false;
                }

                if (asleep)
                {
                    if (_nextSnoreAt <= 0f)
                        _nextSnoreAt = now + UnityEngine.Random.Range(6f, 9f);
                    else if (now >= _nextSnoreAt)
                    {
                        _nextSnoreAt = now + UnityEngine.Random.Range(8.5f, 12.5f);
                        NotifyLocal(PlayerSoundKind.SleepBreath, 0, 1);
                    }
                }
                else if (!inBed)
                {
                    _nextSnoreAt = 0f;
                }

                bool needsReady = GameState.playing && !GameState.currentlyLoading && PlayerNeeds.instance != null;
                if (needsReady && !down && !paused && !inBed && !asleep && PlayerNeeds.sleep < 12f)
                {
                    if (_nextAwakeYawnAt <= 0f)
                        _nextAwakeYawnAt = now + UnityEngine.Random.Range(12f, 24f);
                    else if (now >= _nextAwakeYawnAt)
                    {
                        _nextAwakeYawnAt = now + UnityEngine.Random.Range(42f, 75f);
                        NotifyLocal(PlayerSoundKind.SleepBreath, 0, 0);
                    }
                }
                else
                {
                    _nextAwakeYawnAt = 0f;
                }

                if (needsReady && !down && !paused && !asleep && PlayerNeeds.food < 12f)
                {
                    if (_nextHungerGrowlAt <= 0f)
                        _nextHungerGrowlAt = now + UnityEngine.Random.Range(10f, 20f);
                    else if (now >= _nextHungerGrowlAt)
                    {
                        _nextHungerGrowlAt = now + UnityEngine.Random.Range(35f, 65f);
                        NotifyLocal(PlayerSoundKind.StomachGrowl);
                    }
                }
                else
                {
                    _nextHungerGrowlAt = 0f;
                }
            }
            catch (Exception error)
            {
                if (!_pipePollWarned)
                {
                    _pipePollWarned = true;
                    Plugin.Logger?.LogWarning("[PlayerActionSoundSync] Tick failed: " + error.Message);
                }
            }
        }

        public void Clear()
        {
            _wasPipeInhaling = false;
            _wasPipeSparking = false;
            _pipeCheckAt = 0f;
            _nextPipeKeepaliveAt = 0f;
            _wasRodReeling = false;
            _wasRodThrowing = false;
            _nextRodKeepaliveAt = 0f;
            _wasInBed = false;
            _nextSnoreAt = 0f;
            _nextAwakeYawnAt = 0f;
            _nextHungerGrowlAt = 0f;
            _pipePollWarned = false;
            _lastHeldItem = null;
            _lastHeldItemAt = -999f;
            ResetCooldowns();
            PlayerSoundPatches.Reset();
        }

        private void ResetCooldowns()
        {
            for (int i = 0; i < _lastSentAt.Length; i++)
                _lastSentAt[i] = -1f;
        }

        private static bool IsLoop(PlayerSoundKind kind)
            => kind == PlayerSoundKind.EatLoop || kind == PlayerSoundKind.PipeInhale || kind == PlayerSoundKind.RodReel;
    }
}
