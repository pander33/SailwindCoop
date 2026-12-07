using System;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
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
}
