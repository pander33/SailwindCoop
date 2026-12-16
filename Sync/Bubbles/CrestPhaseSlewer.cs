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
                water.SlewPrewarmTime(_targetCycleTime + age, dt);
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

            float clockError = !_hasTargetCycleTime ? 0f
                : water.Installed ? water.SlewError : float.PositiveInfinity;
            if (CrestPhaseMath.PrewarmConverged(ref _stableSec, dt, phaseError, weightError, clockError))
                Clear();
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        public void Clear()
        {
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
