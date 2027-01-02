using System;
using System.Globalization;
using System.Reflection;
using System.Text;
using Crest;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class CrestWaterSync
    {
        private static readonly FieldInfo SmallWavesMultField =
            typeof(OceanUpdaterCrest).GetField("smallWavesMult", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly AccessTools.FieldRef<OceanUpdaterCrest, float> SmallWavesMultRef =
            InitFieldRef<OceanUpdaterCrest, float>("smallWavesMult");
        private static readonly FieldInfo WindSpeedMultField =
            typeof(OceanUpdaterCrest).GetField("windSpeedMult", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly AccessTools.FieldRef<OceanUpdaterCrest, float> WindSpeedMultRef =
            InitFieldRef<OceanUpdaterCrest, float>("windSpeedMult");

        private static float GetSmallWavesMult(OceanUpdaterCrest u) =>
            SmallWavesMultRef != null ? SmallWavesMultRef(u) : (SmallWavesMultField != null ? (float)SmallWavesMultField.GetValue(u) : 1f);
        private static float GetWindSpeedMult(OceanUpdaterCrest u) =>
            WindSpeedMultRef != null ? WindSpeedMultRef(u) : (WindSpeedMultField != null ? (float)WindSpeedMultField.GetValue(u) : 1f);

        // Static wave evaluation clock state read by CrestWaveClockPatches (ShapeGerstnerBatched)
        // and OceanSurfaceEvaluator. OceanRenderer.CurrentTime stays strictly monotonic.
        private static OceanRenderer _waveClockOcean;
        private static bool _followerWaveTimeActive;
        private static float _followerWaveTime;
        private static bool _hasLeaderWaveTimeBias;
        private static double _leaderWaveTimeBias;
        private static bool _suppressNativeUpdater;

        internal static int AppliedWaveVersion { get; private set; }

        internal static float ResolveWaveEvaluationTime(OceanRenderer ocean)
        {
            if (ocean == null) return 0f;
            if (ReferenceEquals(_waveClockOcean, ocean))
            {
                if (_followerWaveTimeActive) return _followerWaveTime;
                if (_hasLeaderWaveTimeBias)
                {
                    float t = (float)((double)ocean.CurrentTime + _leaderWaveTimeBias);
                    if (Finite(t) && t >= 0f) return t;
                }
            }
            return ocean.CurrentTime;
        }

        internal static void ClearStaticWaveClock()
        {
            _waveClockOcean = null;
            _followerWaveTimeActive = false;
            _followerWaveTime = 0f;
            _hasLeaderWaveTimeBias = false;
            _leaderWaveTimeBias = 0.0;
            _suppressNativeUpdater = false;
            AppliedWaveVersion++;
        }

        // A leader epoch change on the same ocean keeps its existing offset. A follower
        // clock, however, must always retire, even if its native counterpart disappeared.
        private static bool PromoteWaveClock(OceanRenderer ocean, float nativeTime)
        {
            bool sameOcean = !ReferenceEquals(ocean, null) && ReferenceEquals(_waveClockOcean, ocean);
            if (sameOcean && Finite(nativeTime) && nativeTime >= 0f)
            {
                if (!_followerWaveTimeActive) return false;
                if (Finite(_followerWaveTime) && _followerWaveTime >= 0f)
                {
                    _leaderWaveTimeBias = (double)_followerWaveTime - nativeTime;
                    _hasLeaderWaveTimeBias = true;
                    _followerWaveTimeActive = false;
                    AppliedWaveVersion++;
                    return true;
                }
            }
            if (_followerWaveTimeActive || _hasLeaderWaveTimeBias || !ReferenceEquals(_waveClockOcean, null))
                ClearStaticWaveClock();
            return false;
        }

        internal static bool ShouldSuppressNativeUpdater()
        {
            if (!_suppressNativeUpdater) return false;
            var ocean = OceanRenderer.Instance;
            return ocean != null && ReferenceEquals(_waveClockOcean, ocean);
        }

        // Leader base publication state
        private uint _pubBubble, _pubEpoch, _pubLeader, _pubBaseId;
        private byte _pubActiveMask;
        private Vector3 _pubOrigin;
        private float _lastLeaderScanUnscaled = -10f;
        private bool _leaderWasSleepShedding;
        private readonly uint[] _pubLayouts = new uint[WavePhasesMsg.SetCount];
        private readonly float[] _pubDirections = new float[WavePhasesMsg.SetCount];
        private readonly double[][] _pubWorldPhases = new double[WavePhasesMsg.SetCount][];
        private WavesInertia _cachedWavesInertia;

        // Follower replay state
        private readonly CrestWaveReplayBuffer _replay = new CrestWaveReplayBuffer();
        private OceanRenderer _replayOcean;
        private uint _appliedBaseId;
        private WaveBaseRecord _appliedBase;
        private Vector3 _appliedOrigin;
        private bool _phasesWrittenForBase;
        private bool _hasRenderedSurface;
        private bool _hasCoopRenderedSurface;
        private bool _pendingLiveMergeCheck;
        private OceanRenderer _renderedOcean;
        private float _lastAppliedWaveTime;
        private double _lastAppliedRenderTick;
        private WaveReplayStatus _lastReplayStatus;
        private float _lastKnownWavesInertia = float.NaN;
        private float _lastAppliedWavesInertia = float.NaN;
        private int _lastAppliedWavesUp = -1;
        private object _spectrumHistoryRenderer;
        private object _knownInertialSpectrum0;
        private object _knownInertialSpectrum1;
        private int _lastReplayAppliedFrame = -1;
        private float _lastBaseRefreshRequest = -10f;
        private uint _refreshAttemptBaseId;
        private int _refreshAttempts;
        private uint _layoutRejectedBubble, _layoutRejectedEpoch, _layoutRejectedLeader, _layoutRejectedBaseId;

        // Previous surface snapshot for zero-jump live bubble merge transitions
        private readonly float[] _prevWeights = new float[WavePhasesMsg.SetCount];
        private readonly float[] _prevDirections = new float[WavePhasesMsg.SetCount];
        private readonly double[][] _prevWorldPhases = new double[WavePhasesMsg.SetCount][];

        // Transient live-merge phase/weight slew when visible surfaces differ
        private const float MergePhaseSlewRadPerSec = 1.0f;
        private const float MergeWeightSlewPerSec = 1.5f;
        private bool _mergeActive;
        private uint _mergeTargetBaseId;
        private readonly double[][] _mergeWorldPhases = new double[WavePhasesMsg.SetCount][];
        private readonly float[] _mergeWeights = new float[WavePhasesMsg.SetCount];
        private readonly float[] _mergeDirections = new float[WavePhasesMsg.SetCount];

        // Replay diagnostics counters
        private struct ReplayCounters
        {
            public int BasesReceived, BasesAccepted, ParamsReceived, ParamsAccepted;
            public int RejectRoute, RejectLayout, RejectOrder, RejectInvalid;
            public int ShiftDeferFrames, SleepDeferFrames, MergeTransitions, HandoverPromotions;
            public int FailedSet;
        }
        private ReplayCounters _replayMetrics;

        private bool UseUnifiedReplay => CrestWaveClockPatches.Installed;

        private WavesInertia FindWavesInertia()
        {
            if (_cachedWavesInertia == null)
                _cachedWavesInertia = UnityEngine.Object.FindObjectOfType<WavesInertia>();
            return _cachedWavesInertia;
        }

        private void ClearReplayState()
        {
            _replay.ClearAll();
            _replayOcean = null;
            _renderedOcean = null;
            _appliedBaseId = 0u;
            _appliedBase = null;
            _appliedOrigin = Vector3.zero;
            _phasesWrittenForBase = false;
            _hasRenderedSurface = false;
            _hasCoopRenderedSurface = false;
            _pendingLiveMergeCheck = false;
            _lastAppliedWaveTime = 0f;
            _lastAppliedRenderTick = double.NaN;
            _lastReplayStatus = WaveReplayStatus.None;
            _lastKnownWavesInertia = float.NaN;
            ResetInertialSpectrumHistory();
            _lastReplayAppliedFrame = -1;
            _lastBaseRefreshRequest = -10f;
            _refreshAttemptBaseId = 0u;
            _refreshAttempts = 0;
            _layoutRejectedBubble = _layoutRejectedEpoch = _layoutRejectedLeader = _layoutRejectedBaseId = 0u;
            _mergeActive = false;
            _mergeTargetBaseId = 0u;
            _pubBubble = _pubEpoch = _pubLeader = _pubBaseId = 0u;
            _pubActiveMask = 0;
            _pubOrigin = Vector3.zero;
            _lastLeaderScanUnscaled = -10f;
            _leaderWasSleepShedding = false;
            Array.Clear(_pubLayouts, 0, _pubLayouts.Length);
            Array.Clear(_pubDirections, 0, _pubDirections.Length);
            Array.Clear(_pubWorldPhases, 0, _pubWorldPhases.Length);
            Array.Clear(_prevWorldPhases, 0, _prevWorldPhases.Length);
            Array.Clear(_mergeWorldPhases, 0, _mergeWorldPhases.Length);
            _cachedWavesInertia = null;
            _replayMetrics = default;
            ClearStaticWaveClock();
        }

        /// <summary>
        /// Called on every accepted BubbleAssign transition. Keeps follower history when the
        /// producer route is unchanged, transfers wave time seamlessly on Follower -> Leader
        /// promotion, and snapshots the current visible ocean on Leader -> Follower demotion.
        /// </summary>
        internal void OnBubbleRouteChanged(CoopSessionContext authority)
        {
            if (!UseUnifiedReplay) return;
            var ocean = OceanRenderer.Instance;
            bool assigned = authority != null && authority.HasBubbleAssignment;
            bool isLeader = assigned && authority.IsBubbleLeader;

            if (isLeader)
            {
                // The roster can change with no new authority route. Refresh our
                // current publication rather than reusing a lower base sequence.
                if (CrestWaveReplayBuffer.IsSamePublishedRoute(_pubBubble, _pubEpoch, _pubLeader, _pubBaseId,
                    authority.ActiveBubbleId, authority.ActiveBubbleEpoch, authority.LeaderNetId))
                {
                    SendWavePhasesNow();
                    return;
                }
                _suppressNativeUpdater = false;
                _mergeActive = false;
                _pendingLiveMergeCheck = false;
                // Clear full follower history including _lastSampled so a future demotion
                // never resurrects stale pre-leader waves while awaiting the new leader's base.
                _replay.ClearAll();
                ResetRemoteAtmosphere();

                float nativeTime = float.NaN;
                if (ocean != null && ReferenceEquals(_waveClockOcean, ocean))
                {
                    try { nativeTime = ocean.CurrentTime; }
                    catch (Exception) { /* The time provider may already be unloading. */ }
                }
                if (PromoteWaveClock(ocean, nativeTime)) _replayMetrics.HandoverPromotions++;

                // Demotion must take a fresh snapshot. Never relabel the old follower's
                // arrays as a live snapshot of a replacement ocean.
                _hasRenderedSurface = false;
                _hasCoopRenderedSurface = false;
                _renderedOcean = null;
                if (ocean != null && GameState.playing && !GameState.currentlyLoading)
                {
                    _renderedOcean = ocean;
                    _hasCoopRenderedSurface = true;
                }

                var updater = Updater();
                if (updater != null) ResetUpdaterTimer(updater);

                // Force a fresh WavePhases base for the new authority route / epoch.
                _pubBaseId = 0u;
                SendWavePhasesNow();
                return;
            }

            if (assigned)
            {
                if (ocean != null) QualifyReplayRenderer(ocean);
                bool hadLiveCoopOcean = _hasCoopRenderedSurface && ocean != null &&
                    ReferenceEquals(_renderedOcean, ocean) && GameState.playing && !GameState.currentlyLoading;
                // Snapshot our current visible co-op wave surface ONLY if we were already rendering
                // a live co-op leader ocean (never on fresh initial join, which must snap immediately).
                if (hadLiveCoopOcean && !_followerWaveTimeActive)
                    SnapshotCurrentSurface(ocean);

                bool routeChanged = _replay.SetRoute(authority.ActiveBubbleId, authority.ActiveBubbleEpoch, authority.LeaderNetId);
                if (routeChanged)
                {
                    if (_mergeActive && hadLiveCoopOcean)
                        _replay.HoldDisplayedSurface(_lastAppliedWaveTime, _prevWeights, _prevDirections, _prevWorldPhases);
                    _appliedBaseId = 0u;
                    _appliedBase = null;
                    _phasesWrittenForBase = false;
                    _mergeActive = false;
                    _pendingLiveMergeCheck = hadLiveCoopOcean;
                    _refreshAttemptBaseId = 0u;
                    _refreshAttempts = 0;
                    _layoutRejectedBubble = _layoutRejectedEpoch = _layoutRejectedLeader = _layoutRejectedBaseId = 0u;
                    OriginCatchUp.ForgetHostOffset();
                    ResetRemoteAtmosphere();
                }
                return;
            }

            // Unassigned (e.g. disconnecting / loading)
            _mergeActive = false;
            _pendingLiveMergeCheck = false;
            _hasCoopRenderedSurface = false;
            _replay.ClearAll();
            ClearStaticWaveClock();
            ResetRemoteAtmosphere();
        }

        private void SnapshotCurrentSurface(OceanRenderer ocean)
        {
            var sets = TryGetWaveSets();
            var fom = FloatingOriginManager.instance;
            if (ocean == null || sets == null || sets.Length != WavePhasesMsg.SetCount || fom == null) return;
            Vector3 origin = fom.outCurrentOffset;
            float waveTime = ResolveWaveEvaluationTime(ocean);
            if (!Finite(waveTime) || waveTime < 0f) return;

            for (int s = 0; s < WavePhasesMsg.SetCount; s++)
            {
                var set = sets[s];
                if (set == null || set._phases == null || set._wavelengths == null || set._angleDegs == null) return;
                int n = set._phases.Length;
                if (n <= 0 || set._wavelengths.Length < n || set._angleDegs.Length < n) return;
                _prevWeights[s] = set.isActiveAndEnabled && Finite(set._weight) ? Mathf.Max(0f, set._weight) : 0f;
                _prevDirections[s] = set._windDirectionAngle;
                if (_prevWorldPhases[s] == null || _prevWorldPhases[s].Length != n)
                    _prevWorldPhases[s] = new double[n];
                for (int j = 0; j < n; j++)
                {
                    _prevWorldPhases[s][j] = CrestPhaseMath.ComputeWorldPhase(
                        set._phases[j], set._wavelengths[j], set._windDirectionAngle, set._angleDegs[j],
                        origin.x, origin.z);
                }
            }
            RememberLiveInertialSpectra(ocean, sets[1]._spectrum, sets[2]._spectrum);
            _lastAppliedWaveTime = waveTime;
            _renderedOcean = ocean;
            _hasRenderedSurface = true;
        }

        // Leader: detect base changes and populate EnvStateMsg / WavePhasesMsg

        private bool EnsureLeaderBaseUpToDate(OceanRenderer ocean, ShapeGerstnerBatched[] sets,
            Vector3 origin, uint bubble, uint epoch, uint leader, bool scanPhases, out bool baseChanged)
        {
            baseChanged = false;
            if (ocean == null || sets == null || sets.Length != WavePhasesMsg.SetCount ||
                bubble == 0u || epoch == 0u || leader == 0u)
                return false;

            bool routeChanged = _pubBubble != bubble || _pubEpoch != epoch || _pubLeader != leader || _pubBaseId == 0u;
            bool originChanged = _pubOrigin != origin;
            bool fullScan = scanPhases || originChanged || (Time.unscaledTime - _lastLeaderScanUnscaled >= 0.25f);
            byte activeMask = 0;
            bool changed = routeChanged;

            for (int s = 0; s < WavePhasesMsg.SetCount; s++)
            {
                var set = sets[s];
                if (set == null || set._phases == null || set._wavelengths == null || set._angleDegs == null)
                    return false;
                int n = set._phases.Length;
                if (n <= 0 || n > WavePhasesMsg.MaxPhasesPerSet || set._wavelengths.Length < n || set._angleDegs.Length < n)
                    return false;
                if (set.isActiveAndEnabled) activeMask |= (byte)(1 << s);
                if (!changed)
                {
                    if (Mathf.Abs(Mathf.DeltaAngle(set._windDirectionAngle, _pubDirections[s])) > 0.05f ||
                        _pubWorldPhases[s] == null || _pubWorldPhases[s].Length != n)
                    {
                        changed = true;
                    }
                    else if (fullScan)
                    {
                        uint layout = CrestPhaseMath.VisualLayoutFingerprint(set._wavelengths, set._angleDegs, n);
                        if (layout == 0u) return false;
                        if (layout != _pubLayouts[s])
                        {
                            changed = true;
                        }
                        else
                        {
                            // Origin shifts preserve world phase; only real phase resets or edits trigger a new base.
                            for (int j = 0; j < n; j++)
                            {
                                double wp = CrestPhaseMath.ComputeWorldPhase(
                                    set._phases[j], set._wavelengths[j], set._windDirectionAngle, set._angleDegs[j],
                                    origin.x, origin.z);
                                double diff = Math.Abs(CrestPhaseMath.ShortestPhaseError((float)wp, (float)_pubWorldPhases[s][j]));
                                if (diff > 0.02)
                                {
                                    changed = true;
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            if (!changed && activeMask != _pubActiveMask) changed = true;
            if (fullScan)
            {
                _pubOrigin = origin;
                _lastLeaderScanUnscaled = Time.unscaledTime;
            }

            if (changed)
            {
                if (routeChanged)
                {
                    _pubBubble = bubble;
                    _pubEpoch = epoch;
                    _pubLeader = leader;
                    _pubBaseId = 1u;
                }
                else
                {
                    _pubBaseId++;
                    if (_pubBaseId == 0u) _pubBaseId = 1u;
                }
                _pubActiveMask = activeMask;
                _pubOrigin = origin;
                _lastLeaderScanUnscaled = Time.unscaledTime;
                for (int s = 0; s < WavePhasesMsg.SetCount; s++)
                {
                    var set = sets[s];
                    int n = set._phases.Length;
                    uint layout = CrestPhaseMath.VisualLayoutFingerprint(set._wavelengths, set._angleDegs, n);
                    if (layout == 0u) return false;
                    _pubLayouts[s] = layout;
                    _pubDirections[s] = set._windDirectionAngle;
                    if (_pubWorldPhases[s] == null || _pubWorldPhases[s].Length != n)
                        _pubWorldPhases[s] = new double[n];
                    for (int j = 0; j < n; j++)
                    {
                        _pubWorldPhases[s][j] = CrestPhaseMath.ComputeWorldPhase(
                            set._phases[j], set._wavelengths[j], set._windDirectionAngle, set._angleDegs[j],
                            origin.x, origin.z);
                    }
                }
                baseChanged = true;
            }
            return true;
        }

        private bool TryBuildWaveBaseMessage(bool forceBuild, out WavePhasesMsg msg, out bool baseChanged)
        {
            msg = null;
            baseChanged = false;
            var coop = Runtime.CoopBehaviour.Instance;
            var ded = coop?.Dedicated;
            var auth = ded?.AuthorityInternal;
            var ocean = OceanRenderer.Instance;
            var updater = Updater();
            var fom = FloatingOriginManager.instance;
            if (coop == null || ded == null || auth == null || !auth.HasBubbleAssignment || !auth.IsBubbleLeader ||
                ded.AssignedNetId == 0u || ocean == null || updater == null || fom == null ||
                !GameState.playing || GameState.currentlyLoading || GameState.waitingForShift || CoordSpace.ShiftingThisFrame)
                return false;

            if (SleepFastForwardController.RenderSheddingActive)
            {
                _leaderWasSleepShedding = true;
                return false;
            }
            if (_leaderWasSleepShedding)
            {
                _leaderWasSleepShedding = false;
                forceBuild = true;
            }

            var sets = PhaseSets(updater);
            if (sets == null || sets.Length != WavePhasesMsg.SetCount) return false;
            Vector3 origin = fom.outCurrentOffset;
            if (!EnsureLeaderBaseUpToDate(ocean, sets, origin, auth.ActiveBubbleId, auth.ActiveBubbleEpoch, ded.AssignedNetId,
                    scanPhases: forceBuild, out baseChanged))
                return false;
            if (!forceBuild && !baseChanged)
                return false;

            float waveTime = ResolveWaveEvaluationTime(ocean);
            if (!Finite(waveTime) || waveTime < 0f || waveTime > WavePhasesMsg.MaxOceanTime) return false;
            bool frozen = coop.HostPause != null && coop.HostPause.Frozen;
            float capturedScale = coop.Env != null ? coop.Env.LastCapturedHostTimeScale : 0f;
            float rate = frozen ? 0f : (SleepPhysics.Active && capturedScale > 0f ? capturedScale : Time.timeScale);
            if (!Finite(rate) || rate < 0f) rate = frozen ? 0f : 1f;
            if (rate > WavePhasesMsg.MaxRate) rate = WavePhasesMsg.MaxRate;

            var waves = FindWavesInertia();
            float wavesInertiaVal = waves != null && Finite(waves.currentInertia) ? Mathf.Clamp(waves.currentInertia, 0f, 500f) : 1f;

            var built = new WavePhasesMsg
            {
                SourceBubble = auth.ActiveBubbleId,
                SourceEpoch = auth.ActiveBubbleEpoch,
                SourceLeader = ded.AssignedNetId,
                BaseId = _pubBaseId,
                ServerTick = _clock.ServerTick,
                OceanTime = waveTime,
                Rate = rate,
                PauseRevision = coop.HostPause != null ? coop.HostPause.Revision : 0u,
                OriginX = origin.x,
                OriginZ = origin.z,
                WavesUp = (byte)Mathf.Clamp(GetWavesUp(updater), 0, 1),
                ActiveMask = _pubActiveMask,
                CurrentMult = GetCurrentMult(updater),
                TargetInertiaAngle = GetTargetInertiaAngle(updater),
                WavesInertia = wavesInertiaVal,
                DistanceToLand = GameState.distanceToLand,
                EyesClosed = GameState.eyesFullyClosed || SleepPhysics.Active,
                Layouts = new uint[WavePhasesMsg.SetCount],
                Directions = new float[WavePhasesMsg.SetCount],
                Weights = new float[WavePhasesMsg.SetCount],
                Sets = new float[WavePhasesMsg.SetCount][],
            };
            for (int s = 0; s < WavePhasesMsg.SetCount; s++)
            {
                var set = sets[s];
                built.Layouts[s] = _pubLayouts[s];
                built.Directions[s] = set._windDirectionAngle;
                built.Weights[s] = Finite(set._weight) ? Mathf.Clamp(set._weight, 0f, WavePhasesMsg.MaxWaveWeight) : 0f;
                built.Sets[s] = (float[])set._phases.Clone();
            }
            if (!built.ValidHeader()) return false;
            for (int s = 0; s < WavePhasesMsg.SetCount; s++)
                if (!built.ValidSet(s)) return false;
            msg = built;
            return true;
        }

        private void CaptureReplayEnv(EnvStateMsg msg)
        {
            msg.ResetCrestSample();
            var coop = Runtime.CoopBehaviour.Instance;
            var ded = coop?.Dedicated;
            var auth = ded?.AuthorityInternal;
            var ocean = OceanRenderer.Instance;
            var updater = Updater();
            var fom = FloatingOriginManager.instance;
            if (ocean == null || updater == null || fom == null || auth == null || !auth.HasBubbleAssignment ||
                !auth.IsBubbleLeader || ded == null || ded.AssignedNetId == 0u ||
                GameState.waitingForShift || CoordSpace.ShiftingThisFrame)
                return;

            if (SleepFastForwardController.RenderSheddingActive)
            {
                _leaderWasSleepShedding = true;
                return;
            }
            if (!ReferenceEquals(_renderedOcean, ocean) || !_hasCoopRenderedSurface)
            {
                _renderedOcean = ocean;
                _hasCoopRenderedSurface = GameState.playing && !GameState.currentlyLoading;
            }

            var sets = PhaseSets(updater);
            if (sets == null || sets.Length != WavePhasesMsg.SetCount) return;
            if (!EnsureLeaderBaseUpToDate(ocean, sets, fom.outCurrentOffset,
                    auth.ActiveBubbleId, auth.ActiveBubbleEpoch, ded.AssignedNetId, scanPhases: true, out bool baseChanged))
                return;
            if (baseChanged)
                SendWavePhasesNow();

            float waveTime = ResolveWaveEvaluationTime(ocean);
            if (!Finite(waveTime) || waveTime < 0f) return;

            msg.CrestOceanTime = waveTime;
            msg.CrestCurrentMult = GetCurrentMult(updater);
            msg.CrestWavesUp = (byte)Mathf.Clamp(GetWavesUp(updater), 0, 1);
            msg.CrestTargetInertiaAngle = GetTargetInertiaAngle(updater);
            msg.CrestWindWavesWeight = Finite(sets[0]._weight) ? Mathf.Clamp(sets[0]._weight, 0f, WavePhasesMsg.MaxWaveWeight) : 0f;
            msg.CrestInertia0Weight = Finite(sets[1]._weight) ? Mathf.Clamp(sets[1]._weight, 0f, WavePhasesMsg.MaxWaveWeight) : 0f;
            msg.CrestInertia1Weight = Finite(sets[2]._weight) ? Mathf.Clamp(sets[2]._weight, 0f, WavePhasesMsg.MaxWaveWeight) : 0f;
            msg.CrestWindDirection = sets[0]._windDirectionAngle;
            msg.CrestInertia0Direction = sets[1]._windDirectionAngle;
            msg.CrestInertia1Direction = sets[2]._windDirectionAngle;
            msg.CrestActiveMask = _pubActiveMask;
            msg.CrestSourceBubble = auth.ActiveBubbleId;
            msg.CrestSourceEpoch = auth.ActiveBubbleEpoch;
            msg.CrestSourceLeader = ded.AssignedNetId;
            msg.CrestBaseId = _pubBaseId;
            msg.CrestDistanceToLand = GameState.distanceToLand;
            msg.CrestEyesClosed = GameState.eyesFullyClosed || SleepPhysics.Active;
            if (msg.CrestInputsFinite()) msg.HasCrest = true;
            else msg.ResetCrestSample();
        }

        // Follower: packet ingress (buffer only, zero Unity/Crest writes)

        private void ReceiveWaveBase(WavePhasesMsg msg)
        {
            _replayMetrics.BasesReceived++;
            _phaseCount++;
            _phaseReceipt = _clock.ServerTimeMs;
            var auth = Runtime.CoopBehaviour.Instance?.Dedicated?.AuthorityInternal;
            if (auth == null || !auth.HasBubbleAssignment || auth.IsBubbleLeader ||
                msg.SourceBubble != auth.ActiveBubbleId || msg.SourceEpoch != auth.ActiveBubbleEpoch ||
                msg.SourceLeader != auth.LeaderNetId)
            {
                _replayMetrics.RejectRoute++;
                return;
            }
            if (!msg.ValidHeader())
            {
                _replayMetrics.RejectInvalid++;
                return;
            }

            var ocean = OceanRenderer.Instance;
            if (ocean != null) QualifyReplayRenderer(ocean);
            var sets = TryGetWaveSets();
            if (ocean == null || sets == null || sets.Length != WavePhasesMsg.SetCount)
            {
                _replayMetrics.RejectLayout++;
                _phaseLayoutMismatch++;
                return;
            }

            var baseSets = new WaveBaseSetRecord[WavePhasesMsg.SetCount];
            for (int s = 0; s < WavePhasesMsg.SetCount; s++)
            {
                var set = sets[s];
                bool sourceActive = (msg.ActiveMask & (1 << s)) != 0;
                if (!msg.ValidSet(s))
                {
                    _replayMetrics.RejectInvalid++;
                    _replayMetrics.FailedSet = s;
                    return;
                }
                bool localReady = set != null && set._phases != null &&
                    set._wavelengths != null && set._angleDegs != null &&
                    set._wavelengths.Length >= set._phases.Length && set._angleDegs.Length >= set._phases.Length &&
                    (!sourceActive || set.isActiveAndEnabled);
                if (!localReady)
                {
                    _replayMetrics.RejectLayout++;
                    _replayMetrics.FailedSet = s;
                    _phaseLayoutMismatch++;
                    return;
                }
                if (set._phases.Length != msg.Sets[s].Length)
                {
                    _replayMetrics.RejectLayout++;
                    _replayMetrics.FailedSet = s;
                    _phaseLayoutMismatch++;
                    RecordLayoutRejection(msg);
                    return;
                }
                uint localLayout = CrestPhaseMath.VisualLayoutFingerprint(set._wavelengths, set._angleDegs, set._phases.Length);
                if (localLayout != msg.Layouts[s])
                {
                    _replayMetrics.RejectLayout++;
                    _replayMetrics.FailedSet = s;
                    _phaseLayoutMismatch++;
                    RecordLayoutRejection(msg);
                    return;
                }

                int n = msg.Sets[s].Length;
                var worldPhases = new double[n];
                float dir = msg.Directions[s];
                for (int j = 0; j < n; j++)
                {
                    worldPhases[j] = CrestPhaseMath.ComputeWorldPhase(
                        msg.Sets[s][j], set._wavelengths[j], dir, set._angleDegs[j],
                        msg.OriginX, msg.OriginZ);
                }
                baseSets[s] = new WaveBaseSetRecord
                {
                    Layout = msg.Layouts[s],
                    Direction = dir,
                    Weight = msg.Weights[s],
                    Active = sourceActive,
                    WorldPhases = worldPhases,
                };
            }

            _replay.SetRoute(auth.ActiveBubbleId, auth.ActiveBubbleEpoch, auth.LeaderNetId);
            var record = new WaveBaseRecord
            {
                BaseId = msg.BaseId,
                ServerTick = msg.ServerTick,
                OceanTime = msg.OceanTime,
                Rate = msg.Rate,
                PauseRevision = msg.PauseRevision,
                OriginX = msg.OriginX,
                OriginZ = msg.OriginZ,
                WavesUp = msg.WavesUp,
                ActiveMask = msg.ActiveMask,
                CurrentMult = msg.CurrentMult,
                TargetInertiaAngle = msg.TargetInertiaAngle,
                WavesInertia = msg.WavesInertia,
                DistanceToLand = msg.DistanceToLand,
                EyesClosed = msg.EyesClosed,
                Sets = baseSets,
            };
            if (_replay.AddBase(record))
            {
                if (Finite(msg.WavesInertia) && msg.WavesInertia > 0f)
                    _lastKnownWavesInertia = msg.WavesInertia;
                _replayMetrics.BasesAccepted++;
                _phaseComplete++;
                PhasesApplied = true;
            }
            else
            {
                _replayMetrics.RejectOrder++;
            }
        }

        private void ReceiveEnvWaveParams(EnvStateMsg msg)
        {
            if (msg == null || !Finite(msg.HostTimeScale) || msg.HostTimeScale < 0f) return;
            _hostTimeScale = msg.HostTimeScale;
            if (!msg.HasCrest || !msg.CrestInputsFinite()) return;

            _replayMetrics.ParamsReceived++;
            var auth = Runtime.CoopBehaviour.Instance?.Dedicated?.AuthorityInternal;
            if (auth == null || !auth.HasBubbleAssignment || auth.IsBubbleLeader ||
                msg.CrestSourceBubble != auth.ActiveBubbleId || msg.CrestSourceEpoch != auth.ActiveBubbleEpoch ||
                msg.CrestSourceLeader != auth.LeaderNetId || msg.CrestBaseId == 0u)
            {
                _replayMetrics.RejectRoute++;
                return;
            }

            float age = (float)((_clock.ServerTimeMs - msg.Tick) * 0.001);
            _receiveAge = age;
            _envCount++;
            _envTick = msg.Tick;
            _envTime = msg.CrestOceanTime;
            _envRate = msg.HostTimeScale;
            _haveHostTime = true;
            _hostDistanceToLand = msg.CrestDistanceToLand;
            _hostEyesClosed = msg.CrestEyesClosed;
            _haveHostInputs = true;

            if (msg.HasWaves && Finite(msg.WavesInertia) && msg.WavesInertia > 0f)
                _lastKnownWavesInertia = msg.WavesInertia;
            _replay.SetRoute(auth.ActiveBubbleId, auth.ActiveBubbleEpoch, auth.LeaderNetId);
            var param = new WaveParamRecord
            {
                BaseId = msg.CrestBaseId,
                ServerTick = msg.Tick,
                OceanTime = msg.CrestOceanTime,
                Rate = msg.HostTimeScale,
                PauseRevision = msg.PauseRevision,
                WavesUp = msg.CrestWavesUp == 0 ? (byte)0 : (byte)1,
                ActiveMask = msg.CrestActiveMask,
                CurrentMult = msg.CrestCurrentMult,
                TargetInertiaAngle = msg.CrestTargetInertiaAngle,
                WavesInertia = msg.HasWaves ? msg.WavesInertia : _lastKnownWavesInertia,
                DistanceToLand = msg.CrestDistanceToLand,
                EyesClosed = msg.CrestEyesClosed,
                W0 = msg.CrestWindWavesWeight,
                W1 = msg.CrestInertia0Weight,
                W2 = msg.CrestInertia1Weight,
                D0 = msg.CrestWindDirection,
                D1 = msg.CrestInertia0Direction,
                D2 = msg.CrestInertia1Direction,
            };
            if (_replay.AddParamSample(param))
                _replayMetrics.ParamsAccepted++;
            else
                _replayMetrics.RejectOrder++;
        }

        // Follower: single-author per-frame application at shared presentation tick R

        // A base was qualified against concrete arrays in a specific renderer.
        // Never replay it after that renderer (and possibly its spectral layout)
        // has been replaced. A newly received base is qualified after this cut.
        private void QualifyReplayRenderer(OceanRenderer ocean)
        {
            if (ReferenceEquals(_replayOcean, ocean)) return;
            bool replacing = !ReferenceEquals(_replayOcean, null);
            _replayOcean = ocean;
            if (!replacing) return;

            _replay.ClearAll();
            _appliedBaseId = 0u;
            _appliedBase = null;
            _phasesWrittenForBase = false;
            ResetInertialSpectrumHistory();
            _lastKnownWavesInertia = float.NaN;
            _lastReplayAppliedFrame = -1;
            _layoutRejectedBubble = _layoutRejectedEpoch = _layoutRejectedLeader = _layoutRejectedBaseId = 0u;
            _refreshAttemptBaseId = 0u;
            _refreshAttempts = 0;
            _mergeActive = false;
            // A former follower may have created a new ocean while leading.
            // Keep that genuinely live leader surface for the upcoming merge.
            if (!ReferenceEquals(_renderedOcean, ocean))
            {
                _hasRenderedSurface = false;
                _hasCoopRenderedSurface = false;
                _pendingLiveMergeCheck = false;
                _renderedOcean = null;
            }
            _updater = null;
            _cachedWavesInertia = null;
            PhasesApplied = false;
            if (!ReferenceEquals(_waveClockOcean, ocean))
                ClearStaticWaveClock();
            ResetRemoteAtmosphere();
        }

        private void TickFollowerReplay()
        {
            var coop = Runtime.CoopBehaviour.Instance;
            var ocean = OceanRenderer.Instance;
            if (ocean != null) QualifyReplayRenderer(ocean);
            var updater = Updater();
            var fom = FloatingOriginManager.instance;
            if (coop == null || ocean == null || updater == null || fom == null ||
                !GameState.playing || GameState.currentlyLoading)
            {
                _suppressNativeUpdater = false;
                return;
            }
            if (_lastReplayAppliedFrame == Time.frameCount) return;

            if (SleepFastForwardController.RenderSheddingActive || ocean.CollisionProvider is SleepWaterCollProvider)
            {
                // Blackout sleep hides the ocean; snap cleanly to the post-sleep surface on wake.
                _phasesWrittenForBase = false;
                _hasRenderedSurface = false;
                _hasCoopRenderedSurface = false;
                _pendingLiveMergeCheck = false;
                _mergeActive = false;
                _replayMetrics.SleepDeferFrames++;
                return;
            }
            if (GameState.waitingForShift || CoordSpace.ShiftingThisFrame)
            {
                _replayMetrics.ShiftDeferFrames++;
                return;
            }

            var sets = PhaseSets(updater);
            if (sets == null || sets.Length != WavePhasesMsg.SetCount) return;

            double localNow = _clock.LocalTimeMs;
            double serverNow = localNow + _clock.OffsetMs;
            MaybeRequestMissingWaveBase(coop, (long)serverNow);

            bool frozen = BoatSync.IsPlaybackFrozen(coop.HostPause);
            if (!coop.Boats.TryGetFollowerRenderTick(serverNow, localNow, frozen, out double renderTickR))
            {
                if (!frozen) return;
            }

            float replayDt = frozen ? 0f : Time.unscaledDeltaTime;
            if (!_replay.Sample(renderTickR, replayDt, out SampledWaveFrame sampled) || sampled.Base == null)
            {
                _lastReplayStatus = sampled.Status;
                _suppressNativeUpdater = false;
                return;
            }

            _lastReplayAppliedFrame = Time.frameCount;
            _lastReplayStatus = sampled.Status;
            _lastAppliedRenderTick = renderTickR;

            // Only evaluate live mid-voyage merge transition once the NEW route's base is active
            // (never burn it on old-route StaleAutonomous continuity frames). Refresh the surface
            // snapshot immediately before takeover if native OceanRenderer kept advancing while waiting.
            if (_pendingLiveMergeCheck && sampled.IsCurrentRoute)
            {
                if (!_followerWaveTimeActive && _hasCoopRenderedSurface && ReferenceEquals(_renderedOcean, ocean))
                    SnapshotCurrentSurface(ocean);
                _pendingLiveMergeCheck = false;
                if (!_mergeActive && _hasRenderedSurface && ReferenceEquals(_renderedOcean, ocean) &&
                    CrestWaveReplayBuffer.NeedsLiveMerge(_lastAppliedWaveTime, _prevWeights, _prevDirections, _prevWorldPhases, sampled))
                {
                    BeginLiveMergeTransition(ocean, sets, sampled);
                }
            }

            _waveClockOcean = ocean;
            _followerWaveTime = sampled.WaveTime;
            _followerWaveTimeActive = true;
            _hasLeaderWaveTimeBias = false;
            _suppressNativeUpdater = true;

            Vector3 localOrigin = fom.outCurrentOffset;
            if (_mergeActive)
            {
                float mergeDt = frozen ? 0f : Mathf.Min(0.1f, Mathf.Max(0f, Time.unscaledDeltaTime));
                StepLiveMergeTransition(sets, sampled, localOrigin, mergeDt);
            }
            else
            {
                ApplyExactSampledSets(sets, sampled, localOrigin);
            }

            ApplyUpdaterMirrorState(ocean, updater, sets, sampled);

            _lastAppliedWaveTime = sampled.WaveTime;
            _renderedOcean = ocean;
            _hasRenderedSurface = true;
            _hasCoopRenderedSurface = true;
            _slewError = 0f;
            AppliedWaveVersion++;
        }

        private void BeginLiveMergeTransition(OceanRenderer ocean, ShapeGerstnerBatched[] sets, SampledWaveFrame sampled)
        {
            _mergeActive = true;
            _mergeTargetBaseId = sampled.BaseId;
            _replayMetrics.MergeTransitions++;
            float gravity = ocean.Gravity;
            for (int s = 0; s < WavePhasesMsg.SetCount; s++)
            {
                var set = sets[s];
                var targetSet = sampled.Base.Sets[s];
                _mergeWeights[s] = _prevWeights[s];
                _mergeDirections[s] = _prevDirections[s];
                int n = targetSet.WorldPhases.Length;
                if (_mergeWorldPhases[s] == null || _mergeWorldPhases[s].Length != n)
                    _mergeWorldPhases[s] = new double[n];

                if (_prevWorldPhases[s] != null && _prevWorldPhases[s].Length == n &&
                    set != null && set._spectrum != null && set._componentsPerOctave > 0)
                {
                    float specGrav = set._spectrum._gravityScale;
                    float[] octGrav = set._spectrum._gravityScales;
                    int cpo = set._componentsPerOctave;
                    for (int j = 0; j < n; j++)
                    {
                        int oct = j / cpo;
                        float gOct = (octGrav != null && oct < octGrav.Length) ? octGrav[oct] : 1f;
                        double omega = CrestPhaseMath.ComputeGpuTemporalFrequency(set._wavelengths[j], gravity, specGrav, gOct);
                        _mergeWorldPhases[s][j] = CrestPhaseMath.ComputeMergeContinuityWorldPhase(
                            _prevWorldPhases[s][j], omega, _lastAppliedWaveTime, sampled.WaveTime);
                    }
                }
                else
                {
                    Array.Copy(targetSet.WorldPhases, _mergeWorldPhases[s], n);
                }
            }
        }

        private static float EffectiveSampledWeight(in SampledWaveFrame sampled, int setIndex) =>
            (sampled.ActiveMask & (1 << setIndex)) != 0
                ? (setIndex == 0 ? sampled.W0 : (setIndex == 1 ? sampled.W1 : sampled.W2))
                : 0f;

        private void StepLiveMergeTransition(ShapeGerstnerBatched[] sets, SampledWaveFrame sampled,
            Vector3 localOrigin, float dt)
        {
            _mergeTargetBaseId = sampled.BaseId;
            float maxPhaseErr = 0f;
            float maxWeightErr = 0f;
            for (int s = 0; s < WavePhasesMsg.SetCount; s++)
            {
                var set = sets[s];
                var targetSet = sampled.Base.Sets[s];
                if (set == null || set._phases == null || targetSet == null) continue;
                int n = Math.Min(set._phases.Length, targetSet.WorldPhases.Length);

                float targetW = EffectiveSampledWeight(in sampled, s);
                double[] cur = _mergeWorldPhases[s];
                double[] dst = targetSet.WorldPhases;
                if (cur == null || cur.Length != n)
                {
                    cur = _mergeWorldPhases[s] = new double[n];
                    Array.Copy(dst, cur, n);
                }

                // A different direction cannot preserve the old surface over
                // the whole viewport by changing phase alone. Fade that set out
                // before changing its direction, then fade in the new surface.
                bool directionChanged = Mathf.Abs(Mathf.DeltaAngle(_mergeDirections[s], targetSet.Direction)) > 0.5f;
                if (directionChanged && _mergeWeights[s] >= 0.002f)
                {
                    _mergeWeights[s] = Mathf.MoveTowards(_mergeWeights[s], 0f, MergeWeightSlewPerSec * dt);
                    maxPhaseErr = Mathf.Max(maxPhaseErr, 1f);
                }
                else
                {
                    if (directionChanged)
                        Array.Copy(dst, cur, n);
                    _mergeDirections[s] = targetSet.Direction;
                    _mergeWeights[s] = Mathf.MoveTowards(_mergeWeights[s], targetW, MergeWeightSlewPerSec * dt);
                    directionChanged = false;
                }
                set._windDirectionAngle = _mergeDirections[s];
                set._weight = _mergeWeights[s];
                maxWeightErr = Mathf.Max(maxWeightErr, Mathf.Abs(_mergeWeights[s] - targetW));

                float maxStep = MergePhaseSlewRadPerSec * dt;
                for (int j = 0; j < n; j++)
                {
                    float err = directionChanged ? 0f : CrestPhaseMath.ShortestPhaseError((float)dst[j], (float)cur[j]);
                    float absErr = Mathf.Abs(err);
                    if (absErr > maxPhaseErr) maxPhaseErr = absErr;
                    if (!directionChanged)
                    {
                        if (absErr <= maxStep) cur[j] = dst[j];
                        else cur[j] = CrestPhaseMath.RepeatPositiveD(cur[j] + Mathf.Clamp(err, -maxStep, maxStep), CrestPhaseMath.TwoPiD);
                    }

                    set._phases[j] = CrestPhaseMath.ProjectWorldPhaseToLocal(
                        cur[j], set._wavelengths[j], _mergeDirections[s], set._angleDegs[j],
                        localOrigin.x, localOrigin.z);
                }

                // Keep previous surface mirror fresh if a handover or another merge occurs mid-slew.
                _prevWeights[s] = _mergeWeights[s];
                _prevDirections[s] = _mergeDirections[s];
                if (_prevWorldPhases[s] == null || _prevWorldPhases[s].Length != n)
                    _prevWorldPhases[s] = new double[n];
                Array.Copy(cur, _prevWorldPhases[s], n);
            }

            if (maxPhaseErr < 0.005f && maxWeightErr < 0.002f)
            {
                _mergeActive = false;
                _appliedBaseId = sampled.BaseId;
                _appliedBase = sampled.Base;
                _appliedOrigin = localOrigin;
                _phasesWrittenForBase = true;
            }
        }

        private void RecordLayoutRejection(WavePhasesMsg msg)
        {
            _layoutRejectedBubble = msg.SourceBubble;
            _layoutRejectedEpoch = msg.SourceEpoch;
            _layoutRejectedLeader = msg.SourceLeader;
            _layoutRejectedBaseId = msg.BaseId;
        }

        private void MaybeRequestMissingWaveBase(Runtime.CoopBehaviour coop, long serverNowMs)
        {
            uint missing = _replay.MissingBaseId;
            if (missing == 0u)
            {
                _refreshAttemptBaseId = 0u;
                _refreshAttempts = 0;
                return;
            }
            if (!_replay.NeedsBaseRefresh(serverNowMs)) return;
            // Suppress retries if this exact route/base already failed a local layout check.
            if (missing == _layoutRejectedBaseId &&
                _replay.RouteBubble == _layoutRejectedBubble &&
                _replay.RouteEpoch == _layoutRejectedEpoch &&
                _replay.RouteLeader == _layoutRejectedLeader)
                return;

            if (_refreshAttemptBaseId != missing)
            {
                _refreshAttemptBaseId = missing;
                _refreshAttempts = 0;
            }
            if (_refreshAttempts >= 3) return;
            float cooldown = 1.5f * (1 << _refreshAttempts);
            if (Time.unscaledTime - _lastBaseRefreshRequest < cooldown) return;

            _lastBaseRefreshRequest = Time.unscaledTime;
            _refreshAttempts++;
            coop.Dedicated?.Send(new ResyncRequestMsg { Domain = ResyncDomain.World }, LiteNetLib.DeliveryMethod.ReliableOrdered);
        }

        private void ApplyExactSampledSets(ShapeGerstnerBatched[] sets, SampledWaveFrame sampled, Vector3 localOrigin)
        {
            bool needPhases = !_phasesWrittenForBase || !ReferenceEquals(_appliedBase, sampled.Base) || _appliedOrigin != localOrigin;

            for (int s = 0; s < WavePhasesMsg.SetCount; s++)
            {
                var set = sets[s];
                var baseSet = sampled.Base.Sets[s];
                if (set == null || set._phases == null || baseSet == null) continue;
                float weight = EffectiveSampledWeight(in sampled, s);
                set._windDirectionAngle = baseSet.Direction;
                set._weight = weight;

                if (needPhases)
                {
                    int n = Math.Min(set._phases.Length, baseSet.WorldPhases.Length);
                    for (int j = 0; j < n; j++)
                    {
                        set._phases[j] = CrestPhaseMath.ProjectWorldPhaseToLocal(
                            baseSet.WorldPhases[j], set._wavelengths[j], baseSet.Direction, set._angleDegs[j],
                            localOrigin.x, localOrigin.z);
                    }
                    // Keep previous surface mirror fresh for any subsequent handover/merge.
                    _prevDirections[s] = baseSet.Direction;
                    if (_prevWorldPhases[s] == null || _prevWorldPhases[s].Length != n)
                        _prevWorldPhases[s] = new double[n];
                    Array.Copy(baseSet.WorldPhases, _prevWorldPhases[s], n);
                }
                _prevWeights[s] = weight;
            }

            if (needPhases)
            {
                _appliedBaseId = sampled.BaseId;
                _appliedBase = sampled.Base;
                _appliedOrigin = localOrigin;
                _phasesWrittenForBase = true;
            }
        }

        private void ResetInertialSpectrumHistory(object renderer = null)
        {
            _spectrumHistoryRenderer = renderer;
            _knownInertialSpectrum0 = null;
            _knownInertialSpectrum1 = null;
            _lastAppliedWavesInertia = float.NaN;
            _lastAppliedWavesUp = -1;
        }

        private bool IsInertialSpectrumKnown(object spectrum) =>
            spectrum != null &&
            (ReferenceEquals(_knownInertialSpectrum0, spectrum) || ReferenceEquals(_knownInertialSpectrum1, spectrum));

        private void MarkInertialSpectrumKnown(int slot, object spectrum)
        {
            if (spectrum == null) return;
            if (slot == 0) _knownInertialSpectrum0 = spectrum;
            else _knownInertialSpectrum1 = spectrum;
        }

        private void RememberLiveInertialSpectra(object renderer, object spectrum0, object spectrum1)
        {
            if (renderer == null) return;
            if (!ReferenceEquals(_spectrumHistoryRenderer, renderer))
                ResetInertialSpectrumHistory(renderer);
            MarkInertialSpectrumKnown(0, spectrum0);
            MarkInertialSpectrumKnown(1, spectrum1);
            // Refresh the rising set on the next follower projection without overwriting
            // the existing decaying spectrum history of the same renderer.
            _lastAppliedWavesInertia = float.NaN;
            _lastAppliedWavesUp = -1;
        }

        private void PlanInertialSpectrumUpdates(object renderer, object spectrum0, object spectrum1,
            int up, float wavesInertia, out bool applyUp, out bool applyDown)
        {
            applyUp = false;
            applyDown = false;
            if (renderer == null) return;
            if (!ReferenceEquals(_spectrumHistoryRenderer, renderer))
                ResetInertialSpectrumHistory(renderer);
            if (!Finite(wavesInertia) || wavesInertia <= 0f) return;

            int upSlot = up == 0 ? 0 : 1;
            int downSlot = 1 - upSlot;
            object upSpectrum = upSlot == 0 ? spectrum0 : spectrum1;
            object downSpectrum = downSlot == 0 ? spectrum0 : spectrum1;

            if (upSpectrum != null &&
                (!IsInertialSpectrumKnown(upSpectrum) ||
                 upSlot != _lastAppliedWavesUp ||
                 float.IsNaN(_lastAppliedWavesInertia) ||
                 Math.Abs(wavesInertia - _lastAppliedWavesInertia) > 0.001f))
            {
                applyUp = true;
            }

            if (downSpectrum != null &&
                !ReferenceEquals(downSpectrum, upSpectrum) &&
                !IsInertialSpectrumKnown(downSpectrum))
            {
                applyDown = true;
            }
        }

        private void CommitInertialSpectrumUpdate(int slot, object spectrum, float wavesInertia, bool isUp)
        {
            MarkInertialSpectrumKnown(slot, spectrum);
            if (isUp)
            {
                _lastAppliedWavesInertia = wavesInertia;
                _lastAppliedWavesUp = slot == 0 ? 0 : 1;
            }
        }

        private void ApplyUpdaterMirrorState(OceanRenderer ocean, OceanUpdaterCrest updater, ShapeGerstnerBatched[] sets, SampledWaveFrame sampled)
        {
            int up = sampled.WavesUp == 0 ? 0 : 1;
            SetWavesUp(updater, up);
            SetWavesDown(updater, 1 - up);
            SetCurrentMult(updater, Mathf.Clamp(sampled.CurrentMult, 0f, 0.999f));
            SetTargetInertiaAngle(updater, sampled.TargetInertiaAngle);

            var waves = FindWavesInertia();
            if (waves != null)
                updater.transform.rotation = waves.transform.rotation;

            // Keep the rising inertial Phillips spectrum matched to the leader's WavesInertia,
            // and seed an unseen decaying spectrum once per renderer/instance without overwriting
            // valid down-set history on normal cycle flips or handovers.
            var spec0 = sets[1] != null ? sets[1]._spectrum : null;
            var spec1 = sets[2] != null ? sets[2]._spectrum : null;
            PlanInertialSpectrumUpdates(ocean, spec0, spec1, up, sampled.WavesInertia, out bool applyUp, out bool applyDown);
            if (applyUp || applyDown)
            {
                float windMult = GetWindSpeedMult(updater);
                float smallMult = GetSmallWavesMult(updater);
                float windSpeed = sampled.WavesInertia * windMult;
                if (applyUp)
                {
                    var upSpec = up == 0 ? spec0 : spec1;
                    upSpec.ApplyPhillipsSpectrum(windSpeed, smallMult);
                    CommitInertialSpectrumUpdate(up, upSpec, sampled.WavesInertia, isUp: true);
                }
                if (applyDown)
                {
                    int down = 1 - up;
                    var downSpec = down == 0 ? spec0 : spec1;
                    downSpec.ApplyPhillipsSpectrum(windSpeed, smallMult);
                    CommitInertialSpectrumUpdate(down, downSpec, sampled.WavesInertia, isUp: false);
                }
            }
        }

        private void AppendReplayDiagnostics(StringBuilder sb, Runtime.CoopBehaviour coop)
        {
            var ci = CultureInfo.InvariantCulture;
            var ocean = OceanRenderer.Instance;
            float evalT = ResolveWaveEvaluationTime(ocean);
            sb.AppendFormat(ci,
                "water.replay = clockSep={0} audit='{1}' suppressUpdater={2} status={3} baseId={4} missingBase={5} R={6:R} evalT={7:R} leaderBias={8:R} merge={9} bases={10} params={11}\n",
                CrestWaveClockPatches.Installed, CrestWaveClockPatches.AuditFailureReason,
                _suppressNativeUpdater, _lastReplayStatus, _appliedBaseId, _replay.MissingBaseId,
                _lastAppliedRenderTick, evalT, _hasLeaderWaveTimeBias ? _leaderWaveTimeBias : 0.0,
                _mergeActive, _replay.BaseCount, _replay.ParamCount);
            sb.AppendFormat(ci,
                "water.replay.counts = bases={0}/{1} params={2}/{3} rejRoute={4} rejLayout={5}(set={6}) rejOrder={7} rejInvalid={8} shiftDef={9} sleepDef={10} merges={11} promos={12}\n",
                _replayMetrics.BasesAccepted, _replayMetrics.BasesReceived,
                _replayMetrics.ParamsAccepted, _replayMetrics.ParamsReceived,
                _replayMetrics.RejectRoute, _replayMetrics.RejectLayout, _replayMetrics.FailedSet,
                _replayMetrics.RejectOrder, _replayMetrics.RejectInvalid,
                _replayMetrics.ShiftDeferFrames, _replayMetrics.SleepDeferFrames,
                _replayMetrics.MergeTransitions, _replayMetrics.HandoverPromotions);
            if (coop?.Boats != null)
            {
                sb.AppendFormat(ci,
                    "water.groupClock = delayMs={0:F1} active={1} excluded={2}\n",
                    coop.Boats.SharedRenderDelayMs, coop.Boats.SharedRenderActiveStreams, coop.Boats.SharedRenderExcludedStreams);
            }
        }
    }
}
