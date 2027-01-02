using System;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Applies the host wind and celestial state on guests. Disable the guest Wind component while connected
    /// so its random targets cannot compete with the received values. The sun advances locally between snapshots.
    /// <see cref="WeatherStormSync"/> synchronizes wandering storms.
    /// </summary>
    public sealed class EnvironmentSync
    {
        private readonly NetClock _clock;
        private float _sendStamp = float.NegativeInfinity;
        private float _receivedStamp = float.NegativeInfinity;
        private uint _pauseRevision;
        private long _snapshotTick = long.MinValue;
        internal void OnDedicatedProducerChanged()
        {
            _snapshotTick = long.MinValue;
            // Preserve the currently applied wind until a valid new producer snapshot arrives.
            // In particular, do not finish interpolating toward the departed group's target.
            // Clearing the target also makes the first valid new sample snap, rather than
            // interpolate with stale values from that group.
            _haveWindTarget = false;
            _windT = 1f;
        }
        private bool _windDisabled;     // client: did we turn off the local Wind sim?
        private bool _wavesDisabled;    // client: did we turn off the local WavesInertia sim?
        private WavesInertia _waves;    // cached; no singleton on the engine type
        private Sun _drivenSun;
        private float _localInitialTimescale, _appliedInitialTimescale;
        private readonly EnvStateMsg _outboundMsg = new EnvStateMsg();
        private long _lastWorldClockLogicMs = -1L;
        private static readonly FieldInfo SunOnNewDayField = AccessTools.Field(typeof(Sun), "OnNewDay");

        /// <summary>Часы и форма воды живут в <see cref="CrestWaterSync"/> — это состояние среды,
        /// поэтому едет оно в этом же снапшоте, но вся логика там.</summary>
        public CrestWaterSync Crest;

        /// <summary>Host simulation rate from the last snapshot, including capped frames during shared sleep.</summary>
        public float HostTimeScale { get; private set; } = 1f;
        /// <summary>Leader's last captured effective simulation rate (including capped frames during sea sleep).</summary>
        internal float LastCapturedHostTimeScale { get; private set; } = 1f;
        /// <summary>Пришёл ли хоть один снапшот среды — до него <see cref="HostTimeScale"/> вымышлен.</summary>
        public bool HasHostState { get; private set; }
        public bool DedicatedWarpActive { get; private set; }
        public SleepWarpMode DedicatedWarpMode { get; private set; }
        public float DedicatedClockTimeScale { get; private set; } = 1f;
        public byte DedicatedSleepingCount { get; private set; }
        public byte DedicatedEligibleCount { get; private set; }
        public byte DedicatedAfkCount { get; private set; }
        internal int DedicatedAuthoritativeDay { get; private set; }
        private readonly WorldServerCalendarCut _sharedCalendar = new WorldServerCalendarCut();

        internal bool TryGetSharedGameHours(out double hours)
        {
            var client = Runtime.CoopBehaviour.Instance?.Dedicated;
            return _sharedCalendar.TryRead(client, client?.JoinTicket ?? 0L,
                client != null && client.IsConnected && client.HasPublishedWorldSession, out hours);
        }
        private bool _hasDedicatedWorldClock;
        internal bool HasDedicatedWorldClock => _hasDedicatedWorldClock;
        private float _worldClockStamp = float.NegativeInfinity;
        private bool _staleClockRateApplied;
        private float _appliedEngineTimeScale;
        internal float SecondsSinceWorldClock => Time.unscaledTime - _worldClockStamp;
        private float _recentSeaSleepCeiling = 1f;
        private float _recentSeaSleepCeilingUntil = float.NegativeInfinity;
        private const float SeaSleepCeilingDecaySeconds = 2f;
        private float ActiveSeaSleepCeiling => Time.unscaledTime <= _recentSeaSleepCeilingUntil ? _recentSeaSleepCeiling : 1f;
        /// <summary>Above 1 only while the crew sleeps at sea: how fast the bubble leader sails.</summary>
        internal float SeaSleepRate => SleepPhysicsPolicy.Scale(DedicatedWarpMode, DedicatedClockTimeScale,
            leader: true, ready: true, SecondsSinceWorldClock);
        /// <summary>Client: streamed hull velocities are per real second. Divide by this to get the body's own
        /// velocity. Uses the leader's reported <see cref="HostTimeScale"/> clamped to the active or recently
        /// decayed sea-sleep ceiling so in-flight 16x packets arriving after a server rate drop/handover hold
        /// still normalize accurately until the leader slows down.</summary>
        internal float LeaderPhysicsRate => SleepPhysicsPolicy.LeaderPhysicsRate(
            HostTimeScale, SeaSleepRate, ActiveSeaSleepCeiling, HasRecentHostState);
        internal float SecondsSinceHostState => Time.unscaledTime - _receivedStamp;
        // The slowest supported snapshot interval is two seconds. Allow one missed sample.
        internal bool HasRecentHostState => SecondsSinceHostState < 5f;

        /// <summary>Environment snapshot rate (Hz). Slow — env changes gradually.</summary>
        public float EnvHz = 4f;

        public EnvironmentSync(NetClock clock) => _clock = clock ?? throw new ArgumentNullException(nameof(clock));

        internal static void PatchSun(Harmony harmony)
        {
            var sunPaused = AccessTools.DeclaredMethod(typeof(Sun), "SunPaused", Type.EmptyTypes);
            if (sunPaused == null) throw new MissingMethodException(typeof(Sun).Name, "SunPaused");
            harmony.Patch(sunPaused, postfix: new HarmonyMethod(typeof(EnvironmentSync), nameof(HoldSun)));
        }

        private static void HoldSun(ref bool __result)
        {
            try
            {
                var coop = Runtime.CoopBehaviour.Instance;
                __result |= coop != null && coop.HostPause != null && coop.HostPause.Frozen;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[EnvironmentSync] Could not hold sun: " + e.Message); }
        }

        // Client: wind moved from the value at the last snapshot to the new one over one interval.
        private const float WindSnapDegrees = 90f;
        private bool _haveWindTarget;
        private float _windT = 1f;
        private Vector3 _windFrom, _windTo, _baseFrom, _baseTo;
        private Quaternion _rotFrom = Quaternion.identity, _rotTo = Quaternion.identity;

        private void SmoothWind(float dt)
        {
            if (!_haveWindTarget) return;
            float safeDt = AmbientSoundGuardMath.IsFinite(dt) && dt > 0f ? dt : 0f;
            _windT = Mathf.Min(1f, _windT + safeDt * Mathf.Max(1f, EnvHz));
            global::Wind.currentWind = Vector3.Lerp(_windFrom, _windTo, _windT);
            global::Wind.currentBaseWind = Vector3.Lerp(_baseFrom, _baseTo, _windT);
            global::Wind.windRotation = Quaternion.Slerp(_rotFrom, _rotTo, _windT);
        }

        // Host: capture and broadcast

        private static bool IsDedicatedSlave()
        {
            var coop = Runtime.CoopBehaviour.Instance;
            return coop?.IsDedicatedPlaying == true &&
                   (coop.Authority == null || !coop.Authority.HasBubbleAssignment || !coop.Authority.IsBubbleLeader);
        }

        private static bool IsDedicatedLeader()
        {
            var coop = Runtime.CoopBehaviour.Instance;
            return coop?.IsDedicatedPlaying == true &&
                   coop.Authority != null && coop.Authority.HasBubbleAssignment && coop.Authority.IsBubbleLeader;
        }

        // The follower usually stays at 1x physics, so no scale transition calls ApplySunRate.
        // Expire the calendar acceleration on both paths even while the world clock is silent.
        public void Tick(float dt, uint pauseRevision)
        {
            float engine = Time.timeScale;
            if (_hasDedicatedWorldClock && _drivenSun != null &&
                ((!_staleClockRateApplied && !(SecondsSinceWorldClock < SleepPhysicsPolicy.ClockTimeout)) ||
                 (engine > 0f && !float.IsInfinity(engine) && !engine.Equals(_appliedEngineTimeScale))))
                ApplySunRate();
            if (ReceivesEnvironment()) { _rateRealStamp = 0f; SmoothWind(dt); if (Crest != null) Crest.Tick(); return; }
            if (!IsDedicatedLeader()) return;

            if (_windDisabled)
            {
                var wind = global::Wind.instance;
                if (wind != null) wind.enabled = true;
                _windDisabled = false;
            }
            if (_wavesDisabled)
            {
                if (_waves != null) _waves.enabled = true;
                _wavesDisabled = false;
            }
            if (!_hasDedicatedWorldClock) RestoreLocalSun();
            Crest?.Remove();

            // ВАЖНО: интервал по НЕмасштабируемому времени, а не по dt.
            // CoopBehaviour передаёт сюда Time.deltaTime, а он на паузе хоста равен нулю — таймер
            // переставал накапливаться, снапшоты не уходили вовсе, и клиент никогда не узнавал
            // HostTimeScale = 0. Его волновые часы продолжали ехать на последнем известном
            // масштабе 1.0, вода шла при стоящем хосте, а на снятии паузы прилетал скачок фазы.
            // Именно этот снапшот и обязан ходить во время паузы: он её и объявляет.
            float interval = 1f / Mathf.Max(0.5f, EnvHz);
            if (Time.unscaledTime - _sendStamp < interval) return;
            _sendStamp = Time.unscaledTime;

            var msg = _outboundMsg;
            msg.Tick = _clock.ServerTick;
            msg.PauseRevision = pauseRevision;
            msg.Wind = global::Wind.currentWind;
            msg.BaseWind = global::Wind.currentBaseWind;
            msg.WindRot = global::Wind.windRotation;
            msg.Day = GameState.day;
            msg.HasSun = false;
            msg.InitialTimescale = 0f;
            msg.GlobalTime = 0f;
            msg.LocalTime = 0f;
            msg.Timescale = 0f;
            msg.MoonPhase = 0f;
            msg.HasWaves = false;
            msg.WavesRot = Quaternion.identity;
            msg.WavesInertia = 0f;
            msg.WavesMagnitude = 0f;

            var sun = Sun.sun;
            if (sun != null)
            {
                msg.HasSun = true;
                msg.InitialTimescale = sun.initialTimescale;
                if (FreeCamCompat.IsPhotoModeOpen && _hasNormalSunTime)
                {
                    // Photo Mode may scrub the host's sun; keep the crew's clock (and day) running at the last
                    // observed rate instead of freezing it until the host closes Photo Mode.
                    PhotoModeClock.Extrapolate(_lastNormalDay, _lastNormalGlobalTime, _lastNormalLocalTime, _sunRate,
                        Time.time - _lastNormalStamp, out int day, out float global, out float local);
                    msg.Day = day;
                    msg.GlobalTime = global;
                    msg.LocalTime = local;
                }
                else
                {
                    msg.GlobalTime = sun.globalTime;
                    msg.LocalTime = sun.localTime;
                    float now = Time.time;
                    if (_hasNormalSunTime && PhotoModeClock.SampleRate(_lastNormalGlobalTime, sun.globalTime, now - _lastNormalStamp, out float rate))
                        _sunRate = _sunRate <= 0f ? rate : Mathf.Lerp(_sunRate, rate, 0.3f);
                    _lastNormalDay = GameState.day;
                    _lastNormalGlobalTime = sun.globalTime;
                    _lastNormalLocalTime = sun.localTime;
                    _lastNormalStamp = now;
                    _hasNormalSunTime = true;
                }
                msg.Timescale = sun.timescale;
            }

            var moon = Moon.instance;
            if (moon != null) msg.MoonPhase = moon.currentPhase;

            var waves = FindWaves();
            if (waves != null)
            {
                msg.HasWaves = true;
                msg.WavesRot = waves.transform.rotation;
                msg.WavesInertia = waves.currentInertia;
                msg.WavesMagnitude = waves.currentMagnitude;
            }

            // WorldServer owns sleep warp. This pose sample reports only the local engine scale.
            var coopInst = Runtime.CoopBehaviour.Instance;
            bool hostPaused = coopInst != null && coopInst.HostPause != null && coopInst.HostPause.Frozen;
            // A sleeping leader below 10 FPS simulates less than it asks for; followers' water must not run ahead.
            // A new leader has not measured an interval yet and reports the rate it asks for.
            float real = _rateRealStamp > 0f ? Time.unscaledTime - _rateRealStamp : 0f, simulated = Time.time - _rateSimulatedStamp;
            _rateRealStamp = Time.unscaledTime;
            _rateSimulatedStamp = Time.time;
            msg.HostTimeScale = hostPaused ? 0f : SleepPhysics.Active
                ? SharedSleepTiming.EffectiveScale(Time.timeScale, simulated, real) : Time.timeScale;
            LastCapturedHostTimeScale = msg.HostTimeScale;

            if (Crest != null) Crest.Capture(msg);
            else msg.ResetCrestSample();

            var ded = coopInst != null ? coopInst.Dedicated : null;
            if (IsDedicatedLeader() && ded != null && ded.IsConnected)
                ded.Send(msg, LiteNetLib.DeliveryMethod.Unreliable);
        }

        private float _lastNormalGlobalTime, _lastNormalLocalTime, _lastNormalStamp, _sunRate;
        private float _rateRealStamp, _rateSimulatedStamp;
        private int _lastNormalDay;
        private bool _hasNormalSunTime;

        private WavesInertia FindWaves()
        {
            if (_waves == null) _waves = UnityEngine.Object.FindObjectOfType<WavesInertia>();
            return _waves;
        }

        // Client: apply

        private static bool InWorldServerScene => Runtime.CoopBehaviour.Instance?.HasDedicatedSceneOrTransition == true;
        private bool ReceivesEnvironment() => InWorldServerScene && IsDedicatedSlave();

        public void OnEnvState(EnvStateMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (!ReceivesEnvironment() || msg.PauseRevision < _pauseRevision ||
                msg.Tick <= _snapshotTick) return;
            _pauseRevision = msg.PauseRevision;
            _snapshotTick = msg.Tick;

            // Wind: take over from the local simulation so it stops fighting us.
            if (AmbientSoundGuardMath.IsEnvWindSnapshotValid(
                    msg.Wind.x, msg.Wind.y, msg.Wind.z,
                    msg.BaseWind.x, msg.BaseWind.y, msg.BaseWind.z,
                    msg.WindRot.x, msg.WindRot.y, msg.WindRot.z, msg.WindRot.w))
            {
                var wind = global::Wind.instance;
                if (wind != null && wind.enabled)
                {
                    wind.enabled = false;
                    _windDisabled = true;
                }
                // The snapshot is a target reached over one snapshot interval (SmoothWind): set at once,
                // the wind stepped four times a second, seen in the cloth, the flags and the sound.
                // The first snapshot and a large turn (a load, a storm front) are taken at once.
                Vector3 curWind = global::Wind.currentWind;
                Vector3 curBase = global::Wind.currentBaseWind;
                Quaternion curRot = global::Wind.windRotation;
                bool curWindOk = AmbientSoundGuardMath.IsFinite3(curWind.x, curWind.y, curWind.z);
                bool curBaseOk = AmbientSoundGuardMath.IsFinite3(curBase.x, curBase.y, curBase.z);
                bool curRotOk = AmbientSoundGuardMath.IsFiniteQuat(curRot.x, curRot.y, curRot.z, curRot.w);
                float angle = curWindOk ? Vector3.Angle(curWind, msg.Wind) : float.NaN;
                bool snap = AmbientSoundGuardMath.ShouldSnapWind(
                    _haveWindTarget, angle, WindSnapDegrees, curWindOk, curBaseOk, curRotOk);
                _windFrom = curWindOk ? curWind : msg.Wind; _windTo = msg.Wind;
                _baseFrom = curBaseOk ? curBase : msg.BaseWind; _baseTo = msg.BaseWind;
                _rotFrom = curRotOk ? curRot : msg.WindRot; _rotTo = msg.WindRot;
                _windT = snap ? 1f : 0f;
                _haveWindTarget = true;
                if (snap) SmoothWind(0f);
            }

            // Time / sun: re-anchor until the first WorldClockState; after it the server owns sun time and day.
            if (!_hasDedicatedWorldClock)
            {
                var sun = Sun.sun;
                if (msg.HasSun && sun != null)
                {
                    if (_drivenSun != sun)
                    {
                        RestoreLocalSun();
                        _drivenSun = sun;
                        _localInitialTimescale = sun.initialTimescale;
                    }
                    else if (!sun.initialTimescale.Equals(_appliedInitialTimescale))
                    {
                        // A local mod setting may change while this session is active.
                        _localInitialTimescale = sun.initialTimescale;
                    }
                    // Sun.Update derives timescale from initialTimescale on every frame, including sleep.
                    if (!float.IsNaN(msg.InitialTimescale) && !float.IsInfinity(msg.InitialTimescale) && msg.InitialTimescale >= 0f)
                        _appliedInitialTimescale = sun.initialTimescale = msg.InitialTimescale;
                    if (!FreeCamCompat.IsPhotoModeOpen)
                    {
                        sun.globalTime = msg.GlobalTime;
                        sun.localTime = msg.LocalTime;
                    }
                    sun.timescale = msg.Timescale;
                }
                GameState.day = msg.Day;
                VirtualCrewCompat.ObserveHostDay(GameState.day);
            }

            // Moon phase (harmless even if Moon.Update recomputes it from the synced time).
            var moon = Moon.instance;
            if (moon != null) moon.currentPhase = msg.MoonPhase;

            // Waves: same takeover as the wind — WavesInertia.Update drifts toward the local wind
            // and would fight the snapshots. Sea state must match or the host-authoritative boat
            // visibly sinks under (or floats above) the client's water.
            if (msg.HasWaves)
            {
                var waves = FindWaves();
                if (waves != null)
                {
                    if (waves.enabled)
                    {
                        waves.enabled = false;
                        _wavesDisabled = true;
                    }
                    waves.LoadInertia(msg.WavesRot, msg.WavesInertia, msg.WavesMagnitude);
                }
            }

            HostTimeScale = msg.HostTimeScale;
            HasHostState = true;
            _receivedStamp = Time.unscaledTime;
            if (Crest != null) Crest.ApplyRemote(msg);

        }

        internal void OnWorldClockState(WorldClockStateMsg msg)
        {
            if (msg == null || !SessionGateway.IsDedicatedActive)
                return;

            bool firstClock = !_hasDedicatedWorldClock;
            if (!firstClock && _lastWorldClockLogicMs >= 0L && msg.ServerLogicClockMs > 0L &&
                msg.ServerLogicClockMs < _lastWorldClockLogicMs)
            {
                return;
            }
            if (msg.ServerLogicClockMs > _lastWorldClockLogicMs)
                _lastWorldClockLogicMs = msg.ServerLogicClockMs;

            SleepWarpMode effectiveMode = msg.WarpActive && msg.TimeScale > 1.001f
                ? (msg.WarpMode != SleepWarpMode.None
                    ? msg.WarpMode
                    : (msg.TimeScale <= WorldClockRates.SeaSleep ? SleepWarpMode.SeaPhysics : SleepWarpMode.Timeskip))
                : SleepWarpMode.None;
            if (DedicatedWarpActive != msg.WarpActive || DedicatedWarpMode != effectiveMode ||
                (msg.WarpActive && Math.Abs(DedicatedClockTimeScale - msg.TimeScale) > 0.01f))
                Plugin.Logger.LogInfo("[SleepSync] server clock day=" + msg.GameDay + " hour=" + msg.GlobalTimeOfDay.ToString("F3") +
                    " mode=" + effectiveMode + " rate=" + msg.TimeScale + " sleeping=" + msg.SleepingCount + "/" + msg.EligibleCount);
            float prevDirectSea = SeaSleepRate;
            float prevActiveCeiling = ActiveSeaSleepCeiling;
            _hasDedicatedWorldClock = true;
            _worldClockStamp = Time.unscaledTime;
            DedicatedAuthoritativeDay = msg.GameDay;
            var calendarSource = Runtime.CoopBehaviour.Instance?.Dedicated;
            _sharedCalendar.Observe(calendarSource, calendarSource?.JoinTicket ?? 0L, msg.ServerLogicClockMs, msg.GameDay, msg.GlobalTimeOfDay);
            DedicatedWarpActive = msg.WarpActive;
            DedicatedWarpMode = effectiveMode;
            DedicatedClockTimeScale = msg.TimeScale;
            DedicatedSleepingCount = msg.SleepingCount;
            DedicatedEligibleCount = msg.EligibleCount;
            DedicatedAfkCount = msg.AfkCount;

            float nextSeaRate = SeaSleepRate;
            if (prevDirectSea > nextSeaRate && prevDirectSea > 1f)
            {
                // Server just dropped/ended sea sleep: hold the higher ceiling briefly (non-renewing)
                // so in-flight leader boat packets still normalize by the leader's reported scale.
                _recentSeaSleepCeiling = Mathf.Max(prevDirectSea, prevActiveCeiling);
                _recentSeaSleepCeilingUntil = Time.unscaledTime + SeaSleepCeilingDecaySeconds;
            }
            else if (nextSeaRate > 1f && nextSeaRate >= prevActiveCeiling)
            {
                _recentSeaSleepCeiling = nextSeaRate;
                _recentSeaSleepCeilingUntil = Time.unscaledTime + SeaSleepCeilingDecaySeconds;
            }

            bool skipDayRollback = !firstClock && msg.GameDay == GameState.day - 1 && msg.GlobalTimeOfDay > 23.5f;
            var sun = Sun.sun;
            if (sun != null)
            {
                if (_drivenSun != sun)
                {
                    RestoreLocalSun();
                    _drivenSun = sun;
                    _localInitialTimescale = _appliedInitialTimescale = sun.initialTimescale;
                }

                // Server drives warp multiplier via initialTimescale; keep vanilla timeskip flag off to prevent double 9x.
                global::Sleep.timeskipSleep = false;
                // Both normal play and sleep follow the authoritative vanilla-rate clock.
                // Keep the local rate only to restore it when leaving the session.
                ApplySunRate();

                if (!FreeCamCompat.IsPhotoModeOpen && !skipDayRollback)
                {
                    float diff = msg.GlobalTimeOfDay - sun.globalTime;
                    if (diff > 12f) diff -= 24f;
                    if (diff < -12f) diff += 24f;
                    if (firstClock || msg.WarpActive || msg.GameDay != GameState.day || Mathf.Abs(diff) > 0.02f)
                    {
                        float lonOffset = sun.localTime - sun.globalTime;
                        sun.globalTime = msg.GlobalTimeOfDay;
                        sun.localTime = Mathf.Repeat(msg.GlobalTimeOfDay + lonOffset, 24f);
                    }
                }
            }

            if (!skipDayRollback && msg.GameDay != GameState.day)
            {
                int prevDay = GameState.day;
                GameState.day = msg.GameDay;
                if (!firstClock && msg.GameDay > prevDay)
                {
                    try { if (DayLogs.instance != null) DayLogs.instance.NewDaySheets(); } catch { }
                    InvokeSunNewDayHandlers();
                }
            }
            VirtualCrewCompat.ObserveHostDay(skipDayRollback ? GameState.day : msg.GameDay);
        }

        private static void InvokeSunNewDayHandlers()
        {
            try
            {
                var del = SunOnNewDayField?.GetValue(null) as Delegate;
                if (del == null) return;
                foreach (var handler in del.GetInvocationList())
                {
                    try
                    {
                        if (handler is Action action)
                            action();
                        else
                            handler.DynamicInvoke();
                    }
                    catch (Exception ex)
                    {
                        Plugin.Logger?.LogWarning("[EnvironmentSync] Sun.OnNewDay handler failed: " + ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[EnvironmentSync] Sun.OnNewDay invoke failed: " + ex.Message);
            }
        }

        internal void OnPauseState(PauseStateMsg msg)
        {
            // A newer environment sample may arrive ahead of the reliable packet. Its measured
            // simulation rate takes precedence over the transition's instantaneous rate.
            if (msg.Revision < _pauseRevision || (msg.Revision == _pauseRevision && HasHostState)) return;
            _pauseRevision = msg.Revision;
            HostTimeScale = msg.HostTimeScale;
            HasHostState = true;
            _receivedStamp = Time.unscaledTime;
            Crest?.SetHostTimeScale(HostTimeScale);
        }

        /// <summary>Called whenever local <see cref="SleepPhysics.Scale"/> changes: resets the rate averaging
        /// window so the next EnvState reports the exact new nominal rate instead of blending across rungs,
        /// and forces an immediate EnvState broadcast.</summary>
        internal void FlushPhysicsScaleChange()
        {
            _rateRealStamp = 0f;
            _sendStamp = float.NegativeInfinity;
        }

        /// <summary>Drives the Sun at the server rate. Called on every clock message and whenever this client's
        /// physics rate changes, because the game multiplies the two.</summary>
        internal void ApplySunRate()
        {
            var sun = _drivenSun;
            if (sun == null || !_hasDedicatedWorldClock) return;
            if (!sun.initialTimescale.Equals(_appliedInitialTimescale)) _localInitialTimescale = sun.initialTimescale;
            _staleClockRateApplied = !(SecondsSinceWorldClock < SleepPhysicsPolicy.ClockTimeout);
            float clockRate = WorldClockRates.CalendarPlaybackRate(DedicatedClockTimeScale, SecondsSinceWorldClock, SleepPhysicsPolicy.ClockTimeout);
            _appliedEngineTimeScale = SleepPhysics.CalendarEngineScale;
            float rate = SleepPhysicsPolicy.SunRate(clockRate, _appliedEngineTimeScale);
            _appliedInitialTimescale = sun.initialTimescale = sun.timescale = rate;
        }

        private void RestoreLocalSun()
        {
            if (_drivenSun != null && _drivenSun.initialTimescale.Equals(_appliedInitialTimescale))
            {
                _drivenSun.initialTimescale = _localInitialTimescale;
                _drivenSun.timescale = _localInitialTimescale * (global::Sleep.timeskipSleep ? 9f : 1f);
            }
            _drivenSun = null;
        }

        public void Clear()
        {
            RestoreLocalSun();
            LastCapturedHostTimeScale = 1f;
            // Hand the wind back to the local simulation for single-player.
            if (_windDisabled)
            {
                var wind = global::Wind.instance;
                if (wind != null) wind.enabled = true;
                _windDisabled = false;
            }
            if (_wavesDisabled)
            {
                if (_waves != null) _waves.enabled = true;
                _wavesDisabled = false;
            }
            _waves = null;
            _sendStamp = float.NegativeInfinity;
            _rateRealStamp = 0f;
            _receivedStamp = float.NegativeInfinity;
            _pauseRevision = 0;
            _snapshotTick = long.MinValue;
            _haveWindTarget = false;
            _windT = 1f;
            _hasNormalSunTime = false;
            _sunRate = 0f;

            // Снимок хоста больше не действителен. Без сброса сессия, оборвавшаяся на паузе хоста,
            // оставила бы HostTimeScale = 0 навсегда: следующий клиент был бы заморожен
            // (HostPauseSync) ещё до первого снапшота, а SleepSync считал бы восстановление сил по
            // масштабу чужой, давно закрытой игры.
            HasHostState = false;
            HostTimeScale = 1f;
            _hasDedicatedWorldClock = false;
            _worldClockStamp = float.NegativeInfinity;
            _staleClockRateApplied = false;
            _appliedEngineTimeScale = 0f;
            _lastWorldClockLogicMs = -1L;
            DedicatedAuthoritativeDay = 0;
            _sharedCalendar.Clear();
            _appliedInitialTimescale = 0f;
            DedicatedWarpActive = false;
            DedicatedWarpMode = SleepWarpMode.None;
            DedicatedClockTimeScale = 1f;
            _recentSeaSleepCeiling = 1f;
            _recentSeaSleepCeilingUntil = float.NegativeInfinity;
            DedicatedSleepingCount = 0;
            DedicatedEligibleCount = 0;
            DedicatedAfkCount = 0;

        }
    }

}
