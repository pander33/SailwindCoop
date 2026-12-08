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

        private float[] _leaderPhases;
        private int _leaderOriginStepsX;
        private int _leaderOriginStepsZ;
        private float _targetWindWeight;
        private bool _hasTargetWindWeight;
        private float _targetCycleTime;
        private long _targetCycleTick;
        private float _cyclePrewarmElapsed;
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
                _targetWindWeight = msg.Cycle.WindWeight;
                _hasTargetWindWeight = true;
                if (!float.IsNaN(msg.Cycle.CurrentTime) && !float.IsInfinity(msg.Cycle.CurrentTime) && msg.Cycle.CurrentTime > 0f)
                {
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
            if (!IsActive || water == null || dt <= 0f || Time.timeScale <= 0f) return;

            _cyclePrewarmElapsed += dt;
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

            if (_leaderPhases == null) return;
            if (GameState.waitingForShift || CoordSpace.ShiftingThisFrame) return;

            var fom = FloatingOriginManager.instance;
            if (fom == null) return;

            ShapeGerstnerBatched[] sets = water.TryGetWaveSets();
            if (sets == null || sets.Length == 0) return;

            float shiftDist = fom.shiftDistance > 1f ? fom.shiftDistance : 1000f;
            float leaderOriginX = _leaderOriginStepsX * shiftDist;
            float leaderOriginZ = _leaderOriginStepsZ * shiftDist;
            float deltaX = leaderOriginX - fom.outCurrentOffset.x;
            float deltaZ = leaderOriginZ - fom.outCurrentOffset.z;

            int offset = 0;
            float worstErr = 0f;
            bool anySlewed = false;

            for (int i = 0; i < sets.Length; i++)
            {
                ShapeGerstnerBatched set = sets[i];
                if (set == null || set._phases == null || set._phases.Length == 0) continue;

                int count = set._phases.Length;
                if (offset + count > _leaderPhases.Length) break;

                if (set._wavelengths != null && set._angleDegs != null &&
                    set._wavelengths.Length >= count && set._angleDegs.Length >= count)
                {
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

                    if (slewed > 0)
                    {
                        anySlewed = true;
                        if (setErr > worstErr) worstErr = setErr;
                    }
                }
                offset += count;
            }

            if (_hasTargetWindWeight && sets[0] != null)
                sets[0]._weight = Mathf.MoveTowards(sets[0]._weight, _targetWindWeight, MaxWeightSlewPerSec * dt);

            if (anySlewed)
                MaxErrorRad = worstErr;
        }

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
            _hasTargetCycleTime = false;
            IsActive = false;
            MaxErrorRad = 0f;
        }
    }
}
