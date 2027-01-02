using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    internal enum WaveReplayStatus : byte
    {
        None = 0,
        WaitingBase = 1,
        InitialHold = 2,
        Interpolated = 3,
        Extrapolated = 4,
        StaleAutonomous = 5,
        Paused = 6,
    }

    internal sealed class WaveBaseSetRecord
    {
        internal uint Layout;
        internal float Direction;
        internal float Weight;
        internal bool Active;
        // Origin-independent world phases: wrap2pi(sourcePhase + k_source · origin_source)
        internal double[] WorldPhases;
    }

    internal sealed class WaveBaseRecord
    {
        internal uint BaseId;
        internal long ServerTick;
        internal float OceanTime;
        internal float Rate;
        internal uint PauseRevision;
        internal float OriginX, OriginZ;
        internal byte WavesUp;
        internal byte ActiveMask;
        internal float CurrentMult;
        internal float TargetInertiaAngle;
        internal float WavesInertia;
        internal float DistanceToLand;
        internal bool EyesClosed;
        internal WaveBaseSetRecord[] Sets;

        internal WaveBaseRecord CloneWithDisplayedSurface(float time, byte activeMask, WaveBaseSetRecord[] sets)
        {
            var copy = (WaveBaseRecord)MemberwiseClone();
            copy.OceanTime = time;
            copy.ActiveMask = activeMask;
            copy.Sets = sets;
            return copy;
        }
    }

    internal struct WaveParamRecord
    {
        internal uint BaseId;
        internal long ServerTick;
        internal float OceanTime;
        internal float Rate;
        internal uint PauseRevision;
        internal byte WavesUp;
        internal byte ActiveMask;
        internal float CurrentMult;
        internal float TargetInertiaAngle;
        internal float WavesInertia;
        internal float DistanceToLand;
        internal bool EyesClosed;
        internal float W0, W1, W2;
        internal float D0, D1, D2;
    }

    internal struct SampledWaveFrame
    {
        internal WaveReplayStatus Status;
        internal uint BaseId;
        internal long SourceTick;
        internal float WaveTime;
        internal float Rate;
        internal uint PauseRevision;
        internal byte WavesUp;
        internal byte ActiveMask;
        internal float CurrentMult;
        internal float TargetInertiaAngle;
        internal float WavesInertia;
        internal float DistanceToLand;
        internal bool EyesClosed;
        internal float W0, W1, W2;
        internal float D0, D1, D2;
        internal bool IsCurrentRoute;
        internal WaveBaseRecord Base;
    }

    /// <summary>
    /// Pure-C# follower wave history, base switching, and playback sampler at shared tick R.
    /// Zero Unity scene dependencies so RuntimeSmoke can test every edge case directly.
    /// </summary>
    internal sealed class CrestWaveReplayBuffer
    {
        internal const int MaxBases = 4;
        internal const int MaxParamSamples = 64;
        internal const double MaxExtrapolationMs = 500.0;
        internal const double MaxInitialBackProjectMs = 1000.0;
        internal const float LiveMergeTimeToleranceSec = 0.02f;

        private uint _routeBubble, _routeEpoch, _routeLeader;
        private readonly List<WaveBaseRecord> _bases = new List<WaveBaseRecord>(MaxBases);
        private readonly List<WaveParamRecord> _params = new List<WaveParamRecord>(MaxParamSamples + 1);

        private bool _hasLastSampled;
        private SampledWaveFrame _lastSampled;
        private uint _lastSampledBubble, _lastSampledEpoch, _lastSampledLeader;
        private uint _highestSeenBaseId;
        private uint _missingBaseId;
        private long _missingBaseSinceTick;
        // Latest valid, explicitly present inertia in the accepted current-route timeline.
        // Late bases retain their own historical value but cannot regress this fallback.
        private long _lastKnownInertiaTick;
        private float _lastKnownWavesInertia = float.NaN;

        internal uint RouteBubble => _routeBubble;
        internal uint RouteEpoch => _routeEpoch;
        internal uint RouteLeader => _routeLeader;
        internal bool HasRoute => _routeBubble != 0u && _routeEpoch != 0u && _routeLeader != 0u;
        internal bool HasBase => _bases.Count > 0;
        internal bool HasLastSampled => _hasLastSampled;
        internal SampledWaveFrame LastSampled => _lastSampled;
        internal uint MissingBaseId => _missingBaseId;
        internal int BaseCount => _bases.Count;
        internal int ParamCount => _params.Count;

        internal static bool IsSamePublishedRoute(uint publishedBubble, uint publishedEpoch, uint publishedLeader,
            uint publishedBaseId, uint bubble, uint epoch, uint leader) =>
            publishedBaseId != 0u && publishedBubble == bubble && publishedEpoch == epoch && publishedLeader == leader;

        // Only used on a live producer transition; the first join still snaps to
        // the authority. Equal clocks do not imply equal phases or amplitudes.
        internal static bool NeedsLiveMerge(float previousTime, float[] previousWeights, float[] previousDirections,
            double[][] previousPhases, in SampledWaveFrame next)
        {
            bool hasVisibleSet = false;
            for (int s = 0; s < next.Base.Sets.Length; s++)
            {
                var set = next.Base.Sets[s];
                float weight = (next.ActiveMask & (1 << s)) != 0
                    ? (s == 0 ? next.W0 : s == 1 ? next.W1 : next.W2) : 0f;
                if (Math.Abs(previousWeights[s] - weight) >= 0.002f) return true;
                if (Math.Max(previousWeights[s], weight) < 0.002f) continue;
                hasVisibleSet = true;
                if (Math.Abs(LerpAngle(previousDirections[s], set.Direction, 1f) - previousDirections[s]) > 0.5f)
                    return true;
                double[] previous = previousPhases[s];
                if (previous == null || previous.Length != set.WorldPhases.Length) return true;
                for (int i = 0; i < previous.Length; i++)
                    if (Math.Abs(CrestPhaseMath.ShortestPhaseError((float)set.WorldPhases[i], (float)previous[i])) >= 0.005f)
                        return true;
            }
            if (!hasVisibleSet) return false;
            float lowTime = Math.Min(previousTime, next.WaveTime);
            float highTime = Math.Max(previousTime, next.WaveTime);
            return highTime > (float)(lowTime + LiveMergeTimeToleranceSec);
        }

        internal bool SetRoute(uint bubble, uint epoch, uint leader)
        {
            if (_routeBubble == bubble && _routeEpoch == epoch && _routeLeader == leader)
                return false;
            _routeBubble = bubble;
            _routeEpoch = epoch;
            _routeLeader = leader;
            _bases.Clear();
            _params.Clear();
            _highestSeenBaseId = 0u;
            _missingBaseId = 0u;
            _missingBaseSinceTick = 0L;
            ResetInertiaFallback();
            // Keep _hasLastSampled / _lastSampled for continuity across handover/merge!
            return true;
        }

        // A live blend can be interrupted by another route cut. The latest wire
        // sample is its target, not the shape actually shown. Preserve that shown
        // shape, in independent storage, only as the old-route autonomous fallback.
        // Never install this synthetic base into the current route's history.
        internal bool HoldDisplayedSurface(float displayedTime, float[] weights, float[] directions, double[][] phases)
        {
            if (!_hasLastSampled || _lastSampled.Base == null ||
                _lastSampledBubble == _routeBubble && _lastSampledEpoch == _routeEpoch && _lastSampledLeader == _routeLeader)
                return false;
            var frame = _lastSampled;
            var sourceSets = frame.Base.Sets;
            var sets = new WaveBaseSetRecord[sourceSets.Length];
            byte mask = 0;
            for (int s = 0; s < sets.Length; s++)
            {
                if (phases[s] == null || phases[s].Length != sourceSets[s].WorldPhases.Length)
                    return false;
                bool active = weights[s] > 0f;
                if (active) mask |= (byte)(1 << s);
                sets[s] = new WaveBaseSetRecord
                {
                    Layout = sourceSets[s].Layout,
                    Direction = directions[s],
                    Weight = weights[s],
                    Active = active,
                    WorldPhases = (double[])phases[s].Clone(),
                };
            }
            frame.Base = frame.Base.CloneWithDisplayedSurface(displayedTime, mask, sets);
            frame.WaveTime = displayedTime;
            frame.ActiveMask = mask;
            frame.W0 = weights[0]; frame.W1 = weights[1]; frame.W2 = weights[2];
            frame.D0 = directions[0]; frame.D1 = directions[1]; frame.D2 = directions[2];
            frame.IsCurrentRoute = false;
            _lastSampled = frame;
            return true;
        }

        internal void ClearAll()
        {
            _routeBubble = _routeEpoch = _routeLeader = 0u;
            _bases.Clear();
            _params.Clear();
            _hasLastSampled = false;
            _lastSampled = default;
            _lastSampledBubble = _lastSampledEpoch = _lastSampledLeader = 0u;
            _highestSeenBaseId = 0u;
            _missingBaseId = 0u;
            _missingBaseSinceTick = 0L;
            ResetInertiaFallback();
        }

        private void RecordLastSampled(in SampledWaveFrame frame)
        {
            _lastSampled = frame;
            _hasLastSampled = true;
            _lastSampledBubble = _routeBubble;
            _lastSampledEpoch = _routeEpoch;
            _lastSampledLeader = _routeLeader;
        }

        internal bool AddBase(WaveBaseRecord record)
        {
            if (record == null || record.BaseId == 0u || record.Sets == null || record.Sets.Length != 3)
                return false;
            if (record.BaseId < _highestSeenBaseId && FindBase(record.BaseId) == null && _bases.Count >= MaxBases)
                return false;

            bool replaced = false;
            for (int i = 0; i < _bases.Count; i++)
            {
                if (_bases[i].BaseId == record.BaseId)
                {
                    if (record.ServerTick >= _bases[i].ServerTick)
                        _bases[i] = record;
                    replaced = true;
                    break;
                }
            }
            if (!replaced)
            {
                if (_bases.Count >= MaxBases)
                    _bases.RemoveAt(0);
                _bases.Add(record);
                _bases.Sort((a, b) => a.BaseId.CompareTo(b.BaseId));
            }
            if (record.BaseId > _highestSeenBaseId)
                _highestSeenBaseId = record.BaseId;
            if (_missingBaseId != 0u && record.BaseId >= _missingBaseId)
            {
                _missingBaseId = 0u;
                _missingBaseSinceTick = 0L;
            }

            // WavePhases can arrive after a later EnvState on a different channel.
            var sample = new WaveParamRecord
            {
                BaseId = record.BaseId,
                ServerTick = record.ServerTick,
                OceanTime = record.OceanTime,
                Rate = record.Rate,
                PauseRevision = record.PauseRevision,
                WavesUp = record.WavesUp,
                ActiveMask = record.ActiveMask,
                CurrentMult = record.CurrentMult,
                TargetInertiaAngle = record.TargetInertiaAngle,
                WavesInertia = record.WavesInertia,
                DistanceToLand = record.DistanceToLand,
                EyesClosed = record.EyesClosed,
                W0 = record.Sets[0].Weight,
                W1 = record.Sets[1].Weight,
                W2 = record.Sets[2].Weight,
                D0 = record.Sets[0].Direction,
                D1 = record.Sets[1].Direction,
                D2 = record.Sets[2].Direction,
            };
            if (InsertParamSample(sample))
                ObserveAcceptedInertia(sample);
            return true;
        }

        internal bool AddParamSample(WaveParamRecord sample, bool hasWavesInertia = true)
        {
            // Ordinary EnvState remains monotonic. Only base captures can backfill history.
            if (_params.Count != 0 && sample.ServerTick < _params[_params.Count - 1].ServerTick) return false;
            if (!hasWavesInertia) sample.WavesInertia = _lastKnownWavesInertia;
            if (!InsertParamSample(sample)) return false;
            if (hasWavesInertia) ObserveAcceptedInertia(sample);

            if (sample.BaseId > _highestSeenBaseId)
                _highestSeenBaseId = sample.BaseId;
            if (sample.BaseId == _highestSeenBaseId && _missingBaseId != sample.BaseId && FindBase(sample.BaseId) == null)
            {
                _missingBaseId = sample.BaseId;
                _missingBaseSinceTick = sample.ServerTick;
            }
            return true;
        }

        private void ResetInertiaFallback()
        {
            _lastKnownInertiaTick = 0L;
            _lastKnownWavesInertia = float.NaN;
        }

        private void ObserveAcceptedInertia(in WaveParamRecord sample)
        {
            float value = sample.WavesInertia;
            if (sample.ServerTick < _lastKnownInertiaTick || value <= 0f || float.IsNaN(value) || float.IsInfinity(value))
                return;
            _lastKnownInertiaTick = sample.ServerTick;
            _lastKnownWavesInertia = value;
        }

        private bool InsertParamSample(in WaveParamRecord sample)
        {
            if (sample.BaseId == 0u || sample.ServerTick <= 0L) return false;
            if (_params.Count == MaxParamSamples && sample.ServerTick < _params[0].ServerTick) return false;

            int index = _params.Count;
            while (index > 0 && _params[index - 1].ServerTick > sample.ServerTick) index--;
            if (index > 0 && _params[index - 1].ServerTick == sample.ServerTick)
            {
                if (sample.BaseId < _params[index - 1].BaseId) return false;
                _params[index - 1] = sample;
                return true;
            }
            _params.Insert(index, sample);
            if (_params.Count > MaxParamSamples) _params.RemoveAt(0);
            return true;
        }

        internal bool NeedsBaseRefresh(long serverNowMs) =>
            _missingBaseId != 0u && serverNowMs - _missingBaseSinceTick >= 1000L;

        private WaveBaseRecord FindBase(uint baseId)
        {
            for (int i = _bases.Count - 1; i >= 0; i--)
                if (_bases[i].BaseId == baseId) return _bases[i];
            return null;
        }

        private static bool SameRate(float a, float b) =>
            Math.Abs(a - b) <= 0.02f * Math.Max(1f, Math.Max(Math.Abs(a), Math.Abs(b)));

        private static bool CompatibleForInterp(in WaveParamRecord a, in WaveParamRecord b) =>
            a.BaseId == b.BaseId &&
            a.PauseRevision == b.PauseRevision &&
            a.WavesUp == b.WavesUp &&
            a.ActiveMask == b.ActiveMask &&
            SameRate(a.Rate, b.Rate) &&
            a.ServerTick < b.ServerTick;

        private static float LerpAngle(float a, float b, float t)
        {
            float diff = ((b - a + 540f) % 360f + 360f) % 360f - 180f;
            return a + diff * t;
        }

        internal bool Sample(double renderTickR, float localDt, out SampledWaveFrame frame)
        {
            frame = default;
            // Find the bracketing samples whose bases are loaded.
            int idxBefore = -1;
            int idxAfter = -1;
            for (int i = 0; i < _params.Count; i++)
            {
                if (FindBase(_params[i].BaseId) == null) continue;
                if (_params[i].ServerTick <= renderTickR)
                    idxBefore = i;
                else
                {
                    idxAfter = i;
                    break;
                }
            }

            if (idxBefore < 0 && idxAfter < 0)
            {
                // No loaded base for current route yet. If we have a previous visible state (handover/merge),
                // advance it autonomously at 1x so water never freezes while awaiting the first base.
                if (_hasLastSampled && _lastSampled.Base != null)
                {
                    frame = AdvanceAutonomous(_lastSampled, localDt);
                    frame.IsCurrentRoute = false;
                    _lastSampled = frame;
                    return true;
                }
                frame.Status = WaveReplayStatus.WaitingBase;
                return false;
            }

            if (idxBefore >= 0 && idxAfter >= 0)
            {
                WaveParamRecord a = _params[idxBefore];
                WaveParamRecord b = _params[idxAfter];
                WaveBaseRecord baseA = FindBase(a.BaseId);
                if (CompatibleForInterp(in a, in b))
                {
                    double span = (double)b.ServerTick - a.ServerTick;
                    double alphaD = (renderTickR - a.ServerTick) / span;
                    if (alphaD < 0.0) alphaD = 0.0;
                    if (alphaD > 1.0) alphaD = 1.0;
                    float alpha = (float)alphaD;
                    double waveTime = a.OceanTime + ((double)b.OceanTime - a.OceanTime) * alphaD;
                    frame = BuildFrame(
                        a.Rate <= 0f ? WaveReplayStatus.Paused : WaveReplayStatus.Interpolated,
                        baseA, a.ServerTick, (float)waveTime,
                        a.Rate, a.PauseRevision, a.WavesUp, a.ActiveMask,
                        a.CurrentMult + (b.CurrentMult - a.CurrentMult) * alpha,
                        LerpAngle(a.TargetInertiaAngle, b.TargetInertiaAngle, alpha),
                        a.WavesInertia + (b.WavesInertia - a.WavesInertia) * alpha,
                        a.DistanceToLand + (b.DistanceToLand - a.DistanceToLand) * alpha,
                        alpha < 0.5f ? a.EyesClosed : b.EyesClosed,
                        a.W0 + (b.W0 - a.W0) * alpha,
                        a.W1 + (b.W1 - a.W1) * alpha,
                        a.W2 + (b.W2 - a.W2) * alpha);
                    RecordLastSampled(in frame);
                    return true;
                }

                // Incompatible pair (base change / pause change / cycle flip / rate change):
                // never interpolate across the discontinuity; hold/extrapolate a until R crosses b.
                return ExtrapolateOrHold(in a, baseA, renderTickR, localDt, out frame);
            }

            if (idxBefore >= 0)
            {
                WaveParamRecord latest = _params[idxBefore];
                WaveBaseRecord baseLatest = FindBase(latest.BaseId);
                return ExtrapolateOrHold(in latest, baseLatest, renderTickR, localDt, out frame);
            }

            // idxAfter >= 0, idxBefore < 0: R is slightly earlier than the earliest sample (just joined).
            WaveParamRecord first = _params[idxAfter];
            WaveBaseRecord baseFirst = FindBase(first.BaseId);
            double leadMs = first.ServerTick - renderTickR;
            double firstTime = first.OceanTime;
            if (first.Rate > 0f && leadMs > 0.0 && leadMs <= MaxInitialBackProjectMs)
            {
                double back = firstTime - (leadMs * 0.001) * first.Rate;
                if (back >= 0.0) firstTime = back;
            }
            frame = BuildFrame(
                first.Rate <= 0f ? WaveReplayStatus.Paused : WaveReplayStatus.InitialHold,
                baseFirst, first.ServerTick, (float)firstTime,
                first.Rate, first.PauseRevision, first.WavesUp, first.ActiveMask,
                first.CurrentMult, first.TargetInertiaAngle, first.WavesInertia,
                first.DistanceToLand, first.EyesClosed, first.W0, first.W1, first.W2);
            RecordLastSampled(in frame);
            return true;
        }

        private bool ExtrapolateOrHold(in WaveParamRecord sample, WaveBaseRecord baseRecord,
            double renderTickR, float localDt, out SampledWaveFrame frame)
        {
            if (sample.Rate <= 0f)
            {
                frame = BuildFrame(WaveReplayStatus.Paused, baseRecord, sample.ServerTick, sample.OceanTime,
                    0f, sample.PauseRevision, sample.WavesUp, sample.ActiveMask,
                    sample.CurrentMult, sample.TargetInertiaAngle, sample.WavesInertia,
                    sample.DistanceToLand, sample.EyesClosed, sample.W0, sample.W1, sample.W2);
                RecordLastSampled(in frame);
                return true;
            }

            double extrapMs = renderTickR - sample.ServerTick;
            if (extrapMs < 0.0) extrapMs = 0.0;
            if (extrapMs <= MaxExtrapolationMs)
            {
                double t = sample.OceanTime + (extrapMs * 0.001) * sample.Rate;
                frame = BuildFrame(WaveReplayStatus.Extrapolated, baseRecord, sample.ServerTick, (float)t,
                    sample.Rate, sample.PauseRevision, sample.WavesUp, sample.ActiveMask,
                    sample.CurrentMult, sample.TargetInertiaAngle, sample.WavesInertia,
                    sample.DistanceToLand, sample.EyesClosed, sample.W0, sample.W1, sample.W2);
                RecordLastSampled(in frame);
                return true;
            }

            // Stream stalled past MaxExtrapolationMs: run locally at 1x from last rendered time
            // without unbounded fast-forward or stepping backward.
            float dt = localDt > 0f && !float.IsNaN(localDt) && !float.IsInfinity(localDt)
                ? Math.Min(0.1f, localDt) : 0f;
            bool sameRouteAndBase = _hasLastSampled &&
                _lastSampled.BaseId == sample.BaseId &&
                _lastSampledBubble == _routeBubble &&
                _lastSampledEpoch == _routeEpoch &&
                _lastSampledLeader == _routeLeader;
            float baseT = sameRouteAndBase
                ? _lastSampled.WaveTime + dt
                : (float)(sample.OceanTime + (MaxExtrapolationMs * 0.001) * sample.Rate + dt);
            frame = BuildFrame(WaveReplayStatus.StaleAutonomous, baseRecord, sample.ServerTick, baseT,
                1f, sample.PauseRevision, sample.WavesUp, sample.ActiveMask,
                sample.CurrentMult, sample.TargetInertiaAngle, sample.WavesInertia,
                sample.DistanceToLand, sample.EyesClosed, sample.W0, sample.W1, sample.W2);
            RecordLastSampled(in frame);
            return true;
        }

        private static SampledWaveFrame AdvanceAutonomous(SampledWaveFrame previous, float localDt)
        {
            if (previous.Status == WaveReplayStatus.Paused || previous.Rate <= 0f)
                return previous;
            float dt = localDt > 0f && !float.IsNaN(localDt) && !float.IsInfinity(localDt)
                ? Math.Min(0.1f, localDt) : 0f;
            previous.Status = WaveReplayStatus.StaleAutonomous;
            previous.WaveTime += dt;
            return previous;
        }

        private static SampledWaveFrame BuildFrame(WaveReplayStatus status, WaveBaseRecord baseRecord,
            long sourceTick, float waveTime, float rate, uint pauseRevision, byte wavesUp, byte activeMask,
            float currentMult, float targetInertiaAngle, float wavesInertia, float distanceToLand,
            bool eyesClosed, float w0, float w1, float w2)
        {
            return new SampledWaveFrame
            {
                Status = status,
                BaseId = baseRecord.BaseId,
                SourceTick = sourceTick,
                WaveTime = waveTime,
                Rate = rate,
                PauseRevision = pauseRevision,
                WavesUp = wavesUp,
                ActiveMask = activeMask,
                CurrentMult = currentMult,
                TargetInertiaAngle = targetInertiaAngle,
                WavesInertia = wavesInertia,
                DistanceToLand = distanceToLand,
                EyesClosed = eyesClosed,
                W0 = w0,
                W1 = w1,
                W2 = w2,
                D0 = baseRecord.Sets[0].Direction,
                D1 = baseRecord.Sets[1].Direction,
                D2 = baseRecord.Sets[2].Direction,
                IsCurrentRoute = true,
                Base = baseRecord,
            };
        }
    }
}
