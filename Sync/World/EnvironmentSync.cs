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
        private readonly CoopNet _legacyTransport;
        private float _sendStamp = float.NegativeInfinity;
        private float _receivedStamp = float.NegativeInfinity;
        private uint _pauseRevision;
        private long _snapshotTick = long.MinValue;
        internal void OnDedicatedProducerChanged() => _snapshotTick = long.MinValue;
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
        /// <summary>Пришёл ли хоть один снапшот среды — до него <see cref="HostTimeScale"/> вымышлен.</summary>
        public bool HasHostState { get; private set; }
        public bool DedicatedWarpActive { get; private set; }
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
        private ClassicCalendarPolicy _classicCalendar;
        internal float SecondsSinceHostState => Time.unscaledTime - _receivedStamp;
        // The slowest supported snapshot interval is two seconds. Allow one missed sample.
        internal bool HasRecentHostState => SecondsSinceHostState < 5f;

        /// <summary>Environment snapshot rate (Hz). Slow — env changes gradually.</summary>
        public float EnvHz = 4f;

        public EnvironmentSync(NetClock clock, CoopNet legacyTransport = null)
        {
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _legacyTransport = legacyTransport;
        }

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
            _windT = Mathf.Min(1f, _windT + dt * Mathf.Max(1f, EnvHz));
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

        public void Tick(float dt, uint pauseRevision)
        {
            if (ReceivesEnvironment()) { SmoothWind(dt); if (Crest != null) Crest.Tick(); return; }
            bool dedicatedLeader = IsDedicatedLeader();
            var classic = dedicatedLeader ? null : ClassicTransport;
            if (!dedicatedLeader && (classic?.Role != Role.Host || classic.State != LinkState.Connected)) return;

            if (dedicatedLeader)
            {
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
            }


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
            msg.HostTimeScale = dedicatedLeader && hostPaused ? 0f : Time.timeScale;

            if (Crest != null) Crest.Capture(msg);
            else msg.ResetCrestSample();

            var ded = coopInst != null ? coopInst.Dedicated : null;
            if (dedicatedLeader)
            {
                if (IsDedicatedLeader() && ded != null && ded.IsConnected)
                    ded.Send(msg, LiteNetLib.DeliveryMethod.Unreliable);
            }
            else if (ReferenceEquals(classic, ClassicTransport))
                classic.Broadcast(msg, LiteNetLib.DeliveryMethod.Unreliable);
        }

        private float _lastNormalGlobalTime, _lastNormalLocalTime, _lastNormalStamp, _sunRate;
        private int _lastNormalDay;
        private bool _hasNormalSunTime;

        private WavesInertia FindWaves()
        {
            if (_waves == null) _waves = UnityEngine.Object.FindObjectOfType<WavesInertia>();
            return _waves;
        }

        // Client: apply

        private static bool InWorldServerScene => Runtime.CoopBehaviour.Instance?.HasDedicatedSceneOrTransition == true;
        private CoopNet ClassicTransport => InWorldServerScene ? null : _legacyTransport;

        // A loading or retained WorldServer copy must not inherit a Classic transport role.
        private bool ReceivesEnvironment() => InWorldServerScene
            ? IsDedicatedSlave() : ClassicTransport?.Role == Role.Client;

        public void OnEnvState(EnvStateMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (!ReceivesEnvironment() || msg.PauseRevision < _pauseRevision ||
                msg.Tick <= _snapshotTick) return;
            _pauseRevision = msg.PauseRevision;
            _snapshotTick = msg.Tick;

            // Wind: take over from the local simulation so it stops fighting us.
            var wind = global::Wind.instance;
            if (wind != null && wind.enabled)
            {
                wind.enabled = false;
                _windDisabled = true;
            }
            // The snapshot is a target reached over one snapshot interval (SmoothWind): set at once,
            // the wind stepped four times a second, seen in the cloth, the flags and the sound.
            // The first snapshot and a large turn (a load, a storm front) are taken at once.
            bool snap = !_haveWindTarget ||
                        Vector3.Angle(global::Wind.currentWind, msg.Wind) > WindSnapDegrees;
            _windFrom = global::Wind.currentWind; _windTo = msg.Wind;
            _baseFrom = global::Wind.currentBaseWind; _baseTo = msg.BaseWind;
            _rotFrom = global::Wind.windRotation; _rotTo = msg.WindRot;
            _windT = snap ? 1f : 0f;
            _haveWindTarget = true;
            if (snap) SmoothWind(0f);

            // Time / sun: re-anchor; on Dedicated the global server WorldClockState owns sun time and day.
            bool dedicated = SessionGateway.IsDedicatedActive;
            if (!(dedicated && _hasDedicatedWorldClock))
            {
                var sun = Sun.sun;
                bool hasSun = msg.HasSun && sun != null;
                bool photoMode = FreeCamCompat.IsPhotoModeOpen;
                bool newClassicDay = false;
                bool applyCalendar = dedicated || _classicCalendar.TryApply(GameState.day, msg.Day,
                    hasSun && !photoMode && GameState.playing && !GameState.currentlyLoading, out newClassicDay);
                if (hasSun)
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
                    if (applyCalendar && !photoMode)
                    {
                        sun.globalTime = msg.GlobalTime;
                        sun.localTime = msg.LocalTime;
                    }
                    sun.timescale = msg.Timescale;
                }
                if (applyCalendar)
                {
                    GameState.day = msg.Day;
                    if (newClassicDay)
                    {
                        try { if (DayLogs.instance != null) DayLogs.instance.NewDaySheets(); } catch { }
                        InvokeSunNewDayHandlers();
                    }
                }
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

            if (DedicatedWarpActive != msg.WarpActive || (msg.WarpActive && DedicatedClockTimeScale != msg.TimeScale))
                Plugin.Logger.LogInfo("[SleepSync] server clock day=" + msg.GameDay + " hour=" + msg.GlobalTimeOfDay.ToString("F3") +
                    " rate=" + msg.TimeScale + " sleeping=" + msg.SleepingCount + "/" + msg.EligibleCount);
            _hasDedicatedWorldClock = true;
            DedicatedAuthoritativeDay = msg.GameDay;
            var calendarSource = Runtime.CoopBehaviour.Instance?.Dedicated;
            _sharedCalendar.Observe(calendarSource, calendarSource?.JoinTicket ?? 0L, msg.ServerLogicClockMs, msg.GameDay, msg.GlobalTimeOfDay);
            DedicatedWarpActive = msg.WarpActive;
            DedicatedClockTimeScale = msg.TimeScale;
            DedicatedSleepingCount = msg.SleepingCount;
            DedicatedEligibleCount = msg.EligibleCount;
            DedicatedAfkCount = msg.AfkCount;

            bool skipDayRollback = !firstClock && msg.GameDay == GameState.day - 1 && msg.GlobalTimeOfDay > 23.5f;
            var sun = Sun.sun;
            if (sun != null)
            {
                if (_drivenSun != sun)
                {
                    RestoreLocalSun();
                    _drivenSun = sun;
                    _localInitialTimescale = sun.initialTimescale;
                }
                else if (!sun.initialTimescale.Equals(_appliedInitialTimescale))
                {
                    _localInitialTimescale = sun.initialTimescale;
                }

                // Server drives warp multiplier via initialTimescale; keep vanilla timeskip flag off to prevent double 9x.
                global::Sleep.timeskipSleep = false;
                // Both normal play and sleep follow the authoritative vanilla-rate clock.
                // Keep the local rate only to restore it when leaving the session.
                float scaledInitial = msg.TimeScale / WorldClockStateMsg.SecondsPerGameHour;
                _appliedInitialTimescale = sun.initialTimescale = scaledInitial;
                sun.timescale = scaledInitial;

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
            _classicCalendar.Clear();
            _lastWorldClockLogicMs = -1L;
            DedicatedAuthoritativeDay = 0;
            _sharedCalendar.Clear();
            _appliedInitialTimescale = 0f;
            DedicatedWarpActive = false;
            DedicatedClockTimeScale = 1f;
            DedicatedSleepingCount = 0;
            DedicatedEligibleCount = 0;
            DedicatedAfkCount = 0;

        }
    }

}
