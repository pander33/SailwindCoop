using System;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Coordinates client-side fast sea sleep: phase machine (<c>Idle -> FadingOut -> BlackoutCruise /
    /// CruiseRendered -> WakeBarrier</c>), blackout render shedding, zero-latency CPU water provider,
    /// hazard/proximity monitoring, CPU pacing estimation and guaranteed rollback on any exit or fault.
    /// </summary>
    internal static class SleepFastForwardController
    {
        private const float BlackoutFullAlpha = 0.995f;

        private static readonly SleepFastForwardStateMachine _state = new SleepFastForwardStateMachine();
        private static readonly SleepHazardMonitor _hazards = new SleepHazardMonitor();
        private static readonly SleepPacingMonitor _pacing = new SleepPacingMonitor();
        private static readonly SleepRenderShedder _shedder = new SleepRenderShedder();
        private static readonly SleepWaterCollProvider _water = new SleepWaterCollProvider();

        private static readonly Func<bool> XrEnabledGetter = CreateXrEnabledGetter();

        private static Func<bool> CreateXrEnabledGetter()
        {
            try
            {
                var getter = Type.GetType("UnityEngine.XR.XRSettings, UnityEngine.VRModule", throwOnError: false)?
                    .GetProperty("enabled", BindingFlags.Public | BindingFlags.Static)?
                    .GetGetMethod(false);
                return getter != null ? (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getter) : null;
            }
            catch { return null; }
        }

        private static bool _faulted;
        private static bool _originShiftedDuringBlackout;
        private static bool _loggedFault;

        internal static SleepFastForwardPhase Phase => _state.Phase;
        internal static bool NeedWakeBarrier => _state.NeedWakeBarrier;
        internal static bool UseInstantOriginShift => !_faulted && _state.UseInstantOriginShift && _shedder.Active;
        internal static bool HasUnmooredSimulatedBoat => _hazards.HasUnmooredSimulatedBoat;
        internal static byte ProximityCapRate => _hazards.ProximityCapRate;
        internal static bool RenderSheddingActive => _shedder.Active;

        internal static bool IsVrActive()
        {
            try
            {
                if (GameState.VREnabled || HelmVRCompat.IsVrActive) return true;
                return XrEnabledGetter != null && XrEnabledGetter();
            }
            catch { return false; }
        }

        internal static bool IsBlackoutReady()
        {
            var sleep = SleepSync.Instance;
            if (sleep == null || !sleep.ClientAsleep) return false;
            return Blackout.currentAlpha >= BlackoutFullAlpha;
        }

        internal static byte MaxClientSeaRate()
        {
            if (_faulted) return (byte)WorldClockRates.SeaSleep;
            if (IsVrActive()) return (byte)WorldClockRates.SeaSleep;
            if (IsBlockingMenuOpen()) return (byte)WorldClockRates.SeaSleep;
            bool sheddingCfg = Plugin.Cfg?.SleepRenderShedding?.Value != false;
            if (!sheddingCfg || !SleepRenderShedder.CrestPatchInstalled || !SleepWaterCollProvider.IsSupported)
                return 8;
            return (byte)WorldClockRates.HardMaxSeaSleep;
        }

        internal static void MarkOriginShiftedDuringBlackout()
        {
            if (_state.Phase == SleepFastForwardPhase.BlackoutCruise)
                _originShiftedDuringBlackout = true;
        }

        internal static bool TryArmWakeBarrier()
        {
            // If we were shedding render or swapped water, arm WakeBarrier immediately and restore visuals/water NOW
            // so Crest runs 2-3 frames behind the still-black screen before SleepSync starts Fade(false).
            if (_shedder.Active || _water.Active || _state.Phase == SleepFastForwardPhase.BlackoutCruise)
            {
                bool isLeader = SessionGateway.IsHostOrBubbleLeader();
                RestoreVisualsAndWater(isLeader);
                _state.Step(
                    seaWarpActive: false,
                    clientAsleep: false,
                    blackoutFull: true,
                    sheddingPermitted: false,
                    heavyStorm: false,
                    followerEnvSettled: false,
                    isLeader: isLeader,
                    unscaledDt: 0f);
                return _state.NeedWakeBarrier;
            }
            return _state.NeedWakeBarrier;
        }

        internal static void Tick(
            SleepWarpMode warpMode,
            bool isLeader,
            bool ready,
            float currentPhysicsScale)
        {
            try
            {
                var coop = CoopBehaviour.Instance;
                var env = coop?.Env;
                var sleep = SleepSync.Instance;

                bool seaWarpActive = ready && warpMode == SleepWarpMode.SeaPhysics &&
                                     env != null && env.DedicatedWarpActive &&
                                     env.DedicatedClockTimeScale > 1.01f &&
                                     env.SecondsSinceWorldClock < SleepPhysicsPolicy.ClockTimeout;
                bool clientAsleep = sleep != null && sleep.ClientAsleep;

                // Sample hazards while in bed/asleep or actively warping at sea so proximity & mooring are fresh.
                if (ready && (seaWarpActive || clientAsleep || GameState.inBed != null) &&
                    _hazards.ShouldSampleWhenActive(Time.unscaledTime))
                    _hazards.Sample(isLeader, checkMultiHullGrounding: isLeader && SleepPhysics.Active);

                bool paused = coop?.Pause?.Active == true || coop?.HostPause?.Frozen == true || Time.timeScale <= 0.0001f;
                byte maxClientRate = MaxClientSeaRate();
                _pacing.Tick(isLeader && seaWarpActive && SleepPhysics.Active, paused, currentPhysicsScale, maxClientRate);

                if (_faulted)
                {
                    RestoreVisualsAndWater(isLeader);
                    return;
                }

                bool blackoutFull = clientAsleep && Blackout.currentAlpha >= BlackoutFullAlpha;
                bool sheddingCfg = Plugin.Cfg?.SleepRenderShedding?.Value != false;
                bool vr = IsVrActive();
                bool menuOpen = IsBlockingMenuOpen();
                bool sheddingPermitted = ready && sheddingCfg && SleepRenderShedder.CrestPatchInstalled &&
                                         SleepWaterCollProvider.IsSupported && !vr && !menuOpen && !paused &&
                                         !GameState.recovering && !GameState.currentlyLoading;
                bool followerEnvSettled = !isLeader && (env == null || !env.HasHostState || env.HostTimeScale <= 1.05f);

                var prevPhase = _state.Phase;
                var nextPhase = _state.Step(
                    seaWarpActive: seaWarpActive,
                    clientAsleep: clientAsleep,
                    blackoutFull: blackoutFull,
                    sheddingPermitted: sheddingPermitted,
                    heavyStorm: isLeader && _hazards.RequiresRenderedCruise,
                    followerEnvSettled: followerEnvSettled,
                    isLeader: isLeader,
                    unscaledDt: Time.unscaledDeltaTime);

                if (nextPhase == SleepFastForwardPhase.BlackoutCruise)
                {
                    // Swap CollisionProvider on BOTH leader and follower whenever SkipCrestRender will run,
                    // so follower-side water queries (floaters, probes, showroom boats) never hit stalled GPU readbacks.
                    // Only leaders actively sailing unmoored boats need 240 FPS + sail Cloth shedding.
                    // A resolved FieldInfo/patch is not proof of actual activation. If either half fails,
                    // restore both and advertise the conservative fault cap instead of 24x unsupported cruise.
                    if (!_water.Activate())
                    {
                        FaultAndRestore("Could not acquire Crest water provider");
                        return;
                    }
                    bool fastPhysicsLeader = isLeader && _hazards.HasUnmooredSimulatedBoat;
                    if (!_shedder.Activate(fastPhysicsLeader, skipCrest: true))
                    {
                        FaultAndRestore("Could not acquire blackout rendering");
                        return;
                    }
                }
                else
                {
                    if (_shedder.Active || _water.Active)
                        RestoreVisualsAndWater(isLeader);
                }

                if (prevPhase != nextPhase)
                    Plugin.Logger?.LogInfo("[SleepFastForward] " + prevPhase + " -> " + nextPhase +
                        (isLeader ? " (prox=" + _hazards.ProximityCapRate + " sust=" + _pacing.SustainableSeaRate +
                                    " storm=" + _hazards.HeavyStorm + ")" : " (follower)"));
            }
            catch (Exception e)
            {
                FaultAndRestore("Tick: " + e.Message);
            }
        }

        internal static void FillPresenceTelemetry(
            bool isLeader,
            ref byte flags,
            out byte maxSupported,
            out byte sustainable,
            out byte proximityCap,
            out byte hazardFlags)
        {
            if (IsBlackoutReady() && !_faulted)
                flags |= SleepPresenceMsg.BlackoutReady;

            if (!isLeader)
            {
                maxSupported = 0;
                sustainable = 0;
                proximityCap = 0;
                hazardFlags = 0;
                return;
            }

            // Ensure hazard telemetry is fresh even when the leader is awake/AFK and SleepPhysics.Tick skipped needTick.
            if (GameState.playing && !GameState.currentlyLoading && _hazards.NeedsFreshSample(Time.unscaledTime))
                _hazards.Sample(isLeader: true, checkMultiHullGrounding: false);

            maxSupported = MaxClientSeaRate();
            sustainable = _pacing.SustainableSeaRate;
            proximityCap = _hazards.ProximityCapRate;

            byte hf = _hazards.HazardFlags;
            if (IsVrActive()) hf |= SleepPresenceMsg.HazardVrHeadset;
            if (IsBlockingMenuOpen()) hf |= SleepPresenceMsg.HazardMenuOpen;
            if (_shedder.Active) hf |= SleepPresenceMsg.HazardRenderSheddingActive;
            hazardFlags = hf;
        }

        internal static void Release()
        {
            RestoreVisualsAndWater(SessionGateway.IsHostOrBubbleLeader());
            _state.Reset();
            _pacing.Reset();
            _originShiftedDuringBlackout = false;
        }

        internal static void Clear()
        {
            ForceRestoreAll();
            _hazards.Reset();
            _pacing.Reset();
            _faulted = false;
            _loggedFault = false;
            _originShiftedDuringBlackout = false;
        }

        internal static void FaultAndRestore(string reason)
        {
            _faulted = true;
            if (!_loggedFault)
            {
                _loggedFault = true;
                Plugin.Logger?.LogWarning("[SleepFastForward] Faulted (" + reason + "); restoring visuals/water and degrading to 4x.");
            }
            ForceRestoreAll();
        }

        internal static void ForceRestoreAll()
        {
            try { _water.Restore(); } catch { }
            try { _shedder.Restore(); } catch { }
            _state.Reset();
            _originShiftedDuringBlackout = false;
        }

        private static void RestoreVisualsAndWater(bool isLeader)
        {
            bool wasActive = _shedder.Active || _water.Active;
            _water.Restore();
            _shedder.Restore();
            if (wasActive && _originShiftedDuringBlackout)
            {
                _originShiftedDuringBlackout = false;
                if (isLeader)
                {
                    try
                    {
                        OriginCatchUp.BroadcastHostOffsetNoHold();
                        CoopBehaviour.Instance?.CrestWater?.SendWavePhasesNow();
                    }
                    catch { }
                }
            }
        }

        private static bool IsBlockingMenuOpen()
        {
            var coop = CoopBehaviour.Instance;
            if (coop == null) return false;
            if (coop.GameMenu != null && coop.GameMenu.WorldMenuOpen) return true;
            if (coop.AvatarMenuOpen || coop.AdminWindowOpen) return true;
            if (GameState.inCursorMenu && !coop.CoopMenuOpen) return true;
            if (FreeCamCompat.IsPhotoModeOpen || FreeCamCompat.IsFreeCameraOn) return true;
            try
            {
                if (MapTableCamera.instance != null && MapTableCamera.instance.currentMap != null)
                    return true;
            }
            catch { }
            return false;
        }
    }
}
