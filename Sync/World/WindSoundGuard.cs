using System;
using System.Collections.Generic;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Guards the game's looping ambient and rigging audio from going permanently silent:
    /// <list type="bullet">
    /// <item><description>Restarts vanilla <c>PlayOnAwake</c> looping ambient sources (<c>WindSound</c>,
    /// <c>WaveSound</c>, <c>ShoreSound</c>, <c>Rain</c>, <c>SwimEffects</c>) after
    /// <see cref="AudioSettings.OnAudioConfigurationChanged"/> (e.g. headset/device reconnect or mic start).</description></item>
    /// <item><description>Protects <c>WindSound.Update</c> and <c>WaveSound.LateUpdate</c> from zero
    /// <c>Time.deltaTime</c>, zero/non-finite <c>Wind.currentWind</c>, and sticky <c>NaN</c>/<c>Infinity</c>
    /// volume, pitch, or velocity state.</description></item>
    /// <item><description>Protects <c>GPButtonRopeWinch</c>, <c>MooringRopeLengthAdjuster</c>, and
    /// <c>WinchAudioPlayer</c> from zero-dt sticky-click division, <c>NaN</c> slot leaks, pool exhaustion
    /// <see cref="NullReferenceException"/>s, and orphaned slots from destroyed/deactivated clones.</description></item>
    /// <item><description>Restores <c>AudioMixers.gameActiveSnapshot</c> and <c>OutlineEffect</c> when
    /// <c>SleepUI.Update</c> misses wake-up because its <c>UI</c> panel was hidden, and resets stuck
    /// mixer snapshots on scene reload or vessel evacuation.</description></item>
    /// </list>
    /// </summary>
    public static class WindSoundPatches
    {
        private static bool _zeroStepSeen;
        private static bool _windBrokenSeen;
        private static bool _windInputBrokenSeen;
        private static bool _windRestartSeen;
        private static bool _waveBrokenSeen;
        private static bool _waveLowWindSeen;
        private static bool _waveRestartSeen;
        private static bool _winchBrokenSeen;
        private static bool _winchPoolExhaustedSeen;
        private static bool _winchReclaimedSeen;
        private static int _winchOwnersPool;
        private static float _winchOwnersAt = float.NegativeInfinity;
        private static bool _sawSleepOrRecovery;

        private static volatile bool _audioResetPending;
        private static volatile bool _audioResetDeviceChanged;
        private static bool _audioResetSubscribed;

        private static AccessTools.FieldRef<Rain, AudioSource> _rainLightRef;
        private static AccessTools.FieldRef<Rain, AudioSource> _rainMediumRef;
        private static AccessTools.FieldRef<Rain, AudioSource> _rainHeavyRef;
        private static AccessTools.FieldRef<SwimEffects, AudioSource> _swimAudioRef;
        private static AccessTools.FieldRef<GPButtonRopeWinch, AudioSource> _winchAudioRef;
        private static AccessTools.FieldRef<MooringRopeLengthAdjuster, AudioSource> _mooringAudioRef;
        private static AccessTools.FieldRef<GoPointerButton, GoPointer> _stickyClickedByRef;

        public static void Apply(Harmony harmony)
        {
            InitFieldRefs();

            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(WindSound), "Update", Type.EmptyTypes, target => harmony.Patch(target,
                prefix: new HarmonyMethod(typeof(WindSoundPatches), nameof(PreWindUpdate))));
            hooks.Install(typeof(WaveSound), "LateUpdate", Type.EmptyTypes, target => harmony.Patch(target,
                prefix: new HarmonyMethod(typeof(WindSoundPatches), nameof(PreWaveLateUpdate)),
                postfix: new HarmonyMethod(typeof(WindSoundPatches), nameof(PostWaveLateUpdate))));
            hooks.Install(typeof(GPButtonRopeWinch), "Update", Type.EmptyTypes, target => harmony.Patch(target,
                prefix: new HarmonyMethod(typeof(WindSoundPatches), nameof(PreWinchUpdate))));
            hooks.Install(typeof(GPButtonRopeWinch), "UpdateAudio", Type.EmptyTypes, target => harmony.Patch(target,
                prefix: new HarmonyMethod(typeof(WindSoundPatches), nameof(PreWinchUpdateAudio))));
            hooks.Install(typeof(MooringRopeLengthAdjuster), "PlayPullAudio", Type.EmptyTypes, target => harmony.Patch(target,
                prefix: new HarmonyMethod(typeof(WindSoundPatches), nameof(PreMooringPlayPullAudio))));
            hooks.Install(typeof(MooringRopeLengthAdjuster), "UpdateAudio", Type.EmptyTypes, target => harmony.Patch(target,
                prefix: new HarmonyMethod(typeof(WindSoundPatches), nameof(PreMooringUpdateAudio))));
            hooks.Install(typeof(WinchAudioPlayer), "GetFreeAudio", Type.EmptyTypes, target => harmony.Patch(target,
                postfix: new HarmonyMethod(typeof(WindSoundPatches), nameof(PostGetFreeAudio))));
            hooks.Install(typeof(SleepUI), "Update", Type.EmptyTypes, target => harmony.Patch(target,
                postfix: new HarmonyMethod(typeof(WindSoundPatches), nameof(PostSleepUIUpdate))));

            if (!_audioResetSubscribed)
            {
                AudioSettings.OnAudioConfigurationChanged -= OnAudioConfigurationChanged;
                AudioSettings.OnAudioConfigurationChanged += OnAudioConfigurationChanged;
                _audioResetSubscribed = true;
            }

            PatchHealth.Report("Wind sound", hooks);
            Plugin.Logger.LogInfo("[WindSoundPatches] " + hooks.Detail);
        }

        internal static void Shutdown()
        {
            if (_audioResetSubscribed)
            {
                AudioSettings.OnAudioConfigurationChanged -= OnAudioConfigurationChanged;
                _audioResetSubscribed = false;
            }
            _audioResetPending = false;
            _audioResetDeviceChanged = false;
            _winchOwnersAt = float.NegativeInfinity;
            _sawSleepOrRecovery = false;
        }

        internal static void Tick()
        {
            if (!AmbientSoundGuardMath.ShouldRunAudioResetRecovery(
                    _audioResetPending, GameState.currentlyLoading, AudioListener.pause))
                return;

            _audioResetPending = false;
            bool deviceChanged = _audioResetDeviceChanged;
            _winchOwnersAt = float.NegativeInfinity;

            try
            {
                int wind = 0, wave = 0, shore = 0, rain = 0, swim = 0;

                var windSounds = UnityEngine.Object.FindObjectsOfType<WindSound>();
                for (int i = 0; i < windSounds.Length; i++)
                {
                    var w = windSounds[i];
                    if (w != null && TryRestartLooping(w.GetComponent<AudioSource>())) wind++;
                }

                var waveSounds = UnityEngine.Object.FindObjectsOfType<WaveSound>();
                for (int i = 0; i < waveSounds.Length; i++)
                {
                    var w = waveSounds[i];
                    if (w != null && TryRestartLooping(w.GetComponent<AudioSource>())) wave++;
                }

                var shoreSounds = UnityEngine.Object.FindObjectsOfType<ShoreSound>();
                for (int i = 0; i < shoreSounds.Length; i++)
                {
                    var s = shoreSounds[i];
                    if (s != null && TryRestartLooping(s.GetComponent<AudioSource>())) shore++;
                }

                var rains = UnityEngine.Object.FindObjectsOfType<Rain>();
                for (int i = 0; i < rains.Length; i++)
                {
                    var r = rains[i];
                    if (r == null) continue;
                    if (_rainLightRef != null && TryRestartLooping(_rainLightRef(r))) rain++;
                    if (_rainMediumRef != null && TryRestartLooping(_rainMediumRef(r))) rain++;
                    if (_rainHeavyRef != null && TryRestartLooping(_rainHeavyRef(r))) rain++;
                }

                var swims = UnityEngine.Object.FindObjectsOfType<SwimEffects>();
                for (int i = 0; i < swims.Length; i++)
                {
                    var se = swims[i];
                    if (se != null && _swimAudioRef != null && TryRestartLooping(_swimAudioRef(se))) swim++;
                }

                int totalSources = 0, playingSources = 0, virtualSources = 0;
                var allSources = UnityEngine.Object.FindObjectsOfType<AudioSource>();
                totalSources = allSources.Length;
                for (int i = 0; i < allSources.Length; i++)
                {
                    var src = allSources[i];
                    if (src == null) continue;
                    if (src.isPlaying) playingSources++;
                    if (src.isVirtual) virtualSources++;
                }

                int restarted = wind + wave + shore + rain + swim;
                Plugin.Logger.LogInfo(
                    "[WindSoundPatches] Audio configuration changed (deviceChanged=" + deviceChanged +
                    ", sampleRate=" + AudioSettings.outputSampleRate +
                    "): restarted " + restarted + " ambient loop(s) (wind=" + wind +
                    ", wave=" + wave + ", shore=" + shore + ", rain=" + rain + ", swim=" + swim +
                    "); scene AudioSources: total=" + totalSources +
                    ", playing=" + playingSources + ", virtual=" + virtualSources);
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[WindSoundPatches] Audio reset recovery failed: " + error);
            }
        }

        internal static void ResetAudioMixersIfIdle()
        {
            try
            {
                var mixers = AudioMixers.instance;
                if (mixers == null) return;
                if (!GameState.sleeping && !GameState.recovering && mixers.gameActiveSnapshot != null)
                    mixers.gameActiveSnapshot.TransitionTo(0.25f);
                if (!GameState.indoors && !SwimEffects.isUnderwater && mixers.outdoorSnapshot != null)
                    mixers.outdoorSnapshot.TransitionTo(0.25f);
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[WindSoundPatches] ResetAudioMixersIfIdle failed: " + error);
            }
        }

        internal static void ReleaseWinchAudioUnder(Transform root)
        {
            if (root == null) return;
            try
            {
                if (_winchAudioRef != null)
                {
                    var winches = root.GetComponentsInChildren<GPButtonRopeWinch>(true);
                    for (int i = 0; i < winches.Length; i++)
                    {
                        var winch = winches[i];
                        if (winch == null) continue;
                        ref AudioSource src = ref _winchAudioRef(winch);
                        if (src != null) ReleaseAudioSource(ref src);
                    }
                }

                if (_mooringAudioRef != null)
                {
                    var adjusters = root.GetComponentsInChildren<MooringRopeLengthAdjuster>(true);
                    for (int i = 0; i < adjusters.Length; i++)
                    {
                        var adj = adjusters[i];
                        if (adj == null) continue;
                        ref AudioSource src = ref _mooringAudioRef(adj);
                        if (src != null) ReleaseAudioSource(ref src);
                    }
                }
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[WindSoundPatches] ReleaseWinchAudioUnder failed: " + error);
            }
        }

        private static void InitFieldRefs()
        {
            try { _rainLightRef = AccessTools.FieldRefAccess<Rain, AudioSource>("rainLight"); } catch { _rainLightRef = null; }
            try { _rainMediumRef = AccessTools.FieldRefAccess<Rain, AudioSource>("rainMedium"); } catch { _rainMediumRef = null; }
            try { _rainHeavyRef = AccessTools.FieldRefAccess<Rain, AudioSource>("rainHeavy"); } catch { _rainHeavyRef = null; }
            try { _swimAudioRef = AccessTools.FieldRefAccess<SwimEffects, AudioSource>("swimAudio"); } catch { _swimAudioRef = null; }
            try { _winchAudioRef = AccessTools.FieldRefAccess<GPButtonRopeWinch, AudioSource>("currentAudio"); } catch { _winchAudioRef = null; }
            try { _mooringAudioRef = AccessTools.FieldRefAccess<MooringRopeLengthAdjuster, AudioSource>("currentAudio"); } catch { _mooringAudioRef = null; }
            try { _stickyClickedByRef = AccessTools.FieldRefAccess<GoPointerButton, GoPointer>("stickyClickedBy"); } catch { _stickyClickedByRef = null; }
        }

        private static void OnAudioConfigurationChanged(bool deviceWasChanged)
        {
            _audioResetDeviceChanged = deviceWasChanged;
            _audioResetPending = true;
        }

        private static bool PreWindUpdate(
            WindSound __instance,
            AudioSource ___audio,
            ref Vector3 ___apparentWind,
            ref Vector3 ___lastPos,
            ref float ___pitchChangeTimer,
            ref float ___targetPitch,
            float ___basePitch)
        {
            try
            {
                bool repaired = false;
                if (!IsFinite3(___apparentWind))
                {
                    ___apparentWind = Vector3.zero;
                    repaired = true;
                }

                Vector3 pos = __instance.transform.position;
                bool posFinite = IsFinite3(pos);
                if (!IsFinite3(___lastPos))
                {
                    ___lastPos = posFinite ? pos : Vector3.zero;
                    repaired = true;
                }

                float fallbackPitch = AmbientSoundGuardMath.IsFinite(___basePitch) && ___basePitch >= AmbientSoundGuardMath.MinValidPitch
                    ? ___basePitch
                    : 1f;

                ___pitchChangeTimer = AmbientSoundGuardMath.SanitizeFinite(___pitchChangeTimer, 0f, out bool timerBroken);
                ___targetPitch = AmbientSoundGuardMath.SanitizePitch(___targetPitch, AmbientSoundGuardMath.MinValidPitch, fallbackPitch, out bool targetPitchBroken);
                repaired |= timerBroken || targetPitchBroken;

                if (___audio != null)
                {
                    float cleanVol = AmbientSoundGuardMath.SanitizeFinite(___audio.volume, 0.0001f, out bool volBroken);
                    if (volBroken) ___audio.volume = cleanVol;
                    float cleanPitch = AmbientSoundGuardMath.SanitizePitch(___audio.pitch, AmbientSoundGuardMath.MinValidPitch, fallbackPitch, out bool pitchBroken);
                    if (pitchBroken) ___audio.pitch = cleanPitch;
                    repaired |= volBroken || pitchBroken;

                    if (!_audioResetPending && !GameState.currentlyLoading && !AudioListener.pause && TryRestartLooping(___audio))
                    {
                        if (!_windRestartSeen)
                        {
                            _windRestartSeen = true;
                            Plugin.Logger.LogInfo("[WindSoundPatches] Restarted stopped WindSound AudioSource: " + Context());
                        }
                    }
                }

                if (repaired && !_windBrokenSeen)
                {
                    _windBrokenSeen = true;
                    Plugin.Logger.LogWarning("[WindSoundPatches] wind sound state was invalid, reset: " + Context() +
                                             " wind=" + Wind.currentWind);
                }

                if (!posFinite || !IsFinite3(Wind.currentWind))
                {
                    if (!_windInputBrokenSeen)
                    {
                        _windInputBrokenSeen = true;
                        Plugin.Logger.LogWarning("[WindSoundPatches] skipped WindSound frame with non-finite wind/position: " +
                                                 Context() + " wind=" + Wind.currentWind + " pos=" + pos);
                    }
                    return false;
                }

                if (AmbientSoundGuardMath.ShouldSkipZeroDeltaStep(Time.timeScale, Time.deltaTime))
                {
                    if (!_zeroStepSeen)
                    {
                        _zeroStepSeen = true;
                        Plugin.Logger.LogInfo("[WindSoundPatches] skipped a frame with no time step: " + Context());
                    }

                    return false;
                }
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[WindSoundPatches] " + error);
            }

            return true;
        }

        private static bool PreWaveLateUpdate(
            WaveSound __instance,
            AudioSource ___audio,
            ref Vector3 ___lastPos,
            Vector3 ___initialLocalPos,
            ref float ___verticalSpeed)
        {
            try
            {
                float minVol = SafeMinVolume(__instance.minVolume);
                bool repaired = false;

                ___verticalSpeed = AmbientSoundGuardMath.SanitizeFinite(___verticalSpeed, 0f, out bool speedBroken);
                repaired |= speedBroken;

                Vector3 pos = __instance.transform.position;
                if (!IsFinite3(pos))
                {
                    __instance.transform.localPosition = IsFinite3(___initialLocalPos) ? ___initialLocalPos : Vector3.zero;
                    pos = __instance.transform.position;
                    repaired = true;
                }
                if (!IsFinite3(___lastPos))
                {
                    ___lastPos = IsFinite3(pos) ? pos : Vector3.zero;
                    repaired = true;
                }

                if (___audio != null)
                {
                    float cleanVol = AmbientSoundGuardMath.SanitizeFinite(___audio.volume, minVol, out bool volBroken);
                    if (volBroken) ___audio.volume = cleanVol;
                    float cleanPitch = AmbientSoundGuardMath.SanitizePitch(___audio.pitch, AmbientSoundGuardMath.MinValidPitch, 1f, out bool pitchBroken);
                    if (pitchBroken) ___audio.pitch = cleanPitch;
                    repaired |= volBroken || pitchBroken;

                    if (!_audioResetPending && !GameState.currentlyLoading && !AudioListener.pause && TryRestartLooping(___audio))
                    {
                        if (!_waveRestartSeen)
                        {
                            _waveRestartSeen = true;
                            Plugin.Logger.LogInfo("[WindSoundPatches] Restarted stopped WaveSound AudioSource: " + Context());
                        }
                    }
                }

                if (repaired && !_waveBrokenSeen)
                {
                    _waveBrokenSeen = true;
                    Plugin.Logger.LogWarning("[WindSoundPatches] wave sound state was invalid, reset: " + Context() +
                                             " wind=" + Wind.currentWind);
                }

                if (AmbientSoundGuardMath.ShouldSkipTimedAudioStep(Time.timeScale, Time.deltaTime))
                    return false;

                Vector3 wind = Wind.currentWind;
                if (!AmbientSoundGuardMath.IsWindSpeedSafeForWaveSound(wind.x, wind.y, wind.z))
                {
                    if (!_waveLowWindSeen)
                    {
                        _waveLowWindSeen = true;
                        Plugin.Logger.LogInfo("[WindSoundPatches] guarded WaveSound against near-zero or invalid wind: " +
                                              Context() + " wind=" + wind);
                    }

                    ___lastPos = __instance.transform.position;
                    ___verticalSpeed = 0f;
                    if (___audio != null)
                    {
                        ___audio.volume = AmbientSoundGuardMath.FadeWaveVolumeInCalmWind(
                            ___audio.volume, minVol, Time.deltaTime, __instance.volumeDeltaTimeMult);
                    }
                    return false;
                }
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[WindSoundPatches] PreWaveLateUpdate failed: " + error);
            }

            return true;
        }

        private static void PostWaveLateUpdate(
            WaveSound __instance,
            AudioSource ___audio,
            ref Vector3 ___lastPos,
            Vector3 ___initialLocalPos,
            ref float ___verticalSpeed)
        {
            try
            {
                float minVol = SafeMinVolume(__instance.minVolume);
                bool repaired = false;

                if (!IsFinite3(__instance.transform.position))
                {
                    __instance.transform.localPosition = IsFinite3(___initialLocalPos) ? ___initialLocalPos : Vector3.zero;
                    ___lastPos = __instance.transform.position;
                    repaired = true;
                }
                else if (!IsFinite3(___lastPos))
                {
                    ___lastPos = __instance.transform.position;
                    repaired = true;
                }

                ___verticalSpeed = AmbientSoundGuardMath.SanitizeFinite(___verticalSpeed, 0f, out bool speedBroken);
                repaired |= speedBroken;

                if (___audio != null)
                {
                    float cleanVol = AmbientSoundGuardMath.SanitizeFinite(___audio.volume, minVol, out bool volBroken);
                    if (volBroken)
                    {
                        ___audio.volume = cleanVol;
                        repaired = true;
                    }
                }

                if (repaired && !_waveBrokenSeen)
                {
                    _waveBrokenSeen = true;
                    Plugin.Logger.LogWarning("[WindSoundPatches] wave sound became invalid during LateUpdate, reset: " +
                                             Context() + " wind=" + Wind.currentWind);
                }
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[WindSoundPatches] PostWaveLateUpdate failed: " + error);
            }
        }

        private static bool PreWinchUpdate(
            GPButtonRopeWinch __instance,
            ref float ___currentInput,
            ref AudioSource ___currentAudio)
        {
            try
            {
                if (!AmbientSoundGuardMath.IsFinite(___currentInput))
                {
                    ___currentInput = 0f;
                    LogWinchBrokenOnce("non-finite currentInput");
                }

                if (___currentAudio != null &&
                    AmbientSoundGuardMath.ShouldReleaseWinchAudio(true, ___currentAudio.volume, ___currentAudio.pitch))
                {
                    ReleaseAudioSource(ref ___currentAudio);
                    LogWinchBrokenOnce("non-finite winch AudioSource state");
                }

                bool hasStickyClick = _stickyClickedByRef == null || _stickyClickedByRef(__instance) != null;
                if (AmbientSoundGuardMath.ShouldSkipWinchUpdate(hasStickyClick, Time.deltaTime))
                    return false;
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[WindSoundPatches] PreWinchUpdate failed: " + error);
            }

            return true;
        }

        private static bool PreWinchUpdateAudio(
            GPButtonRopeWinch __instance,
            ref float ___currentInput,
            ref AudioSource ___currentAudio)
        {
            try
            {
                if (!AmbientSoundGuardMath.IsFinite(___currentInput))
                {
                    ___currentInput = 0f;
                    LogWinchBrokenOnce("non-finite currentInput in UpdateAudio");
                }

                if (___currentAudio != null &&
                    AmbientSoundGuardMath.ShouldReleaseWinchAudio(true, ___currentAudio.volume, ___currentAudio.pitch))
                {
                    ReleaseAudioSource(ref ___currentAudio);
                    LogWinchBrokenOnce("non-finite winch AudioSource in UpdateAudio");
                }

                if (__instance.rope == null)
                {
                    if (___currentAudio != null) ReleaseAudioSource(ref ___currentAudio);
                    return false;
                }

                if (___currentInput != 0f && ___currentAudio == null)
                {
                    var pool = WinchAudioPlayer.instance;
                    if (pool == null || pool.GetFreeAudio() == null)
                    {
                        if (!_winchPoolExhaustedSeen)
                        {
                            _winchPoolExhaustedSeen = true;
                            Plugin.Logger.LogWarning("[WindSoundPatches] WinchAudioPlayer has no free audio slot; skipped winch audio start.");
                        }
                        return false;
                    }
                }
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[WindSoundPatches] PreWinchUpdateAudio failed: " + error);
            }

            return true;
        }

        private static bool PreMooringPlayPullAudio(ref AudioSource ___currentAudio)
        {
            try
            {
                if (___currentAudio != null &&
                    AmbientSoundGuardMath.ShouldReleaseWinchAudio(true, ___currentAudio.volume, ___currentAudio.pitch))
                {
                    ReleaseAudioSource(ref ___currentAudio);
                    LogWinchBrokenOnce("non-finite mooring AudioSource in PlayPullAudio");
                }

                if (___currentAudio == null)
                {
                    var pool = WinchAudioPlayer.instance;
                    if (pool == null || pool.GetFreeAudio() == null)
                    {
                        if (!_winchPoolExhaustedSeen)
                        {
                            _winchPoolExhaustedSeen = true;
                            Plugin.Logger.LogWarning("[WindSoundPatches] WinchAudioPlayer has no free audio slot; skipped mooring pull audio.");
                        }
                        return false;
                    }
                }
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[WindSoundPatches] PreMooringPlayPullAudio failed: " + error);
            }

            return true;
        }

        private static bool PreMooringUpdateAudio(ref AudioSource ___currentAudio)
        {
            try
            {
                if (___currentAudio != null &&
                    AmbientSoundGuardMath.ShouldReleaseWinchAudio(true, ___currentAudio.volume, ___currentAudio.pitch))
                {
                    ReleaseAudioSource(ref ___currentAudio);
                    LogWinchBrokenOnce("non-finite mooring AudioSource in UpdateAudio");
                    return false;
                }
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[WindSoundPatches] PreMooringUpdateAudio failed: " + error);
            }

            return true;
        }

        private static void PostGetFreeAudio(WinchAudioPlayer __instance, ref AudioSource __result)
        {
            if (__result != null || __instance == null || __instance.audios == null || __instance.audios.Length == 0)
                return;

            try
            {
                var audios = __instance.audios;
                for (int i = 0; i < audios.Length; i++)
                {
                    var src = audios[i];
                    if (src == null) continue;
                    if (!src.enabled || !AmbientSoundGuardMath.IsFinite(src.volume) || !AmbientSoundGuardMath.IsFinite(src.pitch))
                    {
                        ResetPoolSlot(src);
                        __result = src;
                        LogWinchReclaimedOnce("corrupted or disabled slot");
                        return;
                    }
                }

                if (_winchAudioRef == null || _mooringAudioRef == null)
                    return;

                if (!AmbientSoundGuardMath.MayInspectWinchOwners(__instance.GetInstanceID(), Time.realtimeSinceStartup,
                    ref _winchOwnersPool, ref _winchOwnersAt)) return;
                var inUse = new HashSet<AudioSource>();
                var winches = UnityEngine.Object.FindObjectsOfType<GPButtonRopeWinch>();
                for (int i = 0; i < winches.Length; i++)
                {
                    var winch = winches[i];
                    if (winch == null) continue;
                    var owned = _winchAudioRef(winch);
                    if (owned != null) inUse.Add(owned);
                }
                var adjusters = UnityEngine.Object.FindObjectsOfType<MooringRopeLengthAdjuster>();
                for (int i = 0; i < adjusters.Length; i++)
                {
                    var adj = adjusters[i];
                    if (adj == null) continue;
                    var owned = _mooringAudioRef(adj);
                    if (owned != null) inUse.Add(owned);
                }

                for (int i = 0; i < audios.Length; i++)
                {
                    var src = audios[i];
                    if (src == null || inUse.Contains(src)) continue;
                    ResetPoolSlot(src);
                    __result = src;
                    // There may be several orphaned loops. Let the next caller recover another
                    // immediately; throttle only unsuccessful sweeps on a genuinely occupied pool.
                    _winchOwnersAt = float.NegativeInfinity;
                    LogWinchReclaimedOnce("orphaned slot");
                    return;
                }
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[WindSoundPatches] PostGetFreeAudio failed: " + error);
            }
        }

        private static void PostSleepUIUpdate(cakeslice.OutlineEffect ___outline)
        {
            try
            {
                bool hasOutline = ___outline != null;
                bool outlineEnabled = hasOutline && ___outline.enabled;
                if (!AmbientSoundGuardMath.ShouldRestoreSleepAudioAfterUpdate(
                        GameState.sleeping, GameState.recovering, hasOutline, outlineEnabled, ref _sawSleepOrRecovery))
                    return;

                if (hasOutline) ___outline.enabled = true;
                var mixers = AudioMixers.instance;
                if (mixers != null && mixers.gameActiveSnapshot != null)
                    mixers.gameActiveSnapshot.TransitionTo(1f);

                Plugin.Logger.LogInfo("[WindSoundPatches] Restored active audio snapshot and outline after sleep/recovery exit: " + Context());
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[WindSoundPatches] PostSleepUIUpdate failed: " + error);
            }
        }

        private static bool TryRestartLooping(AudioSource src)
        {
            if (src == null) return false;
            if (!AmbientSoundGuardMath.ShouldRestartLoopingSource(
                    src.enabled, src.gameObject.activeInHierarchy, src.clip != null, src.loop, src.isPlaying))
                return false;
            src.Play();
            return true;
        }

        private static void ReleaseAudioSource(ref AudioSource src)
        {
            if (src == null) return;
            ResetPoolSlot(src);
            src = null;
        }

        private static void ResetPoolSlot(AudioSource src)
        {
            if (src == null) return;
            try
            {
                src.Stop();
                src.volume = 0f;
                src.pitch = 1f;
                src.enabled = false;
            }
            catch { }
        }

        private static float SafeMinVolume(float minVolume)
            => AmbientSoundGuardMath.IsFinite(minVolume) && minVolume >= 0f ? minVolume : 0.05f;

        private static bool IsFinite3(Vector3 v)
            => AmbientSoundGuardMath.IsFinite3(v.x, v.y, v.z);

        private static void LogWinchBrokenOnce(string reason)
        {
            if (_winchBrokenSeen) return;
            _winchBrokenSeen = true;
            Plugin.Logger.LogWarning("[WindSoundPatches] Reset invalid winch audio state (" + reason + "): " + Context());
        }

        private static void LogWinchReclaimedOnce(string reason)
        {
            if (_winchReclaimedSeen) return;
            _winchReclaimedSeen = true;
            Plugin.Logger.LogWarning("[WindSoundPatches] Reclaimed leaked WinchAudioPlayer slot (" + reason + "): " + Context());
        }

        private static string Context()
            => "session=" + (CoopBehaviour.Instance?.Dedicated?.State.ToString() ?? "Solo") + " timeScale=" + Time.timeScale + " deltaTime=" + Time.deltaTime +
               " frame=" + Time.frameCount + " joinPause=" + (CoopBehaviour.Instance?.Pause?.Active == true) +
               " hostPause=" + (CoopBehaviour.Instance?.HostPause?.Frozen == true);
    }
}
