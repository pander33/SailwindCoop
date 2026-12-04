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

        private static readonly FieldInfo MouthEatField = AccessTools.Field(typeof(MouthCol), "eatAudio");
        private static readonly FieldInfo MouthDrinkField = AccessTools.Field(typeof(MouthCol), "drinkAudio");
        private static readonly FieldInfo ExhaleAudioField = AccessTools.Field(typeof(PipeExhaleEffect), "audio");
        private static readonly FieldInfo UiPourField = AccessTools.Field(typeof(UISoundPlayer), "liquidPour");
        private static readonly FieldInfo BoatSplashAudioField = AccessTools.Field(typeof(BoatSplash), "audio");
        private static readonly FieldInfo PipeInhaleField = AccessTools.Field(typeof(ShipItemPipe), "inhaleAudio");
        private static readonly FieldInfo PipeSparkField = AccessTools.Field(typeof(ShipItemPipe), "sparkAudio");

        private static readonly HashSet<string> Warned = new HashSet<string>();

        private static float _retryAt;
        private static bool _coreReady;
        private static bool _hasAnyCore;
        private static bool _splashChecked;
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
                Ready();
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

        /// <summary>Caches clips from scene singletons, retrying at most once every 2 seconds until ready.</summary>
        public static bool Ready()
        {
            if (_coreReady)
            {
                if (EatSource != null && DrinkSource != null) return true;
                _coreReady = false;
                _splashChecked = false;
                _loggedReady = false;
            }

            if (Time.unscaledTime < _retryAt) return _hasAnyCore;
            _retryAt = Time.unscaledTime + 2f;

            try
            {
                if (Refs.playerMouthCol != null)
                {
                    if (EatSource == null && MouthEatField != null)
                        EatSource = MouthEatField.GetValue(Refs.playerMouthCol) as AudioSource;
                    if (EatSource != null && EatSource.clip != null)
                        _eatClip = EatSource.clip;

                    if (DrinkSource == null && MouthDrinkField != null)
                        DrinkSource = MouthDrinkField.GetValue(Refs.playerMouthCol) as AudioSource;
                    if (DrinkSource != null && DrinkSource.clip != null)
                        _drinkClip = DrinkSource.clip;
                }

                if (_exhaleClip == null && PipeExhaleEffect.instance != null && ExhaleAudioField != null)
                {
                    var exhaleSrc = ExhaleAudioField.GetValue(PipeExhaleEffect.instance) as AudioSource;
                    if (exhaleSrc != null && exhaleSrc.clip != null) _exhaleClip = exhaleSrc.clip;
                }

                if (_pourClip == null && UISoundPlayer.instance != null && UiPourField != null)
                    _pourClip = UiPourField.GetValue(UISoundPlayer.instance) as AudioClip;

                if (!_splashChecked)
                {
                    BoatSplash splash = UnityEngine.Object.FindObjectOfType<BoatSplash>();
                    if (splash != null && BoatSplashAudioField != null)
                    {
                        var src = BoatSplashAudioField.GetValue(splash) as AudioSource;
                        if (src != null)
                        {
                            _splashChecked = true;
                            if (src.clip != null && !src.loop && src.clip.length <= 3.5f)
                                _splashClip = src.clip;
                        }
                    }
                }

                if (_pipeInhaleClip == null || _pipeSparkClip == null)
                {
                    ShipItemPipe pipe = UnityEngine.Object.FindObjectOfType<ShipItemPipe>();
                    if (pipe != null) CachePipeClips(pipe);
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
                if (_pipeInhaleClip == null && PipeInhaleField != null)
                {
                    var src = PipeInhaleField.GetValue(pipe) as AudioSource;
                    if (src != null && src.clip != null) _pipeInhaleClip = src.clip;
                }
                if (_pipeSparkClip == null && PipeSparkField != null)
                {
                    var src = PipeSparkField.GetValue(pipe) as AudioSource;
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
                if (PipeInhaleField != null)
                {
                    var inhaleSrc = PipeInhaleField.GetValue(pipe) as AudioSource;
                    inhaling = inhaleSrc != null && inhaleSrc.isPlaying && inhaleSrc.volume > 0.02f;
                }
                if (PipeSparkField != null)
                {
                    var sparkSrc = PipeSparkField.GetValue(pipe) as AudioSource;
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

        /// <summary>Plays a 2D one-shot on a persistent AudioSource scaled by <c>CrewSoundsVolume</c>.</summary>
        public static void PlayLocalOneShot(PlayerSoundKind kind, float pitch = 1f, float volumeScale = 1f)
        {
            try
            {
                float master = CrewVolume;
                if (master <= 0.001f || volumeScale <= 0f) return;

                AudioClip clip = ClipFor(kind);
                if (clip == null) return;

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

                _localSource.pitch = Mathf.Clamp(pitch, 0.5f, 2f);
                _localSource.PlayOneShot(clip, Mathf.Clamp01(volumeScale) * master);
            }
            catch (Exception error)
            {
                WarnOnce("local-oneshot", "[PlayerActionAudio] PlayLocalOneShot failed: " + error.Message);
            }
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
        private const float SplashMinDist = 2.0f;
        private const float SplashMaxDist = 24f;
        private const float LoopWatchdogSec = 6f;

        private AudioSource _oneShot;
        private AudioSource _loop;
        private AudioSource _splash;
        private float _loopUntil;
        private PlayerSoundKind _loopKind;

        public void Play(Transform anchor, PlayerSoundKind kind, byte flags, byte param)
        {
            if (anchor == null) return;
            try
            {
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
                        HandleLoop(anchor, kind, (flags & 1) != 0, master);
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
                float master = PlayerActionAudioCatalog.CrewVolume;
                float clamped = Mathf.Clamp01(intensity);
                if (master <= 0.001f || clamped <= 0.001f) return;

                AudioClip clip = PlayerActionAudioCatalog.SplashClip;
                if (clip == null) return;

                _splash = EnsureSource(_splash, avatarRoot, "CoopAvatarSplash", false, SplashMinDist, SplashMaxDist);
                if (_splash == null || !_splash.isActiveAndEnabled) return;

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
                if (_loop == null || !_loop.isPlaying) return;
                float master = PlayerActionAudioCatalog.CrewVolume;
                if (master <= 0.001f || Time.unscaledTime >= _loopUntil)
                {
                    StopLoop();
                }
                else
                {
                    _loop.volume = 0.45f * master;
                }
            }
            catch (Exception) { }
        }

        public void StopAll()
        {
            try
            {
                StopLoop();
                if (_oneShot != null && _oneShot.isPlaying) _oneShot.Stop();
                if (_splash != null && _splash.isPlaying) _splash.Stop();
            }
            catch (Exception) { }
        }

        private void HandleLoop(Transform anchor, PlayerSoundKind kind, bool start, float master)
        {
            if (!start)
            {
                if (_loopKind == kind || _loopKind == PlayerSoundKind.None) StopLoop();
                return;
            }

            AudioClip clip = kind == PlayerSoundKind.EatLoop
                ? PlayerActionAudioCatalog.EatClip
                : PlayerActionAudioCatalog.PipeInhaleClip;
            if (clip == null) return;

            _loop = EnsureSource(_loop, anchor, "CoopAvatarActionLoop", true, ActionMinDist, ActionMaxDist);
            if (_loop == null) return;

            if (_loop.clip != clip) _loop.clip = clip;
            _loop.loop = true;
            _loop.pitch = 1f;
            _loop.volume = 0.45f * master;
            _loopUntil = Time.unscaledTime + LoopWatchdogSec;
            _loopKind = kind;
            if (!_loop.isPlaying && _loop.isActiveAndEnabled) _loop.Play();
        }

        private void PlayOneShot(Transform anchor, AudioClip clip, float volume, float pitch)
        {
            if (clip == null || volume <= 0.001f) return;
            _oneShot = EnsureSource(_oneShot, anchor, "CoopAvatarActionOneShot", false, ActionMinDist, ActionMaxDist);
            if (_oneShot == null || !_oneShot.isActiveAndEnabled) return;

            _oneShot.pitch = pitch;
            _oneShot.PlayOneShot(clip, volume);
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
        private readonly float[] _lastSentAt = new float[16];
        private bool _wasPipeInhaling;
        private bool _wasPipeSparking;
        private float _pipeCheckAt;
        private float _nextPipeKeepaliveAt;
        private bool _pipePollWarned;

        public PlayerActionSoundSync(CoopNet net)
        {
            _net = net;
            Instance = this;
            ResetCooldowns();
        }

        public void NotifyLocal(PlayerSoundKind kind, byte flags = 0, byte param = 0)
        {
            if (kind == PlayerSoundKind.None) return;
            if (_net == null || CoopBehaviour.Instance?.PlayingCoop != true) return;

            int idx = (int)kind;
            if ((uint)idx >= (uint)_lastSentAt.Length) return;

            bool isLoop = IsLoop(kind);
            float now = Time.unscaledTime;
            if (!isLoop && _lastSentAt[idx] >= 0f && now - _lastSentAt[idx] < OneShotMinIntervalSec)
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
                if (CoopBehaviour.Instance?.PlayingCoop != true)
                {
                    _wasPipeInhaling = false;
                    _wasPipeSparking = false;
                    return;
                }

                float now = Time.unscaledTime;
                if (now < _pipeCheckAt) return;
                _pipeCheckAt = now + PipePollIntervalSec;

                var pipe = ItemSync.Instance?.LocalHeldItem as ShipItemPipe;
                if (pipe == null)
                {
                    if (_wasPipeInhaling)
                    {
                        _wasPipeInhaling = false;
                        _nextPipeKeepaliveAt = 0f;
                        NotifyLocal(PlayerSoundKind.PipeInhale, 0);
                    }
                    _wasPipeSparking = false;
                    return;
                }

                PlayerActionAudioCatalog.CachePipeClips(pipe);
                if (!PlayerActionAudioCatalog.ReadPipeAudioState(pipe, out bool inhaling, out bool sparking))
                    return;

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
            _pipePollWarned = false;
            ResetCooldowns();
            PlayerSoundPatches.Reset();
        }

        private void ResetCooldowns()
        {
            for (int i = 0; i < _lastSentAt.Length; i++)
                _lastSentAt[i] = -1f;
        }

        private static bool IsLoop(PlayerSoundKind kind)
            => kind == PlayerSoundKind.EatLoop || kind == PlayerSoundKind.PipeInhale;
    }
}
