using System;
using Crest;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Smoothly slews local Crest Gerstner wave phases during BubblePrewarm (2400..900 m) using
    /// origin-offset compensation so dynamic hulls match wave surfaces before kinematic handover.
    /// </summary>
    public sealed class CrestPhaseSlewer
    {
        public const float MaxWeightSlewPerSec = 0.15f;
        private const float MaxPrewarmSec = 30f;

        private float[] _leaderPhases;
        private int _leaderOriginStepsX;
        private int _leaderOriginStepsZ;
        private float _targetWindWeight;
        private bool _hasTargetWindWeight;
        private float _targetCycleTime;
        private long _targetCycleTick;
        private float _cyclePrewarmElapsed;
        private float _stableSec;
        private bool _hasTargetCycleTime;
        private uint _legacyTargetLeader;
        private float _legacyTargetUntil;
        private CrestPrewarmVisualMsg _visualTarget;
        private float _visualReceived;
        private bool _visualConverged;
        private readonly float[][] _temporalFrequencies = new float[CrestPrewarmVisualMsg.SetCount][];

        public bool IsActive { get; private set; }
        public float MaxErrorRad { get; private set; }

        public void BeginPrewarm(BubblePrewarmMsg msg)
        {
            Clear();
            if (msg == null) return;
            var coop = Runtime.CoopBehaviour.Instance;
            uint localNetId = coop?.Dedicated?.AssignedNetId ?? 0u;
            bool isLeader = coop?.Authority == null || !coop.Authority.HasBubbleAssignment || coop.Authority.IsBubbleLeader;
            if (!isLeader || msg.TargetLeaderNetId == 0u || (localNetId != 0u && msg.TargetLeaderNetId == localNetId))
                return;

            _legacyTargetLeader = msg.TargetLeaderNetId;
            _legacyTargetUntil = Time.unscaledTime + MaxPrewarmSec;
            bool anyTarget = false;
            if (msg.PhasesWindAndInertia != null && msg.PhasesWindAndInertia.Length > 0)
            {
                _leaderPhases = (float[])msg.PhasesWindAndInertia.Clone();
                _leaderOriginStepsX = msg.LeaderOriginStepsX;
                _leaderOriginStepsZ = msg.LeaderOriginStepsZ;
                anyTarget = true;
            }
            if (msg.Cycle != null)
            {
                // The server sends CurrentTime = -1 when no wave cycle is available.
                if (Finite(msg.Cycle.CurrentTime) && msg.Cycle.CurrentTime > 0f)
                {
                    _targetWindWeight = msg.Cycle.WindWeight;
                    _hasTargetWindWeight = Finite(_targetWindWeight);
                    _targetCycleTime = msg.Cycle.CurrentTime;
                    _targetCycleTick = msg.Cycle.ServerTick;
                    _hasTargetCycleTime = true;
                    anyTarget = true;
                }
            }
            if (anyTarget)
                IsActive = true;
        }

        public void Tick(float dt, CrestWaterSync water)
        {
            if (!IsActive || water == null || !Finite(dt) || dt <= 0f || Time.timeScale <= 0f) return;

            _cyclePrewarmElapsed += dt;
            if (_cyclePrewarmElapsed >= MaxPrewarmSec)
            {
                // Incomplete data falls back to ordinary Crest updates, not a forever
                // prewarm clock or a claim that the wave sets converged.
                Clear();
                return;
            }
            if (_visualTarget != null && ApplyVisualTarget(dt, water))
                return;
            float targetTime = 0f;
            if (_hasTargetCycleTime)
            {
                float age = _cyclePrewarmElapsed;
                var net = Runtime.CoopBehaviour.Instance?.Net;
                if (net != null && _targetCycleTick > 0L)
                {
                    float netAge = (float)((net.Clock.ServerTimeMs - _targetCycleTick) * 0.001);
                    if (netAge >= 0f && netAge <= 30f)
                        age = netAge;
                }
                targetTime = _targetCycleTime + age;
            }

            var fom = FloatingOriginManager.instance;
            if (GameState.waitingForShift || CoordSpace.ShiftingThisFrame || fom == null)
            {
                _stableSec = 0f;
                return;
            }

            ShapeGerstnerBatched[] sets = water.TryGetWaveSets();
            if (sets == null || sets.Length == 0)
            {
                _stableSec = 0f;
                return;
            }

            float shiftDist = fom.shiftDistance > 1f ? fom.shiftDistance : 1000f;
            float leaderOriginX = _leaderOriginStepsX * shiftDist;
            float leaderOriginZ = _leaderOriginStepsZ * shiftDist;
            float deltaX = leaderOriginX - fom.outCurrentOffset.x;
            float deltaZ = leaderOriginZ - fom.outCurrentOffset.z;

            // TryGetWaveSets returns wind first, then the two inertia sets. Protocol
            // 142 carries only WindWeight, not independent inertia weights.
            ShapeGerstnerBatched wind = sets[0];
            float weightError = 0f;
            if (_hasTargetWindWeight)
            {
                weightError = float.PositiveInfinity;
                if (wind != null && wind.isActiveAndEnabled)
                {
                    wind._weight = Finite(wind._weight)
                        ? Mathf.MoveTowards(wind._weight, _targetWindWeight, MaxWeightSlewPerSec * dt)
                        : _targetWindWeight;
                    weightError = Mathf.Abs(wind._weight - _targetWindWeight);
                }
            }

            float phaseError = 0f;
            bool projectsTime = false;
            if (_leaderPhases != null)
            {
                int localCount = 0;
                bool missingBoundary = false;
                for (int i = 0; i < sets.Length; i++)
                {
                    ShapeGerstnerBatched set = sets[i];
                    int count = set == null ? 0 : set._phases?.Length ?? 0;
                    localCount += count;
                    missingBoundary |= count == 0;
                }

                // The wire stream is flattened without per-set lengths. If its
                // coverage differs, no slice can safely be assumed to map to a set.
                phaseError = float.PositiveInfinity;
                if (CrestPhaseMath.HasCompletePrewarmPhaseLayout(_leaderPhases.Length, localCount, missingBoundary))
                {
                    double timeOffset = 0d;
                    projectsTime = _hasTargetCycleTime && TryPrepareTimeProjection(water, sets, null, targetTime, out timeOffset);
                    int offset = 0;
                    int activeSets = 0;
                    int alignedSets = 0;
                    float worstErr = 0f;
                    for (int i = 0; i < sets.Length; i++)
                    {
                        ShapeGerstnerBatched set = sets[i];
                        int count = set._phases.Length;
                        if (set.isActiveAndEnabled)
                        {
                            activeSets++;
                            int slewed = CrestPhaseMath.SlewPhaseArray(
                                set._phases,
                                _leaderPhases,
                                offset,
                                count,
                                set._wavelengths,
                                set._angleDegs,
                                set._windDirectionAngle,
                                deltaX,
                                deltaZ,
                                dt,
                                CrestPhaseMath.DefaultMaxSlewRadPerSec,
                                projectsTime ? _temporalFrequencies[i] : null,
                                timeOffset,
                                out float setErr);
                            if (slewed == count)
                            {
                                alignedSets++;
                                if (setErr > worstErr) worstErr = setErr;
                            }
                        }
                        // Transmitted order includes inactive sets.
                        offset += count;
                    }
                    if (alignedSets > 0) MaxErrorRad = worstErr;
                    if (alignedSets > 0 && alignedSets == activeSets) phaseError = worstErr;
                }
            }

            if (_hasTargetCycleTime && !projectsTime)
                water.SlewPrewarmTime(targetTime, dt);
            float clockError = !_hasTargetCycleTime || projectsTime ? 0f
                : water.Installed ? water.SlewError : float.PositiveInfinity;
            if (CrestPhaseMath.PrewarmConverged(ref _stableSec, dt, phaseError, weightError, clockError))
            {
                // Initial legacy data can settle before the first compatible atomic sample arrives.
                uint knownLeader = _legacyTargetLeader;
                float deadline = _legacyTargetUntil;
                Clear();
                _legacyTargetLeader = knownLeader;
                _legacyTargetUntil = deadline;
            }
        }

        internal void AddVisualTarget(CrestPrewarmVisualMsg msg, IAuthorityContext authority)
        {
            if (msg == null || authority == null || !authority.IsBubbleLeader || !authority.HasBubbleAssignment ||
                msg.ReceiverBubble != authority.ActiveBubbleId || msg.ReceiverEpoch != authority.ActiveBubbleEpoch ||
                msg.SourceLeader != _legacyTargetLeader || msg.SourceBubble == msg.ReceiverBubble || _visualConverged ||
                Time.unscaledTime > _legacyTargetUntil ||
                msg.Sets == null || msg.Sets.Length != CrestPrewarmVisualMsg.SetCount)
                return;
            if (_visualTarget != null && _visualTarget.SourceBubble == msg.SourceBubble &&
                _visualTarget.SourceEpoch == msg.SourceEpoch && _visualTarget.ServerTick >= msg.ServerTick) return;
            if (_visualTarget == null || _visualTarget.SourceEpoch != msg.SourceEpoch || _visualTarget.SourceBubble != msg.SourceBubble)
                _stableSec = 0f;
            _visualTarget = msg;
            _visualReceived = Time.unscaledTime;
            IsActive = true;
        }

        private bool ApplyVisualTarget(float dt, CrestWaterSync water)
        {
            CrestPrewarmVisualMsg msg = _visualTarget;
            var coop = Runtime.CoopBehaviour.Instance;
            var authority = coop != null ? coop.Authority : null;
            var fom = FloatingOriginManager.instance;
            if (authority == null || !authority.IsBubbleLeader ||
                authority.ActiveBubbleId != msg.ReceiverBubble || authority.ActiveBubbleEpoch != msg.ReceiverEpoch ||
                Time.unscaledTime - _visualReceived > 3.5f)
            {
                _visualTarget = null;
                _stableSec = 0f;
                return false;
            }
            if (GameState.waitingForShift || CoordSpace.ShiftingThisFrame || fom == null)
            {
                _stableSec = 0f;
                return true;
            }
            var sets = water.TryGetWaveSets();
            bool usable = sets != null && sets.Length == CrestPrewarmVisualMsg.SetCount;
            bool anyActive = false;
            for (int i = 0; usable && i < sets.Length; i++)
            {
                var set = sets[i];
                var target = msg.Sets[i];
                bool targetUsed = target.Active || target.Weight > .002f;
                if (set == null || set._phases == null || target.Phases.Length != set._phases.Length ||
                    CrestPhaseMath.VisualLayoutFingerprint(set._wavelengths, set._angleDegs, set._phases.Length) != target.Layout ||
                    (targetUsed && (!set.isActiveAndEnabled || Mathf.Abs(Mathf.DeltaAngle(set._windDirectionAngle, target.Direction)) > .1f)))
                    usable = false;
                else anyActive |= targetUsed || set.isActiveAndEnabled;
            }
            if (!usable || !anyActive)
            {
                // Leave the currently valid legacy horizon target alone. No partial multiset writes.
                _visualTarget = null;
                _stableSec = 0f;
                return false;
            }

            var net = coop.Net;
            float age = net != null ? (float)((net.Clock.ServerTimeMs - msg.ServerTick) * .001) : -1f;
            if (net != null && net.Clock.HasSample && (age > 3.5f || age < -0.5f))
            {
                _visualTarget = null;
                _stableSec = 0f;
                return false;
            }
            if (!(age >= 0f && age <= 3.5f)) age = Mathf.Clamp(Time.unscaledTime - _visualReceived, 0f, 3.5f);
            float step = Mathf.Min(.1f, Time.deltaTime);
            if (!(step > 0f) || msg.Rate <= 0f)
            {
                _stableSec = 0f;
                return true;
            }
            float targetTime = msg.OceanTime + age * msg.Rate;
            bool projectsTime = TryPrepareTimeProjection(water, sets, msg, targetTime, out double timeOffset);
            if (!projectsTime) water.SlewPrewarmTime(targetTime, step);
            float worst = 0f, weightError = 0f;
            float dx = msg.OriginX - fom.outCurrentOffset.x, dz = msg.OriginZ - fom.outCurrentOffset.z;
            for (int i = 0; i < sets.Length; i++)
            {
                var set = sets[i];
                var target = msg.Sets[i];
                if (!set.isActiveAndEnabled) continue;
                float dest = target.Active ? target.Weight : 0f;
                set._weight = Finite(set._weight) ? Mathf.MoveTowards(set._weight, dest, MaxWeightSlewPerSec * step) : dest;
                weightError = Mathf.Max(weightError, Mathf.Abs(set._weight - dest));
                // An absent source set fades out locally but its unmatched phase is never applied.
                if (!target.Active) continue;
                int aligned = CrestPhaseMath.SlewPhaseArray(set._phases, target.Phases, 0, target.Phases.Length,
                    set._wavelengths, set._angleDegs, set._windDirectionAngle, dx, dz, step,
                    CrestPhaseMath.DefaultMaxSlewRadPerSec, projectsTime ? _temporalFrequencies[i] : null, timeOffset,
                    out float phaseError);
                worst = aligned == target.Phases.Length ? Mathf.Max(worst, phaseError) : float.PositiveInfinity;
            }
            MaxErrorRad = worst;
            float clockError = projectsTime ? 0f : water.Installed ? water.SlewError : float.PositiveInfinity;
            if (CrestPhaseMath.PrewarmConverged(ref _stableSec, step, worst, weightError, clockError))
            {
                _visualTarget = null;
                _visualConverged = true;
                IsActive = false;
            }
            return true;
        }

        private bool TryPrepareTimeProjection(CrestWaterSync water, ShapeGerstnerBatched[] sets,
            CrestPrewarmVisualMsg visual, float targetTime, out double timeOffset)
        {
            timeOffset = 0d;
            var ocean = OceanRenderer.Instance;
            if (ocean == null || !Finite(targetTime) || !water.TryGetPrewarmEvaluationTime(out float localTime) ||
                sets.Length > _temporalFrequencies.Length)
                return false;

            double delta = (double)targetTime - localTime;
            bool any = false;
            for (int i = 0; i < sets.Length; i++)
            {
                var set = sets[i];
                if (set == null || !set.isActiveAndEnabled || (visual != null && !visual.Sets[i].Active)) continue;
                if (!CrestWaterSync.TryFillTemporalFrequencies(set, ocean.Gravity, delta, ref _temporalFrequencies[i]))
                    return false;
                any = true;
            }
            if (!any) return false;
            timeOffset = delta;
            return true;
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        public void Clear()
        {
            _legacyTargetLeader = 0u;
            _legacyTargetUntil = 0f;
            _visualTarget = null;
            _visualReceived = 0f;
            _visualConverged = false;
            _leaderPhases = null;
            _leaderOriginStepsX = 0;
            _leaderOriginStepsZ = 0;
            _targetWindWeight = 0f;
            _hasTargetWindWeight = false;
            _targetCycleTime = 0f;
            _targetCycleTick = 0L;
            _cyclePrewarmElapsed = 0f;
            _stableSec = 0f;
            _hasTargetCycleTime = false;
            IsActive = false;
            MaxErrorRad = 0f;
        }
    }
}
