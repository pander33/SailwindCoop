using System;
using System.Reflection;
using SailwindCoop.Net;
using Crest;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Приводит воду клиента к воде хоста.
    ///
    /// Факт, стоивший нескольких неверных заходов: **воду в Sailwind рисует Crest, а не класс
    /// <c>Ocean</c> из Assembly-CSharp**. `Ocean` в сборке есть, но в сцене не инстанцируется —
    /// `Ocean.Singleton` в игре равен null, поэтому прежние патчи `OceanPatches` (фаза, спектр,
    /// амплитуда) не выполнялись ни разу и удалены. Плавучесть и поверхность идут через
    /// <c>OceanHeight.GetHeight</c> -> <c>SampleHeightHelper</c> -> Crest.
    ///
    /// Расходятся ровно две вещи, и обе чинятся здесь.
    ///
    /// **1. Время.** Высота у Гершнера — <c>sin(k·x + _phases[i] + w_i·CurrentTime)</c>, а
    /// <c>OceanRenderer.CurrentTime</c> по умолчанию просто <c>Time.time</c>, у хоста и клиента ничем
    /// не связанный. Crest предусмотрел этот случай: поле <c>OceanRenderer._timeProvider</c> с
    /// подсказкой «can be used to ... provide server time». Кладём туда <c>TimeProviderCustom</c> —
    /// **штатный компонент самого Crest**, не свой.
    ///
    /// Часы клиента при этом **интегрируются локально**, а не приравниваются присланному значению:
    ///
    ///     step = Time.deltaTime * hostTimeScale
    ///     slew = clamp(err, -0.1*step, +0.1*step)
    ///     _time += step + slew;  err -= slew
    ///
    /// Это важно по двум причинам. Во-первых, <c>step + slew ≥ 0.9*step</c>, то есть время
    /// **монотонно по построению** — а <c>ShapeGerstnerBatched.UpdateData</c> начинается с
    /// <c>if (_lastUpdateTime >= CurrentTime) return;</c>, и шаг назад заморозил бы пересчёт формы
    /// волны, оставив фазу ехать. Во-вторых, ошибка гасится не быстрее 10 % за кадр, поэтому джиттер
    /// канала и подстройка сетевых часов не попадают в поверхность. Прыжок разрешён только при
    /// расхождении больше <see cref="SnapSec"/> — это уже не джиттер, а другой мир.
    ///
    /// **2. Форма волны.** Веса и направление задаёт <c>OceanUpdaterCrest</c>, и это свободно бегущий
    /// автомат: <c>currentMult += lerpRateInertial * Time.deltaTime</c>, на переполнении меняются
    /// местами <c>wavesUp</c>/<c>wavesDown</c> и переписывается <c>_windDirectionAngle</c>. Цикл
    /// стартует с загрузки сцены, клиент грузится позже — у одного набор волн растёт, у другого тот же
    /// набор затухает: волны идут с разных сторон и разной высоты.
    ///
    /// Синхронизируем **входы цикла** (<c>currentMult</c>, <c>wavesUp</c>, <c>targetInertiaAngle</c>),
    /// а апдейтер клиента **оставляем работать** — он пересчитает веса сам. Так спектр продолжает
    /// отвечать на погоду, и поверхность не дёргается ступеньками, как при записи готовых весов
    /// 4 раза в секунду. (Предыдущая здешняя попытка глушила апдейтер и писала выходы — она давала
    /// пульсацию и в игре была хуже.)
    /// </summary>
    public sealed partial class CrestWaterSync
    {
        /// <summary>Расхождение, после которого часы не подтягиваются, а прыгают (с).</summary>
        private const float SnapSec = 3f;

        /// <summary>Доля шага, которую разрешено отдать под догонку за кадр.</summary>
        private const float SlewFraction = 0.1f;

        private static readonly FieldInfo TimeProviderField =
            typeof(OceanRenderer).GetField("_timeProvider", BindingFlags.NonPublic | BindingFlags.Instance);

        private static readonly FieldInfo CurrentMultField =
            typeof(OceanUpdaterCrest).GetField("currentMult", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly HarmonyLib.AccessTools.FieldRef<OceanUpdaterCrest, float> CurrentMultRef =
            InitFieldRef<OceanUpdaterCrest, float>("currentMult");

        private static HarmonyLib.AccessTools.FieldRef<T, TField> InitFieldRef<T, TField>(string name)
        {
            try { return HarmonyLib.AccessTools.FieldRefAccess<T, TField>(name); }
            catch { return null; }
        }
        private static readonly FieldInfo WavesUpField =
            typeof(OceanUpdaterCrest).GetField("wavesUp", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly HarmonyLib.AccessTools.FieldRef<OceanUpdaterCrest, int> WavesUpRef =
            InitFieldRef<OceanUpdaterCrest, int>("wavesUp");
        private static readonly FieldInfo WavesDownField =
            typeof(OceanUpdaterCrest).GetField("wavesDown", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly HarmonyLib.AccessTools.FieldRef<OceanUpdaterCrest, int> WavesDownRef =
            InitFieldRef<OceanUpdaterCrest, int>("wavesDown");
        private static readonly FieldInfo TargetInertiaAngleField =
            typeof(OceanUpdaterCrest).GetField("targetInertiaAngle", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly HarmonyLib.AccessTools.FieldRef<OceanUpdaterCrest, float> TargetInertiaAngleRef =
            InitFieldRef<OceanUpdaterCrest, float>("targetInertiaAngle");
        private static readonly FieldInfo WindWavesField =
            typeof(OceanUpdaterCrest).GetField("windWaves", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly HarmonyLib.AccessTools.FieldRef<OceanUpdaterCrest, ShapeGerstnerBatched> WindWavesRef =
            InitFieldRef<OceanUpdaterCrest, ShapeGerstnerBatched>("windWaves");
        private static readonly FieldInfo InertiaWavesField =
            typeof(OceanUpdaterCrest).GetField("inertiaWaves", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly HarmonyLib.AccessTools.FieldRef<OceanUpdaterCrest, ShapeGerstnerBatched[]> InertiaWavesRef =
            InitFieldRef<OceanUpdaterCrest, ShapeGerstnerBatched[]>("inertiaWaves");
        private static readonly FieldInfo TimerField =
            typeof(OceanUpdaterCrest).GetField("timer", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly HarmonyLib.AccessTools.FieldRef<OceanUpdaterCrest, float> TimerRef =
            InitFieldRef<OceanUpdaterCrest, float>("timer");

        private static float GetCurrentMult(OceanUpdaterCrest u) => CurrentMultRef != null ? CurrentMultRef(u) : (float)CurrentMultField.GetValue(u);
        private static void SetCurrentMult(OceanUpdaterCrest u, float v) { if (CurrentMultRef != null) CurrentMultRef(u) = v; else CurrentMultField.SetValue(u, v); }
        private static int GetWavesUp(OceanUpdaterCrest u) => WavesUpRef != null ? WavesUpRef(u) : (int)WavesUpField.GetValue(u);
        private static void SetWavesUp(OceanUpdaterCrest u, int v) { if (WavesUpRef != null) WavesUpRef(u) = v; else WavesUpField.SetValue(u, v); }
        private static void SetWavesDown(OceanUpdaterCrest u, int v) { if (WavesDownRef != null) WavesDownRef(u) = v; else WavesDownField.SetValue(u, v); }
        private static float GetTargetInertiaAngle(OceanUpdaterCrest u) => TargetInertiaAngleRef != null ? TargetInertiaAngleRef(u) : (float)TargetInertiaAngleField.GetValue(u);
        private static void SetTargetInertiaAngle(OceanUpdaterCrest u, float v) { if (TargetInertiaAngleRef != null) TargetInertiaAngleRef(u) = v; else TargetInertiaAngleField.SetValue(u, v); }
        private static ShapeGerstnerBatched GetWindWaves(OceanUpdaterCrest u) => WindWavesRef != null ? WindWavesRef(u) : (ShapeGerstnerBatched)WindWavesField.GetValue(u);
        private static ShapeGerstnerBatched[] GetInertiaWaves(OceanUpdaterCrest u) => InertiaWavesRef != null ? InertiaWavesRef(u) : (ShapeGerstnerBatched[])InertiaWavesField.GetValue(u);
        private static void ResetUpdaterTimer(OceanUpdaterCrest u) { if (TimerRef != null) TimerRef(u) = 0f; else if (TimerField != null) TimerField.SetValue(u, 0f); }

        // часы
        private TimeProviderCustom _provider;
        private OceanRenderer _patched;       // куда поставили провайдер (снимать надо там же)
        private TimeProviderBase _previous;   // что там было до нас
        private bool _installed;
        private bool _failed;
        private float _slewError;
        private float _hostTimeScale = 1f;
        private bool _haveHostTime;
        private OceanRenderer _phaseProjectionOcean;
        private CrestPhaseProjectionFence _phaseProjection;
        private float _rawHostTarget, _rawHostReceived;

        // форма волны
        private OceanUpdaterCrest _updater;
        private bool _wavesFailed;
        private bool _directionSeeded;
        private bool _autonomousTime;
        private int _lastPrewarmSlewFrame = -1;
        private int _lastClockAdvanceFrame = -1;
        private float[] _windInitPhases;
        private Vector3 _windInitOriginOffset;
        private OceanRenderer _windInitOcean;

        /// <summary>Нужен только ради <c>Clock.ServerTick</c> — см. поправку на возраст снапшота.</summary>
        private readonly NetClock _clock;
        private readonly Func<Net.INetMessage> _buildLegacyWaveBase;
        private readonly Action<Exception> _reportWavePhaseError;

        public CrestWaterSync(NetClock clock)
        {
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _buildLegacyWaveBase = TryBuildLegacyWaveBase;
            _reportWavePhaseError = ReportWavePhaseError;
        }

        private Runtime.CoopLog.Repeat _installReport;
        private Runtime.CoopLog.Repeat _removeReport;
        private Runtime.CoopLog.Repeat _wavesReport;

        /// <summary>Диагностика: ведёт ли Crest время хоста прямо сейчас.</summary>
        public bool Installed => _installed;

        /// <summary>Диагностика: остаток расхождения часов с хостом (с).</summary>
        public float SlewError => _slewError;

        // Часы

        /// <summary>
        /// Клиент, раз в кадр. Провайдер живёт, только пока есть чему следовать: вне сессии Crest
        /// должен вернуться к собственному <c>Time.time</c>, иначе вода замрёт в одиночной игре.
        /// </summary>
        public void Tick()
        {
            try
            {
                if (UseUnifiedReplay)
                {
                    if (_installed) Remove(forceRestore: true);
                    TickFollowerReplay();
                    return;
                }
                if (_failed) { TickLegacyWaveReacquisition(OceanRenderer.Instance); return; }
                if (!_haveHostTime) { Remove(); return; }

                var ocean = OceanRenderer.Instance;
                if (ocean == null) { Remove(); return; }

                // Сцена могла перезагрузиться — тогда это ДРУГОЙ OceanRenderer, и снимать провайдер
                // надо со старого (он уже мёртв), а ставить на новый.
                if (_installed && _patched != ocean) Remove(forceRestore: true);
                if (!_installed) Install(ocean);
                if (_installed)
                {
                    _autonomousTime = false;
                    AdvanceClock();
                }
                TickLegacyWaveReacquisition(ocean);
            }
            catch (Exception e)
            {
                _failed = true;
                Plugin.Logger.ReportError("[CrestWaterSync] Could not drive Crest time",
                                          e.Message, ref _installReport);
            }
        }

        private void Install(OceanRenderer ocean)
        {
            if (TimeProviderField == null)
            {
                _failed = true;
                Plugin.Logger.LogWarning("[CrestWaterSync] OceanRenderer._timeProvider not found - " +
                                         "client water keeps its own time and the boat will ride the " +
                                         "wrong wave");
                Runtime.CoopBehaviour.Notice("This build of the game hides Crest's time provider - the " +
                                             "client's waves cannot be matched to the host's.");
                return;
            }

            // Компонент вешаем на сам объект океана: он живёт и умирает вместе со сценой, отдельный
            // DontDestroyOnLoad-объект пришлось бы вычищать руками при каждой перезагрузке мира.
            if (_provider == null || _provider.gameObject != ocean.gameObject)
                _provider = ocean.gameObject.AddComponent<TimeProviderCustom>();

            // Стартуем с текущего времени океана, а не с нуля: иначе первый же кадр даст скачок фазы
            // на десятки секунд.
            if (!TryObserveNativeTime(ocean, out float localTime)) return;
            _provider._time = localTime;
            _provider._deltaTime = Time.deltaTime;
            _slewError = 0f;

            _previous = (TimeProviderBase)TimeProviderField.GetValue(ocean);
            TimeProviderField.SetValue(ocean, _provider);
            _patched = ocean;
            _installed = true;
            Plugin.Logger.LogInfo("[CrestWaterSync] Local time provider installed" +
                                  (_previous != null ? " (replaced " + _previous.GetType().Name + ")" : ""));
        }

        /// <summary>
        /// Один шаг часов воды. Монотонность — не украшение: см. <c>UpdateData</c> в комментарии
        /// класса. Шаг масштабируется хостовым <c>timeScale</c>, поэтому остановка мира
        /// останавливает воду и у гостя.
        /// </summary>
        private bool OwnsTimeProvider(OceanRenderer ocean) => _installed && _provider != null &&
            ocean != null && _patched == ocean && ReferenceEquals(ocean.TimeProvider, _provider);

        private float RemoteClockStep()
        {
            float step = Time.deltaTime * _hostTimeScale;
            return Finite(step) && step > 0f ? step : 0f;
        }

        private float RemoteClockSlew(float step) => Finite(_slewError)
            ? Mathf.Clamp(_slewError, -SlewFraction * step, SlewFraction * step)
            : 0f;

        private void AdvanceClock()
        {
            if (!OwnsTimeProvider(OceanRenderer.Instance) || _lastClockAdvanceFrame == Time.frameCount) return;
            _lastClockAdvanceFrame = Time.frameCount;
            float step = RemoteClockStep();
            if (!Finite(_slewError)) _slewError = 0f;
            float slew = RemoteClockSlew(step);
            _lastStep = step + slew;
            _lastSlew = slew;
            _provider._time += step + slew;
            _slewError -= slew;
            _provider._deltaTime = step;
        }

        private void AdvanceAutonomousClock()
        {
            if (!OwnsTimeProvider(OceanRenderer.Instance) || _lastClockAdvanceFrame == Time.frameCount) return;
            _lastClockAdvanceFrame = Time.frameCount;
            float step = Mathf.Max(0f, Time.deltaTime);
            _provider._time += step;
            _provider._deltaTime = step;
        }

        private bool TryObserveNativeTime(OceanRenderer ocean, out float time)
        {
            time = 0f;
            if (ocean.TimeProvider == null) return false;
            time = ocean.CurrentTime;
            if (_phaseProjectionOcean != ocean)
            {
                _phaseProjectionOcean = ocean;
                _phaseProjection.Clear(keepPrimary: true);
            }
            return _phaseProjection.ObserveNativeTime(time);
        }

        internal bool TryGetPrewarmEvaluationTime(out float time)
        {
            var ocean = OceanRenderer.Instance;
            time = 0f;
            if (ocean == null) return false;
            if (UseUnifiedReplay)
            {
                time = ResolveWaveEvaluationTime(ocean);
                return Finite(time) && time >= 0f;
            }
            if (!TryObserveNativeTime(ocean, out time)) return false;
            // Preview the time Crest will evaluate this frame, but do not
            // consume its update until every wave set has passed validation.
            if (OwnsTimeProvider(ocean) && _lastClockAdvanceFrame != Time.frameCount)
            {
                if (_haveHostTime)
                {
                    float step = RemoteClockStep();
                    time += step + RemoteClockSlew(step);
                }
                else if (_autonomousTime) time += Mathf.Max(0f, Time.deltaTime);
            }
            return Finite(time);
        }

        internal void CommitPrewarmEvaluationTime()
        {
            if (_haveHostTime) AdvanceClock();
            else if (_autonomousTime) AdvanceAutonomousClock();
        }

        internal void RecordPhaseTimeProjection(double timeOffset, CrestPrewarmVisualMsg sample)
        {
            // The compensation only interprets clock samples from the same
            // producer and epoch. Its phase continuity survives BubbleAssign.
            _phaseProjection.Record(Time.unscaledTime, timeOffset,
                sample.SourceBubble, sample.SourceEpoch, sample.SourceLeader);
        }

        internal void OnPrimaryWaveSource(uint bubble, uint epoch, uint leader)
        {
            if (!_phaseProjection.SetPrimary(bubble, epoch, leader)) return;
            OriginCatchUp.ForgetHostOffset();
            ResetRemoteAtmosphere();
        }

        private void TickLegacyWaveReacquisition(OceanRenderer ocean)
        {
            if (ocean == null || _phaseProjectionOcean != ocean || !_phaseProjection.HasProjection ||
                !_haveHostTime || !GameState.playing || GameState.currentlyLoading ||
                GameState.waitingForShift || CoordSpace.ShiftingThisFrame ||
                !(Time.deltaTime > 0f) || !TryObserveNativeTime(ocean, out float localTime)) return;

            var fom = FloatingOriginManager.instance;
            if (fom == null) return;
            float now = Time.unscaledTime;
            float age = now - _rawHostReceived;
            double error = age >= 0f && age <= 1f
                ? (double)_rawHostTarget + age * _hostTimeScale - localTime : double.PositiveInfinity;
            if (!_phaseProjection.TryGetLegacyTarget(now, error, out float[][] targets, out float ox, out float oz))
                return;
            var sets = TryGetWaveSets();
            if (sets == null) return;
            float dx = ox - fom.outCurrentOffset.x, dz = oz - fom.outCurrentOffset.z;
            bool applied = false, settled = true;
            for (int i = 0; i < sets.Length && i < targets.Length; i++)
            {
                var set = sets[i];
                if (set == null || !CrestPhaseMath.SlewLegacySet(set._phases, targets[i], set._wavelengths,
                        set._angleDegs, set._windDirectionAngle, dx, dz, Time.deltaTime, out bool setSettled)) continue;
                applied = true;
                settled &= setSettled;
            }
            if (applied) PhasesApplied = true;
            if (applied && settled) _phaseProjection.FinishLegacyTarget();
        }

        internal static bool TryFillTemporalFrequencies(ShapeGerstnerBatched set, float gravity,
            double timeOffset, ref float[] frequencies, out int component)
        {
            component = -1;
            int count = set?._phases?.Length ?? 0;
            var spectrum = set != null ? set._spectrum : null;
            if (count == 0 || spectrum == null || set._componentsPerOctave < 1 ||
                set._wavelengths == null || set._wavelengths.Length < count ||
                set._angleDegs == null || set._angleDegs.Length < count ||
                spectrum._gravityScales == null || spectrum._gravityScales.Length <= (count - 1) / set._componentsPerOctave)
                return false;
            if (frequencies == null || frequencies.Length < count) frequencies = new float[count];
            for (int j = 0; j < count; j++)
            {
                component = j;
                if (!Finite(set._angleDegs[j]) || !Finite(set._windDirectionAngle) ||
                    !CrestPhaseMath.TrySharedTimeFrequency(set._wavelengths[j], gravity, spectrum._gravityScale,
                        spectrum._gravityScales[j / set._componentsPerOctave], timeOffset, out frequencies[j]))
                    return false;
            }
            return true;
        }

        internal void SlewPrewarmTime(float targetTime, float dt)
        {
            // Under unified replay, OceanRenderer.CurrentTime stays strictly on the native
            // monotonic clock so Remove() can never step CurrentTime backward and freeze Crest.
            if (UseUnifiedReplay) return;
            if (_failed || float.IsNaN(targetTime) || float.IsInfinity(targetTime)) return;
            var ocean = OceanRenderer.Instance;
            if (ocean == null || !TryObserveNativeTime(ocean, out _)) return;

            if (_installed && _patched != ocean)
                Remove(forceRestore: true);
            if (!_installed)
                Install(ocean);
            if (!OwnsTimeProvider(ocean)) return;

            _autonomousTime = true;
            _lastPrewarmSlewFrame = Time.frameCount;
            if (_lastClockAdvanceFrame == Time.frameCount) return;
            _lastClockAdvanceFrame = Time.frameCount;

            float step = Finite(dt) ? Mathf.Max(0f, dt) : 0f;
            if (!Finite(_provider._time)) _provider._time = targetTime;
            float err = targetTime - _provider._time;
            float slew = Mathf.Clamp(err, -SlewFraction * step, 0.5f * step);
            _provider._time += step + slew;
            _slewError = err - slew;
            _provider._deltaTime = step;
        }

        private void ResetRemoteAtmosphere()
        {
            _directionSeeded = false;
            _haveHostTime = false;
            _hostTimeScale = 1f;
            _slewError = 0f;
            _haveHostInputs = false;
            _hostDistanceToLand = 0f;
            _hostEyesClosed = false;
        }

        /// <summary>Вернуть Crest его собственное время. Безопасно вызывать повторно.</summary>
        public void Remove() => Remove(forceRestore: false);

        public void Remove(bool forceRestore)
        {
            ResetRemoteAtmosphere();
            if (!_installed) return;

            // If OceanRenderer.CurrentTime (driven by _provider) is ahead of Time.time, popping back
            // to TimeProviderDefault would jump CurrentTime backwards and freeze ShapeGerstnerBatched.
            bool prewarmSlewingThisFrame = Time.frameCount == _lastPrewarmSlewFrame &&
                Runtime.CoopBehaviour.Instance?.Dedicated?.WaveSlewer?.IsActive == true;
            bool keepMonotonicProvider = !forceRestore &&
                _provider != null &&
                _patched != null &&
                _patched == OceanRenderer.Instance &&
                GameState.playing &&
                !GameState.currentlyLoading &&
                Runtime.CoopBehaviour.Instance?.PlayingCoop == true &&
                OwnsTimeProvider(_patched) &&
                (_provider.CurrentTime > Time.time || prewarmSlewingThisFrame ||
                    (_phaseProjectionOcean == _patched && _phaseProjection.HasProjection));
            if (keepMonotonicProvider)
            {
                _autonomousTime = true;
                AdvanceAutonomousClock();
                return;
            }

            _autonomousTime = false;
            _installed = false;
            _lastPrewarmSlewFrame = -1;
            try
            {
                // _patched мог быть уничтожен вместе со сценой — тогда восстанавливать нечего.
                if (_patched != null && TimeProviderField != null &&
                    ReferenceEquals(TimeProviderField.GetValue(_patched), _provider))
                    TimeProviderField.SetValue(_patched, _previous);
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[CrestWaterSync] Could not restore Crest's own time provider",
                                          e.Message, ref _removeReport);
            }
            _patched = null;
            _previous = null;
            _slewError = 0f;
        }

        // Форма волны

        private OceanUpdaterCrest Updater()
        {
            if (_wavesFailed) return null;
            if (CurrentMultField == null || WavesUpField == null || WavesDownField == null ||
                TargetInertiaAngleField == null || WindWavesField == null || InertiaWavesField == null)
            {
                _wavesFailed = true;
                Plugin.Logger.LogWarning("[CrestWaterSync] OceanUpdaterCrest fields not found - " +
                                         "wave size and direction stay per-machine");
                return null;
            }
            if (_updater == null)
            {
                _updater = UnityEngine.Object.FindObjectOfType<OceanUpdaterCrest>();
                _directionSeeded = false;   // новый апдейтер — направление ещё не задавали
            }
            return _updater;
        }

        /// <summary>Хост: снять время океана и состояние волнового цикла в снапшот.</summary>
        public void Capture(Net.EnvStateMsg msg)
        {
            if (UseUnifiedReplay)
            {
                try { CaptureReplayEnv(msg); }
                catch (Exception e)
                {
                    msg.ResetCrestSample();
                    Plugin.Logger.ReportError("[CrestWaterSync] Could not capture Crest state",
                                              e.Message, ref _wavesReport);
                }
                return;
            }
            msg.ResetCrestSample();
            try
            {
                // Fallback when CrestWaveClockPatches IL audit did not install:
                // still populate route/base/3-set metadata so WorldServer never drops EnvState.
                CaptureReplayEnv(msg);
            }
            catch (Exception e)
            {
                msg.ResetCrestSample();
                Plugin.Logger.ReportError("[CrestWaterSync] Could not capture Crest state",
                                          e.Message, ref _wavesReport);
            }
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        internal void SetHostTimeScale(float scale)
        {
            if (Finite(scale) && scale >= 0f) _hostTimeScale = scale;
        }

        /// <summary>Клиент: принять снапшот.</summary>
        public void ApplyRemote(Net.EnvStateMsg msg)
        {
            if (UseUnifiedReplay)
            {
                ReceiveEnvWaveParams(msg);
                return;
            }
            if (msg == null || !Finite(msg.HostTimeScale) || msg.HostTimeScale < 0f) return;

            if (!msg.HasCrest) { _hostTimeScale = msg.HostTimeScale; return; }
            if (!msg.CrestInputsFinite()) return;

            // Часы. CrestOceanTime снят хостом в момент ОТПРАВКИ, а доехал он за полпути RTT и
            // пролежит до следующего снапшота (4 Гц). Догонять голое значение — значит сойтись к
            // «времени хоста в прошлом» и застыть там: замер показал устойчивое отставание 0,71 с
            // при slewError = 0, то есть часы честно сошлись к устаревшей цели. Добавляем возраст
            // снапшота по сетевым часам (msg.Tick снят хостом в том же кадре), и цель становится
            // «время хоста СЕЙЧАС». Это поправка только к цели — ни на монотонность, ни на скорость
            // подтягивания она не влияет.
            float age = (float)((_clock.ServerTimeMs - msg.Tick) * 0.001);
            _receiveAge = age;
            if (age < 0f) age = 0f;
            if (age > 1f) age = 1f;   // разрыв связи не должен разгонять воду
            float targetTime = msg.CrestOceanTime + age * msg.HostTimeScale;
            if (!Finite(targetTime)) return;
            _envCount++;
            _envTick = msg.Tick;
            _envTime = msg.CrestOceanTime;
            _envRate = msg.HostTimeScale;
            _rawError = float.NaN;
            _snap = 0f;
            _rawHostTarget = targetTime;
            _rawHostReceived = Time.unscaledTime;
            _hostTimeScale = msg.HostTimeScale;
            _haveHostTime = true;
            _autonomousTime = false;
            _lastPrewarmSlewFrame = -1;
            _hostDistanceToLand = msg.CrestDistanceToLand;
            _hostEyesClosed = msg.CrestEyesClosed;
            _haveHostInputs = true;
            if (OwnsTimeProvider(OceanRenderer.Instance))
            {
                bool projected = _phaseProjectionOcean == _patched && _phaseProjection.HasProjection;
                float localTarget = projected
                    ? (float)_phaseProjection.TargetInNativeBasis(targetTime, Time.unscaledTime)
                    : targetTime;
                float err = localTarget - _provider._time;
                _rawError = targetTime - _provider._time;
                if (!Finite(err) || (!projected && err > SnapSec))
                {
                    if (!Finite(_provider._time) || localTarget > _provider._time)
                    {
                        _snap = err;
                        _provider._time = localTarget;
                    }
                    _slewError = 0f;
                }
                else
                {
                    _slewError = err;
                }
            }

            var updater = Updater();
            if (updater == null) return;
            try
            {
                // Апдейтер клиента НЕ глушим: пусть считает веса сам из синхронного состояния цикла.
                int hostUp = msg.CrestWavesUp == 0 ? 0 : 1;
                SetTargetInertiaAngle(updater, msg.CrestTargetInertiaAngle);

                int localUp = GetWavesUp(updater);
                bool flipped = localUp != hostUp;
                bool needImmediateUpdate = flipped || !_directionSeeded;
                if (flipped)
                {
                    SetWavesUp(updater, hostUp);
                    SetWavesDown(updater, 1 - hostUp);
                }
                // Направление пишем на переключении набора (ваниль делает это в DCTInertiaNewCycle,
                // когда вес набора равен нулю, — там смена не видна) и один раз при первом снапшоте,
                // иначе до первого переключения клиент гнал бы волну в свою сторону.
                if (needImmediateUpdate)
                {
                    var inertiaWaves = GetInertiaWaves(updater);
                    if (inertiaWaves != null && inertiaWaves.Length > hostUp && inertiaWaves[hostUp] != null)
                        inertiaWaves[hostUp]._windDirectionAngle = -msg.CrestTargetInertiaAngle;
                    _directionSeeded = true;
                }

                // Скомпенсировать возраст снапшота для фазы кроссфейда, не давая клиенту самому
                // перешагнуть 1.0 раньше хоста и не откатывая фазу назад внутри текущего цикла.
                float stepRatio = updater.timeBetweenUpdates > 0.0001f
                    ? Mathf.Min(1f, Time.deltaTime / updater.timeBetweenUpdates)
                    : 1f;
                float agedMult = Mathf.Clamp(
                    msg.CrestCurrentMult + age * _hostTimeScale * updater.lerpRateInertial * stepRatio,
                    0f, 0.999f);
                if (!needImmediateUpdate)
                {
                    float localMult = GetCurrentMult(updater);
                    if (agedMult < localMult && localMult - agedMult < 0.05f)
                        agedMult = Mathf.Min(localMult, 0.999f);
                }
                SetCurrentMult(updater, agedMult);
                if (needImmediateUpdate)
                    ResetUpdaterTimer(updater);

                // Вес ветровых волн — не присваиванием: снапшоты идут 4 Гц, а жёсткая запись видна
                // как ступенька на поверхности. MoveTowards ограничивает скорость изменения.
                var windWaves = GetWindWaves(updater);
                if (windWaves != null)
                    windWaves._weight = Mathf.MoveTowards(windWaves._weight, msg.CrestWindWavesWeight, 0.25f);
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[CrestWaterSync] Could not apply Crest state",
                                          e.Message, ref _wavesReport);
            }
        }

        // Положение волны в пространстве (_phases)
        //
        // Измерено дампами с обеих машин 2026-08-13. Два инерционных набора расходились ВО ВСЕХ
        // 112 фазах, до 5,8 рад из 2π, при полностью совпавших _wavelengths и _angleDegs. Третий
        // набор — ветровые волны, у которых _windDirectionAngle всегда 0, — совпал побитово.
        // Этот контраст и есть доказательство: компенсация плавающего начала координат, которую
        // Crest складывает в _phases при каждом сдвиге, зависит от направления волн НА МОМЕНТ
        // сдвига. Хост набирает смещение постепенно за плавание при поворачивающем направлении,
        // клиент проходит то же расстояние одним залпом instantShifting при одном направлении.
        //
        // Ничто производное это не чинит — расхождение в истории, а не в текущих значениях.
        // Клиент перенимает массив хоста целиком. Подробнее: Net.WavePhasesMsg.

        /// <summary>Как часто хост переотправляет фазы. Между отправками локальные сдвиги начала
        /// координат снова слегка разводят массивы, но сдвиг — событие редкое, и направление волн
        /// теперь синхронно, так что расхождение за интервал мало.</summary>
        private const float PhaseResendSec = 5f;

        private float _phaseSendStamp = float.NegativeInfinity;
        private Runtime.CoopLog.Repeat _phaseReport;
        // Borrowed by synchronous main-thread readers only. Network messages own their arrays.
        private readonly ShapeGerstnerBatched[] _waveSets = new ShapeGerstnerBatched[3];

        /// <summary>Наборы волн в фиксированном порядке — он же порядок в сообщении.</summary>
        private ShapeGerstnerBatched[] PhaseSets(OceanUpdaterCrest updater)
        {
            var wind = GetWindWaves(updater);
            var inertia = GetInertiaWaves(updater);
            if (inertia == null || inertia.Length < 2) return null;
            _waveSets[0] = wind;
            _waveSets[1] = inertia[0];
            _waveSets[2] = inertia[1];
            return _waveSets;
        }

        internal CrestPrewarmVisualMsg CaptureVisualPrewarm(IAuthorityContext authority, uint leader, long tick)
        {
            if (authority == null || !authority.HasBubbleAssignment || leader == 0u || tick <= 0 ||
                !GameState.playing || GameState.currentlyLoading || GameState.waitingForShift || CoordSpace.ShiftingThisFrame)
                return null;
            var ocean = OceanRenderer.Instance;
            var origin = FloatingOriginManager.instance;
            var source = TryGetWaveSets();
            if (ocean == null || origin == null || source == null || source.Length != CrestPrewarmVisualMsg.SetCount)
                return null;
            Vector3 offset = origin.outCurrentOffset;
            float time = ResolveWaveEvaluationTime(ocean);
            if (!(time >= 0f && time <= 100000000f && Mathf.Abs(offset.x) < 10000000f && Mathf.Abs(offset.z) < 10000000f))
                return null;
            var sets = new CrestPrewarmVisualMsg.Set[source.Length];
            for (int i = 0; i < source.Length; i++)
            {
                var set = source[i];
                if (set == null || set._phases == null || set._phases.Length == 0 ||
                    set._phases.Length > CrestPrewarmVisualMsg.MaxPhasesPerSet) return null;
                sets[i] = new CrestPrewarmVisualMsg.Set
                {
                    Layout = CrestPhaseMath.VisualLayoutFingerprint(set._wavelengths, set._angleDegs, set._phases.Length),
                    Direction = set._windDirectionAngle,
                    Weight = set._weight,
                    Active = set.isActiveAndEnabled,
                    Phases = (float[])set._phases.Clone(),
                };
                if (!CrestPrewarmVisualMsg.ValidSet(sets[i])) return null;
            }
            var coop = Runtime.CoopBehaviour.Instance;
            float rate = coop != null && coop.HostPause != null && coop.HostPause.Frozen ? 0f : Time.timeScale;
            if (!(rate >= 0f && rate <= 2000f)) return null;
            return new CrestPrewarmVisualMsg
            {
                SourceBubble = authority.ActiveBubbleId, SourceEpoch = authority.ActiveBubbleEpoch,
                SourceLeader = leader, ServerTick = tick, OriginX = offset.x, OriginZ = offset.z,
                OceanTime = time, Rate = rate, Sets = sets,
            };
        }

        internal ShapeGerstnerBatched[] TryGetWaveSets()
        {
            var updater = Updater();
            if (updater == null) return null;
            try
            {
                return PhaseSets(updater);
            }
            catch { return null; }
        }

        private Net.INetMessage TryBuildLegacyWaveBase() =>
            TryBuildWaveBaseMessage(forceBuild: true, out Net.WavePhasesMsg msg, out _) ? msg : null;

        private void ReportWavePhaseError(Exception e) =>
            Plugin.Logger.ReportError("[CrestWaterSync] Could not send wave phases",
                                      e.Message, ref _phaseReport);

        internal static bool TrySendLegacyWaveBase<TMessage>(float now, ref float phaseSendStamp,
            Func<TMessage> build, Action<TMessage, LiteNetLib.DeliveryMethod> send,
            Action<Exception> onError)
            where TMessage : class
        {
            if (send == null || now - phaseSendStamp < PhaseResendSec) return false;
            try
            {
                TMessage msg = build != null ? build() : null;
                if (msg == null) return false;
                send(msg, LiteNetLib.DeliveryMethod.ReliableOrdered);
                phaseSendStamp = now;
                return true;
            }
            catch (Exception e)
            {
                onError?.Invoke(e);
                return false;
            }
        }

        /// <summary>Хост / BubbleLeader, раз в кадр: переотправить фазы, если пора.</summary>
        public void TickHost(Action<Net.INetMessage, LiteNetLib.DeliveryMethod> send)
        {
            if (UseUnifiedReplay)
            {
                _suppressNativeUpdater = false;
                if (send == null) return;
                try
                {
                    bool due = Time.unscaledTime - _phaseSendStamp >= PhaseResendSec;
                    if (!TryBuildWaveBaseMessage(due, out Net.WavePhasesMsg built, out _)) return;
                    _phaseSendStamp = Time.unscaledTime;
                    send(built, LiteNetLib.DeliveryMethod.ReliableOrdered);
                }
                catch (Exception e)
                {
                    ReportWavePhaseError(e);
                }
                return;
            }
            if (_autonomousTime && _installed)
                AdvanceAutonomousClock();
            if (send == null) return;
            float now = Time.unscaledTime;
            if (now - _phaseSendStamp < PhaseResendSec) return;
            var updater = Updater();
            if (updater == null) return;
            TrySendLegacyWaveBase(now, ref _phaseSendStamp, _buildLegacyWaveBase, send, _reportWavePhaseError);
        }

        /// <summary>Клиент: принять фазы хоста.</summary>
        internal void RememberWindPhaseReference(ShapeGerstnerBatched wind)
        {
            var ocean = OceanRenderer.Instance;
            if (_windInitOcean != ocean)
            {
                _windInitOcean = ocean;
                _windInitPhases = null;
            }
            if (_windInitPhases != null || wind == null || wind._phases == null || wind._phases.Length == 0) return;
            _windInitPhases = (float[])wind._phases.Clone();
            var fom = FloatingOriginManager.instance;
            _windInitOriginOffset = fom != null ? fom.outCurrentOffset : Vector3.zero;
        }

        public void OnWavePhases(Net.WavePhasesMsg msg)
        {
            if (msg == null || msg.Sets == null) return;
            if (UseUnifiedReplay)
            {
                ReceiveWaveBase(msg);
                return;
            }
            _phaseCount++;
            _phaseReceipt = _clock.ServerTimeMs;
            var ocean = OceanRenderer.Instance;
            bool reacquire = ocean != null && _phaseProjectionOcean == ocean && _phaseProjection.HasProjection;
            var updater = Updater();
            if (updater == null) return;
            try
            {
                var sets = PhaseSets(updater);
                if (sets == null) return;
                RememberWindPhaseReference(sets[0]);

                float deltaX = 0f;
                float deltaZ = 0f;
                var fom = FloatingOriginManager.instance;
                if (fom != null)
                {
                    float step = fom.shiftDistance > 1f ? fom.shiftDistance : 512f;
                    if (OriginCatchUp.TryGetHostOriginSteps(out int hostStepsX, out int hostStepsZ))
                    {
                        deltaX = hostStepsX * step - fom.outCurrentOffset.x;
                        deltaZ = hostStepsZ * step - fom.outCurrentOffset.z;
                    }
                    else if (_windInitPhases != null && msg.Sets.Length > 0 && msg.Sets[0] != null &&
                             sets[0] != null && sets[0]._wavelengths != null && sets[0]._angleDegs != null &&
                             msg.Sets[0].Length == _windInitPhases.Length &&
                             sets[0]._wavelengths.Length >= msg.Sets[0].Length &&
                             sets[0]._angleDegs.Length >= msg.Sets[0].Length)
                    {
                        CrestPhaseMath.FindOriginStepDeltaFromWindPhases(
                            _windInitPhases,
                            msg.Sets[0],
                            sets[0]._wavelengths,
                            sets[0]._angleDegs,
                            sets[0]._windDirectionAngle,
                            fom.outCurrentOffset.x - _windInitOriginOffset.x,
                            fom.outCurrentOffset.z - _windInitOriginOffset.z,
                            step,
                            out deltaX,
                            out deltaZ);
                    }
                }

                if (reacquire)
                {
                    // Freeze the source's origin in this snapshot. Only the
                    // local origin may be updated while the saved phases slew.
                    if (fom != null)
                        _phaseProjection.QueueLegacyPhases(Time.unscaledTime, msg.Sets,
                            deltaX + fom.outCurrentOffset.x, deltaZ + fom.outCurrentOffset.z);
                    return;
                }

                int copied = 0;
                for (int i = 0; i < sets.Length && i < msg.Sets.Length; i++)
                {
                    var set = sets[i];
                    var src = msg.Sets[i];
                    if (set == null || src == null || src.Length == 0) continue;
                    // Длина равна _componentsPerOctave*14 и берётся из сцены, одинаковой у обеих
                    // машин. Не совпала — значит предположение неверно, и писать чужой массив
                    // опаснее, чем оставить свой.
                    if (set._phases == null || set._phases.Length != src.Length) continue;
                    copied++;
                    if ((deltaX != 0f || deltaZ != 0f) &&
                        set._wavelengths != null && set._angleDegs != null &&
                        set._wavelengths.Length >= src.Length && set._angleDegs.Length >= src.Length)
                    {
                        for (int j = 0; j < src.Length; j++)
                        {
                            set._phases[j] = CrestPhaseMath.ComputeOriginAdjustedTargetPhase(
                                src[j], set._wavelengths[j], set._windDirectionAngle, set._angleDegs[j], deltaX, deltaZ);
                        }
                    }
                    else
                    {
                        Array.Copy(src, set._phases, src.Length);
                    }
                }
                if (copied == sets.Length && copied == msg.Sets.Length) _phaseComplete++;
                else _phaseLayoutMismatch++;
                PhasesApplied = true;
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[CrestWaterSync] Could not apply wave phases",
                                          e.Message, ref _phaseReport);
            }
        }


        /// <summary>Через сколько после своего большого сдвига хост отправляет фазы.</summary>
        private const float JumpResendSec = 1.0f;

        /// <summary>
        /// Начало координат хоста только что сдвинулось разом на большое расстояние
        /// (<see cref="OriginCatchUp"/>), и Crest сложил весь сдвиг в _phases. Клиент на той же
        /// лодке сделает такой же сдвиг чуть позже — когда лодка доедет у него по интерполяции —
        /// и сложит его сам. Поэтому фазы уходят не сразу (клиент прибавил бы свой сдвиг поверх
        /// уже сдвинутого массива), а когда он успел встать на место. Мир хоста в это время стоит
        /// (<see cref="JoinPause.HoldToSettle"/>), и фазы уходят до снятия этой паузы.
        /// </summary>
        internal static float StampForJumpResend(float now) => now - PhaseResendSec + JumpResendSec;

        public void OnHostOriginJump()
        {
            _phaseSendStamp = StampForJumpResend(Time.unscaledTime);
        }

        /// <summary>Schedules an immediate wave-phase broadcast on the next tick (e.g. exiting blackout cruise).</summary>
        public void SendWavePhasesNow()
        {
            _phaseSendStamp = float.NegativeInfinity;
        }

        /// <summary>Диагностика: перенимал ли клиент фазы хоста хоть раз.</summary>
        public bool PhasesApplied { get; private set; }

        // Покадровый замер высоты воды (для дампа)
        //
        // SampleHeightHelper.Sample() ставит запрос в очередь и отдаёт результат лишь на следующем
        // кадре. Дамп, опрашивавший девять свежих точек разом, получал false и печатал нули —
        // первые дампы поэтому были бесполезны по воде. Поэтому опрашиваем те же точки каждый
        // кадр, а дамп печатает последний готовый результат.

        /// <summary>Шаг сетки замера, м.</summary>
        private const float ProbeStep = 20f;

        private readonly SampleHeightHelper[] _probeHelpers = new SampleHeightHelper[9];
        private readonly float[] _probeHeights = new float[9];
        private readonly bool[] _probeValid = new bool[9];
        private Vector3 _probeCenter;

        /// <summary>Высоты воды в сетке 3x3 вокруг последнего центра (индекс = (ix+1)*3 + (iz+1)).</summary>
        public float ProbeHeight(int i) => i >= 0 && i < 9 ? _probeHeights[i] : 0f;
        public bool ProbeValid(int i) => i >= 0 && i < 9 && _probeValid[i];
        public Vector3 ProbeCenter => _probeCenter;

        /// <summary>Раз в кадр на ОБЕИХ ролях: обновить сетку замера вокруг <paramref name="center"/>.</summary>
        public void TickProbe(Vector3 center)
        {
            _probeCenter = center;
            try
            {
                for (int ix = -1; ix <= 1; ix++)
                    for (int iz = -1; iz <= 1; iz++)
                    {
                        int i = (ix + 1) * 3 + (iz + 1);
                        if (_probeHelpers[i] == null) _probeHelpers[i] = new SampleHeightHelper();
                        var at = center + new Vector3(ix * ProbeStep, 0f, iz * ProbeStep);
                        _probeHelpers[i].Init(at, 0.2f);
                        float h;
                        // Первый кадр для новой точки вернёт false — это нормально, значение
                        // появится на следующем; прошлое при этом не затираем.
                        if (_probeHelpers[i].Sample(out h)) { _probeHeights[i] = h; _probeValid[i] = true; }
                    }
            }
            catch { /* диагностика не имеет права ронять кадр */ }
        }

        /// <summary>Полный сброс на отключении: провайдер снят, состояние забыто.</summary>
        public void Clear()
        {
            ClearReplayState();
            ResetDiagnostics();
            Array.Clear(_waveSets, 0, _waveSets.Length);
            Remove(forceRestore: true);
            if (_provider != null)
            {
                UnityEngine.Object.Destroy(_provider);
                _provider = null;
            }
            _updater = null;
            _wavesFailed = false;
            _failed = false;
            _autonomousTime = false;
            _lastPrewarmSlewFrame = -1;
            _lastClockAdvanceFrame = -1;
            _windInitPhases = null;
            _windInitOriginOffset = Vector3.zero;
            _windInitOcean = null;
            _phaseProjectionOcean = null;
            _phaseProjection.Clear();
            ResetRemoteAtmosphere();
            PhasesApplied = false;
            _phaseSendStamp = float.NegativeInfinity;
            for (int i = 0; i < 9; i++) { _probeValid[i] = false; _probeHeights[i] = 0f; }
        }

        // Local inputs of the wave cycle. OceanUpdaterCrest.DCTInertiaUpdate scales the inertia
        // waves by GameState.distanceToLand and by a quarter while GameState.eyesFullyClosed — both
        // of the LOCAL player. A host asleep alone floated its boat on quarter-height waves while
        // the client on the same deck saw full ones; players far apart saw different seas. On a
        // client the updater runs with the host's two values, restored right after.
        private static bool _haveHostInputs;
        private static float _hostDistanceToLand;
        private static bool _hostEyesClosed;

        private struct LocalInputs { internal bool Swapped; internal float Distance; internal bool Eyes; }

        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            var update = typeof(OceanUpdaterCrest).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null);
            if (update == null) throw new MissingMethodException(nameof(OceanUpdaterCrest), "Update");
            var self = typeof(CrestWaterSync);
            harmony.Patch(update,
                prefix: new HarmonyLib.HarmonyMethod(self.GetMethod(nameof(PreUpdaterUpdate), BindingFlags.Static | BindingFlags.NonPublic)),
                finalizer: new HarmonyLib.HarmonyMethod(self.GetMethod(nameof(EndUpdaterUpdate), BindingFlags.Static | BindingFlags.NonPublic)));
            var forceNewCycle = typeof(OceanUpdaterCrest).GetMethod("ForceNewCycle", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (forceNewCycle != null)
            {
                harmony.Patch(forceNewCycle,
                    prefix: new HarmonyLib.HarmonyMethod(self.GetMethod(nameof(PreForceNewCycle), BindingFlags.Static | BindingFlags.NonPublic)));
            }
        }

        private static bool PreForceNewCycle()
        {
            try { return !ShouldSuppressNativeUpdater(); }
            catch { return true; }
        }

        private static bool PreUpdaterUpdate(OceanUpdaterCrest __instance, out LocalInputs __state)
        {
            __state = default(LocalInputs);
            try
            {
                if (ShouldSuppressNativeUpdater()) return false;
                if (!_haveHostInputs || Runtime.CoopBehaviour.Instance?.PlayingCoop != true)
                {
                    // The game calms the inertia waves for a sleeping sailor. Only the updater sees closed eyes:
                    // the flag itself would let the native WakeUp take over the clock.
                    if (!SleepPhysics.Active) return true;
                    __state = new LocalInputs { Swapped = true, Distance = GameState.distanceToLand, Eyes = GameState.eyesFullyClosed };
                    GameState.eyesFullyClosed = true;
                    return true;
                }
                __state = new LocalInputs { Swapped = true, Distance = GameState.distanceToLand, Eyes = GameState.eyesFullyClosed };
                GameState.distanceToLand = _hostDistanceToLand;
                GameState.eyesFullyClosed = _hostEyesClosed;
                // Не позволяем клиенту самостоятельно завершить цикл (currentMult >= 1f -> DCTInertiaNewCycle)
                // раньше, чем переключение wavesUp придёт от хоста, иначе клиент запишет свой угол волны.
                if (__instance != null && CurrentMultRef != null)
                {
                    ref float cur = ref CurrentMultRef(__instance);
                    float maxBeforeWrap = Mathf.Max(0f, 0.9995f - __instance.lerpRateInertial * Time.deltaTime);
                    if (cur > maxBeforeWrap) cur = maxBeforeWrap;
                }
                else if (__instance != null && CurrentMultField != null)
                {
                    float cur = (float)CurrentMultField.GetValue(__instance);
                    float maxBeforeWrap = Mathf.Max(0f, 0.9995f - __instance.lerpRateInertial * Time.deltaTime);
                    if (cur > maxBeforeWrap) CurrentMultField.SetValue(__instance, maxBeforeWrap);
                }
            }
            catch { }
            return true;
        }

        // A finalizer, so the player's own values come back even if the game's method throws.
        private static Exception EndUpdaterUpdate(LocalInputs __state, Exception __exception)
        {
            try
            {
                if (__state.Swapped)
                {
                    GameState.distanceToLand = __state.Distance;
                    GameState.eyesFullyClosed = __state.Eyes;
                }
            }
            catch { }
            return __exception;
        }
    }
}
