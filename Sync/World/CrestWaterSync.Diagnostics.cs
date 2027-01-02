using System;
using System.Globalization;
using System.Text;
using Crest;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class CrestWaterSync
    {
        private int _envCount, _phaseCount, _phaseComplete, _phaseLayoutMismatch;
        private long _envTick;
        private double _phaseReceipt;
        private float _envTime, _envRate, _receiveAge, _rawError, _lastStep, _lastSlew, _snap;

        private void ResetDiagnostics()
        {
            _envCount = _phaseCount = _phaseComplete = _phaseLayoutMismatch = 0;
            _envTick = 0;
            _phaseReceipt = _envTime = _envRate = _receiveAge = _rawError = _lastStep = _lastSlew = _snap = 0;
        }

        // Only read an already-bound updater. A diagnostic request must never seed a new cycle.
        internal bool ReadCycle(out int up, out float mult, out float target)
        {
            up = -1;
            mult = target = float.NaN;
            if (_updater == null || _wavesFailed) return false;
            up = GetWavesUp(_updater);
            mult = GetCurrentMult(_updater);
            target = GetTargetInertiaAngle(_updater);
            return true;
        }

        internal void AppendDiagnostics(StringBuilder sb, CoopBehaviour coop)
        {
            var ci = CultureInfo.InvariantCulture;
            var route = coop.Dedicated?.AuthorityInternal;
            var ocean = OceanRenderer.Instance;
            sb.AppendFormat(ci, "water.route = {0}/{1}/{2} role={3} atomic={4}\n",
                route?.ActiveBubbleId, route?.ActiveBubbleEpoch, route?.LeaderNetId,
                route?.HasBubbleAssignment != true ? "none" : route.IsBubbleLeader ? "leader" : "follower",
                coop.Dedicated?.SupportsCrestAtomicFollowerClock == true);
            sb.AppendFormat(ci, "water.clock = ocean={0} time={1:R} ownsProvider={2} autonomous={3} projected={4} frozen={5}\n",
                ocean != null ? ocean.GetInstanceID() : 0, ocean != null ? ocean.CurrentTime : float.NaN,
                OwnsTimeProvider(ocean), _autonomousTime, _phaseProjection.HasProjection, coop.HostPause?.Frozen);
            sb.AppendFormat(ci, "water.env = accepted={0} active={1} lastTick={2} time={3:R} rate={4:R} receiveAgeSec={5:R} ageNowSec={6:F3}\n",
                _envCount, _haveHostTime, _envTick, _envTime, _envRate, _receiveAge,
                _envCount > 0 ? (_clock.ServerTimeMs - _envTick) * .001 : double.NaN);
            sb.AppendFormat(ci, "water.correction = rawAtReceipt={0:R} snap={1:R} lastStep={2:R} slew={3:R} residual={4:R} frame={5}\n",
                _rawError, _snap, _lastStep, _lastSlew, _slewError, _lastClockAdvanceFrame);
            sb.AppendFormat(ci, "water.phases = received={0} completeCopies={1} badLayout={2} lastReceiptMs={3:F2}\n",
                _phaseCount, _phaseComplete, _phaseLayoutMismatch, _phaseReceipt);
            AppendReplayDiagnostics(sb, coop);
            coop.Dedicated?.WaveSlewer?.AppendDiagnostics(sb);
            if (ReadCycle(out int up, out float mult, out float target))
            {
                sb.AppendFormat(ci, "water.cycle = up={0} mult={1:R} target={2:R}\n", up, mult, target);
                var sets = PhaseSets(_updater);
                if (sets != null)
                    for (int i = 0; i < sets.Length; i++)
                    {
                        var set = sets[i];
                        if (set != null) sb.AppendFormat(ci, "water.set[{0}] = weight={1:R} direction={2:R} active={3}\n",
                            i, set._weight, set._windDirectionAngle, set.isActiveAndEnabled);
                    }
            }
        }
    }
}
